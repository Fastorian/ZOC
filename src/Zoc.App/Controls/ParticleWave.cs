using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Волна из частиц для hero-плитки «VK Микс» / «Моя волна».
/// Несколько слоёв «горной гряды» плавно перекатываются, края растворяются
/// в фоне (без обрезки). Основной цвет берётся из палитры обложки трека
/// и плавно перетекает в новый при переключении композиции.
/// Для экономии ресурсов частицы одного уровня яркости рисуются одной геометрией,
/// а высоты волн считаются по небольшой таблице.
/// </summary>
public sealed class ParticleWave : FrameworkElement
{
    private struct Particle
    {
        public double X;       // 0..1 по ширине
        public double Layer;   // 0 — дальний план, 1 — ближний
        public double Jitter;  // вертикальный разброс «пыли»
        public double Phase;
        public double Size;
        public double Twinkle;
    }

    private enum GatherState
    {
        Normal,
        Gathering,
        Holding,
        Returning,
    }

    private const int Levels = 6;
    private const int ParticleCount = 420;
    private const int LayerSteps = 8;
    private const int XSamples = 32;
    private const double GatherUpMs = 950.0;
    private const double GatherDownMs = 1000.0;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(1000.0 / 24.0);
    private static readonly TimeSpan ColorTransition = TimeSpan.FromMilliseconds(900);
    private static readonly Color DefaultTint = Color.FromRgb(90, 200, 150);
    private static readonly Color DefaultDot = Color.FromRgb(240, 242, 248);

    private readonly double[,] _waveTable = new double[LayerSteps + 1, XSamples + 1];
    private readonly StreamGeometry[] _geometries = new StreamGeometry[Levels];
    private readonly StreamGeometryContext[] _contexts = new StreamGeometryContext[Levels];
    private SolidColorBrush[] _brushes = Array.Empty<SolidColorBrush>();
    private RadialGradientBrush? _glowBrush;
    private RadialGradientBrush? _backdropBrush;
    private RadialGradientBrush? _gatherGlowBrush;
    private GatherState _gatherState = GatherState.Normal;
    private double _gatherAmount;
    private double _gatherStartAmount;
    private double _gatherSpin;
    private long _gatherStartTicks;
    private long _lastGatherTickTicks;
    private Color _targetTint = DefaultTint;
    private Color _targetDot = DefaultDot;
    private Color _shownTint = DefaultTint;
    private Color _shownDot = DefaultDot;
    private Color _startTint = DefaultTint;
    private Color _startDot = DefaultDot;
    private long _colorTransitionStart;
    private bool _hasShownColors;
    private bool _colorAnimating;
    private bool _brushesDirty = true;
    private readonly Particle[] _particles;
    private readonly DispatcherTimer _timer;
    private readonly long _startTicks = Environment.TickCount64;
    private Window? _host;
    private System.Windows.Controls.ScrollViewer? _parentScroll;
    private long _scrollSuppressUntil;
    private long _lastRenderTicks;
    private bool _timerRunning;

    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(
            nameof(IsActive),
            typeof(bool),
            typeof(ParticleWave),
            new FrameworkPropertyMetadata(true, OnActiveChanged));

    /// <summary>Основной цвет волны (палитра обложки текущего трека): свечение, дымка и оттенок частиц.</summary>
    public static readonly DependencyProperty TintProperty =
        DependencyProperty.Register(
            nameof(Tint),
            typeof(Brush),
            typeof(ParticleWave),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushChanged));

    /// <summary>Базовый цвет частиц (обычно цвет текста темы).</summary>
    public static readonly DependencyProperty DotBrushProperty =
        DependencyProperty.Register(
            nameof(DotBrush),
            typeof(Brush),
            typeof(ParticleWave),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushChanged));

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public Brush? Tint
    {
        get => (Brush?)GetValue(TintProperty);
        set => SetValue(TintProperty, value);
    }

    public Brush? DotBrush
    {
        get => (Brush?)GetValue(DotBrushProperty);
        set => SetValue(DotBrushProperty, value);
    }

    public ParticleWave()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _particles = BuildParticles();
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = FrameInterval,
        };
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) =>
        {
            HookHost();
            UiAnimationSettings.Changed += UpdateTimer;
            UpdateTimer();
        };
        Unloaded += (_, _) =>
        {
            UiAnimationSettings.Changed -= UpdateTimer;
            UnhookHost();
            ResetGather();
            StopTimer();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
    }

    private static void OnActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ParticleWave wave)
        {
            if (!wave.IsActive)
            {
                wave.ResetGather();
            }

            wave.UpdateTimer();
        }
    }

    /// <summary>
    /// Запускает анимацию сбора частиц в крутящееся кольцо (по нажатию на «Мою волну»/VK Микс).
    /// </summary>
    public void BeginGather()
    {
        if (UiAnimationSettings.ReduceAnimations)
        {
            return;
        }

        var now = Environment.TickCount64;
        UpdateGatherAmount(now);
        _gatherStartAmount = _gatherAmount;
        _gatherStartTicks = now;
        _gatherState = GatherState.Gathering;
        _lastGatherTickTicks = now;
        InvalidateVisual();
    }

    /// <summary>
    /// Возвращает частицы на свои места в волне. Задача завершается, когда анимация возврата
    /// визуально закончена — чтобы можно было переключить раздел уже после неё.
    /// </summary>
    public async Task ReturnToWaveAsync()
    {
        if (UiAnimationSettings.ReduceAnimations)
        {
            ResetGather();
            InvalidateVisual();
            return;
        }

        var now = Environment.TickCount64;
        UpdateGatherAmount(now);
        if (_gatherState == GatherState.Normal && _gatherAmount <= 0.001)
        {
            return;
        }

        _gatherStartAmount = _gatherAmount;
        _gatherStartTicks = now;
        _gatherState = GatherState.Returning;
        InvalidateVisual();
        // Возврат всегда идёт до полного завершения кривой SmootherStep.
        await Task.Delay((int)GatherDownMs + 20).ConfigureAwait(true);
    }

    private void ResetGather()
    {
        _gatherState = GatherState.Normal;
        _gatherAmount = 0;
        _gatherStartAmount = 0;
        _gatherSpin = 0;
        _gatherStartTicks = 0;
        _lastGatherTickTicks = 0;
    }

    private void UpdateGatherAmount(long now)
    {
        if (_gatherState == GatherState.Gathering)
        {
            var t = Math.Clamp((now - _gatherStartTicks) / GatherUpMs, 0, 1);
            var eased = SmootherStep(t);
            _gatherAmount = _gatherStartAmount + (1.0 - _gatherStartAmount) * eased;
            if (t >= 1)
            {
                _gatherAmount = 1;
                _gatherState = GatherState.Holding;
            }
        }
        else if (_gatherState == GatherState.Returning)
        {
            var t = Math.Clamp((now - _gatherStartTicks) / GatherDownMs, 0, 1);
            var eased = SmootherStep(t);
            _gatherAmount = _gatherStartAmount * (1.0 - eased);
            if (t >= 1)
            {
                _gatherAmount = 0;
                _gatherState = GatherState.Normal;
                _gatherSpin = 0;
            }
        }
    }

    private static double SmootherStep(double t) =>
        t * t * t * (t * (t * 6 - 15) + 10);

    private static void OnBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ParticleWave wave)
        {
            wave.OnTargetColorsChanged();
        }
    }

    private void OnTargetColorsChanged()
    {
        var tint = GetColor(Tint, DefaultTint);
        var dot = GetColor(DotBrush, DefaultDot);

        if (!_hasShownColors)
        {
            _hasShownColors = true;
            _targetTint = tint;
            _targetDot = dot;
            _shownTint = tint;
            _shownDot = dot;
            _brushesDirty = true;
            InvalidateVisual();
            return;
        }

        if (tint == _targetTint && dot == _targetDot)
        {
            return;
        }

        _targetTint = tint;
        _targetDot = dot;

        if (!_timerRunning || UiAnimationSettings.ReduceAnimations)
        {
            // Волна сейчас не анимируется — сразу показываем актуальный цвет,
            // чтобы при возврате на главную не было устаревшего оттенка.
            _colorAnimating = false;
            _shownTint = tint;
            _shownDot = dot;
            _brushesDirty = true;
            InvalidateVisual();
            return;
        }

        // Плавно перетекаем из текущего (возможно, ещё не завершённого) цвета в новый.
        _startTint = _shownTint;
        _startDot = _shownDot;
        _colorTransitionStart = Environment.TickCount64;
        _colorAnimating = true;
    }

    private void HookHost()
    {
        var host = Window.GetWindow(this);
        if (ReferenceEquals(host, _host)
            && ReferenceEquals(FindParentScrollViewer(), _parentScroll))
        {
            return;
        }

        UnhookHost();
        _host = host;
        if (_host is not null)
        {
            _host.Activated += OnHostStateChanged;
            _host.Deactivated += OnHostStateChanged;
            _host.StateChanged += OnHostStateChanged;
            _host.IsVisibleChanged += OnHostVisibilityChanged;
        }

        _parentScroll = FindParentScrollViewer();
        if (_parentScroll is not null)
        {
            _parentScroll.ScrollChanged += OnParentScrollChanged;
        }
    }

    private void UnhookHost()
    {
        if (_parentScroll is not null)
        {
            _parentScroll.ScrollChanged -= OnParentScrollChanged;
            _parentScroll = null;
        }

        if (_host is null)
        {
            return;
        }

        _host.Activated -= OnHostStateChanged;
        _host.Deactivated -= OnHostStateChanged;
        _host.StateChanged -= OnHostStateChanged;
        _host.IsVisibleChanged -= OnHostVisibilityChanged;
        _host = null;
    }

    private System.Windows.Controls.ScrollViewer? FindParentScrollViewer()
    {
        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is System.Windows.Controls.ScrollViewer viewer)
            {
                return viewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnParentScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0 && e.HorizontalChange == 0)
        {
            return;
        }

        // Небольшая пауза после последнего сдвига прокрутки: во время неё
        // волна не перерисовывается, поэтому страница листается плавнее.
        _scrollSuppressUntil = Environment.TickCount64 + 120;
    }

    private void OnHostStateChanged(object? sender, EventArgs e) => UpdateTimer();

    private void OnHostVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateTimer();

    private bool ShouldRun()
    {
        if (!IsActive || !IsLoaded || !IsVisible)
        {
            return false;
        }

        return _host is null
               || (_host.IsActive && _host.IsVisible && _host.WindowState != WindowState.Minimized);
    }

    private void UpdateTimer()
    {
        if (!UiAnimationSettings.ReduceAnimations && ShouldRun())
        {
            if (!_timerRunning)
            {
                _timerRunning = true;
                _lastRenderTicks = 0;
                _timer.Start();
            }
        }
        else
        {
            StopTimer();
        }
    }

    private void StopTimer()
    {
        if (!_timerRunning)
        {
            return;
        }

        _timerRunning = false;
        _timer.Stop();
        if (_colorAnimating)
        {
            // Догоняем целевой цвет, чтобы статичный кадр не застыл на середине перехода.
            _colorAnimating = false;
            _shownTint = _targetTint;
            _shownDot = _targetDot;
            _brushesDirty = true;
        }

        // Перерисовываем статичный кадр, чтобы волна не пропадала при остановке.
        InvalidateVisual();
    }

    private void Tick()
    {
        if (!IsLoaded || !IsVisible)
        {
            return;
        }

        var now = Environment.TickCount64;
        // Во время прокрутки страницы не перерисовываем волну: WPF и так
        // перестраивает кадр, и лишняя анимация частиц делает скролл дёрганым.
        if (now < _scrollSuppressUntil)
        {
            return;
        }

        if (now - _lastRenderTicks < 30)
        {
            return;
        }

        if (!IsInViewport())
        {
            return;
        }

        _lastRenderTicks = now;
        UpdateGatherAmount(now);
        if (_gatherState != GatherState.Normal || _gatherAmount > 0.0001)
        {
            var dt = _lastGatherTickTicks == 0
                ? FrameInterval.TotalSeconds
                : Math.Clamp((now - _lastGatherTickTicks) / 1000.0, 0, 0.1);
            _lastGatherTickTicks = now;
            _gatherSpin = (_gatherSpin + dt * (0.8 + 1.7 * _gatherAmount)) % (Math.PI * 2);
        }
        else
        {
            _lastGatherTickTicks = 0;
            _gatherSpin = 0;
        }

        if (_colorAnimating)
        {
            var progress = Math.Clamp(
                (now - _colorTransitionStart) / ColorTransition.TotalMilliseconds,
                0,
                1);
            var eased = progress * progress * (3 - 2 * progress);
            _shownTint = AppBackgroundPalette.Mix(_startTint, _targetTint, eased);
            _shownDot = AppBackgroundPalette.Mix(_startDot, _targetDot, eased);
            _brushesDirty = true;
            if (progress >= 1)
            {
                _shownTint = _targetTint;
                _shownDot = _targetDot;
                _colorAnimating = false;
            }
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Проверяет, что волна не уехала за пределы родительских ScrollViewer'ов
    /// (IsVisible остаётся true для прокрученного контента, и без этой проверки
    /// анимация продолжала бы перерисовываться вхолостую).
    /// </summary>
    private bool IsInViewport()
    {
        if (ActualHeight <= 0 || ActualWidth <= 0)
        {
            return false;
        }

        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is System.Windows.Controls.ScrollViewer scroll)
            {
                try
                {
                    var topLeft = TranslatePoint(new Point(0, 0), scroll);
                    if (topLeft.Y + ActualHeight <= 0
                        || topLeft.Y >= scroll.ViewportHeight
                        || topLeft.X + ActualWidth <= 0
                        || topLeft.X >= scroll.ViewportWidth)
                    {
                        return false;
                    }
                }
                catch (Exception)
                {
                    // Визуальное дерево может измениться во время прокрутки.
                }
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return true;
    }

    private static Particle[] BuildParticles()
    {
        const int layers = 5;
        var random = new Random(19122026);
        var result = new Particle[ParticleCount];
        for (var i = 0; i < ParticleCount; i++)
        {
            var layerIndex = i % layers;
            var layer = layerIndex / (double)(layers - 1);
            // Лёгкое сгущение к середине и «пыль» вокруг гребней.
            var x = Math.Clamp(
                0.5 + (random.NextDouble() - 0.5) * (0.90 + 0.10 * random.NextDouble()),
                0,
                1);
            var jitter = (random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5) / 1.5;
            result[i] = new Particle
            {
                X = x,
                Layer = Math.Clamp(layer + (random.NextDouble() - 0.5) * 0.12, 0, 1),
                Jitter = jitter,
                Phase = random.NextDouble() * Math.PI * 2,
                Size = 0.95 + layer * 1.05 + random.NextDouble() * 1.0,
                Twinkle = random.NextDouble() * Math.PI * 2,
            };
        }

        return result;
    }

    private static double Smooth(double edge0, double edge1, double value)
    {
        var t = Math.Clamp((value - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Высота гребня волны в точке x для слоя layer и времени time.</summary>
    private static double Ridge(double x, double layer, double time)
    {
        return 0.42 * Math.Sin(x * 5.6 + time * 0.55 + layer * 1.3)
               + 0.26 * Math.Sin(x * 10.7 - time * 0.42 + layer * 2.6 + 1.1)
               + 0.16 * Math.Sin(x * 19.0 + time * 0.66 - layer * 3.4 + 0.4)
               + 0.08 * Math.Sin(x * 33.0 - time * 0.80 + layer * 5.0 + 2.0);
    }

    private void FillWaveTable(double time)
    {
        for (var li = 0; li <= LayerSteps; li++)
        {
            var layer = li / (double)LayerSteps;
            for (var xi = 0; xi <= XSamples; xi++)
            {
                _waveTable[li, xi] = Ridge(xi / (double)XSamples, layer, time);
            }
        }
    }

    private double SampleWave(double x, double layer)
    {
        var fx = Math.Clamp(x, 0, 1) * XSamples;
        var fl = Math.Clamp(layer, 0, 1) * LayerSteps;
        var xi = (int)fx;
        var li = (int)fl;
        if (xi >= XSamples)
        {
            xi = XSamples - 1;
        }

        if (li >= LayerSteps)
        {
            li = LayerSteps - 1;
        }

        var tx = fx - xi;
        var tl = fl - li;
        var a = _waveTable[li, xi] + (_waveTable[li, xi + 1] - _waveTable[li, xi]) * tx;
        var b = _waveTable[li + 1, xi] + (_waveTable[li + 1, xi + 1] - _waveTable[li + 1, xi]) * tx;
        return a + (b - a) * tl;
    }

    private static Color GetColor(Brush? brush, Color fallback)
    {
        return brush is SolidColorBrush solid ? solid.Color : fallback;
    }

    private void EnsureBrushes()
    {
        if (!_hasShownColors)
        {
            _hasShownColors = true;
            _shownTint = _targetTint;
            _shownDot = _targetDot;
            _brushesDirty = true;
        }

        if (!_brushesDirty
            && _brushes.Length == Levels
            && _glowBrush is not null
            && _backdropBrush is not null
            && _gatherGlowBrush is not null)
        {
            return;
        }

        _brushesDirty = false;
        var tint = _shownTint;
        var dot = _shownDot;

        // Частицы — смесь текста и цвета трека: читаемо и на тёмной, и на светлой карточке.
        var mixR = (byte)Math.Clamp(dot.R * 0.52 + tint.R * 0.48, 0, 255);
        var mixG = (byte)Math.Clamp(dot.G * 0.52 + tint.G * 0.48, 0, 255);
        var mixB = (byte)Math.Clamp(dot.B * 0.52 + tint.B * 0.48, 0, 255);
        var brushes = new SolidColorBrush[Levels];
        for (var i = 0; i < Levels; i++)
        {
            var level = (i + 1) / (double)Levels;
            var alpha = (byte)Math.Round(255 * (0.08 + 0.90 * level));
            var brush = new SolidColorBrush(Color.FromArgb(alpha, mixR, mixG, mixB));
            brush.Freeze();
            brushes[i] = brush;
        }

        _brushes = brushes;
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(tint.A * 0.22), tint.R, tint.G, tint.B), 0));
        glow.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(tint.A * 0.30), tint.R, tint.G, tint.B), 0.48));
        glow.GradientStops.Add(new GradientStop(
            Color.FromArgb(0, tint.R, tint.G, tint.B), 1));
        glow.Freeze();
        _glowBrush = glow;

        // Мягкая цветная подложка карточки в тон обложки — тоже плавно перетекает.
        var backdrop = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.80),
            GradientOrigin = new Point(0.5, 0.80),
            RadiusX = 0.92,
            RadiusY = 1.06,
        };
        backdrop.GradientStops.Add(new GradientStop(
            Color.FromArgb(0x69, tint.R, tint.G, tint.B), 0));
        backdrop.GradientStops.Add(new GradientStop(
            Color.FromArgb(0x2E, tint.R, tint.G, tint.B), 0.55));
        backdrop.GradientStops.Add(new GradientStop(
            Color.FromArgb(0x00, tint.R, tint.G, tint.B), 1));
        backdrop.Freeze();
        _backdropBrush = backdrop;

        // Мягкое свечение вокруг кольца, в которое собираются частицы.
        var gatherGlow = new RadialGradientBrush();
        gatherGlow.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(tint.A * 0.42), tint.R, tint.G, tint.B), 0));
        gatherGlow.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)(tint.A * 0.26), tint.R, tint.G, tint.B), 0.52));
        gatherGlow.GradientStops.Add(new GradientStop(
            Color.FromArgb(0, tint.R, tint.G, tint.B), 1));
        gatherGlow.Freeze();
        _gatherGlowBrush = gatherGlow;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 8 || height < 8)
        {
            return;
        }

        EnsureBrushes();
        var now = Environment.TickCount64;
        UpdateGatherAmount(now);
        var time = (now - _startTicks) / 1000.0;
        var gather = Math.Clamp(_gatherAmount, 0, 1);
        FillWaveTable(time);

        for (var level = 0; level < Levels; level++)
        {
            _geometries[level] = new StreamGeometry();
            _contexts[level] = _geometries[level].Open();
        }

        var centerX = width * 0.5;
        var circleCenterY = height * 0.5;
        var circleRadius = Math.Min(height * 0.39, width * 0.20);
        foreach (var p in _particles)
        {
            var layer = p.Layer;
            var ridge = SampleWave(p.X, layer);

            // Дальние слои — выше и спокойнее, ближние — ниже, крупнее и амплитуднее.
            var baseY = height * (0.56 + 0.22 * layer);
            var amplitude = height * (0.08 + 0.14 * layer);
            var waveY = baseY + ridge * amplitude
                        + p.Jitter * height * (0.028 + 0.052 * layer)
                        + Math.Sin(time * 0.35 + p.X * 4.0 + p.Phase) * height * 0.016;

            // Все точки внутри полей, а яркость плавно гаснет к краям — без «обрезков».
            var edge = Smooth(0, 0.15, p.X) * Smooth(0, 0.15, 1.0 - p.X);
            var waveFade = edge
                           * Smooth(0.03, 0.22, waveY / height)
                           * Smooth(0, 0.12, (height - waveY) / height);
            if (gather <= 0.0001 && (waveY <= 1 || waveY >= height - 1 || waveFade <= 0.03))
            {
                continue;
            }

            var spread = 0.80 + 0.20 * layer;
            var x = centerX + (p.X - 0.5) * width * spread;
            var y = waveY;
            var fade = waveFade;
            var particleGather = gather;
            if (gather > 0.0001)
            {
                // Частицы закручиваются в кольцо вокруг центра карточки.
                // Лёгкая задержка для дальних от центра частиц делает сбор
                // плавным водоворотом, а не одновременным рывком.
                var delay = Math.Abs(p.X - 0.5) * 0.36;
                var local = Math.Clamp((gather - delay) / (1.0 - delay), 0, 1);
                particleGather = local * local * (3 - 2 * local);
                var ringRadius = circleRadius * (0.60 + 0.44 * layer);
                var angle = p.Phase + _gatherSpin + (1.0 - particleGather) * 0.9;
                var ringX = centerX + Math.Cos(angle) * ringRadius;
                var ringY = circleCenterY + Math.Sin(angle) * ringRadius;
                x = x + (ringX - x) * particleGather;
                y = y + (ringY - y) * particleGather;
                fade = fade + (1.0 - fade) * particleGather;
            }

            if (fade <= 0.03)
            {
                continue;
            }

            var twinkle = 0.80 + 0.20 * Math.Sin(time * 1.25 + p.Twinkle);
            var intensity = (0.34 + 0.66 * layer) * fade * twinkle * (1.0 + 0.30 * particleGather);
            var level = (int)Math.Clamp(intensity * Levels, 0, Levels - 1);
            var size = p.Size
                       * (0.86 + 0.20 * Math.Sin(time * 0.8 + p.Phase))
                       * (1.0 + 0.16 * particleGather);

            var half = size * 0.5;
            var left = x - half;
            var top = y - half;
            var right = x + half;
            var bottom = y + half;
            var context = _contexts[level];
            context.BeginFigure(new Point(left, top), isFilled: true, isClosed: true);
            context.LineTo(new Point(right, top), isStroked: false, isSmoothJoin: false);
            context.LineTo(new Point(right, bottom), isStroked: false, isSmoothJoin: false);
            context.LineTo(new Point(left, bottom), isStroked: false, isSmoothJoin: false);
        }

        for (var level = 0; level < Levels; level++)
        {
            ((IDisposable)_contexts[level]).Dispose();
            _geometries[level].Freeze();
        }

        // Цветная дымка в тон трека по всей карточке.
        if (_backdropBrush is not null)
        {
            drawingContext.DrawRectangle(_backdropBrush, null, new Rect(0, 0, width, height));
        }

        // Мягкое свечение у подножия волны (цвет текущего трека).
        if (_glowBrush is not null)
        {
            drawingContext.DrawEllipse(
                _glowBrush,
                null,
                new Point(width * 0.5, height * 0.80),
                width * 0.46,
                height * 0.52);
        }

        // Сияние вокруг кольца, в которое собрались частицы.
        if (gather > 0.001 && _gatherGlowBrush is not null)
        {
            drawingContext.PushOpacity(Math.Min(1.0, gather * 1.15));
            drawingContext.DrawEllipse(
                _gatherGlowBrush,
                null,
                new Point(centerX, circleCenterY),
                circleRadius * 1.65,
                circleRadius * 1.65);
            drawingContext.Pop();
        }

        for (var level = 0; level < Levels; level++)
        {
            drawingContext.DrawGeometry(_brushes[level], null, _geometries[level]);
        }
    }
}
