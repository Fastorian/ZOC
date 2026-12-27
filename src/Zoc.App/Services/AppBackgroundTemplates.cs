using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace Zoc.App.Services;

/// <summary>Встроенные шаблоны фона главного окна.</summary>
public static class AppBackgroundTemplates
{
    public const string ModePlain = "plain";
    public const string ModeStatic = "static";
    public const string ModeAnimated = "animated";
    public const string ModeCustom = "custom";

    public static readonly IReadOnlyList<(string Key, string Label)> Animated =
    [
        ("aurora", "Аврора"),
        ("particles", "Частицы"),
        ("flow", "Поток"),
        ("orbit", "Орбиты"),
    ];

    public static readonly IReadOnlyList<(string Key, string Label)> Static =
    [
        ("glow", "Сияние"),
        ("waves", "Волны"),
        ("contours", "Контуры"),
        ("shards", "Грани"),
    ];

    public static string NormalizeMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        ModeStatic => ModeStatic,
        ModeAnimated => ModeAnimated,
        ModeCustom => ModeCustom,
        _ => ModePlain,
    };

    public static bool IsAnimatedKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        foreach (var (itemKey, _) in Animated)
        {
            if (string.Equals(itemKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsStaticKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        foreach (var (itemKey, _) in Static)
        {
            if (string.Equals(itemKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string NormalizeTemplate(string? template, string? mode)
    {
        var normalizedMode = NormalizeMode(mode);
        if (normalizedMode == ModeStatic)
        {
            return IsStaticKey(template) ? template!.Trim().ToLowerInvariant() : "glow";
        }

        if (normalizedMode == ModeAnimated)
        {
            return IsAnimatedKey(template) ? template!.Trim().ToLowerInvariant() : "aurora";
        }

        var value = template?.Trim().ToLowerInvariant() ?? string.Empty;
        return IsAnimatedKey(value) || IsStaticKey(value) ? value : "glow";
    }
}

/// <summary>Производные цвета для шаблонов фона: акцент темы или палитра обложки трека.</summary>
public static class AppBackgroundPalette
{
    public static (Color Primary, Color Secondary, Color Tertiary) FromTheme(Color accent, bool lightBase)
    {
        var (h, s, v) = ToHsv(accent);
        s = Math.Clamp(Math.Max(s, 0.52), 0, 1);
        v = lightBase ? Math.Clamp(v, 0.56, 0.92) : Math.Clamp(v, 0.72, 0.96);
        var primary = FromHsv(h, s, v);
        var secondary = FromHsv(
            (h + 0.085) % 1.0,
            Math.Clamp(s * 0.95, 0.40, 0.95),
            Math.Clamp(v * 0.98, 0.55, 0.96));
        var tertiary = FromHsv(
            (h + 0.92) % 1.0,
            Math.Clamp(s * 0.88, 0.38, 0.95),
            Math.Clamp(lightBase ? v * 0.92 : v * 0.96, 0.50, 0.96));
        return (primary, secondary, tertiary);
    }

    public static (Color Primary, Color Secondary, Color Tertiary) FromTrack(
        Color accent,
        IReadOnlyList<Color>? palette,
        bool lightBase)
    {
        var (h, s, v) = ToHsv(accent);
        var neutral = s < 0.14;
        var primary = FromHsv(
            h,
            neutral ? Math.Clamp(s, 0, 0.08) : Math.Clamp(Math.Max(s, 0.36), 0, 1),
            Math.Clamp(v, lightBase ? 0.50 : 0.62, 0.98));

        Color secondary;
        if (palette is { Count: >= 2 })
        {
            secondary = NormalizeColor(palette[1], lightBase);
        }
        else
        {
            secondary = FromHsv(
                (h + 0.075) % 1.0,
                neutral ? Math.Clamp(s, 0, 0.06) : Math.Clamp(s, 0.32, 0.90),
                Math.Clamp(v, lightBase ? 0.50 : 0.60, 0.95));
        }

        Color tertiary;
        if (palette is { Count: >= 3 })
        {
            tertiary = NormalizeColor(palette[2], lightBase);
        }
        else
        {
            tertiary = FromHsv(
                (h + 0.90) % 1.0,
                neutral ? Math.Clamp(s, 0, 0.06) : Math.Clamp(s * 0.9, 0.30, 0.90),
                Math.Clamp(v, lightBase ? 0.48 : 0.56, 0.95));
        }

        return (primary, secondary, tertiary);
    }

    public static Color Mix(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        static byte MixByte(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);
        return Color.FromArgb(
            MixByte(from.A, to.A, amount),
            MixByte(from.R, to.R, amount),
            MixByte(from.G, to.G, amount),
            MixByte(from.B, to.B, amount));
    }

    public static Color WithAlpha(Color color, double opacity)
    {
        var alpha = (byte)Math.Clamp((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), 0, 255);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private static Color NormalizeColor(Color color, bool lightBase)
    {
        var (h, s, v) = ToHsv(color);
        var neutral = s < 0.14;
        return FromHsv(
            h,
            neutral ? Math.Clamp(s, 0, 0.08) : Math.Clamp(Math.Max(s, 0.32), 0, 1),
            Math.Clamp(v, lightBase ? 0.46 : 0.55, 0.95));
    }

    private static (double H, double S, double V) ToHsv(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var h = 0.0;
        if (delta > 0.0001)
        {
            if (Math.Abs(max - r) < 0.0001)
            {
                h = ((g - b) / delta) % 6;
            }
            else if (Math.Abs(max - g) < 0.0001)
            {
                h = (b - r) / delta + 2;
            }
            else
            {
                h = (r - g) / delta + 4;
            }

            h /= 6.0;
            if (h < 0)
            {
                h += 1;
            }
        }

        return (h, max <= 0.0001 ? 0 : delta / max, max);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        h = ((h % 1.0) + 1.0) % 1.0;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);
        var i = (int)Math.Floor(h * 6);
        var f = h * 6 - i;
        var p = v * (1 - s);
        var q = v * (1 - f * s);
        var t = v * (1 - (1 - f) * s);
        var (r, g, b) = (i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(r * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255), 0, 255));
    }
}
