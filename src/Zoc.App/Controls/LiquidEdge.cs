using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Zoc.App.Controls;

/// <summary>
/// Живой акцентный край динамического острова: плавная волна в цвете обложки,
/// которая колышется во время воспроизведения и замирает на паузе.
/// </summary>
public sealed class LiquidEdge : FrameworkElement
{
    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(LiquidEdge),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(LiquidEdge),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIsPlayingChanged));

    public static readonly DependencyProperty IntensityProperty = DependencyProperty.Register(
        nameof(Intensity),
        typeof(double),
        typeof(LiquidEdge),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Продолжать анимацию, даже когда окно неактивно (оверлей поверх других программ).</summary>
    public static readonly DependencyProperty AnimateWhenInactiveProperty = DependencyProperty.Register(
        nameof(AnimateWhenInactive),
        typeof(bool),
        typeof(LiquidEdge),
        new PropertyMetadata(false));

    private readonly DispatcherTimer _timer;
    private double _phase;
    private bool _loaded;
    private bool _visible = true;
    private Brush? _penAccent;
    private bool _penPlaying;
    private Pen? _glowPen;
    private Pen? _mainPen;

    public LiquidEdge()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(70),
        };
        _timer.Tick += (_, _) =>
        {
            // Не анимируем, пока окно неактивно или свёрнуто.
            if (Window.GetWindow(this) is { } host
                && ((!host.IsActive && !AnimateWhenInactive)
                    || !host.IsVisible
                    || host.WindowState == WindowState.Minimized))
            {
                return;
            }

            _phase += 0.16;
            if (_phase > Math.PI * 200)
            {
                _phase -= Math.PI * 200;
            }

            InvalidateVisual();
        };

        Loaded += (_, _) =>
        {
            _loaded = true;
            UpdateTimer();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            UpdateTimer();
        };
        IsVisibleChanged += (_, _) =>
        {
            _visible = IsVisible;
            UpdateTimer();
        };
    }

    public Brush? AccentBrush
    {
        get => (Brush?)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public double Intensity
    {
        get => (double)GetValue(IntensityProperty);
        set => SetValue(IntensityProperty, value);
    }

    public bool AnimateWhenInactive
    {
        get => (bool)GetValue(AnimateWhenInactiveProperty);
        set => SetValue(AnimateWhenInactiveProperty, value);
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiquidEdge edge)
        {
            edge.UpdateTimer();
            edge.InvalidateVisual();
        }
    }

    private void UpdateTimer()
    {
        var shouldRun = _loaded && _visible && IsPlaying;
        if (shouldRun && !_timer.IsEnabled)
        {
            _timer.Start();
        }
        else if (!shouldRun && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 24 || height < 6)
        {
            return;
        }

        var accent = AccentBrush
                     ?? TryFindResource("AccentBrush") as Brush
                     ?? Brushes.OrangeRed;
        var accentColor = (accent as SolidColorBrush)?.Color ?? Color.FromRgb(255, 107, 120);
        var intensity = Math.Clamp(Intensity, 0.4, 2.0);
        var playing = IsPlaying;
        var baseline = height - 4.5;
        var amplitude = (playing ? 2.75 : 1.85) * intensity;
        var breathe = playing ? 0.86 + 0.14 * Math.Sin(_phase * 0.8) : 1.0;
        const int segments = 72;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var i = 0; i <= segments; i++)
            {
                var t = i / (double)segments;
                var envelope = Math.Pow(Math.Sin(Math.PI * t), 0.72);
                var primary = Math.Sin(t * Math.PI * 14.0 + _phase * 0.95);
                var secondary = Math.Sin(t * Math.PI * 23.0 - _phase * 1.35);
                var wobble = primary * 0.68 + secondary * 0.32;
                var y = baseline + envelope * amplitude * breathe * wobble;
                y = Math.Clamp(y, 1.4, height - 1.1);
                var x = 1.0 + t * (width - 2.0);
                if (i == 0)
                {
                    ctx.BeginFigure(new Point(x, y), false, false);
                }
                else
                {
                    ctx.LineTo(new Point(x, y), true, true);
                }
            }
        }

        geometry.Freeze();

        // Перья пересоздаём только при смене цвета/состояния, а не каждый кадр.
        if (_glowPen is null
            || _mainPen is null
            || playing != _penPlaying
            || !ReferenceEquals(accent, _penAccent))
        {
            _penAccent = accent;
            _penPlaying = playing;
            var glowColor = Color.FromArgb((byte)(playing ? 88 : 58), accentColor.R, accentColor.G, accentColor.B);
            var glowBrush = new SolidColorBrush(glowColor);
            glowBrush.Freeze();
            _glowPen = new Pen(glowBrush, 5.2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            _mainPen = new Pen(accent, 2.05)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
        }

        dc.DrawGeometry(null, _glowPen, geometry);
        dc.DrawGeometry(null, _mainPen, geometry);
    }
}
