using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class DashboardView : UserControl
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    public DashboardView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            // Сетевые проверки сервисов не запускаем в одном кадре с первым показом окна.
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (DataContext is DashboardViewModel viewModel)
                {
                    viewModel.EnsureServicesChecked();
                }
            };
            timer.Start();
            Dispatcher.BeginInvoke(new Action(UpdateNetworkPanelVisibility), DispatcherPriority.Loaded);
        };
    }

    private void DashboardScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateNetworkPanelVisibility();
    }

    /// <summary>
    /// Тяжёлый ETW-мониторинг сети запускаем только когда секция «Интернет»
    /// реально видна на экране, а не просто потому что открыт «Обзор».
    /// </summary>
    private void UpdateNetworkPanelVisibility()
    {
        if (DataContext is not DashboardViewModel viewModel
            || NetworkSection is null
            || DashboardScroll is null
            || !IsLoaded)
        {
            return;
        }

        try
        {
            var top = NetworkSection.TranslatePoint(new Point(0, 0), DashboardScroll).Y;
            var bottom = top + NetworkSection.ActualHeight;
            var visible = bottom > 0 && top < DashboardScroll.ViewportHeight;
            viewModel.SetNetworkPanelVisible(visible);
        }
        catch (Exception)
        {
            // Визуальное дерево может измениться во время прокрутки.
        }
    }

    private void ServiceTile_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DashboardViewModel viewModel
            || sender is not FrameworkElement { DataContext: ServiceTileRow service })
        {
            return;
        }

        if (viewModel.IsRemovalMode)
        {
            viewModel.RemoveServiceCommand.Execute(service);
        }
        else if (service.Health == ServiceHealth.Unchecked)
        {
            _ = viewModel.CheckServiceAsync(service);
        }
        else
        {
            viewModel.OpenServiceCommand.Execute(service);
        }

        e.Handled = true;
    }

    private void NetworkRow_RightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } element)
        {
            menu.PlacementTarget = element;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void ProcessDetails_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is not { } row)
        {
            return;
        }

        try
        {
            var window = new Zoc.App.ProcessDetailsWindow(row)
            {
                Owner = Window.GetWindow(this),
            };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "Подробная информация",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OpenNetworkProgram_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is not { } row)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(row.Pid);
            var handle = process.MainWindowHandle;
            if (handle != IntPtr.Zero)
            {
                ShowWindow(handle, 9);
                SetForegroundWindow(handle);
                return;
            }
        }
        catch (Exception)
        {
            // Процесс уже завершился — пробуем запустить файл.
        }

        if (!string.IsNullOrWhiteSpace(row.Path) && File.Exists(row.Path))
        {
            Process.Start(new ProcessStartInfo(row.Path) { UseShellExecute = true });
        }
        else
        {
            MessageBox.Show(
                "Не удалось определить путь программы.",
                "Открыть программу",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OpenNetworkLocation_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is not { } row)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(row.Path) || !File.Exists(row.Path))
        {
            MessageBox.Show(
                "Расположение файла недоступно.",
                "Открыть расположение",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.Path}\"")
        {
            UseShellExecute = true,
        });
    }

    private void KillNetworkProcess_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is not { } row)
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Остановить процесс «{row.Name}» (PID {row.Pid})?",
            "Остановка процесса",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(row.Pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Остановка процесса", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static NetworkProcessRow? RowFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        if (item.DataContext is NetworkProcessRow row)
        {
            return row;
        }

        if (item.Parent is ContextMenu { PlacementTarget: FrameworkElement target }
            && target.DataContext is NetworkProcessRow targetRow)
        {
            return targetRow;
        }

        return null;
    }
}
