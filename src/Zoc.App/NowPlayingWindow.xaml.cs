using System;
using System.Collections.Generic;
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
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class NowPlayingWindow : UserControl
{
    private readonly MusicPlayerViewModel _player;
    private MainWindow? _hostWindow;
    private bool _hostEventsAttached;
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
    private bool _lyricsScrollAnimating;
    private double _lyricsScrollTarget;
    private long _lyricsScrollLastTicks;
    private double _wheelAccumulator;
    private bool _plainLyricsScrollLoop;
    private long _plainLyricsScrollLastTicks;
    private double _plainLyricsScrollTarget;
    private double _plainLyricsManualOffset;
    private bool _plainLyricsPanning;
    private double _plainLyricsPanStartY;
    private double _plainLyricsPanStartOffset;
    private DispatcherTimer? _focusColumnTimer;
    private bool _videoActive;
    private bool _videoInitialized;
    private bool _closing;
    private bool _videoSyncing;
    private bool _videoPausedForHostInactive;
    private string _videoQuality = "hd720";
    private string? _videoId;
    private VideoSource _videoProvider = VideoSource.YouTube;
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
    private bool _karaokePanelOpen;
    private Slider? _karaokeSliderDrag;
    private DispatcherTimer? _chromeCollapseTimer;
    private bool _videoBusy;
    private bool _videoSurfaceVisible;
    private bool _videoPageReady;
    private bool _videoUseWww;
    private int _videoRetryCount;
    private int _videoProcessFailures;
    private bool _videoRestarting;
    private bool _closeAnimationRunning;
    private bool _cleanedUp;
    private DispatcherTimer? _videoBusyTimer;

    public event Action? CloseRequested;

    public NowPlayingWindow(MusicPlayerViewModel player)
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            UpdatePlayerScale();
            UpdateQueueShiftImmediate();
            UpdateKaraokePanelHeight();
        };
        // При смене ширины контента (минимальный стиль + караоке) пересчитываем масштаб и сдвиг под очередь.
        PlayerContent.SizeChanged += (_, _) =>
        {
            UpdatePlayerScale();
            UpdateQueueShiftImmediate();
        };
        // Клик в любом месте вне панели настроек караоке закрывает её (ловим и обработанные события кнопок).
        AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowPreviewMouseDown), true);
        // Перетаскивание ползунков настроек караоке за любое место дорожки ведём на уровне окна,
        // чтобы движение курсора отслеживалось даже если захват мыши у слайдера не сработал.
        AddHandler(PreviewMouseMoveEvent, new MouseEventHandler(OnWindowPreviewMouseMove), true);
        AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnWindowPreviewMouseLeftButtonUp), true);
        IsVisibleChanged += (_, _) =>
        {
            UpdateSpectrumState();
            UpdateVinylRendering();
            UpdateLiveBackgroundState();
            if (IsVisible)
            {
                Dispatcher.BeginInvoke(new Action(EnsurePlainLyricsScrollLoop), DispatcherPriority.Loaded);
            }
            else
            {
                StopPlainLyricsScrollLoop();
            }
        };
        _player = player;
        DataContext = player;
        UpdateKaraokeAccentResources();
        // В минимальном стиле без обложки/караоке правая колонка центрируется без отступа.
        PlayerInfoColumn.Margin = player.ShowCoverColumn ? new Thickness(36, 0, 0, 0) : new Thickness(0);
        KaraokeFontCombo.ItemsSource = _player.LyricsFontOptions;
        KaraokeFontCombo.SelectedItem = _player.LyricsFontOptions.FirstOrDefault(option =>
            string.Equals(option.Family.Source, _player.LyricsFontFamily.Source, StringComparison.OrdinalIgnoreCase))
            ?? _player.LyricsFontOptions.FirstOrDefault();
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
            Interval = TimeSpan.FromSeconds(22),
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
        Unloaded += (_, _) => DetachAndDispose();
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
        CopyAccentResources();
        UpdateFocusIcon();
        ThemeService.ThemeChanged += OnThemeChanged;
    }

    internal void DetachAndDispose()
    {
        _closing = true;
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;
        try
        {
            DetachHostWindow();
            _videoActive = false;
            _videoInitialized = false;
            _player.PropertyChanged -= Player_PropertyChanged;
            _player.Background.PropertyChanged -= Background_PropertyChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            _player.LyricLineChanged -= OnLyricLineChanged;
            _player.LyricsReset -= OnLyricsReset;
            _player.CancelLyricsSearch();
            _lyricsRecenterTimer.Stop();
            StopLyricsScrollAnimation();
            StopPlainLyricsScrollLoop();
            _focusColumnTimer?.Stop();
            _focusColumnTimer = null;
            _chromeCollapseTimer?.Stop();
            _chromeCollapseTimer = null;
            CompositionTarget.Rendering -= OnVinylRendering;
            _vinylRendering = false;
            if (_spectrumActive)
            {
                _spectrumActive = false;
                _player.DisableSpectrum();
            }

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
        }
        finally
        {
            try
            {
                _player.FlushLyricsSettings();
            _player.Background.FlushPendingSave();
            }
            catch (Exception)
            {
                // Сохранение фоновых настроек — best effort.
            }

            try
            {
                VideoBackground.Dispose();
            }
            catch (Exception)
            {
                // Оверлей уже закрывается.
            }
        }
    }

    private void AttachHostWindow()
    {
        _hostWindow = Window.GetWindow(this) as MainWindow;
        if (_hostWindow is null || _hostEventsAttached)
        {
            return;
        }

        _hostEventsAttached = true;
        _hostWindow.Activated += HostWindow_Activated;
        _hostWindow.Deactivated += HostWindow_Deactivated;
        _hostWindow.StateChanged += HostWindow_StateChanged;
        _hostWindow.MaximizeStateChanged += HostWindow_MaximizeStateChanged;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is null || !_hostEventsAttached)
        {
            return;
        }

        _hostEventsAttached = false;
        _hostWindow.Activated -= HostWindow_Activated;
        _hostWindow.Deactivated -= HostWindow_Deactivated;
        _hostWindow.StateChanged -= HostWindow_StateChanged;
        _hostWindow.MaximizeStateChanged -= HostWindow_MaximizeStateChanged;
    }

    private void HostWindow_Activated(object? sender, EventArgs e)
    {
        if (IsVisible && !IsKeyboardFocusWithin)
        {
            Focus();
        }

        UpdateSpectrumState();
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
        SyncVideoHostActivity();
    }

    private void HostWindow_Deactivated(object? sender, EventArgs e)
    {
        _brightnessCloseTimer.Stop();
        BrightnessPopup.IsOpen = false;
        UpdateSpectrumState();
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
        SyncVideoHostActivity();
    }

    private void HostWindow_StateChanged(object? sender, EventArgs e)
    {
        UpdateMaximizeGlyph();
        UpdateSpectrumState();
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
        SyncVideoHostActivity();
    }

    private bool IsHostWindowInactive =>
        _hostWindow is { } window
        && (window.WindowState == WindowState.Minimized
            || (!window.IsActive && _player.Background.PauseAnimationsWhenInactive));

    /// <summary>
    /// Свёрнутый/неактивный ZOC не должен декодировать видео в WebView2: ставим его на паузу
    /// и останавливаем синхронизацию, а при возврате в окно продолжаем с места трека.
    /// </summary>
    private void SyncVideoHostActivity()
    {
        if (!_videoActive)
        {
            _videoPausedForHostInactive = false;
            return;
        }

        if (IsHostWindowInactive)
        {
            if (!_videoPausedForHostInactive)
            {
                _videoPausedForHostInactive = true;
                _videoSyncTimer.Stop();
                _ = ExecuteVideoScriptAsync(
                    "(function(){window.__zocScrubPaused=true;var v=document.querySelector('video');if(v){v.pause();}})()");
            }
        }
        else if (_videoPausedForHostInactive)
        {
            _videoPausedForHostInactive = false;
            if (_videoPageReady)
            {
                _videoSyncTimer.Start();
                _ = ExecuteVideoScriptAsync(
                    "(function(){if(window.__zocScrubOn){window.__zocScrubOn();}})()");
                _ = SetVideoPlaybackAsync(_player.IsPlaying);
            }
        }
    }

    private void HostWindow_MaximizeStateChanged() => UpdateMaximizeGlyph();

    private bool IsHostMinimized => _hostWindow?.WindowState == WindowState.Minimized;

    private bool IsHostActive => _hostWindow?.IsActive ?? true;

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            CopyAccentResources();
            _player.Background.RefreshTrackAccent();
            UpdateKaraokeAccentResources();
        }));
    }

    /// <summary>Панель караоке окрашивается в акцентный цвет текущего трека (палитра обложки).</summary>
    private void UpdateKaraokeAccentResources()
    {
        if (KaraokeSettingsPanel is null || _player is null)
        {
            return;
        }

        var background = _player.Background;
        KaraokeSettingsPanel.Resources["KaraokeAccentBrush"] = background.ProgressAccentBrush;
        KaraokeSettingsPanel.Resources["KaraokeAccentSoftBrush"] = background.ProgressAccentSoftBrush;
        KaraokeSettingsPanel.Resources["KaraokeAccentBorderBrush"] = background.ProgressAccentBorderBrush;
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
            VideoGlyph.Stroke = TryFindResource("AccentBrush") as Brush
                                ?? VideoGlyph.Stroke;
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
        if (_karaokePanelOpen)
        {
            SetKaraokeSettingsPanelOpen(false, animate: false);
        }

        _focusMode = true;
        _chromeShown = false;
        BrightnessPopup.IsOpen = false;
        if (QueuePanel.Visibility == Visibility.Visible)
        {
            ToggleQueuePanel();
        }

        PlayerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        // В режиме «только фон» центрируем содержимое по всему окну, без отступа под шапку.
        PlayerScroll.Margin = new Thickness(0);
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
        UpdateFocusColumnLayout(animate: true);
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
        PlayerScroll.Margin = new Thickness(0, 56, 0, 0);
        UpdateFocusIcon();
        AnimateChromeOpacity(1, animate: true);
        UpdateFocusColumnLayout(animate: true);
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

    /// <summary>
    /// В режиме «только фон» с включённым караоке правая колонка сворачивается,
    /// чтобы текст остался по центру экрана на своей обычной высоте; при выходе
    /// из режима колонка возвращается, а область караоке мягко уезжает на место.
    /// </summary>
    private void UpdateFocusColumnLayout(bool animate)
    {
        var collapse = _focusMode && _player.IsLyricsVisible;
        _focusColumnTimer?.Stop();
        _focusColumnTimer = null;
        if (!animate)
        {
            ApplyFocusColumn(collapse, animate: false);
            return;
        }

        _focusColumnTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(collapse ? 240 : 10),
        };
        _focusColumnTimer.Tick += (_, _) =>
        {
            _focusColumnTimer?.Stop();
            _focusColumnTimer = null;
            ApplyFocusColumn(collapse, animate: true);
        };
        _focusColumnTimer.Start();
    }

    private void ApplyFocusColumn(bool collapse, bool animate)
    {
        var wasCollapsed = PlayerInfoColumn.Visibility == Visibility.Collapsed;
        if (wasCollapsed == collapse)
        {
            return;
        }

        var half = (PlayerInfoColumn.Width + PlayerInfoColumn.Margin.Left) / 2.0;
        var currentShift = CoverRowShift.X;
        PlayerInfoColumn.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        CoverRowShift.BeginAnimation(TranslateTransform.XProperty, null);
        CoverRowShift.X = 0;
        if (!animate)
        {
            return;
        }

        // Компенсируем скачок раскладки и плавно «доезжаем» до центра.
        // Учитываем текущий сдвиг, если предыдущая анимация ещё не завершилась.
        var offset = currentShift + (collapse ? -half : half);
        CoverRowShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation
            {
                From = offset,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(460),
                EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            });
    }
    private void AnimateChromeOpacity(double target, bool animate)
    {
        _chromeCollapseTimer?.Stop();
        _chromeCollapseTimer = null;
        if (target > 0.5)
        {
            // Возвращаем видимость элементов, свёрнутых в режиме «только фон».
            SetChromeContentVisible(true);
        }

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

        if (target <= 0.5)
        {
            // После исчезновения интерфейса сворачиваем невидимые элементы:
            // их таймеры (волна прогресса и т.п.) перестают нагружать систему.
            _chromeCollapseTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(360),
            };
            _chromeCollapseTimer.Tick += (_, _) =>
            {
                _chromeCollapseTimer?.Stop();
                _chromeCollapseTimer = null;
                if (_focusMode)
                {
                    SetChromeContentVisible(false);
                }
            };
            _chromeCollapseTimer.Start();
        }
    }

    private void SetChromeContentVisible(bool visible)
    {
        var value = visible ? Visibility.Visible : Visibility.Collapsed;
        PlayerHeader.Visibility = value;
        TrackInfoRow.Visibility = value;
        ProgressRow.Visibility = value;
        TransportRow.Visibility = value;
        SpeedRow.Visibility = value;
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

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } host)
        {
            host.WindowState = WindowState.Minimized;
        }
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.ToggleMaximizeFromOverlay();
        }
        else if (Window.GetWindow(this) is MainWindow mainWindow)
        {
            mainWindow.ToggleMaximizeFromOverlay();
        }

        UpdateMaximizeGlyph();
    }

    private void UpdateMaximizeGlyph()
    {
        if (MaximizeGlyph is not null)
        {
            MaximizeGlyph.Kind = _hostWindow?.IsMaximizedForOverlay == true
                ? Zoc.App.Controls.PlayerIconKind.Restore
                : Zoc.App.Controls.PlayerIconKind.Maximize;
        }
    }

    private void OnLyricsReset()
    {
        StopLyricsScrollAnimation();
        StopPlainLyricsScrollLoop();
        _wheelAccumulator = 0;
        _lyricsRecenterTimer.Stop();
        _plainLyricsScrollTarget = 0;
        _plainLyricsManualOffset = 0;
        _plainLyricsPanning = false;
        if (LyricsScroll is not null)
        {
            _lyricsScrollTarget = 0;
            LyricsScroll.ScrollToVerticalOffset(0);
        }

        if (PlainLyricsScroll is not null)
        {
            PlainLyricsScroll.ScrollToVerticalOffset(0);
        }
    }

    private void OnLyricLineChanged(LyricsLine line)
    {
        if (LyricsList is null || _lyricsRecenterTimer.IsEnabled)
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
        if (e.Delta == 0 || !_player.IsLyricsVisible)
        {
            return;
        }

        _lyricsRecenterTimer.Stop();
        _lyricsRecenterTimer.Start();

        // Смена направления сбрасывает накопленный хвост, чтобы первый щелчок
        // в обратную сторону не «проглатывался».
        if (Math.Sign(e.Delta) != Math.Sign(_wheelAccumulator))
        {
            _wheelAccumulator = 0;
        }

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
        var baseOffset = _lyricsScrollAnimating
            ? _lyricsScrollTarget
            : viewer.VerticalOffset;
        var target = Math.Clamp(
            baseOffset + (notches > 0 ? -step : step),
            0,
            viewer.ScrollableHeight);
        // Плавно догоняем новую цель: несколько щелчков складываются в один мягкий ход.
        AnimateLyricsScroll(viewer, target);
        e.Handled = true;
    }

    private void LyricsScroll_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            // Клик по строке перематывает трек — сразу даём караоке
            // отцентрировать новую текущую строку, без 2-секундной паузы.
            _lyricsRecenterTimer.Stop();
            _wheelAccumulator = 0;
            StopLyricsScrollAnimation();
            return;
        }

        // Пользователь листает текст сам — отпускаем программную прокрутку
        // и через пару секунд мягко возвращаемся к текущей строке.
        StopLyricsScrollAnimation();
        _lyricsRecenterTimer.Stop();
        _lyricsRecenterTimer.Start();
    }

    /// <summary>
    /// Обычный (несинхронизированный) текст: колесо мыши скроллит без видимой полосы прокрутки,
    /// а в остальное время текст сам плавно движется пропорционально позиции в треке.
    /// </summary>
    private void PlainLyricsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || !_player.IsLyricsVisible || PlainLyricsScroll is not { } viewer)
        {
            return;
        }

        var scrollable = viewer.ScrollableHeight;
        if (scrollable <= 0.5)
        {
            return;
        }

        if (Math.Sign(e.Delta) != Math.Sign(_wheelAccumulator))
        {
            _wheelAccumulator = 0;
        }

        _wheelAccumulator += e.Delta;
        if (Math.Abs(_wheelAccumulator) < 120)
        {
            e.Handled = true;
            return;
        }

        var notches = (int)(_wheelAccumulator / 120);
        _wheelAccumulator -= notches * 120;
        var step = Math.Max(40, _player.LyricsPlainLineHeight * 1.6 * Math.Abs(notches));
        var baseOffset = _plainLyricsScrollLoop ? _plainLyricsScrollTarget : viewer.VerticalOffset;
        var newTarget = Math.Clamp(
            baseOffset + (notches > 0 ? -step : step),
            0,
            scrollable);
        // Запоминаем ручной сдвиг относительно автопрокрутки: текст не возвращается
        // назад, а продолжает плавно двигаться по треку уже от новой позиции.
        _plainLyricsScrollTarget = newTarget;
        _plainLyricsManualOffset = newTarget - ComputePlainLyricsAutoTarget(viewer);
        StartPlainLyricsScrollLoop();
        e.Handled = true;
    }

    private void PlainLyricsScroll_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || !_player.IsLyricsVisible
            || PlainLyricsScroll is not { } viewer
            || viewer.ScrollableHeight <= 0.5)
        {
            return;
        }

        _plainLyricsPanning = true;
        _plainLyricsPanStartY = e.GetPosition(viewer).Y;
        _plainLyricsPanStartOffset = viewer.VerticalOffset;
        _plainLyricsScrollTarget = _plainLyricsPanStartOffset;
        _plainLyricsManualOffset = _plainLyricsPanStartOffset - ComputePlainLyricsAutoTarget(viewer);

        viewer.CaptureMouse();
        StartPlainLyricsScrollLoop();
        e.Handled = true;
    }

}

