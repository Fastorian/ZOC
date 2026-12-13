using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Zoc.App.Converters;

/// <summary>
/// Уменьшает доступную ширину текста, чтобы RenderTransform-увеличение
/// активной строки не обрезалось по краям контейнера.
/// </summary>
public sealed class ScaledTextWidthConverter : IValueConverter
{
    public double Scale { get; set; } = 1.24;
    public double SideMargin { get; set; } = 40;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double width && width > 0)
        {
            return Math.Max(140, (width - SideMargin) / Math.Max(1.0, Scale));
        }

        return DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
