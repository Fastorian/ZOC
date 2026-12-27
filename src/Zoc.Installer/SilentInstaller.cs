using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Zoc.Installer;

/// <summary>
/// Тихий режим оболочки. Используется автообновлением ZOC:
/// /VERYSILENT /SUPPRESSMSGBOXES /NORESTART. Окно не создаётся,
/// аргументы передаются встроенному установщику без изменений.
/// </summary>
internal static class SilentInstaller
{
    public static bool IsSilent(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            if (arg.StartsWith("/VERYSILENT", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("-VERYSILENT", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("/SILENT", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("-SILENT", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static int Run(string[] args)
    {
        string? tempDirectory = null;
        try
        {
            var innerSetup = InstallerPayload.ExtractToTemp(out tempDirectory);
            var logPath = Path.Combine(
                Path.GetTempPath(),
                $"ZOC-Setup-silent-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
            var forwarded = BuildArguments(args, logPath);

            using var process = InnerSetupRunner.Start(innerSetup, forwarded, tempDirectory)
                ?? throw new InvalidOperationException("Не удалось запустить встроенный установщик ZOC.");
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception ex)
        {
            WriteFailureLog(ex);
            return ex.NativeErrorCode != 0 ? ex.NativeErrorCode : 1;
        }
        catch (Exception ex)
        {
            WriteFailureLog(ex);
            return 1;
        }
        finally
        {
            InstallerPayload.TryDeleteDirectory(tempDirectory);
        }
    }

    private static string BuildArguments(IReadOnlyList<string> args, string logPath)
    {
        var forwarded = new List<string>(args.Count + 1);
        var hasLog = false;
        foreach (var arg in args)
        {
            forwarded.Add(InstallerPayload.QuoteIfNeeded(arg));
            if (arg.StartsWith("/LOG", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("-LOG", StringComparison.OrdinalIgnoreCase))
            {
                hasLog = true;
            }
        }

        if (!hasLog)
        {
            forwarded.Add("/LOG=" + InstallerPayload.Quote(logPath));
        }

        return string.Join(" ", forwarded);
    }

    private static void WriteFailureLog(Exception exception)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ZOC-Setup-silent-error.log");
            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception.GetType().Name} (0x{exception.HResult:X8}): {exception.Message}{Environment.NewLine}";
            File.AppendAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception)
        {
            // Тихий режим не должен показывать ошибки или падать из-за журнала.
        }
    }
}
