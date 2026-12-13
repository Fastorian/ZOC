using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Zoc.Core;

/// <summary>Локальная библиотека скачанных модов для каждой игры.</summary>
public static class ModLibraryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string RootDirectory => Path.Combine(AppPaths.DataDir, "mods");

    public static string GameKey(GameEntry game) =>
        SafeName(game.Launcher + "_" + game.Id);

    public static string GameDirectory(GameEntry game) =>
        Path.Combine(RootDirectory, GameKey(game));

    public static string LibraryPath(GameEntry game) =>
        Path.Combine(GameDirectory(game), "library.json");

    public static string CacheDirectory(GameEntry game) =>
        Path.Combine(GameDirectory(game), "cache");

    public static string StateDirectory(GameEntry game) =>
        Path.Combine(GameDirectory(game), "state");

    public static string ManifestPath(GameEntry game) =>
        Path.Combine(StateDirectory(game), "manifest.json");

    public static List<InstalledMod> Load(GameEntry game)
    {
        try
        {
            var path = LibraryPath(game);
            if (!File.Exists(path))
            {
                return new List<InstalledMod>();
            }

            var file = JsonSerializer.Deserialize<ModsLibraryFile>(
                File.ReadAllText(path, Encoding.UTF8),
                JsonOptions);
            return file?.Mods ?? new List<InstalledMod>();
        }
        catch (Exception)
        {
            return new List<InstalledMod>();
        }
    }

    public static void Save(GameEntry game, IEnumerable<InstalledMod> mods)
    {
        var directory = GameDirectory(game);
        Directory.CreateDirectory(directory);
        var file = new ModsLibraryFile
        {
            GameKey = GameKey(game),
            Mods = mods.OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        };
        var path = LibraryPath(game);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(
            temp,
            JsonSerializer.Serialize(file, JsonOptions),
            new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    public static InstalledMod AddOrUpdate(
        GameEntry game,
        ModCatalogItem catalog,
        string archivePath)
    {
        var mods = Load(game);
        var existing = mods.FirstOrDefault(mod =>
            mod.Id.Equals(catalog.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = InstalledMod.FromCatalog(catalog, archivePath);
            mods.Add(existing);
        }
        else
        {
            existing.Name = catalog.Name;
            existing.Author = catalog.Author;
            existing.Version = catalog.Version;
            existing.Description = catalog.Description;
            existing.Category = catalog.Category;
            existing.IconUrl = catalog.IconUrl;
            existing.ArchivePath = archivePath;
            existing.PageUrl = catalog.PageUrl;
            existing.DownloadUrl = catalog.DownloadUrl;
            existing.Downloads = catalog.Downloads;
            existing.FileSize = catalog.FileSize;
            existing.Dependencies = catalog.Dependencies.ToList();
            existing.InstalledAt = DateTime.UtcNow;
        }

        Save(game, mods);
        return existing;
    }

    public static bool Remove(GameEntry game, string id)
    {
        var mods = Load(game);
        var removed = mods.RemoveAll(mod =>
            mod.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed)
        {
            Save(game, mods);
        }

        return removed;
    }

    public static void SetEnabled(GameEntry game, IEnumerable<string> ids, bool enabled)
    {
        var set = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mods = Load(game);
        foreach (var mod in mods.Where(mod => set.Contains(mod.Id)))
        {
            mod.Enabled = enabled;
        }

        Save(game, mods);
    }

    public static void DeleteArchive(InstalledMod mod)
    {
        try
        {
            if (File.Exists(mod.ArchivePath))
            {
                File.Delete(mod.ArchivePath);
            }
        }
        catch (Exception)
        {
            // Архив может быть занят.
        }
    }

    /// <summary>
    /// Достаёт icon.png из zip-архива мода в локальный кеш.
    /// Это позволяет показывать миниатюры даже для старых записей библиотеки,
    /// которые были сохранены до появления поля IconUrl.
    /// </summary>
    public static string TryExtractIcon(GameEntry game, InstalledMod mod)
    {
        if (!string.IsNullOrWhiteSpace(mod.IconUrl)
            || string.IsNullOrWhiteSpace(mod.ArchivePath)
            || !File.Exists(mod.ArchivePath))
        {
            return string.Empty;
        }

        try
        {
            var entries = ArchiveHelper.ListEntries(mod.ArchivePath);
            var entry = entries
                .Where(item => Path.GetFileName(item.Path)
                    .Equals("icon.png", StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Path.Count(ch => ch == '/'))
                .FirstOrDefault();
            if (entry is null)
            {
                return string.Empty;
            }

            var iconDirectory = Path.Combine(GameDirectory(game), "icons");
            Directory.CreateDirectory(iconDirectory);
            var path = Path.Combine(
                iconDirectory,
                SafeName(mod.Id.Replace(':', '_')) + ".png");
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                var bytes = ArchiveHelper.ReadEntryBytes(mod.ArchivePath, entry.Path);
                if (bytes is not null)
                {
                    File.WriteAllBytes(path, bytes);
                }
            }

            return File.Exists(path) ? path : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var name = new string(chars).Trim();
        return name.Length == 0 ? "game" : name;
    }
}
