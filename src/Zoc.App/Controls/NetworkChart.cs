using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Zoc.App.Controls;

/// <summary>Адаптивный график скорости интернета: загрузка и отдача.</summary>
public sealed class NetworkChart : FrameworkElement
{
    public static readonly DependencyProperty DownloadProperty = DependencyProperty.Register(
        nameof(Download),
        typeof(IReadOnlyList<double>),
        typeof(NetworkChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UploadProperty = DependencyProperty.Register(
        nameof(Upload),
        typeof(IReadOnlyList<double>),
        typeof(NetworkChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Download
    {
        get => (IReadOnlyList<double>?)GetValue(DownloadProperty);
        set => SetValue(DownloadProperty, value);
    }

    public IReadOnlyList<double>? Upload
    {
        get => (IReadOnlyList<double>?)GetValue(UploadProperty);
        set => SetValue(UploadProperty, value);
    }

    public NetworkChart()
    {
        SnapsToDevicePixels = true;
        Loaded += (_, _) => InvalidateVisual();
        SizeChanged += (_, _) => InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 80 || height < 60)
        {
            return;
        }

        var down = Download ?? Array.Empty<double>();
        var up = Upload ?? Array.Empty<double>();
        var values = down.Concat(up).Where(value => value > 0).ToList();
        var max = NiceMax(values.Count == 0 ? 0 : values.Max());

        var left = 52.0;
        var top = 16.0;
        var right = 14.0;
        var bottom = 24.0;
        var plotWidth = Math.Max(10, width - left - right);
        var plotHeight = Math.Max(10, height - top - bottom);

        var lineBrush = ResourceBrush("LineBrush", Color.FromRgb(60, 60, 68));
        var mutedBrush = ResourceBrush("MutedBrush", Color.FromRgb(140, 140, 150));
        var accentBrush = ResourceBrush("AccentBrush", Color.FromRgb(220, 60, 80));
        var successBrush = ResourceBrush("SuccessBrush", Color.FromRgb(60, 190, 120));

        var gridBrush = lineBrush.Clone();
        gridBrush.Opacity = 0.45;
        gridBrush.Freeze();
        var gridPen = new Pen(gridBrush, 1);
        gridPen.Freeze();

        var textBrush = mutedBrush;
        for (var i = 0; i <= 4; i++)
        {
            var y = top + plotHeight * i / 4.0;
            dc.DrawLine(gridPen, new Point(left, y), new Point(left + plotWidth, y));

            var value = max * (4 - i) / 4.0;
            var label = FormatRate(value);
            var text = CreateText(label, 10, textBrush);
            dc.DrawText(text, new Point(Math.Max(2, left - text.Width - 8), y - text.Height / 2));
        }

        if (down.Count == 0 && up.Count == 0)
        {
            var waiting = CreateText("Ожидание данных…", 12, mutedBrush);
            dc.DrawText(
                waiting,
                new Point(left + (plotWidth - waiting.Width) / 2, top + (plotHeight - waiting.Height) / 2));
            return;
        }

        DrawSeries(dc, down, accentBrush, left, top, plotWidth, plotHeight, max);
        DrawSeries(dc, up, successBrush, left, top, plotWidth, plotHeight, max);

        DrawLegend(dc, left, top, accentBrush, successBrush);
    }

    private static void DrawSeries(
        DrawingContext dc,
        IReadOnlyList<double> values,
        Brush brush,
        double left,
        double top,
        double width,
        double height,
        double max)
    {
        if (values.Count == 0)
        {
            return;
        }

        var points = new List<Point>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var x = values.Count == 1
                ? left + width
                : left + width * i / (values.Count - 1.0);
            var y = top + height - Math.Min(1, Math.Max(0, values[i] / max)) * height;
            points.Add(new Point(x, y));
        }

        if (points.Count > 1)
        {
            var fill = new StreamGeometry();
            using (var context = fill.Open())
            {
                context.BeginFigure(new Point(points[0].X, top + height), true, true);
                foreach (var point in points)
                {
                    context.LineTo(point, true, false);
                }

                context.LineTo(new Point(points[^1].X, top + height), true, false);
            }

            fill.Freeze();
            var fillBrush = brush.Clone();
            fillBrush.Opacity = 0.14;
            fillBrush.Freeze();
            dc.DrawGeometry(fillBrush, null, fill);
        }

        var line = new StreamGeometry();
        using (var context = line.Open())
        {
            context.BeginFigure(points[0], false, false);
            foreach (var point in points.Skip(1))
            {
                context.LineTo(point, true, false);
            }
        }

        line.Freeze();
        var pen = new Pen(brush, 2)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);
    }

    private void DrawLegend(
        DrawingContext dc,
        double left,
        double top,
        Brush downloadBrush,
        Brush uploadBrush)
    {
        var legendY = top + 2;
        var x = left + 2;
        x = DrawLegendItem(dc, x, legendY, downloadBrush, "Загрузка");
        DrawLegendItem(dc, x + 16, legendY, uploadBrush, "Отдача");
    }

    private double DrawLegendItem(
        DrawingContext dc,
        double x,
        double y,
        Brush brush,
        string label)
    {
        var pen = new Pen(brush, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        dc.DrawLine(pen, new Point(x, y + 6), new Point(x + 16, y + 6));
        var text = CreateText(label, 10.5, brush);
        dc.DrawText(text, new Point(x + 21, y - 1));
        return x + 21 + text.Width;
    }

    private FormattedText CreateText(string text, double size, Brush brush) =>
        new(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(
                TryFindResource("AppFont") is FontFamily family ? family : new FontFamily("Segoe UI"),
                FontStyles.Normal,
                FontWeights.Normal,
                FontStretches.Normal),
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private Brush ResourceBrush(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static double NiceMax(double value)
    {
        if (value <= 0)
        {
            return 1024;
        }

        var exponent = Math.Floor(Math.Log10(value));
        var baseValue = Math.Pow(10, exponent);
        var normalized = value / baseValue;
        var nice = normalized <= 1 ? 1
            : normalized <= 2 ? 2
            : normalized <= 5 ? 5
            : 10;
        return nice * baseValue;
    }

    private static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0.5)
        {
            return "0";
        }

        if (bytesPerSecond < 1024)
        {
            return $"{bytesPerSecond:F0} Б/с";
        }

        if (bytesPerSecond < 1024 * 1024)
        {
            return $"{bytesPerSecond / 1024:F0} КБ/с";
        }

        if (bytesPerSecond < 1024d * 1024 * 1024)
        {
            return $"{bytesPerSecond / (1024d * 1024):F1} МБ/с";
        }

        return $"{bytesPerSecond / (1024d * 1024 * 1024):F2} ГБ/с";
    }
}
