using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SharpCompress.Archives;

namespace Zoc.Core;

public sealed record ArchiveEntryInfo(string Path, long Size);

/// <summary>
/// Р•РґРёРЅР°СЏ СЂР°СЃРїР°РєРѕРІРєР° zip, 7z Рё rar С‡РµСЂРµР· SharpCompress.
/// </summary>
public static class ArchiveHelper
{
    public static IReadOnlyList<ArchiveEntryInfo> ListEntries(string archivePath)
    {
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        return archive.Entries
            .Where(entry => !entry.IsDirectory && !string.IsNullOrWhiteSpace(entry.Key))
            .Select(entry => new ArchiveEntryInfo(
                Normalize(entry.Key!),
                entry.Size))
            .ToList();
    }

    public static void ExtractToDirectory(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            var relative = Normalize(entry.Key!);
            var target = SafeCombine(destination, relative);
            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var source = entry.OpenEntryStream();
            using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(file);
        }
    }

    public static string? ReadEntryText(string archivePath, string entryName)
    {
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        var entry = FindEntry(archive, entryName);
        if (entry is null)
        {
            return null;
        }

        using var stream = entry.OpenEntryStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static byte[]? ReadEntryBytes(string archivePath, string entryName)
    {
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        var entry = FindEntry(archive, entryName);
        if (entry is null)
        {
            return null;
        }

        using var stream = entry.OpenEntryStream();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static IArchiveEntry? FindEntry(IArchive archive, string entryName)
    {
        var normalized = Normalize(entryName);
        return archive.Entries.FirstOrDefault(entry =>
            !entry.IsDirectory
            && !string.IsNullOrWhiteSpace(entry.Key)
            && Normalize(entry.Key!).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            ?? archive.Entries.FirstOrDefault(entry =>
                !entry.IsDirectory
                && !string.IsNullOrWhiteSpace(entry.Key)
                && Path.GetFileName(Normalize(entry.Key!))
                    .Equals(Path.GetFileName(normalized), StringComparison.OrdinalIgnoreCase));
    }

    public static string Normalize(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static string SafeCombine(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(
                fullRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Недопустимый путь в архиве мода: " + relative);
        }

        return target;
    }
}

