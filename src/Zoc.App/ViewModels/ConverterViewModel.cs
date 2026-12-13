using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class ConverterViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly ConverterToolLocator _tools = ConverterToolLocator.Shared;
    private readonly List<ConverterOperationDef> _baseOperations;
    private readonly DispatcherTimer _saveTimer;
    private ConverterPageTab _selectedPageTab;
    private ConverterWheelTab _selectedWheelTab;
    private ConverterGroup? _selectedGroup;
    private bool _rebuilding;
    private IReadOnlyList<ConverterSector> _previewSectors = Array.Empty<ConverterSector>();
    private string _previewTitle = "Изображения";
    private string _previewCount = "0 / 0";

    public ConverterViewModel(AppSettings settings)
    {
        _settings = settings;
        _settings.Converter ??= new ConverterSettings();
        _settings.Converter.Normalize();

        _baseOperations = ConverterCatalog.Build().ToList();

        PageTabs =
        [
            new(ConverterPage.Wheel, "Круговое меню"),
            new(ConverterPage.Templates, "Шаблоны"),
            new(ConverterPage.Quality, "Качество"),
            new(ConverterPage.Tools, "Доп. программы"),
            new(ConverterPage.Results, "Результаты"),
        ];
        WheelTabs =
        [
            new("convert", "Конвертация", _settings.Converter.ConvertKey),
            new("tools", "Инструменты", _settings.Converter.ToolsKey),
            new("actions", "Действия", _settings.Converter.ActionsKey),
        ];

        _selectedPageTab = PageTabs[0];
        _selectedWheelTab = WheelTabs[0];

        _saveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveNow();
        };

        ToggleFavoriteCommand = new RelayCommand(parameter => ToggleFavorite(parameter as ConverterSector));
        ToggleVisibleCommand = new RelayCommand(parameter => ToggleVisible(parameter as ConverterSector));
        ResetWheelCommand = new RelayCommand(_ => ResetWheel());
        AddPresetCommand = new RelayCommand(_ => EditPreset(null));
        EditPresetCommand = new RelayCommand(parameter => EditPreset(parameter as ConverterPresetRow));
        DeletePresetCommand = new RelayCommand(parameter => DeletePreset(parameter as ConverterPresetRow));
        AddQuickPresetCommand = new RelayCommand(parameter => AddQuickPreset(parameter as ConverterPresetRow));
        RefreshToolsCommand = new RelayCommand(_ => RefreshTools());
        InstallToolCommand = new RelayCommand(parameter => _ = InstallToolAsync(parameter as ConverterToolItem));
        PickOutputFolderCommand = new RelayCommand(_ => PickOutputFolder());
        SetNextToSourceCommand = new RelayCommand(_ => SetNextToSource());
        SetToFolderCommand = new RelayCommand(_ => PickOutputFolder());
        EditConvertKeyCommand = new RelayCommand(_ => EditWheelKey("convert"));
        EditToolsKeyCommand = new RelayCommand(_ => EditWheelKey("tools"));
        EditActionsKeyCommand = new RelayCommand(_ => EditWheelKey("actions"));
        ResetHotkeysCommand = new RelayCommand(_ => ResetHotkeys());

        BuildQuickPresets();
        RebuildPresetRows();
        ReloadGroups();
    }

    public IReadOnlyList<ConverterPageTab> PageTabs { get; }
    public IReadOnlyList<ConverterWheelTab> WheelTabs { get; }
    public ObservableCollection<ConverterGroup> Groups { get; } = new();
    public ObservableCollection<ConverterSector> Sectors { get; } = new();
    public ObservableCollection<ConverterPresetRow> QuickPresets { get; } = new();
    public ObservableCollection<ConverterPresetRow> CustomPresets { get; } = new();
    public ObservableCollection<ConverterToolItem> Tools { get; } = new();

    public ICommand ToggleFavoriteCommand { get; }
    public ICommand ToggleVisibleCommand { get; }
    public ICommand ResetWheelCommand { get; }
    public ICommand AddPresetCommand { get; }
    public ICommand EditPresetCommand { get; }
    public ICommand DeletePresetCommand { get; }
    public ICommand AddQuickPresetCommand { get; }
    public ICommand RefreshToolsCommand { get; }
    public ICommand InstallToolCommand { get; }
    public ICommand PickOutputFolderCommand { get; }
    public ICommand SetNextToSourceCommand { get; }
    public ICommand SetToFolderCommand { get; }
    public ICommand EditConvertKeyCommand { get; }
    public ICommand EditToolsKeyCommand { get; }
    public ICommand EditActionsKeyCommand { get; }
    public ICommand ResetHotkeysCommand { get; }

    public string ConvertKeyLabel => WheelHotkey.DisplayName(_settings.Converter.ConvertKey);
    public string ToolsKeyLabel => WheelHotkey.DisplayName(_settings.Converter.ToolsKey);
    public string ActionsKeyLabel => WheelHotkey.DisplayName(_settings.Converter.ActionsKey);

    public ConverterPageTab SelectedPageTab
    {
        get => _selectedPageTab;
        set
        {
            value ??= PageTabs[0];
            if (!Set(ref _selectedPageTab, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsWheelPage));
            OnPropertyChanged(nameof(IsTemplatesPage));
            OnPropertyChanged(nameof(IsQualityPage));
            OnPropertyChanged(nameof(IsToolsPage));
            OnPropertyChanged(nameof(IsResultsPage));

            if (value.Page == ConverterPage.Tools && Tools.Count == 0)
            {
                ReloadTools();
            }
        }
    }

    public ConverterWheelTab SelectedWheelTab
    {
        get => _selectedWheelTab;
        set
        {
            value ??= WheelTabs[0];
            if (!Set(ref _selectedWheelTab, value))
            {
                return;
            }

            ReloadGroups();
        }
    }

    public ConverterGroup? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (_rebuilding)
            {
                _selectedGroup = value;
                return;
            }

            if (!Set(ref _selectedGroup, value))
            {
                return;
            }

            ReloadSectors();
        }
    }

    public IReadOnlyList<ConverterSector> PreviewSectors
    {
        get => _previewSectors;
        private set => Set(ref _previewSectors, value);
    }

    public string PreviewTitle
    {
        get => _previewTitle;
        private set => Set(ref _previewTitle, value);
    }

    public string PreviewCount
    {
        get => _previewCount;
        private set => Set(ref _previewCount, value);
    }

    public bool IsWheelPage => _selectedPageTab.Page == ConverterPage.Wheel;
    public bool IsTemplatesPage => _selectedPageTab.Page == ConverterPage.Templates;
    public bool IsQualityPage => _selectedPageTab.Page == ConverterPage.Quality;
    public bool IsToolsPage => _selectedPageTab.Page == ConverterPage.Tools;
    public bool IsResultsPage => _selectedPageTab.Page == ConverterPage.Results;

    public bool IsEnabled
    {
        get => _settings.Converter.Enabled;
        set
        {
            if (_settings.Converter.Enabled == value)
            {
                return;
            }

            _settings.Converter.Enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EnabledLabel));
            OnPropertyChanged(nameof(EnabledHint));
            SaveNow();
        }
    }

    public string EnabledLabel => IsEnabled ? "Включен" : "Выключен";

    public string EnabledHint => IsEnabled
        ? "Зажмите ЛКМ на файле и нажмите настроенную горячую клавишу — появится круговое меню."
        : "Круговое меню отключено: настроенные горячие клавиши не перехватываются.";

    public int JpegQuality
    {
        get => _settings.Converter.JpegQuality;
        set
        {
            var clamped = Math.Clamp(value, 50, 100);
            if (_settings.Converter.JpegQuality == clamped)
            {
                return;
            }

            _settings.Converter.JpegQuality = clamped;
            OnPropertyChanged();
            SaveSoon();
        }
    }

    public int CompressQuality
    {
        get => _settings.Converter.CompressQuality;
        set
        {
            var clamped = Math.Clamp(value, 30, 95);
            if (_settings.Converter.CompressQuality == clamped)
            {
                return;
            }

            _settings.Converter.CompressQuality = clamped;
            OnPropertyChanged();
            SaveSoon();
        }
    }

    public int PdfDpi
    {
        get => _settings.Converter.PdfDpi;
        set
        {
            var clamped = Math.Clamp(value, 72, 600);
            if (_settings.Converter.PdfDpi == clamped)
            {
                return;
            }

            _settings.Converter.PdfDpi = clamped;
            OnPropertyChanged();
            SaveSoon();
        }
    }

    public string OutputDirectory
    {
        get => _settings.Converter.OutputDirectory;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (string.Equals(_settings.Converter.OutputDirectory, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _settings.Converter.OutputDirectory = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNextToSource));
            OnPropertyChanged(nameof(IsToFolder));
            SaveSoon();
        }
    }

    public bool RevealResult
    {
        get => _settings.Converter.RevealResult;
        set
        {
            if (_settings.Converter.RevealResult == value)
            {
                return;
            }

            _settings.Converter.RevealResult = value;
            OnPropertyChanged();
            SaveSoon();
        }
    }

    public bool IsNextToSource => string.IsNullOrWhiteSpace(OutputDirectory);
    public bool IsToFolder => !IsNextToSource;

    public bool HasSectors => PreviewSectors.Count > 0;
    public bool HasCustomPresets => CustomPresets.Count > 0;

    private void ReloadGroups()
    {
        _rebuilding = true;
        try
        {
            var previousGroup = _selectedGroup?.Key;
            var operations = BuildOperations();
            Groups.Clear();
            foreach (var group in ConverterCatalog.Groups)
            {
                var groupOperations = operations
                    .Where(operation => operation.Wheel == _selectedWheelTab.Key
                                        && operation.Group == group.Key)
                    .ToList();
                if (groupOperations.Count == 0)
                {
                    continue;
                }

                var visible = groupOperations.Count(operation =>
                    !_settings.Converter.HiddenOperations.Contains(operation.Id));
                Groups.Add(new ConverterGroup(group.Key, group.Name, group.Glyph)
                {
                    VisibleCount = visible,
                    TotalCount = groupOperations.Count,
                });
            }

            var nextGroup = Groups.FirstOrDefault(group => group.Key == previousGroup)
                            ?? Groups.FirstOrDefault();
            _selectedGroup = nextGroup;
            OnPropertyChanged(nameof(SelectedGroup));
        }
        finally
        {
            _rebuilding = false;
        }

        ReloadSectors();
    }

    private void ReloadSectors()
    {
        BuildSectors();
    }

    private void BuildSectors()
    {
        if (_selectedGroup is null)
        {
            Sectors.Clear();
            PreviewSectors = Array.Empty<ConverterSector>();
            PreviewTitle = "Нет секторов";
            PreviewCount = "0 / 0";
            OnPropertyChanged(nameof(HasSectors));
            return;
        }

        var favorites = _settings.Converter.FavoriteOperations;
        var definitions = BuildOperations()
            .Where(operation => operation.Wheel == _selectedWheelTab.Key
                                && operation.Group == _selectedGroup.Key)
            .Select((operation, index) => (Operation: operation, Index: index))
            .OrderBy(item =>
            {
                var favoriteIndex = favorites.IndexOf(item.Operation.Id);
                return favoriteIndex < 0 ? int.MaxValue : favoriteIndex;
            })
            .ThenBy(item => item.Index)
            .Select(item => item.Operation)
            .ToList();

        var sectors = definitions.Select(definition => new ConverterSector
        {
            Id = definition.Id,
            Label = definition.Label,
            Subtitle = definition.Subtitle ?? string.Empty,
            Glyph = definition.Glyph,
            Wheel = definition.Wheel,
            Group = definition.Group,
            IsFormat = definition.IsFormat,
            IsCustom = definition.Id.StartsWith("preset.", StringComparison.Ordinal),
            IsFavorite = favorites.Contains(definition.Id),
            IsVisible = !_settings.Converter.HiddenOperations.Contains(definition.Id),
        }).ToList();

        Sectors.Clear();
        foreach (var sector in sectors)
        {
            Sectors.Add(sector);
        }

        var visible = sectors.Where(sector => sector.IsVisible).ToList();
        PreviewSectors = visible;
        PreviewTitle = _selectedGroup.Name;
        PreviewCount = $"{visible.Count} / {definitions.Count}";
        OnPropertyChanged(nameof(HasSectors));
        UpdateGroupCounts();
    }

    private void UpdateGroupCounts()
    {
        var operations = BuildOperations();
        foreach (var group in Groups)
        {
            var groupOperations = operations
                .Where(operation => operation.Wheel == _selectedWheelTab.Key
                                    && operation.Group == group.Key)
                .ToList();
            group.TotalCount = groupOperations.Count;
            group.VisibleCount = groupOperations.Count(operation =>
                !_settings.Converter.HiddenOperations.Contains(operation.Id));
        }
    }

    private List<ConverterOperationDef> BuildOperations()
    {
        var operations = _baseOperations.ToList();
        foreach (var preset in _settings.Converter.Presets)
        {
            var group = preset.Kind switch
            {
                ConverterPresetKind.Video => ConverterCatalog.Video,
                ConverterPresetKind.Audio => ConverterCatalog.Audio,
                _ => ConverterCatalog.Images,
            };
            var wheel = preset.Format == ConverterPreset.SameFormat ? "tools" : "convert";
            var glyph = preset.Kind switch
            {
                ConverterPresetKind.Video => "\uE714",
                ConverterPresetKind.Audio => "\uE8D6",
                _ => "\uE91B",
            };
            operations.Add(new ConverterOperationDef(
                "preset." + preset.Id,
                wheel,
                group,
                PresetLabel(preset),
                PresetSummary(preset),
                glyph));
        }

        return operations;
    }

    private void ToggleFavorite(ConverterSector? sector)
    {
        if (sector is null)
        {
            return;
        }

        var favorites = _settings.Converter.FavoriteOperations;
        if (favorites.Contains(sector.Id))
        {
            favorites.Remove(sector.Id);
        }
        else
        {
            favorites.Add(sector.Id);
            _settings.Converter.HiddenOperations.Remove(sector.Id);
        }

        SaveNow();
        ReloadGroups();
    }

    private void ToggleVisible(ConverterSector? sector)
    {
        if (sector is null)
        {
            return;
        }

        var hidden = _settings.Converter.HiddenOperations;
        if (hidden.Contains(sector.Id))
        {
            hidden.Remove(sector.Id);
        }
        else
        {
            hidden.Add(sector.Id);
            _settings.Converter.FavoriteOperations.Remove(sector.Id);
        }

        SaveNow();
        ReloadGroups();
    }

    private void ResetWheel()
    {
        _settings.Converter.HiddenOperations.Clear();
        _settings.Converter.FavoriteOperations.Clear();
        SaveNow();
        ReloadGroups();
    }

    private void EditWheelKey(string wheel)
    {
        var current = wheel switch
        {
            "convert" => _settings.Converter.ConvertKey,
            "tools" => _settings.Converter.ToolsKey,
            _ => _settings.Converter.ActionsKey,
        };

        var dialog = new WheelKeyCaptureDialog(current);
        var owner = Application.Current?.MainWindow;
        if (owner is not null && owner.IsVisible && owner.WindowState != WindowState.Minimized)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Topmost = true;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var key = WheelHotkey.NormalizeOrDefault(dialog.Result, WheelHotkey.None);

        // If the key is already used by another wheel, swap the two assignments.
        if (key != WheelHotkey.None
            && wheel != "convert"
            && string.Equals(_settings.Converter.ConvertKey, key, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Converter.ConvertKey = current;
        }
        else if (key != WheelHotkey.None
                 && wheel != "tools"
                 && string.Equals(_settings.Converter.ToolsKey, key, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Converter.ToolsKey = current;
        }
        else if (key != WheelHotkey.None
                 && wheel != "actions"
                 && string.Equals(_settings.Converter.ActionsKey, key, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Converter.ActionsKey = current;
        }

        switch (wheel)
        {
            case "convert":
                _settings.Converter.ConvertKey = key;
                break;
            case "tools":
                _settings.Converter.ToolsKey = key;
                break;
            default:
                _settings.Converter.ActionsKey = key;
                break;
        }

        _settings.Converter.Normalize();
        RefreshHotkeyUi();
        SaveNow();
    }

    private void ResetHotkeys()
    {
        _settings.Converter.ConvertKey = WheelHotkey.DefaultConvert;
        _settings.Converter.ToolsKey = WheelHotkey.DefaultTools;
        _settings.Converter.ActionsKey = WheelHotkey.DefaultActions;
        _settings.Converter.Normalize();
        RefreshHotkeyUi();
        SaveNow();
    }

    private void RefreshHotkeyUi()
    {
        WheelTabs[0].Shortcut = _settings.Converter.ConvertKey;
        WheelTabs[1].Shortcut = _settings.Converter.ToolsKey;
        WheelTabs[2].Shortcut = _settings.Converter.ActionsKey;
        OnPropertyChanged(nameof(ConvertKeyLabel));
        OnPropertyChanged(nameof(ToolsKeyLabel));
        OnPropertyChanged(nameof(ActionsKeyLabel));
    }

    private void BuildQuickPresets()
    {
        var templates = new[]
        {
            new ConverterPreset
            {
                Name = "Для интернета 1920",
                Kind = ConverterPresetKind.Image,
                Format = "jpg",
                Quality = 80,
                MaxSide = 1920,
                StripMetadata = true,
            },
            new ConverterPreset
            {
                Name = "WebP 1280",
                Kind = ConverterPresetKind.Image,
                Format = "webp",
                Quality = 75,
                MaxSide = 1280,
            },
            new ConverterPreset
            {
                Name = "Половина размера",
                Kind = ConverterPresetKind.Image,
                Format = ConverterPreset.SameFormat,
                Quality = 90,
                Percent = 50,
            },
            new ConverterPreset
            {
                Name = "MP4 компактный",
                Kind = ConverterPresetKind.Video,
                Format = "mp4",
                Height = 720,
                VideoQuality = ConverterVideoQuality.Small,
            },
            new ConverterPreset
            {
                Name = "MP3 128k",
                Kind = ConverterPresetKind.Audio,
                Format = "mp3",
                Bitrate = 128,
            },
        };

        QuickPresets.Clear();
        foreach (var preset in templates)
        {
            QuickPresets.Add(ToRow(preset));
        }
    }

    private void RebuildPresetRows()
    {
        CustomPresets.Clear();
        foreach (var preset in _settings.Converter.Presets)
        {
            CustomPresets.Add(ToRow(preset));
        }

        OnPropertyChanged(nameof(HasCustomPresets));
    }

    private static ConverterPresetRow ToRow(ConverterPreset preset) => new()
    {
        Preset = preset,
        Name = string.IsNullOrWhiteSpace(preset.Name) ? PresetSummary(preset) : preset.Name,
        Summary = string.IsNullOrWhiteSpace(preset.Name) ? string.Empty : PresetSummary(preset),
        Wheel = preset.Format == ConverterPreset.SameFormat ? "Инструменты" : "Конвертация",
        Glyph = preset.Kind switch
        {
            ConverterPresetKind.Video => "\uE714",
            ConverterPresetKind.Audio => "\uE8D6",
            _ => "\uE91B",
        },
    };

    private void AddQuickPreset(ConverterPresetRow? row)
    {
        if (row is null)
        {
            return;
        }

        var clone = ClonePreset(row.Preset);
        clone.Id = Guid.NewGuid().ToString("N")[..10];
        clone.Name = row.Preset.Name;
        if (_settings.Converter.Presets.Any(existing =>
                existing.Kind == clone.Kind
                && string.Equals(existing.Name, clone.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.Format, clone.Format, StringComparison.OrdinalIgnoreCase)
                && existing.Quality == clone.Quality
                && existing.MaxSide == clone.MaxSide
                && existing.Percent == clone.Percent
                && existing.Height == clone.Height
                && existing.VideoQuality == clone.VideoQuality
                && existing.Bitrate == clone.Bitrate
                && existing.Grayscale == clone.Grayscale
                && existing.StripMetadata == clone.StripMetadata
                && existing.Mute == clone.Mute))
        {
            return;
        }

        _settings.Converter.Presets.Add(clone);
        SaveNow();
        RebuildPresetRows();
        ReloadGroups();
    }

    private void EditPreset(ConverterPresetRow? row)
    {
        var existing = row?.Preset;
        var dialog = new ConverterPresetDialog(existing)
        {
            Owner = Application.Current?.MainWindow,
        };
        if (dialog.ShowDialog() != true || dialog.Result is null)
        {
            return;
        }

        var index = existing is null
            ? -1
            : _settings.Converter.Presets.IndexOf(existing);
        if (index >= 0)
        {
            _settings.Converter.Presets[index] = dialog.Result;
        }
        else
        {
            _settings.Converter.Presets.Add(dialog.Result);
        }

        SaveNow();
        RebuildPresetRows();
        ReloadGroups();
    }

    private void DeletePreset(ConverterPresetRow? row)
    {
        if (row is null)
        {
            return;
        }

        var answer = ZocMessageBox.Show(
            $"Удалить шаблон «{row.Name}»?",
            "Шаблоны",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _settings.Converter.Presets.Remove(row.Preset);
        _settings.Converter.HiddenOperations.Remove("preset." + row.Preset.Id);
        _settings.Converter.FavoriteOperations.Remove("preset." + row.Preset.Id);
        SaveNow();
        RebuildPresetRows();
        ReloadGroups();
    }

    private static ConverterPreset ClonePreset(ConverterPreset preset) => new()
    {
        Id = preset.Id,
        Name = preset.Name,
        Kind = preset.Kind,
        Format = preset.Format,
        Quality = preset.Quality,
        MaxSide = preset.MaxSide,
        Percent = preset.Percent,
        Grayscale = preset.Grayscale,
        StripMetadata = preset.StripMetadata,
        Height = preset.Height,
        VideoQuality = preset.VideoQuality,
        Mute = preset.Mute,
        Bitrate = preset.Bitrate,
    };

    public static string PresetLabel(ConverterPreset preset) =>
        string.IsNullOrWhiteSpace(preset.Name) ? PresetSummary(preset) : preset.Name;

    public static string PresetWheelName(ConverterPreset preset) =>
        preset.Format == ConverterPreset.SameFormat
            ? "\u0418\u043d\u0441\u0442\u0440\u0443\u043c\u0435\u043d\u0442\u044b"
            : "\u041a\u043e\u043d\u0432\u0435\u0440\u0442\u0430\u0446\u0438\u044f";

    public static string PresetSummary(ConverterPreset preset)
    {
        var format = string.IsNullOrWhiteSpace(preset.Format) ? "jpg" : preset.Format;
        var parts = new List<string>
        {
            format == ConverterPreset.SameFormat
                ? "тот же формат"
                : format.ToUpperInvariant(),
        };

        switch (preset.Kind)
        {
            case ConverterPresetKind.Image:
                if (!IsLossless(format))
                {
                    parts.Add($"качество {preset.Quality}");
                }

                if (preset.MaxSide is { } maxSide)
                {
                    parts.Add($"макс. {maxSide} px");
                }
                else if (preset.Percent is { } percent)
                {
                    parts.Add($"{percent} %");
                }

                if (preset.Grayscale)
                {
                    parts.Add("оттенки серого");
                }

                if (preset.StripMetadata)
                {
                    parts.Add("без метаданных");
                }

                break;
            case ConverterPresetKind.Video:
                parts.Add(preset.Height is { } height ? $"{height}p" : "исходный размер");
                parts.Add(preset.VideoQuality switch
                {
                    ConverterVideoQuality.High => "высокое качество",
                    ConverterVideoQuality.Small => "маленький файл",
                    _ => "среднее качество",
                });
                if (preset.Mute)
                {
                    parts.Add("без звука");
                }

                break;
            default:
                if (!IsLossless(format))
                {
                    parts.Add($"{preset.Bitrate} кбит/с");
                }

                break;
        }

        return string.Join(" · ", parts);
    }

    private static bool IsLossless(string format) =>
        string.Equals(format, "png", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "flac", StringComparison.OrdinalIgnoreCase);

    private void ReloadTools()
    {
        Tools.Clear();
        _tools.Refresh();
        foreach (var tool in Enum.GetValues<ConverterTool>())
        {
            var path = _tools.Find(tool);
            var bundled = _tools.IsBundled(tool);
            Tools.Add(new ConverterToolItem
            {
                Tool = tool,
                Name = ConverterToolLocator.DisplayName(tool),
                Description = ConverterToolLocator.Description(tool),
                Status = path is null ? "отсутствует" : bundled ? "в комплекте" : "найдено",
                Glyph = tool switch
                {
                    ConverterTool.Ffmpeg => "\uE714",
                    ConverterTool.Pandoc => "\uE8A5",
                    _ => "\uE80A",
                },
                IsInstalled = path is not null,
                InstallId = ConverterToolLocator.InstallId(tool),
            });
        }
    }

    private void RefreshTools()
    {
        if (Tools.Any(tool => tool.IsBusy))
        {
            return;
        }

        ReloadTools();
    }

    private async Task InstallToolAsync(ConverterToolItem? item)
    {
        if (item is null || item.IsInstalled || item.IsBusy)
        {
            return;
        }

        item.IsBusy = true;
        item.Status = "подготовка…";
        var progress = new Progress<string>(text => item.Status = text);
        try
        {
            await ConverterInstaller.InstallAsync(item.Tool, progress);
            _tools.Refresh();
            var path = _tools.Find(item.Tool);
            if (path is null)
            {
                item.IsBusy = false;
                item.Status = "не найдено";
                ZocMessageBox.Show(
                    $"{item.Name} установлен, но ZOC не смог найти его автоматически.\n"
                    + "Перезапустите ZOC или укажите программу в PATH.",
                    "Доп. программы",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            ReloadTools();
        }
        catch (Exception ex)
        {
            item.IsBusy = false;
            item.Status = "ошибка";
            ZocMessageBox.Show(
                "Не удалось установить " + item.Name + ":\n" + ex.Message,
                "Доп. программы",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void PickOutputFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Папка результатов",
            InitialDirectory = Directory.Exists(OutputDirectory) ? OutputDirectory : "",
        };
        var owner = Application.Current?.MainWindow;
        if (dialog.ShowDialog(owner) == true)
        {
            OutputDirectory = dialog.FolderName;
        }
    }

    private void SetNextToSource()
    {
        OutputDirectory = string.Empty;
    }

    private void SaveSoon()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        _settings.Converter.Normalize();
        SettingsStore.Save(_settings);
    }
}


