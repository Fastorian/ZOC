using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.App.Services;

public sealed record YouTubeVideo(
    string VideoId,
    string Title,
    string Channel,
    int DurationSeconds,
    long ViewCount = 0,
    bool VerifiedArtist = false);

/// <summary>
/// Быстрый поиск подходящего ролика YouTube без API-ключа и без скачивания видео.
/// </summary>
public static class YouTubeVideoService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> KeyGates = new();
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> BlockedIds = new();
    private static readonly SemaphoreSlim Gate = new(2, 2);
    private static readonly HashSet<string> OfficialChannelSuffixes = new(StringComparer.Ordinal)
    {
        "official",
        "vevo",
        "topic",
    };
    private static readonly TimeSpan FoundLifetime = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan MissLifetime = TimeSpan.FromSeconds(45);

    private sealed record CacheEntry(VideoCandidate? Video, DateTime At);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
            + "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9,en;q=0.7");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Cookie",
            "CONSENT=YES+cb.20210328-17-p0.ru+FX+123");
        return client;
    }

    public static void Invalidate(string artist, string title, string? videoId = null)
    {
        var key = VideoMatching.NormalizeKey((artist + " " + title).Trim());
        Cache.TryRemove(key, out _);
        if (videoId is { Length: 11 })
        {
            BlockedIds.GetOrAdd(key, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))
                [videoId] = 0;
        }
    }

    public static async Task<VideoCandidate?> FindAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken = default)
    {
        var query = (artist + " " + title).Trim();
        if (query.Length < 2 || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var key = VideoMatching.NormalizeKey(query);
        var blocked = BlockedIds.TryGetValue(key, out var blockedSet)
            ? new HashSet<string>(blockedSet.Keys, StringComparer.Ordinal)
            : null;
        if (TryGetCached(key, out var cachedVideo)
            && (cachedVideo is null
                || blocked is null
                || !blocked.Contains(cachedVideo.VideoId)))
        {
            return cachedVideo;
        }

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(TimeSpan.FromSeconds(9));
        var searchToken = budgetCts.Token;

        var keyGate = KeyGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        var keyAcquired = false;
        var globalAcquired = false;
        try
        {
            await keyGate.WaitAsync(searchToken).ConfigureAwait(false);
            keyAcquired = true;
            if (TryGetCached(key, out cachedVideo)
                && (cachedVideo is null
                    || blocked is null
                    || !blocked.Contains(cachedVideo.VideoId)))
            {
                return cachedVideo;
            }

            await Gate.WaitAsync(searchToken).ConfigureAwait(false);
            globalAcquired = true;
            blocked = BlockedIds.TryGetValue(key, out blockedSet)
                ? new HashSet<string>(blockedSet.Keys, StringComparer.Ordinal)
                : null;
            var candidates = new List<YouTubeVideo>();
            YouTubeVideo? best = null;
            var bestScore = int.MinValue;
            YouTubeVideo? bestOfficial = null;
            var bestOfficialScore = int.MinValue;
            YouTubeVideo? bestFallback = null;
            var bestFallbackScore = int.MinValue;
            var emptyQueries = 0;
            var sawCandidates = false;
            var budgetExpired = false;
            foreach (var searchQuery in VideoMatching.BuildQueries(artist, title))
            {
                try
                {
                    candidates = await SearchInnertubeAsync(searchQuery, searchToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Истёк общий бюджет поиска: сохраняем уже найденное.
                    budgetExpired = true;
                    break;
                }
                catch (Exception) when (!searchToken.IsCancellationRequested)
                {
                    candidates = new List<YouTubeVideo>();
                }

                if (candidates.Count == 0)
                {
                    try
                    {
                        candidates = await SearchHtmlAsync(searchQuery, searchToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        budgetExpired = true;
                        break;
                    }
                    catch (Exception) when (!searchToken.IsCancellationRequested)
                    {
                        candidates = new List<YouTubeVideo>();
                    }
                }

                if (candidates.Count == 0)
                {
                    // Поиск, похоже, недоступен: не тратим время на остальные варианты.
                    if (++emptyQueries >= 2)
                    {
                        break;
                    }

                    continue;
                }

                emptyQueries = 0;
                sawCandidates = true;
                var result = EvaluateCandidates(
                    candidates,
                    artist,
                    title,
                    durationSeconds,
                    searchQuery,
                    blocked);

                // Официальный ролик найден — дальше искать не нужно.
                if (result.Official is not null)
                {
                    if (result.OfficialScore > bestOfficialScore)
                    {
                        bestOfficial = result.Official;
                        bestOfficialScore = result.OfficialScore;
                    }

                    if (result.OfficialScore >= 500
                        && VideoMatching.IsCleanClipTitleFor(result.Official.Title, title))
                    {
                        best = result.Official;
                        bestScore = result.OfficialScore;
                        break;
                    }
                }

                if (result.Fallback is not null && result.FallbackScore > bestFallbackScore)
                {
                    bestFallback = result.Fallback;
                    bestFallbackScore = result.FallbackScore;
                }

                // Уверенное совпадение по общему поиску: не тратим время на остальные варианты.
                // Порог 450 пропускает и официальные клипы, и качественные загрузки клипов,
                // не дожидаясь следующих поисковых запросов (это экономит секунды).
                if (bestFallback is not null
                    && bestFallbackScore >= 450
                    && VideoMatching.IsCleanClipTitleFor(bestFallback.Title, title))
                {
                    best = bestFallback;
                    bestScore = bestFallbackScore;
                    break;
                }
            }

            if (best is null)
            {
                // Чистый клип важнее «официального» аудио/лирик-видео:
                // не даём не-клипу с официального канала перекрыть нормальный клип.
                var officialAvailable = bestOfficial is not null;
                var fallbackAvailable = bestFallback is not null && bestFallbackScore >= 20;
                if (officialAvailable && fallbackAvailable)
                {
                    var officialClean = VideoMatching.IsCleanClipTitleFor(bestOfficial!.Title, title);
                    var fallbackClean = VideoMatching.IsCleanClipTitleFor(bestFallback!.Title, title);
                    if (fallbackClean && (!officialClean || bestFallbackScore > bestOfficialScore))
                    {
                        best = bestFallback;
                        bestScore = bestFallbackScore;
                    }
                    else
                    {
                        best = bestOfficial;
                        bestScore = bestOfficialScore;
                    }
                }
                else if (officialAvailable)
                {
                    best = bestOfficial;
                    bestScore = bestOfficialScore;
                }
                else if (fallbackAvailable)
                {
                    best = bestFallback;
                    bestScore = bestFallbackScore;
                }
            }

            if (best is not null
                && BlockedIds.TryGetValue(key, out var nowBlocked)
                && nowBlocked.ContainsKey(best.VideoId))
            {
                // Заблокированный ролик не кэшируем как «ничего не найдено» — следующий запрос подберёт другой.
                return null;
            }

            if (best is null && (budgetExpired || !sawCandidates))
            {
                // Пустая выдача скорее сбой/ограничение, чем реальное «видео нет».
                return null;
            }

            var match = best is null
                ? null
                : new VideoCandidate(
                    VideoSource.YouTube,
                    best.VideoId,
                    best.Title,
                    best.Channel,
                    best.DurationSeconds,
                    best.ViewCount,
                    best.VerifiedArtist,
                    Math.Max(0, bestScore));
            Cache[key] = new CacheEntry(match, DateTime.UtcNow);
            PruneCache();
            return match;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            // Истёк общий бюджет поиска: не кэшируем, чтобы повторить позже.
            return null;
        }
        catch (Exception)
        {
            // Сетевые ошибки не кэшируем: при следующем запросе поиск повторится.
            return null;
        }
        finally
        {
            if (globalAcquired)
            {
                Gate.Release();
            }

            if (keyAcquired)
            {
                keyGate.Release();
                if (keyGate.CurrentCount == 1)
                {
                    KeyGates.TryRemove(key, out _);
                }
            }
        }
    }

    private static void PruneCache()
    {
        if (Cache.Count < 300)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var pair in Cache)
        {
            var lifetime = pair.Value.Video is null ? MissLifetime : FoundLifetime;
            if (now - pair.Value.At > lifetime)
            {
                Cache.TryRemove(pair.Key, out _);
            }
        }

        if (Cache.Count <= 800)
        {
            return;
        }

        foreach (var key in Cache
                     .OrderBy(pair => pair.Value.At)
                     .Take(Cache.Count - 600)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            Cache.TryRemove(key, out _);
        }
    }

    private static bool TryGetCached(string key, out VideoCandidate? video)
    {
        if (Cache.TryGetValue(key, out var entry))
        {
            var lifetime = entry.Video is null ? MissLifetime : FoundLifetime;
            if (DateTime.UtcNow - entry.At < lifetime)
            {
                video = entry.Video;
                return true;
            }
        }

        video = null;
        return false;
    }

    private static async Task<List<YouTubeVideo>> SearchInnertubeAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            context = new
            {
                client = new
                {
                    clientName = "WEB",
                    clientVersion = "2.20250101.00.00",
                    hl = "ru",
                    gl = "RU",
                },
            },
            query,
            @params = "EgIQAQ%3D%3D",
        });

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://www.youtube.com/youtubei/v1/search?key=AIzaSyAO_FJ2SlqU8Q4STEHLGCilw_Y9_11qcW8&prettyPrint=false");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");

        using var response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new List<YouTubeVideo>();
        }

        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var doc = await JsonDocument
            .ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return ParseRenderers(doc.RootElement);
    }

    private static async Task<List<YouTubeVideo>> SearchHtmlAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var url = "https://www.youtube.com/results?search_query="
                  + Uri.EscapeDataString(query)
                  + "&sp=EgIQAQ%253D%253D&hl=ru&gl=RU";
        var html = await Http
            .GetStringAsync(url, cancellationToken)
            .ConfigureAwait(false);

        var marker = html.IndexOf("ytInitialData", StringComparison.Ordinal);
        if (marker >= 0)
        {
            var brace = html.IndexOf('{', marker);
            if (brace >= 0)
            {
                var json = ExtractJsonObject(html, brace);
                if (json is not null)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        var parsed = ParseRenderers(doc.RootElement);
                        if (parsed.Count > 0)
                        {
                            return parsed;
                        }
                    }
                    catch (JsonException)
                    {
                        // Ниже останется запасной разбор по videoId.
                    }
                }
            }
        }

        return new List<YouTubeVideo>();
    }

    private static List<YouTubeVideo> ParseRenderers(JsonElement element)
    {
        var result = new List<YouTubeVideo>();
        Visit(element, result);
        return result;
    }

    private static void Visit(JsonElement element, List<YouTubeVideo> result)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("videoRenderer", out var renderer)
                && renderer.ValueKind == JsonValueKind.Object)
            {
                var video = ParseRenderer(renderer);
                if (video is not null
                    && result.All(item => item.VideoId != video.VideoId))
                {
                    result.Add(video);
                }
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    Visit(property.Value, result);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Visit(item, result);
            }
        }
    }

    private static YouTubeVideo? ParseRenderer(JsonElement renderer)
    {
        if (!renderer.TryGetProperty("videoId", out var idElement)
            || idElement.ValueKind != JsonValueKind.String
            || idElement.GetString() is not { Length: 11 } id)
        {
            return null;
        }

        var title = ReadRuns(renderer, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var channel = ReadRuns(renderer, "ownerText");
        if (renderer.TryGetProperty("upcomingEventData", out _))
        {
            return null;
        }

        var duration = 0;
        if (renderer.TryGetProperty("lengthText", out var length)
            && length.ValueKind == JsonValueKind.Object
            && length.TryGetProperty("simpleText", out var simple)
            && simple.ValueKind == JsonValueKind.String)
        {
            duration = ParseDuration(simple.GetString());
        }

        if (duration <= 0)
        {
            // Прямые эфиры, премьеры и ролики без длительности не подходят под клип.
            return null;
        }

        var badgeText = string.Empty;
        if (renderer.TryGetProperty("badges", out var badges)
            && badges.ValueKind == JsonValueKind.Array)
        {
            badgeText += badges.GetRawText();
        }

        if (renderer.TryGetProperty("thumbnailOverlays", out var overlays)
            && overlays.ValueKind == JsonValueKind.Array)
        {
            badgeText += overlays.GetRawText();
        }

        if (badgeText.Contains("LIVE", StringComparison.OrdinalIgnoreCase)
            || badgeText.Contains("ПРЯМОЙ ЭФИР", StringComparison.OrdinalIgnoreCase)
            || badgeText.Contains("LIVE_NOW", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var verifiedArtist = false;
        if (renderer.TryGetProperty("ownerBadges", out var ownerBadges)
            && ownerBadges.ValueKind == JsonValueKind.Array)
        {
            var ownerText = ownerBadges.GetRawText();
            verifiedArtist = ownerText.Contains("VERIFIED_ARTIST", StringComparison.OrdinalIgnoreCase)
                              || ownerText.Contains(
                                  "Официальный канал исполнителя",
                                  StringComparison.OrdinalIgnoreCase)
                              || ownerText.Contains(
                                  "Official Artist Channel",
                                  StringComparison.OrdinalIgnoreCase);
        }

        var views = ParseViewCount(ReadRuns(renderer, "viewCountText"));
        if (views == 0)
        {
            views = ParseViewCount(ReadRuns(renderer, "shortViewCountText"));
        }

        return new YouTubeVideo(
            id,
            title,
            channel,
            duration,
            views,
            verifiedArtist);
    }

    private static long ParseViewCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var lowered = text
            .ToLowerInvariant()
            .Replace('\u00A0', ' ')
            .Replace('\u202F', ' ');
        var number = Regex.Match(lowered, @"[\d\s.,]+");
        if (!number.Success)
        {
            return 0;
        }

        var rest = lowered[(number.Index + number.Length)..];
        var multiplier = 1.0;
        if (rest.Contains("млрд", StringComparison.Ordinal)
            || rest.Contains("billion", StringComparison.Ordinal)
            || Regex.IsMatch(rest, @"(^|\s)b"))
        {
            multiplier = 1_000_000_000;
        }
        else if (rest.Contains("млн", StringComparison.Ordinal)
                 || rest.Contains("million", StringComparison.Ordinal)
                 || Regex.IsMatch(rest, @"(^|\s)m"))
        {
            multiplier = 1_000_000;
        }
        else if (rest.Contains("тыс", StringComparison.Ordinal)
                 || rest.Contains("thousand", StringComparison.Ordinal)
                 || Regex.IsMatch(rest, @"(^|\s)k"))
        {
            multiplier = 1_000;
        }

        var digits = number.Value.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (multiplier > 1)
        {
            var separator = Math.Max(digits.LastIndexOf('.'), digits.LastIndexOf(','));
            if (separator >= 0)
            {
                var fraction = new string(
                    digits[(separator + 1)..].Where(char.IsDigit).ToArray());
                if (fraction.Length is >= 1 and <= 2)
                {
                    var integer = new string(digits[..separator].Where(char.IsDigit).ToArray());
                    digits = integer + "." + fraction;
                }
                else
                {
                    digits = new string(digits.Where(char.IsDigit).ToArray());
                }
            }
            else
            {
                digits = new string(digits.Where(char.IsDigit).ToArray());
            }

            return double.TryParse(
                digits,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value)
                ? (long)Math.Round(value * multiplier)
                : 0;
        }

        digits = new string(digits.Where(char.IsDigit).ToArray());
        return long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var views)
            ? views
            : 0;
    }

    private static string ReadRuns(JsonElement renderer, string name)
    {
        if (!renderer.TryGetProperty(name, out var title)
            || title.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (title.TryGetProperty("simpleText", out var simple)
            && simple.ValueKind == JsonValueKind.String)
        {
            return simple.GetString() ?? string.Empty;
        }

        if (title.TryGetProperty("runs", out var runs)
            && runs.ValueKind == JsonValueKind.Array)
        {
            return string.Concat(runs.EnumerateArray()
                .Select(run => run.TryGetProperty("text", out var text)
                               && text.ValueKind == JsonValueKind.String
                    ? text.GetString()
                    : string.Empty));
        }

        return string.Empty;
    }

    private static int ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var parts = text.Split(':');
        var total = 0;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return 0;
            }

            total = total * 60 + value;
        }

        return total;
    }

    private static (YouTubeVideo? Official, int OfficialScore, YouTubeVideo? Fallback, int FallbackScore)
        EvaluateCandidates(
            IReadOnlyList<YouTubeVideo> candidates,
            string artist,
            string title,
            int durationSeconds,
            string query,
            IReadOnlySet<string>? blocked = null)
    {
        if (candidates.Count == 0)
        {
            return (null, int.MinValue, null, int.MinValue);
        }

        var wantedTitle = VideoMatching.Normalize(VideoMatching.FeatProdRegex.Replace(title, string.Empty));
        if (wantedTitle.Length == 0)
        {
            wantedTitle = VideoMatching.Normalize(title);
        }

        var wantedArtist = VideoMatching.Normalize(artist);
        var wantedQuery = VideoMatching.Normalize(query);
        var wantedTitleLatin = VideoMatching.Transliterate(wantedTitle);
        var wantedArtistLatin = VideoMatching.Transliterate(wantedArtist);
        var wantedQueryLatin = VideoMatching.Transliterate(wantedQuery);
        var aliasesLatin = VideoMatching.SplitArtistAliases(artist)
            .Select(VideoMatching.Transliterate)
            .Where(alias => alias.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var aliasCompacts = aliasesLatin
            .Select(VideoMatching.Compact)
            .Where(alias => alias.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        YouTubeVideo? officialBest = null;
        var officialScore = int.MinValue;
        YouTubeVideo? fallbackBest = null;
        var fallbackScore = int.MinValue;

        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            if (blocked is not null && blocked.Contains(candidate.VideoId))
            {
                continue;
            }

            var candidateTitle = VideoMatching.Normalize(candidate.Title);
            var candidateChannel = VideoMatching.Normalize(candidate.Channel);
            if (candidateTitle.Length == 0)
            {
                continue;
            }

            var candidateTitleLatin = VideoMatching.Transliterate(candidateTitle);
            var candidateChannelLatin = VideoMatching.Transliterate(candidateChannel);
            var titleScore = VideoMatching.TitleScore(candidateTitleLatin, wantedTitleLatin);
            var isTopic = candidateChannelLatin.EndsWith("topic", StringComparison.Ordinal);
            var channelMatchesArtist = aliasesLatin.Any(alias => alias.Length >= 3
                && VideoMatching.MatchesAlias(candidateChannelLatin, alias));
            var isOfficial = !isTopic
                             && (IsOfficialChannel(candidateChannelLatin, aliasCompacts)
                                 || (candidate.VerifiedArtist && channelMatchesArtist));
            var matchesArtist = aliasesLatin.Any(alias => alias.Length >= 3
                && (VideoMatching.MatchesAlias(candidateTitleLatin, alias)
                    || VideoMatching.MatchesAlias(candidateChannelLatin, alias)));
            if (!isOfficial && candidate.VerifiedArtist && !channelMatchesArtist)
            {
                // Верифицированный канал другого артиста не должен подменять трек.
                continue;
            }
            if (titleScore < 40 || VideoMatching.IsJunkTitle(candidate.Title))
            {
                continue;
            }

            if (durationSeconds > 0
                && candidate.DurationSeconds > 0
                && Math.Abs(durationSeconds - candidate.DurationSeconds) > 90)
            {
                // Часовые нарезки, компиляции и совсем другие ролики не должны подменять клип.
                continue;
            }

            var score = ScoreCandidate(
                candidate,
                candidateTitleLatin,
                candidateChannelLatin,
                wantedTitleLatin,
                wantedArtistLatin,
                wantedQueryLatin,
                aliasesLatin,
                durationSeconds,
                isOfficial);

            if (!isOfficial && !matchesArtist)
            {
                // Чужой исполнитель не должен подменять трек даже при больших просмотрах.
                continue;
            }

            if (!isOfficial && !VideoMatching.HasClipMarker(candidate.Title))
            {
                // Не официальный канал: пропускаем только явно помеченный клип
                // («official video», «клип», «премьера»). Пародии, «спел ...»,
                // фан-версии и случайные ролики не попадают в выдачу.
                continue;
            }

            // Первые результаты поиска обычно релевантнее.
            score += Math.Max(0, 90 - index * 10);

            if (isOfficial)
            {
                if (score > officialScore)
                {
                    officialScore = score;
                    officialBest = candidate;
                }
            }
            else if (score > fallbackScore)
            {
                fallbackScore = score;
                fallbackBest = candidate;
            }
        }

        // Сначала ролик с канала самого исполнителя; общий поиск — только если его нет.
        return (officialBest, officialScore, fallbackBest, fallbackScore);
    }

    private static int ScoreCandidate(
        YouTubeVideo candidate,
        string candidateTitle,
        string candidateChannel,
        string wantedTitle,
        string wantedArtist,
        string wantedQuery,
        IReadOnlyList<string> aliases,
        int durationSeconds,
        bool isOfficial)
    {
        var score = VideoMatching.TitleScore(candidateTitle, wantedTitle);

        if (wantedArtist.Length > 0
            && (candidateTitle.Contains(wantedArtist, StringComparison.Ordinal)
                || candidateChannel.Contains(wantedArtist, StringComparison.Ordinal)))
        {
            score += 80;
        }
        else if (aliases.Any(alias => alias.Length >= 3
            && (VideoMatching.MatchesAlias(candidateTitle, alias)
                || VideoMatching.MatchesAlias(candidateChannel, alias))))
        {
            score += 55;
        }

        var artistCompact = VideoMatching.Compact(wantedArtist);
        var channelCompact = VideoMatching.Compact(candidateChannel);
        if (artistCompact.Length >= 2)
        {
            if (string.Equals(channelCompact, artistCompact, StringComparison.Ordinal))
            {
                score += candidate.VerifiedArtist ? 500 : 120;
            }
            else if (artistCompact.Length >= 4
                     && channelCompact.StartsWith(artistCompact, StringComparison.Ordinal))
            {
                score += isOfficial ? 260 : 40;
            }
            else if (artistCompact.Length >= 4
                     && channelCompact.Contains(artistCompact, StringComparison.Ordinal))
            {
                score += 80;
            }
        }

        if (isOfficial)
        {
            score += 300;
        }

        if (candidateChannel.EndsWith("topic", StringComparison.Ordinal))
        {
            // Автогенерируемый аудиоканал (обложка вместо клипа): сильно уступает настоящему клипу.
            score -= 220;
        }

        if (candidateTitle.Contains(wantedQuery, StringComparison.Ordinal))
        {
            score += 30;
        }

        // Штрафы за каверы, ремиксы, лирик-видео, реакции и прочий не-клип —
        // те же правила, что и для Rutube, чтобы оценки источников были сопоставимы.
        score += VideoMatching.TitlePenalty(candidateTitle, isOfficial);

        if (candidateTitle.Contains("klip", StringComparison.Ordinal)
            || candidateTitle.Contains("клип", StringComparison.Ordinal)
            || candidateTitle.Contains("videoklip", StringComparison.Ordinal)
            || candidateTitle.Contains("official video", StringComparison.Ordinal)
            || candidateTitle.Contains("music video", StringComparison.Ordinal)
            || candidateTitle.Contains("premiere", StringComparison.Ordinal)
            || candidateTitle.Contains("premera", StringComparison.Ordinal)
            || candidate.Title.Contains("M/V", StringComparison.OrdinalIgnoreCase))
        {
            score += 15;
        }

        score += VideoMatching.DurationScore(candidate.DurationSeconds, durationSeconds);
        score += VideoMatching.PopularityScore(candidate.ViewCount);
        return score;
    }

    private static bool IsOfficialChannel(
        string candidateChannel,
        IReadOnlyList<string> aliasCompacts)
    {
        var channelCompact = VideoMatching.Compact(candidateChannel);
        if (channelCompact.Length < 2
            || channelCompact.EndsWith("topic", StringComparison.Ordinal))
        {
            // «Artist - Topic» — автогенерируемый аудиоканал, а не клип.
            return false;
        }

        foreach (var alias in aliasCompacts)
        {
            if (string.Equals(channelCompact, alias, StringComparison.Ordinal))
            {
                return true;
            }

            // «officialpsy», «psy official» и подобные официальные каналы.
            if (alias.Length >= 3
                && (string.Equals(channelCompact, "official" + alias, StringComparison.Ordinal)
                    || channelCompact.StartsWith("official" + alias, StringComparison.Ordinal)
                    || string.Equals(channelCompact, alias + "official", StringComparison.Ordinal)))
            {
                return true;
            }

            if (alias.Length >= 4
                && channelCompact.StartsWith(alias, StringComparison.Ordinal)
                && OfficialChannelSuffixes.Contains(channelCompact[alias.Length..]))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractJsonObject(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return text[start..(i + 1)];
                }
            }
        }

        return null;
    }
}
