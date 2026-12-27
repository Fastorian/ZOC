using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Zoc.App.ViewModels;

namespace Zoc.App.Controls;

public partial class SpeedControl : UserControl
{
    private const double ExpandedWidth = 200;

    public SpeedControl()
    {
        InitializeComponent();
        // Свойства IconSize/GlyphSize задаются из родительского XAML уже после
        // конструктора, поэтому применяем их, когда элемент полностью загружен.
        Loaded += (_, _) =>
        {
            IconButton.Width = IconSize;
            IconButton.Height = IconSize;
            IconGlyph.Width = GlyphSize;
            IconGlyph.Height = GlyphSize;
        };
    }

    /// <summary>Размер кнопки-спидометра в свёрнутом состоянии.</summary>
    public double IconSize { get; set; } = 30;

    /// <summary>Размер самого значка внутри кнопки.</summary>
    public double GlyphSize { get; set; } = 15;

    private void Expander_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) =>
        SetExpanded(true);

    private void Expander_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) =>
        SetExpanded(false);

    private void SetExpanded(bool expanded)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(expanded ? 180 : 150);

        IconButton.BeginAnimation(
            FrameworkElement.WidthProperty,
            new DoubleAnimation(expanded ? 0 : IconSize, duration) { EasingFunction = ease });
        IconButton.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(expanded ? 0 : 1, duration) { EasingFunction = ease });
        OptionsHost.BeginAnimation(
            FrameworkElement.MaxWidthProperty,
            new DoubleAnimation(expanded ? ExpandedWidth : 0, duration) { EasingFunction = ease });
        OptionsHost.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(expanded ? 1 : 0, duration) { EasingFunction = ease });
    }

    private void SpeedOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: var tag } && DataContext is MusicPlayerViewModel player)
        {
            player.SelectSpeed(Convert.ToDouble(tag));
        }

        SetExpanded(false);
        e.Handled = true;
    }
}
