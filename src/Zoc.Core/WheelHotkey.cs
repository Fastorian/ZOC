using System;
using System.Collections.Generic;

namespace Zoc.Core;

/// <summary>
/// Names and virtual-key codes for the single keys that open the converter wheels.
/// The values are persisted as short strings (for example "Shift", "F8", "X").
/// </summary>
public static class WheelHotkey
{
    public const string None = "None";
    public const string DefaultConvert = "Shift";
    public const string DefaultTools = "Ctrl";
    public const string DefaultActions = "Alt";

    public const uint VkShift = 0x10;
    public const uint VkCtrl = 0x11;
    public const uint VkMenu = 0x12;
    public const uint VkEscape = 0x1B;
    public const uint VkTab = 0x09;

    private static readonly Dictionary<string, uint> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SHIFT"] = VkShift,
        ["CTRL"] = VkCtrl,
        ["CONTROL"] = VkCtrl,
        ["ALT"] = VkMenu,
        ["SPACE"] = 0x20,
        ["ENTER"] = 0x0D,
        ["RETURN"] = 0x0D,
        ["INSERT"] = 0x2D,
        ["DELETE"] = 0x2E,
        ["HOME"] = 0x24,
        ["END"] = 0x23,
        ["PAGEUP"] = 0x21,
        ["PAGEDOWN"] = 0x22,
        ["UP"] = 0x26,
        ["DOWN"] = 0x28,
        ["LEFT"] = 0x25,
        ["RIGHT"] = 0x27,
        ["BACKSPACE"] = 0x08,
    };

    private static readonly Dictionary<uint, string> OemKeys = new()
    {
        [0xC0] = "`",
        [0xBD] = "-",
        [0xBB] = "=",
        [0xDB] = "[",
        [0xDD] = "]",
        [0xBA] = ";",
        [0xDE] = "'",
        [0xBC] = ",",
        [0xBE] = ".",
        [0xBF] = "/",
        [0xDC] = "\\",
    };

    /// <summary>Maps left/right modifier keys to one canonical key.</summary>
    public static uint NormalizeVirtualKey(uint vk) => vk switch
    {
        0xA0 or 0xA1 => VkShift,
        0xA2 or 0xA3 => VkCtrl,
        0xA4 or 0xA5 => VkMenu,
        _ => vk,
    };

    public static bool TryParse(string? text, out uint virtualKey)
    {
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim().ToUpperInvariant();
        if (value is "NONE" or "НЕТ")
        {
            return false;
        }

        if (NamedKeys.TryGetValue(value, out virtualKey))
        {
            return IsAllowed(virtualKey);
        }

        if (value.Length == 1)
        {
            var ch = value[0];
            if (ch is >= 'A' and <= 'Z')
            {
                virtualKey = ch;
                return true;
            }

            if (ch is >= '0' and <= '9')
            {
                virtualKey = ch;
                return true;
            }

            foreach (var pair in OemKeys)
            {
                if (pair.Value == value)
                {
                    virtualKey = pair.Key;
                    return true;
                }
            }
        }

        if (value.StartsWith("F", StringComparison.Ordinal)
            && int.TryParse(value[1..], out var number)
            && number is >= 1 and <= 24)
        {
            virtualKey = (uint)(0x6F + number);
            return true;
        }

        if (value.StartsWith("NUM", StringComparison.Ordinal)
            && int.TryParse(value[3..], out var numpad)
            && numpad is >= 0 and <= 9)
        {
            virtualKey = (uint)(0x60 + numpad);
            return true;
        }

        return false;
    }

    public static string Format(uint virtualKey)
    {
        virtualKey = NormalizeVirtualKey(virtualKey);
        if (virtualKey == VkShift)
        {
            return "Shift";
        }

        if (virtualKey == VkCtrl)
        {
            return "Ctrl";
        }

        if (virtualKey == VkMenu)
        {
            return "Alt";
        }

        if (virtualKey is >= 'A' and <= 'Z'
            || virtualKey is >= '0' and <= '9')
        {
            return ((char)virtualKey).ToString();
        }

        if (virtualKey is >= 0x70 and <= 0x87)
        {
            return "F" + (virtualKey - 0x6F);
        }

        if (virtualKey is >= 0x60 and <= 0x69)
        {
            return "Num" + (virtualKey - 0x60);
        }

        if (OemKeys.TryGetValue(virtualKey, out var oem))
        {
            return oem;
        }

        return virtualKey switch
        {
            0x20 => "Space",
            0x0D => "Enter",
            0x08 => "Backspace",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x26 => "Up",
            0x28 => "Down",
            0x25 => "Left",
            0x27 => "Right",
            _ => string.Empty,
        };
    }

    public static bool IsAllowed(uint virtualKey)
    {
        virtualKey = NormalizeVirtualKey(virtualKey);
        return virtualKey != 0
               && virtualKey != VkEscape
               && virtualKey != VkTab
               && !string.IsNullOrEmpty(Format(virtualKey));
    }

    /// <summary>Returns a canonical key name, "None", or <paramref name="fallback"/> when invalid.</summary>
    public static string NormalizeOrDefault(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        if (value.Trim().Equals(None, StringComparison.OrdinalIgnoreCase)
            || value.Trim().Equals("Нет", StringComparison.OrdinalIgnoreCase))
        {
            return None;
        }

        return TryParse(value, out var virtualKey) && IsAllowed(virtualKey)
            ? Format(virtualKey)
            : fallback;
    }

    public static string DisplayName(string? value)
    {
        var normalized = NormalizeOrDefault(value, None);
        return normalized == None ? "не задана" : normalized;
    }
}
