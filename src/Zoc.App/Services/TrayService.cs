using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Zoc.App.Services;

public enum TrayBalloonIcon
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// Иконка в системном трее на чистом Win32 (Shell_NotifyIcon).
/// WinForms не используется, чтобы не тянуть в сборку ~23 МБ зависимостей.
/// </summary>
public sealed class TrayService : IDisposable
{
    private const int CallbackMessage = 0x8000 + 0x21;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;
    private const uint NiifWarning = 0x00000002;
    private const uint NiifError = 0x00000003;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource? _source;
    private readonly uint _taskbarCreated;
    private readonly uint _id = 1;
    private IntPtr _icon;
    private bool _ownsIcon;
    private bool _added;
    private bool _disposed;

    public TrayService()
    {
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");

        try
        {
            var parameters = new HwndSourceParameters("ZOC.Tray")
            {
                ParentWindow = HwndMessage,
                WindowStyle = 0,
                ExtendedWindowStyle = 0,
                Width = 0,
                Height = 0,
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);
        }
        catch (Exception)
        {
            _source = null;
            return;
        }

        _icon = LoadApplicationIcon();
        AddIcon();
    }

    public event Action? ShowRequested;
    public event Action? PopupRequested;
    public event Action? AppsRequested;

    public void ShowBalloon(string title, string text, TrayBalloonIcon icon = TrayBalloonIcon.Info)
    {
        if (_disposed || _source is null || !_added)
        {
            return;
        }

        try
        {
            var data = CreateData();
            data.uFlags = NifInfo;
            data.szInfoTitle = title ?? string.Empty;
            data.szInfo = text ?? string.Empty;
            data.dwInfoFlags = icon switch
            {
                TrayBalloonIcon.Warning => NiifWarning,
                TrayBalloonIcon.Error => NiifError,
                _ => NiifInfo,
            };
            data.uTimeoutOrVersion = 4000;
            Shell_NotifyIcon(NimModify, ref data);
        }
        catch (Exception)
        {
            // Уведомления могут быть отключены системой.
        }
    }

    private void AddIcon()
    {
        if (_source is null)
        {
            return;
        }

        var data = CreateData();
        data.uFlags = NifMessage | NifIcon | NifTip;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _icon;
        data.szTip = "ZOC — доступ в интернет";
        _added = Shell_NotifyIcon(NimAdd, ref data);
    }

    private NotifyIconData CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _source?.Handle ?? IntPtr.Zero,
        uID = _id,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed)
        {
            return IntPtr.Zero;
        }

        if ((uint)msg == _taskbarCreated)
        {
            // Проводник перезапустился — возвращаем иконку.
            AddIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != CallbackMessage)
        {
            return IntPtr.Zero;
        }

        var mouseMessage = (int)(lParam.ToInt64() & 0xFFFF);
        switch (mouseMessage)
        {
            case WmLButtonUp:
                PopupRequested?.Invoke();
                handled = true;
                break;
            case WmLButtonDblClk:
                ShowRequested?.Invoke();
                handled = true;
                break;
            case WmRButtonUp:
                AppsRequested?.Invoke();
                handled = true;
                break;
        }

        return IntPtr.Zero;
    }

    private IntPtr LoadApplicationIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path)
                && ExtractIconEx(path, 0, out var large, out var small, 1) > 0)
            {
                if (large != IntPtr.Zero)
                {
                    if (small != IntPtr.Zero)
                    {
                        DestroyIcon(small);
                    }

                    _ownsIcon = true;
                    return large;
                }

                if (small != IntPtr.Zero)
                {
                    _ownsIcon = true;
                    return small;
                }
            }
        }
        catch (Exception)
        {
            // Ниже используем системную иконку.
        }

        return LoadIcon(IntPtr.Zero, (IntPtr)32512);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_source is not null)
            {
                if (_added)
                {
                    var data = CreateData();
                    Shell_NotifyIcon(NimDelete, ref data);
                    _added = false;
                }

                _source.RemoveHook(WndProc);
                _source.Dispose();
            }

            if (_ownsIcon && _icon != IntPtr.Zero)
            {
                DestroyIcon(_icon);
            }
        }
        catch (Exception)
        {
            // Иконка уже удалена.
        }
        finally
        {
            _icon = IntPtr.Zero;
            _ownsIcon = false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
}
