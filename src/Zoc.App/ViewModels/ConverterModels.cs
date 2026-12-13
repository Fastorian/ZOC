using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public enum ConverterPage
{
    Wheel,
    Templates,
    Quality,
    Tools,
    Results,
}

public sealed class ConverterPageTab
{
    public ConverterPageTab(ConverterPage page, string title)
    {
        Page = page;
        Title = title;
    }

    public ConverterPage Page { get; }
    public string Title { get; }
}

public sealed class ConverterWheelTab : ObservableObject
{
    private string _shortcut;

    public ConverterWheelTab(string key, string title, string shortcut)
    {
        Key = key;
        Title = title;
        _shortcut = shortcut;
    }

    public string Key { get; }
    public string Title { get; }

    public string Shortcut
    {
        get => _shortcut;
        set
        {
            if (Set(ref _shortcut, value))
            {
                OnPropertyChanged(nameof(Display));
            }
        }
    }

    public string Display => $"{Title} · {WheelHotkey.DisplayName(Shortcut)}";
}

public sealed class ConverterGroup : ObservableObject
{
    private int _visibleCount;
    private int _totalCount;

    public ConverterGroup(string key, string name, string glyph)
    {
        Key = key;
        Name = name;
        Glyph = glyph;
    }

    public string Key { get; }
    public string Name { get; }
    public string Glyph { get; }

    public int VisibleCount
    {
        get => _visibleCount;
        set => Set(ref _visibleCount, value);
    }

    public int TotalCount
    {
        get => _totalCount;
        set => Set(ref _totalCount, value);
    }
}

public sealed class ConverterSector
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public string Subtitle { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string Wheel { get; init; } = "convert";
    public string Group { get; init; } = "images";
    public bool IsFormat { get; init; }
    public bool IsCustom { get; init; }
    public bool IsFavorite { get; set; }
    public bool IsVisible { get; set; } = true;
}

public sealed class ConverterToolItem : ObservableObject
{
    private string _status = "";
    private bool _isInstalled;
    private bool _isBusy;

    public required ConverterTool Tool { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string Glyph { get; init; } = "";
    public string InstallId { get; init; } = "";

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (!Set(ref _isInstalled, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(ShowInstallButton));
            OnPropertyChanged(nameof(IsInstallEnabled));
            OnPropertyChanged(nameof(ActionText));
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!Set(ref _isBusy, value))
            {
                return;
            }

            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(ShowInstallButton));
            OnPropertyChanged(nameof(IsInstallEnabled));
            OnPropertyChanged(nameof(ActionText));
        }
    }

    public bool CanInstall => !IsInstalled && !IsBusy;
    public bool ShowInstallButton => !IsInstalled;
    public bool IsInstallEnabled => !IsBusy;
    public string ActionText => IsBusy ? "Установка…" : IsInstalled ? "" : "Установить";
}

public sealed class ConverterPresetRow
{
    public required Zoc.Core.ConverterPreset Preset { get; init; }
    public required string Name { get; init; }
    public required string Summary { get; init; }
    public required string Wheel { get; init; }
    public required string Glyph { get; init; }
}

public sealed record ConverterOperationDef(
    string Id,
    string Wheel,
    string Group,
    string Label,
    string? Subtitle,
    string Glyph,
    bool IsFormat = false);


