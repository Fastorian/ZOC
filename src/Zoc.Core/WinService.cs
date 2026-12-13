using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed class ZapretException : Exception
{
    public ZapretException(string message) : base(message)
    {
    }
}

public sealed record ServiceInfo(string Name, bool Installed, string State, string Raw)
{
    public bool Running => State == "RUNNING";
    public bool Stopped => State == "STOPPED";

    public string StateRu => State switch
    {
        "RUNNING" => "Работает",
        "STOPPED" => "Остановлена",
        "START_PENDING" => "Запускается",
        "STOP_PENDING" => "Останавливается",
        "PAUSED" => "Пауза",
        "PAUSE_PENDING" => "Пауза…",
        "CONTINUE_PENDING" => "Продолжение…",
        _ => "Неизвестно",
    };
}

/// <summary>Службы Windows, процессы и типы запуска (аналог winutil.py).</summary>
public static class WinService
{
    private static readonly HashSet<string> States =
    [
        "RUNNING", "STOPPED", "START_PENDING", "STOP_PENDING",
        "PAUSED", "PAUSE_PENDING", "CONTINUE_PENDING",
    ];

    public static async Task<ServiceInfo> QueryAsync(string name, CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync("sc.exe", ["query", name], 8, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new ServiceInfo(name, false, "UNKNOWN", result.Output);
        }

        var state = "UNKNOWN";
        foreach (var token in result.StdOut.Replace(':', ' ').Split(
                     [' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (States.Contains(token))
            {
                state = token;
                break;
            }
        }

        return new ServiceInfo(name, true, state, result.Output);
    }

    public static async Task<ServiceInfo> WaitStateAsync(
        string name,
        IReadOnlyCollection<string> wanted,
        int timeoutSeconds = 15,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var info = await QueryAsync(name, cancellationToken).ConfigureAwait(false);

        while (DateTime.UtcNow < deadline)
        {
            if (wanted.Contains(info.State) || !info.Installed)
            {
                return info;
            }

            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            info = await QueryAsync(name, cancellationToken).ConfigureAwait(false);
        }

        return info;
    }

    public static IReadOnlyList<int> ProcessPids(string imageName)
    {
        try
        {
            return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(imageName))
                .Select(process =>
                {
                    var id = process.Id;
                    process.Dispose();
                    return id;
                })
                .ToList();
        }
        catch (Exception)
        {
            return Array.Empty<int>();
        }
    }

    public static bool ProcessRunning(string imageName) => ProcessPids(imageName).Count > 0;

    public static async Task<bool> KillProcessAsync(string imageName, CancellationToken cancellationToken = default)
    {
        if (!ProcessRunning(imageName))
        {
            return true;
        }

        var result = await ProcessRunner
            .RunAsync("taskkill", ["/F", "/T", "/IM", imageName], 20, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return result.ExitCode == 0;
    }

    public static async Task<string> StartTypeAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync(
                "reg",
                ["query", $@"HKLM\System\CurrentControlSet\Services\{serviceName}", "/v", "Start"],
                10,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return string.Empty;
        }

        var match = Regex.Match(result.StdOut, @"Start\s+REG_DWORD\s+0x([0-9a-fA-F]+)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var value))
        {
            return string.Empty;
        }

        return value switch
        {
            0 => "BOOT_START",
            1 => "SYSTEM_START",
            2 => "AUTO_START",
            3 => "DEMAND_START",
            4 => "DISABLED",
            _ => string.Empty,
        };
    }

    public static async Task<string?> RegistryValueAsync(
        string serviceName,
        string valueName,
        CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync(
                "reg",
                ["query", $@"HKLM\System\CurrentControlSet\Services\{serviceName}", "/v", valueName],
                15,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return null;
        }

        var match = Regex.Match(
            result.StdOut,
            $@"{Regex.Escape(valueName)}\s+REG_(?:EXPAND_)?SZ\s+(.+)");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}
