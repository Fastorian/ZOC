using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Zoc.App;

/// <summary>Small prompt that asks how strongly the result should be compressed.</summary>
public sealed class ConverterCompressDialog : Window
{
    private readonly Slider _slider;
    private readonly TextBlock _value;

    private ConverterCompressDialog(string title, string hint, int initial)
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
        initial = Math.Clamp(initial, 10, 90);

        _value = new TextBlock
        {
            Text = initial + "%",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(15),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _slider = new Slider
        {
            Minimum = 10,
            Maximum = 90,
            Value = initial,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Margin = new Thickness(0, 10, 0, 0),
        };
        _slider.ValueChanged += (_, _) => _value.Text = ((int)_slider.Value) + "%";

        var header = new Grid();
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(19),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(_value);

        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5),
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });
        panel.Children.Add(_slider);
        panel.Children.Add(new TextBlock
        {
            Text = "Больше — меньше файл, но ниже качество.",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(11),
            Opacity = 0.65,
            Margin = new Thickness(0, 4, 0, 0),
        });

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
            Content = "Сжать",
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
            Percent = (int)_slider.Value;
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
    }

    public int Percent { get; private set; } = 50;

    public static int? Ask(string title, string hint, int initial = 50)
    {
        if (Application.Current is null)
        {
            return Math.Clamp(initial, 10, 90);
        }

        var dialog = new ConverterCompressDialog(title, hint, initial);
        var owner = Application.Current.MainWindow;
        if (owner is not null
            && !ReferenceEquals(owner, dialog)
            && owner.IsVisible
            && owner.WindowState != WindowState.Minimized)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dialog.Topmost = true;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }

        return dialog.ShowDialog() == true ? dialog.Percent : null;
    }
}
