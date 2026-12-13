using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class CoopModWindow : Window
{
    private readonly GamesViewModel _viewModel;
    private readonly GameRow _row;
    private readonly IReadOnlyList<CoopModRow> _mods;
    private CancellationTokenSource? _cts;
    private bool _running;

    public CoopModWindow(GamesViewModel viewModel, GameRow row)
    {
        InitializeComponent();
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 16);
        MaxWidth = Math.Max(640, SystemParameters.WorkArea.Width - 16);
        WindowAnimations.Enable(this);
        _viewModel = viewModel;
        _row = row;

        TitleText.Text = $"CO-OP для «{row.Name}»";
        _mods = row.CoopMods
            .OrderByDescending(mod => mod.CoopPct)
            .ThenBy(mod => mod.Project, StringComparer.CurrentCultureIgnoreCase)
            .Select(mod => new CoopModRow(
                mod,
                viewModel.IsCoopModInstalled(mod),
                viewModel.IsDefaultCoopMod(row, mod)))
            .ToList();

        ModsList.ItemsSource = _mods;
        CountText.Text = _mods.Count == 1 ? "1 проект" : $"{_mods.Count} проектов";

        if (_mods.Count > 0)
        {
            ModsList.SelectedIndex = 0;
        }
        else
        {
            FooterStatus.Text = "Для этой игры на coopanything.app не найдено готовых кооп-модов.";
            InstallButton.IsEnabled = false;
            PageButton.IsEnabled = false;
        }
    }

    private CoopModRow? SelectedRow => ModsList.SelectedItem as CoopModRow;

    private CoopModInfo? SelectedMod => SelectedRow?.Mod;

    private void ModsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateDetails();

    private void UpdateDetails()
    {
        var row = SelectedRow;
        var mod = row?.Mod;
        if (mod is null || row is null)
        {
            SelectedProject.Text = string.Empty;
            SelectedKind.Text = string.Empty;
            SelectedMeta.Text = string.Empty;
            SelectedSummary.Text = string.Empty;
            SelectedRequires.Text = string.Empty;
            CacheText.Visibility = Visibility.Collapsed;
            InstallButton.IsEnabled = false;
            PageButton.IsEnabled = false;
            return;
        }

        SelectedProject.Text = mod.Project;
        SelectedKind.Text = $"{mod.KindLabel} · {mod.StageLabel}"
                            + (row.IsDefault ? " · по умолчанию" : string.Empty);

        var parts = new List<string>
        {
            $"готовность {mod.CoopPct}%",
            mod.VersionLabel,
        };
        if (!string.IsNullOrWhiteSpace(mod.Toolchain))
        {
            parts.Add(mod.Toolchain!);
        }

        if (!string.IsNullOrWhiteSpace(mod.Players))
        {
            parts.Add("игроков: " + mod.Players);
        }

        SelectedMeta.Text = string.Join(" · ", parts);
        SelectedSummary.Text = string.IsNullOrWhiteSpace(mod.Summary) ? string.Empty : mod.Summary!;
        SelectedRequires.Text = string.IsNullOrWhiteSpace(mod.Requires)
            ? string.Empty
            : "Требуется: " + mod.Requires;

        CacheText.Text = row.IsInstalled
            ? "Мод скачан и готов к запуску."
            : "Мод ещё не скачан.";
        CacheText.Visibility = Visibility.Visible;
        InstallButton.Content = row.IsInstalled ? "Запустить с модом" : "Скачать и запустить";
        InstallButton.IsEnabled = !_running;
        PageButton.IsEnabled = !_running && mod.PageUrl.Length > 0;
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        var mod = row?.Mod;
        if (mod is null || row is null || _running)
        {
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        SetRunning(true);
        FooterStatus.Text = "Готовлю CO-OP мод…";
        ProgressBar.IsIndeterminate = true;
        ProgressPercent.Text = string.Empty;
        ProgressText.Text = "Подготовка…";

        try
        {
            var result = await _viewModel.LaunchWithCoopAsync(
                _row,
                mod,
                new Progress<CoopProgress>(UpdateProgress),
                _cts.Token);

            if (result.Launched)
            {
                row.IsInstalled = true;
                SetRunning(false);
                FooterStatus.Text = result.Message;
                DialogResult = true;
                Close();
                return;
            }

            row.IsInstalled = _viewModel.IsCoopModInstalled(mod);
            SetRunning(false);
            FooterStatus.Text = result.Message;

            if (result.NeedsManualInstall)
            {
                var answer = ZocMessageBox.Show(
                    result.Message + "\n\nОткрыть страницу мода?",
                    "CO-OP мод",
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
                    "CO-OP мод",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            SetRunning(false);
            FooterStatus.Text = "Запуск с CO-OP отменён, изменения откатились.";
            ProgressText.Text = "Отменено.";
        }
        catch (Exception ex)
        {
            SetRunning(false);
            FooterStatus.Text = "Ошибка: " + ex.Message;
            ZocMessageBox.Show(ex.Message, "CO-OP мод", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateProgress(CoopProgress progress)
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
        ModsList.IsHitTestVisible = !running;
        InstallButton.IsEnabled = !running;
        PageButton.IsEnabled = !running && SelectedMod?.PageUrl.Length > 0;
        ActionsPanel.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        ProgressPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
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
        _cts?.Cancel();
    }

    private void Page_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedMod is { } mod)
        {
            CoopModInstaller.OpenPage(mod);
        }
    }

    private void SetDefault_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CoopModRow row })
        {
            return;
        }

        _viewModel.SetDefaultCoopMod(_row, row.Mod);
        foreach (var item in _mods)
        {
            item.IsDefault = ReferenceEquals(item, row);
        }

        UpdateDetails();
        FooterStatus.Text = $"По умолчанию выбран мод «{row.Project}».";
    }

    private void DeleteMod_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CoopModRow row } || _running)
        {
            return;
        }

        var answer = ZocMessageBox.Show(
            $"Удалить скачанный CO-OP мод «{row.Project}»?",
            "CO-OP мод",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _viewModel.DeleteCoopMod(row.Mod);
        row.IsInstalled = false;
        row.IsDefault = false;
        UpdateDetails();
        FooterStatus.Text = $"Мод «{row.Project}» удалён из кэша.";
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
        _cts?.Cancel();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
