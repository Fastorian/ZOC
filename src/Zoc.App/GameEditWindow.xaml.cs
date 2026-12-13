using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Zoc.App.Services;

namespace Zoc.App;

public sealed record GameEditResult(string Name, string CoverPath, string Arguments);

public partial class GameEditWindow : Window
{
    private string _coverPath;

    public GameEditWindow(
        string name,
        string coverPath,
        string arguments,
        string launcherLabel,
        string installPath)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);

        NameBox.Text = name;
        ArgumentsBox.Text = arguments;
        _coverPath = coverPath ?? string.Empty;
        SubtitleText.Text = launcherLabel;
        PathText.Text = string.IsNullOrWhiteSpace(installPath) ? string.Empty : "Папка: " + installPath;

        UpdateCoverPreview();
    }

    public GameEditResult? Result { get; private set; }

    private void UpdateCoverPreview()
    {
        CoverPreview.Source = null;

        if (!string.IsNullOrWhiteSpace(_coverPath) && File.Exists(_coverPath))
        {
            try
            {
                using var stream = File.OpenRead(_coverPath);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                CoverPreview.Source = bitmap;
                CoverPlaceholder.Visibility = Visibility.Collapsed;
                return;
            }
            catch (Exception)
            {
                // Битое изображение — покажем заглушку.
            }
        }

        CoverPlaceholder.Visibility = Visibility.Visible;
    }

    private void SelectCover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите обложку игры",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            _coverPath = dialog.FileName;
            UpdateCoverPreview();
        }
    }

    private void ResetCover_Click(object sender, RoutedEventArgs e)
    {
        _coverPath = string.Empty;
        UpdateCoverPreview();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            NameBox.Focus();
            NameBox.SelectAll();
            return;
        }

        Result = new GameEditResult(name, _coverPath, ArgumentsBox.Text.Trim());
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Save_Click(sender, e);
            e.Handled = true;
        }
    }
}
