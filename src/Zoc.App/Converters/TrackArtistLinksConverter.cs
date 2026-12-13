using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Data;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App.Converters;

/// <summary>Строит список кликабельных исполнителей для любого трека.</summary>
public sealed class TrackArtistLinksConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var track = value switch
        {
            VkAudioTrack direct => direct,
            MusicTrackRow row => row.Track,
            _ => null,
        };

        return track is null
            ? Array.Empty<ArtistLink>()
            : new MusicTrackRow(track, "другой").ArtistLinks;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
