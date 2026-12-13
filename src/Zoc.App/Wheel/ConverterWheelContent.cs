using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Zoc.Core;
using Zoc.App.ViewModels;

namespace Zoc.App.Wheel;

public enum ConverterWheelKind
{
    Convert,
    Tools,
    Actions,
}

public sealed class WheelSlice
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public string Glyph { get; init; } = string.Empty;
    public bool IsFormat { get; init; }
    public bool IsFavorite { get; init; }
}

/// <summary>Chooses which wheel and which slices apply to a set of dragged files.</summary>
public static class ConverterWheelContent
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "webp", "avif", "tiff", "tif", "bmp", "gif", "ico",
        "heic", "heif", "dng", "cr2", "cr3", "nef", "arw", "raf", "orf", "rw2",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "m4v", "mov", "mkv", "webm", "avi", "wmv", "flv", "mpg", "mpeg", "m2ts", "ts", "3gp",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "wav", "flac", "ogg", "oga", "opus", "m4a", "aac", "aiff", "aif", "wma", "alac",
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "doc", "docx", "odt", "rtf", "md", "markdown", "html", "htm", "txt", "epub", "tex",
    };

    private static readonly HashSet<string> SlideExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ppt", "pptx", "odp", "key",
    };

    private static readonly HashSet<string> SheetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "xls", "xlsx", "ods", "csv", "tsv",
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "srt", "vtt", "ass", "ssa", "sub",
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "zip", "tar", "gz", "tgz", "bz2", "xz", "7z", "rar", "cab", "iso",
    };

    public static string GroupFor(string path)
    {
        if (Directory.Exists(path))
        {
            return ConverterCatalog.Archives;
        }

        var name = Path.GetFileName(path);
        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
        {
            return ConverterCatalog.Archives;
        }

        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (ImageExtensions.Contains(extension))
        {
            return ConverterCatalog.Images;
        }

        if (VideoExtensions.Contains(extension))
        {
            return ConverterCatalog.Video;
        }

        if (AudioExtensions.Contains(extension))
        {
            return ConverterCatalog.Audio;
        }

        if (extension == "pdf")
        {
            return ConverterCatalog.Pdf;
        }

        if (DocumentExtensions.Contains(extension))
        {
            return ConverterCatalog.Documents;
        }

        if (SlideExtensions.Contains(extension))
        {
            return ConverterCatalog.Slides;
        }

        if (SheetExtensions.Contains(extension))
        {
            return ConverterCatalog.Spreadsheets;
        }

        if (SubtitleExtensions.Contains(extension))
        {
            return ConverterCatalog.Subtitles;
        }

        if (ArchiveExtensions.Contains(extension))
        {
            return ConverterCatalog.Archives;
        }

        return ConverterCatalog.Anything;
    }

    public static string GroupName(string key) =>
        ConverterCatalog.Groups.FirstOrDefault(group => group.Key == key).Name ?? "Файлы";

    private static bool CanExtract(string path)
    {
        if (Directory.Exists(path))
        {
            return false;
        }

        var name = Path.GetFileName(path);
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".xz", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<WheelSlice> Build(
        ConverterWheelKind kind,
        IReadOnlyList<string> paths,
        ConverterSettings settings)
    {
        var group = kind == ConverterWheelKind.Actions
            ? ConverterCatalog.Anything
            : GroupFor(paths.FirstOrDefault() ?? string.Empty);
        var wheelKey = kind switch
        {
            ConverterWheelKind.Convert => "convert",
            ConverterWheelKind.Tools => "tools",
            _ => "actions",
        };

        var definitions = new List<ConverterOperationDef>();
        definitions.AddRange(ConverterCatalog.Build()
            .Where(operation => operation.Wheel == wheelKey && operation.Group == group));

        if (group == ConverterCatalog.Archives
            && paths.FirstOrDefault() is { } archivePath
            && !CanExtract(archivePath))
        {
            definitions.RemoveAll(operation => operation.Id == "archive.extract");
        }

        foreach (var preset in settings.Presets)
        {
            var presetGroup = preset.Kind switch
            {
                ConverterPresetKind.Video => ConverterCatalog.Video,
                ConverterPresetKind.Audio => ConverterCatalog.Audio,
                _ => ConverterCatalog.Images,
            };
            var presetWheel = preset.Format == ConverterPreset.SameFormat ? "tools" : "convert";
            if (presetGroup != group || presetWheel != wheelKey)
            {
                continue;
            }

            definitions.Add(new ConverterOperationDef(
                "preset." + preset.Id,
                presetWheel,
                presetGroup,
                ConverterViewModel.PresetLabel(preset),
                ConverterViewModel.PresetSummary(preset),
                preset.Kind switch
                {
                    ConverterPresetKind.Video => "\uE714",
                    ConverterPresetKind.Audio => "\uE8D6",
                    _ => "\uE91B",
                }));
        }

        var favorites = settings.FavoriteOperations;
        var hidden = new HashSet<string>(settings.HiddenOperations, StringComparer.OrdinalIgnoreCase);
        return definitions
            .Where(definition => !hidden.Contains(definition.Id))
            .Select((definition, index) => new
            {
                Definition = definition,
                Index = index,
                Favorite = favorites.FindIndex(id =>
                    string.Equals(id, definition.Id, StringComparison.OrdinalIgnoreCase)),
            })
            .OrderBy(item => item.Favorite < 0 ? int.MaxValue : item.Favorite)
            .ThenBy(item => item.Index)
            .Select(item => new WheelSlice
            {
                Id = item.Definition.Id,
                Label = item.Definition.Label,
                Subtitle = item.Definition.Subtitle ?? string.Empty,
                Glyph = item.Definition.Glyph,
                IsFormat = item.Definition.IsFormat,
                IsFavorite = item.Favorite >= 0,
            })
            .ToList();
    }
}
