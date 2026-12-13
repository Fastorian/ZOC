using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App.Views;

public partial class GamesView : UserControl
{
    public GamesView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateColumns();
        Loaded += (_, _) => UpdateColumns();
    }

    private void UpdateColumns()
    {
        if (GamesLeftColumnDef is null || GamesRightColumnDef is null
            || GamesLeftColumn is null || GamesRightColumn is null
            || GamesColumnsGrid is null)
        {
            return;
        }

        var width = ActualWidth;
        if (width <= 0)
        {
            return;
        }

        var narrow = width < 820;
        if (narrow)
        {
            NarrowTabs.Visibility = Visibility.Visible;

            GamesLeftColumnDef.Width = new GridLength(1, GridUnitType.Star);
            GamesRightColumnDef.Width = new GridLength(0);
            Grid.SetColumn(GamesLeftColumn, 0);
            Grid.SetColumn(GamesRightColumn, 0);
            GamesLeftColumn.Margin = new Thickness(0);
            GamesRightColumn.Margin = new Thickness(0);

            var showOptimizer = NarrowTabs.SelectedIndex == 1;
            GamesLeftColumn.Visibility = showOptimizer ? Visibility.Collapsed : Visibility.Visible;
            GamesRightColumn.Visibility = showOptimizer ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            NarrowTabs.Visibility = Visibility.Collapsed;

            GamesLeftColumn.Visibility = Visibility.Visible;
            GamesRightColumn.Visibility = Visibility.Visible;

            GamesLeftColumnDef.Width = new GridLength(3, GridUnitType.Star);
            GamesRightColumnDef.Width = new GridLength(2, GridUnitType.Star);
            Grid.SetColumn(GamesLeftColumn, 0);
            Grid.SetColumn(GamesRightColumn, 1);
            GamesLeftColumn.Margin = new Thickness(0, 0, 10, 0);
            GamesRightColumn.Margin = new Thickness(0);
        }
    }

    private void NarrowTab_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            UpdateColumns();
        }
    }

    private void LauncherFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ListBoxItem { Tag: string filter } }
            && DataContext is GamesViewModel viewModel)
        {
            viewModel.SetLauncherFilter(filter);
        }
    }

    private void GamesView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            GameSearch.Focus();
            GameSearch.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && GameSearch.IsKeyboardFocusWithin)
        {
            GameSearch.Clear();
            e.Handled = true;
        }
    }

    private void GamesList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(GamesList, source) is not ListBoxItem item
            || item.DataContext is not GameRow row
            || DataContext is not GamesViewModel viewModel)
        {
            return;
        }

        viewModel.SelectedGame = row;

        var menu = new ContextMenu
        {
            PlacementTarget = GamesList,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        var edit = new MenuItem { Header = "Редактировать" };
        edit.Click += (_, _) => EditGame(row, viewModel);
        menu.Items.Add(edit);

        var launch = new MenuItem { Header = "Запустить" };
        launch.Click += (_, _) => viewModel.LaunchGameCommand.Execute(row);
        menu.Items.Add(launch);

        var testLaunch = new MenuItem { Header = "Запустить с тестированием" };
        testLaunch.Click += (_, _) => _ = viewModel.LaunchWithTestingAsync(row);
        menu.Items.Add(testLaunch);

        if (row.HasCoopMods)
        {
            var coopLaunch = new MenuItem { Header = "CO-OP моды" };
            coopLaunch.Click += (_, _) => OpenCoopWindow(row, viewModel);
            menu.Items.Add(coopLaunch);
        }

        var modsLaunch = new MenuItem { Header = "Моды" };
        modsLaunch.Click += (_, _) => OpenModsWindow(row, viewModel);
        menu.Items.Add(modsLaunch);

        var location = new MenuItem { Header = "Расположение игры" };
        location.Click += (_, _) => viewModel.OpenFolderCommand.Execute(null);
        menu.Items.Add(location);

        menu.Items.Add(new Separator());

        var favorite = new MenuItem
        {
            Header = row.IsFavorite ? "Убрать из избранного" : "Добавить в избранное",
        };
        favorite.Click += (_, _) => viewModel.ToggleFavorite(row);
        menu.Items.Add(favorite);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void EditGame(GameRow row, GamesViewModel viewModel)
    {
        var dialog = new GameEditWindow(
            row.Name,
            row.CoverPath,
            row.LaunchArguments,
            row.LauncherLabel,
            row.Game.InstallPath)
        {
            Owner = Window.GetWindow(this),
        };

        if (dialog.ShowDialog() == true && dialog.Result is { } result)
        {
            viewModel.ApplyGameEdit(row, result.Name, result.CoverPath, result.Arguments);
        }
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not GamesViewModel viewModel)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        AddSortItem(menu, viewModel, "По названию", "name");
        AddSortItem(menu, viewModel, "По лаунчеру", "launcher");
        AddSortItem(menu, viewModel, "С обходом", "bypass");

        menu.IsOpen = true;
    }

    private static void AddSortItem(ContextMenu menu, GamesViewModel viewModel, string header, string mode)
    {
        var item = new MenuItem { Header = header, Tag = mode };
        item.Click += (_, _) => viewModel.SetSortMode(mode);
        menu.Items.Add(item);
    }

    private void OpenCoopWindow(GameRow row, GamesViewModel viewModel)
    {
        var window = new CoopModWindow(viewModel, row)
        {
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        window.ShowDialog();
    }

    private void OpenModsWindow(GameRow row, GamesViewModel viewModel)
    {
        var window = new ModsWindow(viewModel, row)
        {
            Owner = Window.GetWindow(this) ?? Application.Current.MainWindow,
        };
        window.ShowDialog();
    }

    private async void CoopLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not GamesViewModel viewModel)
        {
            return;
        }

        if (viewModel.SelectedGame is not { } row)
        {
            MessageBox.Show(
                "Сначала выберите игру в списке.",
                "CO-OP",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var mod = viewModel.GetDefaultCoopMod(row)
                  ?? row.CoopMods
                      .OrderByDescending(item => item.CoopPct)
                      .ThenBy(item => item.Project, StringComparer.CurrentCultureIgnoreCase)
                      .FirstOrDefault();
        if (mod is null)
        {
            MessageBox.Show(
                "Для этой игры не найден CO-OP мод.",
                "CO-OP",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var scope = OperationManager.Current.Begin("Запуск с CO-OP");
        var success = false;
        try
        {
            var progress = new Progress<CoopProgress>(value =>
            {
                if (value.Indeterminate)
                {
                    OperationManager.Current.ReportIndeterminate(value.Status);
                }
                else
                {
                    OperationManager.Current.Report(value.Percent, value.Status);
                }
            });

            var result = await viewModel.LaunchWithCoopAsync(
                row,
                mod,
                progress,
                OperationManager.Current.Token);
            success = result.Launched;
            if (!result.Launched)
            {
                if (result.NeedsManualInstall)
                {
                    var answer = ZocMessageBox.Show(
                        result.Message + "\n\nОткрыть страницу CO-OP мода?",
                        "CO-OP",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (answer == MessageBoxResult.Yes)
                    {
                        CoopModInstaller.OpenPage(mod);
                    }
                }
                else
                {
                    ZocMessageBox.Show(
                        result.Message,
                        "CO-OP",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Отмена уже отражена в журнале.
        }
        catch (Exception ex)
        {
            ZocMessageBox.Show(ex.Message, "CO-OP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            scope.Complete(success);
        }
    }

    private async void ModsLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not GamesViewModel viewModel)
        {
            return;
        }

        if (viewModel.SelectedGame is not { } row)
        {
            MessageBox.Show(
                "Сначала выберите игру в списке.",
                "Моды",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var enabled = ModLibraryService.Load(row.Game)
            .Where(mod => mod.Enabled)
            .ToList();
        if (enabled.Count == 0)
        {
            var answer = ZocMessageBox.Show(
                "У этой игры нет включённых модов.\n\nОткрыть окно модов, чтобы установить или включить моды?",
                "Моды",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
            {
                OpenModsWindow(row, viewModel);
            }

            return;
        }

        var scope = OperationManager.Current.Begin("Запуск с модами");
        var success = false;
        try
        {
            var progress = new Progress<ModInstallProgress>(value =>
            {
                if (value.Indeterminate)
                {
                    OperationManager.Current.ReportIndeterminate(value.Status);
                }
                else
                {
                    OperationManager.Current.Report(value.Percent, value.Status);
                }
            });

            var result = await viewModel.LaunchWithModsAsync(
                row,
                progress,
                OperationManager.Current.Token);
            success = result.Launched;
            if (!result.Launched)
            {
                ZocMessageBox.Show(
                    result.Message,
                    "Моды",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            // Отмена уже отражена в журнале.
        }
        catch (Exception ex)
        {
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            scope.Complete(success);
        }
    }

    private void Games_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (IsInsideButton(source))
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(GamesList, source) is not ListBoxItem)
        {
            return;
        }

        if (DataContext is GamesViewModel viewModel && viewModel.SelectedGame is not null)
        {
            viewModel.LaunchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool IsInsideButton(DependencyObject source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void Sort_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property } header)
        {
            var direction = TableSorter.Sort("games", GamesList, property);
            TableSorter.ApplyVisual(header, direction);
        }
    }

    private void Strategy_Click(object sender, RoutedEventArgs e)    {
        if (DataContext is not GamesViewModel viewModel || sender is not Button button)
        {
            return;
        }

        if (viewModel.AvailableStrategies.Count == 0)
        {
            viewModel.NotifyNoStrategies();
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        foreach (var name in viewModel.AvailableStrategies)
        {
            var item = new MenuItem { Header = name, Tag = name };
            item.Click += (_, _) => viewModel.GameStrategy = name;
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }
}
