using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed record WarpInfo(
    bool Installed,
    bool? Connected,
    string State,
    string Error,
    string ModeCli,
    string ModeLabel,
    string Protocol,
    string Raw);

public static class WarpService
{
    public const string DownloadUrl = "https://1.1.1.1/";
    public const string InstallerUrl = "https://1111-releases.cloudflareclient.com/win/latest";
    public const string DaemonServiceName = "CloudflareWARP";

    public static readonly IReadOnlyList<(string Label, string Cli)> Modes =
    [
        ("Только трафик", "tunnel_only"),
        ("Только DNS (HTTPS)", "doh"),
        ("Только DNS (TLS)", "dot"),
        ("Трафик и DNS (UDP)", "warp"),
        ("Трафик и DNS (HTTPS)", "warp+doh"),
        ("Трафик и DNS (TLS)", "warp+dot"),
        ("Локальный прокси", "proxy"),
    ];

    private static readonly string[] DefaultPaths =
    [
        @"C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe",
        @"C:\Program Files (x86)\Cloudflare\Cloudflare WARP\warp-cli.exe",
    ];

    private static readonly Regex StatusRegex = new(
        @"(?:status update|status)\s*:\s*(.+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ModeRegex = new(
        @"Mode:\s*([A-Za-z0-9_+\-]+)",
        RegexOptions.Compiled);

    private static readonly Regex ProtocolRegex = new(
        @"WARP tunnel protocol:\s*(MASQUE|WireGuard)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly SemaphoreSlim OperationGate = new(1, 1);

    private static IDisposable EnterOperation()
    {
        if (!OperationGate.Wait(0))
        {
            throw new ZapretException(
                "Другая операция с WARP уже выполняется. Дождитесь её завершения.");
        }

        return new OperationLease();
    }

    private sealed class OperationLease : IDisposable
    {
        public void Dispose() => OperationGate.Release();
    }

    public static string? FindCli()
    {
        var env = Environment.GetEnvironmentVariable("WARP_CLI");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        foreach (var path in DefaultPaths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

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
                // Некорректная запись PATH.
            }
        }

        return null;
    }

    public static async Task<WarpInfo> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var cli = FindCli();
        if (cli is null)
        {
            return new WarpInfo(false, null, "Не установлен", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var service = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        if (service.Installed && !service.Running)
        {
            // Без запущенного демона warp-cli пишет «Unable to connect... os error 2».
            // Это не ошибка программы, а просто остановленная служба.
            return new WarpInfo(true, false, "Служба остановлена", string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        var result = await RunAsync(cli, ["status"], 8, cancellationToken).ConfigureAwait(false);
        var text = result.Output.Trim();

        if (result.ExitCode != 0 && text.Length == 0)
        {
            return new WarpInfo(true, false, "Ошибка", "warp-cli не ответил", string.Empty, string.Empty, string.Empty, text);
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

        var settingsResult = await RunAsync(cli, ["settings", "list"], 8, cancellationToken).ConfigureAwait(false);
        var (modeCli, modeLabel) = settingsResult.ExitCode == 0
            ? ParseMode(settingsResult.Output)
            : (string.Empty, string.Empty);
        var protocol = settingsResult.ExitCode == 0
            ? ParseProtocol(settingsResult.Output)
            : string.Empty;

        return new WarpInfo(
            true,
            connected,
            StateRu(state),
            string.Empty,
            modeCli,
            modeLabel,
            protocol,
            text);
    }

    public static async Task<(string ModeCli, string ModeLabel)> GetModeAsync(
        string cli,
        CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(cli, ["settings", "list"], 8, cancellationToken).ConfigureAwait(false);
        return result.ExitCode != 0 ? (string.Empty, string.Empty) : ParseMode(result.Output);
    }

    public static async Task<string> GetProtocolAsync(string cli, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(cli, ["settings", "list"], 8, cancellationToken).ConfigureAwait(false);
        return result.ExitCode != 0 ? string.Empty : ParseProtocol(result.Output);
    }

    private static (string ModeCli, string ModeLabel) ParseMode(string output)
    {
        var match = ModeRegex.Match(output);
        if (!match.Success)
        {
            return (string.Empty, string.Empty);
        }

        var normalized = match.Groups[1].Value.Replace("_", string.Empty).Replace("-", string.Empty).Replace("+", string.Empty).ToLowerInvariant();
        var label = normalized switch
        {
            "tunnelonly" or "tunnel" => "Только трафик",
            "warp" => "Трафик и DNS (UDP)",
            "doh" => "Только DNS (HTTPS)",
            "dot" => "Только DNS (TLS)",
            "warpdoh" => "Трафик и DNS (HTTPS)",
            "warpdot" => "Трафик и DNS (TLS)",
            "proxy" => "Локальный прокси",
            _ => string.Empty,
        };

        var mode = Modes.FirstOrDefault(item => item.Label == label);
        return (mode.Cli ?? string.Empty, label);
    }

    private static string ParseProtocol(string output)
    {
        var match = ProtocolRegex.Match(output);
        if (!match.Success)
        {
            return string.Empty;
        }

        return match.Groups[1].Value.Equals("MASQUE", StringComparison.OrdinalIgnoreCase)
            ? "MASQUE"
            : "WireGuard";
    }

    public static async Task<string> RegisterAsync(
        Action<string, string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException("Для регистрации WARP нужны права администратора");
        }

        var cli = RequireCli();
        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

        if (await HasRegistrationAsync(cli, cancellationToken).ConfigureAwait(false))
        {
            log?.Invoke("WARP уже зарегистрирован.", "ok");
            return "WARP уже зарегистрирован";
        }

        var errors = new List<string>();

        if (await TryRegisterAsync(cli, "обычная регистрация", log, errors, cancellationToken)
                .ConfigureAwait(false))
        {
            return "WARP зарегистрирован";
        }

        await RunAsync(cli, ["registration", "delete"], 30, cancellationToken).ConfigureAwait(false);
        if (await TryRegisterAsync(cli, "повторная регистрация", log, errors, cancellationToken)
                .ConfigureAwait(false))
        {
            return "WARP зарегистрирован после сброса";
        }

        var endpoints = await GetApiEndpointCandidatesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var endpoint in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            log?.Invoke($"Пробую API Cloudflare через {endpoint}…", "info");
            await RunAsync(cli, ["api", "endpoint", "set", endpoint], 20, cancellationToken)
                .ConfigureAwait(false);
            await RunAsync(cli, ["registration", "delete"], 30, cancellationToken).ConfigureAwait(false);

            if (await TryRegisterAsync(
                    cli,
                    $"регистрация через API {endpoint}",
                    log,
                    errors,
                    cancellationToken).ConfigureAwait(false))
            {
                await RunAsync(cli, ["api", "endpoint", "reset"], 20, cancellationToken)
                    .ConfigureAwait(false);
                return "WARP зарегистрирован через резервный API-адрес";
            }

            await RunAsync(cli, ["api", "endpoint", "reset"], 20, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            log?.Invoke("Перезапускаю службу WARP и пробую ещё раз…", "info");
            await RestartDaemonAsync(cancellationToken).ConfigureAwait(false);
            if (await TryRegisterAsync(cli, "регистрация после перезапуска", log, errors, cancellationToken)
                    .ConfigureAwait(false))
            {
                return "WARP зарегистрирован после перезапуска службы";
            }
        }
        catch (Exception ex)
        {
            errors.Add("перезапуск службы: " + ex.Message);
        }

        var details = errors.Count == 0
            ? string.Empty
            : Environment.NewLine + string.Join(Environment.NewLine, errors.TakeLast(3));
        throw new ZapretException(
            "Не удалось зарегистрировать WARP. Похоже, провайдер блокирует API Cloudflare. "
            + "Попробуйте зарегистрироваться через мобильный интернет или другую сеть, "
            + "затем вернитесь к своему подключению." + details);
    }

    private static async Task<bool> TryRegisterAsync(
        string cli,
        string label,
        Action<string, string>? log,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        log?.Invoke($"Регистрация WARP: {label}…", "info");
        var result = await RunAsync(cli, ["registration", "new"], 90, cancellationToken)
            .ConfigureAwait(false);
        await Task.Delay(700, cancellationToken).ConfigureAwait(false);

        if (await HasRegistrationAsync(cli, cancellationToken).ConfigureAwait(false))
        {
            log?.Invoke("WARP успешно зарегистрирован.", "ok");
            return true;
        }

        var text = result.Output.Trim();
        errors.Add(label + ": " + (text.Length > 0 ? text.Split('\n')[0] : $"код {result.ExitCode}"));
        log?.Invoke($"Не удалось: {label}.", "warn");
        return false;
    }

    private static async Task<bool> HasRegistrationAsync(string cli, CancellationToken cancellationToken)
    {
        var result = await RunAsync(cli, ["registration", "show"], 25, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            return false;
        }

        var text = result.Output;
        return text.Contains("Device ID", StringComparison.OrdinalIgnoreCase)
               || text.Contains("Account ID", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task RestartDaemonAsync(CancellationToken cancellationToken)
    {
        await ProcessRunner.RunAsync("sc.exe", ["stop", DaemonServiceName], 10, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await WinService.WaitStateAsync(DaemonServiceName, ["STOPPED"], 10, cancellationToken)
            .ConfigureAwait(false);
        await ProcessRunner.RunAsync("sc.exe", ["start", DaemonServiceName], 10, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await WinService.WaitStateAsync(DaemonServiceName, ["RUNNING"], 10, cancellationToken)
            .ConfigureAwait(false);
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> GetApiEndpointCandidatesAsync(
        CancellationToken cancellationToken)
    {
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "8.47.69.0",
            "8.6.112.0",
        };

        try
        {
            foreach (var address in await Dns.GetHostAddressesAsync("api.cloudflareclient.com", cancellationToken)
                         .ConfigureAwait(false))
            {
                if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    addresses.Add(address.ToString());
                }
            }
        }
        catch (Exception)
        {
            // Системный DNS может быть заблокирован.
        }

        foreach (var url in new[]
                 {
                     "https://cloudflare-dns.com/dns-query?name=api.cloudflareclient.com&type=A",
                     "https://dns.google/resolve?name=api.cloudflareclient.com&type=A",
                 })
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd("application/dns-json");
                using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                if (!document.RootElement.TryGetProperty("Answer", out var answers)
                    || answers.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var answer in answers.EnumerateArray())
                {
                    if (answer.TryGetProperty("data", out var data)
                        && IPAddress.TryParse(data.GetString(), out var parsed)
                        && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        addresses.Add(parsed.ToString());
                    }
                }
            }
            catch (Exception)
            {
                // DoH-источник недоступен.
            }
        }

        return addresses.Take(8).ToList();
    }

    public static async Task<string> ConnectAsync(
        string? protocol = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();

        try
        {
            await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

            var currentState = await RawStateAsync(cli, cancellationToken).ConfigureAwait(false);
            if (currentState.Equals("connected", StringComparison.OrdinalIgnoreCase)
                || currentState.Equals("connect", StringComparison.OrdinalIgnoreCase))
            {
                return "WARP уже подключён";
            }

            var preferred = (protocol ?? string.Empty).Trim().ToLowerInvariant();
            var preferredLabel = preferred switch
            {
                "masque" => "MASQUE",
                "wireguard" => "WireGuard",
                _ => string.Empty,
            };

            if (preferredLabel.Length > 0)
            {
                await SetProtocolCoreAsync(preferred, cancellationToken).ConfigureAwait(false);
            }

            var status = await ConnectOnceAsync(cli, 10, cancellationToken).ConfigureAwait(false);
            if (status.Connected == true)
            {
                var actual = await GetProtocolAsync(cli, cancellationToken).ConfigureAwait(false);
                return $"WARP подключён ({(!string.IsNullOrEmpty(actual) ? actual : preferredLabel.Length > 0 ? preferredLabel : "MASQUE")})";
            }

            if (status.State.Contains("регистрац", StringComparison.OrdinalIgnoreCase)
                || status.Raw.Contains("registration", StringComparison.OrdinalIgnoreCase))
            {
                throw new ZapretException(
                    "WARP не зарегистрирован. Нажмите кнопку «Регистрация» на вкладке WARP.");
            }

            if (preferred is "" or "auto" or "automatic")
            {
                try
                {
                    await DisconnectQuietAsync(cli, cancellationToken).ConfigureAwait(false);
                    await SetProtocolCoreAsync("wireguard", cancellationToken).ConfigureAwait(false);
                    status = await ConnectOnceAsync(cli, 10, cancellationToken).ConfigureAwait(false);
                    if (status.Connected == true)
                    {
                        return "WARP подключён (WireGuard, автоматический резерв)";
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ZapretException)
                {
                    // Пробуем WireGuard как резерв, но не скрываем итоговую ошибку.
                }
            }

            if (preferred is "" or "auto" or "masque")
            {
                try
                {
                    var working = await WarpFixService.ProbeCloudflareAsync(null, cancellationToken)
                        .ConfigureAwait(false);
                    if (working.Count > 0)
                    {
                        var endpoint = $"{working[0]}:443";
                        status = await ConnectMasqueWithEndpointAsync(
                                endpoint,
                                "h3-with-h2-fallback",
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (status.Connected == true)
                        {
                            return $"WARP подключён (MASQUE, {endpoint})";
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ZapretException)
                {
                    // Ниже покажем итоговую ошибку подключения.
                }
                catch (Exception)
                {
                    // Проверка узлов — вспомогательный шаг.
                }
            }

            throw new ZapretException(
                $"WARP не подключился (состояние: {status.State}). "
                + "Попробуйте протокол WireGuard в настройках WARP.");
        }
        catch (OperationCanceledException)
        {
            await TryForceStopAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            // Неудачное подключение не должно оставлять поднятый, но нерабочий
            // туннель WARP, иначе пропадает интернет.
            await TryForceStopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<string> ConnectMasqueAsync(
        string endpoint = "",
        string masqueOptions = "h3-with-h2-fallback",
        CancellationToken cancellationToken = default)
    {
        var status = await ConnectMasqueWithEndpointAsync(endpoint, masqueOptions, cancellationToken)
            .ConfigureAwait(false);
        if (status.Connected == true)
        {
            return "WARP подключён по MASQUE";
        }

        throw new ZapretException(
            $"WARP не подключился по MASQUE (состояние: {status.State}). Попробуйте обычное подключение.");
    }

    /// <summary>Подключение строго по MASQUE с указанным endpoint (как в Python-версии).</summary>
    public static async Task<WarpInfo> ConnectMasqueWithEndpointAsync(
        string endpoint = "",
        string masqueOptions = "h3-with-h2-fallback",
        CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();
        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

        await SetProtocolCoreAsync("masque", cancellationToken).ConfigureAwait(false);
        await SetMasqueOptionsAsync(cli, masqueOptions, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            await SetEndpointAsync(cli, endpoint, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ResetEndpointCoreAsync(cli, cancellationToken).ConfigureAwait(false);
        }

        await DisconnectQuietAsync(cli, cancellationToken).ConfigureAwait(false);
        await Task.Delay(200, cancellationToken).ConfigureAwait(false);

        var result = await RunAsync(cli, ["connect"], 20, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(result.Output.Length > 0 ? result.Output : "warp-cli connect завершился с ошибкой");
        }

        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        return await WaitConnectedStateAsync(cli, true, 15, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> DisconnectAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = FindCli();
        var service = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        var processRunning = WinService.ProcessRunning("warp-svc.exe");
        if (service.Installed && service.Stopped && !processRunning)
        {
            return "WARP уже отключён — служба остановлена";
        }

        // Сначала штатно отключаем туннель. Если служба уже зависла,
        // команда может не ответить — ниже всё равно остановим её принудительно.
        if (cli is not null)
        {
            try
            {
                await RunAsync(cli, ["disconnect"], 8, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Служба недоступна — переходим к принудительной остановке.
            }
        }

        if (service.Running)
        {
            try
            {
                await WaitConnectedAsync(false, 5, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Туннель мог не отпустить — ниже остановим службу.
            }
        }

        return await ForceStopDaemonAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Снимает только туннель, не останавливая службу. Нужно для починки:
    /// сервис ещё понадобится для следующих попыток MASQUE.
    /// </summary>
    public static async Task<string> DisconnectTunnelAsync(CancellationToken cancellationToken = default)
    {
        var cli = RequireCli();
        try
        {
            await RunAsync(cli, ["disconnect"], 6, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Служба может быть уже недоступна.
        }

        try
        {
            await WaitConnectedAsync(false, 4, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Ниже всё равно попробуем подключиться.
        }

        return "WARP отключён";
    }

    /// <summary>
    /// Полностью отключает WARP: снимает туннель, останавливает службу
    /// CloudflareWARP и завершает оставшиеся процессы warp-svc/warp-cli.
    /// Нужна, чтобы после неудачного подключения служба не держала tunnel
    /// и не ломала интернет.
    /// </summary>
    public static async Task<string> ForceStopDaemonAsync(CancellationToken cancellationToken = default)
    {
        var cli = FindCli();
        if (cli is not null)
        {
            try
            {
                await RunAsync(cli, ["disconnect"], 6, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Служба может быть уже недоступна.
            }
        }

        var service = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        if (service.Installed && service.Running)
        {
            var args = new[] { "stop", DaemonServiceName };
            if (WindowsNative.IsAdmin())
            {
                try
                {
                    await ProcessRunner
                        .RunAsync("sc.exe", args, 8, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Проверим состояние и добьём процесс ниже.
                }
            }
            else
            {
                // Без прав администратора sc stop может запустить UAC.
                WindowsNative.TryRunElevated("sc.exe", args);
            }

            try
            {
                await WinService
                    .WaitStateAsync(DaemonServiceName, ["STOPPED"], 8, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Состояние проверим ещё раз ниже.
            }
        }

        // Осиротевший warp-svc.exe может остаться даже при состоянии службы STOPPED.
        try
        {
            await WinService.KillProcessAsync("warp-svc.exe", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Процесс мог уже завершиться.
        }

        var final = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        if ((!final.Installed || final.Stopped) && !WinService.ProcessRunning("warp-svc.exe"))
        {
            return "WARP отключён, служба остановлена — интернет работает напрямую";
        }

        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        var processLeft = WinService.ProcessRunning("warp-svc.exe");
        return !processLeft && (!final.Installed || final.Stopped)
            ? "WARP отключён, служба остановлена — интернет работает напрямую"
            : $"WARP отключён, но служба/процесс ещё завершаются ({final.StateRu})";
    }

    public static async Task TryForceStopAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await ForceStopDaemonAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Очистка — вспомогательное действие, не скрываем исходную ошибку.
        }
    }

    /// <summary>Полная починка: сброс переопределений, MASQUE, затем WireGuard.</summary>
    public static async Task<string> RepairAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();
        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

        try
        {
            await RunAsync(cli, ["disconnect"], 20, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Мог быть уже отключён.
        }

        foreach (var args in new[]
                 {
                     new[] { "tunnel", "endpoint", "reset" },
                     new[] { "tunnel", "masque-options", "reset" },
                 })
        {
            try
            {
                await RunAsync(cli, args, 20, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Старая версия warp-cli может не поддерживать команду.
            }
        }

        var masque = await ConnectWithProtocolAsync(cli, "MASQUE", cancellationToken).ConfigureAwait(false);
        if (masque.Connected == true)
        {
            return "WARP починен: подключён по MASQUE";
        }

        var wireguard = await ConnectWithProtocolAsync(cli, "WireGuard", cancellationToken).ConfigureAwait(false);
        if (wireguard.Connected == true)
        {
            return "WARP починен: подключён по WireGuard";
        }

        throw new ZapretException(
            $"Не удалось подключить WARP ни по MASQUE, ни по WireGuard (состояние: {wireguard.State}).");
    }

    private static async Task<WarpInfo> ConnectWithProtocolAsync(
        string cli,
        string protocol,
        CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(cli, ["disconnect"], 15, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Мог быть уже отключён.
        }

        await RunAsync(cli, ["tunnel", "protocol", "set", protocol], 20, cancellationToken).ConfigureAwait(false);
        if (protocol == "MASQUE")
        {
            await RunAsync(
                    cli,
                    ["tunnel", "masque-options", "set", "h3-with-h2-fallback"],
                    20,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await RunAsync(cli, ["connect"], 10, cancellationToken).ConfigureAwait(false);
        return await WaitConnectedAsync(8, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> SetModeAsync(string cliMode, CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();
        var mode = Modes.FirstOrDefault(item => item.Cli == cliMode);
        if (mode.Cli is null)
        {
            throw new ZapretException($"Неизвестный режим WARP: {cliMode}");
        }

        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

        var result = await RunAsync(cli, ["mode", cliMode], 30, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(result.Output.Length > 0 ? result.Output : $"Не удалось установить режим {cliMode}");
        }

        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var note = status.Connected == true
            ? " WARP подключён — новый режим применится автоматически."
            : string.Empty;
        return $"Режим WARP: «{mode.Label}» (warp-cli mode {cliMode}).{note}";
    }

    /// <summary>Состояние службы CloudflareWARP (демона WARP).</summary>
    public static Task<ServiceInfo> GetDaemonServiceAsync(CancellationToken cancellationToken = default) =>
        WinService.QueryAsync(DaemonServiceName, cancellationToken);

    /// <summary>Запускает или останавливает службу WARP (нужны права администратора).</summary>
    public static async Task<string> SetDaemonServiceRunningAsync(
        bool start,
        CancellationToken cancellationToken = default)
    {
        var service = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        if (!service.Installed)
        {
            throw new ZapretException("Служба Cloudflare WARP не установлена.");
        }

        if (start ? service.Running : service.Stopped)
        {
            return start ? "Служба WARP уже запущена" : "Служба WARP уже остановлена";
        }

        if (start && service.Stopped && WinService.ProcessRunning("warp-svc.exe"))
        {
            await WinService.KillProcessAsync("warp-svc.exe", cancellationToken).ConfigureAwait(false);
        }

        var args = new[] { start ? "start" : "stop", DaemonServiceName };
        if (WindowsNative.IsAdmin())
        {
            var result = await ProcessRunner
                .RunAsync("sc.exe", args, 15, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0 && !result.Output.Contains("1056", StringComparison.Ordinal))
            {
                throw new ZapretException(
                    string.IsNullOrWhiteSpace(result.Output)
                        ? "Не удалось изменить состояние службы WARP."
                        : result.Output);
            }
        }
        else if (!WindowsNative.TryRunElevated("sc.exe", args))
        {
            throw new ZapretException("Нужны права администратора для управления службой WARP.");
        }

        var wanted = start ? "RUNNING" : "STOPPED";
        var info = await WinService
            .WaitStateAsync(DaemonServiceName, new[] { wanted }, 25, cancellationToken)
            .ConfigureAwait(false);

        if (info.State != wanted)
        {
            throw new ZapretException(
                $"Служба WARP не {(start ? "запустилась" : "остановилась")} (состояние: {info.StateRu}).");
        }

        return start
            ? "Служба WARP запущена"
            : "Служба WARP остановлена — интернет работает напрямую";
    }

    /// <summary>Возвращает настройки WARP к заводским (регистрация сохраняется).</summary>
    public static async Task<string> ResetSettingsAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();
        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

        try
        {
            await RunAsync(cli, ["disconnect"], 20, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Мог быть уже отключён.
        }

        var result = await RunAsync(cli, ["settings", "reset"], 40, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(
                result.Output.Length > 0 ? result.Output : "Не удалось сбросить настройки WARP");
        }

        foreach (var args in new[]
                 {
                     new[] { "tunnel", "endpoint", "reset" },
                     new[] { "tunnel", "protocol", "reset" },
                     new[] { "tunnel", "masque-options", "reset" },
                 })
        {
            try
            {
                await RunAsync(cli, args, 20, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Старые версии warp-cli могут не поддерживать отдельные сбросы.
            }
        }

        return "Настройки WARP сброшены к заводским";
    }

    /// <summary>Полностью удаляет Cloudflare WARP (деинсталлятор MSI + остатки службы и данных).</summary>
    public static async Task<string> UninstallAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var productCode = await FindProductCodeAsync(cancellationToken).ConfigureAwait(false);
        if (productCode is null)
        {
            throw new ZapretException(
                "Не найдена установленная копия Cloudflare WARP. Удалите её через «Параметры → Приложения».");
        }

        var cli = FindCli();
        if (cli is not null)
        {
            try
            {
                await RunAsync(cli, ["disconnect"], 20, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Демон мог быть уже остановлен.
            }
        }

        var args = new[] { "/x", productCode, "/qn", "/norestart" };
        if (WindowsNative.IsAdmin())
        {
            var result = await ProcessRunner
                .RunAsync("msiexec.exe", args, 300, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode is not (0 or 1605 or 3010))
            {
                throw new ZapretException("Удаление WARP завершилось с ошибкой: " + result.Output);
            }
        }
        else if (!WindowsNative.TryRunElevated("msiexec.exe", args))
        {
            throw new ZapretException("Удаление отменено: нужны права администратора.");
        }

        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            if (!await IsProductInstalledAsync(productCode, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        }

        if (await IsProductInstalledAsync(productCode, cancellationToken).ConfigureAwait(false))
        {
            throw new ZapretException(
                "Удаление не завершилось. Проверьте «Параметры → Приложения» или повторите попытку.");
        }

        var cleaned = await CleanupLeftoversAsync(cancellationToken).ConfigureAwait(false);
        return cleaned
            ? "Cloudflare WARP полностью удалён"
            : "Cloudflare WARP удалён, но остатки (служба/данные) ещё очищаются. Проверьте позже.";
    }

    public static async Task<string> SetProtocolAsync(string protocol, CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        return await SetProtocolCoreAsync(protocol, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> SetProtocolCoreAsync(
        string protocol,
        CancellationToken cancellationToken)
    {
        var cli = RequireCli();
        var value = protocol.Equals("masque", StringComparison.OrdinalIgnoreCase) ? "MASQUE" : "WireGuard";

        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);

        var result = await RunAsync(cli, ["tunnel", "protocol", "set", value], 10, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(result.Output.Length > 0 ? result.Output : "Не удалось изменить протокол WARP");
        }

        return value == "MASQUE" ? "Протокол WARP: MASQUE" : "Протокол WARP: WireGuard";
    }

    private static async Task<string?> FindProductCodeAsync(CancellationToken cancellationToken)
    {
        const string script =
            "$keys = @('HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'," +
            "'HKLM:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'); " +
            "$p = Get-ItemProperty $keys -ErrorAction SilentlyContinue | " +
            "Where-Object { ($_.DisplayName -like '*Cloudflare*') -and " +
            "(($_.DisplayName -like '*WARP*') -or ($_.DisplayName -like '*One Client*')) -and " +
            "($_.PSChildName -like '{*') } | Select-Object -First 1; " +
            "if ($p) { $p.PSChildName }";

        var result = await ProcessRunner
            .RunAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-Command", script],
                40,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var output = result.StdOut.Trim();
        return Regex.IsMatch(output, @"^\{[0-9A-Fa-f-]{36}\}$") ? output : null;
    }

    private static async Task<bool> IsProductInstalledAsync(string productCode, CancellationToken cancellationToken)
    {
        foreach (var root in new[]
                 {
                     @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                     @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                 })
        {
            var result = await ProcessRunner
                .RunAsync(
                    "reg",
                    ["query", $@"{root}\{productCode}"],
                    15,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> CleanupLeftoversAsync(CancellationToken cancellationToken)
    {
        const string script =
            "sc stop CloudflareWARP >nul 2>&1 & " +
            "sc delete CloudflareWARP >nul 2>&1 & " +
            "sc delete CloudflareWARPUpdater >nul 2>&1 & " +
            "sc delete WarpJITSvc >nul 2>&1 & " +
            "del /f /q \"%ProgramData%\\Cloudflare\\warp.db\" >nul 2>&1 & " +
            "del /f /q \"%ProgramData%\\Cloudflare\\consumer-settings.json\" >nul 2>&1 & " +
            "del /f /q \"%ProgramData%\\Cloudflare\\final-overrides-settings.json\" >nul 2>&1 & " +
            "del /f /q \"%ProgramData%\\Cloudflare\\settings.json\" >nul 2>&1 & " +
            "del /f /q \"%ProgramData%\\Cloudflare\\conf.json\" >nul 2>&1 & " +
            "del /f /q \"%ProgramData%\\Cloudflare\\cfwarp_*\" >nul 2>&1 & " +
            "rd /s /q \"%ProgramData%\\Cloudflare\\snapshots\" >nul 2>&1 & " +
            "rd /s /q \"%ProgramData%\\Cloudflare\\crash_reports\" >nul 2>&1 & " +
            "rd /s /q \"%ProgramData%\\Cloudflare\\updater\" >nul 2>&1 & " +
            "rd /s /q \"%ProgramData%\\Cloudflare\\Cloudflare WARP\" >nul 2>&1 & " +
            "del /f /q \"%LOCALAPPDATA%\\Cloudflare\\ipc.log\" >nul 2>&1 & " +
            "del /f /q \"%LOCALAPPDATA%\\Cloudflare\\WARP-GUI.log\" >nul 2>&1 & " +
            "rd /s /q \"%ProgramFiles%\\Cloudflare\\Cloudflare WARP\" >nul 2>&1 & " +
            "rd /s /q \"%ProgramFiles(x86)%\\Cloudflare\\Cloudflare WARP\" >nul 2>&1";

        var elevated = !WindowsNative.IsAdmin();
        if (WindowsNative.IsAdmin())
        {
            await ProcessRunner
                .RunAsync("cmd.exe", ["/c", script], 90, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        else if (!WindowsNative.TryRunElevated("cmd.exe", ["/c", script]))
        {
            return false;
        }

        var deadline = DateTime.UtcNow.AddSeconds(elevated ? 30 : 5);
        while (DateTime.UtcNow < deadline)
        {
            var service = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
            var data = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Cloudflare",
                "warp.db");
            if (!service.Installed && !File.Exists(data))
            {
                return true;
            }

            await Task.Delay(700, cancellationToken).ConfigureAwait(false);
        }

        var finalService = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        var finalData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Cloudflare",
            "warp.db");
        return !finalService.Installed && !File.Exists(finalData);
    }

    private static async Task<WarpInfo> WaitConnectedAsync(
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);

        while (DateTime.UtcNow < deadline)
        {
            if (status.Connected == true)
            {
                return status;
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        return status;
    }

    private static async Task<WarpInfo> WaitConnectedAsync(
        bool connected,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);

        while (DateTime.UtcNow < deadline)
        {
            if (status.Connected == connected)
            {
                return status;
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        return status;
    }

    /// <summary>Гарантирует, что служба WARP запущена и CLI уже видит демон.</summary>
    private static async Task EnsureDaemonRunningAsync(
        string cli,
        CancellationToken cancellationToken)
    {
        var service = await WinService.QueryAsync(DaemonServiceName, cancellationToken).ConfigureAwait(false);
        if (!service.Installed)
        {
            throw new ZapretException(
                "Служба Cloudflare WARP не установлена. Установите Cloudflare WARP и повторите.");
        }

        if (!service.Running)
        {
            // Осиротевший процесс может помешать запуску службы.
            if (service.Stopped && WinService.ProcessRunning("warp-svc.exe"))
            {
                await WinService.KillProcessAsync("warp-svc.exe", cancellationToken).ConfigureAwait(false);
            }

            await SetDaemonServiceRunningAsync(true, cancellationToken).ConfigureAwait(false);
        }

        await WaitCliReadyAsync(cli, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>После старта службы демону нужно время, чтобы открыть IPC-канал.</summary>
    private static async Task WaitCliReadyAsync(string cli, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(18);
        ProcessResult? last = null;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            last = await RunAsync(cli, ["status"], 5, cancellationToken).ConfigureAwait(false);
            if (last.ExitCode == 0
                && !last.Output.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        var detail = (last?.Output ?? string.Empty).Trim();
        throw new ZapretException(
            "Служба WARP запущена, но демон не отвечает."
            + (detail.Length > 0 ? Environment.NewLine + detail : string.Empty)
            + Environment.NewLine
            + Environment.NewLine
            + "Откройте Cloudflare WARP вручную, дождитесь его запуска и повторите.");
    }

    private static async Task<WarpInfo> ConnectOnceAsync(
        string cli,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(cli, ["connect"], 15, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(
                result.Output.Length > 0 ? result.Output : "warp-cli connect завершился с ошибкой");
        }

        return await WaitConnectedStateAsync(cli, true, timeoutSeconds, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string> RawStateAsync(string cli, CancellationToken cancellationToken)
    {
        var result = await RunAsync(cli, ["status"], 6, cancellationToken).ConfigureAwait(false);
        var text = result.Output.Trim();
        var match = StatusRegex.Match(text);
        if (match.Success)
        {
            return match.Groups[1].Value.Trim().Split('\n')[0].Trim();
        }

        return text.Split('\n').LastOrDefault()?.Trim() ?? string.Empty;
    }

    private static async Task<WarpInfo> WaitConnectedStateAsync(
        string cli,
        bool connected,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await RawStateAsync(cli, cancellationToken).ConfigureAwait(false);
            var lowered = state.ToLowerInvariant();

            if (connected && (lowered is "connected" or "connect"))
            {
                return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!connected && lowered.StartsWith("disconnect", StringComparison.Ordinal))
            {
                return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }

            if (connected
                && (lowered.StartsWith("unable", StringComparison.Ordinal)
                    || lowered.Contains("error", StringComparison.Ordinal)
                    || lowered.Contains("failed", StringComparison.Ordinal)))
            {
                break;
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SetMasqueOptionsAsync(
        string cli,
        string option,
        CancellationToken cancellationToken)
    {
        var value = option is "h3-only" or "h2-only" or "h3-with-h2-fallback"
            ? option
            : "h3-with-h2-fallback";
        var result = await RunAsync(cli, ["tunnel", "masque-options", "set", value], 10, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(
                result.Output.Length > 0 ? result.Output : $"Не удалось задать MASQUE-опции {value}");
        }
    }

    private static async Task SetEndpointAsync(
        string cli,
        string endpoint,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(cli, ["tunnel", "endpoint", "set", endpoint], 10, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(
                result.Output.Length > 0 ? result.Output : $"Не удалось задать endpoint {endpoint}");
        }
    }

    public static async Task<string> ResetEndpointAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();
        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);
        await ResetEndpointCoreAsync(cli, cancellationToken).ConfigureAwait(false);
        return "WARP endpoint: автоматический";
    }

    private static async Task ResetEndpointCoreAsync(string cli, CancellationToken cancellationToken)
    {
        var result = await RunAsync(cli, ["tunnel", "endpoint", "reset"], 10, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new ZapretException(result.ExitCode != 0 && result.Output.Length > 0
                ? result.Output
                : "Не удалось сбросить WARP endpoint");
        }
    }

    private static async Task DisconnectQuietAsync(string cli, CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(cli, ["disconnect"], 6, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Мог быть уже отключён.
        }
    }

    public static async Task<ProcessResult> GetTunnelStatsAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        var cli = RequireCli();
        await EnsureDaemonRunningAsync(cli, cancellationToken).ConfigureAwait(false);
        return await RunAsync(cli, ["tunnel", "stats"], 25, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Скачивает официальный MSI и устанавливает WARP без мастера (как в Python-версии).</summary>
    public static async Task<string> InstallAsync(
        Action<string, string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException("Для установки Cloudflare WARP нужны права администратора");
        }

        var embedded = ExtractEmbeddedInstaller(log);
        if (embedded is not null)
        {
            return await InstallMsiAsync(embedded, log, cancellationToken).ConfigureAwait(false);
        }

        var local = FindLocalInstaller(log);
        if (local is not null)
        {
            return await InstallMsiAsync(local, log, cancellationToken).ConfigureAwait(false);
        }

        var folder = Path.Combine(AppPaths.DataDir, "updates");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "Cloudflare_WARP_latest.msi");

        log?.Invoke("Скачиваю официальный установщик Cloudflare WARP...", "info");
        using (var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = true })
        using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) })
        using (var response = await client
                   .GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                   .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var file = File.Create(target);
            await stream.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        }

        log?.Invoke($"Установщик скачан: {target}", "info");
        return await InstallMsiAsync(target, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ищет готовый MSI рядом с ZOC.exe или в data\updates, чтобы установить WARP
    /// без интернета. Файл можно положить туда вручную.
    /// </summary>
    private static string? FindLocalInstaller(Action<string, string>? log)
    {
        var candidates = new[]
        {
            Path.Combine(AppPaths.AppDir, "Cloudflare_WARP_Release-x64.msi"),
            Path.Combine(AppPaths.AppDir, "Cloudflare_WARP_latest.msi"),
            Path.Combine(AppPaths.DataDir, "updates", "Cloudflare_WARP_Release-x64.msi"),
            Path.Combine(AppPaths.DataDir, "updates", "Cloudflare_WARP_latest.msi"),
            Path.Combine(AppPaths.DataDir, "updates", "Cloudflare_WARP_embedded.msi"),
        };

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                {
                    log?.Invoke($"Использую локальный установщик Cloudflare WARP: {path}", "info");
                    return path;
                }
            }
            catch (Exception)
            {
                // Пропускаем недоступный путь.
            }
        }

        return null;
    }

    private static string? ExtractEmbeddedInstaller(Action<string, string>? log)
    {
        var assembly = typeof(WarpService).Assembly;
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(name =>
            name.EndsWith("Cloudflare_WARP_Release-x64.msi", StringComparison.OrdinalIgnoreCase));
        if (resource is null)
        {
            return null;
        }

        var folder = Path.Combine(AppPaths.DataDir, "updates");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "Cloudflare_WARP_embedded.msi");

        using var stream = assembly.GetManifestResourceStream(resource);
        if (stream is null)
        {
            return null;
        }

        if (File.Exists(target) && new FileInfo(target).Length == stream.Length)
        {
            log?.Invoke("Использую встроенный установщик Cloudflare WARP.", "info");
            return target;
        }

        log?.Invoke("Распаковываю встроенный установщик Cloudflare WARP...", "info");
        var temp = target + ".tmp";
        using (var file = File.Create(temp))
        {
            stream.CopyTo(file);
        }

        File.Move(temp, target, overwrite: true);
        log?.Invoke("Встроенный установщик готов.", "ok");
        return target;
    }

    private static async Task<string> InstallMsiAsync(
        string target,
        Action<string, string>? log,
        CancellationToken cancellationToken)
    {
        var signature = await ProcessRunner
            .RunAsync(
                "powershell.exe",
                [
                    "-NoProfile", "-Command",
                    $"(Get-AuthenticodeSignature -FilePath '{target.Replace("'", "''")}').Status",
                ],
                30,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!signature.Output.Contains("Valid", StringComparison.OrdinalIgnoreCase))
        {
            throw new ZapretException("Установщик WARP не прошёл проверку цифровой подписи");
        }

        log?.Invoke("Подпись установщика проверена.", "ok");
        log?.Invoke("Устанавливаю WARP (msiexec /qn)...", "info");

        var result = await ProcessRunner
            .RunAsync("msiexec", ["/i", target, "/qn", "/norestart"], 300, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode is not (0 or 3010))
        {
            throw new ZapretException(
                result.Output.Length > 0
                    ? result.Output
                    : $"msiexec завершился с кодом {result.ExitCode}");
        }

        for (var index = 0; index < 30; index++)
        {
            if (FindCli() is not null)
            {
                break;
            }

            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        var cli = FindCli()
                  ?? throw new ZapretException("WARP установлен, но warp-cli не найден. Перезагрузите ПК.");
        log?.Invoke($"WARP установлен: {cli}", "ok");
        return "Cloudflare WARP установлен";
    }

    private static string RequireCli() =>
        FindCli() ?? throw new ZapretException("Cloudflare WARP не найден на этом компьютере");

    private static string StateRu(string state)
    {
        var value = state.ToLowerInvariant();
        if (value.StartsWith("disconnect"))
        {
            return "Отключён";
        }

        if (value.Contains("missing") || value.Contains("registration"))
        {
            return "Нет регистрации";
        }

        return value switch
        {
            "connected" or "connect" => "Подключён",
            _ when value.Contains("connecting") => "Подключение…",
            _ when value.Contains("reconnecting") => "Переподключение…",
            _ => state,
        };
    }

    private static Task<ProcessResult> RunAsync(
        string cli,
        IReadOnlyList<string> args,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var full = new List<string> { "--accept-tos" };
        full.AddRange(args);
        return ProcessRunner.RunAsync(
            cli,
            full,
            timeoutSeconds,
            cancellationToken: cancellationToken,
            encoding: Encoding.UTF8);
    }
}
