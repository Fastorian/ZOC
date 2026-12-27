using System;
using System.Collections.Generic;
using System.IO;

namespace Zoc.Core;

/// <summary>
/// Локальные обложки треков: персональная для конкретного трека и глобальная
/// (для всех треков или только для треков без обложки). Сами файлы лежат в
/// data\track-covers, а реестр синхронизируется из настроек MusicViewModel.
/// </summary>
public static class TrackCoverRegistry
{
    private static readonly object Gate = new();
    private static Dictionary<string, string> _perTrack =
        new(StringComparer.OrdinalIgnoreCase);
    private static string _globalPath = string.Empty;
    private static string _globalScope = "all";

    public static void Configure(
        IReadOnlyDictionary<string, string>? perTrack,
        string? globalPath,
        string? globalScope)
    {
        lock (Gate)
        {
            _perTrack = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (perTrack is not null)
            {
                foreach (var pair in perTrack)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        _perTrack[pair.Key] = pair.Value;
                    }
                }
            }

            _globalPath = (globalPath ?? string.Empty).Trim();
            _globalScope = string.Equals(globalScope, "missing", StringComparison.OrdinalIgnoreCase)
                ? "missing"
                : "all";
        }
    }

    public static string? ResolvePerTrack(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        string? path;
        lock (Gate)
        {
            _perTrack.TryGetValue(key, out path);
        }

        return IsUsable(path) ? path : null;
    }

    public static string? Resolve(string key, bool hasOriginalCover)
    {
        string? custom = ResolvePerTrack(key);
        if (custom is not null)
        {
            return custom;
        }

        string globalPath;
        string scope;
        lock (Gate)
        {
            globalPath = _globalPath;
            scope = _globalScope;
        }

        if (!IsUsable(globalPath))
        {
            return null;
        }

        if (scope == "missing" && hasOriginalCover)
        {
            return null;
        }

        return globalPath;
    }

    private static bool IsUsable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
