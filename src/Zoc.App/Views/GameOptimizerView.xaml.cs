using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class GameOptimizerView : UserControl
{
    private GameOptimizerViewModel? _viewModel;

    public GameOptimizerView()
    {
        InitializeComponent();
        Loaded += (_, _) => AttachViewModel();
        Unloaded += (_, _) => DetachViewModel();
        DataContextChanged += (_, _) => AttachViewModel();
    }

    private GameOptimizerViewModel? ViewModel => DataContext as GameOptimizerViewModel;

    private void AttachViewModel()
    {
        DetachViewModel();
        _viewModel = DataContext as GameOptimizerViewModel;
        if (_viewModel is not null)
        {
            _viewModel.EditRequested += OnEditRequested;
        }
    }

    private void DetachViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.EditRequested -= OnEditRequested;
            _viewModel = null;
        }
    }

    private void OnEditRequested(GameOptRow row)
    {
        Dispatcher.BeginInvoke(new Action(() => EditRow(row)));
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

    private void EditRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is { } row)
        {
            EditRow(row);
        }
    }

    private void EditRow(GameOptRow row)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        var dialog = new GameServiceEditorWindow(
            "Редактировать: " + row.Name,
            "Все адреса записи. Оранжевые добавлены автоматически, их можно исправлять и удалять.",
            row.Name,
            !row.IsBuiltIn,
            row.Mode,
            row.Addresses.ToList(),
            addMode: false)
        {
            Owner = Window.GetWindow(this),
        };

        if (dialog.ShowDialog() == true && dialog.Result is { } result)
        {
            viewModel.ApplyEdit(row, result);
        }
    }

    private async void FindRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is { } row)
        {
            await FindRowAsync(row);
        }
    }

    private async Task FindRowAsync(GameOptRow row)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            var found = await viewModel.FindAddressesAsync(row);
            if (found.Count == 0)
            {
                ZocMessageBox.Show(
                    "Новых адресов не найдено. Можно открыть GitHub, Steam, PlayGround, VK или Google "
                    + "в окне редактирования и вставить адреса вручную.",
                    "Поиск адресов",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var dialog = new GameServiceEditorWindow(
                "Добавить найденные адреса?",
                $"Найдено {found.Count} {Plural(found.Count, "адрес", "адреса", "адресов")}. "
                + "Проверьте список, при необходимости исправьте и добавьте.",
                row.Name,
                false,
                row.Mode,
                found,
                addMode: true)
            {
                Owner = Window.GetWindow(this),
            };

            if (dialog.ShowDialog() == true && dialog.Result is { } result)
            {
                viewModel.AddFoundAddresses(row, result.Addresses);
            }
        }
        catch (Exception ex)
        {
            ZocMessageBox.Show(
                ex.Message,
                "Поиск адресов",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void DeleteRow_Click(object sender, RoutedEventArgs e)
    {
        if (RowFromMenu(sender) is { } row)
        {
            ViewModel?.DeleteRow(row);
        }
    }

    private static string Plural(int count, string one, string few, string many)
    {
        var tail = count % 100;
        if (tail is >= 11 and <= 14)
        {
            return many;
        }

        return (count % 10) switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many,
        };
    }

    private static GameOptRow? RowFromMenu(object sender)
    {
        if (sender is not MenuItem item)
        {
            return null;
        }

        if (item.DataContext is GameOptRow row)
        {
            return row;
        }

        if (item.Parent is ContextMenu { PlacementTarget: FrameworkElement target }
            && target.DataContext is GameOptRow targetRow)
        {
            return targetRow;
        }

        return null;
    }

    private void SortOptimize_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property } header)
        {
            var initial = property == "AddressCount"
                ? System.ComponentModel.ListSortDirection.Descending
                : System.ComponentModel.ListSortDirection.Ascending;
            TableSorter.ApplyVisual(
                header,
                TableSorter.Sort("optgames", OptimizeList, property, initial));
        }
    }

    private void AddService_Click(object sender, RoutedEventArgs e)
    {
        if (ServicePopup.IsOpen)
        {
            ServicePopup.IsOpen = false;
            return;
        }

        ServicePopup.IsOpen = true;
        Dispatcher.BeginInvoke(new Action(() => OptimizerServiceNameBox.Focus()));
    }

    private void CloseService_Click(object sender, RoutedEventArgs e)
    {
        ServicePopup.IsOpen = false;
    }
}
