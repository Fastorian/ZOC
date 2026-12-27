using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App;

public partial class StrategyTestWindow : Window
{
    private readonly ZapretViewModel _viewModel;
    private readonly ObservableCollection<StrategyRow> _rows = new();
    private ICollectionView? _view;
    private bool _running;

    public StrategyTestWindow(ZapretViewModel viewModel)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        _viewModel = viewModel;
        DataContext = viewModel;

        foreach (var strategy in viewModel.Strategies)
        {
            var row = new StrategyRow(strategy.Name, false)
            {
                IsInstalled = strategy.IsInstalled,
            };
            row.PropertyChanged += Row_PropertyChanged;
            _rows.Add(row);
        }

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        StrategyList.ItemsSource = _view;
        ResultsList.ItemsSource = viewModel.TestResults;

        var initial = _rows.FirstOrDefault(row => row.IsInstalled) ?? _rows.FirstOrDefault();
        if (initial is not null)
        {
            StrategyList.SelectedItem = initial;
        }

        UpdateSummary();
        Loaded += (_, _) =>
        {
            SearchBox.Focus();
            if (StrategyList.SelectedItem is { } selectedItem)
            {
                StrategyList.ScrollIntoView(selectedItem);
            }
        };
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StrategyRow.IsChecked))
        {
            UpdateSummary();
        }
    }

    private bool FilterRow(object item)
    {
        if (item is not StrategyRow row)
        {
            return false;
        }

        var query = SearchBox?.Text?.Trim();
        return string.IsNullOrEmpty(query)
               || row.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSummary()
    {
        var checkedCount = _rows.Count(row => row.IsChecked);
        var selected = StrategyList.SelectedItem as StrategyRow;

        SelectionSummary.Text = checkedCount > 0
            ? $"Отмечено: {checkedCount}. Будут проверены отмеченные стратегии."
            : selected is not null
                ? $"Выбрана: {selected.Name}. Можно отметить несколько галочками."
                : "Выберите стратегию в списке или отметьте несколько галочками.";
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var strategies = _rows
            .Where(row => row.IsChecked)
            .Select(row => row.Name)
            .ToList();

        if (strategies.Count == 0 && StrategyList.SelectedItem is StrategyRow selected)
        {
            strategies.Add(selected.Name);
        }

        if (strategies.Count == 0)
        {
            MessageBox.Show(
                "Выберите стратегию в списке или отметьте несколько галочками.",
                "Проверка стратегий",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await StartTestAsync(strategies);
    }

    private async Task StartTestAsync(IReadOnlyList<string> strategies)
    {
        SetRunning(true);
        ProgressPanel.Visibility = Visibility.Visible;
        IdleHint.Visibility = Visibility.Collapsed;
        ResultsPanel.Visibility = Visibility.Collapsed;
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Value = 0;
        ProgressPercentText.Text = string.Empty;
        ProgressText.Text = "Подготовка…";

        var success = false;
        try
        {
            success = await _viewModel.TestStrategiesAsync(strategies, OnProgress);

            if (success)
            {
                ProgressBar.IsIndeterminate = false;
                ProgressBar.Value = 100;
                ProgressPercentText.Text = "100%";
                ProgressText.Text = "Проверка завершена.";
                ResultInfo.Text = _viewModel.TestInfo;
                ResultsPanel.Visibility = Visibility.Visible;
            }
            else
            {
                IdleHint.Text = _viewModel.TestInfo.StartsWith("Проверка ещё", StringComparison.Ordinal)
                    ? "Проверка не запущена."
                    : _viewModel.TestInfo;
                IdleHint.Visibility = Visibility.Visible;
                ProgressPanel.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException)
        {
            IdleHint.Text = "Проверка отменена.";
            IdleHint.Visibility = Visibility.Visible;
            ProgressPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            IdleHint.Text = "Ошибка проверки: " + ex.Message;
            IdleHint.Visibility = Visibility.Visible;
            ProgressPanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            SetRunning(false);
        }
    }

    private void OnProgress(int done, int total, string status)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_running)
            {
                return;
            }

            if (total > 0)
            {
                var percent = Math.Clamp(done * 100.0 / total, 0, 100);
                ProgressBar.IsIndeterminate = false;
                ProgressBar.Value = percent;
                ProgressPercentText.Text = $"{percent:0}%";
            }

            ProgressText.Text = status;
        }));
    }

    private void SetRunning(bool running)
    {
        _running = running;
        TestButton.IsEnabled = !running;
        SearchBox.IsEnabled = !running;
        StrategyList.IsHitTestVisible = !running;
        CheckAllButton.IsEnabled = !running;
        UncheckAllButton.IsEnabled = !running;
        CancelButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = running;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_running)
        {
            return;
        }

        CancelButton.IsEnabled = false;
        ProgressText.Text = "Отменяю…";
        OperationManager.Current.Cancel();
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            row.IsChecked = true;
        }

        UpdateSummary();
    }

    private void UncheckAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            row.IsChecked = false;
        }

        UpdateSummary();
    }

    private void StrategyList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSummary();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();

    private void OpenReport_Click(object sender, RoutedEventArgs e) =>
        _viewModel.OpenReportCommand.Execute(null);

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (_running)
        {
            Cancel_Click(sender, e);
        }
        else
        {
            Close();
        }

        e.Handled = true;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_running)
        {
            foreach (var row in _rows)
            {
                row.PropertyChanged -= Row_PropertyChanged;
            }

            return;
        }

        e.Cancel = true;
        ProgressText.Text = "Отменяю… дождитесь завершения проверки.";
        OperationManager.Current.Cancel();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
