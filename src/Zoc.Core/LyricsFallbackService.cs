using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zoc.Core;

/// <summary>
/// Резервный поиск текста: lyrics.ovh и Genius, когда ни VK, ни Яндекс,
/// ни FkCensorData не отдали текст.
/// </summary>
public static class LyricsFallbackService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly Regex ArrangementRegex = new(
        @"\b(remix|live|instrumental|karaoke|acoustic|cover|slowed|sped\s*up|speed\s*up|nightcore|demo|extended|unplugged|ремикс|живой|кавер|инструментал|караоке)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArtistSeparatorRegex = new(
        @"[,&;/\\|?、，；]|\b(?:feat|ft|featuring|with|and|vs)\b|\s+x\s+|\bпри\s+уч(?:\.|астии)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/126.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");
        return client;
    }

    public static async Task<string?> GetLyricsAsync(
        string? artist,
        string? title,
        CancellationToken cancellationToken = default)
    {
        var cleanArtist = (artist ?? string.Empty).Trim();
        var cleanTitle = (title ?? string.Empty).Trim();
        if (cleanArtist.Length == 0 || cleanTitle.Length == 0)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);

        async Task<string?> RunOvhAsync()
        {
            try
            {
                return await TryLyricsOvhAsync(cleanArtist, cleanTitle, race.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        async Task<string?> RunGeniusAsync()
        {
            try
            {
                return await TryGeniusAsync(cleanArtist, cleanTitle, race.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        try
        {
            // Оба резервных источника стартуют одновременно: медленный
            // lyrics.ovh больше не блокирует Genius.
            var pending = new List<Task<string?>>
            {
                RunOvhAsync(),
                RunGeniusAsync(),
            };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                string? text;
                try
                {
                    text = await completed.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(text))
                {
                    race.Cancel();
                    return text;
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Общий таймаут поиска текста.
            return null;
        }
    }

    private static async Task<string?> TryLyricsOvhAsync(
        string artist,
        string title,
        CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://api.lyrics.ovh/v1/"
                      + Uri.EscapeDataString(artist)
                      + "/"
                      + Uri.EscapeDataString(title);
            var json = await Http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("lyrics", out var lyrics)
                && lyrics.ValueKind == JsonValueKind.String)
            {
                return Normalize(lyrics.GetString());
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Переходим к Genius.
        }

        return null;
    }

    private static async Task<string?> TryGeniusAsync(
        string artist,
        string title,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = Uri.EscapeDataString($"{artist} {title}");
            var searchUrl = "https://genius.com/api/search/multi?q=" + query;
            var searchJson = await CurlAsync(searchUrl, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(searchJson))
            {
                return null;
            }
            using var searchDoc = JsonDocument.Parse(searchJson);
            var root = searchDoc.RootElement;
            if (!root.TryGetProperty("response", out var response))
            {
                return null;
            }

            string? songPath = null;
            var bestScore = -1;

            void ConsiderHit(JsonElement hit)
            {
                if (!hit.TryGetProperty("result", out var result)
                    || result.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                var kind = GetString(result, "_type") ?? GetString(result, "type");
                if (!string.Equals(kind, "song", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var candidateTitle = GetString(result, "title");
                var candidateArtist = GetString(result, "artist_names");
                if (string.IsNullOrWhiteSpace(candidateArtist)
                    && result.TryGetProperty("primary_artist", out var primaryArtist))
                {
                    candidateArtist = GetString(primaryArtist, "name");
                }

                var score = LyricsMatchScore(artist, title, candidateTitle, candidateArtist);
                if (score < 0)
                {
                    return;
                }

                var path = ReadSongPath(result);
                if (string.IsNullOrWhiteSpace(path) || score <= bestScore)
                {
                    return;
                }

                bestScore = score;
                songPath = path;
            }

            if (response.TryGetProperty("sections", out var sections)
                && sections.ValueKind == JsonValueKind.Array)
            {
                foreach (var section in sections.EnumerateArray())
                {
                    if (!section.TryGetProperty("hits", out var sectionHits)
                        || sectionHits.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var hit in sectionHits.EnumerateArray())
                    {
                        ConsiderHit(hit);
                    }
                }
            }

            if (songPath is null
                && response.TryGetProperty("hits", out var hits)
                && hits.ValueKind == JsonValueKind.Array)
            {
                foreach (var hit in hits.EnumerateArray())
                {
                    ConsiderHit(hit);
                }
            }

            if (songPath is null)
            {
                return null;
            }

            var songUrl = songPath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? songPath
                : "https://genius.com" + songPath;
            var html = await CurlAsync(songUrl, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html))
            {
                return null;
            }
            var text = ExtractLyricsContainers(html);
            return Normalize(text);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string?> CurlAsync(
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo("curl.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                StandardOutputEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-sSL");
            startInfo.ArgumentList.Add("--compressed");
            // Schannel без этого флага падает с CRYPT_E_REVOCATION_OFFLINE
            // в сетях, где недоступен сервер отзыва сертификатов.
            startInfo.ArgumentList.Add("--ssl-no-revoke");
            startInfo.ArgumentList.Add("--max-time");
            startInfo.ArgumentList.Add("8");
            startInfo.ArgumentList.Add("-A");
            startInfo.ArgumentList.Add(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
                + "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
            startInfo.ArgumentList.Add("-H");
            startInfo.ArgumentList.Add("Accept-Language: en-US,en;q=0.9,ru;q=0.8");
            startInfo.ArgumentList.Add(url);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Процесс уже завершился.
                }

                throw;
            }

            return await outputTask.ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int LyricsMatchScore(
        string sourceArtist,
        string sourceTitle,
        string? candidateTitle,
        string? candidateArtist)
    {
        var wantedTitle = NormalizeForMatch(sourceTitle);
        var otherTitle = NormalizeForMatch(candidateTitle);
        if (wantedTitle.Length == 0 || otherTitle.Length == 0)
        {
            return -1;
        }

        int titleScore;
        if (string.Equals(wantedTitle, otherTitle, StringComparison.Ordinal))
        {
            titleScore = 100;
        }
        else if (wantedTitle.Length >= 4
                 && (otherTitle.Contains(wantedTitle, StringComparison.Ordinal)
                     || wantedTitle.Contains(otherTitle, StringComparison.Ordinal)))
        {
            titleScore = 45;
        }
        else
        {
            return -1;
        }

        var sourceMarkers = ArrangementMarkers(sourceTitle);
        var candidateMarkers = ArrangementMarkers(candidateTitle);
        if (!sourceMarkers.SetEquals(candidateMarkers))
        {
            return -1;
        }

        var artistScore = ArtistsMatchScore(sourceArtist, candidateArtist);
        if (artistScore < 0)
        {
            return -1;
        }

        return titleScore + artistScore;
    }

    private static int ArtistsMatchScore(string? sourceArtist, string? candidateArtist)
    {
        if (IsUnknownArtist(sourceArtist))
        {
            return 0;
        }

        var wantedFull = NormalizeForMatch(sourceArtist);
        if (wantedFull.Length == 0)
        {
            return 0;
        }

        var otherFull = NormalizeForMatch(candidateArtist);
        if (otherFull.Length == 0)
        {
            return -1;
        }

        if (string.Equals(wantedFull, otherFull, StringComparison.Ordinal))
        {
            return 60;
        }

        var sourceParts = ArtistParts(sourceArtist);
        var candidateParts = ArtistParts(candidateArtist);
        if (sourceParts.Count == 0 || candidateParts.Count == 0)
        {
            return -1;
        }

        if (sourceParts.Any(source => candidateParts.Any(candidate =>
                string.Equals(source, candidate, StringComparison.Ordinal))))
        {
            return 60;
        }

        foreach (var source in sourceParts)
        {
            if (source.Length < 4)
            {
                continue;
            }

            foreach (var candidate in candidateParts)
            {
                if (candidate.Length >= 4
                    && (candidate.Contains(source, StringComparison.Ordinal)
                        || source.Contains(candidate, StringComparison.Ordinal)))
                {
                    return 25;
                }
            }
        }

        return -1;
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
            var normalized = NormalizeForMatch(raw);
            if (normalized.Length > 0
                && !IsUnknownArtist(normalized)
                && !parts.Contains(normalized, StringComparer.Ordinal))
            {
                parts.Add(normalized);
            }
        }

        return parts;
    }

    private static bool IsUnknownArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return true;
        }

        var normalized = NormalizeForMatch(artist);
        return normalized.Length == 0
               || normalized.Contains("неизвестныйисполнитель", StringComparison.Ordinal)
               || normalized.Contains("неизвестенисполнитель", StringComparison.Ordinal)
               || normalized is "unknown" or "unknownartist" or "variousartists" or "va" or "неизвестен";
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

    private static string NormalizeForMatch(string? value)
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

    private static string? ReadSongPath(JsonElement result)
    {
        if (result.TryGetProperty("url", out var url)
            && url.ValueKind == JsonValueKind.String
            && url.GetString() is { Length: > 0 } urlValue)
        {
            return urlValue;
        }

        return result.TryGetProperty("path", out var path)
               && path.ValueKind == JsonValueKind.String
            ? path.GetString()
            : null;
    }

    private static string ExtractLyricsContainers(string html)
    {
        const string marker = "data-lyrics-container=\"true\"";
        var builder = new StringBuilder();
        var searchFrom = 0;
        while (true)
        {
            var markerIndex = html.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                break;
            }

            var open = html.IndexOf('>', markerIndex);
            if (open < 0)
            {
                break;
            }

            var contentStart = open + 1;
            var depth = 1;
            var index = contentStart;
            while (index < html.Length && depth > 0)
            {
                if (index + 4 <= html.Length
                    && html.AsSpan(index, 4).Equals("<div", StringComparison.OrdinalIgnoreCase))
                {
                    depth++;
                    index += 4;
                    continue;
                }

                if (index + 5 <= html.Length
                    && html.AsSpan(index, 5).Equals("</div", StringComparison.OrdinalIgnoreCase))
                {
                    depth--;
                    if (depth == 0)
                    {
                        break;
                    }

                    index += 5;
                    continue;
                }

                index++;
            }

            if (depth != 0)
            {
                break;
            }

            var content = html[contentStart..index];
            // На актуальных страницах Genius служебная шапка
            // (Contributors / Read More) лежит ВНУТРИ контейнера текста и
            // обёрнута в data-exclude-from-selection="true". Вырезаем именно
            // её, а не весь контейнер с текстом песни.
            content = StripExcludedSubtrees(content);
            content = Regex.Replace(
                content,
                @"<(script|style)\b[^>]*>.*?</\1\s*>",
                string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!content.Contains("<br", StringComparison.OrdinalIgnoreCase))
            {
                searchFrom = index + 5;
                continue;
            }

            content = Regex.Replace(content, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
            content = Regex.Replace(content, "<[^>]+>", string.Empty);
            var decoded = WebUtility.HtmlDecode(content);
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                builder.AppendLine(decoded);
            }

            searchFrom = index + 5;
        }

        return builder.ToString();
    }

    private static string StripExcludedSubtrees(string content)
    {
        const string marker = "data-exclude-from-selection";
        var result = content;
        var searchFrom = 0;
        while (true)
        {
            var markerIndex = result.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                break;
            }

            var tagStart = result.LastIndexOf('<', markerIndex);
            var openEnd = result.IndexOf('>', markerIndex);
            if (tagStart < 0 || openEnd < 0)
            {
                searchFrom = markerIndex + marker.Length;
                continue;
            }

            var tagNameEnd = tagStart + 1;
            while (tagNameEnd < openEnd
                   && (char.IsLetterOrDigit(result[tagNameEnd]) || result[tagNameEnd] == '-'))
            {
                tagNameEnd++;
            }

            var tagName = result[(tagStart + 1)..tagNameEnd];
            if (tagName.Length == 0)
            {
                searchFrom = openEnd + 1;
                continue;
            }

            var closeEnd = FindClosingTagEnd(result, openEnd + 1, tagName);
            if (closeEnd < 0)
            {
                searchFrom = openEnd + 1;
                continue;
            }

            result = result.Remove(tagStart, closeEnd - tagStart + 1);
            searchFrom = tagStart;
        }

        return result;
    }

    private static int FindClosingTagEnd(string html, int contentStart, string tagName)
    {
        if (string.Equals(tagName, "div", StringComparison.OrdinalIgnoreCase))
        {
            var depth = 1;
            var index = contentStart;
            while (index < html.Length && depth > 0)
            {
                if (index + 4 <= html.Length
                    && html.AsSpan(index, 4).Equals("<div", StringComparison.OrdinalIgnoreCase))
                {
                    depth++;
                    index += 4;
                    continue;
                }

                if (index + 5 <= html.Length
                    && html.AsSpan(index, 5).Equals("</div", StringComparison.OrdinalIgnoreCase))
                {
                    depth--;
                    if (depth == 0)
                    {
                        var end = html.IndexOf('>', index);
                        return end < 0 ? html.Length - 1 : end;
                    }

                    index += 5;
                    continue;
                }

                index++;
            }

            return -1;
        }

        var closeIndex = html.IndexOf(
            "</" + tagName,
            contentStart,
            StringComparison.OrdinalIgnoreCase);
        if (closeIndex < 0)
        {
            return -1;
        }

        var closeEnd = html.IndexOf('>', closeIndex);
        return closeEnd < 0 ? html.Length - 1 : closeEnd;
    }

    private static bool IsGeniusServiceLine(string line) =>
        Regex.IsMatch(line, @"^(?:\d+\s+)?Contributors$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        || string.Equals(line, "Read More", StringComparison.OrdinalIgnoreCase);

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = TextEncodingRepair.Repair(value);
        var lines = Regex.Replace(value, @"\[[^\]]+\]", string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !IsGeniusServiceLine(line))
            .ToList();
        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }
}
