using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Zoc.Core;

/// <summary>Результат проверки одного узла WARP: TCP 443 и TLS до consumer-masque.</summary>
public sealed record WarpNodeProbe(
    string Address,
    bool TcpOk,
    int TcpMs,
    bool TlsOk,
    int TlsMs,
    string Error);

/// <summary>
/// «Починить WARP» — порт Python-модуля warp_fix.py:
/// списки обхода zapret, запуск службы, проверка узлов Cloudflare,
/// MASQUE с перебором endpoint'ов и проверка выхода в интернет.
/// </summary>
public static class WarpFixService
{
    public static readonly string[] WarpHosts =
    [
        "cloudflareclient.com",
        "consumer-masque.cloudflareclient.com",
        "engage.cloudflareclient.com",
        "connectivity.cloudflareclient.com",
        "zero-trust-client.cloudflareclient.com",
        "notifications.cloudflareclient.com",
        "api.devices.cloudflare.com",
        "cloudflare-dns.com",
        "one.one.one.one",
        "cloudflare-gateway.com",
        "cloudflarewarp.com",
        "warp.plus",
        "cloudflareportal.com",
        "cloudflareok.com",
        "cloudflarecp.com",
        "time.cloudflare.com",
        "a.nel.cloudflare.com",
    ];

    public static readonly string[] WarpNets =
    [
        "162.159.192.0/24",
        "162.159.193.0/24",
        "162.159.197.0/24",
        "162.159.198.0/24",
        "162.159.199.0/24",
        "2606:4700:100::/48",
        "2606:4700:102::/48",
        "2606:4700:103::/48",
    ];

    public static readonly string[] TcpCheckEndpoints =
    [
        "162.159.198.3",
        "162.159.198.4",
        "162.159.198.2",
        "162.159.199.2",
        "162.159.192.1",
    ];

    public static readonly string[] DnsCheckHosts =
    [
        "engage.cloudflareclient.com",
        "api.devices.cloudflare.com",
        "connectivity.cloudflareclient.com",
    ];

    private static readonly (string Endpoint, string Options)[] FallbackAttempts =
    [
        ("", "h3-with-h2-fallback"),
        ("", "h2-only"),
    ];

    private const string IncludeHeader = "# ZOC: обход блокировок Cloudflare WARP (кнопка «Починить WARP»)";
    private const string ExcludeHeader = "# ZOC: исключения Cloudflare WARP (добавлено кнопкой «Починить WARP»)";
    private const string MasqueServerName = "consumer-masque.cloudflareclient.com";

    private static readonly HttpClient TraceClient = CreateTraceClient();

    public static async Task<string> RepairAsync(
        ZapretService zapret,
        Action<string, string>? log = null,
        string strategyName = "",
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await RepairCoreAsync(zapret, log, strategyName, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await WarpService.TryForceStopAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            await WarpService.TryForceStopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<string> RepairCoreAsync(
        ZapretService zapret,
        Action<string, string>? log = null,
        string strategyName = "",
        CancellationToken cancellationToken = default)
    {
        if (WarpService.FindCli() is null)
        {
            throw new ZapretException(
                "Cloudflare WARP не установлен. Нажмите «Установить WARP» и повторите.");
        }

        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException("Для починки WARP нужны права администратора.");
        }

        void Log(string message, string kind = "info") => log?.Invoke(message, kind);

        Log("1/5 · обновляю списки zapret для Cloudflare WARP");
        ApplyZapretInclusions(zapret, log);

        Log("2/5 · запускаю или перезапускаю zapret с новыми списками");
        var zapretState = await EnsureZapretRunningAsync(zapret, log, strategyName, cancellationToken)
            .ConfigureAwait(false);
        await FlushDnsAsync(log, cancellationToken).ConfigureAwait(false);

        Log("3/5 · проверяю доступность узлов Cloudflare");
        var working = await ProbeCloudflareAsync(log, cancellationToken).ConfigureAwait(false);

        Log("4/5 · настраиваю MASQUE и подключаю WARP");
        try
        {
            await WarpService.DisconnectTunnelAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Мог быть уже отключён или служба ещё не готова.
        }

        var attempts = BuildAttempts(working);
        WarpInfo? status = null;
        var usedEndpoint = string.Empty;
        var usedOptions = string.Empty;

        for (var index = 0; index < attempts.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (endpoint, options) = attempts[index];
            var place = endpoint.Length > 0 ? endpoint : "автоматический endpoint";
            var number = index + 1;
            Log($"Попытка {number}/{attempts.Count}: MASQUE, {place}, {options}…");

            try
            {
                status = await WarpService
                    .ConnectMasqueWithEndpointAsync(endpoint, options, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ZapretException ex)
            {
                Log($"Попытка {number}: {ex.Message}", "warn");
                continue;
            }

            if (status.Connected == true)
            {
                usedEndpoint = endpoint;
                usedOptions = options;
                Log($"MASQUE подключён: {place}, {options}.", "ok");
                break;
            }

            Log($"Попытка {number}: состояние «{status.State}».", "warn");
        }

        if (status?.Connected != true)
        {
            // Последний шанс: иногда MASQUE блокируется провайдером,
            // а обычный WireGuard проходит.
            try
            {
                Log("Пробую WireGuard как резерв…");
                var wireGuardMessage = await WarpService
                    .ConnectAsync("wireguard", cancellationToken)
                    .ConfigureAwait(false);
                Log("WARP подключён по WireGuard.", "ok");
                return wireGuardMessage
                       + " Адреса Cloudflare WARP добавлены в обход zapret; "
                       + zapretState + ".";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log("WireGuard не подключился: " + ex.Message, "warn");
            }

            try
            {
                await WarpService.ResetEndpointAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Log("Не удалось вернуть автоматический endpoint WARP.", "warn");
            }

            throw new ZapretException(
                "WARP так и не подключился ни по MASQUE, ни по WireGuard.\n\n"
                + "zapret запущен и домены WARP добавлены в обход, но провайдер не пропустил "
                + "ни один вариант. Попробуйте другую сеть или режим «Только DNS (HTTPS)».");
        }

        var (online, traceMessage) = await TraceStatusAsync(cancellationToken).ConfigureAwait(false);
        Log(traceMessage, online ? "ok" : "warn");

        var endpointNote = usedEndpoint.Length > 0 ? usedEndpoint : "автоматический";
        var optionsNote = usedOptions.Length > 0 ? usedOptions : "h3-with-h2-fallback";
        return $"WARP подключён по MASQUE (endpoint: {endpointNote}, {optionsNote}). "
               + $"Адреса Cloudflare WARP добавлены в обход zapret; {zapretState}.";
    }

    /// <summary>Подробная проверка узлов для карточки «Диагностика» (без записи в журнал).</summary>
    public static async Task<IReadOnlyList<WarpNodeProbe>> ProbeNodesAsync(CancellationToken cancellationToken = default)
    {
        var tasks = TcpCheckEndpoints.Select(async ip =>
        {
            var tcp = await TcpProbeAsync(ip, cancellationToken).ConfigureAwait(false);
            var tls = await TlsProbeAsync(ip, cancellationToken).ConfigureAwait(false);
            var error = tls.Ok
                ? string.Empty
                : tls.Error.Length > 0
                    ? tls.Error
                    : tcp.Error;
            return new WarpNodeProbe(ip, tcp.Ok, tcp.Ms, tls.Ok, tls.Ms, error);
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<string>> ProbeCloudflareAsync(
        Action<string, string>? log = null,
        CancellationToken cancellationToken = default)
    {
        void Log(string message, string kind = "info") => log?.Invoke(message, kind);

        var dnsTasks = DnsCheckHosts.Select(host => ResolveHostAsync(host, cancellationToken)).ToArray();
        var tcpTasks = TcpCheckEndpoints.Select(ip => TcpProbeAsync(ip, cancellationToken)).ToArray();
        var tlsTasks = TcpCheckEndpoints.Select(ip => TlsProbeAsync(ip, cancellationToken)).ToArray();

        var dnsResults = await Task.WhenAll(dnsTasks).ConfigureAwait(false);
        var tcpResults = await Task.WhenAll(tcpTasks).ConfigureAwait(false);
        var tlsResults = await Task.WhenAll(tlsTasks).ConfigureAwait(false);

        Log("Проверяю DNS Cloudflare…");
        foreach (var item in dnsResults)
        {
            if (item.Addresses.Length > 0)
            {
                Log($"• {item.Host} → {string.Join(", ", item.Addresses.Take(3))}", "muted");
            }
            else
            {
                Log($"• {item.Host} — DNS не отвечает ({item.Error})", "warn");
            }
        }

        Log("Проверяю узлы WARP по TCP 443…");
        for (var index = 0; index < TcpCheckEndpoints.Length; index++)
        {
            var ip = TcpCheckEndpoints[index];
            var probe = tcpResults[index];
            if (probe.Ok)
            {
                Log($"• {ip}:443 — TCP доступен ({probe.Ms} мс)", "muted");
            }
            else
            {
                Log($"• {ip}:443 — TCP недоступен ({probe.Error})", "warn");
            }
        }

        Log("Проверяю TLS до узлов WARP (это и есть обход блокировки)…");
        var working = new List<string>();
        for (var index = 0; index < TcpCheckEndpoints.Length; index++)
        {
            var ip = TcpCheckEndpoints[index];
            var probe = tlsResults[index];
            if (probe.Ok)
            {
                working.Add(ip);
                Log($"• {ip}:443 — TLS проходит ({probe.Ms} мс)", "ok");
            }
            else
            {
                Log($"• {ip}:443 — TLS не проходит ({probe.Error})", "muted");
            }
        }

        if (working.Count > 0)
        {
            Log(
                "Узлы, доступные для MASQUE: "
                + string.Join(", ", working.Select(ip => $"{ip}:443")),
                "ok");
        }
        else
        {
            Log(
                "Ни один узел WARP не пропускает TLS. Проверьте, что zapret запущен "
                + "и в его списке обхода есть cloudflareclient.com.",
                "warn");
        }

        return working;
    }

    public static void ApplyZapretInclusions(ZapretService zapret, Action<string, string>? log = null)
    {
        if (!zapret.IsValid)
        {
            throw new ZapretException(
                "Папка zapret не настроена. Укажите её в «Настройках», затем повторите.");
        }

        zapret.EnsureUserLists();
        var lists = zapret.ListsDir;
        var backupDir = Path.Combine(
            AppPaths.DataDir,
            "backups",
            $"warp-lists-{DateTime.Now:yyyyMMdd-HHmmss}");

        var removedHosts = RemoveEntries(
            Path.Combine(lists, "list-exclude-user.txt"),
            WarpHosts,
            backupDir);
        var removedNets = RemoveEntries(
            Path.Combine(lists, "ipset-exclude-user.txt"),
            WarpNets,
            backupDir);

        if (removedHosts > 0 || removedNets > 0)
        {
            log?.Invoke(
                $"Убрано из исключений zapret: {removedHosts} домен(ов), {removedNets} IP-строк(и).",
                "muted");
        }

        var added = AddEntries(
            Path.Combine(lists, "list-general-user.txt"),
            WarpHosts,
            IncludeHeader,
            backupDir);

        if (added > 0)
        {
            log?.Invoke($"Добавлено в обход zapret: {added} домен(ов) WARP.", "ok");
        }
        else
        {
            log?.Invoke("Домены WARP уже есть в списке обхода zapret.", "muted");
        }
    }

    private static async Task<string> EnsureZapretRunningAsync(
        ZapretService zapret,
        Action<string, string>? log,
        string strategyName,
        CancellationToken cancellationToken)
    {
        void Log(string message, string kind = "info") => log?.Invoke(message, kind);

        var info = await zapret.GetServiceAsync(cancellationToken).ConfigureAwait(false);
        if (info.Running)
        {
            if (!WindowsNative.IsAdmin())
            {
                throw new ZapretException(
                    "Нужны права администратора, чтобы перезапустить службу zapret.");
            }

            Log("Перезапускаю службу zapret…");
            var restarted = await zapret.RestartServiceAsync(cancellationToken).ConfigureAwait(false);
            Log(restarted, "ok");
            return "служба zapret перезапущена";
        }

        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException(
                "Чтобы zapret обходил блокировку WARP, его нужно запустить, "
                + "а для этого нужны права администратора.");
        }

        var name = await PickStrategyAsync(zapret, strategyName, cancellationToken).ConfigureAwait(false);
        if (info.Installed)
        {
            Log("Запускаю службу zapret…");
            var started = await zapret.StartServiceAsync(cancellationToken).ConfigureAwait(false);
            Log(started, "ok");
            return "служба zapret запущена";
        }

        if (WinService.ProcessRunning("winws.exe") || WinService.ProcessRunning("winws2.exe"))
        {
            Log("zapret уже запущен вручную — перезапускаю с новыми списками…");
            await zapret.StopWinwsAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        Log($"Запускаю zapret без службы: «{name}»…");
        await zapret.StandaloneStartAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false);
        Log("zapret запущен.", "ok");
        return $"zapret запущен (стратегия «{name}»)";
    }

    private static async Task<string> PickStrategyAsync(
        ZapretService zapret,
        string preferred,
        CancellationToken cancellationToken)
    {
        var names = zapret.GetStrategies().Select(item => item.Name).ToList();
        if (names.Count == 0)
        {
            throw new ZapretException("В папке zapret не найдено ни одной стратегии (*.bat).");
        }

        var installed = await zapret.GetInstalledStrategyAsync(cancellationToken).ConfigureAwait(false);
        foreach (var candidate in new[] { preferred, installed ?? string.Empty })
        {
            var match = names.FirstOrDefault(name =>
                name.Equals(candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return names.FirstOrDefault(name =>
                   name.StartsWith("general (games", StringComparison.OrdinalIgnoreCase))
               ?? names.FirstOrDefault(name => name.Equals("general", StringComparison.OrdinalIgnoreCase))
               ?? names[0];
    }

    private static async Task FlushDnsAsync(
        Action<string, string>? log,
        CancellationToken cancellationToken)
    {
        var result = await ProcessRunner
            .RunAsync("ipconfig", ["/flushdns"], 25, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            log?.Invoke("DNS-кэш Windows очищен.", "muted");
        }
        else
        {
            log?.Invoke("Не удалось очистить DNS-кэш Windows.", "warn");
        }
    }

    private static List<(string Endpoint, string Options)> BuildAttempts(IReadOnlyList<string> working)
    {
        var attempts = new List<(string Endpoint, string Options)>();
        void Add(string endpoint, string options)
        {
            if (!attempts.Any(item => item.Endpoint == endpoint && item.Options == options))
            {
                attempts.Add((endpoint, options));
            }
        }

        if (working.Count > 0)
        {
            Add($"{working[0]}:443", "h3-with-h2-fallback");
            Add($"{working[0]}:443", "h2-only");
        }

        foreach (var item in FallbackAttempts)
        {
            if (attempts.Count >= 3)
            {
                break;
            }

            Add(item.Endpoint, item.Options);
        }

        foreach (var ip in TcpCheckEndpoints)
        {
            if (attempts.Count >= 3)
            {
                break;
            }

            Add($"{ip}:443", "h2-only");
        }

        return attempts;
    }

    private static async Task<(string Host, string[] Addresses, string Error)> ResolveHostAsync(
        string host,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
            return (host, addresses
                .Select(item => item.ToString())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray(), string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (host, Array.Empty<string>(), "TimeoutError");
        }
        catch (Exception ex)
        {
            return (host, Array.Empty<string>(), ex.GetType().Name);
        }
    }

    private static async Task<(bool Ok, int Ms, string Error)> TcpProbeAsync(
        string ip,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket
                .ConnectAsync(new IPEndPoint(IPAddress.Parse(ip), 443), timeout.Token)
                .ConfigureAwait(false);
            return (true, Elapsed(stopwatch), string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, Elapsed(stopwatch), "TimeoutError");
        }
        catch (Exception ex)
        {
            return (false, Elapsed(stopwatch), ex.GetType().Name);
        }
    }

    private static async Task<(bool Ok, int Ms, string Error)> TlsProbeAsync(
        string ip,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = new TcpClient();

        try
        {
            await client
                .ConnectAsync(IPAddress.Parse(ip), 443, timeout.Token)
                .ConfigureAwait(false);
            using var ssl = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                (_, _, _, _) => true);

            var options = new SslClientAuthenticationOptions
            {
                TargetHost = MasqueServerName,
                ApplicationProtocols =
                [
                    SslApplicationProtocol.Http2,
                    SslApplicationProtocol.Http11,
                ],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };

            await ssl.AuthenticateAsClientAsync(options, timeout.Token).ConfigureAwait(false);
            return (true, Elapsed(stopwatch), string.Empty);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, Elapsed(stopwatch), "TimeoutError");
        }
        catch (Exception ex)
        {
            return (false, Elapsed(stopwatch), ex.GetType().Name);
        }
    }

    private static int Elapsed(Stopwatch stopwatch)
    {
        stopwatch.Stop();
        return (int)stopwatch.ElapsedMilliseconds;
    }

    private static async Task<(bool Online, string Message)> TraceStatusAsync(
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var response = await TraceClient
                .GetAsync("https://www.cloudflare.com/cdn-cgi/trace", timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            var warp = string.Empty;
            var ip = string.Empty;
            foreach (var line in text.Split('\n'))
            {
                if (line.StartsWith("warp=", StringComparison.Ordinal))
                {
                    warp = line[5..].Trim();
                }
                else if (line.StartsWith("ip=", StringComparison.Ordinal))
                {
                    ip = line[3..].Trim();
                }
            }

            return warp == "on"
                ? (true, $"WARP включён, внешний IP: {(ip.Length > 0 ? ip : "неизвестен")}")
                : (false, "WARP подключён, но трафик идёт мимо туннеля (warp=off)");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "проверка через Cloudflare не удалась: TimeoutError");
        }
        catch (Exception ex)
        {
            return (false, $"проверка через Cloudflare не удалась: {ex.GetType().Name}");
        }
    }

    private static string ReadText(string path) =>
        File.Exists(path) ? TextFile.ReadSmart(path) : string.Empty;

    private static HashSet<string> Normalise(IEnumerable<string> lines) =>
        lines.Select(line => line.Trim().ToLowerInvariant())
            .Where(line => line.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    private static void Backup(string path, string backupDir)
    {
        if (!File.Exists(path))
        {
            return;
        }

        Directory.CreateDirectory(backupDir);
        var target = Path.Combine(backupDir, Path.GetFileName(path));
        if (File.Exists(target))
        {
            return;
        }

        try
        {
            File.Copy(path, target);
        }
        catch (Exception)
        {
            // Резервная копия — вспомогательное действие.
        }
    }

    private static void Write(string path, string text, string backupDir)
    {
        Backup(path, backupDir);
        try
        {
            TextFile.WriteUtf8(path, text);
        }
        catch (Exception ex)
        {
            throw new ZapretException($"Не удалось записать {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static int AddEntries(string path, string[] entries, string header, string backupDir)
    {
        var current = Normalise(ReadText(path).Split('\n'));
        var missing = entries
            .Where(entry => !current.Contains(entry.ToLowerInvariant()))
            .ToList();
        if (missing.Count == 0)
        {
            return 0;
        }

        var text = ReadText(path);
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            text += "\n";
        }

        if (!text.Contains(header, StringComparison.OrdinalIgnoreCase))
        {
            text += header + "\n";
        }

        text += string.Join("\n", missing) + "\n";
        Write(path, text, backupDir);
        return missing.Count;
    }

    private static int RemoveEntries(string path, string[] entries, string backupDir)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        var text = ReadText(path);
        if (text.Length == 0)
        {
            return 0;
        }

        var targets = entries
            .Select(entry => entry.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var kept = new List<string>();
        var removed = 0;

        foreach (var line in text.Split('\n'))
        {
            var stripped = line.Trim();
            var lowered = stripped.ToLowerInvariant();
            if (targets.Contains(lowered) || lowered == ExcludeHeader.ToLowerInvariant())
            {
                removed++;
                continue;
            }

            kept.Add(line.TrimEnd('\r'));
        }

        if (removed == 0)
        {
            return 0;
        }

        var result = string.Join("\n", kept).Trim();
        Write(path, result.Length > 0 ? result + "\n" : string.Empty, backupDir);
        return removed;
    }

    private static HttpClient CreateTraceClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
