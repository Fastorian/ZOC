using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConverterPresetKind
{
    Image,
    Video,
    Audio,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConverterVideoQuality
{
    High,
    Medium,
    Small,
}

/// <summary>A user-created converter template (for example "JPG 70 %, max 1920 px").</summary>
public sealed class ConverterPreset
{
    public const string SameFormat = "same";

    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("kind")] public ConverterPresetKind Kind { get; set; } = ConverterPresetKind.Image;
    [JsonPropertyName("format")] public string Format { get; set; } = "jpg";
    [JsonPropertyName("quality")] public int Quality { get; set; } = 85;
    [JsonPropertyName("max_side")] public int? MaxSide { get; set; }
    [JsonPropertyName("percent")] public int? Percent { get; set; }
    [JsonPropertyName("grayscale")] public bool Grayscale { get; set; }
    [JsonPropertyName("strip_metadata")] public bool StripMetadata { get; set; }
    [JsonPropertyName("height")] public int? Height { get; set; }
    [JsonPropertyName("video_quality")] public ConverterVideoQuality VideoQuality { get; set; } = ConverterVideoQuality.Medium;
    [JsonPropertyName("mute")] public bool Mute { get; set; }
    [JsonPropertyName("bitrate")] public int Bitrate { get; set; } = 192;
}

/// <summary>Settings for the converter section: circular-menu customisation, templates and output choices.</summary>
public sealed class ConverterSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("convert_key")] public string ConvertKey { get; set; } = "Shift";
    [JsonPropertyName("tools_key")] public string ToolsKey { get; set; } = "Ctrl";
    [JsonPropertyName("actions_key")] public string ActionsKey { get; set; } = "Alt";

    [JsonPropertyName("hidden_operations")] public List<string> HiddenOperations { get; set; } = new();
    [JsonPropertyName("favorite_operations")] public List<string> FavoriteOperations { get; set; } = new();
    [JsonPropertyName("presets")] public List<ConverterPreset> Presets { get; set; } = new();

    [JsonPropertyName("jpeg_quality")] public int JpegQuality { get; set; } = 90;
    [JsonPropertyName("compress_quality")] public int CompressQuality { get; set; } = 70;
    [JsonPropertyName("pdf_dpi")] public int PdfDpi { get; set; } = 300;

    [JsonPropertyName("output_directory")] public string OutputDirectory { get; set; } = "";
    [JsonPropertyName("reveal_result")] public bool RevealResult { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public void Normalize()
    {
        HiddenOperations = (HiddenOperations ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        FavoriteOperations = (FavoriteOperations ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var hidden = new HashSet<string>(HiddenOperations, StringComparer.OrdinalIgnoreCase);
        FavoriteOperations = FavoriteOperations
            .Where(id => !hidden.Contains(id))
            .ToList();

        Presets ??= new List<ConverterPreset>();
        for (var index = Presets.Count - 1; index >= 0; index--)
        {
            var preset = Presets[index];
            if (preset is null)
            {
                Presets.RemoveAt(index);
                continue;
            }

            if (string.IsNullOrWhiteSpace(preset.Id))
            {
                preset.Id = Guid.NewGuid().ToString("N")[..10];
            }

            preset.Id = preset.Id.Trim();
            preset.Name = (preset.Name ?? string.Empty).Trim();
            preset.Format = (preset.Format ?? string.Empty).Trim().ToLowerInvariant();
            if (!Enum.IsDefined(typeof(ConverterPresetKind), preset.Kind))
            {
                preset.Kind = ConverterPresetKind.Image;
            }

            if (!Enum.IsDefined(typeof(ConverterVideoQuality), preset.VideoQuality))
            {
                preset.VideoQuality = ConverterVideoQuality.Medium;
            }

            if (!IsValidFormat(preset.Kind, preset.Format))
            {
                preset.Format = preset.Kind switch
                {
                    ConverterPresetKind.Video => "mp4",
                    ConverterPresetKind.Audio => "mp3",
                    _ => "jpg",
                };
            }

            preset.Quality = Math.Clamp(preset.Quality, 30, 100);
            preset.Bitrate = Snap(preset.Bitrate, new[] { 96, 128, 192, 256, 320 });
            if (preset.MaxSide is { } maxSide)
            {
                preset.MaxSide = Snap(maxSide, new[] { 800, 1280, 1920, 3840 });
                preset.Percent = null;
            }
            else if (preset.Percent is not null)
            {
                preset.Percent = 50;
            }

            if (preset.Height is { } height)
            {
                preset.Height = Snap(height, new[] { 480, 720, 1080 });
            }
        }

        OutputDirectory = (OutputDirectory ?? string.Empty).Trim();
        ConvertKey = WheelHotkey.NormalizeOrDefault(ConvertKey, WheelHotkey.DefaultConvert);
        ToolsKey = WheelHotkey.NormalizeOrDefault(ToolsKey, WheelHotkey.DefaultTools);
        ActionsKey = WheelHotkey.NormalizeOrDefault(ActionsKey, WheelHotkey.DefaultActions);
        EnsureUniqueHotkeys();
        JpegQuality = Math.Clamp(JpegQuality, 50, 100);
        CompressQuality = Math.Clamp(CompressQuality, 30, 95);
        PdfDpi = Math.Clamp(PdfDpi, 72, 600);
    }

    private void EnsureUniqueHotkeys()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ConvertKey = UniqueHotkey(ConvertKey, used);
        ToolsKey = UniqueHotkey(ToolsKey, used);
        ActionsKey = UniqueHotkey(ActionsKey, used);
    }

    private static string UniqueHotkey(string key, HashSet<string> used)
    {
        if (string.Equals(key, WheelHotkey.None, StringComparison.OrdinalIgnoreCase))
        {
            return WheelHotkey.None;
        }

        return used.Add(key) ? key : WheelHotkey.None;
    }

    private static bool IsValidFormat(ConverterPresetKind kind, string format) => kind switch
    {
        ConverterPresetKind.Video => format is "mp4" or "webm",
        ConverterPresetKind.Audio => format is "mp3" or "m4a" or "opus" or "flac",
        _ => format is "same" or "jpg" or "png" or "webp" or "avif",
    };

    private static int Snap(int value, IReadOnlyList<int> options) =>
        options.OrderBy(option => Math.Abs(option - value)).First();
}
