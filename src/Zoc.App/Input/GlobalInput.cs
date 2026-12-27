using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using Zoc.App.Native;
using Zoc.Core;

namespace Zoc.App.Input;

/// <summary>
/// Low-level mouse and keyboard hooks on a dedicated thread. Detects "a configured wheel key was
/// tapped while the left mouse button is dragging something" — the gesture that opens a wheel — and
/// forwards events to the UI dispatcher.
/// </summary>
public sealed class GlobalInput : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Win32.HookProc _keyboardProc;
    private readonly Win32.HookProc _mouseProc;
    private readonly bool[] _swallowedKeys = new bool[256];
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;

    private bool _leftDown;
    private Win32.POINT _downAt;
    private IntPtr _downWindow;
    private volatile bool _dragging;
    private uint _pendingTapVk;
    private bool _pendingAllowed;
    private bool _altHeldByUs;
    private bool _tabReplayPendingUp;
    private bool _suppressAltTap;
    private int _cursorX;
    private int _cursorY;
    private int _movePosted;

    public GlobalInput(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _keyboardProc = KeyboardProc;
        _mouseProc = MouseProc;
    }

    /// <summary>A configured wheel key was pressed and released on its own while dragging.</summary>
    public event Action<uint>? HotkeyTapped;

    /// <summary>An Alt+Tab chord was injected during a shell drag.</summary>
    public event Action? AltTabReplayed;

    /// <summary>The left button was released, with the physical screen position.</summary>
    public event Action<Win32.POINT>? LeftButtonUp;

    /// <summary>Any mouse button went down, with the physical screen position.</summary>
    public event Action<Win32.POINT>? MouseDown;

    /// <summary>The cursor moved while the left button was held down.</summary>
    public event Action<Win32.POINT>? MouseMoved;

    public event Action? EscapePressed;

    /// <summary>Called on the hook thread to decide whether a key is one of the wheel hotkeys.</summary>
    public Func<uint, bool>? IsWheelKey { get; set; }

    /// <summary>Called on the hook thread at mouse down: drag must start in Explorer/desktop.</summary>
    public Func<Win32.POINT, bool>? WheelOriginAllowed { get; set; }

    private bool _dragFromShell;

    public bool IsDragging => _dragging;

    public Win32.POINT Cursor => new()
    {
        X = Volatile.Read(ref _cursorX),
        Y = Volatile.Read(ref _cursorY),
    };

    public Win32.POINT DownAt => _downAt;

    /// <summary>Top-level window under the point where the left button went down.</summary>
    public IntPtr DownWindow => _downWindow;

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = Win32.GetCurrentThreadId();
            var module = Win32.GetModuleHandle(null);
            _keyboardHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyboardProc, module, 0);
            _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, module, 0);
            ready.Set();
            while (Win32.GetMessage(out _, IntPtr.Zero, 0, 0) > 0)
            {
                // Hooks are serviced while this thread waits for messages.
            }

            Win32.UnhookWindowsHookEx(_keyboardHook);
            Win32.UnhookWindowsHookEx(_mouseHook);
        })
        {
            IsBackground = true,
            Name = "ZOC input hooks",
            Priority = ThreadPriority.Normal,
        };
        _thread.Start();
        ready.Wait();
        if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "Не удалось установить глобальные обработчики клавиатуры и мыши.");
        }
    }

    public void Dispose()
    {
        if (_thread is null)
        {
            return;
        }

        ResetGestureState();
        Win32.PostThreadMessage(_threadId, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _thread = null;
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
                var message = (int)wParam;
                var injected = (data.flags & Win32.LLKHF_INJECTED) != 0;
                if (injected)
                {
                    // Never process or swallow our own replay events.
                    return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                }

                var down = message is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
                var vk = WheelHotkey.NormalizeVirtualKey(data.vkCode);

                if (!down && data.vkCode == WheelHotkey.VkTab && _tabReplayPendingUp)
                {
                    _tabReplayPendingUp = false;
                    return (IntPtr)1;
                }

                // Alt is swallowed during a shell drag so Explorer does not open
                // its menu. That would also break Alt+Tab. Inject a complete
                // Alt(+Shift)+Tab chord instead of holding Alt, so no Alt is left
                // pressed across the window switch. This only applies while Alt is
                // configured as a wheel key and was actually swallowed.
                if (down && data.vkCode == WheelHotkey.VkTab && _dragging && _dragFromShell && _altHeldByUs)
                {
                    _tabReplayPendingUp = true;
                    _suppressAltTap = true;
                    if (SendAltTabChord())
                    {
                        try
                        {
                            _dispatcher.BeginInvoke(() => AltTabReplayed?.Invoke());
                        }
                        catch (Exception)
                        {
                            // The dispatcher may be shutting down.
                        }
                    }

                    return (IntPtr)1;
                }

                var tracked = vk < (uint)_swallowedKeys.Length;
                var wheelKey = tracked
                               && down
                               && _dragging
                               && _dragFromShell
                               && IsWheelKey?.Invoke(vk) == true;
                var swallow = tracked
                              && (down ? wheelKey : _swallowedKeys[vk]);
                if (down && swallow)
                {
                    _swallowedKeys[vk] = true;
                    if (vk == WheelHotkey.VkMenu)
                    {
                        _altHeldByUs = true;
                    }
                }
                else if (!down && swallow)
                {
                    _swallowedKeys[vk] = false;
                    if (vk == WheelHotkey.VkMenu)
                    {
                        _altHeldByUs = false;
                        if (_suppressAltTap)
                        {
                            _pendingTapVk = 0;
                            _pendingAllowed = false;
                        }
                    }
                }

                if (down)
                {
                    if (vk == WheelHotkey.VkEscape)
                    {
                        _pendingTapVk = 0;
                        _pendingAllowed = false;
                        _dispatcher.BeginInvoke(() => EscapePressed?.Invoke());
                    }
                    else if (wheelKey)
                    {
                        if (_pendingTapVk != vk)
                        {
                            _pendingTapVk = vk;
                            _pendingAllowed = true;
                        }
                    }
                    else
                    {
                        _pendingTapVk = 0;
                        _pendingAllowed = false;
                    }
                }
                else if (vk != 0 && vk == _pendingTapVk)
                {
                    _pendingTapVk = 0;
                    var allowed = _pendingAllowed;
                    _pendingAllowed = false;
                    if (vk == WheelHotkey.VkMenu && _suppressAltTap)
                    {
                        _suppressAltTap = false;
                    }
                    else if (_dragging && allowed)
                    {
                        try
                        {
                            _dispatcher.BeginInvoke(() => HotkeyTapped?.Invoke(vk));
                        }
                        catch (Exception)
                        {
                            // The dispatcher may be shutting down.
                        }
                    }
                }

                if (swallow)
                {
                    return (IntPtr)1;
                }
            }
            catch
            {
                // Never let an exception escape into the system hook chain.
            }
        }

        return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private bool SendAltTabChord()
    {
        var inputs = new List<Win32.INPUT>(6);
        AddKey(inputs, WheelHotkey.VkMenu, up: false);
        var shift = _swallowedKeys[WheelHotkey.VkShift];
        if (shift)
        {
            AddKey(inputs, WheelHotkey.VkShift, up: false);
        }

        AddKey(inputs, WheelHotkey.VkTab, up: false);
        AddKey(inputs, WheelHotkey.VkTab, up: true);
        if (shift)
        {
            AddKey(inputs, WheelHotkey.VkShift, up: true);
        }

        AddKey(inputs, WheelHotkey.VkMenu, up: true);
        var array = inputs.ToArray();
        var sent = Win32.SendInput(
            (uint)array.Length,
            array,
            Marshal.SizeOf<Win32.INPUT>());
        if (sent != array.Length)
        {
            // A partial injection could leave Alt/Shift logically pressed.
            TrySendKeyUp(WheelHotkey.VkMenu);
            if (shift)
            {
                TrySendKeyUp(WheelHotkey.VkShift);
            }

            return false;
        }

        return true;
    }

    private static void TrySendKeyUp(uint virtualKey)
    {
        try
        {
            var input = new Win32.INPUT { type = Win32.INPUT_KEYBOARD };
            input.data.keyboard = new Win32.KEYBDINPUT
            {
                wVk = (ushort)virtualKey,
                dwFlags = Win32.KEYEVENTF_KEYUP,
            };
            Win32.SendInput(1, new[] { input }, Marshal.SizeOf<Win32.INPUT>());
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    private static void AddKey(List<Win32.INPUT> inputs, uint virtualKey, bool up)
    {
        var input = new Win32.INPUT { type = Win32.INPUT_KEYBOARD };
        input.data.keyboard = new Win32.KEYBDINPUT
        {
            wVk = (ushort)virtualKey,
            wScan = 0,
            dwFlags = up ? Win32.KEYEVENTF_KEYUP : 0,
            time = 0,
            dwExtraInfo = IntPtr.Zero,
        };
        inputs.Add(input);
    }

    private void ResetGestureState()
    {
        _altHeldByUs = false;
        _tabReplayPendingUp = false;
        _suppressAltTap = false;
        _pendingTapVk = 0;
        _pendingAllowed = false;
        Array.Clear(_swallowedKeys, 0, _swallowedKeys.Length);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = (int)wParam;
            if (message == Win32.WM_MOUSEMOVE && !_leftDown)
            {
                // Не маршалим структуру и не трогаем UI на каждое движение мыши,
                // когда жест с зажатой ЛКМ не выполняется.
                return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            if (message is not (Win32.WM_LBUTTONDOWN
                or Win32.WM_RBUTTONDOWN
                or Win32.WM_MBUTTONDOWN
                or Win32.WM_MOUSEMOVE
                or Win32.WM_LBUTTONUP))
            {
                return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            try
            {
                var data = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
                Volatile.Write(ref _cursorX, data.pt.X);
                Volatile.Write(ref _cursorY, data.pt.Y);
                switch (message)
                {
                    case Win32.WM_LBUTTONDOWN:
                        _leftDown = true;
                        _dragging = false;
                        ResetGestureState();
                        _downAt = data.pt;
                        _downWindow = Win32.WindowFromPoint(data.pt);
                        _dragFromShell = WheelOriginAllowed?.Invoke(data.pt) ?? false;
                        Raise(data.pt);
                        break;
                    case Win32.WM_RBUTTONDOWN:
                    case Win32.WM_MBUTTONDOWN:
                        Raise(data.pt);
                        break;
                    case Win32.WM_MOUSEMOVE when _leftDown:
                        if (!_dragging)
                        {
                            var dx = Math.Abs(data.pt.X - _downAt.X);
                            var dy = Math.Abs(data.pt.Y - _downAt.Y);
                            if (dx > Win32.GetSystemMetrics(Win32.SM_CXDRAG) * 2
                                || dy > Win32.GetSystemMetrics(Win32.SM_CYDRAG) * 2)
                            {
                                _dragging = true;
                            }
                        }

                        if (_dragging && Interlocked.Exchange(ref _movePosted, 1) == 0)
                        {
                            var point = data.pt;
                            _dispatcher.BeginInvoke(() =>
                            {
                                Interlocked.Exchange(ref _movePosted, 0);
                                MouseMoved?.Invoke(point);
                            });
                        }
                        break;
                    case Win32.WM_LBUTTONUP:
                        _leftDown = false;
                        _dragging = false;
                        ResetGestureState();
                        _dispatcher.BeginInvoke(() => LeftButtonUp?.Invoke(data.pt));
                        break;
                }
            }
            catch
            {
                // Never let an exception escape into the system hook chain.
            }
        }

        return Win32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void Raise(Win32.POINT pt) => _dispatcher.BeginInvoke(() => MouseDown?.Invoke(pt));
}
