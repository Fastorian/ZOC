using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

/// <summary>
/// Резервный поиск текста: lyrics.ovh и Genius, когда ни VK, ни Яндекс,
/// ни FkCensorData не отдали текст.
/// </summary>
public static class LyricsFallbackService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12),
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
        timeout.CancelAfter(TimeSpan.FromSeconds(22));
        var token = timeout.Token;

        try
        {
            var fromOvh = await TryLyricsOvhAsync(cleanArtist, cleanTitle, token)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(fromOvh))
            {
                return fromOvh;
            }

            return await TryGeniusAsync(cleanArtist, cleanTitle, token)
                .ConfigureAwait(false);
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
                        if (hit.TryGetProperty("result", out var result))
                        {
                            var isSong = !result.TryGetProperty("type", out var type)
                                         || (type.ValueKind == JsonValueKind.String
                                             && string.Equals(
                                                 type.GetString(),
                                                 "song",
                                                 StringComparison.OrdinalIgnoreCase));
                            if (isSong)
                            {
                                songPath = ReadSongPath(result) ?? songPath;
                            }
                        }

                        if (songPath is not null)
                        {
                            break;
                        }
                    }

                    if (songPath is not null)
                    {
                        break;
                    }
                }
            }

            if (songPath is null
                && response.TryGetProperty("hits", out var hits)
                && hits.ValueKind == JsonValueKind.Array)
            {
                foreach (var hit in hits.EnumerateArray())
                {
                    if (hit.TryGetProperty("result", out var result))
                    {
                        songPath = ReadSongPath(result);
                    }

                    if (songPath is not null)
                    {
                        break;
                    }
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
            startInfo.ArgumentList.Add("--max-time");
            startInfo.ArgumentList.Add("12");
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
            if (!content.Contains("<br", StringComparison.OrdinalIgnoreCase)
                || content.Contains("Contributors", StringComparison.OrdinalIgnoreCase)
                || content.Contains("Read More", StringComparison.OrdinalIgnoreCase))
            {
                searchFrom = index + 5;
                continue;
            }

            content = Regex.Replace(content, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
            content = Regex.Replace(content, "<[^>]+>", string.Empty);
            builder.AppendLine(WebUtility.HtmlDecode(content));
            searchFrom = index + 5;
        }

        return builder.ToString();
    }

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
            .Where(line => line.Length > 0)
            .ToList();
        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }
}
