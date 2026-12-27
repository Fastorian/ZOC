using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App.Converters;

/// <summary>Строит список кликабельных исполнителей для любого трека.</summary>
public sealed class TrackArtistLinksConverter : IValueConverter
{
    // Ссылки исполнителей не зависят от строки списка — строим один раз на трек,
    // чтобы рециклинг контейнеров при прокрутке не пересоздавал их заново.
    private static readonly ConditionalWeakTable<VkAudioTrack, IReadOnlyList<ArtistLink>> Cache = new();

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
            : Cache.GetValue(track, static item => new MusicTrackRow(item, "другой").ArtistLinks);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
