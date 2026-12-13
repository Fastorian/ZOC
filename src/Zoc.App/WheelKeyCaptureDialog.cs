using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.Core;

namespace Zoc.App;

/// <summary>Captures a single key (or a lone modifier) for one of the converter wheels.</summary>
public sealed class WheelKeyCaptureDialog : Window
{
    private readonly TextBlock _preview;
    private readonly TextBlock _hint;

    public WheelKeyCaptureDialog(string current)
    {
        Title = "Горячая клавиша колеса";
        Width = 430;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        Focusable = true;
        SetResourceReference(FontFamilyProperty, "AppFont");
        SetResourceReference(ForegroundProperty, "TextBrush");

        _preview = new TextBlock
        {
            Text = WheelHotkey.DisplayName(current),
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(22),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _hint = new TextBlock
        {
            Text = "Нажмите одну клавишу: букву, цифру, F1–F24 или Shift/Ctrl/Alt.",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5),
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "Горячая клавиша колеса",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(19),
            FontWeight = FontWeights.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Эта клавиша открывает колесо, если нажать её во время перетаскивания файла.",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5),
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });

        var preview = new Border
        {
            Background = TryFindBrush("TileBrush"),
            BorderBrush = TryFindBrush("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = TryFindCornerRadius(),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 12, 0, 0),
            Child = _preview,
        };
        panel.Children.Add(preview);
        panel.Children.Add(_hint);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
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

        var none = new Button
        {
            Content = "Не назначать",
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(8, 0, 0, 0),
        };
        if (Application.Current?.TryFindResource("GhostButton") is Style ghost2)
        {
            none.Style = ghost2;
        }

        cancel.Click += (_, _) => DialogResult = false;
        none.Click += (_, _) =>
        {
            Result = WheelHotkey.None;
            DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(none);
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

        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Input,
                new Action(() =>
                {
                    Activate();
                    Focus();
                    Keyboard.Focus(this);
                }));
        };
    }

    public string Result { get; private set; } = WheelHotkey.None;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
            return;
        }

        if (key == Key.Tab)
        {
            _hint.Text = "Tab зарезервирован для переключения окон.";
            e.Handled = true;
            return;
        }

        if (key is Key.None or Key.DeadCharProcessed or Key.ImeProcessed)
        {
            e.Handled = true;
            return;
        }

        var virtualKey = WheelHotkey.NormalizeVirtualKey((uint)KeyInterop.VirtualKeyFromKey(key));
        if (!WheelHotkey.IsAllowed(virtualKey))
        {
            _hint.Text = "Эта клавиша не поддерживается. Нажмите другую.";
            e.Handled = true;
            return;
        }

        Result = WheelHotkey.Format(virtualKey);
        DialogResult = true;
        e.Handled = true;
    }

    private Brush? TryFindBrush(string key) =>
        Application.Current?.TryFindResource(key) as Brush;

    private CornerRadius TryFindCornerRadius() =>
        Application.Current?.TryFindResource("ControlRadius") is CornerRadius radius
            ? radius
            : new CornerRadius(6);
}
