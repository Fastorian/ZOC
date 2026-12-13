using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Downloads and installs the optional converter tools. FFmpeg and Pandoc are unpacked as portable
/// builds into the app's tools folder (no administrator rights, no winget user-scope conflicts);
/// LibreOffice is installed machine-wide through winget with a hidden, non-interactive window and
/// falls back to a signed MSI when winget cannot do it.
/// </summary>
public static class ConverterInstaller
{
    private static readonly HttpClient Http = CreateClient(TimeSpan.FromMinutes(25));
    private static readonly HttpClient MetadataHttp = CreateClient(TimeSpan.FromSeconds(20));
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    public static string ToolFolder(ConverterTool tool) => Path.Combine(
        ConverterToolLocator.DownloadFolder,
        tool switch
        {
            ConverterTool.Ffmpeg => "ffmpeg",
            ConverterTool.Pandoc => "pandoc",
            ConverterTool.Qpdf => "qpdf",
            _ => "libreoffice",
        });

    public static async Task InstallAsync(
        ConverterTool tool,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        await InstallGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = ConverterToolLocator.Shared.Find(tool);
            if (current is not null)
            {
                progress?.Report($"{ConverterToolLocator.DisplayName(tool)}: уже установлен");
                return;
            }

            switch (tool)
            {
                case ConverterTool.Ffmpeg:
                    try
                    {
                        await InstallPortableAsync(
                            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
                            "FFmpeg",
                            "ffmpeg.exe",
                            ToolFolder(tool),
                            copyDataFolders: false,
                            progress,
                            cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        progress?.Report("FFmpeg: запасной источник…");
                        await InstallPortableAsync(
                            "https://github.com/BtbN/FFmpeg-Builds/releases/latest/download/ffmpeg-master-latest-win64-gpl.zip",
                            "FFmpeg",
                            "ffmpeg.exe",
                            ToolFolder(tool),
                            copyDataFolders: false,
                            progress,
                            cancellationToken);
                    }
                    break;
                case ConverterTool.Pandoc:
                    var url = await FindPandocUrlAsync(cancellationToken).ConfigureAwait(false);
                    await InstallPortableAsync(
                        url,
                        "Pandoc",
                        "pandoc.exe",
                        ToolFolder(tool),
                        copyDataFolders: true,
                        progress,
                        cancellationToken);
                    break;
                case ConverterTool.LibreOffice:
                    await InstallLibreOfficeAsync(progress, cancellationToken).ConfigureAwait(false);
                    break;
                case ConverterTool.Qpdf:
                    await InstallQpdfAsync(progress, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(tool));
            }

            ConverterToolLocator.Shared.Refresh();
        }
        finally
        {
            InstallGate.Release();
        }
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0 (+https://github.com)");
        return client;
    }

    private static async Task InstallPortableAsync(
        string url,
        string label,
        string executableName,
        string targetFolder,
        bool copyDataFolders,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ZOC", "tools-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        var archive = Path.Combine(tempRoot, "archive.zip");
        var extracted = Path.Combine(tempRoot, "unpacked");
        try
        {
            progress?.Report($"{label}: скачивание…");
            await DownloadAsync(url, archive, label, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report($"{label}: распаковка…");
            await Task.Run(
                () => ZipFile.ExtractToDirectory(archive, extracted, overwriteFiles: true),
                cancellationToken).ConfigureAwait(false);

            var executable = Directory
                .EnumerateFiles(extracted, executableName, SearchOption.AllDirectories)
                .FirstOrDefault();
            if (executable is null)
            {
                throw new InvalidOperationException(
                    $"В архиве не найден {executableName}.");
            }

            progress?.Report($"{label}: установка…");
            var sourceFolder = Path.GetDirectoryName(executable)!;
            await Task.Run(
                () => CopyPortableFiles(sourceFolder, targetFolder, executableName, copyDataFolders),
                cancellationToken).ConfigureAwait(false);

            progress?.Report($"{label}: готово");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (Exception)
            {
                // Temporary files will be cleaned by Windows later.
            }
        }
    }

    private static void CopyPortableFiles(
        string sourceFolder,
        string targetFolder,
        string executableName,
        bool copyDataFolders)
    {
        var staging = targetFolder + ".new";
        try
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            Directory.CreateDirectory(staging);
            foreach (var file in Directory.EnumerateFiles(sourceFolder))
            {
                var name = Path.GetFileName(file);
                var wanted = name.Equals(executableName, StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                             || name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase);
                if (wanted)
                {
                    File.Copy(file, Path.Combine(staging, name), overwrite: true);
                }
            }

            if (copyDataFolders)
            {
                foreach (var directory in Directory.EnumerateDirectories(sourceFolder))
                {
                    CopyDirectory(directory, Path.Combine(staging, Path.GetFileName(directory)));
                }
            }

            if (Directory.Exists(targetFolder))
            {
                var backup = targetFolder + ".old-" + Guid.NewGuid().ToString("N")[..6];
                try
                {
                    Directory.Move(targetFolder, backup);
                    Directory.Move(staging, targetFolder);
                    try
                    {
                        Directory.Delete(backup, recursive: true);
                    }
                    catch (Exception)
                    {
                        // The previous version is locked; leave it for cleanup later.
                    }
                }
                catch (IOException)
                {
                    // The current tool is running and cannot be moved: copy over it instead.
                    if (!Directory.Exists(targetFolder))
                    {
                        Directory.CreateDirectory(targetFolder);
                    }

                    CopyDirectory(staging, targetFolder);
                    Directory.Delete(staging, recursive: true);
                }
                catch (UnauthorizedAccessException)
                {
                    if (!Directory.Exists(targetFolder))
                    {
                        Directory.CreateDirectory(targetFolder);
                    }

                    CopyDirectory(staging, targetFolder);
                    Directory.Delete(staging, recursive: true);
                }
            }
            else
            {
                Directory.Move(staging, targetFolder);
            }
        }
        catch (Exception)
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (Exception)
            {
                // Best effort cleanup.
            }

            throw;
        }
    }

    private static async Task DownloadAsync(
        string url,
        string destination,
        string label,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await Http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        if (total is > 0)
        {
            EnsureFreeSpace(Path.GetDirectoryName(destination), total.Value * 3);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using var source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var target = new FileStream(
            destination,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);

        var buffer = new byte[81920];
        long received = 0;
        var lastPercent = -1;
        var nextReport = 0L;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            if (total is > 0)
            {
                var percent = (int)(received * 100 / total.Value);
                if (percent >= lastPercent + 2 || percent == 100)
                {
                    lastPercent = percent;
                    progress?.Report($"{label}: {percent} %");
                }
            }
            else if (received >= nextReport)
            {
                nextReport = received + 5 * 1024 * 1024;
                progress?.Report($"{label}: {FormatSize(received)}");
            }
        }

        if (total is > 0 && received != total.Value)
        {
            throw new IOException(
                $"{label}: файл скачан не полностью ({FormatSize(received)} из {FormatSize(total.Value)}).");
        }
    }

    private static async Task<string> FindPandocUrlAsync(CancellationToken cancellationToken)
    {
        try
        {
            var json = await MetadataHttp
                .GetStringAsync("https://api.github.com/repos/jgm/pandoc/releases/latest", cancellationToken)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("tag_name", out var tagElement))
            {
                var tag = tagElement.GetString();
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    var version = tag.TrimStart('v');
                    return $"https://github.com/jgm/pandoc/releases/download/{tag}/pandoc-{version}-windows-x86_64.zip";
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Metadata HTTP timeout: use the known build.
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            // Fall back to a known portable build below.
        }

        return "https://github.com/jgm/pandoc/releases/download/3.7.0.2/pandoc-3.7.0.2-windows-x86_64.zip";
    }

    private static async Task InstallQpdfAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var url = await FindQpdfUrlAsync(cancellationToken).ConfigureAwait(false);
        await InstallPortableAsync(
            url,
            "QPDF",
            "qpdf.exe",
            ToolFolder(ConverterTool.Qpdf),
            copyDataFolders: false,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> FindQpdfUrlAsync(CancellationToken cancellationToken)
    {
        try
        {
            var json = await MetadataHttp
                .GetStringAsync("https://api.github.com/repos/qpdf/qpdf/releases/latest", cancellationToken)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("assets", out var assets)
                && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameElement)
                        ? nameElement.GetString()
                        : null;
                    if (name is not null
                        && name.Contains("msvc64", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        && asset.TryGetProperty("browser_download_url", out var urlElement))
                    {
                        var url = urlElement.GetString();
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            return url;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Metadata timeout: use the known build.
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            // Fall back to a known build below.
        }

        return "https://github.com/qpdf/qpdf/releases/download/v12.4.3/qpdf-12.4.3-msvc64.zip";
    }

    private static async Task InstallLibreOfficeAsync(        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (ConverterToolLocator.Shared.Find(ConverterTool.LibreOffice) is not null)
        {
            progress?.Report("LibreOffice: уже установлен");
            return;
        }

        try
        {
            await InstallLibreOfficeWingetAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // The user cancelled the UAC prompt.
            throw new OperationCanceledException();
        }
        catch (Exception wingetError)
        {
            progress?.Report("LibreOffice: пробуем MSI…");
            try
            {
                await InstallLibreOfficeMsiAsync(progress, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new OperationCanceledException();
            }
            catch (Exception msiError)
            {
                throw new InvalidOperationException(
                    "Не удалось установить LibreOffice.\n"
                    + "winget: " + wingetError.Message + "\n"
                    + "MSI: " + msiError.Message);
            }
        }
    }

    private static async Task InstallLibreOfficeWingetAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var winget = FindWinget();
        if (winget is null)
        {
            throw new InvalidOperationException("winget не найден.");
        }

        progress?.Report("LibreOffice: установка через winget (может потребоваться разрешение)…");
        var quoted = winget.Replace("'", "''", StringComparison.Ordinal);
        var script =
            "& { $p = Start-Process -FilePath '" + quoted + "' -ArgumentList " +
            "'install','--id','TheDocumentFoundation.LibreOffice','-e','--scope','machine'," +
            "'--silent','--accept-source-agreements','--accept-package-agreements'," +
            "'--disable-interactivity' -Wait -PassThru -WindowStyle Hidden; exit $p.ExitCode }";

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = File.Exists(powershell) ? powershell : "powershell.exe",
            Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"" + script + "\"",
            WorkingDirectory = system,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Не удалось запустить установщик LibreOffice.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        if (!IsWingetSuccess(process.ExitCode)
            && ConverterToolLocator.Shared.Find(ConverterTool.LibreOffice) is null)
        {
            throw new InvalidOperationException(
                $"winget завершился с кодом 0x{process.ExitCode:X8}.");
        }

        ConverterToolLocator.Shared.Refresh();
        progress?.Report("LibreOffice: готово");
    }

    private static async Task InstallLibreOfficeMsiAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var url = await FindLibreOfficeMsiUrlAsync(cancellationToken).ConfigureAwait(false);
        var msi = Path.Combine(
            Path.GetTempPath(),
            "ZOC",
            "LibreOffice-" + Guid.NewGuid().ToString("N")[..8] + ".msi");
        Directory.CreateDirectory(Path.GetDirectoryName(msi)!);
        try
        {
            await DownloadAsync(url, msi, "LibreOffice", progress, cancellationToken).ConfigureAwait(false);
            progress?.Report("LibreOffice: запускаем MSI…");

            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(system, "msiexec.exe"),
                WorkingDirectory = system,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            startInfo.ArgumentList.Add("/i");
            startInfo.ArgumentList.Add(msi);
            startInfo.ArgumentList.Add("/qn");
            startInfo.ArgumentList.Add("/norestart");

            using var process = Process.Start(startInfo)
                                ?? throw new InvalidOperationException("Не удалось запустить msiexec.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (process.ExitCode is not (0 or 3010))
            {
                throw new InvalidOperationException(
                    $"msiexec завершился с кодом {process.ExitCode}.");
            }

            ConverterToolLocator.Shared.Refresh();
            progress?.Report("LibreOffice: готово");
        }
        finally
        {
            try
            {
                if (File.Exists(msi))
                {
                    File.Delete(msi);
                }
            }
            catch (Exception)
            {
                // The installer may still hold the file briefly.
            }
        }
    }

    private static async Task<string> FindLibreOfficeMsiUrlAsync(CancellationToken cancellationToken)
    {
        var html = await MetadataHttp
            .GetStringAsync("https://download.documentfoundation.org/libreoffice/stable/", cancellationToken)
            .ConfigureAwait(false);
        var versions = Regex
            .Matches(html, @"href=""(\d+(?:\.\d+){1,3})/""")
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value => (Value: value, Version: Version.TryParse(value, out var version) ? version : null))
            .Where(item => item.Version is not null)
            .OrderByDescending(item => item.Version)
            .Select(item => item.Value)
            .ToList();
        if (versions.Count == 0)
        {
            throw new InvalidOperationException("Не удалось определить актуальную версию LibreOffice.");
        }

        var latest = versions[0];
        return $"https://download.documentfoundation.org/libreoffice/stable/{latest}/win/x86_64/LibreOffice_{latest}_Win_x86-64.msi";
    }

    private static string? FindWinget()
    {
        var candidates = new System.Collections.Generic.List<string>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe"));

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        path += Path.PathSeparator
                + (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty)
                + Path.PathSeparator
                + (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? string.Empty);
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (trimmed.Length > 0)
            {
                candidates.Add(Path.Combine(trimmed, "winget.exe"));
            }
        }

        var found = candidates.FirstOrDefault(File.Exists);
        return found is not null && IsTrustedWinget(found) ? found : null;
    }

    private static bool IsTrustedWinget(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var local = Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WindowsApps"));
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            return full.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(system + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsWingetSuccess(int code) =>
        code is 0 or 3010
        || code == unchecked((int)0x8A15002B)   // no applicable update / already installed
        || code == unchecked((int)0x8A150061);  // package already installed

    private static void EnsureFreeSpace(string? directory, long required)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < required)
            {
                throw new InvalidOperationException(
                    $"Недостаточно места на диске {root}. "
                    + $"Нужно около {FormatSize(required)}, доступно {FormatSize(drive.AvailableFreeSpace)}.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Drive information is best-effort.
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} МБ",
        >= 1024 => $"{bytes / 1024.0:0} КБ",
        _ => $"{bytes} Б",
    };
}


