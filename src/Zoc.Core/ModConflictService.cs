using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Zoc.Core;

public sealed record ModConflict(
    string Title,
    string Detail,
    IReadOnlyList<string> ModIds);

/// <summary>
/// Проверяет установленные моды на одинаковые DLL, разные версии
/// одного мода и отсутствующие зависимости.
/// </summary>
public static class ModConflictService
{
    public static IReadOnlyList<ModConflict> Analyze(GameEntry game)
    {
        var mods = ModLibraryService.Load(game);
        var conflicts = new List<ModConflict>();

        var byName = mods
            .GroupBy(mod => mod.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group
                .Select(mod => mod.Version)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() > 1)
            .ToList();
        foreach (var group in byName)
        {
            conflicts.Add(new ModConflict(
                "Несколько версий одного мода",
                $"{string.Join(", ", group.Select(mod => mod.Version))} — {group.Key}",
                group.Select(mod => mod.Id).ToList()));
        }

        var dllOwners = new Dictionary<string, List<InstalledMod>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods.Where(mod => mod.Enabled
                                              && !string.IsNullOrWhiteSpace(mod.ArchivePath)
                                              && File.Exists(mod.ArchivePath)))
        {
            try
            {
                foreach (var entry in ArchiveHelper.ListEntries(mod.ArchivePath))
                {
                    if (!entry.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var fileName = Path.GetFileName(entry.Path);
                    if (!dllOwners.TryGetValue(fileName, out var owners))
                    {
                        owners = new List<InstalledMod>();
                        dllOwners[fileName] = owners;
                    }

                    if (!owners.Any(owner =>
                            owner.Id.Equals(mod.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        owners.Add(mod);
                    }
                }
            }
            catch (Exception)
            {
                // Битый архив покажет отдельная проверка установки.
            }
        }

        foreach (var pair in dllOwners.Where(pair => pair.Value.Count > 1))
        {
            conflicts.Add(new ModConflict(
                "Одинаковые DLL",
                $"{pair.Key}: {string.Join(", ", pair.Value.Select(mod => mod.Name))}",
                pair.Value.Select(mod => mod.Id).ToList()));
        }

        var installedNames = mods
            .Select(mod => string.IsNullOrWhiteSpace(mod.Slug) ? mod.Name : mod.Slug)
            .Select(ThunderstoreService.StripVersion)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in mods.Where(mod => mod.Source == ModSource.Thunderstore))
        {
            foreach (var dependency in mod.Dependencies)
            {
                var name = ThunderstoreService.StripVersion(dependency);
                if (name.Length > 0 && !installedNames.Contains(name))
                {
                    conflicts.Add(new ModConflict(
                        "Не хватает зависимости",
                        $"«{mod.Name}» требует {name}",
                        new[] { mod.Id }));
                }
            }
        }

        return conflicts
            .GroupBy(conflict => conflict.Title + "|" + conflict.Detail, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ModConflict(
                group.First().Title,
                group.First().Detail,
                group.SelectMany(conflict => conflict.ModIds)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()))
            .ToList();
    }
}
