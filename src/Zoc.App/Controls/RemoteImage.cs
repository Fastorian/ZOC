using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.Controls;

/// <summary>
/// Обложки и аватарки загружаются в фоне, а не на UI-потоке.
/// Скачивание общее для всех карточек и кешируется на диск (ImageBytesCache),
/// а декодированные битмапы — в памяти. Скрытые элементы не ставят свои
/// обложки в очередь, пока не станут видимыми.
/// </summary>
public sealed class RemoteImage : Image
{
    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(
        nameof(SourceUrl),
        typeof(string),
        typeof(RemoteImage),
        new FrameworkPropertyMetadata(null, OnSourceUrlChanged));

    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<BitmapImage?>> InFlight = new(StringComparer.Ordinal);

    public static readonly DependencyProperty AnimateVideoProperty = DependencyProperty.Register(
        nameof(AnimateVideo),
        typeof(bool),
        typeof(RemoteImage),
        new PropertyMetadata(false, OnAnimateVideoChanged));

    private static readonly ConcurrentDictionary<string, Lazy<GifBackgroundAnimation?>> GifCache =
        new(StringComparer.Ordinal);

    private int _loadVersion;
    private GifBackgroundAnimation? _gifAnimation;
    private DispatcherTimer? _gifTimer;
    private int _gifFrameIndex;
    private double _gifElapsedMs;
    private long _gifLastTicks;
    private VideoCoverAnimator? _videoAnimator;
    private string? _videoPath;
    private string? _videoUrl;

    public int DecodePixelWidth { get; set; } = 128;

    public RemoteImage()
    {
        Loaded += (_, _) =>
        {
            UpdateGifTimer();
            if (Source is null && !string.IsNullOrWhiteSpace(SourceUrl))
            {
                StartLoad(SourceUrl);
            }
            else
            {
                EnsureVideoAnimation();
            }
        };
        Unloaded += (_, _) =>
        {
            // Общий запрос не отменяем: он пригодится при возврате.
            // Запрещаем только трогать уже выгруженный контрол.
            _loadVersion++;
            StopVideoAnimation();
            if (_videoPath is not null)
            {
                _videoPath = null;
                _videoUrl = null;
                Source = null;
            }
            if (_gifAnimation is not null)
            {
                StopGifAnimation();
                Source = null;
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            UpdateGifTimer();
            if (IsVisible)
            {
                if (Source is null && !string.IsNullOrWhiteSpace(SourceUrl))
                {
                    StartLoad(SourceUrl);
                }
                else
                {
                    EnsureVideoAnimation();
                }
            }
            else
            {
                StopVideoAnimation();
            }
        };
    }

    public string? SourceUrl
    {
        get => (string?)GetValue(SourceUrlProperty);
        set => SetValue(SourceUrlProperty, value);
    }

    /// <summary>Проигрывать видео-обложку без звука прямо в этом контроле (для крупных обложек).</summary>
    public bool AnimateVideo
    {
        get => (bool)GetValue(AnimateVideoProperty);
        set => SetValue(AnimateVideoProperty, value);
    }

    private static void OnAnimateVideoChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RemoteImage image)
        {
            if (image.IsLoaded && !string.IsNullOrWhiteSpace(image.SourceUrl))
            {
                image.StartLoad(image.SourceUrl);
            }
            else
            {
                image.UpdateGifTimer();
            }
        }
    }

    private static void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RemoteImage image)
        {
            image.StartLoad(e.NewValue as string);
        }
    }

    private void StartLoad(string? url)
    {
        var version = ++_loadVersion;
        StopGifAnimation();
        StopVideoAnimation();
        _videoPath = null;
        _videoUrl = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            // Нет обложки — показываем векторную заглушку под изображением.
            Source = null;
            return;
        }

        // Скрытые секции и ещё не подключённые к дереву элементы не грузятся:
        // загрузка начнётся из Loaded / IsVisibleChanged, когда обложка реально нужна.
        if (!IsLoaded || !IsVisible)
        {
            Source = null;
            return;
        }

        if (TryGetLocalVideo(url, out var videoPath))
        {
            _videoPath = videoPath;
            _videoUrl = url;
            Source = null;
            _ = LoadVideoAsync(url, videoPath, version);
            return;
        }

        if (TryGetLocalGif(url, out var gifPath, out var gifCacheKey))
        {
            Source = null;
            _ = LoadGifAsync(url, gifPath, gifCacheKey, version);
            return;
        }

        var decodeWidth = Math.Max(80, DecodePixelWidth);
        var cacheKey = url + "|" + decodeWidth.ToString(CultureInfo.InvariantCulture);
        if (Cache.TryGetValue(cacheKey, out var cached))
        {
            Source = cached;
            return;
        }

        Source = null;
        _ = ApplyLoadAsync(url, version, cacheKey, decodeWidth);
    }

    private static bool TryGetLocalVideo(string url, out string path)
    {
        path = string.Empty;
        try
        {
            if (!Path.IsPathRooted(url)
                || !TrackCoverFiles.IsVideo(url)
                || !File.Exists(url))
            {
                return false;
            }

            path = new FileInfo(url).FullName;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private int VideoFrameDimension => TrackCoverVideoService.ClampDimension(Math.Max(96, DecodePixelWidth));

    private async Task LoadVideoAsync(string url, string path, int version)
    {
        var dimension = VideoFrameDimension;
        if (AnimateVideo)
        {
            // Сначала сразу показываем готовый кешированный кадр (если он уже есть),
            // затем запускаем бесшумное зацикленное воспроизведение.
            var cached = TrackCoverVideoService.TryGetCachedFrame(path, dimension);
            if (cached is not null
                && version == _loadVersion
                && string.Equals(SourceUrl, url, StringComparison.Ordinal))
            {
                Source = cached;
            }

            if (version == _loadVersion
                && string.Equals(SourceUrl, url, StringComparison.Ordinal)
                && IsLoaded
                && IsVisible)
            {
                StartVideoAnimator(url, path, dimension, version);
            }
            return;
        }

        BitmapSource? frame = null;
        try
        {
            frame = await TrackCoverVideoService.GetFrameAsync(path, dimension).ConfigureAwait(true);
        }
        catch (Exception)
        {
            frame = null;
        }

        if (frame is not null
            && version == _loadVersion
            && string.Equals(SourceUrl, url, StringComparison.Ordinal))
        {
            Source = frame;
        }
    }

    private void StartVideoAnimator(string url, string path, int dimension, int version)
    {
        StopVideoAnimation();
        try
        {
            VideoCoverAnimator? animator = null;
            animator = new VideoCoverAnimator(
                path,
                dimension,
                frame =>
                {
                    if (ReferenceEquals(_videoAnimator, animator)
                        && version == _loadVersion
                        && string.Equals(SourceUrl, url, StringComparison.Ordinal))
                    {
                        Source = frame;
                    }
                },
                () =>
                {
                    if (!ReferenceEquals(_videoAnimator, animator))
                    {
                        return;
                    }
                    _videoAnimator = null;
                    _ = LoadVideoPosterFallbackAsync(url, path, dimension, version);
                });
            _videoAnimator = animator;
        }
        catch (Exception)
        {
            _videoAnimator = null;
            _ = LoadVideoPosterFallbackAsync(url, path, dimension, version);
        }
    }

    private async Task LoadVideoPosterFallbackAsync(string url, string path, int dimension, int version)
    {
        BitmapSource? frame = null;
        try
        {
            frame = await TrackCoverVideoService.GetFrameAsync(path, dimension).ConfigureAwait(true);
        }
        catch (Exception)
        {
            frame = null;
        }

        if (frame is not null
            && version == _loadVersion
            && string.Equals(SourceUrl, url, StringComparison.Ordinal))
        {
            Source = frame;
        }
    }

    private void EnsureVideoAnimation()
    {
        if (_videoPath is null
            || _videoUrl is null
            || !AnimateVideo
            || !IsLoaded
            || !IsVisible
            || _videoAnimator is not null)
        {
            return;
        }

        StartVideoAnimator(_videoUrl, _videoPath, VideoFrameDimension, _loadVersion);
    }

    private void StopVideoAnimation()
    {
        try
        {
            _videoAnimator?.Dispose();
        }
        catch (Exception)
        {
            // ignore
        }
        _videoAnimator = null;
    }

    private async Task ApplyLoadAsync(
        string url,
        int version,
        string cacheKey,
        int decodeWidth)
    {
        BitmapImage? bitmap;
        try
        {
            bitmap = await GetOrLoadAsync(url, cacheKey, decodeWidth).ConfigureAwait(true);
        }
        catch (Exception)
        {
            return;
        }

        if (bitmap is not null
            && version == _loadVersion
            && string.Equals(SourceUrl, url, StringComparison.Ordinal))
        {
            Source = bitmap;
        }
        else if (bitmap is null
                 && version == _loadVersion
                 && string.Equals(SourceUrl, url, StringComparison.Ordinal))
        {
            // Обложка не загрузилась — остаётся векторная заглушка под изображением.
            Source = null;
        }
    }

    private static bool TryGetLocalGif(string url, out string path, out string cacheKey)
    {
        path = string.Empty;
        cacheKey = string.Empty;
        try
        {
            if (!Path.IsPathRooted(url)
                || !string.Equals(Path.GetExtension(url), ".gif", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(url))
            {
                return false;
            }

            var info = new FileInfo(url);
            path = info.FullName;
            cacheKey = info.FullName + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task LoadGifAsync(string url, string path, string cacheKey, int version)
    {
        GifBackgroundAnimation? animation;
        try
        {
            var lazy = GifCache.GetOrAdd(
                cacheKey,
                _ => new Lazy<GifBackgroundAnimation?>(
                    () => AppBackgroundImageLoader.TryLoadGif(path),
                    LazyThreadSafetyMode.ExecutionAndPublication));
            if (GifCache.Count > 16)
            {
                foreach (var key in GifCache.Keys.Take(4).ToList())
                {
                    if (!string.Equals(key, cacheKey, StringComparison.Ordinal))
                    {
                        GifCache.TryRemove(key, out _);
                    }
                }
            }

            animation = await Task.Run(() => lazy.Value).ConfigureAwait(true);
        }
        catch (Exception)
        {
            animation = null;
        }

        if (version != _loadVersion
            || !string.Equals(SourceUrl, url, StringComparison.Ordinal))
        {
            return;
        }

        if (animation is null || animation.Frames.Length == 0)
        {
            Source = null;
            return;
        }

        _gifAnimation = animation;
        _gifFrameIndex = 0;
        _gifElapsedMs = 0;
        _gifLastTicks = 0;
        Source = animation.Frames[0];
        UpdateGifTimer();
    }

    private void UpdateGifTimer()
    {
        if (_gifAnimation is not { IsAnimated: true } || !IsLoaded || !IsVisible)
        {
            _gifTimer?.Stop();
            _gifLastTicks = 0;
            return;
        }

        if (_gifTimer is null)
        {
            _gifTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33),
            };
            _gifTimer.Tick += GifTimer_Tick;
        }

        if (!_gifTimer.IsEnabled)
        {
            _gifLastTicks = 0;
            _gifTimer.Start();
        }
    }

    private void GifTimer_Tick(object? sender, EventArgs e)
    {
        if (_gifAnimation is not { IsAnimated: true } gif)
        {
            _gifTimer?.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_gifLastTicks == 0)
        {
            _gifLastTicks = now;
            return;
        }

        var dtMs = (now - _gifLastTicks) * 1000.0 / Stopwatch.Frequency;
        _gifLastTicks = now;
        _gifElapsedMs = (_gifElapsedMs + Math.Clamp(dtMs, 0, 250)) % gif.TotalMs;

        var elapsed = 0.0;
        var index = 0;
        for (var i = 0; i < gif.DurationsMs.Length; i++)
        {
            elapsed += Math.Max(1, gif.DurationsMs[i]);
            index = i;
            if (_gifElapsedMs < elapsed)
            {
                break;
            }
        }

        if (index != _gifFrameIndex)
        {
            _gifFrameIndex = index;
            Source = gif.Frames[index % gif.Frames.Length];
        }
    }

    private void StopGifAnimation()
    {
        _gifTimer?.Stop();
        _gifAnimation = null;
        _gifFrameIndex = 0;
        _gifElapsedMs = 0;
        _gifLastTicks = 0;
    }

    private static Task<BitmapImage?> GetOrLoadAsync(string url, string cacheKey, int decodeWidth)
    {
        if (Cache.TryGetValue(cacheKey, out var cached))
        {
            return Task.FromResult<BitmapImage?>(cached);
        }

        var task = InFlight.GetOrAdd(
            cacheKey,
            _ => LoadAndCacheAsync(url, cacheKey, decodeWidth));
        _ = task.ContinueWith(
            completed =>
            {
                if (InFlight.TryGetValue(cacheKey, out var current)
                    && ReferenceEquals(current, completed))
                {
                    InFlight.TryRemove(cacheKey, out _);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private static async Task<BitmapImage?> LoadAndCacheAsync(
        string url,
        string cacheKey,
        int decodeWidth)
    {
        try
        {
            BitmapImage? bitmap;
            if (File.Exists(url))
            {
                bitmap = await Task.Run(() => DecodeFile(url, decodeWidth)).ConfigureAwait(false);
            }
            else
            {
                var bytes = await ImageBytesCache.GetAsync(url).ConfigureAwait(false);
                if (bytes is null || bytes.Length == 0)
                {
                    return null;
                }

                bitmap = await Task.Run(() => Decode(bytes, decodeWidth)).ConfigureAwait(false);
                if (bitmap is null)
                {
                    ImageBytesCache.ReportDecodeFailure(url);
                    return null;
                }
            }

            if (bitmap is null)
            {
                return null;
            }

            Cache[cacheKey] = bitmap;
            if (Cache.Count > 1200)
            {
                foreach (var key in Cache.Keys.Take(200).ToList())
                {
                    Cache.TryRemove(key, out _);
                }
            }

            return bitmap;
        }
        catch (Exception)
        {
            // Failed/blocked image - keep the Z placeholder.
            return null;
        }
    }

    private static BitmapImage? Decode(byte[] bytes, int decodeWidth)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = Math.Max(80, decodeWidth);
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapImage? DecodeFile(string path, int decodeWidth)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = Math.Max(80, decodeWidth);
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
