using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Zoc.App.Services;

public sealed class GifBackgroundAnimation
{
    public GifBackgroundAnimation(BitmapSource[] frames, int[] durationsMs)
    {
        Frames = frames;
        DurationsMs = durationsMs;
        TotalMs = Math.Max(1, durationsMs.Sum());
    }

    public BitmapSource[] Frames { get; }
    public int[] DurationsMs { get; }
    public int TotalMs { get; }
    public bool IsAnimated => Frames.Length > 1;
}

/// <summary>
/// Загрузка пользовательских фонов: PNG, JPG, JPEG, WEBP и GIF.
/// WPF декодирует PNG/JPG/GIF, для WEBP используется ImageSharp.
/// </summary>
public static class AppBackgroundImageLoader
{
    public const long MaxFileSizeBytes = 80L * 1024 * 1024;
    public const string FileDialogFilter =
        "Изображения (*.png;*.jpg;*.jpeg;*.webp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.gif|Все файлы (*.*)|*.*";

    private static readonly string[] SupportedExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif"];

    public static bool IsSupported(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        return SupportedExtensions.Any(item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsGif(string? path) =>
        string.Equals(Path.GetExtension(path ?? string.Empty), ".gif", StringComparison.OrdinalIgnoreCase);

    public static BitmapSource LoadThumbnail(string path, int maxWidth = 320)
    {
        // Для GIF-превью достаточно первого кадра в уменьшенном размере:
        // не декодируем все кадры ради миниатюры в настройках.
        return LoadStatic(path, maxWidth);
    }

    public static BitmapSource LoadStatic(string path, int maxWidth)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Файл фона не найден.", path);
        }

        return string.Equals(Path.GetExtension(path), ".webp", StringComparison.OrdinalIgnoreCase)
            ? LoadWebp(path, maxWidth)
            : LoadWpf(path, maxWidth);
    }

    /// <summary>
    /// Декодирует GIF целиком в готовые кадры: SkiaSharp отдаёт «дельта»-кадры
    /// с прозрачностью и собственным прямоугольником, поэтому вручную применяем
    /// наложение и Disposal-методы (Keep / RestoreBackground / RestorePrevious).
    /// WPF-декодер GIF так не умеет и рисует обрывки кадров — отсюда были
    /// «битые» блоки вместо картинки.
    /// </summary>
    public static GifBackgroundAnimation? TryLoadGif(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.FrameCount <= 0)
            {
                return LoadGifStaticFallback(path);
            }

            var animation = DecodeGifFrames(codec);
            return animation ?? LoadGifStaticFallback(path);
        }
        catch (Exception)
        {
            return LoadGifStaticFallback(path);
        }
    }

    private const int MaxGifDimension = 1280;
    private const int MaxGifFrames = 120;
    private const long MaxGifMemoryBytes = 192L * 1024 * 1024;

    private static GifBackgroundAnimation? DecodeGifFrames(SKCodec codec)
    {
        var sourceInfo = codec.Info;
        var srcW = sourceInfo.Width;
        var srcH = sourceInfo.Height;
        if (srcW <= 0 || srcH <= 0)
        {
            return null;
        }

        var frameInfos = codec.FrameInfo;
        var total = Math.Min(codec.FrameCount, frameInfos.Length);
        if (total <= 0)
        {
            return null;
        }

        var scale = Math.Min(1.0, MaxGifDimension / (double)Math.Max(srcW, srcH));
        var outW = Math.Max(1, (int)Math.Round(srcW * scale));
        var outH = Math.Max(1, (int)Math.Round(srcH * scale));

        // Ограничиваем число кадров по памяти: большие длинные GIF не должны
        // съедать сотни мегабайт. Кадры берём равномерно, длительности
        // пропущенных кадров суммируем в предыдущий сохранённый.
        var frameBytes = Math.Max(1L, (long)outW * outH * 4);
        var maxByMemory = (int)Math.Clamp(MaxGifMemoryBytes / frameBytes, 1, MaxGifFrames);
        var maxFrames = Math.Min(MaxGifFrames, maxByMemory);
        var step = Math.Max(1, (int)Math.Ceiling(total / (double)maxFrames));

        var frameDurations = new int[total];
        var frameEnds = new long[total];
        long totalMs = 0;
        for (var i = 0; i < total; i++)
        {
            var duration = frameInfos[i].Duration;
            var ms = duration <= 0 ? 100 : Math.Clamp(duration, 20, 60000);
            frameDurations[i] = ms;
            totalMs += ms;
            frameEnds[i] = totalMs;
        }

        var sampleIndices = new List<int>();
        for (var i = 0; i < total; i += step)
        {
            sampleIndices.Add(i);
        }

        if (sampleIndices.Count == 0)
        {
            return null;
        }

        var info = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvasBitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(canvasBitmap);
        using var raw = new SKBitmap(info);
        canvas.Clear(SKColors.Transparent);

        var frames = new List<BitmapSource>(sampleIndices.Count);
        var durations = new List<int>(sampleIndices.Count);
        SKBitmap? previousCanvas = null;
        var samplePos = 0;
        var nextSample = sampleIndices[0];

        try
        {
            for (var i = 0; i < total; i++)
            {
                var frameInfo = frameInfos[i];
                if (i > 0)
                {
                    var previousInfo = frameInfos[i - 1];
                    if (previousInfo.DisposalMethod == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
                    {
                        var rect = new SKRect(
                            previousInfo.FrameRect.Left,
                            previousInfo.FrameRect.Top,
                            previousInfo.FrameRect.Right,
                            previousInfo.FrameRect.Bottom);
                        using var clearPaint = new SKPaint
                        {
                            BlendMode = SKBlendMode.Src,
                            Color = SKColors.Transparent,
                        };
                        canvas.DrawRect(rect, clearPaint);
                    }
                    else if (previousInfo.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious
                             && previousCanvas is not null)
                    {
                        canvas.Clear(SKColors.Transparent);
                        canvas.DrawBitmap(previousCanvas, 0, 0);
                    }
                }

                if (frameInfo.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
                {
                    previousCanvas?.Dispose();
                    previousCanvas = canvasBitmap.Copy();
                }

                var result = codec.GetPixels(
                    info,
                    raw.GetPixels(),
                    new SKCodecOptions(i, frameInfo.RequiredFrame));
                if (result is SKCodecResult.Success or SKCodecResult.IncompleteInput)
                {
                    var blend = frameInfo.Blend == SKCodecAnimationBlend.Src
                        ? SKBlendMode.Src
                        : SKBlendMode.SrcOver;
                    var frameRect = new SKRect(
                        frameInfo.FrameRect.Left,
                        frameInfo.FrameRect.Top,
                        frameInfo.FrameRect.Right,
                        frameInfo.FrameRect.Bottom);
                    canvas.Save();
                    canvas.ClipRect(frameRect);
                    using (var paint = new SKPaint { BlendMode = blend })
                    {
                        canvas.DrawBitmap(raw, 0, 0, paint);
                    }

                    canvas.Restore();
                }

                if (i == nextSample)
                {
                    var startMs = frameEnds[i] - frameDurations[i];
                    var nextStartMs = samplePos + 1 < sampleIndices.Count
                        ? frameEnds[sampleIndices[samplePos + 1]] - frameDurations[sampleIndices[samplePos + 1]]
                        : totalMs;
                    var duration = (int)Math.Clamp(nextStartMs - startMs, 20, 60000);
                    var bitmap = SnapshotGifFrame(canvasBitmap, outW, outH);
                    if (bitmap is not null)
                    {
                        frames.Add(bitmap);
                        durations.Add(duration);
                    }

                    samplePos++;
                    nextSample = samplePos < sampleIndices.Count
                        ? sampleIndices[samplePos]
                        : -1;
                }
            }
        }
        finally
        {
            previousCanvas?.Dispose();
        }

        return frames.Count == 0
            ? null
            : new GifBackgroundAnimation(frames.ToArray(), durations.ToArray());
    }

    private static BitmapSource? SnapshotGifFrame(SKBitmap canvasBitmap, int outW, int outH)
    {
        SKBitmap? scaled = null;
        try
        {
            var output = canvasBitmap;
            if (canvasBitmap.Width != outW || canvasBitmap.Height != outH)
            {
                scaled = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
                using var scaleCanvas = new SKCanvas(scaled);
                scaleCanvas.Clear(SKColors.Transparent);
                using var image = SKImage.FromBitmap(canvasBitmap);
                scaleCanvas.DrawImage(
                    image,
                    new SKRect(0, 0, canvasBitmap.Width, canvasBitmap.Height),
                    new SKRect(0, 0, outW, outH),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                output = scaled;
            }

            var stride = outW * 4;
            var pixels = new byte[stride * outH];
            var pointer = output.GetPixels();
            if (pointer == IntPtr.Zero)
            {
                return null;
            }

            Marshal.Copy(pointer, pixels, 0, pixels.Length);
            var bitmap = BitmapSource.Create(
                outW,
                outH,
                96,
                96,
                PixelFormats.Pbgra32,
                null,
                pixels,
                stride);
            bitmap.Freeze();
            return bitmap;
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    private static GifBackgroundAnimation? LoadGifStaticFallback(string path)
    {
        try
        {
            var frame = LoadStatic(path, MaxGifDimension);
            return new GifBackgroundAnimation(new[] { frame }, new[] { 100 });
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapSource LoadWpf(string path, int maxWidth)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (maxWidth > 0)
        {
            bitmap.DecodePixelWidth = maxWidth;
        }

        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource LoadWebp(string path, int maxWidth)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidOperationException("Не удалось открыть WEBP-изображение.");
        var info = new SKImageInfo(
            codec.Info.Width,
            codec.Info.Height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new InvalidOperationException("Не удалось декодировать WEBP-изображение.");
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Не удалось подготовить WEBP-изображение.");
        using var png = new MemoryStream(data.ToArray());
        var wpf = new BitmapImage();
        wpf.BeginInit();
        wpf.CacheOption = BitmapCacheOption.OnLoad;
        wpf.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (maxWidth > 0)
        {
            wpf.DecodePixelWidth = maxWidth;
        }

        wpf.StreamSource = png;
        wpf.EndInit();
        wpf.Freeze();
        return wpf;
    }
}
