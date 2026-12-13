using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Zoc.App.Controls;

/// <summary>Полоса прогресса в виде «эквалайзера»: заполненные полоски — прослушанная часть.</summary>
public sealed class AudioWaveform : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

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
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumLevelProperty = DependencyProperty.Register(
        nameof(MinimumLevel),
        typeof(double),
        typeof(AudioWaveform),
        new FrameworkPropertyMetadata(0.3, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly DispatcherTimer _timer;
    private Window? _window;
    private double _phase;
    private double _smoothedLevel;
    private Brush? _accentBrush;
    private Brush? _mutedBrush;
    private Brush? _cachedAccent;
    private Brush? _cachedMuted;

    public AudioWaveform()
    {
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(45),
        };
        _timer.Tick += (_, _) =>
        {
            _phase += 0.08;
            InvalidateVisual();
            if (!IsPlaying && _smoothedLevel <= 0.01)
            {
                _timer.Stop();
            }
        };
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
    /// Минимальная амплитуда баров при воспроизведении. Не даёт им
    /// «зависать» на очень низкой громкости, сохраняя зависимость от VolumeLevel.
    /// </summary>
    public double MinimumLevel
    {
        get => (double)GetValue(MinimumLevelProperty);
        set => SetValue(MinimumLevelProperty, value);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        CaptureMouse();
        SetFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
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
        if (width < 20 || height < 12)
        {
            return;
        }

        // Прозрачная подложка делает кликабельной всю полосу, а не только полоски.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var bars = Math.Max(20, Math.Min(120, (int)(width / 9)));
        var gap = 2.0;
        var barWidth = Math.Max(1.5, (width - gap * (bars - 1)) / bars);
        var ratio = Maximum <= 0 ? 0 : Math.Clamp(Value / Maximum, 0, 1);
        var progressX = width * ratio;
        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
        var muted = TryFindResource("LineBrush") as Brush ?? Brushes.Gray;
        if (!ReferenceEquals(accent, _cachedAccent) || !ReferenceEquals(muted, _cachedMuted))
        {
            _cachedAccent = accent;
            _cachedMuted = muted;
            var mutedOpacity = muted.Clone();
            mutedOpacity.Opacity = 0.55;
            mutedOpacity.Freeze();
            _mutedBrush = mutedOpacity;
            _accentBrush = accent;
        }

        var accentBrush = _accentBrush ?? accent;
        var mutedBrush = _mutedBrush ?? muted;
        var volumeLevel = Math.Pow(Math.Clamp(VolumeLevel, 0, 1), 0.45);
        var minimumLevel = Math.Clamp(MinimumLevel, 0, 1);
        var targetLevel = IsPlaying
            ? Math.Max(minimumLevel, volumeLevel)
            : 0;
        _smoothedLevel += (targetLevel - _smoothedLevel) * 0.16;

        for (var i = 0; i < bars; i++)
        {
            var x = i * (barWidth + gap);
            var wave = Math.Abs(Math.Sin(i * 0.62 + _phase));
            var wave2 = Math.Abs(Math.Sin(i * 0.21 - _phase * 0.7));
            var band = i < bars / 3
                ? BassLevel
                : i < bars * 2 / 3
                    ? MidLevel
                    : HighLevel;
            var hasSpectrum = BassLevel + MidLevel + HighLevel > 0.01;
            var texture = 0.55 + 0.45 * Math.Abs(Math.Sin(i * 1.21 + _phase * (0.6 + band * 1.4)));
            var level = Math.Pow(Math.Clamp(band, 0, 1), 0.72);
            var shape = 0.05;
            if (IsPlaying)
            {
                var content = hasSpectrum
                    ? 0.08 + 0.92 * level * texture
                    : 0.22 + 0.78 * (0.65 * wave + 0.35 * wave2);
                shape = 0.05 + content * _smoothedLevel;
            }
            else
            {
                shape = 0.05 + 0.35 * _smoothedLevel;
            }

            var barHeight = Math.Max(3, height * shape);
            var y = (height - barHeight) / 2;
            var brush = x + barWidth / 2 <= progressX ? accentBrush : mutedBrush;
            dc.DrawRoundedRectangle(
                brush,
                null,
                new Rect(x, y, barWidth, barHeight),
                1.2,
                1.2);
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

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AudioWaveform waveform)
        {
            waveform.UpdateTimer();
            waveform.InvalidateVisual();
        }
    }

    private void UpdateTimer()
    {
        // После паузы даём полоскам плавно опуститься, а не замирать
        // на последнем «играющем» кадре.
        var minimized = Window.GetWindow(this)?.WindowState == WindowState.Minimized;
        if (IsLoaded && IsVisible && !minimized && (IsPlaying || _smoothedLevel > 0.01))
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }
}
