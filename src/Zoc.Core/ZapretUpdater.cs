using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Zoc.Core;

public sealed record ZapretRelease(
    string Tag,
    string AssetName,
    string DownloadUrl,
    string PageUrl,
    bool IsPrerelease = false,
    long Size = 0,
    string Digest = "");

/// <summary>Процент и текст текущего шага установки zapret.</summary>
public sealed record ZapretProgress(int Percent, string Status);

/// <summary>Скачивание и обновление zapret-discord-youtube, списков IPSet и hosts.</summary>
public static class ZapretUpdater
{
    public const string Repo = "Flowseal/zapret-discord-youtube";
    public const string VersionUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/version.txt";
    public const string IpsetUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    static ZapretUpdater()
    {
        Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ZOC/1.0 (Windows)");
    }

    public static async Task<ZapretRelease> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(
            $"https://api.github.com/repos/{Repo}/releases/latest",
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));

        var root = document.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? string.Empty : string.Empty;
        var page = root.TryGetProperty("html_url", out var pageElement) ? pageElement.GetString() ?? string.Empty : string.Empty;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var url = asset.TryGetProperty("browser_download_url", out var urlElement)
                    ? urlElement.GetString() ?? string.Empty
                    : string.Empty;
                if (url.Length > 0)
                {
                    var size = asset.TryGetProperty("size", out var sizeElement)
                               && sizeElement.TryGetInt64(out var parsedSize)
                        ? parsedSize
                        : 0;
                    var digest = asset.TryGetProperty("digest", out var digestElement)
                        ? digestElement.GetString() ?? string.Empty
                        : string.Empty;
                    return new ZapretRelease(
                        tag, name, url, page, Size: size, Digest: digest);
                }
            }
        }

        throw new ZapretException("В последнем релизе zapret не найден ZIP-архив.");
    }

    /// <summary>Все опубликованные релизы с ZIP-архивами, новые сверху.</summary>
    public static async Task<IReadOnlyList<ZapretRelease>> GetReleasesAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetReleasesFromApiAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // GitHub API часто отдаёт 403 без токена. Резервный путь — Atom-лента
            // релизов и страницы ассетов, они доступны без API.
            return await GetReleasesFromAtomAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<ZapretRelease>> GetReleasesFromApiAsync(
        CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(
            $"https://api.github.com/repos/{Repo}/releases?per_page=40",
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));

        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new ZapretException("GitHub вернул неожиданный ответ со списком версий zapret.");
        }

        var releases = new List<ZapretRelease>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var tag = item.TryGetProperty("tag_name", out var tagElement)
                ? tagElement.GetString() ?? string.Empty
                : string.Empty;
            var page = item.TryGetProperty("html_url", out var pageElement)
                ? pageElement.GetString() ?? string.Empty
                : string.Empty;
            var prerelease = item.TryGetProperty("prerelease", out var preElement)
                             && preElement.ValueKind == JsonValueKind.True;

            if (tag.Length == 0
                || !item.TryGetProperty("assets", out var assets)
                || assets.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var url = asset.TryGetProperty("browser_download_url", out var urlElement)
                    ? urlElement.GetString() ?? string.Empty
                    : string.Empty;
                if (url.Length == 0)
                {
                    continue;
                }

                var size = asset.TryGetProperty("size", out var sizeElement)
                           && sizeElement.TryGetInt64(out var parsedSize)
                    ? parsedSize
                    : 0;
                var digest = asset.TryGetProperty("digest", out var digestElement)
                    ? digestElement.GetString() ?? string.Empty
                    : string.Empty;

                releases.Add(new ZapretRelease(
                    tag, name, url, page, prerelease, size, digest));
                break;
            }
        }

        if (releases.Count == 0)
        {
            throw new ZapretException("На GitHub не найдено ни одной версии zapret с ZIP-архивом.");
        }

        return releases;
    }

    private static async Task<IReadOnlyList<ZapretRelease>> GetReleasesFromAtomAsync(
        CancellationToken cancellationToken)
    {
        var atom = await Http.GetStringAsync(
            $"https://github.com/{Repo}/releases.atom",
            cancellationToken).ConfigureAwait(false);
        var document = XDocument.Parse(atom);
        XNamespace ns = "http://www.w3.org/2005/Atom";

        var releases = new List<ZapretRelease>();
        foreach (var entry in document.Descendants(ns + "entry").Take(12))
        {
            var tag = entry.Element(ns + "title")?.Value.Trim() ?? string.Empty;
            if (tag.Length == 0)
            {
                continue;
            }

            var assetUrl = await FindZipAssetAsync(tag, cancellationToken).ConfigureAwait(false);
            if (assetUrl is null)
            {
                continue;
            }

            var page = $"https://github.com/{Repo}/releases/tag/{Uri.EscapeDataString(tag)}";
            var prerelease = tag.Contains("-rc", StringComparison.OrdinalIgnoreCase)
                             || tag.Contains("-beta", StringComparison.OrdinalIgnoreCase)
                             || tag.Contains("-alpha", StringComparison.OrdinalIgnoreCase);
            releases.Add(new ZapretRelease(
                tag,
                Path.GetFileName(new Uri(assetUrl).LocalPath),
                assetUrl,
                page,
                prerelease));
        }

        if (releases.Count == 0)
        {
            throw new ZapretException("На GitHub не найдено ни одной версии zapret с ZIP-архивом.");
        }

        return releases;
    }

    private static async Task<string?> FindZipAssetAsync(
        string tag,
        CancellationToken cancellationToken)
    {
        try
        {
            var html = await Http.GetStringAsync(
                $"https://github.com/{Repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}",
                cancellationToken).ConfigureAwait(false);
            var match = Regex.Match(
                html,
                "href=\"(/[^\"]+/releases/download/[^\"]+\\.zip)\"",
                RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return null;
            }

            return "https://github.com" + WebUtility.HtmlDecode(match.Groups[1].Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static void VerifyArchive(string archive, ZapretRelease release, Action<string>? log)
    {
        var length = new FileInfo(archive).Length;
        if (release.Size > 0 && length != release.Size)
        {
            throw new ZapretException(
                $"Архив zapret скачан не полностью: {length} из {release.Size} байт.");
        }

        if (release.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var expected = release.Digest["sha256:".Length..].Trim();
            using var stream = File.OpenRead(archive);
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new ZapretException(
                    "Хеш архива zapret не совпадает с данными GitHub. "
                    + "Архив повреждён или подменён.");
            }

            log?.Invoke("Хеш архива сверен с GitHub.");
        }
        else
        {
            log?.Invoke("GitHub не передал хеш архива — проверен только размер.");
        }

        try
        {
            using var zip = ZipFile.OpenRead(archive);
            if (zip.Entries.Count == 0)
            {
                throw new ZapretException("Архив zapret пуст.");
            }
        }
        catch (InvalidDataException ex)
        {
            throw new ZapretException("Архив zapret повреждён: " + ex.Message);
        }
    }

    private static async Task DownloadAsync(
        string url,
        string destination,
        long totalBytes,
        Action<string>? log,
        IProgress<ZapretProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (totalBytes <= 0)
        {
            totalBytes = await GetRemoteSizeAsync(url, cancellationToken).ConfigureAwait(false);
        }

        var curlError = string.Empty;
        try
        {
            if (await DownloadWithCurlAsync(
                    url,
                    destination,
                    totalBytes,
                    log,
                    progress,
                    cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            curlError = ex.Message;
            log?.Invoke("curl.exe не справился: " + ex.Message);
        }

        log?.Invoke("Скачиваю через встроенный HTTP-клиент…");
        try
        {
            await DownloadWithHttpAsync(
                    url,
                    destination,
                    totalBytes,
                    progress,
                    cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var detail = curlError.Length > 0 ? curlError + "; " + ex.Message : ex.Message;
            throw new ZapretException("Не удалось скачать архив zapret: " + detail);
        }
    }

    private static async Task<bool> DownloadWithCurlAsync(
        string url,
        string destination,
        long totalBytes,
        Action<string>? log,
        IProgress<ZapretProgress>? progress,
        CancellationToken cancellationToken)
    {
        TryDelete(destination);

        var psi = new ProcessStartInfo
        {
            FileName = "curl.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
        };
        psi.ArgumentList.Add("-L");
        psi.ArgumentList.Add("--fail");
        psi.ArgumentList.Add("--silent");
        psi.ArgumentList.Add("--show-error");
        psi.ArgumentList.Add("--retry");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("--retry-delay");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("--connect-timeout");
        psi.ArgumentList.Add("20");
        psi.ArgumentList.Add("--max-time");
        psi.ArgumentList.Add("300");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(destination);
        psi.ArgumentList.Add(url);

        using var process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }

        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var lastPercent = -1;

        try
        {
            while (!process.HasExited)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (totalBytes > 0)
                {
                    var length = GetFileLength(destination);
                    var percent = (int)Math.Clamp(length * 100 / totalBytes, 0, 100);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(new ZapretProgress(
                            5 + percent * 55 / 100,
                            $"Скачивание… {percent}%"));
                    }
                }

                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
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

            try
            {
                await errorTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Поток ошибок закрылся вместе с процессом.
            }

            TryDelete(destination);
            throw;
        }

        var error = (await errorTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
        {
            throw new ZapretException("curl.exe: " + (error.Length > 0 ? error : "код " + process.ExitCode));
        }

        var size = GetFileLength(destination);
        if (size <= 0)
        {
            throw new ZapretException("curl.exe скачал пустой файл");
        }

        log?.Invoke($"Скачано: {size / 1024d / 1024d:0.0} МБ.");
        progress?.Report(new ZapretProgress(60, "Скачивание завершено."));
        return true;
    }

    private static async Task DownloadWithHttpAsync(
        string url,
        string destination,
        long totalBytes,
        IProgress<ZapretProgress>? progress,
        CancellationToken cancellationToken)
    {
        TryDelete(destination);

        using var response = await Http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? totalBytes;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = File.Create(destination);

        var buffer = new byte[81920];
        long received = 0;
        var lastPercent = -1;

        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;

            if (total > 0)
            {
                var percent = (int)Math.Clamp(received * 100 / total, 0, 100);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(new ZapretProgress(
                        5 + percent * 55 / 100,
                        $"Скачивание… {percent}%"));
                }
            }
        }

        if (received <= 0)
        {
            throw new ZapretException("HTTP-клиент скачал пустой файл");
        }

        progress?.Report(new ZapretProgress(60, "Скачивание завершено."));
    }

    private static async Task<long> GetRemoteSizeAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
            };
            psi.ArgumentList.Add("-sIL");
            psi.ArgumentList.Add("--max-time");
            psi.ArgumentList.Add("10");
            psi.ArgumentList.Add(url);

            using var process = Process.Start(psi);
            if (process is null)
            {
                return 0;
            }

            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            long size = 0;
            foreach (Match match in Regex.Matches(
                         output,
                         @"(?im)^\s*content-length:\s*(\d+)\s*$"))
            {
                if (long.TryParse(match.Groups[1].Value, out var value) && value > 0)
                {
                    size = value;
                }
            }

            return size;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
    }

    private static long GetFileLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Файл занят — вызывающий код обработает ошибку.
        }
    }

    public static async Task<string> InstallLatestAsync(
        string? targetDirectory = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        IProgress<ZapretProgress>? progress = null,
        Func<CancellationToken, Task>? beforeReplace = null)
    {
        var release = await GetLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        return await InstallReleaseAsync(
                release,
                targetDirectory,
                log,
                cancellationToken,
                progress,
                beforeReplace)
            .ConfigureAwait(false);
    }

    public static async Task<string> InstallReleaseAsync(
        ZapretRelease release,
        string? targetDirectory = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        IProgress<ZapretProgress>? progress = null,
        Func<CancellationToken, Task>? beforeReplace = null)
    {
        progress?.Report(new ZapretProgress(2, "Подготовка…"));
        log?.Invoke($"Скачиваю {release.AssetName}…");

        var tempRoot = Path.Combine(Path.GetTempPath(), "zoc-zapret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var archive = Path.Combine(tempRoot, "zapret.zip");

        try
        {
            await DownloadAsync(
                    release.DownloadUrl,
                    archive,
                    release.Size,
                    log,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);

            VerifyArchive(archive, release, log);

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ZapretProgress(62, "Распаковка архива…"));
            log?.Invoke("Распаковываю архив…");
            var extracted = Path.Combine(tempRoot, "extracted");
            ZipFile.ExtractToDirectory(archive, extracted, overwriteFiles: true);
            log?.Invoke("Архив распакован.");

            var sourceDir = extracted;
            var entries = Directory.GetFileSystemEntries(extracted);
            if (entries.Length == 1 && Directory.Exists(entries[0]))
            {
                sourceDir = entries[0];
            }

            if (targetDirectory is null)
            {
                targetDirectory = AppPaths.ManagedZapretDir;
            }

            var preservedLists = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(targetDirectory))
            {
                foreach (var name in new[]
                         {
                             "list-general-user.txt",
                             "list-google-user.txt",
                             "list-exclude-user.txt",
                             "ipset-exclude-user.txt",
                         })
                {
                    var source = Path.Combine(targetDirectory, "lists", name);
                    if (!File.Exists(source))
                    {
                        continue;
                    }

                    try
                    {
                        preservedLists[name] = File.ReadAllBytes(source);
                    }
                    catch (Exception)
                    {
                        // Список не критичен для установки.
                    }
                }
            }

            progress?.Report(new ZapretProgress(68, "Подготовка к замене версии…"));
            cancellationToken.ThrowIfCancellationRequested();
            if (beforeReplace is not null)
            {
                progress?.Report(new ZapretProgress(70, "Остановка службы…"));
                await beforeReplace(cancellationToken).ConfigureAwait(false);
                log?.Invoke("Служба остановлена.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(targetDirectory))
            {
                progress?.Report(new ZapretProgress(74, "Резервная копия старой версии…"));
                var backup = Path.Combine(
                    AppPaths.DataDir,
                    "backups",
                    $"zapret-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                try
                {
                    log?.Invoke("Сохраняю резервную копию старой папки…");
                    Directory.Move(targetDirectory, backup);
                    log?.Invoke("Старая версия сохранена: " + backup);
                }
                catch (Exception)
                {
                    try
                    {
                        log?.Invoke("Переношу старую папку копированием…");
                        CopyDirectory(targetDirectory, backup);
                    }
                    catch (Exception)
                    {
                        // Если копирование не удалось, всё равно продолжаем установку.
                    }

                    try
                    {
                        Directory.Delete(targetDirectory, recursive: true);
                    }
                    catch (Exception)
                    {
                        // Папка занята — установка упадёт с понятной ошибкой ниже.
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ZapretProgress(78, "Копирование файлов…"));
            log?.Invoke("Копирую файлы новой версии…");
            Directory.CreateDirectory(Path.GetDirectoryName(targetDirectory)!);
            CopyDirectory(sourceDir, targetDirectory);
            progress?.Report(new ZapretProgress(88, "Файлы новой версии скопированы."));

            // Если старую папку не удалось удалить, в bin могли остаться
            // winws.exe/winws2.exe от предыдущей версии. Убираем лишний.
            RemoveStaleWinws(sourceDir, targetDirectory, log);

            try
            {
                File.WriteAllText(
                    Path.Combine(targetDirectory, AppPaths.ZapretVersionMarker),
                    release.Tag,
                    Encoding.UTF8);
            }
            catch (Exception ex)
            {
                log?.Invoke("Не удалось записать отметку версии: " + ex.Message);
            }

            if (preservedLists.Count > 0)
            {
                var lists = Path.Combine(targetDirectory, "lists");
                Directory.CreateDirectory(lists);
                foreach (var (name, bytes) in preservedLists)
                {
                    try
                    {
                        File.WriteAllBytes(Path.Combine(lists, name), bytes);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke("Не удалось сохранить " + name + ": " + ex.Message);
                    }
                }

                log?.Invoke("Пользовательские списки адресов сохранены.");
            }

            progress?.Report(new ZapretProgress(92, "Файлы установлены."));
            log?.Invoke("zapret установлен в " + targetDirectory);
            return targetDirectory;
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (Exception)
            {
                // Временная папка удалится позже.
            }
        }
    }

    public static async Task<string> UpdateIpsetAsync(string zapretRoot, CancellationToken cancellationToken = default)
    {
        var text = await Http.GetStringAsync(IpsetUrl, cancellationToken).ConfigureAwait(false);
        if (text.Trim().Length == 0 || !text.Contains('.'))
        {
            throw new ZapretException("GitHub вернул пустой или некорректный список IPSet.");
        }

        var lists = Path.Combine(zapretRoot, "lists");
        Directory.CreateDirectory(lists);
        var path = Path.Combine(lists, "ipset-all.txt");
        var backup = Path.Combine(lists, "ipset-all.txt.backup");

        File.WriteAllText(path, text, new UTF8Encoding(false));
        File.WriteAllText(backup, text, new UTF8Encoding(false));

        var count = text.Split('\n').Count(line => line.Trim().Length > 0);
        return $"Список IPSet обновлён: {count} строк.";
    }

    public static async Task<string> GetRemoteVersionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var text = await Http.GetStringAsync(VersionUrl, cancellationToken).ConfigureAwait(false);
            var line = text.Split('\n').Select(item => item.Trim()).FirstOrDefault(item => item.Length > 0);
            return line ?? "неизвестна";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return "неизвестна";
        }
    }

    private static void RemoveStaleWinws(string sourceDir, string targetDirectory, Action<string>? log)
    {
        foreach (var exeName in new[] { "winws.exe", "winws2.exe" })
        {
            if (File.Exists(Path.Combine(sourceDir, "bin", exeName)))
            {
                continue;
            }

            var stale = Path.Combine(targetDirectory, "bin", exeName);
            try
            {
                if (!File.Exists(stale))
                {
                    continue;
                }

                File.Delete(stale);
                log?.Invoke("Удалён устаревший " + exeName + " из папки zapret.");
            }
            catch (Exception)
            {
                // Файл занят — ResolveWinwsPath всё равно выберет нужный exe.
            }
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(directory.Replace(source, target));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = file.Replace(source, target);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}
