using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Zoc.Core;

namespace Zoc.App.Services;

public sealed record NetworkSample(
    double DownloadBytesPerSecond,
    double UploadBytesPerSecond,
    IReadOnlyList<NetworkProcessSample> Processes);

public sealed record NetworkProcessSample(
    int Pid,
    string Name,
    string Path,
    double DownloadBytesPerSecond,
    double UploadBytesPerSecond);

/// <summary>
/// Общая скорость сети по интерфейсам и скорость по процессам через ETW.
/// Для per-process нужны права администратора; без них график всё равно работает.
/// </summary>
public sealed class NetworkMonitorService : IDisposable
{
    private const string SessionPrefix = "ZocNet";

    private readonly Journal _journal;
    private readonly ConcurrentDictionary<int, Traffic> _traffic = new();
    private readonly Dictionary<int, ProcessMeta> _meta = new();
    private readonly object _metaGate = new();

    private readonly object _etwGate = new();
    private Task _etwChain = Task.CompletedTask;
    private volatile TraceEventSession? _session;
    private bool _etwStartQueued;
    private bool _etwDesiredRunning;
    private bool _etwDisposed;
    private int _etwRestartFailures;
    private long _lastReceived;
    private long _lastSent;
    private DateTime _lastSampleUtc = DateTime.MinValue;
    private volatile bool _etwUnavailable;
    private volatile bool _perProcessAvailable;
    private volatile string? _perProcessError;

    public NetworkMonitorService(Journal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Запускает ETW в фоне: запуск и остановка сессии не должны блокировать
    /// UI-поток при переключении разделов.
    /// </summary>
    public void Start()
    {
        lock (_etwGate)
        {
            if (_etwDisposed || _etwUnavailable)
            {
                return;
            }

            if (!_etwDesiredRunning)
            {
                _etwRestartFailures = 0;
            }

            _etwDesiredRunning = true;
            if (_session is not null || _etwStartQueued)
            {
                return;
            }

            _etwStartQueued = true;
            _etwChain = _etwChain.ContinueWith(
                _ => StartWorker(),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    public void Stop()
    {
        TraceEventSession? session;
        lock (_etwGate)
        {
            _etwDesiredRunning = false;
            session = _session;
            _session = null;
            if (session is null)
            {
                return;
            }

            _etwChain = _etwChain.ContinueWith(
                _ => DisposeSession(session),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    public bool PerProcessAvailable
    {
        get => _perProcessAvailable;
        private set => _perProcessAvailable = value;
    }

    public string? PerProcessError
    {
        get => _perProcessError;
        private set => _perProcessError = value;
    }

    public bool IsStarting
    {
        get
        {
            lock (_etwGate)
            {
                return _etwStartQueued;
            }
        }
    }

    public NetworkSample Sample()
    {
        var now = DateTime.UtcNow;
        var elapsed = _lastSampleUtc == DateTime.MinValue
            ? 1.0
            : Math.Max(0.2, (now - _lastSampleUtc).TotalSeconds);
        _lastSampleUtc = now;

        var (received, sent) = ReadTotalBytes();
        var down = _lastReceived == 0 ? 0 : Math.Max(0, received - _lastReceived);
        var up = _lastSent == 0 ? 0 : Math.Max(0, sent - _lastSent);
        _lastReceived = received;
        _lastSent = sent;
        var processes = new List<NetworkProcessSample>();
        var nowMs = Environment.TickCount64;
        foreach (var pair in _traffic)
        {
            var traffic = pair.Value;
            var processDown = Interlocked.Exchange(ref traffic.Down, 0);
            var processUp = Interlocked.Exchange(ref traffic.Up, 0);
            if (processDown == 0 && processUp == 0)
            {
                if (nowMs - traffic.LastSeenTicks > 10_000)
                {
                    _traffic.TryRemove(pair.Key, out _);
                    lock (_metaGate)
                    {
                        _meta.Remove(pair.Key);
                    }
                }

                continue;
            }

            traffic.LastSeenTicks = nowMs;
            var meta = GetMeta(pair.Key);
            processes.Add(new NetworkProcessSample(
                pair.Key,
                meta.Name,
                meta.Path,
                processDown / elapsed,
                processUp / elapsed));
        }

        var downRate = down / elapsed;
        var upRate = up / elapsed;

        // ETW может показать один и тот же пакет дважды (например, после
        // переинъекции WinDivert/zapret), из-за чего сумма по процессам
        // оказывается больше реальной скорости адаптера. Мягко нормируем
        // значения по общему трафику, чтобы таблица не превышала график.
        var processDownSum = processes.Sum(item => item.DownloadBytesPerSecond);
        var processUpSum = processes.Sum(item => item.UploadBytesPerSecond);
        var downScale = downRate > 0 && processDownSum > downRate * 1.05
            ? downRate / processDownSum
            : 1.0;
        var upScale = upRate > 0 && processUpSum > upRate * 1.05
            ? upRate / processUpSum
            : 1.0;

        if (downScale < 1.0 || upScale < 1.0)
        {
            processes = processes
                .Select(item => item with
                {
                    DownloadBytesPerSecond = item.DownloadBytesPerSecond * downScale,
                    UploadBytesPerSecond = item.UploadBytesPerSecond * upScale,
                })
                .ToList();
        }

        return new NetworkSample(
            downRate,
            upRate,
            processes.OrderByDescending(item => item.DownloadBytesPerSecond + item.UploadBytesPerSecond)
                .Take(40)
                .ToList());
    }

    /// <summary>Только общая скорость, без обхода процессов и обновления графика.</summary>
    public (double DownloadBytesPerSecond, double UploadBytesPerSecond) SampleTotals()
    {
        var now = DateTime.UtcNow;
        var elapsed = _lastSampleUtc == DateTime.MinValue
            ? 1.0
            : Math.Max(0.2, (now - _lastSampleUtc).TotalSeconds);
        _lastSampleUtc = now;

        var (received, sent) = ReadTotalBytes();
        var down = _lastReceived == 0 ? 0 : Math.Max(0, received - _lastReceived);
        var up = _lastSent == 0 ? 0 : Math.Max(0, sent - _lastSent);
        _lastReceived = received;
        _lastSent = sent;

        return (down / elapsed, up / elapsed);
    }

    private void StartWorker()
    {
        var failed = false;
        try
        {
            lock (_etwGate)
            {
                if (!_etwDesiredRunning || _etwDisposed || _session is not null)
                {
                    return;
                }
            }

            if (!WindowsNative.IsAdmin())
            {
                failed = true;
                MarkUnavailable("нужны права администратора", persistent: true);
                return;
            }

            Exception? lastError = null;
            TraceEventSession? active = null;

            // Буфер ETW по умолчанию — 64 МБ на сессию. На машинах с малым объёмом
            // памяти или при зависших сессиях прошлых запусков Windows отвечает
            // ERROR_NO_SYSTEM_RESOURCES (0x800705AA). Пробуем уменшать буфер.
            foreach (var bufferMb in new[] { 8, 4, 1 })
            {
                lock (_etwGate)
                {
                    if (!_etwDesiredRunning || _etwDisposed)
                    {
                        return;
                    }
                }

                TraceEventSession? candidate = null;
                try
                {
                    candidate = CreateEtwSession(bufferMb);
                    var adopted = false;
                    lock (_etwGate)
                    {
                        if (_etwDesiredRunning && !_etwDisposed && _session is null)
                        {
                            _session = candidate;
                            active = candidate;
                            candidate = null;
                            adopted = true;
                            _perProcessAvailable = true;
                            _perProcessError = null;
                        }
                    }

                    if (candidate is not null)
                    {
                        DisposeSession(candidate);
                    }

                    if (adopted)
                    {
                        break;
                    }

                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (candidate is not null)
                    {
                        DisposeSession(candidate);
                    }
                }
            }

            if (active is null)
            {
                failed = true;
                MarkUnavailable(lastError?.Message ?? "не удалось запустить ETW");
                return;
            }

            try
            {
                StartEtwProcessing(active);
            }
            catch (Exception ex)
            {
                failed = true;
                lock (_etwGate)
                {
                    if (ReferenceEquals(_session, active))
                    {
                        _session = null;
                    }
                }

                DisposeSession(active);
                MarkUnavailable(ex.Message);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            MarkUnavailable(ex.Message);
        }
        finally
        {
            bool shouldRestart;
            lock (_etwGate)
            {
                _etwStartQueued = false;
                shouldRestart = !failed
                                && _etwDesiredRunning
                                && !_etwDisposed
                                && _session is null
                                && !_etwUnavailable;
            }

            if (shouldRestart)
            {
                Start();
            }
        }
    }

    private void StartEtwProcessing(TraceEventSession session)
    {
        var thread = new Thread(() => RunEtwSession(session))
        {
            IsBackground = true,
            Name = "ZOC network ETW",
        };
        thread.Start();
    }

    private void RunEtwSession(TraceEventSession session)
    {
        var startedUtc = DateTime.UtcNow;
        string? error = null;
        try
        {
            session.Source.Process();
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        OnEtwSessionEnded(session, error, DateTime.UtcNow - startedUtc);
    }

    private void OnEtwSessionEnded(TraceEventSession session, string? error, TimeSpan lived)
    {
        var restart = false;
        lock (_etwGate)
        {
            if (!ReferenceEquals(_session, session))
            {
                return;
            }

            _session = null;
            _perProcessAvailable = false;
            _perProcessError = error ?? "сессия ETW завершилась";
            _etwChain = _etwChain.ContinueWith(
                _ => DisposeSession(session),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);

            if (_etwDesiredRunning && !_etwDisposed)
            {
                if (lived > TimeSpan.FromSeconds(10))
                {
                    _etwRestartFailures = 0;
                }

                _etwRestartFailures++;
                restart = _etwRestartFailures <= 3;
            }
        }

        _journal.Warn(error is null
            ? "Мониторинг сети по процессам остановился. Перезапускаю…"
            : "Мониторинг сети по процессам остановлен: " + error);

        if (restart)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                Start();
            });
        }
    }

    private void MarkUnavailable(string message, bool persistent = false)
    {
        _etwUnavailable = persistent;
        PerProcessAvailable = false;
        PerProcessError = message;
        _journal.Warn(
            "Мониторинг сети по процессам недоступен: " + message
            + ". График скорости продолжает работать.");
    }

    private TraceEventSession CreateEtwSession(int bufferMb)
    {
        var sessionName = $"{SessionPrefix}-{Environment.ProcessId}";

        // Зависшие ETW-сессии от прошлых запусков (в том числе убитых через
        // диспетчер задач) занимают системные ресурсы. Останавливаем их.
        CleanupStaleSessions(sessionName);

        var session = new TraceEventSession(sessionName)
        {
            StopOnDispose = true,
            BufferSizeMB = bufferMb,
        };

        try
        {
            if (!session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP))
            {
                throw new InvalidOperationException("Windows не разрешила запуск ETW-сессии.");
            }

            session.Source.Kernel.TcpIpSend += data => Add(data.ProcessID, 0, data.size);
            session.Source.Kernel.TcpIpRecv += data => Add(data.ProcessID, data.size, 0);
            session.Source.Kernel.UdpIpSend += data => Add(data.ProcessID, 0, data.size);
            session.Source.Kernel.UdpIpRecv += data => Add(data.ProcessID, data.size, 0);
            session.Source.Kernel.TcpIpSendIPV6 += data => Add(data.ProcessID, 0, data.size);
            session.Source.Kernel.TcpIpRecvIPV6 += data => Add(data.ProcessID, data.size, 0);
            session.Source.Kernel.UdpIpSendIPV6 += data => Add(data.ProcessID, 0, data.size);
            session.Source.Kernel.UdpIpRecvIPV6 += data => Add(data.ProcessID, data.size, 0);
            return session;
        }
        catch (Exception)
        {
            DisposeSession(session);
            throw;
        }
    }

    private static void DisposeSession(TraceEventSession session)
    {
        try
        {
            session.StopOnDispose = true;
            session.Dispose();
        }
        catch (Exception)
        {
            // Сессия уже остановлена.
        }
    }

    private static void CleanupStaleSessions(string ownSessionName)
    {
        try
        {
            foreach (var name in TraceEventSession.GetActiveSessionNames())
            {
                if (!name.StartsWith(SessionPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.Equals(ownSessionName, StringComparison.OrdinalIgnoreCase)
                    || !IsSessionOwnerAlive(name))
                {
                    StopEtwSession(name);
                }
            }
        }
        catch (Exception)
        {
            // Список сессий недоступен — продолжаем без очистки.
        }
    }

    private static bool IsSessionOwnerAlive(string name)
    {
        if (!name.StartsWith(SessionPrefix + "-", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(name[(SessionPrefix.Length + 1)..], out var pid))
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited
                   && process.ProcessName.Equals("ZOC", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void StopEtwSession(string name)
    {
        // Сначала пробуем штатно закрыть сессию через TraceEvent.
        try
        {
            using var stale = TraceEventSession.GetActiveSession(name);
            if (stale is not null)
            {
                stale.StopOnDispose = true;
            }
        }
        catch (Exception)
        {
            // Не получилось — используем logman.
        }

        if (!IsSessionActive(name))
        {
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo("logman.exe", $"stop \"{name}\" -ets")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(startInfo);
            if (process is not null && !process.WaitForExit(4000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Процесс уже завершился.
                }
            }
        }
        catch (Exception)
        {
            // Сессия могла уже завершиться.
        }
    }

    private static bool IsSessionActive(string name)
    {
        try
        {
            return TraceEventSession.GetActiveSessionNames()
                .Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private void Add(int pid, int received, int sent)
    {
        if (pid <= 0 || received <= 0 && sent <= 0)
        {
            return;
        }

        var traffic = _traffic.GetOrAdd(pid, _ => new Traffic());
        // Монотонные миллисекунды вместо DateTime.UtcNow на каждый пакет.
        traffic.LastSeenTicks = Environment.TickCount64;
        if (received > 0)
        {
            Interlocked.Add(ref traffic.Down, received);
        }

        if (sent > 0)
        {
            Interlocked.Add(ref traffic.Up, sent);
        }
    }

    private ProcessMeta GetMeta(int pid)
    {
        lock (_metaGate)
        {
            if (_meta.TryGetValue(pid, out var cached))
            {
                return cached;
            }
        }

        var name = "PID " + pid;
        var path = string.Empty;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
            try
            {
                path = process.MainModule?.FileName ?? string.Empty;
            }
            catch (Exception)
            {
                // Путь системного процесса может быть недоступен.
            }
        }
        catch (Exception)
        {
            // Процесс уже завершился.
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            path = TryGetProcessPath(pid);
        }

        var meta = new ProcessMeta(name, path);
        lock (_metaGate)
        {
            _meta[pid] = meta;
        }

        return meta;
    }

    private static string TryGetProcessPath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size)
                ? buffer.ToString(0, size)
                : string.Empty;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(
        IntPtr process,
        uint flags,
        StringBuilder name,
        ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static (long Received, long Sent) ReadTotalBytes()
    {
        long received = 0;
        long sent = 0;
        var seenMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up
                    || network.NetworkInterfaceType is NetworkInterfaceType.Loopback
                        or NetworkInterfaceType.Tunnel
                    || IsServiceInterface(network)
                    || IsFilterInterface(network))
                {
                    continue;
                }

                try
                {
                    // Windows отдаёт в GetAllNetworkInterfaces ещё и WFP/QoS-фильтры,
                    // у которых те же счётчики, что и у физического адаптера.
                    // Считаем каждый MAC только один раз, иначе скорость
                    // умножается на число фильтров.
                    var mac = network.GetPhysicalAddress().ToString();
                    if (mac.Length > 0 && !seenMacs.Add(mac))
                    {
                        continue;
                    }

                    var stats = network.GetIPStatistics();
                    received += stats.BytesReceived;
                    sent += stats.BytesSent;
                }
                catch (Exception)
                {
                    // Интерфейс мог отключиться.
                }
            }
        }
        catch (Exception)
        {
            // Сетевые интерфейсы недоступны.
        }

        return (received, sent);
    }

    private static bool IsServiceInterface(NetworkInterface network)
    {
        var name = network.Name;
        return name.Contains("WARP", StringComparison.OrdinalIgnoreCase)
               || name.Contains("Cloudflare", StringComparison.OrdinalIgnoreCase)
               || name.Contains("Teredo", StringComparison.OrdinalIgnoreCase)
               || name.Contains("isatap", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFilterInterface(NetworkInterface network)
    {
        var text = network.Name + " " + network.Description;
        return text.Contains("WFP", StringComparison.OrdinalIgnoreCase)
               || text.Contains("QoS", StringComparison.OrdinalIgnoreCase)
               || text.Contains("Filter", StringComparison.OrdinalIgnoreCase)
               || text.Contains("LightWeight", StringComparison.OrdinalIgnoreCase)
               || text.Contains("Packet Scheduler", StringComparison.OrdinalIgnoreCase)
               || text.Contains("Native MAC Layer", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        lock (_etwGate)
        {
            _etwDisposed = true;
        }

        Stop();
    }

    /// <summary>
    /// Останавливает ETW и ждёт завершения фоновой очистки с ограниченным
    /// таймаутом, чтобы при выходе не оставить активную сессию.
    /// </summary>
    public async Task DisposeAsync()
    {
        lock (_etwGate)
        {
            _etwDisposed = true;
        }

        Stop();
        Task chain;
        lock (_etwGate)
        {
            chain = _etwChain;
        }

        try
        {
            await Task.WhenAny(chain, Task.Delay(TimeSpan.FromMilliseconds(1800)))
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ошибка очистки не должна мешать завершению приложения.
        }
    }

    private sealed class Traffic
    {
        public long Down;
        public long Up;
        public long LastSeenTicks;
    }

    private sealed record ProcessMeta(string Name, string Path);
}
