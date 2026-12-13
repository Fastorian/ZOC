using System;
using System.Collections.Generic;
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
/// Поиск адресов для обхода: текущие домены, сертификаты (CT), DNS-поддомены,
/// официальный сайт и, если доступны ключи, нейросеть.
/// </summary>
public static class AddressFinderService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly Regex DomainRegex = new(
        @"(?<![A-Za-z0-9_-])(?:[A-Za-z0-9](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,24}(?![A-Za-z0-9_-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> NoiseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "duckduckgo.com", "wikipedia.org", "wikimedia.org", "github.com", "githubusercontent.com",
        "steamcommunity.com", "steampowered.com", "playground.ru", "vk.com", "google.com",
        "youtube.com", "youtu.be", "facebook.com", "instagram.com", "twitter.com", "x.com",
        "reddit.com", "imdb.com", "igdb.com", "archive.org", "gstatic.com", "googleapis.com",
        "cloudflare.com", "cloudflare-dns.com", "akamaihd.net", "twitch.tv", "discord.com",
        "discordapp.com", "discord.gg", "microsoft.com", "apple.com", "amazon.com",
    };

    public static async Task<IReadOnlyList<GameAddressRecord>> FindAsync(
        string name,
        IReadOnlyList<string> seeds,
        string? deepSeekKey,
        string? geminiKey,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, GameAddressRecord>(StringComparer.OrdinalIgnoreCase);
        var token = SignificantToken(name);

        void Add(string? value, string source)
        {
            var host = NormalizeHost(value);
            if (host is null || NoiseHosts.Contains(host))
            {
                return;
            }

            if (!found.ContainsKey(host))
            {
                found[host] = new GameAddressRecord
                {
                    Value = host,
                    Automatic = true,
                    Source = source,
                };
            }
        }

        foreach (var seed in seeds)
        {
            Add(seed, "текущие");
        }

        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var seed in seeds)
        {
            var host = NormalizeHost(seed);
            if (host is null)
            {
                continue;
            }

            if (AddressService.Classify(host) == "domain")
            {
                domains.Add(BaseDomain(host));
            }
        }

        log($"Поиск адресов для «{name}»: текущих доменов {domains.Count}.");

        foreach (var domain in domains.Take(4))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = found.Count;
            await DiscoverSubdomainsAsync(domain, token, Add, log, cancellationToken).ConfigureAwait(false);
            log($"  {domain}: +{found.Count - before} адресов.");
        }

        // Если исходных доменов нет, пробуем найти официальный сайт по названию.
        if (domains.Count == 0)
        {
            var official = await FindOfficialHostsAsync(name, token, cancellationToken).ConfigureAwait(false);
            foreach (var host in official)
            {
                Add(host, "официальный сайт");
                var baseDomain = BaseDomain(host);
                if (domains.Add(baseDomain))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await DiscoverSubdomainsAsync(baseDomain, token, Add, log, cancellationToken).ConfigureAwait(false);
                }
            }

            if (official.Count > 0)
            {
                log($"  официальный сайт: {string.Join(", ", official.Take(3))}.");
            }
        }

        await SearchCommunitySitesAsync(name, token, Add, log, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(deepSeekKey))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ai = await AskDeepSeekAsync(name, token, deepSeekKey, log, cancellationToken).ConfigureAwait(false);
            foreach (var host in ai)
            {
                Add(host, "DeepSeek AI");
            }
        }

        if (!string.IsNullOrWhiteSpace(geminiKey))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ai = await AskGeminiAsync(name, token, geminiKey, log, cancellationToken).ConfigureAwait(false);
            foreach (var host in ai)
            {
                Add(host, "Google Gemini");
            }
        }

        var result = found.Values
            .Where(item => IsRelevant(item.Value, token, seeds))
            .OrderByDescending(item => item.Value.Contains(token, StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Value.Length)
            .Take(200)
            .ToList();

        var sources = result
            .GroupBy(item => item.Source)
            .Select(group => $"{group.Key}: {group.Count()}")
            .OrderByDescending(text => text.Length);
        log("Источники: " + string.Join(" · ", sources));
        return result;
    }

    private static async Task DiscoverSubdomainsAsync(
        string domain,
        string token,
        Action<string?, string> add,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var certs = await GetJsonAsync(
            $"https://api.certspotter.com/v1/issuances?domain={Uri.EscapeDataString(domain)}&include_subdomains=true&expand=dns_names",
            cancellationToken).ConfigureAwait(false);

        var names = new List<string>();
        if (certs is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(certs);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var issuance in document.RootElement.EnumerateArray())
                    {
                        if (!issuance.TryGetProperty("dns_names", out var dnsNames)
                            || dnsNames.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var item in dnsNames.EnumerateArray())
                        {
                            var value = item.GetString();
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                names.Add(value.Trim().TrimStart('*').TrimStart('.'));
                            }
                        }

                        if (names.Count > 500)
                        {
                            break;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ответ не JSON — идём дальше.
            }
        }

        if (names.Count < 5)
        {
            var crt = await GetStringAsync(
                $"https://crt.sh/?q={Uri.EscapeDataString(domain)}&output=json",
                cancellationToken).ConfigureAwait(false);
            if (crt is not null)
            {
                try
                {
                    using var document = JsonDocument.Parse(crt);
                    if (document.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in document.RootElement.EnumerateArray())
                        {
                            if (!item.TryGetProperty("name_value", out var namesElement))
                            {
                                continue;
                            }

                            foreach (var line in (namesElement.GetString() ?? string.Empty).Split('\n'))
                            {
                                names.Add(line.Trim().TrimStart('*').TrimStart('.'));
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // crt.sh иногда отдаёт HTML вместо JSON.
                }
            }
        }

        foreach (var nameValue in names
                     .Select(NormalizeHost)
                     .Where(value => value is not null)
                     .Select(value => value!)
                     .Where(value => value.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)
                                     || value.Equals(domain, StringComparison.OrdinalIgnoreCase))
                     .Where(value => value.Contains(token, StringComparison.OrdinalIgnoreCase)
                                     || value.Equals(domain, StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Take(120))
        {
            add(nameValue, "сертификаты");
        }

        // Публичный DNS-поиск: поддомены + IP.
        var hosts = await GetStringAsync(
            $"https://api.hackertarget.com/hostsearch/?q={Uri.EscapeDataString(domain)}",
            cancellationToken).ConfigureAwait(false);
        if (hosts is not null && !hosts.StartsWith("error", StringComparison.OrdinalIgnoreCase))
        {
            var count = 0;
            foreach (var line in hosts.Split('\n'))
            {
                var parts = line.Trim().Split(',');
                if (parts.Length < 2)
                {
                    continue;
                }

                var host = NormalizeHost(parts[0]);
                if (host is null || !host.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                add(host, "DNS");
                if (IPAddress.TryParse(parts[1].Trim(), out _))
                {
                    add(parts[1].Trim(), "DNS IP");
                }

                if (++count >= 80)
                {
                    break;
                }
            }
        }

        log($"  {domain}: сертификаты/DNS обработаны.");
    }

    private static async Task SearchCommunitySitesAsync(
        string name,
        string token,
        Action<string?, string> add,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var sources = new (string Label, string Site, string Suffix)[]
        {
            ("GitHub", "github.com", "домены обхода"),
            ("Steam", "steamcommunity.com", "домены"),
            ("PlayGround", "playground.ru", "адреса серверов"),
            ("VK", "vk.com", "обход"),
        };

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var query = $"site:{source.Site} {name} {source.Suffix}";
            var html = await GetStringAsync(
                "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query),
                cancellationToken).ConfigureAwait(false);
            if (html is null)
            {
                log($"  {source.Label}: поиск недоступен.");
                continue;
            }

            var before = 0;
            foreach (Match match in DomainRegex.Matches(html))
            {
                var host = NormalizeHost(match.Value);
                if (host is null
                    || !host.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(source.Site, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                add(host, source.Label);
                if (++before >= 15)
                {
                    break;
                }
            }

            log($"  {source.Label}: +{before} адресов.");
        }

        // Google-поиск: иногда отдаёт страницу согласия, поэтому это лишь
        // дополнительный источник, а не обязательный.
        var google = await GetStringAsync(
            "https://www.google.com/search?num=20&hl=en&q="
            + Uri.EscapeDataString(name + " official domains"),
            cancellationToken).ConfigureAwait(false);
        if (google is not null)
        {
            var added = 0;
            foreach (Match match in DomainRegex.Matches(google))
            {
                var host = NormalizeHost(match.Value);
                if (host is null || !host.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                add(host, "Google");
                if (++added >= 15)
                {
                    break;
                }
            }

            log($"  Google: +{added} адресов.");
        }
    }

    private static async Task<IReadOnlyList<string>> FindOfficialHostsAsync(
        string name,
        string token,
        CancellationToken cancellationToken)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var instant = await GetStringAsync(
            "https://api.duckduckgo.com/?q=" + Uri.EscapeDataString(name)
            + "&format=json&no_html=1&skip_disambig=1",
            cancellationToken).ConfigureAwait(false);
        if (instant is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(instant);
                if (document.RootElement.TryGetProperty("AbstractURL", out var abstractUrl))
                {
                    AddHost(hosts, abstractUrl.GetString(), token);
                }

                if (document.RootElement.TryGetProperty("Results", out var results)
                    && results.ValueKind == JsonValueKind.Array)
                {
                    foreach (var result in results.EnumerateArray())
                    {
                        if (result.TryGetProperty("FirstURL", out var firstUrl))
                        {
                            AddHost(hosts, firstUrl.GetString(), token);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Нет ответа.
            }
        }

        // Wikipedia: официальные ссылки в статье. Один запрос на язык.
        foreach (var lang in new[] { "en", "ru" })
        {
            var title = await FindWikiTitleAsync(lang, name, cancellationToken).ConfigureAwait(false);
            if (title is null)
            {
                continue;
            }

            var extlinks = await GetStringAsync(
                $"https://{lang}.wikipedia.org/w/api.php?action=query&prop=extlinks&titles="
                + Uri.EscapeDataString(title)
                + "&ellimit=100&format=json",
                cancellationToken).ConfigureAwait(false);
            if (extlinks is null)
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(extlinks);
                if (!document.RootElement.TryGetProperty("query", out var query)
                    || !query.TryGetProperty("pages", out var pages))
                {
                    continue;
                }

                foreach (var page in pages.EnumerateObject())
                {
                    if (!page.Value.TryGetProperty("extlinks", out var links)
                        || links.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var link in links.EnumerateArray())
                    {
                        if (link.TryGetProperty("*", out var href))
                        {
                            AddHost(hosts, href.GetString(), token);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Нет ответа.
            }

            if (hosts.Count > 0)
            {
                break;
            }
        }

        return hosts.Take(6).ToList();
    }

    private static async Task<string?> FindWikiTitleAsync(
        string lang,
        string name,
        CancellationToken cancellationToken)
    {
        var search = await GetStringAsync(
            $"https://{lang}.wikipedia.org/w/api.php?action=query&list=search&srsearch="
            + Uri.EscapeDataString(name)
            + "&format=json&srlimit=1",
            cancellationToken).ConfigureAwait(false);
        if (search is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(search);
            if (document.RootElement.TryGetProperty("query", out var query)
                && query.TryGetProperty("search", out var items)
                && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.TryGetProperty("title", out var title))
                    {
                        return title.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Нет ответа.
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> AskDeepSeekAsync(
        string name,
        string token,
        string apiKey,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        try
        {
            var prompt = BuildAiPrompt(name);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/chat/completions");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    model = "deepseek-chat",
                    messages = new[]
                    {
                        new { role = "system", content = "Ты помощник по сетевым доменам. Отвечай только JSON." },
                        new { role = "user", content = prompt },
                    },
                    temperature = 0.2,
                    max_tokens = 700,
                    stream = false,
                }),
                Encoding.UTF8,
                "application/json");

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                log($"  DeepSeek: HTTP {(int)response.StatusCode}.");
                return Array.Empty<string>();
            }

            using var document = JsonDocument.Parse(text);
            var content = document.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? string.Empty;
            log("  DeepSeek AI ответил.");
            return ExtractDomains(content, token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            log("  DeepSeek недоступен: " + ex.Message);
            return Array.Empty<string>();
        }
    }

    private static async Task<IReadOnlyList<string>> AskGeminiAsync(
        string name,
        string token,
        string apiKey,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        try
        {
            var prompt = BuildAiPrompt(name);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:generateContent?key="
                + Uri.EscapeDataString(apiKey));
            request.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    contents = new[]
                    {
                        new { parts = new[] { new { text = prompt } } },
                    },
                    generationConfig = new { temperature = 0.2, maxOutputTokens = 700 },
                }),
                Encoding.UTF8,
                "application/json");

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                log($"  Gemini: HTTP {(int)response.StatusCode}.");
                return Array.Empty<string>();
            }

            using var document = JsonDocument.Parse(text);
            var content = document.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString() ?? string.Empty;
            log("  Google Gemini ответил.");
            return ExtractDomains(content, token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            log("  Gemini недоступен: " + ex.Message);
            return Array.Empty<string>();
        }
    }

    private static string BuildAiPrompt(string name) =>
        "Собери домены, которые использует игра или сервис «" + name + "» для работы: "
        + "официальный сайт, API, вход, игровые серверы, CDN и поддомены. "
        + "Верни только JSON-массив строк с доменами (без URL, схем, портов и пояснений), "
        + "не более 40 самых важных. Не придумывай несуществующие домены.";

    private static IReadOnlyList<string> ExtractDomains(string text, string token)
    {
        var result = new List<string>();
        foreach (Match match in DomainRegex.Matches(text))
        {
            var host = NormalizeHost(match.Value);
            if (host is null || !host.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!result.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(host);
            }
        }

        return result;
    }

    private static bool IsRelevant(string host, string token, IReadOnlyList<string> seeds)
    {
        if (seeds.Any(seed =>
                NormalizeHost(seed)?.Equals(host, StringComparison.OrdinalIgnoreCase) == true))
        {
            return true;
        }

        return host.Contains(token, StringComparison.OrdinalIgnoreCase)
               || token.Contains(host.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }

    private static string SignificantToken(string name)
    {
        var tokens = Regex.Matches(name, @"[A-Za-zА-Яа-я0-9]{4,}")
            .Select(match => match.Value.ToLowerInvariant())
            .Where(value => value.Length >= 4)
            .OrderByDescending(value => value.Length)
            .ToList();
        return tokens.FirstOrDefault() ?? new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    private static void AddHost(HashSet<string> hosts, string? url, string token)
    {
        var host = NormalizeHost(url);
        if (host is null || NoiseHosts.Contains(host))
        {
            return;
        }

        if (host.Contains(token, StringComparison.OrdinalIgnoreCase)
            || token.Contains(host.Split('.')[0], StringComparison.OrdinalIgnoreCase))
        {
            hosts.Add(host);
        }
    }

    private static string? NormalizeHost(string? value)
    {
        var text = (value ?? string.Empty).Trim().Trim('"', '\'', ',', ';', '(', ')', '[', ']');
        if (text.Length == 0)
        {
            return null;
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            text = uri.Host;
        }

        text = text.TrimStart('*').TrimStart('.').TrimEnd('.').ToLowerInvariant();
        if (text.Contains('/') || text.Contains(' ') || text.Contains(':'))
        {
            return null;
        }

        return AddressService.Classify(text) is "domain" or "ip" ? text : null;
    }

    private static string BaseDomain(string host)
    {
        if (IPAddress.TryParse(host, out _))
        {
            return host;
        }

        var parts = host.Split('.');
        if (parts.Length <= 2)
        {
            return host;
        }

        var twoLevel = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "co.uk", "org.uk", "com.au", "co.jp", "com.br", "com.tr", "co.kr", "com.cn",
        };
        var tail = string.Join('.', parts[^2..]);
        return twoLevel.Contains(tail)
            ? string.Join('.', parts[^3..])
            : tail;
    }

    private static async Task<string?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private static async Task<string?> GetStringAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZOC/1.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ru,en;q=0.8");
        return client;
    }
}
