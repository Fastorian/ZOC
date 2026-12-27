using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Zoc.Core;

public sealed record CleanupLocationScan(string Name, string Path, bool Exists, long Bytes, int Files);

public sealed record CleanupScan(
    string Key,
    long Bytes,
    int Files,
    IReadOnlyList<CleanupLocationScan> Locations);

public sealed record CleanupRunResult(
    string Key,
    long FreedBytes,
    int RemovedFiles,
    int SkippedObjects,
    IReadOnlyList<string> Notes,
    bool RequiresReboot = false);

/// <summary>
/// Безопасная очистка временных файлов Windows, остатков установщиков видеодрайверов,
/// кэша обновлений, корзины и отчётов об ошибках. Ссылки и точки монтирования не обходятся,
/// занятые файлы пропускаются.
/// </summary>
public static class SystemCleanupService
{
    public const string TempKey = "temp";
    public const string DriversKey = "drivers";
    public const string WindowsUpdateCacheKey = "wu-cache";
    public const string RecycleBinKey = "recycle";
    public const string ErrorReportsKey = "wer";

    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;

    private sealed record CleanupRoot(
        string Name,
        string[] Paths,
        bool DeleteRoots,
        bool ProtectDotNetAtRoot);

    public static Task<CleanupScan> ScanAsync(string key, CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanCore(key, cancellationToken), cancellationToken);

    public static async Task<CleanupRunResult> CleanAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(key, RecycleBinKey, StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() => CleanRecycleBin(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.Equals(key, WindowsUpdateCacheKey, StringComparison.OrdinalIgnoreCase))
        {
            return await CleanWindowsUpdateCacheAsync(cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() => CleanDirectories(key, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private static CleanupScan ScanCore(string key, CancellationToken cancellationToken)
    {
        if (string.Equals(key, RecycleBinKey, StringComparison.OrdinalIgnoreCase))
        {
            return ScanRecycleBin(cancellationToken);
        }

        var roots = BuildRoots(key);
        long totalBytes = 0;
        var totalFiles = 0;
        var locations = new List<CleanupLocationScan>();

        foreach (var spec in roots)
        {
            long bytes = 0;
            var files = 0;
            var exists = false;

            foreach (var path in spec.Paths
                         .Where(path => !string.IsNullOrWhiteSpace(path))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(path))
                {
                    continue;
                }

                exists = true;
                ScanDirectory(path, spec.ProtectDotNetAtRoot, isRoot: true, cancellationToken, ref bytes, ref files);
            }

            locations.Add(new CleanupLocationScan(
                spec.Name,
                string.Join("; ", spec.Paths),
                exists,
                bytes,
                files));
            totalBytes += bytes;
            totalFiles += files;
        }

        return new CleanupScan(key, totalBytes, totalFiles, locations);
    }

    private static CleanupRunResult CleanDirectories(string key, CancellationToken cancellationToken)
    {
        var roots = BuildRoots(key);
        long freedBytes = 0;
        var removedFiles = 0;
        var skippedObjects = 0;
        var notes = new List<string>();

        foreach (var spec in roots)
        {
            foreach (var path in spec.Paths
                         .Where(path => !string.IsNullOrWhiteSpace(path))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(path))
                {
                    continue;
                }

                var rootInfo = new DirectoryInfo(path);
                if (IsReparsePoint(rootInfo))
                {
                    skippedObjects++;
                    continue;
                }

                CleanDirectory(
                    path,
                    spec.DeleteRoots,
                    spec.ProtectDotNetAtRoot,
                    isRoot: true,
                    cancellationToken,
                    ref freedBytes,
                    ref removedFiles,
                    ref skippedObjects,
                    notes);
            }
        }

        return new CleanupRunResult(key, freedBytes, removedFiles, skippedObjects, notes);
    }

    private static List<CleanupRoot> BuildRoots(string key)
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        switch (key.ToLowerInvariant())
        {
            case TempKey:
            {
                var roots = new List<CleanupRoot>
                {
                    new(
                        "Temp пользователя",
                        [Path.GetTempPath()],
                        DeleteRoots: false,
                        ProtectDotNetAtRoot: true),
                    new(
                        "Temp Windows",
                        [Path.Combine(windowsDir, "Temp")],
                        DeleteRoots: false,
                        ProtectDotNetAtRoot: false),
                };
                return roots;
            }

            case DriversKey:
                return
                [
                    new(
                        "AMD",
                        [Path.Combine(systemDrive, "AMD")],
                        DeleteRoots: true,
                        ProtectDotNetAtRoot: false),
                    new(
                        "Intel",
                        [Path.Combine(systemDrive, "Intel")],
                        DeleteRoots: true,
                        ProtectDotNetAtRoot: false),
                    new(
                        "NVIDIA",
                        [
                            Path.Combine(systemDrive, "NVIDIA"),
                            Path.Combine(programData, "NVIDIA Corporation", "Downloader"),
                        ],
                        DeleteRoots: true,
                        ProtectDotNetAtRoot: false),
                ];

            case WindowsUpdateCacheKey:
                return
                [
                    new(
                        "Пакеты обновлений",
                        [Path.Combine(windowsDir, "SoftwareDistribution", "Download")],
                        DeleteRoots: false,
                        ProtectDotNetAtRoot: false),
                ];

            case ErrorReportsKey:
                return
                [
                    new(
                        "Системные отчёты",
                        [
                            Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"),
                            Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"),
                            Path.Combine(programData, "Microsoft", "Windows", "WER", "Temp"),
                        ],
                        DeleteRoots: false,
                        ProtectDotNetAtRoot: false),
                    new(
                        "Дампы и отчёты пользователя",
                        [
                            Path.Combine(localAppData, "CrashDumps"),
                            Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"),
                            Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"),
                        ],
                        DeleteRoots: false,
                        ProtectDotNetAtRoot: false),
                ];

            default:
                throw new ArgumentException("Неизвестная категория очистки: " + key, nameof(key));
        }
    }

    private static void ScanDirectory(
        string directory,
        bool protectDotNetAtRoot,
        bool isRoot,
        CancellationToken cancellationToken,
        ref long bytes,
        ref int files)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = SafeEntries(directory);
        foreach (var entry in entries)
        {
            if (IsReparsePoint(entry))
            {
                continue;
            }

            if (entry is DirectoryInfo childDirectory)
            {
                if (protectDotNetAtRoot && isRoot
                    && childDirectory.Name.Equals(".net", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ScanDirectory(childDirectory.FullName, protectDotNetAtRoot, isRoot: false, cancellationToken, ref bytes, ref files);
            }
            else if (entry is FileInfo file)
            {
                try
                {
                    bytes += file.Length;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Файл исчез или недоступен — пропускаем.
                }
            }
        }
    }

    private static void CleanDirectory(
        string directory,
        bool deleteRoot,
        bool protectDotNetAtRoot,
        bool isRoot,
        CancellationToken cancellationToken,
        ref long freedBytes,
        ref int removedFiles,
        ref int skippedObjects,
        List<string> notes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = SafeEntries(directory);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(entry))
            {
                // Не трогаем ссылки, junction-папки и точки монтирования.
                skippedObjects++;
                continue;
            }

            if (entry is DirectoryInfo childDirectory)
            {
                if (protectDotNetAtRoot && isRoot
                    && childDirectory.Name.Equals(".net", StringComparison.OrdinalIgnoreCase))
                {
                    skippedObjects++;
                    var note = "Служебный кэш .NET в папке Temp не тронут: его используют запущенные программы.";
                    if (!notes.Contains(note, StringComparer.Ordinal))
                    {
                        notes.Add(note);
                    }

                    continue;
                }

                CleanDirectory(
                    childDirectory.FullName,
                    deleteRoot: true,
                    protectDotNetAtRoot: false,
                    isRoot: false,
                    cancellationToken,
                    ref freedBytes,
                    ref removedFiles,
                    ref skippedObjects,
                    notes);
            }
            else if (entry is FileInfo file)
            {
                TryDeleteFile(file, ref freedBytes, ref removedFiles, ref skippedObjects);
            }
        }

        if (deleteRoot)
        {
            TryDeleteDirectory(directory);
        }
    }

    private static void TryDeleteFile(
        FileInfo file,
        ref long freedBytes,
        ref int removedFiles,
        ref int skippedObjects)
    {
        try
        {
            var length = file.Length;
            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
            {
                file.Attributes &= ~FileAttributes.ReadOnly;
            }

            file.Delete();
            freedBytes += length;
            removedFiles++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            skippedObjects++;
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Папка не пуста (остались занятые файлы) или уже удалена.
        }
    }

    private static FileSystemInfo[] SafeEntries(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFileSystemInfos().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return Array.Empty<FileSystemInfo>();
        }
    }

    private static bool IsReparsePoint(FileSystemInfo info)
    {
        try
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не удалось прочитать атрибуты — безопаснее пропустить объект.
            return true;
        }
    }

    private static CleanupScan ScanRecycleBin(CancellationToken cancellationToken)
    {
        long totalBytes = 0;
        var totalFiles = 0;
        var locations = new List<CleanupLocationScan>();

        foreach (var (name, path) in GetRecycleBinRoots())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exists = Directory.Exists(path);
            long bytes = 0;
            var files = 0;
            if (exists)
            {
                ScanDirectory(path, protectDotNetAtRoot: false, isRoot: true, cancellationToken, ref bytes, ref files);
            }

            locations.Add(new CleanupLocationScan(name, path, exists, bytes, files));
            totalBytes += bytes;
            totalFiles += files;
        }

        return new CleanupScan(RecycleBinKey, totalBytes, totalFiles, locations);
    }

    private static CleanupRunResult CleanRecycleBin(CancellationToken cancellationToken)
    {
        var before = ScanRecycleBin(cancellationToken);
        if (before.Files == 0)
        {
            return new CleanupRunResult(RecycleBinKey, 0, 0, 0, Array.Empty<string>());
        }

        var result = SHEmptyRecycleBin(
            IntPtr.Zero,
            null,
            SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);
        if (result < 0)
        {
            throw new InvalidOperationException($"Не удалось очистить корзину (код 0x{result:X8}).");
        }

        var after = ScanRecycleBin(cancellationToken);
        var freed = Math.Max(0, before.Bytes - after.Bytes);
        var removed = Math.Max(0, before.Files - after.Files);
        return new CleanupRunResult(RecycleBinKey, freed, removed, after.Files, Array.Empty<string>());
    }

    private static List<(string Name, string Path)> GetRecycleBinRoots()
    {
        var roots = new List<(string Name, string Path)>();
        var sid = GetCurrentUserSid();
        if (sid.Length == 0)
        {
            return roots;
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    {
                        continue;
                    }

                    var root = drive.RootDirectory.FullName;
                    var path = Path.Combine(root, "$Recycle.Bin", sid);
                    var letter = drive.Name.TrimEnd('\\');
                    roots.Add(($"Диск {letter}", path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Недоступный диск пропускаем.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Список дисков недоступен — корзина останется пустой.
        }

        return roots;
    }

    private static string GetCurrentUserSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static async Task<CleanupRunResult> CleanWindowsUpdateCacheAsync(CancellationToken cancellationToken)
    {
        // Кэш обновлений обычно занят службами wuauserv и BITS: временно останавливаем их
        // и запускаем обратно только те, что работали до очистки.
        var wasRunning = new List<string>();
        foreach (var service in new[] { "wuauserv", "bits" })
        {
            try
            {
                var info = await WinService.QueryAsync(service, cancellationToken).ConfigureAwait(false);
                if (!info.Installed || !info.Running)
                {
                    continue;
                }

                await ProcessRunner
                    .RunAsync("sc.exe", ["stop", service], 12, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                await WinService
                    .WaitStateAsync(service, ["STOPPED"], 6, cancellationToken)
                    .ConfigureAwait(false);
                wasRunning.Add(service);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Служба уже остановлена или не управляется — очистка всё равно попробует удалить доступные файлы.
            }
        }

        if (wasRunning.Count > 0)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        var cleanup = await Task.Run(() => CleanDirectories(WindowsUpdateCacheKey, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        foreach (var service in wasRunning)
        {
            try
            {
                var startType = await WinService.StartTypeAsync(service, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(startType, "DISABLED", StringComparison.OrdinalIgnoreCase))
                {
                    await ProcessRunner
                        .RunAsync("sc.exe", ["start", service], 10, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Если служба не запустилась сразу, Windows поднимет её по мере необходимости.
            }
        }

        return cleanup;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
