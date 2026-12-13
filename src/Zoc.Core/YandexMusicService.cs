using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Zoc.Core;

public sealed record YandexLyricsResult(string? Text, bool IsSynced);

/// <summary>Минимальный клиент Яндекс Музыки: токен, лайки, плейлисты, поиск и прямые ссылки на mp3.</summary>
public sealed class YandexMusicService
{
    private const string BaseUrl = "https://api.music.yandex.net";
    private const string Mp3Salt = "XGRlBW9FXlekgbPrRHuSiA";
    private const string LyricsClient = "YandexMusicAndroid/24023621";
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly string _token;
    private List<long>? _likedIds;

    /// <summary>Есть ли у аккаунта активная подписка Яндекс Плюс (null — неизвестно).</summary>
    public bool? HasPlus { get; private set; }

    public YandexMusicService(string token)
    {
        _token = token.Trim();
    }

    public string Token => _token;
    public long UserId { get; private set; }
    public string DisplayName { get; private set; } = "Яндекс Музыка";
    public string? AvatarUrl { get; private set; }

    public static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0");
        return client;
    }

    public async Task<bool> AuthenticateAsync(CancellationToken cancellationToken = default)
    {
        HasPlus = null;
        // Загрузка необязательной базы FkCensor не должна тормозить вход.
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await CensorBypassService.EnsureLoadedAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // База необязательна.
                }
            },
            CancellationToken.None);
        using var doc = await GetJsonAsync("/account/status", cancellationToken).ConfigureAwait(false);
        if (doc is null)
        {
            return false;
        }

        var root = Unwrap(doc.RootElement);
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var account = TryProperty(root, "account");
        if (account is null)
        {
            return false;
        }

        if (TryProperty(root, "plus") is { } plus
            && plus.ValueKind == JsonValueKind.Object
            && plus.TryGetProperty("hasPlus", out var hasPlus))
        {
            HasPlus = hasPlus.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => hasPlus.TryGetInt32(out var number)
                    ? number != 0
                    : null,
                JsonValueKind.String => bool.TryParse(hasPlus.GetString(), out var parsed)
                    ? parsed
                    : null,
                _ => null,
            };
        }

        UserId = GetLong(account.Value, "uid");
        DisplayName = FirstNonEmpty(
            GetString(account.Value, "displayName"),
            GetString(account.Value, "fullName"),
            GetString(account.Value, "login"),
            "Яндекс Музыка");
        AvatarUrl = FirstNonEmpty(
            GetString(account.Value, "avatarUrl"),
            GetString(account.Value, "avatar"));

        try
        {
            using var infoRequest = new HttpRequestMessage(
                HttpMethod.Get,
                "https://login.yandex.ru/info?format=json");
            infoRequest.Headers.Authorization = new AuthenticationHeaderValue("OAuth", _token);
            using var infoResponse = await Http.SendAsync(infoRequest, cancellationToken)
                .ConfigureAwait(false);
            if (infoResponse.IsSuccessStatusCode)
            {
                var infoJson = await infoResponse.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var infoDoc = JsonDocument.Parse(infoJson);
                var info = infoDoc.RootElement;
                var realName = FirstNonEmpty(
                    GetString(info, "real_name"),
                    GetString(info, "display_name"));
                if (!string.IsNullOrWhiteSpace(realName))
                {
                    DisplayName = realName;
                }

                var avatarId = GetString(info, "default_avatar_id");
                var avatarEmpty = GetBool(info, "is_avatar_empty");
                if (!avatarEmpty && !string.IsNullOrWhiteSpace(avatarId))
                {
                    AvatarUrl = "https://avatars.yandex.net/get-yapic/"
                                + avatarId.Trim('/')
                                + "/islands-200";
                }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Avatar/name are optional; the music API remains usable without them.
        }

        return UserId > 0;
    }

    public void InvalidateLikesCache() => _likedIds = null;

    public async Task<int> GetLikedCountAsync(CancellationToken cancellationToken = default)
    {
        if (_likedIds is null)
        {
            _likedIds = await LoadLikedIdsAsync(cancellationToken).ConfigureAwait(false);
        }

        return _likedIds.Count;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetLikedTracksAsync(
        int count,
        int offset,
        CancellationToken cancellationToken = default)
    {
        if (_likedIds is null)
        {
            _likedIds = await LoadLikedIdsAsync(cancellationToken).ConfigureAwait(false);
        }

        var slice = _likedIds.Skip(Math.Max(0, offset)).Take(Math.Max(1, count)).ToList();
        return slice.Count == 0
            ? Array.Empty<VkAudioTrack>()
            : await LoadTracksAsync(slice, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<VkPlaylist>> GetPlaylistsAsync(CancellationToken cancellationToken = default)
    {
        using var doc = await GetJsonAsync($"/users/{UserId}/playlists/list", cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkPlaylist>();
        }

        var root = Unwrap(doc.RootElement);
        if (root.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkPlaylist>();
        }

        var result = new List<VkPlaylist>();
        foreach (var item in root.EnumerateArray())
        {
            var kind = GetLong(item, "kind");
            if (kind <= 0)
            {
                continue;
            }

            var playlist = new VkPlaylist
            {
                Id = kind,
                OwnerId = UserId,
                AuthorId = UserId,
                Title = FirstNonEmpty(GetString(item, "title"), "Плейлист"),
                Count = (int)GetLong(item, "trackCount"),
                Revision = (int)GetLong(item, "revision"),
                Description = GetString(item, "description"),
                IsOwn = true,
            };

            var cover = TryProperty(item, "cover");
            var coverUri = cover is null ? null : GetString(cover.Value, "uri");
            if (!string.IsNullOrWhiteSpace(coverUri))
            {
                playlist.Photo = JsonSerializer.SerializeToElement(NormalizeCover(coverUri));
            }

            result.Add(playlist);
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetPlaylistTracksAsync(
        VkPlaylist playlist,
        CancellationToken cancellationToken = default)
    {
        using var doc = await GetJsonAsync(
                $"/users/{playlist.OwnerId}/playlists/{playlist.Id}",
                cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var root = Unwrap(doc.RootElement);
        var tracks = TryProperty(root, "tracks");
        if (tracks is null || tracks.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var parsed = new List<VkAudioTrack>();
        var ids = new List<long>();
        foreach (var item in tracks.Value.EnumerateArray())
        {
            var hasTitle = !string.IsNullOrWhiteSpace(GetString(item, "title"));
            if (hasTitle)
            {
                var parsedTrack = TryParseTrack(item, UserId);
                if (parsedTrack is not null)
                {
                    parsed.Add(parsedTrack);
                }
            }
            else
            {
                var id = GetLong(item, "id");
                if (id > 0)
                {
                    ids.Add(id);
                }
            }
        }

        if (ids.Count > 0)
        {
            var full = await LoadTracksAsync(ids, cancellationToken).ConfigureAwait(false);
            parsed.AddRange(full);
        }

        return parsed;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetWaveTracksAsync(
        string station,
        int count = 30,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(station))
        {
            return Array.Empty<VkAudioTrack>();
        }

        var ids = new List<long>();
        var seen = new HashSet<long>();
        string? queue = null;
        for (var attempt = 0; attempt < 8 && ids.Count < count; attempt++)
        {
            var url = $"/rotor/station/{station}/tracks?settings2=true";
            if (!string.IsNullOrWhiteSpace(queue))
            {
                url += "&queue=" + Uri.EscapeDataString(queue);
            }

            using var doc = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
            if (doc is null)
            {
                break;
            }

            var root = Unwrap(doc.RootElement);
            var sequence = TryProperty(root, "sequence");
            if (sequence is null || sequence.Value.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var added = 0;
            foreach (var item in sequence.Value.EnumerateArray())
            {
                var track = TryProperty(item, "track");
                var id = track is null ? 0 : GetLong(track.Value, "id");
                if (id <= 0)
                {
                    continue;
                }

                queue = id.ToString(CultureInfo.InvariantCulture);
                if (seen.Add(id))
                {
                    ids.Add(id);
                    added++;
                    if (ids.Count >= count)
                    {
                        break;
                    }
                }
            }

            if (added == 0)
            {
                break;
            }
        }

        return ids.Count == 0
            ? Array.Empty<VkAudioTrack>()
            : await LoadTracksAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    public async Task<VkArtistInfo?> SearchArtistAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var url = "/search?text=" + Uri.EscapeDataString(name.Trim())
                  + "&nocorrect=false&type=artist&page=0&playlist-in-best=true";
        using var doc = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (doc is null)
        {
            return null;
        }

        var root = Unwrap(doc.RootElement);
        var artists = TryProperty(root, "artists");
        var results = artists is null ? null : TryProperty(artists.Value, "results");
        if (results is null || results.Value.ValueKind != JsonValueKind.Array
            || results.Value.GetArrayLength() == 0)
        {
            return null;
        }

        var first = results.Value[0];
        var id = GetLong(first, "id");
        if (id <= 0)
        {
            return null;
        }

        var photo = NormalizeCover(
            FirstNonEmpty(GetString(first, "ogImage"), GetString(first, "coverUri")));
        var monthlyListeners = 0L;
        if (TryProperty(first, "stats") is { } stats)
        {
            monthlyListeners = GetLong(stats, "lastMonthListeners");
        }

        if (monthlyListeners <= 0)
        {
            monthlyListeners = GetLong(first, "lastMonthListeners");
        }

        if (monthlyListeners <= 0)
        {
            monthlyListeners = GetLong(first, "listeners");
        }

        // В поисковой выдаче статистика часто урезана — добираем из карточки артиста.
        if (monthlyListeners <= 0)
        {
            try
            {
                using var detail = await GetJsonAsync(
                        "/artists/" + id.ToString(CultureInfo.InvariantCulture),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (detail is not null)
                {
                    var detailRoot = Unwrap(detail.RootElement);
                    if (TryProperty(detailRoot, "stats") is { } detailStats)
                    {
                        monthlyListeners = GetLong(detailStats, "lastMonthListeners");
                        if (monthlyListeners <= 0)
                        {
                            monthlyListeners = GetLong(detailStats, "listeners");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Статистика необязательна.
            }
        }

        return new VkArtistInfo
        {
            Id = id.ToString(CultureInfo.InvariantCulture),
            Name = FirstNonEmpty(GetString(first, "name"), name),
            PhotoUrl = photo,
            BannerUrl = photo,
            Description = GetString(first, "description"),
            MonthlyListeners = monthlyListeners,
        };
    }

    public async Task<IReadOnlyList<VkAudioAlbum>> GetArtistAlbumsAsync(
        long artistId,
        CancellationToken cancellationToken = default)
    {
        if (artistId <= 0)
        {
            return Array.Empty<VkAudioAlbum>();
        }

        using var doc = await GetJsonAsync(
                $"/artists/{artistId}/direct-albums",
                cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioAlbum>();
        }

        var root = Unwrap(doc.RootElement);
        var albums = TryProperty(root, "albums");
        if (albums is null || albums.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioAlbum>();
        }

        var result = new List<VkAudioAlbum>();
        foreach (var item in albums.Value.EnumerateArray())
        {
            var albumId = GetLong(item, "id");
            if (albumId <= 0)
            {
                continue;
            }

            var cover = NormalizeCover(
                FirstNonEmpty(GetString(item, "coverUri"), GetString(item, "ogImage")));
            result.Add(new VkAudioAlbum
            {
                Id = albumId,
                OwnerId = artistId,
                Title = GetString(item, "title") ?? "Альбом",
                Thumb = cover is null ? null : new VkAudioThumb { Photo600 = cover },
            });
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetArtistTracksAsync(
        long artistId,
        int count = 50,
        CancellationToken cancellationToken = default)
    {
        if (artistId <= 0)
        {
            return Array.Empty<VkAudioTrack>();
        }

        using var doc = await GetJsonAsync(
                $"/artists/{artistId}/tracks?page=0&page-size={Math.Clamp(count, 1, 100)}",
                cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var root = Unwrap(doc.RootElement);
        var tracks = TryProperty(root, "tracks");
        if (tracks is null || tracks.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var list = new List<VkAudioTrack>();
        var ids = new List<long>();
        foreach (var item in tracks.Value.EnumerateArray())
        {
            if (!string.IsNullOrWhiteSpace(GetString(item, "title")))
            {
                var track = TryParseTrack(item, UserId);
                if (track is not null)
                {
                    list.Add(track);
                }
            }
            else
            {
                var id = GetLong(item, "id");
                if (id > 0)
                {
                    ids.Add(id);
                }
            }
        }

        if (ids.Count > 0)
        {
            list.AddRange(await LoadTracksAsync(ids, cancellationToken).ConfigureAwait(false));
        }

        return list;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> SearchAsync(
        string query,
        int count = 50,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<VkAudioTrack>();
        }

        var url = "/search?text=" + Uri.EscapeDataString(query.Trim())
                  + "&nocorrect=false&type=track&page=0&playlist-in-best=true";
        using var doc = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var root = Unwrap(doc.RootElement);
        var tracks = TryProperty(root, "tracks");
        if (tracks is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var results = TryProperty(tracks.Value, "results");
        if (results is null || results.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var list = new List<VkAudioTrack>();
        foreach (var item in results.Value.EnumerateArray())
        {
            var track = TryParseTrack(item, UserId);
            if (track is not null)
            {
                list.Add(track);
            }

            if (list.Count >= count)
            {
                break;
            }
        }

        return list;
    }

    public async Task<YandexLyricsResult> GetLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        if (track.Id <= 0)
        {
            return new YandexLyricsResult(null, false);
        }

        var hasPlus = HasPlus;

        // База FkCensor необязательна: запускаем загрузку параллельно, чтобы
        // официальный LRC не ждал её и караоке открывалось быстрее.
        var censorLoad = CensorBypassService.EnsureLoadedAsync(cancellationToken);

        Task<ExternalLyricsResult>? externalTask = null;
        Task<ExternalLyricsResult> GetExternalAsync()
        {
            if (externalTask is null)
            {
                externalTask = ExternalLyricsService.GetLyricsAsync(
                    track.DisplayArtist,
                    track.DisplayTitle,
                    track.Duration,
                    CancellationToken.None);
            }

            return externalTask;
        }

        // Без Плюса внешние базы ищутся сразу, параллельно с официальным
        // запросом и FkCensor, чтобы к моменту решения текст уже был готов.
        if (hasPlus != true)
        {
            _ = GetExternalAsync();
        }

        // Официальный LRC пробуем, только если Плюс есть или статус ещё
        // неизвестен. Без Плюса Яндекс всё равно вернёт заглушку, поэтому
        // не тратим на неё время.
        string? officialLrc = null;
        if (hasPlus != false)
        {
            try
            {
                using var lrcCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lrcCts.CancelAfter(TimeSpan.FromSeconds(7));
                officialLrc = await RequestLyricsAsync(track.Id, "LRC", lrcCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Официальный LRC не успел — не задерживаем караоке.
                officialLrc = null;
            }
        }
        officialLrc = string.IsNullOrWhiteSpace(officialLrc)
            ? null
            : TextEncodingRepair.Repair(officialLrc);
        if (officialLrc is not null && IsPlusStub(officialLrc))
        {
            // Без Яндекс Плюса сервер отдаёт не текст, а заглушку с просьбой
            // оформить подписку. Не считаем её текстом песни.
            officialLrc = null;
        }

        var officialSynced = officialLrc is not null && IsSyncedLyrics(officialLrc);

        try
        {
            // Ждём базу не дольше 2 секунд: если она ещё грузится, не
            // задерживаем караоке, но даём шанс определить цензуру.
            var censorWait = TimeSpan.FromSeconds(2);
            await censorLoad
                .WaitAsync(censorWait, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // База не успела — используем официальный текст.
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // База недоступна — используем официальный текст.
        }

        string? uncensored = null;
        var uncensoredSynced = false;
        var uncensoredUrl = CensorBypassService.GetLyricsUrl(track.Id);
        if (!string.IsNullOrWhiteSpace(uncensoredUrl))
        {
            try
            {
                using var textCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                textCts.CancelAfter(TimeSpan.FromSeconds(3));
                var raw = await Http.GetStringAsync(uncensoredUrl, textCts.Token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var repaired = TextEncodingRepair.Repair(raw);
                    if (repaired.Length >= 10
                        && !repaired.Contains("404: Not Found", StringComparison.OrdinalIgnoreCase)
                        && !IsPlusStub(repaired)
                        && !repaired.Contains("<html", StringComparison.OrdinalIgnoreCase)
                        && !repaired.Contains("<!doctype", StringComparison.OrdinalIgnoreCase))
                    {
                        uncensored = repaired;
                        uncensoredSynced = IsSyncedLyrics(uncensored);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // FkCensor не успел — используем официальный/внешний текст.
            }
            catch (Exception)
            {
                // Падаем обратно на официальный текст.
            }
        }

        var censored = CensorBypassService.IsCensored(track.Id);

        string? officialText = null;
        var officialTextTried = false;
        async Task<string?> GetOfficialTextAsync()
        {
            if (officialTextTried)
            {
                return officialText;
            }

            officialTextTried = true;
            if (hasPlus == false)
            {
                // Без Плюса TEXT — такая же заглушка, не тратим запрос.
                return null;
            }

            var text = await RequestLyricsAsync(track.Id, "TEXT", cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                text = TextEncodingRepair.Repair(text);
                if (IsPlusStub(text))
                {
                    text = null;
                }
            }

            officialText = string.IsNullOrWhiteSpace(text) ? null : text;
            return officialText;
        }

        if (censored)
        {
            // 1. Нецензурированный синхронизированный FkCensor.
            if (uncensored is not null && uncensoredSynced)
            {
                return new YandexLyricsResult(uncensored, true);
            }

            // 2. Официальный синхронизированный текст (с Плюсом).
            if (officialSynced)
            {
                return new YandexLyricsResult(officialLrc!, true);
            }

            // 3. Внешний синхронизированный текст.
            var syncedExternal = await GetExternalAsync()
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (syncedExternal.Synced && syncedExternal.Text is not null)
            {
                return new YandexLyricsResult(syncedExternal.Text, true);
            }

            // 4. Обычный нецензурированный текст FkCensor.
            if (uncensored is not null)
            {
                return new YandexLyricsResult(uncensored, false);
            }

            // 5. Официальный обычный текст, затем внешний обычный.
            var text = await GetOfficialTextAsync().ConfigureAwait(false);
            if (text is not null)
            {
                return new YandexLyricsResult(text, IsSyncedLyrics(text));
            }

            if (syncedExternal.Text is not null)
            {
                return new YandexLyricsResult(syncedExternal.Text, syncedExternal.Synced);
            }
        }
        else
        {
            if (officialSynced)
            {
                return new YandexLyricsResult(officialLrc!, true);
            }

            // Внешняя синхронизация важнее обычного официального LRC:
            // караоке должно открываться, даже если у Яндекса только
            // обычный текст без таймкодов.
            var externalResult = await GetExternalAsync()
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (externalResult.Synced && externalResult.Text is not null)
            {
                return new YandexLyricsResult(externalResult.Text, true);
            }

            if (officialLrc is not null)
            {
                return new YandexLyricsResult(officialLrc, false);
            }

            var text = await GetOfficialTextAsync().ConfigureAwait(false);
            if (text is not null)
            {
                return new YandexLyricsResult(text, IsSyncedLyrics(text));
            }

            if (externalResult.Text is not null)
            {
                return new YandexLyricsResult(externalResult.Text, externalResult.Synced);
            }

            if (uncensoredSynced && uncensored is not null)
            {
                return new YandexLyricsResult(uncensored, true);
            }

            if (uncensored is not null)
            {
                return new YandexLyricsResult(uncensored, false);
            }
        }

        return new YandexLyricsResult(null, false);
    }

    /// <summary>
    /// Без Яндекс Плюса официальный endpoint вместо текста возвращает
    /// короткую заглушку с просьбой оформить подписку.
    /// </summary>
    private static bool IsPlusStub(string text)
    {
        var normalized = text.ToLowerInvariant();
        if (normalized.Contains("подключите подписку")
            || normalized.Contains("доступно с подпиской")
            || normalized.Contains("available with plus")
            || normalized.Contains("subscribe to plus"))
        {
            return true;
        }

        // Обобщённый вариант заглушки: короткий текст, где одновременно
        // упоминаются подписка и текст/Плюс.
        if (text.Length < 500
            && normalized.Contains("подписк")
            && (normalized.Contains("текст") || normalized.Contains("плюс")))
        {
            return true;
        }

        return text.Length < 400 && text.Contains("[59:59.59]", StringComparison.Ordinal);
    }

    private static bool IsSyncedLyrics(string text)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(
            text,
            @"\[\d{1,2}:\d{2}(?:[.:]\d{1,3})?\]");
        // Одного случайного таймкода недостаточно, чтобы считать текст
        // синхронизированным: караоке требует хотя бы пару строк.
        return matches.Count >= 2;
    }

    private async Task<string?> RequestLyricsAsync(
        long trackId,
        string format,
        CancellationToken cancellationToken)
    {
        try
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var message = trackId.ToString(CultureInfo.InvariantCulture)
                          + timestamp.ToString(CultureInfo.InvariantCulture);
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("p93jhgh689SBReK6ghtw62"));
            var sign = Convert.ToBase64String(
                hmac.ComputeHash(Encoding.UTF8.GetBytes(message)));
            var url = BaseUrl
                      + "/tracks/" + trackId.ToString(CultureInfo.InvariantCulture)
                      + "/lyrics?format=" + format
                      + "&timeStamp=" + timestamp.ToString(CultureInfo.InvariantCulture)
                      + "&sign=" + Uri.EscapeDataString(sign);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", _token);
            // Подпись lyrics-запроса привязана к клиенту Android. Любое другое
            // значение заголовка даёт 403 Invalid Sign даже при верной подписи.
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd(LyricsClient);
            request.Headers.TryAddWithoutValidation("X-Yandex-Music-Client", LyricsClient);
            using var response = await Http.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = Unwrap(doc.RootElement);
            var direct = GetString(root, "lyrics");
            var downloadUrl = FirstNonEmpty(
                GetString(root, "downloadUrl"),
                GetString(root, "download_url"));
            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                return direct;
            }

            if (!downloadUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                downloadUrl = "https://" + downloadUrl.TrimStart('/');
            }

            using var lyricsResponse = await Http.GetAsync(downloadUrl, cancellationToken)
                .ConfigureAwait(false);
            if (!lyricsResponse.IsSuccessStatusCode)
            {
                return direct;
            }

            return await lyricsResponse.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<string?> ResolveStreamUrlAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        if (track.Id <= 0)
        {
            return null;
        }

        var url = $"/tracks/{track.Id.ToString(CultureInfo.InvariantCulture)}/download-info";
        using var doc = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (doc is null)
        {
            return null;
        }

        var root = Unwrap(doc.RootElement);
        if (root.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? downloadInfoUrl = null;
        var bestBitrate = -1L;
        foreach (var item in root.EnumerateArray())
        {
            var codec = GetString(item, "codec");
            var bitrate = GetLong(item, "bitrate");
            var candidate = GetString(item, "downloadInfoUrl");
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var score = (string.Equals(codec, "mp3", StringComparison.OrdinalIgnoreCase) ? 1_000_000 : 0)
                        + bitrate;
            if (score > bestBitrate)
            {
                bestBitrate = score;
                downloadInfoUrl = candidate;
            }
        }

        if (string.IsNullOrWhiteSpace(downloadInfoUrl))
        {
            return null;
        }

        var xml = await Http.GetStringAsync(downloadInfoUrl, cancellationToken).ConfigureAwait(false);
        XDocument info;
        try
        {
            info = XDocument.Parse(xml);
        }
        catch (Exception)
        {
            return null;
        }

        var host = info.Root?.Element("host")?.Value;
        var path = info.Root?.Element("path")?.Value;
        var ts = info.Root?.Element("ts")?.Value;
        var signature = info.Root?.Element("s")?.Value;
        if (string.IsNullOrWhiteSpace(host)
            || string.IsNullOrWhiteSpace(path)
            || string.IsNullOrWhiteSpace(ts)
            || string.IsNullOrWhiteSpace(signature))
        {
            return null;
        }

        var payload = Mp3Salt + path![1..] + signature;
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(payload));
        var sign = Convert.ToHexString(hash).ToLowerInvariant();
        return $"https://{host}/get-mp3/{sign}/{ts}{path}";
    }

    public Task<bool> LikeAsync(VkAudioTrack track, CancellationToken cancellationToken = default) =>
        LikeActionAsync(track, remove: false, cancellationToken);

    public Task<bool> UnlikeAsync(VkAudioTrack track, CancellationToken cancellationToken = default) =>
        LikeActionAsync(track, remove: true, cancellationToken);

    public async Task<VkPlaylist?> CreatePlaylistAsync(
        string title,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["title"] = title.Trim(),
            ["visibility"] = "private",
        });
        using var response = await SendAsync(
                HttpMethod.Post,
                $"/users/{UserId}/playlists/create",
                content,
                cancellationToken)
            .ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = Unwrap(doc.RootElement);
        var kind = GetLong(root, "kind");
        if (kind <= 0)
        {
            return null;
        }

        var playlist = new VkPlaylist
        {
            Id = kind,
            OwnerId = UserId,
            AuthorId = UserId,
            Title = FirstNonEmpty(GetString(root, "title"), title),
            Count = (int)GetLong(root, "trackCount"),
            Revision = (int)GetLong(root, "revision"),
            IsOwn = true,
        };
        return playlist;
    }

    public async Task<bool> AddToPlaylistAsync(
        VkPlaylist playlist,
        IReadOnlyList<VkAudioTrack> tracks,
        CancellationToken cancellationToken = default)
    {
        var items = tracks
            .Where(track => track.Id > 0 && track.Album?.Id > 0)
            .Select(track => new
            {
                id = track.Id,
                albumId = track.Album!.Id,
            })
            .ToList();
        if (items.Count == 0)
        {
            return false;
        }

        var revision = playlist.Revision;
        if (revision <= 0)
        {
            revision = await GetPlaylistRevisionAsync(playlist, cancellationToken).ConfigureAwait(false);
        }

        var diff = JsonSerializer.Serialize(new[]
        {
            new
            {
                op = "insert",
                at = Math.Max(0, playlist.Count),
                tracks = items,
            },
        });
        var ok = await ChangePlaylistAsync(playlist, revision, diff, cancellationToken)
            .ConfigureAwait(false);
        if (ok)
        {
            playlist.Count += items.Count;
        }

        return ok;
    }

    public async Task<bool> RemoveFromPlaylistAsync(
        VkPlaylist playlist,
        IReadOnlyList<VkAudioTrack> tracks,
        CancellationToken cancellationToken = default)
    {
        var current = await GetPlaylistTracksAsync(playlist, cancellationToken).ConfigureAwait(false);
        var removeKeys = new HashSet<string>(
            tracks.Select(track => track.Key),
            StringComparer.OrdinalIgnoreCase);
        var indexes = current
            .Select((track, index) => (track, index))
            .Where(pair => removeKeys.Contains(pair.track.Key))
            .Select(pair => pair.index)
            .OrderByDescending(index => index)
            .ToList();
        if (indexes.Count == 0)
        {
            return false;
        }

        var revision = playlist.Revision;
        if (revision <= 0)
        {
            revision = await GetPlaylistRevisionAsync(playlist, cancellationToken).ConfigureAwait(false);
        }

        var operations = indexes.Select(index => new
        {
            op = "delete",
            from = index,
            to = index + 1,
        }).ToList();
        var ok = await ChangePlaylistAsync(
                playlist,
                revision,
                JsonSerializer.Serialize(operations),
                cancellationToken)
            .ConfigureAwait(false);
        if (ok)
        {
            playlist.Count = Math.Max(0, playlist.Count - indexes.Count);
        }

        return ok;
    }

    public async Task<bool> RenamePlaylistAsync(
        VkPlaylist playlist,
        string title,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["value"] = title.Trim(),
        });
        using var response = await SendAsync(
                HttpMethod.Post,
                $"/users/{UserId}/playlists/{playlist.Id}/name",
                content,
                cancellationToken)
            .ConfigureAwait(false);
        return response is not null && response.IsSuccessStatusCode;
    }

    public async Task<bool> DeletePlaylistAsync(
        VkPlaylist playlist,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendAsync(
                    HttpMethod.Delete,
                    $"/users/{UserId}/playlists/{playlist.Id}",
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            return response is not null && response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<int> GetPlaylistRevisionAsync(
        VkPlaylist playlist,
        CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(
                $"/users/{playlist.OwnerId}/playlists/{playlist.Id}",
                cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Math.Max(1, playlist.Revision);
        }

        var root = Unwrap(doc.RootElement);
        return (int)GetLong(root, "revision");
    }

    private async Task<bool> ChangePlaylistAsync(
        VkPlaylist playlist,
        int revision,
        string diff,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["kind"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
            ["revision"] = revision.ToString(CultureInfo.InvariantCulture),
            ["diff"] = diff,
        });
        using var response = await SendAsync(
                HttpMethod.Post,
                $"/users/{UserId}/playlists/{playlist.Id}/change",
                content,
                cancellationToken)
            .ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
        {
            return false;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = Unwrap(doc.RootElement);
        var newRevision = (int)GetLong(root, "revision");
        if (newRevision > 0)
        {
            playlist.Revision = newRevision;
        }

        return true;
    }

    private async Task<bool> LikeActionAsync(
        VkAudioTrack track,
        bool remove,
        CancellationToken cancellationToken)
    {
        if (track.Id <= 0)
        {
            return false;
        }

        var action = remove ? "remove" : "add";
        var path = $"/users/{UserId}/likes/tracks/{action}";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            [remove ? "track-ids" : "track-id"] = track.Id.ToString(CultureInfo.InvariantCulture),
        });

        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken)
            .ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
        {
            return false;
        }

        _likedIds = null;
        return true;
    }

    private async Task<List<long>> LoadLikedIdsAsync(CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync($"/users/{UserId}/likes/tracks", cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return new List<long>();
        }

        var root = Unwrap(doc.RootElement);
        JsonElement tracks = default;
        var library = TryProperty(root, "library");
        var directTracks = TryProperty(root, "tracks");
        if (library is not null)
        {
            var libraryTracks = TryProperty(library.Value, "tracks");
            if (libraryTracks is not null)
            {
                tracks = libraryTracks.Value;
            }
        }

        if (tracks.ValueKind != JsonValueKind.Array && directTracks is not null)
        {
            tracks = directTracks.Value;
        }

        if (tracks.ValueKind != JsonValueKind.Array)
        {
            return new List<long>();
        }

        var ids = new List<long>();
        foreach (var item in tracks.EnumerateArray())
        {
            var id = GetLong(item, "id");
            if (id > 0)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadTracksAsync(
        IReadOnlyList<long> ids,
        CancellationToken cancellationToken)
    {
        var result = new List<VkAudioTrack>();
        foreach (var chunk in ids.Chunk(100))
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["track-ids"] = string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture))),
            });

            using var response = await SendAsync(HttpMethod.Post, "/tracks", content, cancellationToken)
                .ConfigureAwait(false);
            if (response is null || !response.IsSuccessStatusCode)
            {
                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var root = Unwrap(doc.RootElement);
            if (root.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in root.EnumerateArray())
            {
                var track = TryParseTrack(item, UserId);
                if (track is not null)
                {
                    result.Add(track);
                }
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetChartAsync(
        CancellationToken cancellationToken = default)
    {
        using var doc = await GetJsonAsync("/landing3/chart", cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var root = Unwrap(doc.RootElement);
        var chart = TryProperty(root, "chart");
        var tracks = chart is null ? null : TryProperty(chart.Value, "tracks");
        if (tracks is null || tracks.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var result = new List<VkAudioTrack>();
        foreach (var item in tracks.Value.EnumerateArray())
        {
            var track = TryParseTrack(item, UserId);
            if (track is not null)
            {
                result.Add(track);
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetAlbumTracksAsync(
        VkAudioAlbum album,
        CancellationToken cancellationToken = default)
    {
        if (album.Id <= 0)
        {
            return Array.Empty<VkAudioTrack>();
        }

        using var doc = await GetJsonAsync(
                $"/albums/{album.Id}/with-tracks",
                cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var root = Unwrap(doc.RootElement);
        var result = new List<VkAudioTrack>();
        var volumes = TryProperty(root, "volumes");
        if (volumes is null || volumes.Value.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var volume in volumes.Value.EnumerateArray())
        {
            if (volume.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in volume.EnumerateArray())
            {
                var track = TryParseTrack(item, UserId);
                if (track is not null)
                {
                    result.Add(track);
                }
            }
        }

        // Возвращаем треки, удалённые из альбома цензурой, если API отдаёт их по ID.
        var known = result.Select(track => track.Id).ToHashSet();
        foreach (var id in CensorBypassService.GetAlbumTrackIds(album.Id))
        {
            if (known.Contains(id))
            {
                continue;
            }

            try
            {
                var track = await GetTrackByIdAsync(id, cancellationToken).ConfigureAwait(false);
                if (track is not null)
                {
                    result.Add(track);
                }
            }
            catch (Exception)
            {
                // Удалённый трек мог не сохраниться на сервере.
            }
        }

        // У некоторых скрытых/цензурированных треков API не отдаёт
        // собственную обложку — подставляем обложку альбома.
        if (album.Thumb is not null)
        {
            foreach (var track in result)
            {
                if (!string.IsNullOrWhiteSpace(track.ThumbUrl))
                {
                    continue;
                }

                track.Album ??= new VkAudioAlbum
                {
                    Title = album.Title,
                };
                if (track.Album.Id == 0)
                {
                    track.Album.Id = album.Id;
                }

                if (track.Album.OwnerId == 0)
                {
                    track.Album.OwnerId = album.OwnerId;
                }

                track.Album.Thumb = album.Thumb;
            }
        }

        return result;
    }

    public async Task<VkAudioTrack?> GetTrackByIdAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        using var doc = await GetJsonAsync($"/tracks/{id}", cancellationToken).ConfigureAwait(false);
        if (doc is null)
        {
            return null;
        }

        var root = Unwrap(doc.RootElement);
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
        {
            return TryParseTrack(root[0], UserId);
        }

        return TryParseTrack(root, UserId);
    }

    public Task<IReadOnlyList<VkAudioTrack>> GetTracksByIdsAsync(
        IReadOnlyList<long> ids,
        CancellationToken cancellationToken = default) =>
        LoadTracksAsync(ids, cancellationToken);

    private static VkAudioTrack? TryParseTrack(JsonElement element, long ownerId)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var outerExplicit = IsExplicitContent(element);
        if (element.TryGetProperty("track", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            element = nested;
        }

        var id = GetLong(element, "id");
        if (id <= 0)
        {
            return null;
        }

        var artists = new List<string>();
        if (element.TryGetProperty("artists", out var artistsElement)
            && artistsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var artist in artistsElement.EnumerateArray())
            {
                var name = GetString(artist, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    artists.Add(name!);
                }
            }
        }

        string? albumTitle = null;
        long albumId = 0;
        string? coverUri = GetString(element, "coverUri");
        if (element.TryGetProperty("albums", out var albumsElement)
            && albumsElement.ValueKind == JsonValueKind.Array
            && albumsElement.GetArrayLength() > 0)
        {
            var album = albumsElement[0];
            albumId = GetLong(album, "id");
            albumTitle = GetString(album, "title");
            coverUri ??= GetString(album, "coverUri");
        }

        var durationMs = GetLong(element, "durationMs");
        var track = new VkAudioTrack
        {
            Id = id,
            OwnerId = ownerId,
            Title = FirstNonEmpty(GetString(element, "title"), "Без названия"),
            Artist = string.Join(", ", artists),
            Duration = (int)Math.Max(0, (durationMs + 500) / 1000),
            Service = "yandex",
            Album = new VkAudioAlbum
            {
                Id = albumId,
                Title = albumTitle ?? string.Empty,
                OwnerId = ownerId,
                Thumb = string.IsNullOrWhiteSpace(coverUri)
                    ? null
                    : new VkAudioThumb { Photo600 = NormalizeCover(coverUri) },
            },
            HasLyrics = GetBool(element, "lyricsAvailable"),
            IsExplicit = outerExplicit || IsExplicitContent(element),
        };

        var lyricsInfo = TryProperty(element, "lyricsInfo");
        if (lyricsInfo is not null
            && lyricsInfo.Value.ValueKind == JsonValueKind.Object)
        {
            track.HasLyrics = track.HasLyrics
                              || GetBool(lyricsInfo.Value, "hasLyrics")
                              || GetBool(lyricsInfo.Value, "hasAvailableTextLyrics");
            track.HasSyncedLyrics =
                GetBool(lyricsInfo.Value, "hasAvailableSyncLyrics")
                || GetBool(lyricsInfo.Value, "hasSyncLyrics");
        }

        var replacement = CensorBypassService.GetTrackOverride(id);
        track.IsCensored = CensorBypassService.IsCensored(id)
                           || CensorBypassService.LooksCensored(track.Title, albumTitle);
        if (CensorBypassService.GetLyricsUrl(id) is not null)
        {
            track.HasLyrics = true;
        }

        if (replacement is not null)
        {
            if (!string.IsNullOrWhiteSpace(replacement.Title))
            {
                track.Title = replacement.Title;
            }

            if (!string.IsNullOrWhiteSpace(replacement.Artists))
            {
                track.Artist = replacement.Artists;
            }

            if (!string.IsNullOrWhiteSpace(replacement.CoverUri))
            {
                track.Album.Thumb = new VkAudioThumb
                {
                    Photo600 = NormalizeCover(replacement.CoverUri),
                };
            }
        }

        return track;
    }

    private static string? NormalizeCover(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return null;
        }

        var url = uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? uri
            : "https://" + uri.TrimStart('/');
        return url.Replace("%%", "400x400");
    }

    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken)
            .ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage?> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", _token);
        request.Headers.TryAddWithoutValidation("X-Yandex-Music-Client", "ZOC/1.0");
        request.Content = content;

        try
        {
            var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                return null;
            }

            return response;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static JsonElement Unwrap(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("result", out var result))
        {
            return result;
        }

        return root;
    }

    private static JsonElement? TryProperty(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value))
        {
            return value;
        }

        return null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.ToString(),
                _ => null,
            };
        }

        return null;
    }

    private static long GetLong(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static bool IsExplicitContent(JsonElement element)
    {
        if (GetBool(element, "explicit"))
        {
            return true;
        }

        var warning = GetString(element, "contentWarning");
        if (!string.IsNullOrWhiteSpace(warning)
            && (string.Equals(warning, "explicit", StringComparison.OrdinalIgnoreCase)
                || string.Equals(warning, "adult", StringComparison.OrdinalIgnoreCase)
                || string.Equals(warning, "18+", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (element.TryGetProperty("disclaimers", out var disclaimers)
            && disclaimers.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in disclaimers.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && string.Equals(
                        item.GetString(),
                        "explicit",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool GetBool(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value))
        {
            return value.ValueKind == JsonValueKind.True
                   || (value.ValueKind == JsonValueKind.Number
                       && value.TryGetInt64(out var number)
                       && number != 0)
                   || (value.ValueKind == JsonValueKind.String
                       && (bool.TryParse(value.GetString(), out var parsed) && parsed
                           || string.Equals(value.GetString(), "1", StringComparison.Ordinal)));
        }

        return false;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
}
