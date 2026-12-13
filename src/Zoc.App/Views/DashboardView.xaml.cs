using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
            if (DataContext is DashboardViewModel viewModel)
            {
                viewModel.ResumeNetworkMonitoring();
                viewModel.EnsureServicesChecked();
            }
        };
        Unloaded += (_, _) =>
            (DataContext as DashboardViewModel)?.PauseNetworkMonitoring();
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

    private void SortResults_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property } header)
        {
            var initial = property is "Strategy" or "Verdict"
                ? System.ComponentModel.ListSortDirection.Ascending
                : System.ComponentModel.ListSortDirection.Descending;
            TableSorter.ApplyVisual(
                header,
                TableSorter.Sort("testresults", TestResultsList, property, initial));
        }
    }

    private void SortNetwork_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property } header)
        {
            var initial = property is "Name" or "Pid"
                ? System.ComponentModel.ListSortDirection.Ascending
                : System.ComponentModel.ListSortDirection.Descending;
            var direction = TableSorter.Sort("networkprocesses", NetworkProcessList, property, initial);
            TableSorter.ApplyVisual(header, direction);
        }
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
