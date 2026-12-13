using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class MusicPlayerViewModel : ObservableObject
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
    private VkAudioTrack? _current;
    private bool _isPlaying;
    private bool _repeat;
    private bool _shuffle;
    private string _statusText = string.Empty;
    private readonly DispatcherTimer _positionTimer;
    private readonly DispatcherTimer _volumeFadeTimer;
    private DateTime _volumeFadeStarted;
    private double _positionSeconds;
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
    private string _backButtonMode = "smart";
    private int _backButtonThreshold = 3;
    private bool _resumeEnabled = true;
    private string _playerStyle = "standard";
    private double[] _equalizerGains = new double[9];
    private bool _applyingPreset;
    private bool _crossfadeActive;
    private DispatcherTimer? _crossfadeTimer;
    private double _pendingResumeSeconds;
    private string? _pendingResumeKey;
    private int _audioSettingsVersion;
    private DispatcherTimer? _audioSettingsTimer;
    private bool _audioSettingsDirty;
    private string? _prefetchKey;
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
    private double _lyricsFontSize = 14;
    private double _lyricsOffsetSeconds;
    private double _lyricsLineSpacing = 1.32;
    private FontFamily _lyricsFontFamily = new("Segoe UI");
    private bool _lyricsSettingsReady;
    private bool _lyricsLoadedForCurrent;

    public MusicPlayerViewModel(MusicViewModel owner, Journal journal)
    {
        _owner = owner;
        _journal = journal;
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
            lyricsSettings.LyricsFontSize > 0 ? lyricsSettings.LyricsFontSize : 14,
            10,
            72);
        _lyricsOffsetSeconds = Math.Clamp(lyricsSettings.LyricsOffsetSeconds, -5, 5);
        _lyricsLineSpacing = Math.Clamp(
            lyricsSettings.LyricsLineSpacing > 0 ? lyricsSettings.LyricsLineSpacing : 1.32,
            1.0,
            2.5);
        _isLyricsVisible = lyricsSettings.LyricsVisible;
        _lyricsSettingsReady = true;
        Background = new MusicBackgroundViewModel(owner, this, owner.Settings, journal);
        TogglePlayCommand = new RelayCommand(TogglePlay);
        _spectrumWatchdog = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _spectrumWatchdog.Tick += (_, _) =>
        {
            if (IsPlaying && _spectrumConsumers > 0)
            {
                // Р•СЃР»Рё Р·Р°С…РІР°С‚ В«Р¶РёРІВ», РЅРѕ РґР°РЅРЅС‹Рµ РїРµСЂРµСЃС‚Р°Р»Рё РїСЂРёС…РѕРґРёС‚СЊ
                // (СЃРјРµРЅР° СѓСЃС‚СЂРѕР№СЃС‚РІР°/Р·Р°РІРёСЃС€РёР№ РїРѕС‚РѕРє), РїРµСЂРµСЃРѕР·РґР°С‘Рј РµРіРѕ.
                if (_spectrum.IsRunning && !_spectrum.HasRecentData)
                {
                    _spectrum.Stop();
                }

                StartSpectrum();
            }
        };
        _spectrumWatchdog.Start();
        StopAndCloseCommand = new RelayCommand(StopAndClose);
        NextCommand = new RelayCommand(() => _ = NextAsync(true));
        PreviousCommand = new RelayCommand(() => _ = PreviousAsync());
        TrackMixCommand = new AsyncRelayCommand(
            async parameter => await StartTrackMixAsync(parameter as VkAudioTrack ?? Current),
            globalBusyGuard: false);
        ToggleRepeatCommand = new RelayCommand(() =>
        {
            Repeat = !Repeat;
        });
        ToggleShuffleCommand = new RelayCommand(() =>
        {
            Shuffle = !Shuffle;
        });
        ToggleFavoriteCommand = new AsyncRelayCommand(
            ToggleFavoriteAsync,
            globalBusyGuard: false);
        CycleSpeedCommand = new RelayCommand(CycleSpeed);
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
        SeekLyricCommand = new RelayCommand(SeekLyric);
        PlayQueueItemCommand = new RelayCommand(parameter =>
        {
            if (parameter is not VkAudioTrack track)
            {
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
        _positionTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            // 20 Р“С† РІРјРµСЃС‚Рѕ 10 Р“С†: РїРѕР»Р·СѓРЅРѕРє РґРІРёР¶РµС‚СЃСЏ Р·Р°РјРµС‚РЅРѕ РїР»Р°РІРЅРµРµ.
            Interval = TimeSpan.FromMilliseconds(50),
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
    public ICommand CycleSpeedCommand { get; }
    public ICommand ToggleLyricsCommand { get; }
    public ICommand SelectEqualizerPresetCommand { get; }
    public ICommand SelectBackModeCommand { get; }
    public ICommand SelectBackThresholdCommand { get; }
    public ICommand SelectPlayerStyleCommand { get; }
    public IReadOnlyList<AudioOutputDevice> OutputDevices { get; } =
        AudioDeviceCatalog.GetOutputDevices();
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
            OnPropertyChanged(nameof(FavoriteHint));
            OnPropertyChanged(nameof(CurrentServiceIcon));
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

    public string CurrentServiceIcon =>
        string.Equals(Current?.Service, "yandex", StringComparison.OrdinalIgnoreCase)
            ? "/Assets/Services/yandex.png"
            : "/Assets/Services/vk.png";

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
                OnPropertyChanged(nameof(PlayGlyph));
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
                OnPropertyChanged(nameof(RepeatGlyph));
                OnPropertyChanged(nameof(RepeatHint));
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
                OnPropertyChanged(nameof(ShuffleGlyph));
                OnPropertyChanged(nameof(ShuffleHint));
            }
        }
    }

    public string PlayGlyph => IsPlaying ? "\uE769" : "\uE768";
    public string RepeatGlyph => Repeat ? "\uE8EE" : "\uE8ED";
    public string RepeatHint => Repeat ? "Повтор включён" : "Повтор выключен";
    public string ShuffleGlyph => "\uE8B1";
    public string ShuffleHint => Shuffle ? "Перемешивание включено" : "Перемешивание выключено";

    public bool IsFavorite =>
        Current is not null && _owner.IsTrackFavorite(Current);

    public string FavoriteGlyph => IsFavorite ? "\uEB52" : "\uEB51";
    public string FavoriteHint => IsFavorite
        ? "Удалить из любимых"
        : "Добавить в любимые";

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

            OnPropertyChanged(nameof(PositionText));
            if (!_updatingPosition)
            {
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
    public string PositionText => FormatTime(PositionSeconds);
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
            if (Set(ref _lyricsFontSize, Math.Clamp(value, 10, 72)))
            {
                OnPropertyChanged(nameof(LyricsCurrentFontSize));
                OnPropertyChanged(nameof(LyricsLineHeight));
                OnPropertyChanged(nameof(LyricsLinePadding));
                OnPropertyChanged(nameof(LyricsPlainLineHeight));
                OnPropertyChanged(nameof(CoverRowHeight));
                OnPropertyChanged(nameof(LyricsListMargin));
                SaveLyricsSettings();
            }
        }
    }

    public double LyricsCurrentFontSize => LyricsFontSize + 4;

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
        LyricsCurrentFontSize * 1.33 + 6 + 2 * ExtraLinePadding;

    /// <summary>Р’С‹СЃРѕС‚Р° СЃС‚СЂРѕРєРё РґР»СЏ РЅРµСЃРёРЅС…СЂРѕРЅРёР·РёСЂРѕРІР°РЅРЅРѕРіРѕ С‚РµРєСЃС‚Р°.</summary>
    public double LyricsPlainLineHeight =>
        Math.Max(1, LyricsFontSize * 1.33 * LyricsLineSpacing);

    /// <summary>Р’С‹СЃРѕС‚Р° РѕР±Р»Р°СЃС‚Рё РєР°СЂР°РѕРєРµ вЂ” СЂР°СЃС‚С‘С‚ РїРѕРґ РєСЂСѓРїРЅС‹Р№ С€СЂРёС„С‚.</summary>
    public double CoverRowHeight =>
        IsMinimalPlayer && !IsLyricsVisible
            ? 0
            : IsLyricsVisible
                ? Math.Max(300, Math.Min(640, LyricsLineHeight * 2.4))
                : 300;

    public bool IsCoverSurfaceVisible => IsStandardPlayer;

    /// <summary>РћС‚СЃС‚СѓРїС‹ СЃРїРёСЃРєР°, С‡С‚РѕР±С‹ РїРµСЂРІР°СЏ/РїРѕСЃР»РµРґРЅСЏСЏ СЃС‚СЂРѕРєРё РґРѕС…РѕРґРёР»Рё РґРѕ С†РµРЅС‚СЂР°.</summary>
    public Thickness LyricsListMargin
    {
        get
        {
            var vertical = Math.Max(40, (CoverRowHeight - LyricsLineHeight) / 2 - 10);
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
        Math.Max(0, (LyricsLineSpacing - 1.0) * LyricsFontSize * 0.6);

    public double LyricsOffsetSeconds
    {
        get => _lyricsOffsetSeconds;
        set
        {
            if (Set(ref _lyricsOffsetSeconds, Math.Clamp(value, -5, 5)))
            {
                SaveLyricsSettings();
            }
        }
    }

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

    private void SaveLyricsSettings()
    {
        if (!_lyricsSettingsReady)
        {
            return;
        }

        var settings = _owner.Settings;
        settings.LyricsFont = FontKey(LyricsFontFamily);
        settings.LyricsFontSize = LyricsFontSize;
        settings.LyricsOffsetSeconds = LyricsOffsetSeconds;
        settings.LyricsLineSpacing = LyricsLineSpacing;
        settings.LyricsVisible = IsLyricsVisible;
        _owner.SaveSettings();
    }

    /// <summary>РРјСЏ СЃРµРјРµР№СЃС‚РІР° Р±РµР· pack-URI вЂ” СЃС‚Р°Р±РёР»СЊРЅРѕ РјРµР¶РґСѓ С‚РµРјР°РјРё.</summary>
    private static string FontKey(FontFamily family) => FontKey(family.Source);

    private static string FontKey(string source)
    {
        var hash = source.LastIndexOf('#');
        return hash >= 0 ? source[(hash + 1)..] : source;
    }

    public IReadOnlyList<LyricsFontOption> LyricsFontOptions { get; private set; } =
        Array.Empty<LyricsFontOption>();

    private void BuildLyricsFontOptions()
    {
        var options = new List<LyricsFontOption>();

        static string FamilyName(FontFamily family)
        {
            var source = family.Source;
            var hash = source.LastIndexOf('#');
            return hash >= 0 ? source[(hash + 1)..] : source;
        }

        void Add(string? display, FontFamily family)
        {
            var familyName = FamilyName(family);
            if (string.IsNullOrWhiteSpace(display)
                || options.Any(option => string.Equals(
                    FamilyName(option.Family),
                    familyName,
                    StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            options.Add(new LyricsFontOption(display, family));
        }

        if (Application.Current?.TryFindResource("AppFont") is FontFamily currentThemeFont)
        {
            Add($"{FamilyName(currentThemeFont)} · текущая тема", currentThemeFont);
        }

        Add(
            "Google Sans · Rose",
            new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Google Sans"));
        Add("Bahnschrift · Cream", new FontFamily("Bahnschrift"));
        Add(
            "Inter · Contrast",
            new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Inter"));

        if (!string.IsNullOrWhiteSpace(_owner.Settings.CustomFont))
        {
            Add($"{_owner.Settings.CustomFont} · своя тема",
                new FontFamily(_owner.Settings.CustomFont));
        }

        foreach (var name in new[]
                 {
                     "Segoe UI Variable Display",
                     "Segoe UI",
                     "Calibri",
                     "Candara",
                     "Corbel",
                     "Aptos",
                     "Aptos Display",
                     "Trebuchet MS",
                     "Verdana",
                     "Georgia",
                     "Cambria",
                     "Constantia",
                     "Palatino Linotype",
                     "Tahoma",
                     "Franklin Gothic Medium",
                 })
        {
            if (options.Count >= 16)
            {
                break;
            }

            if (Fonts.SystemFontFamilies.Any(font => string.Equals(
                    font.Source,
                    name,
                    StringComparison.OrdinalIgnoreCase)))
            {
                Add(name, new FontFamily(name));
            }
        }

        LyricsFontOptions = options;
        if (options.Count > 0)
        {
            _lyricsFontFamily = options[0].Family;
            OnPropertyChanged(nameof(LyricsFontFamily));
        }
    }

    public bool IsLyricsVisible
    {
        get => _isLyricsVisible;
        private set
        {
            if (Set(ref _isLyricsVisible, value))
            {
                OnPropertyChanged(nameof(CoverRowHeight));
                OnPropertyChanged(nameof(LyricsListMargin));
                SaveLyricsSettings();
            }
        }
    }

    public bool IsLyricsLoading
    {
        get => _isLyricsLoading;
        private set => Set(ref _isLyricsLoading, value);
    }

    public bool HasLyrics => Current?.HasLyrics == true;

    public bool HasLyricsLines => LyricsLines.Count > 0;

    private async Task ToggleLyricsAsync()
    {
        if (IsLyricsVisible)
        {
            _lyricsGeneration++;
            _lyricsCts?.Cancel();
            _lyricsCts = null;
            IsLyricsLoading = false;
            IsLyricsVisible = false;
            return;
        }

        if (Current is null)
        {
            return;
        }

        if (_lyricsLoadedForCurrent)
        {
            IsLyricsVisible = true;
            return;
        }

        await LoadLyricsForCurrentAsync();
    }

    private async Task LoadLyricsForCurrentAsync()
    {
        if (Current is null || IsLyricsLoading)
        {
            return;
        }

        IsLyricsLoading = true;
        var requestedTrack = Current;
        var lyricsGeneration = ++_lyricsGeneration;
        var lyricsCts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        _lyricsCts = lyricsCts;
        // РЎСЂР°Р·Сѓ РїРѕРєР°Р·С‹РІР°РµРј СЃР»РѕР№ Рё СЃС‚Р°С‚СѓСЃ РїРѕРёСЃРєР° вЂ” РєРЅРѕРїРєР° С‚РµРїРµСЂСЊ РґРѕСЃС‚СѓРїРЅР°
        // РґР°Р¶Рµ РґР»СЏ С‚СЂРµРєРѕРІ Р±РµР· Р·Р°СЂР°РЅРµРµ РёР·РІРµСЃС‚РЅС‹С… С‚РµРєСЃС‚РѕРІ.
        IsLyricsVisible = true;
        LyricsText = "Ищу текст песни…";
        LyricsLines.Clear();
        try
        {
            var result = await _owner.GetLyricsAsync(requestedTrack, lyricsCts.Token);
            if (lyricsGeneration != _lyricsGeneration
                || Current is null
                || !string.Equals(Current.Key, requestedTrack.Key, StringComparison.OrdinalIgnoreCase))
            {
                // РџРѕРєР° РіСЂСѓР·РёР»Рё С‚РµРєСЃС‚, С‚СЂРµРє СѓР¶Рµ РїРµСЂРµРєР»СЋС‡РёР»Рё вЂ” РЅРµ РїСЂРёРјРµРЅСЏРµРј
                // СЃС‚Р°СЂС‹Рµ СЃС‚СЂРѕРєРё Рє РЅРѕРІРѕРјСѓ С‚СЂРµРєСѓ.
                return;
            }

            // РЎРЅР°С‡Р°Р»Р° РїРѕРєР°Р·С‹РІР°РµРј СЃР»РѕР№, РёРЅР°С‡Рµ ApplyLyrics РЅРµ РїРѕРґСЃРІРµС‚РёС‚ С‚РµРєСѓС‰СѓСЋ
            // СЃС‚СЂРѕРєСѓ: UpdateLyricsHighlight РІС‹С…РѕРґРёС‚ РїСЂРё СЃРєСЂС‹С‚РѕРј РєР°СЂР°РѕРєРµ.
            IsLyricsVisible = true;
            if (result.Text is null)
            {
                LyricsText = "Текст для этого трека не найден.";
                LyricsLines.Clear();
                requestedTrack.HasLyrics = false;
                requestedTrack.HasSyncedLyrics = false;
            }
            else
            {
                var repaired = TextEncodingRepair.Repair(result.Text);
                var cleaned = CleanPlainLyrics(repaired);
                LyricsText = string.IsNullOrWhiteSpace(cleaned)
                    ? "Текст для этого трека не найден."
                    : cleaned;
                if (result.Synced)
                {
                    ApplyLyrics(repaired);
                    if (!LyricsLines.Any(line => line.Time >= 0))
                    {
                        // РЎРёРЅС…СЂРѕРЅРёР·Р°С†РёСЏ РѕРєР°Р·Р°Р»Р°СЃСЊ Р»РѕР¶РЅРѕР№ вЂ” РїРѕРєР°Р·С‹РІР°РµРј РѕР±С‹С‡РЅС‹Р№ С‚РµРєСЃС‚.
                        LyricsLines.Clear();
                    }
                }
                else
                {
                    // Р‘РµР· С‚Р°Р№РјРєРѕРґРѕРІ РєР°СЂР°РѕРєРµ-РїРѕРґСЃРІРµС‚РєР° РЅРµРІРѕР·РјРѕР¶РЅР°: РїРѕРєР°Р·С‹РІР°РµРј
                    // С‡РёС‚Р°РµРјС‹Р№ С‚РµРєСЃС‚ С†РµР»РёРєРѕРј, Р±РµР· С‚СѓСЃРєР»С‹С… В«РјС‘СЂС‚РІС‹С…В» СЃС‚СЂРѕРє.
                    LyricsLines.Clear();
                }

                // Р¤Р»Р°РіРё СЃС‚Р°РІРёРј С‚РѕР»СЊРєРѕ РїРѕ СЂРµР°Р»СЊРЅРѕ РїРѕР»СѓС‡РµРЅРЅРѕРјСѓ С‚РµРєСЃС‚Сѓ Рё
                // С„Р°РєС‚РёС‡РµСЃРєРё СЂР°Р·РѕР±СЂР°РЅРЅС‹Рј СЃРёРЅС…СЂРѕРЅРёР·РёСЂРѕРІР°РЅРЅС‹Рј СЃС‚СЂРѕРєР°Рј.
                requestedTrack.HasLyrics = !string.IsNullOrWhiteSpace(cleaned);
                requestedTrack.HasSyncedLyrics =
                    result.Synced && LyricsLines.Any(line => line.Time >= 0);
            }
        }
        catch (OperationCanceledException)
        {
            // Р•СЃР»Рё РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ РЅРµ Р·Р°РєСЂС‹РІР°Р» РєР°СЂР°РѕРєРµ, СЌС‚Рѕ С‚Р°Р№РјР°СѓС‚ РїРѕРёСЃРєР°.
            if (lyricsGeneration == _lyricsGeneration && IsLyricsVisible)
            {
                LyricsText = "Не удалось загрузить текст песни.";
                LyricsLines.Clear();
            }
        }
        catch (Exception)
        {
            if (lyricsGeneration == _lyricsGeneration)
            {
                LyricsText = "Не удалось найти текст песни.";
                LyricsLines.Clear();
            }
        }
        finally
        {
            if (ReferenceEquals(_lyricsCts, lyricsCts))
            {
                _lyricsCts = null;
            }

            lyricsCts.Dispose();

            if (lyricsGeneration == _lyricsGeneration)
            {
                _lyricsLoadedForCurrent = true;
                IsLyricsLoading = false;
            }
        }
    }

    private static string CleanPlainLyrics(string text) =>
        string.Join(
            Environment.NewLine,
            text.Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n')
                .Where(line => !LrcMetadataRegex.IsMatch(line.Trim()))
                .Select(line => LyricsTimestampRegex.Replace(line, string.Empty).TrimEnd()))
            .Trim();

    private void ApplyLyrics(string text)
    {
        LyricsLines.Clear();
        _currentLyricIndex = -1;
        var regex = LyricsTimestampRegex;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var matches = regex.Matches(raw);
            var lineText = regex.Replace(raw, string.Empty).Trim();
            if (lineText.Length == 0
                || (lineText.StartsWith('[') && lineText.EndsWith(']')))
            {
                // РЎР»СѓР¶РµР±РЅС‹Рµ LRC-С‚РµРіРё Рё РїРѕРјРµС‚РєРё РІСЂРѕРґРµ [РљСѓРїР»РµС‚] РЅРµ РїРѕРєР°Р·С‹РІР°РµРј.
                continue;
            }

            if (matches.Count == 0)
            {
                LyricsLines.Add(new LyricsLine(-1, lineText));
                continue;
            }

            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                var minutes = int.Parse(match.Groups[1].Value);
                var seconds = int.Parse(match.Groups[2].Value);
                var fraction = match.Groups[3].Success
                    ? int.Parse(match.Groups[3].Value.PadRight(3, '0')[..3]) / 1000.0
                    : 0;
                LyricsLines.Add(new LyricsLine(minutes * 60 + seconds + fraction, lineText));
            }
        }

        if (LyricsLines.Count > 0)
        {
            UpdateLyricsHighlight(PositionSeconds);
        }
    }

    private void SeekLyric(object? parameter)
    {
        if (parameter is LyricsLine { Time: >= 0 } line)
        {
            var target = Math.Max(0, line.Time - LyricsOffsetSeconds);
            SeekTo(target);
            UpdateLyricsHighlight(target);
        }
    }

    private void UpdateLyricsHighlight(double position)
    {
        if (!IsLyricsVisible || LyricsLines.Count == 0)
        {
            return;
        }

        var adjustedPosition = position + LyricsOffsetSeconds;
        var index = -1;
        for (var i = 0; i < LyricsLines.Count; i++)
        {
            if (LyricsLines[i].Time >= 0 && LyricsLines[i].Time <= adjustedPosition + 0.15)
            {
                index = i;
            }
        }

        if (index == _currentLyricIndex)
        {
            return;
        }

        if (_currentLyricIndex >= 0 && _currentLyricIndex < LyricsLines.Count)
        {
            LyricsLines[_currentLyricIndex].IsCurrent = false;
        }

        _currentLyricIndex = index;
        if (index >= 0)
        {
            LyricsLines[index].IsCurrent = true;
            LyricLineChanged?.Invoke(LyricsLines[index]);
        }
    }

    public void RefreshLyricsHighlight() => UpdateLyricsHighlight(PositionSeconds);

    public void CancelLyricsSearch()
    {
        _lyricsGeneration++;
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _lyricsCts = null;
        IsLyricsLoading = false;
        // Р—Р°РєСЂС‹С‚РёРµ РѕРєРЅР° РЅРµ РґРѕР»Р¶РЅРѕ РІС‹РєР»СЋС‡Р°С‚СЊ РєР°СЂР°РѕРєРµ: РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ РµРіРѕ
        // РЅРµ РѕС‚РєР»СЋС‡Р°Р». РўРµРєСЃС‚ Рё СЃС‚СЂРѕРєРё РѕСЃС‚Р°РІР»СЏРµРј, С‡С‚РѕР±С‹ РїСЂРё РѕС‚РєСЂС‹С‚РёРё
        // РѕРєРЅРѕ СЃСЂР°Р·Сѓ РїРѕРєР°Р·Р°Р»Рѕ РїРѕСЃР»РµРґРЅРµРµ СЃРѕСЃС‚РѕСЏРЅРёРµ.
    }

    /// <summary>Р”РѕРіСЂСѓР¶Р°РµС‚ С‚РµРєСЃС‚, РµСЃР»Рё РєР°СЂР°РѕРєРµ РІРєР»СЋС‡РµРЅРѕ, РЅРѕ СЃС‚СЂРѕРє РµС‰С‘ РЅРµС‚.</summary>
    public void EnsureLyricsLoaded()
    {
        if (IsLyricsVisible && !_lyricsLoadedForCurrent && !IsLyricsLoading && Current is not null)
        {
            _ = LoadLyricsForCurrentAsync();
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            if (!Set(ref _volume, Math.Clamp(value, 0, 100)))
            {
                return;
            }

            OnPropertyChanged(nameof(VolumeText));
            OnPropertyChanged(nameof(VolumeFactor));
            if (!_volumeFadeTimer.IsEnabled)
            {
                _player.Volume = _volume / 100.0;
            }

            _pitch.Volume = _volume / 100.0;
            _owner.SaveVolume(_volume);
        }
    }

    public string VolumeText => $"{Math.Round(Volume)}%";
    public double VolumeFactor => Volume / 100.0;

    public ObservableCollection<EqualizerBand> EqualizerBands { get; } = new();
    public bool IsMinimalPlayer => string.Equals(
        _playerStyle,
        "minimal",
        StringComparison.OrdinalIgnoreCase);
    public bool IsStandardPlayer => !IsMinimalPlayer;
    public bool AdvancedAudioEnabled =>
        _equalizerEnabled || _volumeNormalization || _monoAudio || _outputDevice >= 0;

    public int AudioSettingsVersion => _audioSettingsVersion;

    public string PlayerStyle
    {
        get => _playerStyle;
        set
        {
            var normalized = string.Equals(value, "minimal", StringComparison.OrdinalIgnoreCase)
                ? "minimal"
                : "standard";
            if (!Set(ref _playerStyle, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsMinimalPlayer));
            OnPropertyChanged(nameof(IsStandardPlayer));
            OnPropertyChanged(nameof(IsCoverSurfaceVisible));
            OnPropertyChanged(nameof(CoverRowHeight));
            OnPropertyChanged(nameof(LyricsListMargin));
            PersistPlaybackSettings();
        }
    }

    public int CrossfadeSeconds
    {
        get => _crossfadeSeconds;
        set
        {
            if (!Set(ref _crossfadeSeconds, Math.Clamp(value, 0, 12)))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public bool VolumeNormalization
    {
        get => _volumeNormalization;
        set
        {
            if (!Set(ref _volumeNormalization, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    public bool EqualizerEnabled
    {
        get => _equalizerEnabled;
        set
        {
            if (!Set(ref _equalizerEnabled, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    public string EqualizerPreset
    {
        get => _equalizerPreset;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "flat" : value.Trim().ToLowerInvariant();
            if (!Set(ref _equalizerPreset, normalized))
            {
                return;
            }

            // РџСЂРµСЃРµС‚ РїСЂРё РІС‹РєР»СЋС‡РµРЅРЅРѕРј СЌРєРІР°Р»Р°Р№Р·РµСЂРµ РјРµРЅСЏРµС‚ С‚РѕР»СЊРєРѕ РїРѕР»Р·СѓРЅРєРё:
            // РїРµСЂРµР·Р°РїСѓСЃРєР°С‚СЊ С‚СЂРµРє РЅРµ РЅСѓР¶РЅРѕ.
            if (_equalizerEnabled)
            {
                MarkAudioSettingsChanged();
            }

            ApplyEqualizerPreset(normalized);
            PersistPlaybackSettings();
        }
    }

    public bool MonoAudio
    {
        get => _monoAudio;
        set
        {
            if (!Set(ref _monoAudio, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    public int OutputDevice
    {
        get => _outputDevice;
        set
        {
            if (!Set(ref _outputDevice, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
            if (_spectrumConsumers > 0)
            {
                _spectrum.Stop();
                if (IsPlaying)
                {
                    StartSpectrum();
                }
            }
        }
    }

    public string BackButtonMode
    {
        get => _backButtonMode;
        set
        {
            var normalized = value is "previous" or "restart" or "smart" ? value : "smart";
            if (!Set(ref _backButtonMode, normalized))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public int BackButtonThreshold
    {
        get => _backButtonThreshold;
        set
        {
            if (!Set(ref _backButtonThreshold, value is 2 or 5 ? value : 3))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public bool ResumeEnabled
    {
        get => _resumeEnabled;
        set
        {
            if (!Set(ref _resumeEnabled, value))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public void ApplyPlaybackSettings()
    {
        var settings = _owner.Settings;
        SetSilently(ref _crossfadeSeconds, Math.Clamp(settings.CrossfadeSeconds, 0, 12));
        SetSilently(ref _volumeNormalization, settings.VolumeNormalization);
        SetSilently(ref _equalizerEnabled, settings.EqualizerEnabled);
        SetSilently(ref _equalizerPreset, string.IsNullOrWhiteSpace(settings.EqualizerPreset)
            ? "flat"
            : settings.EqualizerPreset.Trim().ToLowerInvariant());
        SetSilently(ref _monoAudio, settings.MonoAudio);
        var requestedDevice = settings.OutputDevice;
        if (requestedDevice >= 0
            && OutputDevices.All(device => device.Number != requestedDevice))
        {
            requestedDevice = -1;
        }

        SetSilently(ref _outputDevice, requestedDevice);
        SetSilently(ref _backButtonMode, settings.BackButtonMode is "previous" or "restart" or "smart"
            ? settings.BackButtonMode
            : "smart");
        SetSilently(ref _backButtonThreshold, settings.BackButtonThreshold is 2 or 5
            ? settings.BackButtonThreshold
            : 3);
        SetSilently(ref _resumeEnabled, settings.ResumePlayback);
        SetSilently(ref _playerStyle, string.Equals(
            settings.PlayerStyle,
            "minimal",
            StringComparison.OrdinalIgnoreCase)
            ? "minimal"
            : "standard");
        _equalizerGains = settings.EqualizerBands is { Count: 9 }
            ? settings.EqualizerBands.Select(value => Math.Clamp(value, -12, 12)).ToArray()
            : PresetGains(settings.EqualizerPreset);
        ApplyEqualizerBandsToUi();
        ApplyPitchSettings();
        OnPropertyChanged(string.Empty);
    }

    private void LoadPlaybackSettings()
    {
        ApplyPlaybackSettings();
    }

    private void SetSilently<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(name);
    }

    private void PersistPlaybackSettings()
    {
        var settings = _owner.Settings;
        settings.CrossfadeSeconds = _crossfadeSeconds;
        settings.VolumeNormalization = _volumeNormalization;
        settings.EqualizerEnabled = _equalizerEnabled;
        settings.EqualizerPreset = _equalizerPreset;
        settings.EqualizerBands = _equalizerGains.ToList();
        settings.MonoAudio = _monoAudio;
        settings.OutputDevice = _outputDevice;
        settings.BackButtonMode = _backButtonMode;
        settings.BackButtonThreshold = _backButtonThreshold;
        settings.ResumePlayback = _resumeEnabled;
        settings.PlayerStyle = _playerStyle;
        _owner.SaveSettings();
    }

    private void ApplyPitchSettings()
    {
        _pitch.EqualizerEnabled = _equalizerEnabled;
        _pitch.EqualizerGains = _equalizerGains;
        _pitch.Normalization = _volumeNormalization;
        _pitch.Mono = _monoAudio;
        _pitch.OutputDeviceNumber = _outputDevice;
        OnPropertyChanged(nameof(AdvancedAudioEnabled));
    }

    private void ApplyEqualizerPreset(string preset)
    {
        if (_applyingPreset)
        {
            return;
        }

        if (string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            // Custom РѕР·РЅР°С‡Р°РµС‚ В«РѕСЃС‚Р°РІРёС‚СЊ С‚РµРєСѓС‰РёРµ РїРѕР»Р·СѓРЅРєРё РєР°Рє РµСЃС‚СЊВ».
            ApplyPitchSettings();
            return;
        }

        _applyingPreset = true;
        try
        {
            _equalizerGains = PresetGains(preset);
            ApplyEqualizerBandsToUi();
            ApplyPitchSettings();
        }
        finally
        {
            _applyingPreset = false;
        }
    }

    private void ApplyEqualizerBandsToUi()
    {
        if (EqualizerBands.Count == 0)
        {
            return;
        }

        for (var i = 0; i < EqualizerBands.Count && i < _equalizerGains.Length; i++)
        {
            EqualizerBands[i].SetGainSilently(_equalizerGains[i]);
        }
    }

    private void EqualizerBandChanged(int index, double gain)
    {
        if (index < 0 || index >= _equalizerGains.Length)
        {
            return;
        }

        _equalizerGains[index] = Math.Clamp(gain, -12, 12);

        // Р СѓС‡РЅР°СЏ РїСЂР°РІРєР° РїРѕР»РѕСЃ РѕР·РЅР°С‡Р°РµС‚ РїРѕР»СЊР·РѕРІР°С‚РµР»СЊСЃРєРёР№ РїСЂРµСЃРµС‚.
        if (!string.Equals(_equalizerPreset, "custom", StringComparison.Ordinal))
        {
            _equalizerPreset = "custom";
            OnPropertyChanged(nameof(EqualizerPreset));
        }

        if (_equalizerEnabled)
        {
            // РџРµСЂРµР·Р°РїСѓСЃРє Рё СЃРѕС…СЂР°РЅРµРЅРёРµ РІС‹РїРѕР»РЅРёС‚ debounce-С‚Р°Р№РјРµСЂ.
            MarkAudioSettingsChanged();
        }
        else
        {
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    private void MarkAudioSettingsChanged()
    {
        _audioSettingsVersion++;
        OnPropertyChanged(nameof(AudioSettingsVersion));
        _audioSettingsDirty = true;
        _audioSettingsTimer?.Stop();
        _audioSettingsTimer?.Start();
    }

    /// <summary>
    /// РџСЂРёРјРµРЅСЏРµС‚ РѕС‚Р»РѕР¶РµРЅРЅС‹Рµ РЅР°СЃС‚СЂРѕР№РєРё Р·РІСѓРєР° РЅРµРјРµРґР»РµРЅРЅРѕ (РЅР°РїСЂРёРјРµСЂ, РїСЂРё Р·Р°РєСЂС‹С‚РёРё
    /// РѕРєРЅР° РЅР°СЃС‚СЂРѕРµРє), РЅРµ РґРѕР¶РёРґР°СЏСЃСЊ С‚РёРєР° debounce-С‚Р°Р№РјРµСЂР°.
    /// </summary>
    public void FlushPendingAudioSettings()
    {
        _audioSettingsTimer?.Stop();
        if (!_audioSettingsDirty)
        {
            return;
        }

        _audioSettingsDirty = false;
        if (Current is not null && _hasSource)
        {
            RestartForAudioSettings(IsPlaying);
        }

        PersistPlaybackSettings();
    }

    private static double[] PresetGains(string? preset) =>
        preset?.ToLowerInvariant() switch
        {
            "bass boost" => new double[] { 7, 5, 3, 1, 0, 0, -1, -1, -1 },
            "vocal" => new double[] { -3, -2, 0, 2, 4, 3, 2, 0, -2 },
            "treble" => new double[] { -2, -1, 0, 0, 1, 2, 4, 5, 6 },
            "late night" => new double[] { -4, -3, -2, 0, 1, 2, 3, 4, 4 },
            "custom" => new double[9],
            _ => new double[9],
        };

    public void AdjustVolume(double delta)
    {
        Volume = Math.Clamp(Volume + delta, 0, 100);
    }

    public double Speed
    {
        get => _speed;
        private set
        {
            if (!Set(ref _speed, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SpeedText));
            OnPropertyChanged(nameof(SpeedHint));
            ApplySpeed();
            UpdateSpeedOptions();
        }
    }

    public string SpeedText => $"{Speed:0.##}×";
    public string SpeedHint => $"Скорость воспроизведения: {SpeedText}";
    public IReadOnlyList<MusicSpeedOption> SpeedOptions => _speedOptions;

    public void SelectSpeed(double value)
    {
        Speed = value;
    }

    public double BassLevel
    {
        get => _bassLevel;
        private set => Set(ref _bassLevel, value);
    }

    public double MidLevel
    {
        get => _midLevel;
        private set => Set(ref _midLevel, value);
    }

    public double HighLevel
    {
        get => _highLevel;
        private set => Set(ref _highLevel, value);
    }

    public float[] SpectrumBands
    {
        get => _spectrumBands;
        private set => Set(ref _spectrumBands, value);
    }

    public void EnableSpectrum()
    {
        _spectrumConsumers++;
        if (_spectrumConsumers == 1 && IsPlaying)
        {
            StartSpectrum();
        }
    }

    private void StartSpectrum()
    {
        if (_spectrumConsumers <= 0)
        {
            return;
        }

        string? deviceName = null;
        if (_outputDevice >= 0)
        {
            foreach (var device in OutputDevices)
            {
                if (device.Number == _outputDevice)
                {
                    deviceName = device.Name;
                    break;
                }
            }
        }

        _spectrum.Start(deviceName, useDefaultDevice: _outputDevice < 0);
    }

    public void DisableSpectrum()
    {
        _spectrumConsumers = Math.Max(0, _spectrumConsumers - 1);
        if (_spectrumConsumers > 0)
        {
            return;
        }

        _spectrum.Stop();
        _pendingBands = null;
        BassLevel = 0;
        MidLevel = 0;
        HighLevel = 0;
        SpectrumBands = Array.Empty<float>();
    }

    private void OnSpectrumLevels(double bass, double mid, double high)
    {
        _pendingBass = bass;
        _pendingMid = mid;
        _pendingHigh = high;
        DispatchSpectrum();
    }

    private void OnSpectrumBands(float[] bands)
    {
        _pendingBands = bands;
        DispatchSpectrum();
    }

    private void DispatchSpectrum()
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            if (_spectrumDispatchPending)
            {
                return;
            }

            _spectrumDispatchPending = true;
            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    _spectrumDispatchPending = false;
                    BassLevel = _pendingBass;
                    MidLevel = _pendingMid;
                    HighLevel = _pendingHigh;
                    if (_pendingBands is { Length: > 0 } bands)
                    {
                        SpectrumBands = bands;
                    }
                }));
            return;
        }

        BassLevel = _pendingBass;
        MidLevel = _pendingMid;
        HighLevel = _pendingHigh;
        if (_pendingBands is { Length: > 0 } bands)
        {
            SpectrumBands = bands;
        }
    }

    private void UpdateSpeedOptions()
    {
        if (_speedOptions is null)
        {
            return;
        }

        foreach (var option in _speedOptions)
        {
            option.IsSelected = Math.Abs(option.Value - Speed) < 0.001;
        }
    }

    public IReadOnlyList<VkPlaylist> Playlists => _owner.Playlists;

    private void InitializePlayer()
    {
        _player.Volume = Volume / 100.0;
        ApplySpeed();
        _player.MediaEnded += (_, _) =>
        {
            if (_usingPitch || _speedSwitchInProgress || _suppressMediaEnded)
            {
                return;
            }

            if (Repeat)
            {
                StopCrossfade();
                _player.Position = TimeSpan.Zero;
                _player.Volume = Volume / 100.0;
                _pitch.Volume = Volume / 100.0;
                _player.Play();
                IsPlaying = true;
                return;
            }

            _ = NextAsync(false);
        };
        _player.MediaFailed += (_, e) =>
        {
            StopVolumeFade();
            _sourceOpenedGeneration = 0;
            IsPlaying = false;
            if (_usingRemote && Current is not null && _remoteFallbackKey == Current.Key)
            {
                // CDN VK РјРѕР¶РµС‚ РЅРµ РѕС‚РґР°С‚СЊ РїРѕС‚РѕРє Р±РµР· РЅСѓР¶РЅС‹С… Р·Р°РіРѕР»РѕРІРєРѕРІ вЂ” РєР°С‡Р°РµРј С„Р°Р№Р».
                _usingRemote = false;
                _remoteFallbackKey = null;
                _ = PlayFromLocalCacheAsync(Current, CancellationToken.None);
                return;
            }

            // РџРѕРІСЂРµР¶РґС‘РЅРЅС‹Р№ С„Р°Р№Р» РєСЌС€Р° Р»РµС‡РёРј РѕРґРёРЅ СЂР°Р·: СѓРґР°Р»СЏРµРј Рё РєР°С‡Р°РµРј Р·Р°РЅРѕРІРѕ.
            if (!_usingRemote
                && Current is not null
                && _currentLocalFile is { Length: > 0 } brokenFile
                && File.Exists(brokenFile))
            {
                var deleted = false;
                try
                {
                    File.Delete(brokenFile + ".clean");
                    File.Delete(brokenFile);
                    deleted = true;
                }
                catch (Exception)
                {
                    // Р¤Р°Р№Р» Р·Р°РЅСЏС‚ вЂ” РїРѕРїСЂРѕР±СѓРµРј РІ СЃР»РµРґСѓСЋС‰РёР№ СЂР°Р·.
                }

                _currentLocalFile = null;
                if (deleted
                    && !string.Equals(_retriedLocalKey, Current.Key, StringComparison.OrdinalIgnoreCase))
                {
                    _retriedLocalKey = Current.Key;
                    _ = PlayFromLocalCacheAsync(Current, CancellationToken.None);
                    return;
                }
            }

            _spectrum.Stop();
            StatusText = "Не удалось воспроизвести трек: " + e.ErrorException?.Message;
        };
        _player.MediaOpened += (_, _) =>
        {
            _sourceOpenedGeneration = _playGeneration;
            _usingRemote = false;
            _remoteFallbackKey = null;
            _retriedLocalKey = null;
            _suppressMediaEnded = false;
            IsPlaying = true;
            _owner.SyncMixerVolume();
            // РџР»Р°РІРЅРѕ РїРѕРґРЅРёРјР°РµРј РіСЂРѕРјРєРѕСЃС‚СЊ: РїРµСЂРІС‹Рµ Р±СѓС„РµСЂС‹ РїРѕС‚РѕРєР°/РґРµРєРѕРґРµСЂР°
            // РёРЅРѕРіРґР° РґР°СЋС‚ С‰РµР»С‡РѕРє РёР»Рё С€РёРїРµРЅРёРµ РЅР° СЃС‚Р°СЂС‚Рµ С‚СЂРµРєР°.
            BeginVolumeFade();
            ApplySpeed();
            UpdateDuration();
            ApplyPendingResume(clear: true);
            if (IsPlaying && _spectrumConsumers > 0)
            {
                StartSpectrum();
            }
        };
    }

    public void PlayResumedTrack(VkAudioTrack track, double position, bool pause = false)
    {
        _pendingResumeSeconds = Math.Max(0, position);
        _pendingResumeKey = track.Key;
        _pauseAfterRestart = pause;
        PlayQueue(new[] { track }, track, keepResume: true);
    }

    public void RestartForAudioSettings(bool resume)
    {
        if (Current is null)
        {
            return;
        }

        _pendingResumeSeconds = Math.Max(0, PositionSeconds);
        _pendingResumeKey = Current.Key;
        _pauseAfterRestart = !resume;
        _ = PlayCurrentAsync();
    }

    private void ApplyPendingResume(bool clear = false)
    {
        // Р¦РµР»СЊ РІРѕСЃСЃС‚Р°РЅРѕРІР»РµРЅРёСЏ РѕС‚РЅРѕСЃРёС‚СЃСЏ Рє РєРѕРЅРєСЂРµС‚РЅРѕРјСѓ С‚СЂРµРєСѓ. Р•СЃР»Рё РѕС‡РµСЂРµРґСЊ
        // СѓР¶Рµ РїРµСЂРµРєР»СЋС‡РёР»Р°СЃСЊ, РЅРµ РїРµСЂРµРјР°С‚С‹РІР°РµРј РЅРѕРІС‹Р№ С‚СЂРµРє РЅР° СЃС‚Р°СЂСѓСЋ РїРѕР·РёС†РёСЋ.
        if (!string.IsNullOrWhiteSpace(_pendingResumeKey)
            && !string.Equals(Current?.Key, _pendingResumeKey, StringComparison.Ordinal))
        {
            _pendingResumeSeconds = 0;
            _pendingResumeKey = null;
            _pauseAfterRestart = false;
            return;
        }

        if (_pendingResumeSeconds <= 0.5)
        {
            _pendingResumeSeconds = 0;
            if (_pauseAfterRestart)
            {
                PauseAfterResume();
                if (clear)
                {
                    _pauseAfterRestart = false;
                }
            }

            if (clear)
            {
                _pendingResumeKey = null;
            }

            return;
        }

        // РќРµ РѕР±РЅСѓР»СЏРµРј С†РµР»СЊ: MediaOpened РјРѕР¶РµС‚ РїСЂРёР№С‚Рё РїРѕР·Р¶Рµ, Рё С‚РѕРіРґР°
        // РїРѕР·РёС†РёСЋ РЅСѓР¶РЅРѕ РїСЂРёРјРµРЅРёС‚СЊ РµС‰С‘ СЂР°Р·, СѓР¶Рµ Рє РѕС‚РєСЂС‹С‚РѕРјСѓ РјРµРґРёР°.
        var position = _pendingResumeSeconds;
        SeekTo(position);
        if (clear)
        {
            _pendingResumeSeconds = 0;
            _pendingResumeKey = null;
        }

        if (_pauseAfterRestart)
        {
            PauseAfterResume();
            if (clear)
            {
                _pauseAfterRestart = false;
            }
        }
    }

    private void PauseAfterResume()
    {
        StopVolumeFade();
        if (_usingPitch)
        {
            _pitch.Pause();
        }
        else
        {
            _player.Pause();
        }

        IsPlaying = false;
        _spectrum.Stop();
    }

    public void PlayQueue(
        IEnumerable<VkAudioTrack> tracks,
        VkAudioTrack current,
        bool keepResume = false)
    {
        if (!keepResume)
        {
            _pendingResumeSeconds = 0;
            _pendingResumeKey = null;
            _pauseAfterRestart = false;
        }

        _queue = tracks.ToList();
        _index = -1;
        for (var i = 0; i < _queue.Count; i++)
        {
            if (_queue[i].Key == current.Key)
            {
                _index = i;
                break;
            }
        }

        if (_index < 0)
        {
            _queue = _queue.Append(current).ToList();
            _index = _queue.Count - 1;
        }

        _ = PlayCurrentAsync();
    }

    private void TogglePlay()
    {
        if (Current is null)
        {
            return;
        }

        // РЇРІРЅРѕРµ РґРµР№СЃС‚РІРёРµ РїРѕР»СЊР·РѕРІР°С‚РµР»СЏ РІР°Р¶РЅРµРµ РїР°СѓР·С‹ РїРѕСЃР»Рµ РІРѕСЃСЃС‚Р°РЅРѕРІР»РµРЅРёСЏ.
        _pauseAfterRestart = false;

        if (!_hasSource)
        {
            _ = PlayCurrentAsync();
            return;
        }

        if (_usingPitch)
        {
            if (IsPlaying)
            {
                StopCrossfade();
                _pitch.Volume = Volume / 100.0;
                _pitch.Pause();
                IsPlaying = false;
                _spectrum.Stop();
                SaveResumeState();
            }
            else
            {
                _pitch.Volume = Volume / 100.0;
                _pitch.Play();
                IsPlaying = true;
                if (_spectrumConsumers > 0)
                {
                    StartSpectrum();
                }
            }

            return;
        }

        if (IsPlaying)
        {
            StopCrossfade();
            _player.Volume = Volume / 100.0;
            _player.Pause();
            IsPlaying = false;
            _spectrum.Stop();
            SaveResumeState();
        }
        else
        {
            if (!_volumeFadeTimer.IsEnabled)
            {
                _player.Volume = Volume / 100.0;
                _pitch.Volume = Volume / 100.0;
            }

            _player.Play();
            IsPlaying = true;
            if (_spectrumConsumers > 0)
            {
                StartSpectrum();
            }
        }
    }

    private void SaveResumeState()
    {
        _owner.SavePlaybackState();
        _owner.SaveSettings();
    }

    private async Task PlayCurrentAsync()
    {
        if (_index < 0 || _index >= _queue.Count)
        {
            return;
        }

        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        var token = _playCts.Token;
        _prefetchCts?.Cancel();
        var generation = ++_playGeneration;
        _sourceOpenedGeneration = 0;
        _isSeeking = false;
        _speedSwitchInProgress = false;
        StopPitchEngine();
        SilenceCurrent();

        var requestedTrack = _queue[_index];
        Current = requestedTrack;
        var mayLookupUncensored = !requestedTrack.IsLocalDownload
                                  && (requestedTrack.IsCensored
                                      || requestedTrack.IsAdult
                                      || (string.Equals(requestedTrack.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                                          && CensorBypassService.IsCensored(requestedTrack.Id)))
                                  && !VkMusicService.HasCleanCachedPlayback(requestedTrack);
        if (mayLookupUncensored)
        {
            IsLoading = true;
            StatusText = "Ищем версию без цензуры…";
        }

        try
        {
            var resolveProgress = new Progress<string>(text =>
            {
                if (generation == _playGeneration)
                {
                    StatusText = text;
                }
            });
            var resolvedTrack = await _owner.EnsurePlayableAsync(requestedTrack, token, resolveProgress)
                .ConfigureAwait(true);
            if (generation != _playGeneration)
            {
                // РџРѕРєР° РёСЃРєР°Р»Рё VK-Р·Р°РјРµРЅСѓ, РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ СѓР¶Рµ РІС‹Р±СЂР°Р» РґСЂСѓРіРѕР№ С‚СЂРµРє.
                return;
            }

            Current = resolvedTrack;
        }
        catch (Exception)
        {
            if (generation != _playGeneration)
            {
                return;
            }
            // Р•СЃР»Рё СЃСЃС‹Р»РєСѓ РїРѕР»СѓС‡РёС‚СЊ РЅРµ СѓРґР°Р»РѕСЃСЊ, РЅРёР¶Рµ СЃСЂР°Р±РѕС‚Р°РµС‚ С€С‚Р°С‚РЅР°СЏ РѕР±СЂР°Р±РѕС‚РєР° РѕС€РёР±РєРё.
        }

        RefreshQueue();
        StatusText = string.Empty;
        IsLoading = false;
        LoadProgress = 0;
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteGlyph));
        OnPropertyChanged(nameof(FavoriteHint));

        var cached = VkMusicService.GetCachedPlaybackFile(Current);
        // Р”РѕРІРµСЂСЏРµРј С‚РѕР»СЊРєРѕ sidecar-РјРµС‚РєРµ СЂСЏРґРѕРј СЃ С„Р°Р№Р»РѕРј: ExternalId СЃР°Рј РїРѕ
        // СЃРµР±Рµ РЅРµ РґРѕРєР°Р·С‹РІР°РµС‚, С‡С‚Рѕ РЅР° РґРёСЃРєРµ Р»РµР¶РёС‚ С‡РёСЃС‚С‹Р№ РІР°СЂРёР°РЅС‚.
        var cachedIsKnownClean = cached is not null
                                 && VkMusicService.IsCleanCacheFile(cached);
        var wantsCleanReplacement = string.Equals(
            Current.ExternalId,
            "vk-clean",
            StringComparison.OrdinalIgnoreCase);
        if (cached is not null
            && !Current.IsLocalDownload
            && !cachedIsKnownClean
            && (wantsCleanReplacement
                || (string.Equals(Current.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                    && (CensorBypassService.IsCensored(Current.Id) || Current.IsCensored))))
        {
            // РЎС‚Р°СЂС‹Р№ РєСЌС€ РјРѕРі Р±С‹С‚СЊ Р·Р°РїРёСЃР°РЅ РґРѕ РѕР±С…РѕРґР° С†РµРЅР·СѓСЂС‹ вЂ” СѓРґР°Р»СЏРµРј РµРіРѕ
            // РІРјРµСЃС‚Рµ СЃ СѓСЃС‚Р°СЂРµРІС€РµР№ РјРµС‚РєРѕР№, С‡С‚РѕР±С‹ СЃС‹РіСЂР°Р»Р° С‡РёСЃС‚Р°СЏ VK-РІРµСЂСЃРёСЏ.
            try
            {
                File.Delete(cached + ".clean");
                File.Delete(cached);
            }
            catch (Exception)
            {
                // Р¤Р°Р№Р» Р·Р°РЅСЏС‚, РЅРёР¶Рµ РїРѕРїСЂРѕР±СѓРµРј СѓРґР°Р»РёС‚СЊ РїСЂРё СЃР»РµРґСѓСЋС‰РµРј Р·Р°РїСѓСЃРєРµ.
            }

            cached = null;
        }

        if (cached is not null)
        {
            _usingRemote = false;
            _remoteFallbackKey = null;
            _currentLocalFile = cached;
            if (Math.Abs(Speed - 1.0) > 0.001 || AdvancedAudioEnabled)
            {
                StartPitchPlayback(cached, 0, Speed, play: !_pauseAfterRestart);
                ApplyPendingResume(clear: true);
                return;
            }

            _player.Volume = 0;
            _player.Open(new Uri(cached));
            _hasSource = true;
            _player.Play();
            ApplyPendingResume();
            if (_spectrumConsumers > 0 && !_pauseAfterRestart)
            {
                StartSpectrum();
            }

            _owner.SyncMixerVolume();
            _ = PrefetchNextAsync();
            return;
        }

        // MP3 РѕС‚РґР°С‘Рј MediaPlayer РЅР°РїСЂСЏРјСѓСЋ: РІРѕСЃРїСЂРѕРёР·РІРµРґРµРЅРёРµ РЅР°С‡РёРЅР°РµС‚СЃСЏ СЃСЂР°Р·Сѓ,
        // Р±РµР· РѕР¶РёРґР°РЅРёСЏ РїРѕР»РЅРѕР№ Р·Р°РіСЂСѓР·РєРё С„Р°Р№Р»Р°.
        if (Math.Abs(Speed - 1.0) <= 0.001
            && !AdvancedAudioEnabled
            && !string.IsNullOrWhiteSpace(Current.Url)
            && !Current.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(Current.Url, UriKind.Absolute, out var remoteUri))
        {
            _usingRemote = true;
            _remoteFallbackKey = Current.Key;
            _currentLocalFile = null;
            _player.Volume = 0;
            _player.Open(remoteUri);
            _hasSource = true;
            _player.Play();
            ApplyPendingResume();
            if (_spectrumConsumers > 0 && !_pauseAfterRestart)
            {
                StartSpectrum();
            }

            _owner.SyncMixerVolume();
            _ = FallbackIfRemoteStallsAsync(
                Current,
                generation,
                _playCts?.Token ?? CancellationToken.None);
            // Р“РѕС‚РѕРІРёРј СЃР»РµРґСѓСЋС‰РёР№ С‚СЂРµРє Р·Р°СЂР°РЅРµРµ, РЅРµ РґРѕР¶РёРґР°СЏСЃСЊ РїРѕСЃР»РµРґРЅРёС… СЃРµРєСѓРЅРґ.
            _ = PrefetchNextAsync();
            return;
        }

        await PlayFromLocalCacheAsync(Current, token, generation).ConfigureAwait(true);
    }

    private async Task PrefetchNextAsync()
    {
        if (Repeat || _index < 0 || _index + 1 >= _queue.Count)
        {
            return;
        }

        var next = _queue[_index + 1];
        if (VkMusicService.GetCachedPlaybackFile(next) is not null)
        {
            return;
        }

        // РќРµ Р·Р°РїСѓСЃРєР°РµРј РїРѕРІС‚РѕСЂРЅСѓСЋ Р·Р°РіСЂСѓР·РєСѓ С‚РѕРіРѕ Р¶Рµ С‚СЂРµРєР°, РїРѕРєР° РёРґС‘С‚ РїСЂРµРґС‹РґСѓС‰Р°СЏ.
        if (string.Equals(_prefetchKey, next.Key, StringComparison.Ordinal))
        {
            return;
        }

        if (Environment.TickCount64 < _prefetchRetryAt)
        {
            return;
        }

        _prefetchKey = next.Key;
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = new CancellationTokenSource();
        var prefetchToken = _prefetchCts.Token;
        try
        {
            await _owner.EnsurePlayableAsync(next, prefetchToken).ConfigureAwait(true);
            var file = await _owner
                .GetPlaybackFileAsync(next, null, prefetchToken)
                .ConfigureAwait(true);

            // РџРѕРјРµС‡Р°РµРј С‡РёСЃС‚СѓСЋ VK-РІРµСЂСЃРёСЋ СЃСЂР°Р·Сѓ РїСЂРё РїСЂРµРґР·Р°РіСЂСѓР·РєРµ, РёРЅР°С‡Рµ РїСЂРё
            // СЃС‚Р°СЂС‚Рµ С‚СЂРµРєР° РєСЌС€ С†РµРЅР·СѓСЂРёСЂРѕРІР°РЅРЅРѕРіРѕ С‚СЂРµРєР° Р±СѓРґРµС‚ СѓРґР°Р»С‘РЅ.
            if (string.Equals(next.ExternalId, "vk-clean", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(file))
            {
                try
                {
                    File.WriteAllText(
                        file + ".clean",
                        "vk|" + new FileInfo(file).Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                catch (Exception)
                {
                    // РњРµС‚РєР° РЅРµ РєСЂРёС‚РёС‡РЅР°.
                }
            }
        }
        catch (OperationCanceledException)
        {
            _prefetchKey = null;
        }
        catch (Exception)
        {
            // РџСЂРµРґР·Р°РіСЂСѓР·РєР° РЅРµ РєСЂРёС‚РёС‡РЅР°: РїСЂРё РїРµСЂРµРєР»СЋС‡РµРЅРёРё С‚СЂРµРє РґРѕРєР°С‡Р°РµС‚СЃСЏ.
            _prefetchKey = null;
            _prefetchRetryAt = Environment.TickCount64 + 5000;
        }
    }

    /// <summary>
    /// Р—Р° 5 СЃРµРєСѓРЅРґ РґРѕ РєРѕРЅС†Р° С‚РµРєСѓС‰РµРіРѕ С‚СЂРµРєР° Р·Р°СЂР°РЅРµРµ СЃРєР°С‡РёРІР°РµС‚ СЃР»РµРґСѓСЋС‰РёР№,
    /// С‡С‚РѕР±С‹ РїРµСЂРµРєР»СЋС‡РµРЅРёРµ Р±С‹Р»Рѕ РјРіРЅРѕРІРµРЅРЅС‹Рј.
    /// </summary>
    private void PrefetchNearEnd(double position)
    {
        if (DurationSeconds <= 0 || position <= 0)
        {
            return;
        }

        if (DurationSeconds - position <= 5)
        {
            _ = PrefetchNextAsync();
        }
    }

    private async Task FallbackIfRemoteStallsAsync(
        VkAudioTrack track,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(5000, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception)
        {
            return;
        }

        if (generation != _playGeneration
            || !_usingRemote
            || !string.Equals(_remoteFallbackKey, track.Key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _usingRemote = false;
        _remoteFallbackKey = null;
        await PlayFromLocalCacheAsync(track, _playCts?.Token ?? CancellationToken.None, generation)
            .ConfigureAwait(true);
    }

    private async Task PlayFromLocalCacheAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken,
        int? generation = null,
        bool retryOriginal = true)
    {
        var expected = generation ?? _playGeneration;
        IsLoading = true;
        LoadProgress = 0;
        StatusText = string.Empty;
        SilenceCurrent();
        try
        {
            var progress = new Progress<double>(percent =>
            {
                if (expected == _playGeneration)
                {
                    LoadProgress = percent;
                }
            });
            var file = await _owner.GetPlaybackFileAsync(track, progress, cancellationToken)
                .ConfigureAwait(true);
            try
            {
                if (string.Equals(track.ExternalId, "vk-clean", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(
                        file + ".clean",
                        "vk|" + new FileInfo(file).Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (!VkMusicService.IsCleanCacheFile(file))
                {
                    // РќРµ РѕСЃС‚Р°РІР»СЏРµРј СЃС‚Р°СЂСѓСЋ РјРµС‚РєСѓ РЅР° С„Р°Р№Р»Рµ, СЃРєР°С‡Р°РЅРЅРѕРј РёР·
                    // РїРѕС‚РµРЅС†РёР°Р»СЊРЅРѕ С†РµРЅР·СѓСЂРёСЂРѕРІР°РЅРЅРѕРіРѕ РёСЃС‚РѕС‡РЅРёРєР°. Р’Р°Р»РёРґРЅСѓСЋ
                    // РјРµС‚РєСѓ С‡РёСЃС‚РѕРіРѕ С„Р°Р№Р»Р° РЅРµ С‚СЂРѕРіР°РµРј.
                    File.Delete(file + ".clean");
                }
            }
            catch (Exception)
            {
                // РњРµС‚РєР° РЅРµ РєСЂРёС‚РёС‡РЅР°: РєСЌС€ РїСЂРѕСЃС‚Рѕ Р±СѓРґРµС‚ РїРµСЂРµР·Р°РїРёСЃР°РЅ РµС‰С‘ СЂР°Р·.
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (expected != _playGeneration)
            {
                return;
            }

            // РџРѕРєР° РєР°С‡Р°Р»СЃСЏ С„Р°Р№Р», СѓРґР°Р»С‘РЅРЅС‹Р№ РїРѕС‚РѕРє СѓР¶Рµ РѕС‚РєСЂС‹Р»СЃСЏ Рё РёРіСЂР°РµС‚ вЂ”
            // РЅРµ РїРµСЂРµР·Р°РїСѓСЃРєР°РµРј С‚СЂРµРє СЃ РЅСѓР»СЏ.
            if (_sourceOpenedGeneration == expected && !_usingRemote)
            {
                IsLoading = false;
                LoadProgress = 0;
                return;
            }

            _usingRemote = false;
            _remoteFallbackKey = null;
            _currentLocalFile = file;
            if (Math.Abs(Speed - 1.0) > 0.001 || AdvancedAudioEnabled)
            {
                StartPitchPlayback(file, 0, Speed, play: !_pauseAfterRestart);
                ApplyPendingResume(clear: true);
                return;
            }

            _player.Volume = 0;
            _player.Open(new Uri(file));
            _hasSource = true;
            _player.Play();
            ApplyPendingResume();
            if (_spectrumConsumers > 0 && !_pauseAfterRestart)
            {
                StartSpectrum();
            }

            _owner.SyncMixerVolume();
            IsLoading = false;
            LoadProgress = 0;
            StatusText = string.Empty;
            _ = PrefetchNextAsync();
        }
        catch (OperationCanceledException)
        {
            // РџРµСЂРµРєР»СЋС‡РёР»РёСЃСЊ РЅР° РґСЂСѓРіРѕР№ С‚СЂРµРє.
        }
        catch (Exception ex)
        {
            var isClean = string.Equals(track.ExternalId, "vk-clean", StringComparison.OrdinalIgnoreCase);
            if (retryOriginal && isClean && expected == _playGeneration)
            {
                _journal.Warn("Музыка: чистая версия не загрузилась, играем оригинал. " + ex.Message);
                track.ExternalId = null;
                track.Url = string.Empty;
                // Р Р°Р·СЂРµС€Р°РµРј РїР»РµРµСЂСѓ РІР·СЏС‚СЊ СѓР¶Рµ СЃСѓС‰РµСЃС‚РІСѓСЋС‰РёР№ С„Р°Р№Р» РєР°Рє Р·Р°РїР°СЃРЅРѕР№
                // РІР°СЂРёР°РЅС‚, РґР°Р¶Рµ РµСЃР»Рё РѕРЅ РїРѕРјРµС‡РµРЅ РєР°Рє С†РµРЅР·СѓСЂРёСЂРѕРІР°РЅРЅС‹Р№.
                track.IsCensored = false;
                try
                {
                    var cached = VkMusicService.GetCachedPlaybackFile(track);
                    if (cached is not null)
                    {
                        File.Delete(cached);
                        File.Delete(cached + ".clean");
                    }
                }
                catch (Exception)
                {
                    // Р¤Р°Р№Р» Р·Р°РЅСЏС‚ вЂ” РїРѕРІС‚РѕСЂРЅР°СЏ РїРѕРїС‹С‚РєР° РЅРёР¶Рµ РІСЃС‘ СЂР°РІРЅРѕ РЅР°С‡РЅС‘С‚СЃСЏ.
                }

                await PlayFromLocalCacheAsync(track, cancellationToken, generation, retryOriginal: false)
                    .ConfigureAwait(true);
                return;
            }

            IsLoading = false;
            IsPlaying = false;
            _spectrum.Stop();
            StatusText = "Ошибка воспроизведения: " + ex.Message;
            _journal.Warn("Музыка: " + ex.Message);
        }
    }

    public void RemoveFromQueue(string key)
    {
        var currentKey = Current?.Key;
        var remaining = _queue
            .Where(track => !string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count == _queue.Count)
        {
            return;
        }

        _queue = remaining;
        _index = currentKey is null
            ? -1
            : remaining.FindIndex(track =>
                string.Equals(track.Key, currentKey, StringComparison.OrdinalIgnoreCase));
        RefreshQueue();
    }

    private void RefreshQueue()
    {
        const int maxVisible = 100;
        Queue.Clear();
        for (var i = Math.Max(0, _index); i < _queue.Count && Queue.Count < maxVisible; i++)
        {
            Queue.Add(_queue[i]);
        }

        OnPropertyChanged(nameof(HasQueue));
    }

    private async Task NextAsync(bool manual)
    {
        if (_queue.Count == 0)
        {
            return;
        }

        if (Shuffle && _queue.Count > 1)
        {
            var next = _index;
            while (next == _index)
            {
                next = _random.Next(_queue.Count);
            }

            _index = next;
        }
        else
        {
            _index++;
            if (_index >= _queue.Count)
            {
                if (await ExtendQueueWithTrackMixAsync().ConfigureAwait(true))
                {
                    return;
                }

                _index = 0;
            }
        }

        await PlayCurrentAsync();
    }

    private async Task StartTrackMixAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            var session = _playbackSession;
            var mix = await _owner.GetTrackMixAsync(track).ConfigureAwait(true);
            if (session != _playbackSession
                || Current is null
                || !string.Equals(Current.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var queue = new List<VkAudioTrack> { track };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { track.Key };
            foreach (var item in mix)
            {
                if (seen.Add(item.Key))
                {
                    queue.Add(item);
                }
            }

            if (queue.Count > 1)
            {
                PlayQueue(queue, track);
            }
            else
            {
                StatusText = "Не удалось построить волну по треку.";
            }
        }
        catch (Exception ex)
        {
            StatusText = "Волна по треку: " + ex.Message;
        }
    }

    private async Task<bool> ExtendQueueWithTrackMixAsync()
    {
        if (Current is null)
        {
            return false;
        }

        try
        {
            var session = _playbackSession;
            var current = Current;
            var mix = await _owner.GetTrackMixAsync(current).ConfigureAwait(true);
            if (session != _playbackSession
                || Current is null
                || !ReferenceEquals(Current, current))
            {
                return false;
            }

            var existing = new HashSet<string>(
                _queue.Select(track => track.Key),
                StringComparer.OrdinalIgnoreCase);
            var added = mix
                .Where(track => existing.Add(track.Key))
                .ToList();
            if (added.Count == 0)
            {
                return false;
            }

            var nextIndex = _queue.Count;
            _queue = _queue.Concat(added).ToList();
            _index = nextIndex;
            await PlayCurrentAsync().ConfigureAwait(true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task PreviousAsync()
    {
        if (_queue.Count == 0)
        {
            return;
        }

        var restart = string.Equals(_backButtonMode, "restart", StringComparison.OrdinalIgnoreCase)
                      || (string.Equals(_backButtonMode, "smart", StringComparison.OrdinalIgnoreCase)
                          && PositionSeconds >= _backButtonThreshold);
        if (restart)
        {
            SeekTo(0);
            return;
        }

        _index--;
        if (_index < 0)
        {
            _index = _queue.Count - 1;
        }

        await PlayCurrentAsync();
    }

    private async Task ToggleFavoriteAsync()
    {
        if (Current is null)
        {
            return;
        }

        if (IsFavorite)
        {
            await _owner.RemoveTrackFromFavoritesAsync(Current);
        }
        else
        {
            await _owner.AddTrackToFavoritesAsync(Current);
        }

        NotifyFavoritesChanged();
    }

    public void SyncCurrentFlags(IEnumerable<VkAudioTrack> tracks)
    {
        var key = Current?.Key;
        foreach (var track in tracks)
        {
            track.IsCurrent = key is not null
                              && string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase);
        }
    }

    public async Task AddToPlaylistAsync(VkPlaylist playlist)
    {
        if (Current is null)
        {
            return;
        }

        await _owner.AddTrackToPlaylistAsync(playlist, Current);
    }

    public void NotifyFavoritesChanged()
    {
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteGlyph));
        OnPropertyChanged(nameof(FavoriteHint));
    }

    private void CycleSpeed()
    {
        var options = new[] { 0.85, 1.0, 1.25 };
        var index = Array.IndexOf(options, Speed);
        Speed = options[(index + 1) % options.Length];
    }

    private void ApplySpeed()
    {
        if (_speedSwitchInProgress)
        {
            return;
        }

        if (_usingPitch)
        {
            _pitch.Speed = (float)Speed;
            return;
        }

        try
        {
            _player.SpeedRatio = 1.0;
        }
        catch (Exception)
        {
            // РќРµРєРѕС‚РѕСЂС‹Рµ С„РѕСЂРјР°С‚С‹/РєРѕРґРµРєРё РЅРµ РїРѕРґРґРµСЂР¶РёРІР°СЋС‚ РёР·РјРµРЅРµРЅРёРµ СЃРєРѕСЂРѕСЃС‚Рё.
        }

        if (Math.Abs(Speed - 1.0) > 0.001 && _hasSource && Current is not null)
        {
            _ = SwitchToPitchAsync(Speed);
        }
    }

    private async Task SwitchToPitchAsync(double targetSpeed)
    {
        if (_speedSwitchInProgress || Current is null)
        {
            return;
        }

        _speedSwitchInProgress = true;
        var generation = _playGeneration;
        var track = Current;
        var wasPlaying = IsPlaying;
        var position = _usingPitch ? _pitch.PositionSeconds : _player.Position.TotalSeconds;
        try
        {
            var cached = VkMusicService.GetCachedPlaybackFile(track);
            if (cached is null)
            {
                if (!_usingPitch)
                {
                    _player.Pause();
                }

                IsPlaying = false;
                IsLoading = true;
                LoadProgress = 0;
                var progress = new Progress<double>(percent =>
                {
                    if (generation == _playGeneration)
                    {
                        LoadProgress = percent;
                    }
                });
                cached = await _owner
                    .GetPlaybackFileAsync(track, progress, _playCts?.Token ?? CancellationToken.None)
                    .ConfigureAwait(true);
            }

            if (generation != _playGeneration)
            {
                return;
            }

            if (position > 0.5)
            {
                StartPitchPlayback(cached, position, Speed, wasPlaying);
            }
            else
            {
                StartPitchPlayback(cached, 0, Speed, wasPlaying);
            }
        }
        catch (OperationCanceledException)
        {
            // РџРµСЂРµРєР»СЋС‡РёР»РёСЃСЊ РЅР° РґСЂСѓРіРѕР№ С‚СЂРµРє.
        }
        catch (Exception ex)
        {
            if (generation == _playGeneration)
            {
                StatusText = "Не удалось изменить скорость: " + ex.Message;
                Speed = 1.0;
                if (!_usingPitch && _hasSource)
                {
                    try
                    {
                        _player.Position = TimeSpan.FromSeconds(Math.Max(0, position));
                        _player.Play();
                        IsPlaying = true;
                        if (_spectrumConsumers > 0)
                        {
                            StartSpectrum();
                        }
                    }
                    catch (Exception)
                    {
                        // РћСЃС‚Р°РІР»СЏРµРј РєР°Рє РµСЃС‚СЊ.
                    }
                }
            }
        }
        finally
        {
            if (generation == _playGeneration)
            {
                _speedSwitchInProgress = false;
                IsLoading = false;
                LoadProgress = 0;
            }
        }
    }

    private void StartPitchPlayback(string path, double position, double speed, bool play = true)
    {
        try
        {
            StopCrossfade();
            _usingPitch = true;
            _player.Stop();
            _player.Close();
            _hasSource = false;

            _pitch.Speed = (float)speed;
            _pitch.Volume = Volume / 100.0;
            ApplyPitchSettings();
            _pitch.Load(path);
            _pitchGeneration = _pitch.Generation;
            _hasSource = true;

            var duration = _pitch.DurationSeconds;
            if (duration > 0)
            {
                DurationSeconds = duration;
            }

            if (position > 0.5)
            {
                _pitch.Seek(position);
            }

            var shouldPlay = play && !_pauseAfterRestart;
            if (shouldPlay)
            {
                _pitch.Play();
            }

            _owner.SyncMixerVolume();
            IsPlaying = shouldPlay;
            IsLoading = false;
            LoadProgress = 0;
            StatusText = string.Empty;
            if (shouldPlay && _spectrumConsumers > 0)
            {
                StartSpectrum();
            }

            UpdatePitchPosition();
            ApplyPendingResume(clear: true);
            _ = PrefetchNextAsync();

            if (!shouldPlay)
            {
                _pitch.Pause();
                IsPlaying = false;
                _spectrum.Stop();
            }
        }
        catch (Exception ex)
        {
            try
            {
                _pitch.Stop();
            }
            catch (Exception)
            {
                // Р”РІРёР¶РѕРє РјРѕРі РЅРµ СѓСЃРїРµС‚СЊ Р·Р°РіСЂСѓР·РёС‚СЊСЃСЏ.
            }

            _usingPitch = false;
            _hasSource = false;
            _spectrum.Stop();
            StatusText = "Ошибка воспроизведения: " + ex.Message;
            IsPlaying = false;
        }
    }

    private void BeginVolumeFade()
    {
        StopCrossfade();
        _volumeFadeStarted = DateTime.UtcNow;
        _player.Volume = 0;
        _volumeFadeTimer.Stop();
        _volumeFadeTimer.Start();
    }

    private void StepVolumeFade()
    {
        var elapsed = (DateTime.UtcNow - _volumeFadeStarted).TotalMilliseconds;
        var progress = Math.Clamp(elapsed / 280.0, 0, 1);
        _player.Volume = (Volume / 100.0) * progress;
        if (progress >= 1)
        {
            _volumeFadeTimer.Stop();
            // Рљ СЌС‚РѕРјСѓ РјРѕРјРµРЅС‚Сѓ Р°СѓРґРёРѕСЃРµСЃСЃРёСЏ РЅРѕРІРѕРіРѕ С‚СЂРµРєР° СѓР¶Рµ СЃРѕР·РґР°РЅР° вЂ”
            // РїСЂРёРјРµРЅСЏРµРј СЃРѕС…СЂР°РЅС‘РЅРЅСѓСЋ РіСЂРѕРјРєРѕСЃС‚СЊ РјРёРєС€РµСЂР° РµС‰С‘ СЂР°Р·.
            _owner.SyncMixerVolume();
        }
    }

    private void StopVolumeFade()
    {
        StopCrossfade();
        _volumeFadeTimer.Stop();
        _player.Volume = Volume / 100.0;
        _pitch.Volume = Volume / 100.0;
    }

    private void MaybeStartCrossfade(double position)
    {
        if (_crossfadeSeconds <= 0
            || _crossfadeActive
            || !IsPlaying
            || _volumeFadeTimer.IsEnabled)
        {
            return;
        }

        var duration = DurationSeconds;
        if (duration <= 0)
        {
            return;
        }

        var remaining = duration - position;
        if (remaining <= 0.15 || remaining > _crossfadeSeconds)
        {
            return;
        }

        _crossfadeActive = true;
        var total = Math.Max(0.1, remaining);
        var start = DateTime.UtcNow;
        var baseVolume = Volume / 100.0;
        _crossfadeTimer?.Stop();
        _crossfadeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        _crossfadeTimer.Tick += (_, _) =>
        {
            if (!_crossfadeActive)
            {
                _crossfadeTimer?.Stop();
                return;
            }

            var progress = Math.Clamp(
                (DateTime.UtcNow - start).TotalSeconds / total,
                0,
                1);
            var target = baseVolume * (1 - progress);
            _player.Volume = target;
            _pitch.Volume = target;
            if (progress >= 1)
            {
                StopCrossfade();
            }
        };
        _crossfadeTimer.Start();
    }

    private void StopCrossfade()
    {
        _crossfadeActive = false;
        _crossfadeTimer?.Stop();
        _crossfadeTimer = null;
    }

    private void SilenceCurrent()
    {
        _suppressMediaEnded = true;
        _volumeFadeTimer.Stop();
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch (Exception)
        {
            // РџР»РµРµСЂ РјРѕРі Р±С‹С‚СЊ СѓР¶Рµ Р·Р°РєСЂС‹С‚.
        }

        _hasSource = false;
    }

    private void StopPitchEngine()
    {
        if (!_usingPitch)
        {
            return;
        }

        _usingPitch = false;
        try
        {
            _pitch.Stop();
            _pitch.ReleasePlayback();
        }
        catch (Exception)
        {
            // РќРµ РєСЂРёС‚РёС‡РЅРѕ.
        }
    }

    private void OnPitchEnded(int generation)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_usingPitch || generation != _pitchGeneration)
            {
                return;
            }

            if (Repeat)
            {
                StopCrossfade();
                _pitch.Volume = Volume / 100.0;
                _pitch.Seek(0);
                _pitch.Play();
                IsPlaying = true;
                return;
            }

            _ = NextAsync(false);
        }));
    }

    public void StopAndClose()
    {
        Stop();
        _owner.ClearPlaybackState();
    }

    public void Stop()
    {
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = null;
        _playGeneration++;
        _playbackSession++;
        _isSeeking = false;
        _speedSwitchInProgress = false;
        _usingRemote = false;
        _remoteFallbackKey = null;
        _currentLocalFile = null;
        _retriedLocalKey = null;
        StopCrossfade();
        _volumeFadeTimer.Stop();
        _audioSettingsTimer?.Stop();
        _audioSettingsDirty = false;
        _pauseAfterRestart = false;
        _pendingResumeSeconds = 0;
        _pendingResumeKey = null;
        _prefetchKey = null;
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = null;
        _player.Volume = Volume / 100.0;
        StopPitchEngine();
        SilenceCurrent();
        _spectrum.Stop();
        _pendingBands = null;
        SpectrumBands = Array.Empty<float>();
        BassLevel = 0;
        MidLevel = 0;
        HighLevel = 0;
        Current = null;
        _queue = Array.Empty<VkAudioTrack>();
        _index = -1;
        Queue.Clear();
        OnPropertyChanged(nameof(HasQueue));
        IsPlaying = false;
        IsLoading = false;
        LoadProgress = 0;
        StatusText = string.Empty;
        PositionSeconds = 0;
        DurationSeconds = 0;
    }

    public void SeekTo(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return;
        }

        StopCrossfade();
        if (!_volumeFadeTimer.IsEnabled)
        {
            _player.Volume = Volume / 100.0;
            _pitch.Volume = Volume / 100.0;
        }

        // MediaPlayer.Position takes a moment to settle. Hold the old timer
        // Hold the seek value briefly so the slider does not jump back while seeking.
        _seekHoldUntil = Environment.TickCount64 + 700;
        PositionSeconds = seconds;

        // Р”Р°Р¶Рµ РµСЃР»Рё РѕС‚РѕР±СЂР°Р¶Р°РµРјР°СЏ РїРѕР·РёС†РёСЏ РЅРµ РёР·РјРµРЅРёР»Р°СЃСЊ (РЅР°РїСЂРёРјРµСЂ, РїРѕРІС‚РѕСЂРЅРѕРµ
        // РѕС‚РєСЂС‹С‚РёРµ С‚РѕРіРѕ Р¶Рµ С‚СЂРµРєР°), С„РёР·РёС‡РµСЃРєРё РїРµСЂРµРјР°С‚С‹РІР°РµРј РїР»РµРµСЂ.
        if (_usingPitch)
        {
            _pitch.Seek(seconds);
        }
        else if (_hasSource)
        {
            _player.Position = TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        // РћР±РЅРѕРІР»СЏРµРј РєР°СЂР°РѕРєРµ СЃСЂР°Р·Сѓ, РґР°Р¶Рµ РµСЃР»Рё РІРѕСЃРїСЂРѕРёР·РІРµРґРµРЅРёРµ РЅР° РїР°СѓР·Рµ.
        UpdateLyricsHighlight(seconds);
    }

    public void BeginSeek() => _isSeeking = true;

    public void EndSeek()
    {
        _isSeeking = false;
        // MediaPlayer.Position РѕР±РЅРѕРІР»СЏРµС‚СЃСЏ РЅРµ РјРіРЅРѕРІРµРЅРЅРѕ вЂ” РЅРµ РґР°С‘Рј С‚Р°Р№РјРµСЂСѓ
        // РѕС‚РєР°С‚РёС‚СЊ РїРѕР»Р·СѓРЅРѕРє РЅР°Р·Р°Рґ СЃСЂР°Р·Сѓ РїРѕСЃР»Рµ РѕС‚РїСѓСЃРєР°РЅРёСЏ.
        _seekHoldUntil = Environment.TickCount64 + 450;
    }

    private void UpdatePosition()
    {
        // РЎС‚СЂР°С…РѕРІРєР° РѕС‚ РїРѕС‚РµСЂСЏРЅРЅРѕРіРѕ MouseUp/ LostMouseCapture: РёРЅР°С‡Рµ РїСЂРѕРіСЂРµСЃСЃ
        // РјРѕРі В«Р·Р°РІРёСЃРЅСѓС‚СЊВ» РЅР°РІСЃРµРіРґР° РїРѕСЃР»Рµ РїРµСЂРµС‚Р°СЃРєРёРІР°РЅРёСЏ РїРѕР»Р·СѓРЅРєР°.
        if (_isSeeking && Mouse.LeftButton == MouseButtonState.Released)
        {
            _isSeeking = false;
        }

        if (Environment.TickCount64 < _seekHoldUntil)
        {
            return;
        }

        if (_usingPitch)
        {
            if (!_isSeeking && _hasSource)
            {
                UpdatePitchPosition();
            }

            return;
        }

        if (_player.NaturalDuration.HasTimeSpan)
        {
            UpdateDuration();
        }

        if (_isSeeking || !_hasSource)
        {
            return;
        }

        var position = _player.Position.TotalSeconds;
        _updatingPosition = true;
        PositionSeconds = position;
        _updatingPosition = false;
        UpdateLyricsHighlight(position);
        MaybeStartCrossfade(position);
        PrefetchNearEnd(position);
    }

    private void UpdatePitchPosition()
    {
        var duration = _pitch.DurationSeconds;
        if (duration > 0)
        {
            DurationSeconds = duration;
        }

        _updatingPosition = true;
        PositionSeconds = _pitch.PositionSeconds;
        _updatingPosition = false;
        UpdateLyricsHighlight(PositionSeconds);
        MaybeStartCrossfade(PositionSeconds);
        PrefetchNearEnd(PositionSeconds);
    }

    private void UpdateDuration()
    {
        if (_player.NaturalDuration.HasTimeSpan)
        {
            DurationSeconds = _player.NaturalDuration.TimeSpan.TotalSeconds;
        }
    }

    private static string FormatTime(double seconds)
    {
        if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return "0:00";
        }

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");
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

