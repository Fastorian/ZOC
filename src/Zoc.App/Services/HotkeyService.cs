using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Глобальные горячие клавиши ZOC через Raw Input (RIDEV_INPUTSINK).
/// В отличие от RegisterHotKey, Raw Input продолжает получать нажатия,
/// даже когда игра перехватывает клавиатуру и блокирует WM_HOTKEY.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int WmInput = 0x00FF;
    private const uint RidInput = 0x10000003;
    private const uint RiKeyBreak = 0x0001;
    private const uint RiKeyE0 = 0x0002;
    private const uint RiDevRemove = 0x00000001;
    private const uint RiDevInputSink = 0x00000100;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;
    private const int RawBufferSize = 64;

    private readonly HwndSource _source;
    private readonly Action<string> _onAction;
    private readonly Journal _journal;
    private readonly DispatcherTimer _gameWatchTimer;
    private readonly Dictionary<int, string> _actions = new();
    private readonly List<RawBinding> _rawHotkeys = new();
    private readonly HashSet<int> _rawPressed = new();
    private readonly Dictionary<string, long> _lastTriggerTicks = new(StringComparer.Ordinal);
    private IntPtr _rawBuffer;
    private bool _rawRegistered;
    private bool _hotkeysEnabled;
    private bool _gameMode;
    private bool _disposed;

    public HotkeyService(Window window, AppSettings settings, Action<string> onAction, Journal journal)
    {
        _onAction = onAction;
        _journal = journal;

        var helper = new WindowInteropHelper(window);
        var handle = helper.Handle;
        if (handle == IntPtr.Zero)
        {
            handle = helper.EnsureHandle();
        }

        _source = HwndSource.FromHwnd(handle)
                  ?? throw new InvalidOperationException("Не удалось получить HWND окна");
        _source.AddHook(Hook);

        _hotkeysEnabled = settings.HotkeysEnabled;
        _gameMode = IsHotkeyBlockingGameForeground();
        _gameWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _gameWatchTimer.Tick += (_, _) => RefreshSystemHotkeyMode();

        if (!_hotkeysEnabled)
        {
            return;
        }

        _gameWatchTimer.Start();
        EnsureRawInput(true);
        Register(0xB001, "warp", settings.HotkeyWarp);
        Register(0xB002, "maximize", settings.HotkeyMaximize);
        Register(0xB003, "music-playpause", settings.HotkeyMusicPlayPause);
        Register(0xB004, "music-next", settings.HotkeyMusicNext);
        Register(0xB005, "music-prev", settings.HotkeyMusicPrevious);
        Register(0xB006, "music-overlay", settings.HotkeyMusicOverlay);
    }

    private void Register(int id, string action, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var parsed = Parse(text);
        if (parsed is null)
        {
            _journal.Warn($"Не удалось разобрать горячую клавишу «{text}».");
            return;
        }

        var modifiers = parsed.Value.Modifiers;
        var key = parsed.Value.Key;
        var binding = new RawBinding
        {
            Id = id,
            Action = action,
            VirtualKey = NormalizeVirtualKey(key),
            RawKey = key,
            Modifiers = modifiers,
            Media = key is 0xB0 or 0xB1 or 0xB2 or 0xB3,
            Ctrl = (modifiers & ModControl) != 0,
            Alt = (modifiers & ModAlt) != 0,
            Shift = (modifiers & ModShift) != 0,
            Win = (modifiers & ModWin) != 0,
        };
        _rawHotkeys.Add(binding);
        TryRegisterSystemHotkey(binding);
        _journal.Muted($"Горячая клавиша зарегистрирована: {text}");
    }

    private void TryRegisterSystemHotkey(RawBinding binding)
    {
        // В играх (например, League of Legends) RegisterHotKey перехватывается
        // игрой до доставки WM_HOTKEY и при этом «съедает» keydown у Raw Input.
        // Поэтому на время игры оставляем только Raw Input. Медиа-клавиши
        // регистрируем всегда: они приходят отдельным HID-устройством.
        if (_gameMode && !binding.Media)
        {
            return;
        }

        if (RegisterHotKey(_source.Handle, binding.Id, binding.Modifiers | ModNoRepeat, binding.RawKey))
        {
            _actions[binding.Id] = binding.Action;
        }
    }

    private IntPtr _lastGameCheckHwnd;
    private bool _lastGameCheckResult;

    private void RefreshSystemHotkeyMode()
    {
        if (_disposed)
        {
            return;
        }

        var gameMode = IsHotkeyBlockingGameForeground();
        if (gameMode == _gameMode)
        {
            return;
        }

        _gameMode = gameMode;
        if (!_hotkeysEnabled)
        {
            return;
        }

        foreach (var id in _actions.Keys)
        {
            UnregisterHotKey(_source.Handle, id);
        }

        _actions.Clear();
        _rawPressed.Clear();
        for (var i = 0; i < _rawHotkeys.Count; i++)
        {
            TryRegisterSystemHotkey(_rawHotkeys[i]);
        }
    }

    private bool IsHotkeyBlockingGameForeground()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            // Пока фокус в том же окне, не открываем процесс заново каждые 0.8 с.
            if (hwnd == _lastGameCheckHwnd)
            {
                return _lastGameCheckResult;
            }

            _lastGameCheckHwnd = hwnd;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
            {
                _lastGameCheckResult = false;
                return false;
            }

            using var process = Process.GetProcessById((int)pid);
            _lastGameCheckResult = process.ProcessName.StartsWith("League", StringComparison.OrdinalIgnoreCase);
            return _lastGameCheckResult;
        }
        catch (Exception)
        {
            _lastGameCheckResult = false;
            return false;
        }
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            Trigger(action);
        }
        else if (msg == WmInput)
        {
            HandleRawInput(lParam);
        }

        return IntPtr.Zero;
    }

    private void Trigger(string action)
    {
        // Защита от повторного срабатывания при дублях или дребезге клавиатуры.
        var now = Stopwatch.GetTimestamp();
        if (_lastTriggerTicks.TryGetValue(action, out var last)
            && now - last < Stopwatch.Frequency * 0.30)
        {
            return;
        }

        _lastTriggerTicks[action] = now;
        _onAction(action);
    }

    private void EnsureRawInput(bool enable)
    {
        if (enable)
        {
            if (_rawBuffer == IntPtr.Zero)
            {
                _rawBuffer = Marshal.AllocHGlobal(RawBufferSize);
            }

            if (_rawRegistered)
            {
                return;
            }
        }
        else if (!_rawRegistered)
        {
            return;
        }

        var device = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01,
            usUsage = 0x06,
            dwFlags = enable ? RiDevInputSink : RiDevRemove,
            hwndTarget = enable ? _source.Handle : IntPtr.Zero,
        };

        var size = (uint)Marshal.SizeOf<RAWINPUTDEVICE>();
        if (!RegisterRawInputDevices(new[] { device }, 1, size))
        {
            _journal.Muted($"Резервные горячие клавиши (Raw Input) недоступны: {Marshal.GetLastWin32Error()}");
            _rawRegistered = false;
            _rawPressed.Clear();
            return;
        }

        _rawRegistered = enable;
        if (!enable)
        {
            _rawPressed.Clear();
        }
    }

    private void HandleRawInput(IntPtr hRawInput)
    {
        if (!_rawRegistered || _rawHotkeys.Count == 0 || _rawBuffer == IntPtr.Zero)
        {
            return;
        }

        var size = (uint)RawBufferSize;
        var headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        var written = GetRawInputData(hRawInput, RidInput, _rawBuffer, ref size, headerSize);
        if (written == 0 || written == uint.MaxValue || size < (uint)Marshal.SizeOf<RAWINPUTKEYBOARD>())
        {
            return;
        }

        var data = Marshal.PtrToStructure<RAWINPUTKEYBOARD>(_rawBuffer);
        if (data.Header.dwType != 1)
        {
            return;
        }

        var keyboard = data.Keyboard;
        var vk = ResolveVirtualKey(keyboard);
        if (vk == 0)
        {
            return;
        }

        if ((keyboard.Flags & RiKeyBreak) != 0)
        {
            _rawPressed.Remove(vk);
            return;
        }

        if (!_rawPressed.Add(vk))
        {
            return;
        }

        var ctrl = _rawPressed.Contains(0x11);
        var alt = _rawPressed.Contains(0x12);
        var shift = _rawPressed.Contains(0x10);
        var win = _rawPressed.Contains(0x5B) || _rawPressed.Contains(0x5C);

        for (var i = 0; i < _rawHotkeys.Count; i++)
        {
            var binding = _rawHotkeys[i];
            if (binding.VirtualKey != vk
                || binding.Ctrl != ctrl
                || binding.Alt != alt
                || binding.Shift != shift
                || binding.Win != win)
            {
                continue;
            }

            Trigger(binding.Action);
            break;
        }
    }

    private static int ResolveVirtualKey(RAWKEYBOARD keyboard)
    {
        var vk = (int)keyboard.VKey;
        var extended = (keyboard.Flags & RiKeyE0) != 0;

        if (vk is 0 or 0xFF)
        {
            switch (keyboard.MakeCode)
            {
                case 0x2A:
                case 0x36:
                    return 0x10;
                case 0x1D:
                    return 0x11;
                case 0x38:
                    return 0x12;
                case 0x5B:
                    return 0x5B;
                case 0x5C:
                    return 0x5C;
            }

            if (extended)
            {
                switch (keyboard.MakeCode)
                {
                    case 0x48:
                        return 0x26;
                    case 0x50:
                        return 0x28;
                    case 0x4B:
                        return 0x25;
                    case 0x4D:
                        return 0x27;
                    case 0x47:
                        return 0x24;
                    case 0x4F:
                        return 0x23;
                    case 0x49:
                        return 0x21;
                    case 0x51:
                        return 0x22;
                    case 0x52:
                        return 0x2D;
                    case 0x53:
                        return 0x2E;
                }
            }

            var mapped = MapVirtualKey(keyboard.MakeCode, 1);
            return mapped == 0 ? 0 : NormalizeVirtualKey((int)mapped);
        }

        return NormalizeVirtualKey(vk);
    }

    private static int NormalizeVirtualKey(int vk) => vk switch
    {
        0xA0 or 0xA1 => 0x10,
        0xA2 or 0xA3 => 0x11,
        0xA4 or 0xA5 => 0x12,
        _ => vk,
    };

    private static (uint Modifiers, int Key)? Parse(string text)
    {
        uint modifiers = 0;
        var key = string.Empty;

        foreach (var part in text.Replace(" ", string.Empty).Split('+'))
        {
            if (part.Length == 0)
            {
                continue;
            }

            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModControl;
                    break;
                case "alt":
                    modifiers |= ModAlt;
                    break;
                case "shift":
                    modifiers |= ModShift;
                    break;
                case "win":
                case "windows":
                    modifiers |= ModWin;
                    break;
                default:
                    key = part;
                    break;
            }
        }

        if (key.Length == 0)
        {
            return null;
        }

        var lowered = key.ToLowerInvariant();
        int vk;

        if (key.Length == 1 && char.IsLetterOrDigit(key[0]))
        {
            vk = char.ToUpperInvariant(key[0]);
        }
        else if (lowered.StartsWith('f') && int.TryParse(lowered[1..], out var number)
                 && number is >= 1 and <= 24)
        {
            vk = 0x70 + number - 1;
        }
        else
        {
            vk = lowered switch
            {
                "space" => 0x20,
                "tab" => 0x09,
                "enter" or "return" => 0x0D,
                "esc" or "escape" => 0x1B,
                "home" => 0x24,
                "end" => 0x23,
                "insert" => 0x2D,
                "delete" => 0x2E,
                "pageup" => 0x21,
                "pagedown" => 0x22,
                "mediaplaypause" or "playpause" => 0xB3,
                "medianext" => 0xB0,
                "mediaprev" or "mediaprevious" => 0xB1,
                "left" => 0x25,
                "right" => 0x27,
                "up" => 0x26,
                "down" => 0x28,
                "plus" => 0xBB,
                "minus" => 0xBD,
                "comma" => 0xBC,
                "period" => 0xBE,
                "slash" => 0xBF,
                "semicolon" => 0xBA,
                "quote" => 0xDE,
                "bracketleft" => 0xDB,
                "bracketright" => 0xDD,
                "backslash" => 0xDC,
                "tilde" => 0xC0,
                _ when lowered.StartsWith("num") && int.TryParse(lowered[3..], out var num) && num is >= 0 and <= 9
                    => 0x60 + num,
                _ => 0,
            };
        }

        return vk == 0 ? null : (modifiers, vk);
    }

    public void Reload(AppSettings settings)
    {
        if (_disposed)
        {
            return;
        }

        foreach (var id in _actions.Keys)
        {
            UnregisterHotKey(_source.Handle, id);
        }

        _actions.Clear();
        _rawHotkeys.Clear();
        _rawPressed.Clear();
        _lastTriggerTicks.Clear();
        _hotkeysEnabled = settings.HotkeysEnabled;
        _gameMode = IsHotkeyBlockingGameForeground();

        if (!_hotkeysEnabled)
        {
            _gameWatchTimer.Stop();
            EnsureRawInput(false);
            return;
        }

        _gameWatchTimer.Start();
        EnsureRawInput(true);
        Register(0xB001, "warp", settings.HotkeyWarp);
        Register(0xB002, "maximize", settings.HotkeyMaximize);
        Register(0xB003, "music-playpause", settings.HotkeyMusicPlayPause);
        Register(0xB004, "music-next", settings.HotkeyMusicNext);
        Register(0xB005, "music-prev", settings.HotkeyMusicPrevious);
        Register(0xB006, "music-overlay", settings.HotkeyMusicOverlay);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gameWatchTimer.Stop();
        foreach (var id in _actions.Keys)
        {
            UnregisterHotKey(_source.Handle, id);
        }

        _actions.Clear();
        _rawHotkeys.Clear();
        _rawPressed.Clear();
        EnsureRawInput(false);
        if (_rawBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_rawBuffer);
            _rawBuffer = IntPtr.Zero;
        }

        _source.RemoveHook(Hook);
    }

    private sealed class RawBinding
    {
        public int Id { get; init; }
        public string Action { get; init; } = string.Empty;
        public int VirtualKey { get; init; }
        public int RawKey { get; init; }
        public uint Modifiers { get; init; }
        public bool Media { get; init; }
        public bool Ctrl { get; init; }
        public bool Alt { get; init; }
        public bool Shift { get; init; }
        public bool Win { get; init; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTKEYBOARD
    {
        public RAWINPUTHEADER Header;
        public RAWKEYBOARD Keyboard;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, int vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        [In] RAWINPUTDEVICE[] pRawInputDevices,
        uint uiNumDevices,
        uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr hRawInput,
        uint uiCommand,
        IntPtr pData,
        ref uint pcbSize,
        uint cbSizeHeader);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
