using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Дополнительная диагностика для автопроверки: DNS, TCP/TLS по IP с нужным SNI,
/// IPv4/IPv6 по отдельности, MTU и возможные блокировки winws файрволом/антивирусом.
/// </summary>
public sealed record AutoFixDiagnostics(
    string Host,
    bool SystemDnsOk,
    IReadOnlyList<string> Ipv4,
    IReadOnlyList<string> Ipv6,
    bool? Ipv4TlsOk,
    bool? Ipv6TlsOk,
    int? MtuPayload,
    IReadOnlyList<string> Warnings)
{
    public bool Ipv6OnlyProblem =>
        Ipv4TlsOk == true && Ipv6TlsOk == false;

    public bool TlsBlocked =>
        Ipv4TlsOk == false && Ipv6TlsOk != true;

    public IReadOnlyList<string> BuildSummary()
    {
        var list = new List<string>
        {
            SystemDnsOk
                ? $"DNS: системный резолвер отвечает для {Host}."
                : $"DNS: системный резолвер не отвечает для {Host}.",
        };

        list.Add(Ipv4.Count > 0
            ? "IPv4: " + (Ipv4TlsOk == true
                ? "TLS-соединение по IP проходит."
                : "TLS-соединение по IP не проходит.")
            : "IPv4: адреса не найдены.");

        list.Add(Ipv6.Count > 0
            ? "IPv6: " + (Ipv6TlsOk == true
                ? "TLS-соединение по IP проходит."
                : "TLS-соединение по IP не проходит.")
            : "IPv6: адреса не найдены.");

        list.Add(MtuPayload is int payload
            ? $"MTU: проходит пакет {payload + 28} байт."
            : "MTU: проверить не удалось (ICMP или фрагментация закрыты).");

        list.AddRange(Warnings);
        return list;
    }
}

public static class AutoFixDiagnosticsService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    public static async Task<AutoFixDiagnostics> AnalyzeAsync(
        string siteUrl,
        string zapretRoot,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return new AutoFixDiagnostics(
                string.Empty, false, Array.Empty<string>(), Array.Empty<string>(),
                null, null, null, Array.Empty<string>());
        }

        var host = uri.Host;
        var dnsTask = SystemDnsAsync(host, cancellationToken);
        var ipv4Task = ResolveAsync(host, "A", cancellationToken);
        var ipv6Task = ResolveAsync(host, "AAAA", cancellationToken);
        var mtuTask = MtuPayloadAsync(host, cancellationToken);
        var protectionTask = ProtectionWarningsAsync(zapretRoot, cancellationToken);

        await Task.WhenAll(dnsTask, ipv4Task, ipv6Task, mtuTask, protectionTask)
            .ConfigureAwait(false);

        var ipv4 = ipv4Task.Result;
        var ipv6 = ipv6Task.Result;
        var ipv4Tls = ipv4.Count > 0
            ? await AnyTlsAsync(host, ipv4, cancellationToken).ConfigureAwait(false)
            : (bool?)null;
        var ipv6Tls = ipv6.Count > 0
            ? await AnyTlsAsync(host, ipv6, cancellationToken).ConfigureAwait(false)
            : (bool?)null;

        return new AutoFixDiagnostics(
            host,
            dnsTask.Result,
            ipv4,
            ipv6,
            ipv4Tls,
            ipv6Tls,
            mtuTask.Result,
            protectionTask.Result);
    }

    private static async Task<bool> SystemDnsAsync(
        string host,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var addresses = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<IReadOnlyList<string>> ResolveAsync(
        string host,
        string type,
        CancellationToken cancellationToken)
    {
        var http = Http;
        foreach (var url in new[]
                 {
                     $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(host)}&type={type}",
                     $"https://dns.google/resolve?name={Uri.EscapeDataString(host)}&type={type}",
                 })
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("accept", "application/dns-json");
                using var response = await http.SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false));
                if (!document.RootElement.TryGetProperty("Answer", out var answers)
                    || answers.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var expected = type == "A" ? 1 : 28;
                var list = answers.EnumerateArray()
                    .Where(answer =>
                        answer.TryGetProperty("type", out var recordType)
                        && recordType.GetInt32() == expected
                        && answer.TryGetProperty("data", out var data)
                        && data.ValueKind == JsonValueKind.String)
                    .Select(answer => answer.GetProperty("data").GetString() ?? string.Empty)
                    .Where(value => value.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (list.Count > 0)
                {
                    return list;
                }
            }
            catch (Exception)
            {
                // Пробуем следующий DoH.
            }
        }

        return Array.Empty<string>();
    }

    private static async Task<bool> AnyTlsAsync(
        string host,
        IReadOnlyList<string> addresses,
        CancellationToken cancellationToken)
    {
        foreach (var address in addresses.Take(3))
        {
            if (await TlsAsync(host, address, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> TlsAsync(
        string host,
        string ip,
        CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(ip, out var address))
        {
            return false;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var tcp = new TcpClient(address.AddressFamily);
            await tcp.ConnectAsync(address, 443, cts.Token).ConfigureAwait(false);
            using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = host,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    },
                    cts.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<int?> MtuPayloadAsync(
        string host,
        CancellationToken cancellationToken)
    {
        foreach (var size in new[] { 1472, 1464, 1400, 1300, 1200, 1100, 1000 })
        {
            try
            {
                var result = await ProcessRunner.RunAsync(
                        "ping.exe",
                        [
                            "-n", "1", "-f", "-l",
                            size.ToString(CultureInfo.InvariantCulture),
                            "-w", "1200", host,
                        ],
                        5,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (result.ExitCode == 0)
                {
                    return size;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> ProtectionWarningsAsync(
        string zapretRoot,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();

        try
        {
            var firewall = await ProcessRunner.RunAsync(
                    "powershell",
                    [
                        "-NoProfile", "-Command",
                        "Get-NetFirewallRule -Enabled True -Action Block -ErrorAction SilentlyContinue "
                        + "| Get-NetFirewallApplicationFilter "
                        + "| Where-Object { $_.Program -like '*winws*' -or $_.Program -like '*zapret*' } "
                        + "| Select-Object -ExpandProperty Program",
                    ],
                    12,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (firewall.StdOut.Contains("winws", StringComparison.OrdinalIgnoreCase)
                || firewall.StdOut.Contains("zapret", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("Файрвол: найдено блокирующее правило для winws/zapret.");
            }
        }
        catch (Exception)
        {
            // Проверка вспомогательная.
        }

        try
        {
            var defender = await ProcessRunner.RunAsync(
                    "powershell",
                    [
                        "-NoProfile", "-Command",
                        "$rt=(Get-MpComputerStatus -ErrorAction SilentlyContinue).RealTimeProtectionEnabled; "
                        + "$ex=((Get-MpPreference -ErrorAction SilentlyContinue).ExclusionPath -join ';'); "
                        + "Write-Output ('RT=' + $rt); Write-Output ('EX=' + $ex)",
                    ],
                    12,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var realtime = defender.StdOut.Contains(
                "RT=True",
                StringComparison.OrdinalIgnoreCase);
            var excluded = zapretRoot.Length > 0
                           && defender.StdOut.Contains(
                               zapretRoot,
                               StringComparison.OrdinalIgnoreCase);
            if (realtime && !excluded)
            {
                warnings.Add(
                    "Антивирус: Defender включён, папка zapret не в исключениях — возможна блокировка winws.");
            }
        }
        catch (Exception)
        {
            // Проверка вспомогательная.
        }

        return warnings;
    }
}
