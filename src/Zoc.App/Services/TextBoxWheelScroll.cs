using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Zoc.App.Services;

/// <summary>
/// Увеличивает шаг прокрутки колёсиком для многострочных редакторов.
/// По умолчанию WPF прокручивает 3 строки — здесь задаём своё число.
/// </summary>
public static class TextBoxWheelScroll
{
    public static readonly DependencyProperty LinesPerNotchProperty =
        DependencyProperty.RegisterAttached(
            "LinesPerNotch",
            typeof(int),
            typeof(TextBoxWheelScroll),
            new PropertyMetadata(0, OnLinesPerNotchChanged));

    public static int GetLinesPerNotch(DependencyObject element) =>
        (int)element.GetValue(LinesPerNotchProperty);

    public static void SetLinesPerNotch(DependencyObject element, int value) =>
        element.SetValue(LinesPerNotchProperty, value);

    private static void OnLinesPerNotchChanged(
        DependencyObject element,
        DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox textBox)
        {
            return;
        }

        var handler = new MouseWheelEventHandler(OnPreviewMouseWheel);
        textBox.RemoveHandler(UIElement.PreviewMouseWheelEvent, handler);
        if (e.NewValue is int lines && lines > 0)
        {
            // handledEventsToo: TextBox сам обрабатывает колесо и помечает событие.
            textBox.AddHandler(UIElement.PreviewMouseWheelEvent, handler, handledEventsToo: true);
        }
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not TextBox textBox || e.Delta == 0)
        {
            return;
        }

        var lines = GetLinesPerNotch(textBox);
        if (lines <= 0)
        {
            return;
        }

        var viewer = FindScrollViewer(textBox);
        if (viewer is null || viewer.ScrollableHeight <= 0)
        {
            return;
        }

        // Точная высота строки именно этим шрифтом (в DIP).
        var lineHeight = MeasureLineHeight(textBox);
        if (lineHeight <= 0)
        {
            lineHeight = textBox.FontSize * 1.35;
        }

        var notches = e.Delta / 120.0;
        var offset = viewer.VerticalOffset - notches * lines * lineHeight;
        viewer.ScrollToVerticalOffset(Math.Max(0, offset));
        e.Handled = true;
    }

    private static double MeasureLineHeight(TextBox textBox)
    {
        try
        {
            var typeface = new Typeface(
                textBox.FontFamily,
                textBox.FontStyle,
                textBox.FontWeight,
                textBox.FontStretch);
            var dpi = VisualTreeHelper.GetDpi(textBox).PixelsPerDip;
            var formatted = new FormattedText(
                "X\nX",
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                textBox.FontSize,
                Brushes.Black,
                dpi);
            return formatted.Height / 2;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer viewer)
        {
            return viewer;
        }

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(parent, index));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
