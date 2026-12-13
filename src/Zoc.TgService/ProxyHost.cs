using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Zoc.TgService;

internal sealed class ServiceConfig
{
    public string Helper { get; init; } = string.Empty;
    public string WorkingDirectory { get; init; } = string.Empty;
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();
    public string LogFile { get; init; } = string.Empty;

    public static ServiceConfig Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var root = document.RootElement;
        var helper = root.TryGetProperty("helper", out var helperElement)
            ? helperElement.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(helper) || !File.Exists(helper))
        {
            throw new FileNotFoundException("Helper executable not found.", helper);
        }

        var workingDirectory = root.TryGetProperty("workingDirectory", out var workElement)
            ? workElement.GetString() ?? string.Empty
            : Path.GetDirectoryName(helper) ?? string.Empty;
        var arguments = new List<string>();
        if (root.TryGetProperty("arguments", out var argsElement)
            && argsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in argsElement.EnumerateArray())
            {
                var value = item.GetString();
                if (value is not null)
                {
                    arguments.Add(value);
                }
            }
        }

        var logFile = root.TryGetProperty("logFile", out var logElement)
            ? logElement.GetString() ?? string.Empty
            : string.Empty;
        return new ServiceConfig
        {
            Helper = helper,
            WorkingDirectory = workingDirectory,
            Arguments = arguments,
            LogFile = logFile,
        };
    }
}

/// <summary>Запускает tg-ws-proxy, следит за ним и перезапускает при падении.</summary>
internal sealed class ProxyHost
{
    private readonly ServiceConfig _config;
    private readonly object _gate = new();
    private readonly object _logGate = new();
    private Process? _child;
    private StreamWriter? _log;
    private long _logBytes;
    private volatile bool _stopping;

    public ProxyHost(ServiceConfig config)
    {
        _config = config;
    }

    public void Run(CancellationToken cancellationToken)
    {
        OpenLog();
        try
        {
            while (!_stopping && !cancellationToken.IsCancellationRequested)
            {
                var process = StartChild();
                if (_stopping)
                {
                    break;
                }

                if (process is null)
                {
                    Wait(cancellationToken, TimeSpan.FromSeconds(5));
                    continue;
                }

                WriteLog($"Started helper PID {process.Id}.");
                while (!process.HasExited)
                {
                    if (cancellationToken.WaitHandle.WaitOne(1000))
                    {
                        break;
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                WriteLog($"Helper exited with code {SafeExitCode(process)}. Restarting in 5 seconds.");
                Wait(cancellationToken, TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            StopChild();
            CloseLog();
        }
    }

    public void Stop()
    {
        _stopping = true;
        StopChild();
    }

    private Process? StartChild()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _config.Helper,
                WorkingDirectory = _config.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            foreach (var argument in _config.Arguments)
            {
                psi.ArgumentList.Add(argument);
            }

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => WriteLog(e.Data);
            process.ErrorDataReceived += (_, e) => WriteLog(e.Data);
            if (!process.Start())
            {
                process.Dispose();
                return null;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            lock (_gate)
            {
                if (_stopping)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception)
                    {
                        // Процесс уже завершился.
                    }

                    process.Dispose();
                    return null;
                }

                _child = process;
            }

            return process;
        }
        catch (Exception ex)
        {
            WriteLog("Failed to start helper: " + ex.Message);
            return null;
        }
    }

    private void StopChild()
    {
        Process? process;
        lock (_gate)
        {
            process = _child;
            _child = null;
        }

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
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

    private static void Wait(CancellationToken cancellationToken, TimeSpan delay)
    {
        try
        {
            Task.Delay(delay, cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Остановка службы.
        }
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

    private void OpenLog()
    {
        if (string.IsNullOrWhiteSpace(_config.LogFile))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(_config.LogFile);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _log = new StreamWriter(
                new FileStream(_config.LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            try
            {
                _logBytes = new FileInfo(_config.LogFile).Length;
            }
            catch (Exception)
            {
                _logBytes = 0;
            }
        }
        catch (Exception)
        {
            _log = null;
        }
    }

    private void WriteLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        try
        {
            lock (_logGate)
            {
                if (_log is not null)
                {
                    var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}";
                    _log.WriteLine(text);
                    _logBytes += text.Length + Environment.NewLine.Length;
                    if (_logBytes > 5 * 1024 * 1024)
                    {
                        _log.Dispose();
                        _log = null;
                        try
                        {
                            File.Move(_config.LogFile, _config.LogFile + ".1", overwrite: true);
                        }
                        catch (Exception)
                        {
                            // Keep logging even if rotation cannot move the old file.
                        }

                        OpenLog();
                    }
                }
            }
        }
        catch (Exception)
        {
            // Лог не должен ронять службу.
        }
    }

    private void CloseLog()
    {
        lock (_logGate)
        {
            try
            {
                _log?.Dispose();
            }
            catch (Exception)
            {
                // Поток уже закрыт.
            }
            finally
            {
                _log = null;
                _logBytes = 0;
            }
        }
    }
}
