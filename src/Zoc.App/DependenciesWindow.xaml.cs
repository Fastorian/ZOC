using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class DependenciesWindow : Window
{
    private readonly List<DependencyRow> _rows;
    private readonly ModInstallPlan _plan;
    private readonly bool _manualOnly;

    public DependenciesWindow(ModInstallPlan plan)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height - 16);
        MaxWidth = Math.Max(560, SystemParameters.WorkArea.Width - 16);
        _plan = plan;
        _manualOnly = plan.Items.Count > 0 && plan.Items.All(item => item.Manual);
        _rows = plan.Items
            .Select(item => new DependencyRow(item))
            .ToList();
        foreach (var row in _rows)
        {
            row.PropertyChanged += Row_PropertyChanged;
        }

        DependenciesList.ItemsSource = _rows;
        MainOnlyButton.Visibility = plan.Items.Any(item => !item.IsDependency)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ConfirmButton.Content = _manualOnly ? "Открыть страницы" : "Скачать и установить";
        FooterStatus.Text = _manualOnly
            ? "Nexus-моды открываются на сайте для ручной установки."
            : "Моды будут скачаны в локальную библиотеку и применены при запуске игры.";

        UpdateSummary();

        Loaded += (_, _) =>
        {
            foreach (var row in _rows)
            {
                _ = row.LoadIconAsync();
            }
        };
    }

    public bool Confirmed { get; private set; }
    public bool ManualOnly => _manualOnly;

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DependencyRow.IsSelected))
        {
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        var selected = _plan.Items.Count(item => item.IsSelected);
        var missing = _plan.Items.Count(item =>
            item.IsSelected && !item.IsInstalled && !item.Manual);
        var manual = _plan.Items.Count(item =>
            item.IsSelected && item.Manual && !item.IsInstalled);
        var dependencies = _plan.Items.Count(item => item.IsDependency && item.IsSelected);
        CountText.Text = $"Выбрано: {selected} из {_plan.Items.Count}"
                         + $" · зависимостей: {dependencies}"
                         + (missing > 0 ? $" · к скачиванию: {missing}" : string.Empty)
                         + (manual > 0 ? $" · вручную: {manual}" : string.Empty);
        ConfirmButton.IsEnabled = selected > 0;
    }

    private void MainOnly_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            row.IsSelected = !row.IsDependency;
        }

        UpdateSummary();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_plan.Items.All(item => !item.IsSelected))
        {
            FooterStatus.Text = "Отметьте хотя бы один мод.";
            return;
        }

        Confirmed = true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
        Close();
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
            Cancel_Click(sender, e);
            e.Handled = true;
        }
    }
}
