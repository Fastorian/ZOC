using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicPlayerViewModel : ObservableObject
{
    private readonly MusicViewModel _owner;
    private readonly Journal _journal;
    private readonly Random _random = new();
    private readonly MediaPlayer _player = new();
    private CancellationTokenSource? _playCts;
    private int _playGeneration;
    private int _sourceOpenedGeneration;
    private int _playbackSession;
    private IReadOnlyList<VkAudioTrack> _queue = Array.Empty<VkAudioTrack>();
    private int _index = -1;
    private readonly HashSet<int> _shufflePlayed = new();
    private VkAudioTrack? _current;
    private bool _isPlaying;
    private bool _repeat;
    private bool _shuffle;
    private string _statusText = string.Empty;
    private readonly DispatcherTimer _positionTimer;
    private readonly DispatcherTimer _volumeFadeTimer;
    private DateTime _volumeFadeStarted;
    private double _positionSeconds;
    private string _positionText = "0:00";
    private double _durationSeconds;
    private double _volume = 70;
    private bool _updatingPosition;
    private bool _isLoading;
    private double _loadProgress;
    private bool _usingRemote;
    private string? _remoteFallbackKey;
    private string? _currentLocalFile;
    private string? _retriedLocalKey;
    private bool _isSeeking;
    private long _seekHoldUntil;
    private bool _hasSource;
    private double _speed = 1.0;
    private readonly ObservableCollection<MusicSpeedOption> _speedOptions;
    private readonly AudioSpectrumService _spectrum = new();
    private readonly DispatcherTimer _spectrumWatchdog;
    private readonly PitchAudioPlayer _pitch = new();
    private bool _usingPitch;
    private bool _speedSwitchInProgress;
    private int _crossfadeSeconds;
    private bool _volumeNormalization;
    private bool _equalizerEnabled;
    private string _equalizerPreset = "flat";
    private bool _monoAudio;
    private int _outputDevice = -1;
    private bool _refreshingOutputDevices;
    private string _backButtonMode = "smart";
    private int _backButtonThreshold = 3;
    private bool _resumeEnabled = true;
    private bool _autoDownloadEnabled = true;
    private string _playerStyle = "standard";
    private double[] _equalizerGains = new double[9];
    private bool _applyingPreset;
    private bool _crossfadeActive;
    private DispatcherTimer? _crossfadeTimer;
    private double _pendingResumeSeconds;
    private string? _pendingResumeKey;
    private DispatcherTimer? _audioSettingsTimer;
    private bool _audioSettingsDirty;
    private string? _prefetchKey;
    private bool? _favoriteOverride;
    private string? _favoriteOverrideKey;
    private long _prefetchRetryAt;
    private CancellationTokenSource? _prefetchCts;
    private bool _pauseAfterRestart;
    private bool _suppressMediaEnded;
    private int _spectrumConsumers;
    private int _pitchGeneration;
    private double _bassLevel;
    private double _midLevel;
    private double _highLevel;
    private double _pendingBass;
    private double _pendingMid;
    private double _pendingHigh;
    private float[] _spectrumBands = Array.Empty<float>();
    private float[]? _pendingBands;
    private bool _spectrumDispatchPending;
    private string _lyricsText = string.Empty;
    private bool _isLyricsVisible;
    private static readonly System.Text.RegularExpressions.Regex LyricsTimestampRegex = new(
        @"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]",
        System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex LrcMetadataRegex = new(
        @"^\[(ar|ti|al|by|offset|length|re|ve|tool):[^\]]*\]$",
        System.Text.RegularExpressions.RegexOptions.Compiled
        | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private bool _isLyricsLoading;
    private int _lyricsGeneration;
    private CancellationTokenSource? _lyricsCts;
    private int _currentLyricIndex = -1;
    private double _lyricsFontSize = 30;
    private double _lyricsPlainFontSize = 24;
    private int _lyricsFontWeight = 700;
    private TextAlignment _lyricsAlignment = TextAlignment.Center;
    private double _lyricsMaxWidth = 340;
    private double _lyricsOffsetSeconds;
    private double _lyricsLineSpacing = 1.32;
    private FontFamily _lyricsFontFamily = new("Segoe UI");
    private bool _lyricsSettingsReady;
    private bool _lyricsLoadedForCurrent;
    private DispatcherTimer? _lyricsSaveTimer;
    private bool _lyricsSaveDirty;
    private bool _hasPlainLyrics;

    public MusicPlayerViewModel(MusicViewModel owner, Journal journal)
    {
        _owner = owner;
        _journal = journal;
        _uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        LyricsLines.CollectionChanged += (_, _) =>
            OnPropertyChanged(nameof(HasLyricsLines));
        BuildLyricsFontOptions();
        var lyricsSettings = owner.Settings;
        var savedName = FontKey(lyricsSettings.LyricsFont ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(savedName))
        {
            var savedFont = LyricsFontOptions.FirstOrDefault(option =>
                string.Equals(FontKey(option.Family), savedName, StringComparison.OrdinalIgnoreCase));
            if (savedFont is not null)
            {
                _lyricsFontFamily = savedFont.Family;
            }
        }

        _lyricsFontSize = Math.Clamp(
            lyricsSettings.LyricsFontSize > 0 ? lyricsSettings.LyricsFontSize : DefaultLyricsFontSize,
            12,
            72);
        _lyricsPlainFontSize = Math.Clamp(
            lyricsSettings.LyricsPlainFontSize > 0 ? lyricsSettings.LyricsPlainFontSize : DefaultLyricsPlainFontSize,
            10,
            60);
        _lyricsFontWeight = Math.Clamp(
            lyricsSettings.LyricsFontWeight > 0 ? lyricsSettings.LyricsFontWeight : DefaultLyricsFontWeight,
            300,
            900);
        _lyricsAlignment = ParseLyricsAlignment(lyricsSettings.LyricsAlignment);
        _lyricsMaxWidth = Math.Clamp(
            lyricsSettings.LyricsMaxWidth > 0 ? lyricsSettings.LyricsMaxWidth : DefaultLyricsMaxWidth,
            160,
            800);
        _lyricsOffsetSeconds = Math.Clamp(lyricsSettings.LyricsOffsetSeconds, -5, 5);
        _lyricsLineSpacing = Math.Clamp(
            lyricsSettings.LyricsLineSpacing > 0 ? lyricsSettings.LyricsLineSpacing : 1.32,
            1.0,
            2.5);
        _isLyricsVisible = lyricsSettings.LyricsVisible;
        _lyricsSettingsReady = true;
        Background = new MusicBackgroundViewModel(owner, this, owner.Settings, journal);
        Background.PropertyChanged += Background_PropertyChangedForSpectrum;
        TogglePlayCommand = new RelayCommand(TogglePlay);
        _spectrumWatchdog = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _spectrumWatchdog.Tick += (_, _) =>
        {
            if (IsPlaying && _spectrumConsumers > 0)
            {
                if (_spectrum.IsRunning && !_spectrum.HasRecentData)
                {
                    _spectrum.Stop();
                }

                // Р•СЃР»Рё Р·Р°С…РІР°С‚ В«Р¶РёРІВ», РЅРѕ РґР°РЅРЅС‹Рµ РїРµСЂРµСЃС‚Р°Р»Рё РїСЂРёС…РѕРґРёС‚СЊ
                // (СЃРјРµРЅР° СѓСЃС‚СЂРѕР№СЃС‚РІР°/Р·Р°РІРёСЃС€РёР№ РїРѕС‚РѕРє), РїРµСЂРµСЃРѕР·РґР°С‘Рј РµРіРѕ.
                StartSpectrum();
            }
        };
        StopAndCloseCommand = new RelayCommand(() =>
        {
            if (!_roomControlled)
            {
                StopAndClose();
            }
        });
        NextCommand = new RelayCommand(() =>
        {
            if (_roomControlled)
            {
                RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.Next));
                return;
            }

            _ = NextAsync(true);
        });
        PreviousCommand = new RelayCommand(() =>
        {
            if (_roomControlled)
            {
                RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.Previous));
                return;
            }

            _ = PreviousAsync();
        });
        TrackMixCommand = new AsyncRelayCommand(
            async parameter =>
            {
                if (_roomControlled)
                {
                    return;
                }

                await StartTrackMixAsync(parameter as VkAudioTrack ?? Current);
            },
            globalBusyGuard: false);
        ToggleRepeatCommand = new RelayCommand(() =>
        {
            if (_roomControlled)
            {
                return;
            }

            Repeat = !Repeat;
        });
        ToggleShuffleCommand = new RelayCommand(() =>
        {
            if (_roomControlled)
            {
                return;
            }

            Shuffle = !Shuffle;
        });
        ToggleFavoriteCommand = new AsyncRelayCommand(
            ToggleFavoriteAsync,
            globalBusyGuard: false);
        TogglePinnedCommand = new RelayCommand(TogglePinned);
        DownloadCurrentCommand = new AsyncRelayCommand(DownloadCurrentAsync, globalBusyGuard: false);
        SelectEqualizerPresetCommand = new RelayCommand(parameter =>
        {
            var preset = (parameter as string ?? "flat").Trim().ToLowerInvariant();
            if (!string.Equals(_equalizerPreset, preset, StringComparison.Ordinal))
            {
                EqualizerPreset = preset;
                return;
            }

            // РџРѕРІС‚РѕСЂРЅС‹Р№ РєР»РёРє РїРѕ СѓР¶Рµ РІС‹Р±СЂР°РЅРЅРѕРјСѓ РїСЂРµСЃРµС‚Сѓ РґРѕР»Р¶РµРЅ РІРµСЂРЅСѓС‚СЊ РїРѕР»Р·СѓРЅРєРё
            // Рє РµРіРѕ Р·РЅР°С‡РµРЅРёСЏРј, РґР°Р¶Рµ РµСЃР»Рё СЃС‚СЂРѕРєР° РїСЂРµСЃРµС‚Р° РЅРµ РёР·РјРµРЅРёР»Р°СЃСЊ.
            ApplyEqualizerPreset(preset);
            if (_equalizerEnabled)
            {
                MarkAudioSettingsChanged();
            }

            PersistPlaybackSettings();
        });
        SelectBackModeCommand = new RelayCommand(parameter =>
            BackButtonMode = parameter as string ?? "smart");
        SelectBackThresholdCommand = new RelayCommand(parameter =>
        {
            if (parameter is string value && int.TryParse(value, out var seconds))
            {
                BackButtonThreshold = seconds;
            }
        });
        SelectPlayerStyleCommand = new RelayCommand(parameter =>
            PlayerStyle = parameter as string ?? "standard");
        // РћР±С‹С‡РЅС‹Р№ RelayCommand, Р° РЅРµ AsyncRelayCommand: РїРѕРєР° РёРґС‘С‚ РїРѕРёСЃРє С‚РµРєСЃС‚Р°,
        // РєРЅРѕРїРєР° РґРѕР»Р¶РЅР° РѕСЃС‚Р°РІР°С‚СЊСЃСЏ РєР»РёРєР°Р±РµР»СЊРЅРѕР№, С‡С‚РѕР±С‹ РєР°СЂР°РѕРєРµ РјРѕР¶РЅРѕ Р±С‹Р»Рѕ Р·Р°РєСЂС‹С‚СЊ.
        ToggleLyricsCommand = new RelayCommand(() => _ = ToggleLyricsAsync());
        SetLyricsAlignmentCommand = new RelayCommand(parameter => SetLyricsAlignment(parameter as string));
        SeekLyricCommand = new RelayCommand(SeekLyric);
        PlayQueueItemCommand = new RelayCommand(parameter =>
        {
            if (parameter is not VkAudioTrack track)
            {
                return;
            }

            if (_roomControlled)
            {
                RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.SelectTrack, Track: track));
                return;
            }

            var index = -1;
            for (var i = 0; i < _queue.Count; i++)
            {
                if (ReferenceEquals(_queue[i], track) || _queue[i].Key == track.Key)
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0)
            {
                _index = index;
                _ = PlayCurrentAsync();
            }
        });
        _positionTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            // 10 Hz: progress and time text stay smooth, fewer redraws.
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _positionTimer.Tick += (_, _) => UpdatePosition();
        _volumeFadeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _volumeFadeTimer.Tick += (_, _) => StepVolumeFade();
        _audioSettingsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450),
        };
        _audioSettingsTimer.Tick += (_, _) =>
        {
            _audioSettingsTimer.Stop();
            if (_audioSettingsDirty)
            {
                _audioSettingsDirty = false;
                if (Current is not null && _hasSource)
                {
                    RestartForAudioSettings(IsPlaying);
                }

                PersistPlaybackSettings();
            }
        };
        _speedOptions = new ObservableCollection<MusicSpeedOption>
        {
            new(0.85, "0.85×"),
            new(1.0, "1×"),
            new(1.25, "1.25×"),
        };
        var bandLabels = new[] { "62 Гц", "125 Гц", "250 Гц", "500 Гц", "1 кГц", "2 кГц", "4 кГц", "8 кГц", "16 кГц" };
        for (var i = 0; i < bandLabels.Length; i++)
        {
            EqualizerBands.Add(new EqualizerBand(i, bandLabels[i], EqualizerBandChanged));
        }

        UpdateSpeedOptions();
        RefreshOutputDevices();
        LoadPlaybackSettings();
        _spectrum.LevelsChanged += OnSpectrumLevels;
        _spectrum.BandsChanged += OnSpectrumBands;
        _spectrum.Trace = message => _journal.Muted("[аудио] " + message);
        _pitch.Ended += OnPitchEnded;
        InitializePlayer();
    }

    public MusicViewModel Owner => _owner;

    public Task AddCurrentToPlaylistAsync() => _owner.AddToPlaylistAsync(Current);

    public MusicBackgroundViewModel Background { get; }

    public ICommand TogglePlayCommand { get; }
    public ICommand StopAndCloseCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand TrackMixCommand { get; }
    public ICommand ToggleRepeatCommand { get; }
    public ICommand ToggleShuffleCommand { get; }
    public ICommand ToggleFavoriteCommand { get; }
    public ICommand TogglePinnedCommand { get; }
    public ICommand DownloadCurrentCommand { get; }
    public ICommand ToggleLyricsCommand { get; }
    public ICommand SetLyricsAlignmentCommand { get; }
    public ICommand SelectEqualizerPresetCommand { get; }
    public ICommand SelectBackModeCommand { get; }
    public ICommand SelectBackThresholdCommand { get; }
    public ICommand SelectPlayerStyleCommand { get; }
    public ObservableCollection<AudioOutputDevice> OutputDevices { get; } = new();

    /// <summary>
    /// Перечитывает список устройств вывода (например, когда пользователь
    /// подключил колонки уже после запуска приложения). Текущий выбор
    /// сохраняется по стабильному ID/имени устройства.
    /// </summary>
    public void RefreshOutputDevices()
    {
        var previous = OutputDevices.FirstOrDefault(device => device.Number == _outputDevice);
        var devices = AudioDeviceCatalog.GetOutputDevices();
        _refreshingOutputDevices = true;
        try
        {
            OutputDevices.Clear();
            foreach (var device in devices)
            {
                OutputDevices.Add(device);
            }
        }
        finally
        {
            _refreshingOutputDevices = false;
        }

        if (_outputDevice >= 0)
        {
            var match = MatchOutputDevice(previous);
            var newNumber = match?.Number ?? -1;
            if (newNumber != _outputDevice)
            {
                _outputDevice = newNumber;
                ApplyPitchSettings();
            }
        }

        OnPropertyChanged(nameof(OutputDevice));
    }

    private AudioOutputDevice? MatchOutputDevice(AudioOutputDevice? preferred)
    {
        if (preferred is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferred.Id))
        {
            var byId = OutputDevices.FirstOrDefault(device =>
                string.Equals(device.Id, preferred.Id, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                return byId;
            }
        }

        return OutputDevices.FirstOrDefault(device =>
            device.Number >= 0
            && string.Equals(device.Name, preferred.Name, StringComparison.OrdinalIgnoreCase));
    }
    public ICommand SeekLyricCommand { get; }
    public ICommand PlayQueueItemCommand { get; }
    public ObservableCollection<VkAudioTrack> Queue { get; } = new();
    public ObservableCollection<LyricsLine> LyricsLines { get; } = new();
    public bool HasQueue => Queue.Count > 0;
    public event Action<LyricsLine>? LyricLineChanged;
    public event Action? LyricsReset;

    public VkAudioTrack? Current
    {
        get => _current;
        private set
        {
            if (ReferenceEquals(_current, value))
            {
                return;
            }

            if (_current is not null)
            {
                _current.IsCurrent = false;
            }

            _current = value;
            if (_current is not null)
            {
                _current.IsCurrent = true;
                _owner.NoteTrackPlayed(_current);
                _owner.RefreshFavoriteFlags();
            }

            PositionSeconds = 0;
            DurationSeconds = value?.Duration ?? 0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasTrack));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Artist));
            OnPropertyChanged(nameof(CoverUrl));
            OnPropertyChanged(nameof(IsFavorite));
            OnPropertyChanged(nameof(FavoriteGlyph));
            OnPropertyChanged(nameof(IsPinned));
            OnPropertyChanged(nameof(CurrentService));
            OnPropertyChanged(nameof(CurrentServiceName));
            OnPropertyChanged(nameof(HasLyrics));
            _lyricsGeneration++;
            _lyricsCts?.Cancel();
            _lyricsCts?.Dispose();
            _lyricsCts = null;
            IsLyricsLoading = false;
            // РљР°СЂР°РѕРєРµ РѕСЃС‚Р°С‘С‚СЃСЏ РІРєР»СЋС‡С‘РЅРЅС‹Рј РїСЂРё СЃРјРµРЅРµ С‚СЂРµРєР°. РўРµРєСЃС‚ РїСЂРѕСЃС‚Рѕ
            // РїРѕРґРіСЂСѓР¶Р°РµС‚СЃСЏ Р·Р°РЅРѕРІРѕ, РїРѕРєР° РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ СЃР°Рј РЅРµ РІС‹РєР»СЋС‡РёС‚ РµРіРѕ.
            var keepLyricsVisible = IsLyricsVisible;
            LyricsText = string.Empty;
            LyricsLines.Clear();
            _currentLyricIndex = -1;
            _lyricsLoadedForCurrent = false;
            HasPlainLyrics = false;
            if (keepLyricsVisible && _current is not null)
            {
                LyricsReset?.Invoke();
                _ = LoadLyricsForCurrentAsync();
            }
        }
    }

    public bool HasTrack => Current is not null;
    public string Title => Current?.DisplayTitle ?? string.Empty;
    public string Artist => Current?.DisplayArtist ?? string.Empty;
    public string? CoverUrl => Current?.ThumbUrl;

    public void NotifyCoverChanged() => OnPropertyChanged(nameof(CoverUrl));

    public string CurrentService =>
        string.Equals(Current?.Service, "yandex", StringComparison.OrdinalIgnoreCase)
            ? "yandex"
            : "vk";

    public string CurrentServiceName =>
        string.Equals(Current?.Service, "yandex", StringComparison.OrdinalIgnoreCase)
            ? "Яндекс Музыка"
            : "VK Музыка";

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (Set(ref _isPlaying, value))
            {
                if (value)
                {
                    _positionTimer.Start();
                }
                else
                {
                    _positionTimer.Stop();
                }
            }
        }
    }

    public bool Repeat
    {
        get => _repeat;
        private set
        {
            if (Set(ref _repeat, value))
            {
            }
        }
    }

    public bool Shuffle
    {
        get => _shuffle;
        private set
        {
            if (Set(ref _shuffle, value))
            {
            }
        }
    }


    public bool IsFavorite
    {
        get
        {
            if (_favoriteOverride is { } overridden
                && Current is not null
                && string.Equals(_favoriteOverrideKey, Current.Key, StringComparison.OrdinalIgnoreCase))
            {
                return overridden;
            }

            return Current is not null && _owner.IsTrackFavorite(Current);
        }
    }

    public string FavoriteGlyph => IsFavorite ? "\uEB52" : "\uEB51";

    /// <summary>Текущий трек закреплён (вкладка «Закреплённые»).</summary>
    public bool IsPinned => Current is not null && _owner.IsTrackPinned(Current);

    public void NotifyPinnedChanged() => OnPropertyChanged(nameof(IsPinned));

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (Set(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatus));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);

    public bool IsLoading
    {
        get => _isLoading;
        private set => Set(ref _isLoading, value);
    }

    public double LoadProgress
    {
        get => _loadProgress;
        private set => Set(ref _loadProgress, Math.Clamp(value, 0, 100));
    }

    public double PositionSeconds
    {
        get => _positionSeconds;
        set
        {
            if (!Set(ref _positionSeconds, Math.Max(0, value)))
            {
                return;
            }

            var positionText = FormatTime(_positionSeconds);
            if (!string.Equals(_positionText, positionText, StringComparison.Ordinal))
            {
                _positionText = positionText;
                OnPropertyChanged(nameof(PositionText));
            }

            if (!_updatingPosition)
            {
                _spectrum.UpdatePosition(value);
                if (_isSeeking)
                {
                    // Во время перетаскивания полосы только двигаем UI; реальный seek —
                    // один раз в EndSeek(), иначе каждое движение мыши перезапускает декодер.
                    return;
                }

                if (_usingPitch)
                {
                    _pitch.Seek(value);
                }
                else
                {
                    var current = _player.Position.TotalSeconds;
                    if (Math.Abs(current - value) > 1.25)
                    {
                        _player.Position = TimeSpan.FromSeconds(Math.Max(0, value));
                    }
                }
            }
        }
    }

    /// <summary>РџРѕР·РёС†РёСЏ РґР»СЏ СЃРѕС…СЂР°РЅРµРЅРёСЏ: pending-РІРѕСЃСЃС‚Р°РЅРѕРІР»РµРЅРёРµ РІР°Р¶РЅРµРµ РЅСѓР»СЏ РїР»РµРµСЂР°.</summary>
    public double SavedPositionSeconds =>
        string.Equals(_pendingResumeKey, Current?.Key, StringComparison.OrdinalIgnoreCase)
            ? Math.Max(PositionSeconds, _pendingResumeSeconds)
            : PositionSeconds;

    public double DurationSeconds
    {
        get => _durationSeconds;
        private set
        {
            if (Set(ref _durationSeconds, Math.Max(0, value)))
            {
                OnPropertyChanged(nameof(DurationText));
                OnPropertyChanged(nameof(ProgressMax));
            }
        }
    }

    public double ProgressMax => Math.Max(1, DurationSeconds);
    public string PositionText => _positionText;
    public string DurationText => FormatTime(DurationSeconds);

    public string LyricsText
    {
        get => _lyricsText;
        private set => Set(ref _lyricsText, value);
    }

    public double LyricsFontSize
    {
        get => _lyricsFontSize;
        set
        {
            if (Set(ref _lyricsFontSize, Math.Clamp(value, 12, 72)))
            {
                OnPropertyChanged(nameof(KaraokeFontSize));
                OnPropertyChanged(nameof(LyricsLineHeight));
                OnPropertyChanged(nameof(LyricsLinePadding));
                OnPropertyChanged(nameof(CoverRowHeight));
                OnPropertyChanged(nameof(LyricsListMargin));
                SaveLyricsSettings();
            }
        }
    }

    private const double DefaultLyricsFontSize = 30;
    private const double DefaultLyricsPlainFontSize = 24;
    private const int DefaultLyricsFontWeight = 700;
    private const double DefaultLyricsLineSpacing = 1.32;
    private const double DefaultLyricsMaxWidth = 340;

    /// <summary>Размер синхронизированного текста караоке (в области обложки).</summary>
    public double KaraokeFontSize => LyricsFontSize;


    /// <summary>Размер обычного (несинхронизированного) текста и статусов в области караоке.</summary>
    public double LyricsPlainFontSize
    {
        get => _lyricsPlainFontSize;
        set
        {
            if (Set(ref _lyricsPlainFontSize, Math.Clamp(value, 10, 60)))
            {
                OnPropertyChanged(nameof(LyricsPlainLineHeight));
                SaveLyricsSettings();
            }
        }
    }

    /// <summary>Жирность синхронизированного текста (300–900).</summary>
    public int LyricsFontWeight
    {
        get => _lyricsFontWeight;
        set
        {
            if (Set(ref _lyricsFontWeight, Math.Clamp(value, 300, 900)))
            {
                OnPropertyChanged(nameof(KaraokeFontWeight));
                SaveLyricsSettings();
            }
        }
    }

    public FontWeight KaraokeFontWeight =>
        FontWeight.FromOpenTypeWeight(Math.Clamp(_lyricsFontWeight, 1, 999));

    /// <summary>Ширина блока текста караоке (px): можно сузить или расширить до 800 px.</summary>
    public double LyricsMaxWidth
    {
        get => _lyricsMaxWidth;
        set
        {
            if (Set(ref _lyricsMaxWidth, Math.Clamp(value, 160, 800)))
            {
                OnPropertyChanged(nameof(KaraokeAreaWidth));
                OnPropertyChanged(nameof(LyricsTextWidth));
                SaveLyricsSettings();
            }
        }
    }

    /// <summary>
    /// Ширина левой колонки в режиме караоке: равна обложке, а если выбранная ширина
    /// строки больше — плавно расширяется под неё (до 864 px) с запасом под
    /// увеличение активной строки (ScaleTransform 1.05), чтобы края текста не срезались.
    /// </summary>
    public double KaraokeAreaWidth => IsLyricsVisible
        ? Math.Min(864, Math.Max(PlayerCoverSize, LyricsMaxWidth + 64))
        : PlayerCoverSize;

    /// <summary>Ширина текста караоке с учётом запаса под масштабирование активной строки.</summary>
    public double LyricsTextWidth =>
        Math.Max(120, Math.Min(LyricsMaxWidth, (KaraokeAreaWidth - 24) / 1.05));

    public TextAlignment LyricsTextAlignment
    {
        get => _lyricsAlignment;
        set
        {
            if (Set(ref _lyricsAlignment, value))
            {
                OnPropertyChanged(nameof(IsLyricsAlignLeft));
                OnPropertyChanged(nameof(IsLyricsAlignCenter));
                OnPropertyChanged(nameof(IsLyricsAlignRight));
                SaveLyricsSettings();
            }
        }
    }

    public bool IsLyricsAlignLeft => _lyricsAlignment == TextAlignment.Left;
    public bool IsLyricsAlignCenter => _lyricsAlignment == TextAlignment.Center;
    public bool IsLyricsAlignRight => _lyricsAlignment == TextAlignment.Right;

    private static TextAlignment ParseLyricsAlignment(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "left" => TextAlignment.Left,
            "right" => TextAlignment.Right,
            _ => TextAlignment.Center,
        };

    private static string LyricsAlignmentKey(TextAlignment alignment) => alignment switch
    {
        TextAlignment.Left => "left",
        TextAlignment.Right => "right",
        _ => "center",
    };

    private void SetLyricsAlignment(string? key)
    {
        LyricsTextAlignment = ParseLyricsAlignment(key);
    }

    /// <summary>Сброс оформления текста караоке к значениям по умолчанию.</summary>
    public void ResetLyricsAppearance()
    {
        LyricsFontSize = DefaultLyricsFontSize;
        LyricsPlainFontSize = DefaultLyricsPlainFontSize;
        LyricsFontWeight = DefaultLyricsFontWeight;
        LyricsLineSpacing = DefaultLyricsLineSpacing;
        LyricsMaxWidth = DefaultLyricsMaxWidth;
        LyricsOffsetSeconds = 0;
        LyricsTextAlignment = TextAlignment.Center;
        if (LyricsFontOptions.Count > 0)
        {
            LyricsFontFamily = LyricsFontOptions[0].Family;
        }

        RefreshLyricsHighlight();
    }

    /// <summary>РњРЅРѕР¶РёС‚РµР»СЊ РјРµР¶СЃС‚СЂРѕС‡РЅРѕРіРѕ РёРЅС‚РµСЂРІР°Р»Р° (1.0вЂ“2.5).</summary>
    public double LyricsLineSpacing
    {
        get => _lyricsLineSpacing;
        set
        {
            if (Set(ref _lyricsLineSpacing, Math.Clamp(value, 1.0, 2.5)))
            {
                OnPropertyChanged(nameof(LyricsLinePadding));
                OnPropertyChanged(nameof(LyricsLineHeight));
                OnPropertyChanged(nameof(LyricsPlainLineHeight));
                OnPropertyChanged(nameof(CoverRowHeight));
                OnPropertyChanged(nameof(LyricsListMargin));
                SaveLyricsSettings();
            }
        }
    }

    /// <summary>Р’С‹СЃРѕС‚Р° РѕРґРЅРѕР№ СЃС‚СЂРѕРєРё РєР°СЂР°РѕРєРµ СЃ СѓС‡С‘С‚РѕРј РёРЅС‚РµСЂРІР°Р»Р°.</summary>
    public double LyricsLineHeight =>
        KaraokeFontSize * 1.33 + 6 + 2 * ExtraLinePadding;

    /// <summary>Р’С‹СЃРѕС‚Р° СЃС‚СЂРѕРєРё РґР»СЏ РЅРµСЃРёРЅС…СЂРѕРЅРёР·РёСЂРѕРІР°РЅРЅРѕРіРѕ С‚РµРєСЃС‚Р°.</summary>
    public double LyricsPlainLineHeight =>
        Math.Max(1, LyricsPlainFontSize * 1.33 * LyricsLineSpacing);

    /// <summary>Сторона квадратной области обложки/караоке в полном плеере.</summary>
    public const double PlayerCoverSize = 393;

    /// <summary>Высота области караоке равна высоте обложки — текст занимает её место.</summary>
    public double CoverRowHeight => PlayerCoverSize;

    public bool IsCoverSurfaceVisible => IsStandardPlayer;

    /// <summary>Левая колонка (обложка или караоке) видна в обычном стиле или при включённом караоке.</summary>
    public bool ShowCoverColumn => IsStandardPlayer || IsLyricsVisible;

    /// <summary>РћС‚СЃС‚СѓРїС‹ СЃРїРёСЃРєР°, С‡С‚РѕР±С‹ РїРµСЂРІР°СЏ/РїРѕСЃР»РµРґРЅСЏСЏ СЃС‚СЂРѕРєРё РґРѕС…РѕРґРёР»Рё РґРѕ С†РµРЅС‚СЂР°.</summary>
    public Thickness LyricsListMargin
    {
        get
        {
            var vertical = Math.Max(40, (CoverRowHeight - LyricsLineHeight) / 2);
            return new Thickness(0, vertical, 0, vertical);
        }
    }

    /// <summary>РћС‚СЃС‚СѓРїС‹ РІРѕРєСЂСѓРі СЃС‚СЂРѕРєРё вЂ” РІРёР·СѓР°Р»СЊРЅРѕ РјРµРЅСЏСЋС‚ РёРЅС‚РµСЂРІР°Р».</summary>
    public Thickness LyricsLinePadding
    {
        get
        {
            var extra = ExtraLinePadding;
            return new Thickness(4, 3 + extra, 4, 3 + extra);
        }
    }

    private double ExtraLinePadding =>
        Math.Max(0, (LyricsLineSpacing - 1.0) * KaraokeFontSize * 0.45);

    public double LyricsOffsetSeconds
    {
        get => _lyricsOffsetSeconds;
        set
        {
            if (Set(ref _lyricsOffsetSeconds, Math.Clamp(value, -5, 5)))
            {
                OnPropertyChanged(nameof(LyricsOffsetText));
                RefreshLyricsHighlight();
                SaveLyricsSettings();
            }
        }
    }

    public string LyricsOffsetText =>
        (_lyricsOffsetSeconds > 0 ? "+" : string.Empty) + _lyricsOffsetSeconds.ToString("0.0") + " с";

    public FontFamily LyricsFontFamily
    {
        get => _lyricsFontFamily;
        set
        {
            if (Set(ref _lyricsFontFamily, value))
            {
                SaveLyricsSettings();
            }
        }
    }

}

public sealed class LyricsFontOption
{
    public LyricsFontOption(string display, FontFamily family)
    {
        Display = display;
        Family = family;
    }

    public string Display { get; }
    public FontFamily Family { get; }
}

public sealed class LyricsLine : ObservableObject
{
    private bool _isCurrent;

    public LyricsLine(double time, string text)
    {
        Time = time;
        Text = text;
    }

    public double Time { get; }
    public string Text { get; }

    public bool IsCurrent
    {
        get => _isCurrent;
        set => Set(ref _isCurrent, value);
    }
}

