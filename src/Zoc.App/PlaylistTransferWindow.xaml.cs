using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class PlaylistTransferWindow : Window
{
    private readonly MusicViewModel _music;
    private readonly string _sourceService;
    private readonly string? _sourceLinkKey;
    private readonly Func<CancellationToken, Task<(IReadOnlyList<VkAudioTrack> Tracks, int Expected)>>? _favoritesLoader;
    private readonly ObservableCollection<TransferTrackItem> _items = new();
    private CancellationTokenSource? _transferCts;
    private CancellationTokenSource? _loaderCts;
    private bool _transferring;
    private bool _loadingTracks;
    private bool _bulkSelection;

    public PlaylistTransferWindow(
        MusicViewModel music,
        IReadOnlyList<VkAudioTrack> tracks,
        string sourceService,
        string initialName,
        bool lockName,
        string? sourceLinkKey = null,
        Func<CancellationToken, Task<(IReadOnlyList<VkAudioTrack> Tracks, int Expected)>>? favoritesLoader = null)
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(520, work.Width - 32));
        Height = Math.Min(Height, Math.Max(560, work.Height - 32));

        _music = music;
        _sourceService = sourceService;
        _sourceLinkKey = sourceLinkKey;
        _favoritesLoader = favoritesLoader;
        SubtitleText.Text = sourceService == "vk"
            ? "Источник: VK Музыка"
            : "Источник: Яндекс Музыка";
        NameBox.Text = initialName;
        NameBox.IsReadOnly = lockName;
        Title = string.IsNullOrWhiteSpace(initialName)
            ? "Перенос плейлиста"
            : "Перенос: " + initialName.Trim();
        HeaderText.Text = Title;

        foreach (var track in tracks)
        {
            var item = new TransferTrackItem(track);
            item.PropertyChanged += Item_PropertyChanged;
            _items.Add(item);
        }

        TrackList.ItemsSource = _items;
        ServiceBox.ItemsSource = new[]
        {
            new TransferServiceOption("vk", "VK Музыка"),
            new TransferServiceOption("yandex", "Яндекс Музыка"),
        };
        ServiceBox.SelectedValue = sourceService == "vk" ? "yandex" : "vk";
        ServiceBox.SelectionChanged += (_, _) => UpdateServiceHint();
        if (_favoritesLoader is not null)
        {
            _loadingTracks = true;
            StatusText.Text = tracks.Count > 0
                ? $"Загружаю все любимые треки… Уже доступно: {tracks.Count}."
                : "Загружаю все любимые треки…";
            TransferProgress.Visibility = Visibility.Visible;
            TransferProgress.IsIndeterminate = true;
            SelectAllButton.IsEnabled = false;
            ClearAllButton.IsEnabled = false;
            Loaded += async (_, _) => await LoadAllTracksAsync();
        }

        UpdateServiceHint();
        UpdateSummary();
        Closing += (_, _) =>
        {
            _transferCts?.Cancel();
            _loaderCts?.Cancel();
        };
    }

    private async Task LoadAllTracksAsync()
    {
        if (_favoritesLoader is null)
        {
            return;
        }

        _loaderCts = new CancellationTokenSource();
        try
        {
            var result = await _favoritesLoader(_loaderCts.Token);
            if (!IsVisible)
            {
                return;
            }

            if (result.Expected > 0 && result.Tracks.Count < result.Expected)
            {
                var answer = ZocMessageBox.Show(
                    $"Загружено {result.Tracks.Count} из {result.Expected} любимых треков. "
                    + "Недоступные или непрочитанные треки пропущены."
                    + Environment.NewLine + Environment.NewLine
                    + "Продолжить перенос?",
                    "Перенос любимых",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    DialogResult = false;
                    return;
                }
            }

            if (result.Tracks.Count == 0)
            {
                ZocMessageBox.Show(
                    "В любимых треках нет треков для переноса.",
                    "Перенос любимых",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                DialogResult = false;
                return;
            }

            _bulkSelection = true;
            try
            {
                foreach (var item in _items)
                {
                    item.PropertyChanged -= Item_PropertyChanged;
                }

                _items.Clear();
                foreach (var track in result.Tracks)
                {
                    var item = new TransferTrackItem(track);
                    item.PropertyChanged += Item_PropertyChanged;
                    _items.Add(item);
                }
            }
            finally
            {
                _bulkSelection = false;
            }

            StatusText.Text = $"Загружено треков: {_items.Count}.";
        }
        catch (OperationCanceledException)
        {
            // Окно закрыли во время загрузки.
        }
        catch (Exception ex)
        {
            if (IsVisible)
            {
                ZocMessageBox.Show(
                    "Не удалось загрузить все любимые треки: " + ex.Message
                    + Environment.NewLine + Environment.NewLine
                    + "Перенос отменён, чтобы не создать неполный плейлист. Попробуйте ещё раз.",
                    "Перенос любимых",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                DialogResult = false;
            }
        }
        finally
        {
            _loadingTracks = false;
            _loaderCts?.Dispose();
            _loaderCts = null;
            if (IsVisible)
            {
                TransferProgress.Visibility = Visibility.Collapsed;
                TransferProgress.IsIndeterminate = false;
                SelectAllButton.IsEnabled = true;
                ClearAllButton.IsEnabled = true;
                UpdateSummary();
            }
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_bulkSelection && e.PropertyName == nameof(TransferTrackItem.IsSelected))
        {
            UpdateSummary();
        }
    }

    private void TrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Реальное состояние выбора живёт в чекбоксах (TransferTrackItem),
        // а подсветка ListBox только путала бы пользователя.
        if (TrackList.SelectedItem is not null)
        {
            TrackList.SelectedItem = null;
        }
    }

    private void TrackList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_transferring
            || e.ChangedButton != MouseButton.Left
            || FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext
            is TransferTrackItem item)
        {
            item.IsSelected = !item.IsSelected;
            TrackList.SelectedItem = null;
            e.Handled = true;
        }
    }

    private void TrackList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_transferring)
        {
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = source is System.Windows.Media.Visual
                ? System.Windows.Media.VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetAll(true);

    private void ClearAll_Click(object sender, RoutedEventArgs e) => SetAll(false);

    private void SetAll(bool selected)
    {
        _bulkSelection = true;
        try
        {
            foreach (var item in _items)
            {
                item.IsSelected = selected;
            }
        }
        finally
        {
            _bulkSelection = false;
        }

        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var selected = _items.Count(item => item.IsSelected);
        SelectionSummary.Text = _loadingTracks && _items.Count == 0
            ? "Загрузка любимых треков…"
            : $"Выбрано: {selected} из {_items.Count}";
        if (!_transferring)
        {
            TransferButton.IsEnabled = !_loadingTracks && selected > 0 && IsTargetAuthorized();
        }
    }

    private string? TargetService => (ServiceBox.SelectedItem as TransferServiceOption)?.Key;

    private bool IsTargetAuthorized() =>
        TargetService is { } target
        && !string.Equals(target, _sourceService, StringComparison.OrdinalIgnoreCase)
        && (target == "vk" ? _music.IsAuthorized : _music.IsYandexAuthorized);

    private void UpdateServiceHint()
    {
        var target = TargetService;
        if (string.Equals(target, _sourceService, StringComparison.OrdinalIgnoreCase))
        {
            ServiceHint.Text = "Выберите другой сервис для переноса.";
        }
        else
        {
            ServiceHint.Text = target switch
            {
                "vk" when !_music.IsAuthorized => "VK Музыка не авторизована",
                "yandex" when !_music.IsYandexAuthorized => "Яндекс Музыка не авторизована",
                "vk" => "Треки будут найдены в VK Музыке",
                "yandex" => "Треки будут найдены в Яндекс Музыке",
                _ => string.Empty,
            };
        }
        TransferButton.IsEnabled = !_transferring
                                   && !_loadingTracks
                                   && _items.Any(item => item.IsSelected)
                                   && IsTargetAuthorized();
    }

    private async void Transfer_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingTracks)
        {
            return;
        }

        if (_transferring)
        {
            _transferCts?.Cancel();
            StatusText.Text = "Останавливаю перенос…";
            TransferButton.IsEnabled = false;
            return;
        }

        var title = NameBox.Text.Trim();
        if (title.Length == 0)
        {
            StatusText.Text = "Укажите название плейлиста.";
            NameBox.Focus();
            return;
        }

        var target = TargetService;
        if (target is null)
        {
            StatusText.Text = "Выберите сервис назначения.";
            return;
        }

        var selected = _items
            .Where(item => item.IsSelected)
            .Select(item => item.Track)
            .ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = "Отметьте хотя бы один трек.";
            return;
        }

        if (selected.Count > 300)
        {
            var answer = ZocMessageBox.Show(
                $"Выбрано {selected.Count} треков. Поиск совпадений может занять "
                + "несколько минут, а сервис может ограничить частоту запросов."
                + Environment.NewLine + Environment.NewLine
                + "Продолжить перенос?",
                "Перенос плейлиста",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        _transferring = true;
        _transferCts = new CancellationTokenSource();
        TransferButton.Content = "Остановить";
        TransferButton.IsEnabled = true;
        // Не трогаем TrackList.IsEnabled/Opacity: блокируем ввод затемняющей пеленой
        // поверх списка, чтобы он гарантированно сохранял тёмный фон.
        TransferButton.Focus();
        TrackListOverlay.Visibility = Visibility.Visible;
        SelectAllButton.IsEnabled = false;
        ClearAllButton.IsEnabled = false;
        ServiceBox.IsEnabled = false;
        NameBox.IsEnabled = false;
        TransferProgress.Visibility = Visibility.Visible;
        TransferProgress.IsIndeterminate = false;
        TransferProgress.Value = 0;
        StatusText.Text = "Ищу треки в сервисе назначения…";

        try
        {
            var progress = new Progress<PlaylistTransferProgress>(value =>
            {
                TransferProgress.Maximum = Math.Max(1, value.Total);
                TransferProgress.Value = value.Processed;
                StatusText.Text = $"Ищу треки: {value.Processed} из {value.Total}…";
            });

            var result = await _music.TransferTracksAsync(
                selected,
                target,
                title,
                progress,
                _transferCts.Token,
                _sourceService,
                _sourceLinkKey);
            if (!result.Success)
            {
                StatusText.Text = result.Error ?? "Не удалось перенести плейлист.";
                return;
            }

            var summary = $"Перенесено: {result.Added}.";
            if (result.Skipped > 0)
            {
                summary += $" Не найдено: {result.Skipped}.";
            }
            if (result.Failed > 0)
            {
                summary += $" Не удалось проверить: {result.Failed}.";
            }
            StatusText.Text = summary;
            if (IsVisible)
            {
                ZocMessageBox.Show(
                    summary + Environment.NewLine + Environment.NewLine
                    + "Плейлист появится в выбранном сервисе.",
                    "Перенос завершён",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                DialogResult = true;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Перенос остановлен.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка переноса: " + ex.Message;
        }
        finally
        {
            _transferring = false;
            _transferCts?.Dispose();
            _transferCts = null;
            TransferButton.Content = "Перенести";
            TransferProgress.Visibility = Visibility.Collapsed;
            TrackListOverlay.Visibility = Visibility.Collapsed;
            SelectAllButton.IsEnabled = true;
            ClearAllButton.IsEnabled = true;
            ServiceBox.IsEnabled = true;
            NameBox.IsEnabled = true;
            UpdateSummary();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_transferring)
        {
            _transferCts?.Cancel();
            StatusText.Text = "Останавливаю перенос…";
            TransferButton.IsEnabled = false;
            return;
        }

        DialogResult = false;
    }
}

public sealed class TransferTrackItem : ObservableObject
{
    private bool _isSelected = true;

    public TransferTrackItem(VkAudioTrack track)
    {
        Track = track;
    }

    public VkAudioTrack Track { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public sealed record TransferServiceOption(string Key, string Display);
