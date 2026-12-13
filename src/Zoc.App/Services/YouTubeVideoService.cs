using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex FeatProdRegex = new(
        @"\s*[\(\[\{][^\)\]\}]*(?:feat|ft|featuring|prod|при\s+участии)[^\)\]\}]*[\)\]\}]"
        + @"|\s+(?:feat|ft|featuring|prod)\.?\s+.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArtistSeparatorRegex = new(
        @"\s*(?:[,;]|&|/|\+|\bfeaturing\b\.?|\bfeat\b\.?|\bft\b\.?|\bvs\b\.?|\bпри\s+участии\b|\bx\s+)\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> OfficialChannelSuffixes = new(StringComparer.Ordinal)
    {
        "official",
        "vevo",
        "topic",
    };
    private static readonly TimeSpan FoundLifetime = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan MissLifetime = TimeSpan.FromMinutes(5);

    private sealed record CacheEntry(YouTubeVideo? Video, DateTime At);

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
        var key = NormalizeKey((artist + " " + title).Trim());
        Cache.TryRemove(key, out _);
        if (videoId is { Length: 11 })
        {
            BlockedIds.GetOrAdd(key, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))
                [videoId] = 0;
        }
    }

    public static async Task<YouTubeVideo?> FindAsync(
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

        var key = NormalizeKey(query);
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
            YouTubeVideo? bestOfficial = null;
            var bestOfficialScore = int.MinValue;
            YouTubeVideo? bestFallback = null;
            var bestFallbackScore = int.MinValue;
            var emptyQueries = 0;
            var sawCandidates = false;
            var budgetExpired = false;
            foreach (var searchQuery in BuildQueries(artist, title))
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
                        && IsCleanClipTitle(result.Official.Title))
                    {
                        best = result.Official;
                        break;
                    }
                }

                if (result.Fallback is not null && result.FallbackScore > bestFallbackScore)
                {
                    bestFallback = result.Fallback;
                    bestFallbackScore = result.FallbackScore;
                }

                // Уверенное совпадение по общему поиску: не тратим время на остальные варианты.
                if (bestFallback is not null
                    && bestFallbackScore >= 600
                    && IsCleanClipTitle(bestFallback.Title))
                {
                    best = bestFallback;
                    break;
                }
            }

            best ??= bestOfficial;
            best ??= bestFallbackScore >= 20 ? bestFallback : null;
            if (best is not null
                && BlockedIds.TryGetValue(key, out var nowBlocked)
                && nowBlocked.ContainsKey(best.VideoId))
            {
                best = null;
            }

            if (best is null && (budgetExpired || !sawCandidates))
            {
                // Пустая выдача скорее сбой/ограничение, чем реальное «видео нет».
                return null;
            }

            Cache[key] = new CacheEntry(best, DateTime.UtcNow);
            return best;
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

    private static bool TryGetCached(string key, out YouTubeVideo? video)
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
        var duration = 0;
        if (renderer.TryGetProperty("lengthText", out var length)
            && length.ValueKind == JsonValueKind.Object
            && length.TryGetProperty("simpleText", out var simple)
            && simple.ValueKind == JsonValueKind.String)
        {
            duration = ParseDuration(simple.GetString());
        }

        if (renderer.TryGetProperty("badges", out var badges)
            && badges.ValueKind == JsonValueKind.Array)
        {
            var badgeText = badges.GetRawText();
            if (badgeText.Contains("LIVE", StringComparison.OrdinalIgnoreCase)
                || badgeText.Contains("ПРЯМОЙ ЭФИР", StringComparison.OrdinalIgnoreCase)
                || badgeText.Contains("LIVE_NOW", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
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

        var wantedTitle = Normalize(FeatProdRegex.Replace(title, string.Empty));
        if (wantedTitle.Length == 0)
        {
            wantedTitle = Normalize(title);
        }

        var wantedArtist = Normalize(artist);
        var wantedQuery = Normalize(query);
        var wantedTitleLatin = Transliterate(wantedTitle);
        var wantedArtistLatin = Transliterate(wantedArtist);
        var wantedQueryLatin = Transliterate(wantedQuery);
        var aliasesLatin = SplitArtistAliases(artist)
            .Select(Transliterate)
            .Where(alias => alias.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var aliasCompacts = aliasesLatin
            .Select(Compact)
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

            var candidateTitle = Normalize(candidate.Title);
            var candidateChannel = Normalize(candidate.Channel);
            if (candidateTitle.Length == 0)
            {
                continue;
            }

            var candidateTitleLatin = Transliterate(candidateTitle);
            var candidateChannelLatin = Transliterate(candidateChannel);
            var titleScore = TitleScore(candidateTitleLatin, wantedTitleLatin);
            var isTopic = candidateChannelLatin.EndsWith("topic", StringComparison.Ordinal);
            var channelMatchesArtist = aliasesLatin.Any(alias => alias.Length >= 3
                && MatchesAlias(candidateChannelLatin, alias));
            var isOfficial = !isTopic
                             && candidate.VerifiedArtist
                             && (IsOfficialChannel(candidateChannelLatin, aliasCompacts)
                                 || channelMatchesArtist);
            var matchesArtist = aliasesLatin.Any(alias => alias.Length >= 3
                && (MatchesAlias(candidateTitleLatin, alias)
                    || MatchesAlias(candidateChannelLatin, alias)));
            if (!isOfficial && candidate.VerifiedArtist && !channelMatchesArtist)
            {
                // Верифицированный канал другого артиста не должен подменять трек.
                continue;
            }
            if (titleScore < 40)
            {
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

    private static bool HasWord(string text, string word) =>
        (" " + text + " ").Contains(" " + word + " ", StringComparison.Ordinal);

    private static bool MatchesAlias(string text, string alias)
    {
        if (alias.Length == 0)
        {
            return false;
        }

        if (alias.Contains(' '))
        {
            if (text.Contains(alias, StringComparison.Ordinal))
            {
                return true;
            }

            // «A$AP Rocky» → «asap rocky», а канал может быть «asaprockyuptown».
            return Compact(text).Contains(Compact(alias), StringComparison.Ordinal);
        }

        if (HasWord(text, alias))
        {
            return true;
        }

        if (alias.Length < 6)
        {
            return false;
        }

        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Math.Abs(word.Length - alias.Length) <= 1
                && Levenshtein(word, alias) <= 1)
            {
                return true;
            }
        }

        return false;
    }

    private static int Levenshtein(string left, string right)
    {
        var previous = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= left.Length; i++)
        {
            var current = new int[right.Length + 1];
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            previous = current;
        }

        return previous[right.Length];
    }

    private static bool IsCleanClipTitle(string title)
    {
        var text = Normalize(title);
        return !(HasWord(text, "remix")
                 || text.Contains("ремикс", StringComparison.Ordinal)
                 || HasWord(text, "cover")
                 || text.Contains("кавер", StringComparison.Ordinal)
                 || text.Contains("karaoke", StringComparison.Ordinal)
                 || text.Contains("караоке", StringComparison.Ordinal)
                 || HasWord(text, "live")
                 || HasWord(text, "audio")
                 || HasWord(text, "lyrics")
                 || HasWord(text, "lyric")
                 || text.Contains("sliv", StringComparison.Ordinal)
                 || text.Contains("слив", StringComparison.Ordinal)
                 || text.Contains("nightcore", StringComparison.Ordinal)
                 || text.Contains("slowed", StringComparison.Ordinal));
    }

    private static int TitleScore(string candidateTitle, string wantedTitle)
    {
        if (candidateTitle.Contains(wantedTitle, StringComparison.Ordinal))
        {
            return 120;
        }

        return Tokenize(wantedTitle).Count(token =>
            candidateTitle.Contains(token, StringComparison.Ordinal)) * 18;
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
        var score = TitleScore(candidateTitle, wantedTitle);

        if (wantedArtist.Length > 0
            && (candidateTitle.Contains(wantedArtist, StringComparison.Ordinal)
                || candidateChannel.Contains(wantedArtist, StringComparison.Ordinal)))
        {
            score += 80;
        }
        else if (aliases.Any(alias => alias.Length >= 3
            && (MatchesAlias(candidateTitle, alias)
                || MatchesAlias(candidateChannel, alias))))
        {
            score += 55;
        }

        var artistCompact = Compact(wantedArtist);
        var channelCompact = Compact(candidateChannel);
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
            // Автогенерируемый аудиоканал: предпочитаем настоящий клип.
            score -= 80;
        }

        // Каверы, караоке и «ночные» версии не должны обгонять официальный клип.
        if (HasWord(candidateTitle, "cover")
            || candidateTitle.Contains("кавер", StringComparison.Ordinal)
            || candidateTitle.Contains("kaver", StringComparison.Ordinal)
            || candidateTitle.Contains("karaoke", StringComparison.Ordinal)
            || candidateTitle.Contains("караоке", StringComparison.Ordinal)
            || candidateTitle.Contains("instrumental", StringComparison.Ordinal)
            || candidateTitle.Contains("nightcore", StringComparison.Ordinal)
            || candidateTitle.Contains("slowed", StringComparison.Ordinal)
            || candidateTitle.Contains("reverb", StringComparison.Ordinal)
            || candidateTitle.Contains("tribute", StringComparison.Ordinal)
            || candidateTitle.Contains("parody", StringComparison.Ordinal))
        {
            score -= 60;
        }

        if (candidateTitle.Contains("remix", StringComparison.Ordinal)
            || candidateTitle.Contains("ремикс", StringComparison.Ordinal)
            || candidateTitle.Contains("remiks", StringComparison.Ordinal)
            || candidateTitle.Contains("mashup", StringComparison.Ordinal)
            || candidateTitle.Contains("speed up", StringComparison.Ordinal)
            || candidateTitle.Contains("sped up", StringComparison.Ordinal))
        {
            score -= 150;
        }

        if (candidateTitle.Contains("sliv", StringComparison.Ordinal)
            || candidateTitle.Contains("слив", StringComparison.Ordinal)
            || candidateTitle.Contains("leak", StringComparison.Ordinal)
            || candidateTitle.Contains("утечка", StringComparison.Ordinal)
            || HasWord(candidateTitle, "demo")
            || candidateTitle.Contains("демо", StringComparison.Ordinal))
        {
            score -= 50;
        }

        if (candidateTitle.Contains(wantedQuery, StringComparison.Ordinal))
        {
            score += 30;
        }

        if (candidateTitle.Contains("shorts", StringComparison.Ordinal)
            || candidateTitle.Contains("reaction", StringComparison.Ordinal))
        {
            score -= 35;
        }

        if (!isOfficial)
        {
            // Если официальный клип недоступен для встраивания, текстовые/лирик-видео
            // обычно остаются рабочим вариантом.
            if (HasWord(candidateTitle, "текст")
                || HasWord(candidateTitle, "tekst")
                || HasWord(candidateTitle, "text")
                || HasWord(candidateTitle, "lyrics")
                || HasWord(candidateTitle, "lyric"))
            {
                score += 150;
            }

            if (HasWord(candidateTitle, "2")
                || HasWord(candidateTitle, "смотрит")
                || HasWord(candidateTitle, "smotrit")
                || HasWord(candidateTitle, "слушает")
                || HasWord(candidateTitle, "slushaet")
                || HasWord(candidateTitle, "реакция")
                || HasWord(candidateTitle, "reaktsiya")
                || HasWord(candidateTitle, "reaction")
                || HasWord(candidateTitle, "review")
                || HasWord(candidateTitle, "пародия")
                || HasWord(candidateTitle, "parodiya"))
            {
                score -= 200;
            }
        }

        if (HasWord(candidateTitle, "interview")
            || candidateTitle.Contains("объясня", StringComparison.Ordinal)
            || HasWord(candidateTitle, "podcast")
            || candidateTitle.Contains("подкаст", StringComparison.Ordinal)
            || HasWord(candidateTitle, "review")
            || candidateTitle.Contains("разбор", StringComparison.Ordinal))
        {
            score -= 100;
        }

        if (HasWord(candidateTitle, "live")
            && !candidateTitle.Contains("official video", StringComparison.Ordinal)
            && !candidateTitle.Contains("music video", StringComparison.Ordinal)
            && !candidateTitle.Contains("клип", StringComparison.Ordinal))
        {
            score -= 25;
        }

        if (candidateTitle.Contains("official", StringComparison.Ordinal)
            || candidateTitle.Contains("ofitsial", StringComparison.Ordinal)
            || candidateTitle.Contains("klip", StringComparison.Ordinal)
            || candidateTitle.Contains("клип", StringComparison.Ordinal)
            || candidateTitle.Contains("видеоклип", StringComparison.Ordinal))
        {
            score += 30;
        }

        if (candidateTitle.Contains("audio", StringComparison.Ordinal)
            || candidateTitle.Contains("lyrics", StringComparison.Ordinal)
            || candidateTitle.Contains("lyric video", StringComparison.Ordinal))
        {
            // Аудио/лирик-видео — это не клип: при прочих равных предпочитаем видео.
            score -= 20;
        }

        if (candidateTitle.Contains("official video", StringComparison.Ordinal)
            || candidateTitle.Contains("official music video", StringComparison.Ordinal)
            || candidateTitle.Contains("music video", StringComparison.Ordinal)
            || candidateTitle.Contains("official clip", StringComparison.Ordinal)
            || candidateTitle.Contains("videoklip", StringComparison.Ordinal)
            || candidateTitle.Contains("klip", StringComparison.Ordinal)
            || candidateTitle.Contains("клип", StringComparison.Ordinal)
            || candidateTitle.Contains("premera", StringComparison.Ordinal)
            || candidateTitle.Contains("premiere", StringComparison.Ordinal))
        {
            score += 60;
        }

        if (durationSeconds > 0 && candidate.DurationSeconds > 0)
        {
            var delta = Math.Abs(durationSeconds - candidate.DurationSeconds);
            score += delta switch
            {
                <= 4 => 45,
                <= 12 => 25,
                <= 30 => 8,
                <= 60 => 0,
                <= 120 => -30,
                _ => -80,
            };
        }

        if (candidate.ViewCount > 0)
        {
            // Реальные клипы обычно заметно популярнее случайных загрузок.
            score += (int)Math.Min(320, Math.Log10(candidate.ViewCount + 1) * 30);
            score += candidate.ViewCount switch
            {
                >= 100_000_000 => 120,
                >= 10_000_000 => 80,
                >= 1_000_000 => 50,
                < 1_000 => -80,
                < 10_000 => -40,
                _ => 0,
            };
        }

        return score;
    }

    private static bool IsOfficialChannel(
        string candidateChannel,
        IReadOnlyList<string> aliasCompacts)
    {
        var channelCompact = Compact(candidateChannel);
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

            if (alias.Length >= 4
                && channelCompact.StartsWith(alias, StringComparison.Ordinal)
                && OfficialChannelSuffixes.Contains(channelCompact[alias.Length..]))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> SplitArtistAliases(string artist)
    {
        var aliases = new List<string>();
        var full = Normalize(artist);
        if (full.Length == 0)
        {
            return aliases;
        }

        aliases.Add(full);
        if (string.IsNullOrWhiteSpace(artist))
        {
            return aliases;
        }

        foreach (var part in ArtistSeparatorRegex.Split(artist))
        {
            var alias = Normalize(part);
            if (alias.Length >= 2 && !aliases.Contains(alias, StringComparer.Ordinal))
            {
                aliases.Add(alias);
            }
        }

        return aliases;
    }

    private static string Compact(string value) =>
        value.Replace(" ", string.Empty, StringComparison.Ordinal);

    private static string NormalizeKey(string value) =>
        Normalize(value);

    private static IEnumerable<string> BuildQueries(string artist, string title)
    {
        var full = (artist + " " + title).Trim();
        var rawParts = ArtistSeparatorRegex.Split(artist ?? string.Empty)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
        var primaryArtist = rawParts.Count > 0 ? rawParts[0] : (artist ?? string.Empty).Trim();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string[] candidates =
        {
            (Normalize(artist) + " " + Normalize(title)).Trim(),
            full,
            (title + " " + primaryArtist).Trim(),
            (primaryArtist + " " + title + " official video").Trim(),
            (primaryArtist + " " + title + " клип").Trim(),
            (primaryArtist + " " + title).Trim(),
            title.Trim(),
        };

        foreach (var candidate in candidates)
        {
            if (candidate.Length >= 2 && seen.Add(Normalize(candidate)))
            {
                yield return candidate;
            }
        }
    }

    private static string Normalize(string? value)
    {
        var text = (value ?? string.Empty)
            .ToLowerInvariant()
            .Replace('ё', 'е')
            .Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (ch is '$' or '!' or '@')
            {
                var previous = i > 0 ? text[i - 1] : '\0';
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (char.IsAsciiLetterOrDigit(previous) && char.IsAsciiLetterOrDigit(next))
                {
                    // A$AP → asap, Ke$ha → kesha, P!nk → pink.
                    builder.Append(ch switch
                    {
                        '$' => 's',
                        '!' => 'i',
                        _ => 'a',
                    });
                }
                else
                {
                    builder.Append(' ');
                }

                continue;
            }

            if (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
            {
                builder.Append(ch);
            }
            else if (ch is not ('\'' or '’' or '.'))
            {
                // Пунктуация разделяет слова: «Дико,например» = «Дико например».
                builder.Append(' ');
            }
        }

        return WhitespaceRegex.Replace(builder.ToString(), " ").Trim();
    }

    private static string Transliterate(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            builder.Append(ch switch
            {
                'а' => "a",
                'б' => "b",
                'в' => "v",
                'г' => "g",
                'д' => "d",
                'е' => "e",
                'ж' => "zh",
                'з' => "z",
                'и' => "i",
                'й' => "i",
                'к' => "k",
                'л' => "l",
                'м' => "m",
                'н' => "n",
                'о' => "o",
                'п' => "p",
                'р' => "r",
                'с' => "s",
                'т' => "t",
                'у' => "u",
                'ф' => "f",
                'х' => "kh",
                'ц' => "ts",
                'ч' => "ch",
                'ш' => "sh",
                'щ' => "shch",
                'ъ' => string.Empty,
                'ы' => "y",
                'ь' => string.Empty,
                'э' => "e",
                'ю' => "yu",
                'я' => "ya",
                'і' => "i",
                'ї' => "i",
                'є' => "e",
                'ґ' => "g",
                _ => ch.ToString(),
            });
        }

        return builder.ToString();
    }

    private static List<string> Tokenize(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();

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
