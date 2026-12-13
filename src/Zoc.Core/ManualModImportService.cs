using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed record ManualModImportResult(
    bool Success,
    string Message,
    string Name,
    string Layout);

/// <summary>
/// Импорт мода перетаскиванием: принимает zip-архив или папку,
/// кладёт архив в локальную библиотеку и добавляет запись с источником Manual.
/// </summary>
public static class ManualModImportService
{
    public static async Task<ManualModImportResult> ImportAsync(
        GameEntry game,
        string path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ManualModImportResult(false, "Пустой путь к моду.", string.Empty, string.Empty);
        }

        var isDirectory = Directory.Exists(path);
        var extension = File.Exists(path)
            ? Path.GetExtension(path).ToLowerInvariant()
            : string.Empty;
        var isArchive = File.Exists(path)
                        && extension is ".zip" or ".7z" or ".rar";
        if (!isDirectory && !isArchive)
        {
            return new ManualModImportResult(
                false,
                "Поддерживаются архивы .zip, .7z, .rar и папки с модом.",
                Path.GetFileName(path),
                string.Empty);
        }

        var cacheDirectory = ModLibraryService.CacheDirectory(game);
        Directory.CreateDirectory(cacheDirectory);
        var baseName = isDirectory
            ? Path.GetFileName(path.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "manual-mod";
        }

        var archivePath = Path.Combine(
            cacheDirectory,
            ModLibraryService.SafeName(baseName) + "-manual" + (isDirectory ? ".zip" : extension));

        try
        {
            if (isDirectory)
            {
                if (!Directory.EnumerateFileSystemEntries(path).Any())
                {
                    return new ManualModImportResult(
                        false,
                        "Папка мода пуста.",
                        baseName,
                        string.Empty);
                }

                if (File.Exists(archivePath))
                {
                    File.Delete(archivePath);
                }

                await Task.Run(
                    () => ZipFile.CreateFromDirectory(
                        path,
                        archivePath,
                        CompressionLevel.Optimal,
                        includeBaseDirectory: false),
                    cancellationToken).ConfigureAwait(false);
            }
            else if (!string.Equals(
                         Path.GetFullPath(path),
                         Path.GetFullPath(archivePath),
                         StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(path, archivePath, overwrite: true);
            }

            var info = ModArchiveInspector.Inspect(archivePath);
            var archiveName = Path.GetFileNameWithoutExtension(archivePath);
            var name = string.IsNullOrWhiteSpace(info.Name)
                       || info.Name.Equals(archiveName, StringComparison.OrdinalIgnoreCase)
                ? baseName
                : info.Name;
            if (name.EndsWith("-manual", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^7];
            }
            var slug = ModLibraryService.SafeName(name);
            var id = "manual:" + slug.ToLowerInvariant();
            var item = new ModCatalogItem
            {
                Source = ModSource.Local,
                Id = id,
                Slug = slug,
                Name = name,
                Author = "Manual",
                Version = string.IsNullOrWhiteSpace(info.Version) ? "manual" : info.Version,
                Description = info.Description,
                FileSize = new FileInfo(archivePath).Length,
            };

            var installed = ModLibraryService.AddOrUpdate(game, item, archivePath);
            ModLibraryService.SetEnabled(game, new[] { id }, enabled: true);

            var icon = ModLibraryService.TryExtractIcon(game, installed);
            if (!string.IsNullOrWhiteSpace(icon))
            {
                var mods = ModLibraryService.Load(game);
                var saved = mods.FirstOrDefault(mod =>
                    mod.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (saved is not null)
                {
                    saved.IconUrl = icon;
                    ModLibraryService.Save(game, mods);
                }
            }

            var layout = string.IsNullOrWhiteSpace(info.Layout) ? "неизвестно" : info.Layout;
            return new ManualModImportResult(
                true,
                $"Добавлен мод «{name}» · источник Manual · установка: {layout}",
                name,
                layout);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ManualModImportResult(
                false,
                "Не удалось добавить мод: " + ex.Message,
                baseName,
                string.Empty);
        }
    }
}
