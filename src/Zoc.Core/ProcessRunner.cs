using System.Diagnostics;
using System.Text;

namespace Zoc.Core;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public string Output => (StdOut + Environment.NewLine + StdErr).Trim();
}

/// <summary>
/// Запуск внешних программ (netsh, sc, winws, warp-cli) без окна консоли.
/// </summary>
public static class ProcessRunner
{
    private static readonly Encoding OemEncoding = CreateOemEncoding();

    private static Encoding CreateOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(866);
        }
        catch (Exception)
        {
            return Encoding.UTF8;
        }
    }

    public static Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string>? arguments = null,
        int timeoutSeconds = 30,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default,
        Encoding? encoding = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding ?? OemEncoding,
            StandardErrorEncoding = encoding ?? OemEncoding,
            WorkingDirectory = workingDirectory ?? AppPaths.AppDir,
        };

        if (arguments is not null)
        {
            foreach (var argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }
        }

        return RunAsync(psi, timeoutSeconds, cancellationToken);
    }

    public static Task<ProcessResult> RunAsync(
        ProcessStartInfo psi,
        int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        // Process.Start синхронен и может занять десятки миллисекунд
        // (powershell/sc/reg). Уводим весь запуск с UI-потока.
        return Task.Run(
            () => RunCoreAsync(psi, timeoutSeconds, cancellationToken),
            CancellationToken.None);
    }

    private static async Task<ProcessResult> RunCoreAsync(
        ProcessStartInfo psi,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderr.AppendLine(e.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, string.Empty, ex.Message, false);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd(), false);
        }
        catch (OperationCanceledException)
        {
            var timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Процесс уже завершился.
            }

            if (!timedOut)
            {
                // Отмена пользователя должна останавливать всю операцию,
                // а не выглядеть как обычная ошибка команды.
                throw;
            }

            return new ProcessResult(-1, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd(), true);
        }
    }

    public static bool IsProcessRunning(string processName)
    {
        try
        {
            var processes = Process.GetProcessesByName(processName);
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception)
        {
            return false;
        }
    }
}
