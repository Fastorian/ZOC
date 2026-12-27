using System;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class OverlaySettingsWindow : Window
{
    private readonly OverlaySettingsViewModel _viewModel;

    public OverlaySettingsWindow(
        AppSettings settings,
        MusicViewModel music,
        Action apply,
        Action save)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        _viewModel = new OverlaySettingsViewModel(settings, music, apply, save);
        DataContext = _viewModel;

        var workHeight = SystemParameters.WorkArea.Height;
        MaxHeight = Math.Max(380, workHeight - 16);
        Height = Math.Min(Height, MaxHeight);

        Closed += (_, _) => _viewModel.Dispose();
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
            e.Handled = true;
            Close();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
