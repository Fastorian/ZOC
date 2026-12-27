using System;
using System.Windows;
using System.Windows.Media;

namespace Zoc.Installer.Controls;

/// <summary>
/// Тёмный фон установщика: глубокий градиент, мягкое лавандовое свечение
/// и тонкие живые контуры, расходящиеся от левого и правого краёв окна.
/// </summary>
public sealed class ContourBackground : FrameworkElement
{
    private static readonly Color TopColor = Color.FromRgb(0x0C, 0x0D, 0x15);
    private static readonly Color BottomColor = Color.FromRgb(0x07, 0x08, 0x0D);

    private static readonly Brush BaseBrush = CreateBaseBrush();
    private static readonly Brush GlowLeft = CreateGlow(
        new Point(0.20, 0.16),
        0.78,
        Color.FromArgb(0x3A, 0x9A, 0x7C, 0xFF));
    private static readonly Brush GlowRight = CreateGlow(
        new Point(0.92, 0.92),
        0.72,
        Color.FromArgb(0x24, 0x5F, 0x74, 0xFF));

    public ContourBackground()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var bounds = new Rect(0, 0, w, h);
        dc.DrawRectangle(BaseBrush, null, bounds);
        dc.DrawRectangle(GlowLeft, null, bounds);
        dc.DrawRectangle(GlowRight, null, bounds);

        // Две системы тонких замкнутых контуров, уходящих за края окна.
        DrawContours(dc, w, h, new Point(-0.04 * w, 0.90 * h), 0.62, 42, Math.Min(w, h) * 0.047, -17.0, 1.0, 0x20, 0x0B);
        DrawContours(dc, w, h, new Point(1.03 * w, 0.07 * h), 0.66, 42, Math.Min(w, h) * 0.049, 16.0, -1.0, 0x1C, 0x09);
    }

    private static Brush CreateBaseBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.15, 0.0),
            EndPoint = new Point(0.85, 1.0),
        };
        brush.GradientStops.Add(new GradientStop(TopColor, 0.0));
        brush.GradientStops.Add(new GradientStop(BottomColor, 1.0));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateGlow(Point center, double radius, Color color)
    {
        var brush = new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = radius,
            RadiusY = radius,
        };
        brush.GradientStops.Add(new GradientStop(color, 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(color.A / 3), color.R, color.G, color.B), 0.48));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0));
        brush.Freeze();
        return brush;
    }

    private static void DrawContours(
        DrawingContext dc,
        double w,
        double h,
        Point center,
        double aspect,
        int count,
        double step,
        double rotationDegrees,
        double direction,
        byte primaryAlpha,
        byte secondaryAlpha)
    {
        var rotation = rotationDegrees * Math.PI / 180.0;
        var cosR = Math.Cos(rotation);
        var sinR = Math.Sin(rotation);
        var maxRadius = Math.Sqrt(w * w + h * h);
        const int segments = 144;

        for (var ring = 0; ring < count; ring++)
        {
            var radius = step * (ring + 1) * 0.92;
            if (radius > maxRadius)
            {
                break;
            }

            var alpha = ring % 6 == 0 ? primaryAlpha : secondaryAlpha;
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF)), 1.0);
            pen.Freeze();

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                for (var i = 0; i < segments; i++)
                {
                    var t = i * 2.0 * Math.PI / segments;
                    var modulation = 1.0
                                      + 0.060 * Math.Sin(t * 3.0 + ring * 0.085 * direction + 0.4)
                                      + 0.030 * Math.Cos(t * 5.0 - ring * 0.05 + 1.1);
                    var r = radius * modulation;
                    var lx = Math.Cos(t) * r * aspect;
                    var ly = Math.Sin(t) * r;
                    var x = center.X + lx * cosR - ly * sinR;
                    var y = center.Y + lx * sinR + ly * cosR;
                    var point = new Point(x, y);
                    if (i == 0)
                    {
                        ctx.BeginFigure(point, isFilled: false, isClosed: true);
                    }
                    else
                    {
                        ctx.LineTo(point, isStroked: true, isSmoothJoin: true);
                    }
                }
            }

            geometry.Freeze();
            dc.DrawGeometry(null, pen, geometry);
        }
    }
}
