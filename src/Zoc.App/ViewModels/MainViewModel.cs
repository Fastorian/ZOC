using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public enum LogFilterMode
{
    All,
    Errors,
    Actions,
}

public sealed class MainViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly StatusService _status;

    private NavItem? _selectedNav;
    private object? _currentPage;
    private string _pageTitle = "Обзор";
    private string _pageSubtitle = "Состояние и быстрые действия";
    private string _headerStatus = "zapret: —  ·  WARP: —";
    private LogFilterMode _logFilterMode = LogFilterMode.All;
    private string _logSearchText = string.Empty;
    private bool _logExpanded;
    private bool _narrowLayout;
    private bool _shortLayout;
    private bool _sidebarCollapsed;
    private bool _suppressNavVisibilitySave;
    private double? _logHeightOverride;
    private double? _logHeightBeforeHide;
    private readonly DispatcherTimer _logSearchTimer;
    private readonly System.Windows.Media.ScaleTransform _uiScaleTransform = new(1, 1);
    private string _zapretDirSnapshot = string.Empty;

    public MainViewModel(AppSettings settings, Journal journal, StatusService status)
    {
        _settings = settings;
        _journal = journal;
        _status = status;
        _zapretDirSnapshot = settings.ZapretDir;
        _sidebarCollapsed = settings.SidebarCollapsed;
        if (settings.JournalHidden)
        {
            _logHeightOverride = 0;
        }

        OperationManager.Current.Attach(journal);
        ThemeService.ThemeChanged += (_, _) => OnPropertyChanged(nameof(IsMimoseTheme));
        ApplyUiScale(settings.UiScale, notify: false);

        NavItems = new ObservableCollection<NavItem>
        {
            new("overview", "Обзор", "Состояние и быстрые действия", "\uE80F",
                "Главный экран: состояние компонентов и быстрые действия."),
            new("zapret", "Zapret", "Стратегии, служба и программа", "\uE945",
                "Стратегии обхода, тестирование, служба Windows и обновление zapret."),
            new("games", "Игры", "Подбор стратегий для игр", "\uE7FC",
                "Библиотека игр, автоподбор стратегии и запуск с фильтром."),
            new("hosts", "Hosts", "Файл hosts Windows", "\uE774",
                "Просмотр и редактирование hosts, шаблоны и резервные копии."),
            new("dns", "DNS", "Настройка DNS-серверов", "\uE946",
                "DNS Cloudflare, Google, AdGuard и сброс кэша."),
            new("warp", "WARP", "MASQUE, режимы и починка", "\uE753",
                "Подключение, режимы WARP и починка MASQUE."),
            new("telegram", "Telegram", "Прокси через WebSocket", "\uE724",
                "Локальный MTProto-прокси Telegram через WebSocket."),
            new("music", "Музыка", "Треки и плейлисты", "\uE8D6",
                "Любимые треки, плейлисты, поиск и управление музыкой."),
            new("network", "Сеть", "Сброс сети и сетевые службы", "\uE8AB",
                "Сброс Winsock/TCP-IP, очистка ARP и сетевые исправления."),
            new("storage", "Хранилище", "Кэш, обложки и моды", "\uE7B8",
                "Занятое место, очистка кэша треков, обложек, модов и кооп-модов."),
            new("cleanup", "Очистка и службы", "Temp, драйверы и службы Windows", "\uE74D",
                "Очистка временных файлов, кэша обновлений и отключение служб Windows."),
            new("converter", "\u041a\u043e\u043d\u0432\u0435\u0440\u0442\u0435\u0440", "\u0424\u0430\u0439\u043b\u043e\u0432\u044b\u0439 \u043a\u043e\u043d\u0432\u0435\u0440\u0442\u0435\u0440", "\uE8B5", "\u041a\u0440\u0443\u0433\u043e\u0432\u043e\u0435 \u043c\u0435\u043d\u044e, \u0448\u0430\u0431\u043b\u043e\u043d\u044b \u0438 \u043a\u043e\u043d\u0432\u0435\u0440\u0442\u0430\u0446\u0438\u044f \u0444\u0430\u0439\u043b\u043e\u0432."),
            new("settings", "Настройки", "Внешний вид и поведение", "\uE713",
                "Тема, масштаб, хоткеи, трей и обновления."),
        };

        ApplyNavOrder(settings.NavOrder);
        AllNavItemsView = new ListCollectionView(NavItems);

        Zapret = new ZapretViewModel(settings, journal, NavigateTo);
        Telegram = new TelegramViewModel(settings, journal);
        Music = new MusicViewModel(settings, journal, () => NavigateTo("music"));
        DiscordRpc = new DiscordRpcService(settings, Music.Player);
        DiscordRpc.RefreshConfiguration();
        Converter = new ConverterViewModel(settings);
        Storage = new StorageViewModel(settings);
        Cleanup = new CleanupViewModel(journal);
        Dashboard = new DashboardViewModel(settings, journal, status, Zapret, Telegram, NavigateTo);
        Dashboard.HeaderChanged += text => HeaderStatus = text;
        Dns = new DnsViewModel(settings, journal);
        Warp = new WarpViewModel(
            settings,
            journal,
            () => Zapret.SelectedStrategy?.Name ?? string.Empty);
        Hosts = new HostsViewModel(settings, journal);
        Net = new NetViewModel(journal);
        SettingsPage = new SettingsViewModel(
            settings,
            journal,
            ApplySettingsChanged,
            () => HotkeysChanged?.Invoke(),
            DiscordRpc,
            Music.Player.Background,
            Music);
        Zapret.Settings = SettingsPage;
        Games = new GamesViewModel(settings, journal);

        NavItemsView = CollectionViewSource.GetDefaultView(NavItems);
        NavItemsView.Filter = item => item is NavItem nav && nav.IsVisible;

        var hiddenNav = new HashSet<string>(
            settings.HiddenNavItems ?? new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        foreach (var item in NavItems)
        {
            item.IsVisible = !hiddenNav.Contains(item.Key);
            item.PropertyChanged += NavItem_PropertyChanged;
        }

        if (!NavItems.Any(item => item.IsVisible))
        {
            NavItems[0].IsVisible = true;
        }

        NavItemsView.Refresh();

        ModeOptions = new ObservableCollection<OptionRow>
        {
            new("normal", "Обычный"),
            new("compact", "Компактный"),
        };
        UpdateModeOptions();

        LogView = CollectionViewSource.GetDefaultView(journal.Entries);
        LogView.Filter = FilterLog;
        _logSearchTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _logSearchTimer.Tick += (_, _) =>
        {
            _logSearchTimer.Stop();
            LogView.Refresh();
        };

        _logExpanded = settings.LogExpanded;
        IsAdmin = WindowsNative.IsAdmin();

        SetCompactModeCommand = new RelayCommand(parameter => SetCompactMode(parameter as string == "compact"));
        CopyLogCommand = new RelayCommand(CopyLog);
        ClearLogCommand = new RelayCommand(ClearLog);
        SaveLogCommand = new RelayCommand(SaveLog);
        ToggleSidebarCommand = new RelayCommand(ToggleSidebar);
        HideJournalCommand = new RelayCommand(HideJournal);
        ShowJournalCommand = new RelayCommand(ShowJournal);
        ShowAllNavItemsCommand = new RelayCommand(ShowAllNavItems);

        SelectedNav = NavItems.FirstOrDefault(item => item.IsVisible) ?? NavItems[0];

        var startTab = (_settings.StartTab ?? string.Empty).Trim();
        var startItem = NavItems.FirstOrDefault(item =>
            item.Key.Equals(startTab, StringComparison.OrdinalIgnoreCase));
        if (startItem is not null)
        {
            if (!startItem.IsVisible)
            {
                startItem.IsVisible = true;
            }

            SelectedNav = startItem;
        }
    }

    private void ApplyNavOrder(List<string>? order)
    {
        if (order is null || order.Count == 0)
        {
            return;
        }

        var ordered = new List<NavItem>();
        foreach (var key in order)
        {
            var item = NavItems.FirstOrDefault(nav =>
                nav.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (item is not null && !ordered.Contains(item))
            {
                ordered.Add(item);
            }
        }

        foreach (var item in NavItems)
        {
            if (ordered.Contains(item))
            {
                continue;
            }

            if (item.Key == "cleanup")
            {
                // Новый раздел не был сохранён в старом порядке — ставим его перед
                // конвертером и настройками, а не в самый конец списка.
                var anchorIndex = ordered.FindIndex(nav => nav.Key is "converter" or "settings");
                if (anchorIndex >= 0)
                {
                    ordered.Insert(anchorIndex, item);
                }
                else
                {
                    ordered.Add(item);
                }
            }
            else if (item.Key == "converter")
            {
                var settingsIndex = ordered.FindIndex(nav => nav.Key == "settings");
                if (settingsIndex >= 0)
                {
                    ordered.Insert(settingsIndex, item);
                }
                else
                {
                    ordered.Add(item);
                }
            }
            else
            {
                ordered.Add(item);
            }
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var current = NavItems.IndexOf(ordered[i]);
            if (current >= 0 && current != i)
            {
                NavItems.Move(current, i);
            }
        }
    }

    public void MoveNavItem(NavItem source, NavItem target, bool after)
    {
        if (ReferenceEquals(source, target))
        {
            return;
        }

        var from = NavItems.IndexOf(source);
        var to = NavItems.IndexOf(target);
        if (from < 0 || to < 0)
        {
            return;
        }

        var insert = to + (after ? 1 : 0);
        if (from < insert)
        {
            insert--;
        }

        insert = Math.Clamp(insert, 0, NavItems.Count - 1);
        NavItems.Move(from, insert);
        _settings.NavOrder = NavItems.Select(item => item.Key).ToList();
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить порядок разделов: " + ex.Message);
        }
    }

    private void NavItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressNavVisibilitySave)
        {
            return;
        }

        if (e.PropertyName != nameof(NavItem.IsVisible) || sender is not NavItem item)
        {
            return;
        }

        if (!item.IsVisible && !NavItems.Any(nav => nav.IsVisible))
        {
            // Не даём скрыть последний раздел.
            item.IsVisible = true;
            return;
        }

        _settings.HiddenNavItems = NavItems
            .Where(nav => !nav.IsVisible)
            .Select(nav => nav.Key)
            .ToList();

        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить видимость разделов: " + ex.Message);
        }

        NavItemsView.Refresh();

        if (SelectedNav is { IsVisible: false })
        {
            SelectedNav = NavItems.FirstOrDefault(nav => nav.IsVisible) ?? NavItems[0];
        }
    }

    public AppSettings Settings => _settings;
    public Journal Journal => _journal;
    public OperationManager Operation => OperationManager.Current;
    public DashboardViewModel Dashboard { get; }
    public TelegramViewModel Telegram { get; }
    public MusicViewModel Music { get; }
    public DiscordRpcService DiscordRpc { get; }
    public ConverterViewModel Converter { get; }
    public StorageViewModel Storage { get; }
    public CleanupViewModel Cleanup { get; }
    public ZapretViewModel Zapret { get; }
    public DnsViewModel Dns { get; }
    public WarpViewModel Warp { get; }
    public HostsViewModel Hosts { get; }
    public NetViewModel Net { get; }
    public SettingsViewModel SettingsPage { get; }
    public GamesViewModel Games { get; }
    public ICollectionView NavItemsView { get; }
    public ICollectionView AllNavItemsView { get; }
    public ObservableCollection<NavItem> NavItems { get; }
    public ObservableCollection<OptionRow> ModeOptions { get; }
    public ICollectionView LogView { get; }

    public bool IsAdmin { get; }

    public bool IsMimoseTheme => ThemeService.Current == "mimose";

    public double SidebarWidth => _sidebarCollapsed
        ? 76
        : _narrowLayout
            ? 180
            : (_settings.CompactMode ? 190 : 244);

    public bool ShowSidebarText => !_sidebarCollapsed;
    public HorizontalAlignment SidebarContentAlignment =>
        _sidebarCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    public string SidebarToggleGlyph => _sidebarCollapsed ? "\uE76C" : "\uE76B";
    public string SidebarToggleText => _sidebarCollapsed ? "Развернуть" : "Свернуть";
    public string SidebarToggleHint => _sidebarCollapsed ? "Развернуть панель" : "Свернуть панель";

    public ScaleTransform UiScaleTransform => _uiScaleTransform;
    public int UiScale => NormalizeScale(_settings.UiScale);
    public event Action? UiScaleChanged;

    private static int NormalizeScale(int value) =>
        value is 75 or 90 or 100 or 110 or 125 ? value : 100;

    private void ApplyUiScale(int value, bool notify = true)
    {
        var scale = NormalizeScale(value) / 100.0;
        if (Math.Abs(_uiScaleTransform.ScaleX - scale) < 0.001)
        {
            return;
        }

        _uiScaleTransform.ScaleX = scale;
        _uiScaleTransform.ScaleY = scale;
        OnPropertyChanged(nameof(UiScale));
        if (notify)
        {
            UiScaleChanged?.Invoke();
        }
    }

    public bool IsNarrowLayout => _narrowLayout;
    public bool ShowSidebarTagline => !_narrowLayout && !_sidebarCollapsed;
    public bool ShowLogExtraButtons => !_narrowLayout;
    public double LogSearchWidth => _narrowLayout ? 150 : 240;

    /// <summary>Подстраивает боковую панель и журнал под фактический размер окна.</summary>
    public void UpdateLayout(double width, double height)
    {
        var scale = _uiScaleTransform.ScaleX > 0 ? _uiScaleTransform.ScaleX : 1;
        var logicalWidth = width / scale;
        var logicalHeight = height / scale;
        var narrow = logicalWidth > 0 && logicalWidth < 1120;
        var shortWindow = logicalHeight > 0 && logicalHeight < 760;

        if (narrow != _narrowLayout)
        {
            _narrowLayout = narrow;
            OnPropertyChanged(nameof(IsNarrowLayout));
            OnPropertyChanged(nameof(SidebarWidth));
            OnPropertyChanged(nameof(ShowSidebarTagline));
            OnPropertyChanged(nameof(ShowLogExtraButtons));
            OnPropertyChanged(nameof(LogSearchWidth));
        }

        if (shortWindow != _shortLayout)
        {
            _shortLayout = shortWindow;
            OnPropertyChanged(nameof(LogHeight));
        }
    }


    public string AdminBadgeText => IsAdmin ? "Администратор" : "Без администратора";
    public string AdminBadgeHint => IsAdmin
        ? "ZOC запущен с правами администратора: доступны все действия."
        : "Часть действий (hosts, DNS, zapret, службы) требует прав администратора. "
          + "Закройте ZOC и запустите ярлык через «Запуск от имени администратора».";
    public Brush AdminBadgeBackground => ThemeBrushes.Get(IsAdmin ? "BadgeAdminBgBrush" : "BadgeNoAdminBgBrush");
    public Brush AdminBadgeForeground => ThemeBrushes.Get(IsAdmin ? "BadgeAdminFgBrush" : "BadgeNoAdminFgBrush");

    public NavItem? SelectedNav
    {
        get => _selectedNav;
        set
        {
            if (Set(ref _selectedNav, value) && value is not null)
            {
                NavigateTo(value.Key);
            }
        }
    }

    public object? CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    public string PageTitle
    {
        get => _pageTitle;
        private set => Set(ref _pageTitle, value);
    }

    public string PageSubtitle
    {
        get => _pageSubtitle;
        private set => Set(ref _pageSubtitle, value);
    }

    public string HeaderStatus
    {
        get => _headerStatus;
        private set => Set(ref _headerStatus, value);
    }



    public bool LogExpanded
    {
        get => _logExpanded;
        private set
        {
            if (Set(ref _logExpanded, value))
            {
                OnPropertyChanged(nameof(LogHeight));
            }
        }
    }

    public double LogHeight => _logHeightOverride
        ?? (_shortLayout
            ? (LogExpanded ? 150 : 54)
            : (_settings.CompactMode
                ? (LogExpanded ? 220 : 72)
                : (LogExpanded ? 300 : 96)));

    public bool IsLogContentVisible => LogHeight > 0.5;

    public bool IsLogCollapsed => !IsLogContentVisible;

    public void SetLogHeight(double height)
    {
        _logHeightOverride = Math.Clamp(height, 0, 2000);
        OnPropertyChanged(nameof(LogHeight));
        OnPropertyChanged(nameof(IsLogContentVisible));
        OnPropertyChanged(nameof(IsLogCollapsed));

        var hidden = !IsLogContentVisible;
        if (_settings.JournalHidden != hidden)
        {
            _settings.JournalHidden = hidden;
            PersistLayoutSettings();
        }
    }

    private void ToggleSidebar()
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        _settings.SidebarCollapsed = _sidebarCollapsed;
        OnPropertyChanged(nameof(ShowSidebarText));
        OnPropertyChanged(nameof(ShowSidebarTagline));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(SidebarContentAlignment));
        OnPropertyChanged(nameof(SidebarToggleGlyph));
        OnPropertyChanged(nameof(SidebarToggleText));
        OnPropertyChanged(nameof(SidebarToggleHint));
        PersistLayoutSettings();
    }

    private void ShowAllNavItems()
    {
        _suppressNavVisibilitySave = true;
        foreach (var item in NavItems)
        {
            item.IsVisible = true;
        }

        _suppressNavVisibilitySave = false;
        _settings.HiddenNavItems.Clear();
        NavItemsView.Refresh();
        PersistLayoutSettings();
    }

    private void PersistLayoutSettings()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить состояние панели: " + ex.Message);
        }
    }

    private void HideJournal()
    {
        if (!IsLogContentVisible)
        {
            return;
        }

        _logHeightBeforeHide = LogHeight;
        SetLogHeight(0);
    }

    private void ShowJournal()
    {
        var height = _logHeightBeforeHide
                     ?? (_shortLayout
                         ? (LogExpanded ? 150 : 54)
                         : (_settings.CompactMode
                             ? (LogExpanded ? 220 : 72)
                             : (LogExpanded ? 300 : 96)));
        _logHeightBeforeHide = null;
        SetLogHeight(height);
    }
    public string LogSearchText
    {
        get => _logSearchText;
        set
        {
            if (Set(ref _logSearchText, value))
            {
                _logSearchTimer.Stop();
                _logSearchTimer.Start();
            }
        }
    }

    public LogFilterMode LogFilterMode
    {
        get => _logFilterMode;
        set
        {
            if (Set(ref _logFilterMode, value))
            {
                LogView.Refresh();
            }
        }
    }

    public ICommand SetCompactModeCommand { get; }
    public ICommand CopyLogCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand SaveLogCommand { get; }
    public ICommand ToggleSidebarCommand { get; }
    public ICommand HideJournalCommand { get; }
    public ICommand ShowJournalCommand { get; }
    public ICommand ShowAllNavItemsCommand { get; }

    public event Action? HotkeysChanged;

    public async Task PrewarmTrayAsync()
    {
        try
        {
            var snapshot = await _status.GetAsync(_settings);
            var internet = snapshot.Internet == true ? "работает" : "нет связи";
            var warp = !snapshot.WarpInstalled
                ? "не установлен"
                : !snapshot.WarpServiceRunning
                    ? "служба остановлена"
                    : snapshot.WarpConnected == true
                        ? "подключён"
                        : "отключён";
            var zapret = snapshot.ZapretRunning ? "работает" : "остановлен";
            var telegram = snapshot.TelegramServiceRunning ? "работает" : "остановлен";
            TrayPopupWindow.SeedValues(internet, warp, zapret, telegram);
        }
        catch (Exception)
        {
            // Предзагрузка поп-апа не критична.
        }
    }

    public void PauseBackgroundMonitoring()
    {
        Dashboard.PauseNetworkMonitoring();
        Warp.PauseServiceMonitoring();
        Telegram.PauseLiveMonitoring();
    }

    public void ResumeBackgroundMonitoring()
    {
        if (ReferenceEquals(CurrentPage, Dashboard))
        {
            Dashboard.ResumeNetworkMonitoring();
        }
        else if (ReferenceEquals(CurrentPage, Warp))
        {
            Warp.ResumeServiceMonitoring();
        }
        else if (ReferenceEquals(CurrentPage, Telegram))
        {
            Telegram.ResumeLiveMonitoring();
        }
    }

    private int _navigationGeneration;

    public void NavigateTo(string key)
    {
        var item = NavItems.FirstOrDefault(n => n.Key == key)
                   ?? NavItems.FirstOrDefault(n => n.IsVisible)
                   ?? NavItems[0];
        if (!item.IsVisible)
        {
            item.IsVisible = true;
        }

        _navigationGeneration++;
        if (!item.Key.Equals("overview", StringComparison.OrdinalIgnoreCase)
            && ReferenceEquals(CurrentPage, Dashboard))
        {
            // Не держим таймер графика, пока «Обзор» не открыт.
            Dashboard.PauseNetworkMonitoring();
        }

        if (!item.Key.Equals("warp", StringComparison.OrdinalIgnoreCase)
            && ReferenceEquals(CurrentPage, Warp))
        {
            Warp.PauseServiceMonitoring();
        }

        if (!item.Key.Equals("telegram", StringComparison.OrdinalIgnoreCase)
            && ReferenceEquals(CurrentPage, Telegram))
        {
            Telegram.PauseLiveMonitoring();
        }

        PageTitle = item.Key == "warp" ? "Cloudflare WARP" : item.Title;
        PageSubtitle = item.Subtitle;

        if (item.Key == "overview")
        {
            CurrentPage = Dashboard;
            _ = DeferredRefreshAsync(() => Dashboard.RefreshAsync());
        }
        else if (item.Key == "zapret")
        {
            CurrentPage = Zapret;
            Zapret.SelectSubTab("control");
            // Тяжёлую проверку запускаем после fade, чтобы не съедать анимацию.
            _ = DeferredRefreshAsync(() => Zapret.RefreshAsync());
        }
        else if (item.Key == "games")
        {
            CurrentPage = Games;
            _ = DeferredRefreshAsync(() => Games.EnsureLoadedAsync());
        }
        else if (item.Key == "dns")
        {
            CurrentPage = Dns;
            _ = DeferredRefreshAsync(() => Dns.RefreshAsync());
        }
        else if (item.Key == "warp")
        {
            CurrentPage = Warp;
            _ = DeferredRefreshAsync(() => Warp.RefreshAsync());
        }
        else if (item.Key == "telegram")
        {
            CurrentPage = Telegram;
            _ = DeferredRefreshAsync(() => Telegram.RefreshAsync());
        }
        else if (item.Key == "music")
        {
            CurrentPage = Music;
            _ = DeferredRefreshAsync(() => Music.EnsureLoadedAsync());
        }
        else if (item.Key == "hosts")
        {
            CurrentPage = Hosts;
            _ = DeferredRefreshAsync(() => Hosts.RefreshAsync());
        }
        else if (item.Key == "network")
        {
            CurrentPage = Net;
            _ = DeferredRefreshAsync(() => Net.RefreshAsync());
        }
        else if (item.Key == "storage")
        {
            CurrentPage = Storage;
            _ = DeferredRefreshAsync(() => Storage.RefreshAsync());
        }
        else if (item.Key == "cleanup")
        {
            CurrentPage = Cleanup;
            _ = DeferredRefreshAsync(() => Cleanup.RefreshAsync());
        }
        else if (item.Key == "converter")
        {
            CurrentPage = Converter;
        }
        else if (item.Key == "settings")
        {
            CurrentPage = SettingsPage;
        }

        if (ReferenceEquals(CurrentPage, Dashboard))
        {
            // Запускаем ETW/таймер «Интернета» после отрисовки страницы, чтобы
            // не тормозить переключение разделов и старт приложения.
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                Dashboard.ResumeNetworkMonitoring();
            }
            else
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    var window = Application.Current?.MainWindow;
                    if (ReferenceEquals(CurrentPage, Dashboard)
                        && (window is null || (window.IsVisible && window.WindowState != WindowState.Minimized)))
                    {
                        Dashboard.ResumeNetworkMonitoring();
                    }
                }), DispatcherPriority.ApplicationIdle);
            }
        }
        else if (ReferenceEquals(CurrentPage, Warp))
        {
            Warp.ResumeServiceMonitoring();
        }
        else if (ReferenceEquals(CurrentPage, Telegram))
        {
            Telegram.ResumeLiveMonitoring();
        }

        if (!ReferenceEquals(_selectedNav, item))
        {
            _selectedNav = item;
            OnPropertyChanged(nameof(SelectedNav));
        }
    }

    public object? GetPage(string key) => key switch
    {
        "overview" => Dashboard,
        "zapret" => Zapret,
        "games" => Games,
        "dns" => Dns,
        "warp" => Warp,
        "telegram" => Telegram,
        "music" => Music,
        "hosts" => Hosts,
        "network" => Net,
        "storage" => Storage,
        "cleanup" => Cleanup,
        "converter" => Converter,
        "settings" => SettingsPage,
        _ => null,
    };

    private async Task DeferredRefreshAsync(Func<Task> refresh)
    {
        // Даём странице отрисоваться и анимации перехода начаться раньше,
        // чем начнётся чтение файлов/сети для новой вкладки.
        var generation = _navigationGeneration;
        // Ждём завершения fade/slide-анимации перехода (190 мс), чтобы
        // обновление данных не совпадало с перерисовкой кадров анимации.
        await Task.Delay(240);
        if (generation != _navigationGeneration)
        {
            // Пользователь уже перешёл в другой раздел — не тратим ресурсы
            // на обновление покинутой страницы.
            return;
        }

        var mainWindow = Application.Current?.MainWindow;
        if (mainWindow is not null
            && (!mainWindow.IsVisible || mainWindow.WindowState == WindowState.Minimized))
        {
            // Свёрнутое/скрытое окно не обновляем зря; при возврате раздел
            // обновится при следующем входе.
            return;
        }

        try
        {
            await refresh();
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось обновить раздел: " + ex.Message);
        }
    }

    private void ApplySettingsChanged()
    {
        var previousTheme = ThemeService.Current;
        var previousAccent = ThemeService.CurrentAccent;
        var themeChanged = ThemeService.Apply(_settings);
        ThemeService.ApplyInterfaceTransparency(_settings.UiTransparency);
        var paletteChanged = themeChanged
                             && (!string.Equals(previousTheme, ThemeService.Current, StringComparison.OrdinalIgnoreCase)
                                 || !string.Equals(previousAccent, ThemeService.CurrentAccent, StringComparison.OrdinalIgnoreCase));
        ApplyUiScale(_settings.UiScale);
        UpdateModeOptions();
        OnPropertyChanged(nameof(AdminBadgeBackground));
        OnPropertyChanged(nameof(AdminBadgeForeground));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(LogHeight));
        OnPropertyChanged(nameof(Settings));
        NavItemsView.Refresh();
        SettingsPage.RefreshOptions();

        if (!string.Equals(_zapretDirSnapshot, _settings.ZapretDir, StringComparison.OrdinalIgnoreCase))
        {
            _zapretDirSnapshot = _settings.ZapretDir;
            SettingsPage.RefreshZapretLocation();
            _ = Zapret.RefreshAsync(force: true);
        }

        if (paletteChanged)
        {
            RefreshAfterThemeChange();
        }
    }

    /// <summary>
    /// Кисти статусов в моделях вычисляются из палитры, поэтому после смены
    /// темы их нужно перечитать. Делаем это только при реальной смене темы/акцента.
    /// </summary>
    private void RefreshAfterThemeChange()
    {
        _ = Dashboard.RefreshAsync();
        _ = Zapret.RefreshAsync();
        _ = Dns.RefreshAsync();
        _ = Warp.RefreshAsync();
        _ = Hosts.RefreshAsync();
    }



    private void SetCompactMode(bool compact)
    {
        _settings.CompactMode = compact;

        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить настройки: " + ex.Message);
        }

        _journal.Accent(_settings.CompactMode
            ? "Компактный режим включён."
            : "Обычный режим включён.");

        UpdateModeOptions();
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(LogHeight));
        OnPropertyChanged(nameof(Settings));
        NavItemsView.Refresh();
        SettingsPage.RefreshOptions();
    }

    private void UpdateModeOptions()
    {
        var current = _settings.CompactMode ? "compact" : "normal";
        foreach (var option in ModeOptions)
        {
            option.IsSelected = option.Key == current;
        }
    }

    private void CopyLog()
    {
        var text = BuildVisibleLogText();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
            _journal.Ok("Журнал скопирован в буфер обмена");
        }
        catch (Exception)
        {
            _journal.Warn("Не удалось скопировать журнал в буфер обмена.");
        }
    }

    private void ClearLog()
    {
        _journal.Entries.Clear();
        _journal.Muted("Журнал очищен.");
    }

    private void SaveLog()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить журнал",
            InitialDirectory = AppPaths.DataDir,
            FileName = "zapret-gui.log",
            DefaultExt = ".log",
            Filter = "Журнал (*.log)|*.log|Все файлы (*.*)|*.*",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, BuildVisibleLogText(), new UTF8Encoding(false));
            AppPaths.OpenInExplorer(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Error("Не удалось сохранить журнал: " + ex.Message);
        }
    }

    private string BuildVisibleLogText()
    {
        var builder = new StringBuilder();
        foreach (var item in LogView.Cast<JournalEntry>())
        {
            builder.Append('[').Append(item.TimeText).Append("] ")
                .Append(SecretRedactor.Redact(item.Message)).AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    private bool FilterLog(object item)
    {
        if (item is not JournalEntry entry)
        {
            return false;
        }

        var allowed = _logFilterMode switch
        {
            LogFilterMode.Errors => entry.Level is LogLevel.Error or LogLevel.Warn,
            LogFilterMode.Actions => entry.Level is LogLevel.Ok or LogLevel.Accent or LogLevel.Info,
            _ => true,
        };

        if (!allowed)
        {
            return false;
        }

        var search = _logSearchText.Trim();
        return search.Length == 0
               || entry.Message.Contains(search, StringComparison.OrdinalIgnoreCase);
    }
}
