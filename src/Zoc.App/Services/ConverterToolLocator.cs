using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Zoc.Core;

namespace Zoc.App.Services;

public enum ConverterTool
{
    Ffmpeg,
    Pandoc,
    LibreOffice,
    Qpdf,
}

/// <summary>Finds the external programs used by the converter (FFmpeg, Pandoc, LibreOffice).</summary>
public sealed class ConverterToolLocator
{
    public static ConverterToolLocator Shared { get; } = new();

    private readonly Dictionary<ConverterTool, string?> _cache = new();
    private readonly string _appDir;

    public ConverterToolLocator(string? appDir = null)
    {
        _appDir = appDir ?? AppContext.BaseDirectory;
    }

    public static string DownloadFolder =>
        Path.Combine(AppPaths.WritableRoot, "tools");

    public string? Find(ConverterTool tool)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(tool, out var path) && path is not null)
            {
                if (IsUsable(path))
                {
                    return path;
                }

                _cache.Remove(tool);
            }

            var found = Locate(tool);
            if (found is not null && IsUsable(found))
            {
                _cache[tool] = found;
                return found;
            }

            return null;
        }
    }

    private static bool IsUsable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024)
            {
                return false;
            }

            // Обрезанный/частично скачанный exe не должен считаться
            // установленным — иначе кнопка переустановки исчезает.
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = File.OpenRead(path);
                var header = new byte[2];
                return stream.Read(header, 0, 2) == 2
                       && header[0] == (byte)'M'
                       && header[1] == (byte)'Z';
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool Has(ConverterTool tool) => Find(tool) is not null;

    public bool IsBundled(ConverterTool tool) =>
        Find(tool) is { } path
        && path.StartsWith(
            Path.Combine(_appDir, "tools") + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    public void Refresh()
    {
        lock (_cache)
        {
            _cache.Clear();
        }
    }

    public static string DisplayName(ConverterTool tool) => tool switch
    {
        ConverterTool.Ffmpeg => "FFmpeg",
        ConverterTool.Pandoc => "Pandoc",
        ConverterTool.Qpdf => "QPDF",
        _ => "LibreOffice",
    };

    public static string Description(ConverterTool tool) => tool switch
    {
        ConverterTool.Ffmpeg => "Аудио и видео",
        ConverterTool.Pandoc => "Документы (DOCX, Markdown, EPUB…)",
        ConverterTool.Qpdf => "PDF-инструменты (объединение, разделение, поворот)",
        _ => "DOC, PPTX, ODS и конвертация в PDF",
    };

    public static string InstallId(ConverterTool tool) => tool switch
    {
        ConverterTool.Ffmpeg => "Gyan.FFmpeg",
        ConverterTool.Pandoc => "JohnMacFarlane.Pandoc",
        ConverterTool.Qpdf => "QPDF.QPDF",
        _ => "TheDocumentFoundation.LibreOffice",
    };

    private string? Locate(ConverterTool tool)
    {
        var exe = tool switch
        {
            ConverterTool.Ffmpeg => "ffmpeg",
            ConverterTool.Pandoc => "pandoc",
            ConverterTool.Qpdf => "qpdf",
            _ => "soffice",
        };

        var candidates = new List<string>();
        var bundledName = exe + ".exe";
        candidates.Add(Path.Combine(_appDir, "tools", bundledName));
        candidates.Add(Path.Combine(_appDir, bundledName));
        candidates.Add(Path.Combine(DownloadFolder, bundledName));
        candidates.Add(Path.Combine(DownloadFolder, exe, bundledName));

        if (tool == ConverterTool.LibreOffice)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(local, "Programs", "LibreOffice", "program", "soffice.com"));
            candidates.Add(Path.Combine(local, "Programs", "LibreOffice", "program", "soffice.exe"));
            candidates.Add(Path.Combine(local, "Programs", "LibreOfficePortable", "App", "libreoffice", "program", "soffice.com"));
            candidates.Add(Path.Combine(local, "LibreOffice", "program", "soffice.com"));
            candidates.Add(Path.Combine(DownloadFolder, "libreoffice", "program", "soffice.com"));

            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     })
            {
                if (string.IsNullOrEmpty(root))
                {
                    continue;
                }

                candidates.Add(Path.Combine(root, "LibreOffice", "program", "soffice.com"));
                candidates.Add(Path.Combine(root, "LibreOffice", "program", "soffice.exe"));
            }
        }

        if (tool == ConverterTool.Pandoc)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(local, "Pandoc", "pandoc.exe"));
            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     })
            {
                if (!string.IsNullOrEmpty(root))
                {
                    candidates.Add(Path.Combine(root, "Pandoc", "pandoc.exe"));
                }
            }
        }

        var wingetLinks = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WinGet",
            "Links");
        candidates.Add(Path.Combine(wingetLinks, exe + ".exe"));

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Portable builds unpack into a versioned sub-folder (ffmpeg-7.1-full_build\bin\ffmpeg.exe).
        var names = tool == ConverterTool.LibreOffice
            ? new[] { "soffice.com", "soffice.exe" }
            : new[] { exe + ".exe" };
        foreach (var root in new[] { Path.Combine(_appDir, "tools"), DownloadFolder })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var name in names)
            {
                try
                {
                    var found = Directory
                        .EnumerateFiles(root, name, SearchOption.AllDirectories)
                        .FirstOrDefault();
                    if (found is not null)
                    {
                        return found;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Папка инструментов недоступна.
                }
            }
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        pathVariable += Path.PathSeparator
                        + (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "")
                        + Path.PathSeparator
                        + (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "");
        foreach (var directory in pathVariable.Split(
                     Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var trimmed = directory.Trim().Trim('"');
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    var full = Path.Combine(trimmed, name);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
                catch (ArgumentException)
                {
                    // Некорректная запись PATH.
                }
            }
        }

        return null;
    }
}

