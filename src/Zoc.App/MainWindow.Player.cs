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
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var settings = _viewModel.Settings;
        var placement = new WindowPlacement
        {
            Length = Marshal.SizeOf<WindowPlacement>(),
        };

        if (GetWindowPlacement(_hwnd, ref placement))
        {
            // rcNormalPosition хранится в физических пикселях и не зависит от
            // текущего DPI/масштаба монитора — это надёжно при нескольких экранах.
            var normal = placement.NormalPosition;
            var width = normal.Right - normal.Left;
            var height = normal.Bottom - normal.Top;
            if (width >= 200 && height >= 150)
            {
                var maximized = WindowState == WindowState.Maximized
                                || placement.ShowCmd == SwShowMaximized
                                || (placement.Flags & WpfRestoreToMaximized) != 0;
                settings.WindowRectPx = $"{normal.Left},{normal.Top},{width},{height}";
                settings.WindowMaximized = maximized;

                var monitor = MonitorFromRect(ref normal, MonitorDefaultToNearest);
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
                {
                    settings.WindowMonitor = info.DeviceName ?? string.Empty;
                }
            }
        }

        // Старые поля оставляем заполненными для совместимости и резервного
        // восстановления, если физический прямоугольник окажется недоступен.
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
        {
            settings.WindowGeometry =
                $"{Math.Round(bounds.Width)}x{Math.Round(bounds.Height)}";
            settings.WindowLeft = bounds.Left;
            settings.WindowTop = bounds.Top;
        }

        try
        {
            SettingsStore.Save(settings);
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

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProcHook);

        if (!_firstRenderDone)
        {
            SetStartupCloak(true);
        }

        RestoreSavedWindowPlacement();
    }

    protected override void OnClosed(EventArgs e)
    {
        SetSpectrum(false);
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }

        _hwnd = IntPtr.Zero;
        base.OnClosed(e);
    }

    /// <summary>Спектр для мини-плеера нужен только когда он реально виден (полный плеер закрыт).</summary>
    private void UpdateMainSpectrum() =>
        SetSpectrum(RootBorder.Visibility == Visibility.Visible
                     && IsVisible
                     && WindowState != WindowState.Minimized
                     && _viewModel.Music.Player.HasTrack
                     && _viewModel.Music.Player.IsPlaying);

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

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo && AdjustMinMaxInfo(hwnd, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmDisplayChange)
        {
            // После смены конфигурации мониторов возвращаем окно в видимую
            // область, если его экран был отключён.
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(EnsureWindowOnScreen));
        }

        return IntPtr.Zero;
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

        // Развёрнутое окно занимает рабочую область именно того монитора,
        // на котором находится окно (без панели задач), включая Snap к краю.
        limits.MaxPosition.X = work.Left - screen.Left;
        limits.MaxPosition.Y = work.Top - screen.Top;
        limits.MaxSize.X = work.Right - work.Left;
        limits.MaxSize.Y = work.Bottom - work.Top;

        // Ручное изменение размера не ограничиваем одним монитором:
        // разрешаем растягивать окно в пределах всего виртуального экрана.
        var virtualWidth = GetSystemMetrics(SmCxVirtualScreen);
        var virtualHeight = GetSystemMetrics(SmCyVirtualScreen);
        limits.MaxTrackSize.X = Math.Max(limits.MaxSize.X, virtualWidth > 0 ? virtualWidth : limits.MaxSize.X);
        limits.MaxTrackSize.Y = Math.Max(limits.MaxSize.Y, virtualHeight > 0 ? virtualHeight : limits.MaxSize.Y);

        // Минимальный размер задаётся в DIP, а оконная процедура ждёт пиксели.
        // DPI берём у самого HWND: при переносе на другой монитор он точнее,
        // чем кэш VisualTreeHelper.
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var minWidth = (int)Math.Ceiling(MinWidth * scale);
        var minHeight = (int)Math.Ceiling(MinHeight * scale);
        limits.MinTrackSize.X = Math.Min(minWidth, limits.MaxSize.X);
        limits.MinTrackSize.Y = Math.Min(minHeight, limits.MaxSize.Y);

        Marshal.StructureToPtr(limits, lParam, true);
        return true;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point32 point);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(
        IntPtr monitor,
        int dpiType,
        out uint dpiX,
        out uint dpiY);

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

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public Point32 MinPosition;
        public Point32 MaxPosition;
        public Rect32 NormalPosition;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect32 Monitor;
        public Rect32 Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref Rect32 rect, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point32 point, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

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

    /// <summary>
    /// Начальная геометрия до создания HWND: только оценка размера и позиции
    /// в DIP. Точное физическое размещение на нужном мониторе выполняется
    /// в <see cref="RestoreSavedWindowPlacement"/>.
    /// </summary>
    private void ApplyInitialGeometry()
    {
        var width = Width;
        var height = Height;
        var geometry = _viewModel.Settings.WindowGeometry;

        if (!string.IsNullOrWhiteSpace(geometry))
        {
            var parts = geometry.Split('x');
            if (parts.Length == 2
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedWidth)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedHeight)
                && parsedWidth >= MinWidth
                && parsedHeight >= MinHeight)
            {
                width = parsedWidth;
                height = parsedHeight;
            }
        }

        var work = SystemParameters.WorkArea;
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualWidth = Math.Max(560, SystemParameters.VirtualScreenWidth);
        var virtualHeight = Math.Max(420, SystemParameters.VirtualScreenHeight);
        var availableWidth = Math.Max(560, work.Width - 16);
        var availableHeight = Math.Max(420, work.Height - 16);

        // На маленьких экранах/при масштабировании 125–200% стандартные
        // 1200×800 не помещаются. Разрешаем окну быть меньше.
        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);

        var savedLeft = _viewModel.Settings.WindowLeft;
        var savedTop = _viewModel.Settings.WindowTop;
        var hasSavedPosition = savedLeft.HasValue && savedTop.HasValue;

        var maxWidth = hasSavedPosition ? Math.Max(MinWidth, virtualWidth) : Math.Max(MinWidth, availableWidth);
        var maxHeight = hasSavedPosition ? Math.Max(MinHeight, virtualHeight) : Math.Max(MinHeight, availableHeight);
        width = Math.Clamp(width, MinWidth, maxWidth);
        height = Math.Clamp(height, MinHeight, maxHeight);

        Width = width;
        Height = height;

        if (hasSavedPosition)
        {
            // Сохранённую позицию не привязываем к основному монитору:
            // окно могло остаться на втором экране или быть свёрнутым в Snap.
            var virtualRight = virtualLeft + virtualWidth;
            var virtualBottom = virtualTop + virtualHeight;
            Left = Math.Clamp(savedLeft!.Value, virtualLeft - width + 120, virtualRight - 120);
            Top = Math.Clamp(savedTop!.Value, virtualTop, virtualBottom - 80);
        }
        else
        {
            Left = work.Left + Math.Max(0, (work.Width - width) / 2);
            Top = work.Top + Math.Max(0, (work.Height - height) / 2);
        }
    }

    private static bool TryParseWindowRect(string? text, out Rect32 rect)
    {
        rect = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split(',');
        if (parts.Length != 4)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var left)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var top)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
            || width < 200
            || height < 150)
        {
            return false;
        }

        rect = new Rect32
        {
            Left = left,
            Top = top,
            Right = left + width,
            Bottom = top + height,
        };
        return true;
    }

    private static double GetMonitorDpiScale(IntPtr monitor, IntPtr fallbackWindow)
    {
        if (monitor != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0)
                {
                    return dpiX / 96.0;
                }
            }
            catch (Exception)
            {
                // На старых версиях Windows используем DPI окна.
            }
        }

        if (fallbackWindow != IntPtr.Zero)
        {
            try
            {
                var dpi = GetDpiForWindow(fallbackWindow);
                if (dpi > 0)
                {
                    return dpi / 96.0;
                }
            }
            catch (Exception)
            {
                // Оставляем масштаб 100%.
            }
        }

        return 1.0;
    }

    private bool IsTitleBarReachable(Rect32 rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        // Проверяем именно полосу заголовка: окно может свисать за нижний
        // или боковой край, но заголовок должен оставаться доступным.
        var marginX = Math.Min(100, Math.Max(20, rect.Width / 4));
        var stripHeight = Math.Min(40, Math.Max(12, rect.Height / 4));
        var strip = new Rect32
        {
            Left = rect.Left + marginX,
            Right = rect.Right - marginX,
            Top = rect.Top + 2,
            Bottom = rect.Top + stripHeight,
        };

        var monitor = MonitorFromRect(ref strip, MonitorDefaultToNull);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            return true;
        }

        var work = info.Work;
        return strip.Left < work.Right
               && strip.Right > work.Left
               && strip.Top < work.Bottom
               && strip.Bottom > work.Top;
    }

    private void ApplyPhysicalRect(Rect32 rect)
    {
        if (_hwnd == IntPtr.Zero || rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            SwpNoZOrder | SwpNoActivate);
    }

    private void RestoreSavedWindowPlacement()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var settings = _viewModel.Settings;
        if (TryParseWindowRect(settings.WindowRectPx, out var saved))
        {
            if (IsTitleBarReachable(saved))
            {
                // Окно на месте (в том числе на втором мониторе или растянуто
                // на два экрана) — сохраняем его физический прямоугольник.
                _pendingRestoreRect = saved;
            }
            else
            {
                // Монитор отключён или окно полностью за экраном — переносим
                // на основной монитор, сохраняя размер в пределах его рабочей области.
                var primary = MonitorFromPoint(new Point32 { X = 0, Y = 0 }, MonitorDefaultToNearest);
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (primary != IntPtr.Zero && GetMonitorInfo(primary, ref info))
                {
                    var work = info.Work;
                    var scale = GetMonitorDpiScale(primary, _hwnd);
                    var minWidth = (int)Math.Ceiling(Math.Max(320, MinWidth * scale));
                    var minHeight = (int)Math.Ceiling(Math.Max(240, MinHeight * scale));
                    var workWidth = Math.Max(1, work.Width);
                    var workHeight = Math.Max(1, work.Height);
                    var width = Math.Clamp(saved.Width, Math.Min(minWidth, workWidth), workWidth);
                    var height = Math.Clamp(saved.Height, Math.Min(minHeight, workHeight), workHeight);
                    var left = work.Left + Math.Max(0, (workWidth - width) / 2);
                    var top = work.Top + Math.Max(0, (workHeight - height) / 2);
                    _pendingRestoreRect = new Rect32
                    {
                        Left = left,
                        Top = top,
                        Right = left + width,
                        Bottom = top + height,
                    };
                }
                else
                {
                    _pendingRestoreRect = saved;
                }
            }

            _pendingRestoreRectSet = true;
            ApplyPhysicalRect(_pendingRestoreRect);
            _pendingStartupMaximized = settings.WindowMaximized;
        }
        else if (settings.WindowMaximized)
        {
            _pendingStartupMaximized = true;
        }
    }

    private void ApplyPendingStartupWindowState()
    {
        // Повторно применяем физический прямоугольник после того, как WPF и
        // DWM завершат обработку WM_DPICHANGED при переносе на другой монитор.
        if (_pendingRestoreRectSet)
        {
            _pendingRestoreRectSet = false;
            ApplyPhysicalRect(_pendingRestoreRect);
        }

        if (_pendingStartupMaximized && WindowState != WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }

        _pendingStartupMaximized = false;
    }

}
