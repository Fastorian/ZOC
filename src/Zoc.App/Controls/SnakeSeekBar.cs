using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Современная полоса перемотки: тонкая скруглённая дорожка, цветная заполненная
/// часть в акценте текущего трека и белый вертикальный ползунок-капсула.
/// Класс сохранён под прежним именем, чтобы настройки и XAML-хосты
/// (стиль «snake» в настройках фона) продолжили работать без миграции.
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
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValueChanged));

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

    public static readonly DependencyProperty AnimateWhenInactiveProperty = DependencyProperty.Register(
        nameof(AnimateWhenInactive),
        typeof(bool),
        typeof(SnakeSeekBar),
        new PropertyMetadata(false, (d, _) => ((SnakeSeekBar)d).UpdateTimer()));

    /// <summary>Цвет заполнения (обычно акцент текущего трека); без него берётся AccentBrush темы.</summary>
    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush),
        typeof(Brush),
        typeof(SnakeSeekBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush ThumbBrush = Frozen(new SolidColorBrush(Colors.White));
    private static readonly Brush ThumbShadowBrush =
        Frozen(new SolidColorBrush(Color.FromArgb(95, 0, 0, 0)));

    private readonly DispatcherTimer _timer;
    private bool _dragging;
    private bool _themeHooked;
    private Window? _window;
    private Brush? _themeTrackBrush;
    private Brush? _themeAccentBrush;
    private double _lastValue;
    private long _lastValueTicks;
    private double _valueRate;
    private bool _hasLastValue;

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SnakeSeekBar bar)
        {
            return;
        }

        var value = e.NewValue is double raw && double.IsFinite(raw) ? raw : 0;
        var now = Stopwatch.GetTimestamp();
        if (!bar._dragging && bar._hasLastValue && bar._lastValueTicks != 0)
        {
            var elapsed = (now - bar._lastValueTicks) / (double)Stopwatch.Frequency;
            var delta = value - bar._lastValue;
            // Скачок назад (новый трек, перемотка) сбрасывает скорость:
            // иначе ползунок продолжит «догонять» старую позицию.
            bar._valueRate = elapsed is > 0.01 and < 0.8 && delta > 0 && delta < 2.5
                ? delta / elapsed
                : 0;
        }
        else
        {
            bar._valueRate = 0;
        }

        bar._lastValue = value;
        bar._lastValueTicks = now;
        bar._hasLastValue = true;
    }

    private double GetSmoothValue()
    {
        var max = double.IsFinite(Maximum) && Maximum > 0 ? Maximum : 0;
        var value = double.IsFinite(Value) ? Math.Max(0, Value) : 0;
        if (max > 0 && value > max)
        {
            value = max;
        }

        if (_dragging || !IsPlaying || !_hasLastValue || _valueRate <= 0 || _lastValueTicks == 0)
        {
            return value;
        }

        var elapsed = (Stopwatch.GetTimestamp() - _lastValueTicks) / (double)Stopwatch.Frequency;
        if (elapsed <= 0)
        {
            return value;
        }

        if (max <= 0)
        {
            return value;
        }

        var baseValue = Math.Clamp(_lastValue, 0, max);
        var predicted = baseValue + _valueRate * Math.Min(elapsed, 0.22);
        // value всегда <= max (см. выше), поэтому Math.Clamp не бросит
        // ArgumentException в момент смены трека, когда Maximum уже новый,
        // а Value ещё не успел обновиться.
        return Math.Clamp(predicted, value, max);
    }

    public SnakeSeekBar()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        ClipToBounds = false;

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / 60.0),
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

    public bool AnimateWhenInactive
    {
        get => (bool)GetValue(AnimateWhenInactiveProperty);
        set => SetValue(AnimateWhenInactiveProperty, value);
    }

    public Brush? AccentBrush
    {
        get => (Brush?)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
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

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _themeTrackBrush = null;
        _themeAccentBrush = null;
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
        var hostActive = AnimateWhenInactive || (_window?.IsActive ?? true);
        if (IsLoaded && IsVisible && IsPlaying && !minimized && hostActive)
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
        // Плавное «догоняющее» движение ползунка между обновлениями позиции.
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = CaptureMouse();
        SetFromPoint(e.GetPosition(this));
        InvalidateVisual();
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
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragging = false;
        InvalidateVisual();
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

    private readonly record struct SeekMetrics(
        double CenterY,
        double Thickness,
        double StartX,
        double EndX,
        double ThumbWidth,
        double ThumbHeight);

    private static SeekMetrics GetMetrics(double width, double height)
    {
        var thickness = Math.Clamp(height * 0.16, 4.0, 7.0);
        var thumbWidth = Math.Clamp(height * 0.19, 5.0, 8.0);
        var thumbHeight = Math.Clamp(height * 0.68, 16.0, 28.0);
        var inset = thumbWidth / 2.0 + 3.0;
        return new SeekMetrics(
            height / 2.0,
            thickness,
            inset,
            Math.Max(inset + 1.0, width - inset),
            thumbWidth,
            thumbHeight);
    }

    private Brush EnsureTrackBrush() =>
        _themeTrackBrush ??= TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;

    private Brush EnsureThemeAccentBrush() =>
        _themeAccentBrush ??= TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 24 || height < 8)
        {
            return;
        }

        // Прозрачная подложка на всю площадь — чтобы клики и перетаскивание
        // работали по всей высоте контрола, а не только по тонкой полосе.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var max = double.IsFinite(Maximum) ? Maximum : 0;
        var value = GetSmoothValue();
        var progress = max <= 0 ? 0 : Math.Clamp(value / max, 0, 1);

        var m = GetMetrics(width, height);
        var progressX = m.StartX + (m.EndX - m.StartX) * progress;
        var trackTop = m.CenterY - m.Thickness / 2.0;
        var radius = m.Thickness / 2.0;

        // Неактивная часть дорожки — приглушённо-серая, с полностью скруглёнными краями.
        dc.PushOpacity(0.42);
        dc.DrawRoundedRectangle(
            EnsureTrackBrush(),
            null,
            new Rect(m.StartX, trackTop, m.EndX - m.StartX, m.Thickness),
            radius,
            radius);
        dc.Pop();

        // Заполненная часть в акцентном цвете текущего трека.
        if (progress > 0.0005 && progressX > m.StartX)
        {
            var fillWidth = Math.Max(0.5, progressX - m.StartX);
            var fillRadius = Math.Min(radius, fillWidth / 2.0);
            dc.DrawRoundedRectangle(
                AccentBrush ?? EnsureThemeAccentBrush(),
                null,
                new Rect(m.StartX, trackTop, fillWidth, m.Thickness),
                fillRadius,
                fillRadius);
        }

        // Ползунок: белая вертикальная капсула с мягкой тенью; при перетаскивании чуть крупнее.
        var thumbHeight = _dragging ? m.ThumbHeight * 1.08 : m.ThumbHeight;
        var thumbLeft = progressX - m.ThumbWidth / 2.0;
        var thumbTop = m.CenterY - thumbHeight / 2.0;
        dc.DrawRoundedRectangle(
            ThumbShadowBrush,
            null,
            new Rect(
                thumbLeft - 1.5,
                thumbTop - 0.5,
                m.ThumbWidth + 3.0,
                thumbHeight + 3.0),
            (m.ThumbWidth + 3.0) / 2.0,
            (m.ThumbWidth + 3.0) / 2.0);
        dc.DrawRoundedRectangle(
            ThumbBrush,
            null,
            new Rect(thumbLeft, thumbTop, m.ThumbWidth, thumbHeight),
            m.ThumbWidth / 2.0,
            m.ThumbWidth / 2.0);
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
