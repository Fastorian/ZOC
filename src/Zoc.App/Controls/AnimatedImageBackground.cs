using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Фон из пользовательской картинки или анимированного GIF.
/// Изображение всегда обрезается по центру, без привязки к верхнему краю.
/// GIF декодируется в готовые полные кадры (см. <see cref="AppBackgroundImageLoader"/>)
/// и проигрывается по реальным задержкам кадров с ограничением частоты.
/// </summary>
public sealed class AnimatedImageBackground : FrameworkElement
{
    public static readonly DependencyProperty SourcePathProperty = DependencyProperty.Register(
        nameof(SourcePath),
        typeof(string),
        typeof(AnimatedImageBackground),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSourceChanged));

    public static readonly DependencyProperty IsPausedProperty = DependencyProperty.Register(
        nameof(IsPaused),
        typeof(bool),
        typeof(AnimatedImageBackground),
        new FrameworkPropertyMetadata(false, OnPausedChanged));

    public static readonly DependencyProperty TargetFpsProperty = DependencyProperty.Register(
        nameof(TargetFps),
        typeof(int),
        typeof(AnimatedImageBackground),
        new FrameworkPropertyMetadata(30, OnTargetFpsChanged));

    private readonly DispatcherTimer _frameTimer;
    private readonly List<BitmapSource> _frames = new();
    private readonly List<int> _durations = new();
    private int _loadVersion;
    private int _frameIndex;
    private double _elapsedMs;
    private double _totalMs;
    private long _lastTicks;

    public AnimatedImageBackground()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render);
        _frameTimer.Tick += OnFrameTimerTick;
        Loaded += (_, _) => UpdateTimer();
        Unloaded += (_, _) => _frameTimer.Stop();
        IsVisibleChanged += (_, _) => UpdateTimer();
    }

    public string? SourcePath
    {
        get => (string?)GetValue(SourcePathProperty);
        set => SetValue(SourcePathProperty, value);
    }

    public bool IsPaused
    {
        get => (bool)GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    /// <summary>Ограничение частоты кадров (10–60 FPS).</summary>
    public int TargetFps
    {
        get => (int)GetValue(TargetFpsProperty);
        set => SetValue(TargetFpsProperty, value);
    }

    private int EffectiveFps => Math.Clamp(TargetFps, 10, 60);

    private static void OnPausedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AnimatedImageBackground background)
        {
            background.UpdateTimer();
        }
    }

    private static void OnTargetFpsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AnimatedImageBackground background)
        {
            background.UpdateTimer();
        }
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AnimatedImageBackground background)
        {
            background.Load();
        }
    }

    private void Load()
    {
        _frameTimer.Stop();
        _frames.Clear();
        _durations.Clear();
        _frameIndex = 0;
        _elapsedMs = 0;
        _totalMs = 0;
        _lastTicks = 0;
        var version = ++_loadVersion;

        var path = SourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            InvalidateVisual();
            return;
        }

        _ = LoadFramesAsync(path, version);
    }

    private async Task LoadFramesAsync(string path, int version)
    {
        GifBackgroundAnimation? animation;
        try
        {
            animation = await Task.Run(() => LoadAnimation(path)).ConfigureAwait(true);
        }
        catch (Exception)
        {
            animation = null;
        }

        if (version != _loadVersion)
        {
            return;
        }

        _frames.Clear();
        _durations.Clear();
        if (animation is { Frames.Length: > 0 })
        {
            _frames.AddRange(animation.Frames);
            _durations.AddRange(animation.DurationsMs);
            _totalMs = animation.TotalMs;
        }

        _frameIndex = 0;
        _elapsedMs = 0;
        _lastTicks = 0;
        InvalidateVisual();
        UpdateTimer();
    }

    private static GifBackgroundAnimation? LoadAnimation(string path)
    {
        if (AppBackgroundImageLoader.IsGif(path))
        {
            return AppBackgroundImageLoader.TryLoadGif(path);
        }

        var frame = AppBackgroundImageLoader.LoadStatic(path, 2560);
        return new GifBackgroundAnimation(new[] { frame }, new[] { 100 });
    }

    private void UpdateTimer()
    {
        var shouldRun = IsLoaded
                        && IsVisible
                        && !IsPaused
                        && _frames.Count > 1;
        if (shouldRun)
        {
            var interval = TimeSpan.FromMilliseconds(1000.0 / EffectiveFps);
            if (_frameTimer.Interval != interval)
            {
                _frameTimer.Interval = interval;
            }

            if (!_frameTimer.IsEnabled)
            {
                _lastTicks = 0;
                _frameTimer.Start();
            }
        }
        else
        {
            _frameTimer.Stop();
            _lastTicks = 0;
        }
    }

    private void OnFrameTimerTick(object? sender, EventArgs e)
    {
        if (_frames.Count <= 1 || _totalMs <= 0)
        {
            _frameTimer.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_lastTicks == 0)
        {
            _lastTicks = now;
            return;
        }

        var dt = (now - _lastTicks) * 1000.0 / Stopwatch.Frequency;
        _lastTicks = now;
        // Защита от огромного скачка после сна/подвисания.
        _elapsedMs = (_elapsedMs + Math.Clamp(dt, 0, 250)) % _totalMs;

        var nextIndex = FrameIndexAt(_elapsedMs);
        if (nextIndex != _frameIndex)
        {
            _frameIndex = nextIndex;
            InvalidateVisual();
        }
    }

    private int FrameIndexAt(double elapsedMs)
    {
        var elapsed = 0.0;
        for (var i = 0; i < _durations.Count; i++)
        {
            elapsed += Math.Max(1, _durations[i]);
            if (elapsedMs < elapsed)
            {
                return i;
            }
        }

        return _durations.Count - 1;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_frames.Count == 0)
        {
            return;
        }

        var frame = _frames[Math.Clamp(_frameIndex, 0, _frames.Count - 1)];
        var width = ActualWidth;
        var height = ActualHeight;
        var sourceWidth = frame.PixelWidth;
        var sourceHeight = frame.PixelHeight;
        if (width < 2 || height < 2 || sourceWidth <= 0 || sourceHeight <= 0)
        {
            return;
        }

        var scale = Math.Max(width / sourceWidth, height / sourceHeight);
        var drawWidth = sourceWidth * scale;
        var drawHeight = sourceHeight * scale;
        dc.DrawImage(
            frame,
            new Rect(
                (width - drawWidth) / 2,
                (height - drawHeight) / 2,
                drawWidth,
                drawHeight));
    }
}
