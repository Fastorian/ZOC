using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        // Видео-обложка не является изображением: не читаем большой файл целиком,
        // для палитры просто используем штатный фолбэк.
        if (File.Exists(url) && Zoc.Core.TrackCoverFiles.IsVideo(url))
        {
            return Array.Empty<Color>();
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // Локальная пользовательская обложка читается с диска; для сетевых
            // обложек берём байты из общего кэша, чтобы не скачивать повторно.
            byte[]? bytes;
            if (File.Exists(url))
            {
                bytes = await File.ReadAllBytesAsync(url, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                bytes = await ImageBytesCache.GetAsync(url, timeout.Token).ConfigureAwait(false);
            }

            if (bytes is null || bytes.Length == 0)
            {
                return Array.Empty<Color>();
            }

            var palette = await Task.Run(() => Extract(bytes), timeout.Token).ConfigureAwait(false);
            if (palette.Count >= 3)
            {
                Cache[url] = palette;
                if (Cache.Count > 600)
                {
                    foreach (var key in Cache.Keys.Take(100).ToList())
                    {
                        Cache.TryRemove(key, out _);
                    }
                }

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
        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        // Для выборки доминирующих цветов полное разрешение не нужно:
        // уменьшаем декодирование, чтобы не нагружать CPU на каждом треке.
        source.DecodePixelWidth = 256;
        source.StreamSource = stream;
        source.EndInit();
        source.Freeze();
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0)
        {
            return Array.Empty<Color>();
        }

        var frame = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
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

                // Учитываем все цвета обложки, включая тёмные и нейтральные:
                // чёрно-белая или тёмная обложка не должна подменяться
                // разноцветным «резервным» набором.
                var key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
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

        var candidates = new List<(int Count, double Weight, Color Color)>(buckets.Count);
        foreach (var bucket in buckets.Values)
        {
            var color = Color.FromRgb(
                (byte)(bucket.R / bucket.Count),
                (byte)(bucket.G / bucket.Count),
                (byte)(bucket.B / bucket.Count));
            var (_, saturation, _) = ToHsv(color);
            // Насыщенные цвета чуть весомее равных по площади серых —
            // так цветной акцент обложки остаётся акцентом.
            var weight = bucket.Count * (1.0 + 0.85 * saturation);
            candidates.Add((bucket.Count, weight, color));
        }

        var chosen = new List<Color>();
        foreach (var candidate in candidates.OrderByDescending(item => item.Weight))
        {
            if (chosen.Any(existing => Distance(existing, candidate.Color) < 34))
            {
                continue;
            }

            chosen.Add(candidate.Color);
            if (chosen.Count >= 5)
            {
                break;
            }
        }

        if (chosen.Count == 0)
        {
            return Array.Empty<Color>();
        }

        // Однотонной обложке добавляем оттенки того же тона (без смены цвета).
        var baseColor = chosen[0];
        var (baseH, baseS, baseV) = ToHsv(baseColor);
        var attempt = 0;
        while (chosen.Count < 3 && attempt < 8)
        {
            attempt++;
            var lighten = chosen.Count % 2 == 1;
            var value = Math.Clamp(lighten ? baseV + 0.16 * attempt : baseV - 0.14 * attempt, 0.04, 0.98);
            var saturation = Math.Clamp(baseS * (lighten ? 0.88 : 0.78), 0.0, 1.0);
            var variant = FromHsv(baseH, saturation, value);
            if (chosen.All(existing => Distance(existing, variant) >= 8))
            {
                chosen.Add(variant);
            }
        }

        while (chosen.Count < 3)
        {
            var v = Math.Clamp(baseV + (chosen.Count == 1 ? 0.08 : -0.08), 0.04, 0.98);
            chosen.Add(FromHsv(baseH, baseS, v));
        }

        return chosen;
    }

    /// <summary>
    /// Акцент для классического прогресс-бара: берём самый выразительный цвет обложки
    /// и слегка поднимаем яркость/насыщенность, чтобы полоса не сливалась с фоном.
    /// </summary>
    public static Brush CreateProgressAccentBrush(IReadOnlyList<Color> palette)
    {
        var colors = palette.Count > 0 ? palette : FallbackPalette();
        var hasChromatic = false;
        foreach (var candidate in colors)
        {
            var (_, candidateSaturation, candidateValue) = ToHsv(candidate);
            if (candidateSaturation >= 0.18 && candidateValue >= 0.18)
            {
                hasChromatic = true;
                break;
            }
        }

        if (!hasChromatic)
        {
            // Чёрно-белая / нейтральная обложка: серебристый акцент без
            // принудительного окрашивания в красный или другие цвета.
            var maxValue = 0.0;
            foreach (var candidate in colors)
            {
                var (_, _, value) = ToHsv(candidate);
                maxValue = Math.Max(maxValue, value);
            }

            var silver = FromHsv(0, 0, Math.Clamp(maxValue * 1.02, 0.72, 0.92));
            var neutralBrush = new SolidColorBrush(silver);
            neutralBrush.Freeze();
            return neutralBrush;
        }

        var source = colors[0];
        var bestScore = -1.0;
        foreach (var candidate in colors)
        {
            var (_, candidateSaturation, candidateValue) = ToHsv(candidate);
            var score = candidateSaturation * candidateValue;
            if (candidateSaturation >= 0.24 && candidateValue >= 0.28)
            {
                source = candidate;
                break;
            }

            if (score > bestScore)
            {
                bestScore = score;
                source = candidate;
            }
        }

        var (h, s, v) = ToHsv(source);
        s = Math.Clamp(s * 1.06, 0.24, 1.0);
        v = Math.Clamp(v * 1.12 + 0.06, 0.58, 1.0);
        var bright = FromHsv(h, s, v);
        var color = Color.FromRgb(
            (byte)Math.Clamp(bright.R * 0.95 + 255 * 0.05, 0, 255),
            (byte)Math.Clamp(bright.G * 0.95 + 255 * 0.05, 0, 255),
            (byte)Math.Clamp(bright.B * 0.95 + 255 * 0.05, 0, 255));
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Палитра значка ZOC (тёмный графит, белые точки и серые полутона).
    /// Используется для треков без обложки: акцент и фон берутся с иконки
    /// программы. Если у трека есть пользовательская обложка (фото или GIF),
    /// цвета извлекаются уже из неё, а не из этого набора.
    /// </summary>
    public static IReadOnlyList<Color> FallbackPalette()
    {
        return new[]
        {
            Color.FromRgb(0x12, 0x12, 0x14),
            Color.FromRgb(0xFE, 0xFE, 0xFE),
            Color.FromRgb(0x33, 0x33, 0x33),
            Color.FromRgb(0x4A, 0x4A, 0x4B),
            Color.FromRgb(0x79, 0x79, 0x79),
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

}
