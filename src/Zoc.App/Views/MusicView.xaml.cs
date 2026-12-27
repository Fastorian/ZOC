using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Zoc.App.Controls;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App.Views;

public partial class MusicView : UserControl
{
    private MusicViewModel? _music;
    private bool _libraryPulseQueued;
    private MusicServiceKind _lastService = MusicServiceKind.Vk;
    private bool _serviceReady;
    private ListBox? _lastScrolledTrackList;
    private DispatcherTimer? _returnScrollTimer;
    private DispatcherTimer? _returnButtonCheckTimer;
    private ListBox? _returnItemList;
    private string? _returnItemKey;
    private int _returnItemIndex = -1;
    private int _returnItemCount = -1;
    private ListBox? _returnScrollList;
    private ScrollViewer? _returnScrollViewer;
    private long _suppressPulseUntilTicks;
    private long _sectionAnimationUntilTicks;

    public MusicView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MusicViewModel music || ReferenceEquals(_music, music))
        {
            return;
        }

        if (_music is not null)
        {
            _music.PropertyChanged -= Music_PropertyChanged;
            _music.Player.PropertyChanged -= Player_PropertyChanged;
            _music.WaveGatherStarted -= OnWaveGatherStarted;
            _music.WaveReleaseAnimation = null;
            SetHeroAnimationActive(false);
            _music.Favorites.CollectionChanged -= Collection_Changed;
            _music.Playlists.CollectionChanged -= Collection_Changed;
            _music.PlaylistTracks.CollectionChanged -= Collection_Changed;
            _music.MixTracks.CollectionChanged -= Collection_Changed;
        }

        _music = music;
        _lastService = music.SelectedService;
        _serviceReady = true;
        _music.PropertyChanged += Music_PropertyChanged;
        _music.Player.PropertyChanged += Player_PropertyChanged;
        _music.Favorites.CollectionChanged += Collection_Changed;
        _music.Playlists.CollectionChanged += Collection_Changed;
        _music.PlaylistTracks.CollectionChanged += Collection_Changed;
        _music.MixTracks.CollectionChanged += Collection_Changed;
        _music.WaveGatherStarted += OnWaveGatherStarted;
        _music.WaveReleaseAnimation = PlayWaveReleaseAsync;

        _music.SetPageActive(IsVisible);
        // Анимацию появления при первом открытии уже делает PageTransitionHost;
        // не накладываем на неё вторую анимацию прозрачности всей библиотеки.
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _music?.SetPageActive(e.NewValue is true);
    }

    private void OnWaveGatherStarted()
    {
        SetHeroAnimationActive(true);
        FindVisibleParticleWave()?.BeginGather();
    }

    private async Task PlayWaveReleaseAsync()
    {
        SetHeroAnimationActive(true);
        try
        {
            if (FindVisibleParticleWave() is { } wave)
            {
                await wave.ReturnToWaveAsync();
            }
        }
        finally
        {
            SetHeroAnimationActive(false);
        }
    }

    private void SetHeroAnimationActive(bool active)
    {
        if (Window.GetWindow(this) is Zoc.App.MainWindow window)
        {
            window.SetHeroAnimationActive(active);
        }
    }

    private ParticleWave? FindVisibleParticleWave() => FindVisibleParticleWave(this);

    private static ParticleWave? FindVisibleParticleWave(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ParticleWave wave && wave.IsVisible)
            {
                return wave;
            }

            if (FindVisibleParticleWave(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_music is null)
        {
            return;
        }

        _music.PropertyChanged -= Music_PropertyChanged;
        _music.Player.PropertyChanged -= Player_PropertyChanged;
        _music.WaveGatherStarted -= OnWaveGatherStarted;
        _music.WaveReleaseAnimation = null;
        SetHeroAnimationActive(false);
        _music.Favorites.CollectionChanged -= Collection_Changed;
        _music.Playlists.CollectionChanged -= Collection_Changed;
        _music.PlaylistTracks.CollectionChanged -= Collection_Changed;
        _music.MixTracks.CollectionChanged -= Collection_Changed;
        _returnScrollTimer?.Stop();
        _returnScrollTimer = null;
        HideReturnButton();
        _music.SetPageActive(false);
        _music = null;
    }

    private void LibraryFilter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not MusicViewModel music)
        {
            return;
        }

        if (music.IsSearchSuggestionsOpen)
        {
            music.IsSearchSuggestionsOpen = false;
            e.Handled = true;
        }
    }

    private void SearchSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MusicViewModel music
            || sender is not FrameworkElement { DataContext: string suggestion })
        {
            return;
        }

        music.IsSearchSuggestionsOpen = false;
        music.UseSearchSuggestionCommand.Execute(suggestion);
    }

    private void GlobalSearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MusicViewModel music)
        {
            return;
        }

        if (!music.IsFavoriteSearchActive && !music.IsFavoritesVisible)
        {
            music.SelectSectionCommand.Execute("favorites");
        }

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                LibraryFilterBox.Focus();
                Keyboard.Focus(LibraryFilterBox);
                LibraryFilterBox.SelectAll();
            }),
            DispatcherPriority.Input);
    }

    private void LibraryFilterClear_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MusicViewModel music)
        {
            music.LibraryFilter = string.Empty;
        }

        LibraryFilterBox.Focus();
    }

    private void DownloadsFilter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not MusicViewModel music)
        {
            return;
        }

        if (!music.IsDownloadsFilterEmpty)
        {
            music.DownloadsFilter = string.Empty;
            e.Handled = true;
        }
    }

    private void DownloadsFilterClear_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MusicViewModel music)
        {
            music.DownloadsFilter = string.Empty;
        }

        DownloadsFilterBox.Focus();
    }

    private void Player_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MusicPlayerViewModel.Current))
        {
            return;
        }

        if (_lastScrolledTrackList is { IsVisible: true } list)
        {
            ShowReturnButton(list);
        }
        else
        {
            HideReturnButton();
        }
    }

    private void Music_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicViewModel.ActiveSection)
            or nameof(MusicViewModel.IsPlaylistOpen)
            or nameof(MusicViewModel.SelectedService)
            or nameof(MusicViewModel.IsArtistOpen)
            or nameof(MusicViewModel.IsMusicLibraryVisible))
        {
            HideReturnButton();
        }

        if (e.PropertyName is nameof(MusicViewModel.ActiveSection)
            or nameof(MusicViewModel.IsPlaylistOpen)
            or nameof(MusicViewModel.IsTop100AlbumsView)
            or nameof(MusicViewModel.IsRecommendationOpen)
            or nameof(MusicViewModel.IsArtistOpen))
        {
            AnimateSection();
        }

        if (e.PropertyName is nameof(MusicViewModel.SelectedService)
            && _music is not null
            && _serviceReady)
        {
            _suppressPulseUntilTicks = Environment.TickCount64 + 550;
            AnimateServiceSwitch(_lastService, _music.SelectedService);
            _lastService = _music.SelectedService;
        }
    }

    private void AnimateServiceSwitch(MusicServiceKind from, MusicServiceKind to)
    {
        if (from == to)
        {
            return;
        }

        if (UiAnimationSettings.ReduceAnimations)
        {
            ServiceShift.BeginAnimation(TranslateTransform.XProperty, null);
            ServiceRoot.BeginAnimation(OpacityProperty, null);
            ServiceShift.X = 0;
            ServiceRoot.Opacity = 1;
            return;
        }

        // Простое быстрое появление без сдвига и «перелистывания»:
        // содержимое нового сервиса мягко проявляется на месте.
        ServiceShift.BeginAnimation(TranslateTransform.XProperty, null);
        ServiceShift.X = 0;
        ServiceRoot.Opacity = 1;
        ServiceRoot.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, System.TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
    }

    private void TrackList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space))
        {
            return;
        }

        if (e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase)
        {
            return;
        }

        if (sender is not ListBox list || _music is null)
        {
            return;
        }

        var track = list.SelectedItem switch
        {
            MusicTrackRow row => row.Track,
            VkAudioTrack direct => direct,
            _ => null,
        };
        if (track is not null)
        {
            _music.PlayTrackCommand.Execute(track);
            e.Handled = true;
        }
    }

    // Минимальная высота раскладки комнаты: при 100% масштаба она занимает ровно
    // высоту страницы (без скроллбара), а при 110–125% появляется прокрутка.
    private const double AudioPartyRoomMinLayoutHeight = 600;

    private void AudioPartyRoomScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Height <= 0)
        {
            return;
        }

        var target = Math.Max(AudioPartyRoomMinLayoutHeight, Math.Floor(e.NewSize.Height));
        if (double.IsNaN(AudioPartyRoomLayout.Height) || Math.Abs(AudioPartyRoomLayout.Height - target) > 0.5)
        {
            AudioPartyRoomLayout.Height = target;
        }
    }

    private void AudioPartyFavoritesList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Бесконечная лента «Любимых»: у нижнего края списка догружаем следующую страницу.
        if (e.ExtentHeight <= 0
            || e.ViewportHeight <= 0
            || e.VerticalChange <= 0
            || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 64)
        {
            return;
        }

        if (DataContext is MusicViewModel viewModel
            && viewModel.HasMoreAudioPartyFavorites
            && !viewModel.IsAudioPartyFavoritesLoadingMore
            && viewModel.LoadMoreAudioPartyFavoritesCommand.CanExecute(null))
        {
            viewModel.LoadMoreAudioPartyFavoritesCommand.Execute(null);
        }
    }

    private void AudioPartyPlaylistOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Клик по затемнённой области вне окна выбора треков закрывает его.
        if (!ReferenceEquals(e.OriginalSource, sender))
        {
            return;
        }

        if (DataContext is MusicViewModel viewModel
            && viewModel.CloseAudioPartyPlaylistWindowCommand.CanExecute(null))
        {
            viewModel.CloseAudioPartyPlaylistWindowCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void AudioPartySearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MusicViewModel viewModel)
        {
            return;
        }

        if (viewModel.SearchAudioPartyCommand.CanExecute(null))
        {
            viewModel.SearchAudioPartyCommand.Execute(null);
        }

        e.Handled = true;
    }

    private async void AudioPartyReturnToTrack_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MusicViewModel viewModel || AudioPartyQueueList is null)
        {
            return;
        }

        var current = viewModel.AudioPartyQueue.FirstOrDefault(row => row.IsCurrent);
        if (current is null)
        {
            return;
        }

        try
        {
            await ScrollListToTrackAsync(AudioPartyQueueList, current);
        }
        catch (Exception)
        {
            // Прокрутка к текущему треку не должна ронять приложение.
        }
    }

    private void TrackItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || e.ClickCount > 1
            || sender is not ListBoxItem item
            || IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        VkAudioTrack? track = item.DataContext switch
        {
            MusicTrackRow row => row.Track,
            VkAudioTrack direct => direct,
            _ => null,
        };
        if (track is null || _music is null)
        {
            return;
        }

        _music.PlayTrackCommand.Execute(track);
        e.Handled = true;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void AuthPaste_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MusicViewModel viewModel)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(viewModel.AuthPaste))
        {
            viewModel.SubmitAuthCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void VkTokenBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MusicViewModel viewModel)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(viewModel.VkApiToken))
        {
            viewModel.VkTokenLoginCommand.Execute(null);
        }

        e.Handled = true;
    }

    private void Collection_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Пульсируем только при пакетной подмене списка (смена сервиса/раздела),
        // а не на каждом добавлении при догрузке или потоковом поиске.
        if (e.Action != NotifyCollectionChangedAction.Reset
            || _libraryPulseQueued
            || _music is null
            || !_music.IsHomeVisible
            || Environment.TickCount64 < _suppressPulseUntilTicks)
        {
            return;
        }

        _libraryPulseQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new System.Action(() =>
        {
            _libraryPulseQueued = false;
            AnimatePulse();
        }));
    }

    private void AnimateSection()
    {
        if (UiAnimationSettings.ReduceAnimations || !IsVisible)
        {
            LibraryContent.BeginAnimation(OpacityProperty, null);
            LibraryShift.BeginAnimation(TranslateTransform.YProperty, null);
            LibraryContent.Opacity = 1;
            LibraryShift.Y = 0;
            return;
        }

        _sectionAnimationUntilTicks = Environment.TickCount64 + 340;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        LibraryContent.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.18, 1, System.TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = ease,
            });
        LibraryShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, System.TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = ease,
            });
    }

    private void AnimatePulse()
    {
        if (UiAnimationSettings.ReduceAnimations
            || Environment.TickCount64 < _sectionAnimationUntilTicks
            || _music is null
            || !_music.IsHomeVisible)
        {
            return;
        }

        LibraryContent.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.55, 1, System.TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void Artist_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MusicViewModel viewModel
            && sender is FrameworkElement { DataContext: MusicTrackRow row })
        {
            _ = viewModel.OpenArtistAsync(row.Track);
            e.Handled = true;
        }
    }

    private void WaveHero_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            element.Clip = new RectangleGeometry(
                new Rect(0, 0, e.NewSize.Width, e.NewSize.Height),
                20,
                20);
        }
    }

    private void MusicView_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is not MusicViewModel music
            || music.Player.Current is null
            || FindAncestor<ListBox>(e.OriginalSource as DependencyObject) is not { } list)
        {
            return;
        }

        ShowReturnButton(list);
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (list.IsVisible && _music?.Player.Current is not null)
                {
                    ShowReturnButton(list);
                }
            }),
            DispatcherPriority.Input);
    }

    private void ShowReturnButton(ListBox list)
    {
        _lastScrolledTrackList = list;
        if (DataContext is not MusicViewModel music
            || music.Player.Current is null
            || music.IsArtistOpen)
        {
            HideReturnButton();
            return;
        }

        ReturnToTrackButton.Visibility = IsCurrentTrackVisible(list)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void HideReturnButton() =>
        ReturnToTrackButton.Visibility = Visibility.Collapsed;

    private bool IsCurrentTrackVisible(ListBox list)
    {
        if (list.Items.Count == 0
            || _music?.Player.Current is not { } current)
        {
            return true;
        }

        object? item = FindCurrentItem(list, current);
        if (item is null)
        {
            return false;
        }

        if (FindContainer(list, item) is not FrameworkElement container
            || container.ActualHeight <= 0)
        {
            return false;
        }

        if (GetCachedScrollViewer(list) is not { } scroll)
        {
            return true;
        }

        try
        {
            var top = container.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
            var bottom = top + container.ActualHeight;
            var visibleTop = Math.Max(top, 0);
            var visibleBottom = Math.Min(bottom, scroll.ViewportHeight);
            // Трек считается видимым, если показано хотя бы половину строки.
            return visibleBottom - visibleTop >= container.ActualHeight * 0.5;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Ищет текущий трек в списке с кэшированием индекса: во время прокрутки
    /// состав списка не меняется, поэтому повторный перебор O(n) не нужен.
    /// </summary>
    private object? FindCurrentItem(ListBox list, VkAudioTrack current)
    {
        var key = current.Key;
        var count = list.Items.Count;
        if (ReferenceEquals(_returnItemList, list)
            && _returnItemCount == count
            && string.Equals(_returnItemKey, key, StringComparison.OrdinalIgnoreCase)
            && _returnItemIndex >= 0
            && _returnItemIndex < count
            && string.Equals(ItemKey(list.Items[_returnItemIndex]), key, StringComparison.OrdinalIgnoreCase))
        {
            return list.Items[_returnItemIndex];
        }

        for (var i = 0; i < count; i++)
        {
            var candidate = list.Items[i];
            if (string.Equals(ItemKey(candidate), key, StringComparison.OrdinalIgnoreCase))
            {
                _returnItemList = list;
                _returnItemKey = key;
                _returnItemIndex = i;
                _returnItemCount = count;
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Находит контейнер элемента. В обычных виртуализированных списках
    /// контейнер существует только для видимых/закэшированных строк, поэтому
    /// дорогой обход визуального дерева нужен только для сгруппированных списков.
    /// </summary>
    private static FrameworkElement? FindContainer(ListBox list, object item)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement direct)
        {
            return direct;
        }

        if (list.ItemsSource is ICollectionView { Groups.Count: > 0 })
        {
            return FindItemContainer(list, item);
        }

        return null;
    }

    private ScrollViewer? GetCachedScrollViewer(ListBox list)
    {
        if (ReferenceEquals(_returnScrollList, list) && _returnScrollViewer is not null)
        {
            return _returnScrollViewer;
        }

        var scroll = FindScrollViewer(list);
        if (scroll is not null)
        {
            _returnScrollList = list;
            _returnScrollViewer = scroll;
        }

        return scroll;
    }

    /// <summary>
    /// Во время плавной прокрутки ScrollChanged приходит на каждом кадре.
    /// Пересчитываем кнопку «Вернуться к треку» один раз после остановки прокрутки.
    /// </summary>
    private void ScheduleReturnButton(ListBox list)
    {
        _lastScrolledTrackList = list;
        if (_returnButtonCheckTimer is null)
        {
            _returnButtonCheckTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(70),
            };
            _returnButtonCheckTimer.Tick += (_, _) =>
            {
                _returnButtonCheckTimer?.Stop();
                if (_lastScrolledTrackList is { IsVisible: true } currentList
                    && DataContext is MusicViewModel music
                    && music.Player.Current is not null)
                {
                    ShowReturnButton(currentList);
                }
            };
        }

        _returnButtonCheckTimer.Stop();
        _returnButtonCheckTimer.Start();
    }

    private static FrameworkElement? FindItemContainer(DependencyObject root, object item)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ListBoxItem listItem && ReferenceEquals(listItem.DataContext, item))
            {
                return listItem;
            }

            if (FindItemContainer(child, item) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private async void ReturnToTrack_Click(object sender, RoutedEventArgs e)
    {
        HideReturnButton();
        try
        {
            if (DataContext is not MusicViewModel music
                || music.Player.Current is not { } current)
            {
                return;
            }

            music.PrepareReturnToTrack(current);

            // Ждём, пока представление перестроится после смены сервиса/раздела.
            ListBox? list = null;
            for (var attempt = 0; attempt < 20 && list is null; attempt++)
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                if (attempt > 0)
                {
                    await Task.Delay(50);
                }

                list = FindTrackListFor(current);
            }

            if (list is null
                && _lastScrolledTrackList is { IsVisible: true } last
                && last.Items.Cast<object?>().Any(candidate =>
                    string.Equals(ItemKey(candidate), current.Key, StringComparison.OrdinalIgnoreCase)))
            {
                list = last;
            }

            if (list is null)
            {
                return;
            }

            object? item = list.Items.Cast<object?>().FirstOrDefault(candidate =>
                string.Equals(ItemKey(candidate), current.Key, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return;
            }

            await ScrollListToTrackAsync(list, item);
        }
        catch (Exception)
        {
            // Возврат к треку не должен ронять приложение.
        }
    }

    private ListBox? FindTrackListFor(VkAudioTrack track)
    {
        foreach (var list in EnumerateTrackLists(this))
        {
            if (!list.IsVisible || list.Items.Count == 0)
            {
                continue;
            }

            if (list.Items.Cast<object?>().Any(candidate =>
                    string.Equals(ItemKey(candidate), track.Key, StringComparison.OrdinalIgnoreCase)))
            {
                return list;
            }
        }

        return null;
    }

    private static IEnumerable<ListBox> EnumerateTrackLists(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ListBox list)
            {
                yield return list;
            }

            foreach (var nested in EnumerateTrackLists(child))
            {
                yield return nested;
            }
        }
    }

    private async Task ScrollListToTrackAsync(ListBox list, object item)
    {
        // Первая фаза: даём списку создать контейнер (важно при виртуализации),
        // вторая — плавно центрируем строку.
        list.ScrollIntoView(item);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        list.UpdateLayout();

        if (FindScrollViewer(list) is not { } scroll)
        {
            return;
        }

        var container = FindContainer(list, item);
        if (container is null || container.ActualHeight <= 0)
        {
            return;
        }

        try
        {
            var point = container.TransformToAncestor(scroll).Transform(new Point(0, 0));
            var target = scroll.VerticalOffset
                         + point.Y
                         - (scroll.ViewportHeight - container.ActualHeight) / 2;
            AnimateReturnScroll(scroll, Math.Clamp(target, 0, scroll.ScrollableHeight));
        }
        catch (Exception)
        {
            list.ScrollIntoView(item);
        }
    }

    private void AnimateReturnScroll(ScrollViewer scroll, double target)
    {
        _returnScrollTimer?.Stop();
        var start = scroll.VerticalOffset;
        var started = Environment.TickCount64;
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        timer.Tick += (_, _) =>
        {
            var t = Math.Clamp((Environment.TickCount64 - started) / 320.0, 0, 1);
            var eased = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
            scroll.ScrollToVerticalOffset(start + (target - start) * eased);
            if (t >= 1 && ReferenceEquals(_returnScrollTimer, timer))
            {
                timer.Stop();
                _returnScrollTimer = null;
            }
        };
        _returnScrollTimer = timer;
        timer.Start();
    }

    private static string? ItemKey(object? item) => item switch
    {
        VkAudioTrack track => track.Key,
        MusicTrackRow row => row.Track.Key,
        _ => null,
    };

    private static ScrollViewer? FindScrollViewer(DependencyObject? element)
    {
        if (element is null)
        {
            return null;
        }

        if (element is ScrollViewer viewer)
        {
            return viewer;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(element, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match)
            {
                return match;
            }

            element = element is Visual
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return null;
    }

    private void TrackList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Во время анимированного возврата не трогаем кнопку и не догружаем
        // страницы: иначе цель прокрутки «уплывает».
        if (_returnScrollTimer is not null)
        {
            return;
        }

        if (Math.Abs(e.VerticalChange) < 0.01)
        {
            return;
        }

        if (DataContext is MusicViewModel scrolledMusic
            && scrolledMusic.Player.Current is not null
            && FindAncestor<ListBox>(sender as DependencyObject) is { } scrolledList)
        {
            ScheduleReturnButton(scrolledList);
        }

        if (DataContext is not MusicViewModel viewModel
            || e.ExtentHeight - e.VerticalOffset - e.ViewportHeight > 420)
        {
            return;
        }

        if (viewModel.IsPlaylistOpen)
        {
            _ = viewModel.LoadMorePlaylistTracksAsync();
        }
        else if (viewModel.IsFavoritesVisible
                 && !viewModel.IsFavoriteSearchActive
                 && !viewModel.IsFavoritesPagingCoolingDown)
        {
            _ = viewModel.LoadMoreFavoritesAsync();
        }
    }

}
