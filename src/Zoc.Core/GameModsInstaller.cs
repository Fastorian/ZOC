using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

/// <summary>
/// Временно раскладывает включённые моды по папке игры и полностью
/// откатывает изменения после выхода из игры.
/// </summary>
public static class GameModsInstaller
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly HashSet<string> PackageMetaFiles = new(StringComparer.OrdinalIgnoreCase)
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

    private static readonly HashSet<string> GameRootContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "bepinex",
        "plugins",
        "patchers",
        "monomod",
        "config",
    };

    private static readonly HashSet<string> GameLayoutContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "red4ext",
        "r6",
        "archive",
        "mods",
        "data",
        "content",
        "engine",
    };

    public static bool HasPending(GameEntry game) =>
        File.Exists(ModLibraryService.ManifestPath(game));

    public static async Task<CoopInstallResult> ApplyAsync(
        GameEntry game,
        IReadOnlyList<InstalledMod> library,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var gameFolder = CoopModInstaller.GetGameFolder(game);
        if (gameFolder is null)
        {
            return new CoopInstallResult(false, false, "Папка игры не найдена.", null);
        }

        var enabled = library
            .Where(mod => mod.Enabled && !string.IsNullOrWhiteSpace(mod.ArchivePath))
            .ToList();
        if (enabled.Count == 0)
        {
            return new CoopInstallResult(false, false, "Нет включённых модов для запуска.", null);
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
                "Не удалось отключить предыдущий набор модов: " + ex.Message,
                null);
        }

        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "zoc-mods-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var staging = Path.Combine(tempRoot, "staging");
            Directory.CreateDirectory(staging);

            for (var index = 0; index < enabled.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mod = enabled[index];
                progress?.Report(new ModInstallProgress(
                    (int)(index * 60.0 / enabled.Count),
                    $"Готовлю «{mod.Name}»… {index + 1}/{enabled.Count}"));

                if (!File.Exists(mod.ArchivePath))
                {
                    throw new InvalidOperationException(
                        $"Архив мода «{mod.Name}» не найден. Удалите его и установите заново.");
                }

                var packageDir = Path.Combine(tempRoot, "pkg-" + index);
                Directory.CreateDirectory(packageDir);
                await Task.Run(
                    () => ArchiveHelper.ExtractToDirectory(mod.ArchivePath, packageDir),
                    cancellationToken).ConfigureAwait(false);

                var contentRoot = FindContentRoot(packageDir);
                var loader = IsLoaderPackage(mod, contentRoot);
                CopyPackageContent(mod, contentRoot, staging, loader, cancellationToken);
            }

            progress?.Report(new ModInstallProgress(65, "Устанавливаю моды в папку игры…"));
            var result = await Task.Run(
                () => InstallStagingTree(game, gameFolder, staging, enabled, progress),
                cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                return result;
            }

            progress?.Report(new ModInstallProgress(100, "Моды установлены."));
            return result;
        }
        catch (Exception ex)
        {
            try
            {
                RollbackPending(game);
            }
            catch (Exception)
            {
                // Оставим состояние для повторной попытки.
            }

            return new CoopInstallResult(false, false, "Ошибка подготовки модов: " + ex.Message, null);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (Exception)
            {
                // Временные файлы не критичны.
            }
        }
    }

    public static string? RollbackPending(GameEntry game)
    {
        var manifestPath = ModLibraryService.ManifestPath(game);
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
            throw new InvalidOperationException("Не удалось прочитать состояние модов: " + ex.Message, ex);
        }

        if (manifest is null)
        {
            throw new InvalidOperationException("Состояние модов повреждено.");
        }

        var gameFolder = manifest.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder))
        {
            gameFolder = CoopModInstaller.GetGameFolder(game) ?? string.Empty;
        }

        if (gameFolder.Length == 0)
        {
            throw new InvalidOperationException("Папка игры для отката модов не найдена.");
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
                "Моды отключены не полностью: " + string.Join("; ", errors.Take(4)));
        }

        try
        {
            Directory.Delete(ModLibraryService.StateDirectory(game), recursive: true);
        }
        catch (Exception)
        {
            // Манифест уже мог быть удалён.
        }

        return $"Моды отключены ({manifest.ModName}).";
    }

    private static CoopInstallResult InstallStagingTree(
        GameEntry game,
        string gameFolder,
        string staging,
        IReadOnlyList<InstalledMod> mods,
        IProgress<ModInstallProgress>? progress)
    {
        var stateDirectory = ModLibraryService.StateDirectory(game);
        var backupDirectory = Path.Combine(stateDirectory, "backup");
        Directory.CreateDirectory(backupDirectory);

        var manifest = new CoopInstallManifest
        {
            ModId = "mods-profile",
            ModName = mods.Count == 1 ? mods[0].Name : $"{mods.Count} модов",
            GameKey = ModLibraryService.GameKey(game),
            GameName = game.Name,
            GameDirectory = gameFolder,
            InstalledAt = DateTime.UtcNow.ToString("O"),
        };

        var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).ToList();
        if (files.Count == 0)
        {
            return new CoopInstallResult(false, false, "В выбранных модах нет файлов для установки.", null);
        }

        var createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                var relative = Path.GetRelativePath(staging, file);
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

                if (index % 8 == 0)
                {
                    progress?.Report(new ModInstallProgress(
                        65 + (int)(index * 15.0 / files.Count),
                        $"Проверяю файлы… {index + 1}/{files.Count}"));
                }
            }

            manifest.CreatedDirectories = createdDirectories.ToList();
            WriteManifest(stateDirectory, manifest);

            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                var relative = Path.GetRelativePath(staging, file);
                var target = SafeCombine(gameFolder, relative);
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.Copy(file, target, overwrite: true);
                if (index % 8 == 0)
                {
                    progress?.Report(new ModInstallProgress(
                        80 + (int)(index * 20.0 / files.Count),
                        $"Устанавливаю файлы… {index + 1}/{files.Count}"));
                }
            }

            return new CoopInstallResult(
                true,
                false,
                $"Установлено модов: {mods.Count}, файлов: {files.Count}.",
                null);
        }
        catch (Exception ex)
        {
            try
            {
                RollbackPending(game);
            }
            catch (Exception)
            {
                // Состояние останется для ручного отката.
            }

            return new CoopInstallResult(false, false, "Ошибка установки модов: " + ex.Message, null);
        }
    }

    private static void CopyPackageContent(
        InstalledMod mod,
        string contentRoot,
        string staging,
        bool loader,
        CancellationToken cancellationToken)
    {
        if (loader)
        {
            CopyDirectory(contentRoot, staging, cancellationToken);
            return;
        }

        var slug = string.IsNullOrWhiteSpace(mod.Slug)
            ? mod.Author + "-" + mod.Name
            : mod.Slug;
        var hasBepInExTree = Directory.Exists(Path.Combine(contentRoot, "BepInEx"));
        var hasPluginsTree = Directory.Exists(Path.Combine(contentRoot, "plugins"));
        var hasGameRootLayout = Directory.EnumerateDirectories(contentRoot)
            .Any(directory => GameLayoutContainers.Contains(Path.GetFileName(directory)));
        var looseTarget = hasBepInExTree || hasPluginsTree
            ? Path.Combine("BepInEx", "plugins")
            : Path.Combine("BepInEx", "plugins", ModLibraryService.SafeName(slug));

        foreach (var entry in Directory.EnumerateFileSystemEntries(contentRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (File.Exists(entry))
            {
                if (PackageMetaFiles.Contains(name))
                {
                    continue;
                }

                var fileTarget = hasGameRootLayout
                    ? Path.Combine(staging, name)
                    : Path.Combine(staging, looseTarget, name);
                CopyFileToStaging(entry, fileTarget);
                continue;
            }

            switch (name.ToLowerInvariant())
            {
                case "bepinex":
                    CopyDirectory(entry, Path.Combine(staging, "BepInEx"), cancellationToken);
                    break;
                case "plugins":
                    CopyDirectory(entry, Path.Combine(staging, "BepInEx", "plugins"), cancellationToken);
                    break;
                case "patchers":
                    CopyDirectory(entry, Path.Combine(staging, "BepInEx", "patchers"), cancellationToken);
                    break;
                case "monomod":
                    CopyDirectory(entry, Path.Combine(staging, "BepInEx", "monomod"), cancellationToken);
                    break;
                case "config":
                    CopyDirectory(entry, Path.Combine(staging, "BepInEx", "config"), cancellationToken);
                    break;
                default:
                    CopyDirectory(
                        entry,
                        hasGameRootLayout
                            ? Path.Combine(staging, name)
                            : Path.Combine(staging, looseTarget, name),
                        cancellationToken);
                    break;
            }
        }
    }

    private static void CopyDirectory(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            CopyFileToStaging(file, Path.Combine(destination, relative));
        }
    }

    private static void CopyFileToStaging(string source, string destination)
    {
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Copy(source, destination, overwrite: true);
    }

    private static bool IsLoaderPackage(InstalledMod mod, string contentRoot)
    {
        var name = (mod.Name + " " + mod.Id + " " + mod.Slug).ToLowerInvariant();
        if (name.Contains("bepinexpack")
            || name.Contains("bepinex")
            || name.Contains("melonloader")
            || name.Contains("doorstop"))
        {
            return true;
        }

        return File.Exists(Path.Combine(contentRoot, "winhttp.dll"))
               || File.Exists(Path.Combine(contentRoot, "doorstop_config.ini"))
               || File.Exists(Path.Combine(contentRoot, "BepInEx", "core", "BepInEx.Preloader.dll"));
    }

    private static string FindContentRoot(string packageDir)
    {
        var entries = Directory.EnumerateFileSystemEntries(packageDir).ToList();
        if (entries.Count == 1 && Directory.Exists(entries[0]))
        {
            return entries[0];
        }

        var directories = entries.Where(Directory.Exists).ToList();
        if (directories.Count == 1
            && entries.All(entry => Directory.Exists(entry)
                || PackageMetaFiles.Contains(Path.GetFileName(entry))))
        {
            var candidate = directories[0];
            // Папки BepInEx/plugins/patchers — это уже структура игры,
            // их нельзя «разворачивать» как обёртку пакета.
            if (!GameRootContainers.Contains(Path.GetFileName(candidate))
                && !GameLayoutContainers.Contains(Path.GetFileName(candidate))
                && Directory.EnumerateFileSystemEntries(candidate).Any())
            {
                return candidate;
            }
        }

        return packageDir;
    }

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
            throw new InvalidOperationException("Недопустимый путь в моде: " + relative);
        }

        return target;
    }
}
