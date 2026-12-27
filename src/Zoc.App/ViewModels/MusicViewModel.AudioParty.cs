using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Строка трека в окне выбора треков плейлиста (с галочкой).</summary>
public sealed class AudioPartyPlaylistTrackRow : ObservableObject
{
    private readonly Action? _selectionChanged;
    private bool _isSelected;

    public AudioPartyPlaylistTrackRow(VkAudioTrack track, bool isSelected, Action? selectionChanged)
    {
        Track = track;
        _isSelected = isSelected;
        _selectionChanged = selectionChanged;
        var title = track.DisplayTitle;
        Initial = string.IsNullOrWhiteSpace(title)
            ? "♪"
            : title.Trim().Substring(0, 1).ToUpperInvariant();
    }

    public VkAudioTrack Track { get; }
    public string Title => Track.DisplayTitle;
    public string Artist => Track.DisplayArtist;
    public string DurationText => Track.DurationText;
    public string CoverUrl => Track.ThumbUrl ?? string.Empty;
    public string Initial { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (Set(ref _isSelected, value))
            {
                _selectionChanged?.Invoke();
            }
        }
    }
}

/// <summary>Строка общей очереди комнаты «Аудиопати» для отображения в лобби.</summary>
public sealed class AudioPartyQueueRow : ObservableObject
{
    private bool _isCurrent;

    public AudioPartyQueueRow(string itemId, VkAudioTrack track, string addedBy)
    {
        ItemId = itemId;
        Track = track;
        AddedBy = addedBy;
        var title = track.DisplayTitle;
        Initial = string.IsNullOrWhiteSpace(title)
            ? "♪"
            : title.Trim().Substring(0, 1).ToUpperInvariant();
    }

    public string ItemId { get; }
    public VkAudioTrack Track { get; }
    public string AddedBy { get; }
    public string Initial { get; }
    public string Title => Track.DisplayTitle;
    public string Artist => Track.DisplayArtist;
    public string DurationText => Track.DurationText;
    public string CoverUrl => Track.ThumbUrl ?? string.Empty;
    public string AddedByText => string.IsNullOrWhiteSpace(AddedBy)
        ? string.Empty
        : "Добавил(а): " + AddedBy;
    public string ServiceLabel => string.Equals(Track.Service, "yandex", StringComparison.OrdinalIgnoreCase)
        ? "Яндекс"
        : "VK";

    public bool IsCurrent
    {
        get => _isCurrent;
        set => Set(ref _isCurrent, value);
    }
}

public sealed partial class MusicViewModel
{
    private static readonly string[] AudioPartyYandexMixStations =
    {
        "user:onyourwave",
        "mood:happy",
        "mood:calm",
        "mood:discovery",
        "mood:energetic",
    };

    // Сетевое состояние комнаты.
    private Dispatcher? _audioPartyDispatcher;
    private AudioPartyHost? _audioPartyHost;
    private AudioPartyClient? _audioPartyClient;
    private DispatcherTimer? _audioPartyHeartbeatTimer;
    private AudioPartyPlaybackState? _audioPartyState;
    private List<AudioPartyQueueItem> _audioPartyQueueItems = new();
    private Dictionary<string, VkAudioTrack> _audioPartyTrackCache = new(StringComparer.Ordinal);
    private string _audioPartyQueueSignature = string.Empty;
    private string? _audioPartyCurrentItemId;
    private string? _audioPartyPendingSelectKey;
    private long _audioPartyStateSyncedAtMs;
    private int _audioPartyParticipantsCount;
    private bool _audioPartyAttached;

    // Форма создания/подключения.
    private string _audioPartyNameInput = string.Empty;
    private string _audioPartyLoginInput = string.Empty;
    private string _audioPartyPasswordInput = string.Empty;
    private string _audioPartyAddressInput = string.Empty;
    private bool _audioPartyBusy;
    private string _audioPartyStatus = string.Empty;
    private string _audioPartyError = string.Empty;

    // Комната.
    private bool _isAudioPartyInRoom;
    private bool _isAudioPartyHost;
    private string _audioPartyRoomLogin = string.Empty;
    private string _audioPartyRoomDetails = string.Empty;
    private string _audioPartyRoomHint = string.Empty;

    // Picker треков/плейлистов/миксов.
    private string _audioPartyPickerKind = "search";
    private string _audioPartyPickerSource = "vk";
    private bool _isAudioPartyPickerLoading;
    private string _audioPartyPickerStatus = string.Empty;
    private string _audioPartyPickerError = string.Empty;
    private int _audioPartyPickerGeneration;
    private string _audioPartySearchQuery = string.Empty;
    private DispatcherTimer? _audioPartySearchTimer;
    private int _audioPartySearchGeneration;

    // Скан комнат в локальных сетях пользователя.
    private bool _audioPartyAllowLanJoin = true;
    private DispatcherTimer? _audioPartyScanTimer;
    private bool _audioPartyScanInFlight;
    private int _audioPartyScanGeneration;
    private string _audioPartyLanRoomsSignature = string.Empty;

    // Подтверждение закрытия комнаты и сохранение очереди.
    private bool _isAudioPartyClosePromptVisible;
    private string _audioPartyClosePromptText = string.Empty;
    private string _audioPartyClosePromptSaveText = "Сохранить и закрыть";

    // Любимые треки в picker: подгружаются страницами по мере прокрутки.
    private int _audioPartyFavoritesOffset;
    private bool _audioPartyFavoritesHasMore;
    private bool _audioPartyFavoritesLoadingMore;
    private int _audioPartyFavoritesTotal;
    private string _audioPartyFavoritesFilter = string.Empty;

    // Окно выбора треков плейлиста.
    private bool _isAudioPartyPlaylistWindowVisible;
    private string _audioPartyPlaylistWindowTitle = string.Empty;
    private bool _isAudioPartyPlaylistWindowLoading;
    private string _audioPartyPlaylistWindowStatus = string.Empty;
    private string _audioPartyPlaylistWindowError = string.Empty;
    private int _audioPartyPlaylistWindowGeneration;
    private VkPlaylist? _audioPartyPlaylistWindowPlaylist;
    private string _audioPartyPlaylistWindowSource = "vk";
    private int _audioPartyPlaylistWindowOffset;
    private bool _audioPartyPlaylistWindowHasMore;
    private string _audioPartyPlaylistWindowFilter = string.Empty;

    // Смена хоста и переподключение.
    private int _audioPartySession;

    private const double AudioPartyStateLatencyCompensationSeconds = 0.04;
    private const int AudioPartyReconnectWindowMs = 30000;
    private const int AudioPartyReconnectAttemptDelayMs = 900;
    private const int AudioPartySearchLimit = 30;
    private const int AudioPartyFavoritesPageSize = 100;
    private const int AudioPartyPlaylistPageSize = 100;
    private const int AudioPartyPlaylistMaxPages = 100;
    private const int AudioPartySavedRoomsLimit = 10;
    private const int AudioPartyHeartbeatIntervalMs = 300;

    public ObservableCollection<AudioPartyParticipant> AudioPartyParticipants { get; } = new();
    public RangeObservableCollection<AudioPartyQueueRow> AudioPartyQueue { get; } = new();
    public ObservableCollection<VkAudioTrack> AudioPartyPickerTracks { get; } = new();
    public ObservableCollection<VkPlaylist> AudioPartyPickerPlaylists { get; } = new();
    public ObservableCollection<MusicRecommendation> AudioPartyPickerMixes { get; } = new();
    public ObservableCollection<VkAudioTrack> AudioPartySearchResults { get; } = new();
    public ObservableCollection<AudioPartyLanRoom> AudioPartyLanRooms { get; } = new();
    public ObservableCollection<AudioPartySavedRoom> AudioPartySavedRooms { get; } = new();
    public ObservableCollection<AudioPartyPlaylistTrackRow> AudioPartyPlaylistWindowTracks { get; } = new();

    public bool IsAudioPartyService => SelectedService == MusicServiceKind.AudioParty;
    public bool IsAudioPartyVisible => IsAudioPartyService;
    public bool IsAudioPartyHomeVisible => IsAudioPartyVisible && !IsAudioPartyInRoom;
    public bool IsAudioPartyRoomVisible => IsAudioPartyVisible && IsAudioPartyInRoom;

    public string AudioPartyNameInput
    {
        get => _audioPartyNameInput;
        set => Set(ref _audioPartyNameInput, value);
    }

    public string AudioPartyLoginInput
    {
        get => _audioPartyLoginInput;
        set
        {
            if (Set(ref _audioPartyLoginInput, value))
            {
                OnPropertyChanged(nameof(AudioPartySavedRoomHint));
            }
        }
    }

    public bool HasAudioPartySavedRooms => AudioPartySavedRooms.Count > 0;

    public string AudioPartySavedRoomHint
    {
        get
        {
            var saved = FindSavedAudioPartyRoom(AudioPartyLoginInput);
            return saved is null || saved.TrackCount == 0
                ? string.Empty
                : $"Для этой комнаты сохранена очередь ({saved.TrackCount} {Plural(saved.TrackCount, "трек", "трека", "треков")}) — она восстановится при создании.";
        }
    }

    public bool IsAudioPartyClosePromptVisible
    {
        get => _isAudioPartyClosePromptVisible;
        private set => Set(ref _isAudioPartyClosePromptVisible, value);
    }

    public string AudioPartyClosePromptText
    {
        get => _audioPartyClosePromptText;
        private set => Set(ref _audioPartyClosePromptText, value);
    }

    public string AudioPartyClosePromptSaveText
    {
        get => _audioPartyClosePromptSaveText;
        private set => Set(ref _audioPartyClosePromptSaveText, value);
    }

    public bool IsAudioPartyPlaylistWindowVisible
    {
        get => _isAudioPartyPlaylistWindowVisible;
        private set => Set(ref _isAudioPartyPlaylistWindowVisible, value);
    }

    public string AudioPartyPlaylistWindowTitle
    {
        get => _audioPartyPlaylistWindowTitle;
        private set => Set(ref _audioPartyPlaylistWindowTitle, value);
    }

    public bool IsAudioPartyPlaylistWindowLoading
    {
        get => _isAudioPartyPlaylistWindowLoading;
        private set => Set(ref _isAudioPartyPlaylistWindowLoading, value);
    }

    public string AudioPartyPlaylistWindowStatus
    {
        get => _audioPartyPlaylistWindowStatus;
        private set => Set(ref _audioPartyPlaylistWindowStatus, value);
    }

    public string AudioPartyPlaylistWindowError
    {
        get => _audioPartyPlaylistWindowError;
        private set
        {
            if (Set(ref _audioPartyPlaylistWindowError, value))
            {
                OnPropertyChanged(nameof(HasAudioPartyPlaylistWindowError));
            }
        }
    }

    public bool HasAudioPartyPlaylistWindowError => !string.IsNullOrWhiteSpace(_audioPartyPlaylistWindowError);

    public bool HasAudioPartyPlaylistWindowTracks => AudioPartyPlaylistWindowTracks.Count > 0;

    /// <summary>
    /// Можно ли добавлять треки: плейлист загружен целиком (не осталось неподгруженных
    /// страниц) и в нём есть что добавлять.
    /// </summary>
    public bool IsAudioPartyPlaylistWindowReady =>
        IsAudioPartyPlaylistWindowVisible
        && !IsAudioPartyPlaylistWindowLoading
        && !_audioPartyPlaylistWindowHasMore
        && AudioPartyPlaylistWindowTracks.Count > 0;

    public bool HasMoreAudioPartyPlaylistTracks =>
        IsAudioPartyPlaylistWindowVisible
        && _audioPartyPlaylistWindowHasMore
        && !IsAudioPartyPlaylistWindowLoading;

    public string AudioPartyPlaylistSelectionText
    {
        get
        {
            var total = AudioPartyPlaylistWindowTracks.Count;
            var selected = AudioPartyPlaylistWindowTracks.Count(row => row.IsSelected);
            return $"Выбрано: {selected} из {total}";
        }
    }

    public string AudioPartyPlaylistAddSelectedText
    {
        get
        {
            var selected = AudioPartyPlaylistWindowTracks.Count(row => row.IsSelected);
            return $"Добавить выбранные ({selected})";
        }
    }

    public ICollectionView AudioPartyPlaylistWindowView { get; private set; } = null!;

    public string AudioPartyPlaylistWindowFilter
    {
        get => _audioPartyPlaylistWindowFilter;
        set
        {
            if (!Set(ref _audioPartyPlaylistWindowFilter, value ?? string.Empty))
            {
                return;
            }

            try
            {
                AudioPartyPlaylistWindowView?.Refresh();
            }
            catch (Exception)
            {
                // Фильтр обновится при следующем изменении списка.
            }
        }
    }

    public string AudioPartyPasswordInput
    {
        get => _audioPartyPasswordInput;
        set => Set(ref _audioPartyPasswordInput, value);
    }

    public string AudioPartyAddressInput
    {
        get => _audioPartyAddressInput;
        set => Set(ref _audioPartyAddressInput, value);
    }

    /// <summary>Разрешать ли вход без пароля участникам из той же локальной сети.</summary>
    public bool AudioPartyAllowLanJoin
    {
        get => _audioPartyAllowLanJoin;
        set => Set(ref _audioPartyAllowLanJoin, value);
    }

    public bool HasAudioPartyLanRooms => AudioPartyLanRooms.Count > 0;

    public bool IsAudioPartyBusy
    {
        get => _audioPartyBusy;
        private set => Set(ref _audioPartyBusy, value);
    }

    public string AudioPartyStatus
    {
        get => _audioPartyStatus;
        private set => Set(ref _audioPartyStatus, value);
    }

    public string AudioPartyError
    {
        get => _audioPartyError;
        private set
        {
            if (Set(ref _audioPartyError, value))
            {
                OnPropertyChanged(nameof(HasAudioPartyError));
            }
        }
    }

    public bool HasAudioPartyError => !string.IsNullOrWhiteSpace(_audioPartyError);

    public bool IsAudioPartyInRoom
    {
        get => _isAudioPartyInRoom;
        private set
        {
            if (Set(ref _isAudioPartyInRoom, value))
            {
                OnPropertyChanged(nameof(IsAudioPartyHomeVisible));
                OnPropertyChanged(nameof(IsAudioPartyRoomVisible));
                UpdateAudioPartyScanning();
            }
        }
    }

    public bool IsAudioPartyHost
    {
        get => _isAudioPartyHost;
        private set
        {
            if (Set(ref _isAudioPartyHost, value))
            {
                OnPropertyChanged(nameof(LeaveAudioPartyButtonText));
            }
        }
    }

    public string AudioPartyRoomTitle => string.IsNullOrWhiteSpace(_audioPartyRoomLogin)
        ? "Комната"
        : $"Комната «{_audioPartyRoomLogin}»";

    public string AudioPartyRoomDetails => _audioPartyRoomDetails;

    public string AudioPartyRoomHint => _audioPartyRoomHint;

    public string LeaveAudioPartyButtonText => IsAudioPartyHost ? "Закрыть комнату" : "Выйти из комнаты";

    public string AudioPartyParticipantsTitle => $"Участники ({AudioPartyParticipants.Count})";

    public bool HasAudioPartyQueue => AudioPartyQueue.Count > 0;

    /// <summary>В очереди есть отмеченный текущий (играющий) трек — можно вернуться к нему.</summary>
    public bool HasAudioPartyCurrentItem => AudioPartyQueue.Any(row => row.IsCurrent);

    public string AudioPartyQueueSummary
    {
        get
        {
            var count = AudioPartyQueue.Count;
            if (count == 0)
            {
                return "Пока пусто — добавьте треки, плейлист или микс из VK или Яндекса.";
            }

            var index = -1;
            for (var i = 0; i < AudioPartyQueue.Count; i++)
            {
                if (AudioPartyQueue[i].IsCurrent)
                {
                    index = i;
                    break;
                }
            }

            var now = index >= 0
                ? $" • сейчас: {index + 1}-й — «{AudioPartyQueue[index].Title}»"
                : string.Empty;
            return $"{count} {Plural(count, "трек", "трека", "треков")}{now} • очередь и воспроизведение общие для всех";
        }
    }

    public bool IsAudioPartyPickerSearchVisible => _audioPartyPickerKind == "search";
    public bool IsAudioPartyPickerTracksVisible => _audioPartyPickerKind == "tracks";
    public bool IsAudioPartyPickerPlaylistsVisible => _audioPartyPickerKind == "playlists";
    public bool IsAudioPartyPickerMixesVisible => _audioPartyPickerKind == "mixes";

    public bool IsAudioPartyPickerVkSource => _audioPartyPickerSource == "vk";
    public bool IsAudioPartyPickerYandexSource => _audioPartyPickerSource == "yandex";

    public string AudioPartySearchQuery
    {
        get => _audioPartySearchQuery;
        set
        {
            if (!Set(ref _audioPartySearchQuery, value ?? string.Empty))
            {
                return;
            }

            OnAudioPartySearchQueryChanged();
        }
    }

    public bool HasAudioPartySearchResults => AudioPartySearchResults.Count > 0;

    public string AudioPartySearchHint
    {
        get
        {
            if (AudioPartySearchResults.Count > 0)
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(_audioPartySearchQuery))
            {
                return _audioPartyPickerSource == "yandex"
                    ? "Введите название трека или исполнителя — поиск по всему каталогу Яндекс Музыки."
                    : "Введите название трека или исполнителя — поиск по всему каталогу VK.";
            }

            return string.Empty;
        }
    }

    public bool IsAudioPartyPickerLoading
    {
        get => _isAudioPartyPickerLoading;
        private set => Set(ref _isAudioPartyPickerLoading, value);
    }

    public string AudioPartyPickerStatus
    {
        get => _audioPartyPickerStatus;
        private set => Set(ref _audioPartyPickerStatus, value);
    }

    public string AudioPartyPickerError
    {
        get => _audioPartyPickerError;
        private set
        {
            if (Set(ref _audioPartyPickerError, value))
            {
                OnPropertyChanged(nameof(HasAudioPartyPickerError));
            }
        }
    }

    public bool HasAudioPartyPickerError => !string.IsNullOrWhiteSpace(_audioPartyPickerError);

    public bool HasAudioPartyPickerItems => _audioPartyPickerKind switch
    {
        "search" => AudioPartySearchResults.Count > 0,
        "playlists" => AudioPartyPickerPlaylists.Count > 0,
        "mixes" => AudioPartyPickerMixes.Count > 0,
        _ => AudioPartyPickerTracks.Count > 0,
    };

    /// <summary>В «Любимых» есть ещё треки, которые можно догрузить.</summary>
    public bool HasMoreAudioPartyFavorites =>
        _audioPartyPickerKind == "tracks" && _audioPartyFavoritesHasMore;

    public bool IsAudioPartyFavoritesLoadingMore => _audioPartyFavoritesLoadingMore;

    public string AudioPartyFavoritesMoreText => _audioPartyFavoritesLoadingMore
        ? "Загружаю ещё…"
        : $"Загрузить ещё (показано {AudioPartyPickerTracks.Count})";

    public string AudioPartyFavoritesAddAllText => $"Добавить все загруженные ({AudioPartyPickerTracks.Count})";

    public ICollectionView AudioPartyFavoritesView { get; private set; } = null!;

    public string AudioPartyFavoritesFilter
    {
        get => _audioPartyFavoritesFilter;
        set
        {
            if (!Set(ref _audioPartyFavoritesFilter, value ?? string.Empty))
            {
                return;
            }

            try
            {
                AudioPartyFavoritesView?.Refresh();
            }
            catch (Exception)
            {
                // Фильтр обновится при следующем изменении списка.
            }
        }
    }

    public ICommand CreateAudioPartyCommand { get; private set; } = null!;
    public ICommand JoinAudioPartyCommand { get; private set; } = null!;
    public ICommand LeaveAudioPartyCommand { get; private set; } = null!;
    public ICommand AudioPartySelectItemCommand { get; private set; } = null!;
    public ICommand AudioPartyRemoveItemCommand { get; private set; } = null!;
    public ICommand ClearAudioPartyQueueCommand { get; private set; } = null!;
    public ICommand JoinAudioPartyLanRoomCommand { get; private set; } = null!;
    public ICommand RefreshAudioPartyScanCommand { get; private set; } = null!;
    public ICommand AudioPartyAddToVkCommand { get; private set; } = null!;
    public ICommand AudioPartyAddToYandexCommand { get; private set; } = null!;
    public ICommand SelectAudioPartySpeedCommand { get; private set; } = null!;
    public ICommand SelectAudioPartyPickerKindCommand { get; private set; } = null!;
    public ICommand SetAudioPartyPickerSourceCommand { get; private set; } = null!;
    public ICommand SearchAudioPartyCommand { get; private set; } = null!;
    public ICommand ClearAudioPartySearchCommand { get; private set; } = null!;
    public ICommand ClearAudioPartyFavoritesFilterCommand { get; private set; } = null!;
    public ICommand ClearAudioPartyPlaylistWindowFilterCommand { get; private set; } = null!;
    public ICommand AddAudioPartySearchTrackCommand { get; private set; } = null!;
    public ICommand AddAllAudioPartySearchResultsCommand { get; private set; } = null!;
    public ICommand AddAudioPartyPickerTrackCommand { get; private set; } = null!;
    public ICommand AddAllAudioPartyPickerTracksCommand { get; private set; } = null!;
    public ICommand LoadMoreAudioPartyFavoritesCommand { get; private set; } = null!;
    public ICommand OpenAudioPartyPlaylistCommand { get; private set; } = null!;
    public ICommand CloseAudioPartyPlaylistWindowCommand { get; private set; } = null!;
    public ICommand SelectAllAudioPartyPlaylistTracksCommand { get; private set; } = null!;
    public ICommand ClearAudioPartyPlaylistSelectionCommand { get; private set; } = null!;
    public ICommand AddSelectedAudioPartyPlaylistTracksCommand { get; private set; } = null!;
    public ICommand AddWholeAudioPartyPlaylistCommand { get; private set; } = null!;
    public ICommand LoadMoreAudioPartyPlaylistTracksCommand { get; private set; } = null!;
    public ICommand AddAudioPartyPickerMixCommand { get; private set; } = null!;
    public ICommand CloseAudioPartyRoomCommand { get; private set; } = null!;
    public ICommand ConfirmSaveAndCloseAudioPartyCommand { get; private set; } = null!;
    public ICommand ConfirmCloseWithoutSaveAudioPartyCommand { get; private set; } = null!;
    public ICommand CancelCloseAudioPartyPromptCommand { get; private set; } = null!;
    public ICommand AssignAudioPartyHostCommand { get; private set; } = null!;
    public ICommand KickAudioPartyParticipantCommand { get; private set; } = null!;
    public ICommand UseSavedAudioPartyRoomCommand { get; private set; } = null!;
    public ICommand DeleteSavedAudioPartyRoomCommand { get; private set; } = null!;

    private void InitializeAudioParty()
    {
        // Application.Current доступен только в UI-потоке, поэтому диспетчер
        // запоминаем сразу: события сети приходят из фоновых потоков.
        _audioPartyDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _audioPartyNameInput = AudioPartyProtocol.SanitizeName(Environment.UserName);
        LoadSavedAudioPartyRooms();
        AudioPartyFavoritesView = new ListCollectionView(AudioPartyPickerTracks)
        {
            Filter = item => item is VkAudioTrack track
                              && MatchesAudioPartyTrackFilter(track, _audioPartyFavoritesFilter),
        };
        AudioPartyPlaylistWindowView = new ListCollectionView(AudioPartyPlaylistWindowTracks)
        {
            Filter = item => item is AudioPartyPlaylistTrackRow row
                              && MatchesAudioPartyTrackFilter(row.Track, _audioPartyPlaylistWindowFilter),
        };
        CreateAudioPartyCommand = new AsyncRelayCommand(CreateAudioPartyRoomAsync, globalBusyGuard: false);
        JoinAudioPartyCommand = new AsyncRelayCommand(JoinAudioPartyRoomAsync, globalBusyGuard: false);
        LeaveAudioPartyCommand = new AsyncRelayCommand(LeaveAudioPartyAsync, globalBusyGuard: false);
        AudioPartySelectItemCommand = new RelayCommand(parameter =>
            SelectAudioPartyItem(parameter as AudioPartyQueueRow));
        AudioPartyRemoveItemCommand = new RelayCommand(parameter =>
            RemoveAudioPartyItem(parameter as AudioPartyQueueRow));
        AudioPartyAddToVkCommand = new AsyncRelayCommand(
            async parameter => await AddAudioPartyTrackToServiceAsync(
                parameter as AudioPartyQueueRow ?? (parameter as VkAudioTrack is { } t ? FindAudioPartyRow(t) : null),
                "vk"),
            globalBusyGuard: false);
        AudioPartyAddToYandexCommand = new AsyncRelayCommand(
            async parameter => await AddAudioPartyTrackToServiceAsync(
                parameter as AudioPartyQueueRow ?? (parameter as VkAudioTrack is { } t ? FindAudioPartyRow(t) : null),
                "yandex"),
            globalBusyGuard: false);
        SelectAudioPartySpeedCommand = new RelayCommand(parameter =>
        {
            if (parameter is double value)
            {
                Player.SelectSpeed(value);
            }
            else if (parameter is string text
                     && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                Player.SelectSpeed(parsed);
            }
            else if (parameter is IConvertible convertible)
            {
                try
                {
                    Player.SelectSpeed(convertible.ToDouble(System.Globalization.CultureInfo.InvariantCulture));
                }
                catch (Exception)
                {
                    // Некорректный параметр кнопки скорости — игнорируем.
                }
            }
        });
        ClearAudioPartyQueueCommand = new RelayCommand(ClearAudioPartyQueue);
        JoinAudioPartyLanRoomCommand = new AsyncRelayCommand(
            parameter => JoinAudioPartyLanRoomAsync(parameter as AudioPartyLanRoom),
            globalBusyGuard: false);
        RefreshAudioPartyScanCommand = new RelayCommand(() => _ = ScanAudioPartyLanRoomsAsync());
        SelectAudioPartyPickerKindCommand = new AsyncRelayCommand(
            parameter => SelectAudioPartyPickerKindAsync(parameter as string),
            globalBusyGuard: false);
        SetAudioPartyPickerSourceCommand = new AsyncRelayCommand(
            parameter => SetAudioPartyPickerSourceAsync(parameter as string),
            globalBusyGuard: false);
        SearchAudioPartyCommand = new AsyncRelayCommand(SearchAudioPartyNowAsync, globalBusyGuard: false);
        ClearAudioPartySearchCommand = new RelayCommand(() => AudioPartySearchQuery = string.Empty);
        ClearAudioPartyFavoritesFilterCommand = new RelayCommand(() => AudioPartyFavoritesFilter = string.Empty);
        ClearAudioPartyPlaylistWindowFilterCommand = new RelayCommand(() => AudioPartyPlaylistWindowFilter = string.Empty);
        AddAudioPartySearchTrackCommand = new RelayCommand(parameter =>
            AddAudioPartySearchTrack(parameter as VkAudioTrack));
        AddAllAudioPartySearchResultsCommand = new RelayCommand(AddAllAudioPartySearchResults);
        AddAudioPartyPickerTrackCommand = new RelayCommand(parameter =>
            AddAudioPartyPickerTrack(parameter as VkAudioTrack));
        AddAllAudioPartyPickerTracksCommand = new RelayCommand(AddAllAudioPartyPickerTracks);
        LoadMoreAudioPartyFavoritesCommand = new AsyncRelayCommand(
            LoadMoreAudioPartyFavoritesAsync,
            globalBusyGuard: false);
        OpenAudioPartyPlaylistCommand = new AsyncRelayCommand(
            parameter => OpenAudioPartyPlaylistAsync(parameter as VkPlaylist),
            globalBusyGuard: false);
        CloseAudioPartyPlaylistWindowCommand = new RelayCommand(CloseAudioPartyPlaylistWindow);
        SelectAllAudioPartyPlaylistTracksCommand = new RelayCommand(() => SetAudioPartyPlaylistSelection(true));
        ClearAudioPartyPlaylistSelectionCommand = new RelayCommand(() => SetAudioPartyPlaylistSelection(false));
        AddSelectedAudioPartyPlaylistTracksCommand = new RelayCommand(AddSelectedAudioPartyPlaylistTracks);
        AddWholeAudioPartyPlaylistCommand = new RelayCommand(AddWholeAudioPartyPlaylist);
        LoadMoreAudioPartyPlaylistTracksCommand = new AsyncRelayCommand(
            LoadMoreAudioPartyPlaylistTracksAsync,
            globalBusyGuard: false);
        AddAudioPartyPickerMixCommand = new RelayCommand(parameter =>
            AddAudioPartyPickerMix(parameter as MusicRecommendation));
        CloseAudioPartyRoomCommand = new RelayCommand(RequestCloseAudioPartyRoom);
        ConfirmSaveAndCloseAudioPartyCommand = new AsyncRelayCommand(
            () => LeaveAudioPartyHostWithPromptAsync(save: true),
            globalBusyGuard: false);
        ConfirmCloseWithoutSaveAudioPartyCommand = new AsyncRelayCommand(
            () => LeaveAudioPartyHostWithPromptAsync(save: false),
            globalBusyGuard: false);
        CancelCloseAudioPartyPromptCommand = new RelayCommand(() => IsAudioPartyClosePromptVisible = false);
        AssignAudioPartyHostCommand = new AsyncRelayCommand(
            parameter => AssignAudioPartyHostAsync(parameter as AudioPartyParticipant),
            globalBusyGuard: false);
        KickAudioPartyParticipantCommand = new RelayCommand(parameter =>
            KickAudioPartyParticipant(parameter as AudioPartyParticipant));
        UseSavedAudioPartyRoomCommand = new AsyncRelayCommand(
            parameter => RecreateSavedAudioPartyRoomAsync(parameter as AudioPartySavedRoom),
            globalBusyGuard: false);
        DeleteSavedAudioPartyRoomCommand = new RelayCommand(parameter =>
            DeleteSavedAudioPartyRoom(parameter as AudioPartySavedRoom));

        Player.RoomRequested += HandleAudioPartyRoomRequest;
    }

    private static string Plural(int count, string one, string few, string many)
    {
        var mod10 = count % 10;
        var mod100 = count % 100;
        if (mod10 == 1 && mod100 != 11)
        {
            return one;
        }

        if (mod10 is >= 2 and <= 4 && mod100 is < 12 or > 14)
        {
            return few;
        }

        return many;
    }

    private void AudioPartyOnUi(Action action)
    {
        var dispatcher = _audioPartyDispatcher;
        if (dispatcher is null
            || dispatcher.HasShutdownStarted
            || dispatcher.HasShutdownFinished
            || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    // ===================== Создание и подключение =====================

    private async Task CreateAudioPartyRoomAsync()
    {
        if (IsAudioPartyBusy)
        {
            return;
        }

        var login = (AudioPartyLoginInput ?? string.Empty).Trim();
        var password = AudioPartyPasswordInput ?? string.Empty;
        if (login.Length < 2)
        {
            AudioPartyError = "Логин комнаты должен содержать минимум 2 символа.";
            AudioPartyStatus = string.Empty;
            return;
        }

        if (string.IsNullOrWhiteSpace(password) || password.Trim().Length < 4)
        {
            AudioPartyError = "Пароль комнаты должен содержать минимум 4 символа.";
            AudioPartyStatus = string.Empty;
            return;
        }

        if (IsAudioPartyInRoom)
        {
            await LeaveAudioPartyAsync().ConfigureAwait(true);
        }

        IsAudioPartyBusy = true;
        AudioPartyError = string.Empty;
        AudioPartyStatus = "Создаю комнату…";
        try
        {
            var host = await AudioPartyHost
                .StartAsync(login, password, AudioPartyNameInput, AudioPartyAllowLanJoin, CancellationToken.None)
                .ConfigureAwait(true);
            var savedRoom = FindSavedAudioPartyRoom(login);
            var restoredCount = 0;
            if (savedRoom is not null && savedRoom.Queue.Count > 0)
            {
                host.LoadQueue(savedRoom.Queue, savedRoom.CurrentItemId, savedRoom.PositionSeconds, savedRoom.Speed);
                restoredCount = savedRoom.Queue.Count;
            }

            if (savedRoom is not null && !string.Equals(savedRoom.RoomKey, host.RoomKey, StringComparison.Ordinal))
            {
                // Ключ комнаты изменился (новый пароль) — обновляем сохранённую запись,
                // чтобы кнопка «Создать снова» потом открыла комнату с тем же ключом.
                savedRoom.RoomKey = host.RoomKey;
                PersistSavedAudioPartyRooms();
            }

            AttachAudioPartyHost(host);
            AudioPartyPasswordInput = string.Empty;
            if (restoredCount > 0)
            {
                AudioPartyStatus = $"Комната «{host.Login}» создана. Восстановлена сохранённая очередь: {restoredCount} {Plural(restoredCount, "трек", "трека", "треков")}.";
            }
            else
            {
                AudioPartyStatus = AudioPartyAllowLanJoin
                    ? $"Комната «{host.Login}» создана. В вашей локальной сети её увидят сразу и смогут войти без пароля."
                    : $"Комната «{host.Login}» создана. Вход — по логину и паролю.";
            }
        }
        catch (AudioPartyException ex)
        {
            AudioPartyError = ex.Message;
            AudioPartyStatus = string.Empty;
        }
        catch (Exception ex)
        {
            AudioPartyError = "Не удалось создать комнату: " + ex.Message;
            AudioPartyStatus = string.Empty;
        }
        finally
        {
            IsAudioPartyBusy = false;
        }
    }

    private async Task JoinAudioPartyRoomAsync()
    {
        if (IsAudioPartyBusy)
        {
            return;
        }

        var login = (AudioPartyLoginInput ?? string.Empty).Trim();
        var password = AudioPartyPasswordInput ?? string.Empty;
        if (login.Length == 0)
        {
            AudioPartyError = "Введите логин комнаты.";
            AudioPartyStatus = string.Empty;
            return;
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            AudioPartyError = "Введите пароль комнаты.";
            AudioPartyStatus = string.Empty;
            return;
        }

        if (IsAudioPartyInRoom)
        {
            await LeaveAudioPartyAsync().ConfigureAwait(true);
        }

        IsAudioPartyBusy = true;
        AudioPartyError = string.Empty;
        AudioPartyStatus = "Ищу комнату…";
        try
        {
            var client = await AudioPartyClient
                .ConnectAsync(login, password, AudioPartyNameInput, AudioPartyAddressInput, CancellationToken.None)
                .ConfigureAwait(true);
            AttachAudioPartyClient(client);
            AudioPartyPasswordInput = string.Empty;
            AudioPartyStatus = $"Вы подключились к комнате «{client.Login}».";
        }
        catch (AudioPartyException ex)
        {
            AudioPartyError = ex.Message;
            AudioPartyStatus = string.Empty;
        }
        catch (OperationCanceledException)
        {
            AudioPartyError = "Подключение отменено.";
            AudioPartyStatus = string.Empty;
        }
        catch (Exception ex)
        {
            AudioPartyError = "Не удалось подключиться к комнате: " + ex.Message;
            AudioPartyStatus = string.Empty;
        }
        finally
        {
            IsAudioPartyBusy = false;
        }
    }

    // ===================== Скан комнат в локальных сетях =====================

    /// <summary>
    /// Пока пользователь на странице «Аудиопати» и не в комнате, периодически
    /// сканируем локальные сети: хосты из той же подсети сами показывают свои
    /// комнаты, и в них можно войти без пароля.
    /// </summary>
    private void UpdateAudioPartyScanning()
    {
        var shouldScan = IsAudioPartyService && !IsAudioPartyInRoom;
        if (shouldScan)
        {
            if (_audioPartyScanTimer is null)
            {
                _audioPartyScanTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(2500),
                };
                _audioPartyScanTimer.Tick += (_, _) => _ = ScanAudioPartyLanRoomsAsync();
            }

            if (!_audioPartyScanTimer.IsEnabled)
            {
                _audioPartyScanTimer.Start();
            }

            _ = ScanAudioPartyLanRoomsAsync();
            return;
        }

        _audioPartyScanTimer?.Stop();
        _audioPartyScanGeneration++;
        _audioPartyLanRoomsSignature = string.Empty;
        if (AudioPartyLanRooms.Count > 0)
        {
            ReplaceAllItems(AudioPartyLanRooms, Array.Empty<AudioPartyLanRoom>());
            OnPropertyChanged(nameof(HasAudioPartyLanRooms));
        }
    }

    private async Task ScanAudioPartyLanRoomsAsync()
    {
        if (_audioPartyScanInFlight || IsAudioPartyInRoom || !IsAudioPartyService)
        {
            return;
        }

        _audioPartyScanInFlight = true;
        var generation = ++_audioPartyScanGeneration;
        try
        {
            var rooms = await AudioPartyClient
                .ScanAsync(TimeSpan.FromMilliseconds(1600), CancellationToken.None)
                .ConfigureAwait(true);
            if (generation != _audioPartyScanGeneration || IsAudioPartyInRoom || !IsAudioPartyService)
            {
                return;
            }

            var signature = string.Join(
                ";",
                rooms.Select(room => $"{room.RoomId}|{room.Login}|{room.Host}:{room.Port}|{room.Participants}"));
            if (string.Equals(signature, _audioPartyLanRoomsSignature, StringComparison.Ordinal))
            {
                return;
            }

            _audioPartyLanRoomsSignature = signature;
            ReplaceAllItems(AudioPartyLanRooms, rooms);
            OnPropertyChanged(nameof(HasAudioPartyLanRooms));
        }
        catch (Exception)
        {
            // Скан комнат — фоновая подсказка, ошибки не показываем.
        }
        finally
        {
            _audioPartyScanInFlight = false;
        }
    }

    private async Task JoinAudioPartyLanRoomAsync(AudioPartyLanRoom? room)
    {
        if (room is null || IsAudioPartyBusy)
        {
            return;
        }

        if (IsAudioPartyInRoom)
        {
            await LeaveAudioPartyAsync().ConfigureAwait(true);
        }

        IsAudioPartyBusy = true;
        AudioPartyError = string.Empty;
        AudioPartyStatus = $"Подключаюсь к комнате «{room.Login}»…";
        try
        {
            var directAddress = $"{room.Host}:{room.Port}";
            var client = await AudioPartyClient
                .ConnectLanAsync(room.Login, AudioPartyNameInput, directAddress, CancellationToken.None)
                .ConfigureAwait(true);
            AttachAudioPartyClient(client);
            AudioPartyPasswordInput = string.Empty;
            AudioPartyStatus = $"Вы подключились к комнате «{client.Login}» без пароля — вы в одной локальной сети с хостом.";
        }
        catch (AudioPartyException ex)
        {
            AudioPartyError = ex.Message;
            AudioPartyStatus = string.Empty;
            _ = ScanAudioPartyLanRoomsAsync();
        }
        catch (Exception ex)
        {
            AudioPartyError = "Не удалось подключиться к комнате: " + ex.Message;
            AudioPartyStatus = string.Empty;
        }
        finally
        {
            IsAudioPartyBusy = false;
        }
    }

    private void AttachAudioPartyHost(AudioPartyHost host, bool enterRoomMode = true)
    {
        if (!enterRoomMode)
        {
            // Повышение из гостя в хост или приём комнаты от старого хоста:
            // плеер уже в комнатном режиме, воспроизведение не прерываем.
            _audioPartySession++;
        }

        _audioPartyHost = host;
        _audioPartyClient = null;
        _audioPartyPendingSelectKey = null;
        IsAudioPartyHost = true;
        IsAudioPartyInRoom = true;
        var wasAttached = _audioPartyAttached;
        _audioPartyAttached = true;
        if (enterRoomMode || !wasAttached)
        {
            Player.EnterRoomMode();
        }

        host.SnapshotChanged += snapshot =>
        {
            AudioPartyOnUi(() => OnAudioPartyHostSnapshot(host, snapshot));
        };
        host.Closed += () =>
        {
            AudioPartyOnUi(() => OnAudioPartyHostClosed(host));
        };

        var snapshot = host.GetSnapshot();
        ApplyAudioPartySnapshot(snapshot);
        var addresses = host.GetLocalAddresses();
        var port = host.TcpPort;
        _audioPartyRoomLogin = host.Login;
        _audioPartyRoomDetails = $"Вы — хост • {host.HostName} • порт {port}";
        _audioPartyRoomHint = "В вашей сети комнату найдут по логину. Если сети разные — по адресу: "
                              + string.Join(" / ", addresses.Select(address => $"{address}:{port}"));
        NotifyAudioPartyRoomProperties();
        StartAudioPartyHeartbeat();
    }

    private void AttachAudioPartyClient(AudioPartyClient client, bool enterRoomMode = true)
    {
        if (!enterRoomMode)
        {
            _audioPartySession++;
        }

        _audioPartyClient = client;
        _audioPartyHost = null;
        _audioPartyPendingSelectKey = null;
        IsAudioPartyHost = false;
        IsAudioPartyInRoom = true;
        var wasAttached = _audioPartyAttached;
        _audioPartyAttached = true;
        if (enterRoomMode || !wasAttached)
        {
            Player.EnterRoomMode();
        }

        client.SnapshotReceived += snapshot =>
        {
            AudioPartyOnUi(() => OnAudioPartyClientSnapshot(client, snapshot));
        };
        client.QueueChanged += queue =>
        {
            AudioPartyOnUi(() => OnAudioPartyClientQueue(client, queue));
        };
        client.StateReceived += state =>
        {
            AudioPartyOnUi(() => OnAudioPartyClientState(client, state));
        };
        client.ParticipantsChanged += participants =>
        {
            AudioPartyOnUi(() => OnAudioPartyClientParticipants(client, participants));
        };
        client.Disconnected += reason =>
        {
            AudioPartyOnUi(() => OnAudioPartyClientDisconnected(client, reason));
        };
        client.BecomeHostRequested += seed =>
        {
            AudioPartyOnUi(() => _ = HandleAudioPartyBecomeHostAsync(client, seed));
        };
        client.HostChanged += change =>
        {
            AudioPartyOnUi(() => OnAudioPartyClientHostChanged(client, change));
        };

        ApplyAudioPartySnapshot(client.InitialSnapshot);
        _audioPartyRoomLogin = client.Login;
        _audioPartyRoomDetails = $"Вы — гость • хост: {client.HostName}";
        _audioPartyRoomHint = "Управление общее: пауза, перемотка, скорость и треки — у всех участников.";
        NotifyAudioPartyRoomProperties();
    }

    private async Task LeaveAudioPartyAsync()
    {
        var message = IsAudioPartyHost ? "Комната закрыта." : "Вы вышли из комнаты.";
        IsAudioPartyClosePromptVisible = false;
        if (IsAudioPartyHost)
        {
            var host = _audioPartyHost;
            DetachAudioPartyLocally(closePicker: true);
            if (host is not null)
            {
                try
                {
                    await host.StopAsync(message).ConfigureAwait(true);
                    await host.DisposeAsync().ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Комната уже остановлена.
                }
            }
        }
        else
        {
            var client = _audioPartyClient;
            DetachAudioPartyLocally(closePicker: true);
            if (client is not null)
            {
                try
                {
                    await client.CloseAsync().ConfigureAwait(true);
                    await client.DisposeAsync().ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Соединение уже закрыто.
                }
            }
        }

        AudioPartyStatus = message;
        AudioPartyError = string.Empty;
    }

    /// <summary>Локальный выход из комнаты (без сетевых вызовов).</summary>
    private void DetachAudioPartyLocally(bool closePicker)
    {
        _audioPartySession++;
        _audioPartyHost = null;
        _audioPartyClient = null;
        IsAudioPartyClosePromptVisible = false;
        StopAudioPartyHeartbeat();
        if (_audioPartyAttached)
        {
            _audioPartyAttached = false;
            Player.LeaveRoomMode();
        }

        ResetAudioPartyRoomState(closePicker);
        IsAudioPartyHost = false;
        IsAudioPartyInRoom = false;
        _audioPartyRoomLogin = string.Empty;
        _audioPartyRoomDetails = string.Empty;
        _audioPartyRoomHint = string.Empty;
        NotifyAudioPartyRoomProperties();
    }

    private void ResetAudioPartyRoomState(bool closePicker)
    {
        _audioPartyQueueItems = new List<AudioPartyQueueItem>();
        _audioPartyTrackCache = new Dictionary<string, VkAudioTrack>(StringComparer.Ordinal);
        _audioPartyQueueSignature = string.Empty;
        _audioPartyState = null;
        _audioPartyCurrentItemId = null;
        _audioPartyPendingSelectKey = null;
        _audioPartyStateSyncedAtMs = 0;
        _audioPartyParticipantsCount = 0;
        IsAudioPartyClosePromptVisible = false;
        ReplaceAllItems(AudioPartyQueue, Array.Empty<AudioPartyQueueRow>());
        ReplaceAllItems(AudioPartyParticipants, Array.Empty<AudioPartyParticipant>());
        OnPropertyChanged(nameof(HasAudioPartyQueue));
        OnPropertyChanged(nameof(HasAudioPartyCurrentItem));
        OnPropertyChanged(nameof(AudioPartyQueueSummary));
        OnPropertyChanged(nameof(AudioPartyParticipantsTitle));
        ResetAudioPartyPicker();
    }

    private void NotifyAudioPartyRoomProperties()
    {
        OnPropertyChanged(nameof(AudioPartyRoomTitle));
        OnPropertyChanged(nameof(AudioPartyRoomDetails));
        OnPropertyChanged(nameof(AudioPartyRoomHint));
        OnPropertyChanged(nameof(LeaveAudioPartyButtonText));
    }

    // ===================== Сетевые события =====================

    private void OnAudioPartyHostSnapshot(AudioPartyHost host, AudioPartyRoomSnapshot snapshot)
    {
        if (!ReferenceEquals(_audioPartyHost, host) || !IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        var participantsBefore = _audioPartyParticipantsCount;
        UpdateAudioPartyParticipants(snapshot.Participants, out _);
        MergeAudioPartyQueue(snapshot.Queue);
        if (snapshot.State is not null)
        {
            ApplyAudioPartyState(snapshot.State);
        }

        if (_audioPartyParticipantsCount != participantsBefore)
        {
            // Кто-то вошёл или вышел — сразу отправляем гостям свежую позицию.
            ReportAudioPartyHostStateNow();
        }
    }

    private void OnAudioPartyHostClosed(AudioPartyHost host)
    {
        if (!ReferenceEquals(_audioPartyHost, host))
        {
            return;
        }

        DetachAudioPartyLocally(closePicker: true);
        AudioPartyStatus = "Комната закрыта.";
        AudioPartyError = string.Empty;
    }

    private void OnAudioPartyClientSnapshot(AudioPartyClient client, AudioPartyRoomSnapshot snapshot)
    {
        if (!ReferenceEquals(_audioPartyClient, client) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        UpdateAudioPartyParticipants(snapshot.Participants, out _);
        var queueChanged = MergeAudioPartyQueue(snapshot.Queue);
        if (queueChanged)
        {
            TrySendPendingAudioPartySelection(client);
        }

        if (snapshot.State is not null)
        {
            ApplyAudioPartyState(snapshot.State);
        }
    }

    private void OnAudioPartyClientQueue(AudioPartyClient client, List<AudioPartyQueueItem> queue)
    {
        if (!ReferenceEquals(_audioPartyClient, client) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        var queueChanged = MergeAudioPartyQueue(queue);
        if (queueChanged)
        {
            // Вслед за очередью хост пришлёт state; позицию не трогаем.
            TrySendPendingAudioPartySelection(client);
        }
    }

    private void OnAudioPartyClientState(AudioPartyClient client, AudioPartyPlaybackState state)
    {
        if (!ReferenceEquals(_audioPartyClient, client) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        ApplyAudioPartyState(state);
    }

    private void OnAudioPartyClientParticipants(AudioPartyClient client, List<AudioPartyParticipant> participants)
    {
        if (!ReferenceEquals(_audioPartyClient, client) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        UpdateAudioPartyParticipants(participants, out _);
    }

    private void OnAudioPartyClientDisconnected(AudioPartyClient client, string? reason)
    {
        if (!ReferenceEquals(_audioPartyClient, client))
        {
            return;
        }

        if (client.KickedByHost || client.RoomClosedByHost)
        {
            // Явный выход: хост удалил нас или закрыл комнату — выборы нового хоста не нужны.
            DetachAudioPartyLocally(closePicker: false);
            AudioPartyError = string.IsNullOrWhiteSpace(reason)
                ? (client.KickedByHost ? "Хост удалил вас из комнаты." : "Хост закрыл комнату.")
                : reason!;
            AudioPartyStatus = "Вы больше не в комнате.";
            _ = client.CloseAsync();
            return;
        }

        // Обрыв связи (интернет/сеть). Не выходим из комнаты: сначала пытаемся
        // переподключиться к тому же хосту, а если он действительно пропал —
        // выбираем нового хоста, чтобы комната не закрылась.
        var candidates = AudioPartyParticipants
            .Where(participant => !participant.IsHost)
            .ToList();
        var selfId = client.ParticipantId;
        var myRank = candidates.FindIndex(participant =>
            string.Equals(participant.Id, selfId, StringComparison.Ordinal));
        if (myRank < 0 || string.IsNullOrWhiteSpace(client.RoomKey))
        {
            DetachAudioPartyLocally(closePicker: false);
            AudioPartyError = string.IsNullOrWhiteSpace(reason)
                ? "Соединение с комнатой потеряно."
                : reason!;
            AudioPartyStatus = "Вы больше не в комнате.";
            _ = CloseAudioPartyClientQuietlyAsync(client);
            return;
        }

        var selfName = candidates[myRank].Name;
        _audioPartyClient = null;
        _audioPartyPendingSelectKey = null;
        IsAudioPartyClosePromptVisible = false;
        _ = CloseAudioPartyClientQuietlyAsync(client);
        _ = TryReconnectAudioPartyAsync(client, selfId, selfName, candidates, myRank);
    }

    private static async Task CloseAudioPartyClientQuietlyAsync(AudioPartyClient client)
    {
        try
        {
            await client.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Соединение уже закрыто.
        }
    }

    /// <summary>
    /// Переподключение после обрыва связи. Первые ~30 секунд пытаемся вернуться к
    /// тому же хосту по его адресу (короткий обрыв интернета/сети), при этом
    /// остаёмся в комнате и не теряем очередь. Если хост отвечает «порт закрыт»
    /// (приложение хоста закрыто) или окно ожидания вышло — выбираем нового хоста.
    /// </summary>
    private async Task TryReconnectAudioPartyAsync(
        AudioPartyClient oldClient,
        string selfId,
        string selfName,
        List<AudioPartyParticipant> candidates,
        int myRank)
    {
        var generation = ++_audioPartySession;
        var login = oldClient.Login;
        var roomKey = oldClient.RoomKey;
        var directAddress = string.IsNullOrWhiteSpace(oldClient.ServerAddress)
            ? null
            : $"{oldClient.ServerAddress}:{oldClient.ServerPort}";
        AudioPartyError = string.Empty;
        AudioPartyStatus = "Связь с комнатой потеряна — переподключаюсь…";
        var deadline = Environment.TickCount64 + AudioPartyReconnectWindowMs;
        var attempt = 0;
        var refused = 0;
        while (Environment.TickCount64 < deadline)
        {
            if (generation != _audioPartySession || !IsAudioPartyInRoom)
            {
                return;
            }

            attempt++;
            if (attempt > 1)
            {
                AudioPartyStatus = $"Связь с комнатой потеряна — переподключаюсь… (попытка {attempt})";
            }

            try
            {
                var client = await AudioPartyClient
                    .ConnectWithKeyAsync(login, roomKey, selfName, directAddress, selfId, CancellationToken.None)
                    .ConfigureAwait(true);
                if (generation != _audioPartySession || !IsAudioPartyInRoom)
                {
                    await CloseAudioPartyClientQuietlyAsync(client).ConfigureAwait(true);
                    return;
                }

                AttachAudioPartyClient(client, enterRoomMode: false);
                AudioPartyError = string.Empty;
                AudioPartyStatus = "Связь восстановлена.";
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused)
            {
                // Хост отвечает «порт закрыт» — вероятно, приложение хоста закрыто.
                refused++;
                if (refused >= 2)
                {
                    break;
                }
            }
            catch (AudioPartyException ex) when (ex.Message.Contains("Неверный логин или пароль", StringComparison.Ordinal))
            {
                // На этом адресе уже другая комната (с другим паролем) — ждать смысла нет.
                break;
            }
            catch (Exception)
            {
                // Сеть ещё недоступна — ждём и пробуем снова.
            }

            await Task.Delay(AudioPartyReconnectAttemptDelayMs, CancellationToken.None).ConfigureAwait(true);
        }

        if (generation != _audioPartySession || !IsAudioPartyInRoom)
        {
            return;
        }

        await TryElectAudioPartyHostAsync(oldClient, selfId, selfName, candidates, myRank).ConfigureAwait(true);
    }

    private async Task TryElectAudioPartyHostAsync(
        AudioPartyClient oldClient,
        string selfId,
        string selfName,
        List<AudioPartyParticipant> candidates,
        int myRank)
    {
        var generation = ++_audioPartySession;
        var login = oldClient.Login;
        var roomKey = oldClient.RoomKey;
        var allowLan = oldClient.AllowLanPasswordless;
        var roomId = oldClient.RoomId;
        // Чем выше наш порядковый номер среди оставшихся, тем дольше ждём:
        // сначала шанс стать хостом даётся тому, кто в комнате дольше всех.
        var deadline = Environment.TickCount64 + 1100 + Math.Max(0, myRank) * 2200;
        AudioPartyError = string.Empty;
        AudioPartyStatus = "Связь с хостом потеряна — ищу нового хоста…";
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                if (generation != _audioPartySession || !IsAudioPartyInRoom)
                {
                    return;
                }

                var endpoint = await AudioPartyClient
                    .DiscoverAsync(login, TimeSpan.FromMilliseconds(900), CancellationToken.None)
                    .ConfigureAwait(true);
                if (generation != _audioPartySession || !IsAudioPartyInRoom)
                {
                    return;
                }

                if (endpoint is not null
                    && string.Equals(endpoint.RoomId, roomId, StringComparison.OrdinalIgnoreCase))
                {
                    var ok = await ReconnectAudioPartyClientAsync(
                            login,
                            roomKey,
                            selfName,
                            endpoint.Host,
                            endpoint.Port,
                            selfId,
                            enterRoomMode: false)
                        .ConfigureAwait(true);
                    if (ok)
                    {
                        AudioPartyError = string.Empty;
                        AudioPartyStatus = $"Хост покинул комнату — вы подключились к новому хосту «{endpoint.HostName}».";
                        return;
                    }
                }

                await Task.Delay(350, CancellationToken.None).ConfigureAwait(true);
            }

            if (generation != _audioPartySession || !IsAudioPartyInRoom)
            {
                return;
            }

            AudioPartyStatus = "Хост покинул комнату — становлюсь новым хостом…";
            // Бывший хост пропал без передачи — в списке нового хоста его уже нет.
            var others = AudioPartyParticipants
                .Where(participant => !participant.IsHost
                    && !string.Equals(participant.Id, selfId, StringComparison.Ordinal))
                .Select(participant => new AudioPartyParticipant
                {
                    Id = participant.Id,
                    Name = participant.Name,
                    IsHost = false,
                })
                .ToList();
            var seed = new AudioPartyHostSeed
            {
                Login = login,
                HostName = selfName,
                RoomKey = roomKey,
                RoomId = roomId,
                HostParticipantId = selfId,
                HostParticipantName = selfName,
                AllowLanPasswordless = allowLan,
                Participants = others,
                Queue = _audioPartyQueueItems.Select(CloneAudioPartyQueueItem).ToList(),
                State = BuildAudioPartyHandoffState(),
            };
            AudioPartyHost newHost;
            try
            {
                newHost = await AudioPartyHost.StartFromSeedAsync(seed, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                DetachAudioPartyLocally(closePicker: true);
                AudioPartyError = "Хост покинул комнату, новый хост не назначен: " + ex.Message;
                AudioPartyStatus = "Вы больше не в комнате.";
                _ = oldClient.CloseAsync();
                return;
            }

            if (generation != _audioPartySession || !IsAudioPartyInRoom)
            {
                try
                {
                    await newHost.StopAsync().ConfigureAwait(true);
                    await newHost.DisposeAsync().ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Игнорируем.
                }

                return;
            }

            _ = oldClient.CloseAsync();
            AttachAudioPartyHost(newHost, enterRoomMode: false);
            AudioPartyError = string.Empty;
            AudioPartyStatus = "Хост покинул комнату — теперь вы новый хост.";
        }
        catch (Exception ex)
        {
            if (generation == _audioPartySession && IsAudioPartyInRoom)
            {
                DetachAudioPartyLocally(closePicker: true);
                AudioPartyError = "Не удалось выбрать нового хоста: " + ex.Message;
                AudioPartyStatus = "Вы больше не в комнате.";
            }
        }
    }

    private void OnAudioPartyClientHostChanged(AudioPartyClient oldClient, AudioPartyHostChange change)
    {
        if (!ReferenceEquals(_audioPartyClient, oldClient) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        if (string.Equals(change.NewHostId, oldClient.ParticipantId, StringComparison.Ordinal))
        {
            // Мы сами новый хост — повышение уже идёт через BecomeHostRequested.
            return;
        }

        var login = oldClient.Login;
        var roomKey = oldClient.RoomKey;
        var rejoinId = oldClient.ParticipantId;
        var joinName = AudioPartyParticipants
                           .FirstOrDefault(participant =>
                               string.Equals(participant.Id, rejoinId, StringComparison.Ordinal))?.Name
                       ?? AudioPartyProtocol.SanitizeName(AudioPartyNameInput);
        _audioPartyClient = null;
        _audioPartyPendingSelectKey = null;
        AudioPartyStatus = $"Хост сменился — подключаюсь к «{change.NewHostName}»…";
        _ = Task.Run(async () =>
        {
            try
            {
                await oldClient.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        });
        _ = SwitchAudioPartyClientToNewHostAsync(
            login,
            roomKey,
            joinName,
            change.HostAddress,
            change.Port,
            rejoinId);
    }

    private async Task SwitchAudioPartyClientToNewHostAsync(
        string login,
        string roomKey,
        string joinName,
        string hostAddress,
        int port,
        string rejoinId)
    {
        var ok = await ReconnectAudioPartyClientAsync(
                login,
                roomKey,
                joinName,
                hostAddress,
                port,
                rejoinId,
                enterRoomMode: false)
            .ConfigureAwait(true);
        if (ok || !IsAudioPartyInRoom)
        {
            return;
        }

        DetachAudioPartyLocally(closePicker: true);
        AudioPartyError = "Хост покинул комнату, но переподключиться к новому хосту не удалось.";
        AudioPartyStatus = "Вы больше не в комнате.";
    }

    private async Task HandleAudioPartyBecomeHostAsync(AudioPartyClient oldClient, AudioPartyHostSeed seed)
    {
        if (!ReferenceEquals(_audioPartyClient, oldClient) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        AudioPartyHost newHost;
        try
        {
            newHost = await AudioPartyHost.StartFromSeedAsync(seed, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AudioPartyError = "Не удалось принять роль хоста: " + ex.Message;
            return;
        }

        try
        {
            await oldClient.SendBecomeHostAckAsync(newHost.TcpPort, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Старый хост мог уже отключиться — всё равно пробуем стать хостом.
        }

        if (!ReferenceEquals(_audioPartyClient, oldClient) || IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            try
            {
                await newHost.StopAsync().ConfigureAwait(true);
                await newHost.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Игнорируем.
            }

            return;
        }

        _audioPartyClient = null;
        _audioPartyPendingSelectKey = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await oldClient.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        });
        AttachAudioPartyHost(newHost, enterRoomMode: false);
        AudioPartyError = string.Empty;
        AudioPartyStatus = "Теперь вы хост комнаты.";
    }

    private void TrySendPendingAudioPartySelection(AudioPartyClient client)
    {
        var key = _audioPartyPendingSelectKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        _audioPartyPendingSelectKey = null;
        string? itemId = null;
        foreach (var item in _audioPartyQueueItems)
        {
            if (_audioPartyTrackCache.TryGetValue(item.Id, out var track)
                && string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                itemId = item.Id;
            }
        }

        if (itemId is not null)
        {
            _ = client.SelectItemAsync(itemId, play: true);
        }
    }

    // ===================== Очередь, участники и состояние =====================

    private void UpdateAudioPartyParticipants(List<AudioPartyParticipant>? participants, out bool changed)
    {
        participants ??= new List<AudioPartyParticipant>();
        _audioPartyParticipantsCount = participants.Count;
        changed = AudioPartyParticipants.Count != participants.Count;
        if (!changed)
        {
            for (var i = 0; i < participants.Count; i++)
            {
                var current = AudioPartyParticipants[i];
                var incoming = participants[i];
                if (!string.Equals(current.Id, incoming.Id, StringComparison.Ordinal)
                    || !string.Equals(current.Name, incoming.Name, StringComparison.Ordinal)
                    || current.IsHost != incoming.IsHost)
                {
                    changed = true;
                    break;
                }
            }
        }

        if (changed)
        {
            var copies = participants
                .Select(item => new AudioPartyParticipant
                {
                    Id = item.Id,
                    Name = item.Name,
                    IsHost = item.IsHost,
                })
                .ToList();
            ReplaceAllItems(AudioPartyParticipants, copies);
            OnPropertyChanged(nameof(AudioPartyParticipantsTitle));
        }
    }

    private VkAudioTrack GetAudioPartyTrack(AudioPartyQueueItem item)
    {
        if (_audioPartyTrackCache.TryGetValue(item.Id, out var cached))
        {
            return cached;
        }

        var track = item.Track.ToTrack();
        _audioPartyTrackCache[item.Id] = track;
        return track;
    }

    private bool MergeAudioPartyQueue(List<AudioPartyQueueItem>? items)
    {
        items ??= new List<AudioPartyQueueItem>();
        _audioPartyQueueItems = items;
        var previousTracks = _audioPartyTrackCache;
        var nextCache = new Dictionary<string, VkAudioTrack>(StringComparer.Ordinal);
        var rows = new List<AudioPartyQueueRow>(items.Count);
        var signature = new StringBuilder();
        foreach (var item in items)
        {
            var track = item.Track.ToTrack();
            if (previousTracks.TryGetValue(item.Id, out var existing)
                && string.Equals(existing.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                // Переиспользуем объект трека: плеер не перезапустит трек
                // и не потеряет уже полученную ссылку/кэш.
                track = existing;
            }

            nextCache[item.Id] = track;
            rows.Add(new AudioPartyQueueRow(item.Id, track, item.AddedBy ?? string.Empty));
            signature.Append(item.Id).Append('|').Append(track.Key).Append('|').Append(item.AddedBy).Append(';');
        }

        _audioPartyTrackCache = nextCache;
        var nextSignature = signature.ToString();
        if (string.Equals(nextSignature, _audioPartyQueueSignature, StringComparison.Ordinal))
        {
            UpdateAudioPartyQueueSelection();
            return false;
        }

        _audioPartyQueueSignature = nextSignature;
        ReplaceAllItems(AudioPartyQueue, rows);
        UpdateAudioPartyQueueSelection();
        OnPropertyChanged(nameof(HasAudioPartyQueue));
        OnPropertyChanged(nameof(AudioPartyQueueSummary));
        return true;
    }

    private void UpdateAudioPartyQueueSelection()
    {
        var currentId = _audioPartyCurrentItemId;
        foreach (var row in AudioPartyQueue)
        {
            row.IsCurrent = !string.IsNullOrWhiteSpace(currentId)
                            && string.Equals(row.ItemId, currentId, StringComparison.Ordinal);
        }

        OnPropertyChanged(nameof(HasAudioPartyCurrentItem));
        OnPropertyChanged(nameof(AudioPartyQueueSummary));
    }

    private void ApplyAudioPartySnapshot(AudioPartyRoomSnapshot snapshot)
    {
        UpdateAudioPartyParticipants(snapshot.Participants, out _);
        MergeAudioPartyQueue(snapshot.Queue);
        if (snapshot.State is not null)
        {
            ApplyAudioPartyState(snapshot.State);
        }
    }

    private void ApplyAudioPartyState(AudioPartyPlaybackState? state)
    {
        if (state is null)
        {
            return;
        }

        _audioPartyState = state;
        _audioPartyCurrentItemId = state.CurrentItemId;
        _audioPartyStateSyncedAtMs = Environment.TickCount64;
        UpdateAudioPartyQueueSelection();
        ApplyAudioPartyPlaybackToPlayer();
    }

    private void ApplyAudioPartyPlaybackToPlayer()
    {
        if (!IsAudioPartyInRoom || _audioPartyState is null)
        {
            return;
        }

        var tracks = new List<VkAudioTrack>(_audioPartyQueueItems.Count);
        foreach (var item in _audioPartyQueueItems)
        {
            tracks.Add(GetAudioPartyTrack(item));
        }

        var index = -1;
        if (!string.IsNullOrWhiteSpace(_audioPartyCurrentItemId))
        {
            index = _audioPartyQueueItems.FindIndex(item =>
                string.Equals(item.Id, _audioPartyCurrentItemId, StringComparison.Ordinal));
        }

        var speed = AudioPartyProtocol.ClampSpeed(_audioPartyState.Speed);
        var position = Math.Max(0, _audioPartyState.PositionSeconds);
        if (_audioPartyState.IsPlaying)
        {
            // Гость компенсирует задержку сети: позиция хоста чуть «убежала» вперёд.
            position += (IsAudioPartyHost ? 0 : AudioPartyStateLatencyCompensationSeconds) * speed;
        }

        Player.ApplyRoomPlayback(tracks, index, _audioPartyState.IsPlaying, position, speed);
    }

    // ===================== Запросы плеера (единое управление) =====================

    private void HandleAudioPartyRoomRequest(RoomPlaybackRequest request)
    {
        if (!IsAudioPartyInRoom)
        {
            return;
        }

        if (request.Kind == RoomPlaybackRequestKind.TrackEnded)
        {
            if (IsAudioPartyHost && _audioPartyHost is { IsRunning: true } host)
            {
                try
                {
                    // Хост — единственный, кто переключает трек по окончании.
                    host.Skip(1);
                }
                catch (Exception ex)
                {
                    AudioPartyError = ex.Message;
                }
            }

            return;
        }

        if (IsAudioPartyHost)
        {
            HandleAudioPartyHostRequest(request);
        }
        else
        {
            HandleAudioPartyGuestRequest(request);
        }
    }

    private void HandleAudioPartyHostRequest(RoomPlaybackRequest request)
    {
        var host = _audioPartyHost;
        if (host is null || !host.IsRunning)
        {
            return;
        }

        try
        {
            AudioPartyError = string.Empty;
            switch (request.Kind)
            {
                case RoomPlaybackRequestKind.Toggle:
                    ReportAudioPartyHostStateNow();
                    host.SetPlaying(!Player.IsPlaying);
                    break;
                case RoomPlaybackRequestKind.Seek:
                    host.Seek(request.Value);
                    break;
                case RoomPlaybackRequestKind.Speed:
                    host.SetSpeed(request.Value);
                    break;
                case RoomPlaybackRequestKind.Next:
                    host.Skip(1);
                    break;
                case RoomPlaybackRequestKind.Previous:
                    host.Skip(-1);
                    break;
                case RoomPlaybackRequestKind.SelectTrack:
                {
                    var itemId = FindAudioPartyItemIdByTrack(request.Track);
                    if (itemId is not null)
                    {
                        host.SelectItem(itemId, play: true);
                    }

                    break;
                }
                case RoomPlaybackRequestKind.PlayTracks:
                {
                    if (request.Track is not { } track)
                    {
                        break;
                    }

                    host.AddTracks(
                        new[] { AudioPartyTrack.FromTrack(track) },
                        AudioPartyNameInput);
                    // AddTracks синхронно поднял SnapshotChanged — очередь уже обновлена.
                    var addedId = FindAudioPartyItemIdByTrack(track, preferLast: true);
                    if (addedId is not null)
                    {
                        host.SelectItem(addedId, play: true);
                    }

                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AudioPartyError = ex.Message;
        }
    }

    private void HandleAudioPartyGuestRequest(RoomPlaybackRequest request)
    {
        var client = _audioPartyClient;
        if (client is null || !client.IsConnected)
        {
            return;
        }

        switch (request.Kind)
        {
            case RoomPlaybackRequestKind.Toggle:
                _ = client.TogglePlayingAsync();
                break;
            case RoomPlaybackRequestKind.Seek:
                _ = client.SeekAsync(request.Value);
                break;
            case RoomPlaybackRequestKind.Speed:
                _ = client.SetSpeedAsync(request.Value);
                break;
            case RoomPlaybackRequestKind.Next:
                _ = client.NextAsync();
                break;
            case RoomPlaybackRequestKind.Previous:
                _ = client.PreviousAsync();
                break;
            case RoomPlaybackRequestKind.SelectTrack:
            {
                var itemId = FindAudioPartyItemIdByTrack(request.Track);
                if (itemId is not null)
                {
                    _ = client.SelectItemAsync(itemId, play: true);
                }

                break;
            }
            case RoomPlaybackRequestKind.PlayTracks:
            {
                if (request.Track is not { } track)
                {
                    break;
                }

                _audioPartyPendingSelectKey = track.Key;
                _ = client.AddTracksAsync(new[] { AudioPartyTrack.FromTrack(track) });
                break;
            }
        }
    }

    private string TrackKeyForItem(AudioPartyQueueItem item) =>
        _audioPartyTrackCache.TryGetValue(item.Id, out var track)
            ? track.Key
            : item.Track.ToTrack().Key;

    private string? FindAudioPartyItemIdByTrack(VkAudioTrack? track, bool preferLast = false)
    {
        if (track is null || _audioPartyQueueItems.Count == 0)
        {
            return null;
        }

        var key = track.Key;
        if (!preferLast
            && !string.IsNullOrWhiteSpace(_audioPartyCurrentItemId)
            && _audioPartyQueueItems.FirstOrDefault(item =>
                string.Equals(item.Id, _audioPartyCurrentItemId, StringComparison.Ordinal)) is { } current
            && string.Equals(TrackKeyForItem(current), key, StringComparison.OrdinalIgnoreCase))
        {
            return current.Id;
        }

        string? match = null;
        foreach (var item in _audioPartyQueueItems)
        {
            if (!string.Equals(TrackKeyForItem(item), key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!preferLast)
            {
                return item.Id;
            }

            match = item.Id;
        }

        return match;
    }

    private AudioPartyQueueRow? FindAudioPartyRow(VkAudioTrack track) =>
        AudioPartyQueue.FirstOrDefault(row =>
            string.Equals(row.Track.Key, track.Key, StringComparison.OrdinalIgnoreCase));

    // ===================== Heartbeat хоста =====================

    private void StartAudioPartyHeartbeat()
    {
        if (_audioPartyHeartbeatTimer is null)
        {
            _audioPartyHeartbeatTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(AudioPartyHeartbeatIntervalMs),
            };
            _audioPartyHeartbeatTimer.Tick += (_, _) => ReportAudioPartyHostStateNow();
        }

        _audioPartyHeartbeatTimer.Start();
    }

    private void StopAudioPartyHeartbeat() => _audioPartyHeartbeatTimer?.Stop();

    private void ReportAudioPartyHostStateNow()
    {
        var host = _audioPartyHost;
        if (host is null || !host.IsRunning || !IsAudioPartyHost || !IsAudioPartyInRoom)
        {
            return;
        }

        if (_audioPartyState is null || string.IsNullOrWhiteSpace(_audioPartyCurrentItemId))
        {
            return;
        }

        var now = Environment.TickCount64;
        var itemId = _audioPartyCurrentItemId!;
        if (Player.IsRoomPlaybackSettled)
        {
            var playing = Player.IsPlaying;
            var position = Math.Max(0, Player.PositionSeconds);
            var speed = AudioPartyProtocol.ClampSpeed(Player.Speed);
            host.ReportLocalPlayback(itemId, playing, position, speed);
            _audioPartyState.CurrentItemId = itemId;
            _audioPartyState.IsPlaying = playing;
            _audioPartyState.PositionSeconds = position;
            _audioPartyState.Speed = speed;
            _audioPartyStateSyncedAtMs = now;
            return;
        }

        // Плеер хоста ещё загружает трек или переключает скорость:
        // гостям транслируем «виртуальную» позицию, чтобы они не вставали
        // на паузу и не откатывались назад.
        var currentSpeed = AudioPartyProtocol.ClampSpeed(_audioPartyState.Speed);
        var elapsed = Math.Max(0, now - _audioPartyStateSyncedAtMs) / 1000.0;
        var virtualPosition = Math.Max(0, _audioPartyState.PositionSeconds)
                              + (_audioPartyState.IsPlaying ? elapsed * currentSpeed : 0);
        // Если у плеера хоста пропал источник (ошибка загрузки/сети) — пробуем
        // перезагрузить трек, чтобы не транслировать гостям «пустую» позицию.
        Player.TryRecoverRoomSource(_audioPartyState.IsPlaying, virtualPosition);
        host.ReportLocalPlayback(itemId, _audioPartyState.IsPlaying, virtualPosition, currentSpeed);
        _audioPartyState.PositionSeconds = virtualPosition;
        _audioPartyStateSyncedAtMs = now;
    }

    // ===================== Действия в лобби =====================

    private void SelectAudioPartyItem(AudioPartyQueueRow? row)
    {
        if (row is null || !IsAudioPartyInRoom)
        {
            return;
        }

        if (IsAudioPartyHost)
        {
            if (_audioPartyHost is { IsRunning: true } host)
            {
                try
                {
                    host.SelectItem(row.ItemId, play: true);
                }
                catch (Exception ex)
                {
                    AudioPartyError = ex.Message;
                }
            }
        }
        else if (_audioPartyClient is { IsConnected: true } client)
        {
            _ = client.SelectItemAsync(row.ItemId, play: true);
        }
    }

    private void RemoveAudioPartyItem(AudioPartyQueueRow? row)
    {
        if (row is null || !IsAudioPartyInRoom)
        {
            return;
        }

        if (IsAudioPartyHost)
        {
            if (_audioPartyHost is { IsRunning: true } host)
            {
                try
                {
                    host.RemoveItem(row.ItemId);
                }
                catch (Exception ex)
                {
                    AudioPartyError = ex.Message;
                }
            }
        }
        else if (_audioPartyClient is { IsConnected: true } client)
        {
            _ = client.RemoveItemAsync(row.ItemId);
        }
    }

    private void ClearAudioPartyQueue()
    {
        if (!IsAudioPartyInRoom)
        {
            return;
        }

        AudioPartyError = string.Empty;
        if (IsAudioPartyHost)
        {
            if (_audioPartyHost is { IsRunning: true } host)
            {
                try
                {
                    host.ClearQueue();
                    AudioPartyStatus = "Очередь очищена.";
                }
                catch (Exception ex)
                {
                    AudioPartyError = ex.Message;
                }
            }
        }
        else if (_audioPartyClient is { IsConnected: true } client)
        {
            _ = client.ClearQueueAsync();
            AudioPartyStatus = "Очередь очищена.";
        }
    }

    private void AddAudioPartySearchTrack(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        AudioPartyError = string.Empty;
        if (AddTracksToAudioParty(new[] { track }))
        {
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = $"«{track.DisplayArtist} — {track.DisplayTitle}» добавлен в общую очередь.";
            AudioPartyStatus = $"Трек «{track.DisplayTitle}» добавлен в общую очередь.";
        }
        else
        {
            AudioPartyPickerError = AudioPartyError;
        }
    }

    private void AddAllAudioPartySearchResults()
    {
        if (AudioPartySearchResults.Count == 0)
        {
            return;
        }

        var tracks = AudioPartySearchResults.ToList();
        AudioPartyError = string.Empty;
        if (AddTracksToAudioParty(tracks))
        {
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = $"В общую очередь добавлено треков: {tracks.Count}.";
            AudioPartyStatus = $"В общую очередь добавлено треков: {tracks.Count}.";
        }
        else
        {
            AudioPartyPickerError = AudioPartyError;
        }
    }

    private bool AddTracksToAudioParty(IEnumerable<VkAudioTrack> tracks)
    {
        if (!IsAudioPartyInRoom)
        {
            AudioPartyError = "Вы не в комнате.";
            return false;
        }

        var list = tracks
            .Where(track => track is not null && (!string.IsNullOrWhiteSpace(track.Title) || track.Id > 0))
            .ToList();
        if (list.Count == 0)
        {
            AudioPartyError = "Нечего добавить: список треков пуст.";
            return false;
        }

        var payload = list.Select(AudioPartyTrack.FromTrack).ToList();
        if (IsAudioPartyHost)
        {
            var host = _audioPartyHost;
            if (host is null || !host.IsRunning)
            {
                AudioPartyError = "Комната уже закрыта.";
                return false;
            }

            try
            {
                host.AddTracks(payload, AudioPartyNameInput);
                return true;
            }
            catch (Exception ex)
            {
                AudioPartyError = ex.Message;
                return false;
            }
        }

        var client = _audioPartyClient;
        if (client is null || !client.IsConnected)
        {
            AudioPartyError = "Соединение с комнатой потеряно.";
            return false;
        }

        _ = client.AddTracksAsync(payload);
        return true;
    }

    private async Task AddAudioPartyTrackToServiceAsync(AudioPartyQueueRow? row, string targetService)
    {
        if (row is null)
        {
            return;
        }

        var track = row.Track;
        var targetLabel = targetService == "vk" ? "VK" : "Яндекс Музыке";
        var sourceService = string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase)
            ? "yandex"
            : "vk";
        if (targetService == "vk")
        {
            if (!IsAuthorized)
            {
                AudioPartyStatus = "Войдите в VK, чтобы добавлять треки в любимые.";
                return;
            }
        }
        else if (!IsYandexAuthorized || _yandexService is null)
        {
            AudioPartyStatus = "Войдите в Яндекс Музыку, чтобы добавлять треки в любимые.";
            return;
        }

        AudioPartyError = string.Empty;
        AudioPartyStatus = "Добавляю трек…";
        try
        {
            var target = track;
            if (!string.Equals(sourceService, targetService, StringComparison.OrdinalIgnoreCase))
            {
                AudioPartyStatus = targetService == "vk" ? "Ищу трек в VK…" : "Ищу трек в Яндекс Музыке…";
                var match = await FindTransferMatchAsync(track, targetService, CancellationToken.None)
                    .ConfigureAwait(true);
                if (match is null)
                {
                    AudioPartyStatus = $"Трек «{track.DisplayArtist} — {track.DisplayTitle}» не найден в {targetLabel}.";
                    return;
                }

                target = match;
            }

            if (IsTrackFavorite(target))
            {
                AudioPartyStatus = $"Трек уже есть в любимых ({targetLabel}).";
                return;
            }

            AudioPartyStatus = $"Добавляю в любимые ({targetLabel})…";
            ErrorText = string.Empty;
            StatusText = string.Empty;
            await AddTrackToFavoritesAsync(target).ConfigureAwait(true);
            var failed = !string.IsNullOrWhiteSpace(ErrorText);
            var detail = failed ? ErrorText : StatusText;
            ErrorText = string.Empty;
            StatusText = string.Empty;
            if (failed)
            {
                AudioPartyStatus = $"Не удалось добавить в {targetLabel}: {detail}";
            }
            else
            {
                AudioPartyStatus = targetService == "vk"
                    ? $"«{target.DisplayArtist} — {target.DisplayTitle}» добавлен в любимые VK."
                    : $"«{target.DisplayArtist} — {target.DisplayTitle}» добавлен в любимые Яндекс Музыки.";
            }
        }
        catch (Exception ex)
        {
            AudioPartyStatus = $"Не удалось добавить в {targetLabel}: {ex.Message}";
        }
    }

    // ===================== Picker: треки, плейлисты, миксы =====================

    private void NotifyAudioPartyPickerProperties()
    {
        OnPropertyChanged(nameof(IsAudioPartyPickerSearchVisible));
        OnPropertyChanged(nameof(IsAudioPartyPickerTracksVisible));
        OnPropertyChanged(nameof(IsAudioPartyPickerPlaylistsVisible));
        OnPropertyChanged(nameof(IsAudioPartyPickerMixesVisible));
        OnPropertyChanged(nameof(IsAudioPartyPickerVkSource));
        OnPropertyChanged(nameof(IsAudioPartyPickerYandexSource));
        OnPropertyChanged(nameof(HasAudioPartyPickerItems));
        OnPropertyChanged(nameof(HasAudioPartySearchResults));
        OnPropertyChanged(nameof(AudioPartySearchHint));
        OnPropertyChanged(nameof(HasMoreAudioPartyFavorites));
        OnPropertyChanged(nameof(IsAudioPartyFavoritesLoadingMore));
        OnPropertyChanged(nameof(AudioPartyFavoritesMoreText));
        OnPropertyChanged(nameof(AudioPartyFavoritesAddAllText));
    }

    private void ResetAudioPartyPicker()
    {
        StopAudioPartySearchTimer();
        CloseAudioPartyPlaylistWindow();
        _audioPartyPickerGeneration++;
        _audioPartySearchGeneration++;
        _audioPartyFavoritesOffset = 0;
        _audioPartyFavoritesTotal = 0;
        _audioPartyFavoritesHasMore = false;
        _audioPartyFavoritesLoadingMore = false;
        if (_audioPartyFavoritesFilter.Length > 0)
        {
            _audioPartyFavoritesFilter = string.Empty;
            OnPropertyChanged(nameof(AudioPartyFavoritesFilter));
        }

        _audioPartyPickerKind = "search";
        _audioPartySearchQuery = string.Empty;
        OnPropertyChanged(nameof(AudioPartySearchQuery));
        IsAudioPartyPickerLoading = false;
        AudioPartyPickerStatus = string.Empty;
        AudioPartyPickerError = string.Empty;
        ReplaceAllItems(AudioPartyPickerTracks, Array.Empty<VkAudioTrack>());
        ReplaceAllItems(AudioPartyPickerPlaylists, Array.Empty<VkPlaylist>());
        ReplaceAllItems(AudioPartyPickerMixes, Array.Empty<MusicRecommendation>());
        ReplaceAllItems(AudioPartySearchResults, Array.Empty<VkAudioTrack>());
        NotifyAudioPartyPickerProperties();
    }

    private async Task SelectAudioPartyPickerKindAsync(string? kind)
    {
        var normalized = kind is "tracks" or "playlists" or "mixes" ? kind : "search";
        if (normalized == _audioPartyPickerKind)
        {
            // Повторный клик по активной вкладке «Поиск» запускает поиск заново.
            if (normalized == "search" && !string.IsNullOrWhiteSpace(_audioPartySearchQuery))
            {
                await SearchAudioPartyNowAsync().ConfigureAwait(true);
            }

            return;
        }

        _audioPartyPickerKind = normalized;
        NotifyAudioPartyPickerProperties();
        if (normalized == "search")
        {
            StopAudioPartySearchTimer();
            AudioPartyPickerError = string.Empty;
            if (string.IsNullOrWhiteSpace(_audioPartySearchQuery))
            {
                AudioPartyPickerStatus = string.Empty;
            }
            else
            {
                await RunAudioPartySearchAsync().ConfigureAwait(true);
            }

            return;
        }

        await LoadAudioPartyPickerAsync().ConfigureAwait(true);
    }

    private async Task SetAudioPartyPickerSourceAsync(string? source)
    {
        var normalized = string.Equals(source, "yandex", StringComparison.OrdinalIgnoreCase) ? "yandex" : "vk";
        if (normalized == _audioPartyPickerSource)
        {
            return;
        }

        _audioPartyPickerSource = normalized;
        NotifyAudioPartyPickerProperties();
        if (_audioPartyPickerKind == "search")
        {
            StopAudioPartySearchTimer();
            AudioPartyPickerError = string.Empty;
            ClearAudioPartySearchResults();
            if (!string.IsNullOrWhiteSpace(_audioPartySearchQuery))
            {
                await RunAudioPartySearchAsync().ConfigureAwait(true);
            }
            else
            {
                AudioPartyPickerStatus = string.Empty;
            }

            return;
        }

        await LoadAudioPartyPickerAsync().ConfigureAwait(true);
    }

    private bool IsAudioPartyPickerSourceAuthorized(string source) => source == "yandex"
        ? IsYandexAuthorized && _yandexService is not null
        : IsAuthorized && _service is not null;

    // ===================== Поиск по каталогу VK / Яндекс Музыки =====================

    private void StopAudioPartySearchTimer() => _audioPartySearchTimer?.Stop();

    private void ClearAudioPartySearchResults()
    {
        if (AudioPartySearchResults.Count == 0)
        {
            OnPropertyChanged(nameof(HasAudioPartySearchResults));
            OnPropertyChanged(nameof(HasAudioPartyPickerItems));
            OnPropertyChanged(nameof(AudioPartySearchHint));
            return;
        }

        ReplaceAllItems(AudioPartySearchResults, Array.Empty<VkAudioTrack>());
        OnPropertyChanged(nameof(HasAudioPartySearchResults));
        OnPropertyChanged(nameof(HasAudioPartyPickerItems));
        OnPropertyChanged(nameof(AudioPartySearchHint));
    }

    private void OnAudioPartySearchQueryChanged()
    {
        if (_audioPartySearchTimer is null)
        {
            _audioPartySearchTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(450),
            };
            _audioPartySearchTimer.Tick += (_, _) =>
            {
                _audioPartySearchTimer?.Stop();
                if (_audioPartyPickerKind == "search" && IsAudioPartyInRoom)
                {
                    _ = RunAudioPartySearchAsync();
                }
            };
        }

        _audioPartySearchTimer.Stop();
        OnPropertyChanged(nameof(AudioPartySearchHint));
        if (string.IsNullOrWhiteSpace(_audioPartySearchQuery))
        {
            _audioPartySearchGeneration++;
            ClearAudioPartySearchResults();
            IsAudioPartyPickerLoading = false;
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = string.Empty;
            return;
        }

        // Небольшая задержка, чтобы не отправлять запрос на каждую букву.
        _audioPartySearchTimer.Start();
    }

    private async Task SearchAudioPartyNowAsync()
    {
        StopAudioPartySearchTimer();
        await RunAudioPartySearchAsync().ConfigureAwait(true);
    }

    private async Task RunAudioPartySearchAsync()
    {
        var generation = ++_audioPartySearchGeneration;
        var source = _audioPartyPickerSource;
        var query = (_audioPartySearchQuery ?? string.Empty).Trim();
        var yandex = _yandexService;
        var vk = _service;
        AudioPartyPickerError = string.Empty;
        if (query.Length == 0)
        {
            ClearAudioPartySearchResults();
            AudioPartyPickerStatus = string.Empty;
            IsAudioPartyPickerLoading = false;
            return;
        }

        if (source == "yandex")
        {
            if (!IsYandexAuthorized || yandex is null)
            {
                ClearAudioPartySearchResults();
                AudioPartyPickerError = "Войдите в Яндекс Музыку, чтобы искать треки по каталогу.";
                AudioPartyPickerStatus = string.Empty;
                IsAudioPartyPickerLoading = false;
                return;
            }
        }
        else if (!IsAuthorized || vk is null)
        {
            ClearAudioPartySearchResults();
            AudioPartyPickerError = "Войдите в VK, чтобы искать треки по каталогу.";
            AudioPartyPickerStatus = string.Empty;
            IsAudioPartyPickerLoading = false;
            return;
        }

        IsAudioPartyPickerLoading = true;
        AudioPartyPickerStatus = "Ищу…";
        try
        {
            IReadOnlyList<VkAudioTrack> tracks;
            if (source == "yandex")
            {
                tracks = await yandex!.SearchAsync(query, AudioPartySearchLimit, CancellationToken.None)
                    .ConfigureAwait(true);
            }
            else
            {
                tracks = await vk!.SearchAsync(query, AudioPartySearchLimit, 0, CancellationToken.None)
                    .ConfigureAwait(true);
            }

            if (generation != _audioPartySearchGeneration || source != _audioPartyPickerSource)
            {
                return;
            }

            ReplaceAllItems(AudioPartySearchResults, tracks);
            OnPropertyChanged(nameof(HasAudioPartySearchResults));
            OnPropertyChanged(nameof(HasAudioPartyPickerItems));
            OnPropertyChanged(nameof(AudioPartySearchHint));
            AudioPartyPickerStatus = tracks.Count == 0 ? "Ничего не найдено." : string.Empty;
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            if (generation == _audioPartySearchGeneration)
            {
                AudioPartyPickerError = "VK не принял токен. Войдите в VK заново.";
                AudioPartyPickerStatus = string.Empty;
            }
        }
        catch (Exception ex)
        {
            if (generation == _audioPartySearchGeneration)
            {
                AudioPartyPickerError = "Поиск не удался: " + ex.Message;
                AudioPartyPickerStatus = string.Empty;
            }
        }
        finally
        {
            if (generation == _audioPartySearchGeneration)
            {
                IsAudioPartyPickerLoading = false;
            }
        }
    }

    private void ClearAudioPartyPickerItems()
    {
        ReplaceAllItems(AudioPartyPickerTracks, Array.Empty<VkAudioTrack>());
        ReplaceAllItems(AudioPartyPickerPlaylists, Array.Empty<VkPlaylist>());
        ReplaceAllItems(AudioPartyPickerMixes, Array.Empty<MusicRecommendation>());
        _audioPartyFavoritesOffset = 0;
        _audioPartyFavoritesTotal = 0;
        _audioPartyFavoritesHasMore = false;
        _audioPartyFavoritesLoadingMore = false;
        NotifyAudioPartyFavoritesProperties();
    }

    private void ResetAudioPartyFavoritesState()
    {
        _audioPartyFavoritesOffset = 0;
        _audioPartyFavoritesTotal = 0;
        _audioPartyFavoritesHasMore = true;
        _audioPartyFavoritesLoadingMore = false;
    }

    private void NotifyAudioPartyFavoritesProperties()
    {
        OnPropertyChanged(nameof(HasAudioPartyPickerItems));
        OnPropertyChanged(nameof(HasMoreAudioPartyFavorites));
        OnPropertyChanged(nameof(IsAudioPartyFavoritesLoadingMore));
        OnPropertyChanged(nameof(AudioPartyFavoritesMoreText));
        OnPropertyChanged(nameof(AudioPartyFavoritesAddAllText));
    }

    private int AppendAudioPartyPickerTracks(IReadOnlyList<VkAudioTrack> tracks)
    {
        var existing = new HashSet<string>(
            AudioPartyPickerTracks.Select(track => track.Key),
            StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var track in tracks)
        {
            if (track is null)
            {
                continue;
            }

            var key = track.Key;
            if (!string.IsNullOrEmpty(key) && !existing.Add(key))
            {
                continue;
            }

            AudioPartyPickerTracks.Add(track);
            added++;
        }

        if (added > 0)
        {
            OnPropertyChanged(nameof(HasAudioPartyPickerItems));
            OnPropertyChanged(nameof(AudioPartyFavoritesAddAllText));
            OnPropertyChanged(nameof(AudioPartyFavoritesMoreText));
        }

        return added;
    }

    /// <summary>
    /// Загружает одну страницу «Любимых» (VK или Яндекс Музыка) и добавляет её в
    /// список picker'а. Страницы по 100 треков: при прокрутке вниз догружаются
    /// следующие, пока не закончатся все любимые треки.
    /// </summary>
    private async Task LoadAudioPartyFavoritesPageAsync(int pickerGeneration, string source)
    {
        var offset = _audioPartyFavoritesOffset;
        IReadOnlyList<VkAudioTrack> page;
        if (source == "yandex")
        {
            var yandex = _yandexService;
            if (!IsYandexAuthorized || yandex is null)
            {
                _audioPartyFavoritesHasMore = false;
                return;
            }

            var total = _audioPartyFavoritesTotal;
            if (total <= 0)
            {
                try
                {
                    total = await yandex.GetLikedCountAsync(CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    total = 0;
                }

                if (pickerGeneration != _audioPartyPickerGeneration || source != _audioPartyPickerSource)
                {
                    return;
                }

                _audioPartyFavoritesTotal = total;
            }

            page = await yandex.GetLikedTracksAsync(AudioPartyFavoritesPageSize, offset, CancellationToken.None)
                .ConfigureAwait(true);
            if (page.Count == 0 && offset > 0 && total > offset)
            {
                // Отдельный кусок мог не загрузиться — пробуем ещё раз.
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(true);
                if (pickerGeneration != _audioPartyPickerGeneration || source != _audioPartyPickerSource)
                {
                    return;
                }

                page = await yandex.GetLikedTracksAsync(AudioPartyFavoritesPageSize, offset, CancellationToken.None)
                    .ConfigureAwait(true);
            }

            if (pickerGeneration != _audioPartyPickerGeneration || source != _audioPartyPickerSource)
            {
                return;
            }

            var yandexAdded = AppendAudioPartyPickerTracks(page);
            // offset Яндекса — индекс в списке лайков, поэтому двигаем его на размер
            // запрошенного куска; грузим, пока не дойдём до конца списка лайков.
            var yandexNext = AudioPartyPaging.ComputeFavoritesNextPage(
                offset,
                page.Count,
                yandexAdded,
                total,
                AudioPartyFavoritesPageSize);
            _audioPartyFavoritesOffset = yandexNext.NextOffset;
            _audioPartyFavoritesHasMore = yandexNext.HasMore;
        }
        else
        {
            if (!IsAuthorized || _service is null)
            {
                _audioPartyFavoritesHasMore = false;
                return;
            }

            var userId = _settings.VkUserId > 0 ? _settings.VkUserId : _vkUserCache?.Id ?? 0;
            if (userId <= 0)
            {
                _audioPartyFavoritesHasMore = false;
                return;
            }

            page = await _service
                .GetFavoritesAsync(userId, AudioPartyFavoritesPageSize, offset, CancellationToken.None)
                .ConfigureAwait(true);
            if (pickerGeneration != _audioPartyPickerGeneration || source != _audioPartyPickerSource)
            {
                return;
            }

            var vkAdded = AppendAudioPartyPickerTracks(page);
            // В VK страница может вернуть меньше 100 треков (например, 99), даже если
            // дальше ещё есть любимые, поэтому грузим до пустой страницы, а не до 100.
            var vkNext = AudioPartyPaging.ComputeFavoritesNextPage(
                offset,
                page.Count,
                vkAdded,
                0,
                AudioPartyFavoritesPageSize);
            _audioPartyFavoritesOffset = vkNext.NextOffset;
            _audioPartyFavoritesHasMore = vkNext.HasMore;
        }

        if (pickerGeneration != _audioPartyPickerGeneration || source != _audioPartyPickerSource)
        {
            return;
        }

        AudioPartyPickerStatus = AudioPartyPickerTracks.Count == 0
            ? (_audioPartyFavoritesHasMore ? "Загружаю…" : "Ничего не найдено.")
            : _audioPartyFavoritesHasMore
                ? $"Загружено: {AudioPartyPickerTracks.Count} • прокрутите список вниз или нажмите «Загрузить ещё»"
                : string.Empty;
        NotifyAudioPartyFavoritesProperties();
    }

    private async Task LoadMoreAudioPartyFavoritesAsync()
    {
        if (_audioPartyFavoritesLoadingMore
            || !_audioPartyFavoritesHasMore
            || _audioPartyPickerKind != "tracks"
            || !IsAudioPartyInRoom
            || IsAudioPartyPickerLoading)
        {
            return;
        }

        var pickerGeneration = _audioPartyPickerGeneration;
        var source = _audioPartyPickerSource;
        _audioPartyFavoritesLoadingMore = true;
        AudioPartyPickerError = string.Empty;
        NotifyAudioPartyFavoritesProperties();
        try
        {
            await LoadAudioPartyFavoritesPageAsync(pickerGeneration, source).ConfigureAwait(true);
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            if (pickerGeneration == _audioPartyPickerGeneration)
            {
                AudioPartyPickerError = "VK не принял токен. Войдите в VK заново.";
            }
        }
        catch (Exception ex)
        {
            if (pickerGeneration == _audioPartyPickerGeneration)
            {
                AudioPartyPickerError = "Не удалось догрузить треки: " + ex.Message;
            }
        }
        finally
        {
            if (pickerGeneration == _audioPartyPickerGeneration && source == _audioPartyPickerSource)
            {
                _audioPartyFavoritesLoadingMore = false;
                NotifyAudioPartyFavoritesProperties();
            }
        }
    }

    private async Task LoadAudioPartyPickerAsync()
    {
        var generation = ++_audioPartyPickerGeneration;
        var source = _audioPartyPickerSource;
        var kind = _audioPartyPickerKind;
        ClearAudioPartyPickerItems();
        AudioPartyPickerError = string.Empty;
        AudioPartyPickerStatus = "Загружаю…";
        IsAudioPartyPickerLoading = true;
        try
        {
            if (source == "yandex")
            {
                var yandex = _yandexService;
                if (!IsYandexAuthorized || yandex is null)
                {
                    AudioPartyPickerError = "Войдите в Яндекс Музыку, чтобы добавлять треки, плейлисты и миксы.";
                    AudioPartyPickerStatus = string.Empty;
                    return;
                }

                if (kind == "tracks")
                {
                    ResetAudioPartyFavoritesState();
                    await LoadAudioPartyFavoritesPageAsync(generation, source).ConfigureAwait(true);
                }
                else if (kind == "playlists")
                {
                    var playlists = await yandex.GetPlaylistsAsync(CancellationToken.None)
                        .ConfigureAwait(true);
                    if (generation != _audioPartyPickerGeneration)
                    {
                        return;
                    }

                    ReplaceAllItems(AudioPartyPickerPlaylists, playlists);
                }
                else
                {
                    var mixes = await LoadAudioPartyYandexMixesAsync(yandex).ConfigureAwait(true);
                    if (generation != _audioPartyPickerGeneration)
                    {
                        return;
                    }

                    ReplaceAllItems(AudioPartyPickerMixes, mixes);
                }
            }
            else
            {
                if (!IsAuthorized || _service is null)
                {
                    AudioPartyPickerError = "Войдите в VK, чтобы добавлять треки, плейлисты и миксы.";
                    AudioPartyPickerStatus = string.Empty;
                    return;
                }

                var userId = _settings.VkUserId > 0 ? _settings.VkUserId : _vkUserCache?.Id ?? 0;
                if (userId <= 0)
                {
                    AudioPartyPickerError = "Не удалось определить аккаунт VK. Войдите в VK заново.";
                    AudioPartyPickerStatus = string.Empty;
                    return;
                }

                if (kind == "tracks")
                {
                    ResetAudioPartyFavoritesState();
                    await LoadAudioPartyFavoritesPageAsync(generation, source).ConfigureAwait(true);
                }
                else if (kind == "playlists")
                {
                    var playlists = await _service.GetPlaylistsAsync(userId, 100, 0, CancellationToken.None)
                        .ConfigureAwait(true);
                    if (generation != _audioPartyPickerGeneration)
                    {
                        return;
                    }

                    ReplaceAllItems(AudioPartyPickerPlaylists, playlists);
                }
                else
                {
                    var mixes = await LoadAudioPartyVkMixesAsync(userId).ConfigureAwait(true);
                    if (generation != _audioPartyPickerGeneration)
                    {
                        return;
                    }

                    ReplaceAllItems(AudioPartyPickerMixes, mixes);
                }
            }

            if (generation != _audioPartyPickerGeneration)
            {
                return;
            }

            if (kind != "tracks")
            {
                AudioPartyPickerStatus = HasAudioPartyPickerItems ? string.Empty : "Ничего не найдено.";
            }

            OnPropertyChanged(nameof(HasAudioPartyPickerItems));
            NotifyAudioPartyFavoritesProperties();
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            if (generation == _audioPartyPickerGeneration)
            {
                AudioPartyPickerError = "VK не принял токен. Войдите в VK заново.";
                AudioPartyPickerStatus = string.Empty;
                _audioPartyFavoritesHasMore = false;
                NotifyAudioPartyFavoritesProperties();
            }
        }
        catch (Exception ex)
        {
            if (generation == _audioPartyPickerGeneration)
            {
                AudioPartyPickerError = "Не удалось загрузить список: " + ex.Message;
                AudioPartyPickerStatus = string.Empty;
                NotifyAudioPartyFavoritesProperties();
            }
        }
        finally
        {
            if (generation == _audioPartyPickerGeneration)
            {
                IsAudioPartyPickerLoading = false;
            }
        }
    }

    private async Task<List<MusicRecommendation>> LoadAudioPartyVkMixesAsync(long userId)
    {
        if (IsVkService && Recommendations.Count > 0)
        {
            return Recommendations.ToList();
        }

        if (_vkRecommendationsSnapshot.Count > 0)
        {
            return _vkRecommendationsSnapshot.ToList();
        }

        var poolTask = _service.GetRecommendationsAsync(userId, 100, 0, null, null, CancellationToken.None);
        var similarTask = _service.GetRecommendationsAsync(userId, 30, 0, "similar", null, CancellationToken.None);
        await Task.WhenAll(poolTask, similarTask).ConfigureAwait(true);
        var pool = await poolTask.ConfigureAwait(true);
        var similar = await similarTask.ConfigureAwait(true);
        return BuildVkRecommendations(pool, similar);
    }

    private async Task<List<MusicRecommendation>> LoadAudioPartyYandexMixesAsync(YandexMusicService yandex)
    {
        if (IsYandexService && Recommendations.Count > 0)
        {
            return Recommendations.ToList();
        }

        if (_yandexRecommendationsSnapshot.Count > 0)
        {
            return _yandexRecommendationsSnapshot.ToList();
        }

        var tasks = AudioPartyYandexMixStations
            .Select(async station =>
            {
                try
                {
                    return await yandex.GetWaveTracksAsync(station, 10, CancellationToken.None)
                        .ConfigureAwait(true);
                }
                catch (Exception)
                {
                    return (IReadOnlyList<VkAudioTrack>)Array.Empty<VkAudioTrack>();
                }
            })
            .ToList();
        var results = await Task.WhenAll(tasks).ConfigureAwait(true);
        var categories = new List<MusicRecommendation>();
        foreach (var tracks in results)
        {
            if (tracks.Count > 0)
            {
                AddRecommendation(categories, $"Микс #{categories.Count + 1}", tracks);
            }
        }

        return categories;
    }

    private void AddAudioPartyPickerTrack(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        AudioPartyError = string.Empty;
        if (AddTracksToAudioParty(new[] { track }))
        {
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = $"«{track.DisplayArtist} — {track.DisplayTitle}» добавлен в общую очередь.";
            AudioPartyStatus = $"Трек «{track.DisplayTitle}» добавлен в общую очередь.";
        }
        else
        {
            AudioPartyPickerError = AudioPartyError;
        }
    }

    private void AddAllAudioPartyPickerTracks()
    {
        if (AudioPartyPickerTracks.Count == 0)
        {
            return;
        }

        var tracks = AudioPartyPickerTracks.ToList();
        AudioPartyError = string.Empty;
        if (AddTracksToAudioParty(tracks))
        {
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = $"В общую очередь добавлено треков: {tracks.Count}.";
            AudioPartyStatus = $"В общую очередь добавлено треков: {tracks.Count}.";
        }
        else
        {
            AudioPartyPickerError = AudioPartyError;
        }
    }

    // ===================== Окно выбора треков плейлиста =====================

    private void NotifyAudioPartyPlaylistWindowProperties()
    {
        OnPropertyChanged(nameof(HasAudioPartyPlaylistWindowTracks));
        OnPropertyChanged(nameof(IsAudioPartyPlaylistWindowReady));
        OnPropertyChanged(nameof(HasMoreAudioPartyPlaylistTracks));
        OnPropertyChanged(nameof(AudioPartyPlaylistSelectionText));
        OnPropertyChanged(nameof(AudioPartyPlaylistAddSelectedText));
    }

    private void CloseAudioPartyPlaylistWindow()
    {
        _audioPartyPlaylistWindowGeneration++;
        _audioPartyPlaylistWindowPlaylist = null;
        _audioPartyPlaylistWindowOffset = 0;
        _audioPartyPlaylistWindowHasMore = false;
        if (_audioPartyPlaylistWindowFilter.Length > 0)
        {
            _audioPartyPlaylistWindowFilter = string.Empty;
            OnPropertyChanged(nameof(AudioPartyPlaylistWindowFilter));
        }

        IsAudioPartyPlaylistWindowVisible = false;
        IsAudioPartyPlaylistWindowLoading = false;
        AudioPartyPlaylistWindowStatus = string.Empty;
        AudioPartyPlaylistWindowError = string.Empty;
        AudioPartyPlaylistWindowTitle = string.Empty;
        ReplaceAllItems(AudioPartyPlaylistWindowTracks, Array.Empty<AudioPartyPlaylistTrackRow>());
        NotifyAudioPartyPlaylistWindowProperties();
    }

    private int AppendAudioPartyPlaylistWindowTracks(IReadOnlyList<VkAudioTrack> tracks)
    {
        var existing = new HashSet<string>(
            AudioPartyPlaylistWindowTracks.Select(row => row.Track.Key),
            StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var track in tracks)
        {
            if (track is null)
            {
                continue;
            }

            var key = track.Key;
            if (!string.IsNullOrEmpty(key) && !existing.Add(key))
            {
                continue;
            }

            AudioPartyPlaylistWindowTracks.Add(
                new AudioPartyPlaylistTrackRow(track, isSelected: true, OnAudioPartyPlaylistSelectionChanged));
            added++;
        }

        if (added > 0)
        {
            NotifyAudioPartyPlaylistWindowProperties();
        }

        return added;
    }

    /// <summary>
    /// Догружает страницы VK-плейлиста (по 100 треков), пока не загрузится весь
    /// плейлист или не упрёмся в лимит страниц / ошибку сети. Прогресс пишется в
    /// статус окна; при ошибке остаётся кнопка «Загрузить ещё».
    /// </summary>
    private async Task<bool> LoadAudioPartyPlaylistPagesAsync(int generation, VkPlaylist playlist, int expectedTotal)
    {
        if (!IsAuthorized || _service is null)
        {
            AudioPartyPlaylistWindowError = "Войдите в VK, чтобы открыть плейлист.";
            AudioPartyPlaylistWindowStatus = string.Empty;
            _audioPartyPlaylistWindowHasMore = false;
            return false;
        }

        var service = _service;
        var result = await AudioPartyPaging.LoadAllPagesAsync(
                _audioPartyPlaylistWindowOffset,
                AudioPartyPlaylistPageSize,
                AudioPartyPlaylistMaxPages,
                offset => service.GetPlaylistTracksAsync(playlist, AudioPartyPlaylistPageSize, offset, CancellationToken.None),
                page => AppendAudioPartyPlaylistWindowTracks(page),
                (newOffset, added, hasMore) =>
                {
                    _audioPartyPlaylistWindowOffset = newOffset;
                    _audioPartyPlaylistWindowHasMore = hasMore;
                    if (hasMore)
                    {
                        var loaded = AudioPartyPlaylistWindowTracks.Count;
                        AudioPartyPlaylistWindowStatus = expectedTotal > loaded
                            ? $"Загружено {loaded} из {expectedTotal}…"
                            : $"Загружено {loaded}…";
                        NotifyAudioPartyPlaylistWindowProperties();
                    }
                },
                () => generation != _audioPartyPlaylistWindowGeneration || !IsAudioPartyInRoom,
                expectedTotal)
            .ConfigureAwait(true);
        if (generation != _audioPartyPlaylistWindowGeneration || !IsAudioPartyInRoom)
        {
            return false;
        }

        _audioPartyPlaylistWindowHasMore = result.HasMore;
        AudioPartyPlaylistWindowStatus = AudioPartyPlaylistWindowTracks.Count == 0 && !_audioPartyPlaylistWindowHasMore
            ? "В плейлисте нет треков."
            : _audioPartyPlaylistWindowHasMore
                ? $"Загружено треков: {AudioPartyPlaylistWindowTracks.Count}. Нажмите «Загрузить ещё», чтобы продолжить."
                : string.Empty;
        NotifyAudioPartyPlaylistWindowProperties();
        return true;
    }

    private async Task OpenAudioPartyPlaylistAsync(VkPlaylist? playlist)
    {
        if (playlist is null || !IsAudioPartyInRoom)
        {
            return;
        }

        var source = _audioPartyPickerSource;
        var generation = ++_audioPartyPlaylistWindowGeneration;
        _audioPartyPlaylistWindowPlaylist = playlist;
        _audioPartyPlaylistWindowSource = source;
        _audioPartyPlaylistWindowOffset = 0;
        _audioPartyPlaylistWindowHasMore = source != "yandex";
        AudioPartyPlaylistWindowTitle = $"Плейлист «{playlist.Title}»";
        AudioPartyPlaylistWindowStatus = "Загружаю треки…";
        AudioPartyPlaylistWindowError = string.Empty;
        ReplaceAllItems(AudioPartyPlaylistWindowTracks, Array.Empty<AudioPartyPlaylistTrackRow>());
        NotifyAudioPartyPlaylistWindowProperties();
        IsAudioPartyPlaylistWindowVisible = true;
        IsAudioPartyPlaylistWindowLoading = true;
        try
        {
            if (source == "yandex")
            {
                var yandex = _yandexService;
                if (!IsYandexAuthorized || yandex is null)
                {
                    AudioPartyPlaylistWindowError = "Войдите в Яндекс Музыку, чтобы открыть плейлист.";
                    AudioPartyPlaylistWindowStatus = string.Empty;
                    return;
                }

                var tracks = await yandex.GetPlaylistTracksAsync(playlist, CancellationToken.None)
                    .ConfigureAwait(true);
                if (generation != _audioPartyPlaylistWindowGeneration || !IsAudioPartyInRoom)
                {
                    return;
                }

                AppendAudioPartyPlaylistWindowTracks(tracks);
                _audioPartyPlaylistWindowHasMore = false;
                AudioPartyPlaylistWindowStatus = AudioPartyPlaylistWindowTracks.Count == 0
                    ? "В плейлисте нет треков."
                    : string.Empty;
                NotifyAudioPartyPlaylistWindowProperties();
            }
            else
            {
                await LoadAudioPartyPlaylistPagesAsync(generation, playlist, Math.Max(0, playlist.Count))
                    .ConfigureAwait(true);
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            if (generation == _audioPartyPlaylistWindowGeneration)
            {
                AudioPartyPlaylistWindowError = "VK не принял токен. Войдите в VK заново.";
                AudioPartyPlaylistWindowStatus = string.Empty;
            }
        }
        catch (Exception ex)
        {
            if (generation == _audioPartyPlaylistWindowGeneration)
            {
                AudioPartyPlaylistWindowError = "Не удалось загрузить плейлист: " + ex.Message
                    + (AudioPartyPlaylistWindowTracks.Count > 0
                        ? " Часть треков уже загружена — нажмите «Загрузить ещё»."
                        : string.Empty);
                AudioPartyPlaylistWindowStatus = string.Empty;
            }
        }
        finally
        {
            if (generation == _audioPartyPlaylistWindowGeneration)
            {
                IsAudioPartyPlaylistWindowLoading = false;
                NotifyAudioPartyPlaylistWindowProperties();
            }
        }
    }

    private async Task LoadMoreAudioPartyPlaylistTracksAsync()
    {
        if (!IsAudioPartyPlaylistWindowVisible
            || IsAudioPartyPlaylistWindowLoading
            || !_audioPartyPlaylistWindowHasMore
            || _audioPartyPlaylistWindowSource != "vk")
        {
            return;
        }

        var playlist = _audioPartyPlaylistWindowPlaylist;
        if (playlist is null)
        {
            return;
        }

        var generation = _audioPartyPlaylistWindowGeneration;
        AudioPartyPlaylistWindowError = string.Empty;
        AudioPartyPlaylistWindowStatus = "Загружаю…";
        IsAudioPartyPlaylistWindowLoading = true;
        NotifyAudioPartyPlaylistWindowProperties();
        try
        {
            await LoadAudioPartyPlaylistPagesAsync(generation, playlist, Math.Max(0, playlist.Count))
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (generation == _audioPartyPlaylistWindowGeneration)
            {
                AudioPartyPlaylistWindowError = "Не удалось загрузить плейлист: " + ex.Message;
                AudioPartyPlaylistWindowStatus = string.Empty;
            }
        }
        finally
        {
            if (generation == _audioPartyPlaylistWindowGeneration)
            {
                IsAudioPartyPlaylistWindowLoading = false;
                NotifyAudioPartyPlaylistWindowProperties();
            }
        }
    }

    private void OnAudioPartyPlaylistSelectionChanged()
    {
        OnPropertyChanged(nameof(AudioPartyPlaylistSelectionText));
        OnPropertyChanged(nameof(AudioPartyPlaylistAddSelectedText));
    }

    private void SetAudioPartyPlaylistSelection(bool selected)
    {
        foreach (var row in AudioPartyPlaylistWindowTracks)
        {
            row.IsSelected = selected;
        }

        OnAudioPartyPlaylistSelectionChanged();
    }

    private void AddSelectedAudioPartyPlaylistTracks()
    {
        if (!IsAudioPartyPlaylistWindowVisible || IsAudioPartyPlaylistWindowLoading)
        {
            return;
        }

        AudioPartyPlaylistWindowError = string.Empty;
        var tracks = AudioPartyPlaylistWindowTracks
            .Where(row => row.IsSelected)
            .Select(row => row.Track)
            .ToList();
        if (tracks.Count == 0)
        {
            AudioPartyPlaylistWindowError = "Отметьте хотя бы один трек.";
            return;
        }

        AddAudioPartyPlaylistTracksToRoom(tracks, AudioPartyPlaylistWindowTitle);
    }

    private void AddWholeAudioPartyPlaylist()
    {
        if (!IsAudioPartyPlaylistWindowVisible || IsAudioPartyPlaylistWindowLoading)
        {
            return;
        }

        AudioPartyPlaylistWindowError = string.Empty;
        var tracks = AudioPartyPlaylistWindowTracks.Select(row => row.Track).ToList();
        if (tracks.Count == 0)
        {
            AudioPartyPlaylistWindowError = "В плейлисте нет треков.";
            return;
        }

        AddAudioPartyPlaylistTracksToRoom(tracks, AudioPartyPlaylistWindowTitle);
    }

    private void AddAudioPartyPlaylistTracksToRoom(List<VkAudioTrack> tracks, string sourceTitle)
    {
        AudioPartyError = string.Empty;
        if (AddTracksToAudioParty(tracks))
        {
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = $"{sourceTitle}: в общую очередь добавлено треков: {tracks.Count}.";
            AudioPartyStatus = $"{sourceTitle}: добавлено треков: {tracks.Count}.";
            CloseAudioPartyPlaylistWindow();
        }
        else
        {
            AudioPartyPlaylistWindowError = string.IsNullOrWhiteSpace(AudioPartyError)
                ? "Не удалось добавить треки."
                : AudioPartyError;
        }
    }

    // ===================== Закрытие комнаты, смена хоста, участники =====================

    private void RequestCloseAudioPartyRoom()
    {
        if (!IsAudioPartyInRoom)
        {
            return;
        }

        if (!IsAudioPartyHost)
        {
            _ = LeaveAudioPartyAsync();
            return;
        }

        var queueCount = _audioPartyQueueItems.Count;
        var saved = FindSavedAudioPartyRoom(_audioPartyRoomLogin);
        var successor = FindAudioPartySuccessor();
        var countNoun = Plural(queueCount, "трек", "трека", "треков");
        string savePart;
        if (queueCount > 0)
        {
            savePart = $"Сохранить очередь комнаты «{_audioPartyRoomLogin}» ({queueCount} {countNoun})? "
                       + "При следующем создании комнаты с этим логином она восстановится.";
        }
        else if (saved is not null)
        {
            savePart = "В очереди нет треков — ранее сохранённая очередь останется без изменений.";
        }
        else
        {
            savePart = "В очереди нет треков — сохранять нечего.";
        }

        AudioPartyClosePromptText = successor is not null
            ? $"{savePart}\n\nПосле выхода комната продолжит работу: новым хостом станет «{successor.Name}»."
            : $"{savePart}\n\nПосле выхода комната закроется.";
        AudioPartyClosePromptSaveText = successor is not null ? "Сохранить и выйти" : "Сохранить и закрыть";
        AudioPartyError = string.Empty;
        IsAudioPartyClosePromptVisible = true;
    }

    private AudioPartyParticipant? FindAudioPartySuccessor() =>
        AudioPartyParticipants.FirstOrDefault(participant => !participant.IsHost);

    private async Task LeaveAudioPartyHostWithPromptAsync(bool save)
    {
        IsAudioPartyClosePromptVisible = false;
        if (!IsAudioPartyInRoom || !IsAudioPartyHost)
        {
            return;
        }

        var host = _audioPartyHost;
        if (host is null || !host.IsRunning)
        {
            DetachAudioPartyLocally(closePicker: true);
            return;
        }

        var login = _audioPartyRoomLogin;
        var queueCount = _audioPartyQueueItems.Count;
        var countNoun = Plural(queueCount, "трек", "трека", "треков");
        var hasGuests = AudioPartyParticipants.Any(participant => !participant.IsHost);
        var handoffState = BuildAudioPartyHandoffState();
        if (save)
        {
            SaveCurrentAudioPartyRoom();
        }

        if (hasGuests)
        {
            AudioPartyError = string.Empty;
            AudioPartyStatus = "Передаю комнату новому хосту…";
            var result = await host
                .TransferHostAsync(null, handoffState, oldHostStaysAsGuest: false, CancellationToken.None)
                .ConfigureAwait(true);
            if (!result.Success)
            {
                AudioPartyError = string.IsNullOrWhiteSpace(result.Error)
                    ? "Не удалось передать комнату другому участнику. Попробуйте ещё раз."
                    : result.Error;
                AudioPartyStatus = string.Empty;
                return;
            }

            DetachAudioPartyLocally(closePicker: true);
            AudioPartyError = string.Empty;
            AudioPartyStatus = save && queueCount > 0
                ? $"Вы вышли из комнаты. Очередь сохранена ({queueCount} {countNoun}). Новый хост — «{result.NewHostName}»."
                : $"Вы вышли из комнаты. Новый хост — «{result.NewHostName}».";
            return;
        }

        DetachAudioPartyLocally(closePicker: true);
        try
        {
            await host.StopAsync("Комната закрыта.").ConfigureAwait(true);
            await host.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Комната уже остановлена.
        }

        AudioPartyError = string.Empty;
        AudioPartyStatus = save && queueCount > 0
            ? $"Комната «{login}» закрыта. Очередь сохранена ({queueCount} {countNoun}) — она восстановится при следующем создании комнаты с этим логином."
            : $"Комната «{login}» закрыта.";
    }

    private async Task AssignAudioPartyHostAsync(AudioPartyParticipant? participant)
    {
        if (participant is null
            || participant.IsHost
            || !IsAudioPartyInRoom
            || !IsAudioPartyHost
            || IsAudioPartyBusy)
        {
            return;
        }

        var host = _audioPartyHost;
        if (host is null || !host.IsRunning)
        {
            return;
        }

        IsAudioPartyBusy = true;
        AudioPartyError = string.Empty;
        AudioPartyStatus = $"Передаю права хоста участнику «{participant.Name}»…";
        try
        {
            var handoffState = BuildAudioPartyHandoffState();
            var myParticipantId = host.HostParticipantId;
            var myName = host.HostName;
            var login = host.Login;
            var roomKey = host.RoomKey;
            var result = await host
                .TransferHostAsync(participant.Id, handoffState, oldHostStaysAsGuest: true, CancellationToken.None)
                .ConfigureAwait(true);
            if (!result.Success)
            {
                AudioPartyError = string.IsNullOrWhiteSpace(result.Error)
                    ? "Не удалось назначить нового хоста."
                    : result.Error;
                AudioPartyStatus = string.Empty;
                return;
            }

            // Старый хост остаётся в комнате как обычный участник и переподключается к новому хосту.
            _audioPartyHost = null;
            StopAudioPartyHeartbeat();
            var ok = await ReconnectAudioPartyClientAsync(
                    login,
                    roomKey,
                    myName,
                    result.NewHostAddress,
                    result.NewHostPort,
                    myParticipantId,
                    enterRoomMode: false)
                .ConfigureAwait(true);
            if (ok)
            {
                AudioPartyError = string.Empty;
                AudioPartyStatus = $"Новый хост комнаты — «{participant.Name}». Вы остались в комнате как участник.";
            }
            else if (IsAudioPartyInRoom)
            {
                DetachAudioPartyLocally(closePicker: true);
                AudioPartyError = "Не удалось подключиться к новому хосту комнаты.";
                AudioPartyStatus = "Вы больше не в комнате.";
            }
        }
        finally
        {
            IsAudioPartyBusy = false;
        }
    }

    private void KickAudioPartyParticipant(AudioPartyParticipant? participant)
    {
        if (participant is null || participant.IsHost || !IsAudioPartyInRoom || !IsAudioPartyHost)
        {
            return;
        }

        var host = _audioPartyHost;
        if (host is null || !host.IsRunning)
        {
            return;
        }

        try
        {
            host.KickParticipant(participant.Id, "Хост удалил вас из комнаты.");
            AudioPartyError = string.Empty;
            AudioPartyStatus = $"Участник «{participant.Name}» удалён из комнаты.";
        }
        catch (Exception ex)
        {
            AudioPartyError = ex.Message;
        }
    }

    private async Task<bool> ReconnectAudioPartyClientAsync(
        string login,
        string roomKey,
        string joinName,
        string hostAddress,
        int port,
        string? rejoinParticipantId,
        bool enterRoomMode)
    {
        var generation = _audioPartySession;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (generation != _audioPartySession || !IsAudioPartyInRoom)
            {
                return false;
            }

            try
            {
                var client = await AudioPartyClient
                    .ConnectWithKeyAsync(
                        login,
                        roomKey,
                        joinName,
                        $"{hostAddress}:{port}",
                        rejoinParticipantId,
                        CancellationToken.None)
                    .ConfigureAwait(true);
                if (generation != _audioPartySession || !IsAudioPartyInRoom)
                {
                    await client.CloseAsync().ConfigureAwait(true);
                    return false;
                }

                AttachAudioPartyClient(client, enterRoomMode);
                return true;
            }
            catch (Exception)
            {
                await Task.Delay(300 + attempt * 150).ConfigureAwait(true);
            }
        }

        return false;
    }

    private AudioPartyPlaybackState BuildAudioPartyHandoffState()
    {
        var state = _audioPartyState;
        double position;
        bool playing;
        double speed;
        if (Player.IsRoomPlaybackSettled)
        {
            playing = Player.IsPlaying;
            position = Math.Max(0, Player.PositionSeconds);
            speed = AudioPartyProtocol.ClampSpeed(Player.Speed);
        }
        else
        {
            playing = state?.IsPlaying ?? false;
            speed = AudioPartyProtocol.ClampSpeed(state?.Speed ?? 1.0);
            var elapsed = Math.Max(0, Environment.TickCount64 - _audioPartyStateSyncedAtMs) / 1000.0;
            position = Math.Max(0, state?.PositionSeconds ?? 0) + (playing ? elapsed * speed : 0);
        }

        return new AudioPartyPlaybackState
        {
            CurrentItemId = _audioPartyCurrentItemId,
            IsPlaying = playing,
            PositionSeconds = position,
            Speed = speed,
        };
    }

    private static AudioPartyQueueItem CloneAudioPartyQueueItem(AudioPartyQueueItem item) => new()
    {
        Id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id,
        AddedBy = item.AddedBy ?? string.Empty,
        Track = new AudioPartyTrack
        {
            Service = item.Track.Service,
            Id = item.Track.Id,
            OwnerId = item.Track.OwnerId,
            AccessKey = item.Track.AccessKey,
            Title = item.Track.Title,
            Artist = item.Track.Artist,
            Duration = item.Track.Duration,
            AlbumId = item.Track.AlbumId,
            AlbumTitle = item.Track.AlbumTitle,
            ThumbUrl = item.Track.ThumbUrl,
            HasLyrics = item.Track.HasLyrics,
            IsCensored = item.Track.IsCensored,
            IsExplicit = item.Track.IsExplicit,
        },
    };

    // ===================== Сохранение и восстановление комнат =====================

    private static string AudioPartySavedRoomsPath => Path.Combine(AppPaths.DataDir, "audio_party_rooms.json");

    private void LoadSavedAudioPartyRooms()
    {
        try
        {
            if (!File.Exists(AudioPartySavedRoomsPath))
            {
                return;
            }

            var json = File.ReadAllText(AudioPartySavedRoomsPath, Encoding.UTF8);
            var items = JsonSerializer.Deserialize<List<AudioPartySavedRoom>>(json, AudioPartyProtocol.JsonOptions)
                        ?? new List<AudioPartySavedRoom>();
            var valid = items
                .Where(room => room is not null && !string.IsNullOrWhiteSpace(room.Login))
                .OrderByDescending(room => room.SavedAt)
                .Take(AudioPartySavedRoomsLimit)
                .ToList();
            ReplaceAllItems(AudioPartySavedRooms, valid);
            OnPropertyChanged(nameof(HasAudioPartySavedRooms));
            OnPropertyChanged(nameof(AudioPartySavedRoomHint));
        }
        catch (Exception)
        {
            // Повреждённый файл сохранённых комнат не должен мешать работе.
        }
    }

    private void PersistSavedAudioPartyRooms()
    {
        try
        {
            var directory = Path.GetDirectoryName(AudioPartySavedRoomsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(AudioPartySavedRooms.ToList(), AudioPartyProtocol.JsonOptions);
            File.WriteAllText(AudioPartySavedRoomsPath, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            _journal.Warn("Аудиопати: не удалось сохранить комнату: " + ex.Message);
        }
    }

    private AudioPartySavedRoom? FindSavedAudioPartyRoom(string? login)
    {
        var clean = (login ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return null;
        }

        return AudioPartySavedRooms.FirstOrDefault(room =>
            string.Equals(room.Login, clean, StringComparison.OrdinalIgnoreCase));
    }

    private void SaveCurrentAudioPartyRoom()
    {
        if (!IsAudioPartyInRoom || !IsAudioPartyHost)
        {
            return;
        }

        var login = (_audioPartyRoomLogin ?? string.Empty).Trim();
        if (login.Length == 0)
        {
            return;
        }

        var items = _audioPartyQueueItems
            .Where(item => item?.Track is not null)
            .Select(CloneAudioPartyQueueItem)
            .ToList();
        if (items.Count == 0)
        {
            return;
        }

        var saved = new AudioPartySavedRoom
        {
            Login = login,
            RoomKey = _audioPartyHost?.RoomKey ?? string.Empty,
            Queue = items,
            CurrentItemId = _audioPartyCurrentItemId,
            PositionSeconds = BuildAudioPartyHandoffState().PositionSeconds,
            Speed = AudioPartyProtocol.ClampSpeed(_audioPartyState?.Speed ?? Player.Speed),
            SavedAt = DateTimeOffset.Now,
        };
        for (var i = AudioPartySavedRooms.Count - 1; i >= 0; i--)
        {
            if (string.Equals(AudioPartySavedRooms[i].Login, login, StringComparison.OrdinalIgnoreCase))
            {
                AudioPartySavedRooms.RemoveAt(i);
            }
        }

        AudioPartySavedRooms.Insert(0, saved);
        while (AudioPartySavedRooms.Count > AudioPartySavedRoomsLimit)
        {
            AudioPartySavedRooms.RemoveAt(AudioPartySavedRooms.Count - 1);
        }

        PersistSavedAudioPartyRooms();
        OnPropertyChanged(nameof(HasAudioPartySavedRooms));
        OnPropertyChanged(nameof(AudioPartySavedRoomHint));
    }

    /// <summary>
    /// Кнопка «Создать снова» у сохранённой комнаты: сразу открывает комнату с тем же
    /// ключом и восстанавливает очередь — пароль вводить не нужно. Для старых
    /// сохранений без ключа просто подставляет логин и просит ввести пароль.
    /// </summary>
    private async Task RecreateSavedAudioPartyRoomAsync(AudioPartySavedRoom? saved)
    {
        if (saved is null || IsAudioPartyBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(saved.RoomKey))
        {
            AudioPartyLoginInput = saved.Login;
            AudioPartyError = string.Empty;
            AudioPartyStatus = $"Введите пароль комнаты «{saved.Login}» и нажмите «Создать комнату» — "
                               + $"сохранённая очередь ({saved.TrackCount} {Plural(saved.TrackCount, "трек", "трека", "треков")}) восстановится.";
            return;
        }

        if (IsAudioPartyInRoom)
        {
            await LeaveAudioPartyAsync().ConfigureAwait(true);
        }

        IsAudioPartyBusy = true;
        AudioPartyError = string.Empty;
        AudioPartyStatus = $"Восстанавливаю комнату «{saved.Login}»…";
        try
        {
            var host = await AudioPartyHost
                .StartWithKeyAsync(saved.Login, saved.RoomKey, AudioPartyNameInput, AudioPartyAllowLanJoin, CancellationToken.None)
                .ConfigureAwait(true);
            var restoredCount = 0;
            if (saved.Queue.Count > 0)
            {
                host.LoadQueue(saved.Queue, saved.CurrentItemId, saved.PositionSeconds, saved.Speed);
                restoredCount = saved.Queue.Count;
            }

            AttachAudioPartyHost(host);
            AudioPartyLoginInput = saved.Login;
            AudioPartyStatus = restoredCount > 0
                ? $"Комната «{host.Login}» восстановлена. Ваша очередь: {restoredCount} {Plural(restoredCount, "трек", "трека", "треков")}."
                : $"Комната «{host.Login}» восстановлена.";
        }
        catch (AudioPartyException ex)
        {
            AudioPartyError = ex.Message;
            AudioPartyStatus = string.Empty;
        }
        catch (Exception ex)
        {
            AudioPartyError = "Не удалось восстановить комнату: " + ex.Message;
            AudioPartyStatus = string.Empty;
        }
        finally
        {
            IsAudioPartyBusy = false;
        }
    }

    private static bool MatchesAudioPartyTrackFilter(VkAudioTrack? track, string? filter)
    {
        if (track is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        var haystack = (track.DisplayTitle + " " + track.DisplayArtist + " " + (track.Artist ?? string.Empty))
            .ToLowerInvariant();
        foreach (var token in filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void DeleteSavedAudioPartyRoom(AudioPartySavedRoom? saved)
    {
        if (saved is null)
        {
            return;
        }

        if (AudioPartySavedRooms.Remove(saved))
        {
            PersistSavedAudioPartyRooms();
            OnPropertyChanged(nameof(HasAudioPartySavedRooms));
            OnPropertyChanged(nameof(AudioPartySavedRoomHint));
        }
    }

    private void AddAudioPartyPickerMix(MusicRecommendation? mix)
    {
        if (mix is null)
        {
            return;
        }

        var tracks = mix.Tracks.ToList();
        AudioPartyError = string.Empty;
        if (AddTracksToAudioParty(tracks))
        {
            AudioPartyPickerError = string.Empty;
            AudioPartyPickerStatus = $"Микс «{mix.Title}» добавлен в общую очередь: {tracks.Count}.";
            AudioPartyStatus = $"Микс «{mix.Title}» добавлен в общую очередь.";
        }
        else
        {
            AudioPartyPickerError = AudioPartyError;
        }
    }
}
