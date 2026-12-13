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
using System.Windows.Threading;
using Zoc.App.Controls;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class MainWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int GwlWndProc = -4;
    private const uint MonitorDefaultToNearest = 2;

    private readonly MainViewModel _viewModel;

    private IntPtr _hwnd;
    private IntPtr _oldWndProc;
    private System.Windows.Point _dragStart;
    private bool _waitingForRestoreDrag;
    private Popup? _openHeaderMenu;
    private DispatcherTimer? _headerMenuCloseTimer;
    private bool _logScrollScheduled;
    private bool _firstRenderDone;
    private bool _startupCloakApplied;
    private bool _maximizedToWorkArea;
    private bool _convertingMaximize;
    private Rect _restoreBoundsBeforeMax;
    private readonly HashSet<string> _preloadedPages = new(StringComparer.OrdinalIgnoreCase);
    private ScrollViewer? _wheelScrollTarget;
    private bool _wheelTargetResolved;
    private bool _spectrumEnabled;
    private bool _pageWarmupStarted;
    private Point _lastWheelPosition;
    private DateTime _lastWheelTime = DateTime.MinValue;
    private const int WheelGestureTimeoutMs = 500;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;

        InitializeComponent();
        WindowAnimations.Enable(this, animateClose: false, animateOpen: false);
        DataContext = viewModel;
        var startMinimized = Array.Exists(
            Environment.GetCommandLineArgs(),
            arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));
        _ = viewModel.Music.StartupLoadAsync(startMinimized);
        IsVisibleChanged += (_, _) => SetSpectrum(IsVisible);

        // Окно скрыто от DWM до первого реального рендера: иначе виден
        // пустой чёрный прямоугольник, пока WPF строит первый кадр.
        ContentRendered += OnFirstContentRendered;

        viewModel.Journal.Entries.CollectionChanged += OnLogChanged;
        viewModel.UiScaleChanged += ApplyResponsiveLayout;
        StateChanged += (_, _) => HandleWindowStateChanged();
        Deactivated += (_, _) => CloseHeaderMenu(false);
        SizeChanged += (_, _) => ApplyResponsiveLayout();

        Loaded += (_, _) =>
        {
            ScrollLogToEnd();
            ApplyGeometry();
            SchedulePageWarmup();
            if (string.IsNullOrWhiteSpace(_viewModel.Settings.WindowGeometry))
            {
                // Первый запуск без сохранённой геометрии — открываем на всю
                // рабочую область, но запоминаем размер для восстановления.
                _restoreBoundsBeforeMax = new Rect(Left, Top, Width, Height);
                ApplyStartupFullscreen();
                _maximizedToWorkArea = true;
                UpdateMaximizeButton();
            }

            ApplyResponsiveLayout();
        };

        // Не показываем окно больше экрана даже до первого Loaded.
        ApplyGeometry();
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
            ApplyStartupFullscreen();
            SchedulePageWarmup();
        };
        timer.Start();
    }

    private void SchedulePageWarmup()
    {
        if (_pageWarmupStarted)
        {
            return;
        }

        _pageWarmupStarted = true;
        var warmup = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900),
        };
        warmup.Tick += (_, _) =>
        {
            warmup.Stop();
            StartPageWarmup();
        };
        warmup.Start();
    }

    private void StartPageWarmup()
    {
        if (PageHost is null || _viewModel is null)
        {
            return;
        }

        var keys = new List<string>
        {
            "music", "converter", "games", "hosts", "storage", "telegram",
            "dns", "warp", "network", "zapret", "overview", "settings",
        };
        var index = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(220),
        };
        timer.Tick += (_, _) =>
        {
            if (index >= keys.Count)
            {
                timer.Stop();
                return;
            }

            var key = keys[index++];
            if (!_preloadedPages.Add(key))
            {
                return;
            }

            var page = _viewModel.GetPage(key);
            if (page is null)
            {
                return;
            }

            var width = Math.Max(640, PageHost.ActualWidth);
            var height = Math.Max(480, PageHost.ActualHeight);
            PageHost.Preload(page, new Size(width, height));
        };
        timer.Start();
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

    private void PlayerCover_Click(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.Music.Player.Current is null)
        {
            return;
        }

        var window = new NowPlayingWindow(_viewModel.Music.Player)
        {
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            Left = Left,
            Top = Top,
            Width = ActualWidth,
            Height = ActualHeight,
        };
        var isFullscreen = ActualWidth >= SystemParameters.WorkArea.Width - 4
                           && ActualHeight >= SystemParameters.WorkArea.Height - 4;
        if (isFullscreen)
        {
            // Не уходим в системный Maximized: он оставляет полосу под панелью
            // задач. Занимаем именно рабочую область монитора.
            var work = WindowBoundsService.GetWorkArea(this);
            window.WindowState = WindowState.Normal;
            window.Left = work.Left;
            window.Top = work.Top;
            window.Width = work.Width;
            window.Height = work.Height;
            window.NormalBounds = new Rect(
                work.Left + Math.Max(20, (work.Width - 1200) / 2),
                work.Top + Math.Max(20, (work.Height - 800) / 2),
                Math.Min(1200, work.Width - 80),
                Math.Min(800, work.Height - 80));
        }
        else
        {
            window.NormalBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
        }

        window.ShowDialog();
    }

    private Point _navDragStart;
    private NavItem? _navDragItem;
    private NavItem? _navClickItem;
    private NavDragAdorner? _navGhost;
    private AdornerLayer? _navGhostLayer;
    private DispatcherTimer? _navGhostTimer;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    private void NavList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _navDragStart = e.GetPosition(NavList);
        _navDragItem = FindNavItem(e.OriginalSource as DependencyObject);
        _navClickItem = _navDragItem;
        if (_navDragItem is not null)
        {
            e.Handled = true;
        }
    }

    private void NavList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_navClickItem is { } item)
        {
            NavList.SelectedItem = item;
            NavList.Focus();
            _navClickItem = null;
            e.Handled = true;
        }
    }

    private void NavList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _navDragItem is null)
        {
            return;
        }

        var position = e.GetPosition(NavList);
        if (Math.Abs(position.X - _navDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _navDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var item = _navDragItem;
        _navDragItem = null;
        _navClickItem = null;
        StartNavDragGhost(item);
        try
        {
            DragDrop.DoDragDrop(NavList, new DataObject(typeof(NavItem), item), DragDropEffects.Move);
        }
        finally
        {
            StopNavDragGhost();
        }
    }

    private void NavList_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            return;
        }

        var item = FindNavItem(e.OriginalSource as DependencyObject);
        if (item is null || !_preloadedPages.Add(item.Key))
        {
            return;
        }

        var page = _viewModel.GetPage(item.Key);
        if (page is null)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() =>
            {
                var width = Math.Max(640, PageHost.ActualWidth);
                var height = Math.Max(480, PageHost.ActualHeight);
                PageHost.Preload(page, new Size(width, height));
            }));
    }

    private void NavList_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(NavItem)))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
    }

    private void NavList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(NavItem))
            || e.Data.GetData(typeof(NavItem)) is not NavItem source)
        {
            return;
        }

        var target = FindNavItem(e.OriginalSource as DependencyObject);
        if (target is not null)
        {
            var container = FindNavItemContainer(e.OriginalSource as DependencyObject);
            var after = container is not null
                        && e.GetPosition(container).Y > container.ActualHeight / 2;
            _viewModel.MoveNavItem(source, target, after);
        }

        e.Handled = true;
    }

    private void StartNavDragGhost(NavItem item)
    {
        _navGhostLayer = AdornerLayer.GetAdornerLayer(NavList);
        if (_navGhostLayer is null)
        {
            return;
        }

        _navGhost = new NavDragAdorner(NavList, item.Title);
        _navGhostLayer.Add(_navGhost);
        _navGhostTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _navGhostTimer.Tick += (_, _) => UpdateNavGhost();
        _navGhostTimer.Start();
        NavList.GiveFeedback += NavList_GiveFeedback;
        UpdateNavGhost();
    }

    private void UpdateNavGhost()
    {
        if (_navGhost is null || !GetCursorPos(out var point))
        {
            return;
        }

        var local = NavList.PointFromScreen(new Point(point.X, point.Y));
        _navGhost.Move(local);
    }

    private void StopNavDragGhost()
    {
        NavList.GiveFeedback -= NavList_GiveFeedback;
        if (_navGhostTimer is not null)
        {
            _navGhostTimer.Stop();
            _navGhostTimer = null;
        }

        if (_navGhostLayer is not null && _navGhost is not null)
        {
            _navGhostLayer.Remove(_navGhost);
        }

        _navGhost = null;
        _navGhostLayer = null;
        Mouse.SetCursor(Cursors.Arrow);
    }

    private void NavList_GiveFeedback(object? sender, GiveFeedbackEventArgs e)
    {
        e.UseDefaultCursors = false;
        Mouse.SetCursor(Cursors.Hand);
        e.Handled = true;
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

    private void HeaderMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key })
        {
            return;
        }

        var popup = HeaderMenuFor(key);
        if (popup is null)
        {
            return;
        }

        if (_openHeaderMenu == popup && popup.IsOpen)
        {
            CloseHeaderMenu(true);
        }
        else
        {
            OpenHeaderMenu(popup);
        }
    }

    private void HeaderPopup_MouseEnter(object sender, MouseEventArgs e) =>
        CancelHeaderMenuClose();

    private void HeaderPopup_MouseLeave(object sender, MouseEventArgs e) =>
        ScheduleHeaderMenuClose();

    private void HeaderOption_Click(object sender, RoutedEventArgs e) =>
        CloseHeaderMenu(true);

    private void OpenHeaderMenu(Popup? popup)
    {
        if (popup is null)
        {
            return;
        }

        CancelHeaderMenuClose();

        if (_openHeaderMenu is { } previous && previous != popup)
        {
            CloseHeaderMenu(previous, animate: false);
        }

        _openHeaderMenu = popup;
        if (popup.IsOpen)
        {
            return;
        }

        popup.IsOpen = true;
        if (popup.Child is not FrameworkElement content)
        {
            return;
        }

        content.Opacity = 0;
        var scale = new ScaleTransform(0.98, 0.98);
        var translate = new TranslateTransform(0, -6);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);
        content.RenderTransform = group;
        content.RenderTransformOrigin = new Point(0.5, 0);
        content.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
        var scaleAnimation = new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(-6, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void ScheduleHeaderMenuClose()
    {
        if (_openHeaderMenu is null)
        {
            return;
        }

        if (_headerMenuCloseTimer is null)
        {
            _headerMenuCloseTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(220),
            };
            _headerMenuCloseTimer.Tick += (_, _) =>
            {
                _headerMenuCloseTimer?.Stop();
                if (_openHeaderMenu is { } popup && !IsPointerOverHeaderMenu(popup))
                {
                    CloseHeaderMenu(true);
                }
            };
        }

        _headerMenuCloseTimer.Stop();
        _headerMenuCloseTimer.Start();
    }

    private void CancelHeaderMenuClose() => _headerMenuCloseTimer?.Stop();

    private bool IsPointerOverHeaderMenu(Popup popup) =>
        popup.PlacementTarget is UIElement target && target.IsMouseOver
        || popup.Child is UIElement child && child.IsMouseOver;

    private void CloseHeaderMenu(bool animate) => CloseHeaderMenu(_openHeaderMenu, animate);

    private void CloseHeaderMenu(Popup? popup, bool animate)
    {
        CancelHeaderMenuClose();
        if (popup is null)
        {
            return;
        }

        if (_openHeaderMenu == popup)
        {
            _openHeaderMenu = null;
        }

        if (!popup.IsOpen)
        {
            return;
        }

        if (!animate || popup.Child is not FrameworkElement content)
        {
            popup.IsOpen = false;
            return;
        }

        var group = content.RenderTransform as TransformGroup;
        var scale = group is { Children.Count: > 0 } ? group.Children[0] as ScaleTransform : null;
        var translate = group is { Children.Count: > 1 } ? group.Children[1] as TranslateTransform : null;
        if (scale is null || translate is null)
        {
            scale = new ScaleTransform(1, 1);
            translate = new TranslateTransform();
            group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(translate);
            content.RenderTransform = group;
        }

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (_openHeaderMenu != popup)
            {
                popup.IsOpen = false;
            }

            content.Opacity = 1;
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            translate.Y = 0;
        };
        content.BeginAnimation(OpacityProperty, fade);
        var closeScale = new DoubleAnimation(1, 0.98, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, closeScale);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, closeScale);
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(0, -5, TimeSpan.FromMilliseconds(110))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            });
    }

    public void PersistGeometry()
    {
        if (WindowState != WindowState.Maximized)
        {
            EnsureWindowVisible();
        }

        var bounds = WindowState == WindowState.Maximized
            ? RestoreBounds
            : new Rect(Left, Top, Width, Height);

        if (bounds.Width < MinWidth || bounds.Height < MinHeight)
        {
            return;
        }

        _viewModel.Settings.WindowGeometry =
            $"{Math.Round(bounds.Width)}x{Math.Round(bounds.Height)}";
        _viewModel.Settings.WindowLeft = bounds.Left;
        _viewModel.Settings.WindowTop = bounds.Top;

        try
        {
            SettingsStore.Save(_viewModel.Settings);
        }
        catch (Exception)
        {
            // Геометрия сохранится в следующий раз.
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        PersistGeometry();
        base.OnClosing(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!_firstRenderDone)
        {
            SetStartupCloak(true);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        SetSpectrum(false);
        if (_hwnd != IntPtr.Zero && _oldWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GwlWndProc, _oldWndProc);
            _oldWndProc = IntPtr.Zero;
        }

        base.OnClosed(e);
    }

    private void SetSpectrum(bool enabled)
    {
        if (_spectrumEnabled == enabled)
        {
            return;
        }

        _spectrumEnabled = enabled;
        if (enabled)
        {
            _viewModel.Music.Player.EnableSpectrum();
        }
        else
        {
            _viewModel.Music.Player.DisableSpectrum();
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmGetMinMaxInfo && AdjustMinMaxInfo(hwnd, lParam))
        {
            return IntPtr.Zero;
        }

        return CallWindowProc(_oldWndProc, hwnd, msg, wParam, lParam);
    }

    private bool AdjustMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var work = info.Work;
        var screen = info.Monitor;

        // Развёрнутое окно занимает рабочую область монитора (без панели задач),
        // в том числе на втором мониторе и при Snap к верхней кромке.
        limits.MaxPosition.X = work.Left - screen.Left;
        limits.MaxPosition.Y = work.Top - screen.Top;
        limits.MaxSize.X = work.Right - work.Left;
        limits.MaxSize.Y = work.Bottom - work.Top;
        limits.MaxTrackSize.X = limits.MaxSize.X;
        limits.MaxTrackSize.Y = limits.MaxSize.Y;

        // Минимальный размер задаётся в DIP, а оконная процедура ждёт пиксели.
        var dpi = VisualTreeHelper.GetDpi(this);
        var minWidth = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        var minHeight = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        limits.MinTrackSize.X = Math.Min(minWidth, limits.MaxSize.X);
        limits.MinTrackSize.Y = Math.Min(minHeight, limits.MaxSize.Y);

        Marshal.StructureToPtr(limits, lParam, true);
        return true;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hwnd, index, value)
            : (IntPtr)SetWindowLong32(hwnd, index, value.ToInt32());

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CallWindowProc(
        IntPtr previous,
        IntPtr hwnd,
        int msg,
        IntPtr wParam,
        IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point32 Reserved;
        public Point32 MaxSize;
        public Point32 MaxPosition;
        public Point32 MinTrackSize;
        public Point32 MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect32 Monitor;
        public Rect32 Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    public void RestoreFromFullscreen()
    {
        var work = SystemParameters.WorkArea;
        var width = Math.Min(1200, work.Width - 80);
        var height = Math.Min(800, work.Height - 80);
        SetAttachmentBounds(new Rect(
            work.Left + (work.Width - width) / 2,
            work.Top + (work.Height - height) / 2,
            width,
            height));
    }

    public void SetAttachmentBounds(Rect bounds)
    {
        WindowState = WindowState.Normal;
        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    public void SetAttachmentFullscreen()
    {
        var work = SystemParameters.WorkArea;
        SetAttachmentBounds(new Rect(work.Left, work.Top, work.Width, work.Height));
    }

    private void ApplyStartupFullscreen()
    {
        var work = SystemParameters.WorkArea;
        WindowState = WindowState.Normal;
        Left = work.Left;
        Top = work.Top;
        Width = work.Width;
        Height = work.Height;
    }

    private void ApplyGeometry()
    {
        var width = Width;
        var height = Height;
        var geometry = _viewModel.Settings.WindowGeometry;

        if (!string.IsNullOrWhiteSpace(geometry))
        {
            var parts = geometry.Split('x');
            if (parts.Length == 2
                && double.TryParse(parts[0], out var parsedWidth)
                && double.TryParse(parts[1], out var parsedHeight)
                && parsedWidth >= MinWidth
                && parsedHeight >= MinHeight)
            {
                width = parsedWidth;
                height = parsedHeight;
            }
        }

        var work = SystemParameters.WorkArea;
        var availableWidth = Math.Max(560, work.Width - 16);
        var availableHeight = Math.Max(420, work.Height - 16);

        // На маленьких экранах/при масштабировании 125–200% стандартные
        // 1200×800 не помещаются. Разрешаем окну быть меньше, но не больше
        // рабочей области монитора.
        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);

        width = Math.Clamp(width, MinWidth, availableWidth);
        height = Math.Clamp(height, MinHeight, availableHeight);

        Width = width;
        Height = height;

        var savedLeft = _viewModel.Settings.WindowLeft;
        var savedTop = _viewModel.Settings.WindowTop;
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        var canRestorePosition = savedLeft.HasValue
                                 && savedTop.HasValue
                                 && savedLeft.Value + 120 >= virtualLeft
                                 && savedTop.Value + 80 >= virtualTop
                                 && savedLeft.Value + 120 <= virtualRight
                                 && savedTop.Value + 80 <= virtualBottom;

        if (canRestorePosition)
        {
            // Даже сохранённая позиция не должна оставлять окно за краем
            // основного экрана (частый случай после неудачного перетаскивания).
            var maxLeft = Math.Max(work.Left, work.Right - width);
            var maxTop = Math.Max(work.Top, work.Bottom - height);
            Left = Math.Clamp(savedLeft!.Value, work.Left, maxLeft);
            Top = Math.Clamp(savedTop!.Value, work.Top, maxTop);
        }
        else
        {
            Left = work.Left + Math.Max(0, (work.Width - width) / 2);
            Top = work.Top + Math.Max(0, (work.Height - height) / 2);
        }
    }

    private void HandleWindowStateChanged()
    {
        if (WindowState == WindowState.Maximized && !_convertingMaximize)
        {
            // Нативное разворачивание/снап заменяем на заполнение рабочей
            // области: так окно не оставляет полосу под панелью задач.
            _convertingMaximize = true;
            try
            {
                _restoreBoundsBeforeMax = RestoreBounds;
                var work = WindowBoundsService.GetWorkArea(this);
                WindowState = WindowState.Normal;
                Left = work.Left;
                Top = work.Top;
                Width = work.Width;
                Height = work.Height;
                _maximizedToWorkArea = true;
            }
            finally
            {
                _convertingMaximize = false;
            }
        }

        UpdateMaximizeButton();
    }

    private void UpdateMaximizeButton() =>
        MaximizeButton.Content = WindowState == WindowState.Maximized || _maximizedToWorkArea
            ? "\uE923"
            : "\uE922";

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            // Не разворачиваем окно от простого клика: ждём начала
            // перетаскивания, как это делает проводник Windows.
            _dragStart = e.GetPosition(this);
            _waitingForRestoreDrag = true;
            return;
        }

        StartNativeWindowDrag();
        EnsureWindowVisible();
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        try
        {
            while (source is not null)
            {
                if (source is Button)
                {
                    return true;
                }

                source = VisualTreeHelper.GetParent(source);
            }
        }
        catch (InvalidOperationException)
        {
            // OriginalSource может быть текстовым элементом без Visual-родителя.
        }

        return false;
    }

    private void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_waitingForRestoreDrag || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _waitingForRestoreDrag = false;

        // Возвращаем окно к обычному размеру под курсором, чтобы его
        // можно было перетащить и дальше (как в проводнике Windows).
        var restore = RestoreBounds;
        var width = restore.Width >= MinWidth ? restore.Width : Width;
        var height = restore.Height >= MinHeight ? restore.Height : Height;
        var ratio = ActualWidth > 0 ? position.X / ActualWidth : 0.5;
        var screenPoint = GetScreenPoint(position);

        WindowState = WindowState.Normal;
        Width = width;
        Height = height;

        // Ставим окно так, чтобы курсор остался на том же месте заголовка,
        // и не даём ему уехать за край экрана.
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        var left = screenPoint.X - width * ratio;
        var top = screenPoint.Y - 18;
        Left = Math.Clamp(left, virtualLeft, Math.Max(virtualLeft, virtualRight - width));
        Top = Math.Clamp(top, virtualTop, Math.Max(virtualTop, virtualBottom - height));
        UpdateMaximizeButton();

        StartNativeWindowDrag();
        EnsureWindowVisible();
    }

    private void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _waitingForRestoreDrag = false;
        EnsureWindowVisible();
    }

    private void StartNativeWindowDrag()
    {
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            ReleaseCapture();
            SendMessage(handle, 0x00A1, (IntPtr)2, IntPtr.Zero);
        }
        catch (Exception)
        {
            // Native drag is best-effort; the window remains usable.
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private void EnsureWindowVisible()
    {
        if (WindowState != WindowState.Normal || Width <= 0 || Height <= 0)
        {
            return;
        }

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        var maxLeft = Math.Max(virtualLeft, virtualRight - Width);
        var maxTop = Math.Max(virtualTop, virtualBottom - Height);

        var left = Math.Clamp(Left, virtualLeft, maxLeft);
        var top = Math.Clamp(Top, virtualTop, maxTop);

        if (Math.Abs(left - Left) > 0.1)
        {
            Left = left;
        }

        if (Math.Abs(top - Top) > 0.1)
        {
            Top = top;
        }
    }

    private Point GetScreenPoint(Point local)
    {
        var screen = PointToScreen(local);
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            // PointToScreen отдаёт физические пиксели, а Left/Top — DIP.
            screen = target.TransformFromDevice.Transform(screen);
        }

        return screen;
    }

    private void ToggleMaximize()
    {
        if (_maximizedToWorkArea || WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            if (_maximizedToWorkArea && _restoreBoundsBeforeMax.Width >= MinWidth)
            {
                Left = _restoreBoundsBeforeMax.Left;
                Top = _restoreBoundsBeforeMax.Top;
                Width = _restoreBoundsBeforeMax.Width;
                Height = _restoreBoundsBeforeMax.Height;
            }

            _maximizedToWorkArea = false;
        }
        else
        {
            _restoreBoundsBeforeMax = new Rect(Left, Top, Width, Height);
            var work = WindowBoundsService.GetWorkArea(this);
            WindowState = WindowState.Normal;
            Left = work.Left;
            Top = work.Top;
            Width = work.Width;
            Height = work.Height;
            _maximizedToWorkArea = true;
        }

        UpdateMaximizeButton();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowAnimations.Minimize(this);
    }

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    public void ResetWheelTarget()
    {
        _wheelScrollTarget = null;
        _wheelTargetResolved = false;
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled
            || (Keyboard.Modifiers & ModifierKeys.Shift) != 0
            || IsWheelInteractive(e.OriginalSource as DependencyObject)
            || IsMultilineTextBox(e.OriginalSource as DependencyObject))
        {
            return;
        }

        // Скрытые панели (например, другая подвкладка Zapret) не должны
        // оставаться целью прокрутки после переключения.
        if (_wheelScrollTarget is { IsVisible: false })
        {
            _wheelScrollTarget = null;
            _wheelTargetResolved = false;
        }

        var now = DateTime.UtcNow;
        var newGesture = (now - _lastWheelTime).TotalMilliseconds > WheelGestureTimeoutMs;
        _lastWheelTime = now;
        var position = e.GetPosition(this);
        var pointerMoved = _wheelTargetResolved
                           && (position - _lastWheelPosition).Length > 3;

        // Новый жест — заново определяем, что именно прокручивается.
        if (newGesture || !_wheelTargetResolved)
        {
            _wheelScrollTarget = ResolveWheelTarget(e.OriginalSource as DependencyObject, e.Delta);
            _wheelTargetResolved = true;
        }
        else if (pointerMoved)
        {
            // Если во время прокрутки курсор переместили на другой элемент
            // (страница ↔ таблица), переключаемся сразу, не ожидая паузы.
            var candidate = ResolveWheelTarget(e.OriginalSource as DependencyObject, e.Delta);
            if (!ReferenceEquals(candidate, _wheelScrollTarget))
            {
                _wheelScrollTarget = candidate;
            }
        }

        _lastWheelPosition = position;

        if (_wheelScrollTarget is null)
        {
            // Не даём WPF по умолчанию утащить колесо в первый попавшийся
            // ScrollViewer (например, в таблицу под курсором).
            e.Handled = true;
            return;
        }

        // Вложенный список мог дойти до края — тогда колесо должно
        // прокручивать саму страницу, а не «залипать».
        if (!CanScroll(_wheelScrollTarget, e.Delta))
        {
            var page = FindPageScrollViewer();
            if (page is not null
                && !ReferenceEquals(page, _wheelScrollTarget)
                && CanScroll(page, e.Delta))
            {
                _wheelScrollTarget = page;
            }
        }

        var source = e.OriginalSource as DependencyObject;
        // Многострочные редакторы прокручивает TextBoxWheelScroll.
        // Одиночные TextBox не перехватывают колесо — листается страница.

        if (CanScroll(_wheelScrollTarget, e.Delta))
        {
            SmoothScrollService.Scroll(_wheelScrollTarget, e.Delta);
        }

        e.Handled = true;
    }

    private ScrollViewer? ResolveWheelTarget(DependencyObject? source, int delta)
    {
        var page = FindPageScrollViewer();
        var nearest = FindNearestScrollViewer(source);

        if (nearest is null)
        {
            return page;
        }

        if (ReferenceEquals(nearest, page))
        {
            return page;
        }

        if (IsInsideMusicView(source)
            || (page is not null && !CanScroll(page, delta) && CanScroll(nearest, delta)))
        {
            return nearest;
        }

        if (IsTableContent(source, page))
        {
            // Список/таблица листается только пока есть куда; на краю
            // отдаём колесо странице.
            return CanScroll(nearest, delta) ? nearest : page ?? nearest;
        }

        // Курсор в пустой области/на прокрутке, но не на содержимом таблицы:
        // прокручиваем страницу, а не вложенный список.
        return page ?? nearest;
    }

    private static bool IsMultilineTextBox(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is TextBoxBase textBox)
            {
                return textBox.AcceptsReturn;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool IsWheelInteractive(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is Slider
                or ComboBox
                or ComboBoxItem
                or DatePicker
                or ScrollBar
                or Thumb
                or HorizontalDotVolume
                or AudioWaveform
                or SpectrumSeekBar
                or WaveSeekBar
                or MinimalSeekBar
                or SnakeSeekBar)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool IsInsideMusicView(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current.GetType().FullName == "Zoc.App.Views.MusicView")
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static ScrollViewer? FindNearestScrollViewer(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is ScrollViewer viewer)
            {
                return viewer;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private ScrollViewer? FindPageScrollViewer()
    {
        if (PageHost is null)
        {
            return null;
        }

        // Ищем ScrollViewer только в активной странице: невидимые cached-страницы
        // не должны перехватывать колесо мыши.
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(PageHost.ActiveView ?? (DependencyObject)PageHost);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is ScrollViewer viewer
                && viewer.IsVisible
                && viewer.ScrollableHeight > 0.5
                && !IsInsideTableControl(viewer))
            {
                return viewer;
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                queue.Enqueue(VisualTreeHelper.GetChild(node, i));
            }
        }

        return null;
    }

    private bool IsInsideTableControl(DependencyObject node)
    {
        var current = VisualTreeHelper.GetParent(node);
        while (current is not null && !ReferenceEquals(current, PageHost))
        {
            if (current is ListBox or ListView or DataGrid or TextBoxBase)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool IsTableContent(DependencyObject? source, ScrollViewer? page)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, page))
        {
            if (current is ListBoxItem
                or ListViewItem
                or DataGridRow
                or TreeViewItem
                or ScrollBar
                or TextBoxBase)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool CanScroll(ScrollViewer viewer, int delta)
    {
        if (viewer.ScrollableHeight <= 0.5)
        {
            return false;
        }

        return delta < 0
            ? viewer.VerticalOffset < viewer.ScrollableHeight - 0.5
            : viewer.VerticalOffset > 0.5;
    }

    public void HideToTray()
    {
        if (!IsVisible)
        {
            return;
        }

        Hide();
        _viewModel.Journal.Muted("Программа свёрнута в трей.");
        _ = _viewModel.PrewarmTrayAsync();
        _viewModel.PauseBackgroundMonitoring();
    }

    public void ShowFromTray()
    {
        if (_firstRenderDone)
        {
            WindowAnimations.ShowWithAnimation(this);
        }
        else
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        _viewModel.ResumeBackgroundMonitoring();
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void LogFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not RadioButton button)
        {
            return;
        }

        vm.LogFilterMode = button.Tag switch
        {
            "errors" => LogFilterMode.Errors,
            "actions" => LogFilterMode.Actions,
            _ => LogFilterMode.All,
        };
    }

    private void LogResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var max = Math.Max(48, ActualHeight - 180);
        if (_viewModel.IsLogCollapsed)
        {
            if (e.VerticalChange < 0)
            {
                _viewModel.SetLogHeight(Math.Clamp(Math.Max(64, -e.VerticalChange), 40, max));
            }

            return;
        }

        var current = LogListBox.ActualHeight;
        if (current <= 1)
        {
            return;
        }

        var height = current - e.VerticalChange;
        _viewModel.SetLogHeight(height <= 16 ? 0 : Math.Clamp(height, 32, max));
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_logScrollScheduled)
        {
            return;
        }

        _logScrollScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _logScrollScheduled = false;
            ScrollLogToEnd();
        }), DispatcherPriority.Background);
    }

    private void ScrollLogToEnd()
    {
        var count = LogListBox.Items.Count;
        if (count == 0)
        {
            return;
        }

        try
        {
            LogListBox.ScrollIntoView(LogListBox.Items[count - 1]);
        }
        catch (InvalidOperationException)
        {
            // Список перестраивается.
        }
    }
}

/// <summary>Полупрозрачная «карточка» раздела, которая летит за курсором при перетаскивании.</summary>
internal sealed class NavDragAdorner : Adorner
{
    private readonly string _title;
    private Point _position;

    public NavDragAdorner(UIElement adornedElement, string title)
        : base(adornedElement)
    {
        _title = title;
        IsHitTestVisible = false;
    }

    public void Move(Point position)
    {
        _position = position;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var rect = new Rect(_position.X + 14, _position.Y + 10, 220, 36);
        var card = new SolidColorBrush(Color.FromArgb(245, 34, 34, 38));
        var border = new SolidColorBrush(Color.FromArgb(255, 211, 126, 84));
        drawingContext.DrawRoundedRectangle(card, new Pen(border, 1), rect, 8, 8);

        var text = new FormattedText(
            _title,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            12.5,
            Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        drawingContext.DrawText(text, new Point(rect.Left + 12, rect.Top + 9));
    }

}
