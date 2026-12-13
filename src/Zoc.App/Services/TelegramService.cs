using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

public sealed class TelegramException : Exception
{
    public TelegramException(string message) : base(message)
    {
    }
}

/// <summary>
/// Управление локальным MTProto-прокси tg-ws-proxy (https://github.com/Flowseal/tg-ws-proxy).
/// Консольный helper встроен в ZOC и запускается как дочерний процесс.
/// </summary>
public sealed class TelegramService : IDisposable
{
    public const string ServiceName = "ZocTelegramProxy";

    private static readonly Regex SecretRegex = new("^[0-9a-fA-F]{32}$", RegexOptions.Compiled);

    private readonly AppSettings _settings;
    private readonly object _gate = new();
    private readonly Queue<string> _tail = new();
    private TaskCompletionSource<bool> _listening = NewListeningSignal();
    private Process? _process;
    private DateTime _startedAt;
    private bool _stopping;
    private bool _serviceRunning;
    private DateTime _lastServiceCheckUtc = DateTime.MinValue;
    private ServiceInfo? _lastServiceInfo;

    private static string ServiceDirectory => Path.Combine(AppPaths.DataDir, "telegram");
    private static string ServiceConfigPath => Path.Combine(ServiceDirectory, "service.json");
    private static string ServiceHostPath => Path.Combine(AppPaths.DataDir, "tools", "ZocTgService.exe");

    public TelegramService(AppSettings settings)
    {
        _settings = settings;
    }

    public event Action<string, string>? Log;
    public event Action? StateChanged;

    public bool IsRunning
    {
        get
        {
            if (_settings.TelegramService)
            {
                lock (_gate)
                {
                    return _serviceRunning || IsPortListening(_settings.TelegramPort);
                }
            }

            lock (_gate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public bool ServiceMode => _settings.TelegramService;

    public int? ProcessId
    {
        get
        {
            if (_settings.TelegramService)
            {
                var pid = WinService.ProcessPids("TgWsProxyConsole").FirstOrDefault();
                return pid > 0 ? pid : null;
            }

            lock (_gate)
            {
                return _process is { HasExited: false } process ? process.Id : null;
            }
        }
    }

    public TimeSpan Uptime
    {
        get
        {
            if (_settings.TelegramService)
            {
                try
                {
                    using var process = Process.GetProcessesByName("TgWsProxyConsole").FirstOrDefault();
                    return process is null ? TimeSpan.Zero : DateTime.Now - process.StartTime;
                }
                catch (Exception)
                {
                    return TimeSpan.Zero;
                }
            }

            lock (_gate)
            {
                return _process is { HasExited: false } ? DateTime.Now - _startedAt : TimeSpan.Zero;
            }
        }
    }

    public string LogPath => Path.Combine(AppPaths.LogsDir, "tgwsproxy.log");

    public string LinkSecret => "dd" + NormalizeSecret(_settings.TelegramSecret);

    public string Link
    {
        get
        {
            var host = _settings.TelegramHost.Trim();
            if (host is "0.0.0.0" or "::" or "")
            {
                host = "127.0.0.1";
            }

            var port = Math.Clamp(_settings.TelegramPort, 1, 65535);
            return $"tg://proxy?server={Uri.EscapeDataString(host)}&port={port}&secret={Uri.EscapeDataString(LinkSecret)}";
        }
    }

    public string EnsureSecret()
    {
        var secret = NormalizeSecret(_settings.TelegramSecret);
        if (!SecretRegex.IsMatch(secret))
        {
            secret = Convert.ToHexString(
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
                .ToLowerInvariant();
        }

        _settings.TelegramSecret = secret;
        return secret;
    }

    public static string NormalizeSecret(string? value)
    {
        var secret = (value ?? string.Empty).Trim();
        if (secret.StartsWith("dd", StringComparison.OrdinalIgnoreCase) && secret.Length == 34)
        {
            secret = secret[2..];
        }

        return secret;
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        // Если служба уже установлена, всегда используем её. Иначе при
        // выключенном флаге «служба» рядом с работающей службой поднимался
        // второй TgWsProxyConsole — в диспетчере задач появлялись лишние
        // группы процессов.
        if (!_settings.TelegramService)
        {
            var installed = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
            if (installed.Installed)
            {
                _settings.TelegramService = true;
                SaveSettingsQuietly();
            }
        }

        if (_settings.TelegramService)
        {
            return await StartServiceModeAsync(cancellationToken).ConfigureAwait(false);
        }

        if (IsRunning)
        {
            return "Telegram-прокси уже запущен";
        }

        var port = Math.Clamp(_settings.TelegramPort, 1, 65535);
        _settings.TelegramPort = port;

        var host = (_settings.TelegramHost ?? string.Empty).Trim();
        if (host.Length == 0)
        {
            host = "127.0.0.1";
            _settings.TelegramHost = host;
        }

        EnsureSecret();
        var helper = EnsureHelper();
        KillHelperProcesses();

        if (IsPortListening(port))
        {
            var replacement = 0;
            var limit = Math.Min(65535, port + 20);
            for (var candidate = port + 1; candidate <= limit; candidate++)
            {
                if (!IsPortListening(candidate))
                {
                    replacement = candidate;
                    break;
                }
            }

            if (replacement == 0)
            {
                throw new TelegramException(
                    $"Порт {port} уже занят, и свободный порт рядом не найден. "
                    + "Закройте другой Telegram-прокси или укажите другой порт в настройках.");
            }

            Log?.Invoke(
                $"Порт {port} уже занят — использую свободный порт {replacement}.",
                "warn");
            port = replacement;
            _settings.TelegramPort = port;
            try
            {
                SettingsStore.Save(_settings);
            }
            catch (Exception)
            {
                // Порт сохранится при следующем изменении настроек.
            }
        }

        var arguments = BuildArguments(port, host);

        Directory.CreateDirectory(AppPaths.LogsDir);

        var psi = new ProcessStartInfo
        {
            FileName = helper,
            WorkingDirectory = Path.GetDirectoryName(helper) ?? AppPaths.DataDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        _listening = NewListeningSignal();
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => HandleLine(e.Data);
        process.ErrorDataReceived += (_, e) => HandleLine(e.Data);
        process.Exited += (_, _) =>
        {
            lock (_gate)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                }
            }

            if (!_stopping)
            {
                Log?.Invoke($"Telegram-прокси остановлен (код {SafeExitCode(process)}).", "warn");
            }

            StateChanged?.Invoke();
        };

        try
        {
            if (!process.Start())
            {
                throw new TelegramException("Не удалось запустить Telegram-прокси.");
            }
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw new TelegramException("Не удалось запустить Telegram-прокси: " + ex.Message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        lock (_gate)
        {
            _process = process;
            _startedAt = DateTime.Now;
            _tail.Clear();
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                var tail = TailText();
                process.Dispose();
                lock (_gate)
                {
                    _process = null;
                }

                throw new TelegramException(
                    "Telegram-прокси завершился при запуске."
                    + (tail.Length > 0 ? Environment.NewLine + tail : string.Empty));
            }

            // Helper сам пишет «Listening on host:port» — ждём именно эту строку,
            // чтобы не открывать лишнее TCP-соединение и не плодить bad handshake.
            if (_listening.Task.IsCompleted)
            {
                Log?.Invoke($"Telegram-прокси слушает {host}:{port}.", "ok");
                StateChanged?.Invoke();
                return $"Telegram-прокси запущен на {host}:{port}";
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        await StopAsync().ConfigureAwait(false);
        throw new TelegramException(
            $"Telegram-прокси не начал слушать порт {port} за 20 секунд. "
            + "Проверьте журнал и свободность порта.");
    }

    public async Task<ServiceInfo> RefreshServiceStateAsync(CancellationToken cancellationToken = default)
    {
        if (_lastServiceInfo is not null
            && DateTime.UtcNow - _lastServiceCheckUtc < TimeSpan.FromSeconds(3))
        {
            return _lastServiceInfo;
        }

        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        _lastServiceInfo = info;
        _lastServiceCheckUtc = DateTime.UtcNow;
        var wasRunning = _serviceRunning;
        _serviceRunning = info.Running;
        if (wasRunning != _serviceRunning)
        {
            StateChanged?.Invoke();
        }

        return info;
    }

    public async Task<string> InstallServiceAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin("установки службы");
        await StopManualAsync(cancellationToken).ConfigureAwait(false);
        await StopServiceCommandAsync(ignoreErrors: true, cancellationToken).ConfigureAwait(false);
        KillHelperProcesses();
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);

        var target = PrepareForService();
        var wrapper = EnsureServiceWrapper();
        var configPath = WriteServiceConfig(target);
        var binPath = QuoteArg(wrapper) + " --config " + QuoteArg(configPath);
        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);

        if (info.Installed)
        {
            var config = await RunScAsync("config", ServiceName, "binPath=", binPath, "start=", "auto")
                .ConfigureAwait(false);
            if (config.ExitCode != 0)
            {
                throw new TelegramException("sc config: " + config.Output);
            }
        }
        else
        {
            var create = await RunScAsync(
                    "create",
                    ServiceName,
                    "binPath=",
                    binPath,
                    "DisplayName=",
                    "ZOC Telegram Proxy",
                    "start=",
                    "auto")
                .ConfigureAwait(false);
            if (create.ExitCode != 0)
            {
                throw new TelegramException("sc create: " + create.Output);
            }

            await RunScAsync(
                    "description",
                    ServiceName,
                    "Локальный MTProto-прокси Telegram через WebSocket (ZOC)")
                .ConfigureAwait(false);
            await RunScAsync(
                    "failure",
                    ServiceName,
                    "reset=",
                    "86400",
                    "actions=",
                    "restart/5000/restart/10000/restart/30000")
                .ConfigureAwait(false);
        }

        _settings.TelegramService = true;
        SaveSettingsQuietly();
        _lastServiceCheckUtc = DateTime.MinValue;
        _lastServiceInfo = null;
        await StartServiceCommandAsync(cancellationToken).ConfigureAwait(false);
        _serviceRunning = true;
        Log?.Invoke("Служба Telegram-прокси установлена и запущена.", "ok");
        StateChanged?.Invoke();
        return "Служба ZOC Telegram Proxy установлена и запущена";
    }

    public async Task<string> RemoveServiceAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin("удаления службы");
        await StopServiceCommandAsync(ignoreErrors: true, cancellationToken).ConfigureAwait(false);

        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        if (info.Installed)
        {
            var delete = await RunScAsync("delete", ServiceName).ConfigureAwait(false);
            if (delete.ExitCode != 0)
            {
                throw new TelegramException("sc delete: " + delete.Output);
            }

            for (var i = 0; i < 25; i++)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
                if (!info.Installed)
                {
                    break;
                }
            }
        }

        _settings.TelegramService = false;
        SaveSettingsQuietly();
        _serviceRunning = false;
        _lastServiceCheckUtc = DateTime.MinValue;
        _lastServiceInfo = null;
        KillHelperProcesses();
        Log?.Invoke("Служба Telegram-прокси удалена.", "ok");
        StateChanged?.Invoke();
        return "Служба ZOC Telegram Proxy удалена";
    }

    public async Task<string> UpdateServiceConfigAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin("обновления настроек службы");
        await StopServiceCommandAsync(ignoreErrors: true, cancellationToken).ConfigureAwait(false);
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        var target = PrepareForService();
        var wrapper = EnsureServiceWrapper();
        var configPath = WriteServiceConfig(target);
        var binPath = QuoteArg(wrapper) + " --config " + QuoteArg(configPath);

        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        if (!info.Installed)
        {
            return await InstallServiceAsync(cancellationToken).ConfigureAwait(false);
        }

        var config = await RunScAsync("config", ServiceName, "binPath=", binPath, "start=", "auto")
            .ConfigureAwait(false);
        if (config.ExitCode != 0)
        {
            throw new TelegramException("sc config: " + config.Output);
        }

        _lastServiceCheckUtc = DateTime.MinValue;
        _lastServiceInfo = null;
        await StartServiceCommandAsync(cancellationToken).ConfigureAwait(false);
        _serviceRunning = true;
        Log?.Invoke("Служба Telegram-прокси перезапущена с новыми настройками.", "ok");
        StateChanged?.Invoke();
        return "Служба Telegram-прокси перезапущена";
    }

    public string ReadLogTail(int lines = 160)
    {
        try
        {
            if (!File.Exists(LogPath))
            {
                return string.Empty;
            }

            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int tailBytes = 128 * 1024;
            if (stream.Length > tailBytes)
            {
                stream.Seek(-tailBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var content = reader.ReadToEnd()
                .Replace("\r\n", "\n")
                .Split('\n');
            return string.Join(Environment.NewLine, content.TakeLast(lines));
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private async Task<string> StartServiceModeAsync(CancellationToken cancellationToken)
    {
        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        if (!info.Installed)
        {
            return await InstallServiceAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!info.Running)
        {
            return await UpdateServiceConfigAsync(cancellationToken).ConfigureAwait(false);
        }

        _serviceRunning = true;
        StateChanged?.Invoke();
        return "Служба Telegram-прокси уже работает";
    }

    private async Task StartServiceCommandAsync(CancellationToken cancellationToken)
    {
        RequireAdmin("запуска службы");
        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        if (!info.Installed)
        {
            throw new TelegramException("Служба ZOC Telegram Proxy не установлена.");
        }

        if (info.Running)
        {
            _serviceRunning = true;
            return;
        }

        var start = await RunScAsync("start", ServiceName).ConfigureAwait(false);
        info = await WinService.WaitStateAsync(ServiceName, ["RUNNING"], 25, cancellationToken)
            .ConfigureAwait(false);
        if (!info.Running)
        {
            throw new TelegramException(
                $"Не удалось запустить службу: {info.StateRu}. {start.Output}".Trim());
        }

        _serviceRunning = true;
        StateChanged?.Invoke();
    }

    private async Task<string> StopServiceCommandAsync(
        bool ignoreErrors = false,
        CancellationToken cancellationToken = default)
    {
        if (!ignoreErrors)
        {
            RequireAdmin("остановки службы");
        }

        var info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        if (!info.Installed)
        {
            _serviceRunning = false;
            return "Служба не установлена";
        }

        if (info.Stopped)
        {
            _serviceRunning = false;
            return "Служба уже остановлена";
        }

        var stop = await RunScAsync("stop", ServiceName).ConfigureAwait(false);
        info = await WinService.WaitStateAsync(ServiceName, ["STOPPED"], 25, cancellationToken)
            .ConfigureAwait(false);
        if (!info.Stopped && !ignoreErrors)
        {
            throw new TelegramException(
                $"Не удалось остановить службу: {info.StateRu}. {stop.Output}".Trim());
        }

        _serviceRunning = false;
        StateChanged?.Invoke();
        return "Служба Telegram-прокси остановлена";
    }

    private async Task StopManualAsync(CancellationToken cancellationToken)
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(cancellationToken)
                        .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Процесс уже завершился.
            }
            finally
            {
                process.Dispose();
            }
        }

        KillHelperProcesses();
    }

    private (string Host, int Port, string Helper, List<string> Arguments) PrepareForService()
    {
        var port = Math.Clamp(_settings.TelegramPort, 1, 65535);
        _settings.TelegramPort = port;
        var host = (_settings.TelegramHost ?? string.Empty).Trim();
        if (host.Length == 0)
        {
            host = "127.0.0.1";
            _settings.TelegramHost = host;
        }

        EnsureSecret();
        var helper = EnsureHelper();
        KillHelperProcesses();

        if (IsPortListening(port))
        {
            var replacement = 0;
            var limit = Math.Min(65535, port + 20);
            for (var candidate = port + 1; candidate <= limit; candidate++)
            {
                if (!IsPortListening(candidate))
                {
                    replacement = candidate;
                    break;
                }
            }

            if (replacement == 0)
            {
                throw new TelegramException(
                    $"Порт {port} уже занят, и свободный порт рядом не найден. "
                    + "Закройте другой Telegram-прокси или укажите другой порт в настройках.");
            }

            port = replacement;
            _settings.TelegramPort = port;
            Log?.Invoke($"Порт {port - 1} занят — для службы выбран {port}.", "warn");
        }

        var arguments = BuildArguments(port, host);
        SaveSettingsQuietly();
        return (host, port, helper, arguments);
    }

    private static string WriteServiceConfig((string Host, int Port, string Helper, List<string> Arguments) target)
    {
        Directory.CreateDirectory(ServiceDirectory);
        var config = new
        {
            helper = target.Helper,
            workingDirectory = Path.GetDirectoryName(target.Helper) ?? AppPaths.DataDir,
            arguments = target.Arguments,
            logFile = Path.Combine(AppPaths.LogsDir, "tgservice.log"),
        };

        File.WriteAllText(
            ServiceConfigPath,
            JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return ServiceConfigPath;
    }

    private static string EnsureServiceWrapper()
    {
        var target = ServiceHostPath;
        var directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        ExtractResource("ZocTgService.exe", target, "ZocTgService.exe");
        return target;
    }

    private static string QuoteArg(string value) =>
        value.Contains(' ') || value.Contains('"')
            ? "\"" + value.Replace("\"", "\\\"") + "\""
            : value;

    private static void RequireAdmin(string action)
    {
        if (!WindowsNative.IsAdmin())
        {
            throw new TelegramException(
                $"Для {action} нужны права администратора. Запустите ZOC от имени администратора.");
        }
    }

    private static async Task<ProcessResult> RunScAsync(params string[] arguments) =>
        await ProcessRunner.RunAsync("sc.exe", arguments, 30).ConfigureAwait(false);

    private void SaveSettingsQuietly()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            Log?.Invoke("Настройки Telegram не сохранены: " + ex.Message, "warn");
        }
    }

    public async Task<string> StopAsync()
    {
        if (_settings.TelegramService)
        {
            var message = await StopServiceCommandAsync().ConfigureAwait(false);
            StateChanged?.Invoke();
            return message;
        }

        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            _stopping = true;
        }

        if (process is null)
        {
            _stopping = false;
            return "Telegram-прокси уже остановлен";
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Процесс мог уже завершиться.
        }
        finally
        {
            process.Dispose();
            KillHelperProcesses();
            _stopping = false;
        }

        Log?.Invoke("Telegram-прокси остановлен.", "ok");
        StateChanged?.Invoke();
        return "Telegram-прокси остановлен";
    }

    public async Task<string> RestartAsync(CancellationToken cancellationToken = default)
    {
        if (_settings.TelegramService)
        {
            return await UpdateServiceConfigAsync(cancellationToken).ConfigureAwait(false);
        }

        await StopAsync().ConfigureAwait(false);
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        return await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> IsPortOpenAsync(CancellationToken cancellationToken = default)
    {
        var port = Math.Clamp(_settings.TelegramPort, 1, 65535);
        return Task.FromResult(IsPortListening(port));
    }

    public string TailText(int lines = 8)
    {
        lock (_gate)
        {
            return string.Join(Environment.NewLine, _tail.TakeLast(lines));
        }
    }

    private List<string> BuildArguments(int port, string host)
    {
        var args = new List<string>
        {
            "--host", host,
            "--port", port.ToString(),
            "--secret", _settings.TelegramSecret,
            "--buf-kb", Math.Clamp(_settings.TelegramBufferKb, 4, 4096).ToString(),
            "--pool-size", Math.Clamp(_settings.TelegramPoolSize, 0, 64).ToString(),
            "--log-file", LogPath,
            "--log-max-mb", Math.Clamp(_settings.TelegramLogMaxMb, 1, 100).ToString(),
            "--log-backups", "1",
        };

        foreach (var dc in SplitLines(_settings.TelegramDcIps))
        {
            args.Add("--dc-ip");
            args.Add(dc);
        }

        foreach (var domain in SplitList(_settings.TelegramCfDomains))
        {
            args.Add("--cfproxy-domain");
            args.Add(domain);
        }

        foreach (var domain in SplitList(_settings.TelegramWorkerDomains))
        {
            args.Add("--cfproxy-worker-domain");
            args.Add(domain);
        }

        if (_settings.TelegramVerbose)
        {
            args.Add("--verbose");
        }

        if (!_settings.TelegramH2)
        {
            args.Add("--no-h2");
        }

        if (!_settings.TelegramCfProxy)
        {
            args.Add("--no-cfproxy");
        }

        if (_settings.TelegramNoSecure)
        {
            args.Add("--no-secure");
        }

        if (!string.IsNullOrWhiteSpace(_settings.TelegramFakeTls))
        {
            args.Add("--fake-tls-domain");
            args.Add(_settings.TelegramFakeTls.Trim());
        }

        if (_settings.TelegramForceTestDc)
        {
            args.Add("--force-test-dc");
        }

        if (_settings.TelegramProxyProtocol)
        {
            args.Add("--proxy-protocol");
        }

        return args;
    }

    private static IEnumerable<string> SplitLines(string? value) =>
        (value ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0);

    private static IEnumerable<string> SplitList(string? value) =>
        (value ?? string.Empty)
            .Split(['\r', '\n', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private void HandleLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var text = line.TrimEnd();
        lock (_gate)
        {
            _tail.Enqueue(text);
            while (_tail.Count > 200)
            {
                _tail.Dequeue();
            }
        }

        var lower = text.ToLowerInvariant();
        if (lower.Contains("listening on", StringComparison.Ordinal))
        {
            _listening.TrySetResult(true);
        }

        var kind = lower.Contains("bad handshake", StringComparison.Ordinal)
                   || lower.Contains("cf websocket", StringComparison.Ordinal)
                   || lower.Contains("wshandshakeerror", StringComparison.Ordinal)
                   || lower.Contains("http 404", StringComparison.Ordinal)
                   || lower.Contains("tcp fallback", StringComparison.Ordinal)
                   || lower.Contains("timeouterror", StringComparison.Ordinal)
                   || lower.Contains("no fallback", StringComparison.Ordinal)
                   || lower.Contains("retry in", StringComparison.Ordinal)
            ? "muted"
            : lower.Contains("error", StringComparison.Ordinal)
                ? "error"
                : lower.Contains("warning", StringComparison.Ordinal)
                    ? "warn"
                    : lower.Contains("tg://proxy", StringComparison.Ordinal)
                        ? "ok"
                        : "muted";
        Log?.Invoke(text, kind);
    }

    private static TaskCompletionSource<bool> NewListeningSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool IsPortListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == port);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void KillHelperProcesses()
    {
        try
        {
            foreach (var process in Process.GetProcessesByName("TgWsProxyConsole"))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Процесс уже завершился или нет доступа.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception)
        {
            // Очистка процессов helper — вспомогательная.
        }
    }

    private static string EnsureHelper()
    {
        var folder = Path.Combine(AppPaths.DataDir, "tools");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "TgWsProxyConsole.exe");
        var licenseTarget = Path.Combine(folder, "LICENSE.tg-ws-proxy.txt");

        var assembly = typeof(TelegramService).Assembly;
        var hasEmbeddedHelper = assembly.GetManifestResourceNames().Any(name =>
            name.EndsWith("TgWsProxyConsole.exe", StringComparison.OrdinalIgnoreCase));

        if (hasEmbeddedHelper)
        {
            ExtractResource("TgWsProxyConsole.exe", target);
            ExtractResource("LICENSE.txt", licenseTarget, "TgWsProxy.LICENSE.txt");
            return target;
        }

        // Компактная сборка: helper лежит рядом с ZOC.exe. Запускаем его
        // прямо оттуда, чтобы не держать вторую 18-МБ копию в data\tools.
        var sidecar = FindSidecarHelper();
        if (sidecar is not null)
        {
            ExtractResource("LICENSE.txt", licenseTarget, "TgWsProxy.LICENSE.txt");
            return sidecar;
        }

        if (IsUsableHelper(target))
        {
            ExtractResource("LICENSE.txt", licenseTarget, "TgWsProxy.LICENSE.txt");
            return target;
        }

        throw new TelegramException(
            "Файл TgWsProxyConsole.exe не найден. Положите его рядом с ZOC.exe " +
            "или в data\\tools, затем повторите запуск Telegram.");
    }

    private static bool IsUsableHelper(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 1_000_000;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? FindSidecarHelper()
    {
        var candidates = new[]
        {
            Path.Combine(AppPaths.AppDir, "TgWsProxyConsole.exe"),
            Path.Combine(AppPaths.AppDir, "tools", "TgWsProxyConsole.exe"),
            Path.Combine(AppPaths.AppDir, "TgWsProxy", "TgWsProxyConsole.exe"),
        };

        foreach (var path in candidates)
        {
            if (IsUsableHelper(path))
            {
                return path;
            }
        }

        return null;
    }

    private static void ExtractResource(string suffix, string target, string? exactSuffix = null)
    {
        var assembly = typeof(TelegramService).Assembly;
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(name =>
            name.EndsWith(exactSuffix ?? suffix, StringComparison.OrdinalIgnoreCase));
        if (resource is null)
        {
            throw new TelegramException("Встроенный файл tg-ws-proxy не найден в сборке.");
        }

        using var stream = assembly.GetManifestResourceStream(resource)
                           ?? throw new TelegramException("Не удалось прочитать встроенный tg-ws-proxy.");
        if (File.Exists(target) && new FileInfo(target).Length == stream.Length)
        {
            return;
        }

        var temp = target + ".tmp";
        using (var file = File.Create(temp))
        {
            stream.CopyTo(file);
        }

        File.Move(temp, target, overwrite: true);
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public void Dispose()
    {
        if (_settings.TelegramService)
        {
            // Служба должна продолжать работать после закрытия ZOC.
            return;
        }

        try
        {
            Process? process;
            lock (_gate)
            {
                process = _process;
                _process = null;
            }

            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }

            process?.Dispose();
            KillHelperProcesses();
        }
        catch (Exception)
        {
            // Завершение при выходе — вспомогательное действие.
        }
    }
}
