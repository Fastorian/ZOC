using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zoc.App.Services;

/// <summary>
/// Достаёт несколько выразительных цветов из обложки текущего трека.
/// Нужен для живых флюидов и других эффектов фона полного плеера.
/// </summary>
public static class CoverPaletteService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, IReadOnlyList<Color>> Cache = new();

    public static async Task<IReadOnlyList<Color>> GetPaletteAsync(
        string? url,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Array.Empty<Color>();
        }

        if (Cache.TryGetValue(url, out var cached))
        {
            return cached;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var bytes = await Http.GetByteArrayAsync(url, timeout.Token).ConfigureAwait(false);
            var palette = await Task.Run(() => Extract(bytes), timeout.Token).ConfigureAwait(false);
            if (palette.Count >= 3)
            {
                Cache[url] = palette;
                return palette;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Цвета обложки не критичны — используем акцент темы.
        }

        return Array.Empty<Color>();
    }

    private static IReadOnlyList<Color> Extract(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0)
        {
            return Array.Empty<Color>();
        }

        var frame = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        frame.Freeze();
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return Array.Empty<Color>();
        }

        var stride = width * 4;
        var pixels = new byte[stride * height];
        frame.CopyPixels(pixels, stride, 0);
        var step = Math.Max(1, Math.Max(width, height) / 120);
        var buckets = new Dictionary<int, (int Count, long R, long G, long B)>();

        for (var y = 0; y < height; y += step)
        {
            for (var x = 0; x < width; x += step)
            {
                var index = y * stride + x * 4;
                var b = pixels[index];
                var g = pixels[index + 1];
                var r = pixels[index + 2];
                var a = pixels[index + 3];
                if (a < 140)
                {
                    continue;
                }

                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                var saturation = max <= 0 ? 0 : (max - min) / (double)max;
                if (max < 42 || max > 246 || saturation < 0.28)
                {
                    continue;
                }

                var key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                if (buckets.TryGetValue(key, out var bucket))
                {
                    buckets[key] = (bucket.Count + 1, bucket.R + r, bucket.G + g, bucket.B + b);
                }
                else
                {
                    buckets[key] = (1, r, g, b);
                }
            }
        }

        var chosen = new List<Color>();
        foreach (var bucket in buckets.Values.OrderByDescending(item => item.Count))
        {
            var color = Color.FromRgb(
                (byte)(bucket.R / bucket.Count),
                (byte)(bucket.G / bucket.Count),
                (byte)(bucket.B / bucket.Count));
            if (chosen.Any(existing => Distance(existing, color) < 58))
            {
                continue;
            }

            chosen.Add(color);
            if (chosen.Count >= 5)
            {
                break;
            }
        }

        return chosen;
    }

    public static IReadOnlyList<Color> FallbackPalette()
    {
        var accent = Color.FromRgb(226, 92, 92);
        if (Application.Current?.TryFindResource("AccentBrush") is SolidColorBrush brush)
        {
            accent = brush.Color;
        }

        return new[]
        {
            accent,
            Shift(accent, 0.055, 1.18, 1.06),
            Shift(accent, 0.48, 1.05, 1.14),
            Shift(accent, 0.16, 0.85, 0.92),
            Shift(accent, 0.72, 0.95, 1.05),
        };
    }

    private static double Distance(Color a, Color b)
    {
        var dr = a.R - b.R;
        var dg = a.G - b.G;
        var db = a.B - b.B;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    private static Color Shift(Color color, double hueDelta, double saturationScale, double brightnessScale)
    {
        var (h, s, v) = ToHsv(color);
        h = (h + hueDelta) % 1.0;
        s = Math.Clamp(s * saturationScale, 0.15, 1);
        v = Math.Clamp(v * brightnessScale, 0.18, 1);
        return FromHsv(h, s, v);
    }

    private static (double H, double S, double V) ToHsv(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var h = 0.0;
        if (delta > 0.0001)
        {
            if (Math.Abs(max - r) < 0.0001)
            {
                h = ((g - b) / delta) % 6;
            }
            else if (Math.Abs(max - g) < 0.0001)
            {
                h = (b - r) / delta + 2;
            }
            else
            {
                h = (r - g) / delta + 4;
            }

            h /= 6;
            if (h < 0)
            {
                h += 1;
            }
        }

        return (h, max <= 0.0001 ? 0 : delta / max, max);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        var i = (int)Math.Floor(h * 6);
        var f = h * 6 - i;
        var p = v * (1 - s);
        var q = v * (1 - f * s);
        var t = v * (1 - (1 - f) * s);
        var (r, g, b) = (i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        return Color.FromRgb(
            (byte)Math.Clamp(r * 255, 0, 255),
            (byte)Math.Clamp(g * 255, 0, 255),
            (byte)Math.Clamp(b * 255, 0, 255));
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36");
        return client;
    }
}
