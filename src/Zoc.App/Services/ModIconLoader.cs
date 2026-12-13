using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zoc.App.Services;

/// <summary>Ленивая загрузка миниатюр модов с кешем на время сеанса.</summary>
public static class ModIconLoader
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentQueue<string> CacheOrder = new();
    private static readonly SemaphoreSlim Gate = new(6);
    private const int MaxCacheEntries = 512;

    public static async Task<ImageSource?> LoadAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (Cache.TryGetValue(url, out var cached))
        {
            return cached;
        }

        if (File.Exists(url))
        {
            var local = LoadBitmap(File.ReadAllBytes(url));
            Store(url, local);
            return local;
        }

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Cache.TryGetValue(url, out cached))
            {
                return cached;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (url.Contains("nexusmods.com", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Referrer = new Uri("https://www.nexusmods.com/");
            }

            using var response = await Http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

            var bitmap = LoadBitmap(bytes);
            Store(url, bitmap);
            return bitmap;
        }
        catch (Exception)
        {
            Store(url, null);
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void Store(string url, ImageSource? image)
    {
        if (Cache.TryAdd(url, image))
        {
            CacheOrder.Enqueue(url);
        }
        else
        {
            Cache[url] = image;
        }

        while (Cache.Count > MaxCacheEntries && CacheOrder.TryDequeue(out var oldest))
        {
            Cache.TryRemove(oldest, out _);
        }
    }

    private static ImageSource? LoadBitmap(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            // Иконки в интерфейсе показываются в квадрате ~46 px;
            // декодирование в полном размере зря держит память.
            bitmap.DecodePixelWidth = 64;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0");
        return client;
    }
}
