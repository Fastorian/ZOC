using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class ModsWindow : Window
{
    private readonly GamesViewModel _viewModel;
    private readonly GameRow _row;
    private readonly DispatcherTimer _searchTimer;
    private CancellationTokenSource? _catalogCts;
    private CancellationTokenSource? _operationCts;
    private ModSource _source = ModSource.Thunderstore;
    private string _sort = "popular";
    private int _page = 1;
    private string _nexusDomain = string.Empty;
    private bool _running;
    private bool _dependenciesBusy;
    private bool _hasMore;
    private bool _loadingMore;
    private bool _showingTest;
    private ModSource? _lastSource;
    private List<InstalledModRow> _installedRows = new();
    private bool _conflictHighlightActive;
    private readonly ObservableCollection<ModCatalogRow> _catalogRows = new();

    public ModsWindow(GamesViewModel viewModel, GameRow row)
    {
        InitializeComponent();
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 16);
        MaxWidth = Math.Max(640, SystemParameters.WorkArea.Width - 16);
        WindowAnimations.Enable(this);
        _viewModel = viewModel;
        _row = row;

        CatalogList.ItemsSource = _catalogRows;
        TitleText.Text = $"Моды для «{row.Name}»";
        GameText.Text = $"{row.LauncherLabel} · {row.Game.InstallPath}";

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = LoadCatalogAsync(false);
        };

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Closed += (_, _) => _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        PreviewMouseDown += (_, _) => ClearConflictHighlights();
        Deactivated += (_, _) => ClearConflictHighlights();

        var installed = _viewModel.GetInstalledMods(row);
        _source = installed.Count > 0 ? ModSource.Local : ModSource.Thunderstore;
        UpdateSourceVisibility();
        UpdateTabStyles();

        SourceInitialized += (_, _) =>
        {
            WindowsNative.AllowFileDrop(new WindowInteropHelper(this).Handle);
            RefreshDropTarget();
        };
        Loaded += async (_, _) =>
        {
            RefreshDropTarget();
            EnableDropForVisualTree(this);
            if (_source == ModSource.Local)
            {
                LoadInstalled();
            }
            else
            {
                await LoadCatalogAsync(false);
            }

            UpdateTestState();
        };

        CatalogList.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (CatalogList.ItemContainerGenerator.Status
                == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
            {
                EnableDropForVisualTree(CatalogList);
            }
        };
        InstalledList.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (InstalledList.ItemContainerGenerator.Status
                == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
            {
                EnableDropForVisualTree(InstalledList);
            }
        };
    }

    private void UpdateSourceVisibility()
    {
        var installed = _source == ModSource.Local;
        CatalogPanel.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        InstalledPanel.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        NexusKeyPanel.Visibility = _source == ModSource.Nexus ? Visibility.Visible : Visibility.Collapsed;

        var panel = installed
            ? (FrameworkElement)InstalledPanel
            : CatalogPanel;
        if (_lastSource.HasValue && _lastSource.Value != _source)
        {
            AnimatePanelIn(panel);
        }

        _lastSource = _source;
    }

    private static void AnimatePanelIn(FrameworkElement panel)
    {
        panel.BeginAnimation(OpacityProperty, null);
        panel.Opacity = 0;

        var translate = panel.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform();
            panel.RenderTransform = translate;
        }

        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        panel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void UpdateTabStyles()
    {
        ThunderstoreTab.Style = (Style)FindResource(
            _source == ModSource.Thunderstore ? "AccentButton" : "GhostButton");
        NexusTab.Style = (Style)FindResource(
            _source == ModSource.Nexus ? "AccentButton" : "GhostButton");
        InstalledTab.Style = (Style)FindResource(
            _source == ModSource.Local ? "AccentButton" : "GhostButton");
        UpdateSortStyles();
    }

    private void UpdateSortStyles()
    {
        PopularSort.Style = (Style)FindResource(
            _sort == "popular" ? "AccentButton" : "GhostButton");
        DownloadsSort.Style = (Style)FindResource(
            _sort == "downloads" ? "AccentButton" : "GhostButton");
        NameSort.Style = (Style)FindResource(
            _sort == "name" ? "AccentButton" : "GhostButton");
        NewestSort.Style = (Style)FindResource(
            _sort == "newest" ? "AccentButton" : "GhostButton");
    }

    private async Task LoadCatalogAsync(bool force, bool append = false)
    {
        if (_source == ModSource.Local)
        {
            return;
        }

        if (!append)
        {
            _page = 1;
        }

        _catalogCts?.Cancel();
        _catalogCts?.Dispose();
        _catalogCts = new CancellationTokenSource();
        var token = _catalogCts.Token;

        CatalogStatus.Text = append ? "Загружаю ещё…" : "Загрузка каталога…";

        try
        {
            var result = await _viewModel.LoadModsCatalogAsync(
                _row,
                _source,
                SearchBox.Text,
                _sort,
                force,
                _page,
                token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            if (result.NeedsNexusKey)
            {
                _catalogRows.Clear();
                _hasMore = false;
                CatalogStatus.Text = "Nexus временно ограничил доступ. Попробуйте позже или откройте поиск на сайте Nexus.";
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                if (!append)
                {
                    _catalogRows.Clear();
                }

                _hasMore = false;
                CatalogStatus.Text = result.Error;
                return;
            }

            if (!append)
            {
                _catalogRows.Clear();
            }

            var installed = _viewModel.GetInstalledMods(_row)
                .Select(mod => mod.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in result.Items)
            {
                var row = new ModCatalogRow(item)
                {
                    IsInstalled = installed.Contains(item.Id),
                };
                _catalogRows.Add(row);
                _ = row.LoadIconAsync();
            }

            var sourceName = _source == ModSource.Thunderstore
                ? "Thunderstore"
                : "Nexus Mods";
            var place = _source == ModSource.Thunderstore
                ? result.Community
                : result.NexusDomain;
            _page = result.Page;
            if (_source == ModSource.Nexus && !string.IsNullOrWhiteSpace(result.NexusDomain))
            {
                _nexusDomain = result.NexusDomain;
            }

            _hasMore = result.HasMore && result.Items.Count > 0;

            var total = Math.Max(result.Total, _catalogRows.Count);
            CatalogStatus.Text = _catalogRows.Count == 0
                ? $"{sourceName}: ничего не найдено."
                : $"{sourceName}{(string.IsNullOrWhiteSpace(place) ? string.Empty : " · " + place)}"
                  + $" · найдено: {total}"
                  + $" · показано: {_catalogRows.Count}"
                  + (_hasMore ? " · прокрутите вниз, чтобы загрузить ещё" : string.Empty);

            UpdateLaunchButtons();
            if (_hasMore)
            {
                _ = Dispatcher.BeginInvoke(
                    new Action(() => EnsureCatalogFilled()),
                    DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException)
        {
            // Поиск обновлён.
        }
        catch (Exception ex)
        {
            CatalogStatus.Text = "Ошибка загрузки: " + ex.Message;
        }
    }

    private void LoadInstalled()
    {
        var mods = _viewModel.GetInstalledMods(_row);
        _viewModel.EnsureLocalIcons(_row, mods);

        _installedRows = mods
            .Select(mod => new InstalledModRow(mod, OnInstalledEnabledChanged))
            .ToList();
        foreach (var row in _installedRows)
        {
            _ = row.LoadIconAsync();
        }

        InstalledList.ItemsSource = _installedRows;
        UpdateLaunchButtons();

        var enabled = mods.Count(mod => mod.Enabled);
        var status = mods.Count == 0
            ? "Установленных модов пока нет. Откройте каталог Thunderstore или добавьте архив."
            : $"Установлено: {mods.Count} · включено: {enabled}";
        InstalledStatus.Text = status;

        if (mods.Any(mod => string.IsNullOrWhiteSpace(mod.IconUrl)))
        {
            _ = LoadRemoteInstalledIconsAsync(mods);
        }
    }

    private async Task LoadRemoteInstalledIconsAsync(IReadOnlyList<InstalledMod> mods)
    {
        try
        {
            await _viewModel.EnrichInstalledIconsAsync(_row, mods);
            foreach (var row in _installedRows)
            {
                await row.LoadIconAsync();
            }
        }
        catch (Exception)
        {
            // Миниатюры не критичны для работы окна.
        }
    }

    private void OnInstalledEnabledChanged(InstalledModRow row, bool enabled)
    {
        try
        {
            _viewModel.SetModsEnabled(_row, [row.Mod.Id], enabled);
            row.RefreshEnabled();
            InstalledStatus.Text = enabled ? "Мод включён." : "Мод отключён.";
            UpdateLaunchButtons();
        }
        catch (Exception ex)
        {
            row.Mod.Enabled = !enabled;
            row.RefreshEnabled();
            ZocMessageBox.Show(
                "Не удалось сохранить состояние мода: " + ex.Message,
                "Моды",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var mods = _viewModel.GetInstalledMods(_row)
            .Where(mod => mod.Source == ModSource.Thunderstore)
            .ToList();
        if (mods.Count == 0)
        {
            InstalledStatus.Text = "Нет Thunderstore-модов для обновления.";
            return;
        }

        StartOperation("Обновляю все Thunderstore-моды…");
        try
        {
            var count = await _viewModel.UpdateInstalledModsAsync(
                _row,
                mods,
                new Progress<ModInstallProgress>(UpdateProgress),
                _operationCts!.Token);
            FinishOperation(count > 0
                ? $"Обновлено модов: {count}."
                : "Все Thunderstore-моды уже актуальны.");
            LoadInstalled();
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Обновление отменено.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка обновления: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void CheckConflicts_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        StartOperation("Проверяю конфликты модов…");
        try
        {
            var conflicts = await Task.Run(() => ModConflictService.Analyze(_row.Game));
            FinishOperation(conflicts.Count == 0
                ? "Конфликтов не найдено."
                : $"Найдено конфликтов: {conflicts.Count}.");
            if (conflicts.Count == 0)
            {
                ZocMessageBox.Show(
                    "Одинаковых DLL, разных версий одного мода и пропущенных зависимостей не найдено.",
                    "Конфликты модов",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var text = string.Join(
                "\n\n",
                conflicts.Take(10).Select(conflict => conflict.Title + ":\n" + conflict.Detail));
            if (conflicts.Count > 10)
            {
                text += $"\n\n…и ещё {conflicts.Count - 10}.";
            }

            ZocMessageBox.Show(text, "Конфликты модов", MessageBoxButton.OK, MessageBoxImage.Warning);

            var ids = conflicts
                .SelectMany(conflict => conflict.ModIds)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _source = ModSource.Local;
            UpdateSourceVisibility();
            UpdateTabStyles();
            LoadInstalled();
            HighlightConflicts(ids);
            InstalledStatus.Text = conflicts.Count == 1
                ? "Найден конфликт модов. Подсвеченный мод отмечен жёлтым — нажмите в любом месте, чтобы снять подсветку."
                : $"Найдено конфликтов: {conflicts.Count}. Подсвеченные моды отмечены жёлтым — нажмите в любом месте, чтобы снять подсветку.";
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка проверки: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Конфликты модов", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HighlightConflicts(IReadOnlyCollection<string> ids)
    {
        _conflictHighlightActive = ids.Count > 0;
        InstalledModRow? first = null;
        foreach (var row in _installedRows)
        {
            row.IsConflict = ids.Count > 0
                             && ids.Contains(row.Mod.Id);
            if (row.IsConflict && first is null)
            {
                first = row;
            }
        }

        if (first is not null)
        {
            InstalledList.ScrollIntoView(first);
            Dispatcher.BeginInvoke(
                new Action(() => InstalledList.ScrollIntoView(first)),
                DispatcherPriority.Background);
        }
    }

    private void ClearConflictHighlights()
    {
        if (!_conflictHighlightActive)
        {
            return;
        }

        _conflictHighlightActive = false;
        foreach (var row in _installedRows)
        {
            row.IsConflict = false;
        }
    }

    private void ToggleInstalled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: InstalledModRow row })
        {
            return;
        }

        row.Enabled = !row.Enabled;
        row.RefreshEnabled();
        UpdateLaunchButtons();
    }

    private async void ThunderstoreTab_Click(object sender, RoutedEventArgs e)
    {
        _source = ModSource.Thunderstore;
        UpdateSourceVisibility();
        UpdateTabStyles();
        await LoadCatalogAsync(false);
    }

    private async void NexusTab_Click(object sender, RoutedEventArgs e)
    {
        _source = ModSource.Nexus;
        UpdateSourceVisibility();
        UpdateTabStyles();
        await LoadCatalogAsync(false);
    }

    private void InstalledTab_Click(object sender, RoutedEventArgs e)
    {
        _source = ModSource.Local;
        UpdateSourceVisibility();
        UpdateTabStyles();
        LoadInstalled();
    }

    private async void PopularSort_Click(object sender, RoutedEventArgs e)
    {
        _sort = "popular";
        UpdateSortStyles();
        await LoadCatalogAsync(false);
    }

    private async void DownloadsSort_Click(object sender, RoutedEventArgs e)
    {
        _sort = "downloads";
        UpdateSortStyles();
        await LoadCatalogAsync(false);
    }

    private async void NameSort_Click(object sender, RoutedEventArgs e)
    {
        _sort = "name";
        UpdateSortStyles();
        await LoadCatalogAsync(false);
    }

    private async void NewestSort_Click(object sender, RoutedEventArgs e)
    {
        _sort = "newest";
        UpdateSortStyles();
        await LoadCatalogAsync(false);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_source == ModSource.Local || _searchTimer is null)
        {
            return;
        }

        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) =>
        await LoadCatalogAsync(true);

    private async void CatalogList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_hasMore || _loadingMore || _running || _source == ModSource.Local)
        {
            return;
        }

        if (e.ExtentHeight <= 0 || e.ViewportHeight <= 0)
        {
            return;
        }

        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 140)
        {
            return;
        }

        await LoadMoreAsync();
    }

    private void EnsureCatalogFilled()
    {
        if (!_hasMore || _loadingMore || _running)
        {
            return;
        }

        var viewer = FindScrollViewer(CatalogList);
        if (viewer is null)
        {
            return;
        }

        if (viewer.ExtentHeight <= viewer.ViewportHeight + 1)
        {
            _ = LoadMoreAsync();
        }
    }

    private async Task LoadMoreAsync()
    {
        if (_loadingMore || !_hasMore || _running)
        {
            return;
        }

        _loadingMore = true;
        _page++;
        try
        {
            await LoadCatalogAsync(false, append: true);
        }
        finally
        {
            _loadingMore = false;
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer viewer)
        {
            return viewer;
        }

        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var found = FindScrollViewer(
                System.Windows.Media.VisualTreeHelper.GetChild(parent, index));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private void SelectAllCatalog_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _catalogRows)
        {
            row.IsChecked = true;
        }
    }

    private void ClearCatalogSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _catalogRows)
        {
            row.IsChecked = false;
        }
    }

    private async void InstallSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var selected = _catalogRows
            .Where(row => row.IsChecked)
            .Select(row => row.Item)
            .ToList();
        if (selected.Count == 0)
        {
            CatalogStatus.Text = "Отметьте моды галочками.";
            return;
        }

        CatalogStatus.Text = "Проверяю зависимости…";
        InstallSelectedButton.IsEnabled = false;
        ModInstallPlan plan;
        try
        {
            plan = await _viewModel.BuildInstallPlanAsync(
                _row,
                selected,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            CatalogStatus.Text = "Ошибка проверки зависимостей: " + ex.Message;
            InstallSelectedButton.IsEnabled = true;
            return;
        }
        finally
        {
            InstallSelectedButton.IsEnabled = true;
        }

        if (plan.Items.Count == 0 && plan.ManualItems.Count == 0)
        {
            CatalogStatus.Text = "Не удалось найти выбранные моды.";
            return;
        }

        if (plan.Items.Count > 0 && plan.Items.All(item => item.Manual))
        {
            var dialog = new DependenciesWindow(plan)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() != true)
            {
                CatalogStatus.Text = "Установка отменена.";
                return;
            }

            var manual = plan.SelectedManualItems;
            if (manual.Count == 0)
            {
                CatalogStatus.Text = "Не отмечено ни одного мода для открытия.";
                return;
            }

            foreach (var item in manual
                         .Where(item => !string.IsNullOrWhiteSpace(item.PageUrl))
                         .GroupBy(item => item.PageUrl, StringComparer.OrdinalIgnoreCase)
                         .Select(group => group.First()))
            {
                OpenUrl(item.PageUrl);
            }

            CatalogStatus.Text = "Nexus-моды открыты на сайте для ручной установки.";
            return;
        }

        if (plan.Items.Count == 0)
        {
            var manual = plan.SelectedManualItems;
            var answer = ZocMessageBox.Show(
                "Выбраны только Nexus-моды. Они скачиваются вручную через страницу мода.\n\n"
                + "Открыть страницу первого мода?",
                "Моды",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes && manual.Count > 0)
            {
                OpenUrl(manual[0].PageUrl);
            }

            return;
        }

        if (plan.HasDependencies)
        {
            var dialog = new DependenciesWindow(plan)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() != true)
            {
                CatalogStatus.Text = "Установка отменена.";
                return;
            }
        }

        StartOperation("Скачивание и установка модов…");
        try
        {
            var result = await _viewModel.InstallPlanAsync(
                _row,
                plan,
                new Progress<ModInstallProgress>(UpdateProgress),
                _operationCts!.Token);
            FinishOperation(result.Message);

            if (result.ManualItems.Count > 0)
            {
                var answer = ZocMessageBox.Show(
                    result.Message + "\n\nОткрыть страницу первого Nexus-мода?",
                    "Моды",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (answer == MessageBoxResult.Yes)
                {
                    OpenUrl(result.ManualItems[0].PageUrl);
                }
            }

            await LoadCatalogAsync(false);
            LoadInstalled();
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Установка отменена.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SelectAllInstalled_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _installedRows)
        {
            row.IsChecked = true;
        }
    }

    private void ClearInstalledSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _installedRows)
        {
            row.IsChecked = false;
        }
    }

    private void EnableSelected_Click(object sender, RoutedEventArgs e) => SetSelectedEnabled(true);

    private void DisableSelected_Click(object sender, RoutedEventArgs e) => SetSelectedEnabled(false);

    private void SetSelectedEnabled(bool enabled)
    {
        var selected = _installedRows.Where(row => row.IsChecked).ToList();
        if (selected.Count == 0)
        {
            InstalledStatus.Text = "Отметьте моды галочками.";
            return;
        }

        _viewModel.SetModsEnabled(_row, selected.Select(row => row.Mod.Id), enabled);
        foreach (var row in selected)
        {
            row.Mod.Enabled = enabled;
            row.RefreshEnabled();
        }

        InstalledStatus.Text = enabled ? "Моды включены." : "Моды отключены.";
        UpdateLaunchButtons();
    }

    private async void UpdateSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _installedRows.Where(row => row.IsChecked).Select(row => row.Mod).ToList();
        await UpdateModsAsync(selected);
    }

    private async void UpdateOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: InstalledModRow row })
        {
            await UpdateModsAsync([row.Mod]);
        }
    }

    private async void Dependencies_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: InstalledModRow row } || _running || _dependenciesBusy)
        {
            return;
        }

        _dependenciesBusy = true;
        try
        {
            await ShowDependenciesAsync(row);
        }
        catch (Exception ex)
        {
            InstalledStatus.Text = "Ошибка зависимостей: " + ex.Message;
        }
        finally
        {
            _dependenciesBusy = false;
        }
    }

    private async Task ShowDependenciesAsync(InstalledModRow row)
    {
        var mod = row.Mod;
        var dependencies = mod.Dependencies ?? new List<string>();
        var required = mod.RequiredMods is { Count: > 0 }
            ? mod.RequiredMods.ToList()
            : dependencies
                .Select(id => new ModDependencyInfo { Id = id, Name = id })
                .ToList();
        var item = new ModCatalogItem
        {
            Source = mod.Source,
            Id = mod.Id,
            Slug = mod.Slug,
            Name = mod.Name,
            Author = mod.Author,
            Version = mod.Version,
            Description = mod.Description,
            Category = mod.Category,
            IconUrl = mod.IconUrl,
            PageUrl = mod.PageUrl,
            DownloadUrl = mod.DownloadUrl,
            Downloads = mod.Downloads,
            FileSize = mod.FileSize,
            Dependencies = dependencies.ToList(),
            RequiredMods = required,
        };

        InstalledStatus.Text = "Проверяю зависимости…";
        ModInstallPlan plan;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            plan = await _viewModel.BuildInstallPlanAsync(_row, [item], cts.Token);
        }
        catch (Exception ex)
        {
            InstalledStatus.Text = "Не удалось получить зависимости: " + ex.Message;
            return;
        }

        if (_running)
        {
            InstalledStatus.Text = "Дождитесь завершения текущей операции.";
            return;
        }

        // Сам мод уже установлен — в окне зависимостей показываем только их.
        // Лоадер (BepInEx/MelonLoader) не является зависимостью этого мода.
        plan.Items.RemoveAll(planItem =>
            planItem.IsLoader
            || string.Equals(planItem.Item.Id, mod.Id, StringComparison.OrdinalIgnoreCase));
        plan.ManualItems.RemoveAll(manual =>
            string.Equals(manual.Id, mod.Id, StringComparison.OrdinalIgnoreCase));

        if (plan.Items.Count == 0)
        {
            InstalledStatus.Text = required.Count > 0 || dependencies.Count > 0
                ? "Не удалось получить зависимости. Проверьте интернет и повторите."
                : "У этого мода нет зависимостей.";
            return;
        }

        if (plan.Items.All(planItem => planItem.IsInstalled))
        {
            InstalledStatus.Text = "Все зависимости уже установлены.";
            return;
        }

        var dialog = new DependenciesWindow(plan)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true)
        {
            InstalledStatus.Text = "Установка зависимостей отменена.";
            return;
        }

        if (dialog.ManualOnly)
        {
            var pages = plan.SelectedManualItems
                .Select(manual => manual.PageUrl)
                .Where(page => !string.IsNullOrWhiteSpace(page))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var page in pages.Take(6))
            {
                OpenUrl(page);
            }

            InstalledStatus.Text = pages.Count > 0
                ? $"Открыто страниц для ручной установки: {Math.Min(pages.Count, 6)}."
                : "Для этих зависимостей нет ссылок на страницы — установите их вручную.";
            return;
        }

        StartOperation("Установка зависимостей…");
        try
        {
            var result = await _viewModel.InstallPlanAsync(
                _row,
                plan,
                new Progress<ModInstallProgress>(UpdateProgress),
                _operationCts!.Token);
            FinishOperation(result.Message);
            LoadInstalled();
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Установка зависимостей отменена.");
            LoadInstalled();
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка установки зависимостей: " + ex.Message);
            LoadInstalled();
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task UpdateModsAsync(IReadOnlyList<InstalledMod> mods)
    {
        if (_running)
        {
            return;
        }

        if (mods.Count == 0)
        {
            InstalledStatus.Text = "Отметьте моды галочками.";
            return;
        }

        StartOperation("Обновление модов…");
        try
        {
            var count = await _viewModel.UpdateInstalledModsAsync(
                _row,
                mods,
                new Progress<ModInstallProgress>(UpdateProgress),
                _operationCts!.Token);
            FinishOperation(count > 0
                ? $"Обновлено модов: {count}."
                : "Обновление недоступно (Nexus/локальные архивы обновляются вручную).");
            LoadInstalled();
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Обновление отменено.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка обновления: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeleteOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: InstalledModRow row })
        {
            DeleteMods([row.Mod]);
        }
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = _installedRows.Where(row => row.IsChecked).Select(row => row.Mod).ToList();
        DeleteMods(selected);
    }

    private void DeleteMods(IReadOnlyList<InstalledMod> mods)
    {
        if (mods.Count == 0)
        {
            InstalledStatus.Text = "Отметьте моды галочками.";
            return;
        }

        var answer = ZocMessageBox.Show(
            $"Удалить выбранные моды ({mods.Count})? Архивы будут удалены с диска.",
            "Моды",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _viewModel.DeleteInstalledMods(_row, mods);
        LoadInstalled();
        InstalledStatus.Text = $"Удалено модов: {mods.Count}.";
    }

    private async void AddArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Добавить архив мода",
            Filter = "Архивы модов (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            await ImportDroppedAsync(new[] { dialog.FileName });
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку с модом",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            await ImportDroppedAsync(new[] { dialog.FolderName });
        }
    }

    private async void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        var dialog = new ProfileCodeWindow
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Code))
        {
            return;
        }

        StartOperation("Импорт профиля Thunderstore…");
        try
        {
            var result = await _viewModel.ImportThunderstoreProfileAsync(
                _row,
                dialog.Code,
                new Progress<ModInstallProgress>(UpdateProgress),
                _operationCts!.Token);
            FinishOperation(result.Message);
            _source = ModSource.Local;
            UpdateSourceVisibility();
            UpdateTabStyles();
            LoadInstalled();
            if (!result.Success)
            {
                ZocMessageBox.Show(
                    result.Message,
                    "Импорт профиля",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Импорт отменён.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка импорта: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Импорт профиля", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        StartOperation("Создаю код профиля…");
        try
        {
            var result = await _viewModel.ExportThunderstoreProfileAsync(
                _row,
                _operationCts!.Token);
            if (string.IsNullOrWhiteSpace(result.Code))
            {
                FinishOperation("Нет Thunderstore-модов для экспорта.");
                ZocMessageBox.Show(
                    "В текущей сборке нет Thunderstore-модов. "
                    + "Nexus-моды и моды, добавленные вручную, нельзя передать кодом Thunderstore.",
                    "Экспорт профиля",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var summary = $"Код профиля создан: {result.ModCount} мод(ов).";
            if (result.SkippedCount > 0)
            {
                summary += $" Пропущено не-Thunderstore модов: {result.SkippedCount}.";
            }

            FinishOperation(summary);
            var dialog = new ProfileCodeWindow(result.Code)
            {
                Owner = this,
            };
            dialog.ShowDialog();
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Экспорт отменён.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка экспорта: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Экспорт профиля", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void LaunchMods_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        if (_viewModel.IsTestRunning)
        {
            UpdateTestState();
            FooterStatus.Text = string.IsNullOrWhiteSpace(_viewModel.TestStage)
                ? "Идёт тестирование игры. Дождитесь завершения."
                : "Идёт тестирование: " + _viewModel.TestStage;
            return;
        }

        var enabled = _viewModel.GetInstalledMods(_row).Count(mod => mod.Enabled);
        if (enabled == 0)
        {
            FooterStatus.Text = "Нет включённых модов. Включите хотя бы один мод.";
            return;
        }

        StartOperation("Запуск игры с модами…");
        try
        {
            var result = await _viewModel.LaunchWithModsAsync(
                _row,
                new Progress<ModInstallProgress>(UpdateProgress),
                _operationCts!.Token);
            if (result.Launched)
            {
                SetRunning(false);
                FooterStatus.Text = result.Message;
                DialogResult = true;
                Close();
                return;
            }

            FinishOperation(result.Message);
            ZocMessageBox.Show(result.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Запуск с модами отменён.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка запуска: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenNexusSearch_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_nexusDomain))
        {
            OpenUrl("https://www.nexusmods.com/");
            return;
        }

        var query = SearchBox.Text.Trim();
        var url = $"https://www.nexusmods.com/{Uri.EscapeDataString(_nexusDomain)}/mods/search";
        if (query.Length > 0)
        {
            url += "?keyword=" + Uri.EscapeDataString(query);
        }

        OpenUrl(url);
    }

    private void OpenCatalogPage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModCatalogRow row })
        {
            OpenUrl(row.Item.PageUrl);
        }
    }

    private void StartOperation(string status)
    {
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        SetRunning(true);
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Value = 0;
        ProgressPercent.Text = string.Empty;
        ProgressText.Text = status;
        FooterStatus.Text = status;
    }

    private void FinishOperation(string status)
    {
        SetRunning(false);
        FooterStatus.Text = status;
    }

    private void UpdateProgress(ModInstallProgress progress)
    {
        if (!_running)
        {
            return;
        }

        ProgressBar.IsIndeterminate = progress.Indeterminate;
        if (!progress.Indeterminate)
        {
            ProgressBar.Value = Math.Clamp(progress.Percent, 0, 100);
            ProgressPercent.Text = $"{Math.Clamp(progress.Percent, 0, 100)}%";
        }
        else
        {
            ProgressPercent.Text = string.Empty;
        }

        ProgressText.Text = progress.Status;
    }

    private void SetRunning(bool running)
    {
        _running = running;
        CatalogPanel.IsHitTestVisible = !running;
        InstalledPanel.IsHitTestVisible = !running;
        FooterActionsPanel.IsEnabled = !running;
        ProgressPanel.Visibility = running
            ? Visibility.Visible
            : _viewModel.IsTestRunning ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = running;
        UpdateLaunchButtons();
        if (!running)
        {
            UpdateTestState();
        }
    }

    private void UpdateLaunchButtons()
    {
        var hasEnabled = _installedRows.Any(row => row.Enabled);
        var canLaunch = hasEnabled && !_running && !_viewModel.IsTestRunning;
        LaunchModsButton.IsEnabled = canLaunch;
        CatalogLaunchButton.IsEnabled = canLaunch;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GamesViewModel.IsTestRunning)
            or nameof(GamesViewModel.TestStage)
            or nameof(GamesViewModel.TestProgress)
            or nameof(GamesViewModel.TestStatusText))
        {
            UpdateTestState();
        }
    }

    private void UpdateTestState()
    {
        if (_viewModel.IsTestRunning && !_running)
        {
            _showingTest = true;
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Value = Math.Clamp(_viewModel.TestProgress, 0, 100);
            ProgressPercent.Text = $"{Math.Clamp(_viewModel.TestProgress, 0, 100)}%";
            ProgressText.Text = _viewModel.TestStatusText;
            CancelButton.IsEnabled = false;
            LaunchModsButton.IsEnabled = false;
            CatalogLaunchButton.IsEnabled = false;
            return;
        }

        if (_showingTest && !_running)
        {
            _showingTest = false;
            ProgressPanel.Visibility = Visibility.Collapsed;
            CancelButton.IsEnabled = false;
        }

        UpdateLaunchButtons();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_running)
        {
            return;
        }

        CancelButton.IsEnabled = false;
        ProgressText.Text = "Отменяю…";
        _operationCts?.Cancel();
    }

    private void RefreshDropTarget()
    {
        // Некоторые прозрачные WPF-окна не регистрируют OLE drop target
        // при первом включении AllowDrop. Повторное включение после создания HWND
        // заставляет WPF зарегистрировать цель заново.
        AllowDrop = false;
        AllowDrop = true;
    }

    private static void EnableDropForVisualTree(DependencyObject parent)
    {
        if (parent is UIElement element)
        {
            element.AllowDrop = true;
        }

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            EnableDropForVisualTree(VisualTreeHelper.GetChild(parent, index));
        }
    }

    private void Window_PreviewDragEnter(object sender, DragEventArgs e)
    {
        HandleDragOver(e);
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e) => HandleDragOver(e);

    private void Window_PreviewDragLeave(object sender, DragEventArgs e) => HandleDragLeave(e);

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        await HandleDropAsync(e);
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        HandleDragOver(e);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        HandleDragOver(e);
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        HandleDragLeave(e);
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        await HandleDropAsync(e);
    }

    private void HandleDragOver(DragEventArgs e)
    {
        // Принимаем любой FileDrop. Проверка zip/папки выполняется при отпускании,
        // чтобы курсор не превращался в «запрещено» над вложенными контролами.
        if (_running || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        ShowDropOverlay();
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void HandleDragLeave(DragEventArgs e)
    {
        var position = e.GetPosition(this);
        if (position.X < 0 || position.Y < 0
            || position.X > ActualWidth || position.Y > ActualHeight)
        {
            HideDropOverlay();
        }
    }

    private async Task HandleDropAsync(DragEventArgs e)
    {
        HideDropOverlay();
        if (_running || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            return;
        }

        await ImportDroppedAsync(paths);
    }

    private void ShowDropOverlay()
    {
        if (DropOverlay.Visibility == Visibility.Visible)
        {
            return;
        }

        WindowBody.Effect = new BlurEffect
        {
            Radius = 7,
            KernelType = KernelType.Gaussian,
        };
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void HideDropOverlay()
    {
        if (DropOverlay.Visibility == Visibility.Collapsed
            && WindowBody.Effect is null)
        {
            return;
        }

        WindowBody.Effect = null;
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task ImportDroppedAsync(IReadOnlyList<string> paths)
    {
        var valid = paths
            .Where(path =>
                Directory.Exists(path)
                || (File.Exists(path)
                    && Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".7z" or ".rar"))
            .ToList();
        if (valid.Count == 0)
        {
            FooterStatus.Text = "Перетащите архив .zip, .7z, .rar или папку с модом.";
            return;
        }

        StartOperation("Проверяю и добавляю мод…");
        var messages = new List<string>();
        var added = 0;
        var layouts = new List<string>();
        try
        {
            foreach (var path in valid)
            {
                var result = await _viewModel.ImportManualModAsync(
                    _row,
                    path,
                    _operationCts!.Token);
                messages.Add(result.Message);
                if (result.Success)
                {
                    added++;
                    if (!string.IsNullOrWhiteSpace(result.Layout))
                    {
                        layouts.Add(result.Layout);
                    }
                }
            }

            _source = ModSource.Local;
            UpdateSourceVisibility();
            UpdateTabStyles();
            LoadInstalled();
            InstalledStatus.Text = string.Join(Environment.NewLine, messages);

            var summary = added == 0
                ? "Не удалось добавить моды."
                : $"Добавлено модов: {added} · источник Manual"
                  + (layouts.Count > 0
                      ? " · установка: " + string.Join(", ", layouts.Distinct())
                      : string.Empty);
            FinishOperation(summary);
            FooterStatus.Text = summary;
        }
        catch (OperationCanceledException)
        {
            FinishOperation("Импорт отменён.");
        }
        catch (Exception ex)
        {
            FinishOperation("Ошибка импорта: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Моды", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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
            return;
        }

        e.Cancel = true;
        FooterStatus.Text = "Отменяю… дождитесь завершения.";
        _operationCts?.Cancel();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            Cancel_Click(sender, e);
            return;
        }

        Close();
    }

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Браузер может быть недоступен.
        }
    }
}
