using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.Services;

namespace Zoc.App;

public partial class ZocMessageBox : Window
{
    private readonly MessageBoxResult _escapeResult;

    public ZocMessageBox(string message, string title, MessageBoxButton buttons, MessageBoxImage image)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);

        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "ZOC" : title;
        MessageText.Text = message;
        ConfigureIcon(image);
        BuildButtons(buttons);

        _escapeResult = buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK,
        };

        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                Result = _escapeResult;
                DialogResult = true;
                Close();
                args.Handled = true;
            }
        };
    }

    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

    private void ConfigureIcon(MessageBoxImage image)
    {
        switch (image)
        {
            case MessageBoxImage.Error:
                IconCircle.Background = ThemeBrushes.Get("DangerBgBrush");
                IconGlyph.Foreground = ThemeBrushes.Get("DangerBrush");
                IconGlyph.Text = "!";
                break;
            case MessageBoxImage.Warning:
                IconCircle.Background = ThemeBrushes.Get("WarningBgBrush");
                IconGlyph.Foreground = ThemeBrushes.Get("WarningBrush");
                IconGlyph.Text = "!";
                break;
            case MessageBoxImage.Question:
                IconCircle.Background = ThemeBrushes.Get("AccentSoftBrush");
                IconGlyph.Foreground = ThemeBrushes.Get("AccentDarkBrush");
                IconGlyph.Text = "?";
                break;
            case MessageBoxImage.Information:
                IconCircle.Background = ThemeBrushes.Get("SuccessBgBrush");
                IconGlyph.Foreground = ThemeBrushes.Get("SuccessBrush");
                IconGlyph.Text = "i";
                break;
            default:
                IconCircle.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void BuildButtons(MessageBoxButton buttons)
    {
        switch (buttons)
        {
            case MessageBoxButton.YesNo:
                AddButton("Нет", MessageBoxResult.No, primary: false);
                AddButton("Да", MessageBoxResult.Yes, primary: true);
                break;
            case MessageBoxButton.OKCancel:
                AddButton("Отмена", MessageBoxResult.Cancel, primary: false);
                AddButton("ОК", MessageBoxResult.OK, primary: true);
                break;
            case MessageBoxButton.YesNoCancel:
                AddButton("Отмена", MessageBoxResult.Cancel, primary: false);
                AddButton("Нет", MessageBoxResult.No, primary: false);
                AddButton("Да", MessageBoxResult.Yes, primary: true);
                break;
            default:
                AddButton("ОК", MessageBoxResult.OK, primary: true);
                break;
        }
    }

    private void AddButton(string text, MessageBoxResult result, bool primary)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 96,
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = primary,
            Style = (Style)FindResource(primary ? "AccentButton" : "GhostButton"),
        };

        button.Click += (_, _) =>
        {
            Result = result;
            DialogResult = true;
            Close();
        };

        ButtonPanel.Children.Add(button);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Result = _escapeResult;
        DialogResult = true;
        Close();
    }

    public static MessageBoxResult Show(
        string message,
        string title = "ZOC",
        MessageBoxButton button = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None)
    {
        var app = Application.Current;
        if (app is null)
        {
            return System.Windows.MessageBox.Show(message, title, button, image);
        }

        if (!app.Dispatcher.CheckAccess())
        {
            return app.Dispatcher.Invoke(() => Show(message, title, button, image));
        }

        try
        {
            var box = new ZocMessageBox(message, title, button, image);
            if (app.MainWindow is { IsVisible: true } owner && !ReferenceEquals(owner, box))
            {
                box.Owner = owner;
            }

            box.ShowDialog();
            return box.Result;
        }
        catch (Exception)
        {
            return System.Windows.MessageBox.Show(message, title, button, image);
        }
    }
}
