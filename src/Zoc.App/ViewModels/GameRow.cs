using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class GameRow : ObservableObject
{
    private ImageSource? _cover;
    private bool _isBypassActive;
    private string _name = string.Empty;
    private string _coverPath = string.Empty;
    private string _launchArguments = string.Empty;
    private bool _isFavorite;
    private string _coopStatus = string.Empty;
    private IReadOnlyList<CoopModInfo> _coopMods = Array.Empty<CoopModInfo>();
    private string _modsStatus = string.Empty;
    private string _modsSources = string.Empty;
    private bool _modsThunderstore;
    private bool _modsNexus;
    private bool _isAddressSearching;

    public GameRow(GameEntry game)
    {
        Game = game;
    }

    public GameEntry Game { get; }
    public string Id => Game.Id;
    public string Launcher => Game.Launcher;

    public string Name
    {
        get => string.IsNullOrWhiteSpace(_name) ? Game.Name : _name;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (string.Equals(_name, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _name = normalized;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(NameOverride));
            OnPropertyChanged(nameof(Initial));
        }
    }

    public string NameOverride => _name;

    public string LauncherLabel => Game.Launcher switch
    {
        "steam" => "Steam",
        "epic" => "Epic Games",
        "gog" => "GOG",
        "xbox" => "Xbox",
        "battlenet" => "Battle.net",
        "ubisoft" => "Ubisoft",
        "custom" => "Вручную",
        _ => Game.Launcher,
    };
    public bool IsCustom => Game.Launcher == "custom";
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    public string CoverPath
    {
        get => _coverPath;
        set => Set(ref _coverPath, value ?? string.Empty);
    }

    public string LaunchArguments
    {
        get => _launchArguments;
        set => Set(ref _launchArguments, value ?? string.Empty);
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set => Set(ref _isFavorite, value);
    }

    public ImageSource? Cover
    {
        get => _cover;
        set => Set(ref _cover, value);
    }

    public bool IsBypassActive
    {
        get => _isBypassActive;
        set => Set(ref _isBypassActive, value);
    }

    public bool IsAddressSearching
    {
        get => _isAddressSearching;
        set
        {
            if (Set(ref _isAddressSearching, value))
            {
                OnPropertyChanged(nameof(AddressSearchText));
            }
        }
    }

    public string AddressSearchText => _isAddressSearching ? "поиск адресов…" : string.Empty;

    public IReadOnlyList<CoopModInfo> CoopMods => _coopMods;

    public string CoopStatus => _coopStatus;

    public bool HasCoopMods => _coopStatus == "found" && _coopMods.Count > 0;

    public string CoopBadgeText => _coopStatus switch
    {
        "found" => "CO-OP моды найдены",
        "notfound" => "CO-OP модов нет",
        _ => string.Empty,
    };

    public string CoopHint => _coopStatus switch
    {
        "found" => $"Найдено кооп-модов: {_coopMods.Count}. ПКМ → «Запустить с CO-OP»",
        "notfound" => "На coopanything.app кооп-мод для этой игры не найден.",
        _ => string.Empty,
    };

    public void ApplyCoop(IReadOnlyList<CoopModInfo> mods, bool catalogLoaded)
    {
        _coopMods = catalogLoaded
            ? mods.Where(mod => !mod.IsGap)
                .OrderByDescending(mod => mod.CoopPct)
                .ThenBy(mod => mod.Project, StringComparer.CurrentCultureIgnoreCase)
                .ToList()
            : Array.Empty<CoopModInfo>();

        _coopStatus = !catalogLoaded
            ? string.Empty
            : _coopMods.Count > 0 ? "found" : "notfound";

        OnPropertyChanged(nameof(CoopMods));
        OnPropertyChanged(nameof(CoopStatus));
        OnPropertyChanged(nameof(HasCoopMods));
        OnPropertyChanged(nameof(CoopBadgeText));
        OnPropertyChanged(nameof(CoopHint));
    }

    public string ModsStatus => _modsStatus;

    public bool HasMods => _modsThunderstore || _modsNexus;

    public string ModsBadgeText => _modsStatus switch
    {
        "all" => "Все моды найдены",
        "thunderstore" => "Моды есть на ThunderStore",
        "nexus" => "Моды есть на NexusMods",
        "notfound" => "Моды не найдены",
        "key" => "Nexus недоступен",
        _ => string.Empty,
    };

    public string ModsHint => _modsStatus switch
    {
        "all" => $"Моды есть: {_modsSources}. ПКМ → «Моды»",
        "thunderstore" => $"Моды есть: {_modsSources}. ПКМ → «Моды»",
        "nexus" => $"Моды есть: {_modsSources}. ПКМ → «Моды»",
        "notfound" => "Моды не найдены. Проверьте Thunderstore и Nexus.",
        "key" => "Не удалось проверить Nexus. Откройте «Моды» и повторите поиск — ключ не нужен.",
        _ => string.Empty,
    };

    public void ApplyModsStatus(bool thunderstore, bool nexus, bool needsNexusKey = false)
    {
        _modsThunderstore = thunderstore;
        _modsNexus = nexus;
        _modsStatus = thunderstore && nexus
            ? "all"
            : thunderstore
                ? "thunderstore"
                : nexus
                    ? "nexus"
                    : needsNexusKey ? "key" : "notfound";
        _modsSources = string.Join(", ", new[]
        {
            thunderstore ? "Thunderstore" : null,
            nexus ? "Nexus Mods" : null,
        }.Where(value => value is not null));

        OnPropertyChanged(nameof(ModsStatus));
        OnPropertyChanged(nameof(HasMods));
        OnPropertyChanged(nameof(ModsBadgeText));
        OnPropertyChanged(nameof(ModsHint));
    }
}
