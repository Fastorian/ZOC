using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Zoc.Core;

/// <summary>Каталог Thunderstore через Cyberstorm API: поиск, детали, загрузка, профили.</summary>
public sealed class ThunderstoreService
{
    private const string BaseUrl = "https://thunderstore.io";
    private const string ListingApi = "https://thunderstore.io/api/cyberstorm/listing/";
    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient DownloadHttp = CreateDownloadClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex VersionSuffix = new(
        @"^(?<slug>.+)-\d+\.\d+\.\d+(?:[-+].*)?$",
        RegexOptions.Compiled);

    private IReadOnlyList<ThunderstoreCommunity>? _communities;

    public static string CommunitiesCachePath =>
        Path.Combine(AppPaths.DataDir, "cache", "thunderstore-communities.json");

    public async Task<IReadOnlyList<ThunderstoreCommunity>> GetCommunitiesAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_communities is { Count: > 0 } && !force)
        {
            return _communities;
        }

        var cache = CommunitiesCachePath;
        if (!force && File.Exists(cache)
            && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < TimeSpan.FromDays(7))
        {
            try
            {
                var cached = JsonSerializer.Deserialize<List<ThunderstoreCommunity>>(
                    File.ReadAllText(cache), JsonOptions);
                if (cached is { Count: > 0 })
                {
                    _communities = cached;
                    return cached;
                }
            }
            catch (Exception)
            {
                // Перезагрузим с сайта.
            }
        }

        var result = new List<ThunderstoreCommunity>();
        string? next = BaseUrl + "/api/experimental/community/";
        try
        {
            while (!string.IsNullOrWhiteSpace(next) && result.Count < 2000)
            {
                var json = await Http.GetStringAsync(next, cancellationToken).ConfigureAwait(false);
                var page = JsonSerializer.Deserialize<CommunityPage>(json, JsonOptions);
                if (page?.Results is not null)
                {
                    foreach (var item in page.Results)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Identifier)
                            && !string.IsNullOrWhiteSpace(item.Name))
                        {
                            result.Add(new ThunderstoreCommunity(item.Identifier, item.Name));
                        }
                    }
                }

                next = page?.Pagination?.NextLink;
            }

            _communities = result;
            TryWriteCache(cache, result);
            return result;
        }
        catch (Exception)
        {
            if (File.Exists(cache))
            {
                try
                {
                    var cached = JsonSerializer.Deserialize<List<ThunderstoreCommunity>>(
                        File.ReadAllText(cache), JsonOptions);
                    if (cached is { Count: > 0 })
                    {
                        _communities = cached;
                        return cached;
                    }
                }
                catch (Exception)
                {
                    // Ниже вернём пустой список.
                }
            }

            _communities = Array.Empty<ThunderstoreCommunity>();
            return _communities;
        }
    }

    public static ThunderstoreCommunity? FindCommunity(
        IReadOnlyList<ThunderstoreCommunity> communities,
        string gameName)
    {
        var key = CoopCatalogService.NormalizeTitle(gameName);
        if (key.Length == 0)
        {
            return null;
        }

        var compactKey = key.Replace(" ", string.Empty, StringComparison.Ordinal);

        var exact = communities.FirstOrDefault(community =>
            CoopCatalogService.NormalizeTitle(community.Name) == key
            || CoopCatalogService.NormalizeTitle(community.Identifier) == key);
        if (exact is not null)
        {
            return exact;
        }

        var baseKey = RemoveEdition(key);
        var baseCompact = baseKey.Replace(" ", string.Empty, StringComparison.Ordinal);
        var result = communities.FirstOrDefault(community =>
                   {
                       var name = CoopCatalogService.NormalizeTitle(community.Name);
                       var identifier = CoopCatalogService.NormalizeTitle(community.Identifier);
                       return RemoveEdition(name) == baseKey
                              || RemoveEdition(identifier) == baseKey;
                   })
               ?? communities.FirstOrDefault(community =>
                   {
                       var name = CoopCatalogService.NormalizeTitle(community.Name)
                           .Replace(" ", string.Empty, StringComparison.Ordinal);
                       var identifier = CoopCatalogService.NormalizeTitle(community.Identifier)
                           .Replace(" ", string.Empty, StringComparison.Ordinal);
                       return name == compactKey || identifier == compactKey
                              || name == baseCompact || identifier == baseCompact;
                   });

        if (result is not null)
        {
            return result;
        }

        // Steam иногда отдаёт название как «R.E.P.O.», а Thunderstore — как «REPO».
        return compactKey switch
        {
            "repo" or "repor" => new ThunderstoreCommunity("repo", "R.E.P.O."),
            _ => null,
        };
    }

    public async Task<ThunderstoreSearchPage> SearchAsync(
        string community,
        string term,
        string sort,
        int page,
        CancellationToken cancellationToken)
    {
        var ordering = sort switch
        {
            "downloads" => "most-downloaded",
            "name" => "most-downloaded",
            "newest" => "last-updated",
            _ => "top-rated",
        };

        var url = ListingApi
                  + Uri.EscapeDataString(community)
                  + "/?page=" + Math.Max(1, page)
                  + "&ordering=" + ordering;
        if (!string.IsNullOrWhiteSpace(term))
        {
            url += "&q=" + Uri.EscapeDataString(term.Trim());
        }

        var json = await Http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<ListingPage>(json, JsonOptions)
                     ?? new ListingPage();

        var items = (result.Results ?? new List<ListingPreview>())
            .Where(item => !item.IsDeprecated && !item.IsNsfw)
            .Select(item => new ModCatalogItem
            {
                Source = ModSource.Thunderstore,
                Id = $"thunderstore:{community}:{item.Namespace}-{item.Name}",
                Slug = $"{item.Namespace}-{item.Name}",
                Name = item.Name,
                Author = item.Namespace,
                Description = item.Description,
                Version = "—",
                Category = item.Categories?.FirstOrDefault()?.Name ?? "",
                IconUrl = item.IconUrl,
                PageUrl = $"{BaseUrl}/c/{community}/p/{item.Namespace}/{item.Name}/",
                Rating = item.RatingCount,
                Downloads = item.DownloadCount,
                FileSize = item.Size,
                UpdatedAt = item.LastUpdated,
                ReleasedAt = item.CreatedAt,
            })
            .ToList();

        if (sort == "name")
        {
            items = items
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        else if (sort == "newest")
        {
            items = items
                .OrderByDescending(item => ParseDate(item.UpdatedAt) ?? DateTimeOffset.MinValue)
                .ThenByDescending(item => ParseDate(item.ReleasedAt) ?? DateTimeOffset.MinValue)
                .ToList();
        }

        static DateTimeOffset? ParseDate(string value) =>
            DateTimeOffset.TryParse(
                value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsed)
                ? parsed
                : null;

        return new ThunderstoreSearchPage(
            items,
            result.Count,
            page,
            !string.IsNullOrWhiteSpace(result.Next));
    }

    public async Task<ModCatalogItem> GetPackageDetailAsync(
        string community,
        string @namespace,
        string name,
        CancellationToken cancellationToken)
    {
        var url = ListingApi
                  + Uri.EscapeDataString(community)
                  + "/" + Uri.EscapeDataString(@namespace)
                  + "/" + Uri.EscapeDataString(name)
                  + "/";
        var json = await Http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        var detail = JsonSerializer.Deserialize<ListingDetail>(json, JsonOptions)
                     ?? throw new InvalidOperationException("Thunderstore вернул пустые данные мода.");

        var downloadUrl = detail.DownloadUrl;
        var version = detail.LatestVersionNumber;
        var latest = detail.Latest ?? detail.LatestVersion;
        var dependencies = detail.Dependencies?
            .Select(dependency =>
                $"{dependency.Namespace}-{dependency.Name}-{dependency.VersionNumber}")
            .ToList() ?? new List<string>();

        if (!string.IsNullOrWhiteSpace(latest?.DownloadUrl))
        {
            downloadUrl = latest.DownloadUrl;
        }

        if (!string.IsNullOrWhiteSpace(latest?.VersionNumber))
        {
            version = latest.VersionNumber;
        }
        else if (!string.IsNullOrWhiteSpace(latest?.Version))
        {
            version = latest.Version;
        }

        if (string.IsNullOrWhiteSpace(downloadUrl) && !string.IsNullOrWhiteSpace(version))
        {
            try
            {
                var versionDetail = await GetPackageVersionAsync(
                        community,
                        detail.Namespace,
                        detail.Name,
                        version,
                        cancellationToken)
                    .ConfigureAwait(false);
                downloadUrl = versionDetail.DownloadUrl;
                dependencies = versionDetail.Dependencies?.ToList() ?? dependencies;
            }
            catch (Exception)
            {
                // Оставим данные листинга: страница мода всё равно откроется.
            }
        }

        return new ModCatalogItem
        {
            Source = ModSource.Thunderstore,
            Id = $"thunderstore:{community}:{detail.Namespace}-{detail.Name}",
            Slug = $"{detail.Namespace}-{detail.Name}",
            Name = detail.Name,
            Author = detail.Namespace,
            Description = detail.Description,
            Version = version,
            Category = detail.Categories?.FirstOrDefault()?.Name ?? "",
            IconUrl = detail.IconUrl,
            PageUrl = $"{BaseUrl}/c/{community}/p/{detail.Namespace}/{detail.Name}/",
            DownloadUrl = downloadUrl,
            Rating = detail.RatingCount,
            Downloads = detail.DownloadCount,
            FileSize = detail.Size,
            Dependencies = dependencies,
        };
    }

    public async Task<ModCatalogItem> GetPackageDetailAsync(
        string community,
        ModCatalogItem item,
        CancellationToken cancellationToken) =>
        await GetPackageDetailAsync(community, item.Author, item.Name, cancellationToken)
            .ConfigureAwait(false);

    public async Task<ModCatalogItem?> GetPackageDetailByFullNameAsync(
        string community,
        string fullNameWithVersion,
        CancellationToken cancellationToken) =>
        await GetPackageDetailByFullNameAsync(
            community,
            fullNameWithVersion,
            ExtractVersion(fullNameWithVersion),
            cancellationToken).ConfigureAwait(false);

    public async Task<ModCatalogItem?> GetPackageDetailByFullNameAsync(
        string community,
        string fullNameWithVersion,
        string? version,
        CancellationToken cancellationToken)
    {
        var slug = StripVersion(fullNameWithVersion);
        var separator = slug.IndexOf('-');
        if (separator <= 0 || separator >= slug.Length - 1)
        {
            return null;
        }

        var @namespace = slug[..separator];
        var name = slug[(separator + 1)..];
        if (!string.IsNullOrWhiteSpace(version))
        {
            try
            {
                return await GetPackageVersionAsync(
                    community,
                    @namespace,
                    name,
                    version.Trim(),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Если точная версия недоступна — попробуем последнюю.
            }
        }

        try
        {
            return await GetPackageDetailAsync(community, @namespace, name, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<ModCatalogItem> GetPackageVersionAsync(
        string community,
        string @namespace,
        string name,
        string version,
        CancellationToken cancellationToken)
    {
        var url = $"{BaseUrl}/api/experimental/package/"
                  + $"{Uri.EscapeDataString(@namespace)}/"
                  + $"{Uri.EscapeDataString(name)}/"
                  + $"{Uri.EscapeDataString(version)}/";
        var json = await Http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        var detail = JsonSerializer.Deserialize<PackageVersionDetail>(json, JsonOptions)
                     ?? throw new InvalidOperationException("Thunderstore вернул пустые данные версии мода.");
        return new ModCatalogItem
        {
            Source = ModSource.Thunderstore,
            Id = $"thunderstore:{community}:{@namespace}-{name}",
            Slug = $"{@namespace}-{name}",
            Name = detail.Name.Length > 0 ? detail.Name : name,
            Author = string.IsNullOrWhiteSpace(detail.Namespace) ? @namespace : detail.Namespace,
            Description = detail.Description,
            Version = detail.VersionNumber,
            IconUrl = detail.Icon,
            PageUrl = $"{BaseUrl}/c/{community}/p/{@namespace}/{name}/",
            DownloadUrl = detail.DownloadUrl,
            FileSize = 0,
            Dependencies = detail.Dependencies ?? new List<string>(),
        };
    }

    public async Task<ModCatalogItem?> FindLoaderAsync(
        string community,
        CancellationToken cancellationToken)
    {
        foreach (var term in new[] { "BepInExPack", "MelonLoader" })
        {
            try
            {
                var page = await SearchAsync(community, term, "popular", 1, cancellationToken)
                    .ConfigureAwait(false);
                var found = page.Items.FirstOrDefault(item =>
                    item.Name.Contains("BepInExPack", StringComparison.OrdinalIgnoreCase)
                    || item.Name.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    return await GetPackageDetailAsync(community, found, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Попробуем следующий вариант.
            }
        }

        return null;
    }

    public async Task<ModCatalogItem> DownloadAsync(
        GameEntry game,
        ModCatalogItem item,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.DownloadUrl))
        {
            throw new InvalidOperationException("У этого мода нет ссылки на скачивание.");
        }

        var cacheDirectory = ModLibraryService.CacheDirectory(game);
        Directory.CreateDirectory(cacheDirectory);
        var fileName = SafeName(item.Id.Replace(':', '_')) + ".zip";
        var path = Path.Combine(cacheDirectory, fileName);
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            progress?.Report(new ModInstallProgress(100, "Уже скачано: " + item.Name));
            return item;
        }

        var temp = path + ".part";
        try
        {
            using var response = await DownloadHttp.GetAsync(
                item.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? item.FileSize;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var target = new FileStream(
                temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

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
                var percent = total > 0 ? (int)(readTotal * 100 / total) : 0;
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(new ModInstallProgress(
                        percent,
                        $"Скачиваю «{item.Name}»… " + (total > 0 ? $"{percent}%" : $"{readTotal / 1024 / 1024} МБ"),
                        Indeterminate: total == 0));
                }
            }

            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            await target.DisposeAsync().ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return item;
        }
        catch (Exception)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
                // Неполный файл удалится позже.
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<ThunderstoreProfileEntry>> ImportProfileCodeAsync(
        string code,
        CancellationToken cancellationToken)
    {
        code = code.Trim();
        if (!Guid.TryParse(code, out _))
        {
            throw new InvalidOperationException("Код профиля должен быть в формате UUID.");
        }

        var urls = new[]
        {
            $"{BaseUrl}/api/experimental/legacyprofile/get/{Uri.EscapeDataString(code)}/",
            $"{BaseUrl}/api/experimental/legacyprofile/get/{Uri.EscapeDataString(code)}",
            $"{BaseUrl}/api/cyberstorm/profile/{Uri.EscapeDataString(code)}/",
        };

        byte[]? bytes = null;
        HttpStatusCode? lastStatus = null;
        foreach (var url in urls)
        {
            try
            {
                using var response = await Http.GetAsync(url, cancellationToken)
                    .ConfigureAwait(false);
                lastStatus = response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var responseBytes = await response.Content
                    .ReadAsByteArrayAsync(cancellationToken)
                    .ConfigureAwait(false);
                var extracted = ExtractProfileArchive(responseBytes);
                if (extracted.Length > 0)
                {
                    bytes = extracted;
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                lastStatus = ex.StatusCode;
            }
            catch (Exception)
            {
                // Пробуем следующий адрес API.
            }
        }

        if (bytes is null || bytes.Length == 0)
        {
            throw new InvalidOperationException(
                lastStatus == HttpStatusCode.NotFound
                    ? "Код профиля не найден или устарел. Скопируйте код заново из r2modman "
                      + "или Thunderstore Mod Manager."
                    : "Не удалось скачать профиль Thunderstore. Проверьте подключение "
                      + "и повторите попытку.");
        }

        var temp = Path.Combine(Path.GetTempPath(), "zoc-profile-" + Guid.NewGuid().ToString("N") + ".r2z");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            using var archive = ZipFile.OpenRead(temp);
            var entry = archive.GetEntry("export.r2x")
                        ?? throw new InvalidOperationException("В профиле нет export.r2x.");
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var yaml = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            return ParseProfileYaml(yaml);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
                // Временный файл не критичен.
            }
        }
    }

    public async Task<string> ExportProfileCodeAsync(
        string profileName,
        IReadOnlyList<ThunderstoreProfileEntry> mods,
        CancellationToken cancellationToken)
    {
        if (mods.Count == 0)
        {
            throw new InvalidOperationException("Нет Thunderstore-модов для экспорта.");
        }

        var yaml = BuildExportYaml(profileName, mods);
        using var archiveStream = new MemoryStream();
        using (var zip = new ZipArchive(archiveStream, ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry("export.r2x", CompressionLevel.Optimal);
            await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            await writer.WriteAsync(yaml).ConfigureAwait(false);
        }

        archiveStream.Position = 0;

        // r2modman/Thunderstore ожидают не multipart-файл, а строку
        // "#r2modman\n" + base64(zip), отправленную как octet-stream.
        var payload = "#r2modman\n"
                      + Convert.ToBase64String(archiveStream.ToArray());
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var response = await Http.PostAsync(
            BaseUrl + "/api/experimental/legacyprofile/create/",
            content,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("key", out var key)
            && key.ValueKind == JsonValueKind.String)
        {
            var code = key.GetString() ?? string.Empty;
            if (code.Length > 0)
            {
                return code;
            }
        }

        throw new InvalidOperationException("Thunderstore не вернул код профиля.");
    }

    private static byte[] ExtractProfileArchive(byte[] body)
    {
        if (body.Length == 0)
        {
            return Array.Empty<byte>();
        }

        // Старый формат: текст "#r2modman" + base64.
        var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 32));
        const string prefix = "#r2modman";
        if (text.StartsWith(prefix, StringComparison.Ordinal))
        {
            var fullText = Encoding.UTF8.GetString(body);
            var base64 = fullText[prefix.Length..].Trim();
            try
            {
                return Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                return Array.Empty<byte>();
            }
        }

        // Новый формат: multipart/form-data с zip внутри.
        var start = IndexOf(body, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
        if (start < 0)
        {
            return Array.Empty<byte>();
        }

        var end = LastIndexOf(body, new byte[] { 0x0D, 0x0A, 0x2D, 0x2D }, start + 4);
        if (end <= start)
        {
            end = body.Length;
        }

        var result = new byte[end - start];
        Array.Copy(body, start, result, 0, result.Length);
        return result;
    }

    private static int IndexOf(byte[] source, byte[] pattern)
    {
        for (var index = 0; index <= source.Length - pattern.Length; index++)
        {
            var match = true;
            for (var offset = 0; offset < pattern.Length; offset++)
            {
                if (source[index + offset] != pattern[offset])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return index;
            }
        }

        return -1;
    }

    private static int LastIndexOf(byte[] source, byte[] pattern, int from)
    {
        for (var index = Math.Min(from, source.Length - pattern.Length); index >= 0; index--)
        {
            var match = true;
            for (var offset = 0; offset < pattern.Length; offset++)
            {
                if (source[index + offset] != pattern[offset])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return index;
            }
        }

        return -1;
    }

    private static string BuildExportYaml(
        string profileName,
        IReadOnlyList<ThunderstoreProfileEntry> mods)
    {
        var builder = new StringBuilder();
        builder.Append("profileName: ").AppendLine(YamlQuote(profileName));
        builder.AppendLine("mods:");
        foreach (var mod in mods)
        {
            var fullName = StripVersion(mod.FullName);
            var (major, minor, patch) = ParseVersion(mod.Version, mod.FullName);
            builder.Append("  - name: ").AppendLine(YamlQuote(fullName));
            builder.AppendLine("    version:");
            builder.Append("      major: ").AppendLine(major.ToString());
            builder.Append("      minor: ").AppendLine(minor.ToString());
            builder.Append("      patch: ").AppendLine(patch.ToString());
            builder.Append("    enabled: ").AppendLine(mod.Enabled ? "true" : "false");
        }

        return builder.ToString();
    }

    private static (int Major, int Minor, int Patch) ParseVersion(
        string version,
        string fullName)
    {
        var text = string.IsNullOrWhiteSpace(version) ? fullName : version;
        var match = Regex.Match(text, @"(?<!\d)(\d+)\.(\d+)\.(\d+)");
        if (!match.Success)
        {
            return (0, 0, 0);
        }

        return (
            int.TryParse(match.Groups[1].Value, out var major) ? major : 0,
            int.TryParse(match.Groups[2].Value, out var minor) ? minor : 0,
            int.TryParse(match.Groups[3].Value, out var patch) ? patch : 0);
    }

    private static string YamlQuote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    public static IReadOnlyList<ThunderstoreProfileEntry> ParseProfileYaml(string yaml)
    {
        var result = new List<ThunderstoreProfileEntry>();
        string? current = null;
        var enabled = true;
        var major = string.Empty;
        var minor = string.Empty;
        var patch = string.Empty;

        void Flush()
        {
            if (string.IsNullOrWhiteSpace(current))
            {
                return;
            }

            var name = current!.Trim();
            var version = "";
            var match = Regex.Match(name, @"^(?<slug>.+)-(?<version>\d+\.\d+\.\d+(?:[-+].*)?)$");
            var fullName = match.Success ? match.Groups["slug"].Value : name;
            if (match.Success)
            {
                version = match.Groups["version"].Value;
            }

            if (major.Length > 0 && minor.Length > 0 && patch.Length > 0)
            {
                version = $"{major}.{minor}.{patch}";
            }

            result.Add(new ThunderstoreProfileEntry(fullName, version, enabled));
            current = null;
            enabled = true;
            major = string.Empty;
            minor = string.Empty;
            patch = string.Empty;
        }

        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- name:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                current = trimmed["- name:".Length..].Trim().Trim('"', '\'');
                enabled = true;
            }
            else if (trimmed.StartsWith("name:", StringComparison.OrdinalIgnoreCase)
                     && !trimmed.StartsWith("profileName:", StringComparison.OrdinalIgnoreCase)
                     && current is null)
            {
                current = trimmed["name:".Length..].Trim().Trim('"', '\'');
                enabled = true;
            }
            else if (trimmed.StartsWith("major:", StringComparison.OrdinalIgnoreCase))
            {
                major = trimmed["major:".Length..].Trim();
            }
            else if (trimmed.StartsWith("minor:", StringComparison.OrdinalIgnoreCase))
            {
                minor = trimmed["minor:".Length..].Trim();
            }
            else if (trimmed.StartsWith("patch:", StringComparison.OrdinalIgnoreCase))
            {
                patch = trimmed["patch:".Length..].Trim();
            }
            else if (trimmed.StartsWith("enabled:", StringComparison.OrdinalIgnoreCase)
                     && current is not null)
            {
                var value = trimmed["enabled:".Length..].Trim();
                enabled = !value.Equals("false", StringComparison.OrdinalIgnoreCase)
                          && value != "0";
            }
        }

        Flush();
        return result;
    }

    public static string StripVersion(string fullName)
    {
        var match = VersionSuffix.Match(fullName);
        return match.Success ? match.Groups["slug"].Value : fullName;
    }

    private static string? ExtractVersion(string fullName)
    {
        var match = Regex.Match(
            fullName,
            @"(?<!\d)(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)$");
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string RemoveEdition(string value) =>
        Regex.Replace(
            value,
            @"\b(definitive|enhanced|complete|ultimate|premium|deluxe|gold|special|legendary|goty|remastered)\b",
            " ").Replace("  ", " ").Trim();

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var name = new string(chars).Trim();
        return name.Length == 0 ? "mods" : name;
    }

    private static void TryWriteCache(string path, object value)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception)
        {
            // Кеш не критичен.
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0 (+https://thunderstore.io)");
        return client;
    }

    private static HttpClient CreateDownloadClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0 (+https://thunderstore.io)");
        return client;
    }

    private sealed class CommunityPage
    {
        [JsonPropertyName("pagination")]
        public CommunityPagination? Pagination { get; set; }

        [JsonPropertyName("results")]
        public List<CommunityItem>? Results { get; set; }
    }

    private sealed class CommunityPagination
    {
        [JsonPropertyName("next_link")]
        public string? NextLink { get; set; }
    }

    private sealed class CommunityItem
    {
        [JsonPropertyName("identifier")]
        public string Identifier { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";
    }

    private sealed class ListingPage
    {
        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("next")]
        public string? Next { get; set; }

        [JsonPropertyName("results")]
        public List<ListingPreview>? Results { get; set; }
    }

    private sealed class ListingPreview
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("namespace")]
        public string Namespace { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("icon_url")]
        public string IconUrl { get; set; } = "";

        [JsonPropertyName("download_count")]
        public long DownloadCount { get; set; }

        [JsonPropertyName("rating_count")]
        public int RatingCount { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("is_deprecated")]
        public bool IsDeprecated { get; set; }

        [JsonPropertyName("is_nsfw")]
        public bool IsNsfw { get; set; }

        [JsonPropertyName("last_updated")]
        public string LastUpdated { get; set; } = "";

        [JsonPropertyName("datetime_created")]
        public string CreatedAt { get; set; } = "";

        [JsonPropertyName("is_pinned")]
        public bool IsPinned { get; set; }

        [JsonPropertyName("categories")]
        public List<ListingCategory>? Categories { get; set; }
    }

    private sealed class PackageVersionDetail
    {
        [JsonPropertyName("namespace")]
        public string Namespace { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("version_number")]
        public string VersionNumber { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("icon")]
        public string Icon { get; set; } = "";

        [JsonPropertyName("download_url")]
        public string DownloadUrl { get; set; } = "";

        [JsonPropertyName("website_url")]
        public string WebsiteUrl { get; set; } = "";

        [JsonPropertyName("dependencies")]
        public List<string>? Dependencies { get; set; }
    }

    private sealed class ListingDetail
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("namespace")]
        public string Namespace { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("icon_url")]
        public string IconUrl { get; set; } = "";

        [JsonPropertyName("download_url")]
        public string DownloadUrl { get; set; } = "";

        [JsonPropertyName("latest_version_number")]
        public string LatestVersionNumber { get; set; } = "";

        [JsonPropertyName("latest")]
        public ListingLatest? Latest { get; set; }

        [JsonPropertyName("latest_version")]
        public ListingLatest? LatestVersion { get; set; }

        [JsonPropertyName("download_count")]
        public long DownloadCount { get; set; }

        [JsonPropertyName("rating_count")]
        public int RatingCount { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("dependencies")]
        public List<ListingDependency>? Dependencies { get; set; }

        [JsonPropertyName("categories")]
        public List<ListingCategory>? Categories { get; set; }
    }

    private sealed class ListingLatest
    {
        [JsonPropertyName("version_number")]
        public string VersionNumber { get; set; } = "";

        [JsonPropertyName("download_url")]
        public string DownloadUrl { get; set; } = "";

        [JsonPropertyName("version")]
        public string Version { get; set; } = "";
    }

    private sealed class ListingDependency
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("namespace")]
        public string Namespace { get; set; } = "";

        [JsonPropertyName("version_number")]
        public string VersionNumber { get; set; } = "";
    }

    private sealed class ListingCategory
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";
    }
}

public sealed record ThunderstoreSearchPage(
    IReadOnlyList<ModCatalogItem> Items,
    int Total,
    int Page,
    bool HasMore);
