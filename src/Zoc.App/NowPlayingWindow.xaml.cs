using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Zoc.App.Controls;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class NowPlayingWindow : Window
{
    private readonly MusicPlayerViewModel _player;
    private bool _dragging;
    private int _dragMoveCounter;
    private bool _maximizedByButton;
    private bool _convertingMaximize;
    private Rect _restoreBoundsForMax;
    private Point _dragOffset;
    private Rect _normalBounds;
    private double _vinylAngle;
    private double _vinylVelocity;
    private long _vinylLastTicks;
    private bool _vinylRendering;
    private bool _spectrumActive;
    private bool _queueClosing;
    private bool _volumeDragging;
    private double _volumeDragStartY;
    private double _volumeDragStartValue;
    private readonly System.Windows.Threading.DispatcherTimer _lyricsRecenterTimer;
    private System.Windows.Threading.DispatcherTimer? _lyricsScrollTimer;
    private double _lyricsScrollStart;
    private double _lyricsScrollTarget;
    private double _wheelAccumulator;
    private long _lyricsScrollStarted;
    private bool _videoActive;
    private bool _videoInitialized;
    private bool _closing;
    private bool _videoSyncing;
    private string _videoQuality = "hd720";
    private double _videoSyncOffsetSeconds;
    private string? _videoId;
    private string? _videoTrackKey;
    private int _videoGeneration;
    private ulong _videoNavigationId;
    private CoreWebView2? _videoCore;
    private CoreWebView2CreationProperties? _videoCreationProperties;
    private readonly DispatcherTimer _brightnessCloseTimer;
    private readonly DispatcherTimer _videoSyncTimer;
    private readonly DispatcherTimer _videoStatusTimer;
    private CancellationTokenSource? _videoSearchCts;
    private CancellationTokenSource? _videoPrefetchCts;
    private bool _focusMode;
    private bool _chromeShown = true;
    private bool _videoBusy;
    private bool _videoSurfaceVisible;
    private bool _videoPageReady;
    private bool _videoUseWww;
    private int _videoRetryCount;
    private int _videoProcessFailures;
    private bool _videoRestarting;
    private DispatcherTimer? _videoBusyTimer;

    public NowPlayingWindow(MusicPlayerViewModel player)
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            UpdatePlayerScale();
            UpdateQueueShiftImmediate();
            SyncOwnerToWindow();
            if (_focusMode && FocusLyricsLayer.Visibility == Visibility.Visible)
            {
                Dispatcher.BeginInvoke(
                    new Action(UpdateFocusLyricsLayout),
                    DispatcherPriority.Render);
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            UpdateVinylRendering();
            UpdateLiveBackgroundState();
        };
        _player = player;
        DataContext = player;
        VideoBackground.DefaultBackgroundColor = System.Drawing.Color.Black;
        var videoDataFolder = Path.Combine(AppPaths.DataDir, "cache", "webview2");
        try
        {
            Directory.CreateDirectory(videoDataFolder);
            _videoCreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = videoDataFolder,
            };
            VideoBackground.CreationProperties = _videoCreationProperties;
        }
        catch (Exception)
        {
            // Если папка недоступна, WebView2 выберет стандартную.
        }
        _videoQuality = NormalizeVideoQuality(player.Owner.Settings.NowPlayingVideoQuality);
        _brightnessCloseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(260),
        };
        _brightnessCloseTimer.Tick += (_, _) =>
        {
            _brightnessCloseTimer.Stop();
            if (BrightnessButton.IsMouseOver
                || (BrightnessPopup.Child is UIElement child && child.IsMouseOver))
            {
                return;
            }

            BrightnessPopup.IsOpen = false;
        };
        _videoSyncTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _videoSyncTimer.Tick += (_, _) => _ = SyncVideoPositionAsync();
        _videoStatusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4),
        };
        _videoStatusTimer.Tick += (_, _) =>
        {
            _videoStatusTimer.Stop();
            VideoStatusHost.Visibility = Visibility.Collapsed;
        };
        _videoBusyTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(40),
        };
        _videoBusyTimer.Tick += (_, _) =>
        {
            _videoBusyTimer.Stop();
            if (_videoActive && !_videoPageReady)
            {
                SuspendVideoPlayback();
                return;
            }

            if (_videoBusy)
            {
                StopVideoBusy();
            }
        };
        UpdateVideoQualityChecks();
        _player.PropertyChanged += Player_PropertyChanged;
        _player.Background.PropertyChanged += Background_PropertyChanged;
        _player.LyricsReset += OnLyricsReset;
        Closed += (_, _) =>
        {
            _closing = true;
            _videoActive = false;
            _videoInitialized = false;
            _player.PropertyChanged -= Player_PropertyChanged;
            _player.Background.PropertyChanged -= Background_PropertyChanged;
            StopVinylRendering();
            _brightnessCloseTimer.Stop();
            _videoSyncTimer.Stop();
            _videoStatusTimer.Stop();
            _videoBusyTimer?.Stop();
            _videoSearchCts?.Cancel();
            _videoSearchCts?.Dispose();
            _videoSearchCts = null;
            _videoPrefetchCts?.Cancel();
            _videoPrefetchCts?.Dispose();
            _videoPrefetchCts = null;
            _player.Background.FlushPendingSave();
            try
            {
                VideoBackground.Dispose();
            }
            catch (Exception)
            {
                // Окно уже закрывается.
            }
        };
        BuildLyricsFontMenu();
        _lyricsRecenterTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _lyricsRecenterTimer.Tick += (_, _) =>
        {
            _lyricsRecenterTimer.Stop();
            if (_player.LyricsLines.FirstOrDefault(line => line.IsCurrent) is { } active)
            {
                CenterLyricLine(active);
            }
        };
        _player.LyricLineChanged += OnLyricLineChanged;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized && !_convertingMaximize)
            {
                _convertingMaximize = true;
                try
                {
                    _restoreBoundsForMax = RestoreBounds;
                    var work = WindowBoundsService.GetWorkArea(this);
                    WindowState = WindowState.Normal;
                    Left = work.Left;
                    Top = work.Top;
                    Width = work.Width;
                    Height = work.Height;
                    _maximizedByButton = true;
                }
                finally
                {
                    _convertingMaximize = false;
                }
            }

            UpdateMaximizeGlyph();
            UpdateSpectrumState();
        };
        Deactivated += (_, _) =>
        {
            Keyboard.ClearFocus();
            _brightnessCloseTimer.Stop();
            BrightnessPopup.IsOpen = false;
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
        };
        Activated += (_, _) =>
        {
            Keyboard.ClearFocus();
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
        };
        StateChanged += (_, _) =>
        {
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
        };
        CopyAccentResources();
        UpdateFocusIcon();
        ThemeService.ThemeChanged += OnThemeChanged;

        Closed += (_, _) =>
        {
            ThemeService.ThemeChanged -= OnThemeChanged;
            _player.LyricLineChanged -= OnLyricLineChanged;
            _player.LyricsReset -= OnLyricsReset;
            _player.CancelLyricsSearch();
            _lyricsRecenterTimer.Stop();
            _lyricsScrollTimer?.Stop();
            _lyricsScrollTimer = null;
            CompositionTarget.Rendering -= OnVinylRendering;
            _vinylRendering = false;
            if (_spectrumActive)
            {
                _spectrumActive = false;
                _player.DisableSpectrum();
            }
        };
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(CopyAccentResources));
    }

    private void CopyAccentResources()
    {
        foreach (var key in new[]
                 {
                     "AccentBrush", "AccentHoverBrush", "AccentSoftBrush",
                     "AccentDarkBrush", "OnAccentBrush", "DangerBrush",
                     "SuccessBrush", "WarningBrush",
                 })
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
            {
                Resources[key] = brush;
            }
        }

        if (Application.Current?.TryFindResource("AccentBrush") is SolidColorBrush accent)
        {
            var soft = new SolidColorBrush(Color.FromArgb(
                0x55,
                accent.Color.R,
                accent.Color.G,
                accent.Color.B));
            soft.Freeze();
            Resources["AccentSoftBrush"] = soft;
        }

        foreach (var key in new[] { "PlayerButtonRadius", "PlayerPlayRadius" })
        {
            if (Application.Current?.TryFindResource(key) is CornerRadius radius)
            {
                Resources[key] = radius;
            }
        }

        if (_videoActive)
        {
            VideoGlyph.Foreground = TryFindResource("AccentBrush") as Brush
                                    ?? VideoGlyph.Foreground;
        }
    }

    private void FocusMode_Click(object sender, RoutedEventArgs e)
    {
        if (_focusMode)
        {
            ExitFocusMode();
            return;
        }

        EnterFocusMode();
    }

    private void EnterFocusMode()
    {
        _focusMode = true;
        _chromeShown = false;
        BrightnessPopup.IsOpen = false;
        if (QueuePanel.Visibility == Visibility.Visible)
        {
            ToggleQueuePanel();
        }

        PlayerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        _videoStatusTimer.Stop();
        VideoStatusHost.Visibility = Visibility.Collapsed;
        VolumeOverlay.Opacity = 0;
        if (Keyboard.FocusedElement is DependencyObject focused
            && !IsDescendantOf(focused, TopChrome))
        {
            Keyboard.ClearFocus();
        }

        UpdateFocusIcon();
        AnimateChromeOpacity(0, animate: true);
        UpdateFocusLyricsVisibility();
        UpdateVinylRendering();
        UpdateSpectrumState();
    }

    private void ExitFocusMode()
    {
        if (!_focusMode)
        {
            return;
        }

        _focusMode = false;
        _chromeShown = true;
        BrightnessPopup.IsOpen = false;
        PlayerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        UpdateFocusIcon();
        AnimateChromeOpacity(1, animate: true);
        UpdateFocusLyricsVisibility();
        UpdateVinylRendering();
        UpdateSpectrumState();
    }

    private void UpdateFocusIcon()
    {
        CoverEyeHideIcon.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
        CoverEyeShowIcon.Visibility = _focusMode ? Visibility.Visible : Visibility.Collapsed;
        CoverToggleButton.ToolTip = _focusMode ? "Показать интерфейс" : "Скрыть интерфейс";
        AutomationProperties.SetName(
            CoverToggleButton,
            _focusMode ? "Показать интерфейс" : "Скрыть интерфейс");
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            node = node is Visual visual ? VisualTreeHelper.GetParent(visual) : null;
        }

        return false;
    }

    private double FocusLyricsHalfHeight()
    {
        var height = FocusLyricsLayer.ActualHeight > 0
            ? Math.Max(0, FocusLyricsLayer.ActualHeight - 60)
            : Math.Max(0, ActualHeight - 60);
        return Math.Max(0, height / 2);
    }

    private void UpdateFocusLyricsLayout()
    {
        if (FocusLyricsScroll is null || FocusLyricsList is null)
        {
            return;
        }

        FocusLyricsScroll.UpdateLayout();
        var half = FocusLyricsHalfHeight();
        FocusLyricsList.Margin = new Thickness(0, half, 0, half);
        FocusLyricsScroll.UpdateLayout();
        if ((_player.LyricsLines.FirstOrDefault(line => line.IsCurrent)
             ?? _player.LyricsLines.FirstOrDefault()) is { } current)
        {
            CenterLyricLine(current, animate: false);
        }
    }

    private void UpdateFocusLyricsVisibility()
    {
        var show = _focusMode && _player.IsLyricsVisible;
        if (!show)
        {
            FocusLyricsLayer.BeginAnimation(OpacityProperty, null);
            FocusLyricsLayer.Opacity = 0;
            FocusLyricsLayer.Visibility = Visibility.Collapsed;
            LyricsLayer.IsHitTestVisible = true;
            LyricsLayer.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation
                {
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(220),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
            if (_player.LyricsLines.FirstOrDefault(line => line.IsCurrent) is { } normal)
            {
                Dispatcher.BeginInvoke(
                    new Action(() => CenterLyricLine(normal, animate: false)),
                    DispatcherPriority.Loaded);
            }

            return;
        }

        FocusLyricsLayer.Visibility = Visibility.Visible;
        FocusLyricsLayer.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(340),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        LyricsLayer.BeginAnimation(OpacityProperty, null);
        LyricsLayer.Opacity = 0;
        LyricsLayer.IsHitTestVisible = false;
        var firstLine = _player.LyricsLines.FirstOrDefault(line => line.IsCurrent)
                        ?? _player.LyricsLines.FirstOrDefault();
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                UpdateFocusLyricsLayout();
                if (firstLine is not null)
                {
                    CenterLyricLine(firstLine, animate: true);
                }
            }),
            DispatcherPriority.Loaded);
    }

    private void AnimateChromeOpacity(double target, bool animate)
    {
        var duration = animate ? TimeSpan.FromMilliseconds(320) : TimeSpan.Zero;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        foreach (var element in ChromeElements())
        {
            if (!ReferenceEquals(element, VideoChromeMask))
            {
                element.IsHitTestVisible = target > 0.5;
                element.IsEnabled = target > 0.5;
            }

            if (!animate)
            {
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = target;
                continue;
            }

            var from = element.Opacity;
            element.BeginAnimation(OpacityProperty, new DoubleAnimation
            {
                From = from,
                To = target,
                Duration = duration,
                EasingFunction = easing,
                FillBehavior = FillBehavior.HoldEnd,
            });
        }
    }

    private IEnumerable<UIElement> ChromeElements()
    {
        yield return PlayerHeader;
        yield return CoverSurface;
        yield return TrackInfoRow;
        yield return ProgressRow;
        yield return TransportRow;
        yield return SpeedRow;
        yield return VideoChromeMask;
    }

    public Rect NormalBounds
    {
        get => _normalBounds;
        set => _normalBounds = value.Width >= 400 && value.Height >= 300
            ? value
            : new Rect(0, 0, 1200, 800);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (_maximizedByButton || WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            if (_maximizedByButton && _restoreBoundsForMax.Width >= 400)
            {
                Left = _restoreBoundsForMax.Left;
                Top = _restoreBoundsForMax.Top;
                Width = _restoreBoundsForMax.Width;
                Height = _restoreBoundsForMax.Height;
            }

            _maximizedByButton = false;
        }
        else
        {
            _restoreBoundsForMax = new Rect(Left, Top, Width, Height);
            var work = WindowBoundsService.GetWorkArea(this);
            WindowState = WindowState.Normal;
            Left = work.Left;
            Top = work.Top;
            Width = work.Width;
            Height = work.Height;
            _maximizedByButton = true;
        }

        UpdateMaximizeGlyph();
    }

    private void UpdateMaximizeGlyph()
    {
        if (MaximizeGlyph is not null)
        {
            MaximizeGlyph.Text = WindowState == WindowState.Maximized || _maximizedByButton
                ? "\uE923"
                : "\uE922";
        }
    }

    private void OnLyricsReset()
    {
        _lyricsScrollTimer?.Stop();
        _lyricsScrollTimer = null;
        _wheelAccumulator = 0;
        _lyricsRecenterTimer.Stop();
        if (LyricsScroll is not null)
        {
            AnimateLyricsScroll(LyricsScroll, 0, 220);
        }

        if (FocusLyricsScroll is not null)
        {
            FocusLyricsScroll.ScrollToVerticalOffset(0);
            if (_focusMode && FocusLyricsLayer.Visibility == Visibility.Visible)
            {
                Dispatcher.BeginInvoke(
                    new Action(UpdateFocusLyricsLayout),
                    DispatcherPriority.Loaded);
            }
        }
    }

    private void OnLyricLineChanged(LyricsLine line)
    {
        var focusVisible = _focusMode && FocusLyricsLayer.Visibility == Visibility.Visible;
        if (LyricsList is null || (_lyricsRecenterTimer.IsEnabled && !focusVisible))
        {
            return;
        }

        // Ждём завершения раскладки: после смены текущей строки её высота
        // меняется, поэтому центрировать нужно по фактическому контейнеру.
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (!_lyricsRecenterTimer.IsEnabled)
                {
                    CenterLyricLine(line);
                }
            }),
            DispatcherPriority.Render);
    }

    private void LyricsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        _lyricsScrollTimer?.Stop();
        _lyricsScrollTimer = null;
        _lyricsRecenterTimer.Stop();
        _lyricsRecenterTimer.Start();

        // Один «щелчок» классического колеса — ровно две строки.
        // Тачпады присылают маленькие delta: накапливаем их.
        _wheelAccumulator += e.Delta;
        if (Math.Abs(_wheelAccumulator) < 120)
        {
            e.Handled = true;
            return;
        }

        var notches = (int)(_wheelAccumulator / 120);
        _wheelAccumulator -= notches * 120;
        var lineHeight = _player.LyricsLineHeight;
        var step = Math.Max(36, lineHeight * 2 * Math.Abs(notches));
        var viewer = LyricsScroll;
        var baseOffset = _lyricsScrollTimer is not null
            ? _lyricsScrollTarget
            : viewer.VerticalOffset;
        var target = Math.Clamp(
            baseOffset + (notches > 0 ? -step : step),
            0,
            viewer.ScrollableHeight);
        AnimateLyricsScroll(viewer, target, 180);
        e.Handled = true;
    }

    private void LyricsScroll_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            // Клик по строке перематывает трек — сразу даём караоке
            // отцентрировать новую текущую строку, без 2-секундной паузы.
            return;
        }

        _lyricsScrollTimer?.Stop();
        _lyricsScrollTimer = null;
        _lyricsRecenterTimer.Stop();
        _lyricsRecenterTimer.Start();
    }

    private void CenterLyricLine(LyricsLine line, bool animate = true)
    {
        var useFocus = _focusMode && FocusLyricsLayer.Visibility == Visibility.Visible;
        var viewer = useFocus ? FocusLyricsScroll : LyricsScroll;
        var list = useFocus ? FocusLyricsList : LyricsList;
        if (viewer is null || list is null)
        {
            return;
        }

        if (useFocus)
        {
            FocusLyricsScroll.UpdateLayout();
            var half = FocusLyricsHalfHeight();
            if (Math.Abs(FocusLyricsList.Margin.Top - half) > 0.5)
            {
                FocusLyricsList.Margin = new Thickness(0, half, 0, half);
                FocusLyricsScroll.UpdateLayout();
            }
        }

        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(line) is not FrameworkElement container
            || container.ActualHeight <= 0)
        {
            return;
        }

        Point point;
        try
        {
            point = container.TransformToAncestor(viewer).Transform(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var target = viewer.VerticalOffset
                     + point.Y
                     - (viewer.ViewportHeight - container.ActualHeight) / 2;
        var clamped = Math.Clamp(target, 0, viewer.ScrollableHeight);
        if (animate)
        {
            AnimateLyricsScroll(viewer, clamped);
        }
        else
        {
            viewer.ScrollToVerticalOffset(clamped);
        }
    }

    private void AnimateLyricsScroll(ScrollViewer viewer, double target, double durationMs = 260)
    {
        _lyricsScrollTimer?.Stop();
        _lyricsScrollStart = viewer.VerticalOffset;
        _lyricsScrollTarget = target;
        _lyricsScrollStarted = Environment.TickCount64;
        _lyricsScrollTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _lyricsScrollTimer.Tick += (_, _) =>
        {
            var elapsed = Environment.TickCount64 - _lyricsScrollStarted;
            var t = Math.Clamp(elapsed / Math.Max(1, durationMs), 0, 1);
            var eased = t < 0.5
                ? 4 * t * t * t
                : 1 - Math.Pow(-2 * t + 2, 3) / 2;
            viewer.ScrollToVerticalOffset(
                _lyricsScrollStart + (_lyricsScrollTarget - _lyricsScrollStart) * eased);
            if (t >= 1)
            {
                _lyricsScrollTimer?.Stop();
                _lyricsScrollTimer = null;
            }
        };
        _lyricsScrollTimer.Start();
    }

    private void LyricsFontSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string value }
            && double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var size))
        {
            _player.LyricsFontSize = size;
            RecenterCurrentLyric();
        }
    }

    private void LyricsOffset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string value }
            && double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var offset))
        {
            _player.LyricsOffsetSeconds = offset;
            _player.RefreshLyricsHighlight();
            RecenterCurrentLyric();
        }
    }

    private void LyricsLineSpacing_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string value }
            && double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var spacing))
        {
            _player.LyricsLineSpacing = spacing;
            RecenterCurrentLyric();
        }
    }

    private void BuildLyricsFontMenu()
    {
        if (LyricsContextMenu is null || LyricsFontsHeader is null)
        {
            return;
        }

        var index = LyricsContextMenu.Items.IndexOf(LyricsFontsHeader) + 1;
        foreach (var option in _player.LyricsFontOptions)
        {
            var item = new MenuItem
            {
                Header = option.Display,
                Tag = option.Family,
                FontFamily = option.Family,
            };
            item.Click += LyricsFont_Click;
            LyricsContextMenu.Items.Insert(index++, item);
        }
    }

    private void LyricsFont_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item)
        {
            return;
        }

        if (item.Tag is FontFamily family)
        {
            _player.LyricsFontFamily = family;
            RecenterCurrentLyric();
        }
        else if (item.Tag is string value && !string.IsNullOrWhiteSpace(value))
        {
            _player.LyricsFontFamily = new FontFamily(value);
            RecenterCurrentLyric();
        }
    }

    private void RecenterCurrentLyric(bool animate = true)
    {
        if (_player.LyricsLines.FirstOrDefault(line => line.IsCurrent) is not { } current)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            new Action(() => CenterLyricLine(current, animate)),
            DispatcherPriority.Render);
    }

    private void LyricsLayer_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
        {
            return;
        }

        if (_focusMode)
        {
            LyricsLayer.BeginAnimation(OpacityProperty, null);
            LyricsLayer.Opacity = 0;
            return;
        }

        LyricsLayer.Opacity = 0;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        LyricsLayer.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = ease,
            });
        LyricsLayer.RenderTransform = new TranslateTransform(0, 12);
        ((TranslateTransform)LyricsLayer.RenderTransform).BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = ease,
            });

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (_player.LyricsLines.FirstOrDefault(line => line.IsCurrent) is { } current)
                {
                    CenterLyricLine(current);
                }
            }),
            DispatcherPriority.Render);
    }

    private void UpdateSpectrumState()
    {
        var shouldRun = IsLoaded
                        && WindowState != WindowState.Minimized
                        && _chromeShown;
        if (shouldRun && !_spectrumActive)
        {
            _spectrumActive = true;
            _player.EnableSpectrum();
        }
        else if (!shouldRun && _spectrumActive)
        {
            _spectrumActive = false;
            _player.DisableSpectrum();
        }
    }

    private void Artist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ArtistLink link })
        {
            _player.Owner.OpenArtistCommand.Execute(link);
            Close();
        }

        e.Handled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void VideoButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ToggleYouTubeVideoAsync();
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
        }
    }

    private async void PrefetchYouTubeVideo()
    {
        if (_player.Current is null)
        {
            return;
        }

        _videoPrefetchCts?.Cancel();
        _videoPrefetchCts?.Dispose();
        _videoPrefetchCts = new CancellationTokenSource();
        var token = _videoPrefetchCts.Token;
        try
        {
            // Текущий трек ищется при включении видео; заранее греем следующий.
            await PrefetchNextYouTubeVideoAsync(token).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Кэш просто останется пустым до нажатия кнопки видео.
        }
    }

    private async Task PrefetchNextYouTubeVideoAsync(CancellationToken token)
    {
        var current = _player.Current;
        if (current is null)
        {
            return;
        }

        try
        {
            // Очередь обновляется чуть позже Current; ждём, пока в ней появится текущий трек.
            VkAudioTrack? next = null;
            for (var attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(attempt == 0 ? 350 : 250, token).ConfigureAwait(true);
                var queue = _player.Queue;
                var index = -1;
                for (var i = 0; i < queue.Count; i++)
                {
                    if (string.Equals(queue[i].Key, current.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    continue;
                }

                next = index + 1 < queue.Count ? queue[index + 1] : null;
                break;
            }

            if (next is null
                || string.Equals(next.Key, current.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await YouTubeVideoService.FindAsync(
                next.DisplayArtist,
                next.DisplayTitle,
                next.Duration,
                token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Предзагрузка отменена сменой трека.
        }
        catch (Exception)
        {
            // Следующий трек предзагрузится позже.
        }
    }

    private async Task ToggleYouTubeVideoAsync()
    {
        if (_closing)
        {
            return;
        }

        if (_videoActive)
        {
            DisableVideo(discardPage: false);
            return;
        }
        if (_player.Current is null)
        {
            return;
        }

        _videoActive = true;
        _videoRetryCount = 0;
        _videoProcessFailures = 0;
        PrefetchYouTubeVideo();
        VideoChromeMask.Visibility = Visibility.Visible;
        VideoGlyph.Foreground = TryFindResource("AccentBrush") as Brush ?? VideoGlyph.Foreground;
        StartVideoBusy();
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
        if (_player.Current is { } activeTrack
            && _videoId is { Length: 11 }
            && _videoInitialized
            && _videoCore is not null
            && _videoPageReady
            && string.Equals(_videoTrackKey, activeTrack.Key, StringComparison.OrdinalIgnoreCase))
        {
            var reusable = await ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');"
                + "return (v&&v.readyState>=2&&v.videoWidth>0)?1:0;})()")
                .ConfigureAwait(true);
            if (reusable?.Trim().Trim('"') != "1")
            {
                InvalidateCurrentVideo();
                SuspendVideoPlayback();
                _ = LoadYouTubeVideoAsync();
                return;
            }

            PrepareVideoSurfaceForLoad();
            await ApplyVideoQualityAsync().ConfigureAwait(true);
            await SeekVideoAsync(VideoTargetSeconds(), _player.IsPlaying).ConfigureAwait(true);
            await HideYouTubeChromeAsync().ConfigureAwait(true);
            StopVideoBusy();
            ShowVideoSurface(animate: false);
            _videoSyncTimer.Start();
            _ = CheckYouTubeErrorAsync();
            return;
        }

        PrepareVideoSurfaceForLoad();
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!await EnsureVideoInitializedAsync())
        {
            SuspendVideoPlayback();
            return;
        }

        if (_closing)
        {
            DisableVideo();
            return;
        }

        if (!_videoActive)
        {
            _videoSyncTimer.Stop();
            return;
        }

        _videoSyncTimer.Start();
        await LoadYouTubeVideoAsync();
    }

    private async Task<bool> EnsureVideoInitializedAsync()
    {
        if (_videoInitialized && VideoBackground.CoreWebView2 is not null)
        {
            return true;
        }

        try
        {
            if (VideoBackground.CoreWebView2 is null)
            {
                await VideoBackground
                    .EnsureCoreWebView2Async()
                    .ConfigureAwait(true);
            }

            var core = VideoBackground.CoreWebView2
                       ?? throw new InvalidOperationException("WebView2 не инициализировался.");
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            try
            {
                foreach (var domain in new[] { ".youtube.com", ".youtube-nocookie.com" })
                {
                    var cookie = core.CookieManager.CreateCookie(
                        "CONSENT",
                        "YES+cb",
                        domain,
                        "/");
                    cookie.IsSecure = true;
                    core.CookieManager.AddOrUpdateCookie(cookie);
                }
            }
            catch (Exception)
            {
                // Cookie API может быть недоступен до создания профиля.
            }
            if (!ReferenceEquals(core, _videoCore))
            {
                _videoCore = core;
                core.NavigationStarting += Video_NavigationStarting;
                core.NavigationCompleted += Video_NavigationCompleted;
                core.ProcessFailed += Video_ProcessFailed;
                core.AddWebResourceRequestedFilter(
                    "https://www.youtube.com/*",
                    CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter(
                    "https://www.youtube-nocookie.com/*",
                    CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += Video_WebResourceRequested;
                try
                {
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(VideoDocumentCssScript)
                        .ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Без предварительного CSS интерфейс всё равно скроется после загрузки.
                }
            }

            VideoBackground.DefaultBackgroundColor = System.Drawing.Color.Black;
            _videoInitialized = true;
            return true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowVideoStatus("Для видео нужен Microsoft Edge WebView2 Runtime. Установите его и повторите.");
            DisableVideo(keepStatus: true);
            return false;
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
            return false;
        }
    }

    private async Task LoadYouTubeVideoAsync()
    {
        if (!_videoActive || _closing || _player.Current is not { } current)
        {
            return;
        }

        if (!_videoInitialized && !await EnsureVideoInitializedAsync())
        {
            return;
        }

        if (!_videoActive || _closing)
        {
            return;
        }

        var generation = ++_videoGeneration;
        _videoPageReady = false;
        _videoUseWww = false;
        _videoSearchCts?.Cancel();
        _videoSearchCts?.Dispose();
        _videoSearchCts = new CancellationTokenSource();
        var token = _videoSearchCts.Token;
        _videoSyncTimer.Stop();
        if (!string.Equals(_videoTrackKey, current.Key, StringComparison.OrdinalIgnoreCase))
        {
            // Держим WebView видимым с нулевой прозрачностью: страница грузится,
            // а пользователь видит текущий фон, а не чёрный прямоугольник.
            PrepareVideoSurfaceForLoad();
            _ = ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');if(v){v.pause();}})()");
        }

        StartVideoBusy();
        YouTubeVideo? video;
        try
        {
            video = await YouTubeVideoService.FindAsync(
                current.DisplayArtist,
                current.DisplayTitle,
                current.Duration,
                token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
            return;
        }

        if (!_videoActive || _closing || generation != _videoGeneration || token.IsCancellationRequested)
        {
            return;
        }

        if (video is null)
        {
            SuspendVideoPlayback();
            return;
        }

        _videoId = video.VideoId;
        _videoTrackKey = current.Key;
        var trackDuration = _player.DurationSeconds > 0
            ? (int)Math.Round(_player.DurationSeconds)
            : current.Duration;
        _videoSyncOffsetSeconds = ComputeVideoSyncOffset(
            video.DurationSeconds,
            trackDuration);
        var start = Math.Max(0, (int)Math.Floor(VideoTargetSeconds()));
        if (video.DurationSeconds > 0 && start >= video.DurationSeconds)
        {
            start = _videoSyncOffsetSeconds > 0
                ? Math.Max(0, video.DurationSeconds - 1)
                : start % video.DurationSeconds;
        }

        NavigateVideo(video.VideoId, start);
    }

    private void NavigateVideo(string videoId, int startSeconds)
    {
        if (!_videoInitialized || VideoBackground.CoreWebView2 is null)
        {
            return;
        }

        var origin = _videoUseWww
            ? "https://www.youtube.com"
            : "https://www.youtube-nocookie.com";
        var url = origin + "/embed/"
                  + videoId
                  + "?autoplay=1&mute=1&controls=0&rel=0&modestbranding=1"
                  + "&playsinline=1&iv_load_policy=3&fs=0&disablekb=1&enablejsapi=1"
                  + "&origin=" + Uri.EscapeDataString(origin)
                  + "&widget_referrer=https%3A%2F%2Fwww.youtube.com"
                  + "&start=" + Math.Max(0, startSeconds).ToString(
                      System.Globalization.CultureInfo.InvariantCulture)
                  + "&vq=" + _videoQuality;
        _videoPageReady = false;
        _videoNavigationId = 0;
        try
        {
            VideoBackground.CoreWebView2.Navigate(url);
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
        }
    }

    private void Video_NavigationStarting(
        object? sender,
        CoreWebView2NavigationStartingEventArgs e)
    {
        if (!_videoActive || _closing)
        {
            return;
        }

        // NavigationStarting для WebView2 — это верхнеуровневая навигация.
        // Запоминаем любой переход, включая редиректы, чтобы не потерять
        // завершение загрузки встроенного плеера.
        _videoNavigationId = e.NavigationId;
    }

    private void Video_WebResourceRequested(
        object? sender,
        CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var host = new Uri(e.Request.Uri).Host;
            var origin = host.Contains("nocookie", StringComparison.OrdinalIgnoreCase)
                ? "https://www.youtube-nocookie.com"
                : "https://www.youtube.com";
            e.Request.Headers.SetHeader("Referer", origin + "/");
        }
        catch (Exception)
        {
            // Заголовки может менять только сам запрос.
        }
    }

    private async void Video_NavigationCompleted(
        object? sender,
        CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!_videoActive || _closing || _videoId is null
            || _videoNavigationId == 0
            || e.NavigationId != _videoNavigationId)
        {
            return;
        }

        var source = VideoBackground.Source?.ToString() ?? string.Empty;
        if (string.IsNullOrEmpty(source)
            || source.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
            || (!source.Contains(_videoId, StringComparison.OrdinalIgnoreCase)
                && !source.Contains("youtube", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var generation = _videoGeneration;
        var trackKey = _videoTrackKey;
        if (!e.IsSuccess)
        {
            InvalidateCurrentVideo();
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }

        // Ждём не просто <video>, а готовый к показу кадр.
        var becameReady = false;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var ready = await ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');"
                + "return (v&&v.readyState>=2&&v.videoWidth>0)?1:0;})()")
                .ConfigureAwait(true);
            if (ready?.Trim().Trim('"') == "1")
            {
                becameReady = true;
                break;
            }

            await Task.Delay(200).ConfigureAwait(true);
        }

        if (VideoContextChanged(generation, trackKey))
        {
            return;
        }

        if (!becameReady)
        {
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }

        var hasVideo = await ExecuteVideoScriptAsync(
            "(function(){return document.querySelector('video')?1:0;})()")
            .ConfigureAwait(true);
        if (hasVideo?.Trim().Trim('"') != "1")
        {
            InvalidateCurrentVideo();
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }

        await ApplyVideoQualityAsync().ConfigureAwait(true);
        await SeekVideoAsync(VideoTargetSeconds(), _player.IsPlaying).ConfigureAwait(true);
        await HideYouTubeChromeAsync().ConfigureAwait(true);

        if (VideoContextChanged(generation, trackKey))
        {
            return;
        }

        StopVideoBusy();
        _videoPageReady = true;
        _videoProcessFailures = 0;
        ShowVideoSurface(animate: true);
        VideoStatusHost.Visibility = Visibility.Collapsed;
        _videoStatusTimer.Stop();
        _videoSyncTimer.Start();

        _ = CheckYouTubeErrorAsync();
    }

    private bool VideoContextChanged(int generation, string? trackKey) =>
        !_videoActive
        || _closing
        || generation != _videoGeneration
        || !string.Equals(trackKey, _videoTrackKey, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(trackKey, _player.Current?.Key, StringComparison.OrdinalIgnoreCase);

    private async Task CheckYouTubeErrorAsync()
    {
        var generation = _videoGeneration;
        var trackKey = _videoTrackKey;
        var track = _player.Current;
        foreach (var delayMs in new[] { 3000, 7000 })
        {
            await Task.Delay(delayMs).ConfigureAwait(true);
            if (!_videoActive
                || _closing
                || _videoId is null
                || track is null
                || generation != _videoGeneration
                || !string.Equals(trackKey, _videoTrackKey, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(track.Key, _player.Current?.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var error = await ExecuteVideoScriptAsync(
                "(function(){try{var p=document.getElementById('movie_player');"
                + "var d=p&&p.getVideoData?p.getVideoData():null;"
                + "return ((d&&d.isPlayable===false)"
                + "||document.querySelector('.player-unavailable,.ytp-error,"
                + "'[class*=\"interstitialViewModelError\"]'))?1:0;"
                + "}catch(e){return 0;}})()")
                .ConfigureAwait(true);
            if (!_videoActive
                || generation != _videoGeneration
                || _videoId is null
                || !string.Equals(error?.Trim().Trim('"'), "1", StringComparison.Ordinal))
            {
                continue;
            }

            if (!_videoUseWww)
            {
                // Ошибка 153 часто зависит от домена встраивания: пробуем www.youtube.com.
                _videoUseWww = true;
                HideVideoSurface();
                StartVideoBusy();
                NavigateVideo(
                    _videoId,
                    Math.Max(0, (int)Math.Floor(VideoTargetSeconds())));
                return;
            }

            var failedId = _videoId;
            YouTubeVideoService.Invalidate(
                track.DisplayArtist,
                track.DisplayTitle,
                failedId);
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }
    }

    private void Video_ProcessFailed(
        object? sender,
        CoreWebView2ProcessFailedEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _videoInitialized = false;
        SuspendVideoPlayback();
        if (_videoCore is { } core)
        {
            try
            {
                core.NavigationStarting -= Video_NavigationStarting;
                core.NavigationCompleted -= Video_NavigationCompleted;
                core.ProcessFailed -= Video_ProcessFailed;
                core.WebResourceRequested -= Video_WebResourceRequested;
            }
            catch (Exception)
            {
                // Ядро уже могло быть уничтожено.
            }

            _videoCore = null;
        }

        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            RecreateVideoControl();
        }

        if (!_videoActive || _videoRestarting)
        {
            return;
        }

        _videoProcessFailures++;
        if (_videoProcessFailures > 2)
        {
            SuspendVideoPlayback();
            return;
        }

        _videoRestarting = true;
        _ = RestartVideoAsync();
    }

    private void RecreateVideoControl()
    {
        try
        {
            VideoBackground.Dispose();
        }
        catch (Exception)
        {
            // Старый контрол мог уже быть уничтожен.
        }

        VideoHost.Children.Clear();
        var control = new WebView2CompositionControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Focusable = false,
            DefaultBackgroundColor = System.Drawing.Color.Black,
            CreationProperties = _videoCreationProperties,
        };
        VideoBackground = control;
        VideoHost.Children.Add(control);
        _videoCore = null;
        _videoInitialized = false;
        _videoPageReady = false;
    }

    private async Task RestartVideoAsync()
    {
        try
        {
            var generation = _videoGeneration;
            await Task.Delay(600).ConfigureAwait(true);
            if (!_videoActive || _closing || generation != _videoGeneration)
            {
                return;
            }

            PrepareVideoSurfaceForLoad();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (!await EnsureVideoInitializedAsync())
            {
                return;
            }

            if (!_videoActive || _closing)
            {
                return;
            }

            _videoSyncTimer.Start();
            await LoadYouTubeVideoAsync();
        }
        finally
        {
            _videoRestarting = false;
        }
    }

    private async Task ApplyVideoQualityAsync()
    {
        var quality = NormalizeVideoQuality(_videoQuality);
        var script =
            "(function(){try{var p=document.getElementById('movie_player');"
            + "if(p&&p.setPlaybackQualityRange){p.setPlaybackQualityRange('"
            + quality
            + "');}if(p&&p.setPlaybackQuality){p.setPlaybackQuality('"
            + quality
            + "');}}catch(e){}})();";
        await ExecuteVideoScriptAsync(script).ConfigureAwait(true);
    }

    private double VideoTargetSeconds() =>
        Math.Max(0, _player.PositionSeconds + _videoSyncOffsetSeconds);

    private static double ComputeVideoSyncOffset(int videoDuration, int trackDuration)
    {
        if (videoDuration <= 0 || trackDuration <= 0)
        {
            return 0;
        }

        // Если клип длиннее трека — чаще всего в начале есть вступление.
        var diff = videoDuration - trackDuration;
        return diff is >= 3 and <= 60 ? diff : 0;
    }

    private async Task SetVideoPlaybackAsync(bool play)
    {
        if (!_videoActive)
        {
            return;
        }

        var seconds = VideoTargetSeconds()
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var speed = Math.Clamp(_player.Speed, 0.5, 2.0)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var wrap = _videoSyncOffsetSeconds > 0 ? "false" : "true";
        var action = play ? "v.play();" : "v.pause();";
        var script =
            "(function(){var v=document.querySelector('video');if(!v){return;}"
            + "v.muted=true;v.playbackRate=" + speed + ";"
            + "var target=" + seconds + ";"
            + "var d=v.duration||0;if(d>0&&target>=d){"
            + "target=" + wrap + "?target%d:Math.max(0,d-0.25);}"
            + "if(Math.abs(v.currentTime-target)>2){v.currentTime=target;}"
            + action
            + "})();";
        await ExecuteVideoScriptAsync(script).ConfigureAwait(true);
    }

    private async Task SeekVideoAsync(double seconds, bool play)
    {
        var value = Math.Max(0, seconds)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var speed = Math.Clamp(_player.Speed, 0.5, 2.0)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var wrap = _videoSyncOffsetSeconds > 0 ? "false" : "true";
        var action = play ? "v.play();" : "v.pause();";
        var script =
            "(function(){var v=document.querySelector('video');if(!v){return;}"
            + "v.muted=true;v.playbackRate=" + speed + ";var target=" + value + ";"
            + "var d=v.duration||0;if(d>0&&target>=d){"
            + "target=" + wrap + "?target%d:Math.max(0,d-0.25);}"
            + "v.currentTime=target;" + action + "})();";
        await ExecuteVideoScriptAsync(script).ConfigureAwait(true);
    }

    private const string VideoDocumentCssScript =
        "(function(){var css='html,body{background:#000!important;overflow:hidden!important;}'"
        + "+'.ytp-chrome-top,.ytp-chrome-bottom,.ytp-gradient-top,.ytp-gradient-bottom,'"
        + "+'.ytp-title,.ytp-title-channel,.ytp-watermark,.ytp-youtube-button,'"
        + "+'.ytp-pause-overlay,.ytp-cards-teaser,.ytp-ce-element,.ytp-ce-covering-overlay,'"
        + "+'.ytp-impression-link,.ytp-share-button,.ytp-watch-later-button,'"
        + "+'.ytp-large-play-button,.ytp-cued-thumbnail-overlay,.ytp-scroll-min,'"
        + "+'.ytp-endscreen-content,.ytp-suggestion-set,.caption-window,'"
        + "+'.ytp-caption-window-container,.ytp-caption-segment,'"
        + "+'.ytp-ad-overlay-container,.ytp-ad-player-overlay,.ytp-ad-image-overlay,'"
        + "+'.ytp-ad-progress-list,.ytp-ad-text,.ytp-ad-preview-container,'"
        + "+'.ytp-ad-skip-button,.ytp-skip-ad-button,.ytp-ad-skip-button-modern,'"
        + "+'.ytp-paid-content-overlay,.ytp-bezel-text-wrapper{display:none!important;visibility:hidden!important;opacity:0!important;}';"
        + "var s=document.createElement('style');s.textContent=css;"
        + "(document.head||document.documentElement).appendChild(s);})();";

    private void StartVideoBusy()
    {
        _videoBusyTimer?.Stop();
        _videoBusyTimer?.Start();
        if (_videoBusy)
        {
            return;
        }

        _videoBusy = true;
        VideoGlyph.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                From = 1.0,
                To = 0.3,
                Duration = TimeSpan.FromMilliseconds(620),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        VideoButton.ToolTip = "Видео с YouTube · загрузка…";
    }

    private void StopVideoBusy()
    {
        if (!_videoBusy)
        {
            return;
        }

        _videoBusy = false;
        _videoBusyTimer?.Stop();
        VideoGlyph.BeginAnimation(OpacityProperty, null);
        VideoGlyph.Opacity = 1;
        VideoButton.ToolTip = "Видео с YouTube · ПКМ — качество";
    }

    private void ShowVideoSurface(bool animate)
    {
        _videoSurfaceVisible = true;
        VideoHost.Visibility = Visibility.Visible;
        if (_videoActive)
        {
            VideoChromeMask.Visibility = Visibility.Visible;
        }

        VideoHost.BeginAnimation(OpacityProperty, null);
        if (!animate)
        {
            VideoHost.Opacity = 1;
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
            return;
        }

        VideoHost.Opacity = 0;
        VideoHost.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                To = 1,
                Duration = TimeSpan.FromMilliseconds(420),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void PrepareVideoSurfaceForLoad()
    {
        _videoSurfaceVisible = false;
        VideoHost.Visibility = Visibility.Visible;
        VideoHost.BeginAnimation(OpacityProperty, null);
        VideoHost.Opacity = 0;
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void HideVideoSurface()
    {
        _videoSurfaceVisible = false;
        VideoHost.BeginAnimation(OpacityProperty, null);
        VideoHost.Opacity = 1;
        VideoHost.Visibility = Visibility.Collapsed;
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void InvalidateCurrentVideo()
    {
        if (_videoId is not { Length: 11 } failedId)
        {
            return;
        }

        if (_player.Current is { } track)
        {
            YouTubeVideoService.Invalidate(
                track.DisplayArtist,
                track.DisplayTitle,
                failedId);
        }
    }

    private void SuspendVideoPlayback()
    {
        StopVideoBusy();
        _videoGeneration++;
        _videoSearchCts?.Cancel();
        _videoSearchCts?.Dispose();
        _videoSearchCts = null;
        _videoId = null;
        _videoTrackKey = null;
        _videoPageReady = false;
        _videoNavigationId = 0;
        _videoSyncOffsetSeconds = 0;
        _videoSyncTimer.Stop();
        _ = ExecuteVideoScriptAsync(
            "(function(){var v=document.querySelector('video');if(v){v.pause();}})()");
        HideVideoSurface();
        VideoChromeMask.Visibility = Visibility.Collapsed;
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void TryRetryVideo()
    {
        if (_closing)
        {
            return;
        }

        if (_videoRetryCount >= 2)
        {
            SuspendVideoPlayback();
            return;
        }

        _videoRetryCount++;
        _ = LoadYouTubeVideoAsync();
    }

    private Task HideYouTubeChromeAsync()
    {
        const string script =
            "(function(){"
            + "var sels=['.ytp-chrome-top','.ytp-chrome-bottom','.ytp-gradient-top',"
            + "'.ytp-gradient-bottom','.ytp-title','.ytp-title-channel','.ytp-watermark',"
            + "'.ytp-youtube-button','.ytp-pause-overlay','.ytp-cards-teaser','.ytp-ce-element',"
            + "'.ytp-impression-link','.ytp-share-button','.ytp-watch-later-button',"
            + "'.ytp-large-play-button','.ytp-cued-thumbnail-overlay','.ytp-scroll-min'];"
            + "sels.forEach(function(s){document.querySelectorAll(s).forEach(function(e){"
            + "e.style.setProperty('display','none','important');"
            + "e.style.setProperty('visibility','hidden','important');});});"
            + "var skip=document.querySelector('.ytp-ad-skip-button,.ytp-skip-ad-button,.ytp-ad-skip-button-modern');"
            + "if(skip){skip.click();}"
            + "try{var p=document.getElementById('movie_player');"
            + "if(p&&p.unloadModule){p.unloadModule('captions');}"
            + "if(p&&p.setOption){p.setOption('captions','track',{});}}catch(e){}"
            + "var v=document.querySelector('#movie_player video')||document.querySelector('video');"
            + "if(v){v.style.setProperty('pointer-events','none');"
            + "v.muted=true;"
            + "var keep=[];var n=v;"
            + "while(n){keep.push(n);n=n.parentElement;}"
            + "keep.forEach(function(e){e.style.setProperty('visibility','visible','important');});"
            + "Array.prototype.forEach.call(document.querySelectorAll('body *'),function(e){"
            + "if(keep.indexOf(e)<0&&e.style.getPropertyValue('visibility')!=='hidden'){"
            + "e.style.setProperty('visibility','hidden','important');}"
            + "});}"
            + "document.documentElement.style.background='#000';"
            + "document.body.style.background='#000';})()";
        return ExecuteVideoScriptAsync(script);
    }

    private async Task SyncVideoPositionAsync()
    {
        if (!_videoActive
            || _videoSyncing
            || !_videoPageReady
            || _videoBusy
            || _videoId is null
            || !string.Equals(
                _videoTrackKey,
                _player.Current?.Key,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _videoSyncing = true;
        try
        {
            var raw = await ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');if(!v){return '';}"
                + "return [Math.round(v.currentTime*10)/10,v.duration||0,v.paused?1:0].join('|');})()")
                .ConfigureAwait(true);
            var parts = raw?.Trim('"').Split('|');
            if (parts is { Length: >= 3 }
                && double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var videoPosition)
                && double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var videoDuration))
            {
                var paused = parts[2] == "1";
                var shouldPlay = _player.IsPlaying;
                var target = Math.Max(0, VideoTargetSeconds());
                if (videoDuration > 0 && target >= videoDuration)
                {
                    target = _videoSyncOffsetSeconds > 0
                        ? Math.Max(0, videoDuration - 0.25)
                        : target % videoDuration;
                }

                if ((shouldPlay && paused)
                    || (!shouldPlay && !paused)
                    || Math.Abs(videoPosition - target) > 2.0)
                {
                    await SeekVideoAsync(target, play: shouldPlay).ConfigureAwait(true);
                }
            }
        }
        finally
        {
            _videoSyncing = false;
        }
    }

    private async Task<string?> ExecuteVideoScriptAsync(string script)
    {
        if (!_videoInitialized || VideoBackground.CoreWebView2 is null)
        {
            return null;
        }

        try
        {
            return await VideoBackground.CoreWebView2
                .ExecuteScriptAsync(script)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void DisableVideo(bool keepStatus = false, bool discardPage = true)
    {
        _videoActive = false;
        _videoGeneration++;
        _videoSearchCts?.Cancel();
        _videoSearchCts?.Dispose();
        _videoSearchCts = null;
        _videoSyncTimer.Stop();
        StopVideoBusy();
        if (!keepStatus)
        {
            VideoStatusHost.Visibility = Visibility.Collapsed;
            _videoStatusTimer.Stop();
        }
        HideVideoSurface();
        VideoChromeMask.Visibility = Visibility.Collapsed;
        VideoGlyph.Foreground = TryFindResource("MutedBrush") as Brush ?? VideoGlyph.Foreground;
        if (discardPage)
        {
            _videoId = null;
            _videoTrackKey = null;
            _videoPageReady = false;
            _videoNavigationId = 0;
            _videoSyncOffsetSeconds = 0;
            try
            {
                VideoBackground.CoreWebView2?.Navigate("about:blank");
            }
            catch (Exception)
            {
                // WebView2 уже мог быть закрыт.
            }
        }
        else
        {
            _ = ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');if(v){v.pause();}})()");
        }

        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void VideoQuality_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string quality })
        {
            return;
        }

        _videoQuality = NormalizeVideoQuality(quality);
        _player.Owner.Settings.NowPlayingVideoQuality = _videoQuality;
        _player.Owner.SaveSettings();
        UpdateVideoQualityChecks();
        if (_videoActive)
        {
            _ = ApplyVideoQualityAsync();
        }
    }

    private void UpdateVideoQualityChecks()
    {
        VideoQuality360.IsChecked = _videoQuality == "medium";
        VideoQuality720.IsChecked = _videoQuality == "hd720";
        VideoQuality1080.IsChecked = _videoQuality == "hd1080";
    }

    private static string NormalizeVideoQuality(string? value) => value switch
    {
        "medium" => "medium",
        "hd1080" => "hd1080",
        "hd720" => "hd720",
        _ => "hd720",
    };

    private void ShowVideoStatus(string text)
    {
        VideoStatusText.Text = text;
        VideoStatusHost.Visibility = Visibility.Visible;
        _videoStatusTimer.Stop();
        _videoStatusTimer.Start();
    }

    private void BrightnessButton_MouseEnter(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        BrightnessPopup.IsOpen = true;
    }

    private void BrightnessButton_MouseLeave(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        _brightnessCloseTimer.Start();
    }

    private void BrightnessPopup_MouseEnter(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
    }

    private void BrightnessPopup_MouseLeave(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        _brightnessCloseTimer.Start();
    }

    private void BrightnessButton_Click(object sender, RoutedEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        BrightnessPopup.IsOpen = !BrightnessPopup.IsOpen;
    }

    private void Background_Click(object sender, RoutedEventArgs e)
    {
        var picker = new BackgroundPickerWindow(_player.Background)
        {
            Owner = this,
        };
        LiveBackground.IsPaused = true;
        try
        {
            picker.ShowDialog();
        }
        finally
        {
            UpdateLiveBackgroundState();
        }
    }

    private Point CursorPoint(Point local)
    {
        var screen = PointToScreen(local);
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(screen.X / dpi.DpiScaleX, screen.Y / dpi.DpiScaleY);
    }

    private bool IsFullscreenBounds()
    {
        var work = WindowBoundsService.GetWorkArea(this);
        return _maximizedByButton
               || (Left <= work.Left + 2
                   && Top <= work.Top + 2
                   && Width >= work.Width - 4
                   && Height >= work.Height - 4);
    }

    private void SyncOwnerToWindow()
    {
        if (Owner is MainWindow mainWindow)
        {
            mainWindow.SetAttachmentBounds(new Rect(Left, Top, Width, Height));
        }
    }

    private void DragStrip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var cursor = CursorPoint(e.GetPosition(this));
        if (WindowState == WindowState.Maximized || IsFullscreenBounds())
        {
            var normal = _normalBounds.Width >= 400
                ? _normalBounds
                : new Rect(0, 0, 1200, 800);
            WindowState = WindowState.Normal;
            _maximizedByButton = false;
            Width = normal.Width;
            Height = normal.Height;
            Left = cursor.X - normal.Width / 2;
            Top = cursor.Y - 20;
            _dragOffset = new Point(normal.Width / 2, 20);
        }
        else
        {
            _dragOffset = new Point(cursor.X - Left, cursor.Y - Top);
        }

        _dragging = true;
        DragStrip.CaptureMouse();
        e.Handled = true;
    }

    private void OnVinylRendering(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _vinylLastTicks == 0
            ? 0
            : (now - _vinylLastTicks) / (double)Stopwatch.Frequency;
        _vinylLastTicks = now;
        if (dt <= 0)
        {
            return;
        }

        if (!IsVisible
            || WindowState == WindowState.Minimized
            || !_player.Background.IsVinyl
            || !_player.IsCoverSurfaceVisible
            || _player.IsLyricsVisible
            || !_chromeShown)
        {
            _vinylVelocity = 0;
            StopVinylRendering();
            return;
        }

        // Плавный разгон при воспроизведении и плавное затухание на паузе.
        var target = _player.IsPlaying ? 24.0 : 0.0;
        var speed = _player.IsPlaying ? 7.0 : 4.0;
        var blend = 1.0 - Math.Exp(-dt * speed);
        _vinylVelocity += (target - _vinylVelocity) * blend;
        if (!_player.IsPlaying && Math.Abs(_vinylVelocity) < 0.05)
        {
            _vinylVelocity = 0;
            StopVinylRendering();
            return;
        }

        _vinylAngle = (_vinylAngle + _vinylVelocity * dt) % 360.0;
        VinylRotate.Angle = _vinylAngle;
    }

    private void DragStrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var cursor = CursorPoint(e.GetPosition(this));
        Left = cursor.X - _dragOffset.X;
        Top = cursor.Y - _dragOffset.Y;
        if ((++_dragMoveCounter & 3) == 0)
        {
            SyncOwnerToWindow();
        }
    }

    private void DragStrip_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        DragStrip.ReleaseMouseCapture();
        SyncOwnerToWindow();
        e.Handled = true;
    }

    private void DragStrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragging = false;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (Owner is MainWindow owner && WindowState == WindowState.Normal)
        {
            Left = owner.Left;
            Top = owner.Top;
            Width = owner.ActualWidth;
            Height = owner.ActualHeight;
        }

        UpdatePlayerScale();
        if (_videoActive)
        {
            PrefetchYouTubeVideo();
        }

        _player.EnsureLyricsLoaded();

        if (!_spectrumActive)
        {
            _spectrumActive = true;
            _player.EnableSpectrum();
        }

        if (!_vinylRendering)
        {
            UpdateVinylRendering();
        }
        UpdateLiveBackgroundState();
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        PlayerContent.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, System.TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        PlayerContentShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, System.TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });

        // Если караоке уже было открыто в прошлый раз, при повторном
        // открытии окна список должен сразу встать на текущую строку.
        Dispatcher.BeginInvoke(
            new Action(() => RecenterCurrentLyric(animate: false)),
            DispatcherPriority.Render);
    }

    private void Queue_Click(object sender, RoutedEventArgs e) => ToggleQueuePanel();

    private void QueueList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)
            || e.OriginalSource is ButtonBase)
        {
            return;
        }

        if (sender is ListBox { SelectedItem: VkAudioTrack track })
        {
            _player.PlayQueueItemCommand.Execute(track);
            e.Handled = true;
        }
    }

    private void QueueList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || e.ClickCount > 1
            || IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is VkAudioTrack track)
        {
            _player.PlayQueueItemCommand.Execute(track);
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

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    private void Player_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicPlayerViewModel.IsPlaying))
        {
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
            if (_videoActive)
            {
                _ = SetVideoPlaybackAsync(_player.IsPlaying);
            }
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.Current))
        {
            if (_videoActive)
            {
                PrefetchYouTubeVideo();
            }

            var current = _player.Current;
            if (current is null)
            {
                _videoRetryCount = 0;
                _videoProcessFailures = 0;
                if (_videoActive)
                {
                    SuspendVideoPlayback();
                }
            }
            else if (_videoActive
                     && (!_videoPageReady
                         || !string.Equals(
                             _videoTrackKey,
                             current.Key,
                             StringComparison.OrdinalIgnoreCase)))
            {
                _videoRetryCount = 0;
                _videoProcessFailures = 0;
                _ = LoadYouTubeVideoAsync();
            }
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.IsCoverSurfaceVisible))
        {
            UpdateVinylRendering();
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.IsLyricsVisible))
        {
            UpdateFocusLyricsVisibility();
            UpdateVinylRendering();
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.HasLyricsLines) && _focusMode)
        {
            Dispatcher.BeginInvoke(
                new Action(UpdateFocusLyricsLayout),
                DispatcherPriority.Loaded);
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.Speed))
        {
            if (_videoActive)
            {
                _ = SetVideoPlaybackAsync(_player.IsPlaying);
            }
        }
    }

    private void Background_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicBackgroundViewModel.IsVinyl))
        {
            UpdateVinylRendering();
        }
    }

    private void UpdateLiveBackgroundState()
    {
        var paused = WindowState == WindowState.Minimized
                     || !IsVisible
                     || !_player.IsPlaying
                     || !IsActive
                     || _videoSurfaceVisible;
        LiveBackground.IsPaused = paused;
        AnimatedBackground.IsPaused = paused;
    }

    private void UpdateVinylRendering()
    {
        var shouldRender = IsLoaded
                           && IsVisible
                           && IsActive
                           && WindowState != WindowState.Minimized
                           && !_videoSurfaceVisible
                           && _chromeShown
                           && !_player.IsLyricsVisible
                           && _player.Background.IsVinyl
                           && _player.IsCoverSurfaceVisible
                           && _player.IsPlaying;
        if (shouldRender)
        {
            if (!_vinylRendering)
            {
                _vinylLastTicks = 0;
                CompositionTarget.Rendering += OnVinylRendering;
                _vinylRendering = true;
            }
        }
        else if (!_player.IsPlaying
                 && _vinylVelocity > 0.05
                 && _player.IsCoverSurfaceVisible
                 && _chromeShown
                 && !_player.IsLyricsVisible)
        {
            // Даём пластинке плавно остановиться, затем снимаем обработчик.
            if (!_vinylRendering)
            {
                _vinylLastTicks = 0;
                CompositionTarget.Rendering += OnVinylRendering;
                _vinylRendering = true;
            }
        }
        else
        {
            StopVinylRendering();
        }
    }

    private void StopVinylRendering()
    {
        if (!_vinylRendering)
        {
            return;
        }

        CompositionTarget.Rendering -= OnVinylRendering;
        _vinylRendering = false;
        _vinylLastTicks = 0;
    }

    private void UpdatePlayerScale()
    {
        if (!IsLoaded)
        {
            return;
        }

        var widthScale = ActualWidth >= 1800
            ? 1.25
            : ActualWidth >= 1400
                ? 1.10
                : ActualWidth >= 1100
                    ? 1.0
                    : 0.88;
        var heightScale = ActualHeight >= 1150
            ? 1.20
            : ActualHeight >= 950
                ? 1.06
                : ActualHeight >= 820
                    ? 0.96
                    : ActualHeight >= 720
                        ? 0.90
                        : 0.70;
        var scale = Math.Min(widthScale, heightScale);
        PlayerContent.VerticalAlignment = ActualHeight >= 900
            ? VerticalAlignment.Center
            : VerticalAlignment.Top;
        if (Math.Abs(PlayerScale.ScaleX - scale) < 0.001)
        {
            return;
        }

        PlayerScale.ScaleX = scale;
        PlayerScale.ScaleY = scale;
    }

    private void UpdateQueueShiftImmediate()
    {
        if (QueuePanel.Visibility != Visibility.Visible
            || _queueClosing
            || ActualWidth <= 0
            || PlayerContent.ActualWidth <= 0)
        {
            return;
        }

        var playerWidth = PlayerContent.ActualWidth * PlayerScale.ScaleX;
        var queueLeft = ActualWidth - QueuePanel.Width - 36;
        var playerRight = (ActualWidth + playerWidth) / 2;
        var desired = queueLeft - 24 - playerRight;
        var minShift = 20 - (ActualWidth - playerWidth) / 2;
        PlayerContentShift.BeginAnimation(TranslateTransform.XProperty, null);
        PlayerContentShift.X = Math.Clamp(desired, minShift, 0);
    }

    private void ToggleQueuePanel()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var duration = System.TimeSpan.FromMilliseconds(180);
        double targetShift;
        if (QueuePanel.Visibility == Visibility.Visible)
        {
            targetShift = 0;
        }
        else
        {
            var playerWidth = PlayerContent.ActualWidth * PlayerScale.ScaleX;
            var queueLeft = ActualWidth - QueuePanel.Width - 36;
            var playerRight = (ActualWidth + playerWidth) / 2;
            var desired = queueLeft - 24 - playerRight;
            var minShift = 20 - (ActualWidth - playerWidth) / 2;
            targetShift = Math.Clamp(desired, minShift, 0);
        }
        PlayerContentShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(PlayerContentShift.X, targetShift, duration) { EasingFunction = ease });

        if (QueuePanel.Visibility == Visibility.Visible)
        {
            _queueClosing = true;
            QueuePanelShift.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(QueuePanelShift.X, 40, duration) { EasingFunction = ease });
            var fade = new DoubleAnimation(QueuePanel.Opacity, 0, duration) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                QueuePanel.Visibility = Visibility.Collapsed;
                _queueClosing = false;
            };
            QueuePanel.BeginAnimation(OpacityProperty, fade);
            return;
        }

        _queueClosing = false;
        QueuePanel.Visibility = Visibility.Visible;
        QueuePanel.Opacity = 0;
        QueuePanelShift.X = 40;
        QueuePanel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        QueuePanelShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(40, 0, duration) { EasingFunction = ease });
    }

    private void Cover_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || _player.IsLyricsVisible)
        {
            return;
        }

        var step = e.Delta > 0 ? 4.0 : -4.0;
        _player.AdjustVolume(step);
        ShowVolumeOverlay(1);
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_focusMode)
            {
                ExitFocusMode();
            }
            else if (BrightnessPopup.IsOpen)
            {
                _brightnessCloseTimer.Stop();
                BrightnessPopup.IsOpen = false;
            }
            else if (QueuePanel.Visibility == Visibility.Visible)
            {
                ToggleQueuePanel();
            }

            e.Handled = true;
        }
    }

    private void Waveform_SeekStart(object sender, MouseButtonEventArgs e) => _player.BeginSeek();

    private void Waveform_SeekEnd(object sender, MouseButtonEventArgs e) => _player.EndSeek();

    private void ProgressHost_LostMouseCapture(object sender, MouseEventArgs e) =>
        _player.EndSeek();

    private void Playlist_Click(object sender, RoutedEventArgs e)
    {
        _ = _player.AddCurrentToPlaylistAsync();
    }

    private void CoverVolume_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_player.IsLyricsVisible)
        {
            return;
        }

        ShowVolumeOverlay(1);
    }

    private void CoverVolume_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_volumeDragging)
        {
            ShowVolumeOverlay(0);
        }
    }

    private void CoverVolume_LostCapture(object sender, MouseEventArgs e) =>
        EndCoverVolumeDrag();

    private void CoverVolumeArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_player.IsLyricsVisible
            || !VolumeOverlay.IsHitTestVisible
            || !IsInsideVolumeOverlay(e.GetPosition(CoverSurface)))
        {
            return;
        }

        _volumeDragging = true;
        _volumeDragStartY = e.GetPosition(VolumeOverlay).Y;
        _volumeDragStartValue = _player.Volume;
        CoverSurface.CaptureMouse();
        e.Handled = true;
    }

    private void CoverVolumeArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_volumeDragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _volumeDragging = false;
            return;
        }

        var height = Math.Max(1, VolumeOverlay.ActualHeight);
        var y = e.GetPosition(VolumeOverlay).Y;
        _player.Volume = System.Math.Clamp(
            _volumeDragStartValue + (_volumeDragStartY - y) * (100.0 / height),
            0,
            100);
        e.Handled = true;
    }

    private void CoverVolumeArea_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_volumeDragging)
        {
            return;
        }

        _volumeDragging = false;
        if (CoverSurface.IsMouseCaptured)
        {
            CoverSurface.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private bool IsInsideVolumeOverlay(Point point)
    {
        try
        {
            var origin = VolumeOverlay.TranslatePoint(new Point(0, 0), CoverSurface);
            return point.X >= origin.X
                   && point.X <= origin.X + VolumeOverlay.ActualWidth
                   && point.Y >= origin.Y
                   && point.Y <= origin.Y + VolumeOverlay.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void EndCoverVolumeDrag()
    {
        if (!_volumeDragging)
        {
            return;
        }

        _volumeDragging = false;
        if (CoverSurface.IsMouseCaptured)
        {
            CoverSurface.ReleaseMouseCapture();
        }

        if (!CoverSurface.IsMouseOver)
        {
            ShowVolumeOverlay(0);
        }
    }

    private void ShowVolumeOverlay(double target)
    {
        VolumeOverlay.IsHitTestVisible = target > 0;
        VolumeOverlay.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(target, System.TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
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
}

