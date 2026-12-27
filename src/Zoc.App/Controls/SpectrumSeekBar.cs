using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Zoc.App.Controls;

/// <summary>
/// Спектральный прогресс-бар полного плеера: LED-полосы, низкие частоты слева,
/// высокие справа, отражение под базовой линией и перетаскивание для перемотки.
/// </summary>
public sealed class SpectrumSeekBar : FrameworkElement
{
    private static readonly (double Position, Color Color)[] GradientStops =
    [
        (0.00, Color.FromRgb(0xFF, 0x4B, 0x2B)),
        (0.20, Color.FromRgb(0xFF, 0x2E, 0x63)),
        (0.40, Color.FromRgb(0xE0, 0x2B, 0xFF)),
        (0.62, Color.FromRgb(0x9A, 0x5C, 0xFF)),
        (0.82, Color.FromRgb(0x2F, 0x9B, 0xFF)),
        (1.00, Color.FromRgb(0x5F, 0xE7, 0xFF)),
    ];

    private static readonly Brush GhostCellBrush = CreateBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush BaselineBrush = CreateBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PlayheadBrush = CreateBrush(Color.FromArgb(0xE8, 0xF7, 0xF5, 0xF3));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(SpectrumSeekBar),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValueChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(SpectrumSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(SpectrumSeekBar),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty BandsProperty = DependencyProperty.Register(
        nameof(Bands),
        typeof(float[]),
        typeof(SpectrumSeekBar),
        new FrameworkPropertyMetadata(null, OnBandsChanged));

    public static readonly DependencyProperty VolumeLevelProperty = DependencyProperty.Register(
        nameof(VolumeLevel),
        typeof(double),
        typeof(SpectrumSeekBar),
        new FrameworkPropertyMetadata(1.0));

    public static readonly DependencyProperty AnimateWhenInactiveProperty = DependencyProperty.Register(
        nameof(AnimateWhenInactive),
        typeof(bool),
        typeof(SpectrumSeekBar),
        new PropertyMetadata(false, (d, _) => ((SpectrumSeekBar)d).UpdateTimer()));

    private readonly DispatcherTimer _timer;
    private Window? _window;
    private float[] _target = Array.Empty<float>();
    private float[] _display = Array.Empty<float>();
    private float[] _peaks = Array.Empty<float>();
    private SolidColorBrush[] _brushes = Array.Empty<SolidColorBrush>();
    private StreamGeometry? _ghostGeometry;
    private double _ghostKey;
    private bool _dragging;
    private long _lastTicks;
    private double _lastValue;
    private long _lastValueTicks;
    private double _valueRate;
    private bool _hasLastValue;

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SpectrumSeekBar bar)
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

    /// <summary>Плавно предсказывает позицию между обновлениями Value (10 Гц) на кадрах 60 FPS.</summary>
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

    public SpectrumSeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        // 60 FPS: плавная LED-визуализация и плавное движение прогресса.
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

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SpectrumSeekBar bar)
        {
            bar.UpdateTimer();
            bar.InvalidateVisual();
        }
    }

    private static void OnBandsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SpectrumSeekBar bar)
        {
            return;
        }

        bar._target = e.NewValue as float[] ?? Array.Empty<float>();
        bar.EnsureArrays(bar._target.Length);
        if (bar.IsPlaying)
        {
            bar.UpdateTimer();
        }
    }

    private void EnsureArrays(int count)
    {
        if (count <= 0)
        {
            count = 48;
        }

        if (_display.Length == count)
        {
            return;
        }

        _display = new float[count];
        _peaks = new float[count];
    }

    private void EnsureBrushes(int count)
    {
        if (_brushes.Length >= count)
        {
            return;
        }

        _brushes = new SolidColorBrush[count];
        for (var i = 0; i < count; i++)
        {
            _brushes[i] = CreateBrush(ColorAt(count <= 1 ? 0 : i / (double)(count - 1)));
        }
    }

    private static Color ColorAt(double position)
    {
        position = Math.Clamp(position, 0, 1);
        for (var i = 1; i < GradientStops.Length; i++)
        {
            if (position > GradientStops[i].Position)
            {
                continue;
            }

            var left = GradientStops[i - 1];
            var right = GradientStops[i];
            var span = Math.Max(0.0001, right.Position - left.Position);
            var t = (position - left.Position) / span;
            return Color.FromRgb(
                (byte)(left.Color.R + (right.Color.R - left.Color.R) * t),
                (byte)(left.Color.G + (right.Color.G - left.Color.G) * t),
                (byte)(left.Color.B + (right.Color.B - left.Color.B) * t));
        }

        return GradientStops[^1].Color;
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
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

    private void SetFromPoint(Point point)
    {
        if (ActualWidth <= 0)
        {
            return;
        }

        Value = Maximum * Math.Clamp(point.X / ActualWidth, 0, 1);
    }

    private void UpdateTimer()
    {
        var window = Window.GetWindow(this);
        var minimized = window?.WindowState == WindowState.Minimized;
        var hostActive = AnimateWhenInactive || (window?.IsActive ?? true);
        if (IsLoaded && IsVisible && !minimized && hostActive && ((IsPlaying && _target.Length > 0) || HasEnergy()))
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

    private bool HasEnergy()
    {
        foreach (var level in _display)
        {
            if (level > 0.004f)
            {
                return true;
            }
        }

        return false;
    }

    private void Advance()
    {
        EnsureArrays(_target.Length);
        var now = Stopwatch.GetTimestamp();
        var dt = _lastTicks == 0
            ? 1.0 / 60.0
            : Math.Clamp((now - _lastTicks) / (double)Stopwatch.Frequency, 0.004, 0.08);
        _lastTicks = now;
        // Коэффициенты подобраны для шага 65 мс; пересчитываем их под реальный dt (60 FPS).
        var step = dt / 0.065;
        var attack = 1.0 - Math.Pow(1.0 - 0.52, step);
        var decay = 1.0 - Math.Pow(1.0 - 0.16, step);
        var peakDecay = (float)(0.010 * step);
        var playing = IsPlaying;
        var active = false;
        for (var i = 0; i < _display.Length; i++)
        {
            var target = playing && i < _target.Length ? Math.Clamp(_target[i], 0f, 1f) : 0f;
            if (target > _display[i])
            {
                _display[i] += (target - _display[i]) * (float)attack;
            }
            else
            {
                _display[i] += (target - _display[i]) * (float)decay;
            }

            if (_display[i] < 0.004f)
            {
                _display[i] = 0;
            }
            else
            {
                active = true;
            }

            _peaks[i] = Math.Max(_display[i], _peaks[i] - peakDecay);
        }

        InvalidateVisual();
        if (!active && !playing)
        {
            _timer.Stop();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 40 || height < 18)
        {
            return;
        }

        // Прозрачный фон делаем кликабельным ещё до проверки высоты.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var count = Math.Clamp(_display.Length == 0 ? 48 : _display.Length, 24, 72);
        EnsureArrays(count);
        EnsureBrushes(count);

        var gap = count > 56 ? 1.2 : 1.6;
        var barWidth = Math.Max(1.6, (width - gap * (count - 1)) / count);
        var baseline = height * 0.69;
        var maxBarHeight = Math.Max(8, baseline - 4);
        const double cellHeight = 3.2;
        const double cellStep = 4.9;
        var cells = Math.Max(2, (int)(maxBarHeight / cellStep));

        var progress = Maximum <= 0 ? 0 : Math.Clamp(GetSmoothValue() / Maximum, 0, 1);
        var progressX = width * progress;

        // Базовая линия и лёгкий «стеклянный» низ.
        dc.DrawRectangle(BaselineBrush, null, new Rect(0, baseline, width, 1));
        dc.PushOpacity(0.16);
        dc.DrawRectangle(GhostCellBrush, null, new Rect(0, baseline, width, Math.Max(1, height - baseline)));
        dc.Pop();

        // Сетка неактивных LED-ячеек — одной кэшированной геометрией (а не сотнями вызовов за кадр).
        var ghostKey = width * 1000003.0 + height * 10007.0 + count * 101.0 + cells * 7.0 + barWidth * 997.0 + gap * 13.0;
        if (_ghostGeometry is null || Math.Abs(_ghostKey - ghostKey) > 0.001)
        {
            _ghostKey = ghostKey;
            var ghost = new StreamGeometry();
            using (var gctx = ghost.Open())
            {
                for (var i = 0; i < count; i++)
                {
                    var gx = i * (barWidth + gap);
                    for (var cell = 0; cell < cells; cell++)
                    {
                        var gy = baseline - (cell + 1) * cellStep + (cellStep - cellHeight);
                        gctx.BeginFigure(new Point(gx, gy), isFilled: true, isClosed: true);
                        gctx.LineTo(new Point(gx + barWidth, gy), false, false);
                        gctx.LineTo(new Point(gx + barWidth, gy + cellHeight), false, false);
                        gctx.LineTo(new Point(gx, gy + cellHeight), false, false);
                    }
                }
            }

            ghost.Freeze();
            _ghostGeometry = ghost;
        }

        dc.DrawGeometry(GhostCellBrush, null, _ghostGeometry);

        var volumeScale = 1.0;
        for (var i = 0; i < count; i++)
        {
            var x = i * (barWidth + gap);
            var brush = _brushes[i];
            var level = (i < _display.Length ? _display[i] : 0) * volumeScale;
            var lit = Math.Clamp((int)Math.Round(level * cells), 0, cells);
            var centerX = x + barWidth / 2;
            var played = centerX <= progressX;

            if (lit == 0)
            {
                continue;
            }

            dc.PushOpacity(played ? 1.0 : 0.46);
            for (var cell = 0; cell < lit; cell++)
            {
                var y = baseline - (cell + 1) * cellStep + (cellStep - cellHeight);
                dc.DrawRectangle(brush, null, new Rect(x, y, barWidth, cellHeight));
            }

            // Отражение под линией — как у настоящего LED-визуализатора.
            var reflectedHeight = Math.Min(height - baseline - 2, lit * cellStep * 0.30);
            if (reflectedHeight > 2)
            {
                dc.PushOpacity(0.18);
                dc.DrawRectangle(brush, null, new Rect(x, baseline + 2, barWidth, reflectedHeight));
                dc.Pop();
            }

            dc.Pop();

            // Медленно опадающий пик.
            var peakLevel = _peaks.Length > i ? _peaks[i] * volumeScale : 0;
            if (peakLevel > level + 0.035)
            {
                var peakCell = Math.Clamp((int)Math.Round(peakLevel * cells), 0, cells - 1);
                var peakY = baseline - (peakCell + 1) * cellStep + (cellStep - cellHeight);
                dc.PushOpacity(0.85);
                dc.DrawRectangle(brush, null, new Rect(x, peakY, barWidth, 2.0));
                dc.Pop();
            }
        }

        // Тонкий маркер текущей позиции.
        if (progress > 0 && progress < 1)
        {
            dc.DrawRectangle(
                PlayheadBrush,
                null,
                new Rect(Math.Clamp(progressX - 0.6, 0, width - 1.2), 0, 1.2, height));
            dc.DrawEllipse(
                PlayheadBrush,
                null,
                new Point(progressX, baseline + 4),
                2.4,
                2.4);
        }
    }
}
