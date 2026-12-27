using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zoc.App.Services;

/// <summary>Иконки исполняемых файлов с кешем. Используется в таблице процессов.</summary>
public static class ProcessIconService
{
    private static readonly ConcurrentDictionary<string, ImageSource> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static ImageSource? _fallback;

    public static ImageSource Fallback => _fallback ??= CreateFallback();

    public static ImageSource Get(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Fallback;
        }

        var icon = Cache.GetOrAdd(path, LoadIcon);
        if (Cache.Count > 500)
        {
            Cache.Clear();
        }

        return icon;
    }

    private static ImageSource LoadIcon(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return Fallback;
            }

            if (ExtractIconEx(path, 0, out var large, out var small, 1) == 0)
            {
                return Fallback;
            }

            var handle = large != IntPtr.Zero ? large : small;
            if (handle == IntPtr.Zero)
            {
                return Fallback;
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                if (large != IntPtr.Zero)
                {
                    DestroyIcon(large);
                }

                if (small != IntPtr.Zero)
                {
                    DestroyIcon(small);
                }
            }
        }
        catch (Exception)
        {
            return Fallback;
        }
    }

    private static ImageSource CreateFallback()
    {
        try
        {
            var handle = LoadIcon(IntPtr.Zero, (IntPtr)32512);
            if (handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("Нет системной иконки.");
            }

            var source = Imaging.CreateBitmapSourceFromHIcon(
                handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception)
        {
            // Пустая иконка: Image просто ничего не покажет.
            var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            empty.Freeze();
            return empty;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string file,
        int iconIndex,
        out IntPtr largeIcon,
        out IntPtr smallIcon,
        uint iconCount);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
