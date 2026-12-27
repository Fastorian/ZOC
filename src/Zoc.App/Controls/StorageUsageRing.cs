using System;
using System.Windows;
using System.Windows.Media;

namespace Zoc.App.Controls;

/// <summary>Круговой индикатор заполнения хранилища.</summary>
public sealed class StorageUsageRing : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(StorageUsageRing),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness),
        typeof(double),
        typeof(StorageUsageRing),
        new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(StorageUsageRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush),
        typeof(Brush),
        typeof(StorageUsageRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public Brush? TrackBrush
    {
        get => (Brush?)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush? FillBrush
    {
        get => (Brush?)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public StorageUsageRing()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        var thickness = Math.Max(1, Thickness);
        var radius = Math.Min(width, height) / 2 - thickness / 2 - 4;
        if (radius <= 0)
        {
            return;
        }

        var center = new Point(width / 2, height / 2);
        var trackBrush = TrackBrush ?? new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));
        var trackPen = CreatePen(trackBrush, thickness);
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        var value = Math.Clamp(Value, 0, 100);
        if (value <= 0.2)
        {
            return;
        }

        var fillBrush = FillBrush ?? Brushes.White;
        var fillPen = CreatePen(fillBrush, thickness);
        if (value >= 99.8)
        {
            dc.DrawEllipse(null, fillPen, center, radius, radius);
            return;
        }

        var arc = BuildArc(center, radius, -90, value * 3.6);
        var glowBrush = fillBrush.Clone();
        glowBrush.Opacity = 0.18;
        var glowPen = CreatePen(glowBrush, thickness + 7);
        dc.DrawGeometry(null, glowPen, arc);
        dc.DrawGeometry(null, fillPen, arc);
    }

    private static Pen CreatePen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        try
        {
            pen.Freeze();
        }
        catch (InvalidOperationException)
        {
            // Кисть из DynamicResource может быть ещё не заморожена.
        }

        return pen;
    }

    private static StreamGeometry BuildArc(
        Point center,
        double radius,
        double startDegrees,
        double sweepDegrees)
    {
        var start = PointOnCircle(center, radius, startDegrees);
        var end = PointOnCircle(center, radius, startDegrees + sweepDegrees);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(start, false, false);
            context.ArcTo(
                end,
                new Size(radius, radius),
                0,
                sweepDegrees > 180,
                SweepDirection.Clockwise,
                true,
                false);
        }

        geometry.Freeze();
        return geometry;
    }

    private static Point PointOnCircle(Point center, double radius, double degrees)
    {
        var radians = degrees * Math.PI / 180.0;
        return new Point(
            center.X + Math.Cos(radians) * radius,
            center.Y + Math.Sin(radians) * radius);
    }
}
