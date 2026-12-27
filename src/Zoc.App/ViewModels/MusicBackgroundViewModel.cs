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
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class MusicBackgroundOption : ObservableObject
{
    private bool _isSelected;

    public MusicBackgroundOption(
        string key,
        string title,
        string description,
        Color previewStart,
        Color previewEnd)
    {
        Key = key;
        Title = title;
        Description = description;
        var brush = new LinearGradientBrush(
            previewStart,
            previewEnd,
            new Point(0, 0),
            new Point(1, 1));
        brush.Freeze();
        PreviewBrush = brush;
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public Brush PreviewBrush { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public sealed class MusicBackgroundImage : ObservableObject
{
    private bool _isSelected;

    public MusicBackgroundImage(string path)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
    }

    public string Path { get; }
    public string FileName { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public sealed class MusicBackgroundViewModel : ObservableObject
{
    private const string CoverMode = "cover";
    private const string FluidMode = "fluid";
    private const string SnakeMode = "snake";
    private const string AuroraMode = "aurora";
    private const string AmbientMode = "ambient";
    private const string BokehMode = "bokeh";
    private const string NebulaMode = "nebula";
    private const string RibbonsMode = "ribbons";
    private const string ParticlesMode = "particles";
    private const string JellyMode = "jelly";
    private const string EndlessMode = "endless";
    private const string CustomMode = "custom";
    private const string ProgressBars = "bars";
    private const string ProgressSpectrum = "spectrum";
    private const string ProgressWave = "wave";
    private const string ProgressMinimal = "minimal";
    private const string ProgressSnake = "snake";
    private const string QualityHigh = "high";
    private const string QualityMedium = "medium";
    private const string QualityLow = "low";
    private const string CoverSquare = "square";
    private const string CoverVinyl = "vinyl";
    private const string CoverGlass = "glass";
    private const string CoverNeon = "neon";

    private readonly MusicViewModel _owner;
    private readonly MusicPlayerViewModel _player;
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private string _mode;
    private string _coverStyle;
    private string _progressStyle;
    private string _playerProgressStyle;
    private string _quality;
    private int _backgroundFps;
    private bool _pauseAnimationsWhenInactive;
    private int _effectAmount;
    private int _brightness;
    private DispatcherTimer? _saveTimer;
    private string _scope;
    private string _selectedImagePath;
    private IReadOnlyList<Color> _palette;
    private Brush _progressAccentBrush = Brushes.OrangeRed;
    private Brush _progressAccentSoftBrush = Brushes.Transparent;
    private Brush _progressAccentBorderBrush = Brushes.Transparent;
    private CancellationTokenSource? _paletteCts;
    private int _paletteGeneration;

    public MusicBackgroundViewModel(
        MusicViewModel owner,
        MusicPlayerViewModel player,
        AppSettings settings,
        Journal journal)
    {
        _owner = owner;
        _player = player;
        _settings = settings;
        _journal = journal;

        Options = new ObservableCollection<MusicBackgroundOption>
        {
            new(CoverMode, "Обложка", "Текущая обложка трека",
                Color.FromRgb(92, 92, 108), Color.FromRgb(32, 32, 42)),
            new(FluidMode, "Флюиды", "Живые потоки по цветам обложки",
                Color.FromRgb(46, 107, 255), Color.FromRgb(255, 61, 139)),
            new(SnakeMode, "Змейка", "Пиксельная змейка собирает яблоки",
                Color.FromRgb(167, 226, 46), Color.FromRgb(255, 138, 61)),
            new(AuroraMode, "Аврора", "Плавные цветные волны",
                Color.FromRgb(122, 92, 255), Color.FromRgb(33, 212, 253)),
            new(AmbientMode, "Эмбиент", "Мягкое живое свечение вокруг обложки",
                Color.FromRgb(255, 150, 90), Color.FromRgb(120, 90, 255)),
            new(BokehMode, "Боке", "Плавающие световые круги",
                Color.FromRgb(255, 180, 120), Color.FromRgb(160, 100, 255)),
            new(NebulaMode, "Небула", "Глубокие цветные облака",
                Color.FromRgb(60, 80, 200), Color.FromRgb(220, 60, 180)),
            new(RibbonsMode, "Ленты", "Плавные световые полосы",
                Color.FromRgb(80, 220, 255), Color.FromRgb(180, 80, 255)),
            new(ParticlesMode, "Частицы", "Медленные искры в темноте",
                Color.FromRgb(255, 220, 140), Color.FromRgb(90, 120, 255)),
            new(JellyMode, "Медузы", "Светящиеся медузы в глубине",
                Color.FromRgb(55, 236, 214), Color.FromRgb(124, 92, 255)),
            new(EndlessMode, "Бесконечность", "Неоновый тоннель, полёт вперёд",
                Color.FromRgb(255, 61, 139), Color.FromRgb(33, 212, 253)),
        };

        CustomImages = new ObservableCollection<MusicBackgroundImage>();
        SelectModeCommand = new RelayCommand(parameter => SelectMode(parameter as string));
        SelectImageCommand = new RelayCommand(parameter =>
        {
            if (parameter is MusicBackgroundImage image)
            {
                SelectImage(image.Path);
            }
        });
        RemoveImageCommand = new RelayCommand(parameter =>
        {
            if (parameter is MusicBackgroundImage image)
            {
                RemoveImage(image);
            }
        });
        SelectCoverStyleCommand = new RelayCommand(parameter => CoverStyle = parameter as string ?? "square");
        SelectProgressStyleCommand = new RelayCommand(parameter =>
            ProgressStyle = parameter as string ?? ProgressSpectrum);
        SelectPlayerProgressStyleCommand = new RelayCommand(parameter =>
            PlayerProgressStyle = parameter as string ?? ProgressBars);
        SelectQualityCommand = new RelayCommand(parameter =>
            Quality = parameter as string ?? QualityHigh);

        _mode = NormalizeMode(settings.NowPlayingBackgroundMode);
        _coverStyle = NormalizeCoverStyle(settings.NowPlayingCoverStyle);
        _progressStyle = NormalizeProgressStyle(settings.NowPlayingProgressStyle);
        _playerProgressStyle = NormalizePlayerProgressStyle(settings.PlayerProgressStyle);
        _quality = NormalizeQuality(settings.NowPlayingBackgroundQuality);
        _settings.NowPlayingBackgroundQuality = _quality;
        _backgroundFps = Math.Clamp(settings.NowPlayingBackgroundFps, 10, MaxFpsForQuality(_quality));
        _pauseAnimationsWhenInactive = settings.PauseBackgroundAnimationsWhenInactive;
        _effectAmount = Math.Clamp(settings.NowPlayingBackgroundEffects, 0, 100);
        _brightness = Math.Clamp(settings.NowPlayingBackgroundBrightness, 0, 100);
        _scope = string.Equals(settings.NowPlayingBackgroundScope, "missing", StringComparison.OrdinalIgnoreCase)
            ? "missing"
            : "all";
        _selectedImagePath = settings.NowPlayingBackgroundSelectedImage ?? string.Empty;
        _palette = CoverPaletteService.FallbackPalette();
        UpdateProgressAccent();

        foreach (var path in settings.NowPlayingBackgroundImages ?? new List<string>())
        {
            if (File.Exists(path) && CustomImages.All(item => !string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                CustomImages.Add(new MusicBackgroundImage(path));
            }
        }

        if (!File.Exists(_selectedImagePath))
        {
            _selectedImagePath = CustomImages.FirstOrDefault()?.Path ?? string.Empty;
        }

        if (_mode == CustomMode && string.IsNullOrWhiteSpace(_selectedImagePath))
        {
            _mode = CoverMode;
        }

        UpdateOptions();
        UpdateImages();
        _player.PropertyChanged += Player_PropertyChanged;
        RefreshPalette();
    }

    public ObservableCollection<MusicBackgroundOption> Options { get; }
    public ObservableCollection<MusicBackgroundImage> CustomImages { get; }
    public ICommand SelectModeCommand { get; }
    public ICommand SelectImageCommand { get; }
    public ICommand RemoveImageCommand { get; }
    public ICommand SelectCoverStyleCommand { get; }
    public ICommand SelectProgressStyleCommand { get; }
    public ICommand SelectPlayerProgressStyleCommand { get; }
    public ICommand SelectQualityCommand { get; }

    public string CoverStyle
    {
        get => _coverStyle;
        set
        {
            var normalized = NormalizeCoverStyle(value);
            if (!Set(ref _coverStyle, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsVinyl));
            OnPropertyChanged(nameof(IsSquareCover));
            OnPropertyChanged(nameof(IsGlassCover));
            OnPropertyChanged(nameof(IsNeonCover));
            OnPropertyChanged(nameof(CoverCornerRadius));
            OnPropertyChanged(nameof(CoverClipRadius));
            Save();
        }
    }

    public bool IsVinyl => string.Equals(_coverStyle, CoverVinyl, StringComparison.OrdinalIgnoreCase);
    public bool IsSquareCover => !IsVinyl;
    public bool IsGlassCover =>
        string.Equals(_coverStyle, CoverGlass, StringComparison.OrdinalIgnoreCase);
    public bool IsNeonCover =>
        string.Equals(_coverStyle, CoverNeon, StringComparison.OrdinalIgnoreCase);

    public Color NeonColor1 => _palette.Count > 0 ? _palette[0] : Color.FromRgb(255, 183, 119);
    public Color NeonColor2 => _palette.Count > 1 ? _palette[1] : Color.FromRgb(255, 90, 140);
    public Color NeonColor3 => _palette.Count > 2 ? _palette[2] : Color.FromRgb(95, 231, 255);
    public CornerRadius CoverCornerRadius => new(IsGlassCover ? 32 : 0);
    public double CoverClipRadius => IsGlassCover ? 32 : 0;

    public string ProgressStyle
    {
        get => _progressStyle;
        set
        {
            var normalized = NormalizeProgressStyle(value);
            if (!Set(ref _progressStyle, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsProgressBars));
            OnPropertyChanged(nameof(IsProgressSpectrum));
            OnPropertyChanged(nameof(IsProgressWave));
            OnPropertyChanged(nameof(IsProgressMinimal));
            OnPropertyChanged(nameof(IsProgressSnake));
            Save();
        }
    }

    public bool IsProgressBars => string.Equals(_progressStyle, ProgressBars, StringComparison.OrdinalIgnoreCase);
    public bool IsProgressSpectrum => string.Equals(_progressStyle, ProgressSpectrum, StringComparison.OrdinalIgnoreCase);
    public bool IsProgressWave => string.Equals(_progressStyle, ProgressWave, StringComparison.OrdinalIgnoreCase);
    public bool IsProgressMinimal => string.Equals(_progressStyle, ProgressMinimal, StringComparison.OrdinalIgnoreCase);
    public bool IsProgressSnake => string.Equals(_progressStyle, ProgressSnake, StringComparison.OrdinalIgnoreCase);

    public string PlayerProgressStyle
    {
        get => _playerProgressStyle;
        set
        {
            var normalized = NormalizePlayerProgressStyle(value);
            if (!Set(ref _playerProgressStyle, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsPlayerProgressBars));
            OnPropertyChanged(nameof(IsPlayerProgressSpectrum));
            OnPropertyChanged(nameof(IsPlayerProgressWave));
            OnPropertyChanged(nameof(IsPlayerProgressMinimal));
            OnPropertyChanged(nameof(IsPlayerProgressSnake));
            Save();
        }
    }

    public bool IsPlayerProgressBars => string.Equals(_playerProgressStyle, ProgressBars, StringComparison.OrdinalIgnoreCase);
    public bool IsPlayerProgressSpectrum => string.Equals(_playerProgressStyle, ProgressSpectrum, StringComparison.OrdinalIgnoreCase);
    public bool IsPlayerProgressWave => string.Equals(_playerProgressStyle, ProgressWave, StringComparison.OrdinalIgnoreCase);
    public bool IsPlayerProgressMinimal => string.Equals(_playerProgressStyle, ProgressMinimal, StringComparison.OrdinalIgnoreCase);
    public bool IsPlayerProgressSnake => string.Equals(_playerProgressStyle, ProgressSnake, StringComparison.OrdinalIgnoreCase);

    public string Quality
    {
        get => _quality;
        set
        {
            var normalized = NormalizeQuality(value);
            if (!Set(ref _quality, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsQualityHigh));
            OnPropertyChanged(nameof(IsQualityMedium));
            OnPropertyChanged(nameof(IsQualityLow));
            var maxFps = MaxFpsForQuality(_quality);
            if (_backgroundFps > maxFps)
            {
                _backgroundFps = maxFps;
                OnPropertyChanged(nameof(BackgroundFps));
                ScheduleSave();
            }

            OnPropertyChanged(nameof(BackgroundFpsMax));
            OnPropertyChanged(nameof(BackgroundFpsText));
            Save();
        }
    }

    public bool IsQualityHigh => string.Equals(_quality, QualityHigh, StringComparison.OrdinalIgnoreCase);
    public bool IsQualityMedium => string.Equals(_quality, QualityMedium, StringComparison.OrdinalIgnoreCase);
    public bool IsQualityLow => string.Equals(_quality, QualityLow, StringComparison.OrdinalIgnoreCase);

    /// <summary>Максимальная частота кадров фона — до 60 FPS.</summary>
    public const int MaxBackgroundFps = 60;

    public static int MaxFpsForQuality(string? quality) => MaxBackgroundFps;

    public int BackgroundFpsMax => MaxFpsForQuality(_quality);

    /// <summary>
    /// Останавливать анимации фона (в плеере и главном окне), когда активно
    /// другое приложение. Если выключено — фон продолжает анимироваться.
    /// </summary>
    public bool PauseAnimationsWhenInactive
    {
        get => _pauseAnimationsWhenInactive;
        set
        {
            if (!Set(ref _pauseAnimationsWhenInactive, value))
            {
                return;
            }

            Save();
        }
    }

    public int BackgroundFps
    {
        get => _backgroundFps;
        set
        {
            var clamped = Math.Clamp(value, 10, MaxFpsForQuality(_quality));
            if (!Set(ref _backgroundFps, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(BackgroundFpsText));
            ScheduleSave();
        }
    }

    public string BackgroundFpsText => _backgroundFps + " FPS";

    public int EffectAmount
    {
        get => _effectAmount;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (!Set(ref _effectAmount, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(EffectAmountText));
            ScheduleSave();
        }
    }

    public string EffectAmountText => _effectAmount + "%";

    public int BackgroundBrightness
    {
        get => _brightness;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (!Set(ref _brightness, clamped))
            {
                return;
            }

            OnPropertyChanged(nameof(BackgroundDimOpacity));
            OnPropertyChanged(nameof(BackgroundBrightnessText));
            ScheduleSave();
        }
    }

    public double BackgroundDimOpacity => (100 - _brightness) / 100.0 * 0.88;

    public string BackgroundBrightnessText => _brightness + "%";

    public string Mode
    {
        get => _mode;
        set
        {
            var normalized = NormalizeMode(value);
            if (normalized == CustomMode && string.IsNullOrWhiteSpace(_selectedImagePath))
            {
                normalized = CoverMode;
            }

            if (!Set(ref _mode, normalized))
            {
                return;
            }

            UpdateOptions();
            RefreshVisibility();
            Save();
        }
    }

    public string Scope
    {
        get => _scope;
        set
        {
            var normalized = string.Equals(value, "missing", StringComparison.OrdinalIgnoreCase)
                ? "missing"
                : "all";
            if (!Set(ref _scope, normalized))
            {
                return;
            }

            RefreshVisibility();
            Save();
        }
    }

    public IReadOnlyList<Color> Palette => _palette;
    public Brush ProgressAccentBrush => _progressAccentBrush;
    public Brush ProgressAccentSoftBrush => _progressAccentSoftBrush;
    public Brush ProgressAccentBorderBrush => _progressAccentBorderBrush;
    public string? CoverUrl => _player.CoverUrl;

    public bool ShowCover => UseCover;
    public bool ShowFluid => !UseCover && _mode == FluidMode;
    public bool ShowSnake => !UseCover && _mode == SnakeMode;
    public bool ShowAurora => !UseCover && _mode == AuroraMode;
    public bool ShowAmbient => !UseCover && _mode == AmbientMode;
    public bool ShowBokeh => !UseCover && _mode == BokehMode;
    public bool ShowNebula => !UseCover && _mode == NebulaMode;
    public bool ShowRibbons => !UseCover && _mode == RibbonsMode;
    public bool ShowParticles => !UseCover && _mode == ParticlesMode;
    public bool ShowJelly => !UseCover && _mode == JellyMode;
    public bool ShowEndless => !UseCover && _mode == EndlessMode;
    public bool ShowLive => ShowFluid || ShowSnake || ShowAurora || ShowAmbient
                            || ShowBokeh || ShowNebula || ShowRibbons || ShowParticles
                            || ShowJelly || ShowEndless;
    public bool ShowCustom => !UseCover && _mode == CustomMode && HasCustomImage;
    public bool ShowMissingCoverHint => UseForMissingCoverOnly && HasCover;
    public string? ActiveCustomPath => ShowCustom ? _selectedImagePath : null;

    public bool UseForAllTracks
    {
        get => Scope == "all";
        set
        {
            if (value)
            {
                Scope = "all";
            }
        }
    }

    public bool UseForMissingCoverOnly
    {
        get => Scope == "missing";
        set
        {
            if (value)
            {
                Scope = "missing";
            }
        }
    }

    private bool HasCover => !string.IsNullOrWhiteSpace(_player.CoverUrl);

    private bool HasCustomImage =>
        !string.IsNullOrWhiteSpace(_selectedImagePath) && File.Exists(_selectedImagePath);

    private bool UseCover =>
        (Scope == "missing" ? HasCover : Mode == CoverMode)
        || (Mode == CustomMode && !HasCustomImage);

    private void SelectMode(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (string.Equals(key, CustomMode, StringComparison.OrdinalIgnoreCase)
            && !HasCustomImage)
        {
            AddImageFromDialog();
            return;
        }

        Mode = key;
    }

    public void AddImage(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return;
        }

        try
        {
            var directory = System.IO.Path.Combine(AppPaths.DataDir, "backgrounds");
            Directory.CreateDirectory(directory);
            var fullSource = System.IO.Path.GetFullPath(sourcePath);
            var target = fullSource.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
                ? fullSource
                : System.IO.Path.Combine(
                    directory,
                    Guid.NewGuid().ToString("N") + System.IO.Path.GetExtension(sourcePath));
            if (!string.Equals(fullSource, target, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(fullSource, target, true);
            }

            if (CustomImages.All(item => !string.Equals(item.Path, target, StringComparison.OrdinalIgnoreCase)))
            {
                CustomImages.Add(new MusicBackgroundImage(target));
            }

            _selectedImagePath = target;
            _mode = CustomMode;
            UpdateOptions();
            UpdateImages();
            RefreshVisibility();
            Save();
            _journal.Ok("Фон плеера добавлен: " + System.IO.Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось добавить фон плеера: " + ex.Message);
        }
    }

    public void SelectImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        _selectedImagePath = path;
        _mode = CustomMode;
        UpdateOptions();
        UpdateImages();
        RefreshVisibility();
        Save();
    }

    public void RemoveImage(MusicBackgroundImage image)
    {
        CustomImages.Remove(image);
        if (string.Equals(_selectedImagePath, image.Path, StringComparison.OrdinalIgnoreCase))
        {
            _selectedImagePath = CustomImages.FirstOrDefault()?.Path ?? string.Empty;
            if (string.IsNullOrWhiteSpace(_selectedImagePath))
            {
                _mode = CoverMode;
            }
        }

        UpdateOptions();
        UpdateImages();
        RefreshVisibility();
        Save();
    }

    private void AddImageFromDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите фон для полного плеера",
            Filter = "Изображения и GIF|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|Все файлы|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        foreach (var file in dialog.FileNames)
        {
            AddImage(file);
        }
    }

    private void Player_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MusicPlayerViewModel.CoverUrl))
        {
            OnPropertyChanged(nameof(CoverUrl));
            RefreshVisibility();
            RefreshPalette();
        }
    }

    /// <summary>Пересчитывает акцент текущего трека и производные оттенки для панели караоке.</summary>
    private void UpdateProgressAccent()
    {
        _progressAccentBrush = CoverPaletteService.CreateProgressAccentBrush(_palette);
        if (_progressAccentBrush is SolidColorBrush accent)
        {
            var c = accent.Color;
            _progressAccentSoftBrush = CreateFrozenBrush(Color.FromArgb(0x3D, c.R, c.G, c.B));
            _progressAccentBorderBrush = CreateFrozenBrush(Color.FromArgb(0x8C, c.R, c.G, c.B));
        }

        OnPropertyChanged(nameof(ProgressAccentBrush));
        OnPropertyChanged(nameof(ProgressAccentSoftBrush));
        OnPropertyChanged(nameof(ProgressAccentBorderBrush));
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Пересчитывает акцент трека (например, после смены темы для фолбэк-палитры).</summary>
    public void RefreshTrackAccent() => RefreshPalette();

    private void RefreshPalette()
    {
        _paletteCts?.Cancel();
        _paletteCts?.Dispose();
        _paletteCts = new CancellationTokenSource();
        var token = _paletteCts.Token;
        var generation = ++_paletteGeneration;
        var url = _player.CoverUrl;

        if (string.IsNullOrWhiteSpace(url))
        {
            _palette = CoverPaletteService.FallbackPalette();
            UpdateProgressAccent();
            OnPropertyChanged(nameof(Palette));
            NotifyNeonColors();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var palette = await CoverPaletteService.GetPaletteAsync(url, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || generation != _paletteGeneration)
                {
                    return;
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null)
                {
                    return;
                }

                _ = dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _paletteGeneration)
                    {
                        return;
                    }

                    _palette = palette.Count >= 3
                        ? palette
                        : CoverPaletteService.FallbackPalette();
                    UpdateProgressAccent();
                    OnPropertyChanged(nameof(Palette));
                    NotifyNeonColors();
                }));
            }
            catch (OperationCanceledException)
            {
                // Обложка сменилась, старый запрос больше не нужен.
            }
        }, token);
    }

    private void UpdateOptions()
    {
        foreach (var option in Options)
        {
            option.IsSelected = string.Equals(option.Key, _mode, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void UpdateImages()
    {
        foreach (var image in CustomImages)
        {
            image.IsSelected = string.Equals(image.Path, _selectedImagePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void NotifyNeonColors()
    {
        OnPropertyChanged(nameof(NeonColor1));
        OnPropertyChanged(nameof(NeonColor2));
        OnPropertyChanged(nameof(NeonColor3));
    }

    private void RefreshVisibility()
    {
        OnPropertyChanged(nameof(ShowCover));
        OnPropertyChanged(nameof(ShowFluid));
        OnPropertyChanged(nameof(ShowSnake));
        OnPropertyChanged(nameof(ShowAurora));
        OnPropertyChanged(nameof(ShowAmbient));
        OnPropertyChanged(nameof(ShowBokeh));
        OnPropertyChanged(nameof(ShowNebula));
        OnPropertyChanged(nameof(ShowRibbons));
        OnPropertyChanged(nameof(ShowParticles));
        OnPropertyChanged(nameof(ShowJelly));
        OnPropertyChanged(nameof(ShowEndless));
        OnPropertyChanged(nameof(ShowLive));
        OnPropertyChanged(nameof(ShowCustom));
        OnPropertyChanged(nameof(ShowMissingCoverHint));
        OnPropertyChanged(nameof(ActiveCustomPath));
        OnPropertyChanged(nameof(UseForAllTracks));
        OnPropertyChanged(nameof(UseForMissingCoverOnly));
    }

    public void FlushPendingSave()
    {
        if (_saveTimer is { IsEnabled: true })
        {
            _saveTimer.Stop();
            Save();
        }
    }

    private void ScheduleSave()
    {
        if (_saveTimer is null)
        {
            _saveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(450),
            };
            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer?.Stop();
                Save();
            };
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Save()
    {
        _settings.NowPlayingBackgroundMode = _mode;
        _settings.NowPlayingCoverStyle = _coverStyle;
        _settings.NowPlayingProgressStyle = _progressStyle;
        _settings.PlayerProgressStyle = _playerProgressStyle;
        _settings.NowPlayingBackgroundQuality = _quality;
        _settings.NowPlayingBackgroundFps = _backgroundFps;
        _settings.PauseBackgroundAnimationsWhenInactive = _pauseAnimationsWhenInactive;
        _settings.NowPlayingBackgroundEffects = _effectAmount;
        _settings.NowPlayingBackgroundBrightness = _brightness;
        _settings.NowPlayingBackgroundScope = _scope;
        _settings.NowPlayingBackgroundSelectedImage = _selectedImagePath;
        _settings.NowPlayingBackgroundImages = CustomImages.Select(item => item.Path).ToList();
        _owner.SaveSettings();
    }

    private static string NormalizeMode(string? mode)
    {
        var normalized = mode?.Trim().ToLowerInvariant();
        return normalized is FluidMode or SnakeMode or AuroraMode or AmbientMode
            or BokehMode or NebulaMode or RibbonsMode or ParticlesMode
            or JellyMode or EndlessMode or CustomMode
            ? normalized
            : CoverMode;
    }

    private static string NormalizeProgressStyle(string? style)
    {
        var normalized = style?.Trim().ToLowerInvariant();
        return normalized is ProgressBars or ProgressSpectrum or ProgressWave
            or ProgressMinimal or ProgressSnake
            ? normalized
            : ProgressSpectrum;
    }

    private static string NormalizePlayerProgressStyle(string? style)
    {
        var normalized = style?.Trim().ToLowerInvariant();
        return normalized is ProgressBars or ProgressSpectrum or ProgressWave
            or ProgressMinimal or ProgressSnake
            ? normalized
            : ProgressBars;
    }

    private static string NormalizeQuality(string? quality)
    {
        var normalized = quality?.Trim().ToLowerInvariant();
        return normalized is QualityHigh or QualityMedium or QualityLow
            ? normalized
            : QualityHigh;
    }

    private static string NormalizeCoverStyle(string? style) =>
        style is CoverVinyl or CoverGlass or CoverNeon
            ? style
            : CoverSquare;
}
