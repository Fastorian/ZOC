using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Фон главного окна ZOC: тема, статичные и анимированные шаблоны
/// (под акцент темы или цвет обложки трека) и пользовательские изображения.
/// У реального фона главного окна (<see cref="AllowGpu"/>) анимированные
/// шаблоны рисует <see cref="GpuBackgroundRenderer"/> на GPU с частотой 45 FPS.
/// Превью в галерее и запасной WPF-режим (если GPU недоступен или включено
/// «Уменьшить анимации») используют статичные/анимированные WPF-сцены.
/// </summary>
public sealed partial class AppBackgroundView : Grid
{
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode),
        typeof(string),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(AppBackgroundTemplates.ModePlain, OnModeOrTemplateChanged));

    public static readonly DependencyProperty TemplateProperty = DependencyProperty.Register(
        nameof(Template),
        typeof(string),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata("glow", OnModeOrTemplateChanged));

    public static readonly DependencyProperty CustomSourceProperty = DependencyProperty.Register(
        nameof(CustomSource),
        typeof(string),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(string.Empty, OnCustomSourceChanged));

    public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
        nameof(AccentColor),
        typeof(Color),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(Color.FromRgb(0xCD, 0xB9, 0xFF), OnColorTargetChanged));

    public static readonly DependencyProperty SecondaryColorProperty = DependencyProperty.Register(
        nameof(SecondaryColor),
        typeof(Color),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(Color.FromRgb(0x7A, 0x8C, 0xFF), OnColorTargetChanged));

    public static readonly DependencyProperty TertiaryColorProperty = DependencyProperty.Register(
        nameof(TertiaryColor),
        typeof(Color),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(Color.FromRgb(0xFF, 0x8F, 0xB3), OnColorTargetChanged));

    public static readonly DependencyProperty BaseColorProperty = DependencyProperty.Register(
        nameof(BaseColor),
        typeof(Color),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(Color.FromRgb(0x0F, 0x0F, 0x12), OnColorTargetChanged));

    public static readonly DependencyProperty ScrimOpacityProperty = DependencyProperty.Register(
        nameof(ScrimOpacity),
        typeof(double),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(0.35, FrameworkPropertyMetadataOptions.AffectsRender, OnScrimOpacityChanged));

    public static readonly DependencyProperty IsPreviewProperty = DependencyProperty.Register(
        nameof(IsPreview),
        typeof(bool),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(false, OnIsPreviewChanged));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius),
        typeof(CornerRadius),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(default(CornerRadius), FrameworkPropertyMetadataOptions.AffectsRender, OnCornerRadiusChanged));

    public static readonly DependencyProperty AllowGpuProperty = DependencyProperty.Register(
        nameof(AllowGpu),
        typeof(bool),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(false));

    /// <summary>
    /// Останавливать ли анимации фона, когда активно другое приложение
    /// (окно потеряло фокус). По умолчанию — да, как было раньше;
    /// главное окно привязывает настройку пользователя.
    /// </summary>
    public static readonly DependencyProperty PauseWhenInactiveProperty = DependencyProperty.Register(
        nameof(PauseWhenInactive),
        typeof(bool),
        typeof(AppBackgroundView),
        new FrameworkPropertyMetadata(true, OnPauseWhenInactiveChanged));

    private const double ColorTransitionSeconds = 0.85;

    private readonly Border _animBase;
    private readonly Canvas _sceneCanvas;
    private readonly Border _animScrim;
    private readonly LinearGradientBrush _basePlateBrush;
    private readonly GradientStop _basePlateStop0;
    private readonly GradientStop _basePlateStop1;
    private readonly SolidColorBrush _scrimBrush;

    private readonly RadialGradientBrush[] _glowBrushes = new RadialGradientBrush[3];
    private readonly SolidColorBrush[] _outlineBrushes = new SolidColorBrush[3];
    private readonly SolidColorBrush[] _solidBrushes = new SolidColorBrush[3];

    private readonly DispatcherTimer _transitionTimer;
    private readonly DispatcherTimer _gifTimer;
    private readonly DispatcherTimer _resizeTimer;

    private bool _loadedHooked;
    private Window? _hookedWindow;

    private GpuBackgroundRenderer? _gpuRenderer;

    /// <summary>Активен ли сейчас GPU-рендерер анимированного фона.</summary>
    public bool IsGpuActive => _gpuActive;

    /// <summary>Событие для окна: можно ли кэшировать интерфейс ради D3DImage.</summary>
    public event EventHandler? GpuActiveChanged;

    private void SetGpuActive(bool value)
    {
        if (_gpuActive == value)
        {
            return;
        }

        _gpuActive = value;
        GpuActiveChanged?.Invoke(this, EventArgs.Empty);
    }
    private Image? _gpuImage;
    private bool _gpuInitChecked;
    private bool _gpuActive;

    private string _loadedCustomSource = string.Empty;
    private bool _customLoadAttempted;
    private BitmapSource? _staticImage;
    private GifBackgroundAnimation? _gif;
    private int _gifFrameIndex;
    private double _gifElapsedMs;
    private long _gifLastTicks;

    private double _baseTintPrimary = 0.055;
    private double _baseTintSecondary = 0.085;

    private bool _colorsInitialized;
    private Color _shownAccent = Color.FromRgb(0xCD, 0xB9, 0xFF);
    private Color _shownSecondary = Color.FromRgb(0x7A, 0x8C, 0xFF);
    private Color _shownTertiary = Color.FromRgb(0xFF, 0x8F, 0xB3);
    private Color _shownBase = Color.FromRgb(0x0F, 0x0F, 0x12);
    private Color _targetAccent = Color.FromRgb(0xCD, 0xB9, 0xFF);
    private Color _targetSecondary = Color.FromRgb(0x7A, 0x8C, 0xFF);
    private Color _targetTertiary = Color.FromRgb(0xFF, 0x8F, 0xB3);
    private Color _targetBase = Color.FromRgb(0x0F, 0x0F, 0x12);
    private Color _fromAccent;
    private Color _fromSecondary;
    private Color _fromTertiary;
    private Color _fromBase;
    private bool _transitionActive;
    private double _transitionElapsed;
    private double _transitionDuration = ColorTransitionSeconds;
    private long _transitionLastTimestamp;

    public AppBackgroundView()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

        _animBase = new Border
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _sceneCanvas = new Canvas
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            ClipToBounds = true,
        };
        _animScrim = new Border
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        _basePlateBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        _basePlateStop0 = new GradientStop(_shownBase, 0);
        _basePlateStop1 = new GradientStop(_shownBase, 1);
        _basePlateBrush.GradientStops.Add(_basePlateStop0);
        _basePlateBrush.GradientStops.Add(_basePlateStop1);
        _animBase.Background = _basePlateBrush;

        _scrimBrush = new SolidColorBrush(_shownBase);
        _animScrim.Background = _scrimBrush;

        for (var role = 0; role < 3; role++)
        {
            var glow = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5,
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
            };
            glow.GradientStops.Add(new GradientStop(Colors.White, 0.0));
            glow.GradientStops.Add(new GradientStop(Colors.White, 0.42));
            glow.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
            _glowBrushes[role] = glow;
            _outlineBrushes[role] = new SolidColorBrush(Colors.White);
            _solidBrushes[role] = new SolidColorBrush(Colors.White);
        }

        Children.Add(_animBase);
        Children.Add(_sceneCanvas);
        Children.Add(_animScrim);

        _transitionTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _transitionTimer.Tick += TransitionTimer_Tick;

        _gifTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _gifTimer.Tick += GifTimer_Tick;

        _resizeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(70),
        };
        _resizeTimer.Tick += ResizeTimer_Tick;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => RefreshPlaybackAndScene();
    }

    public string Mode
    {
        get => (string)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public string Template
    {
        get => (string)GetValue(TemplateProperty);
        set => SetValue(TemplateProperty, value);
    }

    public string CustomSource
    {
        get => (string)GetValue(CustomSourceProperty);
        set => SetValue(CustomSourceProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public Color SecondaryColor
    {
        get => (Color)GetValue(SecondaryColorProperty);
        set => SetValue(SecondaryColorProperty, value);
    }

    public Color TertiaryColor
    {
        get => (Color)GetValue(TertiaryColorProperty);
        set => SetValue(TertiaryColorProperty, value);
    }

    public Color BaseColor
    {
        get => (Color)GetValue(BaseColorProperty);
        set => SetValue(BaseColorProperty, value);
    }

    public double ScrimOpacity
    {
        get => (double)GetValue(ScrimOpacityProperty);
        set => SetValue(ScrimOpacityProperty, value);
    }

    public bool IsPreview
    {
        get => (bool)GetValue(IsPreviewProperty);
        set => SetValue(IsPreviewProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    /// <summary>Разрешает GPU-рендер (включается только у реального фона главного окна).</summary>
    public bool AllowGpu
    {
        get => (bool)GetValue(AllowGpuProperty);
        set => SetValue(AllowGpuProperty, value);
    }

    public bool PauseWhenInactive
    {
        get => (bool)GetValue(PauseWhenInactiveProperty);
        set => SetValue(PauseWhenInactiveProperty, value);
    }

    private static void OnPauseWhenInactiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((AppBackgroundView)d).RefreshPlaybackAndScene();
    }

    private static void OnModeOrTemplateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((AppBackgroundView)d).RefreshPlaybackAndScene();
    }

    private static void OnCustomSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (AppBackgroundView)d;
        view.ResetCustomImage();
        view.UpdatePlaybackState();
        view.InvalidateVisual();
    }

    private static void OnColorTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((AppBackgroundView)d).UpdateTargetColors();
    }

    private static void OnScrimOpacityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (AppBackgroundView)d;
        view.UpdateScrimColor();
        if (AppBackgroundTemplates.NormalizeMode(view.Mode) != AppBackgroundTemplates.ModeAnimated)
        {
            view.InvalidateVisual();
        }
        else
        {
            view.PushGpuState();
        }
    }

    private static void OnIsPreviewChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (AppBackgroundView)d;
        view.ResetCustomImage();
        view._sceneBuilt = false;
        view.RefreshPlaybackAndScene();
    }

    private static void OnCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (AppBackgroundView)d;
        view.UpdateClipGeometry();
        view.InvalidateVisual();
    }

    private void UpdateClipGeometry()
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0.5 || h <= 0.5)
        {
            return;
        }

        var radius = Math.Max(0, Math.Min(CornerRadius.TopLeft, Math.Min(w, h) / 2.0));
        Clip = radius > 0.1
            ? new RectangleGeometry(new Rect(0, 0, w, h), radius, radius)
            : null;
    }

    // ------------------------------------------------------------------
    // Жизненный цикл и переключение режимов
    // ------------------------------------------------------------------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_loadedHooked)
        {
            _loadedHooked = true;
            UiAnimationSettings.Changed += OnAnimationSettingsChanged;
            _hookedWindow = Window.GetWindow(this);
            if (_hookedWindow is not null)
            {
                _hookedWindow.StateChanged += OnHostWindowStateChanged;
                _hookedWindow.Activated += OnHostWindowActivationChanged;
                _hookedWindow.Deactivated += OnHostWindowActivationChanged;
            }
        }

        if (!_colorsInitialized)
        {
            _targetAccent = AccentColor;
            _targetSecondary = SecondaryColor;
            _targetTertiary = TertiaryColor;
            _targetBase = BaseColor;
            SnapColors();
        }

        UpdateClipGeometry();
        RefreshPlaybackAndScene();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopGifTimer();
        StopSceneAnimations();
        _resizeTimer.Stop();
        if (!IsPreview)
        {
            StopGpuRenderer();
        }

        if (_loadedHooked)
        {
            _loadedHooked = false;
            UiAnimationSettings.Changed -= OnAnimationSettingsChanged;
            if (_hookedWindow is not null)
            {
                _hookedWindow.StateChanged -= OnHostWindowStateChanged;
                _hookedWindow.Activated -= OnHostWindowActivationChanged;
                _hookedWindow.Deactivated -= OnHostWindowActivationChanged;
                _hookedWindow = null;
            }
        }

        if (IsPreview)
        {
            ResetCustomImage();
        }
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e)
    {
        if (_hookedWindow?.WindowState == WindowState.Minimized)
        {
            StopSceneAnimations();
            StopGifTimer();
            PushGpuState();
            return;
        }

        RefreshPlaybackAndScene();
    }

    private void OnHostWindowActivationChanged(object? sender, EventArgs e)
    {
        // В неактивном окне анимации фона не видны — не тратим на них CPU.
        if (_gpuActive)
        {
            PushGpuState();
        }
        else
        {
            UpdatePlaybackState();
        }
    }

    private void OnAnimationSettingsChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(UpdatePlaybackState));
            return;
        }

        UpdatePlaybackState();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateClipGeometry();

        if (AppBackgroundTemplates.NormalizeMode(Mode) == AppBackgroundTemplates.ModeAnimated)
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
    }

    private void ResizeTimer_Tick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        if (AppBackgroundTemplates.NormalizeMode(Mode) != AppBackgroundTemplates.ModeAnimated)
        {
            return;
        }

        if (_gpuActive)
        {
            ResizeGpuTargetIfNeeded();
            PushGpuState();
            return;
        }

        EnsureAnimatedScene(force: true);
        UpdatePlaybackState();
    }

    private static int GetAnimatedTemplateIndex(string? template)
    {
        var value = template?.Trim().ToLowerInvariant();
        return value switch
        {
            "particles" => 1,
            "flow" => 2,
            "orbit" => 3,
            _ => 0,
        };
    }

    private bool TryEnsureGpuRenderer()
    {
        if (_gpuRenderer is { IsAvailable: true })
        {
            return true;
        }

        if (_gpuInitChecked)
        {
            return false;
        }

        _gpuInitChecked = true;
        try
        {
            var renderer = new GpuBackgroundRenderer();
            if (!renderer.Initialize())
            {
                renderer.Dispose();
                return false;
            }

            renderer.Failed += OnGpuRendererFailed;
            _gpuRenderer = renderer;
            _gpuImage = new Image
            {
                Source = renderer.ImageSource,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            RenderOptions.SetBitmapScalingMode(_gpuImage, BitmapScalingMode.LowQuality);
            Children.Insert(0, _gpuImage);
            return true;
        }
        catch (Exception)
        {
            _gpuRenderer = null;
            return false;
        }
    }

    private void OnGpuRendererFailed()
    {
        if (IsPreview)
        {
            return;
        }

        _gpuInitChecked = true;
        SetGpuActive(false);
        if (_gpuImage is not null)
        {
            _gpuImage.Visibility = Visibility.Collapsed;
        }

        RefreshPlaybackAndScene();
    }

    private void StopGpuRenderer()
    {
        if (_gpuRenderer is null)
        {
            return;
        }

        _gpuRenderer.Failed -= OnGpuRendererFailed;
        SetGpuActive(false);
        try
        {
            _gpuRenderer.Dispose();
        }
        catch (Exception)
        {
            // Освобождение GPU-ресурсов при выгрузке не должно мешать закрытию окна.
        }

        _gpuRenderer = null;
        _gpuInitChecked = false;
        if (_gpuImage is not null)
        {
            Children.Remove(_gpuImage);
            _gpuImage = null;
        }
    }

    private void ResizeGpuTargetIfNeeded()
    {
        if (_gpuRenderer is null || !_gpuRenderer.IsAvailable)
        {
            return;
        }

        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 2 || h < 2)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var (pixelWidth, pixelHeight) = GpuBackgroundRenderer.ComputeTargetSize(w, h, dpi.DpiScaleX, dpi.DpiScaleY);
        if (pixelWidth > 0 && pixelHeight > 0)
        {
            _gpuRenderer.Resize(pixelWidth, pixelHeight);
        }
    }

    private void PushGpuState()
    {
        if (!_gpuActive || _gpuRenderer is null || IsPreview)
        {
            return;
        }

        var host = Window.GetWindow(this);
        var minimized = host is { WindowState: WindowState.Minimized };
        var active = host?.IsActive ?? true;
        var visible = IsLoaded && IsVisible && !minimized;
        var running = visible && (active || !PauseWhenInactive) && !UiAnimationSettings.ReduceAnimations;
        _gpuRenderer.UpdateState(
            running,
            visible,
            GetAnimatedTemplateIndex(Template),
            AccentColor,
            SecondaryColor,
            TertiaryColor,
            BaseColor,
            (float)Math.Clamp(ScrimOpacity, 0, 0.9));
    }

    private void RefreshPlaybackAndScene()
    {
        var mode = AppBackgroundTemplates.NormalizeMode(Mode);

        if (mode == AppBackgroundTemplates.ModeAnimated && AllowGpu && !IsPreview && TryEnsureGpuRenderer())
        {
            var host = Window.GetWindow(this);
            var minimized = host is { WindowState: WindowState.Minimized };
            var active = host?.IsActive ?? true;
            var visible = IsLoaded && IsVisible && !minimized;
            var running = visible && (active || !PauseWhenInactive) && !UiAnimationSettings.ReduceAnimations;

            StopGifTimer();
            StopSceneAnimations();
            _animBase.Visibility = Visibility.Collapsed;
            _sceneCanvas.Visibility = Visibility.Collapsed;
            _animScrim.Visibility = Visibility.Collapsed;
            if (_gpuImage is not null)
            {
                _gpuImage.Visibility = Visibility.Visible;
            }

            SetGpuActive(true);
            ResizeGpuTargetIfNeeded();
            _gpuRenderer!.UpdateState(
                running,
                visible,
                GetAnimatedTemplateIndex(Template),
                AccentColor,
                SecondaryColor,
                TertiaryColor,
                BaseColor,
                (float)Math.Clamp(ScrimOpacity, 0, 0.9));
            return;
        }

        SetGpuActive(false);
        if (_gpuImage is not null)
        {
            _gpuImage.Visibility = Visibility.Collapsed;
        }

        if (_gpuRenderer is not null)
        {
            _gpuRenderer.UpdateState(
                false,
                false,
                0,
                AccentColor,
                SecondaryColor,
                TertiaryColor,
                BaseColor,
                (float)Math.Clamp(ScrimOpacity, 0, 0.9));
        }

        if (mode == AppBackgroundTemplates.ModeAnimated)
        {
            SetAnimChildrenVisible(true);
            EnsureAnimatedScene(force: false);
        }
        else
        {
            SetAnimChildrenVisible(false);
            StopSceneAnimations();
        }

        UpdatePlaybackState();

        if (mode != AppBackgroundTemplates.ModeAnimated)
        {
            InvalidateVisual();
        }
    }

    private void SetAnimChildrenVisible(bool visible)
    {
        var value = visible ? Visibility.Visible : Visibility.Collapsed;
        _animBase.Visibility = value;
        _sceneCanvas.Visibility = value;
        _animScrim.Visibility = value;
    }

    private void UpdatePlaybackState()
    {
        if (_gpuActive)
        {
            ResizeGpuTargetIfNeeded();
            PushGpuState();
            return;
        }

        if (!IsLoaded)
        {
            StopSceneAnimations();
            StopGifTimer();
            return;
        }

        var hostWindow = Window.GetWindow(this);
        var minimized = hostWindow is { WindowState: WindowState.Minimized };
        var hostActive = hostWindow?.IsActive ?? true;
        // Превью в галерее статичны: анимируется только сам фон (это сильно снижает нагрузку).
        // В неактивном окне анимации останавливаются только если включена настройка.
        var allow = IsVisible
                    && !minimized
                    && (hostActive || !PauseWhenInactive)
                    && !IsPreview
                    && !UiAnimationSettings.ReduceAnimations;
        var mode = AppBackgroundTemplates.NormalizeMode(Mode);

        if (mode == AppBackgroundTemplates.ModeAnimated)
        {
            StopGifTimer();
            EnsureAnimatedScene(force: false);
            if (allow)
            {
                StartSceneAnimations();
            }
            else
            {
                StopSceneAnimations();
            }

            return;
        }

        StopSceneAnimations();
        if (mode == AppBackgroundTemplates.ModeCustom
            && allow
            && EnsureCustomImageLoaded()
            && _gif is { IsAnimated: true })
        {
            StartGifTimer();
        }
        else
        {
            StopGifTimer();
        }
    }

    // ------------------------------------------------------------------
    // Плавная смена цветов
    // ------------------------------------------------------------------

    private void UpdateTargetColors()
    {
        _targetAccent = AccentColor;
        _targetSecondary = SecondaryColor;
        _targetTertiary = TertiaryColor;
        _targetBase = BaseColor;

        if (_gpuActive && !IsPreview)
        {
            // GPU-рендерер сам плавно интерполирует _shown* к новым цветам.
            PushGpuState();
            return;
        }

        if (!_colorsInitialized
            || !IsLoaded
            || IsPreview
            || UiAnimationSettings.ReduceAnimations
            || !SystemParameters.ClientAreaAnimation)
        {
            SnapColors();
            return;
        }

        _fromAccent = _shownAccent;
        _fromSecondary = _shownSecondary;
        _fromTertiary = _shownTertiary;
        _fromBase = _shownBase;
        _transitionElapsed = 0;
        _transitionDuration = ColorTransitionSeconds;
        _transitionLastTimestamp = Stopwatch.GetTimestamp();
        _transitionActive = true;
        if (!_transitionTimer.IsEnabled)
        {
            _transitionTimer.Start();
        }
    }

    private void SnapColors()
    {
        _shownAccent = _targetAccent;
        _shownSecondary = _targetSecondary;
        _shownTertiary = _targetTertiary;
        _shownBase = _targetBase;
        _colorsInitialized = true;
        _transitionActive = false;
        _transitionTimer.Stop();
        ApplyShownColors();
    }

    private void TransitionTimer_Tick(object? sender, EventArgs e)
    {
        if (!_transitionActive)
        {
            _transitionTimer.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = (now - _transitionLastTimestamp) / (double)Stopwatch.Frequency;
        _transitionLastTimestamp = now;
        _transitionElapsed += Math.Clamp(dt, 0, 0.05);

        var progress = Math.Clamp(_transitionElapsed / Math.Max(0.05, _transitionDuration), 0, 1);
        var eased = EaseInOutCubic(progress);
        _shownAccent = AppBackgroundPalette.Mix(_fromAccent, _targetAccent, eased);
        _shownSecondary = AppBackgroundPalette.Mix(_fromSecondary, _targetSecondary, eased);
        _shownTertiary = AppBackgroundPalette.Mix(_fromTertiary, _targetTertiary, eased);
        _shownBase = AppBackgroundPalette.Mix(_fromBase, _targetBase, eased);

        if (progress >= 1)
        {
            _shownAccent = _targetAccent;
            _shownSecondary = _targetSecondary;
            _shownTertiary = _targetTertiary;
            _shownBase = _targetBase;
            _transitionActive = false;
            _transitionTimer.Stop();
        }

        ApplyShownColors();
    }

    private static double EaseInOutCubic(double t) =>
        t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private void ApplyShownColors()
    {
        UpdateRoleBrush(0, _shownAccent);
        UpdateRoleBrush(1, _shownSecondary);
        UpdateRoleBrush(2, _shownTertiary);

        _basePlateStop0.Color = AppBackgroundPalette.Mix(_shownBase, _shownAccent, _baseTintPrimary);
        _basePlateStop1.Color = AppBackgroundPalette.Mix(_shownBase, _shownSecondary, _baseTintSecondary);
        UpdateScrimColor();
        ApplySceneColors();

        if (AppBackgroundTemplates.NormalizeMode(Mode) != AppBackgroundTemplates.ModeAnimated)
        {
            InvalidateVisual();
        }
    }

    private void UpdateRoleBrush(int role, Color color)
    {
        var stops = _glowBrushes[role].GradientStops;
        stops[0].Color = AppBackgroundPalette.WithAlpha(color, 1.0);
        stops[1].Color = AppBackgroundPalette.WithAlpha(color, 0.44);
        stops[2].Color = AppBackgroundPalette.WithAlpha(color, 0.0);
        _outlineBrushes[role].Color = AppBackgroundPalette.WithAlpha(color, 0.26);
        _solidBrushes[role].Color = Color.FromArgb(255, color.R, color.G, color.B);
    }

    private void UpdateScrimColor()
    {
        _scrimBrush.Color = AppBackgroundPalette.WithAlpha(
            _shownBase,
            Math.Clamp(ScrimOpacity, 0, 0.9));
    }

    private static Color RoleColor(int role, Color primary, Color secondary, Color tertiary) =>
        (Math.Abs(role) % 3) switch
        {
            1 => secondary,
            2 => tertiary,
            _ => primary,
        };

    // ------------------------------------------------------------------
    // Пользовательские изображения и GIF
    // ------------------------------------------------------------------

    private void ResetCustomImage()
    {
        _loadedCustomSource = string.Empty;
        _customLoadAttempted = false;
        _staticImage = null;
        _gif = null;
        _gifFrameIndex = 0;
        _gifElapsedMs = 0;
    }

    private bool EnsureCustomImageLoaded()
    {
        var source = (CustomSource ?? string.Empty).Trim();
        if (_customLoadAttempted && string.Equals(_loadedCustomSource, source, StringComparison.OrdinalIgnoreCase))
        {
            return _staticImage is not null || _gif is { Frames.Length: > 0 };
        }

        _customLoadAttempted = true;
        _loadedCustomSource = source;
        _staticImage = null;
        _gif = null;
        _gifFrameIndex = 0;
        _gifElapsedMs = 0;

        if (source.Length == 0 || !File.Exists(source))
        {
            return false;
        }

        try
        {
            if (IsPreview)
            {
                // В плитке-превью анимация не нужна: только первый кадр 480 px.
                _staticImage = AppBackgroundImageLoader.LoadThumbnail(source, 480);
            }
            else if (AppBackgroundImageLoader.IsGif(source))
            {
                _gif = AppBackgroundImageLoader.TryLoadGif(source);
            }
            else
            {
                _staticImage = AppBackgroundImageLoader.LoadStatic(source, 2560);
            }
        }
        catch (Exception)
        {
            _staticImage = null;
            _gif = null;
        }

        return _staticImage is not null || _gif is { Frames.Length: > 0 };
    }

    private void StartGifTimer()
    {
        if (_gifTimer.IsEnabled)
        {
            return;
        }

        // Проверяем время кадров не чаще 60 Гц (анимация GIF и так медленнее),
        // а фактическое время берём из Stopwatch, чтобы не копить дрейф.
        _gifTimer.Interval = TimeSpan.FromMilliseconds(IsPreview ? 50 : 1000.0 / 60.0);
        _gifLastTicks = Stopwatch.GetTimestamp();
        _gifTimer.Start();
    }

    private void StopGifTimer()
    {
        if (_gifTimer.IsEnabled)
        {
            _gifTimer.Stop();
        }

        _gifLastTicks = 0;
    }

    private void GifTimer_Tick(object? sender, EventArgs e)
    {
        if (_gif is not { IsAnimated: true } gif)
        {
            StopGifTimer();
            return;
        }

        if (Window.GetWindow(this) is { WindowState: WindowState.Minimized })
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_gifLastTicks == 0)
        {
            _gifLastTicks = now;
            return;
        }

        var dtMs = (now - _gifLastTicks) * 1000.0 / Stopwatch.Frequency;
        _gifLastTicks = now;
        _gifElapsedMs = (_gifElapsedMs + Math.Clamp(dtMs, 0, 250)) % gif.TotalMs;
        var elapsed = 0.0;
        var index = 0;
        for (var i = 0; i < gif.DurationsMs.Length; i++)
        {
            elapsed += Math.Max(1, gif.DurationsMs[i]);
            index = i;
            if (_gifElapsedMs < elapsed)
            {
                break;
            }
        }

        if (index != _gifFrameIndex)
        {
            _gifFrameIndex = index;
            InvalidateVisual();
        }
    }

    private bool DrawCustom(DrawingContext dc, double w, double h)
    {
        BitmapSource? frame = null;
        if (_gif is { Frames.Length: > 0 } gif)
        {
            var index = UiAnimationSettings.ReduceAnimations ? 0 : _gifFrameIndex;
            frame = gif.Frames[index % gif.Frames.Length];
        }
        else if (_staticImage is not null)
        {
            frame = _staticImage;
        }

        if (frame is null || frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
        {
            return false;
        }

        DrawImageFilled(dc, frame, w, h);
        return true;
    }

    private static void DrawImageFilled(DrawingContext dc, BitmapSource image, double w, double h)
    {
        var iw = image.PixelWidth;
        var ih = image.PixelHeight;
        var scale = Math.Max(w / iw, h / ih);
        var drawWidth = iw * scale;
        var drawHeight = ih * scale;
        var dx = (w - drawWidth) / 2.0;
        var dy = (h - drawHeight) / 2.0;

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        dc.PushTransform(new TranslateTransform(dx, dy));
        dc.DrawImage(image, new Rect(0, 0, drawWidth, drawHeight));
        dc.Pop();
        dc.Pop();
    }

    // ------------------------------------------------------------------
    // Статичные шаблоны и обычный/свой фон (OnRender)
    // ------------------------------------------------------------------

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var mode = AppBackgroundTemplates.NormalizeMode(Mode);
        if (mode == AppBackgroundTemplates.ModeAnimated)
        {
            return;
        }

        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0.5 || h <= 0.5)
        {
            return;
        }

        var radius = Math.Max(0, Math.Min(CornerRadius.TopLeft, Math.Min(w, h) / 2.0));
        var clipped = radius > 0.1;
        if (clipped)
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), radius, radius));
        }

        RenderStaticOrCustom(dc, w, h, mode);

        if (clipped)
        {
            dc.Pop();
        }
    }

    private void RenderStaticOrCustom(DrawingContext dc, double w, double h, string mode)
    {
        var baseColor = Color.FromArgb(255, _shownBase.R, _shownBase.G, _shownBase.B);
        dc.DrawRectangle(SolidBrush(baseColor, 1), null, new Rect(0, 0, w, h));

        if (mode == AppBackgroundTemplates.ModePlain)
        {
            return;
        }

        if (mode == AppBackgroundTemplates.ModeCustom)
        {
            if (EnsureCustomImageLoaded() && DrawCustom(dc, w, h))
            {
                DrawStaticScrim(dc, w, h);
            }

            return;
        }

        var template = AppBackgroundTemplates.NormalizeTemplate(Template, mode);
        DrawStaticTemplateBase(dc, w, h, baseColor, template);

        switch (template)
        {
            case "waves":
                DrawStaticWaves(dc, w, h);
                break;
            case "contours":
                DrawContours(dc, w, h);
                break;
            case "shards":
                DrawShards(dc, w, h);
                break;
            default:
                DrawStaticGlow(dc, w, h);
                break;
        }

        DrawStaticScrim(dc, w, h);
    }

    private void DrawStaticScrim(DrawingContext dc, double w, double h)
    {
        var opacity = Math.Clamp(ScrimOpacity, 0, 0.9);
        if (opacity <= 0.001)
        {
            return;
        }

        var color = Color.FromArgb(255, _shownBase.R, _shownBase.G, _shownBase.B);
        dc.DrawRectangle(SolidBrush(color, opacity), null, new Rect(0, 0, w, h));
    }

    private void DrawStaticTemplateBase(DrawingContext dc, double w, double h, Color baseColor, string template)
    {
        var primaryTint = template == "glow" ? 0.075 : 0.055;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.Mix(baseColor, _shownAccent, primaryTint), 0));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.Mix(baseColor, _shownSecondary, 0.085), 1));
        brush.Freeze();
        dc.DrawRectangle(brush, null, new Rect(0, 0, w, h));
    }

    private void DrawStaticGlow(DrawingContext dc, double w, double h)
    {
        var max = Math.Max(w, h);
        DrawStaticGlowBlob(dc, 0, w * 0.15, h * 0.22, max * 0.72, 0.44);
        DrawStaticGlowBlob(dc, 1, w * 0.88, h * 0.82, max * 0.64, 0.35);
        DrawStaticGlowBlob(dc, 2, w * 0.58, h * 0.04, max * 0.44, 0.25);
    }

    private void DrawStaticGlowBlob(DrawingContext dc, int role, double cx, double cy, double size, double opacity)
    {
        var color = RoleColor(role, _shownAccent, _shownSecondary, _shownTertiary);
        var brush = CreateStaticGlowBrush(color);
        dc.PushOpacity(Math.Clamp(opacity, 0, 1));
        dc.DrawEllipse(brush, null, new Point(cx, cy), size / 2, size / 2);
        dc.Pop();
    }

    private static RadialGradientBrush CreateStaticGlowBrush(Color color)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
        };
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 1.0), 0.0));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.44), 0.42));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.0), 1.0));
        brush.Freeze();
        return brush;
    }

    private void DrawStaticWaves(DrawingContext dc, double w, double h)
    {
        var max = Math.Max(w, h);
        DrawStaticGlowBlob(dc, 0, w * 0.18, h * 0.24, max * 0.58, 0.34);
        DrawStaticGlowBlob(dc, 1, w * 0.86, h * 0.74, max * 0.56, 0.28);
        DrawStaticWaveLayers(dc, w, h, startY: 0.36, stepY: 0.135, count: 4, amplitude: 0.060, topAlpha: 0.27);
    }

    private void DrawStaticWaveLayers(
        DrawingContext dc,
        double w,
        double h,
        double startY,
        double stepY,
        int count,
        double amplitude,
        double topAlpha)
    {
        const int samples = 80;
        for (var layer = 0; layer < count; layer++)
        {
            var baseY = h * (startY + layer * stepY);
            var amp = h * amplitude * (1 - layer * 0.12);
            var color = RoleColor(layer, _shownAccent, _shownSecondary, _shownTertiary);
            var phase = layer * 1.35;
            var freq1 = 0.85 + layer * 0.22;
            var freq2 = 1.65 + layer * 0.18;

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                for (var i = 0; i <= samples; i++)
                {
                    var x = -8 + (w + 16) * i / samples;
                    var t = x / Math.Max(1, w) * 2.0 * Math.PI;
                    var y = baseY + amp * Math.Sin(t * freq1 + phase)
                            + amp * 0.34 * Math.Sin(t * freq2 - phase * 0.55 + layer * 0.8);
                    var point = new Point(x, y);
                    if (i == 0)
                    {
                        ctx.BeginFigure(point, isFilled: true, isClosed: true);
                    }
                    else
                    {
                        ctx.LineTo(point, isStroked: true, isSmoothJoin: true);
                    }
                }

                ctx.LineTo(new Point(w + 8, h + 8), isStroked: true, isSmoothJoin: false);
                ctx.LineTo(new Point(-8, h + 8), isStroked: true, isSmoothJoin: false);
            }

            geometry.Freeze();

            var fill = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
            };
            var startOpacity = topAlpha * (layer == 0 ? 0.86 : 1.0);
            fill.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, startOpacity), 0));
            fill.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, startOpacity * 0.44), 0.36));
            fill.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.015), 1));
            fill.Freeze();
            dc.DrawGeometry(fill, FrozenPen(color, 0.28, 1.2), geometry);
        }
    }

    private void DrawContours(DrawingContext dc, double w, double h)
    {
        var max = Math.Max(w, h);
        DrawStaticGlowBlob(dc, 0, w * 0.80, h * 0.70, max * 0.58, 0.32);
        DrawStaticGlowBlob(dc, 1, w * 0.20, h * 0.22, max * 0.52, 0.24);

        var center = new Point(w * 0.81, h * 0.73);
        var step = Math.Min(w, h) * 0.052;
        var maxRadius = Math.Sqrt(w * w + h * h) * 1.05;
        var count = Math.Max(12, (int)(maxRadius / step));
        var rotation = -16.0 * Math.PI / 180.0;
        var cosR = Math.Cos(rotation);
        var sinR = Math.Sin(rotation);
        const int segments = 96;

        for (var ring = 0; ring < count; ring++)
        {
            var radius = step * (ring + 1) * 0.94;
            var strong = ring % 5 == 0;
            var color = strong
                ? RoleColor(ring / 5, _shownAccent, _shownSecondary, _shownTertiary)
                : _shownAccent;
            var pen = FrozenPen(color, strong ? 0.30 : 0.10, strong ? 1.25 : 1.0);

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                for (var i = 0; i < segments; i++)
                {
                    var t = i * 2.0 * Math.PI / segments;
                    var modulation = 1.0
                                      + 0.070 * Math.Sin(t * 3.0 + ring * 0.12)
                                      + 0.034 * Math.Cos(t * 5.0 - ring * 0.07 + 0.8);
                    var r = radius * modulation;
                    var lx = Math.Cos(t) * r * 0.62;
                    var ly = Math.Sin(t) * r;
                    var point = new Point(
                        center.X + lx * cosR - ly * sinR,
                        center.Y + lx * sinR + ly * cosR);
                    if (i == 0)
                    {
                        ctx.BeginFigure(point, isFilled: false, isClosed: true);
                    }
                    else
                    {
                        ctx.LineTo(point, isStroked: true, isSmoothJoin: true);
                    }
                }
            }

            geometry.Freeze();
            dc.DrawGeometry(null, pen, geometry);
        }
    }

    private void DrawShards(DrawingContext dc, double w, double h)
    {
        var max = Math.Max(w, h);
        DrawStaticGlowBlob(dc, 0, w * 0.20, h * 0.26, max * 0.62, 0.36);
        DrawStaticGlowBlob(dc, 1, w * 0.82, h * 0.76, max * 0.58, 0.30);
        DrawStaticGlowBlob(dc, 2, w * 0.55, h * 0.50, max * 0.36, 0.18);

        foreach (var shard in Shards)
        {
            var cx = shard.Cx * w;
            var cy = shard.Cy * h;
            var sw = shard.Width * max;
            var sh = shard.Length * max;
            var color = RoleColor(shard.ColorIndex, _shownAccent, _shownSecondary, _shownTertiary);
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0.25),
            };
            brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, shard.Alpha), 0));
            brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, shard.Alpha * 0.36), 0.55));
            brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.025), 1));
            brush.Freeze();
            var pen = FrozenPen(color, 0.24, 1.1);

            dc.PushTransform(new RotateTransform(shard.Angle, cx, cy));
            dc.DrawRoundedRectangle(brush, pen, new Rect(cx - sw / 2, cy - sh / 2, sw, sh), sw / 2, sw / 2);
            dc.Pop();
        }
    }

    private static readonly Shard[] Shards =
    [
        new(0.12, 0.22, 0.95, 0.100, -32, 0, 0.22),
        new(0.34, 0.80, 0.80, 0.055, -32, 1, 0.16),
        new(0.68, 0.28, 1.05, 0.120, -32, 2, 0.18),
        new(0.88, 0.76, 0.95, 0.080, -32, 0, 0.20),
        new(0.52, 0.06, 0.62, 0.035, -32, 1, 0.22),
        new(0.03, 0.72, 0.55, 0.040, -32, 2, 0.20),
        new(0.98, 0.12, 0.50, 0.028, -32, 1, 0.24),
    ];

    private static SolidColorBrush SolidBrush(Color color, double opacity)
    {
        var brush = new SolidColorBrush(AppBackgroundPalette.WithAlpha(color, opacity));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double opacity, double thickness)
    {
        var pen = new Pen(SolidBrush(color, opacity), thickness);
        pen.Freeze();
        return pen;
    }

    private readonly record struct Shard(
        double Cx,
        double Cy,
        double Length,
        double Width,
        double Angle,
        int ColorIndex,
        double Alpha);
}
