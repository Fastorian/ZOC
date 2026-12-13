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
            _music.Favorites.CollectionChanged -= Collection_Changed;
            _music.Playlists.CollectionChanged -= Collection_Changed;
            _music.PlaylistTracks.CollectionChanged -= Collection_Changed;
            _music.SearchResults.CollectionChanged -= Collection_Changed;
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
        _music.SearchResults.CollectionChanged += Collection_Changed;
        _music.MixTracks.CollectionChanged += Collection_Changed;

        _music.SetPageActive(IsVisible);
        AnimateSection();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _music?.SetPageActive(e.NewValue is true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_music is null)
        {
            return;
        }

        _music.PropertyChanged -= Music_PropertyChanged;
        _music.Player.PropertyChanged -= Player_PropertyChanged;
        _music.Favorites.CollectionChanged -= Collection_Changed;
        _music.Playlists.CollectionChanged -= Collection_Changed;
        _music.PlaylistTracks.CollectionChanged -= Collection_Changed;
        _music.SearchResults.CollectionChanged -= Collection_Changed;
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

    private void LibraryFilterClear_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MusicViewModel music)
        {
            music.LibraryFilter = string.Empty;
        }

        LibraryFilterBox.Focus();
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
            or nameof(MusicViewModel.IsPlaylistOpen))
        {
            AnimateSection();
        }

        if (e.PropertyName is nameof(MusicViewModel.SelectedService)
            && _music is not null
            && _serviceReady)
        {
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

        // A page to the right slides in from the right, a page to the left from the left.
        var direction = (int)to >= (int)from ? 1 : -1;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = System.TimeSpan.FromMilliseconds(260);

        ServiceShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(direction * 46, 0, duration) { EasingFunction = ease });
        ServiceRoot.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, System.TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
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

    private void Collection_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_libraryPulseQueued)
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
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        LibraryContent.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.35, 1, System.TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = ease,
            });
        LibraryShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(7, 0, System.TimeSpan.FromMilliseconds(230))
            {
                EasingFunction = ease,
            });
    }

    private void AnimatePulse()
    {
        LibraryContent.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.55, 1, System.TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void FavoritesScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer)
        {
            return;
        }

        scrollViewer.ScrollToVerticalOffset(
            scrollViewer.VerticalOffset - e.Delta / 3.0);
        e.Handled = true;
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

        object? item = list.Items.Cast<object?>().FirstOrDefault(candidate =>
            string.Equals(ItemKey(candidate), current.Key, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return false;
        }

        if (FindContainer(list, item) is not FrameworkElement container
            || container.ActualHeight <= 0)
        {
            return false;
        }

        if (FindScrollViewer(list) is not { } scroll)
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
    /// Находит контейнер элемента и в обычных, и в сгруппированных списках
    /// («Любимые» группируются по разделу).
    /// </summary>
    private static FrameworkElement? FindContainer(ListBox list, object item)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement direct)
        {
            return direct;
        }

        // В сгруппированных списках («Любимые») верхний генератор отдаёт
        // GroupItem, поэтому ищем строку по DataContext в визуальном дереве.
        return FindItemContainer(list, item);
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
            ShowReturnButton(scrolledList);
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
