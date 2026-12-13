using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Zoc.App;

/// <summary>Small prompt for the start/end of a trim operation.</summary>
public sealed class ConverterTrimDialog : Window
{
    private readonly TextBox _start;
    private readonly TextBox _end;

    public ConverterTrimDialog(string title, bool audio)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        SetResourceReference(FontFamilyProperty, "AppFont");
        SetResourceReference(ForegroundProperty, "TextBrush");

        _start = new TextBox
        {
            Text = "00:00:00",
            Height = 34,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _end = new TextBox
        {
            Text = string.Empty,
            Height = 34,
            Margin = new Thickness(0, 6, 0, 0),
        };
        if (Application.Current?.TryFindResource("InputBox") is Style inputStyle)
        {
            _start.Style = inputStyle;
            _end.Style = inputStyle;
        }

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(19),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Формат: мм:сс или чч:мм:сс. Пустой конец — до конца файла.",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5),
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock { Text = "Начало", FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5), Margin = new Thickness(0, 14, 0, 0) });
        panel.Children.Add(_start);
        panel.Children.Add(new TextBlock { Text = "Конец", FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5), Margin = new Thickness(0, 12, 0, 0) });
        panel.Children.Add(_end);
        if (audio)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Для аудио будет создан MP3 с выбранным фрагментом.",
                FontSize = Zoc.App.Services.ThemeService.ScaleFont(11),
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
            });
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        var cancel = new Button
        {
            Content = "Отмена",
            Padding = new Thickness(14, 7, 14, 7),
            IsCancel = true,
        };
        if (Application.Current?.TryFindResource("GhostButton") is Style ghost)
        {
            cancel.Style = ghost;
        }

        var ok = new Button
        {
            Content = "Обрезать",
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = true,
        };
        if (Application.Current?.TryFindResource("AccentButton") is Style accent)
        {
            ok.Style = accent;
        }

        cancel.Click += (_, _) => DialogResult = false;
        ok.Click += (_, _) =>
        {
            if (!TryParse(_start.Text, out var start))
            {
                return;
            }

            TimeSpan? end = null;
            if (!string.IsNullOrWhiteSpace(_end.Text))
            {
                if (!TryParse(_end.Text, out var parsed) || parsed <= start)
                {
                    return;
                }

                end = parsed;
            }

            Start = start;
            End = end;
            DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);

        var card = new Border
        {
            Padding = new Thickness(20),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
        card.SetResourceReference(Border.CornerRadiusProperty, "PanelRadius");
        Content = card;
        Loaded += (_, _) => _start.Focus();
    }

    public TimeSpan Start { get; private set; }

    public TimeSpan? End { get; private set; }

    private static bool TryParse(string text, out TimeSpan value)
    {
        text = (text ?? string.Empty).Trim();
        if (TimeSpan.TryParseExact(text, @"m\:s", CultureInfo.InvariantCulture, out value)
            || TimeSpan.TryParseExact(text, @"mm\:ss", CultureInfo.InvariantCulture, out value)
            || TimeSpan.TryParseExact(text, @"h\:mm\:ss", CultureInfo.InvariantCulture, out value)
            || TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out value))
        {
            return value >= TimeSpan.Zero;
        }

        return false;
    }
}
