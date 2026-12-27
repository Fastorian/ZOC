using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Zoc.App.Services;

/// <summary>
/// Кадры видео-обложек треков. Статические превью (списки, мини-плеер, фон)
/// извлекаются по одному через общий MediaPlayer и кешируются, а активная
/// видео-обложка в полном плеере/настройках воспроизводится без звука через
/// <see cref="VideoCoverAnimator"/>.
/// </summary>
public static class TrackCoverVideoService
{
    private const int MinDimension = 64;
    private const int MaxDimension = 512;
    private const int MaxCachedFrames = 96;

    private sealed class FrameRequest
    {
        public FrameRequest(string key, string path, int maxDimension, TaskCompletionSource<BitmapSource?> completion)
        {
            Key = key;
            Path = path;
            MaxDimension = maxDimension;
            Completion = completion;
        }

        public string Key { get; }
        public string Path { get; }
        public int MaxDimension { get; }
        public TaskCompletionSource<BitmapSource?> Completion { get; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, BitmapSource> Frames = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Task<BitmapSource?>> InFlight = new(StringComparer.Ordinal);
    private static readonly Queue<FrameRequest> Pending = new();
    private static FrameExtractor? _activeExtractor;

    public static int ClampDimension(int value) => Math.Clamp(value, MinDimension, MaxDimension);

    public static string BuildKey(string path, int maxDimension)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        var ticks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0L;
        var length = info.Exists ? info.Length : 0L;
        return $"{full}|{length}|{ticks}|{ClampDimension(maxDimension)}";
    }

    public static BitmapSource? TryGetCachedFrame(string path, int maxDimension)
    {
        try
        {
            var key = BuildKey(path, maxDimension);
            lock (Gate)
            {
                return Frames.TryGetValue(key, out var frame) ? frame : null;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Возвращает первый кадр видео (кешируется и разделяется между всеми обложками).</summary>
    public static Task<BitmapSource?> GetFrameAsync(string path, int maxDimension)
    {
        string full;
        int dimension;
        string key;
        try
        {
            if (!File.Exists(path))
            {
                return Task.FromResult<BitmapSource?>(null);
            }

            full = Path.GetFullPath(path);
            dimension = ClampDimension(maxDimension);
            key = BuildKey(full, dimension);
        }
        catch
        {
            return Task.FromResult<BitmapSource?>(null);
        }

        lock (Gate)
        {
            if (Frames.TryGetValue(key, out var cached))
            {
                return Task.FromResult<BitmapSource?>(cached);
            }

            if (InFlight.TryGetValue(key, out var running))
            {
                return running;
            }
        }

        var completion = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new FrameRequest(key, full, dimension, completion);
        lock (Gate)
        {
            if (Frames.TryGetValue(key, out var cached))
            {
                return Task.FromResult<BitmapSource?>(cached);
            }

            if (InFlight.TryGetValue(key, out var running))
            {
                return running;
            }

            InFlight[key] = completion.Task;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            CompleteRequest(request, null);
            return completion.Task;
        }

        if (dispatcher.CheckAccess())
        {
            EnqueueOnUiThread(request);
        }
        else
        {
            dispatcher.BeginInvoke(new Action(() => EnqueueOnUiThread(request)));
        }

        return completion.Task;
    }

    private static void EnqueueOnUiThread(FrameRequest request)
    {
        Pending.Enqueue(request);
        PumpOnUiThread();
    }

    private static void PumpOnUiThread()
    {
        if (_activeExtractor is not null || Pending.Count == 0)
        {
            return;
        }

        var request = Pending.Dequeue();
        try
        {
            _activeExtractor = new FrameExtractor(request, OnFrameExtracted);
        }
        catch
        {
            _activeExtractor = null;
            CompleteRequest(request, null);
            PumpOnUiThread();
        }
    }

    private static void OnFrameExtracted(FrameRequest request, BitmapSource? frame)
    {
        _activeExtractor = null;
        CompleteRequest(request, frame);
        PumpOnUiThread();
    }

    private static void CompleteRequest(FrameRequest request, BitmapSource? frame)
    {
        lock (Gate)
        {
            if (frame is not null)
            {
                if (Frames.Count >= MaxCachedFrames)
                {
                    var oldest = Frames.Keys.FirstOrDefault();
                    if (oldest is not null)
                    {
                        Frames.Remove(oldest);
                    }
                }
                Frames[request.Key] = frame;
            }

            if (InFlight.TryGetValue(request.Key, out var running)
                && ReferenceEquals(running, request.Completion.Task))
            {
                InFlight.Remove(request.Key);
            }
        }

        request.Completion.TrySetResult(frame);
    }

    internal static BitmapSource? RenderFrame(MediaPlayer player, int maxDimension)
    {
        try
        {
            var sourceWidth = player.NaturalVideoWidth;
            var sourceHeight = player.NaturalVideoHeight;
            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                return null;
            }

            maxDimension = ClampDimension(maxDimension);
            var scale = Math.Min(1.0, maxDimension / (double)Math.Max(sourceWidth, sourceHeight));
            var width = Math.Max(2, (int)Math.Round(sourceWidth * scale));
            var height = Math.Max(2, (int)Math.Round(sourceHeight * scale));

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
                dc.DrawVideo(player, new Rect(0, 0, width, height));
            }

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private sealed class FrameExtractor
    {
        private readonly FrameRequest _request;
        private readonly Action<FrameRequest, BitmapSource?> _completed;
        private readonly MediaPlayer _player = new();
        private readonly DispatcherTimer _timer;
        private bool _opened;
        private bool _finished;
        private int _ticks;
        private int _openedTick = -1;

        public FrameExtractor(FrameRequest request, Action<FrameRequest, BitmapSource?> completed)
        {
            _request = request;
            _completed = completed;
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(80),
            };
            _timer.Tick += OnTick;

            _player.IsMuted = true;
            _player.Volume = 0;
            _player.ScrubbingEnabled = true;
            _player.MediaOpened += OnMediaOpened;
            _player.MediaFailed += OnMediaFailed;
            _player.MediaEnded += OnMediaEnded;

            _player.Open(new Uri(_request.Path, UriKind.Absolute));
            _timer.Start();
        }

        private void OnMediaOpened(object? sender, EventArgs e)
        {
            if (_finished)
            {
                return;
            }

            _opened = true;
            _openedTick = _ticks;
            try
            {
                _player.Play();
            }
            catch
            {
                Finish(null);
            }
        }

        private void OnMediaFailed(object? sender, ExceptionEventArgs e) => Finish(null);

        private void OnMediaEnded(object? sender, EventArgs e)
        {
            if (_finished)
            {
                return;
            }

            // Если очень короткое видео закончилось раньше первого кадра, запускаем ещё раз.
            if (_openedTick >= 0 && _ticks - _openedTick < 2)
            {
                try
                {
                    _player.Position = TimeSpan.Zero;
                    _player.Play();
                }
                catch
                {
                    // Кадр всё равно попробуем забрать по таймеру.
                }
            }
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (_finished)
            {
                return;
            }

            _ticks++;
            if (!_opened)
            {
                if (_ticks > 75)
                {
                    Finish(null);
                }
                return;
            }

            var sinceOpened = _ticks - _openedTick;
            if (sinceOpened < 2)
            {
                return;
            }

            var frame = RenderFrame(_player, _request.MaxDimension);
            if (frame is not null)
            {
                Finish(frame);
            }
            else if (sinceOpened > 12)
            {
                Finish(null);
            }
        }

        private void Finish(BitmapSource? frame)
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
            _player.MediaOpened -= OnMediaOpened;
            _player.MediaFailed -= OnMediaFailed;
            _player.MediaEnded -= OnMediaEnded;
            try
            {
                _player.Stop();
                _player.Close();
            }
            catch
            {
                // ignore
            }
            _completed(_request, frame);
        }
    }
}

/// <summary>
/// Бесшумное зацикленное воспроизведение видео-обложки: MediaPlayer рисует кадры
/// в RenderTargetBitmap, которые получает обычный Image-контрол.
/// </summary>
public sealed class VideoCoverAnimator : IDisposable
{
    private readonly MediaPlayer _player = new();
    private readonly DispatcherTimer _timer;
    private readonly int _maxDimension;
    private readonly Action<BitmapSource> _onFrame;
    private readonly Action _onFailed;
    private bool _opened;
    private bool _disposed;
    private int _ticks;
    private int _openedTick = -1;

    public VideoCoverAnimator(string path, int maxDimension, Action<BitmapSource> onFrame, Action onFailed)
    {
        _maxDimension = TrackCoverVideoService.ClampDimension(maxDimension);
        _onFrame = onFrame;
        _onFailed = onFailed;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _timer.Tick += OnTick;

        _player.IsMuted = true;
        _player.Volume = 0;
        _player.ScrubbingEnabled = false;
        _player.MediaOpened += OnMediaOpened;
        _player.MediaFailed += OnMediaFailed;
        _player.MediaEnded += OnMediaEnded;
        _timer.Start();
        try
        {
            _player.Open(new Uri(path, UriKind.Absolute));
        }
        catch
        {
            // Ошибку отдаём асинхронно, чтобы вызывающий код успел сохранить ссылку на аниматор.
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(Fail));
        }
    }

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_player.NaturalVideoWidth <= 0 || _player.NaturalVideoHeight <= 0)
        {
            Fail();
            return;
        }

        _opened = true;
        _openedTick = _ticks;
        try
        {
            _player.Play();
        }
        catch
        {
            Fail();
        }
    }

    private void OnMediaFailed(object? sender, ExceptionEventArgs e) => Fail();

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _player.Position = TimeSpan.Zero;
            _player.Play();
        }
        catch
        {
            Fail();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ticks++;
        if (!_opened)
        {
            if (_ticks > 180)
            {
                Fail();
            }
            return;
        }

        // Даём MediaPlayer декодировать первые кадры после открытия.
        if (_ticks - _openedTick < 2)
        {
            return;
        }

        var frame = TrackCoverVideoService.RenderFrame(_player, _maxDimension);
        if (frame is null)
        {
            return;
        }

        try
        {
            _onFrame(frame);
        }
        catch
        {
            Fail();
        }
    }

    private void Fail()
    {
        if (_disposed)
        {
            return;
        }

        Dispose();
        _onFailed();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _player.MediaOpened -= OnMediaOpened;
        _player.MediaFailed -= OnMediaFailed;
        _player.MediaEnded -= OnMediaEnded;
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch
        {
            // ignore
        }
    }
}
