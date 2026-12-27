using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Минималистичный прогресс-бар в духе Material 3: тонкая полоса,
/// залитая часть и круглая ручка. Цвета берутся из текущей темы.
/// Движение ручки плавно интерполируется до 60 FPS.
/// </summary>
public sealed class MinimalSeekBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(MinimalSeekBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValueChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(MinimalSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(MinimalSeekBar),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty AnimateWhenInactiveProperty = DependencyProperty.Register(
        nameof(AnimateWhenInactive),
        typeof(bool),
        typeof(MinimalSeekBar),
        new PropertyMetadata(false, (d, _) => ((MinimalSeekBar)d).UpdateTimer()));

    private readonly DispatcherTimer _timer;
    private Window? _window;
    private bool _dragging;
    private bool _themeHooked;
    private Brush? _accentBrush;
    private Brush? _lineBrush;
    private Pen? _trackPen;
    private Pen? _progressPen;
    private double _trackThickness = double.NaN;
    private double _progressThickness = double.NaN;
    private double _lastValue;
    private long _lastValueTicks;
    private double _valueRate;
    private bool _hasLastValue;

    public MinimalSeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / 60.0),
        };
        _timer.Tick += (_, _) => OnFrameTick();
        Loaded += (_, _) =>
        {
            HookTheme();
            HookWindow();
            UpdateTimer();
            InvalidateVisual();
        };
        Unloaded += (_, _) =>
        {
            UnhookTheme();
            UnhookWindow();
            _timer.Stop();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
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

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _accentBrush = null;
        _lineBrush = null;
        _trackPen = null;
        _progressPen = null;
        _trackThickness = double.NaN;
        _progressThickness = double.NaN;
        InvalidateVisual();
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
            _window.Activated += OnWindowStateChanged;
            _window.Deactivated += OnWindowStateChanged;
        }
    }

    private void UnhookWindow()
    {
        if (_window is not null)
        {
            _window.StateChanged -= OnWindowStateChanged;
            _window.Activated -= OnWindowStateChanged;
            _window.Deactivated -= OnWindowStateChanged;
            _window = null;
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateTimer();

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

    public bool AnimateWhenInactive
    {
        get => (bool)GetValue(AnimateWhenInactiveProperty);
        set => SetValue(AnimateWhenInactiveProperty, value);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MinimalSeekBar bar)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var newValue = (double)e.NewValue;
        if (bar._hasLastValue && !bar._dragging)
        {
            var elapsed = (now - bar._lastValueTicks) / (double)Stopwatch.Frequency;
            var delta = newValue - bar._lastValue;
            if (bar.IsPlaying
                && elapsed is > 0.02 and < 0.8
                && delta >= -0.05)
            {
                var instantRate = delta / elapsed;
                if (instantRate is >= 0 and <= 4.0)
                {
                    bar._valueRate = bar._valueRate <= 0
                        ? instantRate
                        : bar._valueRate * 0.5 + instantRate * 0.5;
                }
                else
                {
                    bar._valueRate = 0;
                }
            }
            else
            {
                bar._valueRate = 0;
            }
        }
        else
        {
            bar._valueRate = 0;
        }

        bar._lastValue = newValue;
        bar._lastValueTicks = now;
        bar._hasLastValue = true;
        bar.InvalidateVisual();
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MinimalSeekBar bar)
        {
            return;
        }

        if (!(bool)e.NewValue)
        {
            bar._valueRate = 0;
        }

        bar.UpdateTimer();
        bar.InvalidateVisual();
    }

    private void UpdateTimer()
    {
        var minimized = _window?.WindowState == WindowState.Minimized;
        var hostActive = AnimateWhenInactive || (_window?.IsActive ?? true);
        if (IsLoaded && IsVisible && !minimized && hostActive && IsPlaying)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void OnFrameTick()
    {
        if (!IsPlaying)
        {
            _timer.Stop();
            return;
        }

        InvalidateVisual();
    }

    private double GetSmoothValue()
    {
        var value = double.IsFinite(Value) ? Value : 0;
        var max = double.IsFinite(Maximum) ? Maximum : 0;
        if (!IsPlaying || !_hasLastValue || _valueRate <= 0 || _lastValueTicks == 0 || max <= 0)
        {
            return value;
        }

        var elapsed = (Stopwatch.GetTimestamp() - _lastValueTicks) / (double)Stopwatch.Frequency;
        if (elapsed <= 0)
        {
            return value;
        }

        var predicted = value + _valueRate * Math.Min(elapsed, 0.32);
        return Math.Clamp(predicted, 0, max);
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
        var value = GetSmoothValue();
        var progress = max <= 0 ? 0 : Math.Clamp(value / max, 0, 1);
        var progressX = edge + trackWidth * progress;

        var accent = _accentBrush ??= TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
        var line = _lineBrush ??= TryFindResource("LineBrush") as Brush ?? Brushes.Gray;
        if (_trackPen is null || _trackThickness != trackThickness
            || !ReferenceEquals(_trackPen.Brush, line))
        {
            _trackThickness = trackThickness;
            _trackPen = new Pen(line, trackThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            _trackPen.Freeze();
        }

        if (_progressPen is null || _progressThickness != progressThickness
            || !ReferenceEquals(_progressPen.Brush, accent))
        {
            _progressThickness = progressThickness;
            _progressPen = new Pen(accent, progressThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            _progressPen.Freeze();
        }

        dc.PushOpacity(0.38);
        dc.DrawLine(_trackPen, new Point(edge, center), new Point(edge + trackWidth, center));
        dc.Pop();

        if (progress > 0.0001)
        {
            dc.DrawLine(_progressPen, new Point(edge, center), new Point(progressX, center));
        }

        dc.DrawEllipse(accent, null, new Point(progressX, center), thumbRadius, thumbRadius);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _valueRate = 0;
        _dragging = CaptureMouse();
        SetFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
        {
            _valueRate = 0;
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
