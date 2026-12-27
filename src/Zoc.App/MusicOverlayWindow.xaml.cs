using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Zoc.App.Controls;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class MusicOverlayWindow : Window
{
    private readonly MusicViewModel _music;
    private readonly MusicPlayerViewModel _player;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _pillCollapseTimer;
    private readonly DispatcherTimer _pillExpandTimer;

    private bool _hideRequested;
    private bool _spectrumEnabled;
    private bool _positionInitialized;
    private bool _resizing;
    private bool _closed;
    private bool _pillExpanded;
    private bool _settingsOpen;
    private bool _pillDragging;
    private double _pillDragStartLeft;
    private Point _pillDragStartCursor;
    private int _pillContentToken;
    private double _normalWidth = ExpandedWidth;
    private OverlaySettingsWindow? _settingsWindow;
    private FrameworkElement? _activeShell;
    private TranslateTransform? _activeShellShift;
    private string _activeStyle = string.Empty;
    private string _resizeEdge = string.Empty;
    private Point _resizeStartCursor;
    private Rect _resizeStartBounds;

    private const double ExpandedWidth = 400;
    private const double NormalMinWidth = 360;
    private const double CompactWidth = 360;
    private const double PillCollapsedWidth = 392;
    private const double PillExpandedWidth = 504;
    private const double PillCollapsedHeight = 76;
    private const double PillExpandedHeight = 86;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static double? s_lastCenterX;
    private static double? s_lastTop;

    public MusicOverlayWindow(MusicViewModel music)
    {
        InitializeComponent();
        _music = music;
        _player = music.Player;
        _settings = music.Settings;
        DataContext = music;

        Shell.Visibility = Visibility.Visible;
        CompactShell.Visibility = Visibility.Collapsed;
        PillShell.Visibility = Visibility.Collapsed;
        _player.Background.PropertyChanged += Background_PropertyChanged;

        _pillCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _pillCollapseTimer.Tick += PillCollapseTimer_Tick;
        _pillExpandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(130) };
        _pillExpandTimer.Tick += PillExpandTimer_Tick;

        SourceInitialized += (_, _) => ApplyToolWindowStyle();
        Loaded += Window_Loaded;
        Closed += Window_Closed;
        ApplyOverlaySettings();
    }

    private void ApplyToolWindowStyle()
    {
        // WS_EX_TOOLWINDOW убирает оверлей из Alt+Tab и с панели задач,
        // сохраняя Topmost, прозрачность и работу поверх игр.
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        const int gwlExStyle = -20;
        if (IntPtr.Size == 8)
        {
            var style = GetWindowLongPtr64(handle, gwlExStyle).ToInt64();
            style = (style | WsExToolWindow) & ~WsExAppWindow;
            SetWindowLongPtr64(handle, gwlExStyle, new IntPtr(style));
        }
        else
        {
            var style = GetWindowLong32(handle, gwlExStyle);
            style = (style | (int)WsExToolWindow) & ~(int)WsExAppWindow;
            SetWindowLong32(handle, gwlExStyle, style);
        }
    }

    public void Toggle()
    {
        if (IsVisible && !_hideRequested)
        {
            HideOverlay();
        }
        else
        {
            ShowOverlay();
        }
    }

    public void ShowOverlay()
    {
        _hideRequested = false;
        EnableSpectrum();

        if (_activeStyle == "pill")
        {
            var work = SystemParameters.WorkArea;
            BeginAnimation(TopProperty, null);
            Top = work.Top;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (!_positionInitialized)
        {
            PositionWindow();
            _positionInitialized = true;
        }

        var activeShell = ActiveShellElement;
        var activeShift = ActiveShellShift;
        activeShift.Y = -10;
        activeShell.BeginAnimation(OpacityProperty, null);
        activeShell.Opacity = 0;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        activeShell.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        activeShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        ResetCompactTimer();
    }

    public void HideOverlay()
    {
        if (!IsVisible || _hideRequested)
        {
            return;
        }

        _hideRequested = true;
        _pillCollapseTimer.Stop();
        _pillExpandTimer.Stop();
        _pillDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        // Сразу останавливаем спектр и закрываем настройки: после скрытия окно
        // полностью закрывается, чтобы оверлей не потреблял ресурсы в фоне.
        DisableSpectrum();
        CloseSettingsWindow();

        var activeShell = ActiveShellElement;
        var activeShift = ActiveShellShift;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(activeShell.Opacity, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = ease,
        };
        fade.Completed += (_, _) =>
        {
            if (!_hideRequested)
            {
                return;
            }

            Close();
        };
        activeShell.BeginAnimation(OpacityProperty, fade);
        activeShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(activeShift.Y, -10, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = ease,
            });
    }

    private FrameworkElement ActiveShellElement => _activeShell ?? Shell;

    private TranslateTransform ActiveShellShift => _activeShellShift ?? ShellShift;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyToolWindowStyle();
        EnableSpectrum();
        ApplyOverlayThemeResources();
        if (!_positionInitialized)
        {
            PositionWindow();
            _positionInitialized = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _pillCollapseTimer.Stop();
        _pillExpandTimer.Stop();
        _pillDragging = false;
        _player.Background.PropertyChanged -= Background_PropertyChanged;
        DataContext = null;
        PillLiquidEdge.IsPlaying = false;
        CloseSettingsWindow();
        DisableSpectrum();
    }

    private void CloseSettingsWindow()
    {
        var window = _settingsWindow;
        _settingsWindow = null;
        _settingsOpen = false;
        if (window is null)
        {
            return;
        }

        try
        {
            if (window.IsVisible)
            {
                window.Close();
            }
        }
        catch (Exception)
        {
            // Окно настроек уже закрывается.
        }
    }

    private void Background_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MusicBackgroundViewModel.ProgressAccentBrush)
            || string.IsNullOrEmpty(e.PropertyName))
        {
            if (_settings.OverlayAccentFromCover)
            {
                ApplyOverlayThemeResources();
            }
        }
    }

    private void PositionWindow()
    {
        var work = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : Width;
        double left;
        if (s_lastCenterX is double centerX)
        {
            left = centerX - width / 2;
        }
        else
        {
            left = work.Left + (work.Width - width) / 2;
        }

        var maxLeft = Math.Max(work.Left, work.Right - width);
        Left = Math.Round(Math.Clamp(left, work.Left, maxLeft));
        var top = work.Top;
        if (_activeStyle != "pill" && s_lastTop is double lastTop
            && lastTop >= work.Top && lastTop <= work.Bottom - 80)
        {
            top = lastTop;
        }

        Top = Math.Round(top);
        RememberPlacement();
    }

    private void RememberPlacement()
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsFinite(Left) && double.IsFinite(width))
        {
            s_lastCenterX = Left + width / 2;
        }

        if (double.IsFinite(Top))
        {
            s_lastTop = Top;
        }
    }

    private Point CursorPoint(Point local)
    {
        var screen = PointToScreen(local);
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(screen.X / dpi.DpiScaleX, screen.Y / dpi.DpiScaleY);
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (IsResizeHandle(source) || IsInteractive(source))
        {
            return;
        }

        if (_activeStyle == "pill")
        {
            BeginPillDrag(e);
            return;
        }

        try
        {
            Activate();
            DragMove();
            _positionInitialized = true;
            RememberPlacement();
        }
        catch (InvalidOperationException)
        {
            // Перетаскивание уже завершено или окно ещё не готово.
        }

        e.Handled = true;
    }

    private void BeginPillDrag(MouseButtonEventArgs e)
    {
        _pillDragging = true;
        _pillCollapseTimer.Stop();
        _pillExpandTimer.Stop();
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
        _pillDragStartCursor = CursorPoint(e.GetPosition(this));
        _pillDragStartLeft = Left;
        Top = SystemParameters.WorkArea.Top;
        CaptureMouse();
        e.Handled = true;
    }

    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pillDragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndPillDrag();
            return;
        }

        var cursor = CursorPoint(e.GetPosition(this));
        var dx = cursor.X - _pillDragStartCursor.X;
        var work = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var maxLeft = Math.Max(work.Left, work.Right - width);
        Left = Math.Clamp(_pillDragStartLeft + dx, work.Left, maxLeft);
        Top = work.Top;
        _positionInitialized = true;
        RememberPlacement();
        e.Handled = true;
    }

    private void Window_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pillDragging)
        {
            return;
        }

        EndPillDrag();
        e.Handled = true;
    }

    private void Window_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _pillDragging = false;
    }

    private void EndPillDrag()
    {
        _pillDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        if (!_closed && _activeStyle == "pill" && _pillExpanded && !PillShell.IsMouseOver)
        {
            StartPillCollapseTimer();
        }
    }

    private static bool IsResizeHandle(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is FrameworkElement { Tag: string tag }
                && tag is "L" or "R" or "T" or "B" or "TL" or "TR" or "BL" or "BR")
            {
                return true;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private static bool IsInteractive(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ButtonBase or Slider or TextBoxBase or ScrollBar or Thumb
                or AudioWaveform or HorizontalDotVolume or SpectrumSeekBar or WaveSeekBar
                or MinimalSeekBar or SnakeSeekBar)
            {
                return true;
            }

            if (element is Border { Tag: Slider })
            {
                return true;
            }

            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || IsWheelTarget(e.OriginalSource as DependencyObject))
        {
            return;
        }

        _player.AdjustVolume(Math.Sign(e.Delta) * 2);
        e.Handled = true;
    }

    private static bool IsWheelTarget(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is HorizontalDotVolume or Slider or AudioWaveform
                or SpectrumSeekBar or WaveSeekBar or MinimalSeekBar or SnakeSeekBar
                || element is Border { Tag: Slider })
            {
                return true;
            }

            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    private void Shell_MouseEnter(object sender, MouseEventArgs e)
    {
        ResetCompactTimer();
    }

    private void Shell_MouseMove(object sender, MouseEventArgs e)
    {
        ResetCompactTimer();
    }

    private void Shell_MouseLeave(object sender, MouseEventArgs e)
    {
        ResetCompactTimer();
    }

    private void CompactShell_MouseEnter(object sender, MouseEventArgs e)
    {
        ResetCompactTimer();
    }

    private void ResetCompactTimer()
    {
        // Автосворачивание отключено: тип оверлея выбирается в настройках.
    }

    // ---------- Динамический остров (пилюля) ----------

    private void PillShell_MouseEnter(object sender, MouseEventArgs e)
    {
        _pillCollapseTimer.Stop();
        if (_activeStyle == "pill" && _settings.OverlayPillExpandOnHover
            && !_pillExpanded && !_pillDragging && !_settingsOpen)
        {
            _pillExpandTimer.Stop();
            _pillExpandTimer.Start();
        }
    }

    private void PillExpandTimer_Tick(object? sender, EventArgs e)
    {
        _pillExpandTimer.Stop();
        if (_closed || !IsVisible || _pillDragging || _activeStyle != "pill"
            || !_settings.OverlayPillExpandOnHover || _settingsOpen)
        {
            return;
        }

        if (PillShell.IsMouseOver)
        {
            SetPillExpanded(true, animate: true);
        }
    }

    private void PillShell_MouseLeave(object sender, MouseEventArgs e)
    {
        _pillExpandTimer.Stop();
        if (_activeStyle != "pill" || !_settings.OverlayPillExpandOnHover)
        {
            return;
        }

        StartPillCollapseTimer();
    }

    private void StartPillCollapseTimer()
    {
        if (_closed || !IsVisible || _pillDragging || _activeStyle != "pill"
            || !_settings.OverlayPillExpandOnHover || _settingsOpen)
        {
            return;
        }

        _pillCollapseTimer.Stop();
        _pillCollapseTimer.Start();
    }

    private void PillCollapseTimer_Tick(object? sender, EventArgs e)
    {
        _pillCollapseTimer.Stop();
        if (_closed || !IsVisible || _pillDragging || _activeStyle != "pill"
            || !_settings.OverlayPillExpandOnHover || _settingsOpen)
        {
            return;
        }

        if (PillShell.IsMouseOver)
        {
            return;
        }

        SetPillExpanded(false, animate: true);
    }

    private void SetPillExpanded(bool expanded, bool animate)
    {
        if (_closed)
        {
            return;
        }

        var style = NormalizeStyle(_settings.OverlayStyle);
        var target = style == "pill" && expanded;
        var targetContentVisibility = target ? Visibility.Visible : Visibility.Collapsed;
        if (_pillExpanded == target && PillExpandedContent.Visibility == targetContentVisibility)
        {
            return;
        }

        _pillExpanded = target;
        ApplyPillContentState(target, animate);

        if (style == "pill" && _activeStyle == "pill" && ReferenceEquals(_activeShell, PillShell))
        {
            MorphPillWindow(target, animate && IsVisible);
            AnimateLiquidIntensity(target ? 1.35 : 1.0, animate && IsVisible);
        }
    }

    private void ApplyPillContentState(bool expanded, bool animate)
    {
        var incoming = expanded ? PillExpandedContent : PillCompactContent;
        var outgoing = expanded ? PillCompactContent : PillExpandedContent;
        var token = ++_pillContentToken;

        if (!animate || !IsVisible)
        {
            outgoing.BeginAnimation(OpacityProperty, null);
            incoming.BeginAnimation(OpacityProperty, null);
            outgoing.Opacity = 1;
            incoming.Opacity = 1;
            outgoing.Visibility = Visibility.Collapsed;
            incoming.Visibility = Visibility.Visible;
            return;
        }

        // Уходящее содержимое мягко растворяется.
        outgoing.BeginAnimation(OpacityProperty, null);
        outgoing.Opacity = 1;
        if (outgoing.Visibility == Visibility.Visible)
        {
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(expanded ? 80 : 90))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            };
            fadeOut.Completed += (_, _) =>
            {
                if (token != _pillContentToken)
                {
                    return;
                }

                outgoing.BeginAnimation(OpacityProperty, null);
                outgoing.Opacity = 1;
                outgoing.Visibility = Visibility.Collapsed;
            };
            outgoing.BeginAnimation(OpacityProperty, fadeOut);
        }

        // Новое содержимое появляется с небольшой задержкой и плавным проявлением.
        incoming.BeginAnimation(OpacityProperty, null);
        incoming.Opacity = 1;
        incoming.Visibility = Visibility.Visible;
        var delay = expanded ? 85 : 80;
        var total = expanded ? 330 : 300;
        var easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var fadeIn = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(total),
        };
        fadeIn.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fadeIn.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        fadeIn.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(total)), easing));
        incoming.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void MorphPillWindow(bool expanded, bool animate)
    {
        if (_closed)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        var visible = IsLoaded && IsVisible;
        var targetWidth = expanded ? PillExpandedWidth : PillCollapsedWidth;
        var targetHeight = expanded ? PillExpandedHeight : PillCollapsedHeight;
        var currentWidth = visible && ActualWidth > 0 ? ActualWidth : Width;
        var currentHeight = visible && ActualHeight > 0 ? ActualHeight : Height;
        var currentLeft = Left;
        var center = currentLeft + currentWidth / 2;
        var targetLeft = Math.Round(center - targetWidth / 2);
        if (work.Width >= targetWidth)
        {
            targetLeft = Math.Clamp(targetLeft, work.Left, work.Right - targetWidth);
        }

        var sameSize = Math.Abs(currentWidth - targetWidth) < 0.5
                       && Math.Abs(currentHeight - targetHeight) < 0.5
                       && Math.Abs(currentLeft - targetLeft) < 0.5;

        if (!visible || !animate || sameSize)
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(TopProperty, null);
            Width = targetWidth;
            Height = targetHeight;
            Left = targetLeft;
            Top = work.Top;
            RememberPlacement();
            return;
        }

        if (!_pillDragging && Math.Abs(Top - work.Top) > 0.5)
        {
            SnapOrAnimateTopTo(work.Top, true);
        }

        var duration = expanded ? 440 : 360;
        IEasingFunction ease = expanded
            ? new BackEase { Amplitude = 0.12, EasingMode = EasingMode.EaseOut }
            : new CubicEase { EasingMode = EasingMode.EaseInOut };

        Width = targetWidth;
        Height = targetHeight;
        Left = targetLeft;
        BeginAnimation(
            WidthProperty,
            new DoubleAnimation(currentWidth, targetWidth, TimeSpan.FromMilliseconds(duration))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd,
            });
        BeginAnimation(
            HeightProperty,
            new DoubleAnimation(currentHeight, targetHeight, TimeSpan.FromMilliseconds(duration))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd,
            });
        BeginAnimation(
            LeftProperty,
            new DoubleAnimation(currentLeft, targetLeft, TimeSpan.FromMilliseconds(duration))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd,
            });
        RememberPlacement();
    }

    private void BeginLiquidIntensity(double value)
    {
        PillLiquidEdge.BeginAnimation(LiquidEdge.IntensityProperty, null);
        PillLiquidEdge.Intensity = value;
    }

    private void AnimateLiquidIntensity(double target, bool animate)
    {
        var current = PillLiquidEdge.Intensity;
        PillLiquidEdge.BeginAnimation(LiquidEdge.IntensityProperty, null);
        PillLiquidEdge.Intensity = target;
        if (!animate || !IsVisible)
        {
            return;
        }

        PillLiquidEdge.BeginAnimation(
            LiquidEdge.IntensityProperty,
            new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(440))
            {
                EasingFunction = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            });
    }

    private void SnapOrAnimateTopTo(double target, bool animate)
    {
        var current = Top;
        BeginAnimation(TopProperty, null);
        Top = target;
        s_lastTop = target;
        if (!animate || !IsLoaded || !IsVisible || Math.Abs(current - target) < 0.5)
        {
            return;
        }

        BeginAnimation(
            TopProperty,
            new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(340))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            });
    }

    // ---------- Применение настроек оверлея ----------

    private void ApplyOverlaySettings()
    {
        if (_closed)
        {
            return;
        }

        var style = NormalizeStyle(_settings.OverlayStyle);
        var previousStyle = _activeStyle;
        var styleChanged = previousStyle != style;
        _activeStyle = style;
        if (styleChanged)
        {
            _pillCollapseTimer.Stop();
            _pillExpandTimer.Stop();
            _pillDragging = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }

        Topmost = _settings.OverlayAlwaysOnTop;

        Shell.Visibility = style == "normal" ? Visibility.Visible : Visibility.Collapsed;
        CompactShell.Visibility = style == "compact" ? Visibility.Visible : Visibility.Collapsed;
        PillShell.Visibility = style == "pill" ? Visibility.Visible : Visibility.Collapsed;

        var targetShell = style switch
        {
            "compact" => (FrameworkElement)CompactShell,
            "pill" => PillShell,
            _ => Shell,
        };
        var targetShift = style switch
        {
            "compact" => CompactShellShift,
            "pill" => PillShellShift,
            _ => ShellShift,
        };
        var shellChanged = !ReferenceEquals(_activeShell, targetShell);
        _activeShell = targetShell;
        _activeShellShift = targetShift;

        var wasExpanded = _pillExpanded;
        var pillExpanded = style == "pill" && _pillExpanded
                           && _settings.OverlayPillExpandOnHover && !styleChanged;
        if (style != "pill")
        {
            pillExpanded = false;
        }

        _pillExpanded = pillExpanded;
        ApplyContentVisibility();
        ApplyOverlayThemeResources();
        UpdateResizeHandlesVisibility(style == "normal");

        if (style == "pill")
        {
            ApplyPillContentState(pillExpanded, animate: !styleChanged && wasExpanded != pillExpanded && IsVisible);
            SizeToContent = SizeToContent.Manual;
            var work = SystemParameters.WorkArea;
            SnapOrAnimateTopTo(work.Top, styleChanged && IsVisible);
            if (!IsLoaded || !IsVisible)
            {
                MorphPillWindow(pillExpanded, animate: false);
                BeginLiquidIntensity(pillExpanded ? 1.35 : 1.0);
                if (!_positionInitialized)
                {
                    PositionWindow();
                    _positionInitialized = true;
                }
            }
            else
            {
                var animate = styleChanged || wasExpanded != pillExpanded;
                MorphPillWindow(pillExpanded, animate);
                AnimateLiquidIntensity(pillExpanded ? 1.35 : 1.0, animate);
            }
        }
        else
        {
            ApplyPillContentState(false, false);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(TopProperty, null);
            if (styleChanged)
            {
                SizeToContent = SizeToContent.Height;
            }

            BeginLiquidIntensity(1.0);
            var work = SystemParameters.WorkArea;
            if (Top < work.Top)
            {
                Top = work.Top;
            }

            var targetWidth = style == "compact"
                ? CompactWidth
                : Math.Clamp(_normalWidth, NormalMinWidth, 640);

            if (!IsLoaded || !IsVisible)
            {
                BeginAnimation(WidthProperty, null);
                BeginAnimation(LeftProperty, null);
                Width = targetWidth;
                if (!_positionInitialized)
                {
                    PositionWindow();
                    _positionInitialized = true;
                }
            }
            else
            {
                ResizeWindowWidth(targetWidth, animate: true, styleChanged ? 380 : 240);
            }
        }

        if (styleChanged && IsVisible && shellChanged)
        {
            FadeInShell(ActiveShellElement, 230);
        }
    }

    private void FadeInShell(FrameworkElement shell, int milliseconds)
    {
        shell.BeginAnimation(OpacityProperty, null);
        shell.Opacity = 1;
        if (!IsVisible)
        {
            return;
        }

        shell.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void ApplyContentVisibility()
    {
        var coverVisibility = _settings.OverlayShowCover ? Visibility.Visible : Visibility.Collapsed;
        OverlayCoverSurface.Visibility = coverVisibility;
        CompactCover.Visibility = coverVisibility;
        PillCover.Visibility = coverVisibility;
        PillExpandedCover.Visibility = coverVisibility;

        var artistVisibility = _settings.OverlayShowArtist ? Visibility.Visible : Visibility.Collapsed;
        ArtistButton.Visibility = artistVisibility;
        CompactArtistButton.Visibility = artistVisibility;
        PillArtistButton.Visibility = artistVisibility;
        PillExpandedArtistButton.Visibility = artistVisibility;

        HeaderActionsPanel.Visibility = _settings.OverlayShowActions
            ? Visibility.Visible
            : Visibility.Collapsed;
        OverlayVolumePanel.Visibility = _settings.OverlayShowVolume
            ? Visibility.Visible
            : Visibility.Collapsed;

        var progressVisibility = _settings.OverlayShowProgress ? Visibility.Visible : Visibility.Collapsed;
        OverlayProgressRow.Visibility = progressVisibility;
        CompactWaveform.Visibility = progressVisibility;
        PillWaveform.Visibility = progressVisibility;
        PillExpandedWaveform.Visibility = progressVisibility;
    }

    private void UpdateResizeHandlesVisibility(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ResizeLeft.Visibility = visibility;
        ResizeRight.Visibility = visibility;
        ResizeTop.Visibility = visibility;
        ResizeBottom.Visibility = visibility;
        ResizeTopLeft.Visibility = visibility;
        ResizeTopRight.Visibility = visibility;
        ResizeBottomLeft.Visibility = visibility;
        ResizeBottomRight.Visibility = visibility;
    }

    private void ApplyOverlayThemeResources()
    {
        var theme = NormalizeTheme(_settings.OverlayTheme);
        var light = theme == "light" || (theme == "system" && IsSystemLightTheme());
        var style = NormalizeStyle(_settings.OverlayStyle);
        var pill = style == "pill";

        var opacity = Math.Clamp(_settings.OverlayBackgroundOpacity, 50, 100) / 100.0;
        var alpha = (byte)Math.Clamp((int)Math.Round(255 * opacity), 80, 255);
        var backgroundBase = light
            ? Color.FromRgb(0xFF, 0xFF, 0xFF)
            : pill
                ? Color.FromRgb(0x06, 0x07, 0x0B)
                : Color.FromRgb(0x17, 0x15, 0x1C);
        var background = Color.FromArgb(alpha, backgroundBase.R, backgroundBase.G, backgroundBase.B);
        var foreground = light ? Color.FromRgb(0x15, 0x16, 0x1C) : Color.FromRgb(0xF6, 0xF5, 0xF8);
        var muted = light ? Color.FromRgb(0x5E, 0x5B, 0x67) : Color.FromRgb(0xB6, 0xB0, 0xBE);
        var soft = light
            ? Color.FromArgb(0x12, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF);
        var border = light
            ? Color.FromArgb((byte)(pill ? 0x1E : 0x2C), 0x00, 0x00, 0x00)
            : Color.FromArgb((byte)(pill ? 0x24 : 0x2C), 0xFF, 0xFF, 0xFF);
        var line = light
            ? Color.FromArgb(0x24, 0x00, 0x00, 0x00)
            : Color.FromArgb(pill ? (byte)0x26 : (byte)0x28, 0xFF, 0xFF, 0xFF);

        var themeAccent = ResolveThemeAccent(light);
        var useCoverAccent = _settings.OverlayAccentFromCover
                             && _player.Background.ProgressAccentBrush is SolidColorBrush;
        var accentColor = useCoverAccent && _player.Background.ProgressAccentBrush is SolidColorBrush cover
            ? cover.Color
            : themeAccent;
        var accentBrush = useCoverAccent && _player.Background.ProgressAccentBrush is Brush coverAccent
            ? coverAccent
            : FrozenSolid(accentColor);
        var accentHover = Blend(accentColor, light ? Colors.Black : Colors.White, 0.16);
        var accentSoft = Color.FromArgb(0x33, accentColor.R, accentColor.G, accentColor.B);
        var onAccent = (0.299 * accentColor.R + 0.587 * accentColor.G + 0.114 * accentColor.B) > 150
            ? Color.FromRgb(0x12, 0x11, 0x16)
            : Colors.White;

        Resources["CardBrush"] = FrozenSolid(background);
        Resources["CardBorderBrush"] = FrozenSolid(border);
        Resources["SoftBrush"] = FrozenSolid(soft);
        Resources["LineBrush"] = FrozenSolid(line);
        Resources["TextBrush"] = FrozenSolid(foreground);
        Resources["MutedBrush"] = FrozenSolid(muted);
        Resources["AccentBrush"] = accentBrush;
        Resources["AccentHoverBrush"] = FrozenSolid(accentHover);
        Resources["AccentSoftBrush"] = FrozenSolid(accentSoft);
        Resources["OnAccentBrush"] = FrozenSolid(onAccent);
        Resources["ContrastBrush"] = FrozenSolid(backgroundBase);

        var radius = Math.Clamp(_settings.OverlayCornerRadius, 8, 28);
        if (pill)
        {
            radius = Math.Max(26, radius);
        }

        Resources["PanelRadius"] = new CornerRadius(radius);
    }

    private static Color ResolveThemeAccent(bool light)
    {
        if (Application.Current?.TryFindResource("AccentBrush") is SolidColorBrush brush)
        {
            return brush.Color;
        }

        return light
            ? Color.FromRgb(0xC6, 0x28, 0x38)
            : Color.FromRgb(0xFF, 0x6B, 0x78);
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Clamp(from.R + (to.R - from.R) * amount, 0, 255),
            (byte)Math.Clamp(from.G + (to.G - from.G) * amount, 0, 255),
            (byte)Math.Clamp(from.B + (to.B - from.B) * amount, 0, 255));
    }

    private static SolidColorBrush FrozenSolid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string NormalizeStyle(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "compact" => "compact",
        "pill" => "pill",
        _ => "normal",
    };

    private static string NormalizeTheme(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "system" => "system",
        _ => "dark",
    };

    // ---------- Настройки оверлея ----------

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenOverlaySettings();
    }

    private void OpenOverlaySettings()
    {
        if (_settingsWindow is { IsLoaded: true, IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _pillCollapseTimer.Stop();
        _pillExpandTimer.Stop();
        _settingsOpen = true;
        var window = new OverlaySettingsWindow(_settings, _music, ApplyOverlaySettings, SaveOverlaySettings);
        PositionSettingsWindow(window);
        _settingsWindow = window;
        window.Closed += (_, _) =>
        {
            _settingsOpen = false;
            if (ReferenceEquals(_settingsWindow, window))
            {
                _settingsWindow = null;
            }

            if (!_closed && _activeStyle == "pill" && _settings.OverlayPillExpandOnHover
                && !PillShell.IsMouseOver)
            {
                StartPillCollapseTimer();
            }
        };
        window.Show();
        window.Activate();
    }

    private void PositionSettingsWindow(Window window)
    {
        var work = SystemParameters.WorkArea;
        var overlayWidth = ActualWidth > 0 ? ActualWidth : Width;
        var overlayHeight = ActualHeight > 0 ? ActualHeight : Height;
        var windowWidth = window.Width;
        var windowHeight = Math.Min(window.Height, window.MaxHeight);
        const double gap = 16;

        double left;
        var top = Math.Max(work.Top + 8, Top - 10);
        if (Left + overlayWidth + gap + windowWidth <= work.Right - 8)
        {
            left = Left + overlayWidth + gap;
        }
        else if (Left - gap - windowWidth >= work.Left + 8)
        {
            left = Left - gap - windowWidth;
        }
        else
        {
            left = work.Left + (work.Width - windowWidth) / 2;
            var below = Top + overlayHeight + gap;
            top = below + windowHeight <= work.Bottom - 8
                ? below
                : Math.Max(work.Top + 8, work.Bottom - 8 - windowHeight);
        }

        left = Math.Clamp(left, work.Left + 8, Math.Max(work.Left + 8, work.Right - 8 - windowWidth));
        top = Math.Clamp(top, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - 8 - windowHeight));
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = Math.Round(left);
        window.Top = Math.Round(top);
    }

    private void SaveOverlaySettings()
    {
        SettingsStore.Save(_settings);
    }

    // ---------- Ширина и анимации окна ----------

    private void ResizeWindowWidth(double targetWidth, bool animate, int milliseconds)
    {
        if (!IsLoaded || !IsVisible)
        {
            BeginAnimation(WidthProperty, null);
            Width = targetWidth;
            return;
        }

        var currentWidth = ActualWidth > 0 ? ActualWidth : Width;
        if (Math.Abs(currentWidth - targetWidth) < 0.5 && Math.Abs(Width - targetWidth) < 0.5)
        {
            return;
        }

        targetWidth = Math.Max(120, targetWidth);
        var work = SystemParameters.WorkArea;
        var center = Left + currentWidth / 2;
        var left = Math.Round(center - targetWidth / 2);
        if (work.Width > targetWidth)
        {
            left = Math.Clamp(left, work.Left, work.Right - targetWidth);
        }

        if (!animate || milliseconds <= 0)
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);
            Width = targetWidth;
            Left = left;
            return;
        }

        AnimateWindowWidth(targetWidth, left, milliseconds);
    }

    private void AnimateWindowWidth(double width, double left, int milliseconds = 220)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var startWidth = ActualWidth > 0 ? ActualWidth : Width;
        var startLeft = Left;
        Width = width;
        Left = left;
        BeginAnimation(
            WidthProperty,
            new DoubleAnimation(startWidth, width, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
        BeginAnimation(
            LeftProperty,
            new DoubleAnimation(startLeft, left, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
    }

    private bool _overlayVolumeDragging;

    private void OverlayVolume_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border border)
        {
            return;
        }

        _overlayVolumeDragging = true;
        border.CaptureMouse();
        SetOverlayVolume(border, e.GetPosition(border));
        e.Handled = true;
    }

    private void OverlayVolume_MouseMove(object sender, MouseEventArgs e)
    {
        if (_overlayVolumeDragging && sender is Border border)
        {
            SetOverlayVolume(border, e.GetPosition(border));
            e.Handled = true;
        }
    }

    private void OverlayVolume_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _overlayVolumeDragging = false;
        if (sender is Border border)
        {
            border.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private void SetOverlayVolume(Border border, Point point)
    {
        if (border.ActualWidth <= 0)
        {
            return;
        }

        _player.Volume = Math.Clamp(point.X / border.ActualWidth, 0, 1) * 100;
    }

    private void Resize_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _activeStyle != "normal"
            || sender is not FrameworkElement { Tag: string edge } handle)
        {
            return;
        }

        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        if (SizeToContent != SizeToContent.Manual)
        {
            SizeToContent = SizeToContent.Manual;
            if (ActualWidth > 0)
            {
                Width = ActualWidth;
            }

            if (ActualHeight > 0)
            {
                Height = ActualHeight;
            }
        }

        _resizing = true;
        _resizeEdge = edge;
        _resizeStartBounds = new Rect(Left, Top, Width, Height);
        _resizeStartCursor = CursorPoint(e.GetPosition(this));
        handle.CaptureMouse();
        e.Handled = true;
    }

    private void Resize_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_resizing || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var cursor = CursorPoint(e.GetPosition(this));
        var dx = cursor.X - _resizeStartCursor.X;
        var dy = cursor.Y - _resizeStartCursor.Y;
        var left = _resizeStartBounds.Left;
        var top = _resizeStartBounds.Top;
        var width = _resizeStartBounds.Width;
        var height = _resizeStartBounds.Height;
        const double minHeight = 150;
        const double minWidth = NormalMinWidth;

        if (_resizeEdge.Contains('L'))
        {
            width -= dx;
            left += dx;
            if (width < minWidth)
            {
                left -= minWidth - width;
                width = minWidth;
            }
        }
        else if (_resizeEdge.Contains('R'))
        {
            width = Math.Max(minWidth, width + dx);
        }

        if (_resizeEdge.Contains('T'))
        {
            height -= dy;
            top += dy;
            if (height < minHeight)
            {
                top -= minHeight - height;
                height = minHeight;
            }
        }
        else if (_resizeEdge.Contains('B'))
        {
            height = Math.Max(minHeight, height + dy);
        }

        Left = Math.Round(left);
        Top = Math.Round(top);
        Width = Math.Round(width);
        Height = Math.Round(height);
        _normalWidth = Width;
        _positionInitialized = true;
        RememberPlacement();
        e.Handled = true;
    }

    private void Resize_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _resizing = false;
        _resizeEdge = string.Empty;
        if (_activeStyle == "normal" && Width >= NormalMinWidth)
        {
            _normalWidth = Width;
        }

        if (sender is FrameworkElement handle)
        {
            handle.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private void Resize_LostCapture(object sender, MouseEventArgs e)
    {
        _resizing = false;
        _resizeEdge = string.Empty;
    }

    private void EnableSpectrum()
    {
        if (_spectrumEnabled)
        {
            return;
        }

        _spectrumEnabled = true;
        _player.EnableSpectrum();
    }

    private void DisableSpectrum()
    {
        if (!_spectrumEnabled)
        {
            return;
        }

        _spectrumEnabled = false;
        _player.DisableSpectrum();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (PlaylistPopup.IsOpen)
        {
            PlaylistPopup.IsOpen = false;
        }
        else
        {
            HideOverlay();
        }

        e.Handled = true;
    }

    private void Hide_Click(object sender, RoutedEventArgs e) => HideOverlay();

    private void Waveform_SeekStart(object sender, MouseButtonEventArgs e) => _player.BeginSeek();

    private void Waveform_SeekEnd(object sender, MouseButtonEventArgs e) => _player.EndSeek();

    private void Waveform_LostMouseCapture(object sender, MouseEventArgs e) => _player.EndSeek();

    private void Playlist_Click(object sender, RoutedEventArgs e)
    {
        _ = _player.Owner.AddToPlaylistAsync(_player.Current);
    }

    private void Artist_Click(object sender, RoutedEventArgs e)
    {
        if (_player.Current is { } track)
        {
            _player.Owner.OpenArtistCommand.Execute(track);
        }

        HideOverlay();
        e.Handled = true;
    }

    private void PlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VkPlaylist playlist })
        {
            _ = _player.AddToPlaylistAsync(playlist);
        }

        PlaylistPopup.IsOpen = false;
        e.Handled = true;
    }
}
