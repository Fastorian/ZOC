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
    private void EnsureWindowOnScreen()
    {
        if (_hwnd == IntPtr.Zero || _hwndSource is null)
        {
            return;
        }

        var state = WindowState;
        if (state == WindowState.Minimized)
        {
            // Свёрнутое окно проверим при восстановлении из трея/панели задач.
            return;
        }

        Rect32 rect;
        if (state == WindowState.Normal)
        {
            if (!GetWindowRect(_hwnd, out rect))
            {
                return;
            }
        }
        else
        {
            var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
            if (!GetWindowPlacement(_hwnd, ref placement))
            {
                return;
            }

            rect = placement.NormalPosition;
        }

        if (IsTitleBarReachable(rect))
        {
            // Заголовок доступен хотя бы на одном мониторе — не трогаем окно
            // (в том числе если оно намеренно растянуто на несколько экранов).
            return;
        }

        var primary = MonitorFromPoint(new Point32 { X = 0, Y = 0 }, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (primary == IntPtr.Zero || !GetMonitorInfo(primary, ref info))
        {
            return;
        }

        var work = info.Work;
        var scale = GetMonitorDpiScale(primary, _hwnd);
        var minWidth = (int)Math.Ceiling(Math.Max(320, MinWidth * scale));
        var minHeight = (int)Math.Ceiling(Math.Max(240, MinHeight * scale));
        var workWidth = Math.Max(1, work.Width);
        var workHeight = Math.Max(1, work.Height);
        var width = Math.Clamp(rect.Width, Math.Min(minWidth, workWidth), workWidth);
        var height = Math.Clamp(rect.Height, Math.Min(minHeight, workHeight), workHeight);
        var left = work.Left + Math.Max(0, (workWidth - width) / 2);
        var top = work.Top + Math.Max(0, (workHeight - height) / 2);
        var target = new Rect32
        {
            Left = left,
            Top = top,
            Right = left + width,
            Bottom = top + height,
        };

        var wasMaximized = state == WindowState.Maximized;
        if (wasMaximized)
        {
            WindowState = WindowState.Normal;
        }

        ApplyPhysicalRect(target);

        if (wasMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void HandleWindowStateChanged()
    {
        if (WindowState != WindowState.Minimized)
        {
            _lastNonMinimizedState = WindowState;
        }

        _waitingForRestoreDrag = false;
        ClearTitleBarClickState();

        if (WindowState == WindowState.Minimized)
        {
            _viewModel?.PauseBackgroundMonitoring();
        }
        else if (IsVisible)
        {
            _viewModel?.ResumeBackgroundMonitoring();
        }

        UpdateMaximizeButton();
    }

    private void UpdateMaximizeButton()
    {
        if (MaximizeGlyph is not null)
        {
            MaximizeGlyph.Kind = WindowState == WindowState.Maximized
                ? PlayerIconKind.Restore
                : PlayerIconKind.Maximize;
        }
        MaximizeStateChanged?.Invoke();
    }

    private DateTime _lastTitleBarClickUtc = DateTime.MinValue;
    private Point32 _lastTitleBarClickScreenPoint;

    private static double Distance(Point32 a, Point32 b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private void ClearTitleBarClickState()
    {
        _lastTitleBarClickUtc = DateTime.MinValue;
    }

    internal void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            ClearTitleBarClickState();
            return;
        }

        if (!GetCursorPos(out var cursor))
        {
            cursor = _lastTitleBarClickScreenPoint;
        }

        var now = DateTime.UtcNow;
        var doubleClickTime = TimeSpan.FromMilliseconds(Math.Max(200, GetDoubleClickTime()));
        var isDoubleClick = e.ClickCount == 2
                            || (now - _lastTitleBarClickUtc <= doubleClickTime
                                && _lastTitleBarClickUtc != DateTime.MinValue
                                && Distance(cursor, _lastTitleBarClickScreenPoint) <= 4);
        if (isDoubleClick)
        {
            ClearTitleBarClickState();
            _waitingForRestoreDrag = false;
            Mouse.Capture(null);
            ToggleMaximize();
            return;
        }

        _lastTitleBarClickUtc = now;
        _lastTitleBarClickScreenPoint = cursor;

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
            (sender as UIElement)?.CaptureMouse();
            return;
        }

        StartNativeWindowDrag();
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        try
        {
            while (source is not null)
            {
                if (source is ButtonBase)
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

    internal void TitleBar_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _waitingForRestoreDrag = false;
    }

    internal void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_waitingForRestoreDrag
            || e.LeftButton != MouseButtonState.Pressed
            || WindowState != WindowState.Maximized)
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
        ClearTitleBarClickState();
        Mouse.Capture(null);

        // Возвращаем окно к обычному размеру под курсором, чтобы его
        // можно было перетащить и дальше (как в проводнике Windows).
        var restore = RestoreBounds;
        var width = restore.Width >= MinWidth ? restore.Width : Math.Max(MinWidth, Width);
        var height = restore.Height >= MinHeight ? restore.Height : Math.Max(MinHeight, Height);
        var ratio = ActualWidth > 0 ? position.X / ActualWidth : 0.5;
        var screenPoint = GetScreenPoint(position);

        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }

        Width = width;
        Height = height;

        // Ставим окно так, чтобы курсор остался на том же месте заголовка,
        // и не даём ему уехать за край виртуального экрана.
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
    }

    internal void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _waitingForRestoreDrag = false;
        if (_lastTitleBarClickUtc != DateTime.MinValue
            && GetCursorPos(out var cursor)
            && Distance(cursor, _lastTitleBarClickScreenPoint) > 4)
        {
            // Если между нажатием и отпусканием курсор сдвинулся — это было
            // перетаскивание, а не клик; не считаем следующий клик двойным.
            ClearTitleBarClickState();
        }

        if (Mouse.Captured is not null)
        {
            Mouse.Capture(null);
        }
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
        // Используем штатное разворачивание Windows: оно корректно работает
        // с Snap, панелью задач, DPI и несколькими мониторами. Границы
        // развёрнутого окна по рабочей области задаёт WM_GETMINMAXINFO.
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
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
        _wheelPageScrollTarget = null;
        _wheelTargetResolved = false;
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_fullPlayer is not null)
        {
            _wheelScrollTarget = null;
            _wheelTargetResolved = false;
            return;
        }

        if (e.Handled)
        {
            return;
        }

        var shiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        // Обычное колесо всегда прокручивает страницу вниз. Горизонтальные ленты
        // (Релизы, Похоже на, Миксы, Плейлисты) листаются Shift+колесо.
        var horizontalViewer = FindNearestScrollViewer(e.OriginalSource as DependencyObject);
        if (shiftPressed
            && horizontalViewer is { Tag: "HorizontalWheel" }
            && horizontalViewer.ScrollableWidth > 0.5
            && e.Delta != 0)
        {
            SmoothScrollService.ScrollHorizontal(horizontalViewer, e.Delta);
            e.Handled = true;
            _wheelScrollTarget = null;
            _wheelTargetResolved = false;
            return;
        }

        if (shiftPressed
            || IsWheelInteractive(e.OriginalSource as DependencyObject)
            || IsMultilineTextBox(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (_wheelScrollTarget is { IsVisible: false })
        {
            _wheelScrollTarget = null;
            _wheelPageScrollTarget = null;
            _wheelTargetResolved = false;
        }

        var now = DateTime.UtcNow;
        var newGesture = (now - _lastWheelTime).TotalMilliseconds > WheelGestureTimeoutMs;
        _lastWheelTime = now;

        if (newGesture || !_wheelTargetResolved)
        {
            _wheelScrollTarget = ResolveWheelTarget(e.OriginalSource as DependencyObject, e.Delta);
            _wheelTargetResolved = true;
        }
        else
        {
            // Если во время прокрутки курсор переместили на другой элемент
            // (страница ↔ таблица), переключаемся на него, не ожидая паузы.
            var candidate = ResolveWheelTarget(e.OriginalSource as DependencyObject, e.Delta);
            if (!ReferenceEquals(candidate, _wheelScrollTarget))
            {
                _wheelScrollTarget = candidate;
            }
        }

        if (_wheelScrollTarget is null)
        {
            e.Handled = true;
            return;
        }

        if (!CanScroll(_wheelScrollTarget, e.Delta))
        {
            var page = GetCachedPageScrollViewer();
            if (page is not null
                && !ReferenceEquals(page, _wheelScrollTarget)
                && CanScroll(page, e.Delta))
            {
                _wheelScrollTarget = page;
            }
        }

        if (CanScroll(_wheelScrollTarget, e.Delta))
        {
            SmoothScrollService.Scroll(_wheelScrollTarget, e.Delta);
        }

        e.Handled = true;
    }
    private ScrollViewer? ResolveWheelTarget(DependencyObject? source, int delta)
    {
        var nearest = FindNearestScrollViewer(source);
        if (nearest is not null && IsInsideMusicView(source))
        {
            // Внутри MusicView всегда есть собственный ScrollViewer:
            // не обходим всю страницу в поисках внешнего.
            return nearest;
        }

        var page = GetCachedPageScrollViewer();

        if (nearest is null)
        {
            return page;
        }

        if (ReferenceEquals(nearest, page))
        {
            return page;
        }

        if (page is not null && !CanScroll(page, delta) && CanScroll(nearest, delta))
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
            if (current is ScrollBar scrollBar)
            {
                // Горизонтальная полоса прокрутки (например, у лент «Похоже на»,
                // «Миксы», «Плейлисты» на главной) не должна перехватывать колесо:
                // иначе при наведении на неё страница перестаёт листаться.
                if (scrollBar.Orientation == Orientation.Horizontal)
                {
                    return false;
                }

                return true;
            }

            if (current is Slider
                or ComboBox
                or ComboBoxItem
                or DatePicker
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

    private ScrollViewer? GetCachedPageScrollViewer()
    {
        if (_wheelPageScrollTarget is { IsVisible: true } cached)
        {
            return cached;
        }

        _wheelPageScrollTarget = FindPageScrollViewer();
        return _wheelPageScrollTarget;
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

        CloseFullPlayer();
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
            WindowState = _lastNonMinimizedState == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
        }

        // Если монитор окна был отключён, пока ZOC висел в трее или был
        // свёрнут, возвращаем окно в видимую область текущего монитора.
        EnsureWindowOnScreen();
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

    private void LogResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        _logDragStartHeight = _viewModel.IsLogCollapsed ? 0 : _viewModel.LogHeight;
        _logDragDelta = 0;
    }

    private void LogResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _logDragDelta = 0;
    }

    private void LogResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var max = Math.Max(MinExpandedLogHeight, ActualHeight - 180);
        _logDragDelta += e.VerticalChange;
        var target = _logDragStartHeight - _logDragDelta;
        if (_logDragStartHeight > 0.5)
        {
            if (target < CollapseLogThreshold)
            {
                // Тянем вниз до самого упора — сворачиваем журнал целиком.
                _viewModel.SetLogHeight(0);
                return;
            }

            _viewModel.SetLogHeight(Math.Clamp(target, MinExpandedLogHeight, max));
            return;
        }

        // Журнал был скрыт: тянем вверх, чтобы вернуть его.
        if (target >= CollapseLogThreshold)
        {
            _viewModel.SetLogHeight(Math.Clamp(target, MinExpandedLogHeight, max));
        }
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
