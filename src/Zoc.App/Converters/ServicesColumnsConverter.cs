using System;
using System.Globalization;
using System.Windows.Data;

namespace Zoc.App.Converters;

/// <summary>
/// Сколько плиток сервисов помещается в одну строку. Максимум — 7,
/// минимум — 1. Ширина плитки не опускается ниже MinTileWidth,
/// поэтому на узком окне плиток в строке становится меньше.
/// </summary>
public sealed class ServicesColumnsConverter : IValueConverter
{
    public int MaxColumns { get; set; } = 7;

    public double MinTileWidth { get; set; } = 150;

    public double Gap { get; set; } = 8;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || double.IsNaN(width) || width <= 0)
        {
            return MaxColumns;
        }

        var columns = (int)Math.Floor((width + Gap) / (MinTileWidth + Gap));
        return Math.Clamp(columns, 1, MaxColumns);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
