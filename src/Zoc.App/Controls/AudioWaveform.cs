using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Zoc.App.Controls;

/// <summary>
/// «Классическая» полоса прогресса: тонкие вертикальные полоски,
/// образующие волну. Прослушанная часть подсвечена акцентом.
/// Полоски плавно реагируют на спектр трека (60 fps), а на паузе замирают.
/// </summary>
public sealed class AudioWaveform : FrameworkElement
{
    private const double BarGap = 2.5;
    private const double BarPeriod = 5.6;
    // Высота полосок в паузе: ровная спокойная линия без «играющей» волны.
    private const float PausedLevel = 0.08f;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValueChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    public static readonly DependencyProperty BassLevelProperty = DependencyProperty.Register(
        nameof(BassLevel),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(0.0));

    public static readonly DependencyProperty MidLevelProperty = DependencyProperty.Register(
        nameof(MidLevel),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(0.0));

    public static readonly DependencyProperty HighLevelProperty = DependencyProperty.Register(
        nameof(HighLevel),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(0.0));

    public static readonly DependencyProperty VolumeLevelProperty = DependencyProperty.Register(
        nameof(VolumeLevel),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(1.0));

    public static readonly DependencyProperty MinimumLevelProperty = DependencyProperty.Register(
        nameof(MinimumLevel),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(0.3));

    public static readonly DependencyProperty BandsProperty = DependencyProperty.Register(
        nameof(Bands),
        typeof(float[]),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FullAccentProperty = DependencyProperty.Register(
        nameof(FullAccent),
        typeof(bool),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Продолжать анимацию, даже когда окно неактивно (для оверлея поверх других программ).</summary>
    public static readonly DependencyProperty AnimateWhenInactiveProperty = DependencyProperty.Register(
        nameof(AnimateWhenInactive),
        typeof(bool),
        typeof(AudioWaveform),
        new PropertyMetadata(false, (d, _) => ((AudioWaveform)d).UpdateRendering()));

    private readonly DispatcherTimer _frameTimer;
    private Window? _window;
    private bool _hasMotion;
    private double _phase;
    private long _lastFrameTicks;
    private double _lastValue;
    private long _lastValueTicks;
    private double _valueRate;
    private bool _hasLastValue;
    private float[] _display = Array.Empty<float>();
    private float[] _targets = Array.Empty<float>();
    private float[] _calm = Array.Empty<float>();
    private int _barCount;
    private Brush? _cachedAccentSource;
    private Brush? _cachedMutedSource;
    private Brush? _accentBrush;
    private Brush? _mutedBrush;
    private Brush? _glowBrush;

    public AudioWaveform()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        // 60 FPS: плавное движение полосок прогресса и спектра.
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / 60.0),
        };
        _frameTimer.Tick += (_, _) => OnFrameTick();
        Loaded += (_, _) =>
        {
            HookWindow();
            UpdateRendering();
            InvalidateVisual();
        };
        Unloaded += (_, _) =>
        {
            UnhookWindow();
            _frameTimer.Stop();
        };
        IsVisibleChanged += (_, _) => UpdateRendering();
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
            _window.Activated += OnWindowActivationChanged;
            _window.Deactivated += OnWindowActivationChanged;
        }
    }

    private void UnhookWindow()
    {
        if (_window is not null)
        {
            _window.StateChanged -= OnWindowStateChanged;
            _window.Activated -= OnWindowActivationChanged;
            _window.Deactivated -= OnWindowActivationChanged;
            _window = null;
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateRendering();

    private void OnWindowActivationChanged(object? sender, EventArgs e) => UpdateRendering();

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

    public double BassLevel
    {
        get => (double)GetValue(BassLevelProperty);
        set => SetValue(BassLevelProperty, value);
    }

    public double MidLevel
    {
        get => (double)GetValue(MidLevelProperty);
        set => SetValue(MidLevelProperty, value);
    }

    public double HighLevel
    {
        get => (double)GetValue(HighLevelProperty);
        set => SetValue(HighLevelProperty, value);
    }

    public double VolumeLevel
    {
        get => (double)GetValue(VolumeLevelProperty);
        set => SetValue(VolumeLevelProperty, value);
    }

    /// <summary>
    /// Минимальная амплитуда при воспроизведении. Оставлено для совместимости
    /// с привязками в разметке.
    /// </summary>
    public double MinimumLevel
    {
        get => (double)GetValue(MinimumLevelProperty);
        set => SetValue(MinimumLevelProperty, value);
    }

    /// <summary>Спектральные полосы текущего трека (48 значений 0..1).</summary>
    public float[]? Bands
    {
        get => (float[]?)GetValue(BandsProperty);
        set => SetValue(BandsProperty, value);
    }

    /// <summary>Акцентный цвет для прослушанной части (подстраивается под обложку трека).</summary>
    public Brush? AccentBrush
    {
        get => (Brush?)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    /// <summary>
    /// Красить акцентом все полоски сразу, без деления на прослушанные и оставшиеся.
    /// Используется в компактном оверлее и пилюле.
    /// </summary>
    public bool FullAccent
    {
        get => (bool)GetValue(FullAccentProperty);
        set => SetValue(FullAccentProperty, value);
    }

    public bool AnimateWhenInactive
    {
        get => (bool)GetValue(AnimateWhenInactiveProperty);
        set => SetValue(AnimateWhenInactiveProperty, value);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        CaptureMouse();
        _valueRate = 0;
        SetFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            _valueRate = 0;
            SetFromPoint(e.GetPosition(this));
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 12 || height < 10)
        {
            return;
        }

        // Прозрачная подложка делает кликабельной всю полосу, а не только полоски.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var metrics = GetMetrics(width, height);
        EnsureBuffers(metrics.Bars, calm: !IsPlaying && !_frameTimer.IsEnabled);

        var accentSource = AccentBrush
            ?? TryFindResource("AccentBrush") as Brush
            ?? Brushes.OrangeRed;
        var mutedSource = TryFindResource("LineBrush") as Brush
            ?? TryFindResource("MutedBrush") as Brush
            ?? Brushes.Gray;
        if (!ReferenceEquals(accentSource, _cachedAccentSource)
            || !ReferenceEquals(mutedSource, _cachedMutedSource)
            || _accentBrush is null
            || _mutedBrush is null
            || _glowBrush is null)
        {
            _cachedAccentSource = accentSource;
            _cachedMutedSource = mutedSource;
            var mutedClone = mutedSource.Clone();
            mutedClone.Opacity = 0.85 * mutedSource.Opacity;
            mutedClone.Freeze();
            var glowColor = (accentSource as SolidColorBrush)?.Color ?? Color.FromRgb(255, 138, 96);
            var glowBrush = new SolidColorBrush(Color.FromArgb(48, glowColor.R, glowColor.G, glowColor.B));
            glowBrush.Freeze();
            _accentBrush = accentSource;
            _mutedBrush = mutedClone;
            _glowBrush = glowBrush;
        }

        var accent = _accentBrush ?? accentSource;
        var muted = _mutedBrush ?? Brushes.Gray;
        var glow = _glowBrush ?? Brushes.Transparent;

        var displayValue = GetSmoothValue();
        var ratio = Maximum <= 0 ? 0 : Math.Clamp(displayValue / Maximum, 0, 1);
        var progressX = width * ratio;
        var fillAll = FullAccent;
        var radius = metrics.BarWidth / 2.0;
        var glowWidth = metrics.BarWidth + 3.0;
        var glowRadius = radius + 1.5;

        // Сначала мягкое свечение под прослушанными полосками, затем сами полоски —
        // так свечение не перекрывает и не размывает чёткие края.
        for (var i = 0; i < metrics.Bars; i++)
        {
            var x = i * (metrics.BarWidth + BarGap);
            if (!fillAll && x + metrics.BarWidth / 2.0 > progressX)
            {
                continue;
            }

            var value = i < _display.Length
                ? _display[i]
                : IsPlaying && i < _calm.Length ? _calm[i] : PausedLevel;
            var barHeight = metrics.MinBarHeight
                            + (metrics.MaxBarHeight - metrics.MinBarHeight) * Math.Clamp(value, 0f, 1f);
            barHeight = Math.Clamp(barHeight, metrics.MinBarHeight, metrics.MaxBarHeight);
            var glowHeight = barHeight + 6.0;
            dc.DrawRoundedRectangle(
                glow,
                null,
                new Rect(x - 1.5, (height - glowHeight) / 2.0, glowWidth, glowHeight),
                glowRadius,
                glowRadius);
        }

        for (var i = 0; i < metrics.Bars; i++)
        {
            var value = i < _display.Length
                ? _display[i]
                : IsPlaying && i < _calm.Length ? _calm[i] : PausedLevel;
            var barHeight = metrics.MinBarHeight
                            + (metrics.MaxBarHeight - metrics.MinBarHeight) * Math.Clamp(value, 0f, 1f);
            barHeight = Math.Clamp(barHeight, metrics.MinBarHeight, metrics.MaxBarHeight);
            var x = i * (metrics.BarWidth + BarGap);
            var y = (height - barHeight) / 2.0;
            var brush = fillAll || x + metrics.BarWidth / 2.0 <= progressX ? accent : muted;
            dc.DrawRoundedRectangle(
                brush,
                null,
                new Rect(x, y, metrics.BarWidth, barHeight),
                radius,
                radius);
        }
    }

    private void SetFromPoint(Point point)
    {
        if (ActualWidth <= 0)
        {
            return;
        }

        var ratio = Math.Clamp(point.X / ActualWidth, 0, 1);
        Value = Maximum * ratio;
    }

    private double GetSmoothValue()
    {
        var value = Value;
        if (!IsPlaying || !_hasLastValue || _valueRate <= 0 || _lastValueTicks == 0)
        {
            return value;
        }

        // Позиция в плеере приходит ~10 раз в секунду. Между обновлениями
        // доигрываем прогресс по измеренной скорости, чтобы полоса двигалась
        // плавно на 60 FPS, а не шагами по 100 мс.
        var elapsed = (Stopwatch.GetTimestamp() - _lastValueTicks) / (double)Stopwatch.Frequency;
        if (elapsed <= 0)
        {
            return value;
        }

        var predicted = value + _valueRate * Math.Min(elapsed, 0.32);
        return Math.Clamp(predicted, 0, Maximum > 0 ? Maximum : value);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AudioWaveform waveform)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var newValue = (double)e.NewValue;
        var changedByUser = !waveform._frameTimer.IsEnabled;
        if (waveform._hasLastValue && !changedByUser)
        {
            var elapsed = (now - waveform._lastValueTicks) / (double)Stopwatch.Frequency;
            var delta = newValue - waveform._lastValue;
            if (elapsed is > 0.02 and < 0.8
                && delta >= -0.05
                && waveform.Maximum > 0
                && delta <= Math.Max(1.0, waveform.Maximum * 0.25))
            {
                var instantRate = delta / elapsed;
                if (instantRate is >= 0 and <= 4.0)
                {
                    waveform._valueRate = waveform._valueRate <= 0
                        ? instantRate
                        : waveform._valueRate * 0.5 + instantRate * 0.5;
                }
                else
                {
                    waveform._valueRate = 0;
                }
            }
            else
            {
                // Перемотка или скачок позиции — не экстраполируем.
                waveform._valueRate = 0;
            }
        }
        else
        {
            waveform._valueRate = 0;
        }

        waveform._lastValue = newValue;
        waveform._lastValueTicks = now;
        waveform._hasLastValue = true;

        if (!waveform._frameTimer.IsEnabled)
        {
            // Скрытые элементы (например, закрытый оверлей) не перерисовываем вовсе.
            waveform.InvalidateVisual();
        }
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AudioWaveform waveform)
        {
            if ((bool)e.NewValue)
            {
                waveform._hasMotion = true;
            }
            else
            {
                // На паузе не экстраполируем позицию и плавно опускаем полоски.
                waveform._valueRate = 0;
                if (waveform._frameTimer.IsEnabled)
                {
                    waveform._hasMotion = true;
                }
            }

            waveform.UpdateRendering();
            waveform.InvalidateVisual();
        }
    }

    private void UpdateRendering()
    {
        HookWindow();
        var minimized = _window?.WindowState == WindowState.Minimized;
        var hostActive = AnimateWhenInactive || (_window?.IsActive ?? true);
        var shouldRun = IsLoaded && IsVisible && !minimized && hostActive && (IsPlaying || _hasMotion);
        if (shouldRun)
        {
            if (!_frameTimer.IsEnabled)
            {
                _lastFrameTicks = 0;
                _frameTimer.Start();
            }
        }
        else
        {
            _frameTimer.Stop();
        }
    }

    private void OnFrameTick()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _lastFrameTicks == 0
            ? _frameTimer.Interval.TotalSeconds
            : Math.Clamp((now - _lastFrameTicks) / (double)Stopwatch.Frequency, 0.001, 0.12);
        _lastFrameTicks = now;

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 12 || height < 10)
        {
            return;
        }

        var metrics = GetMetrics(width, height);
        EnsureBuffers(metrics.Bars, calm: false);

        if (IsPlaying)
        {
            _phase += dt * 2.7;
        }

        var playing = IsPlaying;
        var volume = (float)Math.Clamp(VolumeLevel, 0, 1);
        var bass = (float)Math.Clamp(BassLevel, 0, 1);
        var mid = (float)Math.Clamp(MidLevel, 0, 1);
        var high = (float)Math.Clamp(HighLevel, 0, 1);
        var bands = Bands;
        var maxMotion = 0.0;

        for (var i = 0; i < metrics.Bars; i++)
        {
            var calm = i < _calm.Length ? _calm[i] : CalmEnvelope(i, metrics.Bars);
            float target;
            if (playing)
            {
                var level = SpectrumLevel(i, metrics.Bars, bands, bass, mid, high, volume);
                var breathe = 0.04f * (float)Math.Sin(_phase * 1.9 + i * 0.52);
                var body = calm * (0.44f + 0.92f * level) + 0.22f * level;
                var shimmer = 0.11f * level
                    * (float)Math.Pow(Math.Abs(Math.Sin(_phase * 3.3 + i * 1.31)), 3.0);
                target = (float)Math.Clamp(
                    (double)(body + shimmer + breathe * (0.3f + 0.7f * level)),
                    0.05,
                    1.0);
            }
            else
            {
                target = PausedLevel;
            }

            var current = _display[i];
            var rate = playing
                ? (target > current ? 26.0 : 8.5)
                : 14.0;
            var alpha = 1.0 - Math.Exp(-rate * dt);
            var next = current + (target - current) * (float)alpha;
            if (Math.Abs(next - target) < 0.0015f)
            {
                next = target;
            }

            _display[i] = next;
            _targets[i] = target;
            var motion = playing ? Math.Abs(next - calm) : Math.Abs(next - PausedLevel);
            if (motion > maxMotion)
            {
                maxMotion = motion;
            }
        }

        InvalidateVisual();

        if (!playing)
        {
            _hasMotion = maxMotion > 0.005;
            if (!_hasMotion)
            {
                _frameTimer.Stop();
            }
        }
    }

    private static float CalmEnvelope(int index, int bars)
    {
        var t = bars <= 1 ? 0.0 : (double)index / (bars - 1);
        var envelope = 0.46
            + 0.22 * Math.Sin(t * Math.PI * 2 * 1.35 + 0.4)
            + 0.16 * Math.Sin(t * Math.PI * 2 * 3.1 + 1.7)
            + 0.10 * Math.Sin(t * Math.PI * 2 * 6.7 + 0.9)
            + 0.06 * Math.Sin(index * 2.17 + 0.3);
        var texture = 0.72 + 0.28 * Math.Abs(Math.Sin(index * 1.91 + 0.7) * Math.Cos(index * 0.73 + 0.2));
        var tail = 1.0 - 0.58 * Math.Pow(t, 4);
        return (float)Math.Clamp(envelope * texture * tail, 0.08, 1.0);
    }

    private static float SpectrumLevel(
        int index,
        int bars,
        float[]? bands,
        float bass,
        float mid,
        float high,
        float volume)
    {
        if (bands is { Length: > 0 })
        {
            var position = bars <= 1
                ? 0.0
                : (double)index / (bars - 1) * (bands.Length - 1);
            var first = (int)Math.Floor(position);
            var second = Math.Clamp(first + 1, 0, bands.Length - 1);
            first = Math.Clamp(first, 0, bands.Length - 1);
            var previous = Math.Max(0, first - 1);
            var next = Math.Min(bands.Length - 1, second + 1);
            var fraction = (float)(position - Math.Floor(position));
            var a = bands[first];
            var b = bands[second];
            // Лёгкое сглаживание соседних полос убирает «дребезг» одиночных полос.
            var mixed = (bands[previous] + a * 2f + b * 2f + bands[next]) / 6f;
            mixed = a + (b - a) * fraction * 0.35f + mixed * 0.65f;
            return Math.Clamp((float)Math.Pow(Math.Clamp(mixed * 1.08f, 0f, 1f), 0.8), 0f, 1f);
        }

        var segment = bars <= 1 ? 0.0 : (double)index / (bars - 1);
        var fallback = segment < 0.34 ? bass : segment < 0.67 ? mid : high;
        return Math.Clamp((float)Math.Pow(Math.Clamp(fallback, 0.0, 1.0), 0.85) * (0.75f + 0.25f * volume), 0f, 1f);
    }

    private void EnsureBuffers(int bars, bool calm)
    {
        if (_display.Length != bars || _targets.Length != bars || _barCount != bars || _calm.Length != bars)
        {
            _barCount = bars;
            _display = new float[bars];
            _targets = new float[bars];
            _calm = new float[bars];
            for (var i = 0; i < bars; i++)
            {
                _display[i] = PausedLevel;
                _targets[i] = PausedLevel;
                // Спокойная огибающая зависит только от индекса и числа полосок —
                // считаем один раз, а не по нескольку раз за каждый кадр.
                _calm[i] = CalmEnvelope(i, bars);
            }
        }

        if (calm && !_frameTimer.IsEnabled)
        {
            for (var i = 0; i < bars; i++)
            {
                _display[i] = PausedLevel;
                _targets[i] = PausedLevel;
            }
        }
    }

    private readonly record struct WaveMetrics(
        int Bars,
        double BarWidth,
        double MinBarHeight,
        double MaxBarHeight);

    private static WaveMetrics GetMetrics(double width, double height)
    {
        var bars = Math.Clamp((int)Math.Round((width + BarGap) / BarPeriod), 8, 180);
        var barWidth = Math.Max(1.4, (width - BarGap * (bars - 1)) / bars);
        var maxBarHeight = Math.Min(Math.Max(4.0, height - 4.0), 32.0);
        var minBarHeight = Math.Min(maxBarHeight, Math.Max(2.4, barWidth * 0.9));
        return new WaveMetrics(bars, barWidth, minBarHeight, maxBarHeight);
    }
}
