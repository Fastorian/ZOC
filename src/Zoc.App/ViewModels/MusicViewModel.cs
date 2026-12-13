using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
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
    string? Error = null);

public sealed record PlaylistTransferProgress(int Processed, int Total);

public sealed class MusicSectionItem : ObservableObject
{
    private bool _isSelected;
    private bool _isVisible = true;

    public MusicSectionItem(string key, string label)
    {
        Key = key;
        Label = label;
    }

    public string Key { get; }
    public string Label { get; }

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
}

public sealed class MusicViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly Action? _showMusicPage;
    private VkMusicService _service;
    private VkClientKind _clientKind;
    private readonly MusicSectionItem _favoritesSection;
    private readonly MusicSectionItem _playlistsSection;
    private readonly MusicSectionItem _friendsSection;
    private readonly MusicSectionItem _recommendationsSection;
    private readonly MusicSectionItem _top100Section;
    private bool _top100Loading;
    private bool _uncensoredSearchBusy;
    private readonly Dictionary<string, DateTime> _vkMissUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _top100Loaded;
    private bool _recommendationsLoading;
    private bool _recommendationsLoaded;
    private bool _isRecommendationOpen;
    private MusicRecommendation? _selectedRecommendation;
    private bool _isArtistOpen;
    private bool _artistLoading;
    private VkArtistInfo? _selectedArtist;
    private int _artistGeneration;

    private string _login = string.Empty;
    private string _password = string.Empty;
    private string _authPaste = string.Empty;
    private string _libraryFilter = string.Empty;
    private int _searchGeneration;
    private bool _searchingTracks;
    private string _statusText = string.Empty;
    private string _errorText = string.Empty;
    private bool _isAuthorized;
    private MusicServiceKind _selectedService;
    private int _serviceGeneration;
    private YandexMusicService? _yandexService;
    private bool _yandexAuthorized;
    private bool _isWaveOpen;
    private bool _isWavePlaylistOpen;
    private string _yandexApiKeyInput = string.Empty;
    private string _yandexOAuthInput = string.Empty;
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
    private List<VkPlaylist> _playlistsRaw = new();
    private string _activeSection = "favorites";
    private DateTime _loginBlockedUntil = DateTime.MinValue;
    private readonly DispatcherTimer _loginTimer;
    private readonly DispatcherTimer _filterTimer;
    private readonly DispatcherTimer _volumeSaveTimer;
    private readonly DispatcherTimer _resumeSaveTimer;
    private string _loginBlockedText = string.Empty;
    private bool _hasLoginBlock;
    private int _favoritesOffset;
    private bool _favoritesHasMore = true;
    private bool _favoritesLoading;
    private readonly HashSet<string> _favoritesSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<VkAudioTrack> _favoritesCache = new();
    private readonly HashSet<string> _favoritesCacheSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _favoriteGate = new(1, 1);
    private readonly Dictionary<string, (VkAudioTrack Track, DateTime At)> _recentFavorites =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _recentUnfavorites =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _favoriteTogglesInFlight =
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
    private readonly ObservableCollection<VkAudioTrack> _downloadedTracks = new();
    private bool _downloadsLoading;
    private string _downloadsStatus = string.Empty;

    public MusicViewModel(AppSettings settings, Journal journal, Action? showMusicPage = null)
    {
        _settings = settings;
        _journal = journal;
        _showMusicPage = showMusicPage;
        _selectedService = string.Equals(
            settings.MusicService,
            "yandex",
            StringComparison.OrdinalIgnoreCase)
            ? MusicServiceKind.YandexMusic
            : MusicServiceKind.Vk;
        _clientKind = string.Equals(settings.VkClient, "kate", StringComparison.OrdinalIgnoreCase)
            ? VkClientKind.Kate
            : VkClientKind.Android;
        _service = new VkMusicService(VkTokenStore.Unprotect(settings.VkTokenProtected), _clientKind);
        var cacheLimitGb = settings.MusicCacheLimitGb is 1 or 2 or 4 or 6 or 10
            ? settings.MusicCacheLimitGb
            : 2;
        VkMusicService.SetPlaybackCacheLimit(cacheLimitGb * 1024L * 1024L * 1024L);
        if (LoadProtectedCacheKeys(settings))
        {
            // Любимые уже известны из прошлой сессии — можно безопасно
            // подчистить кэш, если он превысил новый лимит.
            _ = Task.Run(() => VkMusicService.PrunePlaybackCache());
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
        _yandexApiKeyInput = settings.YandexApiKey;
        _yandexOAuthInput = settings.YandexOAuth;
        if (!string.IsNullOrWhiteSpace(settings.YandexApiKey))
        {
            _yandexService = new YandexMusicService(settings.YandexApiKey);
            _yandexAuthStatus = "Токен сохранён. Нажмите «Войти» для проверки.";
        }

        Favorites = new ObservableCollection<VkAudioTrack>();
        Playlists = new ObservableCollection<VkPlaylist>();
        SearchResults = new ObservableCollection<VkAudioTrack>();
        TrackRows = new ObservableCollection<MusicTrackRow>();
        SearchRows = new ObservableCollection<MusicTrackRow>();
        PlaylistTracks = new ObservableCollection<VkAudioTrack>();
        MixTracks = new ObservableCollection<VkAudioTrack>();
        Friends = new ObservableCollection<VkFriend>();
        FriendFavorites = new ObservableCollection<VkAudioTrack>();
        FriendPlaylists = new ObservableCollection<VkPlaylist>();
        FriendPlaylistTracks = new ObservableCollection<VkAudioTrack>();
        Recommendations = new ObservableCollection<MusicRecommendation>();
        Top100 = new ObservableCollection<VkAudioTrack>();
        ArtistTracks = new ObservableCollection<VkAudioTrack>();
        ArtistPlaylists = new ObservableCollection<VkPlaylist>();
        ArtistAlbums = new ObservableCollection<VkAudioAlbum>();

        _favoritesSection = new MusicSectionItem("favorites", "Любимые треки");
        _playlistsSection = new MusicSectionItem("playlists", "Плейлисты");
        _friendsSection = new MusicSectionItem("friends", "Друзья");
        _recommendationsSection = new MusicSectionItem("recommendations", "Рекомендации");
        _top100Section = new MusicSectionItem("top100", "Топ-100");
        Sections = new ObservableCollection<MusicSectionItem>
        {
            _favoritesSection,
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

        FavoritesView = CollectionViewSource.GetDefaultView(Favorites);
        FavoritesView.Filter = item => item is VkAudioTrack track && Matches(track);
        PlaylistsView = CollectionViewSource.GetDefaultView(Playlists);
        PlaylistsView.Filter = item => item is VkPlaylist playlist && Matches(playlist);
        PlaylistTracksView = CollectionViewSource.GetDefaultView(PlaylistTracks);
        PlaylistTracksView.Filter = item => item is VkAudioTrack track && Matches(track);

        TrackRowsView = new ListCollectionView(TrackRows);
        SearchRowsView = new ListCollectionView(SearchRows);
        SearchRowsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(MusicTrackRow.Section)));

        SelectServiceCommand = new RelayCommand(parameter => SelectService(parameter as string));
        OpenServiceUrlCommand = new RelayCommand(parameter => OpenServiceUrl(parameter as string));
        YandexApiKeyLoginCommand = new AsyncRelayCommand(LoginYandexAsync);
        YandexOAuthLoginCommand = new AsyncRelayCommand(LoginYandexAsync);
        OpenWaveCommand = new RelayCommand(() => IsWaveOpen = !IsWaveOpen);
        ToggleWavePlaylistsCommand = new RelayCommand(() => IsWavePlaylistOpen = !IsWavePlaylistOpen);
        StartYandexWaveCommand = new AsyncRelayCommand(parameter => StartYandexWaveAsync(parameter as string));
        StartYandexPlaylistWaveCommand = new AsyncRelayCommand(parameter => StartYandexPlaylistWaveAsync(parameter as VkPlaylist));
        OpenAuthCommand = new AsyncRelayCommand(AuthActionAsync);
        SubmitAuthCommand = new AsyncRelayCommand(SubmitAuthPasteAsync);
        UseSavedVkSessionCommand = new AsyncRelayCommand(UseSavedVkSessionAsync);
        OpenPlaybackSettingsCommand = new RelayCommand(OpenPlaybackSettings);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        LogoutCommand = new RelayCommand(Logout);
        SelectSectionCommand = new RelayCommand(parameter => SelectSection(parameter as string));
        OpenRecommendationCommand = new RelayCommand(parameter => OpenRecommendation(parameter as MusicRecommendation));
        RefreshRecommendationsCommand = new AsyncRelayCommand(RefreshRecommendationsAsync);
        BackToRecommendationsCommand = new RelayCommand(_ => BackToRecommendations());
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
        UseSearchSuggestionCommand = new RelayCommand(
            parameter => UseSearchSuggestion(parameter as string));
        CopyTrackLinkCommand = new RelayCommand(parameter =>
            CopyTrackLink(parameter as VkAudioTrack));
        AddToPlaylistCommand = new AsyncRelayCommand(
            async parameter => await AddToPlaylistAsync(parameter as VkAudioTrack),
            globalBusyGuard: false);
        OpenAlbumCommand = new AsyncRelayCommand(
            async parameter => await OpenAlbumAsync(parameter as VkAudioTrack),
            globalBusyGuard: false);
        CreatePlaylistCommand = new AsyncRelayCommand(CreatePlaylistAsync);
        EditPlaylistCommand = new AsyncRelayCommand(async parameter =>
            await EditPlaylistAsync(parameter as VkPlaylist));
        TogglePinPlaylistCommand = new RelayCommand(parameter =>
            TogglePinPlaylist(parameter as VkPlaylist));
        TransferPlaylistCommand = new RelayCommand(parameter =>
            _ = TransferPlaylistAsync(parameter as VkPlaylist));
        TransferFavoritesCommand = new RelayCommand(_ =>
            _ = TransferFavoritesAsync());
        RefreshDownloadsCommand = new AsyncRelayCommand(LoadDownloadedTracksAsync);
        PlayDownloadedTrackCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(DownloadedTracks, track);
            }
        });
        RemoveDownloadedTrackCommand = new RelayCommand(parameter =>
            RemoveDownloadedTrack(parameter as VkAudioTrack));
        PlayFavoritesCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(Favorites, track);
            }
        });
        PlaySearchCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(SearchResults, track);
            }
        });
        PlayPlaylistCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(PlaylistTracks, track);
            }
        });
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
                Player.PlayQueue(DownloadedTracks, track);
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
        PlayFriendTrackCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(FriendFavorites, track);
            }
        });
        OpenFriendPlaylistCommand = new AsyncRelayCommand(async parameter =>
            await OpenFriendPlaylistAsync(parameter as VkPlaylist));
        BackToFriendCommand = new RelayCommand(() =>
        {
            IsFriendPlaylistOpen = false;
            SelectedFriendPlaylist = null;
        });
        PlayFriendPlaylistTrackCommand = new RelayCommand(parameter =>
        {
            if (parameter is VkAudioTrack track)
            {
                Player.PlayQueue(FriendPlaylistTracks, track);
            }
        });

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
    public ObservableCollection<VkAudioTrack> Top100 { get; }
    public bool IsTop100Visible => !IsDownloadsService && _activeSection == "top100" && !IsPlaylistOpen && !IsArtistOpen;
    public ObservableCollection<VkAudioTrack> ArtistTracks { get; }
    public ObservableCollection<VkPlaylist> ArtistPlaylists { get; }
    public ObservableCollection<VkAudioAlbum> ArtistAlbums { get; }
    public ICollectionView FavoritesView { get; }
    public ICollectionView PlaylistsView { get; }
    public ICollectionView PlaylistTracksView { get; }

    public ICommand SelectServiceCommand { get; }
    public ICommand OpenServiceUrlCommand { get; }
    public ICommand YandexApiKeyLoginCommand { get; }
    public ICommand YandexOAuthLoginCommand { get; }
    public ICommand OpenWaveCommand { get; }
    public ICommand ToggleWavePlaylistsCommand { get; }
    public ICommand StartYandexWaveCommand { get; }
    public ICommand StartYandexPlaylistWaveCommand { get; }
    public ICommand OpenAuthCommand { get; }
    public ICommand SubmitAuthCommand { get; }
    public ICommand UseSavedVkSessionCommand { get; }
    public ICommand OpenPlaybackSettingsCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand SelectSectionCommand { get; }
    public ICommand OpenRecommendationCommand { get; }
    public ICommand RefreshRecommendationsCommand { get; }
    public ICommand BackToRecommendationsCommand { get; }
    public ICommand OpenArtistCommand { get; }
    public ICommand BackFromArtistCommand { get; }
    public ICommand OpenArtistPlaylistCommand { get; }
    public ICommand OpenArtistAlbumCommand { get; }
    public ICommand OpenPlaylistCommand { get; }
    public ICommand BackToPlaylistsCommand { get; }
    public ICommand AddTrackCommand { get; }
    public ICommand RemoveTrackCommand { get; }
    public ICommand ToggleTrackFavoriteCommand { get; }
    public ICommand UseSearchSuggestionCommand { get; }
    public ICommand CopyTrackLinkCommand { get; }
    public ICommand AddToPlaylistCommand { get; }
    public ICommand OpenAlbumCommand { get; }
    public ICommand CreatePlaylistCommand { get; }
    public ICommand EditPlaylistCommand { get; }
    public ICommand TogglePinPlaylistCommand { get; }
    public ICommand TransferPlaylistCommand { get; }
    public ICommand TransferFavoritesCommand { get; }
    public ICommand RefreshDownloadsCommand { get; }
    public ICommand PlayDownloadedTrackCommand { get; }
    public ICommand RemoveDownloadedTrackCommand { get; }
    public ICommand PlayFavoritesCommand { get; }
    public ICommand PlaySearchCommand { get; }
    public ICommand PlayPlaylistCommand { get; }
    public ICommand PlayTrackCommand { get; }
    public ICommand FindUncensoredCommand { get; }
    public ICommand StartMixCommand { get; }
    public ICommand ShowQueueCommand { get; }
    public ICommand OpenFriendCommand { get; }
    public ICommand BackToFriendsCommand { get; }
    public ICommand PlayFriendTrackCommand { get; }
    public ICommand OpenFriendPlaylistCommand { get; }
    public ICommand BackToFriendCommand { get; }
    public ICommand PlayFriendPlaylistTrackCommand { get; }
    public MusicPlayerViewModel Player { get; }
    public AppSettings Settings => _settings;

    public string Login
    {
        get => _login;
        set => Set(ref _login, value);
    }

    public string Password
    {
        get => _password;
        set => _password = value;
    }

    public string AuthPaste
    {
        get => _authPaste;
        set
        {
            if (Set(ref _authPaste, value))
            {
                OnPropertyChanged(nameof(IsAuthPasteReady));
            }
        }
    }

    public bool IsAuthPasteReady => !IsBusy && !string.IsNullOrWhiteSpace(AuthPaste);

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
                OnPropertyChanged(nameof(HasSearchResults));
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
                OnPropertyChanged(nameof(HasSearchResults));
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
        OnPropertyChanged(nameof(WavePlaylists));
        RefreshFilters();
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
        if (_favoritesTransferLoading)
        {
            return;
        }

        _favoritesTransferLoading = true;
        var previousStatus = StatusText;
        var useYandex = IsYandexService;
        var serviceGeneration = _serviceGeneration;
        Mouse.OverrideCursor = Cursors.Wait;
        StatusText = "Загружаю любимые треки…";
        IReadOnlyList<VkAudioTrack> tracks;
        var expected = 0;
        string? loadError = null;
        try
        {
            var load = await LoadAllFavoritesForTransferAsync(
                    useYandex,
                    serviceGeneration,
                    CancellationToken.None)
                .ConfigureAwait(true);
            tracks = load.Tracks;
            expected = load.Expected;
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            tracks = Array.Empty<VkAudioTrack>();
            loadError = "Сессия VK истекла. Войдите заново.";
            LogoutInternal(loadError);
        }
        catch (Exception ex)
        {
            tracks = Array.Empty<VkAudioTrack>();
            loadError = ex.Message;
        }
        finally
        {
            Mouse.OverrideCursor = null;
            StatusText = previousStatus;
            _favoritesTransferLoading = false;
        }

        if (loadError is not null)
        {
            ZocMessageBox.Show(
                "Не удалось загрузить все любимые треки: " + loadError
                + Environment.NewLine + Environment.NewLine
                + "Перенос отменён, чтобы не создать неполный плейлист. Попробуйте ещё раз.",
                "Перенос любимых",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (serviceGeneration != _serviceGeneration || useYandex != IsYandexService)
        {
            ZocMessageBox.Show(
                "Сервис музыки изменился во время загрузки. Повторите перенос.",
                "Перенос любимых",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (useYandex && !IsYandexAuthorized)
        {
            ZocMessageBox.Show(
                "Сессия Яндекс Музыки завершилась во время загрузки. Войдите заново.",
                "Перенос любимых",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (expected > 0 && tracks.Count < expected)
        {
            var answer = ZocMessageBox.Show(
                $"Загружено {tracks.Count} из {expected} любимых треков. "
                + "Недоступные или непрочитанные треки пропущены."
                + Environment.NewLine + Environment.NewLine
                + "Продолжить перенос?",
                "Перенос любимых",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        if (tracks.Count == 0)
        {
            ZocMessageBox.Show(
                "В любимых треках нет треков для переноса.",
                "Перенос любимых",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var source = useYandex ? "yandex" : "vk";
        var name = source == "vk" ? "Любимые из ВК" : "Любимые из Яндекса";
        new PlaylistTransferWindow(
            this,
            tracks,
            source,
            name,
            false,
            "favorites:" + source)
        {
            Owner = ActiveWindow,
        }.ShowDialog();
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
            var offset = 0;
            var pages = 0;
            while (offset < total && pages++ < maxPages)
            {
                if (generation != _serviceGeneration || !IsYandexAuthorized)
                {
                    break;
                }

                var page = await service
                    .GetLikedTracksAsync(pageSize, offset, cancellationToken)
                    .ConfigureAwait(true);
                var before = all.Count;
                AddRange(page);

                var consumed = Math.Min(pageSize, Math.Max(0, total - offset));
                consumed = Math.Max(1, consumed);
                offset += consumed;

                if (page.Count == 0 && all.Count == before)
                {
                    // Отдельный chunk мог не загрузиться (сеть, удалённый id).
                    // Повторяем его один раз, но остальные лайки не теряем.
                    await Task.Delay(250, cancellationToken).ConfigureAwait(true);
                    if (generation != _serviceGeneration)
                    {
                        break;
                    }

                    page = await service
                        .GetLikedTracksAsync(
                            pageSize,
                            offset - consumed,
                            cancellationToken)
                        .ConfigureAwait(true);
                    AddRange(page);
                }

                await Task.Delay(150, cancellationToken).ConfigureAwait(true);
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

            await Task.Delay(250, cancellationToken).ConfigureAwait(true);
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
        var gate = new SemaphoreSlim(4);
        try
        {
            var tasks = unique.Select(async (track, index) =>
            {
                VkAudioTrack? result = null;
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    result = await FindTransferMatchAsync(track, targetService, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Один трек не должен обрывать весь перенос.
                    result = null;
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
        var selected = matched
            .Where(track => track is not null)
            .Select(track => track!)
            .ToList();
        var addable = targetService == "yandex"
            ? selected.Where(track => track.Album?.Id > 0).ToList()
            : selected;
        var skipped = unique.Count - addable.Count;
        if (addable.Count == 0)
        {
            return new PlaylistTransferResult(
                false,
                0,
                skipped,
                "Не найдено ни одного совпадения в сервисе назначения.");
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
                    return new PlaylistTransferResult(false, 0, skipped, "VK не создал плейлист.");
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
                        "Яндекс Музыка не создала плейлист.");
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
                        "Не удалось добавить треки в новый плейлист.");
                }
            }
        }
        catch (Exception ex)
        {
            if (created is not null)
            {
                await TryDeleteTransferredPlaylistAsync(created, targetService)
                    .ConfigureAwait(false);
            }

            return new PlaylistTransferResult(false, 0, skipped, ex.Message);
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

        return new PlaylistTransferResult(true, addable.Count, skipped);
    }

    private async Task TryDeleteTransferredPlaylistAsync(
        VkPlaylist playlist,
        string targetService)
    {
        try
        {
            if (targetService == "vk")
            {
                await _service.DeletePlaylistAsync(playlist, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else if (_yandexService is not null)
            {
                await _yandexService.DeletePlaylistAsync(playlist, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Откат не критичен: пользователь увидит сообщение об ошибке.
        }
    }

    private async Task<VkAudioTrack?> FindTransferMatchAsync(
        VkAudioTrack source,
        string targetService,
        CancellationToken cancellationToken)
    {
        var query = $"{source.DisplayArtist} {source.DisplayTitle}".Trim();
        if (query.Length < 3)
        {
            return null;
        }

        IReadOnlyList<VkAudioTrack> results;
        if (targetService == "vk")
        {
            results = await _service.SearchAsync(query, 10, 0, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (_yandexService is not null)
        {
            results = await _yandexService.SearchAsync(query, 10, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            return null;
        }

        VkAudioTrack? best = null;
        var bestScore = int.MinValue;
        var wantedTitle = NormalizeMatch(source.DisplayTitle);
        var wantedArtist = NormalizeMatch(source.DisplayArtist);
        foreach (var candidate in results)
        {
            var title = NormalizeMatch(candidate.DisplayTitle);
            if (title.Length == 0 || wantedTitle.Length == 0)
            {
                continue;
            }

            if (title != wantedTitle
                && !title.Contains(wantedTitle)
                && !wantedTitle.Contains(title))
            {
                continue;
            }

            var artist = NormalizeMatch(candidate.DisplayArtist);
            var artistMatched = wantedArtist.Length > 0
                                && artist.Length > 0
                                && (artist.Contains(wantedArtist)
                                    || wantedArtist.Contains(artist));
            if (!artistMatched && title != wantedTitle)
            {
                // Похожее название без совпадения исполнителя — скорее
                // кавер/ремикс, не переносим.
                continue;
            }

            var score = title == wantedTitle ? 100 : 40;
            if (artistMatched)
            {
                score += 40;
            }

            if (source.Duration > 0 && candidate.Duration > 0)
            {
                var difference = Math.Abs(candidate.Duration - source.Duration);
                score += difference <= 3 ? 30
                    : difference <= 10 ? 18
                    : difference <= 30 ? 8
                    : -20;
            }

            if (score < 60)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }

    private void TogglePinPlaylist(VkPlaylist? playlist)
    {
        if (playlist is null)
        {
            return;
        }

        playlist.IsPinned = !playlist.IsPinned;
        var keys = ReadPinnedPlaylistKeys();
        var key = PinPlaylistKey(playlist);
        if (playlist.IsPinned)
        {
            keys.Add(key);
        }
        else
        {
            keys.Remove(key);
        }

        SavePinnedPlaylistKeys(keys);
        ApplyPlaylistOrder();
    }

    private void SetPlaylistTrackThumb(VkPlaylist playlist, string? url)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        playlist.TrackThumbUrl = url;
        playlist.AddPreviewCover(url);
        _settings.Extra["playlist_thumb_" + playlist.OwnerId + "_" + playlist.Id] =
            JsonSerializer.SerializeToElement(url);
        _settings.Extra["playlist_preview_" + playlist.OwnerId + "_" + playlist.Id] =
            JsonSerializer.SerializeToElement(playlist.PreviewCoverUrls.ToList());
        Save();
    }

    private static bool IsOwnPlaylist(
        VkPlaylist playlist,
        long ownerId,
        string? firstName,
        string? lastName)
    {
        var authorId = playlist.AuthorId != 0
            ? playlist.AuthorId
            : playlist.Original?.OwnerId ?? playlist.OwnerId;

        if (authorId == ownerId)
        {
            return true;
        }

        // Созданный плейлист без original и с правом редактирования.
        if (playlist.OwnerId == ownerId
            && playlist.Original is null
            && playlist.Permissions?.Edit == true)
        {
            return true;
        }

        // Дополнительная сверка имени и фамилии автора с владельцем библиотеки.
        return NamesMatch(playlist.AuthorName, firstName, lastName);
    }

    private static bool NamesMatch(string? authorName, string? firstName, string? lastName)
    {
        if (string.IsNullOrWhiteSpace(authorName))
        {
            return false;
        }

        var author = NormalizePersonName(authorName);
        if (author.Length == 0)
        {
            return false;
        }

        var direct = NormalizePersonName((firstName ?? string.Empty) + " " + (lastName ?? string.Empty));
        var reverse = NormalizePersonName((lastName ?? string.Empty) + " " + (firstName ?? string.Empty));
        return author == direct || author == reverse;
    }

    private static string NormalizePersonName(string? value) =>
        string.Join(
            " ",
            (value ?? string.Empty)
                .ToLowerInvariant()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public string LibraryFilterPlaceholder => IsPlaylistDetailVisible
        ? "Поиск в плейлисте"
        : IsPlaylistsVisible
            ? "Поиск по плейлистам"
            : IsVkService
                ? "Поиск в любимых и ВК"
                : "Поиск в любимых и Яндекс Музыке";

    public bool IsAuthorized
    {
        get => _isAuthorized;
        private set
        {
            if (Set(ref _isAuthorized, value))
            {
                OnPropertyChanged(nameof(ShowLogin));
                OnPropertyChanged(nameof(ShowLibrary));
                OnPropertyChanged(nameof(IsVkLoginVisible));
                OnPropertyChanged(nameof(IsVkLibraryVisible));
                OnPropertyChanged(nameof(IsMusicLibraryVisible));
                OnPropertyChanged(nameof(IsLibraryAuthorized));
            }
        }
    }

    public bool ShowLogin => !IsAuthorized;
    public bool ShowLibrary => IsAuthorized;

    public MusicServiceKind SelectedService
    {
        get => _selectedService;
        private set
        {
            if (Set(ref _selectedService, value))
            {
                NotifyServiceVisibility();
            }
        }
    }

    public bool IsVkService => SelectedService == MusicServiceKind.Vk;
    public bool IsYandexService => SelectedService == MusicServiceKind.YandexMusic;
    public bool IsDownloadsService => SelectedService == MusicServiceKind.Downloads;
    public bool IsVkLoginVisible => IsVkService && ShowLogin;
    public bool IsVkLibraryVisible => IsVkService && ShowLibrary;
    public bool IsMusicLibraryVisible =>
        (IsVkService && ShowLibrary)
        || (IsYandexService && IsYandexAuthorized)
        || IsDownloadsService;
    public bool IsYandexPageVisible => IsYandexService && !IsYandexAuthorized;
    public bool IsDownloadsVisible => IsDownloadsService;
    public bool IsDownloadsLoading
    {
        get => _downloadsLoading;
        private set
        {
            if (Set(ref _downloadsLoading, value))
            {
                OnPropertyChanged(nameof(ShowDownloadsEmpty));
            }
        }
    }

    public string DownloadsStatus
    {
        get => _downloadsStatus;
        private set
        {
            if (Set(ref _downloadsStatus, value))
            {
                OnPropertyChanged(nameof(ShowDownloadsEmpty));
            }
        }
    }

    public bool HasDownloadedTracks => DownloadedTracks.Count > 0;
    public bool ShowDownloadsEmpty => !IsDownloadsLoading && !HasDownloadedTracks;
    public string DownloadedCountText => DownloadedTracks.Count == 0
        ? "Скачанных треков пока нет."
        : $"Скачанных треков: {DownloadedTracks.Count}.";

    public string LibraryServiceTitle => IsDownloadsService
        ? "Локальный кэш"
        : IsVkService
            ? "Музыка ВКонтакте"
            : "Яндекс Музыка";

    public string YandexApiKeyInput
    {
        get => _yandexApiKeyInput;
        set => Set(ref _yandexApiKeyInput, value);
    }

    public string YandexOAuthInput
    {
        get => _yandexOAuthInput;
        set => Set(ref _yandexOAuthInput, value);
    }

    public bool IsYandexAuthorized => _yandexAuthorized;

    public bool IsWaveOpen
    {
        get => _isWaveOpen;
        set
        {
            if (Set(ref _isWaveOpen, value) && !value)
            {
                IsWavePlaylistOpen = false;
            }
        }
    }

    public bool IsWavePlaylistOpen
    {
        get => _isWavePlaylistOpen;
        set => Set(ref _isWavePlaylistOpen, value);
    }

    public IEnumerable<VkPlaylist> WavePlaylists => _playlistsRaw;

    public bool IsLibraryAuthorized => IsAuthorized || (IsYandexService && IsYandexAuthorized);

    private static bool IsYandexTrack(VkAudioTrack track) =>
        string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase);

    public string YandexAuthStatus
    {
        get => _yandexAuthStatus;
        private set => Set(ref _yandexAuthStatus, value);
    }

    public string YandexApiKeyUrl =>
        "https://chromewebstore.google.com/detail/yandex-music-token/lcbjeookjibfhjjopieifgjnhlegmkib?hl=ru&pli=1";
    public string YandexOAuthUrl =>
        "https://oauth.yandex.ru/authorize?response_type=token&client_id=23cabbbdc6cd418abb4b39c32c41195d";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsLoginEnabled));
                OnPropertyChanged(nameof(IsAuthPasteReady));
            }
        }
    }

    public bool IsLoginEnabled => !IsBusy && !_hasLoginBlock;

    public bool HasLoginBlock
    {
        get => _hasLoginBlock;
        private set
        {
            if (Set(ref _hasLoginBlock, value))
            {
                OnPropertyChanged(nameof(IsLoginEnabled));
            }
        }
    }

    public string LoginBlockedText
    {
        get => _loginBlockedText;
        private set => Set(ref _loginBlockedText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public VkUserInfo? User
    {
        get => _user;
        private set
        {
            if (Set(ref _user, value))
            {
                OnPropertyChanged(nameof(UserDisplayName));
                OnPropertyChanged(nameof(UserInitial));
                OnPropertyChanged(nameof(UserPhoto));
            }
        }
    }

    private VkUserInfo? CurrentServiceUser =>
        IsVkService ? _vkUserCache : _yandexUserCache;

    public string UserDisplayName => CurrentServiceUser?.DisplayName is { Length: > 0 } name
        ? name
        : !string.IsNullOrWhiteSpace(_userName)
            ? _userName
            : IsVkService
                ? "Пользователь ВКонтакте"
                : "Пользователь Яндекс Музыки";

    public string UserInitial => UserDisplayName.Length > 0
        ? UserDisplayName[..1].ToUpperInvariant()
        : "V";

    public string? UserPhoto => CurrentServiceUser?.Photo200;

    public bool IsLibraryLoading
    {
        get => _libraryLoading;
        private set
        {
            if (Set(ref _libraryLoading, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
            }
        }
    }

    /// <summary>Оверлей загрузки не должен закрывать страницу исполнителя.</summary>
    public bool ShowLibraryLoading =>
        IsLibraryLoading && !IsDownloadsService && !IsArtistOpen && !IsPlaylistOpen && !IsFriendOpen;

    public string ActiveSection => _activeSection;
    public bool IsFavoritesVisible => !IsDownloadsService && _activeSection == "favorites" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsPlaylistsVisible => !IsDownloadsService && _activeSection == "playlists" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsSearchVisible => !IsDownloadsService && _activeSection == "search" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsFriendsVisible => !IsDownloadsService && _activeSection == "friends" && !IsPlaylistOpen && !IsFriendOpen && !IsArtistOpen;
    public bool IsFriendDetailVisible => !IsDownloadsService && _activeSection == "friends" && IsFriendOpen && !IsArtistOpen && !IsPlaylistOpen;
    public bool IsFriendPlaylistVisible =>
        !IsDownloadsService && _activeSection == "friends" && IsFriendOpen && IsFriendPlaylistOpen
        && !IsArtistOpen && !IsPlaylistOpen;
    public bool IsMixVisible => !IsDownloadsService && _activeSection == "mix" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsQueueVisible => !IsDownloadsService && _activeSection == "queue" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsRecommendationsVisible => !IsDownloadsService && _activeSection == "recommendations" && !IsPlaylistOpen && !IsArtistOpen;
    public bool IsRecommendationGalleryVisible => IsRecommendationsVisible && !IsRecommendationOpen;
    public bool IsRecommendationDetailVisible => IsRecommendationsVisible && IsRecommendationOpen;

    public bool IsRecommendationOpen
    {
        get => _isRecommendationOpen;
        private set
        {
            if (!Set(ref _isRecommendationOpen, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
            OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        }
    }

    public MusicRecommendation? SelectedRecommendation
    {
        get => _selectedRecommendation;
        private set => Set(ref _selectedRecommendation, value);
    }

    public bool IsArtistOpen
    {
        get => _isArtistOpen;
        private set
        {
            if (Set(ref _isArtistOpen, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
                OnPropertyChanged(nameof(IsFavoritesVisible));
                OnPropertyChanged(nameof(IsPlaylistsVisible));
                OnPropertyChanged(nameof(IsSearchVisible));
                OnPropertyChanged(nameof(IsFriendsVisible));
                OnPropertyChanged(nameof(IsFriendDetailVisible));
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
                OnPropertyChanged(nameof(IsMixVisible));
                OnPropertyChanged(nameof(IsQueueVisible));
                OnPropertyChanged(nameof(IsRecommendationsVisible));
                OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
                OnPropertyChanged(nameof(IsRecommendationDetailVisible));
                OnPropertyChanged(nameof(IsTop100Visible));
                OnPropertyChanged(nameof(IsLibraryFilterVisible));
            }
        }
    }

    public bool IsArtistLoading
    {
        get => _artistLoading;
        private set => Set(ref _artistLoading, value);
    }

    public VkArtistInfo? SelectedArtist
    {
        get => _selectedArtist;
        private set
        {
            if (!Set(ref _selectedArtist, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ArtistName));
            OnPropertyChanged(nameof(ArtistPhotoUrl));
            OnPropertyChanged(nameof(ArtistBannerUrl));
            OnPropertyChanged(nameof(ArtistInitial));
            OnPropertyChanged(nameof(ArtistDescription));
            OnPropertyChanged(nameof(HasArtistDescription));
            OnPropertyChanged(nameof(ArtistListenersText));
            OnPropertyChanged(nameof(HasArtistListeners));
        }
    }

    public string ArtistName => SelectedArtist?.Name ?? "Исполнитель";
    public string? ArtistPhotoUrl => SelectedArtist?.PhotoUrl;
    public string? ArtistBannerUrl => SelectedArtist?.BannerUrl ?? SelectedArtist?.PhotoUrl;
    public string ArtistInitial => SelectedArtist?.Initial ?? "A";
    public string? ArtistDescription => SelectedArtist?.Description;
    public bool HasArtistDescription => !string.IsNullOrWhiteSpace(ArtistDescription);
    public string ArtistListenersText => SelectedArtist?.MonthlyListenersText ?? string.Empty;
    public bool HasArtistListeners => SelectedArtist?.HasMonthlyListeners == true;
    public bool ShowArtistPlaylists => !IsYandexService;
    public bool HasArtistTracks => ArtistTracks.Count > 0;
    public bool HasArtistPlaylists => ArtistPlaylists.Count > 0;
    public bool HasArtistAlbums => ArtistAlbums.Count > 0;
    public bool IsLibraryFilterVisible => IsFavoritesVisible || IsPlaylistsVisible || IsPlaylistDetailVisible;
    public bool IsPlaylistOpen
    {
        get => _isPlaylistOpen;
        private set
        {
            if (Set(ref _isPlaylistOpen, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
                OnPropertyChanged(nameof(IsFavoritesVisible));
                OnPropertyChanged(nameof(IsPlaylistsVisible));
                OnPropertyChanged(nameof(IsSearchVisible));
                OnPropertyChanged(nameof(IsMixVisible));
                OnPropertyChanged(nameof(IsQueueVisible));
                OnPropertyChanged(nameof(IsRecommendationsVisible));
                OnPropertyChanged(nameof(IsTop100Visible));
                OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
                OnPropertyChanged(nameof(IsRecommendationDetailVisible));
                OnPropertyChanged(nameof(IsFriendsVisible));
                OnPropertyChanged(nameof(IsFriendDetailVisible));
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
                OnPropertyChanged(nameof(IsPlaylistDetailVisible));
                OnPropertyChanged(nameof(IsLibraryFilterVisible));
                OnPropertyChanged(nameof(IsLibraryFilterEmpty));
                OnPropertyChanged(nameof(IsFavoriteSearchActive));
                OnPropertyChanged(nameof(RowsView));
                OnPropertyChanged(nameof(ShowFavoritesEmpty));
                OnPropertyChanged(nameof(ShowSearchEmpty));
                OnPropertyChanged(nameof(LibraryFilterPlaceholder));
            }
        }
    }

    public bool IsPlaylistDetailVisible => !IsDownloadsService && IsPlaylistOpen;
    public VkPlaylist? SelectedPlaylist
    {
        get => _selectedPlaylist;
        private set
        {
            if (Set(ref _selectedPlaylist, value))
            {
                OnPropertyChanged(nameof(PlaylistTitle));
            }
        }
    }

    public string PlaylistTitle => SelectedPlaylist?.Title ?? "Плейлист";

    public VkFriend? SelectedFriend
    {
        get => _selectedFriend;
        private set
        {
            if (Set(ref _selectedFriend, value))
            {
                OnPropertyChanged(nameof(FriendTitle));
                OnPropertyChanged(nameof(FriendInitial));
                OnPropertyChanged(nameof(FriendPhoto));
            }
        }
    }

    public bool IsFriendOpen
    {
        get => _isFriendOpen;
        private set
        {
            if (Set(ref _isFriendOpen, value))
            {
                OnPropertyChanged(nameof(ShowLibraryLoading));
                OnPropertyChanged(nameof(IsFriendsVisible));
                OnPropertyChanged(nameof(IsFriendDetailVisible));
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
            }
        }
    }

    public bool IsFriendPlaylistOpen
    {
        get => _isFriendPlaylistOpen;
        private set
        {
            if (Set(ref _isFriendPlaylistOpen, value))
            {
                OnPropertyChanged(nameof(IsFriendPlaylistVisible));
            }
        }
    }

    public VkPlaylist? SelectedFriendPlaylist
    {
        get => _selectedFriendPlaylist;
        private set
        {
            if (Set(ref _selectedFriendPlaylist, value))
            {
                OnPropertyChanged(nameof(FriendPlaylistTitle));
            }
        }
    }

    public string FriendTitle => SelectedFriend?.DisplayName ?? "Друг";
    public string FriendInitial => SelectedFriend?.Initial ?? "Z";
    public string? FriendPhoto => SelectedFriend?.Photo100;
    public string FriendPlaylistTitle => SelectedFriendPlaylist?.Title ?? "Плейлист друга";
    public bool HasFriends => Friends.Count > 0;
    public bool HasFriendFavorites => FriendFavorites.Count > 0;
    public bool HasFriendPlaylists => FriendPlaylists.Count > 0;
    public bool HasFriendPlaylistTracks => FriendPlaylistTracks.Count > 0;

    public bool HasVisibleFavorites => FavoritesView.Cast<object>().Any();
    public bool IsFavoritesPagingCoolingDown => DateTime.UtcNow < _favoritesPageCooldownUntil;
    public bool HasSearchRows => SearchRows.Count > 0;
    public bool ShowFavoritesEmpty => !IsFavoriteSearchActive && !HasVisibleFavorites;
    public bool ShowSearchEmpty => IsFavoriteSearchActive && !HasSearchRows;
    public bool HasVisiblePlaylists => PlaylistsView.Cast<object>().Any();
    public bool HasRecommendations => Recommendations.Count > 0;
    public bool HasVisiblePlaylistTracks => PlaylistTracksView.Cast<object>().Any();
    public bool HasMixTracks => MixTracks.Count > 0;
    public bool HasQueue => Player.Queue.Count > 0;

    public string FavoritesEmptyText => HasFavorites
        ? "По фильтру ничего не найдено."
        : "Здесь появятся любимые треки из VK.";

    public string PlaylistsEmptyText => HasPlaylists
        ? "По фильтру ничего не найдено."
        : "Плейлисты не найдены.";

    public string PlaylistTracksEmptyText => HasPlaylistTracks
        ? "По фильтру ничего не найдено."
        : "В плейлисте нет треков.";

    public string SearchEmptyText => HasSearchRows
        ? string.Empty
        : IsSearchingTracks
            ? (IsYandexService ? "Ищу треки в Яндекс Музыке…" : "Ищу треки в ВК…")
            : "Ничего не найдено.";

    public string QueueSummary => Player.Queue.Count == 0
        ? "Очередь пуста."
        : $"В очереди: {Player.Queue.Count}.";

    private bool Matches(VkAudioTrack track)
    {
        var query = LibraryFilter.Trim();
        return query.Length == 0
               || track.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
               || track.DisplayArtist.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (track.AlbumTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private bool Matches(VkPlaylist playlist)
    {
        var query = LibraryFilter.Trim();
        return query.Length == 0
               || playlist.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (playlist.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void RefreshFilters()
    {
        FavoritesView.Refresh();
        PlaylistsView.Refresh();
        PlaylistTracksView.Refresh();
        OnPropertyChanged(nameof(HasVisibleFavorites));
        OnPropertyChanged(nameof(HasVisiblePlaylists));
        OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(FavoritesEmptyText));
        OnPropertyChanged(nameof(PlaylistsEmptyText));
        OnPropertyChanged(nameof(PlaylistTracksEmptyText));
    }

    public async Task EnsureLoadedAsync()
    {
        if (IsYandexService)
        {
            if (!IsYandexAuthorized)
            {
                await EnsureYandexAuthorizedAsync();
            }
            else if (!_yandexSnapshotReady)
            {
                await RefreshYandexAsync();
            }

            return;
        }

        if (!IsAuthorized || _loaded)
        {
            return;
        }

        await RefreshAsync();
    }

    public async Task StartupLoadAsync(bool startPaused = false)
    {
        EnsureSavedVkSessionFromToken();

        // Если ключ Яндекс Музыки уже сохранён, входим в него в фоне,
        // чтобы после перезапуска не показывать экран авторизации.
        if (_yandexService is not null && !IsYandexService)
        {
            _ = EnsureYandexAuthorizedAsync();
        }

        // Сначала показываем последний трек, не дожидаясь загрузки библиотеки.
        if (!_resumeAttempted && Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState(true);
        }

        try
        {
            await EnsureLoadedAsync();
        }
        catch (Exception)
        {
            // Сеть может быть недоступна — трек уже восстановлен выше.
        }

        if (!_resumeAttempted && Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState(true);
        }
    }

    private async Task LoginAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (_hasLoginBlock)
        {
            ErrorText = "VK временно ограничил вход. Подождите, пока закончится таймер, и попробуйте снова.";
            return;
        }

        ErrorText = string.Empty;
        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorText = "Введите логин и пароль VK.";
            return;
        }

        IsBusy = true;
        StatusText = "Вход в VK…";
        try
        {
            var result = await VkMusicService.LoginAsync(
                NormalizeLogin(Login),
                Password,
                HandleChallengeAsync);
            Password = string.Empty;

            if (!result.Success || string.IsNullOrWhiteSpace(result.Token))
            {
                ErrorText = result.Error ?? "Не удалось войти в VK.";
                StatusText = string.Empty;
                if (LooksLikeFloodControl(ErrorText))
                {
                    StartLoginCooldown(TimeSpan.FromMinutes(10));
                }
                return;
            }

            if (!await TryUseTokenAsync(result.Token, result.UserId))
            {
                return;
            }

            _journal.Ok("VK Музыка: вход выполнен.");
            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            StatusText = "Вход отменён.";
        }
        catch (Exception ex)
        {
            ErrorText = "Вход в VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenPlaybackSettings()
    {
        var window = new PlaybackSettingsWindow(Player)
        {
            Owner = ActiveWindow,
        };
        window.ShowDialog();
        Player.FlushPendingAudioSettings();
        Player.ApplyPlaybackSettings();
    }

    private async Task AuthActionAsync()
    {
        if (!string.IsNullOrWhiteSpace(AuthPaste))
        {
            await SubmitAuthPasteAsync();
            return;
        }

        // Встроенного окна больше нет: открываем VK в системном браузере,
        // пользователь входит и вставляет ссылку в поле ниже.
        OpenAuthLink();
    }


    private void SelectService(string? key)
    {
        var target = key switch
        {
            "yandex" => MusicServiceKind.YandexMusic,
            "downloads" => MusicServiceKind.Downloads,
            _ => MusicServiceKind.Vk,
        };
        if (target == SelectedService)
        {
            if (target == MusicServiceKind.Downloads)
            {
                _ = LoadDownloadedTracksAsync();
            }

            return;
        }

        _serviceGeneration++;
        _artistGeneration++;
        _searchGeneration++;
        LibraryFilter = string.Empty;
        IsArtistOpen = false;
        IsArtistLoading = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        if (SelectedService != MusicServiceKind.Downloads)
        {
            CaptureCurrentServiceSnapshot();
        }

        SelectedService = target;
        if (target != MusicServiceKind.Downloads)
        {
            _settings.MusicService = target == MusicServiceKind.YandexMusic ? "yandex" : "vk";
            Save();
            RestoreServiceSnapshot();
            UpdateProtectedCacheKeys();
        }
        else
        {
            StatusText = string.Empty;
            ErrorText = string.Empty;
            _ = LoadDownloadedTracksAsync();
        }

        if (!IsDownloadsService && !IsVkService && _activeSection == "mix")
        {
            SetActiveSection("favorites");
        }
        else if (IsVkService && _activeSection == "friends" && !_friendsLoaded)
        {
            _ = LoadFriendsAsync();
        }

        if (_activeSection == "recommendations"
            && (!_recommendationsLoaded || Recommendations.Count == 0))
        {
            _ = LoadRecommendationsAsync();
        }

        if (SelectedService == MusicServiceKind.YandexMusic)
        {
            if (!IsYandexAuthorized)
            {
                _ = EnsureYandexAuthorizedAsync();
            }
            else if (!_yandexSnapshotReady)
            {
                _ = RefreshYandexAsync();
            }
        }
        else if (SelectedService == MusicServiceKind.Vk
                 && IsAuthorized
                 && !_vkSnapshotReady)
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// Готовит возврат к текущему треку: переключает сервис на тот, где он
    /// играет, и открывает «Любимые треки», если трек есть в этом списке.
    /// </summary>
    public void PrepareReturnToTrack(VkAudioTrack track)
    {
        var targetKey = IsYandexTrack(track) ? "yandex" : "vk";
        SelectService(targetKey);
        LibraryFilter = string.Empty;

        if (Favorites.Any(item =>
                string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
        {
            SetActiveSection("favorites");
        }
        else if (Player.Queue.Any(item =>
                     string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
        {
            // Трек мог играть из микса, топа или плейлиста — очередь
            // всегда содержит текущий трек и даёт осмысленный переход.
            SetActiveSection("queue");
        }
    }

    private void CaptureCurrentServiceSnapshot()
    {
        if (IsVkService && IsAuthorized && _vkSnapshotReady && !_refreshing)
        {
            _vkFavoritesSnapshot.Clear();
            _vkFavoritesSnapshot.AddRange(Favorites);
            _vkPlaylistsSnapshot.Clear();
            _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
            _vkStatus = StatusText;
        }
        else if (IsYandexService && IsYandexAuthorized && _yandexSnapshotReady && !_refreshing)
        {
            _yandexFavoritesSnapshot.Clear();
            _yandexFavoritesSnapshot.AddRange(Favorites);
            _yandexPlaylistsSnapshot.Clear();
            _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
            _yandexStatus = StatusText;
        }
    }

    private void RestoreServiceSnapshot()
    {
        _favoritesGeneration++;
        IsPlaylistOpen = false;
        SelectedPlaylist = null;
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        IsArtistOpen = false;
        SelectedArtist = null;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;

        Favorites.Clear();
        Playlists.Clear();
        _playlistsRaw.Clear();
        TrackRows.Clear();
        SearchRows.Clear();
        SearchResults.Clear();
        PlaylistTracks.Clear();
        MixTracks.Clear();
        Recommendations.Clear();
        Friends.Clear();
        FriendFavorites.Clear();
        FriendPlaylists.Clear();
        FriendPlaylistTracks.Clear();
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();

        _favoritesSeen.Clear();
        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        _playlistSeen.Clear();
        _favoritesCacheLoaded = false;
        _favoritesCacheTask = null;
        _favoritesOffset = 0;
        _playlistOffset = 0;
        _playlistHasMore = false;
        _favoritesHasMore = false;
        _recommendationsLoaded = false;
        _friendsLoaded = false;
        _friendsLoading = false;

        var favorites = IsVkService ? _vkFavoritesSnapshot : _yandexFavoritesSnapshot;
        var playlists = IsVkService ? _vkPlaylistsSnapshot : _yandexPlaylistsSnapshot;
        favorites = FilterRecentlyUnfavorited(favorites);
        _userName = IsVkService
            ? _vkUserCache?.DisplayName ?? _settings.VkUserName
            : _yandexUserCache?.DisplayName ?? _settings.YandexUserName;
        User = IsVkService ? _vkUserCache : _yandexUserCache;

        if (favorites.Count > 0 || playlists.Count > 0)
        {
            Replace(Favorites, favorites);
            MergeRecentFavorites(IsYandexService);
            foreach (var track in favorites)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                _favoritesSeen.Add(track.Key);
                _favoritesCacheSeen.Add(track.Key);
                _favoritesCache.Add(track);
            }

            _favoritesOffset = favorites.Count;
            _favoritesHasMore = IsVkService
                ? favorites.Count >= 100
                : favorites.Count > 0;
            _favoritesCacheLoaded = !_favoritesHasMore;
            if (!_favoritesCacheLoaded && IsVkService && IsAuthorized)
            {
                // Снимок сервиса мог содержать только первую страницу.
                // Догружаем остальные в фоне, чтобы поиск и перенос
                // видели все любимые треки.
                _ = EnsureFavoritesCacheAsync();
            }
            _playlistsRaw.AddRange(playlists);
            ApplyPlaylistOrder();
            SyncTrackRows();
            Player.SyncCurrentFlags(Favorites);
            NotifyFavoritesChanged();
        }
        else
        {
            MergeRecentFavorites(IsYandexService);
            SyncTrackRows();
            Player.SyncCurrentFlags(Favorites);
            NotifyFavoritesChanged();
            OnPropertyChanged(nameof(HasFavorites));
            OnPropertyChanged(nameof(HasVisibleFavorites));
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        }

        OnPropertyChanged(nameof(UserDisplayName));
        OnPropertyChanged(nameof(UserInitial));
        OnPropertyChanged(nameof(UserPhoto));
        OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
        OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        OnPropertyChanged(nameof(IsArtistOpen));

        var ready = IsVkService ? _vkSnapshotReady : _yandexSnapshotReady;
        IsLibraryLoading = !ready && (IsVkService ? IsAuthorized : IsYandexAuthorized);
        StatusText = ready
            ? (IsVkService ? _vkStatus : _yandexStatus)
            : string.Empty;
    }

    private void NotifyServiceVisibility()
    {
        if (!IsYandexService)
        {
            IsWaveOpen = false;
            IsWavePlaylistOpen = false;
        }

        _friendsSection.IsVisible = IsVkService;
        _recommendationsSection.IsVisible = true;
        _top100Section.IsVisible = IsYandexService;
        if (!IsDownloadsService)
        {
            if (!IsVkService && _activeSection == "friends")
            {
                SetActiveSection("favorites");
            }
            else if (!IsYandexService && _activeSection == "top100")
            {
                SetActiveSection("favorites");
            }
        }

        OnPropertyChanged(nameof(IsVkService));
        OnPropertyChanged(nameof(IsYandexService));
        OnPropertyChanged(nameof(IsDownloadsService));
        OnPropertyChanged(nameof(IsDownloadsVisible));
        OnPropertyChanged(nameof(HasDownloadedTracks));
        OnPropertyChanged(nameof(ShowDownloadsEmpty));
        OnPropertyChanged(nameof(DownloadedCountText));
        OnPropertyChanged(nameof(IsVkLoginVisible));
        OnPropertyChanged(nameof(IsVkLibraryVisible));
        OnPropertyChanged(nameof(IsYandexPageVisible));
        OnPropertyChanged(nameof(IsMusicLibraryVisible));
        OnPropertyChanged(nameof(IsLibraryAuthorized));
        OnPropertyChanged(nameof(LibraryServiceTitle));
        OnPropertyChanged(nameof(LibraryFilterPlaceholder));
        OnPropertyChanged(nameof(ShowArtistPlaylists));
        OnPropertyChanged(nameof(IsFavoritesVisible));
        OnPropertyChanged(nameof(IsPlaylistsVisible));
        OnPropertyChanged(nameof(IsSearchVisible));
        OnPropertyChanged(nameof(IsFriendsVisible));
        OnPropertyChanged(nameof(IsFriendDetailVisible));
        OnPropertyChanged(nameof(IsFriendPlaylistVisible));
        OnPropertyChanged(nameof(IsMixVisible));
        OnPropertyChanged(nameof(IsQueueVisible));
        OnPropertyChanged(nameof(IsRecommendationsVisible));
        OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
        OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        OnPropertyChanged(nameof(IsTop100Visible));
        OnPropertyChanged(nameof(IsPlaylistDetailVisible));
        OnPropertyChanged(nameof(IsLibraryFilterVisible));
        OnPropertyChanged(nameof(IsFavoriteSearchActive));
        OnPropertyChanged(nameof(ShowLibraryLoading));
        OnPropertyChanged(nameof(RowsView));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchEmptyText));
    }

    private static void OpenServiceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // The link is optional; the user can copy it from the UI.
        }
    }

    private async Task LoginYandexAsync()
    {
        if (IsBusy)
        {
            return;
        }

        _serviceGeneration++;

        var token = YandexApiKeyInput.Trim();
        if (string.IsNullOrWhiteSpace(token) && _yandexService is not null)
        {
            token = _yandexService.Token;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            YandexAuthStatus = "Вставьте токен Яндекс Музыки.";
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        YandexAuthStatus = "Проверяем токен Яндекс Музыки…";
        try
        {
            var service = new YandexMusicService(token);
            if (!await service.AuthenticateAsync().ConfigureAwait(true))
            {
                _yandexService = null;
                SetYandexAuthorized(false);
                YandexAuthStatus = "Токен не подошёл или Яндекс Музыка недоступна.";
                return;
            }

            _yandexService = service;
            _settings.YandexApiKey = token;
            _settings.YandexOAuth = string.Empty;
            _settings.YandexUserId = service.UserId;
            _settings.YandexUserName = service.DisplayName;
            Save();
            ClearFavoriteOverlays();
            _yandexSnapshotReady = false;
            _yandexUserCache = null;
            _yandexFavoritesSnapshot.Clear();
            _yandexPlaylistsSnapshot.Clear();
            Top100.Clear();
            _top100Loaded = false;
            OnPropertyChanged(nameof(HasTop100));
            OnPropertyChanged(nameof(ShowTop100Empty));
            IsLibraryLoading = true;
            SetYandexAuthorized(true);
            YandexAuthStatus = $"Вошли как {service.DisplayName}.";
            _journal.Ok("Яндекс Музыка: вход выполнен.");
            StatusText = "Загружаем Яндекс Музыку…";
            await RefreshYandexAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            YandexAuthStatus = "Вход в Яндекс Музыку: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EnsureYandexAuthorizedAsync()
    {
        if (IsYandexAuthorized)
        {
            await RefreshYandexAsync().ConfigureAwait(true);
            return;
        }

        if (_yandexService is null)
        {
            return;
        }

        try
        {
            if (!await _yandexService.AuthenticateAsync().ConfigureAwait(true))
            {
                YandexAuthStatus = "Токен больше не действует. Получите новый.";
                return;
            }

            SetYandexAuthorized(true);
            await RefreshYandexAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            YandexAuthStatus = "Проверка токена: " + ex.Message;
        }
    }

    private void SetYandexAuthorized(bool value)
    {
        if (_yandexAuthorized == value)
        {
            return;
        }

        _yandexAuthorized = value;
        if (value && !_resumeAttempted && Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState();
        }

        OnPropertyChanged(nameof(IsYandexAuthorized));
        OnPropertyChanged(nameof(IsYandexPageVisible));
        OnPropertyChanged(nameof(IsMusicLibraryVisible));
        OnPropertyChanged(nameof(IsLibraryAuthorized));
        OnPropertyChanged(nameof(LibraryServiceTitle));
    }

    private async Task RefreshYandexAsync()
    {
        if (!IsYandexAuthorized || _yandexService is null || _refreshing)
        {
            return;
        }

        var refreshGeneration = _serviceGeneration;
        var updateUi = IsYandexService;
        _refreshing = true;
        if (updateUi)
        {
            IsBusy = true;
            ErrorText = string.Empty;
            StatusText = "Загружаю Яндекс Музыку…";
            if (!_yandexSnapshotReady)
            {
                IsLibraryLoading = true;
            }
        }

        try
        {
            var service = _yandexService;
            service.InvalidateLikesCache();
            _yandexUserCache = new VkUserInfo
            {
                Id = service.UserId,
                FirstName = service.DisplayName,
                Photo200 = service.AvatarUrl,
            };
            if (IsYandexService)
            {
                User = _yandexUserCache;
                _userName = service.DisplayName;
                OnPropertyChanged(nameof(UserDisplayName));
                OnPropertyChanged(nameof(UserInitial));
                OnPropertyChanged(nameof(UserPhoto));
            }

            var favoritesTask = service.GetLikedTracksAsync(200, 0);
            var playlistsTask = service.GetPlaylistsAsync();
            await Task.WhenAll(favoritesTask, playlistsTask).ConfigureAwait(true);
            var favorites = await favoritesTask.ConfigureAwait(true);
            var playlists = await playlistsTask.ConfigureAwait(true);
            if (refreshGeneration != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            _favoritesGeneration++;
            _favoritesOffset = favorites.Count;
            _favoritesSeen.Clear();
            _favoritesCache.Clear();
            _favoritesCacheSeen.Clear();
            foreach (var track in favorites)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                _favoritesSeen.Add(track.Key);
                _favoritesCacheSeen.Add(track.Key);
                _favoritesCache.Add(track);
            }

            _favoritesCacheLoaded = true;
            var likedTotal = 0;
            try
            {
                likedTotal = await service
                    .GetLikedCountAsync(CancellationToken.None)
                    .ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Ниже используем консервативную оценку по первой странице.
            }

            _favoritesHasMore = likedTotal > favorites.Count
                                || (likedTotal <= 0 && favorites.Count >= 200);

            favorites = FilterRecentlyUnfavorited(favorites);
            Replace(Favorites, favorites);
            MergeRecentFavorites(true);
            Player.SyncCurrentFlags(Favorites);
            TrackRows.Clear();
            SyncTrackRows();
            NotifyFavoritesChanged();

            _playlistsRaw = playlists.ToList();
            ApplyPlaylistOrder();
            _playlistGeneration++;
            SelectedPlaylist = null;
            PlaylistTracks.Clear();
            IsPlaylistOpen = false;
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
            OnPropertyChanged(nameof(PlaylistTracksEmptyText));

            _yandexFavoritesSnapshot.Clear();
            _yandexFavoritesSnapshot.AddRange(Favorites);
            _yandexPlaylistsSnapshot.Clear();
            _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
            _yandexSnapshotReady = true;

            if (updateUi)
            {
                StatusText = $"Яндекс Музыка: {favorites.Count} треков, {playlists.Count} плейлистов.";
            }

            _loaded = true;
            if (_activeSection == "recommendations"
                && (!_recommendationsLoaded || Recommendations.Count == 0))
            {
                _ = LoadRecommendationsAsync();
            }
        }
        catch (Exception ex)
        {
            if (updateUi)
            {
                ErrorText = "Не удалось загрузить Яндекс Музыку: " + ex.Message;
                StatusText = string.Empty;
            }
        }
        finally
        {
            if (updateUi)
            {
                IsBusy = false;
                IsLibraryLoading = false;
            }

            _refreshing = false;
        }
    }

    private async Task LoadMoreYandexFavoritesAsync()
    {
        if (!IsYandexAuthorized
            || _yandexService is null
            || _favoritesLoading
            || !_favoritesHasMore)
        {
            return;
        }

        _favoritesLoading = true;
        try
        {
            var service = _yandexService;
            var generation = _serviceGeneration;
            var total = await service
                .GetLikedCountAsync(CancellationToken.None)
                .ConfigureAwait(true);
            if (total <= 0 && Favorites.Count > 0)
            {
                service.InvalidateLikesCache();
                total = await service
                    .GetLikedCountAsync(CancellationToken.None)
                    .ConfigureAwait(true);
            }
            if (total <= 0)
            {
                if (Favorites.Count > 0)
                {
                    StatusText = "Не удалось загрузить список любимых треков Яндекса.";
                }
                return;
            }
            var offset = _favoritesOffset;
            var page = await service
                .GetLikedTracksAsync(100, offset, CancellationToken.None)
                .ConfigureAwait(true);
            if (generation != _serviceGeneration
                || !IsYandexService
                || !ReferenceEquals(service, _yandexService)
                || !IsYandexAuthorized)
            {
                return;
            }
            if (page.Count == 0 && offset < total)
            {
                // Отдельный chunk мог не загрузиться — повторяем его один раз.
                await Task.Delay(250).ConfigureAwait(true);
                page = await service
                    .GetLikedTracksAsync(100, offset, CancellationToken.None)
                    .ConfigureAwait(true);
                if (generation != _serviceGeneration
                    || !IsYandexService
                    || !ReferenceEquals(service, _yandexService)
                    || !IsYandexAuthorized)
                {
                    return;
                }
            }

            foreach (var track in page)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                if (_favoritesSeen.Add(track.Key))
                {
                    Favorites.Add(track);
                    _favoritesCacheSeen.Add(track.Key);
                    _favoritesCache.Add(track);
                }
            }

            // offset Яндекса — индекс в списке лайков, поэтому двигаем его
            // на размер запрошенного куска, а не на число распарсенных треков.
            var consumed = Math.Max(1, Math.Min(100, Math.Max(0, total - offset)));
            _favoritesOffset = Math.Min(total, offset + consumed);
            _favoritesHasMore = _favoritesOffset < total;
            Player.SyncCurrentFlags(Favorites);
            SyncTrackRows();
            NotifyFavoritesChanged();
            StatusText = $"Яндекс Музыка: любимых треков {Favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)}.";
        }
        catch (Exception ex)
        {
            StatusText = "Не удалось догрузить треки: " + ex.Message;
        }
        finally
        {
            _favoritesLoading = false;
        }
    }

    private void OpenAuthLink()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AuthUrl)
            {
                UseShellExecute = true,
            });
            ErrorText = string.Empty;
            StatusText = "VK открыт в браузере. Войдите в нужный аккаунт и вставьте адрес страницы ниже.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось открыть браузер: " + ex.Message;
        }
    }

    private async Task SubmitAuthPasteAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Завершаю вход в VK…";
        try
        {
            var auth = await ResolveAuthInputAsync(AuthPaste);
            var token = auth.Token;
            var userId = auth.UserId;
            if (string.IsNullOrWhiteSpace(token))
            {
                ErrorText = auth.Error ?? "Не удалось получить access_token VK.";
                StatusText = string.Empty;
                return;
            }

            StatusText = "Проверяю доступ к музыке…";
            if (await TryUseTokenAsync(token, userId))
            {
                AuthPaste = string.Empty;
                _journal.Ok("VK Музыка: вход по токену выполнен.");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorText = "Вход в VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UseSavedVkSessionAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Вхожу с данными прошлой сессии…";
        try
        {
            var saved = VkTokenStore.Unprotect(_settings.VkOAuthProtected);
            var legacyToken = VkTokenStore.Unprotect(_settings.VkTokenProtected);
            var token = string.Empty;
            var userId = 0L;

            if (!string.IsNullOrWhiteSpace(saved))
            {
                var auth = await ResolveAuthInputAsync(saved);
                token = auth.Token;
                userId = auth.UserId;
            }

            if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(legacyToken))
            {
                token = legacyToken;
                userId = _settings.VkUserId;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                ClearSavedVkSession();
                ErrorText = "Сохранённая сессия повреждена или недоступна. Войдите через «Авторизация».";
                StatusText = string.Empty;
                return;
            }

            StatusText = "Проверяю доступ к музыке…";
            if (await TryUseTokenAsync(token, userId))
            {
                _journal.Ok("VK Музыка: вход с данными прошлой сессии выполнен.");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorText = "Вход по сохранённой сессии: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string BuildVkSessionLink(string token, long userId) =>
        "https://oauth.vk.com/blank.html#access_token=" + Uri.EscapeDataString(token)
        + "&user_id=" + userId;

    private void EnsureSavedVkSessionFromToken()
    {
        if (!string.IsNullOrWhiteSpace(_settings.VkOAuthProtected))
        {
            return;
        }

        var token = VkTokenStore.Unprotect(_settings.VkTokenProtected);
        if (string.IsNullOrWhiteSpace(token) || _settings.VkUserId <= 0)
        {
            return;
        }

        var protectedLink = VkTokenStore.Protect(
            BuildVkSessionLink(token, _settings.VkUserId));
        if (string.IsNullOrWhiteSpace(protectedLink))
        {
            return;
        }

        _settings.VkOAuthProtected = protectedLink;
        _settings.VkOAuthSavedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        Save();
    }

    private void ClearSavedVkSession()
    {
        if (string.IsNullOrEmpty(_settings.VkOAuthProtected)
            && string.IsNullOrEmpty(_settings.VkOAuthSavedAt)
            && string.IsNullOrEmpty(_settings.VkTokenProtected)
            && _settings.VkUserId <= 0)
        {
            return;
        }

        _settings.VkOAuthProtected = string.Empty;
        _settings.VkOAuthSavedAt = string.Empty;
        _settings.VkTokenProtected = string.Empty;
        _settings.VkUserId = 0;
        Save();
        OnPropertyChanged(nameof(HasSavedVkSession));
        OnPropertyChanged(nameof(SavedVkSessionText));
    }

    private async Task<(string Token, long UserId, string? Error)> ResolveAuthInputAsync(string input)
    {
        var text = Uri.UnescapeDataString(input.Trim());
        var codeMatch = Regex.Match(text, @"[?&#]code=([^&\s#]+)", RegexOptions.IgnoreCase);
        if (codeMatch.Success
            && !text.Contains("access_token=", StringComparison.OrdinalIgnoreCase))
        {
            var exchange = await VkMusicService.ExchangeCodeAsync(codeMatch.Groups[1].Value);
            return (exchange.Token ?? string.Empty, exchange.UserId,
                exchange.Success ? null : exchange.Error ?? "VK не принял код авторизации.");
        }

        var (token, userId) = ParseVkToken(text);
        return (token, userId, string.IsNullOrWhiteSpace(token)
            ? "Вставьте ссылку после входа в VK (с code=... или access_token=...) или сам токен."
            : null);
    }

    private async Task<bool> TryUseTokenAsync(string token, long userId)
    {
        var probe = await VkMusicService.ProbeAudioAsync(token);
        if (probe.Client is null)
        {
            ErrorText = "Вход выполнен, но VK не дал этому токену доступ к музыке. "
                        + "Нажмите «Авторизоваться» ещё раз и подтвердите вход. "
                        + "Ответ VK: " + (probe.Error ?? "нет доступа к audio.*");
            StatusText = string.Empty;
            return false;
        }

        _clientKind = probe.Client.Value;
        if (userId <= 0)
        {
            var probeService = new VkMusicService(token, _clientKind);
            var me = await probeService.GetUserInfoAsync(0).ConfigureAwait(true);
            userId = me?.Id ?? 0;
        }

        if (userId <= 0)
        {
            ErrorText = "Токен принят, но VK не вернул пользователя. Скопируйте полную ссылку из адресной строки.";
            StatusText = string.Empty;
            return false;
        }

        var protectedToken = VkTokenStore.Protect(token);
        var tokenPersisted = !string.IsNullOrWhiteSpace(protectedToken);
        if (!tokenPersisted)
        {
            _journal.Warn(
                "VK: Windows не смог защитить токен для сохранения. "
                + "Вход будет действовать только до перезапуска.");
        }

        _settings.VkClient = _clientKind == VkClientKind.Kate ? "kate" : "android";
        var userChanged = _settings.VkUserId > 0 && _settings.VkUserId != userId;
        if (userChanged)
        {
            // Не восстанавливаем трек предыдущего аккаунта.
            _settings.ResumeTrackJson = string.Empty;
            _settings.ResumePositionSeconds = 0;
            ClearFavoriteOverlays();
        }

        _settings.VkTokenProtected = protectedToken ?? string.Empty;
        _settings.VkUserId = userId;
        _settings.VkUserName = string.Empty;
        var savedLink = VkTokenStore.Protect(BuildVkSessionLink(token, userId));
        if (!string.IsNullOrWhiteSpace(savedLink))
        {
            _settings.VkOAuthProtected = savedLink;
            _settings.VkOAuthSavedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        }

        _userName = string.Empty;
        Save();
        OnPropertyChanged(nameof(HasSavedVkSession));
        OnPropertyChanged(nameof(SavedVkSessionText));

        _user = null;
        _vkUserCache = null;
        _vkSnapshotReady = false;
        _vkFavoritesSnapshot.Clear();
        _vkPlaylistsSnapshot.Clear();
        IsLibraryLoading = true;
        _friendsLoaded = false;
        _friendsLoading = false;
        _favoritesGeneration++;
        _playlistGeneration++;
        _favoritesHasMore = true;
        _playlistHasMore = true;
        _favoritesSeen.Clear();
        _playlistSeen.Clear();
        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        _favoritesCacheLoaded = false;
        _favoritesCacheTask = null;
        Favorites.Clear();
        Playlists.Clear();
        SearchResults.Clear();
        MixTracks.Clear();
        Recommendations.Clear();
        _recommendationsLoaded = false;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        PlaylistTracks.Clear();
        Friends.Clear();
        ResetFriendData();
        SelectedPlaylist = null;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        IsPlaylistOpen = false;
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        if (!userChanged)
        {
            SavePlaybackState();
        }

        Player.Stop();
        _resumeAttempted = false;
        _loginTimer.Stop();
        HasLoginBlock = false;
        LoginBlockedText = string.Empty;
        _service = new VkMusicService(token, _clientKind);
        _serviceGeneration++;
        IsAuthorized = true;
        if (Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState();
        }

        _loaded = false;
        ErrorText = string.Empty;
        StatusText = "Вход выполнен. Загружаю музыку…";
        return true;
    }

    private static (string Token, long UserId) ParseVkToken(string input)
    {
        var text = input.Trim();

        var errorMatch = Regex.Match(
            text,
            @"[?&#]error=([^&\s#]+)",
            RegexOptions.IgnoreCase);
        if (errorMatch.Success)
        {
            return (string.Empty, 0);
        }

        var tokenMatch = Regex.Match(text, @"access_token=([^&\s#]+)", RegexOptions.IgnoreCase);
        var idMatch = Regex.Match(text, @"user_id=(\d+)", RegexOptions.IgnoreCase);
        if (tokenMatch.Success)
        {
            var token = tokenMatch.Groups[1].Value;
            var userId = idMatch.Success && long.TryParse(idMatch.Groups[1].Value, out var id) ? id : 0;
            return (token, userId);
        }

        // Разрешаем вставить просто токен, но только если он похож на токен VK.
        return Regex.IsMatch(text, "^[A-Za-z0-9._-]{30,}$")
            ? (text, 0)
            : (string.Empty, 0);
    }

    private static bool LooksLikeFloodControl(string error) =>
        error.Contains("ограничил", StringComparison.OrdinalIgnoreCase)
        || error.Contains("flood", StringComparison.OrdinalIgnoreCase)
        || error.Contains("bruteforce", StringComparison.OrdinalIgnoreCase)
        || error.Contains("попыт", StringComparison.OrdinalIgnoreCase);

    private void StartLoginCooldown(TimeSpan duration)
    {
        _loginBlockedUntil = DateTime.Now + duration;
        HasLoginBlock = true;
        UpdateLoginCooldown();
        _loginTimer.Start();
    }

    private void UpdateLoginCooldown()
    {
        var left = _loginBlockedUntil - DateTime.Now;
        if (left <= TimeSpan.Zero)
        {
            _loginTimer.Stop();
            HasLoginBlock = false;
            LoginBlockedText = string.Empty;
            return;
        }

        LoginBlockedText = $"Повторить можно через {left:mm\\:ss}";
    }

    private static string NormalizeLogin(string value)
    {
        var text = value.Trim();
        if (text.Length == 0 || text.Contains('@'))
        {
            return text;
        }

        var digits = new string(text.Where(char.IsDigit).ToArray());
        if (digits.Length == 10)
        {
            return "+7" + digits;
        }

        if (digits.Length == 11 && digits[0] == '8')
        {
            return "+7" + digits[1..];
        }

        if (digits.Length == 11 && digits[0] == '7')
        {
            return "+" + digits;
        }

        return text;
    }

    private async Task<string?> HandleChallengeAsync(VkChallenge challenge, CancellationToken cancellationToken)
    {
        byte[]? image = null;
        if (!string.IsNullOrWhiteSpace(challenge.ImageUrl))
        {
            image = await new VkMusicService(string.Empty)
                .DownloadCaptchaAsync(challenge.ImageUrl!, cancellationToken)
                .ConfigureAwait(false);
        }

        var app = Application.Current;
        if (app?.Dispatcher is null)
        {
            return null;
        }

        return await app.Dispatcher.InvokeAsync(() =>
        {
            var window = new VkChallengeWindow(challenge.Message, image)
            {
                Owner = app.MainWindow,
            };
            return window.ShowDialog() == true ? window.Value : null;
        });
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadFavoritesPageAsync(long userId)
    {
        var generation = ++_favoritesGeneration;
        _favoritesOffset = 0;
        _favoritesSeen.Clear();
        _favoritesHasMore = true;
        var page = await _service.GetFavoritesAsync(userId, 100, 0).ConfigureAwait(true);
        if (!IsAuthorized || generation != _favoritesGeneration)
        {
            return Array.Empty<VkAudioTrack>();
        }

        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        var loaded = 0;
        foreach (var track in page)
        {
            if (IsRecentlyUnfavorited(track.Key))
            {
                continue;
            }

            loaded++;
            _favoritesSeen.Add(track.Key);
            AddToFavoritesCache(track);
        }

        _favoritesCacheLoaded = page.Count < 100;
        _favoritesCacheTask = null;
        _favoritesOffset = loaded;
        _favoritesHasMore = page.Count >= 100;
        if (!_favoritesCacheLoaded)
        {
            _ = EnsureFavoritesCacheAsync();
        }

        return page;
    }

    private void AddToFavoritesCache(VkAudioTrack track)
    {
        if (IsRecentlyUnfavorited(track.Key))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(track.Key) && _favoritesCacheSeen.Add(track.Key))
        {
            _favoritesCache.Add(track);
        }
    }

    private void RemoveFromFavoritesCache(string key)
    {
        if (!_favoritesCacheSeen.Remove(key))
        {
            return;
        }

        _favoritesCache.RemoveAll(track =>
            StringComparer.OrdinalIgnoreCase.Equals(track.Key, key));
    }

    private void SyncCurrentTrackHighlight(bool clear = false)
    {
        var key = clear ? null : Player.Current?.Key;

        void Apply(IEnumerable<VkAudioTrack> tracks)
        {
            foreach (var track in tracks)
            {
                track.IsCurrent = key is not null
                                  && string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase);
            }
        }

        Apply(Favorites);
        Apply(TrackRows.Select(row => row.Track));
        Apply(SearchResults);
        Apply(PlaylistTracks);
        Apply(MixTracks);
        Apply(FriendFavorites);
        Apply(FriendPlaylistTracks);
        Apply(Top100);
        Apply(ArtistTracks);
        Apply(Player.Queue);
        Apply(_favoritesCache);
        if (SelectedRecommendation is { } recommendation)
        {
            Apply(recommendation.Tracks);
        }
    }

    private void SyncTrackRows()
    {
        if (IsFavoriteSearchActive)
        {
            return;
        }

        var desired = new List<VkAudioTrack>();
        var desiredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in Favorites)
        {
            if (desiredKeys.Add(track.Key))
            {
                desired.Add(track);
            }
        }

        for (var index = TrackRows.Count - 1; index >= 0; index--)
        {
            if (!desiredKeys.Contains(TrackRows[index].Track.Key))
            {
                TrackRows.RemoveAt(index);
            }
        }

        for (var index = 0; index < desired.Count; index++)
        {
            if (index < TrackRows.Count
                && string.Equals(
                    TrackRows[index].Track.Key,
                    desired[index].Key,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var existing = -1;
            for (var search = index + 1; search < TrackRows.Count; search++)
            {
                if (string.Equals(
                        TrackRows[search].Track.Key,
                        desired[index].Key,
                        StringComparison.OrdinalIgnoreCase))
                {
                    existing = search;
                    break;
                }
            }

            if (existing >= 0)
            {
                TrackRows.Move(existing, index);
            }
            else
            {
                TrackRows.Insert(index, new MusicTrackRow(desired[index], "Любимые"));
            }
        }

        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        SyncCurrentTrackHighlight();
    }

    private void NotifyFavoritesChanged()
    {
        UpdateProtectedCacheKeys();
        FavoritesView.Refresh();
        Player.NotifyFavoritesChanged();
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasVisibleFavorites));
        OnPropertyChanged(nameof(FavoritesEmptyText));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(HasMixTracks));
    }

    public bool IsTrackFavorite(VkAudioTrack? track)
    {
        if (track is null)
        {
            return false;
        }

        if (IsRecentlyUnfavorited(track.Key))
        {
            return false;
        }

        if (Favorites.Any(item =>
                string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (_favoritesCacheSeen.Contains(track.Key))
        {
            return true;
        }

        lock (_recentFavorites)
        {
            if (_recentFavorites.ContainsKey(track.Key))
            {
                return true;
            }
        }

        var snapshot = IsYandexTrack(track) ? _yandexFavoritesSnapshot : _vkFavoritesSnapshot;
        return snapshot.Any(item =>
            string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
    }

    private void RememberRecentFavorite(VkAudioTrack track, bool liked)
    {
        if (string.IsNullOrWhiteSpace(track.Key))
        {
            return;
        }

        lock (_recentFavorites)
        {
            if (liked)
            {
                _recentFavorites[track.Key] = (track, DateTime.UtcNow);
            }
            else
            {
                _recentFavorites.Remove(track.Key);
            }
        }
    }

    private void ForgetRecentFavorite(string key)
    {
        lock (_recentFavorites)
        {
            _recentFavorites.Remove(key);
        }
    }

    private void ClearFavoriteOverlays()
    {
        lock (_recentFavorites)
        {
            _recentFavorites.Clear();
        }

        lock (_recentUnfavorites)
        {
            _recentUnfavorites.Clear();
        }
    }

    private void RememberRecentUnfavorite(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_recentUnfavorites)
        {
            var now = DateTime.UtcNow;
            foreach (var stale in _recentUnfavorites.Keys.ToList())
            {
                if (now - _recentUnfavorites[stale] > RecentUnfavoriteLifetime)
                {
                    _recentUnfavorites.Remove(stale);
                }
            }

            _recentUnfavorites[key] = now;
        }
    }

    private void ForgetRecentUnfavorite(string key)
    {
        lock (_recentUnfavorites)
        {
            _recentUnfavorites.Remove(key);
        }
    }

    private bool IsRecentlyUnfavorited(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_recentUnfavorites)
        {
            if (!_recentUnfavorites.TryGetValue(key, out var at))
            {
                return false;
            }

            if (DateTime.UtcNow - at <= RecentUnfavoriteLifetime)
            {
                return true;
            }

            _recentUnfavorites.Remove(key);
            return false;
        }
    }

    private List<VkAudioTrack> FilterRecentlyUnfavorited(IEnumerable<VkAudioTrack> tracks) =>
        tracks.Where(track => !IsRecentlyUnfavorited(track.Key)).ToList();

    private void MergeRecentFavorites(bool yandexService)
    {
        List<VkAudioTrack> tracks;
        lock (_recentFavorites)
        {
            var now = DateTime.UtcNow;
            foreach (var key in _recentFavorites.Keys.ToList())
            {
                if (now - _recentFavorites[key].At > RecentFavoriteLifetime)
                {
                    _recentFavorites.Remove(key);
                }
            }

            tracks = _recentFavorites.Values
                .Where(item => IsYandexTrack(item.Track) == yandexService)
                .OrderBy(item => item.At)
                .Select(item => item.Track)
                .ToList();
        }

        foreach (var track in tracks)
        {
            if (IsRecentlyUnfavorited(track.Key))
            {
                continue;
            }

            _favoritesSeen.Add(track.Key);
            AddToFavoritesCache(track);
            if (Favorites.All(item =>
                    !string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
            {
                Favorites.Insert(0, track);
            }
        }
    }

    private bool LoadProtectedCacheKeys(AppSettings settings)
    {
        if (settings.Extra.TryGetValue("favorite_cache_keys", out var value)
            && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && item.GetString() is { Length: > 0 } key)
                {
                    _knownProtectedCacheKeys.Add(key);
                }
            }
        }

        VkMusicService.SetProtectedPlaybackKeys(_knownProtectedCacheKeys);
        VkMusicService.SetProtectedKeysReady(_knownProtectedCacheKeys.Count > 0);
        return _knownProtectedCacheKeys.Count > 0;
    }

    private void UpdateProtectedCacheKeys()
    {
        AddProtectedKeys(_knownProtectedCacheKeys, Favorites);
        AddProtectedKeys(_knownProtectedCacheKeys, _favoritesCache);
        AddProtectedKeys(_knownProtectedCacheKeys, _vkFavoritesSnapshot);
        AddProtectedKeys(_knownProtectedCacheKeys, _yandexFavoritesSnapshot);
        AddProtectedKeys(_knownProtectedCacheKeys, DownloadedTracks);
        VkMusicService.SetProtectedPlaybackKeys(_knownProtectedCacheKeys);
        VkMusicService.SetProtectedKeysReady(true);

        if (_lastProtectedCacheKeys is not null
            && _lastProtectedCacheKeys.SetEquals(_knownProtectedCacheKeys))
        {
            return;
        }

        _lastProtectedCacheKeys = new HashSet<string>(
            _knownProtectedCacheKeys,
            StringComparer.OrdinalIgnoreCase);
        // Пустой набор тоже сохраняем, иначе старые ключи воскреснут после перезапуска.
        _settings.Extra["favorite_cache_keys"] =
            JsonSerializer.SerializeToElement(_knownProtectedCacheKeys.ToArray());
        Save();
    }

    private static void AddProtectedKeys(
        ISet<string> keys,
        IEnumerable<VkAudioTrack> tracks)
    {
        foreach (var track in tracks)
        {
            if (!string.IsNullOrWhiteSpace(track.Key))
            {
                keys.Add(track.Key);
            }

            keys.Add($"{track.OwnerId}_{track.Id}");
        }
    }

    private void RemoveFromProtectedCacheKeys(VkAudioTrack track)
    {
        var keys = new[]
        {
            track.Key,
            $"{track.OwnerId}_{track.Id}",
        };
        foreach (var key in keys.Where(key => !string.IsNullOrWhiteSpace(key)))
        {
            _knownProtectedCacheKeys.Remove(key);
        }

        RemoveFromSnapshot(_vkFavoritesSnapshot, track.Key);
        RemoveFromSnapshot(_yandexFavoritesSnapshot, track.Key);
    }

    private static void RemoveFromSnapshot(
        List<VkAudioTrack> snapshot,
        string key)
    {
        var index = snapshot.FindIndex(item => string.Equals(
            item.Key,
            key,
            StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            snapshot.RemoveAt(index);
        }
    }

    private Task EnsureFavoritesCacheAsync()
    {
        if (_favoritesCacheLoaded)
        {
            return Task.CompletedTask;
        }

        return _favoritesCacheTask ??= LoadRemainingFavoritesCacheAsync();
    }

    private async Task LoadRemainingFavoritesCacheAsync()
    {
        var generation = _favoritesGeneration;
        var service = _service;
        var userId = _settings.VkUserId;
        try
        {
            var offset = _favoritesCache.Count;
            var pages = 0;
            while (IsAuthorized
                   && generation == _favoritesGeneration
                   && userId > 0
                   && pages++ < 300)
            {
                var page = await service
                    .GetFavoritesAsync(userId, 100, offset)
                    .ConfigureAwait(true);
                if (!IsAuthorized || generation != _favoritesGeneration)
                {
                    return;
                }

                if (page.Count == 0)
                {
                    _favoritesCacheLoaded = true;
                    _favoritesHasMore = false;
                    UpdateProtectedCacheKeys();
                    return;
                }

                var before = _favoritesCacheSeen.Count;
                foreach (var track in page)
                {
                    AddToFavoritesCache(track);
                }

                // Догруженные страницы тоже должны попасть под защиту
                // автоочистки, иначе любимые после 100-го трека теряются.
                UpdateProtectedCacheKeys();
                offset += page.Count;
                if (_favoritesCacheSeen.Count == before)
                {
                    // Сервер вернул уже известную страницу — не зацикливаемся.
                    return;
                }

                // Небольшая пауза, чтобы не получить flood control VK.
                await Task.Delay(200).ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // Поиск всё равно сможет работать по уже загруженной части.
        }
        finally
        {
            if (generation == _favoritesGeneration)
            {
                _favoritesCacheTask = null;
            }
        }
    }

    public async Task LoadMoreFavoritesAsync()
    {
        if (IsYandexService)
        {
            await LoadMoreYandexFavoritesAsync();
            return;
        }

        if (!IsAuthorized || _favoritesLoading || !_favoritesHasMore || _refreshing
            || IsFavoritesPagingCoolingDown)
        {
            return;
        }

        _favoritesLoading = true;
        _favoritesPageCooldownUntil = DateTime.UtcNow.AddMilliseconds(350);
        var generation = _favoritesGeneration;
        try
        {
            // Если фоновая загрузка уже принесла следующие страницы —
            // показываем их без сетевого запроса.
            var cached = _favoritesCache
                .Where(track => !_favoritesSeen.Contains(track.Key))
                .Take(100)
                .ToList();
            if (cached.Count > 0)
            {
                var cachedAdded = 0;
                foreach (var track in cached)
                {
                    if (_favoritesSeen.Add(track.Key))
                    {
                        Favorites.Add(track);
                        cachedAdded++;
                    }
                }

                _favoritesOffset = Math.Max(_favoritesOffset, Favorites.Count);
                _favoritesHasMore = _favoritesCache.Any(track => !_favoritesSeen.Contains(track.Key))
                                    || !_favoritesCacheLoaded;
                Player.SyncCurrentFlags(Favorites);
                SyncTrackRows();
                NotifyFavoritesChanged();
                StatusText = $"Любимых треков: {Favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)} · плейлистов: {Playlists.Count}.";
                if (cachedAdded > 0 || _favoritesHasMore)
                {
                    return;
                }
            }

            if (_favoritesCacheLoaded)
            {
                _favoritesHasMore = false;
                return;
            }

            var page = await _service
                .GetFavoritesAsync(_settings.VkUserId, 100, _favoritesOffset)
                .ConfigureAwait(true);
            if (!IsAuthorized || generation != _favoritesGeneration)
            {
                return;
            }

            if (page.Count == 0)
            {
                _favoritesHasMore = false;
                return;
            }

            var loaded = 0;
            foreach (var track in page)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                loaded++;
                AddToFavoritesCache(track);
                if (_favoritesSeen.Add(track.Key))
                {
                    Favorites.Add(track);
                }
            }

            _favoritesOffset += loaded;
            _favoritesHasMore = page.Count >= 100;

            Player.SyncCurrentFlags(Favorites);
            SyncTrackRows();
            NotifyFavoritesChanged();
            StatusText = $"Любимых треков: {Favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)} · плейлистов: {Playlists.Count}.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось догрузить любимые треки: " + ex.Message;
        }
        finally
        {
            _favoritesLoading = false;
        }
    }

    private async Task LoadTop100Async()
    {
        if (_top100Loading || _top100Loaded
            || !IsYandexService || _yandexService is null)
        {
            return;
        }

        var generation = _serviceGeneration;
        _top100Loading = true;
        OnPropertyChanged(nameof(IsTop100Loading));
        OnPropertyChanged(nameof(ShowTop100Empty));
        try
        {
            var tracks = await _yandexService.GetChartAsync().ConfigureAwait(false);
            await RunOnUiThreadAsync(() =>
            {
                if (generation != _serviceGeneration)
                {
                    return;
                }

                Replace(Top100, tracks);
                Player.SyncCurrentFlags(Top100);
                // Если чарт не пришёл, не помечаем раздел загруженным:
                // повторный клик по «Топ-100» попробует снова.
                _top100Loaded = tracks.Count > 0;
                OnPropertyChanged(nameof(HasTop100));
                OnPropertyChanged(nameof(ShowTop100Empty));
                if (tracks.Count == 0)
                {
                    _journal.Warn("Топ-100: Яндекс вернул пустой чарт.");
                    StatusText = "Чарт временно недоступен. Нажмите «Топ-100» ещё раз.";
                }
            });
        }
        catch (Exception ex)
        {
            _journal.Warn("Топ-100: " + ex.Message);
            await RunOnUiThreadAsync(() =>
            {
                if (generation != _serviceGeneration)
                {
                    return;
                }

                _top100Loaded = false;
                OnPropertyChanged(nameof(HasTop100));
                OnPropertyChanged(nameof(ShowTop100Empty));
                StatusText = "Чарт временно недоступен. Нажмите «Топ-100» ещё раз.";
            });
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                _top100Loading = false;
                OnPropertyChanged(nameof(IsTop100Loading));
                OnPropertyChanged(nameof(ShowTop100Empty));
            });
        }
    }

    public bool HasTop100 => Top100.Count > 0;
    public bool IsTop100Loading => _top100Loading;
    public bool ShowTop100Empty => !_top100Loading && Top100.Count == 0;

    private static Task RunOnUiThreadAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return Task.CompletedTask;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action).Task;
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadPlaylistPageAsync(VkPlaylist playlist)
    {
        if (IsYandexService && _yandexService is not null)
        {
            var all = await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
            _playlistOffset = all.Count;
            _playlistHasMore = false;
            foreach (var track in all)
            {
                _playlistSeen.Add(track.Key);
            }

            SetPlaylistPreviewFromTracks(playlist, all);
            return all;
        }

        var generation = ++_playlistGeneration;
        _playlistOffset = 0;
        _playlistSeen.Clear();
        _playlistHasMore = true;
        var page = await _service.GetPlaylistTracksAsync(playlist, 100, 0).ConfigureAwait(true);
        if (!IsAuthorized || generation != _playlistGeneration)
        {
            return Array.Empty<VkAudioTrack>();
        }

        foreach (var track in page)
        {
            _playlistSeen.Add(track.Key);
        }

        _playlistOffset = page.Count;
        _playlistHasMore = page.Count >= 100;
        SetPlaylistPreviewFromTracks(playlist, page);
        return page;
    }

    private async Task PopulatePlaylistPreviewsAsync()
    {
        if (_previewsLoading)
        {
            return;
        }

        _previewsLoading = true;
        var generation = _serviceGeneration;
        var yandex = IsYandexService;
        try
        {
            foreach (var playlist in _playlistsRaw
                         .Where(item => item.Count >= 4 && item.PreviewCoverUrls.Count < 4)
                         .Take(60)
                         .ToList())
            {
                if (generation != _serviceGeneration)
                {
                    break;
                }

                if (playlist.Count < 4)
                {
                    continue;
                }

                try
                {
                    IReadOnlyList<VkAudioTrack> tracks = yandex
                        && _yandexService is not null
                        ? await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true)
                        : await _service.GetPlaylistTracksAsync(playlist, 100, 0).ConfigureAwait(true);
                    if (generation != _serviceGeneration)
                    {
                        break;
                    }

                    SetPlaylistPreviewFromTracks(playlist, tracks);
                }
                catch (Exception)
                {
                    // Один плейлист не должен ломать остальные превью.
                }

                await Task.Delay(80).ConfigureAwait(true);
            }
        }
        finally
        {
            _previewsLoading = false;
        }
    }

    private void SetPlaylistPreviewFromTracks(VkPlaylist playlist, IEnumerable<VkAudioTrack> tracks)
    {
        var urls = tracks
            .Select(track => track.ThumbUrl)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => url!)
            .TakeLast(4)
            .ToList();
        if (urls.Count == 0)
        {
            return;
        }

        playlist.SetPreviewCovers(urls);
        _settings.Extra["playlist_preview_" + playlist.OwnerId + "_" + playlist.Id] =
            JsonSerializer.SerializeToElement(playlist.PreviewCoverUrls.ToList());
        Save();
    }

    public async Task LoadMorePlaylistTracksAsync()
    {
        if (!IsAuthorized || _playlistLoading || !_playlistHasMore
            || SelectedPlaylist is not { } playlist)
        {
            return;
        }

        _playlistLoading = true;
        var generation = _playlistGeneration;
        try
        {
            var page = await _service
                .GetPlaylistTracksAsync(playlist, 100, _playlistOffset)
                .ConfigureAwait(true);
            if (!IsAuthorized
                || generation != _playlistGeneration
                || SelectedPlaylist?.Id != playlist.Id)
            {
                return;
            }

            if (page.Count == 0)
            {
                _playlistHasMore = false;
                return;
            }

            foreach (var track in page)
            {
                if (_playlistSeen.Add(track.Key))
                {
                    PlaylistTracks.Add(track);
                }
            }

            _playlistOffset += page.Count;
            _playlistHasMore = page.Count >= 100;

            Player.SyncCurrentFlags(PlaylistTracks);
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
            OnPropertyChanged(nameof(PlaylistTracksEmptyText));
            StatusText = $"Треков в плейлисте: {PlaylistTracks.Count}.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось догрузить плейлист: " + ex.Message;
        }
        finally
        {
            _playlistLoading = false;
        }
    }

    private async Task RefreshAsync()
    {
        if (IsYandexService)
        {
            await RefreshYandexAsync();
            if (_activeSection == "top100" && !_top100Loading)
            {
                _top100Loaded = false;
                await LoadTop100Async();
            }

            return;
        }

        if (!IsAuthorized || _refreshing)
        {
            return;
        }

        var refreshGeneration = _serviceGeneration;
        _refreshing = true;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю музыку из VK…";
        if (!_vkSnapshotReady)
        {
            IsLibraryLoading = true;
        }

        try
        {
            var userId = _settings.VkUserId;
            if (_vkUserCache is null || string.IsNullOrWhiteSpace(_vkUserCache.Photo200))
            {
                var vkUser = await _service.GetUserInfoAsync(userId);
                if (vkUser is not null)
                {
                    _vkUserCache = vkUser;
                    if (IsVkService)
                    {
                        User = vkUser;
                        _userName = vkUser.DisplayName;
                        OnPropertyChanged(nameof(UserDisplayName));
                        OnPropertyChanged(nameof(UserInitial));
                        OnPropertyChanged(nameof(UserPhoto));
                    }

                    if (userId <= 0)
                    {
                        userId = vkUser.Id;
                        _settings.VkUserId = userId;
                    }

                    _settings.VkUserName = vkUser.DisplayName;
                    Save();
                }
            }

            if (userId <= 0)
            {
                throw new InvalidOperationException("VK не вернул идентификатор пользователя.");
            }

            var favoritesTask = LoadFavoritesPageAsync(userId);
            var playlistsTask = _service.GetPlaylistsAsync(userId);
            await Task.WhenAll(favoritesTask, playlistsTask).ConfigureAwait(true);
            var favorites = await favoritesTask.ConfigureAwait(true);
            var playlists = await playlistsTask.ConfigureAwait(true);
            if (refreshGeneration != _serviceGeneration || !IsVkService)
            {
                return;
            }

            var userFirst = _vkUserCache?.FirstName;
            var userLast = _vkUserCache?.LastName;
            foreach (var playlist in playlists)
            {
                playlist.IsOwn = IsOwnPlaylist(playlist, userId, userFirst, userLast);
            }

            favorites = FilterRecentlyUnfavorited(favorites);
            Replace(Favorites, favorites);
            MergeRecentFavorites(false);
            Player.SyncCurrentFlags(Favorites);
            TrackRows.Clear();
            SyncTrackRows();
            NotifyFavoritesChanged();

            _playlistsRaw = playlists.ToList();
            ApplyPlaylistOrder();
            _vkFavoritesSnapshot.Clear();
            _vkFavoritesSnapshot.AddRange(Favorites);
            _vkPlaylistsSnapshot.Clear();
            _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
            _vkSnapshotReady = true;
            StatusText = favorites.Count == 0 && playlists.Count == 0
                ? "В VK пока нет любимых треков и плейлистов."
                : $"Любимых треков: {favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)} · плейлистов: {playlists.Count}.";
            if (_activeSection == "recommendations"
                && (!_recommendationsLoaded || Recommendations.Count == 0))
            {
                _ = LoadRecommendationsAsync();
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Загрузка отменена.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить музыку: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            if (string.IsNullOrEmpty(ErrorText))
            {
                _loaded = true;
            }

            IsBusy = false;
            _refreshing = false;
            IsLibraryLoading = false;
        }
    }

    private async Task SearchVkAsync(string query)
    {
        var generation = ++_searchGeneration;
        if (SelectedService == MusicServiceKind.YandexMusic)
        {
            await SearchYandexAsync(query, generation);
            return;
        }

        if (!IsAuthorized || !IsFavoriteSearchActive || query.Length == 0)
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
            }

            return;
        }

        IsSearchingTracks = true;
        IReadOnlyList<VkAudioTrack> favorites = Array.Empty<VkAudioTrack>();
        try
        {
            var seed = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
                .Where(track => MatchesQuery(track, query))
                .ToList();
            if (seed.Count > 0)
            {
                RebuildSearchRows(seed, null);
            }

            await EnsureFavoritesCacheAsync().ConfigureAwait(true);
            if (generation != _searchGeneration
                || !IsFavoriteSearchActive
                || !string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            favorites = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
                .Where(track => MatchesQuery(track, query))
                .ToList();
            RebuildSearchRows(favorites, null);

            if (TryParseTrackLink(query, out var linkOwnerId, out var linkAudioId))
            {
                var exact = await _service
                    .GetTrackByIdAsync(linkOwnerId, linkAudioId)
                    .ConfigureAwait(true);
                if (generation != _searchGeneration || !IsFavoriteSearchActive)
                {
                    return;
                }

                var exactRows = exact is null
                    ? Array.Empty<VkAudioTrack>()
                    : new[] { exact };
                var exactFavoriteKeys = new HashSet<string>(
                    favorites.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var exactExternal = exactRows
                    .Where(track => !exactFavoriteKeys.Contains(track.Key))
                    .ToList();
                Replace(SearchResults, exactRows);
                RebuildSearchRows(favorites, exactExternal);
                Player.SyncCurrentFlags(SearchRows.Select(row => row.Track));
                return;
            }

            var items = await _service.SearchAsync(query).ConfigureAwait(true);
            if (generation != _searchGeneration
                || !IsFavoriteSearchActive
                || !string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var favoriteKeys = new HashSet<string>(
                favorites.Select(track => track.Key),
                StringComparer.OrdinalIgnoreCase);
            var external = items
                .Where(track => !favoriteKeys.Contains(track.Key))
                .ToList();
            Replace(SearchResults, items);
            RebuildSearchRows(favorites, external);
            Player.SyncCurrentFlags(SearchRows.Select(row => row.Track));
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK больше не отдаёт токен. Войдите заново."
                : "Токен VK истёк. Войдите заново.");
        }
        catch (Exception)
        {
            if (generation == _searchGeneration)
            {
                RebuildSearchRows(favorites, Array.Empty<VkAudioTrack>());
            }
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
                OnPropertyChanged(nameof(SearchEmptyText));
                OnPropertyChanged(nameof(ShowSearchEmpty));
            }
        }
    }

    private async Task SearchYandexAsync(string query, int generation)
    {
        if (!IsFavoriteSearchActive || query.Length == 0)
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
            }

            return;
        }

        IsSearchingTracks = true;
        ErrorText = string.Empty;
        var favorites = Favorites.Where(track => MatchesQuery(track, query)).ToList();
        RebuildSearchRows(favorites, null);
        try
        {
            if (_yandexService is null)
            {
                return;
            }

            var items = await _yandexService.SearchAsync(query).ConfigureAwait(true);
            if (generation != _searchGeneration
                || !IsFavoriteSearchActive
                || !string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var favoriteKeys = new HashSet<string>(
                favorites.Select(track => track.Key),
                StringComparer.OrdinalIgnoreCase);
            var external = items
                .Where(track => !favoriteKeys.Contains(track.Key))
                .ToList();
            Replace(SearchResults, items);
            RebuildSearchRows(favorites, external);
            Player.SyncCurrentFlags(SearchRows.Select(row => row.Track));
        }
        catch (Exception ex)
        {
            if (generation == _searchGeneration
                && IsFavoriteSearchActive
                && string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                ErrorText = "Поиск в Яндекс Музыке: " + ex.Message;
                RebuildSearchRows(favorites, Array.Empty<VkAudioTrack>());
            }
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
                OnPropertyChanged(nameof(SearchEmptyText));
                OnPropertyChanged(nameof(ShowSearchEmpty));
            }
        }
    }

    private static bool TryParseTrackLink(string input, out long ownerId, out long audioId)
    {
        ownerId = 0;
        audioId = 0;
        var match = Regex.Match(
            input,
            @"(?:audio|audios)[-_]?(-?\d+)_(\d+)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        return long.TryParse(match.Groups[1].Value, out ownerId)
               && long.TryParse(match.Groups[2].Value, out audioId);
    }

    private static bool MatchesQuery(VkAudioTrack track, string query)
    {
        var haystack = (track.DisplayArtist + " " + track.DisplayTitle
                        + " " + (track.AlbumTitle ?? string.Empty)).Trim();
        if (haystack.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var tokens = query.Split(
            QuerySeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length <= 1)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SuggestionMatches(VkAudioTrack track, string query) =>
        SuggestionTextMatches(track.DisplayArtist + " " + track.DisplayTitle, query);

    private static bool SuggestionTextMatches(string haystack, string query)
    {
        haystack = haystack.Trim();
        if (query.Length <= 2)
        {
            var words = haystack.Split(
                QuerySeparators,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return words.Any(word =>
                word.StartsWith(query, StringComparison.OrdinalIgnoreCase));
        }

        if (haystack.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var tokens = query.Split(
            QuerySeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length <= 1)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void RefreshSearchRowsAfterFavoriteChange()
    {
        if (!IsFavoriteSearchActive)
        {
            return;
        }

        _suggestionsDirty = false;
        var query = LibraryFilter.Trim();
        var favorites = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
            .Where(track => MatchesQuery(track, query))
            .ToList();
        var favoriteKeys = new HashSet<string>(
            favorites.Select(track => track.Key),
            StringComparer.OrdinalIgnoreCase);
        var external = SearchResults
            .Where(track => !favoriteKeys.Contains(track.Key))
            .ToList();
        RebuildSearchRows(favorites, external);
    }

    private void RebuildSearchRows(
        IReadOnlyList<VkAudioTrack> favorites,
        IReadOnlyList<VkAudioTrack>? external)
    {
        SearchRows.Clear();
        foreach (var track in favorites)
        {
            SearchRows.Add(new MusicTrackRow(track, "Любимые"));
        }

        if (external is not null)
        {
            foreach (var track in external)
            {
                SearchRows.Add(new MusicTrackRow(track, "Все треки"));
            }
        }

        SearchRowsView.Refresh();
        OnPropertyChanged(nameof(HasSearchRows));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchEmptyText));
        UpdateSearchSuggestions(favorites, external);
    }

    private void UpdateSearchSuggestions(
        IReadOnlyList<VkAudioTrack> favorites,
        IReadOnlyList<VkAudioTrack>? external)
    {
        var query = LibraryFilter.Trim();
        if (query.Length < 1 || !IsFavoriteSearchActive || !_isPageActive)
        {
            ClearSearchSuggestions();
            return;
        }

        if (string.Equals(_suggestionSuppressedFor, query, StringComparison.OrdinalIgnoreCase))
        {
            // Держим подавление до тех пор, пока пользователь не изменит запрос:
            // поиск перестраивает строки несколько раз, и попап не должен
            // открываться заново после выбора подсказки.
            _searchSuggestions.Clear();
            IsSearchSuggestionsOpen = false;
            _suggestionsQuery = query;
            _suggestionsMayOpen = false;
            _suggestionsDirty = false;
            return;
        }

        var suggestions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value)
        {
            if (suggestions.Count >= 8 || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var text = value.Trim();
            if (text.Length < 1
                || string.Equals(text, query, StringComparison.OrdinalIgnoreCase)
                || !seen.Add(text))
            {
                return;
            }

            suggestions.Add(text);
        }

        foreach (var track in favorites.Concat(external ?? Array.Empty<VkAudioTrack>()))
        {
            if (suggestions.Count >= 8)
            {
                break;
            }

            if (!SuggestionMatches(track, query))
            {
                continue;
            }

            var artist = track.DisplayArtist.Trim();
            var title = track.DisplayTitle.Trim();
            if (artist.Length > 0 && SuggestionTextMatches(artist, query))
            {
                Add(artist);
            }

            var combined = (artist + " " + title).Trim();
            if (combined.Length > 0 && SuggestionTextMatches(combined, query))
            {
                Add(combined);
            }

            if (artist.Length > 0 && title.Length > 0)
            {
                var others = track.MainArtists?
                    .Select(item => item.Name?.Trim())
                    .Where(name => !string.IsNullOrWhiteSpace(name)
                                   && !string.Equals(name, artist, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToList();
                if (others is { Count: > 0 })
                {
                    var withOthers = artist + ", " + string.Join(", ", others);
                    if (SuggestionTextMatches(withOthers, query))
                    {
                        Add(withOthers);
                    }
                }
            }

            if (title.Length > 0 && SuggestionTextMatches(title, query))
            {
                Add(title);
            }
        }

        var queryChanged = !string.Equals(_suggestionsQuery, query, StringComparison.OrdinalIgnoreCase);
        var hadSuggestions = _searchSuggestions.Count > 0;
        _suggestionsQuery = query;
        var replace = queryChanged || _searchSuggestions.Count == 0;
        if (replace)
        {
            _searchSuggestions.Clear();
            foreach (var suggestion in suggestions)
            {
                _searchSuggestions.Add(suggestion);
            }
        }
        else
        {
            // Не переставляем уже показанные подсказки под курсором:
            // внешние результаты только дополняют локальный список.
            var existing = new HashSet<string>(_searchSuggestions, StringComparer.OrdinalIgnoreCase);
            foreach (var suggestion in suggestions)
            {
                if (_searchSuggestions.Count >= 8)
                {
                    break;
                }

                if (existing.Add(suggestion))
                {
                    _searchSuggestions.Add(suggestion);
                }
            }
        }

        if (_searchSuggestions.Count == 0)
        {
            IsSearchSuggestionsOpen = false;
        }
        else if (_suggestionsMayOpen
                 && (_suggestionsDirty || queryChanged || !hadSuggestions))
        {
            IsSearchSuggestionsOpen = true;
            _suggestionsDirty = false;
        }
    }

    public void SetPageActive(bool active)
    {
        _isPageActive = active;
        if (!active)
        {
            _suggestionsMayOpen = false;
            _suggestionsDirty = false;
            _searchGeneration++;
            _filterTimer.Stop();
            ClearSearchSuggestions();
            return;
        }

        if (!IsLibraryFilterEmpty)
        {
            RefreshFilters();
            _filterTimer.Start();
        }
    }

    private void ClearSearchSuggestions()
    {
        _searchSuggestions.Clear();
        IsSearchSuggestionsOpen = false;
    }

    private void UseSearchSuggestion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var query = value.Trim();
        if (string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
        {
            _suggestionsMayOpen = false;
            _suggestionsDirty = false;
            IsSearchSuggestionsOpen = false;
            return;
        }

        _suggestionSuppressedFor = query;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        IsSearchSuggestionsOpen = false;
        LibraryFilter = query;
    }


    private async Task LoadDownloadedTracksAsync()
    {
        if (_downloadsLoading)
        {
            return;
        }

        IsDownloadsLoading = true;
        DownloadsStatus = "Сканирую локальный кэш…";
        try
        {
            var directory = VkMusicService.CacheDirectory;
            if (!Directory.Exists(directory))
            {
                DownloadedTracks.Clear();
                DownloadsStatus = "Скачанных треков пока нет.";
                return;
            }

            var files = await Task.Run(() =>
            {
                return Directory
                    .EnumerateFiles(directory)
                    .Where(path =>
                    {
                        var extension = Path.GetExtension(path);
                        return string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(extension, ".aac", StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(path => new
                    {
                        Stem = Path.GetFileNameWithoutExtension(path),
                        Path = path,
                        LastWrite = File.GetLastWriteTimeUtc(path),
                    })
                    .GroupBy(item => item.Stem, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderByDescending(item => item.LastWrite).First())
                    .OrderByDescending(item => item.LastWrite)
                    .Select(item => (
                        item.Stem,
                        item.Path,
                        item.LastWrite,
                        Metadata: VkMusicService.ReadCacheMetadata(item.Stem)))
                    .ToList();
            }).ConfigureAwait(true);

            if (files.Count == 0)
            {
                DownloadedTracks.Clear();
                DownloadsStatus = "Скачанных треков пока нет.";
                return;
            }

            var known = new Dictionary<string, VkAudioTrack>(StringComparer.OrdinalIgnoreCase);
            void Remember(IEnumerable<VkAudioTrack> tracks)
            {
                foreach (var track in tracks)
                {
                    if (!string.IsNullOrWhiteSpace(track.Key))
                    {
                        known[track.Key] = track;
                    }
                }
            }

            Remember(Favorites);
            Remember(_favoritesCache);
            Remember(SearchResults);
            Remember(PlaylistTracks);
            Remember(MixTracks);
            Remember(Top100);
            Remember(ArtistTracks);
            Remember(Player.Queue);

            var missingVk = new List<string>();
            var missingYandex = new List<long>();
            foreach (var file in files)
            {
                if (file.Metadata is { } metadata
                    && string.Equals(metadata.Key, file.Stem, StringComparison.OrdinalIgnoreCase))
                {
                    known[file.Stem] = metadata;
                    continue;
                }

                if (known.ContainsKey(file.Stem))
                {
                    continue;
                }

                if (TryParseDownloadedStem(file.Stem, out var service, out var ownerId, out var id))
                {
                    if (service == "yandex")
                    {
                        missingYandex.Add(id);
                    }
                    else
                    {
                        missingVk.Add($"{ownerId}_{id}");
                    }
                }
            }

            List<VkAudioTrack> BuildDownloads()
            {
                var result = new List<VkAudioTrack>();
                foreach (var file in files)
                {
                    if (!File.Exists(file.Path))
                    {
                        continue;
                    }

                    if (known.TryGetValue(file.Stem, out var source) && source is not null)
                    {
                        result.Add(CreateLocalDownload(source));
                    }
                    else if (TryParseDownloadedStem(
                                 file.Stem,
                                 out var service,
                                 out var ownerId,
                                 out var id))
                    {
                        result.Add(new VkAudioTrack
                        {
                            Id = id,
                            OwnerId = ownerId,
                            Service = service,
                            Artist = service == "yandex" ? "Яндекс Музыка" : "VK Музыка",
                            Title = "Скачанный трек " + id,
                            Url = string.Empty,
                            IsLocalDownload = true,
                        });
                    }
                }

                return result;
            }

            void PublishDownloads(IReadOnlyList<VkAudioTrack> downloads)
            {
                DownloadedTracks.Clear();
                foreach (var track in downloads)
                {
                    DownloadedTracks.Add(track);
                }

                DownloadsStatus = downloads.Count == 0
                    ? "Скачанных треков пока нет."
                    : $"Скачанных треков: {downloads.Count}.";
                OnPropertyChanged(nameof(HasDownloadedTracks));
                OnPropertyChanged(nameof(ShowDownloadsEmpty));
                OnPropertyChanged(nameof(DownloadedCountText));
                UpdateProtectedCacheKeys();
            }

            // Показываем локальные файлы сразу, не дожидаясь сети.
            PublishDownloads(BuildDownloads());

            using var resolveCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var metadataToWrite = new List<VkAudioTrack>();

            if (missingVk.Count > 0 && IsAuthorized)
            {
                var resolvedCount = 0;
                try
                {
                    var resolved = await _service
                        .GetTracksByIdsAsync(missingVk, resolveCts.Token)
                        .ConfigureAwait(true);
                    foreach (var track in resolved)
                    {
                        known[track.Key] = track;
                        metadataToWrite.Add(track);
                    }

                    resolvedCount = resolved.Count;
                }
                catch (Exception)
                {
                    // Ниже попробуем по одному: одна недоступная запись
                    // не должна ломать всю пачку.
                }

                if (resolvedCount < missingVk.Count)
                {
                    foreach (var audioId in missingVk.Take(12))
                    {
                        if (known.ContainsKey(audioId))
                        {
                            continue;
                        }

                        var separator = audioId.IndexOf('_');
                        if (separator <= 0
                            || !long.TryParse(audioId[..separator], out var ownerId)
                            || !long.TryParse(audioId[(separator + 1)..], out var id))
                        {
                            continue;
                        }

                        try
                        {
                            var track = await _service
                                .GetTrackByIdAsync(ownerId, id, resolveCts.Token)
                                .ConfigureAwait(true);
                            if (track is not null)
                            {
                                known[track.Key] = track;
                                metadataToWrite.Add(track);
                            }
                        }
                        catch (Exception)
                        {
                            // Оставим хотя бы идентификатор файла.
                        }
                    }
                }
            }

            if (missingYandex.Count > 0 && IsYandexAuthorized && _yandexService is not null)
            {
                try
                {
                    var resolved = await _yandexService
                        .GetTracksByIdsAsync(missingYandex, resolveCts.Token)
                        .ConfigureAwait(true);
                    foreach (var track in resolved)
                    {
                        known[track.Key] = track;
                        metadataToWrite.Add(track);
                    }
                }
                catch (Exception)
                {
                    // Без сети покажем хотя бы идентификаторы файлов.
                }
            }

            PublishDownloads(BuildDownloads());

            if (metadataToWrite.Count > 0)
            {
                await Task.Run(() =>
                {
                    foreach (var track in metadataToWrite)
                    {
                        VkMusicService.WriteCacheMetadata(track);
                    }
                }).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            DownloadsStatus = "Не удалось прочитать кэш: " + ex.Message;
        }
        finally
        {
            IsDownloadsLoading = false;
            OnPropertyChanged(nameof(HasDownloadedTracks));
            OnPropertyChanged(nameof(ShowDownloadsEmpty));
            OnPropertyChanged(nameof(DownloadedCountText));
        }
    }

    private static VkAudioTrack CreateLocalDownload(VkAudioTrack source) => new()
    {
        Id = source.Id,
        OwnerId = source.OwnerId,
        Artist = source.Artist,
        Title = source.Title,
        Duration = source.Duration,
        Service = source.Service,
        AccessKey = source.AccessKey,
        Album = source.Album,
        MainArtists = source.MainArtists,
        HasLyrics = source.HasLyrics,
        IsExplicit = source.IsExplicit,
        IsExplicitLegacy = source.IsExplicitLegacy,
        Url = string.Empty,
        IsLocalDownload = true,
    };

    private static bool TryParseDownloadedStem(
        string stem,
        out string service,
        out long ownerId,
        out long id)
    {
        service = "vk";
        ownerId = 0;
        id = 0;
        if (stem.StartsWith("ym_", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(stem[3..], out id))
        {
            service = "yandex";
            return id > 0;
        }

        var separator = stem.IndexOf('_');
        if (separator <= 0
            || !long.TryParse(stem[..separator], out ownerId)
            || !long.TryParse(stem[(separator + 1)..], out id))
        {
            return false;
        }

        return id > 0;
    }

    private void RemoveDownloadedTrack(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            if (string.Equals(Player.Current?.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                Player.Stop();
            }

            var stem = string.IsNullOrWhiteSpace(track.Key) ? string.Empty : track.Key;
            var directory = VkMusicService.CacheDirectory;
            var failed = false;
            foreach (var extension in new[] { ".mp3", ".aac" })
            {
                var path = Path.Combine(directory, stem + extension);
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception)
                {
                    failed = true;
                }
            }

            if (failed)
            {
                DownloadsStatus = "Файл занят плеером — остановите воспроизведение и повторите.";
                return;
            }

            foreach (var extension in new[] { ".mp3", ".aac" })
            {
                TryDeleteDownloadSidecar(Path.Combine(directory, stem + extension));
            }

            if (stem.Length > 0)
            {
                TryDeleteDownloadSidecar(VkMusicService.CacheMetadataPath(stem));
            }

            Player.RemoveFromQueue(track.Key);

            var item = DownloadedTracks.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, track.Key, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                DownloadedTracks.Remove(item);
            }

            DownloadsStatus = DownloadedTracks.Count == 0
                ? "Скачанных треков пока нет."
                : $"Скачанных треков: {DownloadedTracks.Count}.";
        }
        catch (Exception ex)
        {
            DownloadsStatus = "Не удалось удалить файл: " + ex.Message;
        }

        OnPropertyChanged(nameof(HasDownloadedTracks));
        OnPropertyChanged(nameof(ShowDownloadsEmpty));
        OnPropertyChanged(nameof(DownloadedCountText));
    }

    private static void TryDeleteDownloadSidecar(string path)
    {
        foreach (var suffix in new[] { string.Empty, ".clean", ".censored" })
        {
            try
            {
                var target = path + suffix;
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception)
            {
                // Файл может быть занят плеером.
            }
        }
    }

    private async Task LoadFriendsAsync()
    {
        if (!IsAuthorized || _friendsLoading)
        {
            return;
        }

        _friendsLoading = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю друзей…";
        try
        {
            var allFriends = await _service.GetFriendsAsync(_settings.VkUserId, 100, 0);
            if (!IsAuthorized)
            {
                return;
            }

            var friends = allFriends.Where(friend => friend.HasAudioAccess).ToList();
            _friendsLoaded = true;
            Replace(Friends, friends);
            OnPropertyChanged(nameof(HasFriends));
            StatusText = friends.Count == 0
                ? allFriends.Count == 0
                    ? "Друзей не найдено."
                    : "Нет друзей с открытыми аудиозаписями."
                : $"Друзей с открытыми аудио: {friends.Count}.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не дал доступ к токену или странице. Войдите заново через <Настройки> и повторите попытку."
                : "Срок VK истёк. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Друзья VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _friendsLoading = false;
        }
    }

    private void ResetFriendData()
    {
        FriendFavorites.Clear();
        FriendPlaylists.Clear();
        FriendPlaylistTracks.Clear();
        OnPropertyChanged(nameof(HasFriendFavorites));
        OnPropertyChanged(nameof(HasFriendPlaylists));
        OnPropertyChanged(nameof(HasFriendPlaylistTracks));
    }

    private void DropUnavailableFriend(VkFriend friend)
    {
        Friends.Remove(friend);
        OnPropertyChanged(nameof(HasFriends));
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        ResetFriendData();
        StatusText = "У друга закрыт доступ к аудиозаписям.";
    }

    private async Task OpenFriendAsync(VkFriend? friend)
    {
        if (!IsAuthorized || friend is null || IsBusy)
        {
            return;
        }

        SelectedFriend = friend;
        IsFriendOpen = true;
        IsFriendPlaylistOpen = false;
        IsArtistOpen = false;
        IsPlaylistOpen = false;
        SelectedFriendPlaylist = null;
        ResetFriendData();

        if (!friend.HasAudioAccess)
        {
            DropUnavailableFriend(friend);
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю музыку друга…";
        try
        {
            var favoritesTask = _service.GetFavoritesAsync(friend.Id, 100, 0);
            var playlistsTask = _service.GetPlaylistsAsync(friend.Id, 100, 0);
            await Task.WhenAll(favoritesTask, playlistsTask).ConfigureAwait(true);
            var favorites = await favoritesTask.ConfigureAwait(true);
            var playlists = await playlistsTask.ConfigureAwait(true);

            if (!IsFriendOpen || SelectedFriend?.Id != friend.Id)
            {
                return;
            }

            Replace(FriendFavorites, favorites);
            var friendFirst = friend.FirstName;
            var friendLast = friend.LastName;
            foreach (var playlist in playlists)
            {
                playlist.IsOwn = IsOwnPlaylist(playlist, friend.Id, friendFirst, friendLast);
            }

            Replace(
                FriendPlaylists,
                playlists
                    .OrderByDescending(playlist => playlist.IsOwn)
                    .ToList());
            Player.SyncCurrentFlags(FriendFavorites);
            OnPropertyChanged(nameof(HasFriendFavorites));
            OnPropertyChanged(nameof(HasFriendPlaylists));
            StatusText = $"Друг: {friend.DisplayName}. Треков: {favorites.Count}, плейлистов: {playlists.Count}.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не дал доступ к токену или странице. Войдите заново через <Настройки> и повторите попытку."
                : "Срок VK истёк. Войдите заново.");
        }
        catch (VkApiException ex) when (ex.Code == 201)
        {
            DropUnavailableFriend(friend);
        }
        catch (Exception ex)
        {
            ResetFriendData();
            ErrorText = "Музыка друга: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task OpenFriendPlaylistAsync(VkPlaylist? playlist)
    {
        if (!IsAuthorized || playlist is null || IsBusy)
        {
            return;
        }

        SelectedFriendPlaylist = playlist;
        IsFriendPlaylistOpen = true;
        IsArtistOpen = false;
        IsPlaylistOpen = false;
        FriendPlaylistTracks.Clear();
        OnPropertyChanged(nameof(HasFriendPlaylistTracks));
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю плейлист друга…";
        try
        {
            var tracks = await _service.GetPlaylistTracksAsync(playlist, 100, 0);
            if (!IsFriendPlaylistOpen || SelectedFriendPlaylist?.Id != playlist.Id)
            {
                return;
            }

            Replace(FriendPlaylistTracks, tracks);
            Player.SyncCurrentFlags(FriendPlaylistTracks);
            OnPropertyChanged(nameof(HasFriendPlaylistTracks));
            StatusText = tracks.Count == 0
                ? "В плейлисте друга нет треков."
                : $"Треков: {tracks.Count}.";
        }
        catch (VkApiException ex) when (ex.Code == 201)
        {
            FriendPlaylistTracks.Clear();
            OnPropertyChanged(nameof(HasFriendPlaylistTracks));
            StatusText = "У друга закрыт доступ к аудиозаписям.";
        }
        catch (Exception ex)
        {
            ErrorText = "Плейлист друга: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }


    private async Task StartMixAsync()
    {
        if (!IsAuthorized || IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Включаю VK Микс…";
        var generation = _serviceGeneration;
        try
        {
            var tracks = await _service.GetMixAsync(_settings.VkUserId, 50);
            if (generation != _serviceGeneration || !IsVkService)
            {
                return;
            }

            if (tracks.Count == 0)
            {
                ErrorText = "VK Микс не вернул треки. Попробуйте позже.";
                StatusText = string.Empty;
                return;
            }

            Replace(MixTracks, tracks);
            Player.SyncCurrentFlags(MixTracks);
            OnPropertyChanged(nameof(HasMixTracks));
            SetActiveSection("mix");
            Player.PlayQueue(MixTracks, MixTracks[0]);
            StatusText = $"VK Микс: {tracks.Count} треков.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "VK Микс: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ShowQueue()
    {
        SetActiveSection("queue");
        OnPropertyChanged(nameof(QueueSummary));
        OnPropertyChanged(nameof(HasQueue));
    }

    private void SetActiveSection(string key)
    {
        if (_activeSection != key)
        {
            LibraryFilter = string.Empty;
        }

        _activeSection = key;
        _suggestionSuppressedFor = null;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        ClearSearchSuggestions();
        if (key == "playlists")
        {
            _ = PopulatePlaylistPreviewsAsync();
        }
        else if (key == "top100")
        {
            _ = LoadTop100Async();
        }

        _artistGeneration++;
        IsArtistOpen = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        IsPlaylistOpen = false;
        SelectedPlaylist = null;
        if (key != "friends")
        {
            IsFriendOpen = false;
            IsFriendPlaylistOpen = false;
            SelectedFriend = null;
            SelectedFriendPlaylist = null;
        }

        UpdateSectionSelection();
        OnPropertyChanged(nameof(ActiveSection));
        OnPropertyChanged(nameof(IsFavoritesVisible));
        OnPropertyChanged(nameof(IsFavoriteSearchActive));
        OnPropertyChanged(nameof(RowsView));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchEmptyText));
        OnPropertyChanged(nameof(IsPlaylistsVisible));
        OnPropertyChanged(nameof(IsFriendsVisible));
        OnPropertyChanged(nameof(IsFriendDetailVisible));
        OnPropertyChanged(nameof(IsFriendPlaylistVisible));
        OnPropertyChanged(nameof(IsSearchVisible));
        OnPropertyChanged(nameof(IsMixVisible));
        OnPropertyChanged(nameof(IsQueueVisible));
        OnPropertyChanged(nameof(IsRecommendationsVisible));
        OnPropertyChanged(nameof(IsTop100Visible));
        OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
        OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        OnPropertyChanged(nameof(IsLibraryFilterVisible));
        OnPropertyChanged(nameof(LibraryFilterPlaceholder));

        if (key == "friends" && !_friendsLoaded)
        {
            _ = LoadFriendsAsync();
        }

        if (key == "recommendations"
            && (!_recommendationsLoaded || Recommendations.Count == 0))
        {
            _ = LoadRecommendationsAsync();
        }
    }

    private async Task OpenPlaylistAsync(VkPlaylist? playlist)
    {
        if (!IsLibraryAuthorized || playlist is null || IsBusy)
        {
            return;
        }

        SelectedPlaylist = playlist;
        IsArtistOpen = false;
        IsFriendPlaylistOpen = false;
        IsPlaylistOpen = true;
        PlaylistTracks.Clear();
        OnPropertyChanged(nameof(HasPlaylistTracks));
        OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        OnPropertyChanged(nameof(PlaylistTracksEmptyText));
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю плейлист…";
        try
        {
            var tracks = await LoadPlaylistPageAsync(playlist);
            if (!IsPlaylistOpen
                || SelectedPlaylist is not { } selected
                || selected.Id != playlist.Id
                || selected.OwnerId != playlist.OwnerId)
            {
                return;
            }

            SetPlaylistTrackThumb(playlist, tracks.FirstOrDefault()?.ThumbUrl);
            Replace(PlaylistTracks, tracks);
            Player.SyncCurrentFlags(PlaylistTracks);
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
            OnPropertyChanged(nameof(PlaylistTracksEmptyText));
            StatusText = tracks.Count == 0
                ? "В плейлисте нет треков."
                : $"Треков в плейлисте: {tracks.Count}.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Плейлист VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ToggleTrackFavoriteAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        if (IsTrackFavorite(track))
        {
            await RemoveTrackAsync(track);
        }
        else
        {
            await AddTrackAsync(track);
        }
    }

    private bool CanWriteTrack(VkAudioTrack track) =>
        IsYandexTrack(track)
            ? IsYandexAuthorized && _yandexService is not null
            : IsAuthorized;

    private long TrackAccountId(VkAudioTrack track) =>
        IsYandexTrack(track) ? _settings.YandexUserId : _settings.VkUserId;

    private void ReportFavoriteAuthRequired(VkAudioTrack track)
    {
        ErrorText = IsYandexTrack(track)
            ? "Войдите в Яндекс Музыку, чтобы менять любимые треки."
            : "Войдите в VK, чтобы менять любимые треки.";
        StatusText = string.Empty;
    }

    private async Task AddTrackAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        if (!CanWriteTrack(track))
        {
            ReportFavoriteAuthRequired(track);
            return;
        }

        var accountId = TrackAccountId(track);
        if (!_favoriteTogglesInFlight.Add(track.Key))
        {
            return;
        }

        try
        {
            await _favoriteGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    return;
                }

                ErrorText = string.Empty;
                StatusText = "Добавляю трек…";
                if (IsYandexTrack(track))
                {
                    if (!await _yandexService!.LikeAsync(track).ConfigureAwait(true))
                    {
                        ErrorText = "Яндекс Музыка не приняла трек в любимые.";
                        StatusText = string.Empty;
                        return;
                    }
                }
                else
                {
                    await _service.AddAsync(track);
                }

                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    ReportFavoriteAuthRequired(track);
                    return;
                }

                ForgetRecentUnfavorite(track.Key);
                RememberRecentFavorite(track, true);
                var trackIsYandex = IsYandexTrack(track);
                var snapshot = trackIsYandex ? _yandexFavoritesSnapshot : _vkFavoritesSnapshot;
                if (snapshot.All(item =>
                        !string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    snapshot.Insert(0, track);
                }

                if (trackIsYandex == IsYandexService)
                {
                    _favoritesSeen.Add(track.Key);
                    if (Favorites.All(item =>
                            !string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
                    {
                        Favorites.Insert(0, track);
                        AddToFavoritesCache(track);
                        SyncTrackRows();
                        NotifyFavoritesChanged();
                        RefreshSearchRowsAfterFavoriteChange();
                    }
                }

                StatusText = $"«{track.DisplayArtist} — {track.DisplayTitle}» добавлен.";
                Player.NotifyFavoritesChanged();
                var sourceService = trackIsYandex ? "yandex" : "vk";
                _ = MirrorTrackAddAsync(track, "favorites:" + sourceService);
            }
            finally
            {
                _favoriteGate.Release();
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить трек: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _favoriteTogglesInFlight.Remove(track.Key);
        }
    }

    private async Task RemoveTrackAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        if (!CanWriteTrack(track))
        {
            ReportFavoriteAuthRequired(track);
            return;
        }

        var accountId = TrackAccountId(track);
        if (!_favoriteTogglesInFlight.Add(track.Key))
        {
            return;
        }

        try
        {
            await _favoriteGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    return;
                }

                ErrorText = string.Empty;
                StatusText = "Удаляю трек…";
                if (IsYandexTrack(track))
                {
                    if (!await _yandexService!.UnlikeAsync(track).ConfigureAwait(true))
                    {
                        ErrorText = "Яндекс Музыка не сняла отметку «Мне нравится».";
                        StatusText = string.Empty;
                        return;
                    }
                }
                else
                {
                    await _service.DeleteAsync(track);
                }

                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    ReportFavoriteAuthRequired(track);
                    return;
                }

                ForgetRecentFavorite(track.Key);
                RememberRecentUnfavorite(track.Key);
                _vkFavoritesSnapshot.RemoveAll(item =>
                    string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
                _yandexFavoritesSnapshot.RemoveAll(item =>
                    string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));

                if (IsYandexTrack(track) == IsYandexService)
                {
                    var favorite = Favorites.FirstOrDefault(item =>
                        string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
                    if (favorite is not null)
                    {
                        Favorites.Remove(favorite);
                    }

                    _favoritesOffset = Math.Max(0, _favoritesOffset - 1);
                    RemoveFromFavoritesCache(track.Key);
                    RemoveFromProtectedCacheKeys(track);
                    SyncTrackRows();
                    RefreshSearchRowsAfterFavoriteChange();

                    var mixItem = MixTracks.FirstOrDefault(item =>
                        string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
                    if (mixItem is not null)
                    {
                        MixTracks.Remove(mixItem);
                    }

                    NotifyFavoritesChanged();
                }
                StatusText = $"«{track.DisplayArtist} — {track.DisplayTitle}» удалён.";
                Player.NotifyFavoritesChanged();
            }
            finally
            {
                _favoriteGate.Release();
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось удалить трек: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _favoriteTogglesInFlight.Remove(track.Key);
        }
    }

    public Task<IReadOnlyList<VkAudioTrack>> GetTrackMixAsync(VkAudioTrack track)
    {
        if (IsYandexTrack(track) && _yandexService is not null)
        {
            var station = track.Id > 0 ? $"track:{track.Id}" : "user:onyourwave";
            return _yandexService.GetWaveTracksAsync(station, 30);
        }

        return !IsYandexTrack(track)
            ? _service.GetRecommendationsAsync(
                _settings.VkUserId,
                50,
                0,
                targetAudio: track.Key)
            : Task.FromResult<IReadOnlyList<VkAudioTrack>>(Array.Empty<VkAudioTrack>());
    }

    public async Task<VkAudioTrack> EnsurePlayableAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        if (track.IsLocalDownload)
        {
            if (VkMusicService.GetCachedPlaybackFile(track) is not null)
            {
                return track;
            }

            // Файл удалён/вычищен — больше не считаем трек локальным.
            track.IsLocalDownload = false;
        }

        if (!IsYandexTrack(track))
        {
            var censoredInitially = IsCensoredTrack(track);
            if (censoredInitially
                && await TryUncensoredAsync(
                        track,
                        track.Key,
                        progress: progress,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(true))
            {
                return track;
            }

            // VK-треки из поиска иногда приходят без прямой ссылки.
            // Получаем её заранее, чтобы плеер стартовал без полной загрузки.
            if (string.IsNullOrWhiteSpace(track.Url))
            {
                try
                {
                    await _service.EnsurePlayableAsync(track, cancellationToken).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Если ссылку получить не удалось, ниже сработает кэш.
                }
            }

            // audio.getById мог впервые вернуть метку 18+ — учитываем её сразу.
            if (!censoredInitially
                && IsCensoredTrack(track)
                && await TryUncensoredAsync(
                        track,
                        track.Key,
                        progress: progress,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(true))
            {
                return track;
            }

            return track;
        }

        if (_yandexService is null)
        {
            return track;
        }

        // Чистый кэш играем сразу — без сети и без ожидания базы.
        if (VkMusicService.HasCleanCachedPlayback(track))
        {
            track.ExternalId = "vk-clean";
            return track;
        }

        // База FkCensor нужна только для поиска замены. Не ждём её на старте:
        // если она уже загружена — используем, иначе догрузится в фоне.
        _ = CensorBypassService.EnsureLoadedAsync(CancellationToken.None);

        var knownCensored = track.IsCensored
                             || File.Exists(CensoredMarkPath(track))
                             || (IsYandexTrack(track)
                                 && CensorBypassService.IsCensored(track.Id));
        var censored = knownCensored || track.IsAdult;
        if (knownCensored)
        {
            // Важно для кэша: он должен знать, что файл может быть цензурным.
            // Метка 18+ сама по себе кэш не портит — она лишь запускает поиск.
            track.IsCensored = true;
        }

        // Для зацензуренного трека всегда заново ищем чистую версию в VK:
        // старый Url мог быть получен до включения обхода цензуры.
        if (IsAuthorized
            && censored
            && !string.IsNullOrWhiteSpace(track.ExternalId)
            && !string.IsNullOrWhiteSpace(track.Url)
            && (string.Equals(track.ExternalId, "vk-clean", StringComparison.OrdinalIgnoreCase)
                || string.Equals(track.ExternalId, "vk-unofficial", StringComparison.OrdinalIgnoreCase)))
        {
            // Ссылка уже получена от чистой VK-версии — повторный поиск не нужен.
            return track;
        }

        if (censored
            && await TryUncensoredAsync(
                    track,
                    track.Key,
                    progress: progress,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(true))
        {
            return track;
        }

        if (string.IsNullOrWhiteSpace(track.Url))
        {
            var url = await _yandexService.ResolveStreamUrlAsync(track, cancellationToken).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(url))
            {
                track.Url = url;
            }
        }

        return track;
    }

    private async Task<bool> TryUncensoredAsync(
        VkAudioTrack track,
        string? excludeKey = null,
        IProgress<string>? progress = null,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(track.Url)
            && (string.Equals(track.ExternalId, "vk-clean", StringComparison.OrdinalIgnoreCase)
                || string.Equals(track.ExternalId, "vk-unofficial", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (VkMusicService.HasCleanCachedPlayback(track))
        {
            track.ExternalId = "vk-clean";
            return true;
        }

        // Недавно искали и не нашли — не тормозим старт повторным запросом.
        if (!force && HasRecentVkMiss(track))
        {
            return false;
        }

        if (!IsAuthorized)
        {
            // Без авторизации VK поиск заведомо не сработает — не тратим время.
            return false;
        }

        progress?.Report("Ищем версию без цензуры в VK…");
        var result = await FindVkReplacementAsync(
                track,
                excludeKey,
                force ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(3),
                cancellationToken)
            .ConfigureAwait(true);
        if (result.Track is { } vkTrack)
        {
            try
            {
                vkTrack = await _service
                    .EnsurePlayableAsync(vkTrack, cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                    .ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(vkTrack.Url))
                {
                    ClearVkMiss(track);
                    InvalidatePlaybackCache(track);
                    track.Url = vkTrack.Url;
                    track.ExternalId = "vk-clean";
                    return true;
                }
            }
            catch (Exception)
            {
                // VK unavailable: play the original track.
            }
        }

        // «Не найдено» кэшируем только если поиск реально завершился и
        // ни один кандидат не подошёл. Таймаут/сеть/недоступный URL не
        // должны блокировать повторные попытки.
        if (result.Completed && result.Track is null)
        {
            MarkVkMiss(track);
        }

        return false;
    }

    private bool HasRecentVkMiss(VkAudioTrack track)
    {
        lock (_vkMissUntil)
        {
            return _vkMissUntil.TryGetValue(track.Key, out var until)
                   && DateTime.UtcNow < until;
        }
    }

    private void MarkVkMiss(VkAudioTrack track)
    {
        lock (_vkMissUntil)
        {
            _vkMissUntil[track.Key] = DateTime.UtcNow.AddMinutes(5);
        }
    }

    private void ClearVkMiss(VkAudioTrack track)
    {
        lock (_vkMissUntil)
        {
            _vkMissUntil.Remove(track.Key);
        }
    }

    private static void InvalidatePlaybackCache(VkAudioTrack track)
    {
        var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
        var stems = new[] { track.Key, $"{track.OwnerId}_{track.Id}" }
            .Where(stem => !string.IsNullOrWhiteSpace(stem))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var stem in stems)
        {
            foreach (var extension in new[] { ".mp3", ".aac" })
            {
                var path = Path.Combine(directory, stem + extension);
                if (!File.Exists(path) || VkMusicService.IsCleanCacheFile(path))
                {
                    continue;
                }

                try
                {
                    File.Delete(path + ".clean");
                    File.Delete(path);
                }
                catch (Exception)
                {
                    // Файл занят — плеер сам удалит его при следующем запуске.
                }
            }
        }
    }

    private static string CensoredMarkPath(VkAudioTrack track) =>
        Path.Combine(AppPaths.DataDir, "cache", "music", track.Key + ".censored");

    private static bool IsCensoredTrack(VkAudioTrack track) =>
        track.IsCensored || track.IsAdult || File.Exists(CensoredMarkPath(track));

    private static void WriteCensoredMark(VkAudioTrack track)
    {
        try
        {
            var path = CensoredMarkPath(track);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception)
        {
            // Метка необязательна.
        }
    }

    private async Task FindUncensoredAsync(VkAudioTrack? track)
    {
        if (track is null || _uncensoredSearchBusy)
        {
            return;
        }

        _uncensoredSearchBusy = true;
        StatusText = "Ищем версию без цензуры…";
        var progress = new Progress<string>(text => StatusText = text);
        try
        {
            var found = await TryUncensoredAsync(
                track,
                track.Key,
                progress: progress,
                force: true).ConfigureAwait(true);
            if (!found)
            {
                StatusText = "Версия без цензуры не найдена — играем обычную.";
                return;
            }

            track.IsCensored = true;
            WriteCensoredMark(track);
            StatusText = "Найдена версия без цензуры.";
            if (Player.Current is { } current
                && string.Equals(current.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                if (!ReferenceEquals(current, track))
                {
                    // Тот же трек мог быть открыт из другого списка —
                    // переносим найденную ссылку на экземпляр в очереди.
                    InvalidatePlaybackCache(current);
                    current.Url = track.Url;
                    current.ExternalId = track.ExternalId;
                    current.IsCensored = true;
                }

                Player.PlayQueueItemCommand.Execute(current);
            }
        }
        catch (Exception ex)
        {
            StatusText = "Не удалось найти версию без цензуры: " + ex.Message;
        }
        finally
        {
            _uncensoredSearchBusy = false;
        }
    }

    private async Task<VkReplacement> FindVkReplacementAsync(
        VkAudioTrack track,
        string? excludeKey = null,
        TimeSpan? budget = null,
        CancellationToken cancellationToken = default)
    {
        var searchTitle = CanonicalTitle(
            Regex.Replace(
                    track.DisplayTitle ?? string.Empty,
                    @"[\(\[]\s*(censored|clean version|tv version|bleep|family friendly)\s*[\)\]]",
                    string.Empty,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                .Trim());
        var baseQuery = $"{track.DisplayArtist} {searchTitle}".Trim();
        var wantedTitle = NormalizeMatch(searchTitle);
        var wantedArtists = CollectArtists(track);
        if (baseQuery.Length < 3 || wantedTitle.Length < 2)
        {
            return new VkReplacement(null, true);
        }

        var completed = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<VkAudioTrack>();

        async Task LoadAsync(string query, int count)
        {
            IReadOnlyList<VkAudioTrack> found;
            using var searchCts = budget.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (searchCts is not null && budget is { } timeout)
            {
                searchCts.CancelAfter(timeout);
            }

            try
            {
                var search = _service.SearchAsync(
                    query,
                    count,
                    0,
                    searchCts?.Token ?? cancellationToken);
                found = budget is { } waitLimit
                    ? await search.WaitAsync(waitLimit, cancellationToken).ConfigureAwait(true)
                    : await search.ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return;
            }

            completed = true;
            foreach (var item in found)
            {
                if (!string.IsNullOrWhiteSpace(excludeKey)
                    && string.Equals(item.Key, excludeKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(item.Key))
                {
                    candidates.Add(item);
                }
            }
        }

        await LoadAsync(baseQuery, 30).ConfigureAwait(true);
        var best = PickReplacement(candidates, wantedTitle, wantedArtists, track.Duration);
        if (best is null && completed)
        {
            // Иногда VK плохо ищет строку с запятыми/амперсандами —
            // пробуем короткий запрос по главному исполнителю.
            var primaryArtist = wantedArtists.Count > 0
                ? wantedArtists[0]
                : track.DisplayArtist.Split(',')[0].Trim();
            var fallbackQuery = $"{primaryArtist} {searchTitle}".Trim();
            if (!string.Equals(fallbackQuery, baseQuery, StringComparison.OrdinalIgnoreCase))
            {
                await LoadAsync(fallbackQuery, 50).ConfigureAwait(true);
                best = PickReplacement(candidates, wantedTitle, wantedArtists, track.Duration);
            }
        }

        if (best is not null)
        {
            // Любая подходящая версия лучше цензурного оригинала. Официальные
            // релизы тоже принимаем: VK часто отдаёт именно их как чистые.
            best.ExternalId = "vk-clean";
        }

        return new VkReplacement(best, completed);
    }

    private readonly record struct VkReplacement(VkAudioTrack? Track, bool Completed);

    private static VkAudioTrack? PickReplacement(
        IEnumerable<VkAudioTrack> candidates,
        string wantedTitle,
        IReadOnlyList<string> wantedArtists,
        int duration)
    {
        VkAudioTrack? best = null;
        var bestScore = int.MinValue;
        foreach (var candidate in candidates)
        {
            if (candidate.IsCensored)
            {
                continue;
            }

            var title = NormalizeMatch(CanonicalTitle(candidate.DisplayTitle));
            if (title.Length == 0)
            {
                continue;
            }

            var titleScore = TitleMatchScore(title, wantedTitle);
            if (titleScore == 0)
            {
                continue;
            }

            // Для синхронизации текста длительность VK-версии должна
            // совпадать с оригиналом. Точное совпадение приоритетно,
            // допуск 2–3 секунды — запасной вариант из-за округления.
            // Если длительность неизвестна, не отбрасываем кандидата —
            // решают название и исполнитель.
            if (duration > 0 && candidate.Duration > 0
                && Math.Abs(candidate.Duration - duration) > 3)
            {
                continue;
            }

            if (LooksLikeOtherArrangement(candidate.DisplayTitle, candidate.Album?.Title))
            {
                // Это другая аранжировка — тексты и караоке разъедутся.
                continue;
            }

            var artistScore = ArtistMatchScore(wantedArtists, candidate);
            if (artistScore < 40 || titleScore < 50)
            {
                // Слишком слабое совпадение — риск подменить другим треком.
                continue;
            }

            var score = titleScore + artistScore;

            if (!IsOfficialVkRelease(candidate))
            {
                // Неофициальная загрузка чуть предпочтительнее, но не должна
                // перекрывать точное совпадение названия/исполнителя.
                score += 20;
            }

            if (!string.IsNullOrWhiteSpace(candidate.Url))
            {
                score += 10;
            }

            if (duration > 0 && candidate.Duration > 0)
            {
                score += Math.Abs(candidate.Duration - duration) switch
                {
                    0 => 45,
                    1 => 35,
                    2 => 20,
                    _ => 10,
                };
            }

            if (score < 80)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }

    private static bool IsOfficialVkRelease(VkAudioTrack track) =>
        track.MainArtists is { Count: > 0 };

    private static List<string> CollectArtists(VkAudioTrack track)
    {
        var result = new List<string>();
        void AddAll(string? value)
        {
            foreach (var name in SplitArtists(value))
            {
                if (!result.Contains(name, StringComparer.Ordinal))
                {
                    result.Add(name);
                }
            }
        }

        AddAll(track.DisplayArtist);
        if (track.MainArtists is { Count: > 0 })
        {
            foreach (var artist in track.MainArtists)
            {
                AddAll(artist.Name);
            }
        }

        return result;
    }

    private static IEnumerable<string> SplitArtists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        var parts = Regex.Split(
            value,
            @"\s*(?:,|&|;|/|(?<!\p{L})featuring(?!\p{L})|(?<!\p{L})feat\.?(?!\p{L})|(?<!\p{L})ft\.?(?!\p{L})|при\s+уч(?:астии)?\.?|\s[xх×]\s)\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var part in parts)
        {
            var normalized = NormalizeMatch(part);
            if (normalized.Length == 0
                || normalized is "unknown" or "unknownartist" or "неизвестный"
                    or "неизвестныйисполнитель" or "variousartists")
            {
                continue;
            }

            yield return normalized;
        }
    }

    private static int ArtistMatchScore(
        IReadOnlyList<string> wantedArtists,
        VkAudioTrack candidate)
    {
        if (wantedArtists.Count == 0)
        {
            // У оригинала нет исполнителя — полагаемся на название и длительность.
            return 20;
        }

        var candidateArtists = CollectArtists(candidate);
        if (candidateArtists.Count == 0)
        {
            return 0;
        }

        var common = wantedArtists.Count(candidateArtists.Contains);
        if (common == 0)
        {
            // Одна строка может быть записана слитно: "10AGE & Ramil'" и т.п.
            var wantedJoined = string.Concat(wantedArtists);
            var candidateJoined = string.Concat(candidateArtists);
            return candidateJoined.Contains(wantedJoined, StringComparison.Ordinal)
                   || wantedJoined.Contains(candidateJoined, StringComparison.Ordinal)
                ? 15
                : 0;
        }

        // Главный исполнитель кандидата должен быть одним из нужных.
        // Иначе «Чужой feat. 10AGE» с тем же названием прошёл бы как замена.
        var candidatePrimaryPresent = wantedArtists.Contains(candidateArtists[0]);
        var candidateSubset = candidateArtists.All(wantedArtists.Contains);
        if (!candidatePrimaryPresent && !candidateSubset && common < 2)
        {
            return 0;
        }

        var score = 25 + common * 15;
        if (candidatePrimaryPresent)
        {
            score += 10;
        }

        if (common == wantedArtists.Count)
        {
            score += 15;
        }

        return score;
    }

    private static string CanonicalTitle(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        text = Regex.Replace(
            text,
            @"\s*[\(\[]\s*(feat\.?|ft\.?|featuring|с уч\.?|при\s+уч\.?)[^)\]]*[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(
            text,
            @"\s*[\(\[]\s*(remaster(ed)?|official[^)\]]*|audio|video|lyrics?|single|clean[^)\]]*|censored|explicit|deluxe|bonus|radio edit|version)\s*[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(
            text,
            @"\s+[-–—]\s+(single|remaster(ed)?|official[^)\]]*|audio|video|lyrics?|radio edit|deluxe|bonus|version)\s*$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text.Trim();
    }

    private static bool LooksLikeOtherArrangement(string? title, string? album)
    {
        var text = ((title ?? string.Empty) + " " + (album ?? string.Empty)).ToLowerInvariant();
        if (Regex.IsMatch(
                text,
                @"(\(|\[|\s[-–—]\s)(cover|remix|instrumental|karaoke|nightcore|slowed|reverb|speed ?up|sped up|acoustic|unplugged|demo|a cappella|8d|orchestral|extended|radio edit)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return true;
        }

        if (Regex.IsMatch(
                text,
                @"\b(cover version|cover by|remix(ed)?|instrumental|karaoke|nightcore|slowed|reverb|speed up|sped up|acoustic version|unplugged|demo version|a cappella|8d audio|orchestral version|extended mix|radio edit)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return true;
        }

        return text.Contains("(live", StringComparison.Ordinal)
               || text.Contains("- live", StringComparison.Ordinal)
               || text.Contains(" live version", StringComparison.Ordinal);
    }

    private static int TitleMatchScore(string candidateTitle, string wantedTitle)
    {
        if (string.Equals(candidateTitle, wantedTitle, StringComparison.Ordinal))
        {
            return 100;
        }

        var shorter = Math.Min(candidateTitle.Length, wantedTitle.Length);
        if (shorter >= 3
            && (candidateTitle.Contains(wantedTitle, StringComparison.Ordinal)
                || wantedTitle.Contains(candidateTitle, StringComparison.Ordinal)))
        {
            return 75;
        }

        if (shorter >= 5)
        {
            var allowed = Math.Max(1, Math.Max(candidateTitle.Length, wantedTitle.Length) / 10);
            if (LevenshteinDistance(candidateTitle, wantedTitle) <= allowed)
            {
                return 50;
            }
        }

        return 0;
    }

    private static int LevenshteinDistance(string left, string right)
    {
        if (left.Length == 0)
        {
            return right.Length;
        }

        if (right.Length == 0)
        {
            return left.Length;
        }

        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static string NormalizeMatch(string? value) =>
        new string((value ?? string.Empty)
            .ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .ToArray());

    public async Task<string> GetPlaybackFileAsync(
        VkAudioTrack track,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (IsYandexTrack(track))
        {
            // Для Яндекс-трека сначала получаем свежую прямую ссылку,
            // иначе VK-загрузчик может получить пустой URL. Если ссылка уже
            // получена и это чистая VK-версия, повторный поиск не нужен.
            // EnsurePlayable уже вызывался при старте трека. Повторяем только
            // если прямой ссылки нет (например, после восстановления сессии).
            if (string.IsNullOrWhiteSpace(track.Url))
            {
                track = await EnsurePlayableAsync(track, cancellationToken).ConfigureAwait(true);
            }
        }

        return await _service
            .PreparePlaybackFileAsync(track, progress, cancellationToken)
            .ConfigureAwait(true);
    }

    private async Task OpenYandexArtistAsync(
        VkAudioTrack track,
        string? explicitArtistName)
    {
        if (_yandexService is null)
        {
            return;
        }

        var artistName = string.IsNullOrWhiteSpace(explicitArtistName)
            ? ResolveArtistName(track)
            : explicitArtistName.Trim();
        var generation = ++_artistGeneration;
        SelectedArtist = new VkArtistInfo { Name = artistName };
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        IsArtistOpen = true;
        IsArtistLoading = true;
        StatusText = "Ищем исполнителя в Яндекс Музыке…";
        try
        {
            var found = await _yandexService.SearchArtistAsync(artistName)
                .ConfigureAwait(true);
            if (generation != _artistGeneration)
            {
                return;
            }

            if (found is null)
            {
                StatusText = "Исполнитель не найден.";
                return;
            }

            // Если у Яндекса нет фото, берём его из VK.
            if (string.IsNullOrWhiteSpace(found.PhotoUrl) && IsAuthorized)
            {
                try
                {
                    var vk = await _service.SearchArtistAsync(found.Name).ConfigureAwait(true);
                    if (vk is not null)
                    {
                        found.PhotoUrl ??= vk.PhotoUrl;
                        found.BannerUrl ??= vk.BannerUrl ?? vk.PhotoUrl;
                        found.Description ??= vk.Description;
                    }
                }
                catch (Exception)
                {
                    // Фото необязательно.
                }
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            SelectedArtist = found;
            var artistId = long.TryParse(found.Id, out var parsedId) ? parsedId : 0;
            var albumsTask = _yandexService.GetArtistAlbumsAsync(artistId);
            var tracks = await _yandexService.GetArtistTracksAsync(artistId)
                .ConfigureAwait(true);
            if (generation != _artistGeneration)
            {
                return;
            }

            IReadOnlyList<VkAudioAlbum> albums = Array.Empty<VkAudioAlbum>();
            try
            {
                albums = await albumsTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Альбомы необязательны — треки уже загружены.
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            Replace(ArtistTracks, tracks);
            FillArtistAlbums(albums, tracks);
            Player.SyncCurrentFlags(ArtistTracks);
            OnPropertyChanged(nameof(HasArtistTracks));
            OnPropertyChanged(nameof(HasArtistPlaylists));
            OnPropertyChanged(nameof(HasArtistAlbums));
            StatusText = tracks.Count == 0
                ? "У исполнителя нет треков."
                : $"Треков: {tracks.Count}.";
        }
        catch (Exception ex)
        {
            ErrorText = "Яндекс Музыка: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            if (generation == _artistGeneration)
            {
                IsArtistLoading = false;
            }
        }
    }

    private void FillArtistAlbums(
        IReadOnlyList<VkAudioAlbum>? albums,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        var list = (albums ?? Array.Empty<VkAudioAlbum>())
            .Where(album => album.Id > 0)
            .GroupBy(album => album.Id)
            .Select(group => group.First())
            .ToList();
        if (list.Count == 0)
        {
            list = tracks
                .Select(track => track.Album)
                .Where(album => album is { Id: > 0 })
                .Select(album => album!)
                .GroupBy(album => album.Id)
                .Select(group => group.First())
                .ToList();
        }

        Replace(ArtistAlbums, list);
        OnPropertyChanged(nameof(HasArtistAlbums));
    }

    private void BackFromArtist()
    {
        _artistGeneration++;
        IsArtistOpen = false;
        IsArtistLoading = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
    }

    public async Task OpenArtistAsync(VkAudioTrack? track, string? explicitArtistName = null)
    {
        if (track is null)
        {
            return;
        }

        // Открываем страницу музыки, даже если клик пришёл из мини-плеера
        // на другой вкладке.
        _showMusicPage?.Invoke();
        IsPlaylistOpen = false;
        IsFriendPlaylistOpen = false;

        if (IsYandexTrack(track))
        {
            await OpenYandexArtistAsync(track, explicitArtistName);
            return;
        }

        var artistName = string.IsNullOrWhiteSpace(explicitArtistName)
            ? ResolveArtistName(track)
            : explicitArtistName.Trim();
        var generation = ++_artistGeneration;
        SelectedArtist = new VkArtistInfo
        {
            Name = artistName,
        };
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        IsArtistOpen = true;
        IsArtistLoading = true;

        try
        {
            VkArtistInfo? artist = null;
            try
            {
                artist = await _service.SearchArtistAsync(artistName).ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Поиск треков ниже всё равно попробует найти исполнителя по имени.
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            if (artist is not null)
            {
                // Если VK не отдал фото, ищем его в Яндексе.
                if (string.IsNullOrWhiteSpace(artist.PhotoUrl)
                    && IsYandexAuthorized
                    && _yandexService is not null)
                {
                    try
                    {
                        var yandexArtist = await _yandexService
                            .SearchArtistAsync(artistName)
                            .ConfigureAwait(true);
                        if (yandexArtist is not null)
                        {
                            artist.PhotoUrl ??= yandexArtist.PhotoUrl;
                            artist.BannerUrl ??= yandexArtist.BannerUrl ?? yandexArtist.PhotoUrl;
                            artist.Description ??= yandexArtist.Description;
                        }
                    }
                    catch (Exception)
                    {
                        // Фото необязательно.
                    }
                }

                artist.BannerUrl ??= artist.PhotoUrl ?? SelectedArtist?.BannerUrl;
                artist.PhotoUrl ??= SelectedArtist?.PhotoUrl;
                artist.Name = string.IsNullOrWhiteSpace(artist.Name) ? artistName : artist.Name;
                SelectedArtist = artist;
            }
            else if (IsYandexAuthorized && _yandexService is not null)
            {
                try
                {
                    var yandexArtist = await _yandexService
                        .SearchArtistAsync(artistName)
                        .ConfigureAwait(true);
                    if (yandexArtist is not null)
                    {
                        SelectedArtist = yandexArtist;
                    }
                }
                catch (Exception)
                {
                    // Остаётся буква-заглушка.
                }
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            var tracksTask = _service.GetArtistTracksAsync(artist?.Id ?? "", artistName, 100, 0);
            var playlistsTask = _service.GetArtistPlaylistsAsync(artistName, artist?.Id ?? "");
            IReadOnlyList<VkAudioTrack> tracks = Array.Empty<VkAudioTrack>();
            IReadOnlyList<VkPlaylist> playlists = Array.Empty<VkPlaylist>();
            try
            {
                tracks = await tracksTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Оставляем пустой список треков.
            }

            try
            {
                playlists = await playlistsTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Оставляем пустой список плейлистов.
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            Replace(ArtistTracks, tracks);
            Replace(ArtistPlaylists, playlists);
            FillArtistAlbums(null, tracks);
            Player.SyncCurrentFlags(ArtistTracks);
            OnPropertyChanged(nameof(HasArtistTracks));
            OnPropertyChanged(nameof(HasArtistPlaylists));
            OnPropertyChanged(nameof(HasArtistAlbums));
        }
        catch (Exception)
        {
            if (generation == _artistGeneration)
            {
                ArtistTracks.Clear();
                ArtistPlaylists.Clear();
                ArtistAlbums.Clear();
                OnPropertyChanged(nameof(HasArtistTracks));
                OnPropertyChanged(nameof(HasArtistPlaylists));
                OnPropertyChanged(nameof(HasArtistAlbums));
            }
        }
        finally
        {
            if (generation == _artistGeneration)
            {
                IsArtistLoading = false;
            }
        }
    }

    private static string ResolveArtistName(VkAudioTrack track)
    {
        var main = track.MainArtists?
            .FirstOrDefault(artist => !string.IsNullOrWhiteSpace(artist.Name))?
            .Name;
        var name = !string.IsNullOrWhiteSpace(main) ? main : track.Artist;
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Исполнитель";
        }

        foreach (var separator in new[] { ",", "&", " feat.", " feat ", " при уч." })
        {
            var index = name.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                name = name[..index];
                break;
            }
        }

        return name.Trim();
    }

    public IReadOnlyList<VkAudioTrack> EditorFavorites => Favorites;

    public async Task<IReadOnlyList<VkAudioTrack>> SearchForEditorAsync(string query)
    {
        if (IsYandexService && _yandexService is not null)
        {
            return await _yandexService.SearchAsync(query).ConfigureAwait(true);
        }

        return await _service.SearchAsync(query, 50).ConfigureAwait(true);
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetPlaylistTracksForEditorAsync(VkPlaylist playlist)
    {
        if (IsYandexService && _yandexService is not null)
        {
            return await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
        }

        return await LoadAllVkPlaylistTracksAsync(playlist).ConfigureAwait(true);
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadAllVkPlaylistTracksAsync(
        VkPlaylist playlist)
    {
        var all = new List<VkAudioTrack>();
        var offset = 0;
        for (var pageIndex = 0; pageIndex < 100; pageIndex++)
        {
            var page = await _service
                .GetPlaylistTracksAsync(playlist, 100, offset)
                .ConfigureAwait(true);
            if (page.Count == 0)
            {
                break;
            }

            var before = all.Count;
            all.AddRange(page);
            if (all.Count == before)
            {
                break;
            }

            offset += page.Count;
            if (all.Count >= 5000)
            {
                break;
            }

            await Task.Delay(150).ConfigureAwait(true);
        }

        return all;
    }

    public async Task<bool> SavePlaylistAsync(
        VkPlaylist? existing,
        string title,
        string? coverPath,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        if (!IsLibraryAuthorized || string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (IsYandexService)
        {
            return await SaveYandexPlaylistAsync(existing, title, coverPath, tracks)
                .ConfigureAwait(true);
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            if (existing is null)
            {
                var created = await _service
                    .CreatePlaylistAsync(_settings.VkUserId, title.Trim())
                    .ConfigureAwait(true);
                if (created is null)
                {
                    ErrorText = "Не удалось создать плейлист VK.";
                    return false;
                }

                if (tracks.Count > 0)
                {
                    await _service.AddToPlaylistAsync(created, tracks).ConfigureAwait(true);
                }

                created.Count = tracks.Count;
                created.IsOwn = true;
                created.AuthorId = _settings.VkUserId;
                created.AuthorName = UserDisplayName;
                created.LocalPhotoPath = coverPath;
                Playlists.Insert(0, created);
                _playlistsRaw.Insert(0, created);
                existing = created;
            }
            else
            {
                if (!string.Equals(existing.Title, title.Trim(), StringComparison.Ordinal))
                {
                    await _service
                        .EditPlaylistTitleAsync(existing, title.Trim())
                        .ConfigureAwait(true);
                    existing.Title = title.Trim();
                }

                var current = await LoadAllVkPlaylistTracksAsync(existing)
                    .ConfigureAwait(true);
                var currentKeys = new HashSet<string>(
                    current.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var wantedKeys = new HashSet<string>(
                    tracks.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var missing = tracks.Where(track => !currentKeys.Contains(track.Key)).ToList();
                if (missing.Count > 0)
                {
                    await _service.AddToPlaylistAsync(existing, missing).ConfigureAwait(true);
                }

                var extra = current.Where(track => !wantedKeys.Contains(track.Key)).ToList();
                if (extra.Count > 0)
                {
                    await _service.RemoveFromPlaylistAsync(existing, extra).ConfigureAwait(true);
                }

                existing.Count = tracks.Count;
            }

            existing.LocalPhotoPath = coverPath;
            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                _settings.Extra["playlist_cover_" + existing.OwnerId + "_" + existing.Id] =
                    JsonSerializer.SerializeToElement(coverPath);
            }
            else
            {
                _settings.Extra.Remove("playlist_cover_" + existing.OwnerId + "_" + existing.Id);
            }

            Save();
            PlaylistsView.Refresh();
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(PlaylistsEmptyText));
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось сохранить плейлист: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> SaveYandexPlaylistAsync(
        VkPlaylist? existing,
        string title,
        string? coverPath,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        if (_yandexService is null)
        {
            return false;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            if (existing is null)
            {
                var created = await _yandexService.CreatePlaylistAsync(title)
                    .ConfigureAwait(true);
                if (created is null)
                {
                    ErrorText = "Не удалось создать плейлист Яндекса.";
                    return false;
                }

                if (tracks.Count > 0)
                {
                    await _yandexService.AddToPlaylistAsync(created, tracks)
                        .ConfigureAwait(true);
                }

                created.Count = tracks.Count;
                created.LocalPhotoPath = coverPath;
                _playlistsRaw.Insert(0, created);
                ApplyPlaylistOrder();
                existing = created;
            }
            else
            {
                if (!string.Equals(existing.Title, title.Trim(), StringComparison.Ordinal))
                {
                    if (await _yandexService.RenamePlaylistAsync(existing, title.Trim())
                            .ConfigureAwait(true))
                    {
                        existing.Title = title.Trim();
                    }
                }

                var current = await _yandexService.GetPlaylistTracksAsync(existing)
                    .ConfigureAwait(true);
                var currentKeys = new HashSet<string>(
                    current.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var wantedKeys = new HashSet<string>(
                    tracks.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var missing = tracks
                    .Where(track => !currentKeys.Contains(track.Key))
                    .ToList();
                if (missing.Count > 0)
                {
                    await _yandexService.AddToPlaylistAsync(existing, missing)
                        .ConfigureAwait(true);
                }

                var extra = current
                    .Where(track => !wantedKeys.Contains(track.Key))
                    .ToList();
                if (extra.Count > 0)
                {
                    await _yandexService.RemoveFromPlaylistAsync(existing, extra)
                        .ConfigureAwait(true);
                }

                existing.Count = tracks.Count;
            }

            existing.LocalPhotoPath = coverPath;
            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                _settings.Extra["playlist_cover_" + existing.OwnerId + "_" + existing.Id] =
                    JsonSerializer.SerializeToElement(coverPath);
            }
            else
            {
                _settings.Extra.Remove("playlist_cover_" + existing.OwnerId + "_" + existing.Id);
            }

            _yandexPlaylistsSnapshot.Clear();
            _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
            _yandexSnapshotReady = true;
            Save();
            PlaylistsView.Refresh();
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(PlaylistsEmptyText));
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось сохранить плейлист: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> DeletePlaylistAsync(VkPlaylist? playlist)
    {
        if (playlist is null || !IsLibraryAuthorized)
        {
            return false;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var deleted = IsYandexService
                ? _yandexService is not null
                  && await _yandexService.DeletePlaylistAsync(playlist).ConfigureAwait(true)
                : await _service.DeletePlaylistAsync(playlist).ConfigureAwait(true);
            if (!deleted)
            {
                ErrorText = "Не удалось удалить плейлист.";
                return false;
            }

            RemovePlaylistStorage(playlist);
            _playlistsRaw.Remove(playlist);
            if (IsYandexService)
            {
                _yandexPlaylistsSnapshot.Remove(playlist);
            }
            else
            {
                _vkPlaylistsSnapshot.Remove(playlist);
            }

            ApplyPlaylistOrder();
            Save();
            PlaylistsView.Refresh();
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(PlaylistsEmptyText));
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось удалить плейлист: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CopyTrackLink(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            var link = string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                ? $"https://music.yandex.ru/track/{track.Id}"
                : $"https://vk.com/audio{track.OwnerId}_{track.Id}";
            Clipboard.SetText(link);
            StatusText = "Ссылка на трек скопирована.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось скопировать ссылку: " + ex.Message;
        }
    }

    private static Window? ActiveWindow =>
        Application.Current?.Windows
            .OfType<Window>()
            .FirstOrDefault(window => window.IsActive)
        ?? Application.Current?.MainWindow;

    public async Task<(string? Text, bool Synced)> GetLyricsAsync(
        VkAudioTrack? track,
        CancellationToken cancellationToken = default)
    {
        if (track is null)
        {
            return (null, false);
        }

        try
        {
            if (string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                && _yandexService is not null)
            {
                try
                {
                    var result = await _yandexService
                        .GetLyricsAsync(track, cancellationToken)
                        .ConfigureAwait(true);
                    if (!string.IsNullOrWhiteSpace(result.Text))
                    {
                        return (result.Text, result.IsSynced);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Один источник не должен обрывать всю цепочку.
                }

                // В Яндексе текста нет — пробуем найти его в VK.
                if (IsAuthorized)
                {
                    try
                    {
                        var vk = await FindLyricsMatchAsync(track, cancellationToken)
                            .ConfigureAwait(true);
                        if (vk is not null)
                        {
                            var vkLines = await _service
                                .GetLyricsAsync(vk, cancellationToken)
                                .ConfigureAwait(true);
                            var vkText = string.Join(Environment.NewLine, vkLines);
                            if (!string.IsNullOrWhiteSpace(vkText))
                            {
                                return (vkText, IsSyncedLyricText(vkText));
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // Идём дальше к внешнему fallback.
                    }
                }

                return await TryFallbackLyricsAsync(track, cancellationToken)
                    .ConfigureAwait(true);
            }

            // Яндекс-трек нельзя отправлять в VK-поиск текста: у него чужие
            // числовые ID. Если сервис недоступен — только внешний fallback.
            if (IsYandexTrack(track))
            {
                return await TryFallbackLyricsAsync(track, cancellationToken)
                    .ConfigureAwait(true);
            }

            // 1. Официальный текст VK. Обычно без таймкодов, но если VK
            // вернул LRC — сразу используем его как караоке.
            string? vkPlain = null;
            try
            {
                var lines = await _service
                    .GetLyricsAsync(track, cancellationToken)
                    .ConfigureAwait(true);
                var linesText = string.Join(Environment.NewLine, lines);
                if (!string.IsNullOrWhiteSpace(linesText))
                {
                    if (IsSyncedLyricText(linesText))
                    {
                        return (linesText, true);
                    }

                    vkPlain = linesText;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Пробуем Яндекс и внешние базы.
            }

            // 2. Внешние синхронизированные базы запускаем параллельно
            //    с поиском Яндекс-версии.
            var externalTask = ExternalLyricsService.GetLyricsAsync(
                track.DisplayArtist,
                track.DisplayTitle,
                track.Duration,
                cancellationToken);

            // 3. Яндекс-версия того же трека: FkCensor, официальный LRC
            //    и внешние базы по схеме Яндекса.
            string? yandexPlain = null;
            if (IsYandexAuthorized && _yandexService is not null)
            {
                try
                {
                    var yandex = await FindYandexLyricsMatchAsync(track, cancellationToken)
                        .ConfigureAwait(true);
                    if (yandex is not null)
                    {
                        var result = await _yandexService
                            .GetLyricsAsync(yandex, cancellationToken)
                            .ConfigureAwait(true);
                        if (!string.IsNullOrWhiteSpace(result.Text))
                        {
                            if (result.IsSynced)
                            {
                                return (result.Text, true);
                            }

                            yandexPlain = result.Text;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Идём к внешним базам.
                }
            }

            // 4. Прямой запрос в LRCLIB/Musixmatch для VK-трека.
            try
            {
                var external = await externalTask.ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(external.Text))
                {
                    if (external.Synced)
                    {
                        return (external.Text, true);
                    }

                    vkPlain ??= external.Text;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Остаётся обычный текст.
            }

            // 5. Обычный текст: VK, затем Яндекс, затем Genius/lyrics.ovh.
            if (vkPlain is not null)
            {
                return (vkPlain, false);
            }

            if (yandexPlain is not null)
            {
                return (yandexPlain, false);
            }

            return await TryFallbackLyricsAsync(track, cancellationToken)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private static readonly Regex SyncedLyricsRegex = new(
        @"\[\d{1,2}:\d{2}(?:[.:]\d{1,3})?\]",
        RegexOptions.Compiled);

    private static bool IsSyncedLyricText(string text) =>
        SyncedLyricsRegex.Matches(text).Count >= 2;

    private static async Task<(string? Text, bool Synced)> TryFallbackLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        try
        {
            var fallback = await LyricsFallbackService
                .GetLyricsAsync(
                    track.DisplayArtist,
                    track.DisplayTitle,
                    cancellationToken)
                .ConfigureAwait(true);
            return (string.IsNullOrWhiteSpace(fallback) ? null : fallback, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private async Task<VkAudioTrack?> FindLyricsMatchAsync(
        VkAudioTrack source,
        CancellationToken cancellationToken)
    {
        var results = await _service
            .SearchAsync(
                $"{source.DisplayArtist} {source.DisplayTitle}",
                10,
                0,
                cancellationToken)
            .ConfigureAwait(true);
        return results.FirstOrDefault(candidate => IsLyricsMatch(candidate, source));
    }

    private async Task<VkAudioTrack?> FindYandexLyricsMatchAsync(
        VkAudioTrack source,
        CancellationToken cancellationToken)
    {
        if (_yandexService is null)
        {
            return null;
        }

        var results = await _yandexService
            .SearchAsync(
                $"{source.DisplayArtist} {source.DisplayTitle}",
                10,
                cancellationToken)
            .ConfigureAwait(true);
        return results.FirstOrDefault(candidate => IsLyricsMatch(candidate, source));
    }

    private static bool IsLyricsMatch(VkAudioTrack candidate, VkAudioTrack source)
    {
        var candidateTitle = NormalizeMatch(candidate.DisplayTitle);
        var sourceTitle = NormalizeMatch(source.DisplayTitle);
        if (candidateTitle.Length == 0 || sourceTitle.Length == 0)
        {
            return false;
        }

        var related = candidateTitle == sourceTitle
                      || candidateTitle.Contains(sourceTitle)
                      || sourceTitle.Contains(candidateTitle);
        if (!related)
        {
            return false;
        }

        var candidateArtist = NormalizeMatch(candidate.DisplayArtist);
        var sourceArtist = NormalizeMatch(source.DisplayArtist);
        if (candidateArtist.Length > 0
            && sourceArtist.Length > 0
            && !candidateArtist.Contains(sourceArtist)
            && !sourceArtist.Contains(candidateArtist))
        {
            return false;
        }

        return source.Duration <= 0
               || candidate.Duration <= 0
               || Math.Abs(candidate.Duration - source.Duration) <= 3;
    }

    public async Task AddToPlaylistAsync(VkAudioTrack? track)
    {
        if (track is null || !IsLibraryAuthorized)
        {
            return;
        }

        if (IsYandexTrack(track) != IsYandexService)
        {
            StatusText = "Переключитесь в сервис, из которого играет трек.";
            return;
        }

        var picker = new MusicPlaylistPickerWindow(
            Playlists,
            IsVkService ? "VK" : "Яндекс Музыки")
        {
            Owner = ActiveWindow,
        };
        if (picker.ShowDialog() != true)
        {
            return;
        }

        if (picker.CreateRequested)
        {
            var editor = new PlaylistEditorWindow(this, null, track)
            {
                Owner = ActiveWindow,
            };
            editor.ShowDialog();
            return;
        }

        if (picker.SelectedPlaylist is not { } playlist)
        {
            return;
        }

        try
        {
            if (IsYandexTrack(track) && _yandexService is not null)
            {
                var ok = await _yandexService
                    .AddToPlaylistAsync(playlist, new[] { track })
                    .ConfigureAwait(true);
                if (!ok)
                {
                    ErrorText = "Яндекс Музыка не приняла трек в плейлист.";
                    return;
                }
            }
            else
            {
                await _service.AddToPlaylistAsync(playlist, track).ConfigureAwait(true);
                playlist.Count++;
            }

            SetPlaylistTrackThumb(playlist, track.ThumbUrl);
            StatusText = "Трек добавлен в плейлист.";
            _ = MirrorTrackAddAsync(track, PlaylistStorageKey(playlist));
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить трек в плейлист: " + ex.Message;
        }
    }

    private async Task OpenAlbumAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        var album = track.Album ?? new VkAudioAlbum { Title = track.DisplayTitle };
        IReadOnlyList<VkAudioTrack> tracks = Array.Empty<VkAudioTrack>();
        if (album.Id != 0)
        {
            try
            {
                tracks = string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                         && _yandexService is not null
                    ? await _yandexService.GetAlbumTracksAsync(album).ConfigureAwait(true)
                    : await _service
                        .GetAlbumTracksAsync(
                            album.OwnerId != 0 ? album.OwnerId : track.OwnerId,
                            album.Id,
                            album.AccessKey)
                        .ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Покажем хотя бы текущий трек.
            }
        }

        if (tracks.Count == 0)
        {
            tracks = new[] { track };
        }

        var window = new AlbumWindow(album, tracks, Player)
        {
            Owner = ActiveWindow,
        };
        window.ShowDialog();
    }

    private async Task OpenAlbumAsync(VkAudioAlbum? album)
    {
        if (album is null || album.Id <= 0)
        {
            return;
        }

        IReadOnlyList<VkAudioTrack> tracks = Array.Empty<VkAudioTrack>();
        try
        {
            if (IsYandexService && _yandexService is not null)
            {
                tracks = await _yandexService.GetAlbumTracksAsync(album).ConfigureAwait(true);
            }
            else
            {
                tracks = await _service
                    .GetAlbumTracksAsync(album.OwnerId, album.Id, album.AccessKey)
                    .ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // Если альбом не загрузился, показываем пустое окно.
        }

        new AlbumWindow(album, tracks, Player)
        {
            Owner = ActiveWindow,
        }.ShowDialog();
    }

    private async Task CreatePlaylistAsync()
    {
        try
        {
            new PlaylistEditorWindow(this, null, null)
            {
                Owner = ActiveWindow,
            }.ShowDialog();
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось открыть редактор плейлиста: " + ex.Message;
        }

        await Task.CompletedTask;
    }

    private async Task EditPlaylistAsync(VkPlaylist? playlist)
    {
        if (playlist is null)
        {
            return;
        }

        try
        {
            new PlaylistEditorWindow(this, playlist, null)
            {
                Owner = ActiveWindow,
            }.ShowDialog();
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось открыть редактор плейлиста: " + ex.Message;
        }

        await Task.CompletedTask;
    }

    public Task AddTrackToFavoritesAsync(VkAudioTrack track) => AddTrackAsync(track);

    public Task RemoveTrackFromFavoritesAsync(VkAudioTrack track) => RemoveTrackAsync(track);

    public async Task AddTrackToPlaylistAsync(VkPlaylist playlist, VkAudioTrack track)
    {
        if (!IsLibraryAuthorized || playlist is null || track is null || IsBusy)
        {
            return;
        }

        if (IsYandexTrack(track) != IsYandexService)
        {
            StatusText = "Переключитесь в сервис, из которого играет трек.";
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = $"Добавляю в «{playlist.Title}»…";
        try
        {
            if (IsYandexTrack(track) && _yandexService is not null)
            {
                var ok = await _yandexService
                    .AddToPlaylistAsync(playlist, new[] { track })
                    .ConfigureAwait(true);
                if (!ok)
                {
                    ErrorText = "Яндекс Музыка не приняла трек в плейлист.";
                    return;
                }
            }
            else
            {
                await _service.AddToPlaylistAsync(playlist, track);
                playlist.Count++;
            }

            SetPlaylistTrackThumb(playlist, track.ThumbUrl);
            StatusText = $"«{track.DisplayArtist} — {track.DisplayTitle}» добавлен в «{playlist.Title}».";
            _ = MirrorTrackAddAsync(track, PlaylistStorageKey(playlist));
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить в плейлист: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshRecommendationsAsync()
    {
        if (!IsLibraryAuthorized || _recommendationsLoading)
        {
            return;
        }

        _recommendationsLoaded = false;
        await LoadRecommendationsAsync();
    }

    private async Task LoadRecommendationsAsync()
    {
        if (IsYandexService)
        {
            await LoadYandexRecommendationsAsync();
            return;
        }

        if (!IsAuthorized || _recommendationsLoading)
        {
            return;
        }

        var userId = _settings.VkUserId > 0 ? _settings.VkUserId : _vkUserCache?.Id ?? 0;
        if (userId <= 0)
        {
            return;
        }

        _recommendationsLoading = true;
        var recommendationGeneration = _serviceGeneration;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Собираю рекомендации…";
        try
        {
            async Task<IReadOnlyList<VkAudioTrack>> SafeLoad(
                int offset,
                int count,
                string? target = null)
            {
                try
                {
                    return await _service
                        .GetRecommendationsAsync(userId, count, offset, target)
                        .ConfigureAwait(true);
                }
                catch (VkApiException)
                {
                    return Array.Empty<VkAudioTrack>();
                }
            }

            var poolTask = SafeLoad(0, 100);
            var similarTask = SafeLoad(0, 20, "similar");
            await Task.WhenAll(poolTask, similarTask).ConfigureAwait(true);
            if (recommendationGeneration != _serviceGeneration || !IsVkService)
            {
                return;
            }

            var pool = await poolTask.ConfigureAwait(true);
            var similar = await similarTask.ConfigureAwait(true);
            var chunkSize = Math.Max(1, (pool.Count + 4) / 5);
            var first = pool.Take(chunkSize).ToList();
            var second = pool.Skip(chunkSize).Take(chunkSize).ToList();
            var third = pool.Skip(chunkSize * 2).Take(chunkSize).ToList();
            var fifth = pool.Skip(chunkSize * 4).Take(chunkSize).ToList();
            var fourth = similar.Count > 0
                ? similar
                : pool.Skip(chunkSize * 3).Take(chunkSize).ToList();

            var categories = new List<MusicRecommendation>();
            AddRecommendation(categories, "Для тебя", first);
            AddRecommendation(categories, "Открытия", second);
            AddRecommendation(categories, "Новые имена", FilterNewArtists(third));

            var seed = Player.Current?.Title;
            var similarTitle = string.IsNullOrWhiteSpace(seed)
                ? "Похоже на избранное"
                : $"Похоже на «{seed}»";
            AddRecommendation(categories, similarTitle, fourth);
            AddRecommendation(categories, "Вечерний микс", fifth);

            Replace(Recommendations, categories);
            OnPropertyChanged(nameof(HasRecommendations));
            _recommendationsLoaded = categories.Count > 0;
            StatusText = categories.Count > 0
                ? "Рекомендации готовы."
                : "Пока нет рекомендаций.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить рекомендации: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _recommendationsLoading = false;
            IsBusy = false;
        }
    }

    private IReadOnlyList<VkAudioTrack> FilterNewArtists(IReadOnlyList<VkAudioTrack> tracks)
    {
        if (tracks.Count == 0)
        {
            return tracks;
        }

        var known = new HashSet<string>(
            Favorites
                .Select(track => track.Artist)
                .Where(artist => !string.IsNullOrWhiteSpace(artist)),
            StringComparer.OrdinalIgnoreCase);
        var filtered = tracks
            .Where(track => !known.Contains(track.Artist))
            .ToList();
        return filtered.Count >= 5 ? filtered : tracks;
    }

    private async Task StartYandexWaveAsync(string? key)
    {
        if (!IsYandexAuthorized || _yandexService is null || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        IsWaveOpen = false;
        IsWavePlaylistOpen = false;
        ErrorText = string.Empty;
        StatusText = "Собираем волну…";
        var generation = _serviceGeneration;
        try
        {
            IReadOnlyList<VkAudioTrack> tracks;
            if (string.Equals(key, "likes", StringComparison.Ordinal))
            {
                // My Wave is built from the account's likes and produces similar tracks,
                // instead of replaying the same one or two liked tracks.
                tracks = await _yandexService.GetWaveTracksAsync("user:onyourwave", 30)
                    .ConfigureAwait(true);
                if (tracks.Count == 0)
                {
                    var liked = await _yandexService.GetLikedTracksAsync(200, 0)
                        .ConfigureAwait(true);
                    if (liked.Count > 0)
                    {
                        tracks = await _yandexService
                            .GetWaveTracksAsync($"track:{liked[0].Id}", 30)
                            .ConfigureAwait(true);
                        if (tracks.Count == 0)
                        {
                            tracks = liked;
                        }
                    }
                }
            }
            else
            {
                tracks = await _yandexService.GetWaveTracksAsync(key, 30).ConfigureAwait(true);
            }

            tracks = Shuffle(tracks);
            if (generation != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            if (tracks.Count == 0)
            {
                StatusText = "Волна не вернула треки.";
                return;
            }

            foreach (var track in tracks)
            {
                track.Service = "yandex";
            }

            SetActiveSection("queue");
            Player.PlayQueue(tracks, tracks[0]);
            StatusText = $"Волна: {tracks.Count} треков.";
        }
        catch (Exception ex)
        {
            ErrorText = "Волна: " + ex.Message;
            StatusText = string.Empty;
        }
    }

    private async Task StartYandexPlaylistWaveAsync(VkPlaylist? playlist)
    {
        if (!IsYandexAuthorized || _yandexService is null || playlist is null)
        {
            return;
        }

        IsWaveOpen = false;
        IsWavePlaylistOpen = false;
        ErrorText = string.Empty;
        StatusText = "Собираем волну по плейлисту…";
        var generation = _serviceGeneration;
        try
        {
            var playlistTracks = await _yandexService
                .GetPlaylistTracksAsync(playlist)
                .ConfigureAwait(true);
            if (playlistTracks.Count == 0)
            {
                StatusText = "В плейлисте нет треков.";
                return;
            }

            var seed = playlistTracks[Random.Shared.Next(playlistTracks.Count)];
            var tracks = await _yandexService
                .GetWaveTracksAsync($"track:{seed.Id}", 30)
                .ConfigureAwait(true);
            if (tracks.Count == 0)
            {
                tracks = Shuffle(playlistTracks);
            }

            if (generation != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            foreach (var track in tracks)
            {
                track.Service = "yandex";
            }

            SetActiveSection("queue");
            Player.PlayQueue(tracks, tracks[0]);
            StatusText = $"Волна по плейлисту «{playlist.Title}»: {tracks.Count} треков.";
        }
        catch (Exception ex)
        {
            ErrorText = "Волна по плейлисту: " + ex.Message;
            StatusText = string.Empty;
        }
    }

    private static IReadOnlyList<VkAudioTrack> Shuffle(IReadOnlyList<VkAudioTrack> tracks) =>
        tracks.OrderBy(_ => Random.Shared.Next()).ToList();

    private async Task LoadYandexRecommendationsAsync()
    {
        if (!IsYandexAuthorized || _yandexService is null || _recommendationsLoading)
        {
            return;
        }

        _recommendationsLoading = true;
        var recommendationGeneration = _serviceGeneration;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Собираем рекомендации Яндекс Музыки…";
        try
        {
            var service = _yandexService;
            var stations = new (string Station, string Title)[]
            {
                ("user:onyourwave", "Для тебя"),
                ("mood:happy", "Под хорошее настроение"),
                ("mood:calm", "Отдохнуть"),
                ("mood:discovery", "Открытия"),
                ("mood:energetic", "Энергичные"),
            };

            var tasks = stations
                .Select(item => service.GetWaveTracksAsync(item.Station, 15))
                .ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(true);
            if (recommendationGeneration != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            var categories = new List<MusicRecommendation>();
            for (var i = 0; i < stations.Length; i++)
            {
                AddRecommendation(categories, stations[i].Title, await tasks[i].ConfigureAwait(true));
            }

            Replace(Recommendations, categories);
            OnPropertyChanged(nameof(HasRecommendations));
            _recommendationsLoaded = categories.Count > 0;
            StatusText = categories.Count > 0
                ? "Рекомендации готовы."
                : "Нет рекомендаций.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить рекомендации: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _recommendationsLoading = false;
            IsBusy = false;
        }
    }

    private static void AddRecommendation(
        List<MusicRecommendation> categories,
        string title,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        var unique = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
        {
            if (!string.IsNullOrWhiteSpace(track.Key) && seen.Add(track.Key))
            {
                unique.Add(track);
                if (unique.Count >= 20)
                {
                    break;
                }
            }
        }

        if (unique.Count == 0)
        {
            return;
        }

        var artists = unique
            .Select(track => track.Artist)
            .Where(artist => !string.IsNullOrWhiteSpace(artist))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var visible = artists.Take(2).ToList();
        var more = Math.Max(0, artists.Count - visible.Count);
        var subtitle = string.Join(", ", visible) + (more > 0 ? $" и ещё {more}" : string.Empty);
        if (subtitle.Length == 0)
        {
            subtitle = $"{unique.Count} треков";
        }

        categories.Add(new MusicRecommendation(
            title,
            subtitle,
            unique[0].ThumbUrl,
            unique));
    }

    private void OpenRecommendation(MusicRecommendation? recommendation)
    {
        if (recommendation is null || recommendation.Tracks.Count == 0)
        {
            return;
        }

        SelectedRecommendation = recommendation;
        IsRecommendationOpen = true;
        SyncCurrentTrackHighlight();
    }

    private void BackToRecommendations()
    {
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
    }

    private void SelectSection(string? key)
    {
        if (key is not ("favorites" or "playlists" or "friends" or "recommendations" or "top100"))
        {
            return;
        }

        SetActiveSection(key);
    }

    private void UpdateSectionSelection()
    {
        _favoritesSection.IsSelected = _activeSection == "favorites";
        _playlistsSection.IsSelected = _activeSection == "playlists";
        _friendsSection.IsSelected = _activeSection == "friends";
        _recommendationsSection.IsSelected = _activeSection == "recommendations";
        _top100Section.IsSelected = _activeSection == "top100";
    }

    private void Logout()
    {
        if (IsYandexService)
        {
            LogoutYandex();
            return;
        }

        LogoutInternal(string.Empty);
    }

    private void LogoutYandex()
    {
        _serviceGeneration++;
        _favoritesGeneration++;
        _playlistGeneration++;
        _searchGeneration++;
        IsSearchingTracks = false;
        _settings.YandexApiKey = string.Empty;
        _settings.YandexOAuth = string.Empty;
        _settings.YandexUserId = 0;
        _settings.YandexUserName = string.Empty;
        _settings.ResumeTrackJson = string.Empty;
        _settings.ResumePositionSeconds = 0;
        Save();

        _yandexService = null;
        _yandexSnapshotReady = false;
        _yandexUserCache = null;
        _yandexFavoritesSnapshot.Clear();
        _yandexPlaylistsSnapshot.Clear();
        IsLibraryLoading = false;
        YandexApiKeyInput = string.Empty;
        _favoritesSeen.Clear();
        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        Favorites.Clear();
        Playlists.Clear();
        SearchResults.Clear();
        PlaylistTracks.Clear();
        TrackRows.Clear();
        SearchRows.Clear();
        _filterTimer.Stop();
        _suggestionSuppressedFor = null;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        LibraryFilter = string.Empty;
        ClearSearchSuggestions();
        ClearFavoriteOverlays();
        _favoriteTogglesInFlight.Clear();
        Top100.Clear();
        Recommendations.Clear();
        MixTracks.Clear();
        _top100Loaded = false;
        _recommendationsLoaded = false;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        OnPropertyChanged(nameof(HasTop100));
        OnPropertyChanged(nameof(ShowTop100Empty));
        OnPropertyChanged(nameof(HasRecommendations));
        OnPropertyChanged(nameof(HasMixTracks));
        _playlistsRaw.Clear();
        _loaded = false;
        SelectedPlaylist = null;
        IsPlaylistOpen = false;
        SetYandexAuthorized(false);
        User = null;
        Player.Stop();
        StatusText = string.Empty;
        ErrorText = string.Empty;
        YandexAuthStatus = "Вы вышли из Яндекс Музыки.";
    }

    private void LogoutInternal(string message, bool clearSavedSession = false)
    {
        _favoritesGeneration++;
        _playlistGeneration++;
        _searchGeneration++;
        IsSearchingTracks = false;
        _friendsLoaded = false;
        _friendsLoading = false;
        _settings.VkTokenProtected = string.Empty;
        _settings.VkUserId = 0;
        _settings.VkUserName = string.Empty;
        _settings.ResumeTrackJson = string.Empty;
        _settings.ResumePositionSeconds = 0;
        if (clearSavedSession)
        {
            _settings.VkOAuthProtected = string.Empty;
            _settings.VkOAuthSavedAt = string.Empty;
        }

        _service = new VkMusicService(string.Empty, _clientKind);
        _serviceGeneration++;
        Save();
        OnPropertyChanged(nameof(HasSavedVkSession));
        OnPropertyChanged(nameof(SavedVkSessionText));

        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        _favoritesCacheLoaded = false;
        _favoritesCacheTask = null;
        Favorites.Clear();
        Playlists.Clear();
        SearchResults.Clear();
        PlaylistTracks.Clear();
        SearchRows.Clear();
        TrackRows.Clear();
        _filterTimer.Stop();
        _suggestionSuppressedFor = null;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        LibraryFilter = string.Empty;
        ClearSearchSuggestions();
        ClearFavoriteOverlays();
        _favoriteTogglesInFlight.Clear();
        MixTracks.Clear();
        Recommendations.Clear();
        _recommendationsLoaded = false;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        Friends.Clear();
        FriendFavorites.Clear();
        FriendPlaylists.Clear();
        FriendPlaylistTracks.Clear();
        _artistGeneration++;
        IsArtistOpen = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        Player.Stop();
        User = null;
        _userName = string.Empty;
        _vkUserCache = null;
        _vkSnapshotReady = false;
        _vkFavoritesSnapshot.Clear();
        _vkPlaylistsSnapshot.Clear();
        IsLibraryLoading = false;
        IsAuthorized = false;
        _loaded = false;
        SelectedPlaylist = null;
        IsPlaylistOpen = false;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        StatusText = string.Empty;
        ErrorText = message;
        OnPropertyChanged(nameof(HasFriends));
        OnPropertyChanged(nameof(HasFriendFavorites));
        OnPropertyChanged(nameof(HasFriendPlaylists));
        OnPropertyChanged(nameof(HasFriendPlaylistTracks));
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasPlaylists));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(HasMixTracks));
        OnPropertyChanged(nameof(HasVisibleFavorites));
        OnPropertyChanged(nameof(HasVisiblePlaylists));
        OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        OnPropertyChanged(nameof(FavoritesEmptyText));
        OnPropertyChanged(nameof(PlaylistsEmptyText));
        OnPropertyChanged(nameof(PlaylistTracksEmptyText));
        OnPropertyChanged(nameof(SearchEmptyText));
    }

    public void SaveVolume(double value)
    {
        _settings.MusicVolume = Math.Clamp(value, 0, 100);
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    /// <summary>Применяет сохранённую громкость микшера к новым аудиосессиям.</summary>
    public void SyncMixerVolume() => ProcessAudioVolume.Synchronize(_settings);

    public void ClearPlaybackState()
    {
        _settings.ResumeTrackJson = string.Empty;
        _settings.ResumePositionSeconds = 0;
        SaveSettings();
    }

    public void SavePlaybackState()
    {
        if (!_settings.ResumePlayback || Player.Current is not { } current)
        {
            return;
        }

        try
        {
            // Сохраняем идентичность трека и обложку, без тяжёлых
            // служебных данных, которые не нужны для восстановления.
            var snapshot = new VkAudioTrack
            {
                Id = current.Id,
                OwnerId = current.OwnerId,
                Artist = current.Artist,
                Title = current.Title,
                Duration = current.Duration,
                Service = current.Service,
                AccessKey = current.AccessKey,
                Album = current.Album,
                MainArtists = current.MainArtists,
                HasLyrics = current.HasLyrics,
                IsExplicit = current.IsExplicit,
                IsExplicitLegacy = current.IsExplicitLegacy,
                IsLocalDownload = current.IsLocalDownload,
            };
            _settings.ResumeTrackJson = JsonSerializer.Serialize(snapshot);
            var position = Player.SavedPositionSeconds;
            if (!double.IsFinite(position) || position < 0)
            {
                position = 0;
            }

            var duration = Player.DurationSeconds > 0
                ? Player.DurationSeconds
                : current.Duration;
            if (duration > 5)
            {
                position = Math.Min(position, duration - 3);
            }

            _settings.ResumePositionSeconds = Math.Max(0, position);
        }
        catch (Exception)
        {
            // Сохранение позиции не должно мешать выходу.
        }
    }

    public bool TryRestorePlaybackState(bool pause = true)
    {
        if (!_settings.ResumePlayback
            || string.IsNullOrWhiteSpace(_settings.ResumeTrackJson)
            || Player.Current is not null)
        {
            return false;
        }

        try
        {
            var json = _settings.ResumeTrackJson;
            var hasSavedService = json.Contains("\"service\"", StringComparison.OrdinalIgnoreCase);
            var track = JsonSerializer.Deserialize<VkAudioTrack>(json);
            if (track is null || track.Id <= 0)
            {
                _settings.ResumeTrackJson = string.Empty;
                _settings.ResumePositionSeconds = 0;
                return false;
            }

            if (!hasSavedService)
            {
                // Старые сохранения не содержали сервис — берём текущий.
                track.Service = string.Equals(
                    _settings.MusicService,
                    "yandex",
                    StringComparison.OrdinalIgnoreCase)
                    ? "yandex"
                    : "vk";
            }
            // Ссылка из прошлой сессии могла истечь — получаем свежую.
            track.Url = string.Empty;
            track.IsCensored = CensorBypassService.LooksCensored(
                track.Title,
                track.Album?.Title);
            var position = _settings.ResumePositionSeconds;
            if (!double.IsFinite(position) || position < 0)
            {
                position = 0;
            }

            if (track.Duration > 5)
            {
                position = Math.Min(position, track.Duration - 3);
            }

            Player.PlayResumedTrack(track, position, pause);
            return true;
        }
        catch (Exception)
        {
            // Повреждённая запись не должна мешать запуску.
            _settings.ResumeTrackJson = string.Empty;
            _settings.ResumePositionSeconds = 0;
            return false;
        }
    }

    public void SaveSettings() => Save();

    private void Save()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить настройки VK: " + ex.Message);
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    public bool HasFavorites => Favorites.Count > 0;
    public bool HasPlaylists => Playlists.Count > 0;
    public bool HasSearchResults => SearchResults.Count > 0;
    public bool HasPlaylistTracks => PlaylistTracks.Count > 0;
}



