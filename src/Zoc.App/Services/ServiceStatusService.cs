using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.App.Services;

public enum ServiceHealth
{
    Unchecked,
    Ok,
    Partial,
    Down,
    Region,
}

public sealed record ServicePoint(string Label, string Url);

public sealed record ServiceDefinition(
    string Key,
    string Name,
    string Icon,
    string Color,
    string NavKey,
    string Tip,
    IReadOnlyList<ServicePoint> Points,
    string? IconUrl = null,
    bool IsCustom = false,
    bool UnavailableInRussia = false);

public sealed record ServiceCheckResult(
    ServiceDefinition Definition,
    ServiceHealth Health,
    string Detail,
    long LatencyMs,
    int OkPoints,
    int TotalPoints,
    bool NeedsBrowserCheck);

/// <summary>
/// Проверка доступности сервисов с текущими сетевыми настройками.
/// Смотрит не только «открылась ли главная», но и служебные точки,
/// чтобы отличить полную блокировку от частичной.
/// </summary>
public static class ServiceStatusService
{
    private static readonly HttpClient Http = CreateClient();

    public static IReadOnlyList<ServiceDefinition> Definitions { get; } = new[]
    {
        new ServiceDefinition(
            "youtube", "YouTube", "YT", "#FF0033", "zapret",
            "Проверяется главная и CDN превью.",
            new[]
            {
                new ServicePoint("сайт", "https://www.youtube.com/generate_204"),
                new ServicePoint("превью", "https://i.ytimg.com/generate_204"),
            }),
        new ServiceDefinition(
            "discord", "Discord", "D", "#5865F2", "zapret",
            "Проверяется API и CDN вложений.",
            new[]
            {
                new ServicePoint("API", "https://discord.com/api/v10/gateway"),
                new ServicePoint("CDN", "https://cdn.discordapp.com/embed/avatars/0.png"),
            }),
        new ServiceDefinition(
            "telegram", "Telegram", "TG", "#229ED9", "telegram",
            "Проверяется веб-версия и API Telegram.",
            new[]
            {
                new ServicePoint("веб", "https://web.telegram.org/"),
                new ServicePoint("API", "https://api.telegram.org/"),
            }),
        new ServiceDefinition(
            "twitch", "Twitch", "TW", "#9146FF", "zapret",
            "Проверяется сайт и API.",
            new[]
            {
                new ServicePoint("сайт", "https://www.twitch.tv/"),
                new ServicePoint("API", "https://api.twitch.tv/helix/"),
            }),
        new ServiceDefinition(
            "steam", "Steam", "S", "#66C0F4", "network",
            "Проверяется магазин и API.",
            new[]
            {
                new ServicePoint("магазин", "https://store.steampowered.com/"),
                new ServicePoint("API", "https://api.steampowered.com/ISteamWebAPIUtil/GetServerInfo/v1/"),
            }),
        new ServiceDefinition(
            "chatgpt", "ChatGPT", "AI", "#10A37F", "dns",
            "Проверяется сайт и API OpenAI.",
            new[]
            {
                new ServicePoint("сайт", "https://chatgpt.com/"),
                new ServicePoint("API", "https://api.openai.com/v1/models"),
            },
            UnavailableInRussia: true),
        new ServiceDefinition(
            "claude", "Claude", "C", "#D97757", "dns",
            "Проверяется сайт и API Anthropic.",
            new[]
            {
                new ServicePoint("сайт", "https://claude.ai/"),
                new ServicePoint("API", "https://api.anthropic.com/v1/models"),
            },
            UnavailableInRussia: true),
        new ServiceDefinition(
            "gemini", "Gemini", "✦", "#4285F4", "dns",
            "Проверяется сайт и API Google AI.",
            new[]
            {
                new ServicePoint("сайт", "https://gemini.google.com/"),
                new ServicePoint("API", "https://generativelanguage.googleapis.com/"),
            },
            UnavailableInRussia: true),
        new ServiceDefinition(
            "deepseek", "DeepSeek", "DS", "#4D6BFE", "dns",
            "Проверяется сайт и API DeepSeek.",
            new[]
            {
                new ServicePoint("сайт", "https://chat.deepseek.com/"),
                new ServicePoint("API", "https://api.deepseek.com/"),
            }),
        new ServiceDefinition(
            "grok", "Grok", "X", "#6B7280", "dns",
            "Проверяется сайт и API xAI.",
            new[]
            {
                new ServicePoint("сайт", "https://grok.com/"),
                new ServicePoint("API", "https://api.x.ai/v1/models"),
            },
            UnavailableInRussia: true),
        new ServiceDefinition(
            "qwen", "Qwen", "Q", "#615CED", "dns",
            "Проверяется сайт и API Alibaba Cloud.",
            new[]
            {
                new ServicePoint("сайт", "https://chat.qwen.ai/"),
                new ServicePoint("API", "https://dashscope.aliyuncs.com/"),
            }),
        new ServiceDefinition(
            "avito", "Avito", "A", "#00AAFF", "network",
            "Российский сервис. Проверяется с вашего текущего подключения.",
            new[]
            {
                new ServicePoint("сайт", "https://www.avito.ru/"),
                new ServicePoint("мобильный", "https://m.avito.ru/"),
            }),
        new ServiceDefinition(
            "gosuslugi", "Госуслуги", "Г", "#0D4CD3", "network",
            "Российский портал. Проверяется вход и ЕСИА.",
            new[]
            {
                new ServicePoint("портал", "https://www.gosuslugi.ru/"),
                new ServicePoint("ЕСИА", "https://esia.gosuslugi.ru/"),
            }),
        new ServiceDefinition(
            "vk", "ВКонтакте", "VK", "#0077FF", "network",
            "Российская соцсеть. Проверяется сайт и API.",
            new[]
            {
                new ServicePoint("сайт", "https://vk.com/"),
                new ServicePoint("API", "https://api.vk.com/method/utils.getServerTime"),
            }),
        new ServiceDefinition(
            "yandex", "Яндекс", "Я", "#FC3F1D", "network",
            "Российский поиск и сервисы. Проверяется поиск и главная.",
            new[]
            {
                new ServicePoint("поиск", "https://ya.ru/"),
                new ServicePoint("главная", "https://yandex.ru/"),
            }),
    };

    public static async Task<IReadOnlyList<ServiceCheckResult>> CheckAsync(
        IEnumerable<ServiceDefinition>? definitions = null,
        CancellationToken cancellationToken = default)
    {
        var list = (definitions ?? Definitions).ToList();
        var country = await GetCountryCodeAsync(cancellationToken).ConfigureAwait(false);
        // Не больше двух сервисов одновременно: проверка идёт чуть дольше,
        // зато не даёт пика CPU/TLS на старте приложения.
        using var gate = new SemaphoreSlim(2);
        var tasks = list.Select(async definition =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await CheckOneAsync(definition, country, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task<ServiceCheckResult> CheckOneAsync(
        ServiceDefinition definition,
        string? country,
        CancellationToken cancellationToken)
    {
        var points = definition.Points;
        // Для общей проверки достаточно основного адреса; запасной проверяем
        // только если основной недоступен. Это вдвое меньше TLS-соединений
        // и заметно ниже нагрузка на CPU при старте.
        var first = await ProbeAsync(points[0], cancellationToken).ConfigureAwait(false);
        var results = new List<ProbeResult> { first };
        if (points.Count > 1 && !first.Reachable)
        {
            results.Add(await ProbeAsync(points[1], cancellationToken).ConfigureAwait(false));
        }

        var ok = results.Count(result => result.Reachable);
        var total = results.Count;
        var region = results.Any(result => result.StatusCode == 451 || result.RegionRestricted);
        var browser = results.Any(result => result.StatusCode is 403 or 429 || result.Restricted);
        var latencies = results
            .Where(result => result.Reachable && result.Ms > 0)
            .Select(result => result.Ms)
            .ToList();
        var latency = latencies.Count > 0 ? (long)latencies.Average() : 0;

        var health = region
            ? ServiceHealth.Region
            : ok == 0
                ? ServiceHealth.Down
                : ok < total || browser || latency > 2500
                    ? ServiceHealth.Partial
                    : ServiceHealth.Ok;

        var parts = results
            .Select(result => result.Reachable
                ? $"{result.Point.Label}: {result.StatusCode?.ToString() ?? "OK"}"
                : $"{result.Point.Label}: нет ответа")
            .ToList();
        var detail = string.Join(" · ", parts);
        if (region)
        {
            detail += " · ограничение по региону";
        }
        else if (browser)
        {
            detail += " · возможно ограничение, нужна проверка в браузере";
        }

        if (country is "RU"
            && definition.UnavailableInRussia
            && health is ServiceHealth.Ok or ServiceHealth.Partial)
        {
            health = ServiceHealth.Region;
            detail += " · сервис официально недоступен в России (IP: RU)";
        }

        return new ServiceCheckResult(
            definition,
            health,
            detail,
            latency,
            ok,
            total,
            browser);
    }

    private static async Task<string?> GetCountryCodeAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var trace = await Http
                .GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", cts.Token)
                .ConfigureAwait(false);
            foreach (var line in trace.Split('\n'))
            {
                if (line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase))
                {
                    var code = line[4..].Trim();
                    if (code.Length == 2)
                    {
                        return code.ToUpperInvariant();
                    }
                }
            }
        }
        catch (Exception)
        {
            // Пробуем другой сервис.
        }

        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        fallbackCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var code = await Http
                .GetStringAsync("https://ipapi.co/country/", fallbackCts.Token)
                .ConfigureAwait(false);
            code = code.Trim().ToUpperInvariant();
            if (code.Length == 2)
            {
                return code;
            }
        }
        catch (Exception)
        {
            // Страну определить не удалось — региональные правила не применяем.
        }

        return null;
    }

    private static async Task<ProbeResult> ProbeAsync(
        ServicePoint point,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, point.Url);
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZOC/1.0");
            using var response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            stopwatch.Stop();
            var code = (int)response.StatusCode;
            var body = await ReadBodyPrefixAsync(response, cts.Token).ConfigureAwait(false);
            var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri
                ?? point.Url;
            var region = code == 451
                         || HasRegionMarker(body)
                         || HasRegionUrl(finalUrl)
                         || (body.Contains("unable to load site", StringComparison.Ordinal)
                             && body.Contains("vpn", StringComparison.Ordinal));
            var restricted = code is 403 or 429 || HasRestrictionMarker(body);
            return new ProbeResult(
                point,
                code < 500,
                code,
                stopwatch.ElapsedMilliseconds,
                region,
                restricted);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new ProbeResult(point, false, null, stopwatch.ElapsedMilliseconds, false, false);
        }
        catch (Exception)
        {
            stopwatch.Stop();
            return new ProbeResult(point, false, null, stopwatch.ElapsedMilliseconds, false, false);
        }
    }

    private static async Task<string> ReadBodyPrefixAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            var buffer = new byte[65536];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream
                    .ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total == 0
                ? string.Empty
                : Encoding.UTF8.GetString(buffer, 0, total).ToLowerInvariant();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static bool HasRegionMarker(string body) =>
        body.Contains("not available in your country", StringComparison.Ordinal)
        || body.Contains("not available in your region", StringComparison.Ordinal)
        || body.Contains("unavailable in your country", StringComparison.Ordinal)
        || body.Contains("unavailable in your region", StringComparison.Ordinal)
        || body.Contains("unsupported country", StringComparison.Ordinal)
        || body.Contains("unsupported region", StringComparison.Ordinal)
        || body.Contains("not supported in your country", StringComparison.Ordinal)
        || body.Contains("country is not supported", StringComparison.Ordinal)
        || body.Contains("isn't available in your country", StringComparison.Ordinal)
        || body.Contains("blocked in your country", StringComparison.Ordinal)
        || body.Contains("geo-block", StringComparison.Ordinal)
        || body.Contains("geoblock", StringComparison.Ordinal)
        || body.Contains("app unavailable", StringComparison.Ordinal)
        || body.Contains("only available in certain regions", StringComparison.Ordinal)
        || body.Contains("available in certain regions", StringComparison.Ordinal)
        || body.Contains("view supported countries", StringComparison.Ordinal)
        || body.Contains("service is not available in your region", StringComparison.Ordinal)
        || body.Contains("if you are using a vpn, try turning it off", StringComparison.Ordinal)
        || body.Contains("пока не поддерживается в вашей стране", StringComparison.Ordinal)
        || body.Contains("не поддерживается в вашей стране", StringComparison.Ordinal)
        || body.Contains("недоступно в вашей стране", StringComparison.Ordinal)
        || body.Contains("недоступен в вашей стране", StringComparison.Ordinal)
        || body.Contains("roskomnadzor", StringComparison.Ordinal)
        || body.Contains("rkn.gov", StringComparison.Ordinal)
        || body.Contains("eais.rkn", StringComparison.Ordinal)
        || body.Contains("warning.rt.ru", StringComparison.Ordinal);

    private static bool HasRegionUrl(string url) =>
        url.Contains("unavailable-in-region", StringComparison.Ordinal)
        || url.Contains("app-unavailable", StringComparison.Ordinal)
        || url.Contains("not-available-in", StringComparison.Ordinal)
        || url.Contains("region-block", StringComparison.Ordinal)
        || url.Contains("blocked-in", StringComparison.Ordinal);

    private static bool HasRestrictionMarker(string body) =>
        body.Contains("captcha", StringComparison.Ordinal)
        || body.Contains("checking your browser", StringComparison.Ordinal)
        || body.Contains("cf-challenge", StringComparison.Ordinal)
        || body.Contains("just a moment", StringComparison.Ordinal)
        || body.Contains("access denied", StringComparison.Ordinal)
        || body.Contains("temporarily unavailable", StringComparison.Ordinal)
        || body.Contains("доступ ограничен", StringComparison.Ordinal)
        || body.Contains("доступ к информационному ресурсу", StringComparison.Ordinal)
        || body.Contains("заблокирован", StringComparison.Ordinal)
        || body.Contains("запрещён", StringComparison.Ordinal)
        || body.Contains("запрещен", StringComparison.Ordinal)
        || body.Contains("слишком много запросов", StringComparison.Ordinal)
        || body.Contains("проверка безопасности", StringComparison.Ordinal);

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(7),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private sealed record ProbeResult(
        ServicePoint Point,
        bool Reachable,
        int? StatusCode,
        long Ms,
        bool RegionRestricted,
        bool Restricted);
}
