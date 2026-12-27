using Microsoft.Win32;

namespace Zoc.Core;

/// <summary>
/// Пути приложения. Повторяет поведение python-версии:
/// если рядом с exe писать нельзя — данные уходят в %LOCALAPPDATA%\ZapretControl.
/// </summary>
public static class AppPaths
{
    public static string AppDir { get; }

    public static string WritableRoot { get; }

    public static string DataDir => Path.Combine(WritableRoot, "data");
    public static string LogsDir => Path.Combine(DataDir, "logs");
    public static string ResultsDir => Path.Combine(DataDir, "results");
    public static string BackgroundsDir => Path.Combine(DataDir, "backgrounds");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string AppLogFile => Path.Combine(LogsDir, "app.log");
    public static string ManagedZapretDir => Path.Combine(WritableRoot, "zapret-discord-youtube");

    /// <summary>Файл с тегом версии, установленной через ZOC (service.bat не всегда обновляют).</summary>
    public const string ZapretVersionMarker = ".zoc-version";

    public static string DefaultZapretDir { get; } =
        Environment.GetEnvironmentVariable("ZOC_ZAPRET_DIR") ?? string.Empty;

    static AppPaths()
    {
        AppDir = TrimSeparator(AppContext.BaseDirectory);

        var programFiles = TrimSeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        var programFilesX86 = TrimSeparator(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var inProgramFiles = (programFiles.Length > 0
                              && AppDir.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                             || (programFilesX86.Length > 0
                                 && AppDir.StartsWith(programFilesX86 + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        if (!inProgramFiles && IsWritable(AppDir))
        {
            WritableRoot = AppDir;
        }
        else
        {
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA")
                        ?? Environment.GetEnvironmentVariable("APPDATA")
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var candidate = Path.Combine(local, "ZapretControl");
            try
            {
                Directory.CreateDirectory(candidate);
                WritableRoot = candidate;
            }
            catch (IOException)
            {
                WritableRoot = AppDir;
            }
            catch (UnauthorizedAccessException)
            {
                WritableRoot = AppDir;
            }
        }
    }

    private static string TrimSeparator(string value) =>
        Path.TrimEndingDirectorySeparator(value);

    private static bool IsWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".zoc-write-test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(ResultsDir);
        Directory.CreateDirectory(BackgroundsDir);
    }

    /// <summary>
    /// Ограничивает доступ к папке data текущим пользователем, SYSTEM и администраторами.
    /// Выполняется один раз, ошибки не критичны.
    /// </summary>
    public static void RestrictDataPermissions()
    {
        try
        {
            if (!Directory.Exists(DataDir))
            {
                return;
            }

            var marker = Path.Combine(DataDir, ".zoc-secured");
            if (File.Exists(marker))
            {
                return;
            }

            var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(userSid))
            {
                return;
            }

            var result = ProcessRunner.RunAsync(
                    "icacls",
                    [
                        DataDir,
                        "/inheritance:r",
                        "/grant:r",
                        $"*{userSid}:(OI)(CI)F",
                        "*S-1-5-18:(OI)(CI)F",
                        "*S-1-5-32-544:(OI)(CI)F",
                    ],
                    20)
                .GetAwaiter()
                .GetResult();

            if (result.ExitCode == 0)
            {
                File.WriteAllText(marker, string.Empty);
            }
        }
        catch (Exception)
        {
            // Права на папку — дополнительная защита, не блокируем запуск.
        }
    }

    public static bool IsZapretDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return (File.Exists(Path.Combine(path, "bin", "winws.exe"))
                    || File.Exists(Path.Combine(path, "bin", "winws2.exe")))
                   && File.Exists(Path.Combine(path, "service.bat"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Ищет распакованный zapret-discord-youtube рядом с программой и на рабочем столе.</summary>
    public static string? DetectZapretDir()
    {
        var candidates = new List<string>();

        if (Directory.Exists(DefaultZapretDir))
        {
            candidates.Add(DefaultZapretDir);
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AppDir,
            Path.GetDirectoryName(AppDir) ?? AppDir,
            WritableRoot,
            Path.GetDirectoryName(WritableRoot) ?? WritableRoot,
            desktop,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive", "Desktop"),
        };

        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            try
            {
                foreach (var child in Directory.EnumerateDirectories(root))
                {
                    if (Path.GetFileName(child).StartsWith("zapret-discord-youtube", StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add(child);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Папка недоступна — пропускаем.
            }
        }

        var valid = candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(IsZapretDir)
            .Select(Path.GetFullPath)
            .ToList();

        if (valid.Count == 0)
        {
            return null;
        }

        return valid
            .OrderByDescending(p => SafeMtime(p))
            .First();
    }

    private static DateTime SafeMtime(string path)
    {
        try
        {
            return Directory.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>Папка zapret, из которой установлена служба Windows «zapret».</summary>
    public static string? DetectServiceZapretDir()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"System\CurrentControlSet\Services\zapret", writable: false);
            if (key?.GetValue("ImagePath") is not string image || image.Length == 0)
            {
                return null;
            }

            var index = image.IndexOf(@"\bin\", StringComparison.OrdinalIgnoreCase);
            if (index <= 0)
            {
                return null;
            }

            var root = image[..index].Trim('"');
            return IsZapretDir(root) ? Path.GetFullPath(root) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Имя стратегии, записанное службой zapret в реестр.</summary>
    public static string? DetectInstalledStrategyName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"System\CurrentControlSet\Services\zapret", writable: false);
            return (key?.GetValue("zapret-discord-youtube") as string)?.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool HasStrategy(string zapretRoot, string strategyName) =>
        !string.IsNullOrWhiteSpace(strategyName)
        && File.Exists(Path.Combine(zapretRoot, strategyName + ".bat"));

    public static void OpenInExplorer(string path)    {
        try
        {
            if (Directory.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true,
                });
            }
            else
            {
                var parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{parent}\"",
                        UseShellExecute = true,
                    });
                }
            }
        }
        catch
        {
            // Открытие проводника — вспомогательное действие.
        }
    }
}
