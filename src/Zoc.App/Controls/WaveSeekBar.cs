using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Zoc.App.Controls;

/// <summary>
/// Мягкий волновой прогресс-бар: плавная линия, зеркальное отражение,
/// живая реакция на спектр и перемотка кликом/перетаскиванием.
/// </summary>
public sealed class WaveSeekBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(WaveSeekBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValueChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(WaveSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(WaveSeekBar),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty BandsProperty = DependencyProperty.Register(
        nameof(Bands),
        typeof(float[]),
        typeof(WaveSeekBar),
        new FrameworkPropertyMetadata(null, OnBandsChanged));

    public static readonly DependencyProperty VolumeLevelProperty = DependencyProperty.Register(
        nameof(VolumeLevel),
        typeof(double),
        typeof(WaveSeekBar),
        new FrameworkPropertyMetadata(1.0));

    public static readonly DependencyProperty AnimateWhenInactiveProperty = DependencyProperty.Register(
        nameof(AnimateWhenInactive),
        typeof(bool),
        typeof(WaveSeekBar),
        new PropertyMetadata(false, (d, _) => ((WaveSeekBar)d).UpdateTimer()));

    private readonly DispatcherTimer _timer;
    private readonly LinearGradientBrush _gradient;
    private readonly Pen _linePen;
    private readonly Pen _softPen;
    private readonly Brush _playheadBrush;
    private readonly Brush _playheadShadowBrush;
    private Window? _window;
    private float[] _bands = Array.Empty<float>();
    private double _energy;
    private double _phase;
    private bool _dragging;
    private long _lastTicks;
    private double _lastValue;
    private long _lastValueTicks;
    private double _valueRate;
    private bool _hasLastValue;

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not WaveSeekBar bar)
        {
            return;
        }

        var value = e.NewValue is double raw && double.IsFinite(raw) ? raw : 0;
        var now = Stopwatch.GetTimestamp();
        if (!bar._dragging && bar._hasLastValue && bar._lastValueTicks != 0)
        {
            var elapsed = (now - bar._lastValueTicks) / (double)Stopwatch.Frequency;
            var delta = value - bar._lastValue;
            bar._valueRate = elapsed is > 0.01 and < 0.8 && delta > 0 && delta < 2.5
                ? delta / elapsed
                : 0;
        }

        bar._lastValue = value;
        bar._lastValueTicks = now;
        bar._hasLastValue = true;
    }

    private double GetSmoothValue()
    {
        var value = double.IsFinite(Value) ? Value : 0;
        if (_dragging || !IsPlaying || !_hasLastValue || _valueRate <= 0 || _lastValueTicks == 0)
        {
            return value;
        }

        var elapsed = (Stopwatch.GetTimestamp() - _lastValueTicks) / (double)Stopwatch.Frequency;
        if (elapsed <= 0)
        {
            return value;
        }

        var predicted = _lastValue + _valueRate * Math.Min(elapsed, 0.22);
        if (!double.IsFinite(Maximum) || Maximum <= 0)
        {
            return value;
        }

        return Math.Clamp(predicted, value, Maximum);
    }

    public WaveSeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        ClipToBounds = true;

        _gradient = new LinearGradientBrush();
        _gradient.StartPoint = new Point(0, 0);
        _gradient.EndPoint = new Point(1, 0);
        _gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x4B, 0x2B), 0.0));
        _gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x2E, 0x63), 0.22));
        _gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xE0, 0x2B, 0xFF), 0.44));
        _gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x9A, 0x5C, 0xFF), 0.64));
        _gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x2F, 0x9B, 0xFF), 0.84));
        _gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x5F, 0xE7, 0xFF), 1.0));
        _gradient.Freeze();

        _linePen = new Pen(_gradient, 2.0);
        _linePen.Freeze();
        _softPen = new Pen(_gradient, 7.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        _softPen.Freeze();
        _playheadBrush = Frozen(Color.FromArgb(0xFF, 0xF7, 0xF5, 0xF3));
        _playheadShadowBrush = Frozen(Color.FromArgb(0x88, 0x00, 0x00, 0x00));

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / 60.0),
        };
        _timer.Tick += (_, _) => Advance();
        Loaded += (_, _) =>
        {
            HookWindow();
            UpdateTimer();
        };
        Unloaded += (_, _) =>
        {
            UnhookWindow();
            _timer.Stop();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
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

    public float[]? Bands
    {
        get => (float[]?)GetValue(BandsProperty);
        set => SetValue(BandsProperty, value);
    }

    public double VolumeLevel
    {
        get => (double)GetValue(VolumeLevelProperty);
        set => SetValue(VolumeLevelProperty, value);
    }

    public bool AnimateWhenInactive
    {
        get => (bool)GetValue(AnimateWhenInactiveProperty);
        set => SetValue(AnimateWhenInactiveProperty, value);
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaveSeekBar bar)
        {
            bar.UpdateTimer();
            bar.InvalidateVisual();
        }
    }

    private static void OnBandsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaveSeekBar bar)
        {
            bar._bands = e.NewValue as float[] ?? Array.Empty<float>();
            bar.UpdateTimer();
        }
    }

    private void UpdateTimer()
    {
        var minimized = _window?.WindowState == WindowState.Minimized;
        var hostActive = AnimateWhenInactive || (_window?.IsActive ?? true);
        if (IsLoaded && IsVisible && !minimized && hostActive && (IsPlaying || _energy > 0.005))
        {
            if (!_timer.IsEnabled)
            {
                _lastTicks = 0;
            }

            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Advance()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _lastTicks == 0
            ? 1.0 / 60.0
            : Math.Clamp((now - _lastTicks) / (double)Stopwatch.Frequency, 0.004, 0.08);
        _lastTicks = now;
        var step = dt / 0.065;

        var target = 0.0;
        if (_bands.Length > 0)
        {
            double sum = 0;
            double max = 0;
            for (var i = 0; i < _bands.Length; i++)
            {
                sum += _bands[i];
                max = Math.Max(max, _bands[i]);
            }

            var average = sum / _bands.Length;
            target = Math.Clamp(average * 1.8 + max * 0.35, 0, 1);
        }

        if (!IsPlaying)
        {
            target = 0;
        }

        var blend = target > _energy
            ? 0.12
            : IsPlaying
                ? 0.035
                : 0.09;
        blend = 1.0 - Math.Pow(1.0 - blend, step);
        _energy += (target - _energy) * blend;
        if (_energy < 0.004)
        {
            _energy = 0;
        }

        // Очень медленная фаза: волна должна течь, а не дёргаться.
        _phase += (0.012 + _energy * 0.035) * step;
        InvalidateVisual();
        if (!IsPlaying && _energy <= 0.004)
        {
            _timer.Stop();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = true;
        CaptureMouse();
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

        Value = Maximum * Math.Clamp(point.X / ActualWidth, 0, 1);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Math.Max(0, width), Math.Max(0, height)));
        if (width < 40 || height < 12)
        {
            return;
        }

        var center = height * 0.56;
        var amplitude = height
                        * (0.04 + 0.30 * Math.Pow(Math.Clamp(_energy, 0, 1), 0.72));
        var hasTrack = double.IsFinite(Maximum) && Maximum > 0;
        var progress = hasTrack ? Math.Clamp(GetSmoothValue() / Maximum, 0, 1) : 0;
        var progressX = width * progress;

        var wave = BuildGeometry(width, center, amplitude, mirror: false);
        var reflection = BuildGeometry(width, center, amplitude * 0.55, mirror: true);

        // Отражение и приглушённая волна по всей длине.
        dc.PushOpacity(0.10);
        dc.DrawGeometry(_gradient, null, reflection);
        dc.Pop();

        dc.PushOpacity(0.30);
        dc.DrawGeometry(_gradient, null, wave);
        dc.Pop();

        // Яркая часть до текущей позиции.
        if (progress > 0.001)
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, progressX, height)));
            dc.PushOpacity(0.20);
            dc.DrawGeometry(_gradient, null, reflection);
            dc.Pop();
            dc.DrawGeometry(_gradient, null, wave);
            dc.Pop();
        }

        var line = BuildLine(width, center, amplitude);

        // Мягкое свечение линии.
        dc.PushOpacity(0.16);
        dc.DrawGeometry(null, _softPen, line);
        dc.Pop();
        dc.DrawGeometry(null, _linePen, line);

        // Белая полоска-плейхед и компактная белая точка на гребне волны.
        if (hasTrack)
        {
            var dotRadius = Math.Clamp(height * 0.07, 1.8, 2.8);
            var markerX = Math.Clamp(
                progressX,
                dotRadius + 0.5,
                Math.Max(dotRadius + 0.5, width - dotRadius - 0.5));

            const double lineWidth = 1.8;
            const double shadowWidth = lineWidth + 2.0;
            var lineX = Math.Round(markerX - lineWidth / 2);
            var shadowX = Math.Round(markerX - shadowWidth / 2);
            dc.DrawRectangle(
                _playheadShadowBrush,
                null,
                new Rect(shadowX, 0, shadowWidth, height));
            dc.DrawRectangle(_playheadBrush, null, new Rect(lineX, 0, lineWidth, height));

            var dotY = center;
            dc.DrawEllipse(_playheadBrush, null, new Point(markerX, dotY), dotRadius, dotRadius);
        }
    }

    private Geometry BuildLine(double width, double center, double amplitude)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var started = false;
            for (var x = 0.0; x <= width + 0.1; x += 4.0)
            {
                var y = WaveY(x, width, center, amplitude);
                var point = new Point(x, y);
                if (!started)
                {
                    context.BeginFigure(point, false, false);
                    started = true;
                }
                else
                {
                    context.LineTo(point, true, false);
                }
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private Geometry BuildGeometry(double width, double center, double amplitude, bool mirror)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(0, center), true, true);
            for (var x = 0.0; x <= width + 0.1; x += 4.0)
            {
                var y = WaveY(x, width, center, amplitude);
                if (mirror)
                {
                    y = center + (center - y);
                }

                context.LineTo(new Point(x, y), true, false);
            }

            context.LineTo(new Point(width, center), true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    private double WaveY(double x, double width, double center, double amplitude)
    {
        var t = x / Math.Max(1, width);
        var wave =
            Math.Sin(t * Math.PI * 1.8 + _phase) * 0.55
            + Math.Sin(t * Math.PI * 3.4 - _phase * 0.65) * 0.28
            + Math.Sin(t * Math.PI * 5.6 + _phase * 0.35) * 0.17;
        return center - wave * amplitude;
    }
}
