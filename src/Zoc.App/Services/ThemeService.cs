using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>Переключение палитры (sweetch / light / dark / cream / custom).</summary>
public static class ThemeService
{
    private static readonly string[] Names = ["Sweetch", "Light", "Dark", "Cream", "CreamDark", "Mimose"];
    private static readonly string[] AccentResourceKeys =
    [
        "AccentBrush",
        "AccentHoverBrush",
        "AccentDarkBrush",
        "AccentSoftBrush",
        "OnAccentBrush",
        "BadgeAdminBgBrush",
        "BadgeAdminFgBrush",
    ];

    // Кисти поверхностей, к которым применяется настройка прозрачности разделов и вкладок.
    private static readonly string[] TransparencyBrushKeys =
    [
        "CardBrush",
        "SidebarBrush",
        "HeaderBgBrush",
        "SoftBrush",
        "TileBrush",
        "InputBgBrush",
        "BtnBrush",
        "GhostHoverBrush",
        "LogBgBrush",
        "LogButtonBrush",
        "LogButtonHoverBrush",
        "AccentSoftBrush",
    ];

    private static readonly Dictionary<string, (string Light, string LightDark, string LightSoft, string Dark, string DarkDark, string DarkSoft)> Accents = new()
    {
        ["violet"] = ("#6750A4", "#4F378B", "#EADDFF", "#D0BCFF", "#EADDFF", "#4F378B"),
        ["blue"] = ("#0B57D0", "#0842A0", "#D3E3FD", "#A8C7FA", "#D3E3FD", "#0842A0"),
        ["green"] = ("#146C2E", "#0B5224", "#C4EED0", "#7DDB8F", "#C4EED0", "#0B5224"),
        ["rose"] = ("#984061", "#6E2C49", "#FFD8E4", "#FFB0C8", "#FFD8E4", "#6E2C49"),
        ["orange"] = ("#8B5000", "#663B00", "#FFDCC2", "#FFB86B", "#FFDCC2", "#663B00"),
        ["crimson"] = ("#C62838", "#9E1B2B", "#FFD9DD", "#FF6B78", "#FFD9DD", "#5A1420"),
    };

    private static readonly Dictionary<string, (string Accent, string Hover, string Dark, string Soft)> CreamAccents = new()
    {
        ["crimson"] = ("#C23B22", "#A93219", "#8F2914", "#F3DFD6"),
        ["green"] = ("#4A6B3A", "#3C572F", "#2F4525", "#E4E8D8"),
        ["blue"] = ("#2F5D8A", "#264C72", "#1E3E5E", "#DCE6EF"),
        ["orange"] = ("#95580F", "#7A480C", "#633A0A", "#F1E3C8"),
        ["violet"] = ("#6A4C93", "#563D78", "#453261", "#E7DFF0"),
        ["rose"] = ("#984061", "#6E2C49", "#6E2C49", "#FFD8E4"),
    };

    private static readonly Dictionary<string, (string Accent, string Hover, string Dark, string Soft)> CreamDarkAccents = new()
    {
        ["crimson"] = ("#E0705B", "#C85A45", "#F2B1A1", "#3D2822"),
        ["green"] = ("#9CC48B", "#86AE75", "#C9E5BB", "#23331C"),
        ["blue"] = ("#7FA8CC", "#6C93B7", "#BBD6EC", "#1F2C3A"),
        ["orange"] = ("#DFB36C", "#C89D57", "#F2CF98", "#3B2D16"),
        ["violet"] = ("#B49AD4", "#9E84BD", "#D9C7EC", "#2E2438"),
        ["rose"] = ("#D98BA6", "#C27790", "#F2C1D1", "#3A2230"),
    };

    private static readonly Dictionary<string, (string Accent, string Hover, string Dark, string Soft)> RoseAccents = new()
    {
        ["crimson"] = ("#E11D2E", "#B31524", "#FF6673", "#3A1218"),
        ["violet"] = ("#B69CFF", "#9B7EEB", "#D7C4FF", "#2A1E3D"),
        ["blue"] = ("#58A6FF", "#3B86E0", "#A8C7FA", "#10243A"),
        ["green"] = ("#4ADE80", "#2FBF66", "#86EFAC", "#143A26"),
        ["rose"] = ("#FF7BA6", "#E05C87", "#FFB0C8", "#3A1624"),
        ["orange"] = ("#FFA94D", "#E68F33", "#FFC98A", "#3A2812"),
    };

    private static readonly Dictionary<string, (string Accent, string Hover, string Dark, string Soft)> ContrastAccents = new()
    {
        // В Contrast «Багровый» исторически выглядит тёплым янтарным —
        // это дефолтный акцент темы, поэтому он подписан как «Тёплый».
        ["crimson"] = ("#FFB777", "#E89F5C", "#FFD9B8", "#302115"),
        ["violet"] = ("#C6A8FF", "#AA8BEA", "#E1D1FF", "#241C33"),
        ["blue"] = ("#6FB6FF", "#4E97E5", "#A8C7FA", "#132437"),
        ["green"] = ("#7BE8C1", "#5CCBA4", "#B8FFF0", "#102927"),
        ["rose"] = ("#FF8FB3", "#E66F94", "#FFBBD0", "#33141E"),
        ["orange"] = ("#F59E42", "#D9872F", "#FFC98A", "#38230F"),
    };

    public static string Current { get; private set; } = "sweetch";
    public static string CurrentAccent { get; private set; } = "crimson";

    public static event EventHandler? ThemeChanged;
    private static bool _applied;
    private static string _lastKey = string.Empty;
    private static ResourceDictionary? _customDictionary;
    private static Color? _accentSoftBaseColor;
    private static readonly Dictionary<string, Color> OpaqueBrushColors = new(StringComparer.Ordinal);
    private static int _lastTransparency = -1;
    private static int _currentFontScale = 100;

    public static double ScaleFont(double baseSize) =>
        baseSize * Math.Clamp(_currentFontScale, 75, 150) / 100.0;

    /// <summary>Применяет тему из настроек. Возвращает true, если палитра изменилась.</summary>
    public static bool Apply(AppSettings settings)
    {
        var resolved = Resolve(settings.Theme);
        var accent = settings.ThemeAccent ?? "crimson";
        var key = resolved == "custom"
            ? $"{CustomKey(settings)}|{GetFontName(settings, resolved)}|{GetFontScale(settings, resolved)}"
            : $"{resolved}|{accent}|{GetFontName(settings, resolved)}|{GetFontScale(settings, resolved)}";
        if (_applied && string.Equals(key, _lastKey, StringComparison.Ordinal))
        {
            return false;
        }

        _applied = true;
        _lastTransparency = -1;
        Current = resolved;
        CurrentAccent = resolved == "custom" ? settings.CustomAccentColor : accent;

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        for (var i = dictionaries.Count - 1; i >= 0; i--)
        {
            var source = dictionaries[i].Source?.OriginalString ?? string.Empty;
            if (Names.Any(n => source.EndsWith($"{n}.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                dictionaries.RemoveAt(i);
            }
        }

        if (_customDictionary is not null)
        {
            dictionaries.Remove(_customDictionary);
            _customDictionary = null;
        }

        _accentSoftBaseColor = null;
        if (resolved == "custom")
        {
            _accentSoftBaseColor = BuildCustomColors(settings).AccentSoft;
            var dictionary = BuildCustomDictionary(settings);
            dictionaries.Add(dictionary);
            _customDictionary = dictionary;
        }
        else
        {
            var file = resolved switch
            {
                "light" => "Light",
                "dark" => "Dark",
                "cream" => "Cream",
                "creamdark" => "CreamDark",
                "mimose" => "Mimose",
                _ => "Sweetch",
            };

            var replacement = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Themes/{file}.xaml", UriKind.Absolute),
            };

            if (resolved is "cream" or "creamdark")
            {
                dictionaries.Add(replacement);
            }
            else
            {
                dictionaries.Insert(0, replacement);
            }
        }

        ApplySurfaceResources(resolved, settings);

        // Прямые значения в Application.Resources перекрывают merged-словари,
        // поэтому старые акценты нужно убрать перед применением новой темы.
        var resources = Application.Current.Resources;
        foreach (var resourceKey in AccentResourceKeys)
        {
            resources.Remove(resourceKey);
        }

        if (resolved is "cream" or "creamdark")
        {
            var palette = resolved == "cream"
                ? CreamAccents.TryGetValue(accent, out var cream) ? cream : CreamAccents["crimson"]
                : CreamDarkAccents.TryGetValue(accent, out var darkCream) ? darkCream : CreamDarkAccents["crimson"];

            var softColor = ParseColor(palette.Soft, Colors.Transparent);
            _accentSoftBaseColor = softColor;
            resources["AccentBrush"] = Brush(palette.Accent);
            resources["AccentHoverBrush"] = Brush(palette.Hover);
            resources["AccentDarkBrush"] = Brush(palette.Dark);
            resources["AccentSoftBrush"] = Brush(softColor);

            if (resolved == "creamdark")
            {
                resources["BadgeAdminBgBrush"] = Brush(palette.Soft);
                resources["BadgeAdminFgBrush"] = Brush(palette.Dark);
            }
        }
        else if (resolved is "sweetch" or "mimose")
        {
            var map = resolved == "mimose" ? ContrastAccents : RoseAccents;
            var palette = map.TryGetValue(accent, out var themed)
                ? themed
                : resolved == "mimose" ? ContrastAccents["orange"] : RoseAccents["crimson"];

            var accentColor = ParseColor(palette.Accent, Colors.Transparent);
            var softColor = ParseColor(palette.Soft, Colors.Transparent);
            _accentSoftBaseColor = softColor;
            resources["AccentBrush"] = Brush(accentColor);
            resources["AccentHoverBrush"] = Brush(palette.Hover);
            resources["AccentDarkBrush"] = Brush(palette.Dark);
            resources["AccentSoftBrush"] = Brush(softColor);
            resources["OnAccentBrush"] = Brush(OnAccentFor(accentColor));
        }
        else if (resolved is "light" or "dark" && Accents.TryGetValue(accent, out var colors))
        {
            var accentColor = resolved == "light" ? colors.Light : colors.Dark;
            var accentDark = resolved == "light" ? colors.LightDark : colors.DarkDark;
            var accentSoft = resolved == "light" ? colors.LightSoft : colors.DarkSoft;

            var softColor = ParseColor(accentSoft, Colors.Transparent);
            _accentSoftBaseColor = softColor;
            resources["AccentBrush"] = Brush(accentColor);
            resources["AccentHoverBrush"] = Darken(accentColor);
            resources["AccentDarkBrush"] = Brush(accentDark);
            resources["AccentSoftBrush"] = Brush(softColor);
            resources["BadgeAdminBgBrush"] = Brush(softColor);
            resources["BadgeAdminFgBrush"] = Brush(accentDark);
        }

        ApplyInterfaceTransparency(settings.UiTransparency);
        _lastKey = key;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Делает поверхности разделов и вкладок полупрозрачными, сохраняя
    /// исходный цвет текущей темы. 0 — плотные поверхности, 75 — максимальная
    /// прозрачность (25% непрозрачности).
    /// </summary>
    public static void ApplyInterfaceTransparency(int transparency)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        transparency = Math.Clamp(transparency, 0, 75);
        if (transparency == _lastTransparency && OpaqueBrushColors.Count > 0)
        {
            // Значение не изменилось — не переставляем DynamicResource-кисти
            // и не заставляем WPF перерешать все привязки в дереве.
            return;
        }

        _lastTransparency = transparency;
        var resources = app.Resources;
        foreach (var key in TransparencyBrushKeys)
        {
            resources.Remove(key);
        }

        var baseColors = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (var key in TransparencyBrushKeys)
        {
            if (key == "AccentSoftBrush" && _accentSoftBaseColor.HasValue)
            {
                baseColors[key] = _accentSoftBaseColor.Value;
                continue;
            }

            if (app.TryFindResource(key) is SolidColorBrush source)
            {
                baseColors[key] = source.Color;
            }
        }

        // Запоминаем непрозрачные цвета для всплывающих окон и меню:
        // они не должны наследовать прозрачность разделов основного окна.
        OpaqueBrushColors.Clear();
        foreach (var (key, color) in baseColors)
        {
            OpaqueBrushColors[key] = Color.FromArgb(255, color.R, color.G, color.B);
        }

        if (transparency <= 0)
        {
            // AccentSoftBrush — часть акцентной палитры, а не поверхности темы.
            // Возвращаем сохранённый цвет выбранного акцента, иначе кнопки и
            // выделения откатываются к базовому багровому цвету темы.
            if (_accentSoftBaseColor.HasValue)
            {
                resources["AccentSoftBrush"] = Brush(_accentSoftBaseColor.Value);
            }

            return;
        }

        var opacity = 1.0 - transparency / 100.0;
        foreach (var (key, color) in baseColors)
        {
            var alpha = (byte)Math.Clamp((int)Math.Round(color.A * opacity), 0, 255);
            resources[key] = Brush(Color.FromArgb(alpha, color.R, color.G, color.B));
        }
    }

    /// <summary>
    /// Переопределяет кисти поверхностей в локальных ресурсах окна/попапа
    /// непрозрачными цветами текущей темы. Нужно, чтобы диалоги, сообщения и
    /// выпадающие меню оставались читаемыми при включённой прозрачности разделов.
    /// </summary>
    public static void ApplyOpaqueWindowResources(ResourceDictionary resources)
    {
        if (resources is null || OpaqueBrushColors.Count == 0)
        {
            return;
        }

        foreach (var (key, color) in OpaqueBrushColors)
        {
            resources[key] = Brush(color);
        }
    }

    public static Color GetResourceColor(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is SolidColorBrush brush)
        {
            return brush.Color;
        }

        return fallback;
    }

    public static Color GetAccentColor() =>
        GetResourceColor("AccentBrush", Color.FromRgb(0xCD, 0xB9, 0xFF));

    public static Color GetBackgroundColor() =>
        GetResourceColor("BgBrush", Color.FromRgb(0x0F, 0x0F, 0x12));

    public static bool IsLightBase => Luminance(GetBackgroundColor()) > 0.58;

    public static string Resolve(string theme) => theme switch
    {
        "light" => "light",
        "dark" => "dark",
        "cream" => "cream",
        "creamdark" => "creamdark",
        "custom" => "custom",
        "mimose" => "mimose",
        "auto" => DetectSystemTheme(),
        _ => "sweetch",
    };


    public static string DisplayName(string theme) => Resolve(theme) switch
    {
        "sweetch" => "Rose",
        "light" => "Светлая",
        "cream" => "Cream",
        "creamdark" => "Cream Dark",
        "dark" => "Тёмная",
        "mimose" => "Contrast",
        "custom" => "Своя тема",
        _ => "Rose",
    };


    /// <summary>Параметры для мини-предпросмотра своей темы.</summary>
    public static ThemePreview Preview(AppSettings settings)
    {
        var colors = BuildCustomColors(settings);
        var theme = Resolve(settings.Theme);
        var font = ResolveFontFamily(GetFontName(settings, theme));
        var scale = GetFontScale(settings, theme) / 100.0;
        var radius = Math.Clamp(settings.CustomRadius, 0, 24);

        return new ThemePreview(
            Brush(colors.Background),
            Brush(colors.Card),
            Brush(colors.Line),
            Brush(colors.Text),
            Brush(colors.Muted),
            Brush(colors.Accent),
            Brush(colors.OnAccent),
            Brush(colors.AccentSoft),
            Brush(colors.InputBg),
            Brush(colors.InputBorder),
            font,
            scale,
            new CornerRadius(radius),
            new CornerRadius(Math.Max(2, radius - 3)));
    }

    /// <summary>Цвет точки-подсказки акцента для текущей темы.</summary>
    public static SolidColorBrush AccentPreviewBrush(string accent)
    {
        string hex;
        switch (Current)
        {
            case "cream":
            case "creamdark":
            {
                var map = Current == "cream" ? CreamAccents : CreamDarkAccents;
                hex = map.TryGetValue(accent, out var palette) ? palette.Accent : "#C23B22";
                break;
            }

            case "light":
            case "dark":
            {
                hex = Accents.TryGetValue(accent, out var colors)
                    ? Current == "light" ? colors.Light : colors.Dark
                    : "#6750A4";
                break;
            }

            default:
            {
                var map = Current == "mimose" ? ContrastAccents : RoseAccents;
                hex = map.TryGetValue(accent, out var palette)
                    ? palette.Accent
                    : Current == "mimose" ? "#FFB777" : "#E11D2E";
                break;
            }
        }

        return Brush(ParseColor(hex, Colors.Transparent));
    }

    public static Color ParseColor(string? value, Color fallback)    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            try
            {
                var parsed = ColorConverter.ConvertFromString(value.Trim());
                if (parsed is Color color)
                {
                    return color;
                }
            }
            catch (Exception)
            {
                // Некорректный HEX — используем запасной цвет.
            }
        }

        return fallback;
    }

    private static string CustomKey(AppSettings settings) =>
        string.Join(
            '|',
            "custom",
            settings.CustomBase ?? "dark",
            settings.CustomBackground ?? string.Empty,
            settings.CustomSurface ?? string.Empty,
            settings.CustomAccentColor ?? string.Empty,
            settings.CustomFont ?? string.Empty,
            Math.Clamp(settings.CustomTextScale, 75, 150),
            Math.Clamp(settings.CustomRadius, 0, 24));

    private sealed record CustomColors(
        Color Background,
        Color Sidebar,
        Color Card,
        Color Line,
        Color CardBorder,
        Color Text,
        Color Muted,
        Color Accent,
        Color OnAccent,
        Color AccentHover,
        Color AccentDark,
        Color AccentSoft,
        Color Header,
        Color Soft,
        Color Tile,
        Color InputBg,
        Color InputBorder,
        Color Button,
        Color GhostBorder,
        Color GhostHover,
        Color LogBg,
        Color LogText,
        Color LogMuted,
        Color LogButton,
        Color LogButtonHover,
        Color Success,
        Color SuccessBg,
        Color Warning,
        Color WarningBg,
        Color Danger,
        Color DangerBg,
        Color BadgeNoAdminBg,
        Color BadgeNoAdminFg,
        Color CheckBorder,
        Color DisabledFg,
        Color ScrollThumb);

    private static CustomColors BuildCustomColors(AppSettings settings)
    {
        var isDark = !string.Equals(settings.CustomBase, "light", StringComparison.OrdinalIgnoreCase);
        var rawBackground = ParseColor(
            settings.CustomBackground,
            isDark ? Color.FromRgb(0x14, 0x12, 0x18) : Color.FromRgb(0xF5, 0xF1, 0xF7));
        var accent = ParseColor(
            settings.CustomAccentColor,
            Color.FromRgb(0xE0, 0x70, 0x5B));

        // Слишком светлый фон в тёмной теме делает текст нечитаемым,
        // а слишком тёмный в светлой — наоборот. Мягко подтягиваем его.
        var background = isDark
            ? Luminance(rawBackground) > 0.42
                ? Blend(rawBackground, Colors.Black, 0.45)
                : rawBackground
            : Luminance(rawBackground) < 0.72
                ? Blend(rawBackground, Colors.White, 0.55)
                : rawBackground;

        var neutral = isDark
            ? Color.FromRgb(0x15, 0x14, 0x19)
            : Color.FromRgb(0xF8, 0xF6, 0xFA);

        // Цвет окон и карточек. Если не задан — выводим нейтральную
        // поверхность из фона, как раньше.
        Color card;
        if (!string.IsNullOrWhiteSpace(settings.CustomSurface))
        {
            var rawSurface = ParseColor(
                settings.CustomSurface,
                isDark ? Color.FromRgb(0x1C, 0x1C, 0x21) : Color.FromRgb(0xFF, 0xFF, 0xFF));
            card = isDark
                ? Luminance(rawSurface) > 0.28
                    ? Blend(rawSurface, Color.FromRgb(0x18, 0x18, 0x1D), 0.82)
                    : rawSurface
                : Luminance(rawSurface) < 0.55
                    ? Blend(rawSurface, Colors.White, 0.76)
                    : rawSurface;

            if (card == background)
            {
                card = Blend(card, isDark ? Colors.White : Colors.Black, 0.07);
            }
        }
        else
        {
            card = Blend(background, neutral, isDark ? 0.70 : 0.84);
        }

        // Поверхности делаем заметно нейтральнее фона, иначе получается
        // монохромное «всё в один цвет» и выглядит вырвиглазно.
        var sidebar = Blend(background, card, isDark ? 0.55 : 0.70);
        var line = isDark ? Blend(card, Colors.White, 0.18) : Blend(card, Colors.Black, 0.14);
        var text = isDark
            ? Color.FromRgb(0xEE, 0xEB, 0xF2)
            : Color.FromRgb(0x1C, 0x1A, 0x20);
        var muted = Blend(text, card, isDark ? 0.42 : 0.55);
        var soft = Blend(card, neutral, isDark ? 0.28 : 0.35);
        var tile = Blend(card, neutral, isDark ? 0.16 : 0.22);
        var inputBg = Blend(card, isDark ? Colors.White : Colors.Black, isDark ? 0.09 : 0.06);
        var inputBorder = isDark
            ? Blend(card, Colors.White, 0.34)
            : Blend(card, Colors.Black, 0.30);
        var button = Blend(card, isDark ? Colors.White : Colors.Black, isDark ? 0.13 : 0.08);
        var ghostBorder = inputBorder;
        var ghostHover = Blend(card, isDark ? Colors.White : Colors.Black, isDark ? 0.07 : 0.04);

        var onAccent = OnAccentFor(accent);
        var accentHover = isDark ? Lighten(accent, 0.12) : Darken(accent, 0.14);
        var accentDark = isDark ? Lighten(accent, 0.38) : Darken(accent, 0.28);
        var accentSoft = isDark
            ? Blend(accent, background, 0.78)
            : Blend(accent, card, 0.82);

        var success = isDark ? Color.FromRgb(0x7D, 0xDB, 0x8F) : Color.FromRgb(0x14, 0x6C, 0x2E);
        var warning = isDark ? Color.FromRgb(0xF5, 0xD0, 0x6F) : Color.FromRgb(0x7A, 0x59, 0x00);
        var danger = isDark ? Color.FromRgb(0xF2, 0xB8, 0xB5) : Color.FromRgb(0xB3, 0x26, 0x1E);
        var successBg = isDark ? Blend(success, background, 0.80) : Blend(success, card, 0.82);
        var warningBg = isDark ? Blend(warning, background, 0.80) : Blend(warning, card, 0.82);
        var dangerBg = isDark ? Blend(danger, background, 0.80) : Blend(danger, card, 0.82);

        return new CustomColors(
            background, sidebar, card, line, line, text, muted,
            accent, onAccent, accentHover, accentDark, accentSoft,
            sidebar, soft, tile, inputBg, inputBorder, button, ghostBorder, ghostHover,
            card,
            text, muted,
            Blend(card, isDark ? Colors.White : Colors.Black, isDark ? 0.12 : 0.07),
            Blend(card, isDark ? Colors.White : Colors.Black, isDark ? 0.18 : 0.12),
            success, successBg, warning, warningBg, danger, dangerBg,
            dangerBg, danger, inputBorder,
            isDark ? Blend(card, Colors.White, 0.52) : Blend(card, Colors.Black, 0.42),
            isDark ? Blend(card, Colors.White, 0.34) : Blend(card, Colors.Black, 0.34));
    }

    private static ResourceDictionary BuildCustomDictionary(AppSettings settings)
    {
        var c = BuildCustomColors(settings);
        var dictionary = new ResourceDictionary();
        void Add(string key, Color color) => dictionary[key] = Brush(color);

        Add("BgBrush", c.Background);
        Add("SidebarBrush", c.Sidebar);
        Add("CardBrush", c.Card);
        Add("LineBrush", c.Line);
        Add("CardBorderBrush", c.CardBorder);
        Add("TextBrush", c.Text);
        Add("MutedBrush", c.Muted);

        Add("AccentBrush", c.Accent);
        Add("OnAccentBrush", c.OnAccent);
        Add("AccentHoverBrush", c.AccentHover);
        Add("AccentDarkBrush", c.AccentDark);
        Add("AccentSoftBrush", c.AccentSoft);
        Add("SuccessBrush", c.Success);
        Add("SuccessBgBrush", c.SuccessBg);
        Add("WarningBrush", c.Warning);
        Add("WarningBgBrush", c.WarningBg);
        Add("DangerBrush", c.Danger);
        Add("DangerBgBrush", c.DangerBg);

        Add("HeaderBgBrush", c.Header);
        Add("HeaderMutedBrush", c.Muted);
        Add("SoftBrush", c.Soft);
        Add("TileBrush", c.Tile);
        Add("InputBgBrush", c.InputBg);
        Add("InputBorderBrush", c.InputBorder);
        Add("BtnBrush", c.Button);
        Add("GhostBorderBrush", c.GhostBorder);
        Add("GhostHoverBrush", c.GhostHover);

        Add("LogBgBrush", c.LogBg);
        Add("LogTextBrush", c.LogText);
        Add("LogMutedBrush", c.LogMuted);
        Add("LogButtonBrush", c.LogButton);
        Add("LogButtonHoverBrush", c.LogButtonHover);

        Add("BadgeAdminBgBrush", c.AccentSoft);
        Add("BadgeAdminFgBrush", c.AccentDark);
        Add("BadgeNoAdminBgBrush", c.BadgeNoAdminBg);
        Add("BadgeNoAdminFgBrush", c.BadgeNoAdminFg);

        Add("CheckBorderBrush", c.CheckBorder);
        Add("BtnDisabledFgBrush", c.DisabledFg);
        Add("ScrollThumbBrush", c.ScrollThumb);

        var radius = Math.Clamp(settings.CustomRadius, 0, 24);
        dictionary["PlayerButtonRadius"] = new CornerRadius(radius);
        dictionary["PlayerPlayRadius"] = new CornerRadius(Math.Min(28, radius + 4));
        return dictionary;
    }

    private static readonly string[] RadiusKeys =
    [
        "PanelRadius",
        "PanelRadiusCompact",
        "TileRadius",
        "ControlRadius",
        "SmallRadius",
        "TinyRadius",
        "MenuRadius",
        "CheckRadius",
    ];

    /// <summary>
    /// Шрифт заголовков и радиусы поверхностей. Храним их локально в
    /// Application.Resources, чтобы при переключении темы значения гарантированно
    /// обновлялись, а не оставались от предыдущей темы.
    /// </summary>
    private static void ApplySurfaceResources(string theme, AppSettings settings)
    {
        var resources = Application.Current.Resources;
        resources.Remove("AppFont");
        resources.Remove("DisplayFont");
        foreach (var key in RadiusKeys)
        {
            resources.Remove(key);
        }

        var font = ResolveFontFamily(GetFontName(settings, theme));
        resources["AppFont"] = font;
        resources["DisplayFont"] = font;
        _currentFontScale = GetFontScale(settings, theme);
        ApplyFontSizes(_currentFontScale);

        if (theme == "custom")
        {
            var radius = Math.Clamp(settings.CustomRadius, 0, 24);
            resources["PanelRadius"] = new CornerRadius(radius + 4);
            resources["PanelRadiusCompact"] = new CornerRadius(radius + 2);
            resources["TileRadius"] = new CornerRadius(radius);
            resources["ControlRadius"] = new CornerRadius(radius);
            resources["SmallRadius"] = new CornerRadius(Math.Max(2, radius - 2));
            resources["TinyRadius"] = new CornerRadius(Math.Max(2, radius - 3));
            resources["MenuRadius"] = new CornerRadius(Math.Max(2, radius - 4));
            resources["CheckRadius"] = new CornerRadius(Math.Max(1, radius / 3));
            return;
        }

        if (theme is "cream" or "creamdark")
        {
            foreach (var key in RadiusKeys)
            {
                resources[key] = new CornerRadius(2);
            }

            return;
        }

        if (theme == "mimose")
        {
            resources["PanelRadius"] = new CornerRadius(24);
            resources["PanelRadiusCompact"] = new CornerRadius(20);
            resources["TileRadius"] = new CornerRadius(18);
            resources["ControlRadius"] = new CornerRadius(16);
            resources["SmallRadius"] = new CornerRadius(12);
            resources["TinyRadius"] = new CornerRadius(10);
            resources["MenuRadius"] = new CornerRadius(12);
            resources["CheckRadius"] = new CornerRadius(6);
            return;
        }

        resources["PanelRadius"] = new CornerRadius(14);
        resources["PanelRadiusCompact"] = new CornerRadius(12);
        resources["TileRadius"] = new CornerRadius(10);
        resources["ControlRadius"] = new CornerRadius(10);
        resources["SmallRadius"] = new CornerRadius(8);
        resources["TinyRadius"] = new CornerRadius(7);
        resources["MenuRadius"] = new CornerRadius(6);
        resources["CheckRadius"] = new CornerRadius(3);
    }

    public static string DefaultFontName(string theme) => theme switch
    {
        "cream" or "creamdark" => "Bahnschrift",
        "mimose" => "Inter",
        _ => "Google Sans",
    };

    public static string GetFontName(AppSettings settings, string theme)
    {
        var resolved = Resolve(theme);
        if (resolved == "custom"
            && string.IsNullOrWhiteSpace(settings.CustomFont)
            && !settings.ThemeFonts.ContainsKey(resolved))
        {
            return "Google Sans";
        }

        if (settings.ThemeFonts.TryGetValue(resolved, out var selected)
            && !string.IsNullOrWhiteSpace(selected))
        {
            return selected;
        }

        if (resolved == "custom" && !string.IsNullOrWhiteSpace(settings.CustomFont))
        {
            return settings.CustomFont;
        }

        return DefaultFontName(resolved);
    }

    public static int GetFontScale(AppSettings settings, string theme)
    {
        var resolved = Resolve(theme);
        if (settings.ThemeFontSizes.TryGetValue(resolved, out var selected))
        {
            return Math.Clamp(selected, 75, 150);
        }

        return resolved == "custom"
            ? Math.Clamp(settings.CustomTextScale, 75, 150)
            : 100;
    }

    public static FontFamily ResolveFontFamily(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || string.Equals(name, "Google Sans", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily(
                new Uri("pack://application:,,,/"),
                "./Assets/Fonts/#Google Sans");
        }

        if (string.Equals(name, "Inter", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily(
                new Uri("pack://application:,,,/"),
                "./Assets/Fonts/#Inter");
        }

        if (string.Equals(name, "Minecraft Rus", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Minecraft", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily(
                new Uri("pack://application:,,,/"),
                "./Assets/Fonts/#Minecraft Rus");
        }

        return new FontFamily(name);
    }

    private static readonly (string Key, double Base)[] FontSizeResources =
    {
        ("FontSize8_5", 8.5),
        ("FontSize9", 9),
        ("FontSize9_5", 9.5),
        ("FontSize10", 10),
        ("FontSize10_5", 10.5),
        ("FontSize11", 11),
        ("FontSize11_5", 11.5),
        ("FontSize12", 12),
        ("FontSize12_5", 12.5),
        ("FontSize13", 13),
        ("FontSize13_5", 13.5),
        ("FontSize14", 14),
        ("FontSize15", 15),
        ("FontSize16", 16),
        ("FontSize17", 17),
        ("FontSize18", 18),
        ("FontSize19", 19),
        ("FontSize20", 20),
        ("FontSize21", 21),
        ("FontSize22", 22),
        ("FontSize24", 24),
        ("FontSize25", 25),
        ("FontSize26", 26),
        ("FontSize28", 28),
        ("FontSize29", 29),
        ("FontSize30", 30),
        ("FontSize38", 38),
        ("FontSize44", 44),
        ("FontSize52", 52),
        ("FontSize74", 74),
    };

    private static void ApplyFontSizes(int scale)
    {
        var multiplier = Math.Clamp(scale, 75, 150) / 100.0;
        var resources = Application.Current.Resources;
        foreach (var (key, @base) in FontSizeResources)
        {
            resources[key] = @base * multiplier;
        }
    }

    private static SolidColorBrush Brush(string hex) => Brush(ParseColor(hex, Colors.Transparent));

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Darken(string hex) => Brush(Darken(ParseColor(hex, Colors.Transparent)));

    private static Color Darken(Color color) => Blend(color, Colors.Black, 0.20);

    private static Color Lighten(Color color, double amount) => Blend(color, Colors.White, amount);

    private static Color Darken(Color color, double amount) => Blend(color, Colors.Black, amount);

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        static byte Mix(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);
        return Color.FromRgb(
            Mix(from.R, to.R, amount),
            Mix(from.G, to.G, amount),
            Mix(from.B, to.B, amount));
    }

    private static Color OnAccentFor(Color accent)
    {
        var luminance = RelativeLuminance(accent);
        var contrastWhite = 1.05 / (luminance + 0.05);
        var contrastBlack = (luminance + 0.05) / 0.05;
        return contrastBlack >= contrastWhite
            ? Color.FromRgb(0x1A, 0x12, 0x08)
            : Colors.White;
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var normalized = value / 255.0;
            return normalized <= 0.03928
                ? normalized / 12.92
                : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R)
               + 0.7152 * Channel(color.G)
               + 0.0722 * Channel(color.B);
    }

    private static double Luminance(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;

    private static string DetectSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return Convert.ToInt32(value ?? 1) == 1 ? "light" : "dark";
        }
        catch (Exception)
        {
            return "light";
        }
    }
}

public sealed record ThemePreview(
    SolidColorBrush Background,
    SolidColorBrush Surface,
    SolidColorBrush Border,
    SolidColorBrush Text,
    SolidColorBrush Muted,
    SolidColorBrush Accent,
    SolidColorBrush OnAccent,
    SolidColorBrush AccentSoft,
    SolidColorBrush Input,
    SolidColorBrush InputBorder,
    FontFamily Font,
    double Scale,
    CornerRadius Radius,
    CornerRadius SmallRadius);
