using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class GameOptRow : ObservableObject
{
    private bool _isChecked = true;
    private string _name;
    private string _mode;
    private string _status;

    public GameOptRow(GameServerDef definition)
    {
        Id = "builtin:" + definition.Name.ToLowerInvariant();
        _name = definition.Name;
        Kind = InferKind(definition.Name);
        Note = definition.Note;
        Path = string.Empty;
        ExcludeDomains = definition.ExcludeDomains.ToList();
        _mode = definition.Exclude ? "исключение" : "обход";
        _status = definition.Exclude ? "исключена из обхода" : "не проверялась";
        IsBuiltIn = true;

        Addresses = new ObservableCollection<GameAddressRecord>();
        foreach (var host in definition.Endpoints.Select(ToHost).Where(host => host is not null))
        {
            if (Addresses.Any(item => item.Value.Equals(host, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            Addresses.Add(new GameAddressRecord
            {
                Value = host!,
                Automatic = true,
                Source = "встроено",
            });
        }

        Attach();
    }

    public GameOptRow(GameServiceRecord record)
    {
        Id = record.Id;
        _name = record.Name;
        Kind = string.IsNullOrWhiteSpace(record.Kind) ? "service" : record.Kind;
        Note = record.Note;
        Path = record.Path;
        ExcludeDomains = record.ExcludeDomains?.ToList() ?? new List<string>();
        _mode = record.Mode == "исключение" ? "исключение" : "обход";
        _status = _mode == "исключение" ? "исключена из обхода" : "не проверялась";
        IsBuiltIn = record.Id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase);

        Addresses = new ObservableCollection<GameAddressRecord>(
            (record.Addresses ?? new List<GameAddressRecord>())
                .Where(item => !string.IsNullOrWhiteSpace(item.Value))
                .Select(item => new GameAddressRecord
                {
                    Value = item.Value.Trim(),
                    Automatic = item.Automatic,
                    Source = item.Source ?? string.Empty,
                }));

        Attach();
    }

    public string Id { get; }
    public bool IsBuiltIn { get; }
    public string Kind { get; }
    public string Note { get; private set; }
    public string Path { get; }
    public List<string> ExcludeDomains { get; }
    public ObservableCollection<GameAddressRecord> Addresses { get; }

    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value))
            {
                OnPropertyChanged(nameof(Name));
            }
        }
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (Set(ref _isChecked, value))
            {
                Changed?.Invoke();
            }
        }
    }

    public string Mode
    {
        get => _mode;
        set
        {
            if (Set(ref _mode, value))
            {
                Changed?.Invoke();
            }
        }
    }

    public string Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public int AddressCount => Addresses.Count;

    public IReadOnlyList<string> Hosts => Addresses
        .Select(item => AddressService.Normalize(item.Value))
        .Where(value => value.Length > 0 && AddressService.Classify(value) != "invalid")
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public Brush StatusBrush => ThemeBrushes.Get(
        Status.StartsWith("добавлен", StringComparison.OrdinalIgnoreCase)
            ? "SuccessBrush"
            : Status.StartsWith("исключ", StringComparison.OrdinalIgnoreCase)
                ? "MutedBrush"
                : "MutedBrush");

    public event Action? Changed;

    public GameServiceRecord ToRecord() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Mode = Mode,
        Note = Note,
        Path = Path,
        Addresses = Addresses
            .Select(item => new GameAddressRecord
            {
                Value = item.Value,
                Automatic = item.Automatic,
                Source = item.Source,
            })
            .ToList(),
        ExcludeDomains = ExcludeDomains.ToList(),
    };

    public void ApplyRecord(GameServiceRecord record)
    {
        if (!IsBuiltIn && !string.IsNullOrWhiteSpace(record.Name))
        {
            Name = record.Name.Trim();
        }

        Mode = record.Mode == "исключение" ? "исключение" : "обход";

        Addresses.Clear();
        foreach (var address in record.Addresses ?? new List<GameAddressRecord>())
        {
            if (string.IsNullOrWhiteSpace(address.Value))
            {
                continue;
            }

            Addresses.Add(new GameAddressRecord
            {
                Value = address.Value.Trim(),
                Automatic = address.Automatic,
                Source = address.Source ?? string.Empty,
            });
        }

        Status = Mode == "исключение" ? "исключена из обхода" : "изменена";
    }

    public void AddAddresses(IEnumerable<GameAddressRecord> addresses)
    {
        var seen = new HashSet<string>(
            Addresses.Select(item => AddressService.Normalize(item.Value)),
            StringComparer.OrdinalIgnoreCase);
        var added = 0;

        foreach (var address in addresses)
        {
            var value = AddressService.Normalize(address.Value);
            if (value.Length == 0 || !seen.Add(value))
            {
                continue;
            }

            Addresses.Add(new GameAddressRecord
            {
                Value = value,
                Automatic = address.Automatic,
                Source = address.Source ?? string.Empty,
            });
            added++;
        }

        if (added > 0)
        {
            Status = "адреса обновлены";
        }
    }

    private void Attach()
    {
        Addresses.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AddressCount));
            OnPropertyChanged(nameof(Hosts));
            Changed?.Invoke();
        };
    }

    private static string? ToHost(string endpoint)
    {
        var value = AddressService.Normalize(endpoint);
        if (value.Length == 0)
        {
            return null;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        return AddressService.Classify(value) is "domain" or "ip" or "cidr"
            ? value
            : null;
    }

    private static string InferKind(string name) =>
        name is "YouTube" or "Discord" or "GitHub" or "Twitch" or "Google" or "Cloudflare" or "Instagram" or "Steam"
            ? "service"
            : "game";
}
