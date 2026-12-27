using System;
using System.Diagnostics;

namespace Zoc.Installer;

/// <summary>
/// Запуск встроенного установщика с повышением прав. В тестовых сборках
/// (переменная окружения ZOC_SETUP_TEST_NO_ELEVATE=1) повышение можно отключить,
/// чтобы проверять сценарий без запроса UAC.
/// </summary>
internal static class InnerSetupRunner
{
    public static bool SkipElevationForTests =>
        string.Equals(
            Environment.GetEnvironmentVariable("ZOC_SETUP_TEST_NO_ELEVATE"),
            "1",
            StringComparison.Ordinal);

    public static Process? Start(string innerSetupPath, string arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = innerSetupPath,
            Arguments = arguments,
            UseShellExecute = true,
            WorkingDirectory = workingDirectory,
        };

        if (!SkipElevationForTests)
        {
            startInfo.Verb = "runas";
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        }

        return Process.Start(startInfo);
    }
}
