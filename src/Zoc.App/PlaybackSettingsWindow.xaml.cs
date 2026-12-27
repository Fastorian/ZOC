using System;
using System.Windows;
using System.Windows.Input;
using Zoc.App.ViewModels;

namespace Zoc.App;

public partial class PlaybackSettingsWindow : Window
{
    private readonly MusicPlayerViewModel _player;

    public PlaybackSettingsWindow(MusicPlayerViewModel player)
    {
        InitializeComponent();
        _player = player;
        DataContext = player;
        var workHeight = SystemParameters.WorkArea.Height;
        MaxHeight = Math.Max(480, workHeight - 16);
        Height = Math.Min(Height, MaxHeight);
        Loaded += (_, _) => _player.RefreshOutputDevices();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private void OutputDevicesCombo_DropDownOpened(object? sender, EventArgs e)
    {
        // Колонки/гарнитуру могли подключить уже после открытия окна.
        _player.RefreshOutputDevices();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
