using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zoc.Core;

public readonly record struct ExternalLyricsResult(string? Text, bool Synced);

/// <summary>
/// Внешние источники синхронизированного текста: LRCLIB, Musixmatch, NetEase,
/// Kugou, QQ Music и Migu. Все запросы идут параллельно, первый синхронизированный
/// ответ сразу возвращается; результаты кэшируются в памяти.
/// </summary>
public static class ExternalLyricsService
{
    private const string LrclibGet = "https://lrclib.net/api/get";
    private const string LrclibSearch = "https://lrclib.net/api/search";
    private const string MusixmatchDesktop =
        "https://apic-desktop.musixmatch.com/ws/1.1/macro.subtitles.get";

    private const int DurationToleranceSeconds = 5;
    private const int FetchBudgetMs = 1920;
    private const int HttpBudgetSeconds = 3;
    private static int _warmupStarted;
    private static int _lrclibKeepAliveStarted;
    private static readonly Regex ArtistSeparatorRegex = new(
        @"[,&;/\\|?、，；]|\b(?:feat|ft|featuring|with|and|vs)\b|\s+x\s+|\bпри\s+уч(?:\.|астии)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArrangementRegex = new(
        @"\b(remix|re-mix|live|instrumental|karaoke|acoustic|cover|slowed|sped\s*up|speed\s*up|nightcore|8d|bass\s*boosted|demo|extended|club\s*mix|festival|unplugged|reverb|ремикс|живой|кавер|инструментал|караоке)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
        + "AppleWebKit/537.36 (KHTML, like Gecko) "
        + "Chrome/131.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient LrclibHttp = CreateLrclibClient();
    private static readonly SemaphoreSlim LrclibGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();
    private static readonly Regex TimestampRegex = new(
        @"\[\d{1,2}:\d{2}(?:[.:]\d{1,3})?\]",
        RegexOptions.Compiled);

    private sealed class CacheEntry
    {
        public required Lazy<Task<ExternalLyricsResult>> Lazy { get; init; }
        public long CreatedTicks { get; init; }
        public Task<ExternalLyricsResult> Task => Lazy.Value;
    }

    /// <summary>
    /// Прогревает DNS/TLS/TCP-соединения к основным источникам при запуске,
    /// чтобы первый трек не платил за холодное подключение.
    /// </summary>
    public static async Task WarmupAsync()
    {
        if (Interlocked.Exchange(ref _warmupStarted, 1) != 0)
        {
            return;
        }

        // LRCLIB из некоторых сетей не пускает свежие TCP-подключения, но
        // быстро отвечает по уже установленному keep-alive соединению.
        EnsureLrclibKeepAlive();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1600));
            var urls = new[]
            {
                "https://music.163.com/",
                "http://mobilecdn.kugou.com/",
                "http://krcs.kugou.com/",
                "http://lyrics.kugou.com/",
            };
            await Task.WhenAll(urls.Select(async url =>
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, url);
                    request.Headers.UserAgent.ParseAdd(BrowserUserAgent);
                    using var response = await Http.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            cts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Прогрев необязателен.
                }
            })).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Прогрев необязателен.
        }
    }

    private static void EnsureLrclibKeepAlive()
    {
        if (Interlocked.Exchange(ref _lrclibKeepAliveStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(LrclibKeepAliveLoopAsync);
    }

    private static async Task LrclibKeepAliveLoopAsync()
    {
        while (true)
        {
            var ok = false;
            var acquired = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2200));
                await LrclibGate.WaitAsync(cts.Token).ConfigureAwait(false);
                acquired = true;
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    "https://lrclib.net/api/get?track_name=Numb&artist_name=Linkin%20Park");
                request.Headers.UserAgent.ParseAdd("ZOC/1.0 (lyrics)");
                using var response = await LrclibHttp
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
                await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                // Любой HTTP-ответ означает, что соединение установлено и
                // лежит в пуле; дальше достаточно редкого keep-alive.
                ok = true;
            }
            catch (Exception)
            {
                // Пробуем установить тёплое соединение ещё раз.
            }
            finally
            {
                if (acquired)
                {
                    LrclibGate.Release();
                }
            }

            try
            {
                await Task.Delay(
                        ok ? TimeSpan.FromSeconds(20) : TimeSpan.FromMilliseconds(100),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    public static async Task<ExternalLyricsResult> GetLyricsAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return new ExternalLyricsResult(null, false);
        }

        var key = MakeKey(artist, title, durationSeconds);
        var entry = GetOrCreate(key, artist, title, durationSeconds);
        try
        {
            return await entry.Task
                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new ExternalLyricsResult(null, false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new ExternalLyricsResult(null, false);
        }
    }

    private static CacheEntry GetOrCreate(
        string key,
        string artist,
        string title,
        int durationSeconds)
    {
        if (Cache.TryGetValue(key, out var existing) && !IsExpired(existing))
        {
            return existing;
        }

        var created = new CacheEntry
        {
            CreatedTicks = Environment.TickCount64,
            Lazy = new Lazy<Task<ExternalLyricsResult>>(
                () => FetchAsync(artist, title, durationSeconds),
                LazyThreadSafetyMode.ExecutionAndPublication),
        };

        var result = Cache.AddOrUpdate(
            key,
            created,
            (_, old) => IsExpired(old) ? created : old);
        if (Cache.Count > 300)
        {
            pruneCache();
        }

        return result;
    }

    private static void pruneCache()
    {
        var completed = Cache
            .Where(pair => pair.Value.Task.IsCompleted && IsExpired(pair.Value))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in completed)
        {
            Cache.TryRemove(key, out _);
        }

        if (Cache.Count <= 600)
        {
            return;
        }

        foreach (var key in Cache
                     .OrderBy(pair => pair.Value.CreatedTicks)
                     .Take(Cache.Count - 400)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            Cache.TryRemove(key, out _);
        }
    }

    private static bool IsExpired(CacheEntry entry)
    {
        var task = entry.Task;
        if (task.IsFaulted)
        {
            return true;
        }

        if (!task.IsCompletedSuccessfully)
        {
            return false;
        }

        var result = task.Result;
        // Пустой ответ мог быть следствием сетевого таймаута — не держим
        // его в кэше надолго, чтобы повторный запрос мог найти текст.
        var ttl = result.Text is null
            ? TimeSpan.FromSeconds(45)
            : TimeSpan.FromHours(24);
        return TimeSpan.FromMilliseconds(Environment.TickCount64 - entry.CreatedTicks) > ttl;
    }

    private static async Task<ExternalLyricsResult> FetchAsync(
        string artist,
        string title,
        int durationSeconds)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2100));
        var token = cts.Token;
        // Все источники стартуют одновременно: как только любой вернул
        // синхронизированный LRC, он сразу отдаётся в плеер.
        var pending = new List<Task<ExternalLyricsResult>>
        {
            // /api/search сам умеет и точное совпадение, и подбор по длительности;
            // один последовательный запрос с ретраями надёжнее гонки get+search
            // при нестабильном установлении TCP-соединения с LRCLIB.
            FetchLrclibSearchAsync(artist, title, durationSeconds, token),
            FetchMusixmatchAsync(artist, title, durationSeconds, token),
            FetchNeteaseAsync(artist, title, durationSeconds, token),
            FetchKugouAsync(artist, title, durationSeconds, token),
            FetchQqAsync(artist, title, durationSeconds, token),
            FetchMiguAsync(artist, title, durationSeconds, token),
        };

        ExternalLyricsResult? plain = null;
        long? plainAtMs = null;
        var started = Environment.TickCount64;

        while (pending.Count > 0)
        {
            var elapsed = Environment.TickCount64 - started;
            var limit = plainAtMs is null
                ? FetchBudgetMs
                : Math.Min(FetchBudgetMs, plainAtMs.Value + 500);
            var remaining = limit - elapsed;
            if (remaining <= 0)
            {
                break;
            }

            var completed = await Task
                .WhenAny(pending.Cast<Task>().Append(Task.Delay((int)remaining)))
                .ConfigureAwait(false);
            if (completed is not Task<ExternalLyricsResult> resultTask)
            {
                continue;
            }

            if (!pending.Remove(resultTask))
            {
                continue;
            }

            ExternalLyricsResult result;
            try
            {
                result = await resultTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                continue;
            }
            catch (Exception)
            {
                continue;
            }

            if (result.Synced && !string.IsNullOrWhiteSpace(result.Text))
            {
                // Остальные источники уже не нужны — не тратим на них сеть.
                cts.Cancel();
                return result;
            }

            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                plain ??= result;
                plainAtMs ??= Environment.TickCount64 - started;
            }
        }

        cts.Cancel();
        return plain ?? new ExternalLyricsResult(null, false);
    }

    private static async Task<ExternalLyricsResult> FetchLrclibAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        // Раньше /api/get и /api/search шли последовательно (при промахе get
        // плеер ждал два сетевых круга). Теперь оба запроса идут параллельно.
        var pending = new List<Task<ExternalLyricsResult>>
        {
            FetchLrclibGetAsync(artist, title, durationSeconds, cancellationToken),
            FetchLrclibSearchAsync(artist, title, durationSeconds, cancellationToken),
        };
        ExternalLyricsResult? plain = null;
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(completed);
            ExternalLyricsResult result;
            try
            {
                result = await completed.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                continue;
            }

            if (result.Synced && !string.IsNullOrWhiteSpace(result.Text))
            {
                return result;
            }

            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                plain ??= result;
            }
        }

        return plain ?? new ExternalLyricsResult(null, false);
    }

    private static async Task<ExternalLyricsResult> FetchLrclibGetAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        var first = await TryLrclibGetAsync(artist, title, durationSeconds, cancellationToken)
            .ConfigureAwait(false);
        if (first.Text is not null)
        {
            return first;
        }

        var primaryArtist = PrimaryArtist(artist);
        if (!string.Equals(primaryArtist, artist, StringComparison.OrdinalIgnoreCase))
        {
            return await TryLrclibGetAsync(
                    primaryArtist,
                    title,
                    durationSeconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return first;
    }

    private static async Task<string?> GetLrclibJsonAsync(
        string url,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        await LrclibGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    using var request = CreateRequest(url, "ZOC/1.0 (lyrics)");
                    using var response = await LrclibHttp
                        .SendAsync(request, cancellationToken)
                        .ConfigureAwait(false);
                    if (!IsJson(response))
                    {
                        return null;
                    }

                    return await response.Content.ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception) when (attempt < maxAttempts - 1)
                {
                    try
                    {
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                }
                catch (Exception)
                {
                    return null;
                }
            }

            return null;
        }
        finally
        {
            LrclibGate.Release();
        }
    }

    private static async Task<ExternalLyricsResult> TryLrclibGetAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = LrclibGet
                      + "?track_name=" + Uri.EscapeDataString(title.Trim())
                      + "&artist_name=" + Uri.EscapeDataString(artist.Trim());
            if (durationSeconds is > 0 and <= 3600)
            {
                url += "&duration=" + durationSeconds.ToString(CultureInfo.InvariantCulture);
            }

            var json = await GetLrclibJsonAsync(url, cancellationToken).ConfigureAwait(false);
            if (json is null)
            {
                return new ExternalLyricsResult(null, false);
            }

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ExternalLyricsResult(null, false);
            }

            var item = doc.RootElement;
            if (GetLong(item, "instrumental") == 1)
            {
                return new ExternalLyricsResult(null, false);
            }

            var candidateDuration = GetDouble(item, "duration");
            if (durationSeconds > 0
                && candidateDuration > 0
                && Math.Abs(candidateDuration - durationSeconds) > DurationToleranceSeconds)
            {
                return new ExternalLyricsResult(null, false);
            }

            var synced = GetString(item, "syncedLyrics");
            if (!string.IsNullOrWhiteSpace(synced) && CountTimedLines(synced) >= 2)
            {
                return new ExternalLyricsResult(synced, true);
            }

            var plain = GetString(item, "plainLyrics");
            return new ExternalLyricsResult(
                string.IsNullOrWhiteSpace(plain) ? null : plain,
                false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new ExternalLyricsResult(null, false);
        }
    }

    private static async Task<ExternalLyricsResult> FetchLrclibSearchAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var searchArtist = PrimaryArtist(artist);
            var url = LrclibSearch
                      + "?track_name=" + Uri.EscapeDataString(title.Trim())
                      + "&artist_name=" + Uri.EscapeDataString(searchArtist.Trim());
            var json = await GetLrclibJsonAsync(url, cancellationToken).ConfigureAwait(false);
            if (json is null)
            {
                return new ExternalLyricsResult(null, false);
            }

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new ExternalLyricsResult(null, false);
            }

            ExternalLyricsResult? bestSynced = null;
            ExternalLyricsResult? bestPlain = null;
            var bestSyncedDiff = int.MaxValue;
            var bestPlainDiff = int.MaxValue;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (GetLong(item, "instrumental") == 1)
                {
                    continue;
                }

                var candidateTitle = GetString(item, "trackName");
                var candidateArtist = GetString(item, "artistName");
                if (!IsSameTrack(title, artist, candidateTitle, candidateArtist))
                {
                    continue;
                }

                var candidateDuration = GetDouble(item, "duration");
                if (durationSeconds > 0
                    && candidateDuration > 0
                    && Math.Abs(candidateDuration - durationSeconds) > DurationToleranceSeconds)
                {
                    continue;
                }

                var diff = durationSeconds > 0 && candidateDuration > 0
                    ? (int)Math.Abs(candidateDuration - durationSeconds)
                    : 0;

                var synced = GetString(item, "syncedLyrics");
                if (!string.IsNullOrWhiteSpace(synced) && CountTimedLines(synced) >= 2)
                {
                    if (diff < bestSyncedDiff)
                    {
                        bestSyncedDiff = diff;
                        bestSynced = new ExternalLyricsResult(synced, true);
                    }

                    continue;
                }

                var plain = GetString(item, "plainLyrics");
                if (!string.IsNullOrWhiteSpace(plain) && diff < bestPlainDiff)
                {
                    bestPlainDiff = diff;
                    bestPlain = new ExternalLyricsResult(plain, false);
                }
            }

            return bestSynced ?? bestPlain ?? new ExternalLyricsResult(null, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new ExternalLyricsResult(null, false);
        }
    }

    private static async Task<ExternalLyricsResult> FetchMusixmatchAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = MusixmatchDesktop
                      + "?format=json&app_id=web-desktop-app-v1.0"
                      + "&subtitle_format=lrc"
                      + "&q_track=" + Uri.EscapeDataString(title.Trim())
                      + "&q_artist=" + Uri.EscapeDataString(artist.Trim());
            using var request = CreateRequest(
                url,
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
                + "AppleWebKit/537.36 (KHTML, like Gecko) "
                + "Chrome/131.0.0.0 Safari/537.36");
            using var response = await Http.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(response))
            {
                return new ExternalLyricsResult(null, false);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!TryObject(doc.RootElement, "message", out var message)
                || !TryObject(message, "body", out var body)
                || !TryObject(body, "macro_calls", out var calls))
            {
                return new ExternalLyricsResult(null, false);
            }

            if (message.TryGetProperty("header", out var header)
                && header.ValueKind == JsonValueKind.Object
                && header.TryGetProperty("status_code", out var status)
                && status.TryGetInt32(out var statusCode)
                && statusCode != 200)
            {
                return new ExternalLyricsResult(null, false);
            }

            if (!TryObject(calls, "matcher.track.get", out var matcher)
                || !TryObject(matcher, "message", out var matcherMessage)
                || !TryObject(matcherMessage, "body", out var matcherBody)
                || !TryObject(matcherBody, "track", out var track))
            {
                return new ExternalLyricsResult(null, false);
            }

            var candidateTitle = GetString(track, "track_name");
            var candidateArtist = GetString(track, "artist_name");
            if (!IsSameTrack(title, artist, candidateTitle, candidateArtist))
            {
                return new ExternalLyricsResult(null, false);
            }

            // Без длительности Musixmatch иногда отдаёт чужой/заглушечный трек
            // (например, один и тот же ролик для любого запроса). Требуем
            // реальную длительность и сверяем её с треком.
            var trackLength = GetDouble(track, "track_length");
            if (trackLength <= 0
                || (durationSeconds > 0 && Math.Abs(trackLength - durationSeconds) > 6))
            {
                return new ExternalLyricsResult(null, false);
            }

            if (GetLong(track, "instrumental") == 1
                || GetLong(track, "restricted") == 1)
            {
                return new ExternalLyricsResult(null, false);
            }

            if (matcherMessage.TryGetProperty("header", out var matcherHeader)
                && matcherHeader.ValueKind == JsonValueKind.Object
                && matcherHeader.TryGetProperty("confidence", out var confidence)
                && confidence.TryGetInt32(out var confidenceValue)
                && confidenceValue is > 0 and < 600)
            {
                return new ExternalLyricsResult(null, false);
            }

            if (TryObject(calls, "track.subtitles.get", out var subtitles)
                && TryObject(subtitles, "message", out var subtitleMessage)
                && TryObject(subtitleMessage, "body", out var subtitleBody)
                && subtitleBody.TryGetProperty("subtitle_list", out var list)
                && list.ValueKind == JsonValueKind.Array
                && list.GetArrayLength() > 0
                && list[0].ValueKind == JsonValueKind.Object
                && TryObject(list[0], "subtitle", out var subtitle)
                && subtitle.TryGetProperty("subtitle_body", out var syncedElement)
                && syncedElement.ValueKind == JsonValueKind.String)
            {
                var synced = syncedElement.GetString();
                if (!string.IsNullOrWhiteSpace(synced) && CountTimedLines(synced) >= 2)
                {
                    return new ExternalLyricsResult(synced, true);
                }
            }

            if (TryObject(calls, "track.lyrics.get", out var lyrics)
                && TryObject(lyrics, "message", out var lyricsMessage)
                && TryObject(lyricsMessage, "body", out var lyricsBody)
                && TryObject(lyricsBody, "lyrics", out var lyricsValue)
                && lyricsValue.TryGetProperty("lyrics_body", out var plainElement)
                && plainElement.ValueKind == JsonValueKind.String)
            {
                var plain = plainElement.GetString();
                if (IsUsablePlainLyrics(plain))
                {
                    return new ExternalLyricsResult(plain, false);
                }
            }

            return new ExternalLyricsResult(null, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new ExternalLyricsResult(null, false);
        }
    }

    private static async Task<ExternalLyricsResult> FetchNeteaseAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = Uri.EscapeDataString($"{artist} {title}".Trim());
            var searchUrl = "https://music.163.com/api/cloudsearch/pc?s=" + query
                            + "&type=1&limit=5&offset=0";
            using var searchRequest = CreateRequest(searchUrl, BrowserUserAgent);
            searchRequest.Headers.Referrer = new Uri("https://music.163.com/");
            searchRequest.Headers.TryAddWithoutValidation("Cookie", "appver=2.0.2; os=pc");
            using var searchResponse = await Http.SendAsync(searchRequest, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(searchResponse))
            {
                return new ExternalLyricsResult(null, false);
            }

            var searchJson = await searchResponse.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            using var searchDoc = JsonDocument.Parse(searchJson);
            if (!TryObject(searchDoc.RootElement, "result", out var resultElement)
                || !resultElement.TryGetProperty("songs", out var songs)
                || songs.ValueKind != JsonValueKind.Array)
            {
                return new ExternalLyricsResult(null, false);
            }

            var candidates = new List<(long Id, int Diff)>();
            foreach (var song in songs.EnumerateArray())
            {
                var id = GetLong(song, "id");
                if (id <= 0)
                {
                    continue;
                }

                var name = GetString(song, "name");
                var singer = ReadJoinedNames(song, "ar") ?? ReadJoinedNames(song, "artists");
                if (!IsSameTrack(title, artist, name, singer))
                {
                    continue;
                }

                var durationRaw = GetDouble(song, "dt");
                if (durationRaw <= 0)
                {
                    durationRaw = GetDouble(song, "duration");
                }

                var seconds = durationRaw > 10000 ? durationRaw / 1000.0 : durationRaw;
                if (durationSeconds > 0
                    && seconds > 0
                    && Math.Abs(seconds - durationSeconds) > 5)
                {
                    continue;
                }

                var diff = durationSeconds > 0 && seconds > 0
                    ? (int)Math.Abs(seconds - durationSeconds)
                    : 0;
                candidates.Add((id, diff));
            }

            foreach (var candidate in candidates.OrderBy(item => item.Diff).Take(2))
            {
                var lyricUrl = "https://music.163.com/api/song/lyric?id="
                               + candidate.Id.ToString(CultureInfo.InvariantCulture)
                               + "&lv=1&kv=1&tv=-1";
                using var lyricRequest = CreateRequest(lyricUrl, BrowserUserAgent);
                lyricRequest.Headers.Referrer = new Uri("https://music.163.com/");
                lyricRequest.Headers.TryAddWithoutValidation("Cookie", "appver=2.0.2; os=pc");
                using var lyricResponse = await Http.SendAsync(lyricRequest, cancellationToken)
                    .ConfigureAwait(false);
                if (!IsJson(lyricResponse))
                {
                    continue;
                }

                var lyricJson = await lyricResponse.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var lyricDoc = JsonDocument.Parse(lyricJson);
                if (!TryObject(lyricDoc.RootElement, "lrc", out var lrc))
                {
                    continue;
                }

                var text = GetString(lrc, "lyric");
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                text = text.TrimStart('\uFEFF').Trim();
                if (CountTimedLines(text) >= 2)
                {
                    return new ExternalLyricsResult(text, true);
                }

                var plain = ToPlainText(text);
                if (plain is not null)
                {
                    return new ExternalLyricsResult(plain, false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Источник недоступен — идём дальше.
        }

        return new ExternalLyricsResult(null, false);
    }

    private static async Task<ExternalLyricsResult> FetchKugouAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = Uri.EscapeDataString($"{artist} {title}".Trim());
            var searchUrl = "http://mobilecdn.kugou.com/api/v3/search/song?keyword=" + query
                            + "&page=1&pagesize=5&format=json&showtype=1";
            using var searchRequest = CreateRequest(searchUrl, BrowserUserAgent);
            using var searchResponse = await Http.SendAsync(searchRequest, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(searchResponse))
            {
                return new ExternalLyricsResult(null, false);
            }

            var searchJson = await searchResponse.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            using var searchDoc = JsonDocument.Parse(searchJson);
            if (!TryObject(searchDoc.RootElement, "data", out var data)
                || !data.TryGetProperty("info", out var info)
                || info.ValueKind != JsonValueKind.Array)
            {
                return new ExternalLyricsResult(null, false);
            }

            var candidates = new List<(string Hash, string Song, string Singer, int Duration, int Diff)>();
            foreach (var item in info.EnumerateArray())
            {
                var hash = GetString(item, "hash");
                var song = GetString(item, "songname");
                var singer = GetString(item, "singername");
                if (string.IsNullOrWhiteSpace(hash) || !IsSameTrack(title, artist, song, singer))
                {
                    continue;
                }

                var duration = (int)Math.Round(GetDouble(item, "duration"));
                if (durationSeconds > 0
                    && duration > 0
                    && Math.Abs(duration - durationSeconds) > 7)
                {
                    continue;
                }

                var diff = durationSeconds > 0 && duration > 0
                    ? Math.Abs(duration - durationSeconds)
                    : 0;
                candidates.Add((hash, song ?? title, singer ?? artist, duration, diff));
            }

            foreach (var candidate in candidates.OrderBy(item => item.Diff).Take(2))
            {
                var keyword = Uri.EscapeDataString($"{candidate.Singer} - {candidate.Song}");
                var krcUrl = "http://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword="
                             + keyword
                             + "&duration=" + candidate.Duration.ToString(CultureInfo.InvariantCulture)
                             + "&hash=" + Uri.EscapeDataString(candidate.Hash);
                using var krcRequest = CreateRequest(krcUrl, BrowserUserAgent);
                using var krcResponse = await Http.SendAsync(krcRequest, cancellationToken)
                    .ConfigureAwait(false);
                if (!IsJson(krcResponse))
                {
                    continue;
                }

                var krcJson = await krcResponse.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var krcDoc = JsonDocument.Parse(krcJson);
                if (!krcDoc.RootElement.TryGetProperty("candidates", out var krcCandidates)
                    || krcCandidates.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var krcCandidate in krcCandidates.EnumerateArray().Take(2))
                {
                    var id = GetString(krcCandidate, "id");
                    var accessKey = GetString(krcCandidate, "accesskey");
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey))
                    {
                        continue;
                    }

                    var downloadUrl = "http://lyrics.kugou.com/download?ver=1&client=pc&id="
                                      + Uri.EscapeDataString(id)
                                      + "&accesskey=" + Uri.EscapeDataString(accessKey)
                                      + "&fmt=lrc&charset=utf8";
                    using var downloadRequest = CreateRequest(downloadUrl, BrowserUserAgent);
                    using var downloadResponse = await Http.SendAsync(downloadRequest, cancellationToken)
                        .ConfigureAwait(false);
                    if (!IsJson(downloadResponse))
                    {
                        continue;
                    }

                    var downloadJson = await downloadResponse.Content.ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);
                    using var downloadDoc = JsonDocument.Parse(downloadJson);
                    var content = GetString(downloadDoc.RootElement, "content");
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        continue;
                    }

                    string text;
                    try
                    {
                        var bytes = Convert.FromBase64String(content);
                        text = new UTF8Encoding(false).GetString(bytes).TrimStart('\uFEFF').Trim();
                    }
                    catch (FormatException)
                    {
                        text = content.Trim();
                    }

                    if (CountTimedLines(text) >= 2)
                    {
                        return new ExternalLyricsResult(text, true);
                    }

                    var plain = ToPlainText(text);
                    if (plain is not null)
                    {
                        return new ExternalLyricsResult(plain, false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Источник недоступен — идём дальше.
        }

        return new ExternalLyricsResult(null, false);
    }

    private static async Task<ExternalLyricsResult> FetchQqAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = Uri.EscapeDataString($"{artist} {title}".Trim());
            var searchUrl = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?p=1&n=8&w="
                            + query + "&format=json&cr=1&new_json=1";
            using var searchRequest = CreateRequest(searchUrl, BrowserUserAgent);
            searchRequest.Headers.Referrer = new Uri("https://y.qq.com/");
            using var searchResponse = await Http.SendAsync(searchRequest, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(searchResponse))
            {
                return new ExternalLyricsResult(null, false);
            }

            var searchJson = await searchResponse.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            searchJson = TrimJsonP(searchJson);
            using var searchDoc = JsonDocument.Parse(searchJson);
            if (!TryObject(searchDoc.RootElement, "data", out var data)
                || !TryObject(data, "song", out var songObject)
                || !songObject.TryGetProperty("list", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return new ExternalLyricsResult(null, false);
            }

            var candidates = new List<(string Mid, int Diff)>();
            foreach (var song in list.EnumerateArray())
            {
                var mid = GetString(song, "mid") ?? GetString(song, "songmid");
                if (string.IsNullOrWhiteSpace(mid))
                {
                    continue;
                }

                var name = GetString(song, "title") ?? GetString(song, "name");
                var singer = ReadJoinedNames(song, "singer");
                if (!IsSameTrack(title, artist, name, singer))
                {
                    continue;
                }

                var interval = GetDouble(song, "interval");
                if (durationSeconds > 0
                    && interval > 0
                    && Math.Abs(interval - durationSeconds) > 5)
                {
                    continue;
                }

                var diff = durationSeconds > 0 && interval > 0
                    ? (int)Math.Abs(interval - durationSeconds)
                    : 0;
                candidates.Add((mid!, diff));
            }

            foreach (var candidate in candidates.OrderBy(item => item.Diff).Take(2))
            {
                var lyricUrl = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid="
                               + Uri.EscapeDataString(candidate.Mid)
                               + "&format=json&nobase64=1&g_tk=5381";
                using var lyricRequest = CreateRequest(lyricUrl, BrowserUserAgent);
                lyricRequest.Headers.Referrer = new Uri("https://y.qq.com/portal/player.html");
                using var lyricResponse = await Http.SendAsync(lyricRequest, cancellationToken)
                    .ConfigureAwait(false);
                if (!IsJson(lyricResponse))
                {
                    continue;
                }

                var lyricJson = await lyricResponse.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                lyricJson = TrimJsonP(lyricJson);
                using var lyricDoc = JsonDocument.Parse(lyricJson);
                var text = GetString(lyricDoc.RootElement, "lyric");
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                text = WebUtility.HtmlDecode(text).TrimStart('\uFEFF').Trim();
                if (CountTimedLines(text) >= 2)
                {
                    return new ExternalLyricsResult(text, true);
                }

                var plain = ToPlainText(text);
                if (plain is not null)
                {
                    return new ExternalLyricsResult(plain, false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // QQ Music может быть недоступен из сети пользователя — не критично.
        }

        return new ExternalLyricsResult(null, false);
    }

    private static async Task<ExternalLyricsResult> FetchMiguAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = Uri.EscapeDataString($"{artist} {title}".Trim());
            var searchUrl = "https://m.music.migu.cn/migu/remoting/scr_search_tag?rows=8&type=2&keyword="
                            + query + "&pgc=1";
            using var searchRequest = CreateRequest(searchUrl, BrowserUserAgent);
            searchRequest.Headers.Referrer = new Uri("https://m.music.migu.cn/");
            using var searchResponse = await Http.SendAsync(searchRequest, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(searchResponse))
            {
                return new ExternalLyricsResult(null, false);
            }

            var searchJson = await searchResponse.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            using var searchDoc = JsonDocument.Parse(TrimJsonP(searchJson));
            if (!searchDoc.RootElement.TryGetProperty("musics", out var musics)
                || musics.ValueKind != JsonValueKind.Array)
            {
                return new ExternalLyricsResult(null, false);
            }

            var candidates = new List<(string CopyrightId, int Diff)>();
            foreach (var music in musics.EnumerateArray())
            {
                var copyrightId = GetString(music, "copyrightId");
                if (string.IsNullOrWhiteSpace(copyrightId))
                {
                    continue;
                }

                var name = GetString(music, "songName") ?? GetString(music, "title");
                var singer = GetString(music, "singerName") ?? ReadJoinedNames(music, "singer");
                if (!IsSameTrack(title, artist, name, singer))
                {
                    continue;
                }

                var length = GetDouble(music, "length");
                if (durationSeconds > 0
                    && length > 0
                    && Math.Abs(length - durationSeconds) > 6)
                {
                    continue;
                }

                var diff = durationSeconds > 0 && length > 0
                    ? (int)Math.Abs(length - durationSeconds)
                    : 0;
                candidates.Add((copyrightId!, diff));
            }

            foreach (var candidate in candidates.OrderBy(item => item.Diff).Take(2))
            {
                var lyricUrl = "https://music.migu.cn/v3/api/music/audioPlayer/getLyric?copyrightId="
                               + Uri.EscapeDataString(candidate.CopyrightId);
                using var lyricRequest = CreateRequest(lyricUrl, BrowserUserAgent);
                lyricRequest.Headers.Referrer = new Uri("https://music.migu.cn/");
                using var lyricResponse = await Http.SendAsync(lyricRequest, cancellationToken)
                    .ConfigureAwait(false);
                if (!IsJson(lyricResponse))
                {
                    continue;
                }

                var lyricJson = await lyricResponse.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
                using var lyricDoc = JsonDocument.Parse(TrimJsonP(lyricJson));
                var text = GetString(lyricDoc.RootElement, "lyric");
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                text = text.TrimStart('\uFEFF').Trim();
                if (!text.Contains('[') && text.Length > 32)
                {
                    try
                    {
                        var decoded = new UTF8Encoding(false)
                            .GetString(Convert.FromBase64String(text))
                            .TrimStart('\uFEFF')
                            .Trim();
                        if (decoded.Contains('['))
                        {
                            text = decoded;
                        }
                    }
                    catch (FormatException)
                    {
                        // Текст не в base64 — оставляем как есть.
                    }
                }

                if (CountTimedLines(text) >= 2)
                {
                    return new ExternalLyricsResult(text, true);
                }

                var plain = ToPlainText(text);
                if (plain is not null)
                {
                    return new ExternalLyricsResult(plain, false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Migu может быть недоступен из сети пользователя — не критично.
        }

        return new ExternalLyricsResult(null, false);
    }

    private static string? ReadJoinedNames(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var name = GetString(item, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }
            else if (item.ValueKind == JsonValueKind.String
                     && item.GetString() is { Length: > 0 } stringName)
            {
                names.Add(stringName);
            }
        }

        return names.Count > 0 ? string.Join(", ", names) : null;
    }

    private static string TrimJsonP(string json)
    {
        var text = json.Trim();
        if (text.StartsWith('{') || text.StartsWith('['))
        {
            return text;
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : text;
    }

    private static string? ToPlainText(string lrc)
    {
        var builder = new StringBuilder();
        foreach (var raw in lrc.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = TimestampRegex.Replace(raw, string.Empty).Trim();
            if (line.Length == 0 || (line.StartsWith('[') && line.EndsWith(']')))
            {
                continue;
            }

            builder.AppendLine(line);
        }

        var text = builder.ToString().Trim();
        return IsUsablePlainLyrics(text) ? text : null;
    }

    private static bool IsUsablePlainLyrics(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 20)
        {
            return false;
        }

        var normalized = text.ToLowerInvariant();
        return !normalized.Contains("not authorized")
               && !normalized.Contains("not for commercial")
               && !normalized.Contains("lyrics powered by")
               && !normalized.Contains("lyrics not available")
               && !(text.Length < 200 && text.Contains("...", StringComparison.Ordinal));
    }

    private static bool IsSameTrack(
        string title,
        string artist,
        string? candidateTitle,
        string? candidateArtist)
    {
        var sourceTitle = Normalize(title);
        var otherTitle = Normalize(candidateTitle);
        if (sourceTitle.Length == 0 || otherTitle.Length == 0)
        {
            return false;
        }

        if (!string.Equals(sourceTitle, otherTitle, StringComparison.Ordinal))
        {
            var shorterTitle = Math.Min(sourceTitle.Length, otherTitle.Length);
            if (shorterTitle < 3
                || (!otherTitle.Contains(sourceTitle, StringComparison.Ordinal)
                    && !sourceTitle.Contains(otherTitle, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        // Ремиксы, live, instrumentals и т.п. — это другие версии с другим
        // текстом/таймингом; не подменяем ими оригинальный трек.
        if (HasArrangementConflict(title, candidateTitle))
        {
            return false;
        }

        if (IsUnknownArtist(artist))
        {
            return true;
        }

        return ArtistsMatch(artist, candidateArtist);
    }

    private static bool ArtistsMatch(string? sourceArtist, string? candidateArtist)
    {
        var sourceFull = Normalize(sourceArtist);
        if (sourceFull.Length == 0)
        {
            return true;
        }

        var candidateFull = Normalize(candidateArtist);
        if (candidateFull.Length == 0)
        {
            return false;
        }

        if (string.Equals(sourceFull, candidateFull, StringComparison.Ordinal))
        {
            return true;
        }

        var sourceParts = ArtistParts(sourceArtist);
        var candidateParts = ArtistParts(candidateArtist);
        if (sourceParts.Count == 0 || candidateParts.Count == 0)
        {
            return false;
        }

        if (sourceParts.Any(source => candidateParts.Any(candidate =>
                string.Equals(source, candidate, StringComparison.Ordinal))))
        {
            return true;
        }

        return sourceParts.Any(source => source.Length >= 4
                                         && candidateParts.Any(candidate => candidate.Length >= 4
                                             && (candidate.Contains(source, StringComparison.Ordinal)
                                                 || source.Contains(candidate, StringComparison.Ordinal))));
    }

    private static List<string> ArtistParts(string? artist)
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(artist) || IsUnknownArtist(artist))
        {
            return parts;
        }

        foreach (var raw in ArtistSeparatorRegex.Split(artist))
        {
            var normalized = Normalize(raw);
            if (normalized.Length > 0
                && !parts.Contains(normalized, StringComparer.Ordinal))
            {
                parts.Add(normalized);
            }
        }

        return parts;
    }

    private static bool IsUnknownArtist(string? artist)
    {
        var normalized = Normalize(artist);
        return normalized.Length == 0
               || normalized.Contains("неизвестныйисполнитель", StringComparison.Ordinal)
               || normalized.Contains("неизвестенисполнитель", StringComparison.Ordinal)
               || normalized is "unknown" or "unknownartist" or "variousartists" or "va" or "неизвестен";
    }

    private static bool HasArrangementConflict(string? sourceTitle, string? candidateTitle)
    {
        var sourceMarkers = ArrangementMarkers(sourceTitle);
        var candidateMarkers = ArrangementMarkers(candidateTitle);
        return !sourceMarkers.SetEquals(candidateMarkers);
    }

    private static HashSet<string> ArrangementMarkers(string? title)
    {
        var markers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(title))
        {
            return markers;
        }

        foreach (Match match in ArrangementRegex.Matches(title))
        {
            markers.Add(Regex.Replace(match.Value.ToLowerInvariant(), @"\s+", " "));
        }

        return markers;
    }

    private static string PrimaryArtist(string artist)
    {
        var value = artist ?? string.Empty;
        foreach (var separator in new[] { ",", " feat", " ft", " with ", " x ", " vs " })
        {
            var index = value.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                value = value[..index];
            }
        }

        return value.Trim();
    }

    private static string Normalize(string? value)
    {
        var text = (value ?? string.Empty)
            .ToLowerInvariant()
            .Replace("&", "and", StringComparison.Ordinal);

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static int CountTimedLines(string text) => TimestampRegex.Matches(text).Count;

    private static HttpRequestMessage CreateRequest(string url, string userAgent)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(userAgent);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static bool IsJson(HttpResponseMessage response)
    {
        // Некоторые API (например, поиск Kugou) отдают валидный JSON
        // с Content-Type: text/html. Не отбрасываем ответ по заголовку —
        // тело всё равно проверяется через JsonDocument.Parse.
        return response.IsSuccessStatusCode;
    }

    private static bool TryObject(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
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
                && long.TryParse(
                    value.GetString(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static double GetDouble(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String
                && double.TryParse(
                    value.GetString(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static string MakeKey(string artist, string title, int duration) =>
        Normalize(artist) + "|" + Normalize(title) + "|"
        + duration.ToString(CultureInfo.InvariantCulture);

    private static HttpClient CreateClient()
    {
        return new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(HttpBudgetSeconds),
        };
    }

    private static HttpClient CreateLrclibClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(1500),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            MaxConnectionsPerServer = 1,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All,
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
    }
}
