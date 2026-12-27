using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class HostsView : UserControl
{
    public HostsView()
    {
        InitializeComponent();
    }

    private void Sort_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property } header && DataContext is not null)
        {
            var direction = TableSorter.Sort("hosts", HostsList, property);
            TableSorter.ApplyVisual(header, direction);
        }
    }

    private void Row_RightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } element)
        {
            menu.PlacementTarget = element;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private async void EditHostRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is { } row && DataContext is HostsViewModel viewModel)
        {
            await viewModel.EditRowAsync(row);
        }
    }

    private async void UpdateHostRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is { } row && DataContext is HostsViewModel viewModel)
        {
            await viewModel.UpdateRowAsync(row);
        }
    }

    private async void DeleteHostRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is { } row && DataContext is HostsViewModel viewModel)
        {
            await viewModel.DeleteRowAsync(row);
        }
    }

    private async void RowAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HostsServiceRow row, Tag: string action }
            || DataContext is not HostsViewModel viewModel)
        {
            return;
        }

        e.Handled = true;
        switch (action)
        {
            case "edit":
                await viewModel.EditRowAsync(row);
                break;
            case "update":
                await viewModel.UpdateRowAsync(row);
                break;
            case "delete":
                await viewModel.DeleteRowAsync(row);
                break;
        }
    }

    private static HostsServiceRow? RowFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        if (item.DataContext is HostsServiceRow row)
        {
            return row;
        }

        if (item.Parent is ContextMenu { PlacementTarget: FrameworkElement target }
            && target.DataContext is HostsServiceRow targetRow)
        {
            return targetRow;
        }

        return null;
    }
}
