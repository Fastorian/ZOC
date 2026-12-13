using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Zoc.App.Services;

/// <summary>
/// Рабочая область монитора в DIP-координатах WPF. Учитывает панель задач
/// и её автоскрытие: если панель скрывается, окно может занять весь монитор.
/// </summary>
public static class WindowBoundsService
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint AbmGetState = 4;
    private const uint AbsAutoHide = 1;

    public static Rect GetWorkArea(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return SystemParameters.WorkArea;
            }

            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            {
                return SystemParameters.WorkArea;
            }

            var rect = IsTaskbarAutoHide() ? info.Monitor : info.Work;
            var source = HwndSource.FromHwnd(hwnd);
            var matrix = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeft = matrix.Transform(new Point(rect.Left, rect.Top));
            var bottomRight = matrix.Transform(new Point(rect.Right, rect.Bottom));
            return new Rect(topLeft, bottomRight);
        }
        catch (Exception)
        {
            return SystemParameters.WorkArea;
        }
    }

    private static bool IsTaskbarAutoHide()
    {
        try
        {
            var data = new AppBarData { Size = (uint)Marshal.SizeOf<AppBarData>() };
            var state = SHAppBarMessage(AbmGetState, ref data).ToInt64();
            return (state & AbsAutoHide) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint CallbackMessage;
        public uint Edge;
        public NativeRect Rect;
        public IntPtr Param;
    }
}
