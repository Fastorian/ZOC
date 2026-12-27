using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Живые фоны полного плеера: флюиды, аврора, эмбиент, боке, небула,
/// ленты, частицы, светящиеся медузы и бесконечный неоновый тоннель.
/// Все эффекты строятся по палитре текущей обложки.
/// </summary>
public sealed class LiveMusicBackground : FrameworkElement
{
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode),
        typeof(string),
        typeof(LiveMusicBackground),
        new FrameworkPropertyMetadata("fluid", FrameworkPropertyMetadataOptions.AffectsRender, OnModeChanged));

    public static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        nameof(Palette),
        typeof(IReadOnlyList<Color>),
        typeof(LiveMusicBackground),
        new FrameworkPropertyMetadata(
            null,
            FrameworkPropertyMetadataOptions.AffectsRender,
            OnPaletteChanged));

    public static readonly DependencyProperty IsPausedProperty = DependencyProperty.Register(
        nameof(IsPaused),
        typeof(bool),
        typeof(LiveMusicBackground),
        new FrameworkPropertyMetadata(false, OnPausedChanged));

    public static readonly DependencyProperty QualityProperty = DependencyProperty.Register(
        nameof(Quality),
        typeof(string),
        typeof(LiveMusicBackground),
        new FrameworkPropertyMetadata("high", FrameworkPropertyMetadataOptions.AffectsRender, OnQualityChanged));

    public static readonly DependencyProperty TargetFpsProperty = DependencyProperty.Register(
        nameof(TargetFps),
        typeof(int),
        typeof(LiveMusicBackground),
        new FrameworkPropertyMetadata(20, FrameworkPropertyMetadataOptions.AffectsRender, OnQualityChanged));

    public static readonly DependencyProperty EffectAmountProperty = DependencyProperty.Register(
        nameof(EffectAmount),
        typeof(double),
        typeof(LiveMusicBackground),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender, OnQualityChanged));

    private static readonly Color[] DefaultPalette =
    {
        Color.FromRgb(255, 96, 112),
        Color.FromRgb(95, 126, 255),
        Color.FromRgb(68, 224, 209),
        Color.FromRgb(255, 166, 74),
    };

    private sealed class Star
    {
        public double X;
        public double Y;
        public double Size;
        public double Phase;
        public double Depth;
    }

    private sealed class Jelly
    {
        public double X;
        public double Start;
        public double Radius;
        public double Speed;
        public double Drift;
        public double DriftPhase;
        public double Phase;
        public int Hue;
        public int Tentacles;
    }

    private sealed class Bubble
    {
        public double X;
        public double Y;
        public double Size;
        public double Speed;
        public double Phase;
    }

    private sealed class Streak
    {
        public double Angle;
        public double Offset;
        public double Length;
        public double Width;
        public int Hue;
    }

    private readonly Random _random = new();
    private readonly DispatcherTimer _frameTimer;
    private readonly List<Point> _snake = new();
    private readonly List<Star> _stars = new();
    private readonly List<Jelly> _jellies = new();
    private readonly List<Bubble> _bubbles = new();
    private readonly List<Streak> _streaks = new();
    private double _phase;
    private double _snakeSeconds;
    private long _lastFrameTicks;
    private bool _renderingHooked;
    private int _gridWidth;
    private int _gridHeight;
    private int _cellSize = 16;
    private int _directionX = 1;
    private int _directionY;
    private Point _apple;
    private bool _snakeReady;
    private double _qualityScale = 1.0;
    private double _elementScale = 1.0;
    private int _targetFps = 20;
    private double _effectAmount = 100.0;
    private bool _highOrMedium = true;
    private bool _fullEffects = true;

    private IReadOnlyList<Color>? _brushPalette;
    private Color[] _paletteColors = Array.Empty<Color>();
    private Brush[] _blobBrushes = Array.Empty<Brush>();
    private Brush[] _haloBrushes = Array.Empty<Brush>();
    private Brush[] _coreBrushes = Array.Empty<Brush>();
    private Brush[] _bokehBrushes = Array.Empty<Brush>();
    private Brush[] _jellyBrushes = Array.Empty<Brush>();
    private Brush[] _sparkBrushes = Array.Empty<Brush>();
    private Brush[] _auroraBrushes = Array.Empty<Brush>();
    private Brush[] _ribbonBrushes = Array.Empty<Brush>();
    private Pen[] _linePens = Array.Empty<Pen>();
    private Pen[] _softPens = Array.Empty<Pen>();
    private Pen[] _auroraEdgePens = Array.Empty<Pen>();
    private Pen[] _tentaclePens = Array.Empty<Pen>();
    private Pen[] _tentacleGlowPens = Array.Empty<Pen>();
    private Pen[] _neonWidePens = Array.Empty<Pen>();
    private Pen[] _neonMidPens = Array.Empty<Pen>();
    private Pen[] _neonCorePens = Array.Empty<Pen>();
    private Brush? _backdropBrush;
    private Brush? _vignetteBrush;
    private Brush? _glowBrush;
    private Brush? _starBrush;
    private Brush? _starMidBrush;
    private Brush? _starDimBrush;
    private Brush? _bubbleBrush;
    private Brush? _dustBrush;
    private Pen? _bubblePen;
    private Brush? _snakeAppleBrush;
    private Brush? _snakeBodyBrush;
    private Brush? _snakeHeadBrush;
    private Pen? _snakeGridPen;
    private RenderTargetBitmap? _backdropCache;
    private RenderTargetBitmap? _vignetteCache;
    private double _cacheWidth;
    private double _cacheHeight;
    private IReadOnlyList<Color>? _cachePalette;

    public LiveMusicBackground()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _frameTimer.Tick += (_, _) => OnFrameTick();
        Loaded += (_, _) =>
        {
            UiAnimationSettings.Changed += UpdateTimer;
            UpdateTimer();
        };
        Unloaded += (_, _) =>
        {
            UiAnimationSettings.Changed -= UpdateTimer;
            UpdateTimer();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
        UpdateQuality();
        BuildScene();
    }

    public string Mode
    {
        get => (string)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public IReadOnlyList<Color>? Palette
    {
        get => (IReadOnlyList<Color>?)GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    /// <summary>Временно останавливает анимацию, например пока открыт выбор фона.</summary>
    public bool IsPaused
    {
        get => (bool)GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    public string Quality
    {
        get => (string)GetValue(QualityProperty);
        set => SetValue(QualityProperty, value);
    }

    public int TargetFps
    {
        get => (int)GetValue(TargetFpsProperty);
        set => SetValue(TargetFpsProperty, value);
    }

    public double EffectAmount
    {
        get => (double)GetValue(EffectAmountProperty);
        set => SetValue(EffectAmountProperty, value);
    }

    private bool FullEffects => _fullEffects;

    private bool HighOrMedium => _highOrMedium;

    private double ElementScale => _elementScale;

    private int ScaledCount(int count) =>
        Math.Max(0, (int)Math.Round(count * _elementScale, MidpointRounding.AwayFromZero));

    private void UpdateQuality()
    {
        var normalized = Quality?.Trim().ToLowerInvariant();
        _qualityScale = normalized switch
        {
            "low" => 0.35,
            "medium" => 0.65,
            _ => 1.0,
        };
        // Пользователь может выбрать частоту фона до 60 FPS; качество влияет
        // только на число элементов и сложность эффектов.
        _targetFps = Math.Clamp(TargetFps, 10, 60);
        _effectAmount = Math.Clamp(EffectAmount, 0, 100);
        var effectScale = _effectAmount / 100.0;
        _elementScale = _qualityScale * effectScale;
        _highOrMedium = normalized != "low" && _effectAmount >= 30;
        _fullEffects = normalized == "high" && _effectAmount >= 60;

        // Мягкие градиентные фоны можно растрировать в уменьшенном кэше и
        // растягивать средствами GPU: визуально то же самое, а заполнение
        // пикселей (главная статья нагрузки на видеокарту) меньше в 4–16 раз.
        UpdateCacheMode();
    }

    /// <summary>
    /// Растр-кэш уменьшенного разрешения для мягких градиентных фонов (снижает
    /// нагрузку на GPU). Чёткие пиксельные/линейные режимы не кэшируем в низком
    /// разрешении, иначе линии и сетка заметно мылятся.
    /// </summary>
    private void UpdateCacheMode()
    {
        var mode = (Mode ?? "fluid").Trim().ToLowerInvariant();
        if (mode is "snake" or "endless")
        {
            if (CacheMode is not null)
            {
                CacheMode = null;
            }

            return;
        }

        var isLineArt = mode is "aurora" or "ribbons" or "jelly";
        var isParticles = mode == "particles";
        double cacheScale;
        if (_qualityScale < 0.5)
        {
            cacheScale = isLineArt ? 0.34 : isParticles ? 0.30 : 0.22;
        }
        else if (_qualityScale < 0.8)
        {
            cacheScale = isLineArt ? 0.46 : isParticles ? 0.40 : 0.32;
        }
        else
        {
            cacheScale = isLineArt ? 0.62 : isParticles ? 0.55 : 0.45;
        }

        if (CacheMode is not BitmapCache cache || Math.Abs(cache.RenderAtScale - cacheScale) > 0.001)
        {
            CacheMode = new BitmapCache
            {
                RenderAtScale = cacheScale,
                EnableClearType = false,
                SnapsToDevicePixels = false,
            };
        }
    }

    private IReadOnlyList<Color> Colors =>
        Palette is { Count: >= 3 } palette ? palette : DefaultPalette;

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiveMusicBackground background)
        {
            background._snakeReady = false;
            background._snake.Clear();
            background._snakeSeconds = 0;
            background.UpdateCacheMode();
            background.InvalidateVisual();
        }
    }

    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiveMusicBackground background)
        {
            background._brushPalette = null;
            background._backdropCache = null;
            background._vignetteCache = null;
            background.InvalidateVisual();
        }
    }

    private static void OnPausedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiveMusicBackground background)
        {
            background.UpdateTimer();
        }
    }

    private static void OnQualityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiveMusicBackground background)
        {
            background.UpdateQuality();
            background.UpdateTimer();
            background.InvalidateVisual();
        }
    }

    private void BuildScene()
    {
        for (var i = 0; i < 100; i++)
        {
            _stars.Add(new Star
            {
                X = _random.NextDouble(),
                Y = _random.NextDouble(),
                Size = 0.5 + _random.NextDouble() * 2.2,
                Phase = _random.NextDouble() * Math.PI * 2,
                Depth = _random.NextDouble(),
            });
        }

        for (var i = 0; i < 4; i++)
        {
            _jellies.Add(new Jelly
            {
                X = 0.08 + _random.NextDouble() * 0.84,
                Start = _random.NextDouble() * 1.4,
                Radius = 0.055 + _random.NextDouble() * 0.085,
                Speed = 0.022 + _random.NextDouble() * 0.032,
                Drift = 0.03 + _random.NextDouble() * 0.075,
                DriftPhase = _random.NextDouble() * Math.PI * 2,
                Phase = _random.NextDouble() * Math.PI * 2,
                Hue = _random.Next(4),
                Tentacles = 4 + _random.Next(2),
            });
        }

        _jellies.Sort((a, b) => b.Radius.CompareTo(a.Radius));

        for (var i = 0; i < 12; i++)
        {
            _bubbles.Add(new Bubble
            {
                X = _random.NextDouble(),
                Y = _random.NextDouble(),
                Size = 0.6 + _random.NextDouble() * 3.2,
                Speed = 0.014 + _random.NextDouble() * 0.03,
                Phase = _random.NextDouble() * Math.PI * 2,
            });
        }

        for (var i = 0; i < 28; i++)
        {
            _streaks.Add(new Streak
            {
                Angle = _random.NextDouble() * Math.PI * 2,
                Offset = _random.NextDouble(),
                Length = 0.05 + _random.NextDouble() * 0.32,
                Width = 0.7 + _random.NextDouble() * 1.8,
                Hue = _random.Next(4),
            });
        }
    }

    private void EnsureBrushes()
    {
        var colors = Colors;
        if (ReferenceEquals(_brushPalette, colors) && _blobBrushes.Length > 0)
        {
            return;
        }

        _brushPalette = colors;
        _backdropCache = null;
        _vignetteCache = null;
        var count = colors.Count;
        _paletteColors = new Color[count];
        _blobBrushes = new Brush[count];
        _haloBrushes = new Brush[count];
        _coreBrushes = new Brush[count];
        _bokehBrushes = new Brush[count];
        _jellyBrushes = new Brush[count];
        _sparkBrushes = new Brush[count];
        _auroraBrushes = new Brush[Math.Max(4, count)];
        _ribbonBrushes = new Brush[count];
        _linePens = new Pen[count];
        _softPens = new Pen[count];
        _auroraEdgePens = new Pen[Math.Max(4, count)];
        _tentaclePens = new Pen[count];
        _tentacleGlowPens = new Pen[count];
        _neonWidePens = new Pen[count];
        _neonMidPens = new Pen[count];
        _neonCorePens = new Pen[count];

        for (var i = 0; i < count; i++)
        {
            var color = Vivid(colors[i]);
            _paletteColors[i] = color;
            _blobBrushes[i] = Radial(
                WithAlpha(color, 0.98),
                WithAlpha(color, 0.70),
                WithAlpha(color, 0.24),
                WithAlpha(color, 0));
            _haloBrushes[i] = Radial(
                WithAlpha(color, 0.34),
                WithAlpha(color, 0.16),
                WithAlpha(color, 0.04),
                WithAlpha(color, 0));
            _coreBrushes[i] = FrozenSolid(WithAlpha(Brighten(color), 0.92));
            _bokehBrushes[i] = RadialSoft(
                WithAlpha(color, 0.02),
                WithAlpha(color, 0.07),
                WithAlpha(color, 0.34),
                WithAlpha(color, 0.16),
                WithAlpha(color, 0));
            _jellyBrushes[i] = Radial(
                WithAlpha(color, 0.96),
                WithAlpha(color, 0.76),
                WithAlpha(Darken(color, 0.55), 0.28),
                WithAlpha(color, 0));
            _sparkBrushes[i] = Radial(
                WithAlpha(Brighten(color), 0.96),
                WithAlpha(Brighten(color), 0.46),
                WithAlpha(color, 0.10),
                WithAlpha(color, 0));
            _ribbonBrushes[i] = Ribbon(color);
            _linePens[i] = FrozenPen(WithAlpha(color, 0.78), 1.5);
            _softPens[i] = FrozenPen(WithAlpha(color, 0.26), 3.6);
            _tentaclePens[i] = FrozenPen(WithAlpha(color, 0.68), 2.1);
            _tentacleGlowPens[i] = FrozenPen(WithAlpha(color, 0.18), 6.4);
            _neonWidePens[i] = FrozenPen(WithAlpha(color, 0.20), 13.0);
            _neonMidPens[i] = FrozenPen(WithAlpha(color, 0.66), 3.8);
            _neonCorePens[i] = FrozenPen(WithAlpha(Brighten(color), 1.0), 1.3);
        }

        for (var band = 0; band < _auroraBrushes.Length; band++)
        {
            var color = Vivid(colors[band % count]);
            _auroraBrushes[band] = VerticalGlow(color, 0.72, 0.42);
            _auroraEdgePens[band] = FrozenPen(WithAlpha(Brighten(color), 0.72), 1.6);
        }

        _backdropBrush = new LinearGradientBrush(
            Darken(Vivid(colors[0]), 0.42),
            Darken(Vivid(colors[1 % count]), 0.22),
            new Point(0, 0),
            new Point(0.48, 1));
        ((LinearGradientBrush)_backdropBrush).GradientStops.Add(
            new GradientStop(Color.FromRgb(6, 7, 15), 0.60));
        _backdropBrush.Freeze();

        var vignette = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.74,
            RadiusY = 0.74,
        };
        vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.52));
        vignette.GradientStops.Add(new GradientStop(Color.FromArgb(70, 0, 0, 0), 0.82));
        vignette.GradientStops.Add(new GradientStop(Color.FromArgb(145, 0, 0, 0), 1));
        vignette.Freeze();
        _vignetteBrush = vignette;

        var glow = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        glow.GradientStops.Add(new GradientStop(WithAlpha(Vivid(colors[0]), 0.46), 0));
        glow.GradientStops.Add(new GradientStop(WithAlpha(Vivid(colors[0]), 0.14), 0.55));
        glow.GradientStops.Add(new GradientStop(WithAlpha(Vivid(colors[0]), 0), 1));
        glow.Freeze();
        _glowBrush = glow;

        _starBrush = FrozenSolid(WithAlpha(Brighten(Vivid(colors[1 % count])), 0.95));
        _starMidBrush = FrozenSolid(WithAlpha(Brighten(Vivid(colors[1 % count])), 0.58));
        _starDimBrush = FrozenSolid(WithAlpha(Brighten(Vivid(colors[(1 + count / 2) % count])), 0.30));
        _bubbleBrush = Radial(
            WithAlpha(Vivid(colors[2 % count]), 0.34),
            WithAlpha(Vivid(colors[2 % count]), 0.16),
            WithAlpha(Vivid(colors[2 % count]), 0.03),
            Color.FromArgb(0, 0, 0, 0));
        _bubblePen = FrozenPen(WithAlpha(Vivid(colors[2 % count]), 0.48), 1.0);

        var dust = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        dust.GradientStops.Add(new GradientStop(Color.FromArgb(150, 2, 2, 8), 0));
        dust.GradientStops.Add(new GradientStop(Color.FromArgb(80, 2, 2, 8), 0.55));
        dust.GradientStops.Add(new GradientStop(Color.FromArgb(0, 2, 2, 8), 1));
        dust.Freeze();
        _dustBrush = dust;

        _snakeAppleBrush = FrozenSolid(WithAlpha(Brighten(colors[1 % count]), 0.92));
        _snakeBodyBrush = FrozenSolid(WithAlpha(Brighten(colors[0]), 0.78));
        _snakeHeadBrush = FrozenSolid(WithAlpha(Brighten(colors[2 % count]), 0.98));
        _snakeGridPen = FrozenPen(WithAlpha(Brighten(colors[count - 1]), 0.08), 1);
    }

    private static RadialGradientBrush RadialSoft(Color c0, Color c1, Color c2, Color c3, Color c4)
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        brush.GradientStops.Add(new GradientStop(c0, 0));
        brush.GradientStops.Add(new GradientStop(c1, 0.42));
        brush.GradientStops.Add(new GradientStop(c2, 0.74));
        brush.GradientStops.Add(new GradientStop(c3, 0.90));
        brush.GradientStops.Add(new GradientStop(c4, 1));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush Radial(Color c0, Color c1, Color c2, Color c3)
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        brush.GradientStops.Add(new GradientStop(c0, 0));
        brush.GradientStops.Add(new GradientStop(c1, 0.42));
        brush.GradientStops.Add(new GradientStop(c2, 0.72));
        brush.GradientStops.Add(new GradientStop(c3, 1));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush VerticalGlow(Color color, double top, double middle)
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(0, color.R, color.G, color.B),
            Color.FromArgb(0, color.R, color.G, color.B),
            new Point(0, 0),
            new Point(0, 1));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, top), 0.24));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, middle), 0.55));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0), 1));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Ribbon(Color color)
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(0, color.R, color.G, color.B),
            Color.FromArgb(0, color.R, color.G, color.B),
            new Point(0, 0),
            new Point(1, 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0.52), 0.26));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0.86), 0.50));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0.38), 0.74));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0), 1));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FrozenSolid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(FrozenSolid(color), thickness);
        pen.Freeze();
        return pen;
    }

    private void UpdateTimer()
    {
        var shouldRender = !UiAnimationSettings.ReduceAnimations
                           && IsLoaded && IsVisible && VisualParent is not null && !IsPaused;
        if (shouldRender)
        {
            var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(_targetFps, 10, 60));
            if (_frameTimer.Interval != interval)
            {
                _frameTimer.Interval = interval;
            }
        }

        if (shouldRender == _renderingHooked)
        {
            return;
        }

        _renderingHooked = shouldRender;
        if (shouldRender)
        {
            _lastFrameTicks = 0;
            _frameTimer.Start();
        }
        else
        {
            _frameTimer.Stop();
        }
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        UpdateTimer();
    }

    private void OnFrameTick()
    {
        // Свёрнутое/скрытое окно не рисуем. Потерю фокуса контролирует IsPaused:
        // владелец ставит паузу только если включена настройка «останавливать
        // анимации, когда активно другое приложение».
        if (Window.GetWindow(this) is { } host
            && (!host.IsVisible || host.WindowState == WindowState.Minimized))
        {
            _lastFrameTicks = 0;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_lastFrameTicks == 0)
        {
            _lastFrameTicks = now;
            InvalidateVisual();
            return;
        }

        var elapsed = Math.Clamp((now - _lastFrameTicks) / (double)Stopwatch.Frequency, 0.001, 0.25);
        _lastFrameTicks = now;
        _phase += elapsed * 0.65;
        _snakeSeconds += elapsed;
        if (Mode == "snake" && _snakeSeconds >= 0.2)
        {
            _snakeSeconds -= 0.2;
            UpdateSnake();
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 20 || height < 20)
        {
            return;
        }

        switch (Mode)
        {
            case "snake":
                DrawSnake(dc, width, height);
                break;
            case "aurora":
                DrawAurora(dc, width, height);
                break;
            case "ambient":
                DrawAmbient(dc, width, height);
                break;
            case "bokeh":
                DrawBokeh(dc, width, height);
                break;
            case "nebula":
                DrawNebula(dc, width, height);
                break;
            case "ribbons":
                DrawRibbons(dc, width, height);
                break;
            case "particles":
                DrawParticles(dc, width, height);
                break;
            case "jelly":
                DrawJelly(dc, width, height);
                break;
            case "endless":
                DrawEndless(dc, width, height);
                break;
            default:
                DrawFluid(dc, width, height);
                break;
        }
    }

    private void DrawBackdrop(DrawingContext dc, double width, double height)
    {
        EnsureBrushes();
        EnsureStaticCaches(width, height);
        if (_backdropCache is not null)
        {
            dc.DrawImage(_backdropCache, new Rect(0, 0, width, height));
            return;
        }

        DrawBackdropContent(dc, width, height);
    }

    private void DrawBackdropContent(DrawingContext dc, double width, double height)
    {
        if (_backdropBrush is not null)
        {
            dc.DrawRectangle(_backdropBrush, null, new Rect(0, 0, width, height));
        }

        if (_haloBrushes.Length == 0)
        {
            return;
        }

        var radius = Math.Max(width, height) * 0.56;
        dc.PushOpacity(0.42);
        dc.DrawEllipse(
            _haloBrushes[0],
            null,
            new Point(width * 0.26, height * 0.22),
            radius,
            radius);
        dc.DrawEllipse(
            _haloBrushes[_haloBrushes.Length > 1 ? 1 : 0],
            null,
            new Point(width * 0.76, height * 0.74),
            radius * 0.94,
            radius * 0.94);
        dc.Pop();
    }

    private void DrawVignette(DrawingContext dc, double width, double height)
    {
        EnsureStaticCaches(width, height);
        if (_vignetteCache is not null)
        {
            dc.DrawImage(_vignetteCache, new Rect(0, 0, width, height));
            return;
        }

        DrawVignetteContent(dc, width, height);
    }

    private void DrawVignetteContent(DrawingContext dc, double width, double height)
    {
        if (_vignetteBrush is not null)
        {
            dc.DrawRectangle(_vignetteBrush, null, new Rect(0, 0, width, height));
        }
    }

    private void EnsureStaticCaches(double width, double height)
    {
        if (_backdropCache is not null
            && _vignetteCache is not null
            && Math.Abs(_cacheWidth - width) < 4
            && Math.Abs(_cacheHeight - height) < 4
            && ReferenceEquals(_cachePalette, _brushPalette))
        {
            return;
        }

        _cacheWidth = width;
        _cacheHeight = height;
        _cachePalette = _brushPalette;
        var dpiScale = Math.Max(1.0, VisualTreeHelper.GetDpi(this).DpiScaleX);
        var scale = Math.Min(
            1.0,
            Math.Min(
                720.0 * dpiScale / Math.Max(1, width),
                405.0 * dpiScale / Math.Max(1, height)));
        scale = Math.Max(0.20, scale);
        var pixelWidth = Math.Max(1, (int)Math.Round(width * scale));
        var pixelHeight = Math.Max(1, (int)Math.Round(height * scale));
        _backdropCache = RenderCache(
            pixelWidth,
            pixelHeight,
            width,
            height,
            DrawBackdropContent);
        _vignetteCache = RenderCache(
            Math.Max(1, pixelWidth / 2),
            Math.Max(1, pixelHeight / 2),
            width,
            height,
            DrawVignetteContent);
    }

    private static RenderTargetBitmap RenderCache(
        int pixelWidth,
        int pixelHeight,
        double width,
        double height,
        Action<DrawingContext, double, double> draw)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(
                pixelWidth / Math.Max(1, width),
                pixelHeight / Math.Max(1, height)));
            draw(context, width, height);
            context.Pop();
        }

        var bitmap = new RenderTargetBitmap(
            pixelWidth,
            pixelHeight,
            96,
            96,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void DrawStars(
        DrawingContext dc,
        double width,
        double height,
        double opacity,
        double drift,
        int count = int.MaxValue)
    {
        if (_starBrush is null || _starMidBrush is null || _starDimBrush is null)
        {
            return;
        }

        dc.PushOpacity(opacity);
        var total = Math.Min(count, _stars.Count);
        total = Math.Max(0, (int)Math.Round(total * ElementScale, MidpointRounding.AwayFromZero));
        for (var i = 0; i < total; i++)
        {
            var star = _stars[i];
            var x = star.X * width + _phase * drift * (0.25 + star.Depth);
            var y = star.Y * height - _phase * drift * 0.30 * (0.20 + star.Depth);
            x %= width;
            y %= height;
            if (x < 0)
            {
                x += width;
            }

            if (y < 0)
            {
                y += height;
            }

            var brush = i % 11 == 0 ? _starBrush : i % 3 == 0 ? _starMidBrush : _starDimBrush;
            dc.DrawEllipse(brush, null, new Point(x, y), star.Size, star.Size);
        }

        dc.Pop();
    }

    private void DrawDust(
        DrawingContext dc,
        double width,
        double height,
        int count,
        double opacity,
        double speed)
    {
        if (_starMidBrush is null)
        {
            return;
        }

        dc.PushOpacity(opacity);
        var dustCount = ScaledCount(count);
        for (var i = 0; i < dustCount; i++)
        {
            var seedX = i * 0.61803398875 % 1;
            var seedY = i * 0.41421356237 % 1;
            var x = seedX * width + Math.Sin(_phase * 0.22 + i * 1.7) * 16;
            var y = seedY * height - _phase * speed * (0.4 + i % 5 * 0.22);
            x %= width;
            y %= height;
            if (x < 0)
            {
                x += width;
            }

            if (y < 0)
            {
                y += height;
            }

            var size = 0.7 + i % 4 * 0.45;
            dc.DrawEllipse(_starMidBrush, null, new Point(x, y), size, size);
        }

        dc.Pop();
    }

    private void DrawBubbles(DrawingContext dc, double width, double height)
    {
        if (_bubbleBrush is null || _bubblePen is null)
        {
            return;
        }

        dc.PushOpacity(0.55);
        foreach (var bubble in _bubbles.Take(ScaledCount(_bubbles.Count)))
        {
            var travel = (bubble.Y + _phase * bubble.Speed) % 1.25;
            var y = height * (1.12 - travel);
            var x = width * bubble.X + Math.Sin(_phase * 0.7 + bubble.Phase) * 12;
            if (y < -20 || y > height + 20)
            {
                continue;
            }

            dc.DrawEllipse(
                _bubbleBrush,
                _bubblePen,
                new Point(x, y),
                bubble.Size,
                bubble.Size);
        }

        dc.Pop();
    }

    private void DrawFluid(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_blobBrushes.Length == 0)
        {
            return;
        }

        var span = Math.Min(width, height);
        for (var i = 0; i < ScaledCount(5); i++)
        {
            var speed = 0.26 + i * 0.062;
            var cx = width * (0.5
                              + 0.38 * Math.Sin(_phase * speed + i * 1.37)
                              + 0.050 * Math.Sin(_phase * 0.9 + i * 2.1));
            var cy = height * (0.5
                               + 0.36 * Math.Cos(_phase * speed * 0.83 + i * 0.91)
                               + 0.040 * Math.Cos(_phase * 0.7 + i));
            var radius = span * (0.18 + 0.08 * Math.Abs(Math.Sin(_phase * 0.52 + i * 0.77)));
            var hue = i % _blobBrushes.Length;
            var angle = _phase * (5 + i % 3) + i * 23;

            dc.PushTransform(new RotateTransform(angle, cx, cy));
            dc.PushOpacity(0.84);
            dc.DrawEllipse(
                _blobBrushes[hue],
                null,
                new Point(cx, cy),
                radius,
                radius * 0.80);

            // Стеклянный блик.
            dc.PushOpacity(0.92);
            dc.DrawEllipse(
                _sparkBrushes[hue],
                null,
                new Point(cx - radius * 0.30, cy - radius * 0.34),
                radius * 0.40,
                radius * 0.28);
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.55);
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(
                    width * (0.5 + 0.12 * Math.Sin(_phase * 0.31)),
                    height * (0.5 + 0.08 * Math.Cos(_phase * 0.27))),
                width * 0.44,
                height * 0.44);
            dc.Pop();
        }

        DrawDust(dc, width, height, 30, 0.38, 13);
        DrawVignette(dc, width, height);
    }

    private void DrawAmbient(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_haloBrushes.Length == 0)
        {
            return;
        }

        var span = Math.Max(width, height);
        for (var i = 0; i < 4; i++)
        {
            var speed = 0.075 + i * 0.021;
            var cx = width * (0.24 + 0.52 * (i / 3.0)
                                         + 0.10 * Math.Sin(_phase * speed + i * 1.9));
            var cy = height * (0.34 + 0.22 * i
                                          + 0.12 * Math.Cos(_phase * speed * 0.8 + i * 1.3));
            var radius = span * (0.26 + 0.08 * Math.Abs(Math.Sin(_phase * 0.18 + i)));
            dc.PushOpacity(0.62);
            dc.DrawEllipse(
                _blobBrushes[i % _blobBrushes.Length],
                null,
                new Point(cx, cy),
                radius,
                radius * 0.72);
            dc.Pop();
        }

        for (var i = 0; i < 4; i++)
        {
            var cx = width * (0.18 + 0.21 * i);
            var cy = height * (0.22 + 0.18 * (i % 2));
            dc.PushOpacity(0.34 + 0.10 * Math.Sin(_phase * 0.4 + i));
            dc.DrawEllipse(
                _sparkBrushes[i % _sparkBrushes.Length],
                null,
                new Point(cx, cy),
                span * 0.05,
                span * 0.05);
            dc.Pop();
        }

        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.30 + 0.06 * Math.Sin(_phase * 0.5));
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(width * 0.5, height * 0.52),
                width * 0.56,
                height * 0.46);
            dc.Pop();
        }

        DrawDust(dc, width, height, 40, 0.40, 5);
        DrawStars(dc, width, height, 0.34, 4, 50);
        DrawVignette(dc, width, height);
    }

    private void DrawBokeh(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_bokehBrushes.Length == 0)
        {
            return;
        }

        var span = Math.Max(width, height);
        for (var i = 0; i < ScaledCount(10); i++)
        {
            var depth = (i % 4) / 3.0;
            var speed = 0.10 + i * 0.011;
            var cx = width * (0.5 + 0.46 * Math.Sin(_phase * speed + i * 1.7));
            var cy = height * (0.5 + 0.44 * Math.Cos(_phase * (speed * 0.86) + i * 1.1));
            var radius = span * (0.065 + 0.085 * depth)
                         * (0.85 + 0.20 * Math.Abs(Math.Sin(_phase * 0.19 + i * 0.8)));
            var hue = i % _bokehBrushes.Length;

            dc.DrawEllipse(_bokehBrushes[hue], null, new Point(cx, cy), radius, radius);
            dc.DrawEllipse(
                _sparkBrushes[hue],
                null,
                new Point(cx - radius * 0.32, cy - radius * 0.34),
                radius * 0.16,
                radius * 0.16);
        }

        DrawDust(dc, width, height, 10, 0.40, 9);
        DrawVignette(dc, width, height);
    }

    private void DrawNebula(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_blobBrushes.Length == 0)
        {
            return;
        }

        if (_haloBrushes.Length > 0 && HighOrMedium)
        {
            dc.PushTransform(new RotateTransform(-24, width * 0.5, height * 0.5));
            for (var i = 0; i < 2; i++)
            {
                dc.PushOpacity(0.50 - i * 0.09);
                dc.DrawEllipse(
                    _haloBrushes[i % _haloBrushes.Length],
                    null,
                    new Point(
                        width * (0.5 + (i - 1) * 0.10),
                        height * (0.48 + (i - 1) * 0.035)),
                    width * (0.72 - i * 0.10),
                    height * (0.10 - i * 0.012));
                dc.Pop();
            }

            dc.Pop();
        }

        var span = Math.Max(width, height);
        for (var i = 0; i < ScaledCount(3); i++)
        {
            var cx = width * (0.5 + 0.40 * Math.Sin(_phase * (0.10 + i * 0.025) + i * 2.1));
            var cy = height * (0.5 + 0.36 * Math.Cos(_phase * (0.08 + i * 0.02) + i * 1.4));
            var radius = span * (0.28 + i * 0.035);
            var angle = i * 37 + _phase * (i % 2 == 0 ? 3 : -2);
            var hue = (i % 2 == 0 ? 0 : Math.Min(2, _blobBrushes.Length - 1));
            dc.PushOpacity(0.72);
            dc.PushTransform(new RotateTransform(angle, cx, cy));
            dc.DrawEllipse(
                _blobBrushes[hue],
                null,
                new Point(cx, cy),
                radius,
                radius * 0.56);
            dc.Pop();
            dc.Pop();
        }

        // Тёмные пылевые прожилки добавляют глубину.
        if (_dustBrush is not null && HighOrMedium)
        {
            for (var i = 0; i < 2; i++)
            {
                var cx = width * (0.36 + 0.10 * i + 0.03 * Math.Sin(_phase * 0.2 + i));
                var cy = height * (0.58 - 0.06 * i);
                dc.PushOpacity(0.46);
                dc.PushTransform(new RotateTransform(-18 + i * 9, cx, cy));
                dc.DrawEllipse(
                    _dustBrush,
                    null,
                    new Point(cx, cy),
                    span * (0.20 + i * 0.02),
                    span * 0.060);
                dc.Pop();
                dc.Pop();
            }
        }

        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.55);
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(
                    width * (0.52 + 0.10 * Math.Sin(_phase * 0.14)),
                    height * 0.46),
                width * 0.32,
                height * 0.26);
            dc.Pop();
        }

        if (_sparkBrushes.Length > 0)
        {
            dc.PushOpacity(0.75);
            dc.DrawEllipse(
                _sparkBrushes[1 % _sparkBrushes.Length],
                null,
                new Point(width * 0.52, height * 0.46),
                span * 0.035,
                span * 0.035);
            dc.Pop();
        }

        DrawStars(dc, width, height, 0.90, 7, HighOrMedium ? 80 : 36);
        DrawDust(dc, width, height, 10, 0.42, HighOrMedium ? 4 : 2);
        DrawVignette(dc, width, height);
    }

    private void DrawRibbons(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_ribbonBrushes.Length == 0)
        {
            return;
        }

        var ribbonTop = -height * 0.16;
        var ribbonBottom = height * 1.16;
        var bandCount = ScaledCount(5);
        var stepY = FullEffects ? 24.0 : 34.0;
        for (var band = 0; band < bandCount; band++)
        {
            var xBase = width * (0.10 + band * 0.19);
            var phase = _phase * (0.44 + band * 0.10) + band * 1.1;
            var halfWidth = width * (0.055 + 0.022 * Math.Sin(_phase * 0.3 + band));
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(new Point(xBase, ribbonTop), true, true);
                for (var y = ribbonTop; y <= ribbonBottom; y += stepY)
                {
                    var x = xBase
                            + Math.Sin(y / height * Math.PI * 2.2 + phase) * width * 0.085
                            + Math.Sin(y / height * Math.PI * 4.6 - phase * 0.55) * width * 0.030;
                    context.LineTo(new Point(x, y), true, false);
                }

                for (var y = ribbonBottom; y >= ribbonTop; y -= stepY)
                {
                    var x = xBase
                            + halfWidth * (0.8 + 0.25 * Math.Sin(y / height * Math.PI * 3.1 + phase))
                            + Math.Sin(y / height * Math.PI * 2.2 + phase) * width * 0.085
                            + Math.Sin(y / height * Math.PI * 4.6 - phase * 0.55) * width * 0.030;
                    context.LineTo(new Point(x, y), true, false);
                }
            }

            geometry.Freeze();
            var hue = band % _ribbonBrushes.Length;
            dc.PushOpacity(0.72 + band * 0.045);
            dc.DrawGeometry(_ribbonBrushes[hue], null, geometry);
            dc.Pop();
        }

        // Светящиеся сердцевины лент.
        if (FullEffects)
        {
            for (var band = 0; band < bandCount; band++)
            {
                var xBase = width * (0.10 + band * 0.19) + width * 0.035;
                var phase = _phase * (0.44 + band * 0.10) + band * 1.1;
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(new Point(xBase, ribbonTop), false, false);
                    for (var y = ribbonTop; y <= ribbonBottom; y += 26)
                    {
                        var x = xBase
                                + Math.Sin(y / height * Math.PI * 2.2 + phase) * width * 0.085
                                + Math.Sin(y / height * Math.PI * 4.6 - phase * 0.55) * width * 0.030;
                        context.LineTo(new Point(x, y), true, false);
                    }
                }

                geometry.Freeze();
                var hue = band % _linePens.Length;
                dc.PushOpacity(0.50 + band * 0.04);
                dc.DrawGeometry(null, _softPens[hue], geometry);
                dc.DrawGeometry(null, _linePens[hue], geometry);
                dc.Pop();
            }
        }

        if (_sparkBrushes.Length > 0)
        {
            for (var i = 0; i < ScaledCount(4); i++)
            {
                var hue = i % _sparkBrushes.Length;
                var x = width * (0.10 + 0.085 * i + 0.02 * Math.Sin(_phase * 0.4 + i));
                var y = height * (0.16 + 0.09 * (i % 6) + 0.02 * Math.Cos(_phase * 0.3 + i));
                dc.PushOpacity(0.38 + 0.18 * Math.Sin(_phase * 0.6 + i));
                dc.DrawEllipse(
                    _sparkBrushes[hue],
                    null,
                    new Point(x, y),
                    4.5 + i % 3 * 2,
                    4.5 + i % 3 * 2);
                dc.Pop();
            }
        }

        DrawDust(dc, width, height, 10, 0.36, 10);
        DrawVignette(dc, width, height);
    }

    private void DrawParticles(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_starBrush is null || _starMidBrush is null || _starDimBrush is null)
        {
            return;
        }

        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.64);
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(width * (0.5 + 0.10 * Math.Sin(_phase * 0.2)), height * 0.58),
                width * 0.50,
                height * 0.44);
            dc.Pop();
        }

        for (var i = 0; i < 4; i++)
        {
            var hue = i % _haloBrushes.Length;
            dc.PushOpacity(0.50 + 0.12 * Math.Sin(_phase * 0.3 + i));
            dc.DrawEllipse(
                _haloBrushes[hue],
                null,
                new Point(
                    width * (0.16 + 0.16 * i + 0.03 * Math.Sin(_phase * 0.2 + i)),
                    height * (0.22 + 0.12 * (i % 4))),
                Math.Min(width, height) * (0.18 + 0.02 * i),
                Math.Min(width, height) * (0.18 + 0.02 * i));
            dc.Pop();
        }

        var particleCount = ScaledCount(56);
        for (var i = 0; i < particleCount; i++)
        {
            var depth = (i % 6) / 5.0;
            var speed = 0.12 + depth * 0.46;
            var seedX = i * 0.61803398875 % 1;
            var seedY = i * 0.41421356237 % 1;
            var x = seedX * width + Math.Sin(_phase * 0.28 + i * 0.7) * (10 + depth * 16);
            var y = seedY * height - (_phase * speed * 42 % (height + 60));
            y %= height + 60;
            if (y < 0)
            {
                y += height + 60;
            }

            y = height + 30 - y;
            var size = 0.6 + depth * 2.5;
            var hue = i % _sparkBrushes.Length;
            var bright = i % 5 == 0;
            if (depth > 0.55 && i % 3 == 0)
            {
                dc.DrawLine(
                    _softPens[hue],
                    new Point(x, y),
                    new Point(x, y + size * 6));
            }

            if (bright)
            {
                dc.DrawEllipse(
                    _sparkBrushes[hue],
                    null,
                    new Point(x, y),
                    size * 3.0,
                    size * 3.0);
            }
            else if (i % 7 == 0)
            {
                dc.DrawEllipse(
                    _sparkBrushes[hue],
                    null,
                    new Point(x, y),
                    size * 1.8,
                    size * 1.8);
            }
            else
            {
                dc.DrawEllipse(
                    depth > 0.65
                        ? _starBrush
                        : depth > 0.3
                            ? _starMidBrush
                            : _starDimBrush,
                    null,
                    new Point(x, y),
                    size,
                    size);
            }

            if (i % 23 == 0)
            {
                dc.DrawLine(
                    _linePens[hue],
                    new Point(x - size * 4, y),
                    new Point(x + size * 4, y));
                dc.DrawLine(
                    _linePens[hue],
                    new Point(x, y - size * 4),
                    new Point(x, y + size * 4));
            }
        }

        DrawDust(dc, width, height, 10, 0.34, 3);
        DrawVignette(dc, width, height);
    }

    private void DrawJelly(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_jellyBrushes.Length == 0)
        {
            return;
        }

        DrawLightRays(dc, width, height);
        DrawBubbles(dc, width, height);

        var span = Math.Min(width, height);
        foreach (var jelly in _jellies.Take(ScaledCount(_jellies.Count)))
        {
            var travel = (jelly.Start + _phase * jelly.Speed) % 1.45;
            var cy = height * (1.16 - travel);
            var cx = width * (jelly.X
                              + jelly.Drift * Math.Sin(_phase * 0.22 + jelly.DriftPhase));
            var pulse = 1 + 0.07 * Math.Sin(_phase * 1.35 + jelly.Phase);
            var radius = span * jelly.Radius * pulse;
            if (cy < -radius * 3.4 || cy > height + radius * 3.0)
            {
                continue;
            }

            var depth = Math.Clamp((jelly.Radius - 0.040) / 0.078, 0, 1);
            var hue = jelly.Hue % _jellyBrushes.Length;
            DrawJellyBody(dc, jelly, cx, cy, radius, depth, hue);
        }

        DrawPlankton(dc, width, height);
        DrawDust(dc, width, height, 10, 0.30, 4);
        DrawVignette(dc, width, height);
    }

    private void DrawPlankton(DrawingContext dc, double width, double height)
    {
        if (_sparkBrushes.Length == 0)
        {
            return;
        }

        var moteCount = ScaledCount(22);
        for (var i = 0; i < moteCount; i++)
        {
            var hue = i % _sparkBrushes.Length;
            var seedX = i * 0.61803398875 % 1;
            var seedY = i * 0.41421356237 % 1;
            var x = seedX * width + Math.Sin(_phase * 0.3 + i * 1.3) * 14;
            var y = seedY * height - (_phase * (4 + i % 5 * 2) % (height + 30));
            y %= height + 30;
            if (y < 0)
            {
                y += height + 30;
            }

            y = height + 15 - y;
            var size = 1.0 + i % 3 * 0.9;
            dc.PushOpacity(0.24 + 0.10 * Math.Sin(_phase * 0.9 + i));
            dc.DrawEllipse(_sparkBrushes[hue], null, new Point(x, y), size * 2.6, size * 2.6);
            dc.DrawEllipse(_coreBrushes[hue], null, new Point(x, y), size * 0.45, size * 0.45);
            dc.Pop();
        }
    }

    private void DrawLightRays(DrawingContext dc, double width, double height)
    {
        if (_haloBrushes.Length == 0)
        {
            return;
        }

        for (var i = 0; i < ScaledCount(3); i++)
        {
            var x = width * (0.16 + i * 0.135);
            var angle = -18 + i * 8 + Math.Sin(_phase * 0.12 + i) * 3;
            dc.PushTransform(new RotateTransform(angle, x, 0));
            dc.PushOpacity(0.20 + i * 0.025);
            dc.DrawEllipse(
                _haloBrushes[(i + 2) % _haloBrushes.Length],
                null,
                new Point(x, height * 0.38),
                width * 0.085,
                height * 0.64);
            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawJellyBody(
        DrawingContext dc,
        Jelly jelly,
        double cx,
        double cy,
        double radius,
        double depth,
        int hue)
    {
        var opacity = 0.62 + depth * 0.38;

        // Мягкое свечение вокруг купола. Крупный радиальный градиент дорог
        // для GPU, поэтому рисуем его только у передних медуз и при
        // достаточном количестве эффектов.
        if (HighOrMedium && _effectAmount >= 50 && depth > 0.55)
        {
            dc.PushOpacity(0.52 * opacity);
            dc.DrawEllipse(
                _haloBrushes[hue],
                null,
                new Point(cx, cy - radius * 0.20),
                radius * 1.55,
                radius * 1.30);
            dc.Pop();
        }

        // Щупальца под куполом: одна общая геометрия на все щупальца
        // вместо отдельного объекта на каждое.
        var tentacles = jelly.Tentacles;
        var tentacleGeometry = new StreamGeometry();
        var tentacleGlow = FullEffects && _effectAmount >= 60 ? new StreamGeometry() : null;
        var coreDots = new List<Point>(tentacles);
        using (var context = tentacleGeometry.Open())
        using (var glowContext = tentacleGlow?.Open())
        {
            for (var t = 0; t < tentacles; t++)
            {
                var spread = tentacles <= 1 ? 0.5 : t / (double)(tentacles - 1);
                var startX = cx - radius * 0.78 + radius * 1.56 * spread;
                var startY = cy + radius * 0.04;
                var length = radius * (1.35 + 0.85 * Math.Abs(Math.Sin(t * 1.41 + jelly.Phase)));
                var sway = Math.Sin(_phase * 0.85 + t * 0.9 + jelly.Phase) * radius * 0.28;
                var p1 = new Point(startX + sway * 0.35, startY + length * 0.32);
                var p2 = new Point(startX - sway, startY + length * 0.68);
                var p3 = new Point(startX + sway * 0.65, startY + length);

                context.BeginFigure(new Point(startX, startY), false, false);
                context.BezierTo(p1, p2, p3, true, false);

                if (glowContext is not null && t % 2 == 0)
                {
                    glowContext.BeginFigure(new Point(startX, startY), false, false);
                    glowContext.BezierTo(p1, p2, p3, true, false);
                }

                if (t % 2 == 0)
                {
                    coreDots.Add(p3);
                }
            }
        }

        tentacleGeometry.Freeze();
        tentacleGlow?.Freeze();

        dc.PushOpacity(opacity * 0.55);
        if (tentacleGlow is not null)
        {
            dc.DrawGeometry(null, _tentacleGlowPens[hue], tentacleGlow);
        }

        dc.DrawGeometry(null, _tentaclePens[hue], tentacleGeometry);
        dc.Pop();

        foreach (var dot in coreDots)
        {
            dc.PushOpacity(opacity * 0.55);
            dc.DrawEllipse(
                _coreBrushes[hue],
                null,
                dot,
                1.4 + depth,
                1.4 + depth);
            dc.Pop();
        }

        // Купол медузы с волнистым краем.
        var bell = new StreamGeometry();
        using (var context = bell.Open())
        {
            context.BeginFigure(new Point(cx - radius, cy), true, true);
            context.BezierTo(
                new Point(cx - radius * 1.02, cy - radius * 1.02),
                new Point(cx - radius * 0.42, cy - radius * 1.30),
                new Point(cx, cy - radius * 1.25),
                true,
                false);
            context.BezierTo(
                new Point(cx + radius * 0.42, cy - radius * 1.30),
                new Point(cx + radius * 1.02, cy - radius * 1.02),
                new Point(cx + radius, cy),
                true,
                false);

            const int scallops = 4;
            var scallopCount = FullEffects && _effectAmount >= 60 ? scallops : 2;
            for (var s = 0; s < scallopCount; s++)
            {
                var x1 = cx + radius - radius * 2.0 / scallopCount * (s + 1);
                var midX = cx + radius - radius * 2.0 / scallopCount * (s + 0.5);
                context.QuadraticBezierTo(
                    new Point(midX, cy + radius * (0.16 + 0.04 * Math.Sin(jelly.Phase + s))),
                    new Point(x1, cy),
                    true,
                    false);
            }
        }

        bell.Freeze();
        dc.PushOpacity(opacity);
        dc.DrawGeometry(_jellyBrushes[hue], _linePens[hue], bell);
        dc.Pop();

        // Внутренний блик и светящаяся кромка.
        dc.PushOpacity(opacity * 0.95);
        dc.DrawEllipse(
            _sparkBrushes[hue],
            null,
            new Point(cx - radius * 0.24, cy - radius * 0.66),
            radius * 0.36,
            radius * 0.24);
        dc.Pop();

        dc.PushOpacity(opacity * 0.80);
        dc.DrawEllipse(
            null,
            _linePens[hue],
            new Point(cx, cy - radius * 0.30),
            radius * 0.80,
            radius * 0.74);
        dc.Pop();

        // Точки свечения по кромке купола.
        dc.PushOpacity(opacity * 0.90);
        for (var dot = 0; dot < 3; dot++)
        {
            var t = dot / 2.0;
            var dotX = cx - radius * 0.82 + radius * 1.64 * t;
            var dotY = cy + Math.Sin(_phase * 1.1 + dot + jelly.Phase) * radius * 0.05;
            dc.DrawEllipse(
                _sparkBrushes[hue],
                null,
                new Point(dotX, dotY),
                radius * 0.075,
                radius * 0.05);
        }

        dc.Pop();

        // Крошечные искры у купола.
        dc.PushOpacity(opacity * 0.95);
        dc.DrawEllipse(
            _starBrush ?? _coreBrushes[hue],
            null,
            new Point(cx + Math.Sin(_phase * 0.6 + jelly.Phase) * radius * 0.9,
                cy - radius * (0.75 + 0.2 * Math.Cos(_phase * 0.8 + jelly.Phase))),
            1.6 + depth * 1.1,
            1.6 + depth * 1.1);
        dc.Pop();
    }

    private void DrawEndless(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_neonCorePens.Length == 0)
        {
            return;
        }

        var span = Math.Min(width, height);
        var centerX = width * (0.5 + 0.014 * Math.Sin(_phase * 0.27));
        var centerY = height * (0.48 + 0.012 * Math.Cos(_phase * 0.23));

        // Сияние в центре тоннеля.
        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.88 + 0.10 * Math.Sin(_phase * 1.4));
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(centerX, centerY),
                span * 0.32,
                span * 0.32);
            dc.Pop();
        }

        if (_sparkBrushes.Length > 0)
        {
            dc.PushOpacity(0.95);
            dc.DrawEllipse(
                _sparkBrushes[0],
                null,
                new Point(centerX, centerY),
                span * 0.055,
                span * 0.055);
            dc.Pop();
        }

        // Лучи из точки схода.
        for (var i = 0; i < 4; i++)
        {
            var angle = i * Math.PI / 2 + Math.Sin(_phase * 0.2 + i) * 0.05;
            var dx = Math.Cos(angle);
            var dy = Math.Sin(angle);
            var hue = i % _neonCorePens.Length;
            var inner = span * 0.06;
            var outer = span * 0.95;
            dc.PushOpacity(0.30 + 0.10 * Math.Sin(_phase * 0.5 + i));
            dc.DrawLine(
                _neonWidePens[hue],
                new Point(centerX + dx * inner, centerY + dy * inner),
                new Point(centerX + dx * outer, centerY + dy * outer));
            dc.DrawLine(
                _neonCorePens[hue],
                new Point(centerX + dx * inner, centerY + dy * inner),
                new Point(centerX + dx * outer, centerY + dy * outer));
            dc.Pop();
        }

        // Несущиеся скоростные штрихи.
        foreach (var streak in _streaks.Take(ScaledCount(_streaks.Count)))
        {
            var travel = (streak.Offset + _phase * 0.24) % 1;
            var inner = span * (0.04 + travel * 0.18);
            var outer = inner + span * streak.Length * (0.25 + travel * 0.90);
            var dx = Math.Cos(streak.Angle);
            var dy = Math.Sin(streak.Angle);
            var pen = _neonCorePens[streak.Hue % _neonCorePens.Length];
            dc.PushOpacity(0.06 + 0.52 * Math.Sin(Math.PI * travel));
            dc.DrawLine(
                pen,
                new Point(centerX + dx * inner, centerY + dy * inner),
                new Point(centerX + dx * outer, centerY + dy * outer));
            dc.Pop();
        }

        // Кольца тоннеля.
        var ringCount = 12;
        var travelRing = (_phase * 0.18) % 1;
        var tunnelRotation = 44.0 + Math.Sin(_phase * 0.18) * 3.2;
        dc.PushTransform(new RotateTransform(tunnelRotation, centerX, centerY));
        for (var i = 0; i < ringCount; i++)
        {
            var depth = (i + travelRing) / ringCount;
            var scale = 0.035 + 1.55 * Math.Pow(depth, 2.55);
            var halfWidth = width * 0.5 * scale;
            var halfHeight = height * 0.5 * scale;
            if (halfWidth < 2 || halfHeight < 2)
            {
                continue;
            }

            var rect = new Rect(
                centerX - halfWidth,
                centerY - halfHeight,
                halfWidth * 2,
                halfHeight * 2);
            var corner = Math.Max(2, Math.Min(halfWidth, halfHeight) * 0.20);
            var hue = (int)(depth * 9) % _neonCorePens.Length;
            var alpha = Math.Min(1.0, 0.18 + depth * 0.95);

            dc.PushOpacity(alpha);
            dc.DrawRoundedRectangle(null, _neonWidePens[hue], rect, corner, corner);
            dc.DrawRoundedRectangle(null, _neonMidPens[hue], rect, corner, corner);
            dc.Pop();
        }

        dc.Pop();

        DrawStars(dc, width, height, 0.64, 6, 60);
        DrawVignette(dc, width, height);
    }

    private void DrawAurora(DrawingContext dc, double width, double height)
    {
        DrawBackdrop(dc, width, height);
        if (_auroraBrushes.Length == 0)
        {
            return;
        }

        DrawStars(dc, width, height, 0.52, 5, 60);

        var auroraLeft = -width * 0.12;
        var auroraRight = width * 1.12;
        var auroraWidth = auroraRight - auroraLeft;
        var bandCount = ScaledCount(_auroraBrushes.Length);
        var step = FullEffects ? 26.0 : 42.0;
        var shimmerCount = FullEffects ? 6 : ScaledCount(6);
        for (var band = 0; band < bandCount; band++)
        {
            var baseY = height * (0.10 + band * 0.115);
            var amplitude = height * (0.055 + band * 0.012);
            var curtain = height * (0.14 + band * 0.018);
            var phase = _phase * (0.55 + band * 0.13) + band * 1.2;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(
                    new Point(auroraLeft, baseY + Math.Sin(phase) * amplitude),
                    true,
                    true);
                for (var x = auroraLeft; x <= auroraRight; x += step)
                {
                    var y = baseY
                            + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 1.6 + phase) * amplitude
                            + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 3.8 - phase * 0.62) * amplitude * 0.42;
                    context.LineTo(new Point(x, y), true, false);
                }

                for (var x = auroraRight; x >= auroraLeft; x -= step)
                {
                    var y = baseY
                            + curtain
                            + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 1.35 + phase * 0.82) * amplitude * 1.15
                            + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 3.1 - phase * 0.45) * amplitude * 0.30;
                    context.LineTo(new Point(x, y), true, false);
                }
            }

            geometry.Freeze();
            dc.PushOpacity(0.50 + band * 0.045);
            dc.DrawGeometry(_auroraBrushes[band], null, geometry);
            dc.Pop();

            if (FullEffects)
            {
                // Светящаяся верхняя кромка.
                var edge = new StreamGeometry();
                using (var context = edge.Open())
                {
                    context.BeginFigure(
                        new Point(auroraLeft, baseY + Math.Sin(phase) * amplitude),
                        false,
                        false);
                    for (var x = auroraLeft; x <= auroraRight; x += 28)
                    {
                        var y = baseY
                                + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 1.6 + phase) * amplitude
                                + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 3.8 - phase * 0.62) * amplitude * 0.42;
                        context.LineTo(new Point(x, y), true, false);
                    }
                }

                edge.Freeze();
                dc.PushOpacity(0.44 + band * 0.03);
                dc.DrawGeometry(null, _auroraEdgePens[band], edge);
                dc.Pop();
            }

            // Вертикальные струи внутри занавеса.
            dc.PushOpacity(0.22);
            for (var shimmer = 0; shimmer < shimmerCount; shimmer++)
            {
                var x = auroraLeft + auroraWidth * (shimmer + 0.5) / shimmerCount;
                var topY = baseY
                           + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 1.6 + phase) * amplitude
                           + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 3.8 - phase * 0.62) * amplitude * 0.42;
                var bottomY = baseY
                              + curtain
                              + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 1.35 + phase * 0.82) * amplitude * 1.15
                              + Math.Sin((x - auroraLeft) / auroraWidth * Math.PI * 3.1 - phase * 0.45) * amplitude * 0.30;
                dc.DrawLine(
                    _softPens[band % _softPens.Length],
                    new Point(x, topY),
                    new Point(
                        x + Math.Sin(_phase * 0.4 + shimmer) * 4,
                        topY + (bottomY - topY) * 0.72));
            }

            dc.Pop();
        }

        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.22);
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(width * 0.5, height * 1.02),
                width * 0.55,
                height * 0.34);
            dc.Pop();
        }

        DrawDust(dc, width, height, 10, 0.32, 12);
        DrawVignette(dc, width, height);
    }

    private void DrawSnake(DrawingContext dc, double width, double height)
    {
        EnsureSnake(width, height);
        if (_gridWidth <= 0 || _gridHeight <= 0)
        {
            return;
        }

        EnsureBrushes();
        dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
        if (HighOrMedium && _glowBrush is not null)
        {
            dc.PushOpacity(0.32);
            dc.DrawEllipse(
                _glowBrush,
                null,
                new Point(width * 0.5, height * 0.5),
                width * 0.55,
                height * 0.55);
            dc.Pop();
        }

        var offsetX = (width - _gridWidth * _cellSize) / 2;
        var offsetY = (height - _gridHeight * _cellSize) / 2;
        var appleBrush = _snakeAppleBrush ?? Brushes.Transparent;
        var snakeBrush = _snakeBodyBrush ?? Brushes.Transparent;
        var headBrush = _snakeHeadBrush ?? Brushes.Transparent;
        var gridPen = _snakeGridPen ?? new Pen(Brushes.Transparent, 1);
        for (var x = 0; x <= _gridWidth; x++)
        {
            var px = offsetX + x * _cellSize;
            dc.DrawLine(gridPen, new Point(px, offsetY), new Point(px, offsetY + _gridHeight * _cellSize));
        }

        for (var y = 0; y <= _gridHeight; y++)
        {
            var py = offsetY + y * _cellSize;
            dc.DrawLine(gridPen, new Point(offsetX, py), new Point(offsetX + _gridWidth * _cellSize, py));
        }

        var appleRect = new Rect(
            offsetX + _apple.X * _cellSize + 3,
            offsetY + _apple.Y * _cellSize + 3,
            _cellSize - 6,
            _cellSize - 6);
        if (_sparkBrushes.Length > 0)
        {
            dc.PushOpacity(0.72);
            dc.DrawEllipse(
                _sparkBrushes[1 % _sparkBrushes.Length],
                null,
                new Point(appleRect.X + appleRect.Width / 2, appleRect.Y + appleRect.Height / 2),
                _cellSize * 0.85,
                _cellSize * 0.85);
            dc.Pop();
        }

        dc.DrawRoundedRectangle(appleBrush, null, appleRect, 4, 4);

        for (var i = 0; i < _snake.Count; i++)
        {
            var point = _snake[i];
            var brush = i == _snake.Count - 1 ? headBrush : snakeBrush;
            var cellRect = new Rect(
                offsetX + point.X * _cellSize + 1,
                offsetY + point.Y * _cellSize + 1,
                _cellSize - 2,
                _cellSize - 2);
            dc.PushOpacity(0.55 + 0.45 * i / Math.Max(1, _snake.Count - 1));
            dc.DrawRoundedRectangle(brush, null, cellRect, 3, 3);
            dc.Pop();
        }

        DrawVignette(dc, width, height);
    }

    private void EnsureSnake(double width, double height)
    {
        var cell = Math.Max(10, Math.Min(24, (int)(Math.Min(width, height) / 24)));
        var gridWidth = Math.Max(8, (int)(width / cell));
        var gridHeight = Math.Max(6, (int)(height / cell));
        if (_snakeReady
            && cell == _cellSize
            && gridWidth == _gridWidth
            && gridHeight == _gridHeight)
        {
            return;
        }

        _cellSize = cell;
        _gridWidth = gridWidth;
        _gridHeight = gridHeight;
        _snake.Clear();
        var length = Math.Min(8, Math.Max(3, _gridWidth - 2));
        var startX = _random.Next(1, Math.Max(2, _gridWidth - length));
        var startY = _random.Next(2, Math.Max(3, _gridHeight - 3));
        for (var i = 0; i < length; i++)
        {
            _snake.Add(new Point((startX + i) % _gridWidth, startY));
        }

        _directionX = 1;
        _directionY = 0;
        _apple = RandomApple();
        _snakeReady = true;
    }

    private void UpdateSnake()
    {
        if (!_snakeReady || _snake.Count == 0)
        {
            return;
        }

        var head = _snake[^1];
        var target = _apple;
        if (_random.NextDouble() < 0.72)
        {
            var dx = target.X - head.X;
            var dy = target.Y - head.Y;
            if (dx == 0 && dy == 0)
            {
                _directionX = 1;
                _directionY = 0;
            }
            else if (Math.Abs(dx) > Math.Abs(dy))
            {
                _directionX = Math.Sign(dx);
                _directionY = 0;
            }
            else
            {
                _directionX = 0;
                _directionY = Math.Sign(dy);
            }
        }
        else if (_random.NextDouble() < 0.35)
        {
            var dx = _random.Next(-1, 2);
            var dy = _random.Next(-1, 2);
            if (dx == 0 && dy == 0)
            {
                dx = 1;
            }

            _directionX = dx;
            _directionY = dy;
        }

        var next = new Point(
            (head.X + _directionX + _gridWidth) % _gridWidth,
            (head.Y + _directionY + _gridHeight) % _gridHeight);
        if (_snake.Skip(1).Any(point => point == next))
        {
            _snakeReady = false;
            return;
        }

        _snake.Add(next);
        if (next == _apple)
        {
            _apple = RandomApple();
        }
        else
        {
            _snake.RemoveAt(0);
        }
    }

    private Point RandomApple()
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var point = new Point(_random.Next(_gridWidth), _random.Next(_gridHeight));
            if (!_snake.Contains(point))
            {
                return point;
            }
        }

        return new Point(1, 1);
    }

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Clamp(alpha * 255, 0, 255), color.R, color.G, color.B);

    private static Color Brighten(Color color) =>
        Color.FromRgb(
            (byte)Math.Clamp(color.R * 1.35 + 24, 0, 255),
            (byte)Math.Clamp(color.G * 1.35 + 24, 0, 255),
            (byte)Math.Clamp(color.B * 1.35 + 24, 0, 255));

    /// <summary>
    /// Сдвигает цвет к насыщенному неоновому оттенку, не выбеливая его.
    /// </summary>
    private static Color Vivid(Color color)
    {
        var r = (double)color.R;
        var g = (double)color.G;
        var b = (double)color.B;
        var average = (r + g + b) / 3.0;
        r = average + (r - average) * 1.55;
        g = average + (g - average) * 1.55;
        b = average + (b - average) * 1.55;

        var max = Math.Max(r, Math.Max(g, b));
        if (max < 140)
        {
            var lift = 170.0 / Math.Max(1, max);
            r *= lift;
            g *= lift;
            b *= lift;
            max = Math.Max(r, Math.Max(g, b));
        }

        if (max > 238)
        {
            var scale = 238.0 / max;
            r *= scale;
            g *= scale;
            b *= scale;
        }

        return Color.FromRgb(
            (byte)Math.Clamp(r + 10, 0, 255),
            (byte)Math.Clamp(g + 10, 0, 255),
            (byte)Math.Clamp(b + 10, 0, 255));
    }

    private static Color Darken(Color color, double factor) =>
        Color.FromRgb(
            (byte)Math.Clamp(color.R * factor, 0, 255),
            (byte)Math.Clamp(color.G * factor, 0, 255),
            (byte)Math.Clamp(color.B * factor, 0, 255));

}
