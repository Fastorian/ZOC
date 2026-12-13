using System;
using System.Collections.Generic;
using System.Linq;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Строка объединённого списка поиска: любимый трек или результат по ВК.</summary>
public sealed class MusicTrackRow
{
    public MusicTrackRow(VkAudioTrack track, string section)
    {
        Track = track;
        Section = section;
        ArtistLinks = BuildArtistLinks(track);
    }

    public VkAudioTrack Track { get; }
    public string Section { get; }
    public bool IsFavoriteSection => Section == "Любимые";
    public IReadOnlyList<ArtistLink> ArtistLinks { get; }

    private static IReadOnlyList<ArtistLink> BuildArtistLinks(VkAudioTrack track)
    {
        var names = track.MainArtists?
            .Select(artist => artist.Name?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();

        if (names.Count <= 1)
        {
            var split = track.DisplayArtist
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (split.Count > names.Count)
            {
                names = split;
            }
        }

        if (names.Count == 0)
        {
            names.Add(track.DisplayArtist);
        }

        return names
            .Select((name, index) => new ArtistLink(
                name!,
                track,
                index == names.Count - 1))
            .ToList();
    }
}
