using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Zoc.App;

public partial class ColorPickerWindow : Window
{
    private static readonly string[] Presets =
    [
        "#FFFFFF", "#E6E0E9", "#B9B5C2", "#79747E", "#49454F", "#211F26", "#141218", "#000000",
        "#FF6B78", "#C62838", "#9E1B2B", "#5A1420", "#FFB86B", "#DFB36C", "#8B5000", "#3B2D16",
        "#7DDB8F", "#4A6B3A", "#146C2E", "#0B5224", "#7FA8CC", "#2F5D8A", "#0B57D0", "#0842A0",
        "#B49AD4", "#6A4C93", "#6750A4", "#4F378B", "#D98BA6", "#984061", "#C27790", "#6E2C49",
    ];

    private double _hue;
    private double _saturation = 1;
    private double _value = 1;
    private bool _updating;

    public ColorPickerWindow()
        : this(Color.FromRgb(0xE0, 0x70, 0x5B), "Выбор цвета")
    {
    }

    public ColorPickerWindow(Color initial, string title)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        SetColor(initial);
        BuildPresets();
    }

    public Color SelectedColor { get; private set; }

    public string SelectedHex => ToHex(SelectedColor);

    private void BuildPresets()
    {
        foreach (var hex in Presets)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var button = new Button
            {
                Style = (Style)FindResource("PickerSwatch"),
                Background = new SolidColorBrush(color),
                Tag = hex,
                ToolTip = hex,
            };
            button.Click += (_, _) => SetColor(color);
            PresetsPanel.Children.Add(button);
        }
    }

    private void SetColor(Color color)
    {
        var (h, s, v) = RgbToHsv(color);
        if (s > 0.0001)
        {
            _hue = h;
        }

        _saturation = s;
        _value = v;
        SelectedColor = color;
        UpdateUi(updateHex: true);
    }

    private void UpdateUi(bool updateHex)
    {
        var hueColor = HsvToRgb(_hue, 1, 1);
        SvArea.Background = new LinearGradientBrush(Colors.White, hueColor, 0);
        PreviewBox.Background = new SolidColorBrush(SelectedColor);

        PositionThumb(SvThumb, SvArea, _saturation, 1 - _value);
        PositionThumb(HueThumb, HueArea, _hue / 360.0, 0.5);

        if (updateHex && !_updating)
        {
            _updating = true;
            HexBox.Text = ToHex(SelectedColor);
            _updating = false;
        }
    }

    private static void PositionThumb(FrameworkElement thumb, FrameworkElement area, double xRatio, double yRatio)
    {
        var width = Math.Max(0, area.ActualWidth - thumb.Width);
        var height = Math.Max(0, area.ActualHeight - thumb.Height);
        Canvas.SetLeft(thumb, Math.Clamp(xRatio, 0, 1) * width);
        Canvas.SetTop(thumb, Math.Clamp(yRatio, 0, 1) * height);
    }

    private void UpdateFromSv(Point point)
    {
        var width = Math.Max(1, SvArea.ActualWidth - 1);
        var height = Math.Max(1, SvArea.ActualHeight - 1);
        _saturation = Math.Clamp(point.X / width, 0, 1);
        _value = 1 - Math.Clamp(point.Y / height, 0, 1);
        SelectedColor = HsvToRgb(_hue, _saturation, _value);
        UpdateUi(updateHex: true);
    }

    private void UpdateFromHue(Point point)
    {
        var width = Math.Max(1, HueArea.ActualWidth - 1);
        _hue = Math.Clamp(point.X / width, 0, 1) * 360.0;
        SelectedColor = HsvToRgb(_hue, _saturation, _value);
        UpdateUi(updateHex: true);
    }

    private void SvArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        SvArea.CaptureMouse();
        UpdateFromSv(e.GetPosition(SvArea));
        e.Handled = true;
    }

    private void SvArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && SvArea.IsMouseCaptured)
        {
            UpdateFromSv(e.GetPosition(SvArea));
        }
    }

    private void SvArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        SvArea.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void HueArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        HueArea.CaptureMouse();
        UpdateFromHue(e.GetPosition(HueArea));
        e.Handled = true;
    }

    private void HueArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && HueArea.IsMouseCaptured)
        {
            UpdateFromHue(e.GetPosition(HueArea));
        }
    }

    private void HueArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        HueArea.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SvArea_SizeChanged(object sender, SizeChangedEventArgs e) =>
        PositionThumb(SvThumb, SvArea, _saturation, 1 - _value);

    private void HueArea_SizeChanged(object sender, SizeChangedEventArgs e) =>
        PositionThumb(HueThumb, HueArea, _hue / 360.0, 0.5);

    private void HexBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyHex();
            e.Handled = true;
        }
    }

    private void HexBox_LostFocus(object sender, RoutedEventArgs e) => ApplyHex();

    private void ApplyHex()
    {
        if (_updating)
        {
            return;
        }

        if (TryParseHex(HexBox.Text, out var color))
        {
            SetColor(color);
        }
        else
        {
            HexBox.Text = ToHex(SelectedColor);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private static bool TryParseHex(string? text, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (!value.StartsWith('#'))
        {
            value = "#" + value;
        }

        if (value.Length != 7)
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }

        color = (Color)ColorConverter.ConvertFromString(value);
        return true;
    }

    private static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static Color HsvToRgb(double hue, double saturation, double value)
    {
        hue = ((hue % 360) + 360) % 360;
        saturation = Math.Clamp(saturation, 0, 1);
        value = Math.Clamp(value, 0, 1);

        var c = value * saturation;
        var x = c * (1 - Math.Abs((hue / 60.0) % 2 - 1));
        var m = value - c;

        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return Color.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static (double Hue, double Saturation, double Value) RgbToHsv(Color color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        double hue = 0;
        if (delta > 0.00001)
        {
            if (max == r)
            {
                hue = 60 * (((g - b) / delta) % 6);
            }
            else if (max == g)
            {
                hue = 60 * (((b - r) / delta) + 2);
            }
            else
            {
                hue = 60 * (((r - g) / delta) + 4);
            }
        }

        if (hue < 0)
        {
            hue += 360;
        }

        var saturation = max <= 0.00001 ? 0 : delta / max;
        return (hue, saturation, max);
    }
}
