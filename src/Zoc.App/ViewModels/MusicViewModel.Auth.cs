using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicViewModel : ObservableObject
{
    private readonly SemaphoreSlim _transferVkSearchGate = new(1, 1);
    private DateTime _transferVkSearchStartedUtc = DateTime.MinValue;

    /// <summary>Состояние одного сеанса переноса: предохранитель и пауза после лимита VK.</summary>
    private sealed class TransferSearchSession
    {
        public bool VkUnavailable;
        public string? VkUnavailableError;
        public DateTime CooldownUntilUtc = DateTime.MinValue;
    }

    private async Task TryDeleteTransferredPlaylistAsync(
        VkPlaylist playlist,
        string targetService)
    {
        try
        {
            if (targetService == "vk")
            {
                await _service.DeletePlaylistAsync(playlist, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else if (_yandexService is not null)
            {
                await _yandexService.DeletePlaylistAsync(playlist, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Откат не критичен: пользователь увидит сообщение об ошибке.
        }
    }

    private Task<VkAudioTrack?> FindTransferMatchAsync(
        VkAudioTrack source,
        string targetService,
        CancellationToken cancellationToken) =>
        FindTransferMatchAsync(source, targetService, null, cancellationToken);

    private async Task<VkAudioTrack?> FindTransferMatchAsync(
        VkAudioTrack source,
        string targetService,
        TransferSearchSession? searchSession,
        CancellationToken cancellationToken)
    {
        var rawTitle = (source.DisplayTitle ?? string.Empty).Trim();
        var canonicalTitle = CanonicalTitle(rawTitle);
        if (rawTitle.Length == 0 && canonicalTitle.Length == 0)
        {
            return null;
        }

        var sourceArtists = TransferArtists(source);
        var primaryArtist = FirstArtistRaw(source.DisplayArtist);
        var wantedFull = TransferNormalize(canonicalTitle);
        var wantedBase = TransferNormalize(StripTitleDecorations(rawTitle));
        if (wantedFull.Length == 0)
        {
            wantedFull = wantedBase;
        }

        var queries = new List<string>();
        void AddQuery(string? value)
        {
            var query = Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();
            if (query.Length >= 3 && !queries.Contains(query, StringComparer.OrdinalIgnoreCase))
            {
                queries.Add(query);
            }
        }

        AddQuery($"{primaryArtist} {canonicalTitle}");
        AddQuery($"{source.DisplayArtist} {rawTitle}");
        AddQuery($"{primaryArtist} {rawTitle}");
        AddQuery(canonicalTitle);
        if (queries.Count == 0)
        {
            return null;
        }

        VkAudioTrack? best = null;
        var bestScore = int.MinValue;
        var bestDurationOk = false;
        for (var queryIndex = 0; queryIndex < queries.Count; queryIndex++)
        {
            var query = queries[queryIndex];
            var count = queryIndex == queries.Count - 1 ? 40 : 25;
            var results = await SearchForTransferAsync(query, targetService, count, searchSession, cancellationToken)
                .ConfigureAwait(false);
            foreach (var candidate in results)
            {
                var titleScore = TransferTitleScore(wantedFull, wantedBase, candidate);
                if (titleScore <= 0)
                {
                    continue;
                }

                var artistScore = TransferArtistScore(sourceArtists, candidate);
                if (artistScore < 25)
                {
                    // Слабый/случайный исполнитель не подходит, даже если название совпало.
                    continue;
                }

                if (titleScore < 50 && artistScore < 65)
                {
                    continue;
                }

                var sourceMarkers = TransferArrangementMarkers(source.DisplayTitle);
                var candidateMarkers = TransferArrangementMarkers(candidate.DisplayTitle);
                if (candidateMarkers.Any(marker => !sourceMarkers.Contains(marker)))
                {
                    // Ремикс/cover/live/slowed и т.п. вместо оригинала не переносим;
                    // при этом Song (Live) не должен подменяться на Song (Remix).
                    continue;
                }

                var score = titleScore + artistScore;
                var durationOk = true;
                if (source.Duration > 0 && candidate.Duration > 0)
                {
                    var difference = Math.Abs(candidate.Duration - source.Duration);
                    if (difference > 60)
                    {
                        // Слишком разная длительность — скорее другая версия/трек.
                        continue;
                    }

                    score += difference <= 2 ? 25
                        : difference <= 5 ? 18
                        : difference <= 15 ? 8
                        : difference <= 30 ? 0
                        : -35;
                    durationOk = difference <= 15;
                }

                if (candidateMarkers.Count < sourceMarkers.Count)
                {
                    score -= 10;
                }

                if (!string.IsNullOrWhiteSpace(candidate.Url))
                {
                    score += 5;
                }

                if (score < 70)
                {
                    continue;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                    bestDurationOk = durationOk;
                }
            }

            if (best is not null && bestScore >= 150 && bestDurationOk)
            {
                break;
            }
        }

        return best;
    }

    /// <summary>
    /// Поиск для переноса. VK-запросы идут строго по одному с паузой (audio.search быстро
    /// упирается в rate limit, из-за чего раньше почти все треки считались «не найденными»),
    /// а ошибки 6/9/10 повторяются с нарастающей паузой и не выдаются за «не найдено».
    /// </summary>
    private async Task<IReadOnlyList<VkAudioTrack>> SearchForTransferAsync(
        string query,
        string targetService,
        int count,
        TransferSearchSession? searchSession,
        CancellationToken cancellationToken)
    {
        if (targetService == "vk")
        {
            if (searchSession?.VkUnavailable == true)
            {
                throw new VkApiException(
                    9,
                    searchSession.VkUnavailableError
                    ?? "VK ограничил частоту поисковых запросов. Попробуйте перенести позже.");
            }

            await _transferVkSearchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (searchSession?.VkUnavailable == true)
                {
                    throw new VkApiException(
                        9,
                        searchSession.VkUnavailableError
                        ?? "VK ограничил частоту поисковых запросов. Попробуйте перенести позже.");
                }

                for (var attempt = 0; ; attempt++)
                {
                    if (searchSession is not null)
                    {
                        var cooldown = searchSession.CooldownUntilUtc - DateTime.UtcNow;
                        if (cooldown > TimeSpan.Zero)
                        {
                            await Task.Delay(cooldown, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    var elapsed = DateTime.UtcNow - _transferVkSearchStartedUtc;
                    var interval = TimeSpan.FromMilliseconds(300);
                    if (elapsed < interval)
                    {
                        await Task.Delay(interval - elapsed, cancellationToken).ConfigureAwait(false);
                    }

                    _transferVkSearchStartedUtc = DateTime.UtcNow;
                    try
                    {
                        var found = await _service.SearchAsync(query, count, 0, cancellationToken)
                            .ConfigureAwait(false);
                        await Task.Delay(60, cancellationToken).ConfigureAwait(false);
                        return found;
                    }
                    catch (VkApiException ex) when (ex.Code == 14)
                    {
                        if (searchSession is not null)
                        {
                            searchSession.VkUnavailable = true;
                            searchSession.VkUnavailableError = "VK запросил проверку капчей. Попробуйте перенести позже.";
                        }

                        throw;
                    }
                    catch (VkApiException ex) when (ex.Code is 6 or 9 or 10)
                    {
                        if (attempt >= 2)
                        {
                            const string limitError =
                                "VK ограничил частоту поисковых запросов. Попробуйте перенести позже или выбрать меньше треков.";
                            if (searchSession is not null)
                            {
                                // Предохранитель: остальные треки этого переноса сразу получат ошибку,
                                // а не будут ждать лимит каждый.
                                searchSession.VkUnavailable = true;
                                searchSession.VkUnavailableError = limitError;
                            }

                            throw new VkApiException(ex.Code, limitError);
                        }

                        var wait = TimeSpan.FromMilliseconds(1200 * (attempt + 1));
                        if (searchSession is not null)
                        {
                            searchSession.CooldownUntilUtc = DateTime.UtcNow + wait;
                        }

                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // HttpClient.Timeout: одна повторная попытка, затем предохранитель,
                        // чтобы не ждать таймаут на каждом из оставшихся треков.
                        if (attempt >= 1)
                        {
                            const string timeoutError =
                                "VK не ответил вовремя. Проверьте интернет и попробуйте перенести позже.";
                            if (searchSession is not null)
                            {
                                searchSession.VkUnavailable = true;
                                searchSession.VkUnavailableError = timeoutError;
                            }

                            throw new VkApiException(0, timeoutError);
                        }

                        var wait = TimeSpan.FromMilliseconds(900);
                        if (searchSession is not null)
                        {
                            searchSession.CooldownUntilUtc = DateTime.UtcNow + wait;
                        }

                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _transferVkSearchGate.Release();
            }
        }

        if (_yandexService is null)
        {
            return Array.Empty<VkAudioTrack>();
        }

        return await _yandexService
            .SearchAsync(query, count, cancellationToken, throwOnFailure: true)
            .ConfigureAwait(false);
    }

    private static string TransferNormalize(string? value) =>
        NormalizeMatch(value).Replace('ё', 'е');

    private static List<string> TransferArtists(VkAudioTrack track)
    {
        var result = new List<string>();
        void AddAll(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            foreach (var part in Regex.Split(
                         value,
                         @"\s*(?:,|&|;|/|(?<!\p{L})featuring(?!\p{L})|(?<!\p{L})feat\.?(?!\p{L})|(?<!\p{L})ft\.?(?!\p{L})|при\s+уч(?:астии)?\.?|\s[xх×]\s)\s*",
                         RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var normalized = TransferNormalize(part);
                if (normalized.Length == 0
                    || normalized is "unknown" or "unknownartist" or "неизвестный"
                        or "неизвестныйисполнитель" or "variousartists"
                    || result.Contains(normalized))
                {
                    continue;
                }

                result.Add(normalized);
            }
        }

        AddAll(track.DisplayArtist);
        if (track.MainArtists is { Count: > 0 })
        {
            foreach (var artist in track.MainArtists)
            {
                AddAll(artist.Name);
            }
        }

        return result;
    }

    private static string FirstArtistRaw(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return string.Empty;
        }

        var parts = Regex.Split(
            artist,
            @"\s*(?:,|&|;|/|(?<!\p{L})featuring(?!\p{L})|(?<!\p{L})feat\.?(?!\p{L})|(?<!\p{L})ft\.?(?!\p{L})|при\s+уч(?:астии)?\.?|\s[xх×]\s)\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return parts.FirstOrDefault(part => !string.IsNullOrWhiteSpace(part))?.Trim() ?? artist.Trim();
    }

    private static string StripTitleDecorations(string? value)
    {
        var text = CanonicalTitle(value ?? string.Empty);
        text = Regex.Replace(text, @"\s*[\(\[][^\)\]]*[\)\]]", " ");
        var dash = Regex.Match(text, @"^(?<main>.+?)\s+[-–—]\s+(?<tail>.+)$");
        if (dash.Success && dash.Groups["main"].Value.Trim().Length >= 2)
        {
            text = dash.Groups["main"].Value;
        }

        return text.Trim();
    }

    private static int TransferTitleScore(string wantedFull, string wantedBase, VkAudioTrack candidate)
    {
        var candidateFull = TransferNormalize(CanonicalTitle(candidate.DisplayTitle));
        var candidateBase = TransferNormalize(StripTitleDecorations(candidate.DisplayTitle));
        if (candidateFull.Length == 0)
        {
            return 0;
        }

        if (wantedFull.Length > 0 && candidateFull == wantedFull)
        {
            return 100;
        }

        if (wantedBase.Length > 0 && candidateBase.Length > 0 && candidateBase == wantedBase)
        {
            return 85;
        }

        if (wantedFull.Length >= 3 && candidateFull.Length >= 3
            && (candidateFull.Contains(wantedFull, StringComparison.Ordinal)
                || wantedFull.Contains(candidateFull, StringComparison.Ordinal)))
        {
            return 70;
        }

        if (wantedBase.Length >= 4 && candidateBase.Length >= 4
            && (candidateBase.Contains(wantedBase, StringComparison.Ordinal)
                || wantedBase.Contains(candidateBase, StringComparison.Ordinal)))
        {
            return 62;
        }

        if (wantedFull.Length >= 5 && candidateFull.Length >= 5)
        {
            var allowed = Math.Max(1, Math.Max(candidateFull.Length, wantedFull.Length) / 8);
            if (LevenshteinDistance(candidateFull, wantedFull) <= allowed)
            {
                return 55;
            }
        }

        if (wantedBase.Length >= 5 && candidateBase.Length >= 5)
        {
            var allowed = Math.Max(1, Math.Max(candidateBase.Length, wantedBase.Length) / 8);
            if (LevenshteinDistance(candidateBase, wantedBase) <= allowed)
            {
                return 50;
            }
        }

        return 0;
    }

    private static int TransferArtistScore(List<string> wanted, VkAudioTrack candidate)
    {
        if (wanted.Count == 0)
        {
            return 25;
        }

        var candidateArtists = TransferArtists(candidate);
        if (candidateArtists.Count == 0)
        {
            return 0;
        }

        var common = wanted.Count(candidateArtists.Contains);
        if (common > 0)
        {
            var score = 25 + common * 20;
            if (wanted.Contains(candidateArtists[0]))
            {
                score += 20;
            }

            if (common == wanted.Count)
            {
                score += 15;
            }

            return score;
        }

        var wantedJoined = string.Concat(wanted);
        var candidateJoined = string.Concat(candidateArtists);
        if (wantedJoined.Length >= 4 && candidateJoined.Length >= 4
            && (wantedJoined.Contains(candidateJoined, StringComparison.Ordinal)
                || candidateJoined.Contains(wantedJoined, StringComparison.Ordinal)))
        {
            // Слабое совпадение: только для сортировки, порог переноса (>=25) его не пропускает.
            return 15;
        }

        return 0;
    }

    private static readonly (string Name, string Pattern)[] TransferArrangementTerms =
    {
        ("remix", @"remix(?:ed)?"),
        ("slowed", "slowed"),
        ("reverb", "reverb"),
        ("speedup", @"speed\s*up|sped\s*up"),
        ("nightcore", "nightcore"),
        ("cover", "cover"),
        ("instrumental", "instrumental"),
        ("karaoke", "karaoke"),
        ("8d", "8d"),
        ("acoustic", "acoustic"),
        ("unplugged", "unplugged"),
        ("live", "live"),
    };

    /// <summary>
    /// Маркеры версии (remix/slowed/live/...) только из декораций названия: скобок и хвоста
    /// после тире. Обычные слова вроде «Live Forever» маркерами не считаются.
    /// </summary>
    private static HashSet<string> TransferArrangementMarkers(string? title)
    {
        var markers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = (title ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return markers;
        }

        var decorations = new System.Text.StringBuilder();
        foreach (Match match in Regex.Matches(
                     text,
                     @"[\(\[]([^\)\]]*)[\)\]]",
                     RegexOptions.CultureInvariant))
        {
            decorations.Append(' ').Append(match.Groups[1].Value);
        }

        var dash = Regex.Match(
            text,
            @"\s+[-–—]\s+(.+)$",
            RegexOptions.CultureInvariant);
        if (dash.Success)
        {
            decorations.Append(' ').Append(dash.Groups[1].Value);
        }

        var decorationText = decorations.ToString();
        if (decorationText.Length == 0)
        {
            return markers;
        }

        foreach (var (name, pattern) in TransferArrangementTerms)
        {
            if (Regex.IsMatch(
                    decorationText,
                    @"(?<!\p{L})(?:" + pattern + @")(?!\p{L})",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                markers.Add(name);
            }
        }

        return markers;
    }

    private async Task CrossLikeTrackAsync(VkAudioTrack? track)
    {
        if (track is null || !_crossLikeInFlight.Add(track.Key))
        {
            return;
        }

        try
        {
            ErrorText = string.Empty;
            var trackIsYandex = IsYandexTrack(track);
            if (trackIsYandex)
            {
                if (!IsAuthorized || _service is null)
                {
                    StatusText = "Войдите в VK, чтобы лайкать треки.";
                    return;
                }

                StatusText = "Ищу трек в VK…";
                var match = await FindTransferMatchAsync(track, "vk", CancellationToken.None)
                    .ConfigureAwait(true);
                if (match is null)
                {
                    StatusText = "Этот трек есть только на этой площадке.";
                    return;
                }

                if (_vkFavoritesSnapshot.Any(item =>
                        string.Equals(item.Key, match.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    StatusText = "Трек уже лайкнут в VK.";
                    return;
                }

                await _service.AddAsync(match).ConfigureAwait(true);
                _vkFavoritesSnapshot.Insert(0, match);
                StatusText = "Трек лайкнут в VK.";
                _journal.Ok("Трек лайкнут в VK: " + match.DisplayArtist + " — " + match.DisplayTitle);
            }
            else
            {
                if (!IsYandexAuthorized || _yandexService is null)
                {
                    StatusText = "Войдите в Яндекс Музыку, чтобы лайкать треки.";
                    return;
                }

                StatusText = "Ищу трек в Яндекс Музыке…";
                var match = await FindTransferMatchAsync(track, "yandex", CancellationToken.None)
                    .ConfigureAwait(true);
                if (match is null)
                {
                    StatusText = "Этот трек есть только на этой площадке.";
                    return;
                }

                if (_yandexFavoritesSnapshot.Any(item =>
                        string.Equals(item.Key, match.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    StatusText = "Трек уже лайкнут в Яндекс Музыке.";
                    return;
                }

                if (!await _yandexService.LikeAsync(match).ConfigureAwait(true))
                {
                    ErrorText = "Не удалось лайкнуть трек в Яндекс Музыке.";
                    StatusText = string.Empty;
                    return;
                }

                _yandexFavoritesSnapshot.Insert(0, match);
                StatusText = "Трек лайкнут в Яндекс Музыке.";
                _journal.Ok("Трек лайкнут в Яндекс Музыке: " + match.DisplayArtist + " — " + match.DisplayTitle);
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            StatusText = "Не удалось лайкнуть трек в VK: токен VK недействителен.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось лайкнуть трек: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _crossLikeInFlight.Remove(track.Key);
        }
    }

    private void TogglePinPlaylist(VkPlaylist? playlist)
    {
        if (playlist is null)
        {
            return;
        }

        playlist.IsPinned = !playlist.IsPinned;
        var keys = ReadPinnedPlaylistKeys();
        var key = PinPlaylistKey(playlist);
        if (playlist.IsPinned)
        {
            keys.Add(key);
        }
        else
        {
            keys.Remove(key);
        }

        SavePinnedPlaylistKeys(keys);
        ApplyPlaylistOrder();
    }

    private void SetPlaylistTrackThumb(VkPlaylist playlist, string? url)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        playlist.TrackThumbUrl = url;
        playlist.AddPreviewCover(url);
        _settings.Extra["playlist_thumb_" + playlist.OwnerId + "_" + playlist.Id] =
            JsonSerializer.SerializeToElement(url);
        _settings.Extra["playlist_preview_" + playlist.OwnerId + "_" + playlist.Id] =
            JsonSerializer.SerializeToElement(playlist.PreviewCoverUrls.ToList());
        Save();
    }

    private static bool IsOwnPlaylist(
        VkPlaylist playlist,
        long ownerId,
        string? firstName,
        string? lastName)
    {
        var authorId = playlist.AuthorId != 0
            ? playlist.AuthorId
            : playlist.Original?.OwnerId ?? playlist.OwnerId;

        if (authorId == ownerId)
        {
            return true;
        }

        // Созданный плейлист без original и с правом редактирования.
        if (playlist.OwnerId == ownerId
            && playlist.Original is null
            && playlist.Permissions?.Edit == true)
        {
            return true;
        }

        // Дополнительная сверка имени и фамилии автора с владельцем библиотеки.
        return NamesMatch(playlist.AuthorName, firstName, lastName);
    }

    private static bool NamesMatch(string? authorName, string? firstName, string? lastName)
    {
        if (string.IsNullOrWhiteSpace(authorName))
        {
            return false;
        }

        var author = NormalizePersonName(authorName);
        if (author.Length == 0)
        {
            return false;
        }

        var direct = NormalizePersonName((firstName ?? string.Empty) + " " + (lastName ?? string.Empty));
        var reverse = NormalizePersonName((lastName ?? string.Empty) + " " + (firstName ?? string.Empty));
        return author == direct || author == reverse;
    }

    private static string NormalizePersonName(string? value) =>
        string.Join(
            " ",
            (value ?? string.Empty)
                .ToLowerInvariant()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public string LibraryFilterPlaceholder => IsPlaylistDetailVisible
        ? "Поиск в плейлисте"
        : IsPlaylistsVisible
            ? "Поиск по плейлистам"
            : IsVkService
                ? "Поиск в любимых и ВК"
                : "Поиск в любимых и Яндекс Музыке";

    public bool IsAuthorized
    {
        get => _isAuthorized;
        private set
        {
            if (Set(ref _isAuthorized, value))
            {
                OnPropertyChanged(nameof(ShowLogin));
                OnPropertyChanged(nameof(ShowLibrary));
                OnPropertyChanged(nameof(IsVkLoginVisible));
                OnPropertyChanged(nameof(IsMusicLibraryVisible));
                OnPropertyChanged(nameof(IsLibraryAuthorized));
            }
        }
    }

    public bool ShowLogin => !IsAuthorized;
    public bool ShowLibrary => IsAuthorized;

    public MusicServiceKind SelectedService
    {
        get => _selectedService;
        private set
        {
            if (Set(ref _selectedService, value))
            {
                NotifyServiceVisibility();
            }
        }
    }

    public bool IsVkService => SelectedService == MusicServiceKind.Vk;
    public bool IsYandexService => SelectedService == MusicServiceKind.YandexMusic;
    public bool IsDownloadsService => SelectedService == MusicServiceKind.Downloads;
    public bool IsVkLoginVisible => IsVkService && ShowLogin;
    public bool IsMusicLibraryVisible =>
        (IsVkService && ShowLibrary)
        || (IsYandexService && IsYandexAuthorized)
        || IsDownloadsService;
    public bool IsYandexPageVisible => IsYandexService && !IsYandexAuthorized;
    public bool IsDownloadsVisible => IsDownloadsService;
    public bool IsDownloadsLoading
    {
        get => _downloadsLoading;
        private set
        {
            if (Set(ref _downloadsLoading, value))
            {
                OnPropertyChanged(nameof(ShowDownloadsEmpty));
                OnPropertyChanged(nameof(ShowDownloadsSearchEmpty));
            }
        }
    }

    public string DownloadsStatus
    {
        get => _downloadsStatus;
        private set
        {
            if (Set(ref _downloadsStatus, value))
            {
                OnPropertyChanged(nameof(ShowDownloadsEmpty));
            }
        }
    }

    public bool HasDownloadedTracks => DownloadedTracks.Count > 0;
    public bool ShowDownloadsEmpty => !IsDownloadsLoading && !HasDownloadedTracks;

    /// <summary>Поиск только по скачанным трекам; не связан с LibraryFilter.</summary>
    public string DownloadsFilter
    {
        get => _downloadsFilter;
        set
        {
            if (!Set(ref _downloadsFilter, value ?? string.Empty))
            {
                return;
            }

            DownloadsView.Refresh();
            NotifyDownloadsFilterChanged();
        }
    }

    public bool IsDownloadsFilterEmpty => string.IsNullOrWhiteSpace(DownloadsFilter);

    public bool HasVisibleDownloadedTracks =>
        DownloadedTracks.Any(MatchesDownloads);

    public bool ShowDownloadsSearchEmpty =>
        !IsDownloadsLoading
        && HasDownloadedTracks
        && !IsDownloadsFilterEmpty
        && !HasVisibleDownloadedTracks;

    private bool MatchesDownloads(VkAudioTrack track)
    {
        var query = DownloadsFilter.Trim();
        return query.Length == 0 || MatchesQuery(track, query);
    }

    private IReadOnlyList<VkAudioTrack> GetDownloadedQueue() =>
        IsDownloadsFilterEmpty
            ? DownloadedTracks.ToList()
            : DownloadedTracks.Where(MatchesDownloads).ToList();

    private void NotifyDownloadsFilterChanged()
    {
        OnPropertyChanged(nameof(IsDownloadsFilterEmpty));
        OnPropertyChanged(nameof(HasVisibleDownloadedTracks));
        OnPropertyChanged(nameof(ShowDownloadsSearchEmpty));
    }

    private void RefreshDownloadsView()
    {
        DownloadsView.Refresh();
        NotifyDownloadsFilterChanged();
    }

    public string LibraryServiceTitle => IsDownloadsService
        ? "Локальный кэш"
        : IsVkService
            ? "Музыка ВКонтакте"
            : "Яндекс Музыка";

    public string YandexApiKeyInput
    {
        get => _yandexApiKeyInput;
        set => Set(ref _yandexApiKeyInput, value);
    }

    private bool _isYandexManualTokenVisible;

    public bool IsYandexManualTokenVisible
    {
        get => _isYandexManualTokenVisible;
        private set => Set(ref _isYandexManualTokenVisible, value);
    }

    public bool IsYandexAuthorized => _yandexAuthorized;

    public bool IsLibraryAuthorized => IsAuthorized || (IsYandexService && IsYandexAuthorized);

    private static bool IsYandexTrack(VkAudioTrack track) =>
        string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase);

    public string YandexAuthStatus
    {
        get => _yandexAuthStatus;
        private set => Set(ref _yandexAuthStatus, value);
    }

    public string YandexApiKeyUrl =>
        "https://chromewebstore.google.com/detail/yandex-music-token/lcbjeookjibfhjjopieifgjnhlegmkib?hl=ru&pli=1";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsLoginEnabled));
                OnPropertyChanged(nameof(IsVkApiTokenReady));
                OnPropertyChanged(nameof(IsVkTokenAuthEnabled));
            }
        }
    }

    public bool IsLoginEnabled => !IsBusy && !_hasLoginBlock;

    public bool HasLoginBlock
    {
        get => _hasLoginBlock;
        private set
        {
            if (Set(ref _hasLoginBlock, value))
            {
                OnPropertyChanged(nameof(IsLoginEnabled));
            }
        }
    }


    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public VkUserInfo? User
    {
        get => _user;
        private set
        {
            if (Set(ref _user, value))
            {
                OnPropertyChanged(nameof(UserDisplayName));
                OnPropertyChanged(nameof(GreetingText));
                OnPropertyChanged(nameof(UserInitial));
                OnPropertyChanged(nameof(UserPhoto));
            }
        }
    }

    private bool EffectiveProfileIsYandex =>
        IsYandexService
        || (IsDownloadsService && _lastMusicService == MusicServiceKind.YandexMusic);

    private VkUserInfo? CurrentServiceUser =>
        EffectiveProfileIsYandex ? _yandexUserCache : _vkUserCache;

    private string ProfileOverrideFirstName =>
        EffectiveProfileIsYandex ? _settings.YandexProfileFirstName : _settings.VkProfileFirstName;

    private string ProfileOverrideLastName =>
        EffectiveProfileIsYandex ? _settings.YandexProfileLastName : _settings.VkProfileLastName;

    private string ProfileOverrideAvatar =>
        EffectiveProfileIsYandex ? _settings.YandexProfileAvatar : _settings.VkProfileAvatar;

    public string UserDisplayName
    {
        get
        {
            var custom = (ProfileOverrideFirstName.Trim() + " " + ProfileOverrideLastName.Trim()).Trim();
            if (custom.Length > 0)
            {
                return custom;
            }

            if (CurrentServiceUser?.DisplayName is { Length: > 0 } name)
            {
                return name;
            }

            if (!string.IsNullOrWhiteSpace(_userName))
            {
                return _userName;
            }

            return EffectiveProfileIsYandex
                ? "Пользователь Яндекс Музыки"
                : "Пользователь ВКонтакте";
        }
    }

    public string UserInitial => UserDisplayName.Length > 0
        ? UserDisplayName[..1].ToUpperInvariant()
        : "V";

    public string? UserPhoto
    {
        get
        {
            var custom = ProfileOverrideAvatar;
            if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom))
            {
                return custom;
            }

            return CurrentServiceUser?.Photo200;
        }
    }

    private void OpenProfileEditor()
    {
        var isYandex = EffectiveProfileIsYandex;
        var user = CurrentServiceUser;
        var first = ProfileOverrideFirstName.Trim();
        var last = ProfileOverrideLastName.Trim();
        if (first.Length == 0 && last.Length == 0)
        {
            first = user?.FirstName ?? string.Empty;
            last = user?.LastName ?? string.Empty;
        }

        var dialog = new ProfileEditWindow(
            isYandex ? "Профиль Яндекс Музыки" : "Профиль VK Музыки",
            first,
            last,
            UserPhoto,
            UserInitial)
        {
            Owner = ActiveWindow,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (isYandex)
        {
            _settings.YandexProfileFirstName = dialog.FirstNameValue;
            _settings.YandexProfileLastName = dialog.LastNameValue;
        }
        else
        {
            _settings.VkProfileFirstName = dialog.FirstNameValue;
            _settings.VkProfileLastName = dialog.LastNameValue;
        }

        var oldAvatar = isYandex ? _settings.YandexProfileAvatar : _settings.VkProfileAvatar;
        var newAvatar = oldAvatar;
        if (dialog.RemoveAvatar)
        {
            DeleteLocalAvatar(oldAvatar);
            newAvatar = string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(dialog.SelectedAvatarPath))
        {
            var copied = CopyAvatarToProfileFolder(dialog.SelectedAvatarPath, isYandex);
            if (!string.IsNullOrWhiteSpace(copied))
            {
                DeleteLocalAvatar(oldAvatar);
                newAvatar = copied;
            }
        }

        if (isYandex)
        {
            _settings.YandexProfileAvatar = newAvatar;
        }
        else
        {
            _settings.VkProfileAvatar = newAvatar;
        }

        Save();
        OnPropertyChanged(nameof(UserDisplayName));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(UserInitial));
        OnPropertyChanged(nameof(UserPhoto));
    }

    private string? CopyAvatarToProfileFolder(string sourcePath, bool isYandex)
    {
        try
        {
            var directory = Path.Combine(AppPaths.DataDir, "profile");
            Directory.CreateDirectory(directory);
            var extension = Path.GetExtension(sourcePath);
            if (string.IsNullOrWhiteSpace(extension))
            {
                extension = ".png";
            }

            var target = Path.Combine(
                directory,
                (isYandex ? "yandex" : "vk") + "-" + Guid.NewGuid().ToString("N") + extension.ToLowerInvariant());
            File.Copy(sourcePath, target, overwrite: true);
            return target;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось сохранить фото профиля: " + ex.Message;
            return null;
        }
    }

    private static void DeleteLocalAvatar(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var directory = Path.GetFullPath(Path.Combine(AppPaths.DataDir, "profile"));
            var full = Path.GetFullPath(path);
            if (full.StartsWith(directory, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
            {
                File.Delete(full);
            }
        }
        catch (Exception)
        {
            // Старое локальное фото могло быть уже удалено.
        }
    }

    public bool IsLibraryLoading
    {
        get => _libraryLoading;
        private set
        {
            if (Set(ref _libraryLoading, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
            }
        }
    }

    /// <summary>Оверлей загрузки не должен закрывать страницу исполнителя.</summary>
    public bool ShowLibraryLoading =>
        IsLibraryLoading && !IsDownloadsService && !IsArtistOpen && !IsPlaylistOpen && !IsFriendOpen;

    public string ActiveSection => _activeSection;
    public bool IsHomeVisible => !IsDownloadsService && _activeSection == "home" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsFavoritesVisible => !IsDownloadsService && _activeSection == "favorites" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsPinnedVisible => !IsDownloadsService && _activeSection == "pinned" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsPlaylistsVisible => !IsDownloadsService && _activeSection == "playlists" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsFriendsVisible => !IsDownloadsService && _activeSection == "friends" && !IsPlaylistOpen && !IsFriendOpen && !IsArtistOpen;
    public bool IsFriendDetailVisible => !IsDownloadsService && _activeSection == "friends" && IsFriendOpen && !IsArtistOpen && !IsPlaylistOpen;
    public bool IsFriendPlaylistVisible =>
        !IsDownloadsService && _activeSection == "friends" && IsFriendOpen && IsFriendPlaylistOpen
        && !IsArtistOpen && !IsPlaylistOpen;
    public bool IsMixVisible => !IsDownloadsService && _activeSection == "mix" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsQueueVisible => !IsDownloadsService && _activeSection == "queue" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsRecommendationsVisible => !IsDownloadsService && _activeSection == "recommendations" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsRecommendationGalleryVisible => IsRecommendationsVisible && !IsRecommendationOpen;
    public bool IsRecommendationDetailVisible => IsRecommendationsVisible && IsRecommendationOpen;

    /// <summary>Крупная hero-плитка на «Главной»: VK Микс для VK, Моя волна для Яндекса.</summary>
    public string HomeHeroTitle => IsYandexService ? "Моя волна" : "VK Микс";
    public string HomeHeroSubtitle => IsYandexService
        ? "Персональный подбор треков и рекомендаций для вас"
        : "Волна по вашим лайкам и новым исполнителям";
    public string GreetingText
    {
        get
        {
            var hour = DateTime.Now.Hour;
            var greeting = hour is >= 5 and < 12
                ? "Доброе утро"
                : hour is >= 12 and < 18
                    ? "Добрый день"
                    : hour is >= 18 and < 23
                        ? "Добрый вечер"
                        : "Доброй ночи";
            var name = UserDisplayName.Trim();
            var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first)
                && !first.StartsWith("Пользователь", StringComparison.OrdinalIgnoreCase))
            {
                greeting += ", " + first;
            }

            return greeting;
        }
    }

    public string GreetingSubtitle =>
        "Любимые треки, свежие находки и ваши плейлисты — всё под рукой.";

    public string HomeFavoritesCount
    {
        get
        {
            var total = IsYandexService ? _yandexFavoritesTotal : _vkFavoritesTotal;
            // В момент переключения сервиса Favorites ещё может хранить список
            // предыдущего сервиса — не показываем его количество под новым сервисом.
            var count = _switchingService ? total : Math.Max(total, Favorites.Count);
            return count.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"));
        }
    }

    private int HomePlaylistsCountValue
    {
        get
        {
            if (!_switchingService)
            {
                return Playlists.Count;
            }

            // До восстановления снапшота берём количество плейлистов целевого сервиса.
            return IsYandexService
                ? _yandexPlaylistsSnapshot.Count
                : _vkPlaylistsSnapshot.Count;
        }
    }

    public string HomePlaylistsCount => HomePlaylistsCountValue.ToString();
    public string HomePlaylistsLabel => PlaylistsCountWord(HomePlaylistsCountValue);

    private static string PlaylistsCountWord(int count)
    {
        var mod100 = count % 100;
        var mod10 = count % 10;
        if (mod100 is >= 11 and <= 14)
        {
            return "плейлистов";
        }

        return mod10 switch
        {
            1 => "плейлист",
            2 or 3 or 4 => "плейлиста",
            _ => "плейлистов",
        };
    }

    private void NotifyHomeCounts()
    {
        OnPropertyChanged(nameof(HomeFavoritesCount));
        OnPropertyChanged(nameof(HomePlaylistsCount));
        OnPropertyChanged(nameof(HomePlaylistsLabel));
    }

    /// <summary>
    /// Поддерживает множество ключей избранного в актуальном состоянии,
    /// чтобы проверка «в любимом» была O(1), а не перебором всего списка.
    /// </summary>
    private void OnFavoritesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                if (e.OldItems is not null)
                {
                    foreach (var item in e.OldItems)
                    {
                        if (item is VkAudioTrack oldTrack)
                        {
                            _favoriteKeys.Remove(oldTrack.Key);
                        }
                    }
                }

                if (e.NewItems is not null)
                {
                    foreach (var item in e.NewItems)
                    {
                        if (item is VkAudioTrack newTrack)
                        {
                            _favoriteKeys.Add(newTrack.Key);
                        }
                    }
                }

                break;
            default:
                _favoriteKeys.Clear();
                for (var i = 0; i < Favorites.Count; i++)
                {
                    if (Favorites[i] is { } track)
                    {
                        _favoriteKeys.Add(track.Key);
                    }
                }

                break;
        }

        NotifyHomeCounts();
    }

    public bool IsRecommendationOpen
    {
        get => _isRecommendationOpen;
        private set
        {
            if (!Set(ref _isRecommendationOpen, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
            OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        }
    }

    public MusicRecommendation? SelectedRecommendation
    {
        get => _selectedRecommendation;
        private set => Set(ref _selectedRecommendation, value);
    }

    public bool IsArtistOpen
    {
        get => _isArtistOpen;
        private set
        {
            if (Set(ref _isArtistOpen, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
                OnPropertyChanged(nameof(IsHomeVisible));
                OnPropertyChanged(nameof(IsFavoritesVisible));
                OnPropertyChanged(nameof(IsPinnedVisible));
                OnPropertyChanged(nameof(IsPlaylistsVisible));
                OnPropertyChanged(nameof(IsFriendsVisible));
                OnPropertyChanged(nameof(IsFriendDetailVisible));
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
                OnPropertyChanged(nameof(IsMixVisible));
                OnPropertyChanged(nameof(IsQueueVisible));
                OnPropertyChanged(nameof(IsRecommendationsVisible));
                OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
                OnPropertyChanged(nameof(IsRecommendationDetailVisible));
                OnPropertyChanged(nameof(IsTop100Visible));
                OnPropertyChanged(nameof(IsLibraryFilterVisible));
            }
        }
    }

    public bool IsArtistLoading
    {
        get => _artistLoading;
        private set => Set(ref _artistLoading, value);
    }

    public VkArtistInfo? SelectedArtist
    {
        get => _selectedArtist;
        private set
        {
            if (!Set(ref _selectedArtist, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ArtistName));
            OnPropertyChanged(nameof(ArtistPhotoUrl));
            OnPropertyChanged(nameof(ArtistInitial));
            OnPropertyChanged(nameof(ArtistDescription));
            OnPropertyChanged(nameof(HasArtistDescription));
            OnPropertyChanged(nameof(ArtistListenersText));
            OnPropertyChanged(nameof(HasArtistListeners));
        }
    }

    public string ArtistName => SelectedArtist?.Name ?? "Исполнитель";
    public string? ArtistPhotoUrl => SelectedArtist?.PhotoUrl;
    public string ArtistInitial => SelectedArtist?.Initial ?? "A";
    public string? ArtistDescription => SelectedArtist?.Description;
    public bool HasArtistDescription => !string.IsNullOrWhiteSpace(ArtistDescription);
    public string ArtistListenersText => SelectedArtist?.MonthlyListenersText ?? string.Empty;
    public bool HasArtistListeners => SelectedArtist?.HasMonthlyListeners == true;
    public bool ShowArtistPlaylists => !IsYandexService;
    public bool HasArtistTracks => ArtistTracks.Count > 0;
    public bool HasArtistPlaylists => ArtistPlaylists.Count > 0;
    public bool HasArtistAlbums => ArtistAlbums.Count > 0;
    public bool IsLibraryFilterVisible => IsFavoritesVisible || IsPlaylistsVisible || IsPlaylistDetailVisible;
    public bool IsPlaylistOpen
    {
        get => _isPlaylistOpen;
        private set
        {
            if (Set(ref _isPlaylistOpen, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
                OnPropertyChanged(nameof(IsHomeVisible));
                OnPropertyChanged(nameof(IsFavoritesVisible));
                OnPropertyChanged(nameof(IsPinnedVisible));
                OnPropertyChanged(nameof(IsPlaylistsVisible));
                OnPropertyChanged(nameof(IsMixVisible));
                OnPropertyChanged(nameof(IsQueueVisible));
                OnPropertyChanged(nameof(IsRecommendationsVisible));
                OnPropertyChanged(nameof(IsTop100Visible));
                OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
                OnPropertyChanged(nameof(IsRecommendationDetailVisible));
                OnPropertyChanged(nameof(IsFriendsVisible));
                OnPropertyChanged(nameof(IsFriendDetailVisible));
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
                OnPropertyChanged(nameof(IsPlaylistDetailVisible));
                OnPropertyChanged(nameof(IsLibraryFilterVisible));
                OnPropertyChanged(nameof(IsLibraryFilterEmpty));
                OnPropertyChanged(nameof(IsFavoriteSearchActive));
                OnPropertyChanged(nameof(RowsView));
                OnPropertyChanged(nameof(ShowFavoritesEmpty));
                OnPropertyChanged(nameof(ShowSearchEmpty));
                OnPropertyChanged(nameof(LibraryFilterPlaceholder));
            }
        }
    }

    public bool IsPlaylistDetailVisible => !IsDownloadsService && IsPlaylistOpen;
    public VkPlaylist? SelectedPlaylist
    {
        get => _selectedPlaylist;
        private set
        {
            if (Set(ref _selectedPlaylist, value))
            {
                OnPropertyChanged(nameof(PlaylistTitle));
                OnPropertyChanged(nameof(CanAddSelectedPlaylist));
            }
        }
    }

    public string PlaylistTitle => SelectedPlaylist?.Title ?? "Плейлист";
    public bool CanAddSelectedPlaylist => SelectedPlaylist is { IsOwn: false, IsInUserLibrary: false };

    public VkFriend? SelectedFriend
    {
        get => _selectedFriend;
        private set
        {
            if (Set(ref _selectedFriend, value))
            {
                OnPropertyChanged(nameof(FriendTitle));
                OnPropertyChanged(nameof(FriendInitial));
                OnPropertyChanged(nameof(FriendPhoto));
            }
        }
    }

    public bool IsFriendOpen
    {
        get => _isFriendOpen;
        private set
        {
            if (Set(ref _isFriendOpen, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
                OnPropertyChanged(nameof(IsFriendsVisible));
                OnPropertyChanged(nameof(IsFriendDetailVisible));
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
            }
        }
    }

    public bool IsFriendPlaylistOpen
    {
        get => _isFriendPlaylistOpen;
        private set
        {
            if (Set(ref _isFriendPlaylistOpen, value))
            {
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
            }
        }
    }

    public VkPlaylist? SelectedFriendPlaylist
    {
        get => _selectedFriendPlaylist;
        private set
        {
            if (Set(ref _selectedFriendPlaylist, value))
            {
                OnPropertyChanged(nameof(FriendPlaylistTitle));
                OnPropertyChanged(nameof(CanAddFriendPlaylist));
                OnPropertyChanged(nameof(IsFriendPlaylistInLibrary));
            }
        }
    }

    public bool CanAddFriendPlaylist => SelectedFriendPlaylist is { IsInUserLibrary: false };
    public bool IsFriendPlaylistInLibrary => SelectedFriendPlaylist?.IsInUserLibrary == true;
    public string FriendTitle => SelectedFriend?.DisplayName ?? "Друг";
    public string FriendInitial => SelectedFriend?.Initial ?? "Z";
    public string? FriendPhoto => SelectedFriend?.Photo100;
    public string FriendPlaylistTitle => SelectedFriendPlaylist?.Title ?? "Плейлист друга";
    public bool HasFriends => Friends.Count > 0;
    public bool HasFriendFavorites => FriendFavorites.Count > 0;
    public bool HasFriendPlaylists => FriendPlaylists.Count > 0;

    public bool HasVisibleFavorites => FavoritesView.Cast<object>().Any();
    public bool IsFavoritesPagingCoolingDown => DateTime.UtcNow < _favoritesPageCooldownUntil;
    public bool HasSearchRows => SearchRows.Count > 0;
    public bool ShowFavoritesEmpty => !IsFavoriteSearchActive && !HasVisibleFavorites;
    public bool ShowSearchEmpty => IsFavoriteSearchActive && !HasSearchRows;
    public bool HasVisiblePlaylists => PlaylistsView.Cast<object>().Any();
    public bool HasRecommendations => Recommendations.Count > 0;
    public bool HasSimilarTracks => SimilarTracks.Count > 0;
    public bool IsReleasesVisible => IsYandexService && Releases.Count > 0;
    public string SimilarTracksSeedText => _similarTracksSeedText;
    public bool HasVisiblePlaylistTracks => PlaylistTracksView.Cast<object>().Any();
    public bool HasMixTracks => MixTracks.Count > 0;
    public bool HasQueue => Player.Queue.Count > 0;

    public string FavoritesEmptyText => HasFavorites
        ? "По фильтру ничего не найдено."
        : "Здесь появятся любимые треки из VK.";

    public string PlaylistsEmptyText => HasPlaylists
        ? "По фильтру ничего не найдено."
        : "Плейлисты не найдены.";

    public string PlaylistTracksEmptyText => HasPlaylistTracks
        ? "По фильтру ничего не найдено."
        : "В плейлисте нет треков.";

    public string SearchEmptyText => HasSearchRows
        ? string.Empty
        : IsSearchingTracks
            ? (IsYandexService ? "Ищу треки в Яндекс Музыке…" : "Ищу треки в ВК…")
            : "Ничего не найдено.";

    public string QueueSummary => Player.Queue.Count == 0
        ? "Очередь пуста."
        : $"В очереди: {Player.Queue.Count}.";

    private bool Matches(VkAudioTrack track)
    {
        var query = LibraryFilter.Trim();
        return query.Length == 0
               || track.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
               || track.DisplayArtist.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (track.AlbumTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private bool Matches(VkPlaylist playlist)
    {
        var query = LibraryFilter.Trim();
        return query.Length == 0
               || playlist.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (playlist.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void RefreshFilters()
    {
        FavoritesView.Refresh();
        PlaylistsView.Refresh();
        PlaylistTracksView.Refresh();
        OnPropertyChanged(nameof(HasVisibleFavorites));
        OnPropertyChanged(nameof(HasVisiblePlaylists));
        OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(FavoritesEmptyText));
        OnPropertyChanged(nameof(PlaylistsEmptyText));
        OnPropertyChanged(nameof(PlaylistTracksEmptyText));
    }

    public async Task EnsureLoadedAsync()
    {
        if (IsYandexService)
        {
            if (!IsYandexAuthorized)
            {
                await EnsureYandexAuthorizedAsync();
            }
            else if (!_yandexSnapshotReady)
            {
                await RefreshYandexAsync();
            }

            return;
        }

        if (!IsAuthorized || _loaded)
        {
            return;
        }

        await RefreshAsync();
    }

    public async Task StartupLoadAsync()
    {
        EnsureSavedVkSessionFromToken();

        // Если ключ Яндекс Музыки уже сохранён, входим в него в фоне,
        // чтобы после перезапуска не показывать экран авторизации.
        if (_yandexService is not null && !IsYandexService)
        {
            _ = EnsureYandexAuthorizedAsync();
        }

        // Сначала показываем последний трек, не дожидаясь загрузки библиотеки.
        if (!_resumeAttempted && Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState(true);
        }

        try
        {
            await EnsureLoadedAsync();
        }
        catch (Exception)
        {
            // Сеть может быть недоступна — трек уже восстановлен выше.
        }

        if (!_resumeAttempted && Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState(true);
        }
    }

    /// <summary>
    /// Получает токен VK Audio API по логину/паролю (клиент Kate Mobile, как в vk-audio-token/vkpymusic),
    /// поддерживает 2FA, новую VK ID капчу через WebView2 и старую капчу с картинкой.
    /// </summary>
    private async Task AuthenticateWithPasswordAsync(string rawLogin, string rawPassword)
    {
        if (IsBusy)
        {
            return;
        }

        if (_hasLoginBlock)
        {
            ErrorText = "VK временно ограничил вход. Подождите, пока закончится таймер, и попробуйте снова.";
            return;
        }

        ErrorText = string.Empty;
        if (string.IsNullOrWhiteSpace(rawLogin) || string.IsNullOrWhiteSpace(rawPassword))
        {
            ErrorText = "Введите логин и пароль VK.";
            return;
        }

        IsBusy = true;
        StatusText = "Получаем API-токен VK…";
        using var browser = new Zoc.App.Services.VkTokenBrowserTransport(ActiveWindow);
        try
        {
            var result = await VkMusicService.LoginAsync(
                NormalizeLogin(rawLogin),
                rawPassword,
                HandleChallengeAsync,
                (url, token) => browser.GetAsync(url, token),
                (url, token) => browser.GetByNavigationAsync(url, token));

            if (!result.Success || string.IsNullOrWhiteSpace(result.Token))
            {
                ErrorText = result.Error ?? "Не удалось войти в VK.";
                StatusText = string.Empty;
                if (LooksLikeFloodControl(ErrorText))
                {
                    StartLoginCooldown(TimeSpan.FromMinutes(10));
                }
                return;
            }

            StatusText = "Проверяем доступ к VK Audio API…";
            if (!await TryUseTokenAsync(result.Token, result.UserId, result.ExpiresIn))
            {
                return;
            }

            _journal.Ok("VK Музыка: API-токен получен, вход выполнен.");
            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Вход отменён.";
        }
        catch (Exception ex)
        {
            ErrorText = "Вход в VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ObtainVkTokenAndLoginAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var dialog = new VkTokenLoginWindow
        {
            Owner = ActiveWindow,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await AuthenticateWithPasswordAsync(dialog.Login, dialog.Password);
    }

    private async Task SubmitVkApiTokenAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var input = VkApiToken;
        if (string.IsNullOrWhiteSpace(input))
        {
            ErrorText = "Введите API-токен VK.";
            StatusText = string.Empty;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Проверяем API-токен VK…";
        try
        {
            var auth = await ResolveAuthInputAsync(input);
            if (string.IsNullOrWhiteSpace(auth.Token))
            {
                ErrorText = auth.Error ?? "Не удалось распознать API-токен VK.";
                StatusText = string.Empty;
                return;
            }

            if (await TryUseTokenAsync(auth.Token, auth.UserId))
            {
                VkApiToken = string.Empty;
                AuthPaste = string.Empty;
                _journal.Ok("VK Музыка: вход по API-токену выполнен.");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorText = "Вход по токену: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenPlaybackSettings()
    {
        var window = new PlaybackSettingsWindow(Player)
        {
            Owner = ActiveWindow,
        };
        window.ShowDialog();
        Player.FlushPendingAudioSettings();
        Player.ApplyPlaybackSettings();
    }

    private async Task AuthActionAsync()
    {
        if (!string.IsNullOrWhiteSpace(AuthPaste))
        {
            await SubmitAuthPasteAsync();
            return;
        }

        // Встроенного окна больше нет: открываем VK в системном браузере,
        // пользователь входит и вставляет ссылку в поле ниже.
        OpenAuthLink();
    }


    private void SelectService(string? key, bool deferRestore = true)
    {
        var target = key switch
        {
            "yandex" => MusicServiceKind.YandexMusic,
            "downloads" => MusicServiceKind.Downloads,
            "audioparty" => MusicServiceKind.AudioParty,
            _ => MusicServiceKind.Vk,
        };
        if (target == SelectedService)
        {
            return;
        }

        _serviceGeneration++;
        _artistGeneration++;
        _searchGeneration++;
        IsArtistOpen = false;
        IsArtistLoading = false;
        SelectedArtist = null;
        ReplaceAllItems(ArtistTracks, Array.Empty<VkAudioTrack>());
        ReplaceAllItems(ArtistPlaylists, Array.Empty<VkPlaylist>());
        ReplaceAllItems(ArtistAlbums, Array.Empty<VkAudioAlbum>());
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        if (SelectedService is not (MusicServiceKind.Downloads or MusicServiceKind.AudioParty))
        {
            CaptureCurrentServiceSnapshot();
        }

        _switchingService = true;
        SelectedService = target;
        if (target is not (MusicServiceKind.Downloads or MusicServiceKind.AudioParty))
        {
            _lastMusicService = target;
            _settings.MusicService = target == MusicServiceKind.YandexMusic ? "yandex" : "vk";
            Save();
        }
        else
        {
            StatusText = string.Empty;
            ErrorText = string.Empty;
        }

        var generation = _serviceGeneration;
        void CompleteSwitch()
        {
            if (generation != _serviceGeneration || SelectedService != target)
            {
                return;
            }

            if (target == MusicServiceKind.AudioParty)
            {
                // Страница «Аудиопати» живёт отдельно от библиотеки VK/Яндекса
                // и не трогает сохранённый сервис и его снимки.
                LibraryFilter = string.Empty;
                _switchingService = false;
                return;
            }

            if (target == MusicServiceKind.Downloads)
            {
                LibraryFilter = string.Empty;
                _switchingService = false;
                NotifyHomeCounts();
                _ = LoadDownloadedTracksAsync();
                return;
            }

            RestoreServiceSnapshot();
            _switchingService = false;
            NotifyHomeCounts();
            // Фильтр очищаем уже на восстановленных данных нового сервиса,
            // чтобы не пересобирать списки старого сервиса дважды.
            LibraryFilter = string.Empty;
            UpdateProtectedCacheKeys();

            if (!IsDownloadsService && !IsVkService && _activeSection == "mix")
            {
                SetActiveSection("home");
            }
            else if (IsVkService && _activeSection == "friends" && !_friendsLoaded)
            {
                _ = LoadFriendsAsync();
            }

            if (!_recommendationsLoaded || Recommendations.Count == 0)
            {
                // Рекомендации грузим заранее, не дожидаясь перехода на вкладку.
                _ = LoadRecommendationsAsync();
            }

            if (SelectedService == MusicServiceKind.YandexMusic)
            {
                if (!IsYandexAuthorized)
                {
                    _ = EnsureYandexAuthorizedAsync();
                }
                else
                {
                    if (!_yandexSnapshotReady)
                    {
                        _ = RefreshYandexAsync();
                    }

                    _ = LoadYandexDiscoverAsync();
                }
            }
            else if (SelectedService == MusicServiceKind.Vk && IsAuthorized)
            {
                if (!_vkSnapshotReady)
                {
                    _ = RefreshAsync();
                }

                _ = LoadVkSimilarTracksAsync();
            }
        }

        if (!deferRestore)
        {
            CompleteSwitch();
            return;
        }

        // Даём интерфейсу сначала перерисовать выбранный сервис и запустить
        // анимацию, затем уже одним пакетом подменяем списки треков.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            CompleteSwitch();
        }
        else
        {
            dispatcher.BeginInvoke(CompleteSwitch, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// Готовит возврат к текущему треку: переключает сервис на тот, где он
    /// играет, и открывает «Любимые треки», если трек есть в этом списке.
    /// </summary>
    public void PrepareReturnToTrack(VkAudioTrack track)
    {
        var targetKey = IsYandexTrack(track) ? "yandex" : "vk";
        SelectService(targetKey, deferRestore: false);
        LibraryFilter = string.Empty;

        if (Favorites.Any(item =>
                string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
        {
            SetActiveSection("favorites");
        }
        else if (Player.Queue.Any(item =>
                     string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
        {
            // Трек мог играть из микса, топа или плейлиста — очередь
            // всегда содержит текущий трек и даёт осмысленный переход.
            SetActiveSection("queue");
        }
    }

    private void CaptureCurrentServiceSnapshot()
    {
        if (IsVkService && IsAuthorized && _vkSnapshotReady && !_refreshing)
        {
            _vkFavoritesSnapshot.Clear();
            _vkFavoritesSnapshot.AddRange(Favorites);
            _vkPlaylistsSnapshot.Clear();
            _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
            _vkStatus = StatusText;
        }
        else if (IsYandexService && IsYandexAuthorized && _yandexSnapshotReady && !_refreshing)
        {
            _yandexFavoritesSnapshot.Clear();
            _yandexFavoritesSnapshot.AddRange(Favorites);
            _yandexPlaylistsSnapshot.Clear();
            _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
            _yandexStatus = StatusText;
        }
    }

    private void RestoreServiceSnapshot()
    {
        _favoritesGeneration++;
        IsPlaylistOpen = false;
        SelectedPlaylist = null;
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        IsArtistOpen = false;
        SelectedArtist = null;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;

        Favorites.Clear();
        Playlists.Clear();
        _playlistsRaw.Clear();
        TrackRows.Clear();
        SearchRows.Clear();
        SearchResults.Clear();
        PlaylistTracks.Clear();
        MixTracks.Clear();
        RestorePinnedTracks();
        Recommendations.Clear();
        var recommendationSnapshot = IsVkService
            ? _vkRecommendationsSnapshot
            : IsYandexService
                ? _yandexRecommendationsSnapshot
                : new List<MusicRecommendation>();
        ReplaceAllItems(Recommendations, recommendationSnapshot);
        OnPropertyChanged(nameof(HasRecommendations));
        SimilarTracks.Clear();
        if (IsYandexService)
        {
            ReplaceAllItems(SimilarTracks, _yandexSimilarTracksSnapshot);
            _similarTracksSeedText = _yandexSimilarTracksSnapshot.Count > 0
                ? _yandexSimilarTracksSeedText
                : string.Empty;
        }
        else if (IsVkService)
        {
            ReplaceAllItems(SimilarTracks, _vkSimilarTracksSnapshot);
            _similarTracksSeedText = _vkSimilarTracksSnapshot.Count > 0
                ? "по вашим любимым"
                : string.Empty;
        }
        else
        {
            _similarTracksSeedText = string.Empty;
        }

        OnPropertyChanged(nameof(SimilarTracksSeedText));
        OnPropertyChanged(nameof(HasSimilarTracks));

        Friends.Clear();
        FriendFavorites.Clear();
        FriendPlaylists.Clear();
        FriendPlaylistTracks.Clear();
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();

        _favoritesSeen.Clear();
        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        _playlistSeen.Clear();
        _favoritesCacheLoaded = false;
        _favoritesCacheTask = null;
        _favoritesOffset = 0;
        _playlistOffset = 0;
        _playlistHasMore = false;
        _favoritesHasMore = false;
        _recommendationsLoaded = Recommendations.Count > 0;
        _friendsLoaded = false;
        _friendsLoading = false;

        var favorites = IsVkService ? _vkFavoritesSnapshot : _yandexFavoritesSnapshot;
        var playlists = IsVkService ? _vkPlaylistsSnapshot : _yandexPlaylistsSnapshot;
        favorites = FilterRecentlyUnfavorited(favorites);
        _userName = IsVkService
            ? _vkUserCache?.DisplayName ?? _settings.VkUserName
            : _yandexUserCache?.DisplayName ?? _settings.YandexUserName;
        User = IsVkService ? _vkUserCache : _yandexUserCache;

        if (favorites.Count > 0 || playlists.Count > 0)
        {
            Replace(Favorites, favorites);
            MergeRecentFavorites(IsYandexService);
            foreach (var track in favorites)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                _favoritesSeen.Add(track.Key);
                _favoritesCacheSeen.Add(track.Key);
                _favoritesCache.Add(track);
            }

            _favoritesOffset = favorites.Count;
            _favoritesHasMore = IsVkService
                ? favorites.Count >= 100
                : favorites.Count > 0;
            _favoritesCacheLoaded = !_favoritesHasMore;
            if (!_favoritesCacheLoaded && IsVkService && IsAuthorized)
            {
                // Снимок сервиса мог содержать только первую страницу.
                // Догружаем остальные в фоне, чтобы поиск и перенос
                // видели все любимые треки.
                _ = EnsureFavoritesCacheAsync();
            }
            _playlistsRaw.AddRange(playlists);
            ApplyPlaylistOrder();
            SyncTrackRows();
            Player.SyncCurrentFlags(Favorites);
            NotifyFavoritesChanged();
        }
        else
        {
            MergeRecentFavorites(IsYandexService);
            SyncTrackRows();
            Player.SyncCurrentFlags(Favorites);
            NotifyFavoritesChanged();
            OnPropertyChanged(nameof(HasFavorites));
            OnPropertyChanged(nameof(HasVisibleFavorites));
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        }

        OnPropertyChanged(nameof(UserDisplayName));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(UserInitial));
        OnPropertyChanged(nameof(UserPhoto));
        OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
        OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        OnPropertyChanged(nameof(IsArtistOpen));

        var ready = IsVkService ? _vkSnapshotReady : _yandexSnapshotReady;
        IsLibraryLoading = !ready && (IsVkService ? IsAuthorized : IsYandexAuthorized);
        StatusText = ready
            ? (IsVkService ? _vkStatus : _yandexStatus)
            : string.Empty;
    }

}
