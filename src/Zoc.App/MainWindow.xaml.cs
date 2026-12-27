using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Zoc.App.Controls;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class MainWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmDisplayChange = 0x007E;
    private const uint MonitorDefaultToNull = 0;
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const int SwShowMaximized = 3;
    private const ushort WpfRestoreToMaximized = 2;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly MainViewModel _viewModel;

    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private BitmapCache? _uiCache;
    private System.Windows.Point _dragStart;
    private bool _waitingForRestoreDrag;
    private Popup? _openHeaderMenu;
    private DispatcherTimer? _headerMenuCloseTimer;
    private bool _logScrollScheduled;
    private bool _firstRenderDone;
    private bool _startupCloakApplied;
    private bool _pendingStartupMaximized;
    private bool _pendingRestoreRectSet;
    private Rect32 _pendingRestoreRect;
    private WindowState _lastNonMinimizedState = WindowState.Normal;
    private readonly HashSet<string> _preloadedPages = new(StringComparer.OrdinalIgnoreCase);
    private ScrollViewer? _wheelScrollTarget;
    private ScrollViewer? _wheelPageScrollTarget;
    private bool _wheelTargetResolved;
    private bool _spectrumEnabled;
    private UIElement? _cachedInnerRoot;
    private bool _uiCacheActive;
    private bool _heroAnimationActive;
    private long _uiCacheSuspendUntil;
    private DispatcherTimer? _uiCacheTimer;
    private DateTime _lastWheelTime = DateTime.MinValue;
    private const int WheelGestureTimeoutMs = 500;
    private const double MinExpandedLogHeight = 48;
    private const double CollapseLogThreshold = 32;
    private double _logDragStartHeight;
    private double _logDragDelta;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;

        InitializeComponent();

        // Анимированный GPU-фон обновляет D3DImage 45 раз в секунду. Без кэша
        // WPF каждый кадр заново обходит всё визуальное дерево интерфейса
        // (несколько процентов CPU). Кэш рисует UI один раз в битмап, и при
        // статичном интерфейсе кадр обоев стоит лишь композиции двух слоёв.
        if (RootBorder.Child is UIElement innerRoot)
        {
            _cachedInnerRoot = innerRoot;
            _uiCache = new BitmapCache
            {
                RenderAtScale = Math.Max(0.5, _viewModel.UiScaleTransform.ScaleX),
            };
            // Кэш включается только при активном GPU-фоне и вне анимаций/прокрутки:
            // иначе любое изменение внутри окна перерастеризовывало бы весь интерфейс.
        }

        WindowAnimations.Enable(this, animateClose: false, animateOpen: false);
        DataContext = viewModel;
        AppBackgroundHost.GpuActiveChanged += (_, _) => UpdateUiCacheState();
        PageHost.TransitionStarted += (_, _) =>
        {
            SuspendUiCache(420);
            ResetWheelTarget();
        };
        AddHandler(
            ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(OnAnyScrollChanged),
            handledEventsToo: true);
        _viewModel.Music.Player.PropertyChanged += OnPlayerPropertyChangedForCache;
        _viewModel.Music.PropertyChanged += OnMusicPropertyChangedForCache;
        _viewModel.Music.Player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MusicPlayerViewModel.IsPlaying)
                or nameof(MusicPlayerViewModel.HasTrack))
            {
                UpdateMainSpectrum();
            }
        };
        var startMinimized = Array.Exists(
            Environment.GetCommandLineArgs(),
            arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));
        _ = viewModel.Music.StartupLoadAsync();
        IsVisibleChanged += (_, _) =>
        {
            UpdateMainSpectrum();
            UpdateUiCacheState();
        };
        PreviewKeyDown += MainWindow_PreviewKeyDown;

        // Окно скрыто от DWM до первого реального рендера: иначе виден
        // пустой чёрный прямоугольник, пока WPF строит первый кадр.
        ContentRendered += OnFirstContentRendered;

        viewModel.Journal.Entries.CollectionChanged += OnLogChanged;
        viewModel.UiScaleChanged += OnUiScaleChanged;
        DpiChanged += (_, _) => SuspendUiCache(700);
        Closed += (_, _) => CloseFullPlayer();
        StateChanged += (_, _) =>
        {
            HandleWindowStateChanged();
            UpdateMainSpectrum();
            UpdateUiCacheState();
        };
        Deactivated += (_, _) =>
        {
            CloseHeaderMenu(false);
            // В неактивном окне ETW-мониторинг сети не нужен.
            _viewModel.Dashboard.SetHostActive(false);
        };
        Activated += (_, _) => _viewModel.Dashboard.SetHostActive(true);
        SizeChanged += (_, _) => ApplyResponsiveLayout();

        Loaded += (_, _) =>
        {
            ScrollLogToEnd();
            ApplyPendingStartupWindowState();
            ApplyResponsiveLayout();
            UpdateUiCacheState();
            // Не прогреваем страницы по случайно оказавшемуся над меню курсору
            // в первые секунды запуска.
            _navHoverReadyAt = Environment.TickCount64 + 2000;
        };

        // До создания HWND задаём безопасный начальный размер и позицию.
        // Точное физическое размещение восстанавливается в OnSourceInitialized.
        ApplyInitialGeometry();
    }

    private void SetStartupCloak(bool cloak)
    {
        if (_startupCloakApplied == cloak)
        {
            return;
        }

        try
        {
            var value = cloak ? 1 : 0;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero
                && DwmSetWindowAttribute(hwnd, DwmwaCloak, ref value, sizeof(int)) == 0)
            {
                _startupCloakApplied = cloak;
            }
        }
        catch (Exception)
        {
            // DWM недоступен (например, Windows 7) — показываем окно как обычно.
        }
    }


    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstContentRendered;
        _firstRenderDone = true;

        // Даём композитору один кадр, чтобы содержимое уже было в поверхности окна.
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(80),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            SetStartupCloak(false);
        };
        timer.Start();
    }

    // Страницы прогреваются лениво: при наведении на пункт меню (NavList_MouseMove)
    // и при первом открытии. Автоматический прогрев всех 13 экранов на старте
    // надолго занимал UI-поток и давал высокий пик CPU.

    /// <summary>
    /// На время анимации частиц в hero-плитке снимаем полнооконный кэш,
    /// чтобы сбор в кольцо и возврат шли плавно на всех кадрах.
    /// </summary>
    public void SetHeroAnimationActive(bool active)
    {
        if (_heroAnimationActive == active)
        {
            return;
        }

        _heroAnimationActive = active;
        if (active)
        {
            SuspendUiCache(800);
        }
        else
        {
            _uiCacheSuspendUntil = Math.Min(_uiCacheSuspendUntil, Environment.TickCount64 + 120);
            UpdateUiCacheState();
        }
    }

    private void OnAnyScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) < 0.01 && Math.Abs(e.HorizontalChange) < 0.01)
        {
            return;
        }

        SuspendUiCache(260);
    }

    private void OnPlayerPropertyChangedForCache(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MusicPlayerViewModel.IsPlaying))
        {
            return;
        }

        if (_viewModel.Music.Player.IsPlaying)
        {
            UpdateUiCacheState();
        }
        else
        {
            // Даём полоскам мини-плеера дозатухнуть и только потом включаем кэш обратно.
            SuspendUiCache(650);
        }
    }

    private void OnMusicPropertyChangedForCache(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicViewModel.ActiveSection)
            or nameof(MusicViewModel.SelectedService)
            or nameof(MusicViewModel.IsLibraryLoading)
            or nameof(MusicViewModel.IsPlaylistOpen)
            or nameof(MusicViewModel.IsArtistOpen)
            or nameof(MusicViewModel.IsRecommendationOpen)
            or nameof(MusicViewModel.IsTop100AlbumsView))
        {
            SuspendUiCache(420);
        }
    }

    private void SuspendUiCache(int milliseconds)
    {
        var until = Environment.TickCount64 + Math.Max(1, milliseconds);
        if (until > _uiCacheSuspendUntil)
        {
            _uiCacheSuspendUntil = until;
        }

        UpdateUiCacheState();
        if (!AppBackgroundHost.IsGpuActive || _uiCache is null)
        {
            return;
        }

        if (_uiCacheTimer is null)
        {
            _uiCacheTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(90),
            };
            _uiCacheTimer.Tick += (_, _) =>
            {
                if (Environment.TickCount64 < _uiCacheSuspendUntil)
                {
                    return;
                }

                _uiCacheTimer?.Stop();
                UpdateUiCacheState();
            };
        }

        if (!_uiCacheTimer.IsEnabled)
        {
            _uiCacheTimer.Start();
        }
    }

    private void UpdateUiCacheState()
    {
        if (_cachedInnerRoot is null || _uiCache is null)
        {
            return;
        }

        var shouldUse = AppBackgroundHost.IsGpuActive
                        && !_viewModel.Music.Player.IsPlaying
                        && !_heroAnimationActive
                        && IsVisible
                        && WindowState != WindowState.Minimized
                        && Environment.TickCount64 >= _uiCacheSuspendUntil;
        if (shouldUse == _uiCacheActive)
        {
            return;
        }

        _uiCacheActive = shouldUse;
        _cachedInnerRoot.CacheMode = shouldUse ? _uiCache : null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref int value,
        int size);

    private const int DwmwaCloak = 13;

    private void NavEdit_Click(object sender, RoutedEventArgs e)
    {
        NavEditPopup.IsOpen = !NavEditPopup.IsOpen;
    }

    private void PlayerPlaylist_Click(object sender, RoutedEventArgs e)
    {
        _ = _viewModel.Music.Player.AddCurrentToPlaylistAsync();
    }

    private void PlayerCover_MouseEnter(object sender, MouseEventArgs e)
    {
        AnimateCover(1.06);
    }

    private void PlayerCover_MouseLeave(object sender, MouseEventArgs e)
    {
        AnimateCover(1.0);
    }

    private void AnimateCover(double scale)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        PlayerCoverScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(PlayerCoverScale.ScaleX, scale, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = ease,
            });
        PlayerCoverScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(PlayerCoverScale.ScaleY, scale, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = ease,
            });
    }

    private NowPlayingWindow? _fullPlayer;

    private void PlayerCover_Click(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.Music.Player.Current is null)
        {
            return;
        }

        OpenFullPlayer();
    }

    private void OpenFullPlayer()
    {
        if (_fullPlayer is not null)
        {
            return;
        }

        var view = new NowPlayingWindow(_viewModel.Music.Player);
        view.CloseRequested += CloseFullPlayer;
        _fullPlayer = view;
        RootBorder.Visibility = Visibility.Collapsed;
        // Полноэкранный плеер перекрывает фон наглухо: останавливаем GPU-обои,
        // чтобы не рендерить два анимированных фона одновременно.
        AppBackgroundHost.Visibility = Visibility.Collapsed;
        // Мини-плеер скрыт — его спектр-потребитель больше не нужен (полный плеер ведёт свой).
        UpdateMainSpectrum();
        FullPlayerHost.Children.Add(view);
        FullPlayerHost.Visibility = Visibility.Visible;
        FullPlayerHost.Opacity = 1;

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                view.Focus();
                Keyboard.Focus(view);
            }),
            DispatcherPriority.Input);
    }

    private void CloseFullPlayer()
    {
        var view = _fullPlayer;
        if (view is null)
        {
            return;
        }

        _fullPlayer = null;
        view.CloseRequested -= CloseFullPlayer;
        try
        {
            view.DetachAndDispose();
        }
        finally
        {
            FullPlayerHost.Children.Remove(view);
            FullPlayerHost.Visibility = Visibility.Collapsed;
            RootBorder.Visibility = Visibility.Visible;
            AppBackgroundHost.Visibility = Visibility.Visible;
            UpdateMainSpectrum();
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsVisible)
            {
                Activate();
            }
        }), DispatcherPriority.Input);
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_fullPlayer is not null)
        {
            _fullPlayer.HandlePreviewKey(e);
        }
    }

    internal event Action? MaximizeStateChanged;

    internal bool IsMaximizedForOverlay => WindowState == WindowState.Maximized;

    internal void ToggleMaximizeFromOverlay() => ToggleMaximize();

    internal void CancelOverlayRestoreDrag()
    {
        _waitingForRestoreDrag = false;
    }

    private Point _navDragStart;
    private Point _navDragGrabOffset;
    private NavItem? _navDragItem;
    private NavItem? _navClickItem;
    private ListBoxItem? _navDragContainer;
    private NavDragAdorner? _navDragAdorner;
    private AdornerLayer? _navDragLayer;
    private NavItem? _navDropTarget;
    private bool _navDropAfter;
    private bool _navDragging;

    private void NavList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _navDragStart = e.GetPosition(NavList);
        _navDragItem = FindNavItem(e.OriginalSource as DependencyObject);
        _navClickItem = _navDragItem;
        _navDragContainer = FindNavItemContainer(e.OriginalSource as DependencyObject);
        if (_navDragContainer is not null)
        {
            _navDragGrabOffset = e.GetPosition(_navDragContainer);
        }

        if (_navDragItem is not null)
        {
            if (NavList.CaptureMouse())
            {
                e.Handled = true;
            }
            else
            {
                ResetNavClickState();
            }
        }
    }

    private void NavList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_navDragging)
        {
            CompleteNavReorderDrag(commit: true);
            e.Handled = true;
            return;
        }

        if (_navClickItem is { } item)
        {
            NavList.SelectedItem = item;
            NavList.Focus();
            ResetNavClickState();
            if (NavList.IsMouseCaptured)
            {
                NavList.ReleaseMouseCapture();
            }

            e.Handled = true;
        }
    }

    private void ResetNavClickState()
    {
        _navDragItem = null;
        _navClickItem = null;
        _navDragContainer = null;
    }

    private void NavList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (_navDragging)
        {
            UpdateNavReorderDrag(e.GetPosition(NavList));
            e.Handled = true;
            return;
        }

        if (_navDragItem is null || _navDragContainer is null)
        {
            return;
        }

        var position = e.GetPosition(NavList);
        if (Math.Abs(position.X - _navDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _navDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        StartNavReorderDrag(position);
        if (!_navDragging)
        {
            return;
        }

        UpdateNavReorderDrag(position);
        e.Handled = true;
    }

    private void StartNavReorderDrag(Point cursor)
    {
        if (_navDragItem is null || _navDragContainer is null)
        {
            return;
        }

        _navDragLayer = AdornerLayer.GetAdornerLayer(NavList);
        if (_navDragLayer is null)
        {
            // Без слоя adorner перетаскивание невозможно — отменяем жест,
            // чтобы клик не провалил пользователя в раздел.
            ResetNavClickState();
            if (NavList.IsMouseCaptured)
            {
                NavList.ReleaseMouseCapture();
            }

            return;
        }

        _navDragging = true;
        _navClickItem = null;
        _navDropTarget = null;
        _navDropAfter = false;
        _navDragAdorner = new NavDragAdorner(
            NavList,
            _navDragItem,
            _navDragContainer.ActualWidth,
            _navDragContainer.ActualHeight);
        _navDragLayer.Add(_navDragAdorner);
        _navDragContainer.Opacity = 0.28;
        NavList.CaptureMouse();
        Mouse.OverrideCursor = Cursors.SizeAll;
        UpdateNavReorderDrag(cursor);
    }

    private void UpdateNavReorderDrag(Point cursor)
    {
        if (!_navDragging || _navDragAdorner is null || _navDragItem is null)
        {
            return;
        }

        var ghostX = cursor.X - _navDragGrabOffset.X;
        var ghostY = cursor.Y - _navDragGrabOffset.Y;
        _navDragAdorner.MoveGhost(ghostX, ghostY);

        var visible = new List<(NavItem Item, ListBoxItem Container, Rect Bounds)>();
        for (var index = 0; index < NavList.Items.Count; index++)
        {
            if (NavList.Items[index] is not NavItem item
                || NavList.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem container
                || !container.IsVisible)
            {
                continue;
            }

            Rect bounds;
            try
            {
                bounds = container.TransformToAncestor(NavList)
                    .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            // Контейнеры виртуализированного списка за пределами окна
            // не должны становиться целью вставки.
            if (bounds.Bottom <= 0
                || bounds.Top >= NavList.ActualHeight
                || bounds.Right <= 0
                || bounds.Left >= NavList.ActualWidth)
            {
                continue;
            }

            visible.Add((item, container, bounds));
        }

        var sourceIndex = -1;
        for (var i = 0; i < visible.Count; i++)
        {
            if (ReferenceEquals(visible[i].Item, _navDragItem))
            {
                sourceIndex = i;
                break;
            }
        }

        if (sourceIndex < 0 || visible.Count == 0)
        {
            _navDragAdorner.SetIndicator(null);
            _navDropTarget = null;
            return;
        }

        var insertGap = visible.Count;
        for (var i = 0; i < visible.Count; i++)
        {
            var mid = visible[i].Bounds.Top + visible[i].Bounds.Height / 2;
            if (cursor.Y < mid)
            {
                insertGap = i;
                break;
            }
        }

        // Если отпустить здесь, элемент вернётся на то же место — индикатор не показываем.
        if (insertGap == sourceIndex || insertGap == sourceIndex + 1)
        {
            _navDragAdorner.SetIndicator(null);
            _navDropTarget = null;
            return;
        }

        double indicatorY;
        if (insertGap <= 0)
        {
            indicatorY = visible[0].Bounds.Top - 1;
        }
        else if (insertGap >= visible.Count)
        {
            indicatorY = visible[^1].Bounds.Bottom - 1;
        }
        else
        {
            indicatorY = (visible[insertGap - 1].Bounds.Bottom + visible[insertGap].Bounds.Top) / 2 - 1;
        }

        _navDragAdorner.SetIndicator(indicatorY);
        if (insertGap < sourceIndex)
        {
            _navDropTarget = visible[insertGap].Item;
            _navDropAfter = false;
        }
        else
        {
            _navDropTarget = visible[insertGap - 1].Item;
            _navDropAfter = true;
        }
    }

    private void CompleteNavReorderDrag(bool commit)
    {
        if (!_navDragging)
        {
            return;
        }

        var source = _navDragItem;
        var target = _navDropTarget;
        var after = _navDropAfter;
        _navDragging = false;
        StopNavReorderVisuals();
        if (commit && source is not null && target is not null && !ReferenceEquals(source, target))
        {
            _viewModel.MoveNavItem(source, target, after);
        }

        ResetNavClickState();
        _navDropTarget = null;
    }

    private void StopNavReorderVisuals()
    {
        if (_navDragLayer is not null && _navDragAdorner is not null)
        {
            _navDragLayer.Remove(_navDragAdorner);
        }

        _navDragAdorner = null;
        _navDragLayer = null;
        if (_navDragContainer is not null)
        {
            _navDragContainer.Opacity = 1;
            _navDragContainer = null;
        }

        if (NavList.IsMouseCaptured)
        {
            NavList.ReleaseMouseCapture();
        }

        Mouse.OverrideCursor = null;
    }

    private void NavList_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_navDragging)
        {
            CompleteNavReorderDrag(commit: false);
            return;
        }

        ResetNavClickState();
    }

    private DispatcherTimer? _navHoverTimer;
    private string? _navHoverKey;
    private long _navHoverReadyAt;

    private void NavList_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed
            || Environment.TickCount64 < _navHoverReadyAt)
        {
            return;
        }

        var item = FindNavItem(e.OriginalSource as DependencyObject);
        if (item is null)
        {
            return;
        }

        if (_preloadedPages.Contains(item.Key))
        {
            return;
        }

        // Прогреваем страницу только если курсор задержался на пункте:
        // быстрое проведение мыши по меню не строит все страницы подряд.
        _navHoverKey = item.Key;
        if (_navHoverTimer is null)
        {
            _navHoverTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(220),
            };
            _navHoverTimer.Tick += (_, _) =>
            {
                _navHoverTimer?.Stop();
                var key = _navHoverKey;
                if (string.IsNullOrEmpty(key)
                    || !_preloadedPages.Add(key)
                    || _viewModel.GetPage(key) is not { } page)
                {
                    return;
                }

                var width = Math.Max(640, PageHost.ActualWidth);
                var height = Math.Max(480, PageHost.ActualHeight);
                PageHost.Preload(page, new Size(width, height));
            };
        }

        _navHoverTimer.Stop();
        _navHoverTimer.Start();
    }

    private static ListBoxItem? FindNavItemContainer(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ListBoxItem item)
            {
                return item;
            }

            try
            {
                element = VisualTreeHelper.GetParent(element);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        return null;
    }

    private static NavItem? FindNavItem(DependencyObject? element) =>
        FindNavItemContainer(element)?.DataContext as NavItem;

    private void MiniPlayerDrag_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (MiniPlayerTransform is null)
        {
            return;
        }

        var playerWidth = Math.Max(220, MiniPlayer.ActualWidth);
        var playerHeight = Math.Max(80, MiniPlayer.ActualHeight);
        var maxX = Math.Max(0, ActualWidth - playerWidth);
        var maxY = Math.Max(0, ActualHeight - playerHeight);
        MiniPlayerTransform.X = Math.Clamp(
            MiniPlayerTransform.X + e.HorizontalChange,
            0,
            maxX);
        MiniPlayerTransform.Y = Math.Clamp(
            MiniPlayerTransform.Y + e.VerticalChange,
            0,
            maxY);
    }

    private void MiniPlayerDrag_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MiniPlayerTransform is null)
        {
            return;
        }

        MiniPlayerTransform.X = 0;
        MiniPlayerTransform.Y = 0;
        e.Handled = true;
    }

    private void Waveform_SeekStart(object sender, MouseButtonEventArgs e) =>
        _viewModel.Music.Player.BeginSeek();

    private void Waveform_SeekEnd(object sender, MouseButtonEventArgs e) =>
        _viewModel.Music.Player.EndSeek();

    private void Waveform_LostMouseCapture(object sender, MouseEventArgs e) =>
        _viewModel.Music.Player.EndSeek();


    private void ApplyResponsiveLayout() =>
        _viewModel.UpdateLayout(ActualWidth, ActualHeight);

    private void OnUiScaleChanged()
    {
        // Кэш интерфейса рендерится под LayoutTransform, поэтому при другом
        // масштабе UI его нужно растеризовать в соответствующем разрешении.
        if (_uiCache is not null)
        {
            var scale = _viewModel.UiScaleTransform.ScaleX;
            if (scale >= 0.5 && Math.Abs(_uiCache.RenderAtScale - scale) > 0.001)
            {
                _uiCache.RenderAtScale = scale;
            }
        }

        // Пока применяется новый масштаб, показываем интерфейс без растрового кэша,
        // чтобы текст и иконки не выглядели растянутой картинкой.
        SuspendUiCache(700);
        ApplyResponsiveLayout();
    }

    private Popup? HeaderMenuFor(string key) => key switch
    {
        "scale" => ScalePopup,
        "theme" => ThemePopup,
        "mode" => ModePopup,
        _ => null,
    };

    private void HeaderMenu_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key })
        {
            OpenHeaderMenu(HeaderMenuFor(key));
        }
    }

    private void HeaderMenu_MouseLeave(object sender, MouseEventArgs e) =>
        ScheduleHeaderMenuClose();

}

/// <summary>
/// Красивый призрак перетаскиваемого раздела (точная копия строки сайдбара,
/// приподнятая с тенью) и тонкий акцентный индикатор места вставки.
/// </summary>
internal sealed class NavDragAdorner : Adorner
{
    private readonly VisualCollection _visuals;
    private readonly Border _ghost;
    private readonly Border _indicator;
    private readonly TranslateTransform _ghostShift = new();
    private readonly TranslateTransform _indicatorShift = new();

    public NavDragAdorner(UIElement adornedElement, NavItem item, double width, double height)
        : base(adornedElement)
    {
        _visuals = new VisualCollection(this);
        IsHitTestVisible = false;

        var listBox = adornedElement as ListBox;
        var accent = listBox?.TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
        var accentSoft = listBox?.TryFindResource("AccentSoftBrush") as Brush
                         ?? listBox?.TryFindResource("SoftBrush") as Brush
                         ?? Brushes.DimGray;
        var textBrush = listBox?.TryFindResource("TextBrush") as Brush ?? Brushes.White;
        var displayFont = listBox?.TryFindResource("DisplayFont") as FontFamily
                          ?? new FontFamily("Segoe UI");
        var glyphFont = listBox?.TryFindResource("GlyphFont") as FontFamily
                        ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var corner = listBox?.TryFindResource("ControlRadius") is CornerRadius radius
            ? radius
            : new CornerRadius(10);
        var showText = width >= 90;

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(showText ? 30 : 1) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new TextBlock
        {
            Text = item.Glyph,
            FontFamily = glyphFont,
            FontSize = 16,
            Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumnSpan(icon, showText ? 1 : 2);
        content.Children.Add(icon);

        var title = new TextBlock
        {
            Text = item.Title,
            FontFamily = displayFont,
            FontSize = 13,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = showText ? Visibility.Visible : Visibility.Collapsed,
        };
        Grid.SetColumn(title, 1);
        content.Children.Add(title);

        _ghost = new Border
        {
            Width = Math.Max(40, width),
            Height = Math.Max(28, height),
            Background = accentSoft,
            BorderBrush = accent,
            BorderThickness = new Thickness(1),
            CornerRadius = corner,
            Padding = new Thickness(13, 0, 10, 0),
            Child = content,
            Opacity = 0.96,
            Effect = new DropShadowEffect
            {
                BlurRadius = 20,
                ShadowDepth = 4,
                Direction = 270,
                Opacity = 0.42,
                Color = Colors.Black,
            },
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(1.025, 1.025),
                    _ghostShift,
                },
            },
        };
        _ghost.SetValue(Panel.ZIndexProperty, 20);
        _visuals.Add(_ghost);

        _indicator = new Border
        {
            Height = 3,
            Width = Math.Max(24, (adornedElement as FrameworkElement)?.ActualWidth - 8 ?? 180),
            Background = accent,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransform = _indicatorShift,
            Visibility = Visibility.Collapsed,
            Opacity = 0.95,
        };
        _visuals.Add(_indicator);
    }

    public void MoveGhost(double x, double y)
    {
        _ghostShift.X = x;
        _ghostShift.Y = y;
    }

    public void SetIndicator(double? y)
    {
        if (y is null)
        {
            _indicator.Visibility = Visibility.Collapsed;
            return;
        }

        _indicator.Visibility = Visibility.Visible;
        _indicatorShift.X = 4;
        _indicatorShift.Y = y.Value;
    }

    protected override int VisualChildrenCount => _visuals?.Count ?? 0;

    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override Size MeasureOverride(Size constraint)
    {
        foreach (var visual in _visuals)
        {
            if (visual is UIElement element)
            {
                element.Measure(constraint);
            }
        }

        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _ghost.Arrange(new Rect(0, 0, _ghost.Width, _ghost.Height));
        _indicator.Arrange(new Rect(0, 0, _indicator.Width, _indicator.Height));
        return base.ArrangeOverride(finalSize);
    }
}
