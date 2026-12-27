using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Экран «Zapret» → «Управление»: служба, стратегии, быстрые действия.</summary>
public sealed class ZapretViewModel : ObservableObject
{
    public static readonly string[] TargetPresets =
    [
        "Быстрый набор (популярные сервисы)",
        "Все цели (targets.txt + встроенные)",
        "Только адрес из поля",
    ];

    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly Action<string>? _navigate;

    private ZapretService _zapret;
    private bool _busy;
    private bool _refreshing;
    private StrategyRow? _selectedStrategy;
    private string _installStrategy = string.Empty;
    private string _strategySearch = string.Empty;
    private string _strategyCount = "загрузка…";
    private string _installedLabel = string.Empty;
    private string _serviceHint = "Состояние ещё не получено";
    private string _resultsInfo = "Проверка ещё не запускалась";
    private bool _advancedVisible;
    private string _targetPreset;
    private string _customTarget = string.Empty;
    private bool _deepCheck;
    private bool _baselineCheck;
    private int _timeout;
    private SubTabItem _selectedSubTab;
    private bool _isBusy;
    private string? _installedStrategy;
    private bool _isTesting;
    private string _testInfo = "Проверка ещё не запускалась";
    private string _lastReportPath = string.Empty;
    private string _selectedAddressList = AddressService.Lists[0];
    private readonly Dictionary<string, string> _addressDrafts = new();
    private string _addressText = string.Empty;
    private string _addressSummary = "Список не загружен";
    private bool _addressDirty;
    private bool _loadingAddress;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private SettingsViewModel? _settingsPage;
    private string _youtubeWsMode = "disabled";
    private string _youtubeWsHint = "Режим YouTube WS хранится в utils\\youtube_ws.enabled.";
    private string _discordFake = string.Empty;
    private string _gameFake = string.Empty;
    private string _selectedDiscordFake = string.Empty;
    private string _selectedGameFake = string.Empty;
    private string _fakesHint = "Fake-файлы лежат в папке bin. Перед заменой создаётся резервная копия.";
    private bool _refreshingExtras;

    private bool _serviceInstalled;
    private bool _serviceRunning;
    private bool _isServiceRunning;
    private string _primaryActionText = "Включить обход";
    private string _primaryActionGlyph = "\uE768";
    private string _primaryActionToolTip = "Включить обход";
    private bool _hasPendingStrategy;
    private string _pendingStrategyText = string.Empty;
    private string _applySelectedText = "Установить и включить";
    private string _applySelectedHint = "Выберите стратегию в списке.";
    private string _selectedStrategyCaption = "Стратегия не выбрана";
    private bool _showAdvanced;
    private bool _isFolderDirty;
    private bool _isFolderValid;
    private string _folderStatus = "Папка не указана";
    private Brush _folderStatusBrush = ThemeBrushes.Get("MutedBrush");

    public ZapretViewModel(AppSettings settings, Journal journal, Action<string>? navigate = null)
    {
        _settings = settings;
        _journal = journal;
        _navigate = navigate;
        _zapret = new ZapretService(settings.ZapretDir);

        ServiceTiles = new ObservableCollection<ServiceTile>
        {
            new("service", "СЛУЖБА"),
            new("strategy", "СТРАТЕГИЯ"),
            new("autostart", "АВТОЗАПУСК"),
            new("game_filter", "GAME FILTER"),
            new("ipset", "IPSET"),
        };

        SubTabs = new ObservableCollection<SubTabItem>
        {
            new("control", "Управление"),
            new("test", "Проверка"),
            new("settings", "Настройки"),
            new("addresses", "Свои адреса"),
        };

        YoutubeWsModes = new ObservableCollection<ChoiceRow>();
        FakeFiles = new ObservableCollection<string>();

        Strategies = new ObservableCollection<StrategyRow>();
        AvailableStrategies = new ObservableCollection<string>();
        TestResults = new ObservableCollection<TestResultRow>();
        TestResults.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasTestResults));
        StrategiesView = CollectionViewSource.GetDefaultView(Strategies);
        StrategiesView.Filter = FilterStrategy;

        _selectedSubTab = SubTabs[0];
        _targetPreset = TargetPresets.Contains(settings.TargetPreset) ? settings.TargetPreset : TargetPresets[0];
        _deepCheck = settings.DeepCheck;
        _baselineCheck = settings.BaselineCheck;
        _timeout = settings.Timeout;

        RefreshCommand = new AsyncRelayCommand(
            () => RefreshAsync(force: true),
            onError: ReportError);
        InstallCommand = new AsyncRelayCommand(InstallAsync, onError: ReportError);
        PrimaryActionCommand = new AsyncRelayCommand(PrimaryActionAsync, onError: ReportError);
        StartServiceCommand = new AsyncRelayCommand(StartServiceAsync, onError: ReportError);
        StopServiceCommand = new AsyncRelayCommand(StopServiceAsync, onError: ReportError);
        RestartServiceCommand = new AsyncRelayCommand(RestartServiceAsync, onError: ReportError);
        RemoveServiceCommand = new AsyncRelayCommand(RemoveServiceAsync, onError: ReportError);
        ShowServiceCommandCommand = new AsyncRelayCommand(ShowServiceCommandAsync, onError: ReportError);
        StartStandaloneCommand = new AsyncRelayCommand(StartStandaloneAsync, onError: ReportError);
        StopWinwsCommand = new AsyncRelayCommand(StopWinwsAsync, onError: ReportError);
        ShowStrategyCommand = new RelayCommand(ShowStrategyCommandText);
        GameFilterCommand = new AsyncRelayCommand(parameter => SetGameFilterAsync(parameter as string ?? "disabled"), onError: ReportError);
        IpsetCommand = new AsyncRelayCommand(parameter => SetIpsetAsync(parameter as string ?? "none"), onError: ReportError);
        CreateIdealCommand = new AsyncRelayCommand(CreateIdealAsync, onError: ReportError);
        ResetSettingsCommand = new AsyncRelayCommand(ResetZapretAsync, onError: ReportError);
        ApplyBestCommand = new AsyncRelayCommand(ApplyBestAsync, onError: ReportError);
        OpenReportCommand = new RelayCommand(OpenReport);
        SaveAddressesCommand = new RelayCommand(SaveAddresses);
        CleanAddressesCommand = new RelayCommand(CleanAddresses);
        ReloadAddressesCommand = new RelayCommand(ReloadAddresses);
        AddServiceCommand = new RelayCommand(parameter => AddServiceAddresses(parameter as string ?? string.Empty));
        AddRecommendedCommand = new RelayCommand(AddRecommendedAddresses);
        AddressLists = new ObservableCollection<string>(AddressService.Lists);

        OpenResultsCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.ResultsDir));
        ShowResultsCommand = new RelayCommand(() => _navigate?.Invoke("overview"));
        CheckStrategiesCommand = new RelayCommand(() =>
        {
            SelectedSubTab = SubTabs.First(item => item.Key == "test");
        });
        ReplaceDiscordFakeCommand = new RelayCommand(() => ReplaceFake("discord", SelectedDiscordFake));
        ReplaceGameFakeCommand = new RelayCommand(() => ReplaceFake("game", SelectedGameFake));
        RefreshExtrasCommand = new RelayCommand(RefreshZapretExtras);
        RefreshInstalledLabel();
        UpdateActionState();
        UpdateFolderStatus();
    }

    public ObservableCollection<ServiceTile> ServiceTiles { get; }
    public ObservableCollection<StrategyRow> Strategies { get; }
    public ObservableCollection<TestResultRow> TestResults { get; }
    public bool HasTestResults => TestResults.Count > 0;
    public bool HasReport => !string.IsNullOrEmpty(LastReportPath);
    public ICollectionView StrategiesView { get; }
    public ObservableCollection<string> AvailableStrategies { get; }
    public ObservableCollection<SubTabItem> SubTabs { get; }
    public ObservableCollection<string> AddressLists { get; }

    public bool IsAdmin => WindowsNative.IsAdmin();

    public SubTabItem SelectedSubTab
    {
        get => _selectedSubTab;
        set
        {
            if (value is null)
            {
                return;
            }

            if (Set(ref _selectedSubTab, value))
            {

                if (value.Key == "addresses")
                {
                    LoadAddressList();
                }
            }
        }
    }

    public StrategyRow? SelectedStrategy
    {
        get => _selectedStrategy;
        set
        {
            if (Set(ref _selectedStrategy, value))
            {
                if (value is not null)
                {
                    InstallStrategy = value.Name;
                }

                UpdateActionState();
            }
        }
    }

    /// <summary>Показывать в списке экспериментальные варианты (ALT/EXP).</summary>
    public bool ShowAdvanced
    {
        get => _showAdvanced;
        set
        {
            if (Set(ref _showAdvanced, value))
            {
                StrategiesView.Refresh();
                UpdateCount();
            }
        }
    }

    public bool IsServiceRunning
    {
        get => _isServiceRunning;
        private set => Set(ref _isServiceRunning, value);
    }

    /// <summary>Текст главной кнопки в шапке: «Включить обход» или «Остановить обход».</summary>
    public string PrimaryActionText
    {
        get => _primaryActionText;
        private set => Set(ref _primaryActionText, value);
    }

    public string PrimaryActionGlyph
    {
        get => _primaryActionGlyph;
        private set => Set(ref _primaryActionGlyph, value);
    }

    public string PrimaryActionToolTip
    {
        get => _primaryActionToolTip;
        private set => Set(ref _primaryActionToolTip, value);
    }

    /// <summary>В списке выбрана стратегия, отличная от установленной в службу.</summary>
    public bool HasPendingStrategy
    {
        get => _hasPendingStrategy;
        private set => Set(ref _hasPendingStrategy, value);
    }

    public string PendingStrategyText
    {
        get => _pendingStrategyText;
        private set => Set(ref _pendingStrategyText, value);
    }

    public string ApplySelectedText
    {
        get => _applySelectedText;
        private set => Set(ref _applySelectedText, value);
    }

    public string ApplySelectedHint
    {
        get => _applySelectedHint;
        private set => Set(ref _applySelectedHint, value);
    }

    public string SelectedStrategyCaption
    {
        get => _selectedStrategyCaption;
        private set => Set(ref _selectedStrategyCaption, value);
    }

    public bool IsFolderDirty
    {
        get => _isFolderDirty;
        private set => Set(ref _isFolderDirty, value);
    }

    public bool IsFolderValid
    {
        get => _isFolderValid;
        private set => Set(ref _isFolderValid, value);
    }

    /// <summary>Статус папки zapret: версия и найденный движок либо причина ошибки.</summary>
    public string FolderStatus
    {
        get => _folderStatus;
        private set => Set(ref _folderStatus, value);
    }

    public Brush FolderStatusBrush
    {
        get => _folderStatusBrush;
        private set => Set(ref _folderStatusBrush, value);
    }

    public string InstallStrategy
    {
        get => _installStrategy;
        set => Set(ref _installStrategy, value);
    }

    public string StrategySearch
    {
        get => _strategySearch;
        set
        {
            if (Set(ref _strategySearch, value))
            {
                StrategiesView.Refresh();
                UpdateCount();
            }
        }
    }

    public string StrategyCount
    {
        get => _strategyCount;
        private set => Set(ref _strategyCount, value);
    }

    public string InstalledLabel
    {
        get => _installedLabel;
        private set => Set(ref _installedLabel, value);
    }

    public string ServiceHint
    {
        get => _serviceHint;
        private set => Set(ref _serviceHint, value);
    }

    public string ResultsInfo
    {
        get => _resultsInfo;
        private set => Set(ref _resultsInfo, value);
    }

    public bool IsTesting
    {
        get => _isTesting;
        private set
        {
            if (Set(ref _isTesting, value))
            {
                OnPropertyChanged(nameof(CanCreateIdeal));
            }
        }
    }

    public bool CanCreateIdeal => !IsBusy && !IsTesting;

    public string TestInfo
    {
        get => _testInfo;
        private set => Set(ref _testInfo, value);
    }

    public string LastReportPath
    {
        get => _lastReportPath;
        private set
        {
            if (Set(ref _lastReportPath, value))
            {
                OnPropertyChanged(nameof(HasReport));
            }
        }
    }

    public string SelectedAddressList
    {
        get => _selectedAddressList;
        set
        {
            if (AddressDirty && !string.IsNullOrEmpty(_selectedAddressList))
            {
                _addressDrafts[_selectedAddressList] = AddressText;
            }

            if (Set(ref _selectedAddressList, value))
            {
                LoadAddressList();
            }
        }
    }

    public string AddressText
    {
        get => _addressText;
        set
        {
            if (Set(ref _addressText, value))
            {
                if (!_loadingAddress)
                {
                    AddressDirty = true;
                }

                RefreshAddressSummary();
            }
        }
    }

    public string AddressSummary
    {
        get => _addressSummary;
        private set => Set(ref _addressSummary, value);
    }

    public bool AddressDirty
    {
        get => _addressDirty;
        private set => Set(ref _addressDirty, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanCreateIdeal));
            }
        }
    }

    public bool AdvancedVisible
    {
        get => _advancedVisible;
        private set => Set(ref _advancedVisible, value);
    }

    public string TargetPreset
    {
        get => _targetPreset;
        set
        {
            if (Set(ref _targetPreset, value))
            {
                _settings.TargetPreset = value;
                SaveSettingsQuietly();
                OnPropertyChanged(nameof(IsCustomTarget));
            }
        }
    }

    public string CustomTarget
    {
        get => _customTarget;
        set => Set(ref _customTarget, value);
    }

    public bool IsCustomTarget =>
        _targetPreset.Contains("Только адрес", StringComparison.OrdinalIgnoreCase);

    public bool DeepCheck
    {
        get => _deepCheck;
        set
        {
            if (Set(ref _deepCheck, value))
            {
                _settings.DeepCheck = value;
                SaveSettingsQuietly();
            }
        }
    }

    public bool BaselineCheck
    {
        get => _baselineCheck;
        set
        {
            if (Set(ref _baselineCheck, value))
            {
                _settings.BaselineCheck = value;
                SaveSettingsQuietly();
            }
        }
    }

    public int Timeout
    {
        get => _timeout;
        set
        {
            var clamped = Math.Clamp(value, 3, 30);
            if (Set(ref _timeout, clamped))
            {
                _settings.Timeout = clamped;
                SaveSettingsQuietly();
            }
        }
    }

    public ICommand RefreshCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand PrimaryActionCommand { get; }
    public ICommand StartServiceCommand { get; }
    public ICommand StopServiceCommand { get; }
    public ICommand RestartServiceCommand { get; }
    public ICommand RemoveServiceCommand { get; }
    public ICommand ShowServiceCommandCommand { get; }
    public ICommand StartStandaloneCommand { get; }
    public ICommand StopWinwsCommand { get; }
    public ICommand ShowStrategyCommand { get; }
    public ICommand GameFilterCommand { get; }
    public ICommand IpsetCommand { get; }
    public ICommand CreateIdealCommand { get; }
    public ICommand ResetSettingsCommand { get; }
    public ICommand ApplyBestCommand { get; }
    public ICommand OpenReportCommand { get; }
    public ICommand SaveAddressesCommand { get; }
    public ICommand CleanAddressesCommand { get; }
    public ICommand ReloadAddressesCommand { get; }
    public ICommand AddServiceCommand { get; }
    public ICommand AddRecommendedCommand { get; }
    public ICommand OpenResultsCommand { get; }
    public ICommand ShowResultsCommand { get; }
    public ICommand CheckStrategiesCommand { get; }
    public ICommand ReplaceDiscordFakeCommand { get; }
    public ICommand ReplaceGameFakeCommand { get; }
    public ICommand RefreshExtrasCommand { get; }

    public ObservableCollection<ChoiceRow> YoutubeWsModes { get; }
    public ObservableCollection<string> FakeFiles { get; }

    /// <summary>Страница настроек: переиспользуем её логику версии и обновления.</summary>
    public SettingsViewModel? Settings
    {
        get => _settingsPage;
        set
        {
            var old = _settingsPage;
            if (!Set(ref _settingsPage, value))
            {
                return;
            }

            if (old is not null)
            {
                old.PropertyChanged -= Settings_PropertyChanged;
            }

            if (value is not null)
            {
                value.PropertyChanged += Settings_PropertyChanged;
            }

            UpdateFolderStatus();
        }
    }

    private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.ZapretDir) or nameof(SettingsViewModel.ZapretVersion))
        {
            UpdateFolderStatus();
        }
    }


    public string YoutubeWsMode
    {
        get => _youtubeWsMode;
        set
        {
            if (_refreshingExtras || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (string.Equals(_youtubeWsMode, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var normalized = value.Trim();
            if (!RequireValid())
            {
                OnPropertyChanged(nameof(YoutubeWsMode));
                return;
            }

            try
            {
                _zapret.SetYoutubeWsMode(normalized);
                _youtubeWsMode = normalized;
                OnPropertyChanged();
                YoutubeWsHint = normalized == "disabled"
                    ? "YouTube WS выключен. Стратегии используют обычный обход."
                    : $"YouTube WS включён: {YoutubeWsModeLabel(normalized)}. Чтобы применить к службе, переустановите стратегию («Применить стратегию»).";
                _journal.Ok($"YouTube WS: {YoutubeWsModeLabel(normalized)}");
            }
            catch (Exception ex)
            {
                _journal.Error("YouTube WS: " + ex.Message);
                YoutubeWsHint = "Не удалось сохранить режим: " + ex.Message;
                OnPropertyChanged();
            }
        }
    }

    public string YoutubeWsHint
    {
        get => _youtubeWsHint;
        private set => Set(ref _youtubeWsHint, value);
    }

    public string DiscordFake
    {
        get => _discordFake;
        private set
        {
            if (Set(ref _discordFake, value))
            {
                OnPropertyChanged(nameof(DiscordFakeLabel));
            }
        }
    }

    public string GameFake
    {
        get => _gameFake;
        private set
        {
            if (Set(ref _gameFake, value))
            {
                OnPropertyChanged(nameof(GameFakeLabel));
            }
        }
    }

    public string DiscordFakeLabel =>
        string.IsNullOrWhiteSpace(_discordFake) ? "не найден" : _discordFake;

    public string GameFakeLabel =>
        string.IsNullOrWhiteSpace(_gameFake) ? "не найден" : _gameFake;

    public string SelectedDiscordFake
    {
        get => _selectedDiscordFake;
        set => Set(ref _selectedDiscordFake, value);
    }

    public string SelectedGameFake
    {
        get => _selectedGameFake;
        set => Set(ref _selectedGameFake, value);
    }

    public string FakesHint
    {
        get => _fakesHint;
        private set => Set(ref _fakesHint, value);
    }

    public static string YoutubeWsModeLabel(string mode) => mode.Trim().ToLowerInvariant() switch
    {
        "disabled" => "Выключено",
        "ws-fake" => "WS Fake",
        "ws-disorder" => "WS DisOrder",
        "ws-disorder2" => "WS DisOrder 2",
        _ => mode,
    };

    public void RefreshZapretExtras()
    {
        _refreshingExtras = true;
        try
        {
            var zapret = new ZapretService(_settings.ZapretDir);
            if (!zapret.IsValid)
            {
                YoutubeWsModes.Clear();
                _youtubeWsMode = "disabled";
                OnPropertyChanged(nameof(YoutubeWsMode));
                YoutubeWsHint = "Папка zapret не настроена.";
                ResetFakeState("Папка zapret не настроена.");
                return;
            }

            var modes = zapret.GetYoutubeWsModes();
            var current = zapret.GetYoutubeWsMode();
            if (!modes.Contains(current, StringComparer.OrdinalIgnoreCase))
            {
                modes = new[] { current }.Concat(modes).ToList();
            }

            var titles = modes.Select(YoutubeWsModeLabel).ToList();
            var sameModes = YoutubeWsModes.Count == modes.Count
                            && YoutubeWsModes
                                .Select(row => row.Key)
                                .SequenceEqual(modes, StringComparer.OrdinalIgnoreCase);
            if (!sameModes)
            {
                YoutubeWsModes.Clear();
                for (var i = 0; i < modes.Count; i++)
                {
                    YoutubeWsModes.Add(new ChoiceRow(modes[i], titles[i]));
                }
            }

            _youtubeWsMode = current;
            OnPropertyChanged(nameof(YoutubeWsMode));
            YoutubeWsHint = current == "disabled"
                ? "YouTube WS выключен."
                : $"Текущий режим: {YoutubeWsModeLabel(current)}. Чтобы применить его к службе, переустановите стратегию («Применить стратегию»).";

            var fakes = zapret.GetFakeFiles();
            var sameFakes = FakeFiles.Count == fakes.Count
                            && FakeFiles.SequenceEqual(fakes, StringComparer.OrdinalIgnoreCase);
            if (!sameFakes)
            {
                FakeFiles.Clear();
                foreach (var fake in fakes)
                {
                    FakeFiles.Add(fake);
                }
            }

            DiscordFake = zapret.GetActiveFake("discord");
            GameFake = zapret.GetActiveFake("game");

            if (string.IsNullOrWhiteSpace(SelectedDiscordFake)
                || !FakeFiles.Contains(SelectedDiscordFake))
            {
                SelectedDiscordFake = FakeFiles.FirstOrDefault(name =>
                                           name.Equals(DiscordFake, StringComparison.OrdinalIgnoreCase))
                                       ?? FakeFiles.FirstOrDefault()
                                       ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(SelectedGameFake)
                || !FakeFiles.Contains(SelectedGameFake))
            {
                SelectedGameFake = FakeFiles.FirstOrDefault(name =>
                                       name.Equals(GameFake, StringComparison.OrdinalIgnoreCase))
                                   ?? FakeFiles.FirstOrDefault()
                                   ?? string.Empty;
            }

            FakesHint = FakeFiles.Count == 0
                ? "В папке bin не найдено fake-файлов."
                : "Fake-файлы лежат в папке bin. Перед заменой создаётся резервная копия.";
        }
        finally
        {
            _refreshingExtras = false;
        }
    }

    private void ResetFakeState(string text)
    {
        FakeFiles.Clear();
        SelectedDiscordFake = string.Empty;
        SelectedGameFake = string.Empty;
        DiscordFake = string.Empty;
        GameFake = string.Empty;
        FakesHint = text;
    }

    private void ReplaceFake(string type, string? fakeName)
    {
        if (OperationManager.Current.IsBusy)
        {
            _journal.Warn("Дождитесь завершения текущей операции.");
            return;
        }

        if (string.IsNullOrWhiteSpace(fakeName))
        {
            _journal.Warn("Сначала выберите fake-файл.");
            return;
        }

        if (!RequireValid())
        {
            return;
        }

        var target = type == "game" ? "GameFilter UDP" : "Discord UDP";
        var answer = MessageBox.Show(
            $"Заменить активный fake для {target} на «{fakeName}»?\n\n"
            + "Текущий файл будет сохранён в data\\backups.",
            "Replace active fakes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _zapret.ReplaceActiveFake(type, fakeName);
            _journal.Ok($"{target}: активный fake заменён на «{fakeName}».");
            RefreshZapretExtras();
        }
        catch (Exception ex)
        {
            _journal.Error("Замена fake: " + ex.Message);
            MessageBox.Show(
                ex.Message + "\n\nЕсли папка zapret защищена, запустите ZOC от имени администратора.",
                "Replace active fakes",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    public void SelectSubTab(string key)
    {
        var tab = SubTabs.FirstOrDefault(item => item.Key == key);
        if (tab is not null)
        {
            SelectedSubTab = tab;
        }
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (_refreshing)
        {
            return;
        }

        if (!force && DateTime.UtcNow - _lastRefreshUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _refreshing = true;
        try
        {
            await RefreshCoreAsync();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task RefreshCoreAsync()
    {
        _zapret = new ZapretService(_settings.ZapretDir);
        UpdateFolderStatus();

        if (!_zapret.IsValid)
        {
            SetInvalidState();
            return;
        }

        try
        {
            var service = _zapret;
            var (status, strategies) = await Task.Run(async () =>
            {
                var currentStatus = await service.GetStatusAsync().ConfigureAwait(false);
                return (currentStatus, service.GetStrategies());
            }).ConfigureAwait(true);
            ApplyStatus(status);
            ReloadStrategies(status.InstalledStrategy, strategies);
            RefreshZapretExtras();
        }
        catch (Exception ex)
        {
            ServiceHint = "Не удалось получить состояние: " + ex.Message;
            _journal.Error("Состояние zapret: " + ex.Message);
        }
        finally
        {
            _lastRefreshUtc = DateTime.UtcNow;
        }
    }

    private void SetInvalidState()
    {
        _serviceInstalled = false;
        _serviceRunning = false;
        _installedStrategy = null;
        SetTile("service", "—", "MutedBrush");
        SetTile("strategy", "—", "MutedBrush");
        SetTile("autostart", "—", "MutedBrush");
        SetTile("game_filter", "—", "MutedBrush");
        SetTile("ipset", "—", "MutedBrush");
        ServiceHint = "Папка zapret не настроена. Укажите её в блоке «Папка Zapret» выше.";
        Strategies.Clear();
        AvailableStrategies.Clear();
        StrategyCount = "стратегии не найдены — проверьте папку zapret";
        InstalledLabel = "Служба zapret не установлена.";
        UpdateActionState();
        RefreshZapretExtras();
    }

    private void ApplyStatus(ZapretStatus status)
    {
        var installed = status.Service.Installed;
        var running = status.Service.Running;
        _serviceInstalled = installed;
        _serviceRunning = running;

        if (!installed)
        {
            SetTile("service", "Не установлена", "DangerBrush");
        }
        else
        {
            SetTile("service", status.Service.StateRu, running ? "SuccessBrush" : "WarningBrush");
        }

        if (installed && !string.IsNullOrEmpty(status.InstalledStrategy))
        {
            SetTile("strategy", status.InstalledStrategy, "TextBrush");
        }
        else if (installed)
        {
            SetTile("strategy", "не определена", "WarningBrush");
        }
        else
        {
            SetTile("strategy", "—", "MutedBrush");
        }

        if (!installed)
        {
            SetTile("autostart", "—", "MutedBrush");
        }
        else if (status.Autostart.Contains("AUTO", StringComparison.OrdinalIgnoreCase))
        {
            SetTile("autostart", "Автоматически", "SuccessBrush");
        }
        else if (status.Autostart.Contains("DEMAND", StringComparison.OrdinalIgnoreCase))
        {
            SetTile("autostart", "Вручную", "WarningBrush");
        }
        else if (status.Autostart.Contains("DISABLED", StringComparison.OrdinalIgnoreCase))
        {
            SetTile("autostart", "Отключён", "DangerBrush");
        }
        else
        {
            SetTile("autostart", status.Autostart.Length > 0 ? status.Autostart : "неизвестно", "MutedBrush");
        }

        SetTile(
            "game_filter",
            status.GameFilter.ModeRu,
            status.GameFilter.Mode == "disabled" ? "MutedBrush" : "SuccessBrush");

        var ipsetText = status.IpsetMode switch
        {
            "loaded" => "Включен",
            "any" => "Любой IP",
            "none" => "Отключён",
            "missing" => "Не загружен",
            _ => "—",
        };
        var ipsetBrush = status.IpsetMode switch
        {
            "loaded" or "any" => "SuccessBrush",
            "missing" => "WarningBrush",
            _ => "MutedBrush",
        };
        SetTile("ipset", ipsetText, ipsetBrush);

        _installedStrategy = status.InstalledStrategy;

        if (installed && running && status.WinwsPids.Count > 0)
        {
            ServiceHint = $"Обход включён. Служба «zapret» работает · PID {status.WinwsPids[0]}.";
        }
        else if (installed && running)
        {
            ServiceHint = "Служба запущена, но процесс winws.exe ещё не появился — подождите пару секунд.";
        }
        else if (installed)
        {
            ServiceHint = "Служба установлена, но остановлена. Нажмите «Включить обход».";
        }
        else
        {
            ServiceHint = "Служба не установлена. Выберите стратегию и нажмите «Включить обход».";
        }

        if (!status.IsAdmin)
        {
            ServiceHint += " Сейчас программа запущена без прав администратора.";
        }

        RefreshInstalledLabel();
        UpdateActionState();
    }

    private void ReloadStrategies(string? installed, IReadOnlyList<Strategy>? preloaded = null)
    {
        var items = preloaded ?? _zapret.GetStrategies();
        // Стабильная сортировка: базовые и штатные варианты выше, ALT/EXP — в конце.
        var ordered = items
            .Select(item => new StrategyRow(item.Name, false))
            .OrderBy(row => row.SortRank)
            .ToList();
        var names = ordered.Select(row => row.Name).ToList();
        var nameSet = names.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var previous = SelectedStrategy?.Name;
        var sameList = Strategies.Count == names.Count;
        if (sameList)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (!string.Equals(Strategies[i].Name, names[i], StringComparison.Ordinal))
                {
                    sameList = false;
                    break;
                }
            }
        }

        StrategyRow? installedRow = null;
        if (sameList)
        {
            // Список стратегий не изменился — обновляем только отметку установленной,
            // не пересоздавая ListBox и не сбрасывая прокрутку/выделение.
            foreach (var row in Strategies)
            {
                var isInstalled = installed is not null
                                  && row.Name.Equals(installed, StringComparison.OrdinalIgnoreCase);
                if (row.IsInstalled != isInstalled)
                {
                    row.IsInstalled = isInstalled;
                }

                if (isInstalled)
                {
                    installedRow = row;
                }
            }
        }
        else
        {
            Strategies.Clear();

            foreach (var row in ordered)
            {
                row.IsInstalled = installed is not null && row.Name.Equals(installed, StringComparison.OrdinalIgnoreCase);
                Strategies.Add(row);

                if (row.IsInstalled)
                {
                    installedRow = row;
                }
            }
        }

        var sameAvailable = AvailableStrategies.Count == names.Count;
        if (sameAvailable)
        {
            for (var i = 0; i < names.Count; i++)
            {
                if (!string.Equals(AvailableStrategies[i], names[i], StringComparison.Ordinal))
                {
                    sameAvailable = false;
                    break;
                }
            }
        }

        if (!sameAvailable)
        {
            AvailableStrategies.Clear();
            foreach (var name in names)
            {
                AvailableStrategies.Add(name);
            }
        }

        StrategiesView.Refresh();

        var target = installedRow
                     ?? Strategies.FirstOrDefault(row => row.Name.Equals(previous, StringComparison.OrdinalIgnoreCase))
                     ?? Strategies.FirstOrDefault();
        SelectedStrategy = target;

        UpdateCount();

        InstallStrategy = target?.Name
            ?? (installed is not null && nameSet.Contains(installed) ? installed : names.FirstOrDefault())
            ?? string.Empty;
        UpdateActionState();
    }

    private void UpdateCount()
    {
        var total = Strategies.Count;
        if (total == 0)
        {
            StrategyCount = "стратегии не найдены — проверьте папку zapret";
            return;
        }

        var shown = StrategiesView.Cast<object>().Count();
        StrategyCount = shown == total
            ? $"Стратегий: {total}"
            : $"Показано: {shown} из {total}";
    }

    private void RefreshInstalledLabel()
    {
        InstalledLabel = !string.IsNullOrEmpty(_installedStrategy)
            ? $"Установленная стратегия: {_installedStrategy}   ·   служба называется «zapret»"
            : "Служба zapret не установлена. Выберите стратегию и нажмите «Включить обход».";
    }

    private bool FilterStrategy(object item)
    {
        if (item is not StrategyRow row)
        {
            return false;
        }

        // Экспериментальные ALT/EXP по умолчанию скрыты, но установленная и выбранная видны всегда.
        if (!_showAdvanced && row.IsAdvanced && !row.IsInstalled && !ReferenceEquals(row, _selectedStrategy))
        {
            return false;
        }

        var term = _strategySearch.Trim();
        return term.Length == 0
               || row.SearchText.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Пересчитывает подписи главной кнопки, бейджа «выбрана ≠ применена» и панели под списком.</summary>
    private void UpdateActionState()
    {
        var selected = SelectedStrategy?.Name ?? InstallStrategy;
        IsServiceRunning = _serviceRunning;

        if (_serviceRunning)
        {
            PrimaryActionText = "Остановить обход";
            PrimaryActionGlyph = "\uE71A";
            PrimaryActionToolTip = "Остановить службу zapret и выключить обход";
        }
        else
        {
            PrimaryActionText = "Включить обход";
            PrimaryActionGlyph = "\uE768";
            PrimaryActionToolTip = _serviceInstalled
                ? "Запустить установленную службу zapret"
                : "Установить службу с выбранной стратегией и включить обход";
        }

        var hasInstalled = _serviceInstalled && !string.IsNullOrWhiteSpace(_installedStrategy);
        HasPendingStrategy = hasInstalled
                             && !string.IsNullOrWhiteSpace(selected)
                             && !string.Equals(selected, _installedStrategy, StringComparison.OrdinalIgnoreCase);
        PendingStrategyText = HasPendingStrategy
            ? $"В списке выбрана «{selected}», а служба работает со стратегией «{_installedStrategy}»."
            : string.Empty;

        if (string.IsNullOrWhiteSpace(selected))
        {
            SelectedStrategyCaption = "Стратегия не выбрана";
            ApplySelectedText = "Установить и включить";
            ApplySelectedHint = "Выберите стратегию в списке.";
        }
        else if (!_serviceInstalled)
        {
            SelectedStrategyCaption = $"Выбрано: {selected}";
            ApplySelectedText = "Установить и включить";
            ApplySelectedHint = "Служба zapret не установлена — кнопка установит её с выбранной стратегией и запустит обход.";
        }
        else if (HasPendingStrategy)
        {
            SelectedStrategyCaption = $"Выбрано: {selected}";
            ApplySelectedText = "Применить и перезапустить";
            ApplySelectedHint = _serviceRunning
                ? "Служба работает с другой стратегией — кнопка переустановит её и перезапустит."
                : "Служба установлена с другой стратегией — кнопка применит выбранную.";
        }
        else
        {
            SelectedStrategyCaption = $"Выбрано: {selected}";
            ApplySelectedText = "Переустановить службу";
            ApplySelectedHint = "Эта стратегия уже установлена в службу.";
        }
    }

    /// <summary>Проверяет путь из поля «Папка Zapret»: существует ли папка, версия и движок.</summary>
    private void UpdateFolderStatus()
    {
        var typed = (Settings?.ZapretDir ?? _settings.ZapretDir ?? string.Empty).Trim();
        var applied = (_settings.ZapretDir ?? string.Empty).Trim();
        IsFolderDirty = !string.Equals(NormalizePath(typed), NormalizePath(applied), StringComparison.OrdinalIgnoreCase);

        if (typed.Length == 0)
        {
            IsFolderValid = false;
            FolderStatus = "Папка не указана";
            FolderStatusBrush = ThemeBrushes.Get("MutedBrush");
            return;
        }

        if (!AppPaths.IsZapretDir(typed))
        {
            IsFolderValid = false;
            FolderStatus = "Не найдено: нужны bin\\winws.exe (или winws2.exe) и service.bat";
            FolderStatusBrush = ThemeBrushes.Get("DangerBrush");
            return;
        }

        try
        {
            var version = new ZapretService(typed).GetVersion();
            var exe = File.Exists(Path.Combine(typed, "bin", "winws2.exe")) ? "winws2.exe" : "winws.exe";
            var versionPart = string.IsNullOrWhiteSpace(version)
                              || version.Equals("неизвестна", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : $" {version}";
            IsFolderValid = true;
            FolderStatus = $"Найдено: zapret{versionPart} · {exe}";
            FolderStatusBrush = ThemeBrushes.Get("SuccessBrush");
        }
        catch (Exception)
        {
            IsFolderValid = false;
            FolderStatus = "Не удалось прочитать папку zapret";
            FolderStatusBrush = ThemeBrushes.Get("DangerBrush");
        }
    }

    private static string NormalizePath(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(trimmed).TrimEnd('\\', '/');
        }
        catch (Exception)
        {
            return trimmed.TrimEnd('\\', '/');
        }
    }

    private void SetTile(string key, string value, string brushKey)
    {
        var tile = ServiceTiles.FirstOrDefault(item => item.Key == key);
        if (tile is null)
        {
            return;
        }

        tile.Value = value;
        tile.ValueBrush = ThemeBrushes.Get(brushKey);
    }

    private bool RequireValid()
    {
        _zapret = new ZapretService(_settings.ZapretDir);
        if (_zapret.IsValid)
        {
            return true;
        }

        _journal.Warn("Сначала укажите корректную папку zapret в разделе Zapret → «Управление».");
        return false;
    }

    private bool RequireAdmin(string action)
    {
        if (WindowsNative.IsAdmin())
        {
            return true;
        }

        _journal.Warn($"Для {action} нужны права администратора.");
        MessageBox.Show(
            $"Для {action} нужны права администратора.\nЗапустите ZOC от имени администратора.",
            "Zapret",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    public string? InstalledStrategy => _installedStrategy;

    public Task<string> InstallStrategyAsync(string strategyName) =>
        _zapret.InstallServiceAsync(strategyName);


    private async Task RunActionAsync(string startMessage, Func<Task<string>> action)
    {
        if (_busy)
        {
            _journal.Warn("Дождитесь завершения текущей операции Zapret.");
            return;
        }

        OperationManager.Current.SetTitle(startMessage.TrimEnd(':', '…', ' '));
        _busy = true;
        IsBusy = true;
        _journal.Accent(startMessage);

        try
        {
            var message = await action();
            _journal.Ok(message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ZapretException ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Zapret", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
        }
        finally
        {
            _busy = false;
            IsBusy = false;
            await RefreshCoreAsync();
        }
    }

    /// <summary>Главная кнопка в шапке: включить / остановить обход по текущему состоянию службы.</summary>
    private async Task PrimaryActionAsync()
    {
        if (!RequireValid())
        {
            return;
        }

        if (_serviceRunning)
        {
            if (!RequireAdmin("остановки службы"))
            {
                return;
            }

            await StopServiceCoreAsync();
            return;
        }

        if (_serviceInstalled)
        {
            if (!RequireAdmin("запуска службы"))
            {
                return;
            }

            await RunActionAsync("Запуск службы zapret…", () => _zapret.StartServiceAsync(OperationManager.Current.Token));
            return;
        }

        var name = SelectedStrategy?.Name ?? InstallStrategy;
        if (string.IsNullOrWhiteSpace(name))
        {
            _journal.Warn("Сначала выберите стратегию.");
            return;
        }

        if (!RequireAdmin("установки службы"))
        {
            return;
        }

        await InstallStrategyCoreAsync(name);
    }

    private async Task InstallAsync()
    {
        if (!RequireValid() || !RequireAdmin("установки службы"))
        {
            return;
        }

        var name = InstallStrategy;
        if (string.IsNullOrWhiteSpace(name))
        {
            _journal.Warn("Сначала выберите стратегию.");
            return;
        }

        await InstallStrategyCoreAsync(name);
    }

    private async Task InstallStrategyCoreAsync(string name)
    {
        var installed = _serviceInstalled;
        var question = installed
            ? $"Применить стратегию «{name}»?\n\nСлужба zapret будет переустановлена с новой стратегией и перезапущена."
            : $"Установить службу Windows «zapret» со стратегией «{name}» и включить обход?\n\n"
              + "Служба будет запускаться автоматически вместе с Windows.";
        var answer = MessageBox.Show(
            question,
            installed ? "Применение стратегии" : "Установка службы",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync(
            installed ? $"Применение стратегии «{name}»…" : $"Установка службы со стратегией «{name}»…",
            () => _zapret.InstallServiceAsync(name, OperationManager.Current.Token));
    }

    private async Task StartServiceAsync()
    {
        if (!RequireValid() || !RequireAdmin("запуска службы"))
        {
            return;
        }

        await RunActionAsync("Запуск службы zapret…", () => _zapret.StartServiceAsync(OperationManager.Current.Token));
    }

    private async Task StopServiceAsync()
    {
        if (!RequireValid() || !RequireAdmin("остановки службы"))
        {
            return;
        }

        await StopServiceCoreAsync();
    }

    private async Task StopServiceCoreAsync()
    {
        var answer = MessageBox.Show(
            "Служба zapret будет остановлена, обход блокировок перестанет работать.\n\nОстановить?",
            "Остановка службы",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Остановка службы zapret…", () => _zapret.StopServiceAsync(cancellationToken: OperationManager.Current.Token));
    }

    private async Task RestartServiceAsync()
    {
        if (!RequireValid() || !RequireAdmin("перезапуска службы"))
        {
            return;
        }

        await RunActionAsync("Перезапуск службы zapret…", () => _zapret.RestartServiceAsync(OperationManager.Current.Token));
    }

    private async Task RemoveServiceAsync()
    {
        if (!RequireValid() || !RequireAdmin("удаления службы"))
        {
            return;
        }

        var answer = MessageBox.Show(
            "Служба zapret будет остановлена и удалена, winws.exe завершён.\n"
            + "Обход перестанет работать до повторной установки.\n\nУдалить службу?",
            "Удаление службы",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Удаление службы zapret…", () => _zapret.RemoveServiceAsync(OperationManager.Current.Token));
    }

    private async Task ShowServiceCommandAsync()
    {
        if (!RequireValid())
        {
            return;
        }

        try
        {
            var image = await _zapret.GetInstalledImagePathAsync();
            MessageBox.Show(
                string.IsNullOrWhiteSpace(image) ? "Служба zapret не установлена." : image,
                "Команда службы",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
        }
    }

    private async Task StartStandaloneAsync()
    {
        if (!RequireValid() || !RequireAdmin("запуска winws"))
        {
            return;
        }

        var name = SelectedStrategy?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            _journal.Warn("Сначала выделите стратегию в списке.");
            return;
        }

        var service = await _zapret.GetServiceAsync();
        if (service.Running)
        {
            var stopIt = MessageBox.Show(
                "Служба zapret сейчас работает и уже использует winws.\n"
                + "Остановить службу и запустить выбранную стратегию отдельно?",
                "Служба запущена",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (stopIt != MessageBoxResult.Yes)
            {
                return;
            }
        }

        var answer = MessageBox.Show(
            $"Запустить стратегию «{name}» без установки службы?\n\n"
            + "winws.exe будет работать в фоне после закрытия программы. "
            + "Остановить его можно кнопкой «Остановить winws».",
            "Запуск без службы",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync($"Запуск стратегии «{name}» без службы…", async () =>
        {
            var token = OperationManager.Current.Token;
            var current = await _zapret.GetServiceAsync(token);
            if (current.Running)
            {
                _journal.Warn("Останавливаю службу zapret…");
                await _zapret.StopServiceAsync(cancellationToken: token);
            }

            var pid = await _zapret.StandaloneStartAsync(name, cancellationToken: token);
            return $"Стратегия «{name}» запущена без службы (PID {pid}).";
        });
    }

    private async Task StopWinwsAsync()
    {
        if (!RequireValid() || !RequireAdmin("остановки winws"))
        {
            return;
        }

        var service = await _zapret.GetServiceAsync();
        if (service.Running)
        {
            var answer = MessageBox.Show(
                "winws.exe управляется службой zapret.\n"
                + "Остановить службу zapret (обход перестанет работать)?",
                "Остановить службу?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            await RunActionAsync("Остановка службы zapret…", () => _zapret.StopServiceAsync(cancellationToken: OperationManager.Current.Token));
            return;
        }

        await RunActionAsync("Остановка winws.exe…", async () =>
        {
            var killed = await _zapret.StopWinwsAsync(OperationManager.Current.Token);
            return killed ? "winws.exe остановлен" : "winws.exe не был запущен";
        });
    }

    private void ShowStrategyCommandText()
    {
        if (!RequireValid())
        {
            return;
        }

        var name = SelectedStrategy?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            _journal.Warn("Сначала выделите стратегию в списке.");
            return;
        }

        try
        {
            MessageBox.Show(
                _zapret.PreviewCommand(name),
                $"Стратегия «{name}»",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Zapret", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Проверяет выбранные стратегии и сообщает прогресс в окно проверки.
    /// Сама открывает операцию, чтобы окно могло вызывать метод напрямую.
    /// </summary>
    public async Task<bool> TestStrategiesAsync(
        IReadOnlyList<string> strategies,
        Action<int, int, string>? progress = null)
    {
        if (OperationManager.Current.IsBusy)
        {
            _journal.Warn("Дождитесь завершения текущей операции.");
            return false;
        }

        using var scope = OperationManager.Current.Begin("Проверка стратегий zapret");
        Action<int, int, string>? report = progress is null
            ? null
            : (done, total, status) =>
            {
                OperationManager.Current.Report(
                    total <= 0 ? 0 : done * 100.0 / total,
                    status);
                progress(done, total, status);
            };

        var completed = await RunTestsAsync(strategies, report);
        scope.Complete(completed);
        return completed;
    }

    private async Task<bool> RunTestsAsync(
        IReadOnlyList<string> strategies,
        Action<int, int, string>? progress = null)
    {
        if (_busy)
        {
            _journal.Warn("Дождитесь завершения текущей операции.");
            return false;
        }

        if (!RequireValid() || !RequireAdmin("проверки стратегий"))
        {
            return false;
        }

        _busy = true;
        IsTesting = true;
        OperationManager.Current.SetTitle("Проверка стратегий zapret");
        OperationManager.Current.ReportIndeterminate("Проверка стратегий…");
        TestInfo = $"Проверяю {strategies.Count} стратегий…";
        _journal.Accent($"Проверка стратегий: {strategies.Count} шт.");
        var completed = false;

        try
        {
            var tester = new TesterService(
                _zapret,
                _settings,
                (line, kind) =>
                {
                    switch (kind)
                    {
                        case "ok":
                            _journal.Ok(line);
                            break;
                        case "warn":
                            _journal.Warn(line);
                            break;
                        case "muted":
                            _journal.Muted(line);
                            break;
                        default:
                            _journal.Info(line);
                            break;
                    }
                });

            var all = tester.LoadTargets(DeepCheck);
            IReadOnlyList<TestTarget> targets;

            if (IsCustomTarget)
            {
                var address = CustomTarget.Trim();
                if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    MessageBox.Show(
                        "Укажите адрес вида https://example.com для проверки.",
                        "Проверка стратегий",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return false;
                }

                targets = [new TestTarget("Свой адрес", address, uri.Host)];
            }
            else
            {
                targets = TargetPreset.StartsWith("Все", StringComparison.OrdinalIgnoreCase)
                    ? all
                    : tester.FastTargets(all);
            }

            TestResults.Clear();
            var session = await tester.RunAsync(
                strategies,
                targets,
                DeepCheck,
                BaselineCheck,
                cancellationToken: OperationManager.Current.Token,
                progress: progress);

            TestResults.Clear();
            if (session.Baseline is not null)
            {
                TestResults.Add(new TestResultRow(session.Baseline));
            }

            foreach (var row in session.Strategies)
            {
                TestResults.Add(new TestResultRow(row));
            }

            LastReportPath = session.ReportPath;
            var best = session.Strategies.FirstOrDefault(item => item.Best);
            TestInfo = $"Стратегий: {session.Strategies.Count} · целей: {session.Targets.Count} · "
                       + $"время: {session.ElapsedSeconds:F0} с"
                       + (best is not null ? $" · лучшая: {best.Strategy}" : string.Empty);
            ResultsInfo = TestInfo;

            _journal.Ok("Проверка стратегий завершена." + (best is not null ? $" Лучшая: {best.Strategy}." : string.Empty));
            completed = true;
        }
        catch (OperationCanceledException)
        {
            TestInfo = "Проверка отменена.";
        }
        catch (Exception ex)
        {
            _journal.Error("Тестер: " + ex.Message);
            TestInfo = "Ошибка: " + ex.Message;
        }
        finally
        {
            _busy = false;
            IsTesting = false;
            await RefreshCoreAsync();
        }

        return completed;
    }

    private async Task CreateIdealAsync()
    {
        if (!RequireValid() || !RequireAdmin("создания идеальной стратегии"))
        {
            return;
        }

        if (_busy)
        {
            _journal.Warn("Дождитесь завершения текущей операции.");
            return;
        }

        var answer = MessageBox.Show(
            "ZOC определит провайдера, проверит несколько вариантов DPI-обхода "
            + "и подберёт лучший для YouTube, Discord, Twitch и Steam.\n\n"
            + "Каждый вариант проверяется без установки службы; в конце "
            + "устанавливается только лучший.\n\n"
            + "Понадобится 1–3 минуты и права администратора. Продолжить?",
            "Идеальная стратегия",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _busy = true;
        IsBusy = true;
        IsTesting = true;
        OperationManager.Current.SetTitle("Создание идеальной стратегии");
        OperationManager.Current.ReportIndeterminate("Определяю провайдера…");
        TestInfo = "Подбираю стратегию под провайдера…";
        _journal.Accent("Создание идеальной стратегии…");

        try
        {
            try
            {
                SnapshotService.Create(_zapret.Root, "Перед автоподбором стратегии", out var failures);
                if (failures.Count > 0)
                {
                    _journal.Warn($"Снимок создан с замечаниями: {failures.Count}.");
                }
            }
            catch (Exception ex)
            {
                _journal.Warn("Снимок перед подбором не создан: " + ex.Message);
            }

            _journal.Info("Определяю провайдера…");
            var provider = await AutoStrategyService.DetectProviderAsync(OperationManager.Current.Token);
            _journal.Info($"Провайдер: {provider.Label}");

            void Log(string line, string kind)
            {
                switch (kind)
                {
                    case "ok":
                        _journal.Ok(line);
                        break;
                    case "warn":
                        _journal.Warn(line);
                        break;
                    case "muted":
                        _journal.Muted(line);
                        break;
                    default:
                        _journal.Info(line);
                        break;
                }
            }

            var result = await AutoStrategyService.RunAsync(
                _zapret,
                provider,
                Log,
                OperationManager.Current.Token);
            LastReportPath = result.ReportPath;
            TestInfo = $"Идеальная стратегия: {result.StrategyName} · {result.FinalScore:F0}/100";
            _journal.Ok(
                $"Идеальная стратегия: {result.StrategyName} · "
                + $"было {result.BaselineScore:F0}, стало {result.FinalScore:F0}.");

            MessageBox.Show(
                BuildIdealReport(result),
                result.Improved ? "Идеальная стратегия создана" : "Стратегия создана, улучшения нет",
                MessageBoxButton.OK,
                result.Improved ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            TestInfo = "Подбор отменён.";
        }
        catch (Exception ex)
        {
            _journal.Error("Идеальная стратегия: " + ex.Message);
            MessageBox.Show(
                ex.Message,
                "Идеальная стратегия",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            IsBusy = false;
            IsTesting = false;
            await RefreshCoreAsync();
        }
    }

    private static string BuildIdealReport(AutoTuneResult result)
    {
        var lines = new List<string>
        {
            $"Провайдер: {result.Provider.Label}",
            $"Лучший вариант: {result.Best?.Label ?? "нет"}",
            $"Стратегия: {result.StrategyName}",
            string.Empty,
            $"Было: {result.BaselineScore:F0}/100",
            $"Стало: {result.FinalScore:F0}/100",
            string.Empty,
        };

        foreach (var item in result.Final)
        {
            lines.Add($"{item.Key}: {(item.Value.Ok ? "OK" : "FAIL")} — {item.Value.Codes}");
        }

        if (result.IpBlock)
        {
            lines.Add(string.Empty);
            lines.Add(
                "⚠ Похоже на блокировку CDN по IP. DPI-стратегией это не лечится — "
                + "нужен WARP/VPN или split tunnel.");
        }

        if (result.RestoredOriginal)
        {
            lines.Add(string.Empty);
            lines.Add("Оставлена прежняя стратегия: новый вариант не лучше текущего.");
        }

        if (!string.IsNullOrEmpty(result.ReportPath))
        {
            lines.Add(string.Empty);
            lines.Add("Отчёт: " + result.ReportPath);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private async Task ApplyBestAsync()    {
        var best = TestResults.FirstOrDefault(row => row.Result.Best);
        if (best is null)
        {
            MessageBox.Show("Сначала запустите сравнение стратегий.", "Проверка стратегий");
            return;
        }

        if (!RequireValid() || !RequireAdmin("установки службы"))
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Установить службу zapret со стратегией «{best.Strategy}»?",
            "Применить лучшую",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync(
            $"Установка службы со стратегией «{best.Strategy}»…",
            () => _zapret.InstallServiceAsync(best.Strategy));
    }

    private void OpenReport()
    {
        if (LastReportPath.Length == 0 || !File.Exists(LastReportPath))
        {
            _journal.Warn("Отчёт ещё не создан — запустите проверку стратегий.");
            return;
        }

        AppPaths.OpenInExplorer(LastReportPath);
    }

    private void ReloadAddresses()
    {
        if (AddressDirty)
        {
            var answer = MessageBox.Show(
                "В списке есть несохранённые изменения. Перезагрузить файл и потерять их?",
                "Адреса",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        LoadAddressList(force: true);
    }

    private void LoadAddressList(bool force = false)
    {
        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            AddressText = string.Empty;
            AddressSummary = "Папка zapret не настроена.";
            return;
        }

        try
        {
            _loadingAddress = true;
            if (!force && _addressDrafts.TryGetValue(SelectedAddressList, out var draft))
            {
                AddressText = draft;
                AddressDirty = true;
            }
            else
            {
                _addressDrafts.Remove(SelectedAddressList);
                AddressText = AddressService.ReadList(zapret.Root, SelectedAddressList);
                AddressDirty = false;
            }

            _loadingAddress = false;
            RefreshAddressSummary();
        }
        catch (Exception ex)
        {
            _loadingAddress = false;
            AddressSummary = "Не удалось прочитать список: " + ex.Message;
            _journal.Error(AddressSummary);
        }
    }

    private void RefreshAddressSummary()
    {
        try
        {
            AddressSummary = AddressService.Analyze(AddressText).Summary;
        }
        catch (Exception)
        {
            AddressSummary = "Не удалось разобрать список.";
        }
    }

    private void SaveAddresses()
    {
        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            _journal.Warn("Сначала укажите корректную папку zapret.");
            return;
        }

        var hasEntries = AddressText
            .Split('\n')
            .Any(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#'));
        if (!hasEntries)
        {
            var answer = MessageBox.Show(
                "Список пуст. Сохранить пустой список?",
                "Адреса",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        try
        {
            AddressService.WriteList(zapret.Root, SelectedAddressList, AddressText);
            _addressDrafts.Remove(SelectedAddressList);
            AddressDirty = false;
            _journal.Ok($"Список сохранён: {SelectedAddressList}");
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось сохранить список: " + ex.Message);
            MessageBox.Show(ex.Message, "Адреса", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CleanAddresses()
    {
        try
        {
            var cleaned = AddressService.Clean(AddressText, out var removed);
            _loadingAddress = true;
            AddressText = cleaned;
            _loadingAddress = false;
            AddressDirty = true;
            RefreshAddressSummary();
            _journal.Ok($"Из списка удалено лишних строк: {removed}.");
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
        }
    }

    private void AddServiceAddresses(string service)
    {
        if (!AddressService.CoreHosts.TryGetValue(service, out var hosts))
        {
            return;
        }

        var (text, added) = AddressService.Merge(AddressText, hosts);
        _loadingAddress = true;
        AddressText = text;
        _loadingAddress = false;
        AddressDirty = true;
        RefreshAddressSummary();
        _journal.Ok($"Добавлено адресов {service}: {added}. Не забудьте сохранить список.");
    }

    private void AddRecommendedAddresses()
    {
        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            _journal.Warn("Сначала укажите корректную папку zapret.");
            return;
        }

        var recommended = AddressService.LoadRecommended();
        if (recommended.Count == 0)
        {
            _journal.Warn("Встроенный список рекомендуемых адресов пуст.");
            return;
        }

        var answer = MessageBox.Show(
            $"Добавить {recommended.Count} рекомендуемых адресов в list-general-user.txt?\n\n"
            + "Список будет объединён без дублей и сразу сохранён. "
            + "Перед записью создаётся резервная копия.",
            "Рекомендуемые адреса",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            if (SelectedAddressList != "list-general-user.txt")
            {
                SelectedAddressList = "list-general-user.txt";
            }

            var (text, added) = AddressService.Merge(AddressText, recommended);
            if (added == 0)
            {
                _journal.Muted("Рекомендуемые адреса уже есть в list-general-user.txt.");
                return;
            }

            var listPath = System.IO.Path.Combine(zapret.ListsDir, "list-general-user.txt");
            if (System.IO.File.Exists(listPath))
            {
                var backupDir = System.IO.Path.Combine(AppPaths.DataDir, "backups");
                System.IO.Directory.CreateDirectory(backupDir);
                var backup = System.IO.Path.Combine(
                    backupDir,
                    $"list-general-user-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                System.IO.File.Copy(listPath, backup, overwrite: true);
            }

            AddressService.WriteList(zapret.Root, "list-general-user.txt", text);
            _loadingAddress = true;
            AddressText = text;
            _loadingAddress = false;
            AddressDirty = false;
            RefreshAddressSummary();
            _journal.Ok(
                $"Добавлено рекомендуемых адресов: {added}. Сохранено: list-general-user.txt");
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось добавить рекомендуемые адреса: " + ex.Message);
            MessageBox.Show(ex.Message, "Адреса", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ResetZapretAsync()
    {
        if (!RequireValid() || !RequireAdmin("переустановки zapret"))
        {
            return;
        }

        var answer = MessageBox.Show(
            "Будет скачана свежая версия zapret-discord-youtube и заменена текущая папка.\n\n"
            + "Старая папка сохранится в data/backups. Служба будет остановлена, "
            + "а затем по возможности переустановлена с текущей стратегией.\n\nПродолжить?",
            "Переустановка zapret",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Сброс zapret: скачиваю свежую версию…", async () =>
        {
            var token = OperationManager.Current.Token;
            var progress = new Progress<ZapretProgress>(value =>
                OperationManager.Current.Report(value.Percent, value.Status));

            var status = await _zapret.GetStatusAsync(token);
            if (status.Service.Installed && !WindowsNative.IsAdmin())
            {
                throw new ZapretException(
                    "Для замены папки установленного zapret нужны права администратора.");
            }

            var directory = await ZapretUpdater.InstallLatestAsync(
                _zapret.Root,
                line => _journal.Muted(line),
                token,
                progress,
                async ct =>
                {
                    if (status.Service.Installed)
                    {
                        try
                        {
                            await _zapret.StopServiceAsync(ignoreErrors: true, cancellationToken: ct);
                        }
                        catch (Exception)
                        {
                            // Служба уже остановлена.
                        }
                    }

                    try
                    {
                        await _zapret.StopWinwsAsync(ct);
                    }
                    catch (Exception)
                    {
                        // winws уже остановлен.
                    }
                });

            _settings.ZapretDir = directory;
            SettingsStore.Save(_settings);
            Settings?.RefreshZapretLocation();

            if (status.Service.Installed && !string.IsNullOrEmpty(status.InstalledStrategy))
            {
                try
                {
                    OperationManager.Current.Report(96, "Переустановка службы…");
                    await _zapret.InstallServiceAsync(status.InstalledStrategy, token);
                }
                catch (Exception ex)
                {
                    _journal.Warn("Служба не переустановлена автоматически: " + ex.Message);
                }
            }

            OperationManager.Current.Report(100, "Готово.");
            return "zapret обновлён: " + directory;
        });
    }

    private async Task SetGameFilterAsync(string mode)
    {
        if (!RequireValid())
        {
            return;
        }

        try
        {
            var current = GameFilterFile.Read(_zapret.Root);
            if (current.Mode == mode)
            {
                _journal.Muted("Game Filter уже в этом режиме — служба не перезапускается.");
                return;
            }

            GameFilterFile.Save(_zapret.Root, new GameFilter
            {
                Mode = mode,
                Tcp = current.Tcp,
                Udp = current.Udp,
            });

            var label = mode switch
            {
                "udp" => "UDP",
                "tcp" => "TCP",
                "all" => "UDP + TCP",
                _ => "выключен",
            };

            _journal.Ok($"Game Filter: {label} (порты TCP {current.Tcp}, UDP {current.Udp}).");
        }
        catch (ZapretException ex)
        {
            _journal.Error("Game Filter: " + ex.Message);
            MessageBox.Show("Не удалось сохранить: " + ex.Message, "Game Filter", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        await RefreshCoreAsync();

        var service = await _zapret.GetServiceAsync();
        if (!service.Installed)
        {
            _journal.Muted("Служба не установлена — Game Filter применится при установке.");
            return;
        }

        if (string.IsNullOrEmpty(_installedStrategy))
        {
            _journal.Muted("Стратегия службы не определена — переустановите службу вручную.");
            return;
        }

        if (!service.Running)
        {
            _journal.Muted("Служба остановлена — Game Filter применится при следующем запуске.");
            return;
        }

        if (!RequireAdmin("переустановки службы"))
        {
            return;
        }

        await RunActionAsync(
            "Переустановка службы для применения Game Filter…",
            () => _zapret.InstallServiceAsync(_installedStrategy, OperationManager.Current.Token));
    }

    private async Task SetIpsetAsync(string mode)
    {
        if (!RequireValid())
        {
            return;
        }

        try
        {
            var message = Features.SetIpsetMode(_zapret.Root, mode);
            _journal.Ok(message);
            if (message.Contains("уже", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        catch (ZapretException ex)
        {
            _journal.Error("IPSet: " + ex.Message);
            MessageBox.Show(ex.Message, "IPSet", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        await RefreshCoreAsync();

        var service = await _zapret.GetServiceAsync();
        if (!service.Running)
        {
            _journal.Muted("Служба не запущена — IPSet применится при следующем запуске.");
            return;
        }

        if (!RequireAdmin("перезапуска службы"))
        {
            return;
        }

        await RunActionAsync("Перезапуск службы для применения IPSet…", () => _zapret.RestartServiceAsync(OperationManager.Current.Token));
    }

    private void ReportError(Exception ex)
    {
        _journal.Error(ex.Message);
    }

    private void SaveSettingsQuietly()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception)
        {
            // Не критично для работы.
        }
    }
}
