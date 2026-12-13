using System;
using System.Windows;
using System.Windows.Media;

namespace Zoc.App.Controls;

/// <summary>Вертикальный индикатор громкости в виде пиксельных точек.</summary>
public sealed class DotVolumeMeter : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(DotVolumeMeter),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DotCountProperty = DependencyProperty.Register(
        nameof(DotCount),
        typeof(int),
        typeof(DotVolumeMeter),
        new FrameworkPropertyMetadata(16, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int DotCount
    {
        get => (int)GetValue(DotCountProperty);
        set => SetValue(DotCountProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var count = Math.Max(4, DotCount);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 2 || height < 2)
        {
            return;
        }

        var gap = 3.0;
        var dotHeight = Math.Max(2.0, (height - gap * (count - 1)) / count);
        var filled = (int)Math.Round(Math.Clamp(Value / 100.0, 0, 1) * count);
        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
        var empty = TryFindResource("LineBrush") as Brush ?? Brushes.Gray;
        var emptyBrush = empty.Clone();
        emptyBrush.Opacity = 0.32;
        emptyBrush.Freeze();

        for (var i = 0; i < count; i++)
        {
            var y = height - (i + 1) * dotHeight - i * gap;
            var brush = i < filled ? accent : emptyBrush;
            dc.DrawRoundedRectangle(
                brush,
                null,
                new Rect(0, y, width, dotHeight),
                2,
                2);
        }
    }
}
