using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App;

public partial class BackgroundPickerWindow : Window
{
    private readonly MusicBackgroundViewModel _background;

    public BackgroundPickerWindow(MusicBackgroundViewModel background)
    {
        InitializeComponent();
        _background = background;
        DataContext = background;
        var workHeight = SystemParameters.WorkArea.Height;
        MaxHeight = Math.Max(600, workHeight - 16);
        Height = Math.Min(900, MaxHeight);
        CopyAccentResources();
        ThemeService.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(CopyAccentResources));
    }

    private void CopyAccentResources()
    {
        foreach (var key in new[]
                 {
                     "AccentBrush", "AccentHoverBrush", "AccentSoftBrush",
                     "AccentDarkBrush", "OnAccentBrush", "DangerBrush",
                     "SuccessBrush", "WarningBrush",
                 })
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
            {
                Resources[key] = brush;
            }
        }

        if (Application.Current?.TryFindResource("AccentBrush") is SolidColorBrush accent)
        {
            var soft = new SolidColorBrush(Color.FromArgb(
                0x55,
                accent.Color.R,
                accent.Color.G,
                accent.Color.B));
            soft.Freeze();
            Resources["AccentSoftBrush"] = soft;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите фон для полного плеера",
            Filter = "Изображения и GIF|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|Все файлы|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        foreach (var file in dialog.FileNames)
        {
            _background.AddImage(file);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        (DataContext as MusicBackgroundViewModel)?.FlushPendingSave();
        Close();
    }
}
