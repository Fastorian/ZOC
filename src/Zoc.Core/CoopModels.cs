using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Zoc.Core;

/// <summary>Один кооперативный проект с сайта coopanything.app.</summary>
public sealed class CoopModInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Project { get; set; } = "";
    public string Console { get; set; } = "mod";
    public string Stage { get; set; } = "";
    public string Quality { get; set; } = "";
    public int CoopPct { get; set; }
    public string? Repo { get; set; }
    public string? Website { get; set; }
    public List<string> OtherUrls { get; set; } = new();
    public string? Version { get; set; }
    public string? Summary { get; set; }
    public string? Requires { get; set; }
    public string? Toolchain { get; set; }
    public string? Team { get; set; }
    public string? Players { get; set; }
    public string? QaLabel { get; set; }
    public string? Updated { get; set; }

    [JsonIgnore]
    public bool IsGap => string.Equals(Console, "gap", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(Stage, "wanted", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string KindShort => Console switch
    {
        "mod" => "MOD",
        "fork" => "FORK",
        "framework" => "TOOL",
        "official" => "OFFICIAL",
        "decomp-port" => "DECOMP",
        "emulator-netplay" => "NETPLAY",
        _ => "—",
    };

    [JsonIgnore]
    public string KindLabel => Console switch
    {
        "mod" => "Мод",
        "fork" => "Fork / порт",
        "framework" => "Framework / инструмент",
        "official" => "Официальный режим",
        "decomp-port" => "Decomp-порт",
        "emulator-netplay" => "Emulator netplay",
        _ => "Проект",
    };

    [JsonIgnore]
    public string StageLabel => Stage switch
    {
        "released" => "Играбельно",
        "beta" => "Частично",
        "development" => "В разработке",
        "abandoned" => "Заброшено",
        _ => Stage,
    };

    [JsonIgnore]
    public string CoopLabel => $"{CoopPct}%";

    [JsonIgnore]
    public string PageUrl =>
        FirstHttpUrl(Repo, Website, OtherUrls.FirstOrDefault()) ?? string.Empty;

    [JsonIgnore]
    public string VersionLabel => string.IsNullOrWhiteSpace(Version) ? "без версии" : Version!;

    private static string? FirstHttpUrl(params string?[] values) =>
        values.FirstOrDefault(value =>
            !string.IsNullOrWhiteSpace(value)
            && value.StartsWith("http", StringComparison.OrdinalIgnoreCase));
}

public sealed record CoopCatalogResult(
    IReadOnlyList<CoopModInfo> Mods,
    bool Loaded,
    string? Error);

public sealed record CoopProgress(int Percent, string Status, bool Indeterminate = false);

public sealed record CoopDownloadInfo(
    string Url,
    string FileName,
    string Source,
    bool IsArchive,
    string? PageUrl);

public sealed record CoopInstallResult(
    bool Success,
    bool NeedsManualInstall,
    string Message,
    string? PageUrl);

public sealed record CoopLaunchResult(
    bool Launched,
    bool NeedsManualInstall,
    string Message,
    string? PageUrl);

public sealed class CoopInstallManifest
{
    public string ModId { get; set; } = "";
    public string ModName { get; set; } = "";
    public string GameKey { get; set; } = "";
    public string GameName { get; set; } = "";
    public string GameDirectory { get; set; } = "";
    public string InstalledAt { get; set; } = "";
    public List<string> AddedFiles { get; set; } = new();
    public List<string> CreatedDirectories { get; set; } = new();
    public List<CoopBackupFile> Backups { get; set; } = new();
}

public sealed class CoopBackupFile
{
    public string RelativePath { get; set; } = "";
    public string BackupPath { get; set; } = "";
}
