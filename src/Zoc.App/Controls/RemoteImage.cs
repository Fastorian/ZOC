using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Zoc.App.Controls;

/// <summary>
/// Обложки и аватарки загружаются в фоне, а не на UI-потоке.
/// Это убирает рывки при первой загрузке списков.
/// </summary>
public sealed class RemoteImage : Image
{
    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(
        nameof(SourceUrl),
        typeof(string),
        typeof(RemoteImage),
        new FrameworkPropertyMetadata(null, OnSourceUrlChanged));

    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim Gate = new(6, 6);
    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new();
    private static readonly ConcurrentDictionary<string, long> Failures = new();

    private CancellationTokenSource? _cts;
    private string? _loadingUrl;

    public int DecodePixelWidth { get; set; } = 128;

    public RemoteImage()
    {
        Loaded += (_, _) =>
        {
            if (Source is null && !string.IsNullOrWhiteSpace(SourceUrl))
            {
                StartLoad(SourceUrl);
            }
        };
        Unloaded += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _loadingUrl = null;
        };
    }

    public string? SourceUrl
    {
        get => (string?)GetValue(SourceUrlProperty);
        set => SetValue(SourceUrlProperty, value);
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
        if (string.IsNullOrWhiteSpace(url))
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            Source = null;
            _loadingUrl = null;
            return;
        }

        var decodeWidth = Math.Max(80, DecodePixelWidth);
        var cacheKey = url + "|" + decodeWidth;
        if (Cache.TryGetValue(cacheKey, out var cached))
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            Source = cached;
            _loadingUrl = null;
            return;
        }

        if (_cts is not null
            && !_cts.IsCancellationRequested
            && string.Equals(_loadingUrl, url, StringComparison.Ordinal))
        {
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        Source = null;
        _loadingUrl = url;
        _cts = new CancellationTokenSource();
        _ = LoadAsync(url, cacheKey, decodeWidth, _cts.Token);
    }

    private async Task LoadAsync(
        string url,
        string cacheKey,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        if (Failures.TryGetValue(url, out var failedAt)
            && Environment.TickCount64 - failedAt < 300_000)
        {
            return;
        }

        try
        {
            BitmapImage? bitmap;
            if (File.Exists(url))
            {
                bitmap = await Task.Run(() => DecodeFile(url, decodeWidth), cancellationToken);
            }
            else
            {
                await Gate.WaitAsync(cancellationToken);
                byte[] bytes;
                try
                {
                    bytes = await Http.GetByteArrayAsync(url, cancellationToken);
                }
                finally
                {
                    Gate.Release();
                }

                bitmap = await Task.Run(() => Decode(bytes, decodeWidth), cancellationToken);
            }
            if (bitmap is null || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Cache[cacheKey] = bitmap;
            if (Cache.Count > 800)
            {
                foreach (var key in Cache.Keys.Take(150).ToList())
                {
                    Cache.TryRemove(key, out _);
                }
            }

            Failures.TryRemove(url, out _);
            if (string.Equals(SourceUrl, url, StringComparison.Ordinal)
                && !cancellationToken.IsCancellationRequested)
            {
                Source = bitmap;
            }
        }
        catch (OperationCanceledException)
        {
            // Карточка переиспользована или окно закрыто.
        }
        catch (Exception)
        {
            Failures[url] = Environment.TickCount64;
            if (Failures.Count > 2000)
            {
                Failures.Clear();
            }
            // Failed/blocked image - keep the Z placeholder.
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

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36");
        return client;
    }
}
