using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Минималистичный прогресс-бар в духе Material 3: тонкая полоса,
/// залитая часть и круглая ручка. Цвета берутся из текущей темы.
/// </summary>
public sealed class MinimalSeekBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(MinimalSeekBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(MinimalSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(MinimalSeekBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private bool _dragging;

    public MinimalSeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        Loaded += (_, _) => ThemeService.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 24 || height < 10)
        {
            return;
        }

        // Прозрачная область делает перемотку доступной по всей ширине.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var center = height / 2.0;
        var trackThickness = Math.Clamp(height * 0.10, 2.0, 4.0);
        var progressThickness = Math.Clamp(height * 0.13, 2.6, 5.0);
        var thumbRadius = Math.Clamp(height * 0.20, 4.0, 7.0);
        var edge = thumbRadius + 1;
        var trackWidth = Math.Max(1, width - edge * 2);
        var max = double.IsFinite(Maximum) ? Maximum : 0;
        var value = double.IsFinite(Value) ? Value : 0;
        var progress = max <= 0 ? 0 : Math.Clamp(value / max, 0, 1);
        var progressX = edge + trackWidth * progress;

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
        var line = TryFindResource("LineBrush") as Brush ?? Brushes.Gray;
        var trackPen = new Pen(line, trackThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        trackPen.Freeze();

        var progressPen = new Pen(accent, progressThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        progressPen.Freeze();

        dc.PushOpacity(0.38);
        dc.DrawLine(trackPen, new Point(edge, center), new Point(edge + trackWidth, center));
        dc.Pop();

        if (progress > 0.0001)
        {
            dc.DrawLine(progressPen, new Point(edge, center), new Point(progressX, center));
        }

        dc.DrawEllipse(accent, null, new Point(progressX, center), thumbRadius, thumbRadius);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = CaptureMouse();
        SetFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
        {
            SetFromPoint(e.GetPosition(this));
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _dragging = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragging = false;
    }

    private void SetFromPoint(Point point)
    {
        if (ActualWidth <= 0 || !double.IsFinite(Maximum) || Maximum <= 0)
        {
            return;
        }

        var thumbRadius = Math.Clamp(ActualHeight * 0.20, 4.0, 7.0);
        var edge = thumbRadius + 1;
        var trackWidth = Math.Max(1, ActualWidth - edge * 2);
        Value = Maximum * Math.Clamp((point.X - edge) / trackWidth, 0, 1);
    }
}
