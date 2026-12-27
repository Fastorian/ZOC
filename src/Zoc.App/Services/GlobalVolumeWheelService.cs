using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Zoc.App.Services;

/// <summary>
/// Глобальный перехват зажатой кнопки мыши и колеса. Хук работает в отдельном
/// потоке с собственным message loop, чтобы отрисовка UI не задерживала мышь.
/// </summary>
public sealed class GlobalVolumeWheelService : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmMouseWheel = 0x020A;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDoubleClick = 0x0203;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmRButtonDoubleClick = 0x0206;
    private const int WmMButtonDown = 0x0207;
    private const int WmMButtonUp = 0x0208;
    private const int WmMButtonDoubleClick = 0x0209;
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;
    private const int WmXButtonDoubleClick = 0x020D;
    private const int XButton1 = 1;
    private const int XButton2 = 2;
    private const uint WmQuit = 0x0012;

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public int PointX;
        public int PointY;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PointX;
        public int PointY;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook,
        LowLevelMouseProc lpfn,
        IntPtr hMod,
        uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private readonly LowLevelMouseProc _proc;
    private readonly Action<int> _onVolumeStep;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _sync = new();
    private Thread? _thread;
    private volatile string _button;
    private volatile bool _buttonDown;
    private volatile bool _installed;
    private bool _disposed;
    private uint _threadId;
    private IntPtr _hook;

    public GlobalVolumeWheelService(string? button, Action<int> onVolumeStep)
    {
        _button = Normalize(button);
        _onVolumeStep = onVolumeStep;
        _proc = HookCallback;
        // Если громкость колесом мыши отключена, низкоуровневый хук не ставим:
        // иначе он получал бы каждое движение мыши во всей системе.
        if (_button != "None")
        {
            StartHookThread();
        }
    }

    public bool Installed => _installed;

    public void SetButton(string? button)
    {
        var normalized = Normalize(button);
        if (string.Equals(_button, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _button = normalized;
        _buttonDown = false;
        if (_disposed)
        {
            return;
        }

        if (normalized == "None")
        {
            StopHookThread();
        }
        else
        {
            StartHookThread();
        }
    }

    private void StartHookThread()
    {
        lock (_sync)
        {
            if (_disposed || _thread is not null)
            {
                return;
            }

            _ready.Reset();
            _threadId = 0;
            _thread = new Thread(HookThread)
            {
                IsBackground = true,
                Name = "ZOC volume wheel hook",
                Priority = ThreadPriority.Normal,
            };
            _thread.Start();
        }

        _ready.Wait(300);
    }

    private void StopHookThread()
    {
        Thread? thread;
        lock (_sync)
        {
            thread = _thread;
            if (thread is null)
            {
                return;
            }

            _thread = null;
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            }
        }

        thread.Join(600);
        _threadId = 0;
        _installed = false;
    }

    private static string Normalize(string? value) =>
        value is "Left" or "Right" or "Middle" or "XButton1" or "XButton2"
            ? value
            : "None";

    private void HookThread()
    {
        _threadId = GetCurrentThreadId();
        _hook = SetWindowsHookEx(WhMouseLl, _proc, GetModuleHandle(null), 0);
        _installed = _hook != IntPtr.Zero;
        _ready.Set();
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        try
        {
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (_disposed || nCode < 0)
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        var message = wParam.ToInt32();
        if (_button == "None")
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // Колёсико обрабатываем только при зажатой настроенной кнопке,
        // а кнопочные события — только для самой настроенной кнопки.
        if (message == WmMouseWheel)
        {
            if (!_buttonDown)
            {
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }
        }
        else if (!MightMatchConfiguredButton(message))
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        try
        {
            var data = Marshal.PtrToStructure<MsllHookStruct>(lParam);
            if (IsButtonDown(message, data.MouseData))
            {
                _buttonDown = true;
                return (IntPtr)1;
            }

            if (IsButtonUp(message, data.MouseData))
            {
                _buttonDown = false;
                return (IntPtr)1;
            }

            if (IsButtonDoubleClick(message, data.MouseData))
            {
                return (IntPtr)1;
            }

            if (message == WmMouseWheel && _buttonDown)
            {
                var delta = (short)((data.MouseData >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    _onVolumeStep(Math.Sign(delta) * 2);
                }

                return (IntPtr)1;
            }
        }
        catch (Exception)
        {
            // Хук не должен ронять приложение.
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private bool MightMatchConfiguredButton(int message) =>
        message switch
        {
            WmLButtonDown or WmLButtonUp or WmLButtonDoubleClick => _button == "Left",
            WmRButtonDown or WmRButtonUp or WmRButtonDoubleClick => _button == "Right",
            WmMButtonDown or WmMButtonUp or WmMButtonDoubleClick => _button == "Middle",
            WmXButtonDown or WmXButtonUp or WmXButtonDoubleClick =>
                _button is "XButton1" or "XButton2",
            _ => false,
        };

    private bool IsButtonDown(int message, uint mouseData) =>
        message switch
        {
            WmLButtonDown => _button == "Left",
            WmRButtonDown => _button == "Right",
            WmMButtonDown => _button == "Middle",
            WmXButtonDown => IsXButton(mouseData),
            _ => false,
        };

    private bool IsButtonUp(int message, uint mouseData) =>
        message switch
        {
            WmLButtonUp => _button == "Left",
            WmRButtonUp => _button == "Right",
            WmMButtonUp => _button == "Middle",
            WmXButtonUp => IsXButton(mouseData),
            _ => false,
        };

    private bool IsButtonDoubleClick(int message, uint mouseData) =>
        message switch
        {
            WmLButtonDoubleClick => _button == "Left",
            WmRButtonDoubleClick => _button == "Right",
            WmMButtonDoubleClick => _button == "Middle",
            WmXButtonDoubleClick => IsXButton(mouseData),
            _ => false,
        };

    private bool IsXButton(uint mouseData)
    {
        var button = (int)((mouseData >> 16) & 0xFFFF);
        return (_button == "XButton1" && button == XButton1)
               || (_button == "XButton2" && button == XButton2);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopHookThread();
        _ready.Dispose();
    }
}
