using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateColumns();
        Loaded += (_, _) =>
        {
            UpdateColumns();
            if (DataContext is SettingsViewModel viewModel)
            {
                viewModel.EnsureFontsLoaded();
            }
        };
    }

    private void UpdateColumns()
    {
        if (LeftColumnDef is null || RightColumnDef is null)
        {
            return;
        }

        var narrow = ActualWidth > 0 && ActualWidth < 1120;
        if (narrow)
        {
            LeftColumnDef.Width = new GridLength(1, GridUnitType.Star);
            RightColumnDef.Width = new GridLength(0);
            Grid.SetColumn(RightColumn, 0);
            Grid.SetRow(RightColumn, 1);
            RightColumn.Margin = new Thickness(0, 8, 0, 0);
        }
        else
        {
            LeftColumnDef.Width = new GridLength(1, GridUnitType.Star);
            RightColumnDef.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(RightColumn, 1);
            Grid.SetRow(RightColumn, 0);
            RightColumn.Margin = new Thickness(8, 0, 0, 0);
        }
    }

    private void PickBackground_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        var current = ThemeService.ParseColor(
            viewModel.CustomBackground,
            Color.FromRgb(0x14, 0x12, 0x18));
        var dialog = new ColorPickerWindow(current, "Цвет фона")
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() == true)
        {
            viewModel.CustomBackground = dialog.SelectedHex;
        }
    }

    private void PickAccent_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        var current = ThemeService.ParseColor(
            viewModel.CustomAccentColor,
            Color.FromRgb(0xE0, 0x70, 0x5B));
        var dialog = new ColorPickerWindow(current, "Акцентный цвет")
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() == true)
        {
            viewModel.CustomAccentColor = dialog.SelectedHex;
        }
    }

    private void PickSurface_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        var current = ThemeService.ParseColor(
            viewModel.HasCustomSurface ? viewModel.CustomSurface : viewModel.PreviewSurface is SolidColorBrush brush
                ? brush.Color.ToString()
                : "#1C1C21",
            Color.FromRgb(0x1C, 0x1C, 0x21));
        var dialog = new ColorPickerWindow(current, "Цвет окон и карточек")
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() == true)
        {
            viewModel.CustomSurface = dialog.SelectedHex;
        }
    }

    private void AddBackground_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Выберите фон для ZOC",
            Filter = AppBackgroundImageLoader.FileDialogFilter,
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            viewModel.ClearBackgroundError();
            viewModel.ImportCustomBackgrounds(dialog.FileNames);
        }
    }

    private void PickGlobalTrackCover_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Выберите обложку для треков (фото, GIF или видео)",
            Filter = TrackCoverFiles.DialogFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            viewModel.ImportGlobalTrackCover(dialog.FileName);
        }
    }

    private void ClearGlobalTrackCover_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            viewModel.ClearGlobalTrackCover();
        }
    }

    private void HotkeyWarp_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            PickHotkey(viewModel.HotkeyWarp, value => viewModel.HotkeyWarp = value);
        }
    }

    private void HotkeyMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            PickHotkey(viewModel.HotkeyMaximize, value => viewModel.HotkeyMaximize = value);
        }
    }

    private void HotkeyMusicPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            PickHotkey(viewModel.HotkeyMusicPlayPause, value => viewModel.HotkeyMusicPlayPause = value);
        }
    }

    private void HotkeyMusicNext_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            PickHotkey(viewModel.HotkeyMusicNext, value => viewModel.HotkeyMusicNext = value);
        }
    }

    private void HotkeyMusicPrevious_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            PickHotkey(viewModel.HotkeyMusicPrevious, value => viewModel.HotkeyMusicPrevious = value);
        }
    }

    private void HotkeyMusicOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel)
        {
            PickHotkey(viewModel.HotkeyMusicOverlay, value => viewModel.HotkeyMusicOverlay = value);
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        button.IsEnabled = false;
        UpdateStatusText.Visibility = Visibility.Visible;
        UpdateStatusText.Text = "Проверяю обновления…";
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateProgress.Value = 0;
        try
        {
            AppUpdateInfo? update;
            using (var checkCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                update = await AppUpdateService.CheckAsync(
                    AppUpdateService.IsInstalled,
                    checkCancellation.Token);
            }

            if (update is null)
            {
                UpdateStatusText.Text = "У вас установлена последняя версия.";
                return;
            }

            var answer = MessageBox.Show(
                $"Доступна новая версия ZOC {update.Version}.{Environment.NewLine}{Environment.NewLine}"
                + "Обновить сейчас?",
                "Обновление ZOC",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                UpdateStatusText.Text = "Обновление отложено.";
                return;
            }

            UpdateStatusText.Text = "Скачивание обновления…";
            UpdateProgress.Visibility = Visibility.Visible;
            var progress = new Progress<double>(value => UpdateProgress.Value = value);
            using var downloadCancellation = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var file = await AppUpdateService.DownloadAsync(
                update,
                progress,
                downloadCancellation.Token);
            UpdateStatusText.Text = "Устанавливаю и перезапускаю…";
            AppUpdateService.ApplyAndRestart(file, update);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText.Text = "Не удалось скачать обновление: истекло время ожидания.";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "Не удалось обновить: " + ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
            UpdateProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenReleases_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppUpdateService.ReleasesPageUrl)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Не удалось открыть страницу релизов: " + ex.Message,
                "Страница релизов",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void Donate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://donatepay.ru/don/1548027")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Не удалось открыть страницу поддержки: " + ex.Message,
                "Поддержать разработчика",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private void PickHotkey(string current, Action<string> apply)
    {
        var dialog = new HotkeyCaptureWindow(current)
        {
            Owner = Window.GetWindow(this),
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.Result))
        {
            apply(dialog.Result);
        }
    }
}
