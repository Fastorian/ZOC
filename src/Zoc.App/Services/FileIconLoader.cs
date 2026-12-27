using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Zoc.App.Native;

namespace Zoc.App.Services;

/// <summary>Shell file icons for the wheel hub, cached for the lifetime of the process.</summary>
public static class FileIconLoader
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var cached))
            {
                return cached;
            }
        }

        var icon = Load(path);
        lock (Gate)
        {
            if (Cache.Count > 500)
            {
                Cache.Clear();
            }

            Cache[path] = icon;
        }

        return icon;
    }

    private static ImageSource? Load(string path)
    {
        try
        {
            var info = new Win32.SHFILEINFO();
            var result = Win32.SHGetFileInfo(
                path,
                0,
                ref info,
                (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.SHFILEINFO>(),
                Win32.SHGFI_ICON | Win32.SHGFI_LARGEICON);
            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                source.Freeze();
                return source;
            }
            finally
            {
                Win32.DestroyIcon(info.hIcon);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }
}
