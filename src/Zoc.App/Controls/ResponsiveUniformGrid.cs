using System;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace Zoc.App.Controls;

/// <summary>
/// UniformGrid, который сам выбирает число колонок по доступной ширине.
/// Нужен для карточек DNS: на широком окне 3 колонки, на узком — 2 или 1.
/// </summary>
public sealed class ResponsiveUniformGrid : UniformGrid
{
    public static readonly DependencyProperty MinItemWidthProperty =
        DependencyProperty.Register(
            nameof(MinItemWidth),
            typeof(double),
            typeof(ResponsiveUniformGrid),
            new FrameworkPropertyMetadata(300.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MaximumColumnsProperty =
        DependencyProperty.Register(
            nameof(MaximumColumns),
            typeof(int),
            typeof(ResponsiveUniformGrid),
            new FrameworkPropertyMetadata(3, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth
    {
        get => (double)GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    public int MaximumColumns
    {
        get => (int)GetValue(MaximumColumnsProperty);
        set => SetValue(MaximumColumnsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxColumns = Math.Max(1, MaximumColumns);
        var minWidth = Math.Max(80.0, MinItemWidth);
        var width = availableSize.Width;

        var columns = double.IsInfinity(width) || width <= 0
            ? maxColumns
            : Math.Clamp((int)Math.Floor(width / minWidth), 1, maxColumns);

        if (Columns != columns)
        {
            Columns = columns;
        }

        return base.MeasureOverride(availableSize);
    }
}
