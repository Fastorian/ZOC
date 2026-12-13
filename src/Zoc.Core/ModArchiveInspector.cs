using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Zoc.Core;

public sealed record ModArchiveInfo(
    string Name,
    string Version,
    string Author,
    string Description,
    string Layout);

/// <summary>
/// Разбирает zip-архив мода: читает manifest.json, ищет иконку и
/// определяет, в какую часть игры его нужно раскладывать.
/// </summary>
public static class ModArchiveInspector
{
    private static readonly HashSet<string> MetaFiles = new(StringComparer.OrdinalIgnoreCase)
    {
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

    private static readonly HashSet<string> BepInExRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "bepinex",
        "plugins",
        "patchers",
        "monomod",
        "config",
    };

    private static readonly HashSet<string> GameRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "red4ext",
        "r6",
        "archive",
        "mods",
        "data",
        "content",
        "engine",
        "pak",
        "paks",
    };

    public static ModArchiveInfo Inspect(string archivePath)
    {
        try
        {
            var names = ArchiveHelper.ListEntries(archivePath)
                .Select(entry => entry.Path)
                .ToList();

            var manifest = ReadManifest(archivePath);
            var fallbackName = Path.GetFileNameWithoutExtension(archivePath);
            var name = string.IsNullOrWhiteSpace(manifest.Name) ? fallbackName : manifest.Name;
            var version = string.IsNullOrWhiteSpace(manifest.Version)
                ? string.Empty
                : manifest.Version;

            return new ModArchiveInfo(
                name.Trim(),
                version.Trim(),
                string.IsNullOrWhiteSpace(manifest.Author) ? "Manual" : manifest.Author.Trim(),
                manifest.Description.Trim(),
                DetectLayout(names));
        }
        catch (Exception)
        {
            return new ModArchiveInfo(
                Path.GetFileNameWithoutExtension(archivePath),
                string.Empty,
                "Manual",
                string.Empty,
                "неизвестно");
        }
    }

    private static string DetectLayout(IReadOnlyList<string> names)
    {
        var useful = names
            .Where(value => !MetaFiles.Contains(Path.GetFileName(value)))
            .ToList();
        if (useful.Count == 0)
        {
            return "неизвестно";
        }

        return DetectLayoutCore(useful, 0);
    }

    private static string DetectLayoutCore(IReadOnlyList<string> names, int depth)
    {
        if (depth > 3)
        {
            return "корень игры";
        }

        var top = names
            .Select(value => value.Split('/')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (top.Any(name => BepInExRoots.Contains(name)))
        {
            return top.Any(name =>
                    name.Equals("plugins", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("bepinex", StringComparison.OrdinalIgnoreCase))
                ? "BepInEx/plugins"
                : "BepInEx";
        }

        if (top.Any(name => GameRoots.Contains(name)))
        {
            return "корень игры";
        }

        if (top.Count == 1 && names.All(value => value.Contains('/')))
        {
            var prefix = top[0] + "/";
            var inner = names
                .Where(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(value => value[prefix.Length..])
                .ToList();
            if (inner.Count > 0)
            {
                return DetectLayoutCore(inner, depth + 1);
            }
        }

        var extensions = names
            .Select(value => Path.GetExtension(value).ToLowerInvariant())
            .Where(value => value.Length > 0)
            .Distinct()
            .ToList();
        if (extensions.Count > 0
            && extensions.All(ext => ext is ".dll" or ".asi" or ".ini" or ".json"
                or ".config" or ".xml"))
        {
            return "BepInEx/plugins";
        }

        return "корень игры";
    }

    private static (string Name, string Version, string Author, string Description) ReadManifest(
        string archivePath)
    {
        try
        {
            var entries = ArchiveHelper.ListEntries(archivePath);
            var entry = entries
                .Where(item => Path.GetFileName(item.Path)
                    .Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Path.Count(ch => ch == '/'))
                .FirstOrDefault();
            if (entry is null)
            {
                return (string.Empty, string.Empty, string.Empty, string.Empty);
            }

            var text = ArchiveHelper.ReadEntryText(archivePath, entry.Path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return (string.Empty, string.Empty, string.Empty, string.Empty);
            }

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            string Read(string name) =>
                root.TryGetProperty(name, out var property)
                && property.ValueKind == JsonValueKind.String
                    ? property.GetString() ?? string.Empty
                    : string.Empty;

            return (
                Read("name"),
                Read("version_number"),
                Read("namespace"),
                Read("description"));
        }
        catch (Exception)
        {
            return (string.Empty, string.Empty, string.Empty, string.Empty);
        }
    }
}
