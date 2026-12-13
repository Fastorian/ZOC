using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Zoc.App.Controls;

/// <summary>Горизонтальный пиксельный регулятор громкости в стиле обложек.</summary>
public sealed class HorizontalDotVolume : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(HorizontalDotVolume),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty DotCountProperty = DependencyProperty.Register(
        nameof(DotCount),
        typeof(int),
        typeof(HorizontalDotVolume),
        new FrameworkPropertyMetadata(18, FrameworkPropertyMetadataOptions.AffectsRender));

    public HorizontalDotVolume()
    {
        Cursor = Cursors.Hand;
        Focusable = false;
        Height = 14;
    }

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
        var count = Math.Max(6, DotCount);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 4 || height < 4)
        {
            return;
        }

        // Прозрачная заливка делает кликабельной всю полосу, включая промежутки между точками.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var gap = 2.0;
        var dotWidth = Math.Max(2.0, (width - gap * (count - 1)) / count);
        var filled = (int)Math.Round(Math.Clamp(Value / 100.0, 0, 1) * count);
        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
        var empty = TryFindResource("LineBrush") as Brush ?? Brushes.Gray;
        var emptyBrush = empty.Clone();
        emptyBrush.Opacity = 0.32;
        emptyBrush.Freeze();

        for (var i = 0; i < count; i++)
        {
            var x = i * (dotWidth + gap);
            var brush = i < filled ? accent : emptyBrush;
            dc.DrawRoundedRectangle(
                brush,
                null,
                new Rect(x, 0, dotWidth, height),
                2,
                2);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        CaptureMouse();
        SetFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            SetFromPoint(e.GetPosition(this));
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Delta == 0)
        {
            return;
        }

        var step = e.Delta > 0 ? 5.0 : -5.0;
        Value = Math.Clamp(Value + step, 0, 100);
        e.Handled = true;
    }

    private void SetFromPoint(Point point)
    {
        if (ActualWidth <= 0)
        {
            return;
        }

        Value = Math.Clamp(point.X / ActualWidth, 0, 1) * 100.0;
    }
}
