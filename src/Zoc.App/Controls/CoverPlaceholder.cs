using System;
using System.Windows;
using System.Windows.Media;

namespace Zoc.App.Controls;

/// <summary>
/// Векторная квадратная заглушка обложки для треков без картинки.
/// Заполняет всю площадь обложки (без собственного скругления и рамки —
/// форму задаёт контейнер обложки) и рисует чёткий точечный знак ZOC,
/// который остаётся резким на любом размере и DPI.
/// </summary>
public sealed class CoverPlaceholder : FrameworkElement
{
    private static readonly Brush BaseBrush = CreateBaseBrush();
    private static readonly Brush GlowBrush = CreateGlowBrush();
    private static readonly Brush DotBrush = CreateFrozenBrush(Color.FromArgb(242, 244, 245, 250));
    private static readonly Brush AccentDotBrush = CreateFrozenBrush(Color.FromArgb(235, 255, 255, 255));

    public CoverPlaceholder()
    {
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 1 || height < 1)
        {
            return;
        }

        var bounds = new Rect(0, 0, width, height);
        dc.DrawRectangle(BaseBrush, null, bounds);

        // Мягкое нейтральное свечение по центру, чтобы квадрат не выглядел плоским.
        var minSide = Math.Min(width, height);
        dc.DrawEllipse(
            GlowBrush,
            null,
            new Point(width * 0.5, height * 0.48),
            minSide * 0.62,
            minSide * 0.62);

        // Точечный знак ZOC: 7×7 (или 5×5 на маленьких превью), круговая форма.
        var grid = minSide < 72 ? 5 : 7;
        var mark = minSide * 0.62;
        var step = mark / (grid - 1);
        var centerX = width * 0.5;
        var centerY = height * 0.5;
        var gridCenter = (grid - 1) / 2.0;
        var maxDistance = Math.Sqrt(2.0) * gridCenter;

        for (var row = 0; row < grid; row++)
        {
            for (var column = 0; column < grid; column++)
            {
                var dx = column - gridCenter;
                var dy = row - gridCenter;
                var distance = Math.Sqrt(dx * dx + dy * dy) / maxDistance;
                if (distance > 1.01)
                {
                    continue;
                }

                var strength = 1.0 - distance;
                var radius = step * (0.07 + 0.32 * Math.Pow(strength, 0.72));
                if (radius < 0.35)
                {
                    continue;
                }

                var brush = distance < 0.2 ? AccentDotBrush : DotBrush;
                dc.DrawEllipse(
                    brush,
                    null,
                    new Point(centerX + dx * step, centerY + dy * step),
                    radius,
                    radius);
            }
        }
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush CreateBaseBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(30, 32, 41), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(18, 19, 25), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(8, 9, 12), 1));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateGlowBrush()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(36, 255, 255, 255), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(16, 255, 255, 255), 0.45));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
        brush.Freeze();
        return brush;
    }
}
