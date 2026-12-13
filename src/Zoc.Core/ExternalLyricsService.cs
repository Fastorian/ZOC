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

namespace Zoc.Core;

public readonly record struct ExternalLyricsResult(string? Text, bool Synced);

/// <summary>
/// Внешние источники синхронизированного текста для треков без Яндекс Плюса:
/// LRCLIB и Musixmatch. Оба запроса идут параллельно, результаты кэшируются.
/// </summary>
public static class ExternalLyricsService
{
    private const string LrclibGet = "https://lrclib.net/api/get";
    private const string LrclibSearch = "https://lrclib.net/api/search";
    private const string MusixmatchDesktop =
        "https://apic-desktop.musixmatch.com/ws/1.1/macro.subtitles.get";

    private const int DurationToleranceSeconds = 3;
    private const int FetchBudgetMs = 3000;
    private const int HttpBudgetSeconds = 4;

    private static readonly HttpClient Http = CreateClient();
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

        return Cache.AddOrUpdate(
            key,
            created,
            (_, old) => IsExpired(old) ? created : old);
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
        var ttl = result.Text is null
            ? TimeSpan.FromMinutes(5)
            : TimeSpan.FromHours(24);
        return TimeSpan.FromMilliseconds(Environment.TickCount64 - entry.CreatedTicks) > ttl;
    }

    private static async Task<ExternalLyricsResult> FetchAsync(
        string artist,
        string title,
        int durationSeconds)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(HttpBudgetSeconds));
        var token = cts.Token;
        var lrclibTask = FetchLrclibAsync(artist, title, durationSeconds, token);
        var musixmatchTask = FetchMusixmatchAsync(artist, title, durationSeconds, token);
        var pending = new List<(Task<ExternalLyricsResult> Task, bool Musixmatch)>
        {
            (lrclibTask, false),
            (musixmatchTask, true),
        };

        ExternalLyricsResult? plain = null;
        long? plainAt = null;
        var started = Environment.TickCount64;

        while (pending.Count > 0)
        {
            var elapsed = Environment.TickCount64 - started;
            var limit = plainAt is null ? FetchBudgetMs : Math.Min(FetchBudgetMs, plainAt.Value + 700);
            var remaining = limit - elapsed;
            if (remaining <= 0)
            {
                break;
            }

            var completed = await Task
                .WhenAny(pending.Select(item => (Task)item.Task).Append(Task.Delay((int)remaining)))
                .ConfigureAwait(false);
            if (completed is not Task<ExternalLyricsResult> resultTask)
            {
                continue;
            }

            var index = pending.FindIndex(item => ReferenceEquals(item.Task, resultTask));
            if (index < 0)
            {
                continue;
            }

            var fromMusixmatch = pending[index].Musixmatch;
            pending.RemoveAt(index);
            var result = await resultTask.ConfigureAwait(false);

            if (result.Synced && result.Text is not null)
            {
                if (fromMusixmatch && pending.Any(item => !item.Musixmatch))
                {
                    // Musixmatch иногда отдаёт плацебо. Даём LRCLIB короткий
                    // шанс ответить раньше и предпочитаем его.
                    var lrclib = pending.First(item => !item.Musixmatch).Task;
                    var graceMs = Math.Max(
                        0,
                        Math.Min(400, FetchBudgetMs - (Environment.TickCount64 - started)));
                    if (graceMs > 0
                        && ReferenceEquals(
                            await Task.WhenAny(lrclib, Task.Delay((int)graceMs)).ConfigureAwait(false),
                            lrclib))
                    {
                        pending.RemoveAll(item => ReferenceEquals(item.Task, lrclib));
                        var lrclibResult = await lrclib.ConfigureAwait(false);
                        if (lrclibResult.Synced && lrclibResult.Text is not null)
                        {
                            return lrclibResult;
                        }

                        if (lrclibResult.Text is not null)
                        {
                            plain ??= lrclibResult;
                        }
                    }
                }

                return result;
            }

            if (result.Text is not null)
            {
                plain ??= result;
                plainAt ??= Environment.TickCount64;
            }
        }

        return plain ?? new ExternalLyricsResult(null, false);
    }

    private static async Task<ExternalLyricsResult> FetchLrclibAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        var exact = await FetchLrclibGetAsync(artist, title, durationSeconds, cancellationToken)
            .ConfigureAwait(false);
        if (exact.Synced && exact.Text is not null)
        {
            return exact;
        }

        var search = await FetchLrclibSearchAsync(artist, title, durationSeconds, cancellationToken)
            .ConfigureAwait(false);
        if (search.Synced && search.Text is not null)
        {
            return search;
        }

        return exact.Text is not null ? exact : search;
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

            using var request = CreateRequest(url, "ZOC/1.0 (lyrics)");
            using var response = await Http.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(response))
            {
                return new ExternalLyricsResult(null, false);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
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
            using var request = CreateRequest(url, "ZOC/1.0 (lyrics)");
            using var response = await Http.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (!IsJson(response))
            {
                return new ExternalLyricsResult(null, false);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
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

            var trackLength = GetDouble(track, "track_length");
            if (durationSeconds > 0
                && trackLength > 0
                && Math.Abs(trackLength - durationSeconds) > 6)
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

        var shorterTitle = Math.Min(sourceTitle.Length, otherTitle.Length);
        if (shorterTitle < 4)
        {
            return false;
        }

        if (!otherTitle.Contains(sourceTitle) && !sourceTitle.Contains(otherTitle))
        {
            return false;
        }

        var sourceArtist = Normalize(artist);
        var otherArtist = Normalize(candidateArtist);
        if (sourceArtist.Length == 0)
        {
            return true;
        }

        if (otherArtist.Length == 0)
        {
            return false;
        }

        return otherArtist.Contains(sourceArtist) || sourceArtist.Contains(otherArtist);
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
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        return mediaType is null
               || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);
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
}
