using System;
using System.Collections.Generic;
using System.Linq;

namespace Zoc.Core;

public enum ModSource
{
    Thunderstore,
    Nexus,
    Local,
}

public sealed class ModCatalogItem
{
    public ModSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public string Category { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public double Rating { get; set; }
    public long Downloads { get; set; }
    public long FileSize { get; set; }
    public bool IsDeprecated { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string ReleasedAt { get; set; } = "";
    public List<string> Dependencies { get; set; } = new();
    public List<ModDependencyInfo> RequiredMods { get; set; } = new();

    public string UpdatedLabel => FormatDate(UpdatedAt);

    public string ReleasedLabel => FormatDate(ReleasedAt);

    private static string FormatDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed.ToLocalTime().ToString("dd.MM.yyyy")
            : string.Empty;
    }

    public string SourceLabel => Source switch
    {
        ModSource.Thunderstore => "Thunderstore",
        ModSource.Nexus => "NexusMods",
        _ => "Manual",
    };

    public string DownloadsLabel => Downloads <= 0
        ? "—"
        : Downloads >= 1_000_000
            ? $"{Downloads / 1_000_000.0:F1} млн"
            : Downloads >= 1000
                ? $"{Downloads / 1000.0:F1} тыс."
                : Downloads.ToString();

    public string SizeLabel => FileSize <= 0
        ? ""
        : FileSize >= 1024 * 1024
            ? $"{FileSize / 1024.0 / 1024.0:F1} МБ"
            : $"{FileSize / 1024.0:F0} КБ";

    public string RatingLabel => Rating <= 0 ? "—" : Rating.ToString("F1");
}

public sealed class InstalledMod
{
    public string Id { get; set; } = "";
    public ModSource Source { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public string ArchivePath { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public long Downloads { get; set; }
    public long FileSize { get; set; }
    public List<string> Dependencies { get; set; } = new();
    public List<ModDependencyInfo> RequiredMods { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public DateTime InstalledAt { get; set; } = DateTime.UtcNow;

    public string SourceLabel => Source switch
    {
        ModSource.Thunderstore => "Thunderstore",
        ModSource.Nexus => "NexusMods",
        _ => "Manual",
    };

    public string VersionLabel => string.IsNullOrWhiteSpace(Version) ? "—" : Version;

    public string SizeLabel => FileSize <= 0
        ? ""
        : FileSize >= 1024 * 1024
            ? $"{FileSize / 1024.0 / 1024.0:F1} МБ"
            : $"{FileSize / 1024.0:F0} КБ";

    public static InstalledMod FromCatalog(ModCatalogItem item, string archivePath) => new()
    {
        Id = item.Id,
        Source = item.Source,
        Slug = item.Slug,
        Name = item.Name,
        Author = item.Author,
        Version = item.Version,
        Description = item.Description,
        Category = item.Category,
        IconUrl = item.IconUrl,
        ArchivePath = archivePath,
        PageUrl = item.PageUrl,
        DownloadUrl = item.DownloadUrl,
        Downloads = item.Downloads,
        FileSize = item.FileSize,
        Dependencies = item.Dependencies?.ToList() ?? new(),
        RequiredMods = item.RequiredMods?.ToList() ?? new(),
        Enabled = true,
        InstalledAt = DateTime.UtcNow,
    };
}

public sealed class ModsLibraryFile
{
    public string GameKey { get; set; } = "";
    public List<InstalledMod> Mods { get; set; } = new();
}

public sealed record ThunderstoreCommunity(string Identifier, string Name);

public sealed record ThunderstoreProfileEntry(
    string FullName,
    string Version,
    bool Enabled);

public sealed record ThunderstoreProfileExportResult(
    string Code,
    int ModCount,
    int SkippedCount);

public sealed record ModInstallProgress(int Percent, string Status, bool Indeterminate = false);

public sealed record NexusSearchResult(
    IReadOnlyList<ModCatalogItem> Items,
    bool NeedsApiKey,
    string? Error,
    int Total = 0,
    int Page = 1,
    bool HasMore = false);

public sealed record ModsCatalogResult(
    IReadOnlyList<ModCatalogItem> Items,
    string? Community,
    string? NexusDomain,
    bool NeedsNexusKey,
    string? Error,
    int Total = 0,
    int Page = 1,
    bool HasMore = false);

public sealed record ModInstallResult(
    bool Success,
    int InstalledCount,
    IReadOnlyList<ModCatalogItem> ManualItems,
    string Message);

public sealed record ModsLaunchResult(
    bool Launched,
    string Message);

public sealed class ModPlanItem
{
    public ModCatalogItem Item { get; set; } = new();
    public bool IsDependency { get; set; }
    public bool IsLoader { get; set; }
    public bool IsInstalled { get; set; }
    public bool Manual { get; set; }
    public bool IsSelected { get; set; } = true;
}

public sealed class ModDependencyInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public long FileSize { get; set; }
}

public sealed class ModInstallPlan
{
    public List<ModPlanItem> Items { get; set; } = new();
    public List<ModCatalogItem> ManualItems { get; set; } = new();

    public bool HasDependencies => Items.Any(item => item.IsDependency);
    public bool HasMissing => Items.Any(item => !item.IsInstalled && item.IsSelected);

    public List<ModPlanItem> SelectedItems =>
        Items.Where(item => item.IsSelected).ToList();

    public List<ModCatalogItem> SelectedManualItems =>
        Items
            .Where(item => item.IsSelected && item.Manual && !item.IsInstalled)
            .Select(item => item.Item)
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
}
