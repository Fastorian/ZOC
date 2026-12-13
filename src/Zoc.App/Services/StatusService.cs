using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

public sealed record StatusSnapshot(
    bool? Internet,
    string Dns,
    bool ZapretValid,
    bool ZapretRunning,
    string ZapretStrategy,
    bool WarpInstalled,
    bool WarpServiceRunning,
    bool? WarpConnected,
    string WarpState,
    string WarpError,
    bool TelegramServiceInstalled,
    bool TelegramServiceRunning);

/// <summary>Быстрая проверка состояния: интернет, zapret, WARP.</summary>
public sealed class StatusService
{
    private static readonly string[] WarpPaths =
    [
        @"C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe",
        @"C:\Program Files (x86)\Cloudflare\Cloudflare WARP\warp-cli.exe",
    ];

    private static readonly Regex StatusRegex = new(
        @"(?:status update|status)\s*:\s*(.+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _cacheGate = new();
    private Task<StatusSnapshot>? _inflight;
    private StatusSnapshot? _last;
    private string _lastKey = string.Empty;
    private DateTime _lastUtc = DateTime.MinValue;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(3);

    public Task<StatusSnapshot> GetAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        // С отменой не кэшируем и не объединяем вызовы.
        if (cancellationToken.CanBeCanceled)
        {
            return GetCoreAsync(settings, cancellationToken);
        }

        lock (_cacheGate)
        {
            var key = settings.ZapretDir ?? string.Empty;
            if (_last is not null
                && string.Equals(_lastKey, key, StringComparison.OrdinalIgnoreCase)
                && DateTime.UtcNow - _lastUtc < CacheTtl)
            {
                return Task.FromResult(_last);
            }

            // Старт приложения и трей часто запрашивают статус одновременно.
            if (_inflight is not null)
            {
                return _inflight;
            }

            _inflight = GetCoreAsync(settings, CancellationToken.None);
            return CompleteInflightAsync(_inflight, key);
        }
    }

    private async Task<StatusSnapshot> CompleteInflightAsync(Task<StatusSnapshot> task, string key)
    {
        try
        {
            var snapshot = await task.ConfigureAwait(false);
            lock (_cacheGate)
            {
                _last = snapshot;
                _lastUtc = DateTime.UtcNow;
                _lastKey = key;
                _inflight = null;
            }

            return snapshot;
        }
        catch
        {
            lock (_cacheGate)
            {
                _inflight = null;
            }

            throw;
        }
    }

    private async Task<StatusSnapshot> GetCoreAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var internetTask = CheckInternetAsync();
        var warpTask = CheckWarpAsync(cancellationToken);
        var warpServiceTask = WinService.QueryAsync(WarpService.DaemonServiceName, cancellationToken);
        var telegramServiceTask = WinService.QueryAsync(TelegramService.ServiceName, cancellationToken);
        var dnsTask = ReadDnsAsync(cancellationToken);
        var strategyTask = WinService.RegistryValueAsync("zapret", "zapret-discord-youtube", cancellationToken);

        // Перебор процессов и проверка каталога не должны исполняться на UI-потоке.
        var zapretStateTask = Task.Run(() => (
            Valid: AppPaths.IsZapretDir(settings.ZapretDir),
            Running: ProcessRunner.IsProcessRunning("winws")
                     || ProcessRunner.IsProcessRunning("winws2")));

        var internet = await internetTask.ConfigureAwait(false);
        var warp = await warpTask.ConfigureAwait(false);
        var warpService = await warpServiceTask.ConfigureAwait(false);
        var telegramService = await telegramServiceTask.ConfigureAwait(false);
        var dns = await dnsTask.ConfigureAwait(false);
        var strategy = await strategyTask.ConfigureAwait(false);
        var zapretState = await zapretStateTask.ConfigureAwait(false);

        return new StatusSnapshot(
            internet,
            dns,
            zapretState.Valid,
            zapretState.Running,
            strategy ?? string.Empty,
            warp.Installed,
            warpService.Installed && warpService.Running,
            warp.Connected,
            warp.State,
            warp.Error,
            telegramService.Installed,
            telegramService.Running);
    }

    private static async Task<string> ReadDnsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await DnsService.CurrentAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return "не прочитан";
            }

            var row = rows[0];
            var preset = DnsService.FindByAddress(row.Servers[0]);
            return preset is not null
                ? $"{preset.Name}: {string.Join(", ", row.Servers)}"
                : string.Join(", ", row.Servers);
        }
        catch (Exception)
        {
            return "не прочитан";
        }
    }

    private static async Task<bool> CheckInternetAsync()
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync("1.1.1.1", 2000).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
            {
                return true;
            }
        }
        catch (Exception)
        {
            // Пинг может быть запрещён политикой — пробуем DNS.
        }

        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync("example.com").ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string? FindWarpCli()
    {
        var env = Environment.GetEnvironmentVariable("WARP_CLI");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        foreach (var path in WarpPaths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        // warp-cli мог быть добавлен в PATH.
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "warp-cli.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (Exception)
            {
                // Некорректная запись в PATH.
            }
        }

        return null;
    }

    private static async Task<(bool Installed, bool? Connected, string State, string Error)> CheckWarpAsync(
        CancellationToken cancellationToken)
    {
        var cli = FindWarpCli();
        if (cli is null)
        {
            return (false, null, "Не установлен", string.Empty);
        }

        var service = await WinService
            .QueryAsync(WarpService.DaemonServiceName, cancellationToken)
            .ConfigureAwait(false);
        if (service.Installed && !service.Running)
        {
            return (true, false, "Служба остановлена", string.Empty);
        }

        var result = await ProcessRunner
            .RunAsync(
                cli,
                ["--accept-tos", "status"],
                15,
                cancellationToken: cancellationToken,
                encoding: Encoding.UTF8)
            .ConfigureAwait(false);

        var text = result.Output.Trim();
        if (result.ExitCode != 0 && text.Length == 0)
        {
            return (true, false, "Ошибка", "warp-cli не ответил");
        }

        var match = StatusRegex.Match(text);
        var state = match.Success
            ? match.Groups[1].Value.Trim().Split('\n')[0].Trim()
            : text.Split('\n').LastOrDefault()?.Trim() ?? "Неизвестно";

        var lowered = state.ToLowerInvariant();
        var connected = lowered is "connected" or "connect";
        if (lowered.Contains("connecting") || lowered.Contains("reconnecting"))
        {
            connected = false;
        }

        var ru = lowered switch
        {
            _ when lowered.StartsWith("disconnect") => "Отключён",
            _ when lowered.Contains("missing") || lowered.Contains("registration") => "Нет регистрации",
            "connected" or "connect" => "Подключён",
            _ => state,
        };

        return (true, connected, ru, string.Empty);
    }
}
