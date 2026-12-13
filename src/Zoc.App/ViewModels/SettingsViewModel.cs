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

public sealed class ColorSwatch : ObservableObject
{
    private bool _isSelected;

    public ColorSwatch(string label, string hex, Color color)
    {
        Label = label;
        Hex = hex;
        Color = color;
        Brush = new SolidColorBrush(color);
        Brush.Freeze();
    }

    public string Label { get; }
    public string Hex { get; }
    public Color Color { get; }
    public Brush Brush { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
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

    private string _zapretDir;
    private bool _minimizeToTray;
    private bool _compactMode;
    private bool _autostartEnabled;
    private bool _autostartMinimized;
    private string _autostartCommand = string.Empty;
    private string _zapretVersion = "неизвестна";
    private string _remoteVersion = "не проверялась";
    private ZapretReleaseOption? _selectedZapretRelease;
    private bool _releasesLoading;
    private string _releasesStatus = "Загрузка списка версий…";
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
    private ThemePreview _preview;
    private bool _fontsLoaded;
    private string _fontListTheme = string.Empty;
    private readonly List<string> _systemFontNames = new();

    public SettingsViewModel(AppSettings settings, Journal journal, Action onChanged, Action? onHotkeysChanged = null)
    {
        _settings = settings;
        _journal = journal;
        _onChanged = onChanged;
        _onHotkeysChanged = onHotkeysChanged;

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

        FontSizeOptions = new ObservableCollection<OptionRow>
        {
            new("75", "75%"),
            new("80", "80%"),
            new("85", "85%"),
            new("90", "90%"),
            new("95", "95%"),
            new("100", "100%"),
            new("105", "105%"),
            new("110", "110%"),
            new("115", "115%"),
            new("120", "120%"),
            new("125", "125%"),
            new("130", "130%"),
            new("135", "135%"),
            new("140", "140%"),
            new("145", "145%"),
            new("150", "150%"),
        };

        VolumeWheelButtonOptions = new ObservableCollection<OptionRow>
        {
            new("XButton1", "Боковая 1 (назад)"),
            new("XButton2", "Боковая 2 (вперёд)"),
            new("Middle", "Средняя (нажатие колеса)"),
            new("None", "Отключено"),
        };

        BackgroundSwatches = new ObservableCollection<ColorSwatch>
        {
            Swatch("Графит", "#141218"),
            Swatch("Уголь", "#1B1D22"),
            Swatch("Ночь", "#0F1720"),
            Swatch("Тёмно-синий", "#111A2B"),
            Swatch("Белый", "#FFFFFF"),
            Swatch("Светло-серый", "#F4F6F8"),
            Swatch("Тёплый", "#F7F1E8"),
            Swatch("Мятный", "#EEF4F0"),
        };

        AccentSwatches = new ObservableCollection<ColorSwatch>
        {
            Swatch("Багровый", "#E0705B"),
            Swatch("Красный", "#C62838"),
            Swatch("Синий", "#0B57D0"),
            Swatch("Голубой", "#7FA8CC"),
            Swatch("Зелёный", "#9CC48B"),
            Swatch("Оранжевый", "#DFB36C"),
            Swatch("Фиолетовый", "#B49AD4"),
            Swatch("Розовый", "#D98BA6"),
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

        _zapretDir = settings.ZapretDir;
        _minimizeToTray = settings.MinimizeToTray;
        _compactMode = settings.CompactMode;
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
        SetThemeFontScaleCommand = new RelayCommand(parameter =>
            SetThemeFontScale(parameter as string ?? "100"));
        BrowseZapretCommand = new RelayCommand(BrowseZapret);
        ApplyZapretCommand = new RelayCommand(ApplyZapret);
        OpenDataCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.DataDir));
        OpenLogsCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.LogsDir));
        OpenResultsCommand = new RelayCommand(() => AppPaths.OpenInExplorer(AppPaths.ResultsDir));
        CollectDiagnosticsCommand = new AsyncRelayCommand(CollectDiagnosticsAsync, onError: ReportError);
        ToggleAutostartCommand = new RelayCommand(ToggleAutostart);
        InstallSelectedZapretCommand = new AsyncRelayCommand(InstallSelectedZapretAsync, onError: ReportError);
        RefreshZapretReleasesCommand = new AsyncRelayCommand(LoadZapretReleasesAsync, onError: ReportError);
        UpdateIpsetCommand = new AsyncRelayCommand(UpdateIpsetAsync, onError: ReportError);
        CheckZapretVersionCommand = new AsyncRelayCommand(CheckZapretVersionAsync, onError: ReportError);
        SetCustomBackgroundCommand = new RelayCommand(parameter =>
        {
            if (parameter is ColorSwatch swatch)
            {
                ApplyBackgroundSwatch(swatch);
            }
        });
        SetCustomAccentCommand = new RelayCommand(parameter =>
        {
            if (parameter is ColorSwatch swatch)
            {
                ApplyAccentSwatch(swatch);
            }
        });
        SetCustomBaseCommand = new RelayCommand(parameter => SetCustomBase(parameter as string ?? "dark"));
        ResetCustomThemeCommand = new RelayCommand(ResetCustomTheme);

        NormalizeCreamAccent();
        UpdateOptions();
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
    public ObservableCollection<OptionRow> FontSizeOptions { get; }
    public ObservableCollection<OptionRow> VolumeWheelButtonOptions { get; }
    public ObservableCollection<ColorSwatch> BackgroundSwatches { get; }
    public ObservableCollection<ColorSwatch> AccentSwatches { get; }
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
            OnPropertyChanged(nameof(CustomTextScaleLabel));
            RefreshPreview();
            QueueCustomApply();
        }
    }

    public string CustomTextScaleLabel => $"{Math.Clamp(_settings.CustomTextScale, 75, 150)}%";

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

    public int SelectedFontScale => ThemeService.GetFontScale(_settings, ThemeService.Resolve(_settings.Theme));

    private void SetThemeFontScale(string value)
    {
        if (!int.TryParse(value, out var scale))
        {
            return;
        }

        var theme = ThemeService.Resolve(_settings.Theme);
        scale = Math.Clamp(scale, 75, 150);
        _settings.ThemeFontSizes[theme] = scale;
        if (theme == "custom")
        {
            _settings.CustomTextScale = scale;
        }

        UpdateOptions();
        RefreshPreview();
        Save();
        _onChanged();
    }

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
    public ICommand SetThemeFontScaleCommand { get; }
    public ICommand BrowseZapretCommand { get; }
    public ICommand ApplyZapretCommand { get; }
    public ICommand OpenDataCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand OpenResultsCommand { get; }
    public ICommand CollectDiagnosticsCommand { get; }
    public ICommand ToggleAutostartCommand { get; }
    public ICommand InstallSelectedZapretCommand { get; }
    public ICommand RefreshZapretReleasesCommand { get; }
    public ICommand UpdateIpsetCommand { get; }
    public ICommand CheckZapretVersionCommand { get; }
    public ICommand SetCustomBackgroundCommand { get; }
    public ICommand SetCustomAccentCommand { get; }
    public ICommand SetCustomBaseCommand { get; }
    public ICommand ResetCustomThemeCommand { get; }

    private static ColorSwatch Swatch(string label, string hex) =>
        new(label, hex, ThemeService.ParseColor(hex, Colors.Transparent));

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
        UpdateSwatchSelection();
        RefreshPreview();
        ApplyCustomTheme();
    }

    private void ApplyBackgroundSwatch(ColorSwatch swatch)
    {
        _settings.CustomBackground = swatch.Hex;
        _settings.CustomSurface = string.Empty;
        _settings.CustomBase = swatch.Color.R + swatch.Color.G + swatch.Color.B > 420 ? "light" : "dark";
        _settings.Theme = "custom";
        OnPropertyChanged(nameof(CustomBackground));
        OnPropertyChanged(nameof(CustomSurface));
        OnPropertyChanged(nameof(HasCustomSurface));
        OnPropertyChanged(nameof(IsCustomDark));
        OnPropertyChanged(nameof(IsCustomLight));
        UpdateSwatchSelection();
        RefreshPreview();
        ApplyCustomTheme();
    }

    private void ApplyAccentSwatch(ColorSwatch swatch)
    {
        _settings.CustomAccentColor = swatch.Hex;
        _settings.Theme = "custom";
        OnPropertyChanged(nameof(CustomAccentColor));
        UpdateSwatchSelection();
        RefreshPreview();
        ApplyCustomTheme();
    }

    private void UpdateSwatchSelection()
    {
        foreach (var swatch in BackgroundSwatches)
        {
            swatch.IsSelected = string.Equals(
                swatch.Hex,
                _settings.CustomBackground,
                StringComparison.OrdinalIgnoreCase);
        }

        foreach (var swatch in AccentSwatches)
        {
            swatch.IsSelected = string.Equals(
                swatch.Hex,
                _settings.CustomAccentColor,
                StringComparison.OrdinalIgnoreCase);
        }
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
        OnPropertyChanged(nameof(CustomTextScaleLabel));
        OnPropertyChanged(nameof(CustomRadius));
        OnPropertyChanged(nameof(CustomRadiusLabel));
        OnPropertyChanged(nameof(IsCustomDark));
        OnPropertyChanged(nameof(IsCustomLight));
        OnPropertyChanged(nameof(SelectedFont));
        UpdateSwatchSelection();
        RefreshPreview();
        ApplyCustomTheme();
    }

    /// <summary>Список системных шрифтов грузим только при открытии настроек.</summary>
    public void EnsureFontsLoaded()
    {
        if (_fontsLoaded)
        {
            return;
        }

        _fontsLoaded = true;
        _systemFontNames.Clear();
        _systemFontNames.AddRange(Fonts.SystemFontFamilies
            .Select(font => font.Source)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase));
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

        var fontScale = ThemeService.GetFontScale(_settings, theme).ToString();
        foreach (var option in FontSizeOptions)
        {
            option.IsSelected = option.Key == fontScale;
        }
        OnPropertyChanged(nameof(SelectedFontScale));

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
        OnPropertyChanged(nameof(CustomTextScaleLabel));
        OnPropertyChanged(nameof(CustomRadius));
        OnPropertyChanged(nameof(CustomRadiusLabel));
        OnPropertyChanged(nameof(SelectedFont));
        UpdateSwatchSelection();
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
