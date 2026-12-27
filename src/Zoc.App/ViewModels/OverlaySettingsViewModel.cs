using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>
/// Настройки музыкального оверлея (динамического острова): тип, тема, акцент,
/// содержимое, прозрачность и поведение. Изменения применяются сразу.
/// </summary>
public sealed class OverlaySettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly MusicViewModel _music;
    private readonly Action _apply;
    private readonly Action _save;
    private readonly DispatcherTimer _saveTimer;

    private string _style;
    private string _theme;
    private string _accentMode;
    private bool _showCover;
    private bool _showArtist;
    private bool _showActions;
    private bool _showVolume;
    private bool _showProgress;
    private bool _alwaysOnTop;
    private bool _pillExpandOnHover;
    private double _backgroundOpacity;
    private double _cornerRadius;

    public OverlaySettingsViewModel(
        AppSettings settings,
        MusicViewModel music,
        Action apply,
        Action save)
    {
        _settings = settings;
        _music = music;
        _apply = apply;
        _save = save;

        _style = NormalizeStyle(settings.OverlayStyle);
        _theme = NormalizeTheme(settings.OverlayTheme);
        _accentMode = settings.OverlayAccentFromCover ? "cover" : "theme";
        _showCover = settings.OverlayShowCover;
        _showArtist = settings.OverlayShowArtist;
        _showActions = settings.OverlayShowActions;
        _showVolume = settings.OverlayShowVolume;
        _showProgress = settings.OverlayShowProgress;
        _alwaysOnTop = settings.OverlayAlwaysOnTop;
        _pillExpandOnHover = settings.OverlayPillExpandOnHover;
        _backgroundOpacity = Math.Clamp(settings.OverlayBackgroundOpacity, 50, 100);
        _cornerRadius = Math.Clamp(settings.OverlayCornerRadius, 8, 28);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _save();
        };

        SelectStyleCommand = new RelayCommand(parameter => Style = parameter as string ?? "normal");
        SelectThemeCommand = new RelayCommand(parameter => Theme = parameter as string ?? "dark");
        SelectAccentCommand = new RelayCommand(parameter => AccentMode = parameter as string ?? "cover");
        ResetCommand = new RelayCommand(Reset);

        _music.Player.Background.PropertyChanged += Background_PropertyChanged;
    }

    public MusicViewModel Music => _music;

    public ICommand SelectStyleCommand { get; }
    public ICommand SelectThemeCommand { get; }
    public ICommand SelectAccentCommand { get; }
    public ICommand ResetCommand { get; }

    public string Style
    {
        get => _style;
        set
        {
            var normalized = NormalizeStyle(value);
            if (!Set(ref _style, normalized))
            {
                return;
            }

            _settings.OverlayStyle = normalized;
            NotifyStyle();
            ApplyAndSave();
        }
    }

    public string Theme
    {
        get => _theme;
        set
        {
            var normalized = NormalizeTheme(value);
            if (!Set(ref _theme, normalized))
            {
                return;
            }

            _settings.OverlayTheme = normalized;
            NotifyTheme();
            ApplyAndSave();
        }
    }

    public string AccentMode
    {
        get => _accentMode;
        set
        {
            var normalized = string.Equals(value, "theme", StringComparison.OrdinalIgnoreCase)
                ? "theme"
                : "cover";
            if (!Set(ref _accentMode, normalized))
            {
                return;
            }

            _settings.OverlayAccentFromCover = normalized == "cover";
            OnPropertyChanged(nameof(IsAccentCover));
            OnPropertyChanged(nameof(IsAccentTheme));
            NotifyPreview();
            OnPropertyChanged(nameof(PreviewAccentBrush));
            ApplyAndSave();
        }
    }

    public bool IsStyleNormal => _style == "normal";
    public bool IsStyleCompact => _style == "compact";
    public bool IsStylePill => _style == "pill";
    public bool IsThemeDark => _theme == "dark";
    public bool IsThemeLight => _theme == "light";
    public bool IsThemeSystem => _theme == "system";
    public bool IsAccentCover => _accentMode == "cover";
    public bool IsAccentTheme => _accentMode == "theme";
    public bool IsPillStyle => _style == "pill";

    public bool ShowCover
    {
        get => _showCover;
        set
        {
            if (Set(ref _showCover, value))
            {
                _settings.OverlayShowCover = value;
                ApplyAndSave();
            }
        }
    }

    public bool ShowArtist
    {
        get => _showArtist;
        set
        {
            if (Set(ref _showArtist, value))
            {
                _settings.OverlayShowArtist = value;
                ApplyAndSave();
            }
        }
    }

    public bool ShowActions
    {
        get => _showActions;
        set
        {
            if (Set(ref _showActions, value))
            {
                _settings.OverlayShowActions = value;
                ApplyAndSave();
            }
        }
    }

    public bool ShowVolume
    {
        get => _showVolume;
        set
        {
            if (Set(ref _showVolume, value))
            {
                _settings.OverlayShowVolume = value;
                ApplyAndSave();
            }
        }
    }

    public bool ShowProgress
    {
        get => _showProgress;
        set
        {
            if (Set(ref _showProgress, value))
            {
                _settings.OverlayShowProgress = value;
                ApplyAndSave();
            }
        }
    }

    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            if (Set(ref _alwaysOnTop, value))
            {
                _settings.OverlayAlwaysOnTop = value;
                ApplyAndSave();
            }
        }
    }

    public bool PillExpandOnHover
    {
        get => _pillExpandOnHover;
        set
        {
            if (Set(ref _pillExpandOnHover, value))
            {
                _settings.OverlayPillExpandOnHover = value;
                ApplyAndSave();
            }
        }
    }

    public double BackgroundOpacity
    {
        get => _backgroundOpacity;
        set
        {
            var normalized = Math.Clamp(Math.Round(value), 50, 100);
            if (Set(ref _backgroundOpacity, normalized))
            {
                _settings.OverlayBackgroundOpacity = (int)normalized;
                OnPropertyChanged(nameof(BackgroundOpacityText));
                NotifyPreview();
                ApplyAndSave();
            }
        }
    }

    public string BackgroundOpacityText => $"{_backgroundOpacity:0}%";

    public double CornerRadius
    {
        get => _cornerRadius;
        set
        {
            var normalized = Math.Clamp(Math.Round(value), 8, 28);
            if (Set(ref _cornerRadius, normalized))
            {
                _settings.OverlayCornerRadius = (int)normalized;
                OnPropertyChanged(nameof(CornerRadiusText));
                OnPropertyChanged(nameof(PreviewCornerRadius));
                ApplyAndSave();
            }
        }
    }

    public string CornerRadiusText => $"{(IsPillStyle ? Math.Max(26, _cornerRadius) : _cornerRadius):0} px";

    // ---------- Живой предпросмотр ----------
    public string PreviewCaption => _style switch
    {
        "compact" => "Предпросмотр: Компактный",
        "pill" => "Предпросмотр: Динамический остров",
        _ => "Предпросмотр: Обычный",
    };

    public Brush PreviewBackgroundBrush => CreateBackgroundBrush(PreviewIsLight);
    public Brush PreviewForegroundBrush => Frozen(PreviewIsLight ? Color.FromRgb(0x1A, 0x1B, 0x22) : Color.FromRgb(0xF7, 0xF7, 0xFA));
    public Brush PreviewMutedBrush => Frozen(PreviewIsLight ? Color.FromRgb(0x6B, 0x6D, 0x7A) : Color.FromRgb(0xA7, 0xA9, 0xB5));
    public Brush PreviewBorderBrush => CreateBorderBrush(PreviewIsLight);
    public Brush PreviewAccentBrush => _accentMode == "cover"
        ? _music.Player.Background.ProgressAccentBrush
        : Application.Current?.TryFindResource("AccentBrush") as Brush ?? Brushes.OrangeRed;
    public CornerRadius PreviewCornerRadius => new(
        IsPillStyle ? Math.Max(26, _cornerRadius) : _cornerRadius);
    public CornerRadius PreviewCoverRadius => new CornerRadius(10);
    public bool PreviewFullAccent => _style != "normal";

    private bool PreviewIsLight => _theme == "light"
                                   || (_theme == "system" && IsSystemLightTheme());

    private void NotifyStyle()
    {
        OnPropertyChanged(nameof(IsStyleNormal));
        OnPropertyChanged(nameof(IsStyleCompact));
        OnPropertyChanged(nameof(IsStylePill));
        OnPropertyChanged(nameof(IsPillStyle));
        OnPropertyChanged(nameof(PreviewCaption));
        OnPropertyChanged(nameof(PreviewCornerRadius));
        OnPropertyChanged(nameof(PreviewCoverRadius));
        OnPropertyChanged(nameof(PreviewFullAccent));
        OnPropertyChanged(nameof(CornerRadiusText));
        NotifyPreview();
    }

    private void NotifyTheme()
    {
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeSystem));
        NotifyPreview();
    }

    private void NotifyPreview()
    {
        OnPropertyChanged(nameof(PreviewBackgroundBrush));
        OnPropertyChanged(nameof(PreviewForegroundBrush));
        OnPropertyChanged(nameof(PreviewMutedBrush));
        OnPropertyChanged(nameof(PreviewBorderBrush));
        OnPropertyChanged(nameof(PreviewCornerRadius));
    }

    private Brush CreateBackgroundBrush(bool light)
    {
        var alpha = (byte)Math.Clamp((int)Math.Round(255 * _backgroundOpacity / 100.0), 80, 255);
        var color = light
            ? Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF)
            : IsPillStyle
                ? Color.FromArgb(alpha, 0x06, 0x07, 0x0B)
                : Color.FromArgb(alpha, 0x14, 0x16, 0x1C);
        return Frozen(color);
    }

    private static Brush CreateBorderBrush(bool light) => Frozen(light
        ? Color.FromArgb(0x38, 0x00, 0x00, 0x00)
        : Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void Background_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MusicBackgroundViewModel.ProgressAccentBrush)
            || string.IsNullOrEmpty(e.PropertyName))
        {
            NotifyPreview();
            OnPropertyChanged(nameof(PreviewAccentBrush));
        }
    }

    private void ApplyAndSave()
    {
        // Сначала применяем настройки к окну оверлея, затем сохраняем с задержкой,
        // чтобы перетаскивание ползунков не писало файл на каждый пиксель.
        _apply();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Reset()
    {
        Style = "normal";
        Theme = "dark";
        AccentMode = "cover";
        ShowCover = true;
        ShowArtist = true;
        ShowActions = true;
        ShowVolume = true;
        ShowProgress = true;
        AlwaysOnTop = true;
        PillExpandOnHover = true;
        BackgroundOpacity = 100;
        CornerRadius = 14;
        _saveTimer.Stop();
        _save();
    }

    public void Flush()
    {
        if (_saveTimer.IsEnabled)
        {
            _saveTimer.Stop();
            _save();
        }
    }

    public void Dispose()
    {
        _music.Player.Background.PropertyChanged -= Background_PropertyChanged;
        Flush();
    }

    private static string NormalizeStyle(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "compact" => "compact",
        "pill" => "pill",
        _ => "normal",
    };

    private static string NormalizeTheme(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "system" => "system",
        _ => "dark",
    };

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
