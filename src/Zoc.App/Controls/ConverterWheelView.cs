using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App.Controls;

/// <summary>A compact preview of a converter wheel: slices, favourites and the centre label.</summary>
public sealed class ConverterWheelView : FrameworkElement
{
    public ConverterWheelView()
    {
        ClipToBounds = true;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = new ScaleTransform(1, 1);
        Loaded += (_, _) => ThemeService.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    private string _signature = string.Empty;

    private void RefreshItems()
    {
        var sectors = ItemsSource?
            .Cast<object>()
            .OfType<ConverterSector>()
            .ToList() ?? new List<ConverterSector>();
        var signature = string.Join(
            "|",
            sectors.Select(sector => $"{sector.Id}:{sector.Label}:{sector.IsFavorite}"));
        InvalidateVisual();
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation || signature == _signature)
        {
            _signature = signature;
            return;
        }

        _signature = signature;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        if (RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        }
    }

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource),
        typeof(IEnumerable),
        typeof(ConverterWheelView),
        new FrameworkPropertyMetadata(null, (d, _) => ((ConverterWheelView)d).RefreshItems()));

    public static readonly DependencyProperty CenterTitleProperty = DependencyProperty.Register(
        nameof(CenterTitle),
        typeof(string),
        typeof(ConverterWheelView),
        new FrameworkPropertyMetadata("", (d, _) => ((ConverterWheelView)d).InvalidateVisual()));

    public static readonly DependencyProperty CenterSubtitleProperty = DependencyProperty.Register(
        nameof(CenterSubtitle),
        typeof(string),
        typeof(ConverterWheelView),
        new FrameworkPropertyMetadata("", (d, _) => ((ConverterWheelView)d).InvalidateVisual()));

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public string CenterTitle
    {
        get => (string)GetValue(CenterTitleProperty);
        set => SetValue(CenterTitleProperty, value);
    }

    public string CenterSubtitle
    {
        get => (string)GetValue(CenterSubtitleProperty);
        set => SetValue(CenterSubtitleProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 40 || height < 40)
        {
            return;
        }

        var center = new Point(width / 2, height / 2);
        var outer = Math.Min(width, height) / 2 - 6;
        var inner = outer * 0.56;
        var line = FindBrush("LineBrush", Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        var card = FindBrush("CardBrush", Color.FromRgb(0x1E, 0x1B, 0x22));
        var soft = FindBrush("SoftBrush", Color.FromRgb(0x2A, 0x26, 0x30));
        var accentSoft = FindBrush("AccentSoftBrush", Color.FromArgb(0x55, 0xE0, 0x70, 0x5B));
        var accent = FindBrush("AccentBrush", Color.FromRgb(0xE0, 0x70, 0x5B));
        var text = ThemeContrast.Text(FindBrush("TextBrush", Colors.White), card);
        var muted = ThemeContrast.Muted(FindBrush("MutedBrush", Color.FromRgb(0xA8, 0xA0, 0xB0)), card);
        var linePen = new Pen(line, 1);
        linePen.Freeze();
        var accentPen = new Pen(accent, 1.2);
        accentPen.Freeze();

        var sectors = ItemsSource?
            .Cast<object>()
            .OfType<ConverterSector>()
            .ToList() ?? new List<ConverterSector>();

        if (sectors.Count == 0)
        {
            dc.DrawEllipse(card, linePen, center, outer, outer);
            dc.DrawEllipse(card, linePen, center, inner, inner);
            DrawCentered(dc, "Нет секторов", center, 13, text, FontWeights.SemiBold);
            return;
        }

        if (sectors.Count == 1)
        {
            var only = sectors[0];
            dc.DrawEllipse(
                only.IsFavorite ? accentSoft : soft,
                only.IsFavorite ? accentPen : linePen,
                center,
                outer,
                outer);
            dc.DrawEllipse(card, linePen, center, inner, inner);
            var labelPoint = PointOn(center, (outer + inner) / 2, -Math.PI / 2);
            var singleFill = only.IsFavorite ? accentSoft : soft;
            var singleText = ThemeContrast.Text(text, singleFill);
            var singleMuted = ThemeContrast.Muted(muted, singleFill);
            DrawCentered(dc, only.Label, labelPoint, 10.5, singleText, FontWeights.SemiBold);
            if (!string.IsNullOrWhiteSpace(only.Subtitle))
            {
                DrawCentered(
                    dc,
                    only.Subtitle,
                    new Point(labelPoint.X, labelPoint.Y + 14),
                    8.5,
                    singleMuted,
                    FontWeights.Normal);
            }

            var singleTitle = string.IsNullOrWhiteSpace(CenterTitle) ? "Меню" : CenterTitle;
            DrawCentered(dc, singleTitle, new Point(center.X, center.Y - 7), 12.5, text, FontWeights.SemiBold);
            if (!string.IsNullOrWhiteSpace(CenterSubtitle))
            {
                DrawCentered(
                    dc,
                    CenterSubtitle,
                    new Point(center.X, center.Y + 12),
                    9.5,
                    muted,
                    FontWeights.Normal);
            }

            return;
        }

        var step = Math.PI * 2 / sectors.Count;
        var gap = 0.025;
        var midRadius = (outer + inner) / 2;
        var chord = 2 * midRadius * Math.Sin(step / 2);
        var maxText = Math.Max(28, chord * 0.86);
        for (var i = 0; i < sectors.Count; i++)
        {
            var sector = sectors[i];
            var start = -Math.PI / 2 + i * step + gap / 2;
            var end = start + step - gap;
            var geometry = CreateWedge(center, outer, inner, start, end);
            var fill = sector.IsFavorite ? accentSoft : soft;
            var labelText = ThemeContrast.Text(text, fill);
            var labelMuted = ThemeContrast.Muted(muted, fill);
            dc.DrawGeometry(
                fill,
                sector.IsFavorite ? accentPen : linePen,
                geometry);

            if (sector.IsFormat || sectors.Count > 12)
            {
                var point = PointOn(center, midRadius, (start + end) / 2);
                DrawCentered(
                    dc,
                    sector.Label,
                    point,
                    sectors.Count > 12 ? 9.0 : 10.5,
                    labelText,
                    FontWeights.SemiBold,
                    maxText,
                    16);
                continue;
            }

            var middle = (start + end) / 2;
            var labelPoint = PointOn(center, midRadius - 4, middle);
            DrawCentered(
                dc,
                sector.Label,
                labelPoint,
                10.5,
                labelText,
                FontWeights.SemiBold,
                maxText,
                16);
            if (!string.IsNullOrWhiteSpace(sector.Subtitle))
            {
                var subtitlePoint = new Point(labelPoint.X, labelPoint.Y + 14);
                DrawCentered(
                    dc,
                    sector.Subtitle,
                    subtitlePoint,
                    8.5,
                    labelMuted,
                    FontWeights.Normal,
                    maxText,
                    13);
            }
        }

        dc.DrawEllipse(card, linePen, center, inner, inner);
        var title = string.IsNullOrWhiteSpace(CenterTitle) ? "Меню" : CenterTitle;
        DrawCentered(dc, title, new Point(center.X, center.Y - 7), 12.5, text, FontWeights.SemiBold);
        if (!string.IsNullOrWhiteSpace(CenterSubtitle))
        {
            DrawCentered(dc, CenterSubtitle, new Point(center.X, center.Y + 12), 9.5, muted, FontWeights.Normal);
        }
    }

    private static Geometry CreateWedge(
        Point center,
        double outer,
        double inner,
        double start,
        double end)
    {
        var p0 = PointOn(center, outer, start);
        var p1 = PointOn(center, outer, end);
        var p2 = PointOn(center, inner, end);
        var p3 = PointOn(center, inner, start);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(p0, true, true);
            context.ArcTo(p1, new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, false);
            context.LineTo(p2, true, false);
            context.ArcTo(p3, new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, false);
            context.LineTo(p0, true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    private static Point PointOn(Point center, double radius, double angle) =>
        new(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));

    private void DrawCentered(
        DrawingContext dc,
        string value,
        Point center,
        double size,
        Brush brush,
        FontWeight weight,
        double? maxWidth = null,
        double? maxHeight = null)
    {
        size = Zoc.App.Services.ThemeService.ScaleFont(size);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var font = TryFindResource("AppFont") as FontFamily ?? new FontFamily("Segoe UI");
        var formatted = new FormattedText(
            value,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(font, FontStyles.Normal, weight, FontStretches.Normal),
            size,
            brush,
            dpi)
        {
            TextAlignment = TextAlignment.Center,
            MaxTextWidth = maxWidth ?? Math.Max(40, ActualWidth * 0.42),
            MaxTextHeight = maxHeight ?? 34,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(formatted, new Point(center.X - formatted.MaxTextWidth / 2, center.Y - formatted.Height / 2));
    }

    private Brush FindBrush(string key, Color fallback)
    {
        if (TryFindResource(key) is Brush brush)
        {
            return brush;
        }

        var created = new SolidColorBrush(fallback);
        created.Freeze();
        return created;
    }
}
