using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private volatile bool _unauthorized;

    /// <summary>Есть ли у аккаунта активная подписка Яндекс Плюс (null — неизвестно).</summary>
    public bool? HasPlus { get; private set; }

    public YandexMusicService(string token)
    {
        _token = token.Trim();
    }

    public string Token => _token;

    /// <summary>Сбрасывает признак отклонённого токена перед серией запросов.</summary>
    public void ResetAuthError() => _unauthorized = false;

    /// <summary>Возвращает true, если API отклонил токен (401/403), и сбрасывает признак.</summary>
    public bool ConsumeAuthError()
    {
        var value = _unauthorized;
        _unauthorized = false;
        return value;
    }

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
        ResetAuthError();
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

    public Task<IReadOnlyList<VkAudioTrack>> GetWaveTracksAsync(
        string station,
        int count = 30,
        CancellationToken cancellationToken = default) =>
        GetWaveTracksAsync(station, count, null, cancellationToken);

    public async Task<IReadOnlyList<VkAudioTrack>> GetWaveTracksAsync(
        string station,
        int count,
        Action<IReadOnlyList<VkAudioTrack>>? onPartial,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(station))
        {
            return Array.Empty<VkAudioTrack>();
        }

        var ids = new List<long>();
        var seen = new HashSet<long>();
        var tracks = new List<VkAudioTrack>();
        string? queue = null;
        for (var attempt = 0; attempt < 8 && seen.Count < count; attempt++)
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
                var trackElement = TryProperty(item, "track");
                var id = trackElement is null ? 0 : GetLong(trackElement.Value, "id");
                if (id <= 0)
                {
                    continue;
                }

                queue = id.ToString(CultureInfo.InvariantCulture);
                if (!seen.Add(id))
                {
                    continue;
                }

                added++;
                // Станция уже отдаёт полные объекты треков: не делаем лишний
                // запрос /tracks и показываем рекомендации заметно быстрее.
                var parsed = trackElement is null
                    ? null
                    : TryParseTrack(trackElement.Value, UserId);
                if (parsed is not null)
                {
                    tracks.Add(parsed);
                }
                else
                {
                    ids.Add(id);
                }

                if (seen.Count >= count)
                {
                    break;
                }
            }

            if (onPartial is not null && tracks.Count > 0)
            {
                try
                {
                    onPartial(tracks.ToList());
                }
                catch (Exception)
                {
                    // Обновление UI не должно ломать загрузку станции.
                }
            }

            if (added == 0)
            {
                break;
            }
        }

        if (ids.Count > 0)
        {
            var loaded = await LoadTracksAsync(ids, cancellationToken).ConfigureAwait(false);
            var known = tracks.Select(track => track.Id).ToHashSet();
            foreach (var track in loaded)
            {
                if (known.Add(track.Id))
                {
                    tracks.Add(track);
                }
            }
        }

        return tracks;
    }

    /// <summary>Новые релизы Яндекс Музыки: список альбомов из лендинга new-releases.</summary>
    public async Task<IReadOnlyList<VkAudioAlbum>> GetNewReleasesAsync(
        int count = 16,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(count, 1, 30);
        try
        {
            using var landing = await GetJsonAsync("/landing3/new-releases", cancellationToken)
                .ConfigureAwait(false);
            if (landing is null)
            {
                return Array.Empty<VkAudioAlbum>();
            }

            var root = Unwrap(landing.RootElement);
            var newReleases = TryProperty(root, "newReleases");
            if (newReleases is null || newReleases.Value.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<VkAudioAlbum>();
            }

            var ids = new List<long>();
            foreach (var item in newReleases.Value.EnumerateArray())
            {
                var id = item.ValueKind switch
                {
                    JsonValueKind.Number => item.TryGetInt64(out var number) ? number : 0,
                    JsonValueKind.Object => GetLong(item, "id"),
                    _ => 0,
                };
                if (id > 0 && !ids.Contains(id))
                {
                    ids.Add(id);
                }

                if (ids.Count >= limit)
                {
                    break;
                }
            }

            if (ids.Count == 0)
            {
                return Array.Empty<VkAudioAlbum>();
            }

            using var albumsDoc = await GetJsonAsync(
                    "/albums?album-ids=" + string.Join(",", ids),
                    cancellationToken)
                .ConfigureAwait(false);
            if (albumsDoc is null)
            {
                return Array.Empty<VkAudioAlbum>();
            }

            var albumsRoot = Unwrap(albumsDoc.RootElement);
            if (albumsRoot.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<VkAudioAlbum>();
            }

            var order = new Dictionary<long, int>();
            for (var i = 0; i < ids.Count; i++)
            {
                order[ids[i]] = i;
            }

            var albums = new List<VkAudioAlbum>();
            foreach (var album in albumsRoot.EnumerateArray())
            {
                var id = GetLong(album, "id");
                var title = GetString(album, "title");
                if (id <= 0 || string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var cover = NormalizeCover(GetCoverUri(album));
                albums.Add(new VkAudioAlbum
                {
                    Id = id,
                    Title = title.Trim(),
                    Artist = string.Join(", ", ReadArtistNames(album)),
                    Year = (int)Math.Max(0, GetLong(album, "year")),
                    Thumb = string.IsNullOrWhiteSpace(cover)
                        ? null
                        : new VkAudioThumb { Photo600 = cover },
                });
            }

            return albums
                .OrderBy(album => order.TryGetValue(album.Id, out var index) ? index : int.MaxValue)
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<VkAudioAlbum>();
        }
    }

    /// <summary>Похожие исполнители для артиста (блок «Похоже на»).</summary>
    public async Task<IReadOnlyList<YandexSimilarArtist>> GetSimilarArtistsAsync(
        long artistId,
        int count = 12,
        CancellationToken cancellationToken = default)
    {
        if (artistId <= 0)
        {
            return Array.Empty<YandexSimilarArtist>();
        }

        var limit = Math.Clamp(count, 1, 30);
        try
        {
            using var doc = await GetJsonAsync(
                    "/artists/" + artistId.ToString(CultureInfo.InvariantCulture) + "/similar",
                    cancellationToken)
                .ConfigureAwait(false);
            if (doc is null)
            {
                return Array.Empty<YandexSimilarArtist>();
            }

            var root = Unwrap(doc.RootElement);
            var similar = TryProperty(root, "similarArtists")
                          ?? TryProperty(root, "artists");
            if (similar is null || similar.Value.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<YandexSimilarArtist>();
            }

            var result = new List<YandexSimilarArtist>();
            var seen = new HashSet<long>();
            foreach (var artist in similar.Value.EnumerateArray())
            {
                var id = GetLong(artist, "id");
                var name = GetString(artist, "name");
                if (id <= 0 || string.IsNullOrWhiteSpace(name) || !seen.Add(id))
                {
                    continue;
                }

                var subtitle = string.Empty;
                if (TryProperty(artist, "counts") is { } counts)
                {
                    var tracks = GetLong(counts, "tracks");
                    var albums = GetLong(counts, "directAlbums");
                    if (tracks > 0)
                    {
                        subtitle = tracks.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))
                                   + " " + RussianCountWord(tracks, "трек", "трека", "треков");
                    }
                    else if (albums > 0)
                    {
                        subtitle = albums.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))
                                   + " " + RussianCountWord(albums, "альбом", "альбома", "альбомов");
                    }
                }

                result.Add(new YandexSimilarArtist
                {
                    Id = id,
                    Name = name.Trim(),
                    PhotoUrl = NormalizeCover(GetCoverUri(artist)),
                    Subtitle = subtitle,
                });
                if (result.Count >= limit)
                {
                    break;
                }
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<YandexSimilarArtist>();
        }
    }

    /// <summary>Карточка исполнителя по его идентификатору (для перехода из блока «Похоже на»).</summary>
    public async Task<VkArtistInfo?> GetArtistInfoAsync(
        long artistId,
        CancellationToken cancellationToken = default)
    {
        if (artistId <= 0)
        {
            return null;
        }

        try
        {
            using var doc = await GetJsonAsync(
                    "/artists/" + artistId.ToString(CultureInfo.InvariantCulture),
                    cancellationToken)
                .ConfigureAwait(false);
            if (doc is null)
            {
                return null;
            }

            var root = Unwrap(doc.RootElement);
            var artist = TryProperty(root, "artist") ?? root;
            if (artist.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var id = GetLong(artist, "id");
            var name = GetString(artist, "name");
            if (id <= 0 || string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var photo = NormalizeCover(GetCoverUri(artist));
            var monthlyListeners = 0L;
            if (TryProperty(artist, "stats") is { } stats)
            {
                monthlyListeners = GetLong(stats, "lastMonthListeners");
                if (monthlyListeners <= 0)
                {
                    monthlyListeners = GetLong(stats, "listeners");
                }
            }

            return new VkArtistInfo
            {
                Id = id.ToString(CultureInfo.InvariantCulture),
                Name = name.Trim(),
                PhotoUrl = photo,
                BannerUrl = photo,
                Description = GetString(artist, "description"),
                MonthlyListeners = monthlyListeners,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Быстрый поиск ID исполнителя по имени (без запроса карточки и статистики).</summary>
    public async Task<string?> FindArtistIdAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        try
        {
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

            var id = GetLong(results.Value[0], "id");
            return id > 0 ? id.ToString(CultureInfo.InvariantCulture) : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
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
        CancellationToken cancellationToken = default,
        bool throwOnFailure = false)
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
            if (throwOnFailure)
            {
                throw new InvalidOperationException(
                    "Яндекс Музыка не ответила на поисковый запрос. Проверьте интернет и попробуйте ещё раз.");
            }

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
        var started = Environment.TickCount64;
        const int SyncBudgetMs = 1800;

        // Все источники стартуют сразу и параллельно: официальные LRC/TEXT,
        // внешние базы и текст без цензуры. Ожидание базы FkCensor больше не
        // блокирует уже готовые официальный и внешние результаты.
        var censorTask = CensorBypassService.EnsureLoadedAsync(cancellationToken);
        var externalTask = ExternalLyricsService.GetLyricsAsync(
            track.DisplayArtist,
            track.DisplayTitle,
            track.Duration,
            cancellationToken);
        var officialLrcTask = hasPlus != false
            ? TryRequestLyricsTextAsync(track.Id, "LRC", 1400, cancellationToken)
            : Task.FromResult<string?>(null);
        var officialTextTask = hasPlus != false
            ? TryRequestLyricsTextAsync(track.Id, "TEXT", 1400, cancellationToken)
            : Task.FromResult<string?>(null);
        var uncensoredTask = FetchUncensoredWhenReadyAsync(censorTask, track.Id, cancellationToken);

        var pending = new List<(Task Task, string Kind)>
        {
            (officialLrcTask, "official"),
            (officialTextTask, "officialText"),
            (uncensoredTask, "uncensored"),
            (externalTask, "external"),
        };
        string? bestPlain = null;
        string? bestSynced = null;

        bool Consume(Task completed)
        {
            var index = pending.FindIndex(item => ReferenceEquals(item.Task, completed));
            if (index < 0)
            {
                return false;
            }

            var kind = pending[index].Kind;
            pending.RemoveAt(index);
            try
            {
                if (kind is "official" or "officialText" or "uncensored")
                {
                    var text = kind switch
                    {
                        "official" => officialLrcTask.GetAwaiter().GetResult(),
                        "officialText" => officialTextTask.GetAwaiter().GetResult(),
                        _ => uncensoredTask.GetAwaiter().GetResult(),
                    };
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (IsSyncedLyrics(text))
                        {
                            bestSynced = text;
                            return true;
                        }

                        bestPlain ??= text;
                    }
                }
                else
                {
                    var result = externalTask.GetAwaiter().GetResult();
                    if (!string.IsNullOrWhiteSpace(result.Text))
                    {
                        if (result.Synced)
                        {
                            bestSynced = result.Text;
                            return true;
                        }

                        bestPlain ??= result.Text;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Источник не ответил — продолжаем ждать остальные.
            }

            return false;
        }

        while (pending.Count > 0)
        {
            var elapsed = Environment.TickCount64 - started;
            if (elapsed >= SyncBudgetMs)
            {
                break;
            }

            var completed = await Task.WhenAny(
                    pending.Select(item => item.Task).Cast<Task>()
                        .Append(Task.Delay((int)(SyncBudgetMs - elapsed), CancellationToken.None)))
                .ConfigureAwait(false);
            var known = pending.Any(item => ReferenceEquals(item.Task, completed));
            if (!known)
            {
                break;
            }

            if (Consume(completed))
            {
                return new YandexLyricsResult(bestSynced, true);
            }
        }

        if (bestSynced is not null)
        {
            return new YandexLyricsResult(bestSynced, true);
        }

        if (bestPlain is null && pending.Count > 0)
        {
            var completed = await Task.WhenAny(
                    pending.Select(item => item.Task).Cast<Task>()
                        .Append(Task.Delay(300, CancellationToken.None)))
                .ConfigureAwait(false);
            if (Consume(completed))
            {
                return new YandexLyricsResult(bestSynced, true);
            }
        }

        if (bestPlain is not null)
        {
            return new YandexLyricsResult(bestPlain, IsSyncedLyrics(bestPlain));
        }

        return new YandexLyricsResult(null, false);
    }

    private static async Task<string?> FetchUncensoredWhenReadyAsync(
        Task censorTask,
        long trackId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (CensorBypassService.GetLyricsUrl(trackId) is null)
            {
                await Task.WhenAny(censorTask, Task.Delay(1100, CancellationToken.None))
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // База недоступна — работаем без неё.
        }

        var url = CensorBypassService.GetLyricsUrl(trackId);
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        return await TryFetchUncensoredLyricsAsync(url!, 900, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string?> TryRequestLyricsTextAsync(
        long trackId,
        string format,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            var text = await RequestLyricsAsync(trackId, format, timeout.Token)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            text = TextEncodingRepair.Repair(text);
            return IsPlusStub(text) ? null : text;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<string?> TryFetchUncensoredLyricsAsync(
        string url,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            var raw = await Http.GetStringAsync(url, timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var repaired = TextEncodingRepair.Repair(raw);
            if (repaired.Length < 10
                || repaired.Contains("404: Not Found", StringComparison.OrdinalIgnoreCase)
                || IsPlusStub(repaired)
                || repaired.Contains("<html", StringComparison.OrdinalIgnoreCase)
                || repaired.Contains("<!doctype", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return repaired;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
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
                    HttpMethod.Post,
                    $"/users/{UserId}/playlists/{playlist.Id}/delete",
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            return response is not null;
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
        var chunks = ids.Chunk(100).ToList();
        if (chunks.Count == 0)
        {
            return Array.Empty<VkAudioTrack>();
        }

        if (chunks.Count == 1)
        {
            return await LoadTracksChunkAsync(chunks[0], cancellationToken).ConfigureAwait(false);
        }

        // Несколько пачек /tracks загружаем параллельно (до 4 одновременно):
        // большие списки любимых и плейлистов открываются в разы быстрее.
        var results = new List<VkAudioTrack>?[chunks.Count];
        using var gate = new SemaphoreSlim(4);
        var tasks = chunks.Select(async (chunk, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await LoadTracksChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                results[index] = new List<VkAudioTrack>();
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var result = new List<VkAudioTrack>();
        foreach (var chunkResult in results)
        {
            if (chunkResult is not null)
            {
                result.AddRange(chunkResult);
            }
        }

        return result;
    }

    private async Task<List<VkAudioTrack>> LoadTracksChunkAsync(
        long[] chunk,
        CancellationToken cancellationToken)
    {
        var result = new List<VkAudioTrack>();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["track-ids"] = string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture))),
        });

        using var response = await SendAsync(HttpMethod.Post, "/tracks", content, cancellationToken)
            .ConfigureAwait(false);
        if (response is null || !response.IsSuccessStatusCode)
        {
            return result;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = Unwrap(doc.RootElement);
        if (root.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in root.EnumerateArray())
        {
            var track = TryParseTrack(item, UserId);
            if (track is not null)
            {
                result.Add(track);
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioAlbum>> GetChartAlbumsAsync(
        CancellationToken cancellationToken = default)
    {
        using var doc = await GetJsonAsync("/chart/albums", cancellationToken)
            .ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkAudioAlbum>();
        }

        var root = Unwrap(doc.RootElement);
        var positions = TryProperty(root, "chartPositions");
        if (positions is null || positions.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioAlbum>();
        }

        var result = new List<VkAudioAlbum>();
        foreach (var item in positions.Value.EnumerateArray())
        {
            var album = TryProperty(item, "album");
            if (album is null || album.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = GetLong(album.Value, "id");
            var title = GetString(album.Value, "title");
            if (id <= 0 || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var artists = new List<string>();
            if (album.Value.TryGetProperty("artists", out var artistArray)
                && artistArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var artist in artistArray.EnumerateArray())
                {
                    var name = GetString(artist, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        artists.Add(name);
                    }
                }
            }

            var cover = NormalizeCover(
                FirstNonEmpty(
                    GetString(album.Value, "coverUri"),
                    GetString(album.Value, "ogImage")));
            result.Add(new VkAudioAlbum
            {
                Id = id,
                Title = title.Trim(),
                Thumb = string.IsNullOrWhiteSpace(cover)
                    ? null
                    : new VkAudioThumb { Photo600 = cover },
                Artist = string.Join(", ", artists),
                Year = (int)Math.Max(0, GetLong(album.Value, "year")),
            });
        }

        return result;
    }

    public async Task<IReadOnlyList<VkPlaylist>> SearchPlaylistsAsync(
        string query,
        int count = 10,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<VkPlaylist>();
        }

        var url = "/search?text=" + Uri.EscapeDataString(query.Trim())
                  + "&nocorrect=false&type=playlist&page=0";
        using var doc = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
        if (doc is null)
        {
            return Array.Empty<VkPlaylist>();
        }

        var root = Unwrap(doc.RootElement);
        var playlists = TryProperty(root, "playlists");
        var results = playlists is null ? null : TryProperty(playlists.Value, "results");
        if (results is null || results.Value.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkPlaylist>();
        }

        var list = new List<VkPlaylist>();
        foreach (var item in results.Value.EnumerateArray())
        {
            var owner = TryProperty(item, "owner");
            var ownerId = owner is null ? 0 : GetLong(owner.Value, "uid");
            var kind = GetLong(item, "kind");
            var title = GetString(item, "title");
            if (ownerId <= 0 || kind <= 0 || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var cover = TryProperty(item, "cover");
            var coverUri = cover is null ? null : GetString(cover.Value, "uri");
            var playlist = new VkPlaylist
            {
                Id = kind,
                OwnerId = ownerId,
                Title = title.Trim(),
                Description = GetString(item, "description"),
                Count = (int)Math.Max(0, GetLong(item, "trackCount")),
                AuthorName = owner is null ? string.Empty : GetString(owner.Value, "name") ?? string.Empty,
                Photo = string.IsNullOrWhiteSpace(coverUri)
                    ? null
                    : JsonSerializer.SerializeToElement(NormalizeCover(coverUri)),
            };
            list.Add(playlist);
            if (list.Count >= count)
            {
                break;
            }
        }

        return list;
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
        var albumYear = 0;
        var albumArtists = string.Empty;
        string? coverUri = GetString(element, "coverUri");
        if (element.TryGetProperty("albums", out var albumsElement)
            && albumsElement.ValueKind == JsonValueKind.Array
            && albumsElement.GetArrayLength() > 0)
        {
            var album = albumsElement[0];
            albumId = GetLong(album, "id");
            albumTitle = GetString(album, "title");
            coverUri ??= GetString(album, "coverUri");
            albumYear = (int)Math.Max(0, GetLong(album, "year"));
            if (album.TryGetProperty("artists", out var albumArtistsElement)
                && albumArtistsElement.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var artist in albumArtistsElement.EnumerateArray())
                {
                    var name = GetString(artist, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        names.Add(name);
                    }
                }

                albumArtists = string.Join(", ", names);
            }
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
                Artist = string.IsNullOrWhiteSpace(albumArtists)
                    ? string.Join(", ", artists)
                    : albumArtists,
                Year = albumYear,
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

    private static string? GetCoverUri(JsonElement element)
    {
        if (TryProperty(element, "cover") is { } cover && cover.ValueKind == JsonValueKind.Object)
        {
            var nested = GetString(cover, "uri");
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        return FirstNonEmpty(GetString(element, "coverUri"), GetString(element, "ogImage"));
    }

    private static List<string> ReadArtistNames(JsonElement element)
    {
        var names = new List<string>();
        if (element.TryGetProperty("artists", out var artists)
            && artists.ValueKind == JsonValueKind.Array)
        {
            foreach (var artist in artists.EnumerateArray())
            {
                var name = GetString(artist, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name!.Trim());
                }
            }
        }

        return names;
    }

    private static string RussianCountWord(long value, string one, string few, string many)
    {
        var mod100 = value % 100;
        var mod10 = value % 10;
        if (mod100 is >= 11 and <= 14)
        {
            return many;
        }

        return mod10 switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many,
        };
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
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    _unauthorized = true;
                }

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
