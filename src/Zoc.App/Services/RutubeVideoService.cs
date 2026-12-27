using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.App.Services;

/// <summary>
/// Поиск музыкальных клипов на Rutube через публичный поиск rutube.ru.
/// Без токенов и без скачивания видео.
/// </summary>
public static class RutubeVideoService
{
    private const string SearchUrl = "https://rutube.ru/api/search/video/";
    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> BlockedIds = new();
    private static readonly SemaphoreSlim Gate = new(2, 2);
    private static readonly TimeSpan FoundLifetime = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan MissLifetime = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan SearchBudget = TimeSpan.FromSeconds(4);

    private sealed record CacheEntry(VideoCandidate? Video, DateTime At);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
            + "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9,en;q=0.7");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://rutube.ru/");
        return client;
    }

    public static void Invalidate(string artist, string title, string? videoId = null)
    {
        var key = VideoMatching.NormalizeKey((artist + " " + title).Trim());
        Cache.TryRemove(key, out _);
        if (videoId is { Length: > 0 })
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
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var key = VideoMatching.NormalizeKey((artist + " " + title).Trim());
        var blocked = SnapshotBlocked(key);
        if (TryGetCached(key, out var cachedVideo)
            && (cachedVideo is null || blocked is null || !blocked.Contains(cachedVideo.VideoId)))
        {
            return cachedVideo;
        }

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(SearchBudget);
        var searchToken = budgetCts.Token;

        try
        {
            await Gate.WaitAsync(searchToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            if (TryGetCached(key, out cachedVideo)
                && (cachedVideo is null || blocked is null || !blocked.Contains(cachedVideo.VideoId)))
            {
                return cachedVideo;
            }

            blocked = SnapshotBlocked(key);
            VideoCandidate? best = null;
            var bestScore = int.MinValue;
            var sawCandidates = false;
            var failedRequests = 0;
            var budgetExpired = false;

            foreach (var query in VideoMatching.BuildQueries(artist, title).Take(3))
            {
                List<RutubeItem> items;
                try
                {
                    items = await SearchAsync(query, searchToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    budgetExpired = true;
                    break;
                }
                catch (Exception) when (!searchToken.IsCancellationRequested)
                {
                    failedRequests++;
                    continue;
                }

                if (items.Count == 0)
                {
                    failedRequests++;
                    continue;
                }

                sawCandidates = true;
                var match = Evaluate(items, artist, title, durationSeconds, blocked);
                if (match is not null && match.Score > bestScore)
                {
                    best = match;
                    bestScore = match.Score;
                }

                if (best is { Score: >= 450 }
                    && VideoMatching.IsCleanClipTitleFor(best.Title, title)
                    && !VideoMatching.IsJunkTitle(best.Title))
                {
                    break;
                }
            }

            if (best is null && (budgetExpired || !sawCandidates || failedRequests > 0))
            {
                // Не кэшируем сетевую ошибку или истёкший бюджет: при следующем запросе повторим.
                return null;
            }

            Cache[key] = new CacheEntry(best, DateTime.UtcNow);
            PruneCache();
            return best;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static HashSet<string>? SnapshotBlocked(string key) =>
        BlockedIds.TryGetValue(key, out var blockedSet)
            ? new HashSet<string>(blockedSet.Keys, StringComparer.Ordinal)
            : null;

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

    private static async Task<List<RutubeItem>> SearchAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var url = SearchUrl + "?query=" + Uri.EscapeDataString(query) + "&limit=12";
        using var response = await Http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new List<RutubeItem>();
        }

        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument
            .ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var items = new List<RutubeItem>();
        if (!document.RootElement.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var result in results.EnumerateArray())
        {
            var item = ParseItem(result);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static RutubeItem? ParseItem(JsonElement result)
    {
        if (!result.TryGetProperty("id", out var idElement)
            || idElement.ValueKind != JsonValueKind.String
            || idElement.GetString() is not { Length: > 8 } id)
        {
            return null;
        }

        var title = ReadString(result, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        if (ReadBool(result, "is_deleted")
            || ReadBool(result, "is_hidden")
            || ReadBool(result, "is_livestream")
            || ReadBool(result, "is_paid")
            || ReadBool(result, "is_locked"))
        {
            return null;
        }

        var duration = 0;
        if (result.TryGetProperty("duration", out var durationElement)
            && durationElement.ValueKind == JsonValueKind.Number
            && durationElement.TryGetInt32(out var parsedDuration))
        {
            duration = parsedDuration;
        }

        var channel = string.Empty;
        if (result.TryGetProperty("author", out var author)
            && author.ValueKind == JsonValueKind.Object)
        {
            channel = ReadString(author, "name");
        }

        var views = 0L;
        if (result.TryGetProperty("hits", out var hits)
            && hits.ValueKind == JsonValueKind.Number)
        {
            hits.TryGetInt64(out views);
        }

        return new RutubeItem(
            id,
            title,
            channel,
            duration,
            views,
            ReadBool(result, "is_official"),
            ReadBool(result, "is_audio"));
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool ReadBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

    private static VideoCandidate? Evaluate(
        IReadOnlyList<RutubeItem> candidates,
        string artist,
        string title,
        int durationSeconds,
        IReadOnlySet<string>? blocked)
    {
        var wantedTitle = VideoMatching.Normalize(
            VideoMatching.FeatProdRegex.Replace(title, string.Empty));
        if (wantedTitle.Length == 0)
        {
            wantedTitle = VideoMatching.Normalize(title);
        }

        var wantedArtist = VideoMatching.Normalize(artist);
        var wantedQuery = VideoMatching.Normalize((artist + " " + title).Trim());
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

        VideoCandidate? best = null;
        var bestScore = int.MinValue;
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            if (blocked is not null && blocked.Contains(candidate.VideoId))
            {
                continue;
            }

            if (candidate.IsAudio)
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
            if (titleScore < 40 || VideoMatching.IsJunkTitle(candidate.Title))
            {
                continue;
            }

            var channelMatchesArtist = aliasesLatin.Any(alias => alias.Length >= 3
                && VideoMatching.MatchesAlias(candidateChannelLatin, alias));
            var matchesArtist = aliasesLatin.Any(alias => alias.Length >= 3
                && (VideoMatching.MatchesAlias(candidateTitleLatin, alias)
                    || VideoMatching.MatchesAlias(candidateChannelLatin, alias)));
            if (!matchesArtist || IsJunkChannel(candidate.Channel))
            {
                // Чужой исполнитель, танцы, школы и игры не должны подменять клип.
                continue;
            }

            var officialMarker = VideoMatching.HasClipMarker(candidate.Title);
            if (!candidate.Official
                && !channelMatchesArtist
                && !officialMarker)
            {
                continue;
            }

            if (durationSeconds > 0 && candidate.DurationSeconds > 0
                && Math.Abs(durationSeconds - candidate.DurationSeconds) > 90)
            {
                // Часовые нарезки и «10 часов» не должны подменять клип.
                continue;
            }

            var official = candidate.Official && channelMatchesArtist;
            var score = titleScore;

            if (wantedArtist.Length > 0
                && (candidateTitleLatin.Contains(wantedArtistLatin, StringComparison.Ordinal)
                    || candidateChannelLatin.Contains(wantedArtistLatin, StringComparison.Ordinal)))
            {
                score += 80;
            }
            else if (aliasesLatin.Any(alias => alias.Length >= 3
                && (VideoMatching.MatchesAlias(candidateTitleLatin, alias)
                    || VideoMatching.MatchesAlias(candidateChannelLatin, alias))))
            {
                score += 55;
            }

            var artistCompact = VideoMatching.Compact(wantedArtistLatin);
            var channelCompact = VideoMatching.Compact(candidateChannelLatin);
            if (artistCompact.Length >= 2)
            {
                if (string.Equals(channelCompact, artistCompact, StringComparison.Ordinal))
                {
                    score += official ? 500 : 120;
                }
                else if (artistCompact.Length >= 4
                         && channelCompact.StartsWith(artistCompact, StringComparison.Ordinal))
                {
                    score += 40;
                }
                else if (artistCompact.Length >= 4
                         && channelCompact.Contains(artistCompact, StringComparison.Ordinal))
                {
                    score += 80;
                }
            }

            if (official)
            {
                score += 450;
            }

            if (candidate.IsAudio)
            {
                // Аудио-загрузки не дают картинку.
                score -= 150;
            }

            if (candidateTitleLatin.Contains(wantedQueryLatin, StringComparison.Ordinal))
            {
                score += 30;
            }

            score += VideoMatching.DurationScore(candidate.DurationSeconds, durationSeconds);
            score += VideoMatching.PopularityScore(candidate.ViewCount);
            score += VideoMatching.TitlePenalty(candidateTitleLatin, official);
            score += Math.Max(0, 90 - index * 10);

            if (score <= bestScore)
            {
                continue;
            }

            bestScore = score;
            best = new VideoCandidate(
                VideoSource.Rutube,
                candidate.VideoId,
                candidate.Title,
                candidate.Channel,
                candidate.DurationSeconds,
                candidate.ViewCount,
                official,
                Math.Max(0, score));
        }

        return best;
    }

    private static bool IsJunkChannel(string channel)
    {
        var text = VideoMatching.Normalize(channel);
        return text.Contains("dance", StringComparison.Ordinal)
               || text.Contains("танец", StringComparison.Ordinal)
               || text.Contains("хореограф", StringComparison.Ordinal)
               || text.Contains("studio", StringComparison.Ordinal)
               || text.Contains("студи", StringComparison.Ordinal)
               || text.Contains("school", StringComparison.Ordinal)
               || text.Contains("школ", StringComparison.Ordinal)
               || text.Contains("game", StringComparison.Ordinal)
               || text.Contains("игров", StringComparison.Ordinal)
               || VideoMatching.HasWord(text, "игры")
               || VideoMatching.HasWord(text, "игра")
               || VideoMatching.HasWord(text, "игре")
               || text.Contains("vlog", StringComparison.Ordinal)
               || text.Contains("влог", StringComparison.Ordinal)
               || text.Contains("прикол", StringComparison.Ordinal)
               || text.Contains("творчеств", StringComparison.Ordinal);
    }

    private sealed record RutubeItem(
        string VideoId,
        string Title,
        string Channel,
        int DurationSeconds,
        long ViewCount,
        bool Official,
        bool IsAudio);
}
