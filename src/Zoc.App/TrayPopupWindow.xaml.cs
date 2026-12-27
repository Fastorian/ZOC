using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Data;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class TrayPopupWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly Action _showMain;
    private readonly Action _exit;
    private readonly ObservableCollection<LauncherItem> _appsItems = new();
    private readonly HashSet<GameRow> _trackedGames = new();
    private readonly HashSet<ServiceTileRow> _trackedServices = new();
    private readonly DispatcherTimer _appsFilterDebounce;
    private bool _appsOpen;
    private bool _appsLoading;
    private bool _appsLoadRequested;
    private bool _appsWarmed;
    private bool _appsAnimating;
    private bool _appsRebuildPending;
    private bool _appsRefreshScheduled;
    private bool _appsFilterPending;
    private double _collapsedHeight;
    private double _appsOpenReserve = AppsReserveHeight;
    private string _lastAppliedSearch = string.Empty;
    private string _appsSearch = string.Empty;
    private bool _gameMenuOpen;
    private bool _playlistDialogOpen;
    private bool _traySpectrum;
    private const double AppsReserveHeight = 372;
    private static string _lastStatusKey = "WarningBrush";
    private static bool _lastWarpServiceInstalled;
    private static bool _lastWarpServiceRunning;
    private static bool _lastWarpServiceKnown;
    private static string[]? _lastValues;
    private static DateTime _statusSeededUtc = DateTime.MinValue;

    private bool? _warpConnected;
    private bool _warpInstalled;
    private bool _warpServiceInstalled;
    private bool _warpServiceRunning;
    private bool _warpProcessRunning;
    private bool _zapretRunning;
    private bool _zapretConfigured;
    private bool _internetOk;
    private bool _warpError;
    private bool _zapretError;
    private bool _refreshing;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private bool _closing;
    private bool _activated;
    private DateTime _shownAt = DateTime.UtcNow;
    private bool _anchorReady;
    private bool _repositioning;
    private double _anchorLeft;
    private double _anchorTop;
    private double _anchorRight;
    private double _anchorBottom;

    public TrayPopupWindow(MainViewModel viewModel, Action showMain, Action exit)
    {
        _viewModel = viewModel;
        _showMain = showMain;
        _exit = exit;

        InitializeComponent();
        TrayPlayer.IsVisibleChanged += TrayPlayer_IsVisibleChanged;
        if (TrayPlayer.IsVisible)
        {
            TrayPlayer.Opacity = 1;
            TrayPlayerShift.Y = 0;
        }
        Closed += (_, _) => DisableTraySpectrum();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                if (TrayPlayer.IsVisible)
                {
                    EnableTraySpectrum();
                }
            }
            else
            {
                DisableTraySpectrum();
            }
        };
        _appsFilterDebounce = new DispatcherTimer(
            DispatcherPriority.Background,
            Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _appsFilterDebounce.Tick += (_, _) =>
        {
            _appsFilterDebounce.Stop();
            ApplyAppsFilter();
        };
        Closed += (_, _) => _appsFilterDebounce.Stop();
        _viewModel.Telegram.PropertyChanged += Telegram_PropertyChanged;
        Closed += (_, _) => _viewModel.Telegram.PropertyChanged -= Telegram_PropertyChanged;
        _viewModel.Warp.PropertyChanged += Warp_PropertyChanged;
        Closed += (_, _) => _viewModel.Warp.PropertyChanged -= Warp_PropertyChanged;
        ThemeService.ThemeChanged += Theme_Changed;
        Closed += (_, _) => ThemeService.ThemeChanged -= Theme_Changed;

        // Сразу показываем оформление последнего известного состояния,
        // чтобы во время проверки не мелькал «старый» поп-ап.
        CardBorder.BorderBrush = ThemeBrushes.Get(_lastStatusKey);
        WarpServiceButton.Visibility = _lastWarpServiceKnown || _lastWarpServiceInstalled
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_lastWarpServiceKnown)
        {
            WarpServiceButton.Content = _lastWarpServiceRunning
                ? "Остановить службу WARP"
                : "Запустить службу WARP";
        }

        Activated += (_, _) => _activated = true;
        PreviewMouseDown += Window_PreviewMouseDown;
        Closed += (_, _) => Mouse.Capture(null);
        SizeChanged += (_, _) => RepositionIfAnchored();
        PlaceRoughlyAtCorner();
        _viewModel.Games.Games.CollectionChanged += Games_CollectionChanged;
        foreach (var game in _viewModel.Games.Games)
        {
            TrackGame(game);
        }

        _viewModel.Dashboard.Services.CollectionChanged += Services_CollectionChanged;
        foreach (var service in _viewModel.Dashboard.Services)
        {
            TrackService(service);
        }

        Closed += (_, _) => DetachGames();
        Closed += (_, _) => DetachServices();
        StatusRows = new ObservableCollection<TrayStatusRow>
        {
            new("Интернет:"),
            new("WARP:"),
            new("zapret:"),
            new("Telegram:"),
        };

        if (_lastValues is { Length: 4 })
        {
            for (var i = 0; i < 4; i++)
            {
                StatusRows[i].Value = _lastValues[i];
            }

            ApplySeededDots();
            ApplySeededActions();
        }

        AppsView = CollectionViewSource.GetDefaultView(_appsItems);
        AppsView.Filter = FilterApp;
        RebuildApps();

        DataContext = this;

        // Прогреваем панель сразу при создании скрытого окна, чтобы первый
        // клик не создавал элементы и не запускал компоновку в анимации.
        WarmupAppsPanel();
    }

    public ICollectionView AppsView { get; }

    /// <summary>Заранее известные значения для мгновенного показа без «проверки…».</summary>
    public static void SeedValues(string internet, string warp, string zapret, string telegram)
    {
        _lastValues = [internet, warp, zapret, telegram];
        _statusSeededUtc = DateTime.UtcNow;
    }

    private void TrayWaveform_SeekStart(object sender, MouseButtonEventArgs e) =>
        _viewModel.Music.Player.BeginSeek();

    private void TrayWaveform_SeekEnd(object sender, MouseButtonEventArgs e) =>
        _viewModel.Music.Player.EndSeek();

    private void TrayWaveform_LostMouseCapture(object sender, MouseEventArgs e) =>
        _viewModel.Music.Player.EndSeek();

    private void ApplySeededDots()
    {
        if (_lastValues is not { Length: 4 })
        {
            return;
        }

        var success = ThemeBrushes.Get("SuccessBrush");
        var warning = ThemeBrushes.Get("WarningBrush");
        StatusRows[0].DotBrush = _lastValues[0].Contains(
            "работает", StringComparison.OrdinalIgnoreCase) ? success : warning;
        StatusRows[1].DotBrush = _lastValues[1].Contains(
            "подключ", StringComparison.OrdinalIgnoreCase) ? success : warning;
        StatusRows[2].DotBrush = _lastValues[2].Contains(
            "работает", StringComparison.OrdinalIgnoreCase) ? success : warning;
        StatusRows[3].DotBrush = _lastValues[3].Contains(
            "работает", StringComparison.OrdinalIgnoreCase) ? success : warning;
    }

    private void ApplySeededActions()
    {
        if (_lastValues is not { Length: 4 })
        {
            return;
        }

        var warp = _lastValues[1];
        var zapret = _lastValues[2];
        var telegram = _lastValues[3];

        var warpKnown = !warp.Contains("не установ", StringComparison.OrdinalIgnoreCase)
                        && !warp.Contains("неизвест", StringComparison.OrdinalIgnoreCase)
                        && !warp.Contains("недоступ", StringComparison.OrdinalIgnoreCase);
        var warpConnected = warp.Contains("подключ", StringComparison.OrdinalIgnoreCase);

        WarpButton.Content = warpConnected ? "Отключить WARP" : "Подключить WARP";
        WarpButton.IsEnabled = warpKnown;
        RepairWarpButton.IsEnabled = warpKnown;
        WarpServiceButton.IsEnabled = warpKnown;

        var telegramRunning = telegram.Contains("работает", StringComparison.OrdinalIgnoreCase);
        TelegramButton.Content = telegramRunning ? "Выключить TGProxy" : "Включить TGProxy";
        TelegramButton.IsEnabled = true;

        var zapretConfigured = !zapret.Contains("не настроен", StringComparison.OrdinalIgnoreCase)
                               && !zapret.Contains("не найден", StringComparison.OrdinalIgnoreCase)
                               && !zapret.Contains("недоступ", StringComparison.OrdinalIgnoreCase);
        var zapretRunning = zapret.Contains("работает", StringComparison.OrdinalIgnoreCase);
        StopZapretButton.Content = zapretRunning ? "Выключить zapret" : "Запустить zapret";
        StopZapretButton.IsEnabled = zapretConfigured;
        StopZapretButton.Style = (Style)FindResource(
            zapretRunning ? "DangerButton" : "GhostButton");
    }

    /// <summary>Заранее наполняет поп-ап данными, пока он скрыт.</summary>
    public async Task WarmupAsync()
    {
        // Библиотеку игр здесь не трогаем: она грузится лениво при первом
        // открытии панели приложений или вкладки «Игры». Иначе старт тянет
        // скан лаунчеров, обложки, CO-OP-каталог, Nexus/Thunderstore и поиск адресов.
        var recentlySeeded = _lastValues is not null
                             && (DateTime.UtcNow - _statusSeededUtc).TotalSeconds < 10;
        if (recentlySeeded)
        {
            _lastRefreshUtc = _statusSeededUtc;
        }

        if (!recentlySeeded)
        {
            await RefreshAsync();
        }
    }


    public ObservableCollection<TrayStatusRow> StatusRows { get; }
    public WarpViewModel Warp => _viewModel.Warp;
    public MusicViewModel Music => _viewModel.Music;
    public MusicPlayerViewModel Player => _viewModel.Music.Player;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        BeginShow();
    }

    private async void BeginShow()
    {
        _shownAt = DateTime.UtcNow;
        _closing = false;
        ApplySeededActions();

        // В скрытом окне после загрузки игр метрики могли измениться.
        // В свёрнутом состоянии панель приложений не должна занимать место,
        // даже если прогрев успел временно показать её для замера.
        if (!_appsOpen)
        {
            AppsPanel.Visibility = Visibility.Collapsed;
            AppsPanel.MaxHeight = 0;
            AppsPanel.Height = double.NaN;
            AppsPanel.Opacity = 0;
        }

        if (!_appsOpen)
        {
            Height = Math.Min(
                _collapsedHeight > 100 ? _collapsedHeight : Height,
                AvailableWindowHeight());
            UpdateLayout();
            FitPopupToCard();
            if (Height > 100)
            {
                _collapsedHeight = Math.Ceiling(Height);
            }
        }

        PositionNearTray();


        // Окно показываем сразу, но с мягким появлением снизу.
        Opacity = 1;
        if (CardBorder.RenderTransform is not TranslateTransform slide)
        {
            slide = new TranslateTransform(0, 10);
            CardBorder.RenderTransform = slide;
            CardBorder.RenderTransformOrigin = new Point(0.5, 1);
        }

        BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        slide.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

        ForceForeground();
        Activate();
        Focus();
        _activated = IsActive;
        Mouse.Capture(this, CaptureMode.SubTree);

        // Быстрый запрос службы WARP: кнопка сразу получает правильную подпись,
        // ещё до полной проверки интернета и zapret.
        try
        {
            var warpService = await WarpService.GetDaemonServiceAsync();
            _lastWarpServiceInstalled = warpService.Installed;
            _lastWarpServiceRunning = warpService.Running;
            _warpProcessRunning = WinService.ProcessRunning("warp-svc.exe");
            _lastWarpServiceKnown = true;
            WarpServiceButton.Visibility = warpService.Installed || _warpProcessRunning
                ? Visibility.Visible
                : Visibility.Collapsed;
            WarpServiceButton.Content = warpService.Running || _warpProcessRunning
                ? "Остановить службу WARP"
                : "Запустить службу WARP";
        }
        catch (Exception)
        {
            // Состояние уточнится в RefreshAsync.
        }

        if (!_appsAnimating)
        {
            // Кнопка службы WARP могла появиться/исчезнуть и изменить высоту.
            UpdateLayout();
            FitPopupToCard();
            if (!_appsOpen && Height > 100)
            {
                _collapsedHeight = Math.Ceiling(Height);
            }
        }

        if ((DateTime.UtcNow - _lastRefreshUtc).TotalSeconds > 15)
        {
            _ = RefreshAsync();
        }
    }

    private void Games_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // ObservableCollection.Clear() приходит как Reset без OldItems.
            foreach (var row in _trackedGames.ToList())
            {
                UntrackGame(row);
            }

            foreach (var row in _viewModel.Games.Games)
            {
                TrackGame(row);
            }
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (GameRow row in e.OldItems)
                {
                    UntrackGame(row);
                }
            }

            if (e.NewItems is not null)
            {
                foreach (GameRow row in e.NewItems)
                {
                    TrackGame(row);
                }
            }
        }

        ScheduleAppsRefresh();
    }

    private void TrackGame(GameRow game)
    {
        if (_trackedGames.Add(game))
        {
            game.PropertyChanged += Game_PropertyChanged;
        }
    }

    private void UntrackGame(GameRow game)
    {
        if (_trackedGames.Remove(game))
        {
            game.PropertyChanged -= Game_PropertyChanged;
        }
    }

    private void Game_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(GameRow.Cover) or nameof(GameRow.Name)))
        {
            return;
        }

        if (sender is not GameRow game)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateGameTile(game, e.PropertyName)));
            return;
        }

        UpdateGameTile(game, e.PropertyName);
    }

    private void UpdateGameTile(GameRow game, string? propertyName)
    {
        if (_closing)
        {
            return;
        }

        var item = _appsItems.FirstOrDefault(app => ReferenceEquals(app.Game, game));
        item?.RefreshSource();

        if (propertyName == nameof(GameRow.Name))
        {
            AppsView.Refresh();
            _lastAppliedSearch = _appsSearch;
            UpdateAppsEmptyState();
        }
    }

    private void Services_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var row in _trackedServices.ToList())
            {
                UntrackService(row);
            }

            foreach (var row in _viewModel.Dashboard.Services)
            {
                TrackService(row);
            }
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (ServiceTileRow row in e.OldItems)
                {
                    UntrackService(row);
                }
            }

            if (e.NewItems is not null)
            {
                foreach (ServiceTileRow row in e.NewItems)
                {
                    TrackService(row);
                }
            }
        }

        ScheduleAppsRefresh();
    }

    private void TrackService(ServiceTileRow service)
    {
        if (_trackedServices.Add(service))
        {
            service.PropertyChanged += Service_PropertyChanged;
        }
    }

    private void UntrackService(ServiceTileRow service)
    {
        if (_trackedServices.Remove(service))
        {
            service.PropertyChanged -= Service_PropertyChanged;
        }
    }

    private void Service_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ServiceTileRow.IconImage) or nameof(ServiceTileRow.Name)))
        {
            return;
        }

        if (sender is not ServiceTileRow service)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateServiceTile(service)));
            return;
        }

        UpdateServiceTile(service);
    }

    private void UpdateServiceTile(ServiceTileRow service)
    {
        if (_closing)
        {
            return;
        }

        var item = _appsItems.FirstOrDefault(app => ReferenceEquals(app.Service, service));
        item?.RefreshSource();
    }

    private void DetachServices()
    {
        _viewModel.Dashboard.Services.CollectionChanged -= Services_CollectionChanged;
        foreach (var service in _trackedServices.ToList())
        {
            UntrackService(service);
        }
    }

    private void ScheduleAppsRefresh()
    {
        if (_appsRefreshScheduled)
        {
            return;
        }

        _appsRefreshScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _appsRefreshScheduled = false;
            if (_closing)
            {
                return;
            }

            if (_appsAnimating)
            {
                _appsRebuildPending = true;
                return;
            }

            RebuildApps();
            if (_appsOpen)
            {
                UpdateLayout();
                FitPopupToCard();
            }
            else if (!IsVisible)
            {
                WarmupAppsPanel();
            }
        }), DispatcherPriority.Background);
    }

    private void DetachGames()
    {
        _viewModel.Games.Games.CollectionChanged -= Games_CollectionChanged;
        foreach (var game in _trackedGames.ToList())
        {
            UntrackGame(game);
        }
    }

    private void RebuildApps()
    {
        if (_appsAnimating)
        {
            _appsRebuildPending = true;
            return;
        }

        _appsItems.Clear();

        foreach (var game in _viewModel.Games.Games)
        {
            var background = game.Cover is null
                ? ThemeBrushes.Get("AccentBrush")
                : ThemeBrushes.Get("TileBrush");
            _appsItems.Add(new LauncherItem(
                game.Name,
                game.Initial,
                background,
                game.Cover,
                game));
        }

        foreach (var service in _viewModel.Dashboard.Services)
        {
            _appsItems.Add(new LauncherItem(
                service.Name,
                service.Icon,
                service.IconBackground,
                service.IconImage,
                null,
                service));
        }

        AppsView.Refresh();
        _lastAppliedSearch = _appsSearch;
        UpdateAppsEmptyState();
        _appsWarmed = false;
    }

    /// <summary>
    /// Прогрев панели: один раз создаёт элементы, обложки и текстовые блоки,
    /// чтобы первое раскрытие не тратило время на генерацию шаблонов.
    /// </summary>
    private void WarmupAppsPanel()
    {
        if (_appsWarmed || _appsOpen || IsVisible || Content is not FrameworkElement root)
        {
            return;
        }

        try
        {
            AppsPanel.Visibility = Visibility.Collapsed;
            AppsPanel.MaxHeight = 0;
            AppsPanel.Opacity = 0;

            root.Measure(new Size(Width, double.PositiveInfinity));
            var collapsed = root.DesiredSize.Height;
            if (collapsed > 100 && !double.IsInfinity(collapsed))
            {
                _collapsedHeight = Math.Ceiling(collapsed);
            }

            var reserve = _collapsedHeight + AppsReserveHeight;
            AppsPanel.Visibility = Visibility.Visible;
            AppsPanel.MaxHeight = AppsReserveHeight;
            AppsPanel.Opacity = 0;
            root.Measure(new Size(Width, reserve));
            root.Arrange(new Rect(0, 0, Width, reserve));
            root.UpdateLayout();

            AppsPanel.Visibility = Visibility.Collapsed;
            AppsPanel.MaxHeight = 0;
            AppsPanel.Opacity = 0;
            root.Measure(new Size(Width, double.PositiveInfinity));
            root.Arrange(new Rect(0, 0, Width, _collapsedHeight));
            _appsWarmed = true;

            if (_collapsedHeight > 100)
            {
                Height = _collapsedHeight;
            }
        }
        catch (Exception)
        {
            // Прогрев не критичен: панель всё равно откроется.
        }
    }

    private bool FilterApp(object item)
    {
        if (item is not LauncherItem app)
        {
            return false;
        }

        return _appsSearch.Length == 0
               || app.Name.Contains(_appsSearch, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateAppsEmptyState()
    {
        AppsEmptyText.Visibility = _appsOpen && !_appsAnimating && AppsView.IsEmpty
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ApplyAppsFilter()
    {
        if (_closing)
        {
            return;
        }

        if (string.Equals(_appsSearch, _lastAppliedSearch, StringComparison.Ordinal))
        {
            UpdateAppsEmptyState();
            return;
        }

        AppsView.Refresh();
        _lastAppliedSearch = _appsSearch;
        UpdateAppsEmptyState();
    }

    private void AppsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_appsAnimating)
        {
            return;
        }

        if (_appsOpen)
        {
            HideAppsPanel();
            return;
        }

        if (_appsRebuildPending)
        {
            _appsRebuildPending = false;
            RebuildApps();
        }

        OpenAppsPanel();

        if (!_appsLoadRequested)
        {
            _ = EnsureAppsLoadedAsync();
        }
    }

    private async Task EnsureAppsLoadedAsync()
    {
        if (_appsLoading)
        {
            return;
        }

        _appsLoading = true;
        _appsLoadRequested = true;
        try
        {
            await _viewModel.Games.EnsureLoadedAsync();
            if (_closing)
            {
                return;
            }

            if (_appsAnimating)
            {
                _appsRebuildPending = true;
                return;
            }

            RebuildApps();
            if (_appsOpen)
            {
                UpdateLayout();
                FitPopupToCard();
            }
            else
            {
                WarmupAppsPanel();
            }
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Warn("Приложения: " + ex.Message);
        }
        finally
        {
            _appsLoading = false;
        }
    }

    private void AppsHide_Click(object sender, RoutedEventArgs e) => HideAppsPanel();

    private void AppsSearchClear_Click(object sender, RoutedEventArgs e)
    {
        AppsSearchBox.Text = string.Empty;
        AppsSearchBox.Focus();
    }

    private void AppsSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _appsSearch = AppsSearchBox.Text.Trim();
        AppsSearchClearButton.Visibility = _appsSearch.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Во время раскрытия не пересобираем список: иначе иконки
        // перескакивают прямо в анимации. Применим фильтр после неё.
        if (_appsAnimating)
        {
            _appsFilterPending = true;
            return;
        }

        // Небольшая задержка склеивает быстрый ввод в одно обновление.
        _appsFilterDebounce.Stop();
        _appsFilterDebounce.Start();
    }

    private void OpenAppsPanel()
    {
        if (_appsOpen || _appsAnimating)
        {
            return;
        }

        _appsOpen = true;
        _appsAnimating = true;
        _appsFilterPending = false;

        // Если в поле остался прошлый запрос, применяем его до замера высоты.
        ApplyAppsFilter();

        if (_collapsedHeight <= 100)
        {
            var width = CardBorder.ActualWidth > 1
                ? CardBorder.ActualWidth
                : Math.Max(1, Width - 16);
            CardBorder.Measure(new Size(width, double.PositiveInfinity));
            var collapsed = CardBorder.DesiredSize.Height;
            if (collapsed > 100)
            {
                _collapsedHeight = Math.Ceiling(collapsed + 16);
            }
        }

        // Не выпускаем раскрытую карточку за пределы рабочей области:
        // на маленьких экранах и при 125% панель должна скроллиться, а не уходить за край.
        var maxWindowHeight = AvailableWindowHeight();
        var panelMargin = AppsPanel.Margin.Top + AppsPanel.Margin.Bottom;
        var availablePanel = Math.Max(
            120,
            maxWindowHeight - _collapsedHeight - panelMargin);
        _appsOpenReserve = Math.Min(AppsReserveHeight, availablePanel);

        // На время анимации окно получает запас по высоте (включая margin
        // панели). Карточка прижата к низу, поэтому окно не меняет
        // размер и позицию в каждом кадре, а в конце не дёргается на 6 px.
        AppsPanel.Height = _appsOpenReserve;
        Height = Math.Min(
            _collapsedHeight + _appsOpenReserve + panelMargin,
            maxWindowHeight);
        UpdateLayout();
        PositionNearTray(refreshLayout: false);

        AppsPanel.Visibility = Visibility.Visible;
        AppsPanel.MaxHeight = 0;
        AppsPanel.Opacity = 0;

        var open = new DoubleAnimation(0, _appsOpenReserve, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        open.Completed += (_, _) => CompleteOpenAppsPanel();
        AppsPanel.BeginAnimation(MaxHeightProperty, open);
        AppsPanel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

        Dispatcher.BeginInvoke(
            new Action(() => AppsSearchBox.Focus()),
            DispatcherPriority.Input);
    }

    private void CompleteOpenAppsPanel()
    {
        _appsAnimating = false;
        if (_closing || !IsVisible)
        {
            return;
        }

        AppsPanel.MaxHeight = _appsOpenReserve;
        AppsPanel.BeginAnimation(MaxHeightProperty, null);
        AppsPanel.Opacity = 1;
        AppsPanel.BeginAnimation(OpacityProperty, null);
        AppsPanel.Height = _appsOpenReserve;

        FitPopupToCard();

        if (_appsFilterPending)
        {
            _appsFilterPending = false;
            ApplyAppsFilter();
        }

        UpdateAppsEmptyState();
        ApplyPendingAppsRebuild();
    }

    private void HideAppsPanel()
    {
        if (!_appsOpen || _appsAnimating)
        {
            return;
        }

        _appsOpen = false;
        _appsAnimating = true;

        // Окно уже имеет высоту раскрытой карточки: за время анимации
        // его размер не меняется, поэтому сворачивание идёт плавно.
        FitPopupToCard();

        var from = Math.Max(1, AppsPanel.ActualHeight);
        var close = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        close.Completed += (_, _) => CompleteCloseAppsPanel();
        AppsPanel.BeginAnimation(MaxHeightProperty, close);
        AppsPanel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(AppsPanel.Opacity, 0, TimeSpan.FromMilliseconds(165))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });
    }

    private void CompleteCloseAppsPanel()
    {
        _appsAnimating = false;
        if (_closing)
        {
            return;
        }

        AppsPanel.Visibility = Visibility.Collapsed;
        AppsPanel.Height = double.NaN;
        AppsPanel.MaxHeight = 0;
        AppsPanel.BeginAnimation(MaxHeightProperty, null);
        AppsPanel.Opacity = 0;
        AppsPanel.BeginAnimation(OpacityProperty, null);

        if (_collapsedHeight > 100)
        {
            Height = _collapsedHeight;
        }

        UpdateLayout();
        PositionNearTray(refreshLayout: false);
        UpdateAppsEmptyState();
        ApplyPendingAppsRebuild();
    }

    private bool IsCursorInsidePopup()
    {
        try
        {
            GetCursorPos(out var cursor);
            var point = new Point(cursor.X, cursor.Y);
            if (PresentationSource.FromVisual(this)?.CompositionTarget is { } composition)
            {
                point = composition.TransformFromDevice.Transform(point);
            }

            return point.X >= Left
                   && point.X <= Left + ActualWidth
                   && point.Y >= Top
                   && point.Y <= Top + ActualHeight;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private double AvailableWindowHeight()
    {
        var workHeight = _anchorReady
            ? _anchorBottom - _anchorTop
            : SystemParameters.WorkArea.Height;
        return Math.Max(240, workHeight - 24);
    }

    private void FitPopupToCard()
    {
        if (_closing)
        {
            return;
        }

        // ActualHeight карточки ограничен текущей высотой окна, поэтому
        // для роста (например, после очистки поиска) измеряем желаемую высоту.
        var width = CardBorder.ActualWidth > 1
            ? CardBorder.ActualWidth
            : Math.Max(1, Width - 16);
        CardBorder.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Min(CardBorder.DesiredSize.Height + 16, AvailableWindowHeight());
        if (height > 100 && Math.Abs(Height - height) > 0.5)
        {
            Height = Math.Ceiling(height);
            UpdateLayout();
            if (_anchorReady)
            {
                PositionNearTray(refreshLayout: false);
            }
        }
    }

    private void ApplyPendingAppsRebuild()
    {
        if (!_appsRebuildPending || _closing)
        {
            return;
        }

        _appsRebuildPending = false;
        RebuildApps();
        if (_appsOpen)
        {
            UpdateLayout();
            FitPopupToCard();
        }
    }

    private void LauncherItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LauncherItem item })
        {
            return;
        }

        if (item.Game is { } game)
        {
            ShowGameMenu(sender as FrameworkElement ?? this, game);
            return;
        }

        if (item.Service is { } service)
        {
            OpenService(service);
        }
    }

    private void LauncherItem_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LauncherItem { Game: { } game } })
        {
            e.Handled = true;
            ShowGameMenu(sender as FrameworkElement ?? this, game);
        }
    }

    private void ShowGameMenu(FrameworkElement target, GameRow game)
    {
        var menu = new ContextMenu();
        menu.Items.Add(GameMenuItem("Запустить с обходом", async () =>
        {
            await _viewModel.Games.LaunchWithBypassFromTrayAsync(game);
        }));
        menu.Items.Add(GameMenuItem("Запустить", () =>
        {
            _viewModel.Games.LaunchGameFromTray(game);
            return Task.CompletedTask;
        }));

        if (game.HasMods)
        {
            var hasInstalledMods = false;
            try
            {
                hasInstalledMods = _viewModel.Games.GetInstalledMods(game).Count > 0;
            }
            catch (Exception)
            {
                // Список модов недоступен — не показываем запуск с модами.
            }

            if (hasInstalledMods)
            {
                menu.Items.Add(GameMenuItem("Запустить с модами", async () =>
                {
                    var message = await _viewModel.Games.LaunchWithModsFromTrayAsync(game);
                    _viewModel.Journal.Muted(message);
                }));
            }
        }

        if (game.HasCoopMods
            && game.CoopMods.Any(mod => _viewModel.Games.IsCoopModInstalled(mod)))
        {
            menu.Items.Add(GameMenuItem("Запустить с CO-OP", async () =>
            {
                var message = await _viewModel.Games.LaunchWithCoopFromTrayAsync(game);
                _viewModel.Journal.Muted(message);
            }));
        }

        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint;

        // Меню открываем слева от панели, а не поверх её плиток:
        // так оно не перекрывается Topmost-поп-апом.
        var anchor = target.PointToScreen(new Point(0, target.ActualHeight));
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } composition)
        {
            anchor = composition.TransformFromDevice.Transform(anchor);
        }

        menu.HorizontalOffset = Math.Max(
            SystemParameters.VirtualScreenLeft + 8,
            anchor.X - 184);
        menu.VerticalOffset = Math.Min(
            anchor.Y,
            SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 180);

        _gameMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            _gameMenuOpen = false;
            if (_closing || !IsVisible)
            {
                return;
            }

            if (!IsCursorInsidePopup())
            {
                Close();
                return;
            }

            Mouse.Capture(this, CaptureMode.SubTree);
        };
        menu.IsOpen = true;
    }

    private static MenuItem GameMenuItem(string header, Func<Task> action)
    {
        var item = new MenuItem { Header = header };
        item.Click += async (_, _) =>
        {
            try
            {
                await action();
            }
            catch (Exception)
            {
                // Ошибка уже показана соответствующей командой.
            }
        };
        return item;
    }

    private void OpenService(ServiceTileRow service)
    {
        try
        {
            var target = DesktopAppLauncher.Open(
                service.Key,
                service.Name,
                service.IsCustom,
                service.SiteUrl);
            if (target == "не удалось открыть")
            {
                _viewModel.Journal.Warn($"{service.Name}: не удалось открыть.");
            }
            else
            {
                _viewModel.Journal.Muted($"{service.Name}: открыто ({target}).");
            }

            HideAppsPanel();
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Warn("Приложения: " + ex.Message);
        }
    }

    private void ForceForeground()
    {
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                SetForegroundWindow(handle);
            }
        }
        catch (Exception)
        {
            // Активация не критична: окно всё равно Topmost.
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var position = e.GetPosition(CardBorder);
        if (position.X < 0 || position.Y < 0
            || position.X > CardBorder.ActualWidth || position.Y > CardBorder.ActualHeight)
        {
            Mouse.Capture(null);
            Close();
        }
    }

    private void TrayPlayer_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (TrayPlayer.IsVisible && IsVisible)
        {
            EnableTraySpectrum();
            TrayPlayer.Opacity = 0;
            TrayPlayerShift.Y = 8;
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            TrayPlayer.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            TrayPlayerShift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            Dispatcher.BeginInvoke(new Action(FitPopupToCard), DispatcherPriority.Loaded);
        }
        else
        {
            DisableTraySpectrum();
            Dispatcher.BeginInvoke(new Action(FitPopupToCard), DispatcherPriority.Loaded);
        }
    }

    private void EnableTraySpectrum()
    {
        if (_traySpectrum || !Player.HasTrack)
        {
            return;
        }

        _traySpectrum = true;
        Player.EnableSpectrum();
    }

    private void DisableTraySpectrum()
    {
        if (!_traySpectrum)
        {
            return;
        }

        _traySpectrum = false;
        Player.DisableSpectrum();
    }

    private async void TrayPlaylist_Click(object sender, RoutedEventArgs e)
    {
        _playlistDialogOpen = true;
        try
        {
            await Player.AddCurrentToPlaylistAsync();
        }
        finally
        {
            _playlistDialogOpen = false;
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_closing || !_activated || _gameMenuOpen || _playlistDialogOpen)
        {
            return;
        }

        // На некоторых ПК окно теряет фокус сразу после показа из-за ограничений
        // foreground-активации. Не закрываем поп-ап в первые 600 мс.
        var delay = 600 - (int)(DateTime.UtcNow - _shownAt).TotalMilliseconds;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (delay > 0)
            {
                await Task.Delay(delay);
            }

            if (!_closing && IsVisible && !IsActive && !_playlistDialogOpen)
            {
                Close();
            }
        }), DispatcherPriority.Background);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _closing = true;
        base.OnClosing(e);
    }

    private void PlaceRoughlyAtCorner()
    {
        try
        {
            var work = SystemParameters.WorkArea;
            Left = Math.Max(work.Left, work.Right - Width - 12);
            Top = Math.Max(work.Top, work.Bottom - Math.Min(620, work.Height) - 12);
        }
        catch (Exception)
        {
            // Первичное приближение: точная позиция будет в Loaded.
        }
    }

    private void RepositionIfAnchored()
    {
        if (!_anchorReady || _repositioning)
        {
            return;
        }

        _repositioning = true;
        try
        {
            PositionNearTray(refreshLayout: false);
        }
        finally
        {
            _repositioning = false;
        }
    }

    private void PositionNearTray(bool refreshLayout = true)
    {
        try
        {
            if (refreshLayout)
            {
                UpdateLayout();
            }

            if (!_anchorReady)
            {
                GetCursorPos(out var cursor);
                var monitor = MonitorFromPoint(
                    new NativePoint { X = cursor.X, Y = cursor.Y },
                    2);
                var work = GetWorkArea(monitor);
                var scaleX = 1.0;
                var scaleY = 1.0;

                try
                {
                    if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY) == 0)
                    {
                        scaleX = Math.Max(1, dpiX) / 96.0;
                        scaleY = Math.Max(1, dpiY) / 96.0;
                    }
                }
                catch (Exception)
                {
                    // Остаёмся в DIP-координатах 100%.
                }

                _anchorLeft = work.Left / scaleX;
                _anchorTop = work.Top / scaleY;
                _anchorRight = work.Right / scaleX;
                _anchorBottom = work.Bottom / scaleY;
                _anchorReady = true;
            }

            var left = _anchorRight - Width - 12;
            var top = _anchorBottom - ActualHeight - 12;

            Left = Math.Max(_anchorLeft, left);
            Top = Math.Max(_anchorTop, top);
        }
        catch (Exception)
        {
            // Позиционирование не критично.
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(
        IntPtr monitor,
        int dpiType,
        out uint dpiX,
        out uint dpiY);

    private static NativeRect GetWorkArea(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                return info.rcWork;
            }
        }

        return new NativeRect
        {
            Left = 0,
            Top = 0,
            Right = GetSystemMetrics(0),
            Bottom = GetSystemMetrics(1),
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    private Task? _refreshTask;
    private bool _refreshRequested;

    private Task RefreshAsync()
    {
        if (_refreshing)
        {
            // Не возвращаем уже завершённый Task: после действия нужен
            // повторный снимок, иначе кнопки покажут состояние до операции.
            _refreshRequested = true;
            return _refreshTask ?? Task.CompletedTask;
        }

        _refreshTask = RunRefreshLoopAsync();
        return _refreshTask;
    }

    private async Task RunRefreshLoopAsync()
    {
        _refreshing = true;
        try
        {
            do
            {
                _refreshRequested = false;
                await RefreshOnceAsync();
            }
            while (_refreshRequested && !_closing);
        }
        finally
        {
            _refreshing = false;
            _refreshTask = null;
        }
    }

    private async Task RefreshOnceAsync()
    {
        try
        {
            if (_lastValues is null)
            {
                StatusRows[0].Value = "проверка…";
                StatusRows[0].DotBrush = ThemeBrushes.Get("MutedBrush");
                StatusRows[1].Value = "проверка…";
                StatusRows[1].DotBrush = ThemeBrushes.Get("MutedBrush");
                StatusRows[2].Value = "проверка…";
                StatusRows[2].DotBrush = ThemeBrushes.Get("MutedBrush");
                WarpButton.IsEnabled = false;
                WarpServiceButton.IsEnabled = false;
                RepairWarpButton.IsEnabled = false;
                StopZapretButton.IsEnabled = false;
            }

            _internetOk = false;
            _warpInstalled = false;
            _warpConnected = null;
            _warpError = false;
            _warpServiceInstalled = false;
            _warpServiceRunning = false;
            _warpProcessRunning = false;
            _zapretRunning = false;
            _zapretConfigured = false;
            _zapretError = false;

            await Task.WhenAll(
                CheckInternetAsync(),
                CheckWarpAsync(),
                CheckZapretAsync());

            _lastWarpServiceInstalled = _warpServiceInstalled;
            _lastWarpServiceRunning = _warpServiceRunning;
            _lastWarpServiceKnown = true;
            _warpProcessRunning = WinService.ProcessRunning("warp-svc.exe");

            WarpServiceButton.Visibility = _warpServiceInstalled || _warpProcessRunning
                ? Visibility.Visible
                : Visibility.Collapsed;
            WarpServiceButton.Content = _warpServiceRunning || _warpProcessRunning
                ? "Остановить службу WARP"
                : "Запустить службу WARP";
            WarpServiceButton.IsEnabled = _warpServiceInstalled || _warpProcessRunning;
            RepairWarpButton.IsEnabled = _warpInstalled;

            if (!_zapretConfigured)
            {
                StopZapretButton.IsEnabled = false;
                StopZapretButton.Content = "zapret не настроен";
                StopZapretButton.Style = (Style)FindResource("GhostButton");
            }
            else
            {
                StopZapretButton.IsEnabled = true;
                StopZapretButton.Content = _zapretRunning ? "Выключить zapret" : "Запустить zapret";
                StopZapretButton.Style = (Style)FindResource(
                    _zapretRunning ? "DangerButton" : "AccentButton");
            }

            UpdateTelegramUi();
            _lastValues = StatusRows.Select(row => row.Value).ToArray();

            UpdateStatusBorder();
            _lastRefreshUtc = DateTime.UtcNow;
        }
        finally
        {
            if (!_closing && !_appsAnimating)
            {
                FitPopupToCard();
                if (!_appsOpen && Height > 100)
                {
                    _collapsedHeight = Math.Ceiling(Height);
                }
            }
        }
    }

    private async Task CheckInternetAsync()
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync("1.1.1.1", 443);
            var completed = await Task.WhenAny(connect, Task.Delay(3000));
            var ok = completed == connect && connect.IsCompletedSuccessfully;
            _internetOk = ok;
            StatusRows[0].Value = ok ? "работает" : "нет связи";
            StatusRows[0].DotBrush = ThemeBrushes.Get(ok ? "SuccessBrush" : "DangerBrush");
        }
        catch (Exception)
        {
            _internetOk = false;
            StatusRows[0].Value = "нет связи";
            StatusRows[0].DotBrush = ThemeBrushes.Get("DangerBrush");
        }
    }

    private async Task CheckWarpAsync()
    {
        try
        {
            var warpService = await WarpService.GetDaemonServiceAsync();
            _warpServiceInstalled = warpService.Installed;
            _warpServiceRunning = warpService.Running;

            var warp = await WarpService.GetStatusAsync();
            _warpInstalled = warp.Installed;
            _warpConnected = warp.Connected;
            WarpButton.IsEnabled = warp.Installed;

            if (!warp.Installed)
            {
                StatusRows[1].Value = "не установлен";
                StatusRows[1].DotBrush = ThemeBrushes.Get("MutedBrush");
            }
            else if (!_warpServiceRunning)
            {
                StatusRows[1].Value = "служба остановлена";
                StatusRows[1].DotBrush = ThemeBrushes.Get("WarningBrush");
            }
            else if (warp.Connected == true)
            {
                StatusRows[1].Value = "подключён" + (string.IsNullOrEmpty(warp.ModeLabel) ? string.Empty : $" · {warp.ModeLabel}");
                StatusRows[1].DotBrush = ThemeBrushes.Get("SuccessBrush");
            }
            else
            {
                StatusRows[1].Value = "отключён";
                StatusRows[1].DotBrush = ThemeBrushes.Get("WarningBrush");
            }

            WarpButton.Content = warp.Connected == true ? "Отключить WARP" : "Подключить WARP";
            WarpButton.Style = (Style)FindResource(
                warp.Connected == true ? "GhostButton" : "AccentButton");
        }
        catch (Exception ex)
        {
            _warpError = true;
            WarpButton.IsEnabled = false;
            StatusRows[1].Value = "ошибка";
            StatusRows[1].DotBrush = ThemeBrushes.Get("DangerBrush");
            _viewModel.Journal.Error("Трей/WARP: " + ex.Message);
        }
    }

    private async Task CheckZapretAsync()
    {
        try
        {
            var zapret = new ZapretService(_viewModel.Settings.ZapretDir);
            _zapretConfigured = zapret.IsValid;
            if (!zapret.IsValid)
            {
                _zapretRunning = false;
                StatusRows[2].Value = "не настроен";
                StatusRows[2].DotBrush = ThemeBrushes.Get("DangerBrush");
            }
            else
            {
                var status = await zapret.GetStatusAsync();
                _zapretRunning = status.Service.Running || status.WinwsPids.Count > 0;
                StatusRows[2].Value = _zapretRunning ? "работает" : "остановлен";
                StatusRows[2].DotBrush = ThemeBrushes.Get(_zapretRunning ? "SuccessBrush" : "WarningBrush");
            }
        }
        catch (Exception ex)
        {
            _zapretError = true;
            _zapretRunning = false;
            StatusRows[2].Value = "ошибка";
            StatusRows[2].DotBrush = ThemeBrushes.Get("DangerBrush");
            _viewModel.Journal.Error("Трей/zapret: " + ex.Message);
        }
    }

    private void UpdateStatusBorder()
    {
        var key = !_internetOk || _warpError || _zapretError
            ? "DangerBrush"
            : _warpConnected == true && _zapretRunning
                ? "SuccessBrush"
                : "WarningBrush";

        _lastStatusKey = key;
        CardBorder.BorderBrush = ThemeBrushes.Get(key);
    }

    private async void Warp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_warpConnected == true)
            {
                await _viewModel.Warp.DisconnectFromTrayAsync();
            }
            else
            {
                await _viewModel.Warp.ConnectFromTrayAsync();
            }

            _ = _viewModel.Dashboard.RefreshAsync();
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private async void RepairWarp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.Warp.RepairFromTrayAsync();
            _ = _viewModel.Dashboard.RefreshAsync();
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private void Warp_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(WarpViewModel.IsBusy) or nameof(WarpViewModel.BusyText)))
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closing || !IsVisible)
            {
                return;
            }

            UpdateLayout();
            FitPopupToCard();
        }), DispatcherPriority.Background);
    }

    private void Theme_Changed(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        CardBorder.BorderBrush = ThemeBrushes.Get(_lastStatusKey);
        RebuildApps();

        if (_appsOpen)
        {
            UpdateLayout();
            FitPopupToCard();
        }
        else if (!IsVisible)
        {
            WarmupAppsPanel();
        }
    }

    private void Telegram_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TelegramViewModel.IsRunning)
            or nameof(TelegramViewModel.IsBusy))
        {
            var app = Application.Current;
            if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(UpdateTelegramUi));
            }
            else
            {
                UpdateTelegramUi();
            }
        }
    }

    private void UpdateTelegramUi()
    {
        if (StatusRows.Count < 4)
        {
            return;
        }

        var telegram = _viewModel.Telegram;
        var telegramRunning = telegram.IsRunning;
        var telegramBusy = telegram.IsBusy;
        StatusRows[3].Value = telegramRunning
            ? "работает"
            : telegramBusy ? "запускается…" : "остановлен";
        StatusRows[3].DotBrush = ThemeBrushes.Get(
            telegramRunning ? "SuccessBrush" : "WarningBrush");
        TelegramButton.Content = telegramRunning ? "Выключить TGProxy" : "Включить TGProxy";
        TelegramButton.IsEnabled = !telegramBusy;
        if (_lastValues is { Length: 4 })
        {
            _lastValues[3] = StatusRows[3].Value;
        }
    }

    private async void Telegram_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.Telegram.ToggleFromTrayAsync();
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Error("Telegram: " + ex.Message);
            MessageBox.Show(ex.Message, "TGProxy", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private async void WarpService_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var stop = _warpServiceRunning || _warpProcessRunning || WinService.ProcessRunning("warp-svc.exe");
            var message = stop
                ? await WarpService.ForceStopDaemonAsync()
                : await WarpService.SetDaemonServiceRunningAsync(true);
            _viewModel.Journal.Ok(message);
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Error("Служба WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
        await _viewModel.Warp.RefreshAsync();
    }

    private async void StopZapret_Click(object sender, RoutedEventArgs e)
    {
        if (!_zapretConfigured)
        {
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            MessageBox.Show(
                "Для управления zapret нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            var zapret = new ZapretService(_viewModel.Settings.ZapretDir);
            string message;

            if (_zapretRunning)
            {
                var status = await zapret.GetStatusAsync();
                if (status.Service.Running)
                {
                    message = await zapret.StopServiceAsync(ignoreErrors: true);
                }
                else
                {
                    var stopped = await zapret.StopWinwsAsync();
                    message = stopped ? "winws.exe остановлен." : "winws.exe уже остановлен.";
                }
            }
            else
            {
                var service = await zapret.GetServiceAsync();
                if (service.Installed)
                {
                    message = await zapret.StartServiceAsync();
                }
                else
                {
                    var strategy = await PickStrategyAsync(zapret);
                    await zapret.StandaloneStartAsync(strategy);
                    message = $"zapret запущен (стратегия «{strategy}»).";
                }
            }

            _viewModel.Journal.Ok(message);
        }
        catch (Exception ex)
        {
            _viewModel.Journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Zapret", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private static async Task<string> PickStrategyAsync(ZapretService zapret)
    {
        var names = zapret.GetStrategies().Select(item => item.Name).ToList();
        if (names.Count == 0)
        {
            throw new ZapretException("В папке zapret не найдено ни одной стратегии (*.bat).");
        }

        var installed = await zapret.GetInstalledStrategyAsync();
        var match = names.FirstOrDefault(name =>
            name.Equals(installed ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        return names.FirstOrDefault(name =>
                   name.StartsWith("general (games", StringComparison.OrdinalIgnoreCase))
               ?? names.FirstOrDefault(name => name.Equals("general", StringComparison.OrdinalIgnoreCase))
               ?? names[0];
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        _showMain();
        Close();
    }

    private void Games_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.NavigateTo("games");
        _showMain();
        Close();
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => _exit();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
