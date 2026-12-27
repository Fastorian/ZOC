using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class GamesViewModel : ObservableObject
{
    private static readonly HttpClient CoverHttp = CreateCoverClient();
    private static readonly string CoverDir = Path.Combine(AppPaths.DataDir, "cache", "covers");
    private static readonly string ProfileCoverDir = Path.Combine(AppPaths.DataDir, "covers");

    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly GameSessionService _gameSessions;
    private readonly CoopCatalogService _coopCatalog = new();
    private readonly ThunderstoreService _thunderstore = new();
    private readonly NexusService _nexus = new();
    private CancellationTokenSource? _sessionCts;
    private static readonly HashSet<string> CoverFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _recentLaunches = new(StringComparer.OrdinalIgnoreCase);
    private bool _busy;
    private bool _loaded;
    private bool _loadingCovers;
    private bool _bypassRunning;
    private bool _testRunning;
    private string _testStage = string.Empty;
    private int _testProgress;
    private bool _coopSessionActive;
    private bool _modsSessionActive;
    private bool _coopCatalogLoading;
    private bool _modsAvailabilityLoading;
    private readonly HashSet<string> _addressSearchQueued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<GameOptRow> _addressSearchQueue = new();
    private bool _addressSearchRunning;
    private string _loadError = string.Empty;
    private IReadOnlyList<ThunderstoreCommunity> _thunderstoreCommunities = Array.Empty<ThunderstoreCommunity>();
    private string _search = string.Empty;
    private string _statusText = "Сканирую библиотеку игр…";
    private GameRow? _selectedGame;
    private string _gameStrategy = string.Empty;
    private string _launcherFilter = "all";
    private string _sortMode = "name";
    private string _sortLabel = "По названию";

    public GamesViewModel(AppSettings settings, Journal journal)
    {
        _settings = settings;
        _journal = journal;
        _gameSessions = new GameSessionService(settings);

        Games = new ObservableCollection<GameRow>();
        AvailableStrategies = new ObservableCollection<string>();
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = FilterGame;
        ApplySort();

        Optimizer = new GameOptimizerViewModel(settings, journal);

        _coopCatalog.Refreshed += CoopCatalog_Refreshed;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: ReportError);
        LaunchCommand = new RelayCommand(Launch, () => SelectedGame is not null);
        LaunchGameCommand = new RelayCommand(parameter =>
        {
            if (parameter is GameRow row)
            {
                SelectedGame = row;
                LaunchGame(row);
            }
        });
        LaunchWithBypassCommand = new AsyncRelayCommand(
            LaunchWithBypassAsync,
            canExecute: () => SelectedGame is not null && !IsGameSessionActive,
            onError: ReportError);
        StopBypassCommand = new AsyncRelayCommand(StopBypassAsync, onError: ReportError);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        AddGameCommand = new RelayCommand(AddGame);
        RemoveGameCommand = new RelayCommand(
            () => _ = RemoveCustomGameAsync(),
            () => IsCustomSelected);
        ClearSearchCommand = new RelayCommand(() => Search = string.Empty);
        ToggleFavoriteCommand = new RelayCommand(parameter =>
        {
            if (parameter is GameRow row)
            {
                ToggleFavorite(row);
            }
        });
        LaunchWithTestingCommand = new AsyncRelayCommand(
            _ => SelectedGame is { } row ? LaunchWithTestingAsync(row) : Task.CompletedTask,
            canExecute: _ => SelectedGame is not null && !_gameSessions.IsActive,
            onError: ReportError);
    }

    public ObservableCollection<GameRow> Games { get; }
    public ObservableCollection<string> AvailableStrategies { get; }
    public ICollectionView GamesView { get; }
    public GameOptimizerViewModel Optimizer { get; }

    public GameRow? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (ReferenceEquals(_selectedGame, value))
            {
                return;
            }

            if (_selectedGame is not null)
            {
                _selectedGame.PropertyChanged -= OnSelectedGamePropertyChanged;
            }

            if (Set(ref _selectedGame, value))
            {
                if (_selectedGame is not null)
                {
                    _selectedGame.PropertyChanged += OnSelectedGamePropertyChanged;
                }

                CommandManager.InvalidateRequerySuggested();
                OnPropertyChanged(nameof(SelectedGameText));
                OnPropertyChanged(nameof(IsCustomSelected));
                OnPropertyChanged(nameof(CanLaunchCoop));
                OnPropertyChanged(nameof(CanLaunchMods));
            }
        }
    }

    private void OnSelectedGamePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameRow.HasCoopMods))
        {
            OnPropertyChanged(nameof(CanLaunchCoop));
        }
    }

    public string SelectedGameText =>
        SelectedGame is null ? "Выберите игру" : $"Выбрано: {SelectedGame.Name}";

    public bool IsCustomSelected => SelectedGame?.Game.Launcher == "custom";
    public bool CanLaunchCoop => SelectedGame?.HasCoopMods == true;
    public bool CanLaunchMods => SelectedGame is not null;

    public int AllGamesCount => Games.Count;
    public int SteamGamesCount => Games.Count(row => string.Equals(row.Launcher, "steam", StringComparison.OrdinalIgnoreCase));
    public int EpicGamesCount => Games.Count(row => string.Equals(row.Launcher, "epic", StringComparison.OrdinalIgnoreCase));
    public int CustomGamesCount => Games.Count(row => string.Equals(row.Launcher, "custom", StringComparison.OrdinalIgnoreCase));
    public int OtherGamesCount => Games.Count(row =>
        !string.Equals(row.Launcher, "steam", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(row.Launcher, "epic", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(row.Launcher, "custom", StringComparison.OrdinalIgnoreCase));

    public string Search
    {
        get => _search;
        set
        {
            if (Set(ref _search, value))
            {
                GamesView.Refresh();
                SyncSelectionWithFilter();
                NotifyFilterChanged();
            }
        }
    }

    public string SortLabel
    {
        get => _sortLabel;
        private set => Set(ref _sortLabel, value);
    }

    public int FilteredCount => GamesView.Cast<object>().Count();

    public bool IsGamesEmpty => FilteredCount == 0;

    public bool IsLoading => _busy;


    public string ListState => IsLoading
        ? "loading"
        : _loadError.Length > 0 ? "error" : "ready";

    public string StateMessage => IsLoading
        ? "Сканирую библиотеку игр…"
        : _loadError;

    private void NotifyLoadState()
    {
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(ListState));
        OnPropertyChanged(nameof(StateMessage));
    }

    public void SetLauncherFilter(string filter)
    {
        var normalized = filter is "steam" or "epic" or "custom" or "other" ? filter : "all";
        if (string.Equals(_launcherFilter, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _launcherFilter = normalized;
        GamesView.Refresh();
        SyncSelectionWithFilter();
        NotifyFilterChanged();
    }

    public void SetSortMode(string mode)
    {
        var normalized = mode is "launcher" or "bypass" ? mode : "name";
        if (string.Equals(_sortMode, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _sortMode = normalized;
        SortLabel = normalized switch
        {
            "launcher" => "По лаунчеру",
            "bypass" => "С обходом",
            _ => "По названию",
        };
        ApplySort();
    }

    private void ApplySort()
    {
        using (GamesView.DeferRefresh())
        {
            GamesView.SortDescriptions.Clear();

            // Избранные игры всегда сверху, независимо от выбранной сортировки.
            GamesView.SortDescriptions.Add(
                new SortDescription(nameof(GameRow.IsFavorite), ListSortDirection.Descending));

            if (_sortMode == "launcher")
            {
                GamesView.SortDescriptions.Add(
                    new SortDescription(nameof(GameRow.Launcher), ListSortDirection.Ascending));
            }
            else if (_sortMode == "bypass")
            {
                GamesView.SortDescriptions.Add(
                    new SortDescription(nameof(GameRow.IsBypassActive), ListSortDirection.Descending));
            }

            GamesView.SortDescriptions.Add(
                new SortDescription(nameof(GameRow.Name), ListSortDirection.Ascending));
        }

        NotifyFilterChanged();
    }

    private void NotifyFilterChanged()
    {
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(IsGamesEmpty));
    }

    private void SyncSelectionWithFilter()
    {
        if (SelectedGame is not null && GamesView.Contains(SelectedGame))
        {
            return;
        }

        // Ничего не выбрано или выбранная игра скрыта фильтром — выделяем первую видимую.
        SelectedGame = GamesView.Cast<GameRow>().FirstOrDefault();
    }

    private void NotifyLauncherCounts()
    {
        OnPropertyChanged(nameof(AllGamesCount));
        OnPropertyChanged(nameof(SteamGamesCount));
        OnPropertyChanged(nameof(EpicGamesCount));
        OnPropertyChanged(nameof(CustomGamesCount));
        OnPropertyChanged(nameof(OtherGamesCount));
    }

    private static string ProfileKey(GameRow row) =>
        row.Launcher.ToLowerInvariant() + ":" + row.Id.ToLowerInvariant();

    private void ApplyProfile(GameRow row)
    {
        if (_settings.GameProfiles.TryGetValue(ProfileKey(row), out var profile) && profile is not null)
        {
            row.Name = profile.Name ?? string.Empty;
            row.CoverPath = profile.CoverPath ?? string.Empty;
            row.LaunchArguments = profile.Arguments ?? string.Empty;
            row.IsFavorite = profile.Favorite;
            return;
        }

        row.Name = string.Empty;
        row.CoverPath = string.Empty;
        row.LaunchArguments = string.Empty;
        row.IsFavorite = false;
    }

    private void SaveProfile(GameRow row)
    {
        var key = ProfileKey(row);
        var profile = new GameProfile
        {
            Name = row.NameOverride,
            CoverPath = row.CoverPath,
            Arguments = row.LaunchArguments,
            Favorite = row.IsFavorite,
        };

        if (profile.Name.Length == 0
            && profile.CoverPath.Length == 0
            && profile.Arguments.Length == 0
            && !profile.Favorite)
        {
            _settings.GameProfiles.Remove(key);
        }
        else
        {
            _settings.GameProfiles[key] = profile;
        }

        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить настройки игры: " + ex.Message);
        }
    }

    public void ToggleFavorite(GameRow row)
    {
        row.IsFavorite = !row.IsFavorite;
        SaveProfile(row);
        GamesView.Refresh();
        SyncSelectionWithFilter();
        _journal.Ok(row.IsFavorite
            ? $"«{row.Name}» добавлена в избранное."
            : $"«{row.Name}» убрана из избранного.");
    }

    public void ApplyGameEdit(GameRow row, string name, string coverPath, string arguments)
    {
        var normalized = (name ?? string.Empty).Trim();
        row.Name = normalized.Length == 0
                   || string.Equals(normalized, row.Game.Name, StringComparison.CurrentCultureIgnoreCase)
            ? string.Empty
            : normalized;

        row.LaunchArguments = (arguments ?? string.Empty).Trim();
        row.CoverPath = PersistCover(row, coverPath);
        SaveProfile(row);
        ApplySort();
        GamesView.Refresh();
        SyncSelectionWithFilter();
        UpdateSessionBadges();
        _ = ReloadRowCoverAsync(row);
        _journal.Ok($"Настройки игры «{row.Name}» сохранены.");
    }

    private string PersistCover(GameRow row, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return string.Empty;
        }

        try
        {
            Directory.CreateDirectory(ProfileCoverDir);
            var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
            {
                extension = ".png";
            }

            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(ProfileKey(row))))[..16].ToLowerInvariant();
            var destination = Path.Combine(ProfileCoverDir, $"game_{hash}{extension}");

            if (!string.Equals(
                    Path.GetFullPath(sourcePath),
                    Path.GetFullPath(destination),
                    StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourcePath, destination, overwrite: true);
            }

            return destination;
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить обложку игры: " + ex.Message);
            return sourcePath;
        }
    }

    private async Task ReloadRowCoverAsync(GameRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.CoverPath) && File.Exists(row.CoverPath))
        {
            row.Cover = LoadCoverFromFile(row.CoverPath);
            return;
        }

        if (!string.IsNullOrEmpty(row.Game.LocalCover) && File.Exists(row.Game.LocalCover))
        {
            row.Cover = LoadCoverFromFile(row.Game.LocalCover);
            return;
        }

        if (row.Game.Launcher == "steam")
        {
            row.Cover = await LoadCoverAsync(row) ?? row.Cover;
        }
    }

    private static ImageSource? LoadCoverFromFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 256;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string GameStrategy
    {
        get => _gameStrategy;
        set
        {
            if (Set(ref _gameStrategy, value))
            {
                _settings.GameStrategy = value;
                OnPropertyChanged(nameof(GameStrategyRecommended));
                OnPropertyChanged(nameof(GameStrategyHint));
                try
                {
                    SettingsStore.Save(_settings);
                }
                catch (Exception)
                {
                    // Настройки сохранятся при следующем изменении.
                }
            }
        }
    }

    public bool GameStrategyRecommended =>
        !string.IsNullOrWhiteSpace(_gameStrategy)
        && _gameStrategy.Contains("games", StringComparison.OrdinalIgnoreCase);

    public string GameStrategyHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_gameStrategy))
            {
                return "Стратегия не выбрана — при запуске подставится автоматически.";
            }

            return GameStrategyRecommended
                ? "Рекомендуемый профиль для игр: обходятся игры, Discord, YouTube и Twitch. Работает только на время игры — после выхода настройки zapret вернутся."
                : "Используется при запуске с обходом. Работает только на время игры — после выхода настройки zapret вернутся.";
        }
    }

    public bool IsBypassRunning
    {
        get => _bypassRunning;
        private set
        {
            if (Set(ref _bypassRunning, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsGameSessionActive => _gameSessions.IsActive;

    public bool IsTestRunning => _testRunning;

    public string TestStage => _testStage;

    public int TestProgress => _testProgress;

    public string TestStatusText => _testRunning
        ? (string.IsNullOrWhiteSpace(_testStage)
            ? "Идёт тестирование игры…"
            : "Тестирование игры: " + _testStage)
        : string.Empty;

    public string GameSessionText => _gameSessions.IsActive
        ? $"Обход игры «{_gameSessions.ActiveGameName}» активен. Настройки zapret вернутся после закрытия игры."
        : string.Empty;

    public ICommand RefreshCommand { get; }
    public ICommand LaunchCommand { get; }
    public ICommand LaunchGameCommand { get; }
    public ICommand LaunchWithBypassCommand { get; }
    public ICommand StopBypassCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand AddGameCommand { get; }
    public ICommand RemoveGameCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand ToggleFavoriteCommand { get; }
    public ICommand LaunchWithTestingCommand { get; }

    public void LaunchGameFromTray(GameRow row) => LaunchGame(row);

    public Task LaunchWithBypassFromTrayAsync(GameRow row) =>
        LaunchWithBypassCoreAsync(row, null);

    public async Task<string> LaunchWithModsFromTrayAsync(GameRow row)
    {
        var result = await LaunchWithModsAsync(row, null, CancellationToken.None);
        return result.Message;
    }

    public async Task<string> LaunchWithCoopFromTrayAsync(GameRow row)
    {
        var mod = row.CoopMods.FirstOrDefault(IsCoopModInstalled)
                  ?? GetDefaultCoopMod(row)
                  ?? row.CoopMods.FirstOrDefault();
        if (mod is null)
        {
            return "Для этой игры не найден CO-OP мод.";
        }

        var result = await LaunchWithCoopAsync(row, mod, null, CancellationToken.None);
        return result.Message;
    }

    public async Task EnsureLoadedAsync()
    {
        if (!_loaded)
        {
            await RefreshAsync();
        }
    }

    public async Task RefreshAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _loadError = string.Empty;
        NotifyLoadState();
        StatusText = "Сканирую библиотеку игр…";
        CoverFailures.Clear();

        try
        {
            var items = await Task.Run(() => GamesService.Scan(_settings));

            var existing = Games
                .GroupBy(row => row.Launcher + "|" + row.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var previous = SelectedGame;
            var sameSet = Games.Count == items.Count
                          && Games.Select(row => row.Launcher + "|" + row.Id)
                              .SequenceEqual(
                                  items.Select(item => item.Launcher + "|" + item.Id),
                                  StringComparer.OrdinalIgnoreCase);

            if (!sameSet)
            {
                var rows = new List<GameRow>(items.Count);
                foreach (var item in items)
                {
                    var key = item.Launcher + "|" + item.Id;
                    rows.Add(existing.TryGetValue(key, out var row) ? row : new GameRow(item));
                }

                Games.Clear();
                foreach (var row in rows)
                {
                    Games.Add(row);
                }

                if (previous is not null)
                {
                    SelectedGame = Games.FirstOrDefault(row =>
                        row.Launcher.Equals(previous.Launcher, StringComparison.OrdinalIgnoreCase)
                        && row.Id.Equals(previous.Id, StringComparison.OrdinalIgnoreCase));
                }
            }
            else if (previous is not null)
            {
                SelectedGame = Games.FirstOrDefault(row =>
                    row.Launcher.Equals(previous.Launcher, StringComparison.OrdinalIgnoreCase)
                    && row.Id.Equals(previous.Id, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var row in Games)
            {
                ApplyProfile(row);
            }

            _loaded = true;

            if (Games.Any(row => row.Cover is null
                                 && !CoverFailures.Contains(row.Id)
                                 && (row.Game.Launcher == "steam"
                                     || !string.IsNullOrWhiteSpace(row.CoverPath))))
            {
                _ = LoadCoversAsync();
            }

            var launcherNames = items
                .Select(item => LauncherDisplayName(item.Launcher))
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            StatusText = items.Count > 0
                ? $"Всего игр: {items.Count} · {string.Join(", ", launcherNames)}."
                : "Игры не найдены. Проверьте, что Steam, Epic, GOG или другой лаунчер установлен, или добавьте игру вручную.";

            _ = LoadCoopCatalogAsync();
            _ = LoadModsAvailabilityAsync();
            QueueDetectedGames(items);

            var zapret = new ZapretService(_settings.ZapretDir);
            AvailableStrategies.Clear();
            if (zapret.IsValid)
            {
                foreach (var strategy in zapret.GetStrategies())
                {
                    AvailableStrategies.Add(strategy.Name);
                }

                GameStrategy = GamesService.ResolveGameStrategy(zapret, _settings) ?? string.Empty;
                var status = await zapret.GetStatusAsync();
                IsBypassRunning = status.Service.Running || status.WinwsPids.Count > 0;
            }

            GamesView.Refresh();
            SyncSelectionWithFilter();
            NotifyLauncherCounts();
            NotifyFilterChanged();
            UpdateSessionBadges();
        }
        catch (Exception ex)
        {
            _loadError = "Не удалось загрузить библиотеку игр: " + ex.Message;
            StatusText = _loadError;
            _journal.Error(StatusText);
        }
        finally
        {
            _busy = false;
            NotifyLoadState();
        }
    }

    private async Task LoadCoopCatalogAsync(bool force = false)
    {
        if (_coopCatalogLoading)
        {
            return;
        }

        _coopCatalogLoading = true;
        try
        {
            var result = await _coopCatalog.LoadAsync(force);
            if (!result.Loaded)
            {
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    _journal.Warn("CO-OP каталог недоступен: " + result.Error);
                }

                return;
            }

            ApplyCoopCatalog(result.Mods, log: true);
        }
        catch (Exception ex)
        {
            _journal.Warn("CO-OP каталог: " + ex.Message);
        }
        finally
        {
            _coopCatalogLoading = false;
        }
    }

    private void CoopCatalog_Refreshed(IReadOnlyList<CoopModInfo> mods)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => ApplyCoopCatalog(mods, log: false)));
            return;
        }

        ApplyCoopCatalog(mods, log: false);
    }

    private void ApplyCoopCatalog(IReadOnlyList<CoopModInfo> mods, bool log)
    {
        foreach (var row in Games.ToList())
        {
            row.ApplyCoop(CoopCatalogService.FindForGame(mods, row.Game.Name), true);
        }

        if (!log)
        {
            return;
        }

        var found = Games.Count(row => row.HasCoopMods);
        _journal.Muted(
            $"CO-OP: каталог загружен · моды есть для {found} "
            + (found == 1 ? "игры" : "игр") + ".");
    }

    private async Task LoadModsAvailabilityAsync(bool force = false)
    {
        if (_modsAvailabilityLoading)
        {
            return;
        }

        _modsAvailabilityLoading = true;
        try
        {
            using var thunderCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                _thunderstoreCommunities = await _thunderstore
                    .GetCommunitiesAsync(force, thunderCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Thunderstore не ответил вовремя — работаем с тем, что есть.
            }
            catch (Exception)
            {
                // Каталог Thunderstore необязателен.
            }

            var rows = Games.ToList();
            // Ограничиваем параллелизм и общий бюджет: проверка не должна
            // держать список игр в неопределённом состоянии.
            using var nexusCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var nexusGate = new SemaphoreSlim(12);
            var results = await Task.WhenAll(rows.Select(row => Task.Run(async () =>
            {
                await nexusGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var thunderstore = ThunderstoreService.FindCommunity(
                        _thunderstoreCommunities, row.Game.Name);
                    NexusGameInfo? nexus = null;
                    try
                    {
                        nexus = await _nexus
                            .FindGameAsync(row.Game.Name, nexusCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Nexus недоступен — оставляем только Thunderstore.
                    }

                    return (Row: row, Thunderstore: thunderstore, Nexus: nexus);
                }
                finally
                {
                    nexusGate.Release();
                }
            })));

            foreach (var result in results)
            {
                result.Row.ApplyModsStatus(
                    result.Thunderstore is not null,
                    result.Nexus is not null,
                    needsNexusKey: nexusCts.IsCancellationRequested && result.Nexus is null);
            }

            _nexus.PersistGamesCache();

            var found = Games.Count(row => row.HasMods);
            _journal.Muted(
                $"Моды: источники найдены для {found} "
                + (found == 1 ? "игры" : "игр") + ".");
        }
        catch (Exception ex)
        {
            _journal.Warn("Проверка модов: " + ex.Message);
        }
        finally
        {
            _modsAvailabilityLoading = false;
        }
    }

    private void QueueDetectedGames(IReadOnlyList<GameEntry> items)
    {
        foreach (var item in items)
        {
            var key = item.Launcher + "|" + item.Id;
            if (_addressSearchQueued.Contains(key))
            {
                continue;
            }

            var row = Optimizer.FindRow(item);
            var recordId = "detected:" + item.Launcher + ":" + item.Id;
            var saved = _settings.GameCustomServices.FirstOrDefault(record =>
                record.Id.Equals(recordId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(record.Name)
                    && record.Name.Equals(item.Name, StringComparison.CurrentCultureIgnoreCase)));
            var existed = row is not null || saved is not null;
            if (row is null)
            {
                row = Optimizer.AddDetectedGame(item);
            }

            if (row is not null && saved is not null && saved.Addresses.Count > 0 && !row.Hosts.Any())
            {
                row.ApplyRecord(saved);
            }

            var gameRow = Games.FirstOrDefault(card =>
                card.Launcher.Equals(item.Launcher, StringComparison.OrdinalIgnoreCase)
                && card.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));

            _addressSearchQueued.Add(key);
            if (row is not null && !existed && !row.Hosts.Any())
            {
                if (gameRow is not null)
                {
                    gameRow.IsAddressSearching = true;
                }

                _addressSearchQueue.Enqueue(row);
            }
        }

        _ = ProcessAddressQueueAsync();
    }

    private async Task ProcessAddressQueueAsync()
    {
        if (_addressSearchRunning)
        {
            return;
        }

        _addressSearchRunning = true;
        try
        {
            while (_addressSearchQueue.Count > 0)
            {
                var row = _addressSearchQueue.Dequeue();
                try
                {
                    var found = await Optimizer.FindAddressesAsync(row);
                    if (found.Count > 0)
                    {
                        Optimizer.AddFoundAddresses(row, found);
                    }
                }
                catch (Exception ex)
                {
                    _journal.Warn($"Поиск адресов для <{row.Name}>: {ex.Message}");
                }
                finally
                {
                    var gameCard = Games.FirstOrDefault(card =>
                        card.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase));
                    if (gameCard is not null)
                    {
                        gameCard.IsAddressSearching = false;
                    }
                }
            }
        }
        finally
        {
            _addressSearchRunning = false;
        }
    }

    private async Task<ThunderstoreCommunity?> EnsureCommunityAsync(
        GameRow row,
        bool force,
        CancellationToken cancellationToken)
    {
        if (_thunderstoreCommunities.Count == 0 || force)
        {
            _thunderstoreCommunities = await _thunderstore.GetCommunitiesAsync(force, cancellationToken);
        }

        return ThunderstoreService.FindCommunity(_thunderstoreCommunities, row.Game.Name);
    }

    private Task<NexusGameInfo?> EnsureNexusGameAsync(
        GameRow row,
        bool force,
        CancellationToken cancellationToken) =>
        _nexus.FindGameAsync(row.Game.Name, cancellationToken);

    public async Task<ModsCatalogResult> LoadModsCatalogAsync(
        GameRow row,
        ModSource source,
        string term,
        string sort,
        bool force,
        int page,
        CancellationToken cancellationToken)
    {
        if (source == ModSource.Thunderstore)
        {
            var community = await EnsureCommunityAsync(row, force, cancellationToken);
            if (community is null)
            {
                return new ModsCatalogResult(
                    Array.Empty<ModCatalogItem>(),
                    null,
                    null,
                    false,
                    "Игра не найдена на Thunderstore.");
            }

            var result = await _thunderstore.SearchAsync(
                community.Identifier, term, sort, page, cancellationToken);
            return new ModsCatalogResult(
                result.Items,
                community.Name,
                null,
                false,
                null,
                result.Total,
                result.Page,
                result.HasMore);
        }

        if (source == ModSource.Nexus)
        {
            var key = _settings.NexusApiKey.Trim();
            var domain = await EnsureNexusGameAsync(row, force, cancellationToken);
            if (domain is null)
            {
                return new ModsCatalogResult(
                    Array.Empty<ModCatalogItem>(),
                    null,
                    null,
                    false,
                    "Игра не найдена на Nexus. Проверьте название игры.");
            }

            var search = await _nexus.SearchAsync(
                domain, key, term, sort, page, cancellationToken);
            return new ModsCatalogResult(
                search.Items,
                null,
                domain.Name,
                search.NeedsApiKey,
                search.Error,
                search.Total,
                search.Page,
                search.HasMore);
        }

        return new ModsCatalogResult(
            Array.Empty<ModCatalogItem>(), null, null, false, null);
    }

    public List<InstalledMod> GetInstalledMods(GameRow row) =>
        ModLibraryService.Load(row.Game);

    /// <summary>
    /// Достаёт миниатюры из локальных zip-архивов. Работает без сети и
    /// помогает старым записям библиотеки, где IconUrl ещё не сохранялся.
    /// </summary>
    public bool EnsureLocalIcons(GameRow row, IReadOnlyList<InstalledMod> mods)
    {
        var changed = false;
        foreach (var mod in mods)
        {
            if (!string.IsNullOrWhiteSpace(mod.IconUrl))
            {
                continue;
            }

            var icon = ModLibraryService.TryExtractIcon(row.Game, mod);
            if (!string.IsNullOrWhiteSpace(icon))
            {
                mod.IconUrl = icon;
                changed = true;
            }
        }

        if (changed)
        {
            ModLibraryService.Save(row.Game, mods);
        }

        return changed;
    }

    /// <summary>
    /// Догружает недостающие миниатюры из каталогов Thunderstore и Nexus.
    /// Используется только для установленных модов, у которых нет icon.png в архиве.
    /// </summary>
    public async Task EnrichInstalledIconsAsync(
        GameRow row,
        IReadOnlyList<InstalledMod> mods,
        CancellationToken cancellationToken = default)
    {
        var changed = false;

        var thunderstoreMods = mods
            .Where(mod => mod.Source == ModSource.Thunderstore
                          && string.IsNullOrWhiteSpace(mod.IconUrl))
            .ToList();
        if (thunderstoreMods.Count > 0)
        {
            try
            {
                var community = await EnsureCommunityAsync(row, false, cancellationToken);
                if (community is not null)
                {
                    foreach (var mod in thunderstoreMods)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            var detail = await _thunderstore.GetPackageDetailAsync(
                                community.Identifier,
                                mod.Author,
                                mod.Name,
                                cancellationToken);
                            if (!string.IsNullOrWhiteSpace(detail.IconUrl))
                            {
                                mod.IconUrl = detail.IconUrl;
                                changed = true;
                            }
                        }
                        catch (Exception)
                        {
                            // Один мод без иконки не должен ломать остальные.
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Каталог недоступен — останутся инициалы.
            }
        }

        var nexusMods = mods
            .Where(mod => mod.Source == ModSource.Nexus
                          && string.IsNullOrWhiteSpace(mod.IconUrl))
            .ToList();
        if (nexusMods.Count > 0)
        {
            try
            {
                var game = await EnsureNexusGameAsync(row, false, cancellationToken);
                if (game is not null)
                {
                    var details = await _nexus.GetDetailsAsync(
                        game,
                        nexusMods.Select(mod => mod.Id).ToList(),
                        _settings.NexusApiKey.Trim(),
                        cancellationToken);
                    var byId = details
                        .GroupBy(item => item.Slug, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(
                            group => group.Key,
                            group => group.First(),
                            StringComparer.OrdinalIgnoreCase);
                    foreach (var mod in nexusMods)
                    {
                        var tail = mod.Id.Contains(':')
                            ? mod.Id[(mod.Id.LastIndexOf(':') + 1)..]
                            : mod.Id;
                        if (byId.TryGetValue(tail, out var detail)
                            && !string.IsNullOrWhiteSpace(detail.IconUrl))
                        {
                            mod.IconUrl = detail.IconUrl;
                            changed = true;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Nexus может быть недоступен — останутся инициалы.
            }
        }

        if (changed)
        {
            ModLibraryService.Save(row.Game, mods);
        }
    }

    public async Task<ModInstallPlan> BuildInstallPlanAsync(
        GameRow row,
        IReadOnlyList<ModCatalogItem> selected,
        CancellationToken cancellationToken)
    {
        var plan = new ModInstallPlan();
        var installedIds = ModLibraryService.Load(row.Game)
            .Select(mod => mod.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        plan.ManualItems.AddRange(selected.Where(item => item.Source != ModSource.Thunderstore));

        foreach (var manual in plan.ManualItems.ToList())
        {
            plan.Items.Add(new ModPlanItem
            {
                Item = manual,
                IsDependency = false,
                IsInstalled = installedIds.Contains(manual.Id),
                Manual = true,
            });

            foreach (var required in manual.RequiredMods)
            {
                if (plan.Items.Any(item =>
                        item.Item.Id.Equals(required.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var dependencyItem = new ModCatalogItem
                {
                    Source = ModSource.Nexus,
                    Id = required.Id,
                    Slug = required.Id,
                    Name = required.Name,
                    Author = required.Author,
                    Version = required.Version,
                    IconUrl = required.IconUrl,
                    PageUrl = required.PageUrl,
                    FileSize = required.FileSize,
                };
                plan.Items.Add(new ModPlanItem
                {
                    Item = dependencyItem,
                    IsDependency = true,
                    IsInstalled = installedIds.Contains(required.Id),
                    Manual = true,
                });
                plan.ManualItems.Add(dependencyItem);
            }
        }

        var thunderstoreItems = selected
            .Where(item => item.Source == ModSource.Thunderstore)
            .ToList();
        if (thunderstoreItems.Count == 0)
        {
            return plan;
        }

        var community = await EnsureCommunityAsync(row, false, cancellationToken);
        if (community is null)
        {
            return plan;
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task AddAsync(ModCatalogItem item, bool isDependency, int depth, bool isLoader = false)
        {
            if (depth > 4 || !visited.Add(item.Id))
            {
                return;
            }

            ModCatalogItem detail;
            try
            {
                detail = await _thunderstore.GetPackageDetailAsync(
                    community.Identifier, item, cancellationToken);
            }
            catch (Exception)
            {
                detail = item;
            }

            plan.Items.Add(new ModPlanItem
            {
                Item = detail,
                IsDependency = isDependency,
                IsLoader = isLoader,
                IsInstalled = installedIds.Contains(detail.Id),
            });

            foreach (var dependency in detail.Dependencies)
            {
                var dependencyDetail = await _thunderstore.GetPackageDetailByFullNameAsync(
                    community.Identifier, dependency, cancellationToken);
                if (dependencyDetail is not null)
                {
                    await AddAsync(dependencyDetail, true, depth + 1);
                }
            }
        }

        foreach (var item in thunderstoreItems)
        {
            await AddAsync(item, false, 0);
        }

        var loader = await _thunderstore.FindLoaderAsync(community.Identifier, cancellationToken);
        if (loader is not null)
        {
            await AddAsync(loader, true, 0, isLoader: true);
        }

        return plan;
    }

    public async Task<ModInstallResult> InstallPlanAsync(
        GameRow row,
        ModInstallPlan plan,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var missing = plan.Items
            .Where(item => item.IsSelected && !item.Manual && !item.IsInstalled
                           && item.Item.Source == ModSource.Thunderstore)
            .Select(item => item.Item)
            .ToList();
        var manual = plan.SelectedManualItems;

        if (missing.Count == 0)
        {
            return new ModInstallResult(
                manual.Count == 0,
                0,
                manual,
                manual.Count > 0
                    ? "Все Thunderstore-моды уже установлены или не выбраны. Nexus-моды скачиваются вручную."
                    : "Все выбранные моды уже установлены.");
        }

        var installed = 0;
        for (var index = 0; index < missing.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = index;
            var item = missing[index];
            var itemProgress = new Progress<ModInstallProgress>(value =>
            {
                var overall = (int)Math.Clamp(
                    ((position * 100.0) + value.Percent) / missing.Count, 0, 100);
                progress?.Report(new ModInstallProgress(overall, value.Status, value.Indeterminate));
            });
            await _thunderstore.DownloadAsync(row.Game, item, itemProgress, cancellationToken);
            var archive = Path.Combine(
                ModLibraryService.CacheDirectory(row.Game),
                ModLibraryService.SafeName(item.Id.Replace(':', '_')) + ".zip");
            ModLibraryService.AddOrUpdate(row.Game, item, archive);
            installed++;
        }

        return new ModInstallResult(
            installed > 0,
            installed,
            manual,
            $"Установлено модов: {installed}." + (manual.Count > 0
                ? $" Nexus-моды ({manual.Count}) нужно скачать вручную."
                : string.Empty));
    }

    public async Task<int> UpdateInstalledModsAsync(
        GameRow row,
        IReadOnlyList<InstalledMod> selected,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var thunderstoreMods = selected
            .Where(mod => mod.Source == ModSource.Thunderstore)
            .ToList();
        if (thunderstoreMods.Count == 0)
        {
            return 0;
        }

        var community = await EnsureCommunityAsync(row, false, cancellationToken);
        if (community is null)
        {
            return 0;
        }

        var updated = 0;
        foreach (var installed in thunderstoreMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ModCatalogItem latest;
            try
            {
                latest = await _thunderstore.GetPackageDetailAsync(
                    community.Identifier,
                    installed.Author,
                    installed.Name,
                    cancellationToken);
            }
            catch (Exception)
            {
                continue;
            }

            var itemProgress = new Progress<ModInstallProgress>(value =>
                progress?.Report(new ModInstallProgress(
                    value.Percent,
                    $"Обновляю «{installed.Name}»: {value.Status}",
                    value.Indeterminate)));
            await _thunderstore.DownloadAsync(row.Game, latest, itemProgress, cancellationToken);
            var archive = Path.Combine(
                ModLibraryService.CacheDirectory(row.Game),
                ModLibraryService.SafeName(latest.Id.Replace(':', '_')) + ".zip");
            ModLibraryService.AddOrUpdate(row.Game, latest, archive);
            updated++;
        }

        return updated;
    }

    public void SetModsEnabled(GameRow row, IEnumerable<string> ids, bool enabled) =>
        ModLibraryService.SetEnabled(row.Game, ids, enabled);

    public void DeleteInstalledMods(GameRow row, IReadOnlyList<InstalledMod> mods)
    {
        foreach (var mod in mods)
        {
            ModLibraryService.Remove(row.Game, mod.Id);
            ModLibraryService.DeleteArchive(mod);
        }
    }

    public Task<ManualModImportResult> ImportManualModAsync(
        GameRow row,
        string path,
        CancellationToken cancellationToken = default) =>
        ManualModImportService.ImportAsync(row.Game, path, cancellationToken);

    public async Task<ThunderstoreProfileExportResult> ExportThunderstoreProfileAsync(
        GameRow row,
        CancellationToken cancellationToken)
    {
        var installed = ModLibraryService.Load(row.Game);
        var exportable = installed
            .Where(mod => mod.Source == ModSource.Thunderstore)
            .Select(mod => new ThunderstoreProfileEntry(
                string.IsNullOrWhiteSpace(mod.Slug) ? $"{mod.Author}-{mod.Name}" : mod.Slug,
                mod.Version,
                mod.Enabled))
            .ToList();
        var skipped = installed.Count(mod => mod.Source != ModSource.Thunderstore);
        if (exportable.Count == 0)
        {
            return new ThunderstoreProfileExportResult(string.Empty, 0, skipped);
        }

        var code = await _thunderstore.ExportProfileCodeAsync(
            $"ZOC — {row.Name}",
            exportable,
            cancellationToken);
        return new ThunderstoreProfileExportResult(code, exportable.Count, skipped);
    }

    public async Task<ModInstallResult> ImportThunderstoreProfileAsync(
        GameRow row,
        string code,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var entries = await _thunderstore.ImportProfileCodeAsync(code, cancellationToken);
        if (entries.Count == 0)
        {
            return new ModInstallResult(false, 0, Array.Empty<ModCatalogItem>(),
                "В профиле нет модов.");
        }

        var community = await EnsureCommunityAsync(row, false, cancellationToken);
        if (community is null)
        {
            return new ModInstallResult(false, 0, Array.Empty<ModCatalogItem>(),
                "Игра не найдена на Thunderstore.");
        }

        var queue = new List<ModCatalogItem>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        async Task AddWithDependenciesAsync(ModCatalogItem item, bool? isEnabled, int depth)
        {
            if (depth > 4 || !visited.Add(item.Id))
            {
                if (isEnabled.HasValue)
                {
                    enabled[item.Id] = isEnabled.Value;
                }

                return;
            }

            ModCatalogItem detail;
            try
            {
                detail = await _thunderstore.GetPackageDetailAsync(
                    community.Identifier, item, cancellationToken);
            }
            catch (Exception)
            {
                detail = item;
            }

            queue.Add(detail);
            enabled[detail.Id] = isEnabled ?? true;

            foreach (var dependency in detail.Dependencies)
            {
                var dependencyDetail = await _thunderstore.GetPackageDetailByFullNameAsync(
                    community.Identifier, dependency, cancellationToken);
                if (dependencyDetail is not null)
                {
                    await AddWithDependenciesAsync(dependencyDetail, true, depth + 1);
                }
            }
        }

        foreach (var entry in entries)
        {
            var detail = await _thunderstore.GetPackageDetailByFullNameAsync(
                community.Identifier,
                entry.FullName,
                entry.Version,
                cancellationToken);
            if (detail is null && !string.IsNullOrWhiteSpace(entry.Version))
            {
                // В профиле может быть указана уже снятая версия — пробуем актуальную.
                detail = await _thunderstore.GetPackageDetailByFullNameAsync(
                    community.Identifier,
                    entry.FullName,
                    cancellationToken);
            }

            if (detail is not null)
            {
                await AddWithDependenciesAsync(detail, entry.Enabled, 0);
            }
            else
            {
                _journal.Warn($"Импорт профиля: мод «{entry.FullName}» не найден для игры «{row.Name}».");
            }
        }

        var loader = await _thunderstore.FindLoaderAsync(community.Identifier, cancellationToken);
        if (loader is not null)
        {
            await AddWithDependenciesAsync(loader, true, 0);
        }

        if (queue.Count == 0)
        {
            return new ModInstallResult(false, 0, Array.Empty<ModCatalogItem>(),
                $"В профиле {entries.Count} мод(ов), но ни один не найден для игры "
                + $"«{row.Name}» на Thunderstore. Проверьте, что код от профиля этой игры.");
        }

        var existing = ModLibraryService.Load(row.Game);
        var keep = existing.Where(mod => mod.Source != ModSource.Thunderstore).ToList();
        ModLibraryService.Save(row.Game, keep);

        var installed = 0;
        var failed = 0;
        for (var index = 0; index < queue.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = index;
            var item = queue[index];
            var itemProgress = new Progress<ModInstallProgress>(value =>
            {
                var overall = (int)Math.Clamp(
                    ((position * 100.0) + value.Percent) / queue.Count, 0, 100);
                progress?.Report(new ModInstallProgress(overall, value.Status, value.Indeterminate));
            });

            try
            {
                await _thunderstore.DownloadAsync(row.Game, item, itemProgress, cancellationToken);
                var archive = Path.Combine(
                    ModLibraryService.CacheDirectory(row.Game),
                    ModLibraryService.SafeName(item.Id.Replace(':', '_')) + ".zip");
                var installedMod = ModLibraryService.AddOrUpdate(row.Game, item, archive);
                installedMod.Enabled = enabled.TryGetValue(item.Id, out var isEnabled) ? isEnabled : true;
                installed++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                _journal.Warn($"Импорт профиля: не удалось установить «{item.Name}»: {ex.Message}");
            }
        }

        var library = ModLibraryService.Load(row.Game);
        ModLibraryService.Save(row.Game, library);
        var message = $"Импортировано модов: {installed} (включая зависимости).";
        if (failed > 0)
        {
            message += $" Не удалось установить: {failed}.";
        }

        return new ModInstallResult(
            installed > 0,
            installed,
            Array.Empty<ModCatalogItem>(),
            message);
    }

    private async Task<int> UpdateOutdatedModsAsync(
        GameRow row,
        IReadOnlyList<InstalledMod> mods,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var thunderstoreMods = mods
            .Where(mod => mod.Source == ModSource.Thunderstore && mod.Enabled)
            .ToList();
        if (thunderstoreMods.Count == 0)
        {
            return 0;
        }

        var community = await EnsureCommunityAsync(row, false, cancellationToken);
        if (community is null)
        {
            return 0;
        }

        var updated = 0;
        for (var index = 0; index < thunderstoreMods.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var installed = thunderstoreMods[index];
            ModCatalogItem latest;
            try
            {
                latest = await _thunderstore.GetPackageDetailAsync(
                    community.Identifier,
                    installed.Author,
                    installed.Name,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _journal.Warn($"Не удалось проверить обновление «{installed.Name}»: {ex.Message}");
                continue;
            }

            if (string.Equals(latest.Version, installed.Version, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var itemProgress = new Progress<ModInstallProgress>(value =>
            {
                progress?.Report(new ModInstallProgress(
                    value.Percent,
                    $"Обновляю «{installed.Name}»: {value.Status}",
                    value.Indeterminate));
            });
            try
            {
                await _thunderstore.DownloadAsync(row.Game, latest, itemProgress, cancellationToken);
                var archive = Path.Combine(
                    ModLibraryService.CacheDirectory(row.Game),
                    ModLibraryService.SafeName(latest.Id.Replace(':', '_')) + ".zip");
                ModLibraryService.AddOrUpdate(row.Game, latest, archive);
                updated++;
                _journal.Ok($"Мод «{installed.Name}» обновлён: {installed.Version} → {latest.Version}.");
            }
            catch (Exception ex)
            {
                _journal.Warn($"Не удалось обновить «{installed.Name}»: {ex.Message}");
            }
        }

        return updated;
    }

    public async Task<ModsLaunchResult> LaunchWithModsAsync(
        GameRow row,
        IProgress<ModInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (_modsSessionActive)
        {
            return new ModsLaunchResult(false, "Сессия с модами уже активна.");
        }

        if (_coopSessionActive)
        {
            return new ModsLaunchResult(false, "Сначала закройте игру, запущенную с CO-OP модом.");
        }

        if (_gameSessions.IsActive)
        {
            return new ModsLaunchResult(false, "Сейчас активна игровая сессия с обходом.");
        }

        if (_testRunning)
        {
            var stage = string.IsNullOrWhiteSpace(TestStage)
                ? "идёт тестирование игры"
                : "тестирование: " + TestStage;
            return new ModsLaunchResult(
                false,
                $"Сейчас {stage}. Дождитесь завершения теста — прогресс виден в окне модов.");
        }

        var game = row.Game with { Name = row.Name };
        if (GamesService.IsGameRunning(game))
        {
            return new ModsLaunchResult(false, "Игра уже запущена. Закройте её.");
        }

        var library = ModLibraryService.Load(row.Game);
        var enabled = library.Where(mod => mod.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return new ModsLaunchResult(false, "Нет включённых модов. Включите моды и попробуйте снова.");
        }

        try
        {
            progress?.Report(new ModInstallProgress(0, "Проверяю обновления модов…", Indeterminate: true));
            var updated = await UpdateOutdatedModsAsync(row, enabled, progress, cancellationToken);
            if (updated > 0)
            {
                library = ModLibraryService.Load(row.Game);
                enabled = library.Where(mod => mod.Enabled).ToList();
                progress?.Report(new ModInstallProgress(
                    0,
                    $"Обновлено модов: {updated}. Применяю набор…",
                    Indeterminate: true));
            }
        }
        catch (OperationCanceledException)
        {
            return new ModsLaunchResult(false, "Проверка обновлений отменена.");
        }
        catch (Exception ex)
        {
            _journal.Warn("Проверка обновлений модов: " + ex.Message);
        }

        try
        {
            CoopModInstaller.RollbackPending(game);
        }
        catch (Exception ex)
        {
            return new ModsLaunchResult(false, "Не удалось отключить CO-OP мод: " + ex.Message);
        }

        try
        {
            var applied = await GameModsInstaller.ApplyAsync(game, library, progress, cancellationToken);
            if (!applied.Success)
            {
                return new ModsLaunchResult(false, applied.Message);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var sessionStarted = await TryBeginGameSessionAsync(game, cancellationToken);
            var launched = GamesService.Launch(game, row.LaunchArguments);
            _modsSessionActive = true;
            _journal.Ok($"Игра «{game.Name}» запущена с модами ({enabled.Count}).");
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            _ = MonitorModsAsync(game, launched, sessionStarted, _sessionCts.Token);
            return new ModsLaunchResult(true, applied.Message);
        }
        catch (OperationCanceledException)
        {
            await RestoreGameSessionAsync();
            TryRollbackMods(game);
            return new ModsLaunchResult(false, "Запуск с модами отменён.");
        }
        catch (Exception ex)
        {
            await RestoreGameSessionAsync();
            TryRollbackMods(game);
            _journal.Error("Моды: " + ex.Message);
            return new ModsLaunchResult(false, ex.Message);
        }
    }

    private async Task MonitorModsAsync(
        GameEntry game,
        Process? launched,
        bool sessionStarted,
        CancellationToken cancellationToken)
    {
        try
        {
            var tracked = await GamesService.WaitForGameExitAsync(
                game, launched, LogMuted, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!tracked)
            {
                _journal.Warn("Не удалось отследить закрытие игры. Моды останутся включёнными до следующего запуска.");
                return;
            }

            if (sessionStarted || _gameSessions.IsActive)
            {
                await RestoreGameSessionAsync();
            }

            var message = GameModsInstaller.RollbackPending(game);
            if (!string.IsNullOrWhiteSpace(message))
            {
                _journal.Ok($"Игра «{game.Name}» закрыта. {message}");
            }
        }
        catch (OperationCanceledException)
        {
            TryRollbackMods(game);
            await RestoreGameSessionAsync();
        }
        catch (Exception ex)
        {
            _journal.Error("Моды: " + ex.Message);
        }
        finally
        {
            _modsSessionActive = false;
            launched?.Dispose();
        }
    }

    private void TryRollbackMods(GameEntry game)
    {
        try
        {
            GameModsInstaller.RollbackPending(game);
        }
        catch (Exception ex)
        {
            _journal.Error("Моды: не удалось откатить набор: " + ex.Message);
        }
    }

    private async Task<bool> TryBeginGameSessionAsync(GameEntry game, CancellationToken cancellationToken)
    {
        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            _journal.Warn("Папка zapret не настроена — запускаю без оптимизации обхода.");
            return false;
        }

        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для оптимизации обхода нужны права администратора — запускаю без неё.");
            return false;
        }

        var strategy = GamesService.ResolveGameStrategy(zapret, _settings);
        if (string.IsNullOrWhiteSpace(strategy))
        {
            _journal.Warn("В папке zapret не найдены стратегии — запускаю без оптимизации.");
            return false;
        }

        var optRow = Optimizer.FindRow(game);
        var hosts = optRow?.Hosts.ToList() ?? new List<string>();
        var excludeDomains = optRow?.ExcludeDomains ?? new List<string>();
        var mode = optRow?.Mode ?? "обход";

        try
        {
            _journal.Accent($"Запуск «{game.Name}»: сохраняю настройки zapret…");
            var message = await _gameSessions.BeginAsync(
                game,
                hosts,
                excludeDomains,
                mode,
                strategy,
                cancellationToken);
            _journal.Ok(message);
            IsBypassRunning = true;
            NotifySessionChanged();
            return true;
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось включить оптимизацию обхода: " + ex.Message);
            return false;
        }
    }

    private async Task RestoreGameSessionAsync()
    {
        if (!_gameSessions.IsActive)
        {
            await UpdateBypassStateAsync();
            NotifySessionChanged();
            return;
        }

        try
        {
            var message = await _gameSessions.RestoreAsync();
            if (message.Contains("замечания", StringComparison.OrdinalIgnoreCase))
            {
                _journal.Warn(message);
            }
            else
            {
                _journal.Ok(message);
            }
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось вернуть настройки zapret: " + ex.Message);
        }

        await UpdateBypassStateAsync();
        NotifySessionChanged();
    }

    public bool IsCoopModInstalled(CoopModInfo mod) =>
        CoopModInstaller.IsCached(mod);

    public void DeleteCoopMod(CoopModInfo mod)
    {
        CoopModInstaller.DeleteCached(mod);
        var keys = _settings.CoopDefaultMods
            .Where(pair => pair.Value.Equals(mod.Id, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in keys)
        {
            _settings.CoopDefaultMods.Remove(key);
        }

        if (keys.Count > 0)
        {
            SettingsStore.Save(_settings);
        }
    }

    private static string CoopDefaultKey(GameRow row) =>
        row.Game.Launcher + "|" + row.Game.Id;

    public CoopModInfo? GetDefaultCoopMod(GameRow row)
    {
        if (!_settings.CoopDefaultMods.TryGetValue(CoopDefaultKey(row), out var id)
            || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return row.CoopMods.FirstOrDefault(mod =>
            mod.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsDefaultCoopMod(GameRow row, CoopModInfo mod)
    {
        return _settings.CoopDefaultMods.TryGetValue(CoopDefaultKey(row), out var id)
               && id.Equals(mod.Id, StringComparison.OrdinalIgnoreCase);
    }

    public void SetDefaultCoopMod(GameRow row, CoopModInfo mod)
    {
        _settings.CoopDefaultMods[CoopDefaultKey(row)] = mod.Id;
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить CO-OP мод по умолчанию: " + ex.Message);
        }
    }

    public async Task<CoopLaunchResult> LaunchWithCoopAsync(
        GameRow row,
        CoopModInfo mod,
        IProgress<CoopProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (_coopSessionActive)
        {
            return new CoopLaunchResult(false, false, "CO-OP сессия уже активна. Закройте игру.", null);
        }

        if (_gameSessions.IsActive)
        {
            return new CoopLaunchResult(
                false,
                false,
                "Сейчас активна игровая сессия с обходом. Сначала закройте игру.",
                null);
        }

        if (CoopModInstaller.GetGameFolder(row.Game) is null)
        {
            return new CoopLaunchResult(
                false,
                false,
                "Папка игры не найдена. Проверьте путь установки.",
                null);
        }

        var game = row.Game with { Name = row.Name };
        if (GamesService.IsGameRunning(game))
        {
            return new CoopLaunchResult(
                false,
                false,
                "Игра уже запущена. Закройте её перед запуском с CO-OP модом.",
                null);
        }

        if (!EnsureTemporaryModsDisabled(game, out _))
        {
            return new CoopLaunchResult(false, false, "Не удалось отключить временные моды.", null);
        }

        try
        {
            var installed = await CoopModInstaller.EnsureInstalledAsync(
                game,
                mod,
                progress,
                cancellationToken);

            if (!installed.Success)
            {
                return new CoopLaunchResult(
                    false,
                    installed.NeedsManualInstall,
                    installed.Message,
                    installed.PageUrl);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var sessionStarted = await TryBeginGameSessionAsync(game, cancellationToken);
            var launched = GamesService.Launch(game, row.LaunchArguments);
            _coopSessionActive = true;
            _journal.Ok($"Игра «{game.Name}» запущена с CO-OP модом «{mod.Project}».");
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            _ = MonitorCoopAsync(game, launched, sessionStarted, _sessionCts.Token);
            return new CoopLaunchResult(true, false, installed.Message, null);
        }
        catch (OperationCanceledException)
        {
            await RestoreGameSessionAsync();
            TryRollbackCoop(game);
            return new CoopLaunchResult(false, false, "Запуск с CO-OP отменён.", null);
        }
        catch (Exception ex)
        {
            await RestoreGameSessionAsync();
            TryRollbackCoop(game);
            _journal.Error("CO-OP: " + ex.Message);
            return new CoopLaunchResult(false, false, ex.Message, mod.PageUrl);
        }
    }

    private async Task MonitorCoopAsync(
        GameEntry game,
        Process? launched,
        bool sessionStarted,
        CancellationToken cancellationToken)
    {
        try
        {
            var tracked = await GamesService.WaitForGameExitAsync(
                game,
                launched,
                LogMuted,
                cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!tracked)
            {
                _journal.Warn(
                    "Не удалось отследить закрытие игры. CO-OP мод останется включённым "
                    + "до следующего запуска игры или ручной очистки.");
                return;
            }

            if (sessionStarted || _gameSessions.IsActive)
            {
                await RestoreGameSessionAsync();
            }

            var message = CoopModInstaller.RollbackPending(game);
            if (!string.IsNullOrWhiteSpace(message))
            {
                _journal.Ok($"Игра «{game.Name}» закрыта. {message}");
            }
        }
        catch (OperationCanceledException)
        {
            TryRollbackCoop(game);
            await RestoreGameSessionAsync();
        }
        catch (Exception ex)
        {
            _journal.Error("CO-OP: " + ex.Message);
        }
        finally
        {
            _coopSessionActive = false;
            launched?.Dispose();
        }
    }

    private bool EnsureTemporaryModsDisabled(GameEntry game, out string? message)
    {
        if (GamesService.IsGameRunning(game))
        {
            message = null;
            _journal.Warn("Игра уже запущена. Закройте её, чтобы ZOC мог отключить временные моды.");
            return false;
        }

        var messages = new List<string>();
        try
        {
            var coop = CoopModInstaller.RollbackPending(game);
            if (!string.IsNullOrWhiteSpace(coop))
            {
                messages.Add(coop);
            }
        }
        catch (Exception ex)
        {
            _journal.Error("CO-OP: " + ex.Message);
            message = null;
            ZocMessageBox.Show(
                "Не удалось отключить ранее установленный CO-OP мод:\n" + ex.Message,
                "Игры",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        try
        {
            var mods = GameModsInstaller.RollbackPending(game);
            if (!string.IsNullOrWhiteSpace(mods))
            {
                messages.Add(mods);
            }
        }
        catch (Exception ex)
        {
            _journal.Error("Моды: " + ex.Message);
            message = null;
            ZocMessageBox.Show(
                "Не удалось отключить ранее установленные моды:\n" + ex.Message,
                "Игры",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        message = messages.Count > 0 ? string.Join(" ", messages) : null;
        if (!string.IsNullOrWhiteSpace(message))
        {
            _journal.Muted(message);
        }

        return true;
    }

    private void TryRollbackCoop(GameEntry game)
    {
        try
        {
            CoopModInstaller.RollbackPending(game);
        }
        catch (Exception ex)
        {
            _journal.Error("CO-OP: не удалось откатить мод: " + ex.Message);
        }
    }

    private void Launch()
    {
        if (SelectedGame is null)
        {
            _journal.Warn("Сначала выделите игру в списке.");
            return;
        }

        LaunchGame(SelectedGame);
    }

    private void LaunchGame(GameRow row)
    {
        var key = row.Launcher + "|" + row.Id;
        if (_recentLaunches.TryGetValue(key, out var last)
            && (DateTime.UtcNow - last).TotalSeconds < 2)
        {
            _journal.Muted($"«{row.Name}» уже запускается — повторный клик пропущен.");
            return;
        }

        _recentLaunches[key] = DateTime.UtcNow;

        if (!EnsureTemporaryModsDisabled(row.Game, out _))
        {
            return;
        }

        try
        {
            GamesService.Launch(row.Game, row.LaunchArguments);
            _journal.Ok($"Запускаю «{row.Name}»…");
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Игры", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task LaunchWithBypassAsync()
    {
        if (SelectedGame is null)
        {
            _journal.Warn("Сначала выделите игру в списке.");
            return;
        }

        await LaunchWithBypassCoreAsync(SelectedGame, null);
    }

    private async Task LaunchWithBypassCoreAsync(GameRow? row, string? strategyOverride)
    {
        if (row is null)
        {
            _journal.Warn("Сначала выделите игру в списке.");
            return;
        }

        if (_gameSessions.IsActive)
        {
            _journal.Warn("Игровая сессия уже активна. Дождитесь закрытия игры или нажмите «Остановить обход».");
            return;
        }

        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            _journal.Warn("Сначала укажите корректную папку zapret в разделе Zapret → «Управление».");
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            ZocMessageBox.Show(
                "Для запуска обхода нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Игры",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var strategy = !string.IsNullOrWhiteSpace(strategyOverride)
            ? strategyOverride
            : string.IsNullOrWhiteSpace(GameStrategy)
                ? GamesService.ResolveGameStrategy(zapret, _settings)
                : GameStrategy;

        if (string.IsNullOrEmpty(strategy))
        {
            ZocMessageBox.Show("В папке zapret не найдены стратегии.", "Игры");
            return;
        }

        if (!EnsureTemporaryModsDisabled(row.Game, out _))
        {
            return;
        }

        var game = row.Game with { Name = row.Name };
        var optRow = Optimizer.FindRow(row.Game);
        var hosts = optRow?.Hosts.ToList() ?? new List<string>();
        var excludeDomains = optRow?.ExcludeDomains ?? new List<string>();
        var mode = optRow?.Mode ?? "обход";

        try
        {
            _journal.Accent($"Запуск «{game.Name}» со стратегией «{strategy}»: сохраняю настройки zapret…");
            var message = await _gameSessions.BeginAsync(
                game,
                hosts,
                excludeDomains,
                mode,
                strategy);
            _journal.Ok(message);
            NotifySessionChanged();

            var launched = GamesService.Launch(game, row.LaunchArguments);
            IsBypassRunning = true;
            _journal.Ok(
                $"Игра «{game.Name}» запущена. После закрытия игры настройки zapret вернутся из бэкапа.");

            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            _ = MonitorGameAsync(game, launched, _sessionCts.Token);
        }
        catch (Exception ex)
        {
            if (_gameSessions.IsActive)
            {
                try
                {
                    var restore = await _gameSessions.RestoreAsync();
                    _journal.Warn("Обход отменён: " + restore);
                }
                catch (Exception restoreError)
                {
                    _journal.Error("Не удалось откатить настройки: " + restoreError.Message);
                }
            }

            NotifySessionChanged();
            _journal.Error("Игры: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Игры", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Тестирует доступность серверов игры на нескольких стратегиях zapret,
    /// выбирает лучшую и запускает игру с ней. После закрытия игры GameSessionService
    /// возвращает все настройки zapret в исходное состояние.
    /// </summary>
    public async Task LaunchWithTestingAsync(GameRow row)
    {
        if (_testRunning)
        {
            _journal.Warn("Тестирование уже выполняется. Дождитесь завершения.");
            return;
        }

        SelectedGame = row;

        if (_gameSessions.IsActive)
        {
            _journal.Warn("Игровая сессия уже активна. Дождитесь закрытия игры или нажмите «Остановить обход».");
            return;
        }

        if (!EnsureTemporaryModsDisabled(row.Game, out _))
        {
            return;
        }

        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            _journal.Warn("Сначала укажите корректную папку zapret в разделе Zapret → «Управление».");
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            ZocMessageBox.Show(
                "Для тестирования и запуска с обходом нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Тестирование игры",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _testRunning = true;
        _testStage = "Подготовка к проверке…";
        _testProgress = 0;
        OnPropertyChanged(nameof(IsTestRunning));
        OnPropertyChanged(nameof(TestStage));
        OnPropertyChanged(nameof(TestProgress));
        OnPropertyChanged(nameof(TestStatusText));
        try
        {
            var targets = BuildGameTargets(row);
            var strategies = SelectTestStrategies(zapret);
            if (strategies.Count == 0)
            {
                _journal.Warn("В папке zapret не найдены стратегии для тестирования.");
                return;
            }

            _journal.Accent(
                $"Тестирую серверы «{row.Name}»: {targets.Count} целей, {strategies.Count} стратегий. "
                + "Это может занять до пары минут…");

            var tester = new TesterService(zapret, _settings, (message, kind) => _journal.AddByKind(message, kind));
            var result = await tester.RunAsync(
                strategies,
                targets,
                deep: false,
                baseline: false,
                progress: (done, total, text) => UpdateTestStage(done, total, text));

            var best = result.Strategies
                .Where(item => item.Passed > 0)
                .OrderByDescending(item => item.Passed)
                .ThenBy(item => item.AvgMs)
                .FirstOrDefault();

            if (best is null)
            {
                _journal.Warn(
                    "Ни одна проверенная стратегия не открыла серверы игры. "
                    + "Запускаю с текущей стратегией — её можно сменить в списке справа.");
                await LaunchWithBypassCoreAsync(row, null);
                return;
            }

            _journal.Ok(
                $"Лучшая стратегия для «{row.Name}»: «{best.Strategy}» — "
                + $"{best.Passed}/{best.Total} целей, {best.AvgMs:F0} мс.");

            await LaunchWithBypassCoreAsync(row, best.Strategy);
        }
        catch (Exception ex)
        {
            _journal.Error("Тестирование игры: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Тестирование игры", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _testRunning = false;
            _testStage = string.Empty;
            _testProgress = 0;
            OnPropertyChanged(nameof(IsTestRunning));
            OnPropertyChanged(nameof(TestStage));
            OnPropertyChanged(nameof(TestProgress));
            OnPropertyChanged(nameof(TestStatusText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void UpdateTestStage(int done, int total, string text)
    {
        void Apply()
        {
            if (!_testRunning)
            {
                return;
            }

            _testStage = text;
            _testProgress = total > 0
                ? (int)Math.Clamp(done * 100.0 / total, 0, 100)
                : 0;
            OnPropertyChanged(nameof(TestStage));
            OnPropertyChanged(nameof(TestProgress));
            OnPropertyChanged(nameof(TestStatusText));
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(Apply));
            return;
        }

        Apply();
    }

    private IReadOnlyList<TestTarget> BuildGameTargets(GameRow row)
    {
        var targets = new List<TestTarget>();
        var optimizerRow = Optimizer.FindRow(row.Game);
        if (optimizerRow is not null)
        {
            foreach (var host in optimizerRow.Hosts.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var value = AddressService.Normalize(host);
                switch (AddressService.Classify(value))
                {
                    case "domain":
                        targets.Add(new TestTarget(value, "https://" + value, value));
                        break;
                    case "ip":
                        targets.Add(new TestTarget(value, string.Empty, value, "ping"));
                        break;
                }

                if (targets.Count >= 6)
                {
                    break;
                }
            }
        }

        if (targets.Count == 0)
        {
            targets.Add(new TestTarget("Steam", "https://store.steampowered.com", "store.steampowered.com"));
            targets.Add(new TestTarget("Epic", "https://www.epicgames.com", "www.epicgames.com"));
            targets.Add(new TestTarget("Google", "https://www.google.com", "www.google.com"));
        }

        return targets;
    }

    private List<string> SelectTestStrategies(ZapretService zapret)
    {
        var all = zapret.GetStrategies().Select(item => item.Name).ToList();
        var selected = new List<string>();

        void Add(string name)
        {
            if (selected.Count < 8
                && all.Contains(name, StringComparer.CurrentCultureIgnoreCase)
                && !selected.Contains(name, StringComparer.CurrentCultureIgnoreCase))
            {
                selected.Add(name);
            }
        }

        var configured = all.FirstOrDefault(name =>
            name.Equals(GameStrategy, StringComparison.CurrentCultureIgnoreCase));
        if (configured is not null)
        {
            Add(configured);
        }

        foreach (var name in all.Where(name =>
                     name.Contains("GAMES", StringComparison.OrdinalIgnoreCase)
                     || name.Contains("FAKE TLS AUTO", StringComparison.OrdinalIgnoreCase)))
        {
            Add(name);
        }

        foreach (var name in all.Where(name =>
                     name.StartsWith("general (ALT", StringComparison.OrdinalIgnoreCase)))
        {
            Add(name);
        }

        foreach (var name in all)
        {
            if (selected.Count >= 6)
            {
                break;
            }

            Add(name);
        }

        return selected;
    }

    private async Task MonitorGameAsync(GameEntry game, System.Diagnostics.Process? launched, CancellationToken cancellationToken)
    {
        try
        {
            var tracked = await GamesService.WaitForGameExitAsync(
                game,
                launched,
                LogMuted,
                cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!tracked)
            {
                _journal.Warn(
                    "Не удалось отследить закрытие игры. Обход останется включённым, "
                    + "пока вы не нажмёте «Остановить обход».");
                return;
            }

            var message = await _gameSessions.RestoreAsync();
            _journal.Ok($"Игра «{game.Name}» закрыта. Настройки zapret: {message}");
            await UpdateBypassStateAsync();
            NotifySessionChanged();
        }
        catch (OperationCanceledException)
        {
            // Остановка вручную или выход из ZOC.
        }
        catch (Exception ex)
        {
            _journal.Error("Игровая сессия: " + ex.Message);
        }
        finally
        {
            launched?.Dispose();
        }
    }

    private async Task StopBypassAsync()
    {
        try
        {
            if (_gameSessions.IsActive)
            {
                _sessionCts?.Cancel();
                var message = await _gameSessions.RestoreAsync();
                if (message.Contains("замечания", StringComparison.OrdinalIgnoreCase))
                {
                    _journal.Warn(message);
                }
                else
                {
                    _journal.Ok(message);
                }
                await UpdateBypassStateAsync();
                NotifySessionChanged();
                return;
            }

            var zapret = new ZapretService(_settings.ZapretDir);
            if (!zapret.IsValid)
            {
                return;
            }

            if (!WindowsNative.IsAdmin())
            {
                ZocMessageBox.Show(
                    "Для остановки обхода нужны права администратора.",
                    "Игры",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var service = await zapret.GetServiceAsync();
            if (service.Running)
            {
                _journal.Ok(await zapret.StopServiceAsync());
            }
            else
            {
                await zapret.StopWinwsAsync();
                _journal.Ok("winws.exe остановлен.");
            }

            IsBypassRunning = false;
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            ZocMessageBox.Show(ex.Message, "Игры", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public async Task RecoverSessionAsync()
    {
        try
        {
            var message = await _gameSessions.RecoverAsync();
            if (!string.IsNullOrWhiteSpace(message))
            {
                _journal.Warn(message);
                await UpdateBypassStateAsync();
            }

            NotifySessionChanged();
        }
        catch (Exception ex)
        {
            _journal.Error("Восстановление игровой сессии: " + ex.Message);
        }
    }

    /// <summary>Вызывается при выходе из ZOC: не оставляем временные настройки zapret.</summary>
    public void RestoreSessionOnExit()
    {
        if (!_gameSessions.IsActive)
        {
            return;
        }

        try
        {
            _sessionCts?.Cancel();
        }
        catch (Exception)
        {
            // Уже отменено.
        }

        // Сессия восстанавливается в фоне; при следующем запуске RecoverSessionAsync
        // всё равно проверит сохранённое состояние. Не блокируем закрытие окна.
        _ = Task.Run(async () =>
        {
            try
            {
                await _gameSessions.RestoreAsync(silent: true);
            }
            catch (Exception)
            {
                // При выходе приложения ошибки восстановления уже не показываем.
            }
        });
    }

    private async Task UpdateBypassStateAsync()
    {
        try
        {
            var zapret = new ZapretService(_settings.ZapretDir);
            if (!zapret.IsValid)
            {
                IsBypassRunning = false;
                return;
            }

            var status = await zapret.GetStatusAsync();
            IsBypassRunning = status.Service.Running || status.WinwsPids.Count > 0;
        }
        catch (Exception)
        {
            IsBypassRunning = false;
        }
    }

    private void LogMuted(string line)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => _journal.Muted(line)));
            return;
        }

        _journal.Muted(line);
    }

    private void NotifySessionChanged()
    {
        UpdateSessionBadges();
        OnPropertyChanged(nameof(IsGameSessionActive));
        OnPropertyChanged(nameof(GameSessionText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateSessionBadges()
    {
        var active = _gameSessions.IsActive ? _gameSessions.ActiveGameName : string.Empty;
        foreach (var row in Games)
        {
            row.IsBypassActive = active.Length > 0
                && string.Equals(row.Name, active, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void AddGame()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить игру",
            Filter = "Игры (*.exe)|*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog() == true)
        {
            _ = AddGameFromPathAsync(dialog.FileName, null);
        }
    }

    public async Task AddGameFromPathAsync(string path, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _journal.Warn("Файл игры не найден: " + path);
            return;
        }

        var fullPath = Path.GetFullPath(path);
        if (_settings.CustomLauncherGames.Any(item =>
                string.Equals(
                    SafeFullPath(item.Path),
                    fullPath,
                    StringComparison.OrdinalIgnoreCase)))
        {
            _journal.Muted($"«{Path.GetFileNameWithoutExtension(fullPath)}» уже добавлена вручную.");
            return;
        }

        var name = (displayName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            try
            {
                name = (FileVersionInfo.GetVersionInfo(fullPath).ProductName ?? string.Empty).Trim();
            }
            catch (Exception)
            {
                name = string.Empty;
            }
        }

        if (name.Length == 0)
        {
            name = Path.GetFileNameWithoutExtension(fullPath);
        }

        _settings.CustomLauncherGames.Add(new CustomLauncherGame(name, fullPath));
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Игра добавлена, но настройки не сохранились: " + ex.Message);
        }

        _journal.Ok($"Игра «{name}» добавлена вручную.");
        await RefreshAsync();
        SelectedGame = Games.FirstOrDefault(row =>
            row.Game.Launcher == "custom"
            && string.Equals(SafeFullPath(row.Game.InstallPath), fullPath, StringComparison.OrdinalIgnoreCase));
    }

    private async Task RemoveCustomGameAsync()
    {
        var game = SelectedGame;
        if (game is null || game.Game.Launcher != "custom")
        {
            return;
        }

        var answer = ZocMessageBox.Show(
            $"Удалить «{game.Name}» из библиотеки? Файлы игры останутся на диске.",
            "Удалить игру",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var path = SafeFullPath(game.Game.InstallPath);
        _settings.CustomLauncherGames.RemoveAll(item =>
            string.Equals(SafeFullPath(item.Path), path, StringComparison.OrdinalIgnoreCase));
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить настройки: " + ex.Message);
        }

        _journal.Ok($"Игра «{game.Name}» удалена из списка.");
        SelectedGame = null;
        await RefreshAsync();
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return path;
        }
    }

    private void OpenFolder()
    {
        if (SelectedGame is null)
        {
            _journal.Warn("Сначала выделите игру в списке.");
            return;
        }

        var path = SelectedGame.Game.InstallPath;
        if (File.Exists(path))
        {
            path = Path.GetDirectoryName(path) ?? path;
        }

        if (!Directory.Exists(path))
        {
            _journal.Warn("Папка игры не найдена.");
            return;
        }

        AppPaths.OpenInExplorer(path);
    }

    private bool FilterGame(object item) =>
        item is GameRow game
        && (_launcherFilter == "all"
            || (_launcherFilter == "other"
                ? game.Launcher is "gog" or "xbox" or "battlenet" or "ubisoft"
                : string.Equals(game.Launcher, _launcherFilter, StringComparison.OrdinalIgnoreCase)))
        && (string.IsNullOrWhiteSpace(_search)
            || game.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)
            || game.Id.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase));

    public void NotifyNoStrategies() =>
        _journal.Warn("Стратегии не найдены — проверьте папку zapret в разделе Zapret → «Управление».");

    private static string LauncherDisplayName(string launcher) => launcher switch
    {
        "steam" => "Steam",
        "epic" => "Epic Games",
        "gog" => "GOG",
        "xbox" => "Xbox",
        "battlenet" => "Battle.net",
        "ubisoft" => "Ubisoft",
        "custom" => "добавленные вручную",
        _ => launcher,
    };

    private static HttpClient CreateCoverClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZOC/1.0");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Referer",
            "https://store.steampowered.com/");
        return client;
    }

    private static IEnumerable<string> CoverUrls(GameEntry game)
    {
        if (!string.IsNullOrEmpty(game.CoverUrl))
        {
            yield return game.CoverUrl;
        }

        yield return $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{game.Id}/header.jpg";
        yield return $"https://cdn.akamai.steamstatic.com/steam/apps/{game.Id}/header.jpg";
    }

    private async Task LoadCoversAsync()
    {
        if (_loadingCovers)
        {
            return;
        }

        _loadingCovers = true;
        try
        {
            Directory.CreateDirectory(CoverDir);

            using var gate = new SemaphoreSlim(4);
            var tasks = Games
                .Where(row => row.Cover is null
                              && !CoverFailures.Contains(row.Id)
                              && (row.Game.Launcher == "steam"
                                  || !string.IsNullOrWhiteSpace(row.CoverPath)))
                .Select(async row =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var cover = await LoadCoverAsync(row);
                        if (cover is not null)
                        {
                            row.Cover = cover;
                        }
                        else
                        {
                            CoverFailures.Add(row.Id);
                        }
                    }
                    catch (Exception)
                    {
                        // Обложка не критична.
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

            await Task.WhenAll(tasks);
        }
        finally
        {
            _loadingCovers = false;
        }
    }

    private static async Task<ImageSource?> LoadCoverAsync(GameRow row)
    {
        var game = row.Game;
        var file = game.Launcher == "steam"
            ? Path.Combine(CoverDir, $"steam_{game.Id}.jpg")
            : string.Empty;
        byte[]? bytes = null;

        // Пользовательская обложка имеет приоритет над всем остальным.
        if (!string.IsNullOrWhiteSpace(row.CoverPath) && File.Exists(row.CoverPath))
        {
            try
            {
                bytes = await File.ReadAllBytesAsync(row.CoverPath);
            }
            catch (Exception)
            {
                bytes = null;
            }
        }

        if (bytes is null && file.Length > 0 && File.Exists(file) && new FileInfo(file).Length >= 1000)
        {
            try
            {
                bytes = await File.ReadAllBytesAsync(file);
            }
            catch (Exception)
            {
                bytes = null;
            }
        }

        if (bytes is null)
        {
            if (!string.IsNullOrEmpty(game.LocalCover) && File.Exists(game.LocalCover))
            {
                try
                {
                    bytes = await File.ReadAllBytesAsync(game.LocalCover);
                }
                catch (Exception)
                {
                    bytes = null;
                }
            }
        }

        if (bytes is null && game.Launcher == "steam")
        {
            foreach (var url in CoverUrls(game))
            {
                try
                {
                    var downloaded = await CoverHttp.GetByteArrayAsync(url);
                    if (downloaded.Length < 1000)
                    {
                        continue;
                    }

                    bytes = downloaded;
                    break;
                }
                catch (Exception)
                {
                    // Пробуем следующий CDN.
                }
            }
        }

        if (bytes is null)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 256;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            if (file.Length > 0)
            {
                try
                {
                    Directory.CreateDirectory(CoverDir);
                    var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    await File.WriteAllBytesAsync(temp, bytes);
                    File.Move(temp, file, overwrite: true);
                }
                catch (Exception)
                {
                    // Кэш не критичен — картинка уже загружена.
                }
            }

            return bitmap;
        }
        catch (Exception)
        {
            if (file.Length > 0)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception)
                {
                    // Файл уже удалён или занят.
                }
            }

            return null;
        }
    }

    private void ReportError(Exception ex) => _journal.Error(ex.Message);
}
