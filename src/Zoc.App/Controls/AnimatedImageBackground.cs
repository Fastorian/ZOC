using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Threading.Tasks;

namespace Zoc.App.Controls;

/// <summary>
/// Фон из пользовательской картинки или анимированного GIF.
/// Изображение всегда обрезается по центру, без привязки к верхнему краю.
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

    private readonly DispatcherTimer _frameTimer;
    private readonly List<BitmapSource> _frames = new();
    private int _loadVersion;
    private int _frameIndex;

    public AnimatedImageBackground()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        _frameTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _frameTimer.Tick += (_, _) => ShowNextFrame();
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

    private static void OnPausedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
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
        _frameIndex = 0;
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
        IReadOnlyList<BitmapSource> frames;
        try
        {
            frames = await Task.Run(() => DecodeFrames(path)).ConfigureAwait(true);
        }
        catch (Exception)
        {
            frames = Array.Empty<BitmapSource>();
        }

        if (version != _loadVersion)
        {
            return;
        }

        _frames.Clear();
        _frames.AddRange(frames);
        _frameIndex = 0;
        InvalidateVisual();
        UpdateTimer();
    }

    private static IReadOnlyList<BitmapSource> DecodeFrames(string path)
    {
        // GIFs are already compressed and may contain many large frames.
        // Decode a bounded set at a reduced resolution to keep memory sane.
        const int maxFrames = 32;
        const int maxWidth = 1280;

        var bytes = File.ReadAllBytes(path);
        using var stream = new MemoryStream(bytes);
        var frames = new List<BitmapSource>();
        if (string.Equals(Path.GetExtension(path), ".gif", StringComparison.OrdinalIgnoreCase))
        {
            var decoder = new GifBitmapDecoder(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnDemand);
            var total = decoder.Frames.Count;
            var step = Math.Max(1, (int)Math.Ceiling(total / (double)maxFrames));
            for (var i = 0; i < total && frames.Count < maxFrames; i += step)
            {
                frames.Add(Materialize(decoder.Frames[i], maxWidth));
            }
        }
        else
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            frames.Add(Materialize(decoder.Frames[0], 1920));
        }

        return frames;
    }

    private static BitmapSource Materialize(BitmapSource frame, int maxWidth)
    {
        var source = frame;
        if (frame.PixelWidth > maxWidth && frame.PixelWidth > 0)
        {
            var scale = maxWidth / (double)frame.PixelWidth;
            source = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        }

        var copy = new WriteableBitmap(source);
        copy.Freeze();
        return copy;
    }

    private void UpdateTimer()
    {
        if (IsLoaded && IsVisible && !IsPaused && _frames.Count > 1)
        {
            _frameTimer.Start();
        }
        else
        {
            _frameTimer.Stop();
        }
    }

    private void ShowNextFrame()
    {
        if (_frames.Count == 0)
        {
            return;
        }

        _frameIndex = (_frameIndex + 1) % _frames.Count;
        var frame = _frames[_frameIndex];
        var delay = 100.0;
        if (frame.Metadata is BitmapMetadata metadata
            && metadata.GetQuery("/grctlext/Delay") is { } rawDelay)
        {
            try
            {
                var value = Convert.ToDouble(rawDelay);
                if (value > 0)
                {
                    delay = Math.Clamp(value * 10, 30, 1200);
                }
            }
            catch (Exception)
            {
                // Некорректная задержка кадра — используем стандартную.
            }
        }

        _frameTimer.Interval = TimeSpan.FromMilliseconds(delay);
        InvalidateVisual();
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
