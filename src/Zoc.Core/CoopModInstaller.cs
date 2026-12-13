using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

/// <summary>
/// Скачивает архив кооп-мода, временно устанавливает его в папку игры
/// и полностью откатывает изменения после выхода из игры.
/// Автоустановка работает только для обычных zip-архивов.
/// </summary>
public static class CoopModInstaller
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex AssetHref = new(
        "href=\"(?<href>[^\"]+/releases/download/[^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnyHref = new(
        "href=[\"'](?<href>[^\"']+)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FetchJson = new(
        "fetch\\([\"'](?<url>[^\"']+\\.json[^\"']*)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NumericVersion = new(
        @"\d+(?:\.\d+){1,3}",
        RegexOptions.Compiled);

    private static readonly HashSet<string> MetaFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zoc-ready",
        ".ds_store",
        "manifest.json",
        "readme.md",
        "readme.txt",
        "changelog.md",
        "changelog.txt",
        "license.md",
        "license.txt",
        "licence.md",
        "licence.txt",
        "icon.png",
    };

    private static readonly HashSet<string> GameRootContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "bepinex",
        "plugins",
        "patchers",
        "monomod",
        "config",
        "bin",
        "red4ext",
        "r6",
        "archive",
        "mods",
        "data",
        "content",
        "engine",
    };

    public static string RootDir =>
        Path.Combine(AppPaths.DataDir, "coop");

    public static string? GetGameFolder(GameEntry game)
    {
        var path = game.InstallPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string? folder;
            if (File.Exists(path))
            {
                folder = Path.GetDirectoryName(path);
            }
            else if (Directory.Exists(path))
            {
                folder = path;
            }
            else
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(folder)
                || Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    .Equals("common", StringComparison.OrdinalIgnoreCase))
            {
                // Не ставим мод в общую папку Steam: так можно задеть чужие игры.
                return null;
            }

            return folder;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string StateDirectory(GameEntry game) =>
        Path.Combine(RootDir, "state", SafeName(game.Launcher + "_" + game.Id));

    public static string ManifestPath(GameEntry game) =>
        Path.Combine(StateDirectory(game), "manifest.json");

    public static bool HasPendingInstall(GameEntry game) =>
        File.Exists(ManifestPath(game));

    public static bool IsCached(CoopModInfo mod)
    {
        try
        {
            var cache = Path.Combine(RootDir, "downloads", SafeName(mod.Id));
            if (Directory.Exists(cache)
                && Directory.EnumerateFiles(cache)
                    .Any(file => !file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var staging = Path.Combine(RootDir, "staging", SafeName(mod.Id));
            return File.Exists(Path.Combine(staging, ".zoc-ready"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void DeleteCached(CoopModInfo mod)
    {
        foreach (var path in new[]
                 {
                     Path.Combine(RootDir, "downloads", SafeName(mod.Id)),
                     Path.Combine(RootDir, "staging", SafeName(mod.Id)),
                 })
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception)
            {
                // Кэш может быть занят — удалится при следующей попытке.
            }
        }
    }

    public static async Task<CoopInstallResult> EnsureInstalledAsync(
        GameEntry game,
        CoopModInfo mod,
        IProgress<CoopProgress>? progress,
        CancellationToken cancellationToken)
    {
        var gameFolder = GetGameFolder(game);
        if (gameFolder is null)
        {
            return new CoopInstallResult(
                false,
                false,
                "Не удалось определить папку игры. Проверьте путь установки.",
                null);
        }

        try
        {
            RollbackPending(game);
        }
        catch (Exception ex)
        {
            return new CoopInstallResult(
                false,
                false,
                "Не удалось отключить предыдущий CO-OP мод: " + ex.Message,
                null);
        }

        var download = await ResolveDownloadAsync(mod, game, cancellationToken).ConfigureAwait(false);
        if (download is null)
        {
            return new CoopInstallResult(
                false,
                true,
                "Для этого мода нет готового zip-архива. Откройте страницу мода и установите вручную.",
                mod.PageUrl);
        }

        progress?.Report(new CoopProgress(1, "Скачиваю мод: " + download.FileName));

        var archive = await DownloadAsync(mod, download, progress, cancellationToken)
            .ConfigureAwait(false);

        var staging = await ExtractAsync(mod, archive, progress, cancellationToken)
            .ConfigureAwait(false);

        progress?.Report(new CoopProgress(60, "Устанавливаю мод в папку игры…"));

        var install = await Task.Run(
            () => InstallFromStaging(game, mod, gameFolder, staging, progress),
            cancellationToken).ConfigureAwait(false);

        if (!install.Success)
        {
            return install;
        }

        progress?.Report(new CoopProgress(100, "Мод установлен."));
        return install;
    }

    /// <summary>Удаляет временно установленный мод (если он есть).</summary>
    public static string? RollbackPending(GameEntry game)
    {
        var manifestPath = ManifestPath(game);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        CoopInstallManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<CoopInstallManifest>(
                File.ReadAllText(manifestPath),
                JsonOptions);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Не удалось прочитать состояние CO-OP мода: " + ex.Message, ex);
        }

        if (manifest is null)
        {
            throw new InvalidOperationException("Состояние CO-OP мода повреждено.");
        }

        var gameFolder = manifest.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            gameFolder = GetGameFolder(game) ?? string.Empty;
        }

        if (gameFolder.Length == 0)
        {
            throw new InvalidOperationException("Папка игры для отката CO-OP мода не найдена.");
        }

        var errors = new List<string>();

        foreach (var relative in manifest.AddedFiles)
        {
            try
            {
                var target = SafeCombine(gameFolder, relative);
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception ex)
            {
                errors.Add(relative + ": " + ex.Message);
            }
        }

        foreach (var backup in manifest.Backups)
        {
            try
            {
                var target = SafeCombine(gameFolder, backup.RelativePath);
                if (File.Exists(backup.BackupPath))
                {
                    var directory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    File.Copy(backup.BackupPath, target, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                errors.Add(backup.RelativePath + ": " + ex.Message);
            }
        }

        foreach (var relative in manifest.CreatedDirectories
                     .OrderByDescending(value => value.Length))
        {
            try
            {
                var target = SafeCombine(gameFolder, relative);
                if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any())
                {
                    Directory.Delete(target);
                }
            }
            catch (Exception)
            {
                // Пустая папка не критична.
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Мод отключён не полностью: " + string.Join("; ", errors.Take(4)));
        }

        try
        {
            Directory.Delete(StateDirectory(game), recursive: true);
        }
        catch (Exception)
        {
            // Манифест мог быть уже удалён.
        }

        return $"CO-OP мод «{manifest.ModName}» отключён.";
    }

    public static async Task<CoopDownloadInfo?> ResolveDownloadAsync(
        CoopModInfo mod,
        GameEntry? game,
        CancellationToken cancellationToken)
    {
        var direct = FindDirectArchive(mod);
        if (direct is not null)
        {
            return direct;
        }

        if (TryGitHubRepo(mod.Repo, out var owner, out var repo))
        {
            var asset = await ResolveGitHubAssetAsync(owner, repo, cancellationToken).ConfigureAwait(false);
            if (asset is not null)
            {
                return asset;
            }
        }

        var gameVersion = DetectGameVersion(game);
        foreach (var page in PageCandidates(mod))
        {
            var fromPage = await ResolveFromPageAsync(page, gameVersion, cancellationToken)
                .ConfigureAwait(false);
            if (fromPage is not null)
            {
                return fromPage;
            }
        }

        return null;
    }

    private static async Task<CoopDownloadInfo?> ResolveFromPageAsync(
        string page,
        string? gameVersion,
        CancellationToken cancellationToken)
    {
        string html;
        try
        {
            html = await Http.GetStringAsync(page, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }

        foreach (var manifestUrl in ManifestCandidates(page, html))
        {
            var fromManifest = await ResolveFromManifestAsync(
                manifestUrl,
                gameVersion,
                page,
                cancellationToken).ConfigureAwait(false);
            if (fromManifest is not null)
            {
                return fromManifest;
            }
        }

        var links = ExtractLinks(html, page).ToList();
        foreach (var link in links)
        {
            if (IsArchiveUrl(link))
            {
                return CreateDownloadInfo(link, "Сайт мода", page);
            }
        }

        var probes = 0;
        foreach (var link in links)
        {
            if (probes++ >= 14)
            {
                break;
            }

            var probed = await ProbeArchiveAsync(link, page, cancellationToken)
                .ConfigureAwait(false);
            if (probed is not null)
            {
                return probed;
            }
        }

        return null;
    }

    private static IEnumerable<string> ManifestCandidates(string page, string html)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();

        void Add(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            try
            {
                var absolute = new Uri(new Uri(page), value).ToString();
                if (seen.Add(absolute))
                {
                    candidates.Add(absolute);
                }
            }
            catch (Exception)
            {
                // Некорректная ссылка — пропускаем.
            }
        }

        Add("releases.json");
        Add("/releases.json");
        Add("data/releases.json");
        Add("downloads.json");
        Add("assets/releases.json");

        foreach (Match match in FetchJson.Matches(html))
        {
            Add(match.Groups["url"].Value);
        }

        foreach (Match match in AnyHref.Matches(html))
        {
            var href = match.Groups["href"].Value.Replace("&amp;", "&", StringComparison.Ordinal);
            if (href.Contains(".json", StringComparison.OrdinalIgnoreCase)
                && (href.Contains("release", StringComparison.OrdinalIgnoreCase)
                    || href.Contains("build", StringComparison.OrdinalIgnoreCase)
                    || href.Contains("download", StringComparison.OrdinalIgnoreCase)))
            {
                Add(href);
            }
        }

        return candidates;
    }

    private static async Task<CoopDownloadInfo?> ResolveFromManifestAsync(
        string manifestUrl,
        string? gameVersion,
        string page,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await Http.GetStringAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var candidates = new List<ManifestFile>();
            CollectManifestFiles(document.RootElement, candidates);

            var ordered = candidates
                .Select((file, index) => new
                {
                    File = file,
                    Index = index,
                    VersionScore = MatchesGameVersion(file, gameVersion) ? 2 : 0,
                    KindScore = file.Kind.Equals("mod", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                    ZipScore = file.Url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                })
                .OrderByDescending(item => item.VersionScore)
                .ThenByDescending(item => item.KindScore)
                .ThenByDescending(item => item.ZipScore)
                .ThenBy(item => item.Index)
                .FirstOrDefault();
            if (ordered is null)
            {
                return null;
            }

            var absolute = new Uri(new Uri(manifestUrl), ordered.File.Url).ToString();
            return CreateDownloadInfo(absolute, "Сайт мода", page);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void CollectManifestFiles(JsonElement element, List<ManifestFile> files)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            string? url = null;
            string kind = string.Empty;
            var games = new List<string>();
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("url") && property.Value.ValueKind == JsonValueKind.String)
                {
                    url = property.Value.GetString();
                }
                else if (property.NameEquals("kind") && property.Value.ValueKind == JsonValueKind.String)
                {
                    kind = property.Value.GetString() ?? string.Empty;
                }
                else if (property.NameEquals("game"))
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        games.Add(property.Value.GetString() ?? string.Empty);
                    }
                    else if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                games.Add(item.GetString() ?? string.Empty);
                            }
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(url) && IsArchiveUrl(url))
            {
                files.Add(new ManifestFile(url, kind, games));
            }

            foreach (var property in element.EnumerateObject())
            {
                CollectManifestFiles(property.Value, files);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectManifestFiles(item, files);
            }
        }
    }

    private static bool MatchesGameVersion(ManifestFile file, string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return false;
        }

        if (file.Games.Any(value => VersionMatches(value, gameVersion)))
        {
            return true;
        }

        var name = Path.GetFileName(file.Url);
        return name.Contains(gameVersion, StringComparison.OrdinalIgnoreCase);
    }

    private static bool VersionMatches(string value, string gameVersion)
    {
        var left = NumericVersion.Match(value);
        var right = NumericVersion.Match(gameVersion);
        if (!left.Success || !right.Success)
        {
            return false;
        }

        var a = left.Value;
        var b = right.Value;
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
               || a.StartsWith(b + ".", StringComparison.OrdinalIgnoreCase)
               || b.StartsWith(a + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static string? DetectGameVersion(GameEntry? game)
    {
        var folder = game is null ? null : GetGameFolder(game);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        try
        {
            var exes = Directory.EnumerateFiles(folder, "*.exe", SearchOption.AllDirectories)
                .Where(path =>
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    return !name.Contains("crash", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("report", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("unins", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("setup", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("launcher", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("redist", StringComparison.OrdinalIgnoreCase);
                })
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.Length)
                .Take(12)
                .ToList();

            foreach (var file in exes)
            {
                var info = FileVersionInfo.GetVersionInfo(file.FullName);
                var text = !string.IsNullOrWhiteSpace(info.ProductVersion)
                    ? info.ProductVersion
                    : info.FileVersion;
                var match = NumericVersion.Match(text ?? string.Empty);
                if (match.Success)
                {
                    return match.Value;
                }
            }
        }
        catch (Exception)
        {
            // Версию определить не удалось — выберем архив по умолчанию.
        }

        return null;
    }

    private static IEnumerable<string> ExtractLinks(string html, string page)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AnyHref.Matches(html))
        {
            var href = match.Groups["href"].Value
                .Replace("&amp;", "&", StringComparison.Ordinal)
                .Trim();
            if (href.Length == 0
                || href.StartsWith("#", StringComparison.Ordinal)
                || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string absolute;
            try
            {
                absolute = new Uri(new Uri(page), href).ToString();
            }
            catch (Exception)
            {
                continue;
            }

            var lower = absolute.ToLowerInvariant();
            if (lower.EndsWith(".css") || lower.EndsWith(".js")
                || lower.EndsWith(".png") || lower.EndsWith(".jpg")
                || lower.EndsWith(".jpeg") || lower.EndsWith(".webp")
                || lower.EndsWith(".svg") || lower.EndsWith(".gif")
                || lower.EndsWith(".ico") || lower.EndsWith(".woff")
                || lower.EndsWith(".woff2") || lower.EndsWith(".ttf"))
            {
                continue;
            }

            if (seen.Add(absolute))
            {
                yield return absolute;
            }
        }
    }

    private static async Task<CoopDownloadInfo?> ProbeArchiveAsync(
        string url,
        string page,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var disposition = response.Content.Headers.ContentDisposition?.FileName
                              ?? response.Content.Headers.ContentDisposition?.FileNameStar
                              ?? string.Empty;
            var fileName = string.IsNullOrWhiteSpace(disposition)
                ? Path.GetFileName(new Uri(finalUrl).AbsolutePath)
                : disposition.Trim('"');

            var isArchive = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
                            || contentType.Contains("zip", StringComparison.OrdinalIgnoreCase)
                            || contentType.Contains("7z", StringComparison.OrdinalIgnoreCase)
                            || contentType.Contains("rar", StringComparison.OrdinalIgnoreCase);
            if (!isArchive)
            {
                return null;
            }

            return CreateDownloadInfo(finalUrl, "Сайт мода", page, fileName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static CoopDownloadInfo CreateDownloadInfo(
        string url,
        string source,
        string? pageUrl,
        string? fileName = null)
    {
        var name = fileName;
        if (string.IsNullOrWhiteSpace(name))
        {
            try
            {
                name = Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath));
            }
            catch (Exception)
            {
                name = "mod.zip";
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "mod.zip";
        }

        return new CoopDownloadInfo(url, name, source, true, pageUrl);
    }

    private static bool IsArchiveUrl(string value)
    {
        var path = value.Split('?')[0];
        return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".rar", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ManifestFile(string Url, string Kind, List<string> Games);

    public static void OpenPage(CoopModInfo mod)
    {
        var url = mod.PageUrl;
        if (url.Length == 0)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Браузер может быть недоступен.
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                AppPaths.OpenInExplorer(path);
            }
        }
        catch (Exception)
        {
            // Проводник может быть недоступен.
        }
    }

    private static async Task<CoopDownloadInfo?> ResolveGitHubAssetAsync(
        string owner,
        string repo,
        CancellationToken cancellationToken)
    {
        var baseUrl = $"https://github.com/{owner}/{repo}";
        string? tag = null;

        try
        {
            using var latest = await Http.GetAsync(
                baseUrl + "/releases/latest",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (latest.IsSuccessStatusCode)
            {
                var finalPath = latest.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
                const string marker = "/releases/tag/";
                var index = finalPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    tag = Uri.UnescapeDataString(finalPath[(index + marker.Length)..].Trim('/'));
                }
            }
        }
        catch (Exception)
        {
            // Попробуем страницу всех релизов ниже.
        }

        if (string.IsNullOrWhiteSpace(tag))
        {
            try
            {
                var releases = await Http.GetStringAsync(baseUrl + "/releases", cancellationToken)
                    .ConfigureAwait(false);
                var match = Regex.Match(
                    releases,
                    "/releases/tag/(?<tag>[^\"'&]+)",
                    RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    tag = Uri.UnescapeDataString(match.Groups["tag"].Value);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        try
        {
            var assets = await Http.GetStringAsync(
                $"{baseUrl}/releases/expanded_assets/{Uri.EscapeDataString(tag)}",
                cancellationToken).ConfigureAwait(false);

            var candidates = AssetHref.Matches(assets)
                .Select(match => match.Groups["href"].Value)
                .Select(href => href.Replace("&amp;", "&", StringComparison.Ordinal))
                .Where(href => !href.Contains("/archive/", StringComparison.OrdinalIgnoreCase))
                .Select(href => href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? href
                    : "https://github.com" + href)
                .Select(href => new
                {
                    Url = href,
                    Name = Uri.UnescapeDataString(
                        Path.GetFileName(new Uri(href).AbsolutePath)),
                })
                .Where(item => !item.Name.Contains("source", StringComparison.OrdinalIgnoreCase)
                               && !item.Name.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)
                               && !item.Name.EndsWith(".asc", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var chosen = candidates.FirstOrDefault(item =>
                             item.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                         ?? candidates.FirstOrDefault(item =>
                             item.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                         ?? candidates.FirstOrDefault(item =>
                             item.Name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase));

            return chosen is null
                ? null
                : new CoopDownloadInfo(
                    chosen.Url,
                    chosen.Name,
                    "GitHub Releases",
                    true,
                    baseUrl);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static CoopDownloadInfo? FindDirectArchive(CoopModInfo mod)
    {
        foreach (var value in new[] { mod.Website }.Concat(mod.OtherUrls))
        {
            if (string.IsNullOrWhiteSpace(value)
                || !value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var ext = Path.GetExtension(value.Split('?')[0]);
            if (ext is ".zip" or ".7z" or ".rar")
            {
                return new CoopDownloadInfo(
                    value,
                    Path.GetFileName(value.Split('?')[0]),
                    "Сайт мода",
                    true,
                    mod.PageUrl);
            }
        }

        return null;
    }

    private static IEnumerable<string> PageCandidates(CoopModInfo mod)
    {
        var pages = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)
                || !value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                || IsGitHubPage(value))
            {
                return;
            }

            if (seen.Add(value))
            {
                pages.Add(value);
            }
        }

        Add(mod.Website);
        foreach (var url in mod.OtherUrls)
        {
            Add(url);
        }

        foreach (var page in pages.ToList())
        {
            if (!Uri.TryCreate(page, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/download", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/downloads", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Add(page.TrimEnd('/') + "/download");
            Add(page.TrimEnd('/') + "/downloads");
            Add(page.TrimEnd('/') + "/releases");
        }

        return pages;
    }

    private static bool IsGitHubPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> DownloadAsync(
        CoopModInfo mod,
        CoopDownloadInfo info,
        IProgress<CoopProgress>? progress,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(RootDir, "downloads", SafeName(mod.Id));
        Directory.CreateDirectory(directory);

        var fileName = SafeFileName(info.FileName);
        var path = Path.Combine(directory, fileName);
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            progress?.Report(new CoopProgress(50, "Архив уже скачан, использую кэш."));
            return path;
        }

        var temp = path + ".part";
        try
        {
            using var response = await Http.GetAsync(
                info.Url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var target = new FileStream(
                temp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);

            var buffer = new byte[81920];
            long readTotal = 0;
            var lastPercent = -1;
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                readTotal += read;

                var percent = total > 0
                    ? (int)Math.Clamp(readTotal * 50 / total, 0, 50)
                    : 0;
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(new CoopProgress(
                        percent,
                        total > 0
                            ? $"Скачиваю мод… {readTotal * 100 / total}%"
                            : $"Скачиваю мод… {readTotal / 1024 / 1024} МБ",
                        Indeterminate: total == 0));
                }
            }

            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            await target.DisposeAsync().ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (Exception)
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
                // Неполный файл удалится при следующей попытке.
            }

            throw;
        }
    }

    private static async Task<string> ExtractAsync(
        CoopModInfo mod,
        string archive,
        IProgress<CoopProgress>? progress,
        CancellationToken cancellationToken)
    {
        var staging = Path.Combine(RootDir, "staging", SafeName(mod.Id));
        var ready = Path.Combine(staging, ".zoc-ready");
        var expected = Path.GetFileName(archive);
        if (File.Exists(ready)
            && string.Equals(File.ReadAllText(ready).Trim(), expected, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(new CoopProgress(55, "Архив уже распакован."));
            return staging;
        }

        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        Directory.CreateDirectory(staging);
        progress?.Report(new CoopProgress(52, "Распаковываю архив…", Indeterminate: true));

        await Task.Run(() =>
        {
            ArchiveHelper.ExtractToDirectory(archive, staging);
            File.WriteAllText(ready, expected);
        }, cancellationToken).ConfigureAwait(false);

        return staging;
    }

    private static CoopInstallResult InstallFromStaging(
        GameEntry game,
        CoopModInfo mod,
        string gameFolder,
        string staging,
        IProgress<CoopProgress>? progress)
    {
        var root = FindContentRoot(staging);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains("__MACOSX", StringComparison.OrdinalIgnoreCase)
                           && !Path.GetFileName(path).Equals(".zoc-ready", StringComparison.OrdinalIgnoreCase)
                           && !Path.GetFileName(path).Equals(".DS_Store", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (files.Count == 0)
        {
            return new CoopInstallResult(false, true, "В архиве не найдено файлов мода.", mod.PageUrl);
        }

        if (!LooksAutoInstallable(files, root))
        {
            OpenFolder(root);
            return new CoopInstallResult(
                false,
                true,
                "Архив скачан, но его структура не похожа на готовый мод. "
                + "Открыл распакованную папку — установите по инструкции мода.",
                mod.PageUrl);
        }

        var stateDirectory = StateDirectory(game);
        var backupDirectory = Path.Combine(stateDirectory, "backup");
        Directory.CreateDirectory(backupDirectory);

        var manifest = new CoopInstallManifest
        {
            ModId = mod.Id,
            ModName = mod.Project,
            GameKey = SafeName(game.Launcher + "_" + game.Id),
            GameName = game.Name,
            GameDirectory = gameFolder,
            InstalledAt = DateTime.UtcNow.ToString("O"),
        };

        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = files
            .Select(file => new CoopFileTarget(
                file,
                MapTarget(Path.GetRelativePath(root, file), root, mod)))
            .ToList();

        try
        {
            var total = Math.Max(1, targets.Count);
            for (var index = 0; index < targets.Count; index++)
            {
                var relative = targets[index].Relative;
                var target = SafeCombine(gameFolder, relative);

                var parent = Path.GetDirectoryName(relative);
                if (!string.IsNullOrEmpty(parent))
                {
                    var current = gameFolder;
                    foreach (var segment in parent.Split(Path.DirectorySeparatorChar))
                    {
                        current = Path.Combine(current, segment);
                        if (!Directory.Exists(current))
                        {
                            createdDirectories.Add(Path.GetRelativePath(gameFolder, current));
                        }
                    }
                }

                if (File.Exists(target))
                {
                    var backupPath = Path.Combine(backupDirectory, relative);
                    var backupParent = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(backupParent))
                    {
                        Directory.CreateDirectory(backupParent);
                    }

                    File.Copy(target, backupPath, overwrite: true);
                    manifest.Backups.Add(new CoopBackupFile
                    {
                        RelativePath = relative,
                        BackupPath = backupPath,
                    });
                }
                else
                {
                    manifest.AddedFiles.Add(relative);
                }

                if (index % 4 == 0)
                {
                    progress?.Report(new CoopProgress(
                        60 + (int)(index * 20.0 / total),
                        $"Проверяю файлы мода… {index + 1}/{targets.Count}"));
                }
            }

            manifest.CreatedDirectories = createdDirectories.ToList();
            WriteManifest(stateDirectory, manifest);

            for (var index = 0; index < targets.Count; index++)
            {
                var target = SafeCombine(gameFolder, targets[index].Relative);
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.Copy(targets[index].Source, target, overwrite: true);

                if (index % 4 == 0)
                {
                    progress?.Report(new CoopProgress(
                        80 + (int)(index * 20.0 / total),
                        $"Устанавливаю мод… {index + 1}/{targets.Count}"));
                }
            }

            progress?.Report(new CoopProgress(100, "Мод установлен."));
            var layout = DescribeLayout(root);
            return new CoopInstallResult(
                true,
                false,
                $"CO-OP мод «{mod.Project}» установлен ({files.Count} файлов, {layout}).",
                null);
        }
        catch (Exception ex)
        {
            try
            {
                RollbackPending(game);
            }
            catch (Exception rollbackError)
            {
                return new CoopInstallResult(
                    false,
                    false,
                    "Ошибка установки: " + ex.Message
                    + "\nНе удалось откатить изменения: " + rollbackError.Message,
                    mod.PageUrl);
            }

            return new CoopInstallResult(
                false,
                false,
                "Ошибка установки мода: " + ex.Message,
                mod.PageUrl);
        }
    }

    private static bool LooksAutoInstallable(IReadOnlyList<string> files, string root)
    {
        var extensions = files
            .Select(path => Path.GetExtension(path).ToLowerInvariant())
            .ToList();

        if (files.Count == 1 && extensions[0] is ".exe" or ".msi")
        {
            return false;
        }

        var hasSource = files.Any(path =>
            path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase));

        var hasRuntime = files.Any(path =>
            path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || path.Contains("BepInEx", StringComparison.OrdinalIgnoreCase)
            || path.Contains("red4ext", StringComparison.OrdinalIgnoreCase)
            || path.Contains("plugins", StringComparison.OrdinalIgnoreCase)
            || path.Contains("Mods", StringComparison.OrdinalIgnoreCase)
            || path.Contains("bin", StringComparison.OrdinalIgnoreCase));

        if (hasSource && !hasRuntime)
        {
            return false;
        }

        var useful = extensions.Any(ext =>
            ext is ".dll" or ".exe" or ".asi" or ".pak" or ".ini" or ".json" or ".config"
                or ".xml" or ".lua" or ".reds" or ".archive" or ".bundle" or ".assets");
        return useful;
    }

    private static string FindContentRoot(string staging)
    {
        var entries = Directory.EnumerateFileSystemEntries(staging)
            .Where(entry => !MetaFiles.Contains(Path.GetFileName(entry)))
            .ToList();
        if (entries.Count == 1 && Directory.Exists(entries[0]))
        {
            return entries[0];
        }

        var directories = entries.Where(Directory.Exists).ToList();
        if (directories.Count == 1
            && entries.All(entry => Directory.Exists(entry)
                || MetaFiles.Contains(Path.GetFileName(entry)))
            && !GameRootContainers.Contains(Path.GetFileName(directories[0])))
        {
            return directories[0];
        }

        return staging;
    }

    private static string DescribeLayout(string root)
    {
        if (Directory.Exists(Path.Combine(root, "BepInEx"))
            || Directory.Exists(Path.Combine(root, "plugins"))
            || Directory.Exists(Path.Combine(root, "patchers")))
        {
            return "BepInEx";
        }

        return "корень игры";
    }

    private static string MapTarget(string relative, string root, CoopModInfo mod)
    {        var parts = relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return relative;
        }

        var top = parts[0];
        var rest = parts.Skip(1).ToArray();
        switch (top.ToLowerInvariant())
        {
            case "plugins":
                return Path.Combine(new[] { "BepInEx", "plugins" }.Concat(rest).ToArray());
            case "patchers":
                return Path.Combine(new[] { "BepInEx", "patchers" }.Concat(rest).ToArray());
            case "monomod":
                return Path.Combine(new[] { "BepInEx", "monomod" }.Concat(rest).ToArray());
            case "config":
                return Path.Combine(new[] { "BepInEx", "config" }.Concat(rest).ToArray());
        }

        var hasBepInExTree = Directory.Exists(Path.Combine(root, "BepInEx"));
        var hasPluginsTree = Directory.Exists(Path.Combine(root, "plugins"));
        if ((hasBepInExTree || hasPluginsTree)
            && parts.Length == 1
            && IsPluginFile(top))
        {
            return Path.Combine("BepInEx", "plugins", top);
        }

        if (!hasBepInExTree
            && !hasPluginsTree
            && parts.Length == 1
            && IsPluginFile(top)
            && !HasGameRootLayout(root))
        {
            var slug = string.IsNullOrWhiteSpace(mod.Project)
                ? SafeName(mod.Id)
                : SafeName(mod.Project);
            return Path.Combine("BepInEx", "plugins", slug, top);
        }

        return relative;
    }

    private static bool IsPluginFile(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".dll" or ".asi" or ".ini" or ".json" or ".config" or ".xml";
    }

    private static bool HasGameRootLayout(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || name.Equals("red4ext", StringComparison.OrdinalIgnoreCase)
                || name.Equals("r6", StringComparison.OrdinalIgnoreCase)
                || name.Equals("archive", StringComparison.OrdinalIgnoreCase)
                || name.Equals("mods", StringComparison.OrdinalIgnoreCase)
                || name.Equals("data", StringComparison.OrdinalIgnoreCase)
                || name.Equals("content", StringComparison.OrdinalIgnoreCase)
                || name.Equals("engine", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record CoopFileTarget(string Source, string Relative);

    private static void WriteManifest(string stateDirectory, CoopInstallManifest manifest)
    {
        Directory.CreateDirectory(stateDirectory);
        var path = Path.Combine(stateDirectory, "manifest.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private static string SafeCombine(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!target.StartsWith(
                fullRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Недопустимый путь в архиве мода: " + relative);
        }

        return target;
    }

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var name = new string(chars).Trim();
        return name.Length == 0 ? "mod" : name;
    }

    private static string SafeFileName(string value)
    {
        var name = Path.GetFileName(value);
        return SafeName(string.IsNullOrWhiteSpace(name) ? "mod.zip" : name);
    }

    private static bool TryGitHubRepo(string? url, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        owner = segments[0];
        repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        return owner.Length > 0 && repo.Length > 0;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0 (+https://coopanything.app)");
        return client;
    }
}
