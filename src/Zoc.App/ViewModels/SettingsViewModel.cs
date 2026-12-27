using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class OptionRow : ObservableObject
{
    private bool _isSelected;
    private bool _isVisible = true;

    public OptionRow(string key, string label)
    {
        Key = key;
        Label = label;
    }

    public string Key { get; }
    public string Label { get; }

    public Brush PreviewBrush => ThemeService.AccentPreviewBrush(Key);

    public string DisplayLabel =>
        Key == "crimson" && ThemeService.Current == "mimose" ? "Тёплый" : Label;

    public void RefreshPreview()
    {
        OnPropertyChanged(nameof(PreviewBrush));
        OnPropertyChanged(nameof(DisplayLabel));
    }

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

public sealed class FontOption
{
    public FontOption(string name, string display)
    {
        Name = name;
        Display = display;
    }

    public string Name { get; }
    public string Display { get; }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly Action _onChanged;
    private readonly Action? _onHotkeysChanged;
    private readonly DiscordRpcService? _discordRpc;
    private readonly MusicBackgroundViewModel? _trackBackground;
    private readonly MusicViewModel? _music;

    private Color _backgroundAccentColor = Color.FromRgb(0xCD, 0xB9, 0xFF);
    private Color _backgroundSecondaryColor = Color.FromRgb(0x7A, 0x8C, 0xFF);
    private Color _backgroundTertiaryColor = Color.FromRgb(0xFF, 0x8F, 0xB3);
    private Color _backgroundBaseColor = Color.FromRgb(0x0F, 0x0F, 0x12);
    private Brush _backgroundThemeAccentBrush = Brushes.OrangeRed;
    private Brush _backgroundTrackAccentBrush = Brushes.OrangeRed;
    private string _backgroundError = string.Empty;

    private string _zapretDir;
    private bool _minimizeToTray;
    private bool _compactMode;
    private bool _reduceAnimations;
    private bool _autostartEnabled;
    private bool _autostartMinimized;
    private string _autostartCommand = string.Empty;
    private string _zapretVersion = "неизвестна";
    private string _remoteVersion = "не проверялась";
    private ZapretReleaseOption? _selectedZapretRelease;
    private bool _releasesLoading;
    private string _releasesStatus = "Загрузка списка версий…";
    private string _profileStatus = string.Empty;
    private bool _isInstalling;
    private bool _hotkeysEnabled;
    private string _hotkeyWarp;
    private string _hotkeyMaximize;
    private string _hotkeyMusicPlayPause;
    private string _hotkeyMusicNext;
    private string _hotkeyMusicPrevious;
    private string _hotkeyMusicOverlay;
    private string _volumeWheelButton;
    private readonly DispatcherTimer _customApplyTimer;
    private readonly DispatcherTimer _livePreviewTimer;
    private bool _pendingTransparencyApply;
    private bool _pendingSettingsSave;
    private ThemePreview _preview;
    private bool _fontsLoaded;
    private string _fontListTheme = string.Empty;
    private readonly List<string> _systemFontNames = new();

    public SettingsViewModel(
        AppSettings settings,
        Journal journal,
        Action onChanged,
        Action? onHotkeysChanged = null,
        DiscordRpcService? discordRpc = null,
        MusicBackgroundViewModel? trackBackground = null,
        MusicViewModel? music = null)
    {
        _settings = settings;
        _journal = journal;
        _onChanged = onChanged;
        _onHotkeysChanged = onHotkeysChanged;
        _discordRpc = discordRpc;
        _trackBackground = trackBackground;
        _music = music;
        if (_music is not null)
        {
            _music.TrackCoversChanged += NotifyGlobalTrackCoverChanged;
        }
        if (_discordRpc is not null)
        {
            _discordRpc.StatusChanged += OnDiscordRpcStatusChanged;
        }

        ReconnectDiscordRpcCommand = new RelayCommand(() =>
        {
            _discordRpc?.RefreshConfiguration();
            OnPropertyChanged(nameof(DiscordRpcStatus));
        });

        ThemeOptions = new ObservableCollection<OptionRow>
        {
            new("sweetch", "Rose"),
            new("light", "Светлая"),
            new("cream", "Cream"),
            new("creamdark", "Cream Dark"),
            new("dark", "Тёмная"),
            new("mimose", "Contrast"),
            new("custom", "Своя тема"),
        };

        AccentOptions = new ObservableCollection<OptionRow>
        {
            new("crimson", "Багровый"),
            new("violet", "Фиолетовый"),
            new("blue", "Синий"),
            new("green", "Зелёный"),
            new("rose", "Розовый"),
            new("orange", "Оранжевый"),
        };

        ScaleOptions = new ObservableCollection<OptionRow>
        {
            new("75", "75%"),
            new("90", "90%"),
            new("100", "100%"),
            new("110", "110%"),
            new("125", "125%"),
        };

        VolumeWheelButtonOptions = new ObservableCollection<OptionRow>
        {
            new("XButton1", "Боковая 1 (назад)"),
            new("XButton2", "Боковая 2 (вперёд)"),
            new("Middle", "Средняя (нажатие колеса)"),
            new("None", "Отключено"),
        };

        FontOptions = new ObservableCollection<FontOption>
        {
            new(string.Empty, "По умолчанию"),
        };

        _preview = ThemeService.Preview(settings);
        _customApplyTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(260),
        };
        _customApplyTimer.Tick += (_, _) =>
        {
            _customApplyTimer.Stop();
            ApplyCustomTheme();
        };

        // Слайдеры прозрачности/затемнения двигаются шагами по 5%:
        // применяем и сохраняем один раз после остановки, а не на каждый шаг.
        _livePreviewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        _livePreviewTimer.Tick += (_, _) =>
        {
            _livePreviewTimer.Stop();
            if (_pendingSettingsSave)
            {
                _pendingSettingsSave = false;
                Save();
            }

            if (_pendingTransparencyApply)
            {
                _pendingTransparencyApply = false;
                _onChanged();
            }
        };

        _zapretDir = settings.ZapretDir;
        _minimizeToTray = settings.MinimizeToTray;
        _compactMode = settings.CompactMode;
        _reduceAnimations = settings.ReduceAnimations;
        _autostartEnabled = AutostartService.IsEnabled;
        _autostartMinimized = _autostartEnabled ? AutostartService.IsMinimized : settings.AutostartMinimized;
        _autostartCommand = AutostartService.GetValue();
        _zapretVersion = new ZapretService(settings.ZapretDir).GetVersion();
        _hotkeysEnabled = settings.HotkeysEnabled;
        _hotkeyWarp = settings.HotkeyWarp;
        _hotkeyMaximize = settings.HotkeyMaximize;
        _hotkeyMusicPlayPause = settings.HotkeyMusicPlayPause;
        _hotkeyMusicNext = settings.HotkeyMusicNext;
        _hotkeyMusicPrevious = settings.HotkeyMusicPrevious;
        _hotkeyMusicOverlay = settings.HotkeyMusicOverlay;
        _volumeWheelButton = settings.VolumeWheelButton;
        ZapretReleases = new ObservableCollection<ZapretReleaseOption>();

        SetThemeCommand = new RelayCommand(parameter => SetTheme(parameter as string ?? "sweetch"));
        SetAccentCommand = new RelayCommand(parameter => SetAccent(parameter as string ?? "crimson"));
        SetScaleCommand = new RelayCommand(parameter => SetScale(parameter as string ?? "100"));
        BrowseZapretCommand = new RelayCommand(BrowseZapret);
        ApplyZapretCommand = new RelayCommand(ApplyZapret);
        OpenDataCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.DataDir));
        OpenLogsCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.LogsDir));
        OpenResultsCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.ResultsDir));
        CollectDiagnosticsCommand = new AsyncRelayCommand(CollectDiagnosticsAsync, onError: ReportError);
        ExportProfileCommand = new RelayCommand(ExportProfile);
        ImportProfileCommand = new RelayCommand(ImportProfile);
        ToggleAutostartCommand = new RelayCommand(ToggleAutostart);
        InstallSelectedZapretCommand = new AsyncRelayCommand(InstallSelectedZapretAsync, onError: ReportError);
        RefreshZapretReleasesCommand = new AsyncRelayCommand(LoadZapretReleasesAsync, onError: ReportError);
        UpdateIpsetCommand = new AsyncRelayCommand(UpdateIpsetAsync, onError: ReportError);
        CheckZapretVersionCommand = new AsyncRelayCommand(CheckZapretVersionAsync, onError: ReportError);
        SetCustomBaseCommand = new RelayCommand(parameter => SetCustomBase(parameter as string ?? "dark"));
        ResetCustomThemeCommand = new RelayCommand(ResetCustomTheme);
        SelectBackgroundCommand = new RelayCommand(parameter => SelectBackground(parameter as string));
        SetBackgroundColorSourceCommand = new RelayCommand(parameter => SetBackgroundColorSource(parameter as string));
        SelectCustomBackgroundCommand = new RelayCommand(parameter =>
        {
            if (parameter is BackgroundCustomOption item)
            {
                SelectCustomBackground(item);
            }
        });
        RemoveCustomBackgroundCommand = new RelayCommand(parameter =>
        {
            if (parameter is BackgroundCustomOption item)
            {
                RemoveCustomBackground(item);
            }
        });
        SetGlobalTrackCoverScopeCommand = new RelayCommand(parameter =>
            SetGlobalTrackCoverScope(parameter as string));

        NormalizeCreamAccent();
        UpdateOptions();
        BuildBackgroundOptions();
        ThemeService.ThemeChanged += OnThemeChangedForBackground;
        if (_trackBackground is not null)
        {
            _trackBackground.PropertyChanged += TrackBackground_PropertyChanged;
        }

        UpdateBackgroundPalette();
    }

    private bool _releasesRequested;

    /// <summary>Релизы zapret грузим только при первом открытии «Настроек».</summary>
    public void EnsureReleasesLoaded()
    {
        if (_releasesRequested)
        {
            return;
        }

        _releasesRequested = true;
        _ = LoadZapretReleasesAsync();
    }

    public ObservableCollection<OptionRow> ThemeOptions { get; }
    public ObservableCollection<OptionRow> AccentOptions { get; }
    public ObservableCollection<OptionRow> ScaleOptions { get; }
    public ObservableCollection<OptionRow> VolumeWheelButtonOptions { get; }
    public ObservableCollection<FontOption> FontOptions { get; }
    public ObservableCollection<ZapretReleaseOption> ZapretReleases { get; }

    public ZapretReleaseOption? SelectedZapretRelease
    {
        get => _selectedZapretRelease;
        set
        {
            if (Set(ref _selectedZapretRelease, value))
            {
                OnPropertyChanged(nameof(CanInstallSelectedZapret));
            }
        }
    }

    public bool IsReleasesLoading
    {
        get => _releasesLoading;
        private set
        {
            if (Set(ref _releasesLoading, value))
            {
                OnPropertyChanged(nameof(CanInstallSelectedZapret));
                OnPropertyChanged(nameof(CanRefreshReleases));
            }
        }
    }

    public string ReleasesStatus
    {
        get => _releasesStatus;
        private set => Set(ref _releasesStatus, value);
    }

    public bool CanInstallSelectedZapret =>
        !IsInstalling && !IsReleasesLoading && SelectedZapretRelease is not null;

    public bool CanRefreshReleases => !IsReleasesLoading;

    public bool IsAccentAvailable =>
        ThemeService.Resolve(_settings.Theme) != "custom";

    public bool IsCustomTheme => ThemeService.Resolve(_settings.Theme) == "custom";
    public bool IsCustomDark => !string.Equals(_settings.CustomBase, "light", StringComparison.OrdinalIgnoreCase);
    public bool IsCustomLight => !IsCustomDark;

    public string CustomBackground
    {
        get => _settings.CustomBackground;
        set
        {
            var normalized = NormalizeHex(value, _settings.CustomBackground);
            if (string.Equals(normalized, _settings.CustomBackground, StringComparison.OrdinalIgnoreCase))
            {
                OnPropertyChanged();
                return;
            }

            _settings.CustomBackground = normalized;
            OnPropertyChanged();
            RefreshPreview();
            QueueCustomApply();
        }
    }

    public string CustomSurface
    {
        get => _settings.CustomSurface;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            var normalized = string.IsNullOrEmpty(trimmed)
                ? string.Empty
                : NormalizeHex(trimmed, _settings.CustomSurface);
            if (string.Equals(normalized, _settings.CustomSurface, StringComparison.OrdinalIgnoreCase))
            {
                OnPropertyChanged();
                return;
            }

            _settings.CustomSurface = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCustomSurface));
            RefreshPreview();
            QueueCustomApply();
        }
    }

    public bool HasCustomSurface => !string.IsNullOrWhiteSpace(_settings.CustomSurface);

    public string CustomAccentColor
    {
        get => _settings.CustomAccentColor;
        set
        {
            var normalized = NormalizeHex(value, _settings.CustomAccentColor);
            if (string.Equals(normalized, _settings.CustomAccentColor, StringComparison.OrdinalIgnoreCase))
            {
                OnPropertyChanged();
                return;
            }

            _settings.CustomAccentColor = normalized;
            OnPropertyChanged();
            RefreshPreview();
            QueueCustomApply();
        }
    }

    public double CustomTextScale
    {
        get => Math.Clamp(_settings.CustomTextScale, 75, 150);
        set
        {
            var normalized = Math.Clamp((int)Math.Round(value), 75, 150);
            if (normalized == _settings.CustomTextScale)
            {
                return;
            }

            _settings.CustomTextScale = normalized;
            OnPropertyChanged();
            RefreshPreview();
            QueueCustomApply();
        }
    }

    public double CustomRadius
    {
        get => Math.Clamp(_settings.CustomRadius, 0, 24);
        set
        {
            var normalized = Math.Clamp((int)Math.Round(value), 0, 24);
            if (normalized == _settings.CustomRadius)
            {
                return;
            }

            _settings.CustomRadius = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CustomRadiusLabel));
            RefreshPreview();
            QueueCustomApply();
        }
    }

    public string CustomRadiusLabel => $"{Math.Clamp(_settings.CustomRadius, 0, 24)} px";

    public FontOption? SelectedFont
    {
        get
        {
            var theme = ThemeService.Resolve(_settings.Theme);
            var name = ThemeService.GetFontName(_settings, theme);
            if (string.Equals(
                    name,
                    ThemeService.DefaultFontName(theme),
                    StringComparison.OrdinalIgnoreCase))
            {
                return FontOptions.FirstOrDefault(option => string.IsNullOrEmpty(option.Name));
            }

            return FontOptions.FirstOrDefault(option =>
                       string.Equals(option.Name, name, StringComparison.OrdinalIgnoreCase))
                   ?? FontOptions.FirstOrDefault();
        }
        set
        {
            if (value is null)
            {
                return;
            }

            var theme = ThemeService.Resolve(_settings.Theme);
            if (string.IsNullOrWhiteSpace(value.Name))
            {
                _settings.ThemeFonts.Remove(theme);
                if (theme == "custom")
                {
                    _settings.CustomFont = string.Empty;
                }
            }
            else
            {
                _settings.ThemeFonts[theme] = value.Name;
                if (theme == "custom")
                {
                    _settings.CustomFont = value.Name;
                }
            }

            OnPropertyChanged();
            RefreshPreview();
            Save();
            _onChanged();
        }
    }

    /// <summary>Размер шрифта текущей темы в процентах (шаг 5%).</summary>
    public double FontScale
    {
        get => ThemeService.GetFontScale(_settings, ThemeService.Resolve(_settings.Theme));
        set
        {
            var theme = ThemeService.Resolve(_settings.Theme);
            var current = ThemeService.GetFontScale(_settings, theme);
            var scale = Math.Clamp((int)Math.Round(value / 5.0, MidpointRounding.AwayFromZero) * 5, 75, 150);
            if (scale == current)
            {
                return;
            }

            _settings.ThemeFontSizes[theme] = scale;
            if (theme == "custom")
            {
                _settings.CustomTextScale = scale;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(FontScaleLabel));
            RefreshPreview();
            Save();
            _onChanged();
        }
    }

    public string FontScaleLabel =>
        $"{ThemeService.GetFontScale(_settings, ThemeService.Resolve(_settings.Theme))}%";

    public Brush PreviewBackground => _preview.Background;
    public Brush PreviewSurface => _preview.Surface;
    public Brush PreviewBorder => _preview.Border;
    public Brush PreviewText => _preview.Text;
    public Brush PreviewMuted => _preview.Muted;
    public Brush PreviewAccent => _preview.Accent;
    public Brush PreviewOnAccent => _preview.OnAccent;
    public Brush PreviewAccentSoft => _preview.AccentSoft;
    public Brush PreviewInput => _preview.Input;
    public Brush PreviewInputBorder => _preview.InputBorder;
    public FontFamily PreviewFont => _preview.Font;
    public double PreviewTitleSize => 18 * _preview.Scale;
    public double PreviewTextSize => 12.5 * _preview.Scale;
    public double PreviewSmallSize => 10.5 * _preview.Scale;
    public CornerRadius PreviewRadius => _preview.Radius;
    public CornerRadius PreviewSmallRadius => _preview.SmallRadius;

    public string ZapretDir
    {
        get => _zapretDir;
        set => Set(ref _zapretDir, value);
    }

    public string DataDir => AppPaths.DataDir;
    public string LogsDir => AppPaths.LogsDir;
    public string ResultsDir => AppPaths.ResultsDir;
    public string VersionText => $"ZOC {AppUpdateService.CurrentVersionText}";

    public string ZapretVersion
    {
        get => _zapretVersion;
        private set
        {
            if (Set(ref _zapretVersion, value))
            {
                OnPropertyChanged(nameof(InstallButtonText));
            }
        }
    }

    /// <summary>Обновляет путь и версию, если папку zapret сменили из раздела Zapret.</summary>
    public void RefreshZapretLocation()
    {
        ZapretDir = _settings.ZapretDir;
        ZapretVersion = new ZapretService(_settings.ZapretDir).GetVersion();
        RefreshInstalledMarker();
    }

    public string RemoteVersion
    {
        get => _remoteVersion;
        private set => Set(ref _remoteVersion, value);
    }

    public bool IsInstalling
    {
        get => _isInstalling;
        private set
        {
            if (Set(ref _isInstalling, value))
            {
                OnPropertyChanged(nameof(InstallButtonText));
                OnPropertyChanged(nameof(CanInstallSelectedZapret));
            }
        }
    }

    public string InstallButtonText => IsInstalling ? "Установка…" : "Установить";

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set
        {
            if (Set(ref _minimizeToTray, value))
            {
                _settings.MinimizeToTray = value;
                Save();
            }
        }
    }

    public bool CompactMode
    {
        get => _compactMode;
        set
        {
            if (Set(ref _compactMode, value))
            {
                _settings.CompactMode = value;
                Save();
                _journal.Accent(value
                    ? "Компактный режим включён."
                    : "Обычный режим включён.");
                _onChanged();
            }
        }
    }

    public bool ReduceAnimations
    {
        get => _reduceAnimations;
        set
        {
            if (Set(ref _reduceAnimations, value))
            {
                _settings.ReduceAnimations = value;
                UiAnimationSettings.Apply(value);
                Save();
                _journal.Accent(value
                    ? "Уменьшенные анимации включены."
                    : "Анимации включены.");
                _onChanged();
            }
        }
    }

    public bool AutostartEnabled
    {
        get => _autostartEnabled;
        private set => Set(ref _autostartEnabled, value);
    }

    public bool AutostartMinimized
    {
        get => _autostartMinimized;
        set
        {
            if (Set(ref _autostartMinimized, value))
            {
                _settings.AutostartMinimized = value;
                Save();
                if (AutostartEnabled)
                {
                    TrySetAutostart(true);
                }
            }
        }
    }

    public string AutostartCommand
    {
        get => _autostartCommand;
        private set => Set(ref _autostartCommand, value);
    }

    public bool HotkeysEnabled
    {
        get => _hotkeysEnabled;
        set
        {
            if (Set(ref _hotkeysEnabled, value))
            {
                _settings.HotkeysEnabled = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent(value
                    ? "Горячие клавиши включены."
                    : "Горячие клавиши выключены.");
            }
        }
    }

    public string HotkeyWarp
    {
        get => _hotkeyWarp;
        set
        {
            if (Set(ref _hotkeyWarp, value))
            {
                _settings.HotkeyWarp = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Горячая клавиша WARP: " + value);
            }
        }
    }

    public string HotkeyMaximize
    {
        get => _hotkeyMaximize;
        set
        {
            if (Set(ref _hotkeyMaximize, value))
            {
                _settings.HotkeyMaximize = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Горячая клавиша открытия ZOC: " + value);
            }
        }
    }

    public bool DiscordRpcEnabled
    {
        get => _settings.DiscordRpcEnabled;
        set
        {
            if (_settings.DiscordRpcEnabled == value)
            {
                return;
            }

            _settings.DiscordRpcEnabled = value;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
            _journal.Accent(value
                ? "Discord Rich Presence включён."
                : "Discord Rich Presence выключен.");
        }
    }

    public string DiscordRpcAppId
    {
        get => _settings.DiscordRpcAppId;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (string.Equals(_settings.DiscordRpcAppId, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _settings.DiscordRpcAppId = normalized;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
        }
    }

    public bool DiscordRpcShowTitle
    {
        get => _settings.DiscordRpcShowTitle;
        set
        {
            if (_settings.DiscordRpcShowTitle == value)
            {
                return;
            }

            _settings.DiscordRpcShowTitle = value;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
        }
    }

    public bool DiscordRpcShowArtist
    {
        get => _settings.DiscordRpcShowArtist;
        set
        {
            if (_settings.DiscordRpcShowArtist == value)
            {
                return;
            }

            _settings.DiscordRpcShowArtist = value;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
        }
    }

    public bool DiscordRpcShowSource
    {
        get => _settings.DiscordRpcShowSource;
        set
        {
            if (_settings.DiscordRpcShowSource == value)
            {
                return;
            }

            _settings.DiscordRpcShowSource = value;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
        }
    }

    public bool DiscordRpcShowTime
    {
        get => _settings.DiscordRpcShowTime;
        set
        {
            if (_settings.DiscordRpcShowTime == value)
            {
                return;
            }

            _settings.DiscordRpcShowTime = value;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
        }
    }

    public bool DiscordRpcShowCover
    {
        get => _settings.DiscordRpcShowCover;
        set
        {
            if (_settings.DiscordRpcShowCover == value)
            {
                return;
            }

            _settings.DiscordRpcShowCover = value;
            OnPropertyChanged();
            Save();
            _discordRpc?.RefreshConfiguration();
        }
    }

    public string DiscordRpcStatus => _discordRpc?.StatusText ?? "Отключено";
    public ICommand ReconnectDiscordRpcCommand { get; }

    private void OnDiscordRpcStatusChanged()
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(DiscordRpcStatus))));
            return;
        }

        OnPropertyChanged(nameof(DiscordRpcStatus));
    }

    public string HotkeyMusicPlayPause
    {
        get => _hotkeyMusicPlayPause;
        set
        {
            if (Set(ref _hotkeyMusicPlayPause, value))
            {
                _settings.HotkeyMusicPlayPause = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Горячая клавиша паузы/воспроизведения: " + value);
            }
        }
    }

    public string HotkeyMusicNext
    {
        get => _hotkeyMusicNext;
        set
        {
            if (Set(ref _hotkeyMusicNext, value))
            {
                _settings.HotkeyMusicNext = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Горячая клавиша следующего трека: " + value);
            }
        }
    }

    public string HotkeyMusicPrevious
    {
        get => _hotkeyMusicPrevious;
        set
        {
            if (Set(ref _hotkeyMusicPrevious, value))
            {
                _settings.HotkeyMusicPrevious = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Горячая клавиша предыдущего трека: " + value);
            }
        }
    }

    public string HotkeyMusicOverlay
    {
        get => _hotkeyMusicOverlay;
        set
        {
            if (Set(ref _hotkeyMusicOverlay, value))
            {
                _settings.HotkeyMusicOverlay = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Горячая клавиша оверлея: " + value);
            }
        }
    }

    public string VolumeWheelButton
    {
        get => _volumeWheelButton;
        set
        {
            if (Set(ref _volumeWheelButton, value))
            {
                _settings.VolumeWheelButton = value;
                Save();
                _onHotkeysChanged?.Invoke();
                _journal.Accent("Громкость колесом мыши: " + value);
            }
        }
    }

    public ICommand SetThemeCommand { get; }
    public ICommand SetAccentCommand { get; }
    public ICommand SetScaleCommand { get; }
    public ICommand BrowseZapretCommand { get; }
    public ICommand ApplyZapretCommand { get; }
    public ICommand OpenDataCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand OpenResultsCommand { get; }
    public ICommand CollectDiagnosticsCommand { get; }
    public ICommand ExportProfileCommand { get; }
    public ICommand ImportProfileCommand { get; }
    public ICommand ToggleAutostartCommand { get; }
    public ICommand InstallSelectedZapretCommand { get; }
    public ICommand RefreshZapretReleasesCommand { get; }
    public ICommand UpdateIpsetCommand { get; }
    public ICommand CheckZapretVersionCommand { get; }
    public ICommand SetCustomBaseCommand { get; }
    public ICommand ResetCustomThemeCommand { get; }

    private static string NormalizeHex(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var text = value.Trim();
        if (!text.StartsWith('#'))
        {
            text = "#" + text;
        }

        if (text.Length != 7)
        {
            return fallback;
        }

        for (var i = 1; i < text.Length; i++)
        {
            if (!Uri.IsHexDigit(text[i]))
            {
                return fallback;
            }
        }

        return text.ToUpperInvariant();
    }

    private void RefreshPreview()
    {
        _preview = ThemeService.Preview(_settings);
        OnPropertyChanged(nameof(PreviewBackground));
        OnPropertyChanged(nameof(PreviewSurface));
        OnPropertyChanged(nameof(PreviewBorder));
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(PreviewMuted));
        OnPropertyChanged(nameof(PreviewAccent));
        OnPropertyChanged(nameof(PreviewOnAccent));
        OnPropertyChanged(nameof(PreviewAccentSoft));
        OnPropertyChanged(nameof(PreviewInput));
        OnPropertyChanged(nameof(PreviewInputBorder));
        OnPropertyChanged(nameof(PreviewFont));
        OnPropertyChanged(nameof(PreviewTitleSize));
        OnPropertyChanged(nameof(PreviewTextSize));
        OnPropertyChanged(nameof(PreviewSmallSize));
        OnPropertyChanged(nameof(PreviewRadius));
        OnPropertyChanged(nameof(PreviewSmallRadius));
    }

    private void QueueCustomApply()
    {
        _customApplyTimer.Stop();
        _customApplyTimer.Start();
    }

    private void ApplyCustomTheme()
    {
        if (!string.Equals(_settings.Theme, "custom", StringComparison.OrdinalIgnoreCase))
        {
            _customApplyTimer.Stop();
            return;
        }

        var wasCustom = ThemeService.Resolve(_settings.Theme) == "custom";
        _settings.Theme = "custom";
        Save();
        UpdateOptions();
        _onChanged();
        if (!wasCustom)
        {
            _journal.Ok("Своя тема применена.");
        }
    }

    private void SetCustomBase(string value)
    {
        var light = string.Equals(value, "light", StringComparison.OrdinalIgnoreCase);
        _settings.CustomBase = light ? "light" : "dark";
        _settings.CustomBackground = light ? "#F4F6F8" : "#141218";
        _settings.CustomSurface = string.Empty;
        _settings.Theme = "custom";
        OnPropertyChanged(nameof(IsCustomDark));
        OnPropertyChanged(nameof(IsCustomLight));
        OnPropertyChanged(nameof(CustomBackground));
        OnPropertyChanged(nameof(CustomSurface));
        OnPropertyChanged(nameof(HasCustomSurface));
        RefreshPreview();
        ApplyCustomTheme();
    }




    private void ResetCustomTheme()
    {
        _settings.CustomBase = "dark";
        _settings.CustomBackground = "#141218";
        _settings.CustomSurface = string.Empty;
        _settings.CustomAccentColor = "#E0705B";
        _settings.CustomFont = string.Empty;
        _settings.CustomTextScale = 100;
        _settings.ThemeFonts.Remove("custom");
        _settings.ThemeFontSizes.Remove("custom");
        _settings.CustomRadius = 10;
        _settings.Theme = "custom";
        OnPropertyChanged(nameof(CustomBackground));
        OnPropertyChanged(nameof(CustomSurface));
        OnPropertyChanged(nameof(HasCustomSurface));
        OnPropertyChanged(nameof(CustomAccentColor));
        OnPropertyChanged(nameof(CustomTextScale));
        OnPropertyChanged(nameof(CustomRadius));
        OnPropertyChanged(nameof(CustomRadiusLabel));
        OnPropertyChanged(nameof(IsCustomDark));
        OnPropertyChanged(nameof(IsCustomLight));
        OnPropertyChanged(nameof(SelectedFont));
        RefreshPreview();
        ApplyCustomTheme();
    }

    // ------------------------------------------------------------------
    // Фон приложения и прозрачность разделов
    // ------------------------------------------------------------------

    public ObservableCollection<BackgroundTemplateOption> AnimatedBackgroundOptions { get; private set; } = new();
    public ObservableCollection<BackgroundTemplateOption> StaticBackgroundOptions { get; private set; } = new();
    public ObservableCollection<BackgroundCustomOption> CustomBackgroundOptions { get; private set; } = new();

    public ICommand SelectBackgroundCommand { get; }
    public ICommand SetBackgroundColorSourceCommand { get; }
    public ICommand SelectCustomBackgroundCommand { get; }
    public ICommand RemoveCustomBackgroundCommand { get; }
    public ICommand SetGlobalTrackCoverScopeCommand { get; }

    public string GlobalTrackCoverPath =>
        (_music?.GlobalTrackCoverPath ?? _settings.TrackCoverGlobalPath ?? string.Empty).Trim();

    public bool HasGlobalTrackCover =>
        GlobalTrackCoverPath.Length > 0 && File.Exists(GlobalTrackCoverPath);

    public string GlobalTrackCoverPreview => HasGlobalTrackCover ? GlobalTrackCoverPath : string.Empty;

    public string GlobalTrackCoverName => HasGlobalTrackCover
        ? Path.GetFileName(GlobalTrackCoverPath)
        : "Обложка не выбрана";

    public bool IsGlobalTrackCoverAll =>
        !string.Equals(
            _music?.GlobalTrackCoverScope ?? _settings.TrackCoverGlobalScope,
            "missing",
            StringComparison.OrdinalIgnoreCase);

    public bool IsGlobalTrackCoverMissingOnly => !IsGlobalTrackCoverAll;

    public void ImportGlobalTrackCover(string? sourcePath)
    {
        if (_music?.SetGlobalTrackCover(sourcePath) == true)
        {
            NotifyGlobalTrackCoverChanged();
        }
    }

    public void ClearGlobalTrackCover()
    {
        _music?.ClearGlobalTrackCover();
        NotifyGlobalTrackCoverChanged();
    }

    private void SetGlobalTrackCoverScope(string? scope)
    {
        _music?.SetGlobalTrackCoverScope(scope);
        NotifyGlobalTrackCoverChanged();
    }

    private void NotifyGlobalTrackCoverChanged()
    {
        OnPropertyChanged(nameof(GlobalTrackCoverPath));
        OnPropertyChanged(nameof(HasGlobalTrackCover));
        OnPropertyChanged(nameof(GlobalTrackCoverPreview));
        OnPropertyChanged(nameof(GlobalTrackCoverName));
        OnPropertyChanged(nameof(IsGlobalTrackCoverAll));
        OnPropertyChanged(nameof(IsGlobalTrackCoverMissingOnly));
    }

    public string BackgroundMode => AppBackgroundTemplates.NormalizeMode(_settings.AppBackgroundMode);
    public string BackgroundTemplate => AppBackgroundTemplates.NormalizeTemplate(_settings.AppBackgroundTemplate, BackgroundMode);
    public string BackgroundCustomPath => _settings.AppBackgroundCustomPath ?? string.Empty;
    public string BackgroundColorSource => string.Equals(
        _settings.AppBackgroundColorSource,
        "track",
        StringComparison.OrdinalIgnoreCase)
        ? "track"
        : "theme";

    public Color BackgroundAccentColor
    {
        get => _backgroundAccentColor;
        private set => Set(ref _backgroundAccentColor, value);
    }

    public Color BackgroundSecondaryColor
    {
        get => _backgroundSecondaryColor;
        private set => Set(ref _backgroundSecondaryColor, value);
    }

    public Color BackgroundTertiaryColor
    {
        get => _backgroundTertiaryColor;
        private set => Set(ref _backgroundTertiaryColor, value);
    }

    public Color BackgroundBaseColor
    {
        get => _backgroundBaseColor;
        private set => Set(ref _backgroundBaseColor, value);
    }

    public Brush BackgroundThemeAccentBrush
    {
        get => _backgroundThemeAccentBrush;
        private set => Set(ref _backgroundThemeAccentBrush, value);
    }

    public Brush BackgroundTrackAccentBrush
    {
        get => _backgroundTrackAccentBrush;
        private set => Set(ref _backgroundTrackAccentBrush, value);
    }

    public double BackgroundScrimOpacity => Math.Clamp(_settings.AppBackgroundDim, 0, 80) / 100.0;

    public string UiTransparencyLabel => $"{Math.Clamp(_settings.UiTransparency, 0, 75)}%";

    public double UiTransparency
    {
        get => Math.Clamp(_settings.UiTransparency, 0, 75);
        set
        {
            var normalized = Math.Clamp((int)Math.Round(value / 5.0) * 5, 0, 75);
            if (normalized == _settings.UiTransparency)
            {
                OnPropertyChanged();
                return;
            }

            _settings.UiTransparency = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UiTransparencyLabel));
            QueueLivePreview(applyInterface: true);
        }
    }

    public string BackgroundDimLabel => $"{Math.Clamp(_settings.AppBackgroundDim, 0, 80)}%";

    public double BackgroundDim
    {
        get => Math.Clamp(_settings.AppBackgroundDim, 0, 80);
        set
        {
            var normalized = Math.Clamp((int)Math.Round(value / 5.0) * 5, 0, 80);
            if (normalized == _settings.AppBackgroundDim)
            {
                OnPropertyChanged();
                return;
            }

            _settings.AppBackgroundDim = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BackgroundDimLabel));
            OnPropertyChanged(nameof(BackgroundScrimOpacity));
            QueueLivePreview(applyInterface: false);
        }
    }

    private void QueueLivePreview(bool applyInterface)
    {
        _pendingSettingsSave = true;
        _pendingTransparencyApply |= applyInterface;
        _livePreviewTimer.Stop();
        _livePreviewTimer.Start();
    }

    public bool IsPlainBackgroundSelected => BackgroundMode == AppBackgroundTemplates.ModePlain;
    public bool IsThemeBackgroundColorSource => BackgroundColorSource == "theme";
    public bool IsTrackBackgroundColorSource => BackgroundColorSource == "track";
    public bool HasCustomBackgrounds => CustomBackgroundOptions.Count > 0;

    public string BackgroundError
    {
        get => _backgroundError;
        private set
        {
            if (Set(ref _backgroundError, value))
            {
                OnPropertyChanged(nameof(HasBackgroundError));
            }
        }
    }

    public bool HasBackgroundError => !string.IsNullOrEmpty(_backgroundError);

    public void ClearBackgroundError() => BackgroundError = string.Empty;

    public void ShowBackgroundError(string message) => BackgroundError = message ?? string.Empty;

    private void BuildBackgroundOptions()
    {
        AnimatedBackgroundOptions = new ObservableCollection<BackgroundTemplateOption>(
            AppBackgroundTemplates.Animated.Select(item =>
                new BackgroundTemplateOption(item.Key, item.Label, AppBackgroundTemplates.ModeAnimated)));
        StaticBackgroundOptions = new ObservableCollection<BackgroundTemplateOption>(
            AppBackgroundTemplates.Static.Select(item =>
                new BackgroundTemplateOption(item.Key, item.Label, AppBackgroundTemplates.ModeStatic)));
        CustomBackgroundOptions = new ObservableCollection<BackgroundCustomOption>();

        _settings.AppBackgroundCustomFiles ??= new List<string>();
        var unique = new List<string>();
        foreach (var raw in _settings.AppBackgroundCustomFiles)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var path = raw.Trim();
            if (File.Exists(path) && !unique.Any(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase)))
            {
                unique.Add(path);
                CustomBackgroundOptions.Add(new BackgroundCustomOption(path));
            }
        }

        var current = (_settings.AppBackgroundCustomPath ?? string.Empty).Trim();
        if (BackgroundMode == AppBackgroundTemplates.ModeCustom
            && current.Length > 0
            && File.Exists(current)
            && !unique.Any(item => string.Equals(item, current, StringComparison.OrdinalIgnoreCase)))
        {
            unique.Insert(0, current);
            CustomBackgroundOptions.Insert(0, new BackgroundCustomOption(current));
        }

        _settings.AppBackgroundCustomFiles = unique;

        if (BackgroundMode == AppBackgroundTemplates.ModeCustom
            && (current.Length == 0 || !File.Exists(current)))
        {
            var first = CustomBackgroundOptions.FirstOrDefault();
            if (first is not null)
            {
                _settings.AppBackgroundMode = AppBackgroundTemplates.ModeCustom;
                _settings.AppBackgroundCustomPath = first.Path;
            }
            else
            {
                _settings.AppBackgroundMode = AppBackgroundTemplates.ModePlain;
                _settings.AppBackgroundCustomPath = string.Empty;
            }
        }

        UpdateBackgroundSelections();
    }

    private void UpdateBackgroundSelections()
    {
        var mode = BackgroundMode;
        var template = BackgroundTemplate;
        var customPath = BackgroundCustomPath;

        foreach (var option in AnimatedBackgroundOptions)
        {
            option.IsSelected = mode == AppBackgroundTemplates.ModeAnimated
                                && string.Equals(option.Key, template, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var option in StaticBackgroundOptions)
        {
            option.IsSelected = mode == AppBackgroundTemplates.ModeStatic
                                && string.Equals(option.Key, template, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var option in CustomBackgroundOptions)
        {
            option.IsSelected = mode == AppBackgroundTemplates.ModeCustom
                                && string.Equals(option.Path, customPath, StringComparison.OrdinalIgnoreCase);
        }

        OnPropertyChanged(nameof(BackgroundMode));
        OnPropertyChanged(nameof(BackgroundTemplate));
        OnPropertyChanged(nameof(BackgroundCustomPath));
        OnPropertyChanged(nameof(IsPlainBackgroundSelected));
        OnPropertyChanged(nameof(IsThemeBackgroundColorSource));
        OnPropertyChanged(nameof(IsTrackBackgroundColorSource));
        OnPropertyChanged(nameof(HasCustomBackgrounds));
    }

    private void SelectBackground(string? key)
    {
        var value = (key ?? string.Empty).Trim();
        var mode = AppBackgroundTemplates.ModePlain;
        var template = _settings.AppBackgroundTemplate;

        if (string.Equals(value, AppBackgroundTemplates.ModePlain, StringComparison.OrdinalIgnoreCase))
        {
            mode = AppBackgroundTemplates.ModePlain;
        }
        else if (value.StartsWith("static:", StringComparison.OrdinalIgnoreCase))
        {
            mode = AppBackgroundTemplates.ModeStatic;
            template = value["static:".Length..];
        }
        else if (value.StartsWith("animated:", StringComparison.OrdinalIgnoreCase))
        {
            mode = AppBackgroundTemplates.ModeAnimated;
            template = value["animated:".Length..];
        }
        else
        {
            return;
        }

        template = AppBackgroundTemplates.NormalizeTemplate(template, mode);
        _settings.AppBackgroundMode = mode;
        _settings.AppBackgroundTemplate = template;
        ClearBackgroundError();
        Save();
        UpdateBackgroundSelections();
    }

    private void SetBackgroundColorSource(string? source)
    {
        var value = string.Equals(source, "track", StringComparison.OrdinalIgnoreCase) ? "track" : "theme";
        if (string.Equals(_settings.AppBackgroundColorSource, value, StringComparison.OrdinalIgnoreCase))
        {
            UpdateBackgroundSelections();
            return;
        }

        _settings.AppBackgroundColorSource = value;
        ClearBackgroundError();
        Save();
        UpdateBackgroundPalette();
        UpdateBackgroundSelections();
    }

    private void SelectCustomBackground(BackgroundCustomOption item)
    {
        if (!File.Exists(item.Path))
        {
            ShowBackgroundError("Файл фона не найден. Удалите его из списка или добавьте заново.");
            return;
        }

        _settings.AppBackgroundMode = AppBackgroundTemplates.ModeCustom;
        _settings.AppBackgroundCustomPath = item.Path;
        ClearBackgroundError();
        Save();
        UpdateBackgroundSelections();
    }

    private void RemoveCustomBackground(BackgroundCustomOption item)
    {
        ClearBackgroundError();
        var wasSelected = BackgroundMode == AppBackgroundTemplates.ModeCustom
                          && string.Equals(_settings.AppBackgroundCustomPath, item.Path, StringComparison.OrdinalIgnoreCase);

        _settings.AppBackgroundCustomFiles.RemoveAll(path =>
            string.Equals(path, item.Path, StringComparison.OrdinalIgnoreCase));
        CustomBackgroundOptions.Remove(item);

        if (wasSelected)
        {
            var next = CustomBackgroundOptions.FirstOrDefault();
            if (next is not null)
            {
                _settings.AppBackgroundMode = AppBackgroundTemplates.ModeCustom;
                _settings.AppBackgroundCustomPath = next.Path;
            }
            else
            {
                _settings.AppBackgroundMode = AppBackgroundTemplates.ModePlain;
                _settings.AppBackgroundCustomPath = string.Empty;
            }
        }

        if (IsStoredBackgroundPath(item.Path))
        {
            try
            {
                if (File.Exists(item.Path))
                {
                    File.Delete(item.Path);
                }
            }
            catch (Exception)
            {
                // Файл занят другим процессом — запись из списка уже удалена.
            }
        }

        Save();
        UpdateBackgroundSelections();
    }

    public void ImportCustomBackgrounds(IEnumerable<string> sourcePaths)
    {
        ClearBackgroundError();
        var errors = new List<string>();
        string? lastImported = null;
        var importedCount = 0;

        try
        {
            Directory.CreateDirectory(AppPaths.BackgroundsDir);
        }
        catch (Exception ex)
        {
            ShowBackgroundError("Не удалось подготовить папку для фонов: " + ex.Message);
            return;
        }

        foreach (var rawPath in sourcePaths)
        {
            var source = rawPath?.Trim() ?? string.Empty;
            var name = Path.GetFileName(source);
            try
            {
                if (source.Length == 0 || !File.Exists(source))
                {
                    errors.Add($"{name}: файл не найден");
                    continue;
                }

                if (!AppBackgroundImageLoader.IsSupported(source))
                {
                    errors.Add($"{name}: поддерживаются PNG, JPG, WEBP и GIF");
                    continue;
                }

                if (new FileInfo(source).Length > AppBackgroundImageLoader.MaxFileSizeBytes)
                {
                    errors.Add($"{name}: файл больше 80 МБ");
                    continue;
                }

                _ = AppBackgroundImageLoader.LoadThumbnail(source, 160);
                var extension = Path.GetExtension(source).ToLowerInvariant();
                var baseName = Path.GetFileNameWithoutExtension(source);
                var invalidChars = Path.GetInvalidFileNameChars();
                var cleanName = new string(baseName
                    .Select(ch => invalidChars.Contains(ch) ? '_' : ch)
                    .ToArray()).Trim().TrimEnd('.').Trim();
                if (cleanName.Length == 0)
                {
                    cleanName = "background";
                }

                if (cleanName.Length > 48)
                {
                    cleanName = cleanName[..48].Trim();
                }

                var destination = Path.Combine(AppPaths.BackgroundsDir, cleanName + extension);
                var suffix = 1;
                while (File.Exists(destination)
                       || _settings.AppBackgroundCustomFiles.Any(path =>
                           string.Equals(path, destination, StringComparison.OrdinalIgnoreCase)))
                {
                    destination = Path.Combine(AppPaths.BackgroundsDir, $"{cleanName}_{suffix++}{extension}");
                }

                File.Copy(source, destination, overwrite: false);

                _settings.AppBackgroundCustomFiles.Add(destination);
                CustomBackgroundOptions.Add(new BackgroundCustomOption(destination));
                lastImported = destination;
                importedCount++;
            }
            catch (Exception ex)
            {
                errors.Add($"{name}: {ex.Message}");
            }
        }

        if (lastImported is not null)
        {
            _settings.AppBackgroundMode = AppBackgroundTemplates.ModeCustom;
            _settings.AppBackgroundCustomPath = lastImported;
            Save();
            UpdateBackgroundSelections();
            _journal.Ok(importedCount == 1
                ? "Фон приложения: добавлено своё изображение."
                : $"Фон приложения: добавлено изображений — {importedCount}.");
        }

        if (errors.Count > 0)
        {
            ShowBackgroundError(string.Join("  ", errors));
        }
    }

    private static bool IsStoredBackgroundPath(string path)
    {
        try
        {
            var root = Path.GetFullPath(AppPaths.BackgroundsDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void OnThemeChangedForBackground(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(UpdateBackgroundPalette));
            return;
        }

        UpdateBackgroundPalette();
    }

    private void TrackBackground_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicBackgroundViewModel.Palette)
            or nameof(MusicBackgroundViewModel.ProgressAccentBrush)
            or nameof(MusicBackgroundViewModel.CoverUrl))
        {
            UpdateBackgroundPalette();
        }
    }

    private void UpdateBackgroundPalette()
    {
        var lightBase = ThemeService.IsLightBase;
        var themePalette = AppBackgroundPalette.FromTheme(ThemeService.GetAccentColor(), lightBase);
        BackgroundThemeAccentBrush = FrozenBackgroundBrush(themePalette.Primary);

        var trackPalette = themePalette;
        if (_trackBackground is not null
            && !string.IsNullOrWhiteSpace(_trackBackground.CoverUrl)
            && _trackBackground.Palette is { Count: >= 3 } palette)
        {
            var trackAccent = _trackBackground.ProgressAccentBrush is SolidColorBrush brush
                ? brush.Color
                : palette[0];
            trackPalette = AppBackgroundPalette.FromTrack(trackAccent, palette, lightBase);
        }

        BackgroundTrackAccentBrush = FrozenBackgroundBrush(trackPalette.Primary);
        var chosen = BackgroundColorSource == "track" ? trackPalette : themePalette;
        BackgroundAccentColor = chosen.Primary;
        BackgroundSecondaryColor = chosen.Secondary;
        BackgroundTertiaryColor = chosen.Tertiary;
        BackgroundBaseColor = ThemeService.GetBackgroundColor();
        OnPropertyChanged(nameof(BackgroundScrimOpacity));
    }

    private static Brush FrozenBackgroundBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Список системных шрифтов грузим только при открытии настроек.</summary>
    public void EnsureFontsLoaded()
    {
        if (_fontsLoaded)
        {
            return;
        }

        _fontsLoaded = true;
        _ = LoadFontsAsync();
    }

    private async Task LoadFontsAsync()
    {
        List<string> names;
        try
        {
            // Перечисление всех системных шрифтов — заметная разовая работа,
            // уводим её с UI-потока при первом открытии настроек.
            names = await Task.Run(() => Fonts.SystemFontFamilies
                .Select(font => font.Source)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToList()).ConfigureAwait(true);
        }
        catch (Exception)
        {
            names = new List<string>();
        }

        _systemFontNames.Clear();
        _systemFontNames.AddRange(names);
        _fontListTheme = string.Empty;
        RefreshFontOptionsForTheme();
    }

    private void RefreshFontOptionsForTheme()
    {
        var theme = ThemeService.Resolve(_settings.Theme);
        var defaultName = ThemeService.DefaultFontName(theme);
        FontOptions.Clear();
        FontOptions.Add(new FontOption(
            string.Empty,
            $"По умолчанию ({defaultName})"));

        var bundled = new[] { "Minecraft Rus", "Google Sans", "Inter", "Bahnschrift" };
        foreach (var name in bundled)
        {
            if (!string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase)
                && FontOptions.All(option =>
                    !string.Equals(option.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                FontOptions.Add(new FontOption(name, name));
            }
        }

        foreach (var name in _systemFontNames)
        {
            if (!string.Equals(name, defaultName, StringComparison.OrdinalIgnoreCase)
                && FontOptions.All(option =>
                    !string.Equals(option.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                FontOptions.Add(new FontOption(name, name));
            }
        }

        var storedName = ThemeService.GetFontName(_settings, theme);
        if (!string.IsNullOrWhiteSpace(storedName)
            && !string.Equals(storedName, defaultName, StringComparison.OrdinalIgnoreCase)
            && FontOptions.All(option =>
                !string.Equals(option.Name, storedName, StringComparison.OrdinalIgnoreCase)))
        {
            FontOptions.Add(new FontOption(storedName, storedName + " (не найден)"));
        }

        OnPropertyChanged(nameof(SelectedFont));
        _fontListTheme = theme;
    }

    private void UpdateOptions()
    {
        var theme = ThemeService.Resolve(_settings.Theme);
        foreach (var option in ThemeOptions)
        {
            option.IsSelected = option.Key == theme;
        }

        if (!string.Equals(_fontListTheme, theme, StringComparison.OrdinalIgnoreCase)
            || FontOptions.Count == 0)
        {
            RefreshFontOptionsForTheme();
        }

        var creamFamily = theme is "cream" or "creamdark";
        foreach (var option in AccentOptions)
        {
            option.IsVisible = !creamFamily
                               || option.Key is "crimson" or "green" or "blue" or "orange" or "violet" or "rose";
            option.IsSelected = option.Key == _settings.ThemeAccent;
            option.RefreshPreview();
        }

        var scale = NormalizeScale(_settings.UiScale).ToString();
        foreach (var option in ScaleOptions)
        {
            option.IsSelected = option.Key == scale;
        }

        OnPropertyChanged(nameof(IsAccentAvailable));
        OnPropertyChanged(nameof(IsCustomTheme));
        OnPropertyChanged(nameof(IsCustomDark));
        OnPropertyChanged(nameof(IsCustomLight));
        OnPropertyChanged(nameof(CustomBackground));
        OnPropertyChanged(nameof(CustomSurface));
        OnPropertyChanged(nameof(HasCustomSurface));
        OnPropertyChanged(nameof(CustomAccentColor));
        OnPropertyChanged(nameof(CustomTextScale));
        OnPropertyChanged(nameof(CustomRadius));
        OnPropertyChanged(nameof(CustomRadiusLabel));
        OnPropertyChanged(nameof(SelectedFont));
        OnPropertyChanged(nameof(FontScale));
        OnPropertyChanged(nameof(FontScaleLabel));
        RefreshPreview();
    }

    private static int NormalizeScale(int value) =>
        value is 75 or 90 or 100 or 110 or 125 ? value : 100;

    private static string AccentLabel(string key) => key switch
    {
        "crimson" => "Багровый",
        "violet" => "Фиолетовый",
        "blue" => "Синий",
        "green" => "Зелёный",
        "rose" => "Розовый",
        "orange" => "Оранжевый",
        _ => key,
    };

    private void NormalizeCreamAccent()
    {
        var theme = ThemeService.Resolve(_settings.Theme);
        if (theme is not ("cream" or "creamdark"))
        {
            return;
        }

        if (_settings.ThemeAccent is "crimson" or "green" or "blue" or "orange" or "violet" or "rose")
        {
            return;
        }

        _settings.ThemeAccent = "crimson";
        Save();
    }

    public void RefreshOptions()
    {
        _minimizeToTray = _settings.MinimizeToTray;
        _compactMode = _settings.CompactMode;
        _autostartEnabled = AutostartService.IsEnabled;
        _autostartMinimized = _settings.AutostartMinimized;
        _autostartCommand = AutostartService.GetValue();
        _hotkeysEnabled = _settings.HotkeysEnabled;
        _hotkeyWarp = _settings.HotkeyWarp;
        _hotkeyMaximize = _settings.HotkeyMaximize;
        _hotkeyMusicPlayPause = _settings.HotkeyMusicPlayPause;
        _hotkeyMusicNext = _settings.HotkeyMusicNext;
        _hotkeyMusicPrevious = _settings.HotkeyMusicPrevious;
        _hotkeyMusicOverlay = _settings.HotkeyMusicOverlay;
        _volumeWheelButton = _settings.VolumeWheelButton;

        OnPropertyChanged(nameof(MinimizeToTray));
        OnPropertyChanged(nameof(CompactMode));
        OnPropertyChanged(nameof(AutostartEnabled));
        OnPropertyChanged(nameof(AutostartMinimized));
        OnPropertyChanged(nameof(AutostartCommand));
        OnPropertyChanged(nameof(HotkeysEnabled));
        OnPropertyChanged(nameof(HotkeyWarp));
        OnPropertyChanged(nameof(HotkeyMaximize));
        OnPropertyChanged(nameof(HotkeyMusicPlayPause));
        OnPropertyChanged(nameof(HotkeyMusicNext));
        OnPropertyChanged(nameof(HotkeyMusicPrevious));
        OnPropertyChanged(nameof(HotkeyMusicOverlay));
        OnPropertyChanged(nameof(VolumeWheelButton));
        UpdateOptions();
        OnPropertyChanged(nameof(UiTransparency));
        OnPropertyChanged(nameof(UiTransparencyLabel));
        OnPropertyChanged(nameof(BackgroundDim));
        OnPropertyChanged(nameof(BackgroundDimLabel));
        UpdateBackgroundSelections();
        UpdateBackgroundPalette();
    }

    private void SetTheme(string key)
    {
        _customApplyTimer.Stop();
        _settings.Theme = key;
        NormalizeCreamAccent();
        Save();
        _onChanged();
        UpdateOptions();
        _journal.Ok("Тема: " + ThemeService.DisplayName(key));
    }

    private void SetAccent(string key)
    {
        _settings.ThemeAccent = key;
        Save();
        UpdateOptions();
        _onChanged();
        _journal.Ok("Акцент: " + AccentLabel(key));
    }

    private void SetScale(string key)
    {
        var scale = int.TryParse(key, out var parsed) ? NormalizeScale(parsed) : 100;
        _settings.UiScale = scale;
        Save();
        UpdateOptions();
        _onChanged();
        _journal.Ok($"Масштаб интерфейса: {scale}%");
    }

    private void BrowseZapret()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Папка zapret-discord-youtube",
            InitialDirectory = Directory.Exists(ZapretDir)
                ? ZapretDir
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };

        if (dialog.ShowDialog() == true)
        {
            ZapretDir = dialog.FolderName;
            ApplyZapret();
        }
    }

    private void ApplyZapret()
    {
        var path = ZapretDir.Trim();
        if (!AppPaths.IsZapretDir(path))
        {
            MessageBox.Show(
                "В выбранной папке нет bin\\winws.exe (или bin\\winws2.exe) и service.bat.\n"
                + "Укажите папку распакованного zapret-discord-youtube.",
                "Папка zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _settings.ZapretDir = Path.GetFullPath(path);
        ZapretDir = _settings.ZapretDir;
        ZapretVersion = new ZapretService(_settings.ZapretDir).GetVersion();
        Save();
        RefreshInstalledMarker();
        _journal.Ok("Папка zapret: " + _settings.ZapretDir);
        _onChanged();
    }

    private void ToggleAutostart()
    {
        var enable = !AutostartEnabled;
        if (TrySetAutostart(enable))
        {
            _settings.AutostartMinimized = AutostartMinimized;
            Save();
        }
    }

    private bool TrySetAutostart(bool enable)
    {
        try
        {
            var message = AutostartService.Set(enable, AutostartMinimized);
            AutostartEnabled = AutostartService.IsEnabled;
            AutostartCommand = AutostartService.GetValue();
            _journal.Ok(message);
            return true;
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Автозапуск", MessageBoxButton.OK, MessageBoxImage.Error);
            OnPropertyChanged(nameof(AutostartEnabled));
            OnPropertyChanged(nameof(AutostartMinimized));
            OnPropertyChanged(nameof(AutostartCommand));
            return false;
        }
    }

    private async Task LoadZapretReleasesAsync()
    {
        if (IsReleasesLoading)
        {
            return;
        }

        var operation = OperationManager.Current;
        var reportProgress = !operation.IsBusy;
        if (reportProgress)
        {
            operation.SetTitle("Загрузка списка версий zapret");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;

        IsReleasesLoading = true;
        ReleasesStatus = "Загружаю версии zapret с GitHub…";

        try
        {
            var releases = await ZapretUpdater.GetReleasesAsync(token);
            var current = NormalizeVersion(ZapretVersion);
            ZapretReleases.Clear();

            if (releases.Count == 0)
            {
                RemoteVersion = string.Empty;
                SelectedZapretRelease = null;
                ReleasesStatus = "Релизы zapret не найдены.";
                if (reportProgress)
                {
                    operation.Report(100, "Список релизов пуст.");
                }

                return;
            }

            foreach (var release in releases)
            {
                var installed = current.Length > 0
                                && NormalizeVersion(release.Tag).Equals(current, StringComparison.OrdinalIgnoreCase);
                ZapretReleases.Add(new ZapretReleaseOption(release, installed));
            }

            RemoteVersion = releases[0].Tag;
            SelectedZapretRelease =
                ZapretReleases.FirstOrDefault(item => item.IsInstalled)
                ?? ZapretReleases.FirstOrDefault();
            ReleasesStatus = $"Доступно версий: {ZapretReleases.Count}";
            if (reportProgress)
            {
                operation.Report(100, "Список загружен.");
            }
        }
        catch (OperationCanceledException)
        {
            ReleasesStatus = "Загрузка списка отменена.";
        }
        catch (Exception ex)
        {
            ReleasesStatus = "Не удалось загрузить список: " + ex.Message;
            _journal.Warn("Список версий zapret: " + ex.Message);
        }
        finally
        {
            IsReleasesLoading = false;
        }
    }

    private async Task InstallSelectedZapretAsync()
    {
        if (IsInstalling || SelectedZapretRelease is not { } selected)
        {
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            MessageBox.Show(
                "Для замены версии zapret и службы нужны права администратора.\n"
                + "Запустите ZOC от имени администратора.",
                "Установка zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            $"Установить zapret {selected.Release.Tag}?\n\n"
            + "Текущая служба zapret будет заменена новой, папка старой версии сохранится в data/backups.\n"
            + "Установку можно отменить кнопкой «Отменить» в журнале.\n\nПродолжить?",
            "Установка zapret",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var operation = OperationManager.Current;
        operation.SetTitle($"Установка zapret {selected.Release.Tag}");
        var token = operation.Token;
        var serviceStopped = false;
        string? newDirectory = null;

        IsInstalling = true;
        _journal.Accent($"Установка zapret {selected.Release.Tag}.");

        try
        {
            var existing = new ZapretService(_settings.ZapretDir);
            var previousStrategy = await existing.GetInstalledStrategyAsync(token);
            var target = AppPaths.IsZapretDir(_settings.ZapretDir) ? _settings.ZapretDir : null;
            var progress = new Progress<ZapretProgress>(value =>
                operation.Report(value.Percent, value.Status));

            _journal.Muted("Шаг 1/5: скачивание и распаковка архива.");
            var directory = await ZapretUpdater.InstallReleaseAsync(
                selected.Release,
                target,
                line => _journal.Muted(line),
                token,
                progress,
                async ct =>
                {
                    var service = await existing.GetServiceAsync(ct);
                    if (service.Installed)
                    {
                        _journal.Muted("Останавливаю текущую службу zapret…");
                        await existing.StopServiceAsync(ignoreErrors: true, cancellationToken: ct);
                    }

                    try
                    {
                        await existing.StopWinwsAsync(ct);
                    }
                    catch (Exception)
                    {
                        // winws уже остановлен.
                    }

                    serviceStopped = true;
                });

            newDirectory = directory;
            _settings.ZapretDir = directory;
            ZapretDir = directory;
            Save();
            token.ThrowIfCancellationRequested();

            operation.Report(93, "Выбор стратегии…");
            _journal.Muted("Шаг 2/5: выбор стратегии для новой версии.");
            var newService = new ZapretService(directory);
            var strategies = newService.GetStrategies();
            var strategy = previousStrategy;
            if (string.IsNullOrWhiteSpace(strategy)
                || strategies.All(item => !item.Name.Equals(strategy, StringComparison.OrdinalIgnoreCase)))
            {
                strategy = strategies
                               .FirstOrDefault(item => item.Name.StartsWith("general", StringComparison.OrdinalIgnoreCase))
                               ?.Name
                           ?? strategies.FirstOrDefault()?.Name;
            }

            if (string.IsNullOrWhiteSpace(strategy))
            {
                throw new ZapretException("В новой версии zapret не найдено ни одной стратегии.");
            }

            _journal.Muted("Стратегия: " + strategy);
            operation.Report(96, "Создание и запуск службы…");
            _journal.Muted("Шаг 3/5: создание службы.");
            var serviceMessage = await newService.InstallServiceAsync(strategy, token);
            operation.Report(100, "Готово.");
            _journal.Ok("Шаг 4/5: " + serviceMessage);

            _settings.ZapretDir = directory;
            ZapretDir = directory;
            var installedVersion = newService.GetVersion();
            ZapretVersion = installedVersion is "неизвестна" or ""
                ? selected.Release.Tag
                : installedVersion;
            Save();
            RefreshInstalledMarker();
            _journal.Ok("Шаг 5/5: zapret " + selected.Release.Tag + " установлен.");
            _journal.Muted("Папка: " + directory);
            _onChanged();

            MessageBox.Show(
                $"zapret {selected.Release.Tag} установлен.\n\n"
                + serviceMessage + "\n"
                + "Папка: " + directory,
                "Установка zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            if (serviceStopped)
            {
                try
                {
                    _journal.Muted("Возвращаю службу zapret в работу…");
                    var restore = new ZapretService(newDirectory ?? _settings.ZapretDir);
                    _journal.Ok(await restore.StartServiceAsync(CancellationToken.None));
                }
                catch (Exception ex)
                {
                    _journal.Warn("Не удалось вернуть службу в работу: " + ex.Message);
                }
            }

            throw;
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось установить zapret: " + ex.Message);
            MessageBox.Show(
                "Не удалось установить zapret:\n" + ex.Message,
                "Zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsInstalling = false;
        }
    }

    private static string NormalizeVersion(string value) =>
        value.Trim().TrimStart('v', 'V');

    private async Task UpdateIpsetAsync()
    {
        var operation = OperationManager.Current;
        operation.SetTitle("Обновление IPSet");
        var token = operation.Token;

        var zapret = new ZapretService(_settings.ZapretDir);
        if (!zapret.IsValid)
        {
            MessageBox.Show("Сначала укажите корректную папку zapret.", "IPSet");
            return;
        }

        try
        {
            _journal.Accent("Обновляю список IPSet с GitHub…");
            operation.Report(10, "Скачивание IPSet…");
            _journal.Ok(await ZapretUpdater.UpdateIpsetAsync(zapret.Root, token));
            operation.Report(100, "Готово.");

            var service = await zapret.GetServiceAsync(token);
            if (service.Running)
            {
                _journal.Muted("Служба запущена — перезапустите её, чтобы применить новый список.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _journal.Error("IPSet: " + ex.Message);
            MessageBox.Show(ex.Message, "IPSet", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RefreshInstalledMarker()
    {
        if (ZapretReleases.Count == 0)
        {
            return;
        }

        var current = NormalizeVersion(ZapretVersion);
        var previousTag = SelectedZapretRelease?.Release.Tag;
        var existing = ZapretReleases.ToList();

        ZapretReleases.Clear();
        foreach (var option in existing)
        {
            var installed = current.Length > 0
                            && NormalizeVersion(option.Release.Tag).Equals(current, StringComparison.OrdinalIgnoreCase);
            ZapretReleases.Add(new ZapretReleaseOption(option.Release, installed));
        }

        SelectedZapretRelease = ZapretReleases
                                    .FirstOrDefault(item => item.Release.Tag == previousTag)
                                ?? ZapretReleases.FirstOrDefault(item => item.IsInstalled)
                                ?? ZapretReleases.FirstOrDefault();
    }

    private async Task CheckZapretVersionAsync()
    {
        var operation = OperationManager.Current;
        operation.SetTitle("Проверка версии zapret");
        var token = operation.Token;

        ZapretVersion = new ZapretService(_settings.ZapretDir).GetVersion();
        RefreshInstalledMarker();
        try
        {
            operation.Report(20, "Запрос версии с GitHub…");
            RemoteVersion = await ZapretUpdater.GetRemoteVersionAsync(token);
            operation.Report(100, "Готово.");
            _journal.Ok($"zapret: установлена {ZapretVersion}, на GitHub {RemoteVersion}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось проверить версию zapret: " + ex.Message);
        }
    }

    private void ReportError(Exception ex) => _journal.Error(ex.Message);

    public string ProfileStatus
    {
        get => _profileStatus;
        private set
        {
            if (Set(ref _profileStatus, value))
            {
                OnPropertyChanged(nameof(HasProfileStatus));
            }
        }
    }

    public bool HasProfileStatus => _profileStatus.Length > 0;

    private void ExportProfile()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Экспорт профиля ZOC",
            Filter = "Профиль ZOC (*.zocprofile)|*.zocprofile",
            DefaultExt = ProfileTransfer.FileExtension,
            AddExtension = true,
            FileName = $"ZOC-profile-{DateTime.Now:yyyy-MM-dd}.zocprofile",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var hasSecrets = ProfileTransfer.HasSecrets(_settings);
        string? password = null;
        if (hasSecrets)
        {
            var choice = MessageBox.Show(
                "Включить в файл аккаунты и ключи?\n\n"
                + "Да — токены VK и Яндекса, пароль Telegram и ключ Nexus будут зашифрованы паролем, который вы зададите. Файл можно перенести на другой ПК.\n"
                + "Нет — сохранить только настройки (темы, хоткеи, стратегии, игры и т. п.) без секретов.",
                "Экспорт профиля ZOC",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel)
            {
                return;
            }

            if (choice == MessageBoxResult.Yes)
            {
                var prompt = new ProfilePasswordWindow(
                    "Пароль для аккаунтов",
                    "Файл профиля будет защищён этим паролем. При импорте на другом ПК он понадобится снова; восстановить пароль невозможно.",
                    confirm: true)
                {
                    Owner = Application.Current?.MainWindow,
                };
                if (prompt.ShowDialog() != true)
                {
                    return;
                }

                password = prompt.Password;
            }
        }

        try
        {
            var withSecrets = ProfileTransfer.Export(
                dialog.FileName,
                _settings,
                AppUpdateService.CurrentVersionText,
                password);
            var summary = withSecrets
                ? "аккаунты и ключи зашифрованы паролем"
                : hasSecrets
                    ? "без секретов — после импорта войдите в аккаунты заново"
                    : "настройки без секретов (аккаунтов в профиле нет)";
            ProfileStatus = $"Профиль сохранён: {Path.GetFileName(dialog.FileName)} · {summary}";
            _journal.Ok("Профиль ZOC экспортирован: " + dialog.FileName + " (" + summary + ")");
            MessageBox.Show(
                "Профиль сохранён:\n" + dialog.FileName + "\n\n" + summary + ".",
                "Экспорт профиля ZOC",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _journal.Error("Экспорт профиля: " + ex.Message);
            MessageBox.Show(ex.Message, "Экспорт профиля ZOC", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportProfile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Импорт профиля ZOC",
            Filter = "Профиль ZOC (*.zocprofile)|*.zocprofile|Все файлы (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        ProfileTransferInfo info;
        try
        {
            info = ProfileTransfer.Inspect(dialog.FileName);
        }
        catch (Exception ex)
        {
            _journal.Error("Импорт профиля: " + ex.Message);
            MessageBox.Show(ex.Message, "Импорт профиля ZOC", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var exported = string.IsNullOrWhiteSpace(info.ExportedAt) ? "неизвестно когда" : info.ExportedAt;
        var version = string.IsNullOrWhiteSpace(info.AppVersion) ? string.Empty : $" (ZOC {info.AppVersion})";
        var secretsNote = info.HasSecrets
            ? $"\n\nВ файле есть зашифрованные аккаунты и ключи: {info.SecretSummary}. Потребуется пароль."
            : "\n\nАккаунты и ключи в файле отсутствуют — после импорта войдите в сервисы заново.";
        var answer = MessageBox.Show(
            $"Импортировать профиль от {exported}{version}?\n\n"
            + "Текущие настройки будут заменены. Перед заменой ZOC сохранит резервную копию settings.json."
            + secretsNote
            + "\n\nПродолжить?",
            "Импорт профиля ZOC",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        string? password = null;
        if (info.HasSecrets)
        {
            var prompt = new ProfilePasswordWindow(
                "Пароль к аккаунтам",
                "Введите пароль, которым был защищён экспортированный профиль.",
                confirm: false)
            {
                Owner = Application.Current?.MainWindow,
            };
            if (prompt.ShowDialog() != true)
            {
                return;
            }

            password = prompt.Password;
        }

        try
        {
            var result = ProfileTransfer.Import(dialog.FileName, password);
            var backup = BackupSettingsBeforeImport();
            ProfileTransfer.CopyInto(result.Settings, _settings);
            SettingsStore.Save(_settings);

            // Обычная загрузка выполняет нормализацию значений и автопоиск папки zapret на этом ПК.
            var normalized = SettingsStore.Load();
            ProfileTransfer.CopyInto(normalized, _settings);
            SettingsStore.Save(_settings);

            _onHotkeysChanged?.Invoke();
            _onChanged();
            RefreshOptions();

            var accounts = result.SecretsRestored
                ? $"восстановлено аккаунтов/ключей: {result.SecretsCount}"
                : "аккаунты не переносились — войдите в сервисы заново";
            ProfileStatus = $"Профиль импортирован: {Path.GetFileName(dialog.FileName)} · {accounts}";
            _journal.Ok("Профиль ZOC импортирован: " + dialog.FileName + " · " + accounts
                        + (backup is null ? string.Empty : " · резервная копия: " + backup));
            MessageBox.Show(
                "Профиль импортирован.\n\n"
                + "Тема, масштаб, хоткеи и остальные настройки применены сразу; часть параметров плеера и конвертера вступит в силу при следующем использовании или после перезапуска ZOC."
                + (result.SecretsRestored
                    ? "\nАккаунты и ключи восстановлены."
                    : "\nАккаунты не переносились — войдите в сервисы заново.")
                + (backup is null ? string.Empty : "\n\nРезервная копия прежних настроек:\n" + backup),
                "Импорт профиля ZOC",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _journal.Error("Импорт профиля: " + ex.Message);
            MessageBox.Show(ex.Message, "Импорт профиля ZOC", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string? BackupSettingsBeforeImport()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile))
            {
                return null;
            }

            var directory = Path.Combine(AppPaths.DataDir, "backups");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "settings-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
            File.Copy(AppPaths.SettingsFile, target, overwrite: true);
            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task CollectDiagnosticsAsync()
    {
        using var operation = OperationManager.Current.Begin("Сбор диагностики");
        try
        {
            OperationManager.Current.Report(10, "Собираю состояние служб и сети…");
            var path = await DiagnosticsService.CollectAsync(
                _settings,
                _journal,
                OperationManager.Current.Token);
            OperationManager.Current.Report(100, "Готово.");
            operation.Complete(true);
            _journal.Ok("Диагностика сохранена: " + path);
            AppPaths.OpenInExplorer(path);
        }
        catch (Exception)
        {
            operation.Complete(false);
            throw;
        }
    }

    private void Save()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить настройки: " + ex.Message);
        }
    }
}

public sealed class ZapretReleaseOption
{
    public ZapretReleaseOption(ZapretRelease release, bool isInstalled)
    {
        Release = release;
        IsInstalled = isInstalled;
        Label = release.Tag
                + (isInstalled ? " · установлена" : string.Empty)
                + (release.IsPrerelease ? " · pre-release" : string.Empty);
    }

    public ZapretRelease Release { get; }
    public bool IsInstalled { get; }
    public string Label { get; }
    public override string ToString() => Label;
}
