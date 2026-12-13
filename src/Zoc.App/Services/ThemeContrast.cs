using System;
using System.Windows.Media;

namespace Zoc.App.Services;

/// <summary>Picks a readable text brush even if a theme supplies a low-contrast pair.</summary>
public static class ThemeContrast
{
    private static readonly Brush Black = Frozen(Colors.Black);
    private static readonly Brush White = Frozen(Colors.White);

    public static Brush Text(Brush preferred, Brush background) =>
        Ensure(preferred, background, 4.5);

    public static Brush Muted(Brush preferred, Brush background) =>
        Ensure(preferred, background, 4.5);

    private static Brush Ensure(Brush preferred, Brush background, double minimum)
    {
        if (preferred is not SolidColorBrush foreground
            || background is not SolidColorBrush backdrop)
        {
            return preferred;
        }

        var backgroundLuminance = Luminance(backdrop.Color);
        if (Contrast(foreground.Color, backgroundLuminance) >= minimum)
        {
            return preferred;
        }

        var blackContrast = Contrast(Colors.Black, backgroundLuminance);
        var whiteContrast = Contrast(Colors.White, backgroundLuminance);
        return blackContrast >= whiteContrast ? Black : White;
    }

    private static double Contrast(Color color, double backgroundLuminance)
    {
        var foreground = Luminance(color);
        var lighter = Math.Max(foreground, backgroundLuminance);
        var darker = Math.Min(foreground, backgroundLuminance);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R)
               + 0.7152 * Channel(color.G)
               + 0.0722 * Channel(color.B);
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
