using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed class DnsException : Exception
{
    public DnsException(string message) : base(message)
    {
    }
}

public sealed record DnsPreset(
    string Key,
    string Name,
    string Primary,
    string Secondary,
    string Description,
    string? DohTemplate = null)
{
    public IReadOnlyList<string> Servers => string.IsNullOrWhiteSpace(Secondary)
        ? [Primary]
        : [Primary, Secondary];
    public string Addresses => string.Join(" / ", Servers);
    public bool IsEncrypted => !string.IsNullOrWhiteSpace(DohTemplate);
}

public sealed record DnsMeasurement(
    DnsPreset Preset,
    bool Ok,
    string Server,
    double AvgMs,
    double MinMs,
    int Lost,
    string Error)
{
    public string Status => !Ok
        ? (Error.Length > 0 ? Error : "нет ответа")
        : Lost > 0 ? $"работает, потерь {Lost}" : "работает";

    public string Latency => Ok ? $"{AvgMs:F0} мс" : "—";
}

public static class DnsService
{
    public static readonly IReadOnlyList<DnsPreset> Presets =
    [
        new("dns-ai", "DNS-AI", "45.15.184.29", "46.29.165.153",
            "Шифрованный DNS для Gemini, ChatGPT, Claude и других ИИ. Работает только через DoH.",
            "https://dns.dns-ai.ru/dns-query"),
        new("magicdns", "MagicDNS", "217.144.190.216", "109.120.187.249",
            "Smart DNS для Gemini, ChatGPT, Claude, Perplexity и других ИИ. Работает через DoH.",
            "https://dns.magicdns.ru/dns-query"),
        new("comss", "Comss.one DNS", "83.220.169.155", "212.109.195.93",
            "Smart DNS для ИИ и зарубежных сервисов. DoH, без обычного DNS.",
            "https://dns.comss.one/dns-query"),
        new("xboxdns", "Xbox DNS", "111.88.96.50", "111.88.96.51",
            "Smart DNS для ИИ, Xbox и зарубежных сервисов. Работает через DoH.",
            "https://xbox-dns.ru/dns-query"),
        new("geohide", "GeoHide (RU)", "159.194.200.33", "193.233.112.67",
            "Российский Smart DNS для ИИ. Настройка через DoH.",
            "https://geohide.ru/dns-query"),
        new("yandex", "Яндекс DNS", "77.88.8.8", "77.88.8.1", "Быстрый российский DNS без фильтрации."),
        new("adguard", "AdGuard DNS", "94.140.14.14", "94.140.15.15", "Блокирует рекламу и трекеры на уровне DNS."),
        new("cloudflare", "Cloudflare DNS", "1.1.1.1", "1.0.0.1", "Один из самых быстрых публичных DNS, без цензуры."),
        new("google", "Google DNS", "8.8.8.8", "8.8.4.4", "Стабильный публичный DNS от Google."),
        new("opendns", "OpenDNS", "208.67.222.222", "208.67.220.220", "Публичный DNS Cisco OpenDNS с защитой от фишинга."),
    ];

    private static readonly string[] CheckDomains = ["example.com", "google.com", "cloudflare.com"];

    public static DnsPreset? FindByKey(string key) =>
        Presets.FirstOrDefault(preset => preset.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public static DnsPreset? FindByAddress(string address) =>
        Presets.FirstOrDefault(preset => preset.Servers.Any(server => server == address));

    public static async Task<IReadOnlyList<string>> ActiveAdaptersAsync(CancellationToken cancellationToken = default)
    {
        var result = await PsAsync(
            "Get-NetAdapter -Physical | Where-Object { $_.Status -eq 'Up' } | Select-Object -ExpandProperty Name",
            25,
            cancellationToken).ConfigureAwait(false);

        var names = new List<string>();
        if (result.ExitCode == 0)
        {
            names.AddRange(result.StdOut
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0));
        }

        if (names.Count == 0)
        {
            var netsh = await ProcessRunner
                .RunAsync("netsh", ["interface", "ipv4", "show", "interfaces"], 20, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            foreach (var line in netsh.StdOut.Split('\n'))
            {
                var lower = line.ToLowerInvariant();
                if (!lower.Contains("connected") && !lower.Contains("подключ"))
                {
                    continue;
                }

                var parts = line.Split([' ', '\t'], 5, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 5)
                {
                    names.Add(parts[4].Trim());
                }
            }
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static async Task<IReadOnlyList<(string Alias, IReadOnlyList<string> Servers)>> CurrentAsync(
        CancellationToken cancellationToken = default)
    {
        var result = await PsAsync(
            "Get-DnsClientServerAddress -AddressFamily IPv4 | ForEach-Object { "
            + "if ($_.ServerAddresses.Count -gt 0) { "
            + "\"$($_.InterfaceAlias)|$($_.ServerAddresses -join ',')\" } }",
            25,
            cancellationToken).ConfigureAwait(false);

        var rows = new List<(string, IReadOnlyList<string>)>();
        if (result.ExitCode == 0)
        {
            foreach (var raw in result.StdOut.Split('\n'))
            {
                var line = raw.Trim();
                var separator = line.IndexOf('|');
                if (separator <= 0)
                {
                    continue;
                }

                var rowAlias = line[..separator].Trim();
                var rowServers = line[(separator + 1)..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(item => item.Trim())
                    .Where(item => item.Length > 0)
                    .ToList();

                if (rowAlias.Length > 0 && rowServers.Count > 0)
                {
                    rows.Add((rowAlias, rowServers));
                }
            }
        }

        if (rows.Count > 0)
        {
            return rows;
        }

        // Резервный разбор netsh.
        var netsh = await ProcessRunner
            .RunAsync("netsh", ["interface", "ipv4", "show", "dnsservers"], 20, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var alias = string.Empty;
        var servers = new List<string>();
        foreach (var raw in netsh.StdOut.Split('\n'))
        {
            var line = raw.Trim();
            var lower = line.ToLowerInvariant();
            if (line.Length == 0 || lower.StartsWith("настройка") || lower.StartsWith("configuration"))
            {
                continue;
            }

            if (line.Contains(':') && !LooksLikeIp(line))
            {
                if (alias.Length > 0 && servers.Count > 0)
                {
                    rows.Add((alias, servers.ToList()));
                }

                alias = line.Split(':', 2)[0].Trim();
                servers.Clear();
            }
            else if (LooksLikeIp(line))
            {
                if (lower.Contains("dhcp") || lower.Contains("автомат"))
                {
                    continue;
                }

                servers.Add(line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last());
            }
        }

        if (alias.Length > 0 && servers.Count > 0)
        {
            rows.Add((alias, servers.ToList()));
        }

        return rows;
    }

    private static bool LooksLikeIp(string value)
    {
        foreach (var part in value.Replace(",", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('.');
            if (pieces.Length == 4 && pieces.All(piece => piece.Length > 0 && piece.All(char.IsDigit)))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<string> SetServersAsync(
        IReadOnlyList<string> servers,
        IReadOnlyList<string>? adapters = null,
        string? dohTemplate = null,
        CancellationToken cancellationToken = default)
    {
        var clean = servers.Where(server => !string.IsNullOrWhiteSpace(server))
            .Select(server => server.Trim())
            .ToList();
        if (clean.Count == 0)
        {
            throw new DnsException("Не указаны DNS-серверы");
        }

        if (!string.IsNullOrWhiteSpace(dohTemplate))
        {
            await ConfigureDohAsync(clean, dohTemplate, cancellationToken).ConfigureAwait(false);
        }

        var targets = adapters ?? await ActiveAdaptersAsync(cancellationToken).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            throw new DnsException("Не найдены активные сетевые адаптеры");
        }

        var previousRows = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        var previous = previousRows
            .GroupBy(row => row.Alias, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.First().Servers.ToList(),
                StringComparer.OrdinalIgnoreCase);

        var addresses = string.Join(",", clean.Select(server => $"'{server}'"));
        var errors = new List<string>();

        foreach (var alias in targets)
        {
            var safeAlias = alias.Replace("'", "''");
            var script =
                $"Set-DnsClientServerAddress -InterfaceAlias '{safeAlias}' -ServerAddresses @({addresses})";
            var result = await PsAsync(script, 25, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                errors.Add($"{alias}: " + (result.Output.Length > 0 ? result.Output : "ошибка PowerShell"));
            }
        }

        await ProcessRunner.RunAsync("ipconfig", ["/flushdns"], 20, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (errors.Count > 0)
        {
            // Пытаемся вернуть прежние DNS-серверы, чтобы не оставить половину адаптеров изменёнными.
            var rollbackErrors = new List<string>();
            foreach (var alias in targets)
            {
                var safeAlias = alias.Replace("'", "''");
                var script = previous.TryGetValue(alias, out var oldServers) && oldServers.Count > 0
                    ? $"Set-DnsClientServerAddress -InterfaceAlias '{safeAlias}' -ServerAddresses @({string.Join(",", oldServers.Select(server => $"'{server}'"))})"
                    : $"Set-DnsClientServerAddress -InterfaceAlias '{safeAlias}' -ResetServerAddresses";
                var rollback = await PsAsync(script, 25, cancellationToken).ConfigureAwait(false);
                if (rollback.ExitCode != 0)
                {
                    rollbackErrors.Add(alias);
                }
            }

            throw new DnsException(
                "Не удалось изменить DNS: " + string.Join("; ", errors)
                + (rollbackErrors.Count == 0
                    ? ". Прежние настройки восстановлены."
                    : ". Не удалось восстановить: " + string.Join(", ", rollbackErrors)));
        }

        var suffix = string.IsNullOrWhiteSpace(dohTemplate) ? string.Empty : " (DNS через HTTPS)";
        return $"DNS изменён на {string.Join(", ", clean)}{suffix} для адаптеров: {string.Join(", ", targets)}";
    }

    private static async Task ConfigureDohAsync(
        IReadOnlyList<string> servers,
        string template,
        CancellationToken cancellationToken)
    {
        var commands = servers.Select(ip =>
            "try { Add-DnsClientDohServerAddress -ServerAddress '" + ip
            + "' -DohTemplate '" + template
            + "' -AllowFallbackToUdp $false -AutoUpgrade $true -ErrorAction Stop | Out-Null } "
            + "catch { Set-DnsClientDohServerAddress -ServerAddress '" + ip
            + "' -DohTemplate '" + template
            + "' -AllowFallbackToUdp $false -AutoUpgrade $true -ErrorAction Stop | Out-Null }");

        var script = string.Join("; ", commands);
        var result = await PsAsync(script, 40, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new DnsException(
                "Не удалось включить DNS через HTTPS. Нужна Windows 11 с поддержкой DoH.\n"
                + (result.Output.Length > 0 ? result.Output.Trim() : "PowerShell завершился с ошибкой"));
        }
    }

    public static async Task<string> ApplyPresetAsync(string key, CancellationToken cancellationToken = default)
    {
        var preset = FindByKey(key) ?? throw new DnsException($"Неизвестный DNS: {key}");
        return await SetServersAsync(
                preset.Servers,
                dohTemplate: preset.DohTemplate,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task<string> ResetAsync(
        IReadOnlyList<string>? adapters = null,
        CancellationToken cancellationToken = default)
    {
        var targets = adapters ?? await ActiveAdaptersAsync(cancellationToken).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            throw new DnsException("Не найдены активные сетевые адаптеры");
        }

        var errors = new List<string>();
        foreach (var alias in targets)
        {
            var safeAlias = alias.Replace("'", "''");
            var result = await PsAsync(
                $"Set-DnsClientServerAddress -InterfaceAlias '{safeAlias}' -ResetServerAddresses",
                25,
                cancellationToken).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                errors.Add($"{alias}: " + (result.Output.Length > 0 ? result.Output : "ошибка PowerShell"));
            }
        }

        await ProcessRunner.RunAsync("ipconfig", ["/flushdns"], 20, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (errors.Count > 0)
        {
            throw new DnsException("Не удалось вернуть автоматический DNS: " + string.Join("; ", errors));
        }

        return "DNS снова получается автоматически (DHCP) для: " + string.Join(", ", targets);
    }

    public static async Task<IReadOnlyList<DnsMeasurement>> CheckAllAsync(
        double timeoutSeconds = 2.0,
        CancellationToken cancellationToken = default) =>
        await CheckAllAsync(Presets, timeoutSeconds, cancellationToken).ConfigureAwait(false);

    public static async Task<IReadOnlyList<DnsMeasurement>> CheckAllAsync(
        IEnumerable<DnsPreset> presets,
        double timeoutSeconds = 2.0,
        CancellationToken cancellationToken = default)
    {
        var tasks = presets.Select(preset => MeasureAsync(preset, timeoutSeconds, cancellationToken));
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static async Task<DnsMeasurement> MeasureAsync(
        DnsPreset preset,
        double timeoutSeconds = 2.0,
        CancellationToken cancellationToken = default)
    {
        if (preset.IsEncrypted)
        {
            return await MeasureDohAsync(preset, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        }

        var lastError = string.Empty;

        foreach (var server in preset.Servers)
        {
            var times = new List<double>();
            var lost = 0;

            foreach (var domain in CheckDomains)
            {
                var (elapsed, error) = await QueryAsync(server, domain, timeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);

                if (elapsed is null)
                {
                    lost++;
                    lastError = error;
                }
                else
                {
                    times.Add(elapsed.Value);
                }
            }

            if (times.Count > 0)
            {
                return new DnsMeasurement(
                    preset,
                    true,
                    server,
                    Math.Round(times.Average(), 1),
                    Math.Round(times.Min(), 1),
                    lost,
                    string.Empty);
            }
        }

        return new DnsMeasurement(
            preset,
            false,
            preset.Primary,
            0,
            0,
            0,
            lastError.Length > 0 ? lastError : "нет ответа");
    }

    private static async Task<DnsMeasurement> MeasureDohAsync(
        DnsPreset preset,
        double timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var query = BuildQuery("example.com", (ushort)Random.Shared.Next(0, 65536));
        var lastError = "нет ответа";
        var timeout = TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds * 2));

        foreach (var server in preset.Servers)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    UseProxy = false,
                    ConnectTimeout = TimeSpan.FromSeconds(6),
                    ConnectCallback = async (context, token) =>
                    {
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = true,
                        };
                        try
                        {
                            await socket
                                .ConnectAsync(
                                    new IPEndPoint(IPAddress.Parse(server), context.DnsEndPoint.Port),
                                    token)
                                .ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    },
                };

                using var client = new HttpClient(handler) { Timeout = timeout };
                using var content = new ByteArrayContent(query);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                using var request = new HttpRequestMessage(HttpMethod.Post, preset.DohTemplate)
                {
                    Content = content,
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };

                using var response = await client
                    .SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                stopwatch.Stop();

                if (!response.IsSuccessStatusCode)
                {
                    lastError = "HTTP " + (int)response.StatusCode;
                    continue;
                }

                var data = await response.Content
                    .ReadAsByteArrayAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (data.Length < 12 || (data[2] & 0x80) == 0)
                {
                    lastError = "некорректный ответ DoH";
                    continue;
                }

                var elapsed = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1);
                return new DnsMeasurement(
                    preset,
                    true,
                    server,
                    elapsed,
                    elapsed,
                    0,
                    string.Empty);
            }
            catch (OperationCanceledException)
            {
                lastError = "таймаут";
            }
            catch (Exception ex)
            {
                lastError = ex.Message.Length > 0 ? ex.Message : "сетевая ошибка";
            }
        }

        return new DnsMeasurement(
            preset,
            false,
            preset.Primary,
            0,
            0,
            0,
            lastError);
    }

    private static async Task<(double? Elapsed, string Error)> QueryAsync(
        string server,
        string domain,
        double timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var txid = (ushort)Random.Shared.Next(0, 65536);
        var packet = BuildQuery(domain, txid);

        try
        {
            using var udp = new UdpClient();
            var endpoint = new IPEndPoint(IPAddress.Parse(server), 53);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var stopwatch = Stopwatch.StartNew();
            await udp.SendAsync(packet, endpoint, timeout.Token).ConfigureAwait(false);
            var response = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            stopwatch.Stop();

            var data = response.Buffer;
            if (data.Length < 12)
            {
                return (null, "короткий ответ");
            }

            if (response.RemoteEndPoint.Address.ToString() != server)
            {
                return (null, "ответ пришёл с другого адреса");
            }

            if ((data[2] & 0x80) == 0)
            {
                return (null, "это не ответ DNS");
            }

            if (data[0] != packet[0] || data[1] != packet[1])
            {
                return (null, "ответ не совпал с запросом");
            }

            var questionCount = (data[4] << 8) | data[5];
            if (questionCount == 0)
            {
                return (null, "в ответе нет вопроса");
            }

            var rcode = data[3] & 0x0F;
            if (rcode is not (0 or 3))
            {
                return (null, $"код DNS {rcode}");
            }

            return (stopwatch.Elapsed.TotalMilliseconds, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return (null, "таймаут");
        }
        catch (Exception ex)
        {
            return (null, ex.Message.Length > 0 ? ex.Message : "сетевая ошибка");
        }
    }

    private static byte[] BuildQuery(string name, ushort txid)
    {
        var buffer = new List<byte>(64);
        AddU16(buffer, txid);
        AddU16(buffer, 0x0100);
        AddU16(buffer, 1);
        AddU16(buffer, 0);
        AddU16(buffer, 0);
        AddU16(buffer, 0);

        foreach (var part in name.TrimEnd('.').Split('.'))
        {
            var encoded = Encoding.ASCII.GetBytes(part);
            buffer.Add((byte)encoded.Length);
            buffer.AddRange(encoded);
        }

        buffer.Add(0);
        AddU16(buffer, 1);
        AddU16(buffer, 1);
        return buffer.ToArray();
    }

    private static void AddU16(List<byte> buffer, int value)
    {
        buffer.Add((byte)(value >> 8));
        buffer.Add((byte)(value & 0xFF));
    }

    private static Task<ProcessResult> PsAsync(
        string script,
        int timeoutSeconds,
        CancellationToken cancellationToken) =>
        ProcessRunner.RunAsync(
            "powershell.exe",
            [
                "-NoProfile", "-NonInteractive", "-Command",
                "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; " + script,
            ],
            timeoutSeconds,
            cancellationToken: cancellationToken,
            encoding: Encoding.UTF8);
}
