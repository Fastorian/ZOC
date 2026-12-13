using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed record TestTarget(string Name, string Url, string Host, string Kind = "http")
{
    public string Display => $"{Name} ({Host})";
}

public sealed record ProbeResult(string Target, bool Ok, double Ms, string Detail);

public sealed record StrategyTestResult(
    string Strategy,
    int Passed,
    int Total,
    double AvgMs,
    string Verdict,
    string Detail,
    bool Best);

public sealed record TestSessionResult(
    IReadOnlyList<StrategyTestResult> Strategies,
    StrategyTestResult? Baseline,
    IReadOnlyList<TestTarget> Targets,
    string ReportPath,
    string ReportText,
    double ElapsedSeconds);

/// <summary>Проверка стратегий: прямой запуск winws, HTTP/PING-пробы, отчёт.</summary>
public sealed class TesterService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZOC/1.0");
        return client;
    }

    private static readonly TestTarget[] DefaultTargets =
    [
        // Discord
        new("DiscordMain", "https://discord.com", "discord.com"),
        new("DiscordGateway", "https://gateway.discord.gg", "gateway.discord.gg"),
        new("DiscordCDN", "https://cdn.discordapp.com", "cdn.discordapp.com"),
        new("DiscordMedia", "https://media.discordapp.net", "media.discordapp.net"),
        new("DiscordUpdates", "https://updates.discord.com", "updates.discord.com"),

        // YouTube
        new("YouTubeWeb", "https://www.youtube.com", "www.youtube.com"),
        new("YouTubeShort", "https://youtu.be", "youtu.be"),
        new("YouTubeImage", "https://i.ytimg.com", "i.ytimg.com"),
        new("YouTubeVideoRedirect", "https://redirector.googlevideo.com", "redirector.googlevideo.com"),

        // Google
        new("GoogleMain", "https://www.google.com", "www.google.com"),
        new("GoogleGstatic", "https://www.gstatic.com", "www.gstatic.com"),
        new("GoogleDNS8888", "PING:8.8.8.8", "8.8.8.8", "ping"),

        // Cloudflare
        new("CloudflareWeb", "https://www.cloudflare.com", "www.cloudflare.com"),
        new("CloudflareCDN", "https://cdnjs.cloudflare.com", "cdnjs.cloudflare.com"),
        new("CloudflareDNS1111", "PING:1.1.1.1", "1.1.1.1", "ping"),

        // Twitch
        new("TwitchMain", "https://www.twitch.tv", "www.twitch.tv"),
        new("TwitchCDN", "https://static.twitchcdn.net", "static.twitchcdn.net"),
        new("TwitchAPI", "https://gql.twitch.tv", "gql.twitch.tv"),

        // Steam
        new("SteamStore", "https://store.steampowered.com", "store.steampowered.com"),
        new("SteamCommunity", "https://steamcommunity.com", "steamcommunity.com"),
        new("SteamAPI", "https://api.steampowered.com", "api.steampowered.com"),
        new("SteamCDN", "https://cdn.steamstatic.com", "cdn.steamstatic.com"),

        // Telegram
        new("TelegramWeb", "https://web.telegram.org", "web.telegram.org"),
        new("TelegramOrg", "https://telegram.org", "telegram.org"),
        new("TelegramShort", "https://t.me", "t.me"),

        // Instagram
        new("InstagramWeb", "https://www.instagram.com", "www.instagram.com"),
        new("InstagramAPI", "https://i.instagram.com", "i.instagram.com"),
        new("InstagramCDN", "https://scontent.cdninstagram.com", "scontent.cdninstagram.com"),

        // X (Twitter)
        new("XMain", "https://x.com", "x.com"),
        new("XCDN", "https://abs.twimg.com", "abs.twimg.com"),
        new("XAPI", "https://api.x.com", "api.x.com"),

        // Facebook
        new("FacebookMain", "https://www.facebook.com", "www.facebook.com"),
        new("FacebookCDN", "https://static.xx.fbcdn.net", "static.xx.fbcdn.net"),

        // GitHub
        new("GitHubMain", "https://github.com", "github.com"),
        new("GitHubAPI", "https://api.github.com", "api.github.com"),
        new("GitHubRaw", "https://raw.githubusercontent.com", "raw.githubusercontent.com"),

        // Spotify
        new("SpotifyWeb", "https://open.spotify.com", "open.spotify.com"),
        new("SpotifyCDN", "https://i.scdn.co", "i.scdn.co"),

        // Прочее
        new("VKMain", "https://vk.com", "vk.com"),
        new("RutubeMain", "https://rutube.ru", "rutube.ru"),
        new("TikTokMain", "https://www.tiktok.com", "www.tiktok.com"),
        new("RedditMain", "https://www.reddit.com", "www.reddit.com"),
    ];

    private static readonly string[] FastNames =
    [
        "DiscordMain", "DiscordGateway",
        "YouTubeWeb", "YouTubeVideoRedirect",
        "GoogleMain", "CloudflareWeb",
        "TwitchMain", "SteamCommunity",
        "TelegramWeb", "InstagramWeb",
        "XMain", "GitHubMain",
    ];

    private static readonly TestTarget[] DeepTargets =
    [
        new("YouTubeDeep", "https://www.youtube.com/watch?v=jNQXAC9IVRw", "www.youtube.com", "http"),
        new("YouTubeDeepHQ", "https://www.youtube.com/results?search_query=music", "www.youtube.com", "http"),
        new("DiscordDeep", "https://discord.com/api/v10/gateway", "discord.com", "http"),
        new("TwitchDeep", "https://www.twitch.tv/directory", "www.twitch.tv", "http"),
        new("SteamDeep", "https://store.steampowered.com/app/730", "store.steampowered.com", "http"),
    ];

    private static readonly Regex TargetRegex = new(
        @"^\s*([A-Za-z0-9_]+)\s*=\s*""([^""]+)""",
        RegexOptions.Compiled);

    private readonly ZapretService _zapret;
    private readonly AppSettings _settings;
    private readonly Action<string, string>? _log;

    public TesterService(ZapretService zapret, AppSettings settings, Action<string, string>? log = null)
    {
        _zapret = zapret;
        _settings = settings;
        _log = log;
    }

    public IReadOnlyList<TestTarget> LoadTargets(bool deep = false)
    {
        var targets = new List<TestTarget>();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Add(TestTarget target)
        {
            if (byName.TryGetValue(target.Name, out var existing))
            {
                targets[existing] = target;
                return;
            }

            byName[target.Name] = targets.Count;
            targets.Add(target);
        }

        // Встроенный широкий набор сервисов, даже если targets.txt старый.
        foreach (var target in DefaultTargets)
        {
            Add(target);
        }

        var path = Path.Combine(_zapret.UtilsDir, "targets.txt");
        if (File.Exists(path))
        {
            try
            {
                foreach (var line in TextFile.ReadSmart(path).Split('\n'))
                {
                    var match = TargetRegex.Match(line);
                    if (!match.Success)
                    {
                        continue;
                    }

                    var name = match.Groups[1].Value;
                    var value = match.Groups[2].Value.Trim();
                    if (value.StartsWith("PING:", StringComparison.OrdinalIgnoreCase))
                    {
                        Add(new TestTarget(name, string.Empty, value[5..].Trim(), "ping"));
                    }
                    else if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
                    {
                        Add(new TestTarget(name, value, uri.Host));
                    }
                }
            }
            catch (Exception)
            {
                // Битый targets.txt — остаётся встроенный список.
            }
        }

        if (deep)
        {
            foreach (var target in DeepTargets)
            {
                Add(target);
            }
        }

        return targets;
    }

    public IReadOnlyList<TestTarget> FastTargets(IReadOnlyList<TestTarget> all)
    {
        var byName = all
            .GroupBy(target => target.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var result = new List<TestTarget>();
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in FastNames)
        {
            if (byName.TryGetValue(name, out var target) && hosts.Add(target.Host))
            {
                result.Add(target);
            }
        }

        if (result.Count >= 6)
        {
            return result;
        }

        // Если targets.txt переименовал цели — берём по одной на уникальный хост.
        foreach (var target in all)
        {
            if (hosts.Add(target.Host))
            {
                result.Add(target);
            }

            if (result.Count >= 12)
            {
                break;
            }
        }

        return result.Count > 0 ? result : all.Take(12).ToList();
    }

    public async Task<TestSessionResult> RunAsync(
        IReadOnlyList<string> strategies,
        IReadOnlyList<TestTarget> targets,
        bool deep,
        bool baseline,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? progress = null)
    {
        if (strategies.Count == 0)
        {
            throw new ZapretException("Не выбрана ни одна стратегия");
        }

        if (targets.Count == 0)
        {
            throw new ZapretException("Не найдены цели для проверки");
        }

        _zapret.EnsureReady();

        var service = await _zapret.GetServiceAsync(cancellationToken).ConfigureAwait(false);
        var serviceWasRunning = service.Running;
        var started = DateTime.UtcNow;

        if (service.Running)
        {
            _log?.Invoke("Останавливаю службу zapret на время проверки…", "muted");
            await _zapret.StopServiceAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        StrategyTestResult? baselineResult = null;
        var results = new List<StrategyTestResult>();
        progress?.Invoke(0, strategies.Count, "Подготовка к проверке…");

        try
        {
            if (baseline)
            {
                _log?.Invoke("Проверяю «Напрямую»…", "muted");
                progress?.Invoke(0, strategies.Count, "Проверяю «Напрямую»…");
                baselineResult = await TestWithoutStrategyAsync(targets, cancellationToken).ConfigureAwait(false);
            }

            for (var index = 0; index < strategies.Count; index++)
            {
                var strategy = strategies[index];
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Invoke(index, strategies.Count, $"Проверяю «{strategy}»…");
                _log?.Invoke($"Стратегия «{strategy}»…", "info");

                var probes = new List<ProbeResult>();
                try
                {
                    await _zapret.StandaloneStartAsync(strategy, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    probes = await ProbeAllAsync(targets, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    probes.Add(new ProbeResult("запуск", false, 0, ex.Message));
                }
                finally
                {
                    // Отмена не должна оставлять winws.exe висеть в фоне.
                    await _zapret.StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);
                }

                var passed = probes.Count(probe => probe.Ok);
                var avg = probes.Where(probe => probe.Ok).Select(probe => probe.Ms).DefaultIfEmpty(0).Average();
                var verdict = passed == targets.Count ? "работает"
                    : passed >= Math.Max(1, targets.Count / 2) ? "частично"
                    : "не работает";

                results.Add(new StrategyTestResult(
                    strategy,
                    passed,
                    targets.Count,
                    Math.Round(avg, 1),
                    verdict,
                    BuildDetail(probes),
                    false));

                progress?.Invoke(index + 1, strategies.Count, $"Проверено: {strategy}");
            }
        }
        finally
        {
            // Возвращаем прежнее состояние службы даже после отмены проверки.
            await _zapret.StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);

            if (serviceWasRunning)
            {
                try
                {
                    _log?.Invoke("Возвращаю службу zapret…", "muted");
                    await _zapret.StartServiceAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log?.Invoke("Не удалось вернуть службу: " + ex.Message, "warn");
                }
            }
        }

        if (results.Count > 0)
        {
            var best = results
                .Where(item => item.Passed > 0)
                .OrderByDescending(item => item.Passed)
                .ThenBy(item => item.AvgMs)
                .FirstOrDefault();
            if (best is not null)
            {
                var index = results.IndexOf(best);
                results[index] = best with { Best = true };
            }
        }

        var elapsed = (DateTime.UtcNow - started).TotalSeconds;
        var reportText = BuildReport(targets, results, baselineResult, elapsed);
        string reportPath;
        try
        {
            Directory.CreateDirectory(AppPaths.ResultsDir);
            reportPath = Path.Combine(
                AppPaths.ResultsDir,
                $"test_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
            File.WriteAllText(reportPath, reportText, new UTF8Encoding(false));
        }
        catch (Exception)
        {
            reportPath = string.Empty;
        }

        return new TestSessionResult(results, baselineResult, targets, reportPath, reportText, elapsed);
    }

    private async Task<StrategyTestResult> TestWithoutStrategyAsync(
        IReadOnlyList<TestTarget> targets,
        CancellationToken cancellationToken)
    {
        await _zapret.StopWinwsAsync(cancellationToken).ConfigureAwait(false);
        var probes = await ProbeAllAsync(targets, cancellationToken).ConfigureAwait(false);
        var passed = probes.Count(probe => probe.Ok);
        var avg = probes.Where(probe => probe.Ok).Select(probe => probe.Ms).DefaultIfEmpty(0).Average();

        return new StrategyTestResult(
            "Напрямую",
            passed,
            targets.Count,
            Math.Round(avg, 1),
            passed == targets.Count ? "работает" : passed >= Math.Max(1, targets.Count / 2) ? "частично" : "не работает",
            BuildDetail(probes),
            false);
    }

    private async Task<List<ProbeResult>> ProbeAllAsync(
        IReadOnlyList<TestTarget> targets,
        CancellationToken cancellationToken)
    {
        // Не запускаем десятки запросов одновременно: winws обслуживает один
        // инстанс, и перегрузка даёт ложные таймауты.
        using var gate = new SemaphoreSlim(12, 12);
        var tasks = targets.Select(async target =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ProbeAsync(target, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        var probes = await Task.WhenAll(tasks).ConfigureAwait(false);
        return probes.ToList();
    }

    private async Task<ProbeResult> ProbeAsync(TestTarget target, CancellationToken cancellationToken)
    {
        var timeout = Math.Clamp(_settings.Timeout, 3, 30);

        if (target.Kind == "ping")
        {
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                var reply = await ping.SendPingAsync(target.Host, timeout * 1000).ConfigureAwait(false);
                return reply.Status == IPStatus.Success
                    ? new ProbeResult(target.Name, true, reply.RoundtripTime, "ping")
                    : new ProbeResult(target.Name, false, 0, reply.Status.ToString());
            }
            catch (Exception ex)
            {
                return new ProbeResult(target.Name, false, 0, ex.Message);
            }
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(timeout));

            var stopwatch = Stopwatch.StartNew();
            using var response = await Http
                .GetAsync(target.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            stopwatch.Stop();

            var code = (int)response.StatusCode;
            // Ответ сервера означает, что TLS/хост доступны. 451 и «мягкие»
            // заглушки провайдера считаем блокировкой, а 401/403/404 — нет.
            var reachable = code is (>= 200 and < 300) or 401 or 403 or 404 or 410;
            return reachable
                ? new ProbeResult(target.Name, true, stopwatch.Elapsed.TotalMilliseconds, code.ToString())
                : new ProbeResult(target.Name, false, stopwatch.Elapsed.TotalMilliseconds, "HTTP " + code);
        }
        catch (Exception ex)
        {
            var message = ex is TaskCanceledException ? "таймаут" : ex.Message;
            return new ProbeResult(target.Name, false, 0, message);
        }
    }

    private static string BuildDetail(IReadOnlyList<ProbeResult> probes)
    {
        var failed = probes.Where(probe => !probe.Ok).Select(probe => probe.Target).ToList();
        return failed.Count == 0
            ? "все цели доступны"
            : "недоступно: " + string.Join(", ", failed.Take(4));
    }

    private static string BuildReport(
        IReadOnlyList<TestTarget> targets,
        IReadOnlyList<StrategyTestResult> results,
        StrategyTestResult? baseline,
        double elapsed)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ZOC — проверка стратегий " + DateTime.Now.ToString("dd.MM.yyyy HH:mm"));
        builder.AppendLine("Цели: " + string.Join(", ", targets.Select(target => target.Display)));
        builder.AppendLine(new string('-', 70));

        if (baseline is not null)
        {
            builder.AppendLine($"Напрямую: {baseline.Passed}/{baseline.Total}, {baseline.AvgMs:F0} мс, {baseline.Verdict}");
        }

        foreach (var item in results)
        {
            builder.AppendLine(
                $"{item.Strategy}: {item.Passed}/{item.Total}, {item.AvgMs:F0} мс, {item.Verdict}" +
                (item.Best ? "  ← лучшая" : string.Empty));
            if (item.Detail.Length > 0)
            {
                builder.AppendLine("  " + item.Detail);
            }
        }

        builder.AppendLine(new string('-', 70));
        builder.AppendLine($"Время проверки: {elapsed:F0} с");
        return builder.ToString();
    }
}
