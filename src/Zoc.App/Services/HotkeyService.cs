using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>Глобальные горячие клавиши через RegisterHotKey на окне ZOC.</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private readonly HwndSource _source;
    private readonly Action<string> _onAction;
    private readonly Journal _journal;
    private readonly Dictionary<int, string> _actions = new();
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

        if (!settings.HotkeysEnabled)
        {
            return;
        }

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

        if (!RegisterHotKey(_source.Handle, id, parsed.Value.Modifiers | ModNoRepeat, parsed.Value.Key))
        {
            _journal.Warn($"Горячая клавиша «{text}» уже занята другой программой.");
            return;
        }

        _actions[id] = action;
        _journal.Muted($"Горячая клавиша зарегистрирована: {text}");
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            _onAction(action);
        }

        return IntPtr.Zero;
    }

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

        if (!settings.HotkeysEnabled)
        {
            return;
        }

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
        foreach (var id in _actions.Keys)
        {
            UnregisterHotKey(_source.Handle, id);
        }

        _actions.Clear();
        _source.RemoveHook(Hook);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, int vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
