using System;
using System.Threading.Tasks;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class ModCatalogRow : ObservableObject
{
    private bool _isChecked;
    private bool _isInstalled;
    private ImageSource? _icon;

    public ModCatalogRow(ModCatalogItem item)
    {
        Item = item;
    }

    public ModCatalogItem Item { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set => Set(ref _isChecked, value);
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (Set(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(InstalledLabel));
            }
        }
    }

    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (Set(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => _icon is not null;
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    public string Name => Item.Name;
    public string Author => Item.Author;
    public string Description => Item.Description;
    public string Version => Item.Version;
    public string Category => Item.Category;
    public string SourceLabel => Item.SourceLabel;
    public string DownloadsLabel => Item.DownloadsLabel;
    public string RatingLabel => Item.RatingLabel;
    public string SizeLabel => Item.SizeLabel;
    public string UpdatedLabel => Item.UpdatedLabel;
    public string UpdatedInfo => string.IsNullOrWhiteSpace(Item.UpdatedLabel)
        ? string.Empty
        : " · обновлён " + Item.UpdatedLabel;
    public string InstalledLabel => IsInstalled ? "установлен" : "";

    public async Task LoadIconAsync()
    {
        if (Icon is not null || string.IsNullOrWhiteSpace(Item.IconUrl))
        {
            return;
        }

        var icon = await ModIconLoader.LoadAsync(Item.IconUrl);
        if (icon is not null)
        {
            Icon = icon;
        }
    }
}

public sealed class DependencyRow : ObservableObject
{
    private ImageSource? _icon;

    public DependencyRow(ModPlanItem planItem)
    {
        PlanItem = planItem;
    }

    public ModPlanItem PlanItem { get; }
    public ModCatalogItem Item => PlanItem.Item;
    public string Name => Item.Name;
    public string Author => Item.Author;
    public string VersionLabel => string.IsNullOrWhiteSpace(Item.Version) ? "—" : Item.Version;
    public string SourceLabel => Item.SourceLabel;
    public bool IsDependency => PlanItem.IsDependency;
    public bool IsMain => !PlanItem.IsDependency;
    public bool IsInstalled => PlanItem.IsInstalled;

    public bool IsSelected
    {
        get => PlanItem.IsSelected;
        set
        {
            if (PlanItem.IsSelected == value)
            {
                return;
            }

            PlanItem.IsSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public string StatusLabel => !PlanItem.IsSelected
        ? "пропустить"
        : PlanItem.Manual
            ? PlanItem.IsDependency ? "зависимость · вручную" : "вручную · Nexus"
            : PlanItem.IsInstalled
                ? "уже установлен"
                : PlanItem.IsDependency ? "зависимость · будет скачан" : "будет скачан";

    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (Set(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => _icon is not null;

    public async Task LoadIconAsync()
    {
        if (Icon is not null || string.IsNullOrWhiteSpace(Item.IconUrl))
        {
            return;
        }

        var icon = await ModIconLoader.LoadAsync(Item.IconUrl);
        if (icon is not null)
        {
            Icon = icon;
        }
    }
}

public sealed class CoopModRow : ObservableObject
{
    private bool _isInstalled;
    private bool _isDefault;

    public CoopModRow(CoopModInfo mod, bool isInstalled, bool isDefault)
    {
        Mod = mod;
        _isInstalled = isInstalled;
        _isDefault = isDefault;
    }

    public CoopModInfo Mod { get; }

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (Set(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
            }
        }
    }

    public bool IsDefault
    {
        get => _isDefault;
        set
        {
            if (Set(ref _isDefault, value))
            {
                OnPropertyChanged(nameof(DefaultLabel));
                OnPropertyChanged(nameof(DefaultButtonLabel));
            }
        }
    }

    public string Project => Mod.Project;
    public string KindShort => Mod.KindShort;
    public string StageLabel => Mod.StageLabel;
    public string VersionLabel => Mod.VersionLabel;
    public string Toolchain => Mod.Toolchain ?? string.Empty;
    public string CoopLabel => Mod.CoopLabel;
    public int CoopPct => Mod.CoopPct;
    public string StatusLabel => IsInstalled ? "Готов к запуску" : "Не скачан";
    public string DefaultLabel => IsDefault ? "По умолчанию" : string.Empty;
    public string DefaultButtonLabel => IsDefault ? "По умолчанию" : "Сделать по умолчанию";
}

public sealed class InstalledModRow : ObservableObject
{
    private readonly Action<InstalledModRow, bool> _enabledChanged;
    private bool _isChecked;
    private bool _isConflict;
    private ImageSource? _icon;

    public InstalledModRow(InstalledMod mod, Action<InstalledModRow, bool> enabledChanged)
    {
        Mod = mod;
        _enabledChanged = enabledChanged;
    }

    public InstalledMod Mod { get; }

    public bool IsConflict
    {
        get => _isConflict;
        set => Set(ref _isConflict, value);
    }

    public bool IsChecked
    {
        get => _isChecked;
        set => Set(ref _isChecked, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (Set(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => _icon is not null;
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    public bool Enabled
    {
        get => Mod.Enabled;
        set
        {
            if (Mod.Enabled == value)
            {
                return;
            }

            Mod.Enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusLabel));
            _enabledChanged(this, value);
        }
    }

    public string Name => Mod.Name;
    public string Author => Mod.Author;
    public string VersionLabel => Mod.VersionLabel;
    public string SourceLabel => Mod.SourceLabel;
    public string SizeLabel => Mod.SizeLabel;
    public string StatusLabel => Mod.Enabled ? "включён" : "отключён";

    public void RefreshEnabled()
    {
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(StatusLabel));
    }

    public async Task LoadIconAsync()
    {
        if (Icon is not null || string.IsNullOrWhiteSpace(Mod.IconUrl))
        {
            return;
        }

        var icon = await ModIconLoader.LoadAsync(Mod.IconUrl);
        if (icon is not null)
        {
            Icon = icon;
        }
    }
}
