using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class MusicSpeedOption : ObservableObject
{
    private bool _isSelected;

    public MusicSpeedOption(double value, string label)
    {
        Value = value;
        Label = label;
    }

    public double Value { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public sealed record PlaylistTransferResult(
    bool Success,
    int Added,
    int Skipped,
    string? Error = null,
    int Failed = 0);

public sealed record PlaylistTransferProgress(int Processed, int Total);

public sealed class MusicSectionItem : ObservableObject
{
    private bool _isSelected;
    private bool _isVisible = true;

    public MusicSectionItem(string key, string label, string glyph = "")
    {
        Key = key;
        Label = label;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Label { get; }
    public string Glyph { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => Set(ref _isVisible, value);
    }
}

public enum MusicServiceKind
{
    Vk,
    YandexMusic,
    Downloads,
    AudioParty,
}

public sealed partial class MusicViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly Action? _showMusicPage;
    private VkMusicService _service;
    private VkClientKind _clientKind;
    private VkApiMode _apiMode;
    private readonly MusicSectionItem _homeSection;
    private readonly MusicSectionItem _favoritesSection;
    private readonly MusicSectionItem _pinnedSection;
    private readonly MusicSectionItem _playlistsSection;
    private readonly MusicSectionItem _friendsSection;
    private readonly MusicSectionItem _recommendationsSection;
    private readonly MusicSectionItem _top100Section;
    private bool _top100Loading;
    private bool _uncensoredSearchBusy;
    private readonly Dictionary<string, DateTime> _vkMissUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _fkcAudioMissUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _top100Loaded;
    private bool _top100GenresLoaded;
    private bool _top100AlbumsLoaded;
    private bool _top100AlbumsView;
    private bool _top100GenreLoading;
    private MusicChartCard? _selectedTopGenre;
    private List<VkAudioTrack> _mainTop100Tracks = new();
    private string _top100Title = $"Топ-100 треков {DateTime.Now.Year}";
    private string _top100Subtitle = "Самые прослушиваемые треки года в Яндекс Музыке";
    private string _topAlbumsTitle = "Топ-100 альбомов";
    private string _topAlbumsSubtitle = "Самые прослушиваемые альбомы в Яндекс Музыке";
    private bool _recommendationsLoading;
    private bool _recommendationsLoaded;
    private readonly List<MusicRecommendation> _vkRecommendationsSnapshot = new();
    private readonly List<MusicRecommendation> _yandexRecommendationsSnapshot = new();
    private bool _yandexDiscoverLoading;
    private bool _yandexReleasesLoaded;
    private bool _yandexSimilarLoaded;
    private string _similarTracksSeedText = string.Empty;
    private string _yandexSimilarTracksSeedText = string.Empty;
    private readonly List<VkAudioTrack> _yandexSimilarTracksSnapshot = new();
    private readonly List<VkAudioTrack> _vkSimilarTracksSnapshot = new();
    private bool _vkSimilarLoading;
    private int _vkFavoritesTotal;
    private int _yandexFavoritesTotal;
    private bool _isRecommendationOpen;
    private MusicRecommendation? _selectedRecommendation;
    private bool _isArtistOpen;
    private bool _artistLoading;
    private VkArtistInfo? _selectedArtist;
    private int _artistGeneration;

    private string _authPaste = string.Empty;
    private string _vkApiToken = string.Empty;
    private string _libraryFilter = string.Empty;
    private int _searchGeneration;
    private bool _searchingTracks;
    private string _statusText = string.Empty;
    private string _errorText = string.Empty;
    private bool _isAuthorized;
    private MusicServiceKind _selectedService;
    private MusicServiceKind _lastMusicService;
    private int _serviceGeneration;
    private bool _switchingService;
    private YandexMusicService? _yandexService;
    private bool _yandexAuthorized;
    private bool _waveStarting;
    private readonly HashSet<string> _recentlyPlayedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _recentlyPlayedOrder = new();
    private readonly object _recentlyPlayedGate = new();
    private string _yandexApiKeyInput = string.Empty;
    private string _yandexAuthStatus = string.Empty;
    private bool _isBusy;
    private bool _favoritesTransferLoading;
    private bool _loaded;
    private bool _refreshing;
    private readonly SemaphoreSlim _mirrorGate = new(1, 1);
    private readonly HashSet<string> _knownProtectedCacheKeys =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _resumeAttempted;
    private HashSet<string>? _lastProtectedCacheKeys;
    private VkUserInfo? _user;
    private string _userName = string.Empty;
    private VkUserInfo? _vkUserCache;
    private VkUserInfo? _yandexUserCache;
    private readonly List<VkAudioTrack> _vkFavoritesSnapshot = new();
    private readonly List<VkPlaylist> _vkPlaylistsSnapshot = new();
    private bool _vkSnapshotReady;
    private string _vkStatus = string.Empty;
    private readonly List<VkAudioTrack> _yandexFavoritesSnapshot = new();
    private readonly List<VkPlaylist> _yandexPlaylistsSnapshot = new();
    private bool _yandexSnapshotReady;
    private bool _previewsLoading;
    private string _yandexStatus = string.Empty;
    private bool _libraryLoading;
    private VkPlaylist? _selectedPlaylist;
    private bool _isPlaylistOpen;
    private VkFriend? _selectedFriend;
    private bool _isFriendOpen;
    private bool _isFriendPlaylistOpen;
    private VkPlaylist? _selectedFriendPlaylist;
    private bool _addingPlaylist;
    private List<VkPlaylist> _playlistsRaw = new();
    private string _activeSection = "home";
    private DateTime _loginBlockedUntil = DateTime.MinValue;
    private readonly DispatcherTimer _loginTimer;
    private readonly DispatcherTimer _filterTimer;
    private readonly DispatcherTimer _volumeSaveTimer;
    private readonly DispatcherTimer _resumeSaveTimer;
    private bool _hasLoginBlock;
    private int _favoritesOffset;
    private bool _favoritesHasMore = true;
    private bool _favoritesLoading;
    private readonly HashSet<string> _favoritesSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _favoriteKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VkAudioTrack> _favoritesCache = new();
    private readonly HashSet<string> _favoritesCacheSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _favoriteGate = new(1, 1);
    private readonly Dictionary<string, (VkAudioTrack Track, DateTime At)> _recentFavorites =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _recentUnfavorites =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _favoriteTogglesInFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _crossLikeInFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RecentFavoriteLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RecentUnfavoriteLifetime = TimeSpan.FromMinutes(2);
    private static readonly char[] QuerySeparators =
    {
        ' ', ',', '.', '-', '(', ')', '[', ']', '/', '&', '!', ':', ';', '+', '\'',
    };
    private readonly ObservableCollection<string> _searchSuggestions = new();
    private bool _searchSuggestionsOpen;
    private string? _suggestionSuppressedFor;
    private string? _suggestionsQuery;
    private bool _suggestionsMayOpen;
    private bool _suggestionsDirty;
    private bool _isPageActive = true;
    private Task? _favoritesCacheTask;
    private bool _favoritesCacheLoaded;
    private DateTime _favoritesPageCooldownUntil;
    private int _playlistOffset;
    private bool _playlistHasMore = true;
    private bool _playlistLoading;
    private readonly HashSet<string> _playlistSeen = new(StringComparer.OrdinalIgnoreCase);
    private bool _friendsLoaded;
    private bool _friendsLoading;
    private int _favoritesGeneration;
    private int _playlistGeneration;
    private readonly ObservableCollection<VkAudioTrack> _downloadedTracks = new RangeObservableCollection<VkAudioTrack>();
    private bool _downloadsLoading;
    private string _downloadsStatus = string.Empty;
    private string _downloadsFilter = string.Empty;

    public MusicViewModel(AppSettings settings, Journal journal, Action? showMusicPage = null)
    {
        _settings = settings;
        _journal = journal;
        _showMusicPage = showMusicPage;
        LoadTrackCovers();
        _selectedService = string.Equals(
            settings.MusicService,
            "yandex",
            StringComparison.OrdinalIgnoreCase)
            ? MusicServiceKind.YandexMusic
            : MusicServiceKind.Vk;
        _lastMusicService = _selectedService;
        _clientKind = string.Equals(settings.VkClient, "kate", StringComparison.OrdinalIgnoreCase)
            ? VkClientKind.Kate
            : string.Equals(settings.VkClient, "vkmobile", StringComparison.OrdinalIgnoreCase)
                ? VkClientKind.VkMobile
                : VkClientKind.Android;
        _apiMode = VkMusicService.ParseApiMode(settings.VkApiMode);
        _service = new VkMusicService(
            VkTokenStore.Unprotect(settings.VkTokenProtected),
            _clientKind,
            _apiMode);
        var cacheLimitGb = settings.MusicCacheLimitGb is 1 or 2 or 4 or 6 or 10
            ? settings.MusicCacheLimitGb
            : 2;
        VkMusicService.SetPlaybackCacheLimit(cacheLimitGb * 1024L * 1024L * 1024L);
        if (LoadProtectedCacheKeys(settings))
        {
            // Любимые уже известны из прошлой сессии — можно безопасно
            // подчистить кэш, если он превысил новый лимит.
            _ = Task.Run(async () =>
            {
                await Task.Delay(4000).ConfigureAwait(false);
                VkMusicService.PrunePlaybackCache();
            });
        }

        _userName = IsYandexService ? settings.YandexUserName : settings.VkUserName;
        _isAuthorized = !string.IsNullOrWhiteSpace(_service.Token) && settings.VkUserId > 0;
        if (_isAuthorized && !string.IsNullOrWhiteSpace(settings.VkUserName))
        {
            _vkUserCache = new VkUserInfo
            {
                Id = settings.VkUserId,
                FirstName = settings.VkUserName,
            };
            if (IsVkService)
            {
                _user = _vkUserCache;
            }
        }

        _libraryLoading = _isAuthorized;
        var yandexToken = VkTokenStore.Unprotect(settings.YandexTokenProtected);
        var legacyYandexToken = (settings.YandexApiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(yandexToken) && !string.IsNullOrWhiteSpace(legacyYandexToken))
        {
            yandexToken = legacyYandexToken;
            settings.YandexTokenProtected = VkTokenStore.Protect(legacyYandexToken);
            settings.YandexApiKey = string.Empty;
            Save();
        }

        _yandexApiKeyInput = string.Empty;
        if (!string.IsNullOrWhiteSpace(yandexToken))
        {
            _yandexService = new YandexMusicService(yandexToken);
            _yandexAuthStatus = "Токен сохранён. Нажмите «Войти» для проверки.";
        }

        // FkCensorData нужна и для аудио-замен, и для текстов без цензуры.
        // Начинаем загрузку сразу при старте, не дожидаясь первого трека:
        // так к открытию караоке база обычно уже готова.
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await CensorBypassService.EnsureLoadedAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // База необязательна — при первом треке попробуем ещё раз.
                }
            },
            CancellationToken.None);
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await ExternalLyricsService.WarmupAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Прогрев соединений необязателен.
                }
            },
            CancellationToken.None);

        Favorites = new RangeObservableCollection<VkAudioTrack>();
        Playlists = new RangeObservableCollection<VkPlaylist>();
        SearchResults = new RangeObservableCollection<VkAudioTrack>();
        TrackRows = new RangeObservableCollection<MusicTrackRow>();
        SearchRows = new RangeObservableCollection<MusicTrackRow>();
        PlaylistTracks = new RangeObservableCollection<VkAudioTrack>();
        MixTracks = new RangeObservableCollection<VkAudioTrack>();
        Friends = new RangeObservableCollection<VkFriend>();
        FriendFavorites = new RangeObservableCollection<VkAudioTrack>();
        FriendPlaylists = new RangeObservableCollection<VkPlaylist>();
        FriendPlaylistTracks = new RangeObservableCollection<VkAudioTrack>();
        Recommendations = new RangeObservableCollection<MusicRecommendation>();
        Releases = new RangeObservableCollection<VkAudioAlbum>();
        SimilarTracks = new RangeObservableCollection<VkAudioTrack>();
        Top100 = new RangeObservableCollection<VkAudioTrack>();
        TopGenres = new RangeObservableCollection<MusicChartCard>();
        TopAlbums = new RangeObservableCollection<VkAudioAlbum>();
        ArtistTracks = new RangeObservableCollection<VkAudioTrack>();
        ArtistPlaylists = new RangeObservableCollection<VkPlaylist>();
        ArtistAlbums = new RangeObservableCollection<VkAudioAlbum>();
        Favorites.CollectionChanged += OnFavoritesCollectionChanged;
        Playlists.CollectionChanged += (_, _) => NotifyHomeCounts();

        _homeSection = new MusicSectionItem("home", "Главная", "\uE80F");
        _favoritesSection = new MusicSectionItem("favorites", "Любимые треки", "\uEB51");
        _pinnedSection = new MusicSectionItem("pinned", "Закреплённые", "\uE718");
        _playlistsSection = new MusicSectionItem("playlists", "Плейлисты", "\uE8FD");
        _friendsSection = new MusicSectionItem("friends", "Друзья", "\uE716");
        _recommendationsSection = new MusicSectionItem("recommendations", "Миксы", "\uE8D6");
        _top100Section = new MusicSectionItem("top100", "Топ-100", "\uE734");
        Sections = new ObservableCollection<MusicSectionItem>
        {
            _homeSection,
            _favoritesSection,
            _pinnedSection,
            _playlistsSection,
            _friendsSection,
            _recommendationsSection,
            _top100Section,
        };

        _loginTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _loginTimer.Tick += (_, _) => UpdateLoginCooldown();

        _filterTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160),
        };
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer.Stop();
            RefreshFilters();
            if (IsFavoriteSearchActive)
            {
                _ = SearchVkAsync(LibraryFilter.Trim());
            }
        };

        _volumeSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _volumeSaveTimer.Tick += (_, _) =>
        {
            _volumeSaveTimer.Stop();
            Save();
        };

        Player = new MusicPlayerViewModel(this, journal);
        _resumeSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30),
        };
        _resumeSaveTimer.Tick += (_, _) =>
        {
            if (_settings.ResumePlayback && Player.Current is not null && Player.IsPlaying)
            {
                SavePlaybackState();
                SaveSettings();
            }
        };
        _resumeSaveTimer.Start();
        Player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MusicPlayerViewModel.Current))
            {
                SyncCurrentTrackHighlight();
                if (_settings.ResumePlayback && Player.Current is not null)
                {
                    // Запоминаем трек сразу при переключении, не дожидаясь выхода.
                    SavePlaybackState();
                    SaveSettings();
                }
            }
        };
        // Старые версии могли хранить громкость долей (0.7), новые — числом 0..100.
        // Значение ровно 1 трактуем как 1%, а не как 100%.
        var savedVolume = settings.MusicVolume is > 0 and < 1
            ? settings.MusicVolume * 100
            : settings.MusicVolume;
        Player.Volume = Math.Clamp(savedVolume, 0, 100);
        Player.Queue.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasQueue));
            OnPropertyChanged(nameof(QueueSummary));
        };
        LoadPinnedTracks();

        FavoritesView = CollectionViewSource.GetDefaultView(Favorites);
        FavoritesView.Filter = item => item is VkAudioTrack track && Matches(track);
        PlaylistsView = CollectionViewSource.GetDefaultView(Playlists);
        PlaylistsView.Filter = item => item is VkPlaylist playlist && Matches(playlist);
        PlaylistTracksView = CollectionViewSource.GetDefaultView(PlaylistTracks);
        PlaylistTracksView.Filter = item => item is VkAudioTrack track && Matches(track);
        DownloadsView = new ListCollectionView(DownloadedTracks);
        DownloadsView.Filter = item => item is VkAudioTrack track && MatchesDownloads(track);

        TrackRowsView = new ListCollectionView(TrackRows);
        SearchRowsView = new ListCollectionView(SearchRows);
        SearchRowsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(MusicTrackRow.Section)));

        SelectServiceCommand = new RelayCommand(parameter => SelectService(parameter as string));
        OpenServiceUrlCommand = new RelayCommand(parameter => OpenServiceUrl(parameter as string));
        YandexApiKeyLoginCommand = new AsyncRelayCommand(LoginYandexAsync);
        YandexOAuthLoginCommand = new AsyncRelayCommand(LoginYandexOAuthAsync);
        ToggleYandexManualTokenCommand = new RelayCommand(
            () => IsYandexManualTokenVisible = !IsYandexManualTokenVisible);
        StartYandexWaveCommand = new AsyncRelayCommand(parameter => StartYandexWaveAsync(parameter as string));
        OpenAuthCommand = new AsyncRelayCommand(AuthActionAsync);
        SubmitAuthCommand = new AsyncRelayCommand(SubmitAuthPasteAsync);
        VkTokenLoginCommand = new AsyncRelayCommand(SubmitVkApiTokenAsync, globalBusyGuard: false);
        VkTokenObtainCommand = new AsyncRelayCommand(ObtainVkTokenAndLoginAsync, globalBusyGuard: false);
        UseSavedVkSessionCommand = new AsyncRelayCommand(UseSavedVkSessionAsync);
        OpenPlaybackSettingsCommand = new RelayCommand(OpenPlaybackSettings);
        EditProfileCommand = new RelayCommand(_ => OpenProfileEditor());
        RefreshCommand = new AsyncRelayCommand(RefreshCurrentAsync);
        LogoutCommand = new RelayCommand(Logout);
        SelectSectionCommand = new RelayCommand(parameter => SelectSection(parameter as string));
        OpenRecommendationCommand = new RelayCommand(parameter => OpenRecommendation(parameter as MusicRecommendation));
        OpenReleaseCommand = new AsyncRelayCommand(
            async parameter => await OpenAlbumAsync(parameter as VkAudioAlbum),
            globalBusyGuard: false);
        RefreshRecommendationsCommand = new AsyncRelayCommand(RefreshRecommendationsAsync);
        BackToRecommendationsCommand = new RelayCommand(_ => BackToRecommendations());
        OpenTopGenreCommand = new AsyncRelayCommand(
            async parameter => await OpenTopGenreAsync(parameter as MusicChartCard),
            globalBusyGuard: false);
        OpenTopAlbumCommand = new AsyncRelayCommand(
            async parameter => await OpenAlbumAsync(parameter as VkAudioAlbum),
            globalBusyGuard: false);
        BackToTop100Command = new RelayCommand(_ => BackToMainTop100());
        ShowTopTracksCommand = new RelayCommand(_ => SetTop100AlbumsView(false));
        ShowTopAlbumsCommand = new RelayCommand(_ => SetTop100AlbumsView(true));
        OpenArtistCommand = new AsyncRelayCommand(async parameter =>
        {
            if (parameter is ArtistLink link)
            {
                await OpenArtistAsync(link.Track, link.Name);
            }
            else
            {
                await OpenArtistAsync(parameter as VkAudioTrack);
            }
        }, globalBusyGuard: false);
        BackFromArtistCommand = new RelayCommand(_ => BackFromArtist());
        OpenArtistPlaylistCommand = new AsyncRelayCommand(async parameter =>
        {
            await OpenPlaylistAsync(parameter as VkPlaylist);
        });
        OpenArtistAlbumCommand = new AsyncRelayCommand(
            async parameter => await OpenAlbumAsync(parameter as VkAudioAlbum),
            globalBusyGuard: false);
        OpenPlaylistCommand = new AsyncRelayCommand(async parameter =>
            await OpenPlaylistAsync(parameter as VkPlaylist));
        BackToPlaylistsCommand = new RelayCommand(() =>
        {
            LibraryFilter = string.Empty;
            IsPlaylistOpen = false;
            SelectedPlaylist = null;
        });
        AddTrackCommand = new RelayCommand(parameter =>
        {
            try
            {
                _ = AddTrackAsync(parameter as VkAudioTrack);
            }
            catch (Exception)
            {
                // Команда не должна бросать исключения в UI-поток.
            }
        });
        RemoveTrackCommand = new RelayCommand(parameter =>
        {
            try
            {
                _ = RemoveTrackAsync(parameter as VkAudioTrack);
            }
            catch (Exception)
            {
                // Команда не должна бросать исключения в UI-поток.
            }
        });
        ToggleTrackFavoriteCommand = new RelayCommand(parameter =>
        {
            try
            {
                _ = ToggleTrackFavoriteAsync(parameter as VkAudioTrack);
            }
            catch (Exception)
            {
                // Команда не должна бросать исключения в UI-поток.
            }
        });
        ToggleTrackPinnedCommand = new RelayCommand(parameter =>
            ToggleTrackPinned(parameter as VkAudioTrack));
        UseSearchSuggestionCommand = new RelayCommand(
            parameter => UseSearchSuggestion(parameter as string));
        CopyTrackLinkCommand = new RelayCommand(parameter =>
            CopyTrackLink(parameter as VkAudioTrack));
        CrossLikeTrackCommand = new AsyncRelayCommand(
            async parameter => await CrossLikeTrackAsync(parameter as VkAudioTrack),
            globalBusyGuard: false);
        AddToPlaylistCommand = new AsyncRelayCommand(
            async parameter => await AddToPlaylistAsync(parameter as VkAudioTrack),
            globalBusyGuard: false);
        OpenAlbumCommand = new AsyncRelayCommand(
            async parameter => await OpenAlbumAsync(parameter as VkAudioTrack),
            globalBusyGuard: false);
        CreatePlaylistCommand = new AsyncRelayCommand(CreatePlaylistAsync);
        AddPlaylistToSelfCommand = new AsyncRelayCommand(
            async parameter => await AddPlaylistToSelfAsync(parameter as VkPlaylist),
            globalBusyGuard: false);
        RemovePlaylistFromLibraryCommand = new AsyncRelayCommand(
            async parameter => await RemovePlaylistFromLibraryAsync(parameter as VkPlaylist),
            globalBusyGuard: false);
        EditPlaylistCommand = new AsyncRelayCommand(async parameter =>
            await EditPlaylistAsync(parameter as VkPlaylist));
        TogglePinPlaylistCommand = new RelayCommand(parameter =>
            TogglePinPlaylist(parameter as VkPlaylist));
        TransferPlaylistCommand = new RelayCommand(parameter =>
            _ = TransferPlaylistAsync(parameter as VkPlaylist));
        TransferFavoritesCommand = new RelayCommand(_ =>
            _ = TransferFavoritesAsync());
        RefreshDownloadsCommand = new AsyncRelayCommand(LoadDownloadedTracksAsync);
        ClearDownloadsFilterCommand = new RelayCommand(_ => DownloadsFilter = string.Empty);
        PlayDownloadedTrackCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(GetDownloadedQueue(), track);
            }
        });
        RemoveDownloadedTrackCommand = new RelayCommand(parameter =>
            RemoveDownloadedTrack(parameter as VkAudioTrack));
        PlayFavoritesCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(Favorites, track);
                return;
            }

            if (Favorites.Count > 0)
            {
                Player.PlayQueue(Favorites, Favorites[0]);
            }
        });
        PlayPinnedCommand = new RelayCommand(_ => PlayPinnedTracks());
        FindUncensoredCommand = new RelayCommand(parameter =>
            _ = FindUncensoredAsync(parameter as VkAudioTrack));
        PlayTrackCommand = new RelayCommand(parameter =>
        {
            if (parameter is not VkAudioTrack track)
            {
                return;
            }

            if (Player.Current is { } current
                && string.Equals(current.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                Player.TogglePlayCommand.Execute(null);
                return;
            }

            if (IsDownloadsService)
            {
                Player.PlayQueue(GetDownloadedQueue(), track);
                return;
            }

            if (IsQueueVisible)
            {
                Player.PlayQueueItemCommand.Execute(track);
                return;
            }

            if (IsPlaylistOpen && SelectedPlaylist is { } activePlaylist)
            {
                SetPlaylistTrackThumb(activePlaylist, track.ThumbUrl);
            }

            var queue = IsPlaylistOpen
                ? PlaylistTracksView.Cast<VkAudioTrack>()
                : IsArtistOpen
                    ? ArtistTracks
                    : IsPinnedVisible
                        ? PinnedTracks
                        : IsFavoriteSearchActive
                            ? SearchRows.Select(row => row.Track)
                        : IsRecommendationOpen && SelectedRecommendation is { } recommendation
                            ? recommendation.Tracks
                            : IsFriendPlaylistOpen
                                ? FriendPlaylistTracks
                                : IsFriendOpen
                                    ? FriendFavorites
                                    : ActiveSection == "mix"
                                        ? MixTracks
                                        : ActiveSection == "top100"
                                            ? Top100
                                            : FavoritesView.Cast<VkAudioTrack>();
            Player.PlayQueue(queue, track);
        });
        StartMixCommand = new AsyncRelayCommand(StartMixAsync);
        ShowQueueCommand = new RelayCommand(ShowQueue);
        OpenFriendCommand = new AsyncRelayCommand(async parameter =>
            await OpenFriendAsync(parameter as VkFriend));
        BackToFriendsCommand = new RelayCommand(() =>
        {
            IsFriendOpen = false;
            IsFriendPlaylistOpen = false;
            SelectedFriend = null;
            SelectedFriendPlaylist = null;
            ResetFriendData();
        });
        OpenFriendPlaylistCommand = new AsyncRelayCommand(async parameter =>
            await OpenFriendPlaylistAsync(parameter as VkPlaylist));
        BackToFriendCommand = new RelayCommand(() =>
        {
            IsFriendPlaylistOpen = false;
            SelectedFriendPlaylist = null;
        });

        InitializeAudioParty();
        InitializeDownloads();
        NotifyServiceVisibility();
        UpdateSectionSelection();
    }

    public ObservableCollection<VkAudioTrack> Favorites { get; }
    public ObservableCollection<VkPlaylist> Playlists { get; }
    public ObservableCollection<VkAudioTrack> SearchResults { get; }
    public ObservableCollection<VkAudioTrack> DownloadedTracks => _downloadedTracks;
    public ObservableCollection<string> SearchSuggestions => _searchSuggestions;
    public bool IsSearchSuggestionsOpen
    {
        get => _searchSuggestionsOpen;
        set => Set(ref _searchSuggestionsOpen, value);
    }
    public ObservableCollection<MusicTrackRow> TrackRows { get; }
    public ObservableCollection<MusicTrackRow> SearchRows { get; }
    public ListCollectionView TrackRowsView { get; }
    public ListCollectionView SearchRowsView { get; }
    public ObservableCollection<MusicSectionItem> Sections { get; }
    public ObservableCollection<VkAudioTrack> PlaylistTracks { get; }
    public ObservableCollection<VkAudioTrack> MixTracks { get; }
    public ObservableCollection<VkFriend> Friends { get; }
    public ObservableCollection<VkAudioTrack> FriendFavorites { get; }
    public ObservableCollection<VkPlaylist> FriendPlaylists { get; }
    public ObservableCollection<VkAudioTrack> FriendPlaylistTracks { get; }
    public ObservableCollection<MusicRecommendation> Recommendations { get; }
    public RangeObservableCollection<VkAudioAlbum> Releases { get; }
    public RangeObservableCollection<VkAudioTrack> SimilarTracks { get; }
    public ObservableCollection<VkAudioTrack> Top100 { get; }
    public ObservableCollection<MusicChartCard> TopGenres { get; }
    public ObservableCollection<VkAudioAlbum> TopAlbums { get; }
    public bool IsTop100Visible => !IsDownloadsService && _activeSection == "top100" && !IsPlaylistOpen && !IsArtistOpen;
    public ObservableCollection<VkAudioTrack> ArtistTracks { get; }
    public ObservableCollection<VkPlaylist> ArtistPlaylists { get; }
    public ObservableCollection<VkAudioAlbum> ArtistAlbums { get; }
    public ICollectionView FavoritesView { get; }
    public ICollectionView PlaylistsView { get; }
    public ICollectionView PlaylistTracksView { get; }
    public ICollectionView DownloadsView { get; }

    public ICommand SelectServiceCommand { get; }
    public ICommand OpenServiceUrlCommand { get; }
    public ICommand YandexApiKeyLoginCommand { get; }
    public ICommand YandexOAuthLoginCommand { get; }
    public ICommand ToggleYandexManualTokenCommand { get; }
    public ICommand StartYandexWaveCommand { get; }
    public ICommand OpenAuthCommand { get; }
    public ICommand SubmitAuthCommand { get; }
    public ICommand VkTokenLoginCommand { get; }
    public ICommand VkTokenObtainCommand { get; }
    public ICommand UseSavedVkSessionCommand { get; }
    public ICommand OpenPlaybackSettingsCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand SelectSectionCommand { get; }
    public ICommand OpenRecommendationCommand { get; }
    public ICommand OpenReleaseCommand { get; }
    public ICommand RefreshRecommendationsCommand { get; }
    public ICommand BackToRecommendationsCommand { get; }
    public ICommand OpenTopGenreCommand { get; }
    public ICommand OpenTopAlbumCommand { get; }
    public ICommand BackToTop100Command { get; }
    public ICommand ShowTopTracksCommand { get; }
    public ICommand ShowTopAlbumsCommand { get; }
    public ICommand OpenArtistCommand { get; }
    public ICommand BackFromArtistCommand { get; }
    public ICommand OpenArtistPlaylistCommand { get; }
    public ICommand OpenArtistAlbumCommand { get; }
    public ICommand OpenPlaylistCommand { get; }
    public ICommand BackToPlaylistsCommand { get; }
    public ICommand AddTrackCommand { get; }
    public ICommand RemoveTrackCommand { get; }
    public ICommand ToggleTrackFavoriteCommand { get; }
    public ICommand ToggleTrackPinnedCommand { get; }
    public ICommand UseSearchSuggestionCommand { get; }
    public ICommand CopyTrackLinkCommand { get; }
    public ICommand CrossLikeTrackCommand { get; }
    public ICommand AddToPlaylistCommand { get; }
    public ICommand OpenAlbumCommand { get; }
    public ICommand CreatePlaylistCommand { get; }
    public ICommand EditProfileCommand { get; }
    public ICommand AddPlaylistToSelfCommand { get; }
    public ICommand RemovePlaylistFromLibraryCommand { get; }
    public ICommand EditPlaylistCommand { get; }
    public ICommand TogglePinPlaylistCommand { get; }
    public ICommand TransferPlaylistCommand { get; }
    public ICommand TransferFavoritesCommand { get; }
    public ICommand RefreshDownloadsCommand { get; }
    public ICommand ClearDownloadsFilterCommand { get; }
    public ICommand PlayDownloadedTrackCommand { get; }
    public ICommand RemoveDownloadedTrackCommand { get; }
    public ICommand PlayFavoritesCommand { get; }
    public ICommand PlayTrackCommand { get; }
    public ICommand FindUncensoredCommand { get; }
    public ICommand StartMixCommand { get; }
    public ICommand ShowQueueCommand { get; }
    public ICommand OpenFriendCommand { get; }
    public ICommand BackToFriendsCommand { get; }
    public ICommand OpenFriendPlaylistCommand { get; }
    public ICommand BackToFriendCommand { get; }
    public MusicPlayerViewModel Player { get; }

    /// <summary>Нажата кнопка «Моя волна» / «VK Микс» — частицы начинают собираться в круг.</summary>
    public event Action? WaveGatherStarted;

    /// <summary>Анимация возврата частиц из круга в волну; выставляется MusicView.</summary>
    public Func<Task>? WaveReleaseAnimation { get; set; }
    public AppSettings Settings => _settings;



    public string AuthPaste
    {
        get => _authPaste;
        set
        {
            if (Set(ref _authPaste, value))
            {
            }
        }
    }


    public string VkApiToken
    {
        get => _vkApiToken;
        set
        {
            if (Set(ref _vkApiToken, value))
            {
                OnPropertyChanged(nameof(IsVkApiTokenReady));
            }
        }
    }

    public bool IsVkApiTokenReady => !IsBusy && !string.IsNullOrWhiteSpace(VkApiToken);
    public bool IsVkTokenAuthEnabled => !IsBusy;

    public string AuthUrl =>
        "https://oauth.vk.com/authorize?client_id=6287487&scope=1073737727"
        + "&redirect_uri=https%3A%2F%2Foauth.vk.com%2Fblank.html"
        + "&display=page&response_type=token&v=5.207";

    public bool HasSavedVkSession =>
        !string.IsNullOrWhiteSpace(VkTokenStore.Unprotect(_settings.VkOAuthProtected))
        || !string.IsNullOrWhiteSpace(VkTokenStore.Unprotect(_settings.VkTokenProtected));

    public string SavedVkSessionText =>
        string.IsNullOrWhiteSpace(_settings.VkOAuthSavedAt)
            ? "Сохранён вход из прошлой сессии."
            : "Сохранён вход от " + _settings.VkOAuthSavedAt + ".";

    public string LibraryFilter
    {
        get => _libraryFilter;
        set
        {
            if (!Set(ref _libraryFilter, value))
            {
                return;
            }

            _searchGeneration++;
            OnPropertyChanged(nameof(IsLibraryFilterEmpty));
            OnPropertyChanged(nameof(IsFavoriteSearchActive));
            OnPropertyChanged(nameof(RowsView));
            OnPropertyChanged(nameof(ShowFavoritesEmpty));
            OnPropertyChanged(nameof(ShowSearchEmpty));
            OnPropertyChanged(nameof(SearchEmptyText));
            if (string.IsNullOrWhiteSpace(value))
            {
                _suggestionSuppressedFor = null;
                _suggestionsQuery = null;
                _suggestionsMayOpen = false;
                _suggestionsDirty = false;
                ClearSearchSuggestions();
            }
            else
            {
                if (_suggestionSuppressedFor is not null
                    && !string.Equals(
                        value.Trim(),
                        _suggestionSuppressedFor,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _suggestionSuppressedFor = null;
                }

                IsSearchSuggestionsOpen = false;
                _suggestionsMayOpen = _suggestionSuppressedFor is null
                                      || !string.Equals(
                                          value.Trim(),
                                          _suggestionSuppressedFor,
                                          StringComparison.OrdinalIgnoreCase);
                _suggestionsDirty = _suggestionsMayOpen;
            }

            _filterTimer.Stop();
            if (string.IsNullOrWhiteSpace(value))
            {
                IsSearchingTracks = false;
                SearchResults.Clear();
                SearchRows.Clear();
                SearchRowsView.Refresh();
                OnPropertyChanged(nameof(HasSearchRows));
                OnPropertyChanged(nameof(ShowSearchEmpty));
                RefreshFilters();
                SyncTrackRows();
            }
            else
            {
                SearchResults.Clear();
                SearchRows.Clear();
                SearchRowsView.Refresh();
                OnPropertyChanged(nameof(HasSearchRows));
                OnPropertyChanged(nameof(ShowSearchEmpty));
                IsSearchingTracks = IsFavoriteSearchActive;

                // Локальные подсказки показываем сразу, не дожидаясь сети.
                if (IsFavoriteSearchActive && _isPageActive)
                {
                    var local = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
                        .Where(track => MatchesQuery(track, value.Trim()))
                        .ToList();
                    UpdateSearchSuggestions(local, null);
                }

                if (_isPageActive)
                {
                    _filterTimer.Start();
                }
            }
        }
    }

    public bool IsLibraryFilterEmpty => string.IsNullOrWhiteSpace(LibraryFilter);

    public bool IsFavoriteSearchActive => IsFavoritesVisible && !IsLibraryFilterEmpty;

    public ListCollectionView RowsView => IsFavoriteSearchActive ? SearchRowsView : TrackRowsView;

    public bool IsSearchingTracks
    {
        get => _searchingTracks;
        private set
        {
            if (Set(ref _searchingTracks, value))
            {
                OnPropertyChanged(nameof(SearchEmptyText));
            }
        }
    }

    private void ApplyPlaylistOrder()
    {
        var pinned = ReadPinnedPlaylistKeys();
        foreach (var playlist in _playlistsRaw)
        {
            playlist.IsInUserLibrary = true;
            playlist.IsPinned = pinned.Contains(PinPlaylistKey(playlist));
            playlist.ImportedFrom = _settings.Extra.TryGetValue(
                ImportedPlaylistKey(playlist),
                out var imported)
                && imported.ValueKind == JsonValueKind.String
                ? imported.GetString()
                : null;
            var key = "playlist_cover_" + playlist.OwnerId + "_" + playlist.Id;
            if (_settings.Extra.TryGetValue(key, out var cover)
                && cover.ValueKind == JsonValueKind.String)
            {
                playlist.LocalPhotoPath = cover.GetString();
            }

            var thumbKey = "playlist_thumb_" + playlist.OwnerId + "_" + playlist.Id;
            if (_settings.Extra.TryGetValue(thumbKey, out var thumb)
                && thumb.ValueKind == JsonValueKind.String)
            {
                playlist.TrackThumbUrl = thumb.GetString();
            }

            var previewKey = "playlist_preview_" + playlist.OwnerId + "_" + playlist.Id;
            if (_settings.Extra.TryGetValue(previewKey, out var preview)
                && preview.ValueKind == JsonValueKind.Array)
            {
                var urls = new List<string>();
                foreach (var item in preview.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        && item.GetString() is { Length: > 0 } url)
                    {
                        urls.Add(url);
                    }
                }

                playlist.SetPreviewCovers(urls);
            }
        }

        var ordered = _playlistsRaw
            .OrderByDescending(playlist => playlist.IsPinned)
            .ThenByDescending(playlist => playlist.IsImported)
            .ThenByDescending(playlist => playlist.IsOwn)
            .ToList();
        Replace(Playlists, ordered);
        OnPropertyChanged(nameof(HasPlaylists));
        RefreshFilters();
        if (_playlistsRaw.Count > 0 && IsLibraryAuthorized)
        {
            // Обложки-коллажи для плиток на «Главной» и странице плейлистов.
            _ = PopulatePlaylistPreviewsAsync();
        }
    }

    private static string PlaylistStorageKey(VkPlaylist playlist, string service) =>
        $"{(service == "yandex" ? "ym" : "vk")}:{playlist.OwnerId}_{playlist.Id}";

    private string PlaylistStorageKey(VkPlaylist playlist) =>
        PlaylistStorageKey(playlist, IsYandexService ? "yandex" : "vk");

    private string PinPlaylistKey(VkPlaylist playlist) =>
        PlaylistStorageKey(playlist);

    private string ImportedPlaylistKey(VkPlaylist playlist) =>
        "imported_playlist_" + PlaylistStorageKey(playlist);

    private static string ImportedPlaylistKey(VkPlaylist playlist, string service) =>
        "imported_playlist_" + PlaylistStorageKey(playlist, service);

    private async Task MirrorTrackAddAsync(
        VkAudioTrack track,
        string? sourceKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey))
        {
            return;
        }

        var linkKey = "playlist_link_" + sourceKey;
        if (!_settings.Extra.TryGetValue(linkKey, out var link)
            || link.ValueKind != JsonValueKind.String
            || link.GetString() is not { Length: > 0 } targetKey)
        {
            return;
        }

        var separator = targetKey.IndexOf(':');
        if (separator <= 0)
        {
            return;
        }

        var prefix = targetKey[..separator];
        if (prefix is not ("vk" or "ym"))
        {
            return;
        }

        var ids = targetKey[(separator + 1)..].Split('_');
        if (ids.Length != 2
            || !long.TryParse(ids[0], out var ownerId)
            || !long.TryParse(ids[1], out var playlistId))
        {
            return;
        }

        var targetService = prefix == "ym" ? "yandex" : "vk";
        if (targetService == "yandex"
            ? !IsYandexAuthorized || _yandexService is null
            : !IsAuthorized)
        {
            return;
        }

        if (!await _mirrorGate.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(true))
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var targetTrack = await FindTransferMatchAsync(
                    track,
                    targetService,
                    cts.Token)
                .ConfigureAwait(true);
            if (targetTrack is null
                || (targetService == "yandex" && targetTrack.Album?.Id <= 0))
            {
                return;
            }

            var targetPlaylist = new VkPlaylist
            {
                OwnerId = ownerId,
                Id = playlistId,
            };

            // Не дублируем трек, если он уже есть в связанном плейлисте.
            IReadOnlyList<VkAudioTrack> existing = Array.Empty<VkAudioTrack>();
            try
            {
                existing = targetService == "vk"
                    ? await _service
                        .GetPlaylistTracksAsync(targetPlaylist, 200, 0, cts.Token)
                        .ConfigureAwait(true)
                    : await _yandexService!
                        .GetPlaylistTracksAsync(targetPlaylist, cts.Token)
                        .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Проверка дублей не должна мешать самому добавлению.
            }

            if (existing.Any(item => string.Equals(
                    item.Key,
                    targetTrack.Key,
                    StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            if (targetService == "vk")
            {
                await _service
                    .AddToPlaylistAsync(targetPlaylist, targetTrack, cts.Token)
                    .ConfigureAwait(true);
                _vkSnapshotReady = false;
                _vkPlaylistsSnapshot.Clear();
            }
            else
            {
                await _yandexService!
                    .AddToPlaylistAsync(targetPlaylist, new[] { targetTrack }, cts.Token)
                    .ConfigureAwait(true);
                _yandexSnapshotReady = false;
                _yandexPlaylistsSnapshot.Clear();
            }
        }
        catch (Exception)
        {
            // Синхронизация — best effort, действие пользователя уже выполнено.
        }
        finally
        {
            _mirrorGate.Release();
        }
    }

    private void LinkPlaylists(string sourceKey, string targetKey)
    {
        if (string.IsNullOrWhiteSpace(sourceKey)
            || string.IsNullOrWhiteSpace(targetKey)
            || string.Equals(sourceKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var oldSourceTarget = ReadPlaylistLink(sourceKey);
        if (!string.IsNullOrWhiteSpace(oldSourceTarget)
            && !string.Equals(oldSourceTarget, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Extra.Remove("playlist_link_" + oldSourceTarget);
        }

        var oldTargetSource = ReadPlaylistLink(targetKey);
        if (!string.IsNullOrWhiteSpace(oldTargetSource)
            && !string.Equals(oldTargetSource, sourceKey, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Extra.Remove("playlist_link_" + oldTargetSource);
        }

        _settings.Extra["playlist_link_" + sourceKey] =
            JsonSerializer.SerializeToElement(targetKey);
        _settings.Extra["playlist_link_" + targetKey] =
            JsonSerializer.SerializeToElement(sourceKey);
        Save();
    }

    private string? ReadPlaylistLink(string playlistKey)
    {
        var key = "playlist_link_" + playlistKey;
        return _settings.Extra.TryGetValue(key, out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private void MarkPlaylistImported(
        VkPlaylist playlist,
        string? sourceService,
        string targetService)
    {
        playlist.ImportedFrom = sourceService;
        var key = ImportedPlaylistKey(playlist, targetService);
        if (string.IsNullOrWhiteSpace(sourceService))
        {
            _settings.Extra.Remove(key);
        }
        else
        {
            _settings.Extra[key] = JsonSerializer.SerializeToElement(sourceService);
        }

        Save();
    }

    private HashSet<string> ReadPinnedPlaylistKeys()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_settings.Extra.TryGetValue("pinned_playlists", out var value)
            && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && item.GetString() is { Length: > 0 } key)
                {
                    result.Add(key);
                }
            }
        }

        return result;
    }

    private void RemovePlaylistStorage(VkPlaylist playlist)
    {
        var suffix = $"{playlist.OwnerId}_{playlist.Id}";
        _settings.Extra.Remove("playlist_cover_" + suffix);
        _settings.Extra.Remove("playlist_thumb_" + suffix);
        _settings.Extra.Remove("playlist_preview_" + suffix);
        _settings.Extra.Remove(ImportedPlaylistKey(playlist));

        var storageKey = PlaylistStorageKey(playlist);
        var linkKey = "playlist_link_" + storageKey;
        var staleLinks = _settings.Extra
            .Where(pair => pair.Key.StartsWith("playlist_link_", StringComparison.OrdinalIgnoreCase))
            .Where(pair => string.Equals(pair.Key, linkKey, StringComparison.OrdinalIgnoreCase)
                           || (pair.Value.ValueKind == JsonValueKind.String
                               && string.Equals(
                                   pair.Value.GetString(),
                                   storageKey,
                                   StringComparison.OrdinalIgnoreCase)))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var staleLink in staleLinks)
        {
            _settings.Extra.Remove(staleLink);
        }

        var keys = ReadPinnedPlaylistKeys();
        if (keys.Remove(PinPlaylistKey(playlist)))
        {
            SavePinnedPlaylistKeys(keys);
        }
    }

    private void SavePinnedPlaylistKeys(HashSet<string> keys)
    {
        _settings.Extra["pinned_playlists"] =
            JsonSerializer.SerializeToElement(keys.OrderBy(key => key).ToList());
        Save();
    }

    private async Task TransferPlaylistAsync(VkPlaylist? playlist)
    {
        if (playlist is null)
        {
            return;
        }

        IReadOnlyList<VkAudioTrack> tracks;
        try
        {
            tracks = await LoadPlaylistTracksForTransferAsync(playlist).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ZocMessageBox.Show(
                "Не удалось загрузить треки плейлиста: " + ex.Message,
                "Перенос плейлиста",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (tracks.Count == 0)
        {
            ZocMessageBox.Show(
                "В плейлисте нет треков для переноса.",
                "Перенос плейлиста",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var source = IsYandexService ? "yandex" : "vk";
        new PlaylistTransferWindow(
            this,
            tracks,
            source,
            playlist.Title,
            false,
            PlaylistStorageKey(playlist))
        {
            Owner = ActiveWindow,
        }.ShowDialog();
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadPlaylistTracksForTransferAsync(
        VkPlaylist playlist)
    {
        if (IsYandexService && _yandexService is not null)
        {
            return await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
        }

        var all = new List<VkAudioTrack>();
        var offset = 0;
        while (true)
        {
            var page = await _service
                .GetPlaylistTracksAsync(playlist, 100, offset)
                .ConfigureAwait(true);
            all.AddRange(page);
            if (page.Count < 100)
            {
                break;
            }

            offset += page.Count;
            if (all.Count >= 5000)
            {
                break;
            }
        }

        return all;
    }

    private async Task TransferFavoritesAsync()
    {
        if (_favoritesTransferLoading || !IsLibraryAuthorized)
        {
            return;
        }

        _favoritesTransferLoading = true;
        try
        {
            var useYandex = IsYandexService;
            var serviceGeneration = _serviceGeneration;
            var source = useYandex ? "yandex" : "vk";
            var name = source == "vk" ? "Любимые из ВК" : "Любимые из Яндекса";
            // Окно открываем сразу с уже загруженными любимыми треками,
            // а полный список догружаем в фоне внутри окна.
            var initial = CollectInitialFavoritesForTransfer(useYandex);
            new PlaylistTransferWindow(
                this,
                initial,
                source,
                name,
                false,
                "favorites:" + source,
                cancellationToken => LoadFavoritesForTransferWindowAsync(
                    useYandex,
                    serviceGeneration,
                    cancellationToken))
            {
                Owner = ActiveWindow,
            }.ShowDialog();
        }
        finally
        {
            _favoritesTransferLoading = false;
        }

        await Task.CompletedTask;
    }

    private IReadOnlyList<VkAudioTrack> CollectInitialFavoritesForTransfer(bool useYandex)
    {
        var cached = _favoritesCache.Where(track =>
            IsYandexTrack(track) == useYandex);
        var loaded = Favorites.Where(track =>
            IsYandexTrack(track) == useYandex);
        return MergeUniqueTracks(cached.ToList(), loaded.ToList());
    }

    private async Task<(IReadOnlyList<VkAudioTrack> Tracks, int Expected)>
        LoadFavoritesForTransferWindowAsync(
            bool useYandex,
            int serviceGeneration,
            CancellationToken cancellationToken)
    {
        try
        {
            var load = await LoadAllFavoritesForTransferAsync(
                    useYandex,
                    serviceGeneration,
                    cancellationToken)
                .ConfigureAwait(true);
            if (serviceGeneration != _serviceGeneration || useYandex != IsYandexService)
            {
                throw new InvalidOperationException(
                    "Сервис музыки изменился во время загрузки. Повторите перенос.");
            }

            if (useYandex && !IsYandexAuthorized)
            {
                throw new InvalidOperationException(
                    "Сессия Яндекс Музыки завершилась во время загрузки. Войдите заново.");
            }

            return load;
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Войдите заново."
                : "Срок VK истёк. Войдите заново.");
            throw;
        }
    }

    /// <summary>
    /// Загружает все любимые треки текущего сервиса, а не только первую
    /// страницу: иначе перенос в другой сервис ограничивается 100 треками.
    /// </summary>
    private async Task<(IReadOnlyList<VkAudioTrack> Tracks, int Expected)>
        LoadAllFavoritesForTransferAsync(
        bool useYandex,
        int generation,
        CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        const int maxPages = 300;
        var all = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expected = 0;

        void AddRange(IEnumerable<VkAudioTrack> tracks)
        {
            foreach (var track in tracks)
            {
                if (!string.IsNullOrWhiteSpace(track.Key) && seen.Add(track.Key))
                {
                    all.Add(track);
                }
            }
        }

        if (useYandex)
        {
            var service = _yandexService;
            if (service is null || !IsYandexAuthorized)
            {
                return (all, 0);
            }

            // Yandex отдаёт лайки кусками по индексам _likedIds. Сдвигаем
            // offset на размер запрошенного куска, а не на число реально
            // распарсенных треков: иначе один битый id сдвигает всю выборку.
            var total = await service
                .GetLikedCountAsync(cancellationToken)
                .ConfigureAwait(true);
            if (total <= 0 && Favorites.Count > 0)
            {
                // Возможен сбой загрузки списка лайков: не считаем,
                // что у пользователя внезапно не стало любимых.
                service.InvalidateLikesCache();
                total = await service
                    .GetLikedCountAsync(cancellationToken)
                    .ConfigureAwait(true);
                if (total <= 0)
                {
                    throw new InvalidOperationException(
                        "Не удалось получить список любимых треков Яндекса.");
                }
            }
            expected = total;
            var yandexPageSize = 300;
            var offset = 0;
            var pages = 0;
            while (offset < total && pages++ < maxPages)
            {
                if (generation != _serviceGeneration || !IsYandexAuthorized)
                {
                    break;
                }

                var page = await service
                    .GetLikedTracksAsync(yandexPageSize, offset, cancellationToken)
                    .ConfigureAwait(true);
                var before = all.Count;
                AddRange(page);

                var consumed = Math.Min(yandexPageSize, Math.Max(0, total - offset));
                consumed = Math.Max(1, consumed);
                offset += consumed;

                if (page.Count == 0 && all.Count == before)
                {
                    // Отдельный chunk мог не загрузиться (сеть, удалённый id).
                    // Повторяем его один раз, но остальные лайки не теряем.
                    await Task.Delay(150, cancellationToken).ConfigureAwait(true);
                    if (generation != _serviceGeneration)
                    {
                        break;
                    }

                    page = await service
                        .GetLikedTracksAsync(
                            yandexPageSize,
                            offset - consumed,
                            cancellationToken)
                        .ConfigureAwait(true);
                    AddRange(page);
                }

                await Task.Delay(40, cancellationToken).ConfigureAwait(true);
            }

            var serverLoaded = all.Count;
            AddRange(Favorites.Where(IsYandexTrack));
            if (total > 0 && serverLoaded == 0 && Favorites.Count > 0)
            {
                throw new InvalidOperationException(
                    "Не удалось загрузить список любимых треков Яндекса.");
            }
            return (all, expected);
        }

        var vkService = _service;
        var userId = _settings.VkUserId;
        if (!IsAuthorized || vkService is null || userId <= 0)
        {
            return (all, 0);
        }

        // Фоновая загрузка любимых уже тянет все страницы в _favoritesCache.
        // Дожидаемся её, чтобы не делать те же запросы повторно.
        try
        {
            await EnsureFavoritesCacheAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Ниже попробуем загрузить страницы напрямую.
        }

        if (generation == _serviceGeneration
            && _favoritesCacheLoaded
            && !_favoritesHasMore)
        {
            AddRange(_favoritesCache.Where(track => !IsYandexTrack(track)));
            AddRange(Favorites.Where(track => !IsYandexTrack(track)));
            return (all, 0);
        }

        var directOffset = 0;
        for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
        {
            if (generation != _serviceGeneration || !IsAuthorized)
            {
                break;
            }

            IReadOnlyList<VkAudioTrack> page;
            try
            {
                page = await vkService
                    .GetFavoritesAsync(
                        userId,
                        pageSize,
                        directOffset,
                        cancellationToken)
                    .ConfigureAwait(true);
            }
            catch (VkApiException ex) when (ex.Code is 6 or 9 or 10)
            {
                // Flood control: даём VK паузу и повторяем страницу.
                await Task.Delay(1500, cancellationToken).ConfigureAwait(true);
                page = await vkService
                    .GetFavoritesAsync(
                        userId,
                        pageSize,
                        directOffset,
                        cancellationToken)
                    .ConfigureAwait(true);
            }
            catch (VkApiException ex) when (ex.Code == 0)
            {
                // Пустой/не-JSON ответ или временная ошибка сервера.
                await Task.Delay(700, cancellationToken).ConfigureAwait(true);
                page = await vkService
                    .GetFavoritesAsync(
                        userId,
                        pageSize,
                        directOffset,
                        cancellationToken)
                    .ConfigureAwait(true);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                       && ex is HttpRequestException or TaskCanceledException)
            {
                // Таймаут/сетевая ошибка: одна повторная попытка.
                await Task.Delay(700, cancellationToken).ConfigureAwait(true);
                page = await vkService
                    .GetFavoritesAsync(
                        userId,
                        pageSize,
                        directOffset,
                        cancellationToken)
                    .ConfigureAwait(true);
            }

            if (page.Count == 0)
            {
                break;
            }

            var before = all.Count;
            AddRange(page);
            directOffset += page.Count;
            if (all.Count == before)
            {
                // Сервер вернул ту же страницу — не зацикливаемся.
                break;
            }

            await Task.Delay(60, cancellationToken).ConfigureAwait(true);
        }

        if (all.Count == 0 && Favorites.Count > 0)
        {
            if (generation != _serviceGeneration)
            {
                return (all, 0);
            }

            throw new InvalidOperationException(
                "Не удалось загрузить список любимых треков VK.");
        }

        return (all, 0);
    }

    private static string FriendlyTransferError(Exception ex) =>
        ex is OperationCanceledException
            ? "сервис не ответил вовремя (таймаут поиска). Попробуйте позже или уменьшите число треков."
            : FriendlyTransferErrorText(ex.Message);

    private static string FriendlyTransferErrorText(string? message)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return "неизвестная ошибка";
        }

        if (text.Contains("HttpClient.Timeout", StringComparison.OrdinalIgnoreCase)
            || text.Contains("TaskCanceledException", StringComparison.OrdinalIgnoreCase))
        {
            return "сервис не ответил вовремя (таймаут). Попробуйте позже или уменьшите число треков.";
        }

        return text;
    }

    public async Task<PlaylistTransferResult> TransferTracksAsync(
        IReadOnlyList<VkAudioTrack> sourceTracks,
        string targetService,
        string title,
        IProgress<PlaylistTransferProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? sourceServiceOverride = null,
        string? sourceLinkKey = null)
    {
        targetService = targetService.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(title))
        {
            return new PlaylistTransferResult(false, 0, 0, "Укажите название плейлиста.");
        }

        if (targetService == "vk" && !IsAuthorized)
        {
            return new PlaylistTransferResult(false, 0, 0, "VK Музыка не авторизована.");
        }

        if (targetService == "yandex"
            && (!IsYandexAuthorized || _yandexService is null))
        {
            return new PlaylistTransferResult(false, 0, 0, "Яндекс Музыка не авторизована.");
        }

        var sourceService = !string.IsNullOrWhiteSpace(sourceServiceOverride)
            ? sourceServiceOverride.Trim().ToLowerInvariant()
            : sourceTracks
                .FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.Service))
                ?.Service
                ?.ToLowerInvariant() ?? (IsYandexService ? "yandex" : "vk");
        if (string.Equals(targetService, sourceService, StringComparison.OrdinalIgnoreCase))
        {
            return new PlaylistTransferResult(
                false,
                0,
                0,
                "Выберите другой сервис для переноса.");
        }

        var unique = sourceTracks
            .Where(track => track.Id != 0)
            .GroupBy(track => track.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        if (unique.Count == 0)
        {
            return new PlaylistTransferResult(false, 0, 0, "Нет треков для переноса.");
        }

        var matched = new VkAudioTrack?[unique.Count];
        var processed = 0;
        var failed = 0;
        string? firstError = null;
        var errorLock = new object();
        var searchSession = targetService == "vk" ? new TransferSearchSession() : null;
        var gate = new SemaphoreSlim(4);
        try
        {
            var tasks = unique.Select(async (track, index) =>
            {
                VkAudioTrack? result = null;
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    result = await FindTransferMatchAsync(track, targetService, searchSession, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (VkApiException ex) when (ex.Code is 5 or 1117)
                {
                    if (searchSession is not null)
                    {
                        searchSession.VkUnavailable = true;
                        searchSession.VkUnavailableError = ex.Message;
                    }

                    // Токен/доступ к музыке отозван: нет смысла проверять остальные треки.
                    throw new InvalidOperationException(ex.Message, ex);
                }
                catch (Exception ex)
                {
                    // Один трек не должен обрывать весь перенос, но ошибку поиска
                    // нельзя выдавать за «не найдено».
                    result = null;
                    Interlocked.Increment(ref failed);
                    lock (errorLock)
                    {
                        firstError ??= ex switch
                        {
                            VkApiException vk when vk.Code == 14 =>
                                "VK запросил проверку капчей. Попробуйте позже.",
                            OperationCanceledException =>
                                "сервис не ответил вовремя (таймаут поиска).",
                            _ => FriendlyTransferError(ex),
                        };
                    }
                }
                finally
                {
                    gate.Release();
                }

                matched[index] = result;
                var done = Interlocked.Increment(ref processed);
                var step = Math.Max(1, unique.Count / 100);
                if (done == unique.Count || done % step == 0)
                {
                    progress?.Report(new PlaylistTransferProgress(done, unique.Count));
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(true);
        }
        finally
        {
            gate.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();
        var matchedCount = matched.Count(track => track is not null);
        var selected = matched
            .Where(track => track is not null)
            .Select(track => track!)
            .ToList();
        var addable = targetService == "yandex"
            ? selected.Where(track => track.Album?.Id > 0).ToList()
            : selected;
        var skipped = Math.Max(0, unique.Count - addable.Count - failed);
        if (addable.Count == 0)
        {
            var error = matchedCount == 0 && failed > 0
                ? "Поиск в сервисе назначения не сработал: " + FriendlyTransferErrorText(firstError)
                : "Не найдено ни одного совпадения в сервисе назначения."
                  + (failed > 0 ? $" Не удалось проверить треков: {failed}." : string.Empty);
            return new PlaylistTransferResult(false, 0, skipped, error, failed);
        }

        VkPlaylist? created = null;
        try
        {
            if (targetService == "vk")
            {
                created = await _service
                    .CreatePlaylistAsync(_settings.VkUserId, title.Trim(), cancellationToken)
                    .ConfigureAwait(true);
                if (created is null)
                {
                    return new PlaylistTransferResult(false, 0, skipped, "VK не создал плейлист.", failed);
                }

                await _service
                    .AddToPlaylistAsync(created, addable, cancellationToken)
                    .ConfigureAwait(true);
            }
            else
            {
                created = await _yandexService!
                    .CreatePlaylistAsync(title.Trim(), cancellationToken)
                    .ConfigureAwait(true);
                if (created is null)
                {
                    return new PlaylistTransferResult(
                        false,
                        0,
                        skipped,
                        "Яндекс Музыка не создала плейлист.",
                        failed);
                }

                var added = await _yandexService
                    .AddToPlaylistAsync(created, addable, cancellationToken)
                    .ConfigureAwait(true);
                if (!added)
                {
                    await TryDeleteTransferredPlaylistAsync(created, targetService)
                        .ConfigureAwait(true);
                    return new PlaylistTransferResult(
                        false,
                        0,
                        skipped,
                        "Не удалось добавить треки в новый плейлист.",
                        failed);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (created is not null)
            {
                await TryDeleteTransferredPlaylistAsync(created, targetService)
                    .ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (created is not null)
            {
                await TryDeleteTransferredPlaylistAsync(created, targetService)
                    .ConfigureAwait(false);
            }

            return new PlaylistTransferResult(false, 0, skipped, FriendlyTransferError(ex), failed);
        }

        created.Count = addable.Count;
        created.IsOwn = true;
        if (!string.Equals(targetService, sourceService, StringComparison.OrdinalIgnoreCase))
        {
            MarkPlaylistImported(created, sourceService, targetService);
        }

        if (!string.IsNullOrWhiteSpace(sourceLinkKey))
        {
            LinkPlaylists(sourceLinkKey, PlaylistStorageKey(created, targetService));
        }

        var targetIsCurrent = string.Equals(
            targetService,
            IsYandexService ? "yandex" : "vk",
            StringComparison.OrdinalIgnoreCase);
        if (targetIsCurrent)
        {
            _playlistsRaw.Insert(0, created);
            if (targetService == "vk")
            {
                _vkPlaylistsSnapshot.Insert(0, created);
            }
            else
            {
                _yandexPlaylistsSnapshot.Insert(0, created);
            }

            ApplyPlaylistOrder();
        }
        else if (targetService == "vk")
        {
            _vkSnapshotReady = false;
            _vkPlaylistsSnapshot.Clear();
        }
        else
        {
            _yandexSnapshotReady = false;
            _yandexPlaylistsSnapshot.Clear();
        }

        return new PlaylistTransferResult(true, addable.Count, skipped, Failed: failed);
    }

}



