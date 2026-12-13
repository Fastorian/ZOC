using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Material 3 wavy linear progress indicator: тонкая волнистая дорожка,
/// толстая волнистая активная часть и аккуратная точка-стоп в конце.
/// </summary>
public sealed class SnakeSeekBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(SnakeSeekBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(SnakeSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(SnakeSeekBar),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    private readonly DispatcherTimer _timer;
    private double _phase;
    private bool _dragging;
    private bool _themeHooked;
    private Window? _window;
    private Pen? _trackPen;
    private Pen? _activePen;
    private Brush? _dotBrush;
    private double _penHeight = double.NaN;

    public SnakeSeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        ClipToBounds = true;

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(45),
        };
        _timer.Tick += (_, _) => Advance();
        Loaded += (_, _) =>
        {
            HookTheme();
            HookWindow();
            UpdateTimer();
        };
        Unloaded += (_, _) =>
        {
            UnhookTheme();
            UnhookWindow();
            _timer.Stop();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
    }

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

    private void HookTheme()
    {
        if (_themeHooked)
        {
            return;
        }

        ThemeService.ThemeChanged += OnThemeChanged;
        _themeHooked = true;
    }

    private void UnhookTheme()
    {
        if (!_themeHooked)
        {
            return;
        }

        ThemeService.ThemeChanged -= OnThemeChanged;
        _themeHooked = false;
    }

    private void HookWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(window, _window))
        {
            return;
        }

        UnhookWindow();
        _window = window;
        if (_window is not null)
        {
            _window.StateChanged += OnWindowStateChanged;
        }
    }

    private void UnhookWindow()
    {
        if (_window is not null)
        {
            _window.StateChanged -= OnWindowStateChanged;
            _window = null;
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateTimer();

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _penHeight = double.NaN;
        _trackPen = null;
        _activePen = null;
        _dotBrush = null;
        InvalidateVisual();
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SnakeSeekBar bar)
        {
            bar.UpdateTimer();
            bar.InvalidateVisual();
        }
    }

    private void UpdateTimer()
    {
        var minimized = _window?.WindowState == WindowState.Minimized;
        if (IsLoaded && IsVisible && IsPlaying && !minimized)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Advance()
    {
        // Один период примерно за 2.2 секунды — волна «течёт», но не мельтешит.
        _phase += 0.095;
        if (_phase > Math.PI * 2)
        {
            _phase -= Math.PI * 2;
        }

        InvalidateVisual();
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

        var metrics = GetMetrics(ActualWidth, ActualHeight);
        var trackWidth = Math.Max(1, metrics.EndX - metrics.StartX);
        Value = Maximum * Math.Clamp((point.X - metrics.StartX) / trackWidth, 0, 1);
    }

    private static (double Center,
                    double Stroke,
                    double TrackStroke,
                    double Amplitude,
                    double StartX,
                    double EndX,
                    double DotX,
                    double DotRadius,
                    double Wavelength) GetMetrics(double width, double height)
    {
        var stroke = Math.Clamp(height * 0.30, 3.2, 7.0);
        var trackStroke = Math.Clamp(stroke * 0.40, 1.6, 2.8);
        var amplitude = Math.Clamp(height * 0.16, 1.5, 5.0);
        var center = height / 2.0;
        var inset = stroke / 2.0 + 1.0;
        var dotRadius = Math.Clamp(height * 0.075, 1.8, 3.0);
        var dotGap = Math.Clamp(height * 0.1, 2.0, 4.0);
        var dotX = width - inset - dotRadius;
        var endX = Math.Max(inset + 1, dotX - dotRadius - dotGap);
        var wavelength = Math.Clamp(width * 0.22, 34.0, 64.0);
        return (center, stroke, trackStroke, amplitude, inset, endX, dotX, dotRadius, wavelength);
    }

    private void EnsurePens(
        double height,
        double stroke,
        double trackStroke)
    {
        if (!double.IsNaN(_penHeight)
            && Math.Abs(_penHeight - height) < 0.01
            && _trackPen is not null
            && _activePen is not null
            && _dotBrush is not null)
        {
            return;
        }

        // Копируем кисти темы: Pen.Freeze() замораживает и вложенную кисть,
        // а её используют другие элементы интерфейса.
        var trackBrush = CloneBrush(
            TryFindResource("MutedBrush") as Brush ?? Brushes.Gray);
        var accentBrush = CloneBrush(
            TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed);

        _trackPen = new Pen(trackBrush, trackStroke)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        _trackPen.Freeze();

        _activePen = new Pen(accentBrush, stroke)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        _activePen.Freeze();

        _dotBrush = trackBrush;
        _penHeight = height;
    }

    private static Brush CloneBrush(Brush source)
    {
        var clone = source.Clone();
        clone.Freeze();
        return clone;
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

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var max = double.IsFinite(Maximum) ? Maximum : 0;
        var value = double.IsFinite(Value) ? Value : 0;
        var progress = max <= 0 ? 0 : Math.Clamp(value / max, 0, 1);

        var m = GetMetrics(width, height);
        EnsurePens(height, m.Stroke, m.TrackStroke);
        var progressX = m.StartX + (m.EndX - m.StartX) * progress;

        // Тонкая неактивная волнистая дорожка по всей длине.
        dc.PushOpacity(0.55);
        dc.DrawGeometry(null, _trackPen, BuildWave(m.StartX, m.EndX, m.Center, m.Amplitude, m.Wavelength));
        dc.Pop();

        // Толстая активная волна до текущей позиции, с тем же периодом и фазой.
        if (progress > 0.001 && progressX > m.StartX + 0.5)
        {
            dc.DrawGeometry(null, _activePen, BuildWave(m.StartX, progressX, m.Center, m.Amplitude, m.Wavelength));
        }

        // Точка-стоп в конце дорожки, как в Material 3.
        dc.PushOpacity(0.9);
        dc.DrawEllipse(_dotBrush, null, new Point(m.DotX, m.Center), m.DotRadius, m.DotRadius);
        dc.Pop();
    }

    private Geometry BuildWave(
        double fromX,
        double toX,
        double center,
        double amplitude,
        double wavelength)
    {
        var length = toX - fromX;
        if (length <= 0.5)
        {
            return Geometry.Empty;
        }

        var step = Math.Clamp(length / 140.0, 2.0, 5.0);
        var count = (int)Math.Ceiling(length / step);
        var points = new List<Point>(count + 1);
        for (var i = 0; i <= count; i++)
        {
            var x = fromX + Math.Min(length, i * step);
            // Абсолютная фаза по X, чтобы дорожка и активная часть совпадали.
            var y = center + amplitude * Math.Sin(x / wavelength * Math.PI * 2.0 + _phase);
            points.Add(new Point(x, y));
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], false, false);
            for (var i = 1; i < points.Count; i++)
            {
                context.LineTo(points[i], true, false);
            }
        }

        geometry.Freeze();
        return geometry;
    }
}
