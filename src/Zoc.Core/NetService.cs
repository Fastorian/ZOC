using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed record NetCommand(string Title, IReadOnlyList<string> Args, int TimeoutSeconds = 60);

/// <summary>Сброс сети и сетевых служб Windows.</summary>
public static class NetService
{
    public static readonly IReadOnlyList<NetCommand> FullReset =
    [
        new("Освобождение DHCP-адреса", ["ipconfig", "/release"], 60),
        new("Очистка кэша DNS", ["ipconfig", "/flushdns"], 30),
        new("Сброс Winsock", ["netsh", "winsock", "reset"], 60),
        new("Сброс стека TCP/IP", ["netsh", "int", "ip", "reset"], 90),
        new("Сброс IPv4", ["netsh", "int", "ipv4", "reset"], 90),
        new("Сброс IPv6", ["netsh", "int", "ipv6", "reset"], 90),
        new("Регистрация DNS", ["ipconfig", "/registerdns"], 60),
    ];

    public static readonly IReadOnlyList<NetCommand> PartialReset =
    [
        new("Освобождение DHCP-адреса", ["ipconfig", "/release"], 60),
        new("Обновление DHCP-адреса", ["ipconfig", "/renew"], 90),
        new("Очистка кэша DNS", ["ipconfig", "/flushdns"], 30),
        new("Регистрация DNS", ["ipconfig", "/registerdns"], 60),
        new("Очистка ARP-кэша", ["netsh", "interface", "ip", "delete", "arpcache"], 30),
        new("Очистка кэша NetBIOS", ["nbtstat", "-R"], 30),
    ];

    public static readonly IReadOnlyList<NetCommand> DnsReset =
    [
        new("Очистка кэша DNS", ["ipconfig", "/flushdns"], 30),
        new("Регистрация DNS", ["ipconfig", "/registerdns"], 60),
        new("Очистка кэша NetBIOS", ["nbtstat", "-R"], 30),
    ];

    public static async Task<IReadOnlyList<string>> RunAsync(
        IReadOnlyList<NetCommand> commands,
        Action<string, string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();

        foreach (var command in commands)
        {
            log?.Invoke("> " + string.Join(" ", command.Args), "info");

            var result = await ProcessRunner
                .RunAsync(command.Args[0], command.Args.Skip(1).ToList(), command.TimeoutSeconds,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var output = result.Output;
            if (output.Length > 0)
            {
                foreach (var line in output.Split('\n'))
                {
                    if (line.Trim().Length > 0)
                    {
                        log?.Invoke(line.TrimEnd(), "muted");
                    }
                }
            }

            if (result.ExitCode != 0)
            {
                var warning = $"{command.Title}: завершилось с кодом {result.ExitCode}";
                warnings.Add(warning);
                log?.Invoke(warning, "warn");
            }
            else
            {
                log?.Invoke($"{command.Title}: успешно", "ok");
            }
        }

        return warnings;
    }

    public static async Task<string> BackupAsync(CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(AppPaths.DataDir, "network-backups");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, $"network-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var result = await ProcessRunner
            .RunAsync("netsh", ["-c", "interface", "dump"], 60, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 || result.StdOut.Trim().Length == 0)
        {
            throw new IOException(result.Output.Length > 0
                ? result.Output
                : "netsh не смог сохранить конфигурацию сети");
        }

        File.WriteAllText(target, result.StdOut, new UTF8Encoding(false));
        return target;
    }

    public static async Task<IReadOnlyList<string>> RestoreAsync(
        string path,
        Action<string, string>? log = null,
        CancellationToken cancellationToken = default)
    {
        log?.Invoke("> netsh -f " + path, "info");
        var result = await ProcessRunner
            .RunAsync("netsh", ["-f", path], 180, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var output = result.Output;
        if (output.Length > 0)
        {
            foreach (var line in output.Split('\n'))
            {
                if (line.Trim().Length > 0)
                {
                    log?.Invoke(line.TrimEnd(), "muted");
                }
            }
        }

        if (result.ExitCode != 0)
        {
            var warning = $"Восстановление сети завершилось с кодом {result.ExitCode}";
            log?.Invoke(warning, "warn");
            return [warning];
        }

        log?.Invoke("Конфигурация сети восстановлена.", "ok");
        return Array.Empty<string>();
    }

    public static async Task<string> ActiveAdapterAsync(CancellationToken cancellationToken = default)
    {
        var result = await PsAsync(
            "Get-NetAdapter -Physical -ErrorAction SilentlyContinue | "
            + "Where-Object Status -eq 'Up' | Select-Object -First 1 -ExpandProperty Name",
            20,
            cancellationToken).ConfigureAwait(false);

        var lines = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Length > 0 ? lines[^1].Trim() : string.Empty;
    }

    public static async Task<bool> Ipv6EnabledAsync(
        string adapter,
        CancellationToken cancellationToken = default)
    {
        var safe = adapter.Replace("'", "''");
        var result = await PsAsync(
            $"$b = Get-NetAdapterBinding -Name '{safe}' -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue; "
            + "if ($b) { $b.Enabled } else { 'False' }",
            25,
            cancellationToken).ConfigureAwait(false);

        return result.StdOut.Trim().ToLowerInvariant().StartsWith("true");
    }

    public static async Task<string> SetIpv6Async(
        string adapter,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var safe = adapter.Replace("'", "''");
        var verb = enabled ? "Enable" : "Disable";
        var result = await PsAsync(
            $"{verb}-NetAdapterBinding -Name '{safe}' -ComponentID ms_tcpip6 -Confirm:$false",
            40,
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new IOException(result.Output.Length > 0
                ? result.Output
                : "Не удалось изменить привязку IPv6");
        }

        return $"IPv6 {(enabled ? "включён" : "отключён")} на адаптере «{adapter}»";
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
