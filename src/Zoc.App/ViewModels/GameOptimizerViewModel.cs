using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Автооптимизация игр: адреса, Game Filter и IPSet для выбранных сервисов.</summary>
public sealed class GameOptimizerViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private ZapretService _zapret;

    private string _optSummary = string.Empty;
    private string _optimizeButtonText = "⚡  Применить адреса в Zapret";
    private bool _optimizeEnabled;
    private string _serviceName = string.Empty;
    private string _serviceUrl = string.Empty;
    private CancellationTokenSource? _findCts;

    public GameOptimizerViewModel(AppSettings settings, Journal journal)
    {
        _settings = settings;
        _journal = journal;
        _zapret = new ZapretService(settings.ZapretDir);

        MigrateLegacyCustomGames();

        OptimizeGames = new ObservableCollection<GameOptRow>();
        var hidden = new HashSet<string>(settings.GameHiddenServices, StringComparer.OrdinalIgnoreCase);

        foreach (var definition in GameCatalog.Servers)
        {
            var row = new GameOptRow(definition);
            if (hidden.Contains(row.Id))
            {
                continue;
            }

            if (settings.GameServiceOverrides.TryGetValue(row.Id, out var record))
            {
                row.ApplyRecord(record);
            }

            AttachRow(row);
            OptimizeGames.Add(row);
        }

        foreach (var record in settings.GameCustomServices)
        {
            if (string.IsNullOrWhiteSpace(record.Id) || string.IsNullOrWhiteSpace(record.Name))
            {
                continue;
            }

            var row = new GameOptRow(record) { Status = "добавлена вручную" };
            AttachRow(row);
            OptimizeGames.Add(row);
        }

        OptimizeGamesCommand = new AsyncRelayCommand(OptimizeGamesAsync, onError: ReportError);
        ToggleGameModeCommand = new RelayCommand(parameter =>
        {
            if (parameter is GameOptRow row)
            {
                row.Mode = row.Mode == "обход" ? "исключение" : "обход";
                row.Status = row.Mode == "исключение" ? "исключена из обхода" : "не проверялась";
                PersistRow(row);
            }
        });
        AddServiceCommand = new RelayCommand(AddService);
        AddGameCommand = new RelayCommand(AddGameFromShortcut);
        RestoreHiddenCommand = new RelayCommand(RestoreHidden);

        UpdateOptimizeSummary();
    }

    public ObservableCollection<GameOptRow> OptimizeGames { get; }

    public string OptSummary
    {
        get => _optSummary;
        private set => Set(ref _optSummary, value);
    }

    public string OptimizeButtonText
    {
        get => _optimizeButtonText;
        private set => Set(ref _optimizeButtonText, value);
    }

    public bool OptimizeEnabled
    {
        get => _optimizeEnabled;
        private set => Set(ref _optimizeEnabled, value);
    }

    public string ServiceName
    {
        get => _serviceName;
        set => Set(ref _serviceName, value);
    }

    public string ServiceUrl
    {
        get => _serviceUrl;
        set => Set(ref _serviceUrl, value);
    }

    public bool HasHidden => _settings.GameHiddenServices.Count > 0;

    public string HiddenText => $"Вернуть скрытые ({_settings.GameHiddenServices.Count})";

    public bool AllGamesSelected
    {
        get => OptimizeGames.Count > 0 && OptimizeGames.All(row => row.IsChecked);
        set
        {
            foreach (var row in OptimizeGames)
            {
                row.IsChecked = value;
            }

            OnPropertyChanged();
        }
    }

    public ICommand OptimizeGamesCommand { get; }
    public ICommand ToggleGameModeCommand { get; }
    public ICommand AddServiceCommand { get; }
    public ICommand AddGameCommand { get; }
    public ICommand RestoreHiddenCommand { get; }

    /// <summary>Возникает, когда оптимизация предложила игровую стратегию.</summary>
    public event Action? StrategySuggested;

    /// <summary>Просит открыть окно редактирования добавленной записи.</summary>
    public event Action<GameOptRow>? EditRequested;

    public GameOptRow? FindRow(GameEntry game)
    {
        var exact = OptimizeGames.FirstOrDefault(row =>
            row.Name.Equals(game.Name, StringComparison.CurrentCultureIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var path = SafeFullPath(game.InstallPath);
        if (path.Length > 0)
        {
            var byPath = OptimizeGames.FirstOrDefault(row =>
                row.Path.Length > 0
                && SafeFullPath(row.Path).Equals(path, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null)
            {
                return byPath;
            }
        }

        var normalized = NormalizeName(game.Name);
        return normalized.Length < 4
            ? null
            : OptimizeGames.FirstOrDefault(row =>
                NormalizeName(row.Name).Equals(normalized, StringComparison.CurrentCultureIgnoreCase));
    }

    public void ApplyEdit(GameOptRow row, GameServiceEditResult result)
    {
        var record = row.ToRecord();
        record.Name = result.Name;
        record.Mode = result.Mode;
        record.Addresses = result.Addresses;
        row.ApplyRecord(record);
        row.Status = row.Mode == "исключение" ? "исключена из обхода" : "изменена";
        PersistRow(row);
        UpdateOptimizeSummary();
        _journal.Ok($"Запись «{row.Name}» сохранена: {row.AddressCount} адресов.");
    }

    public void DeleteRow(GameOptRow row)
    {
        var answer = ZocMessageBox.Show(
            $"Удалить запись «{row.Name}» из таблицы оптимизации?",
            "Удаление записи",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        if (row.IsBuiltIn)
        {
            if (!_settings.GameHiddenServices.Contains(row.Id, StringComparer.OrdinalIgnoreCase))
            {
                _settings.GameHiddenServices.Add(row.Id);
            }
        }
        else
        {
            _settings.GameCustomServices.RemoveAll(item =>
                item.Id.Equals(row.Id, StringComparison.OrdinalIgnoreCase));
        }

        OptimizeGames.Remove(row);
        SaveSettingsQuietly();
        UpdateOptimizeSummary();
        OnPropertyChanged(nameof(HasHidden));
        OnPropertyChanged(nameof(HiddenText));
        _journal.Muted($"Запись «{row.Name}» удалена из таблицы.");
    }

    public async Task<IReadOnlyList<GameAddressRecord>> FindAddressesAsync(GameOptRow row)
    {
        if (_findCts is not null)
        {
            _journal.Warn("Поиск адресов уже выполняется.");
            return Array.Empty<GameAddressRecord>();
        }

        _findCts = new CancellationTokenSource();
        var previousStatus = row.Status;
        row.Status = "ищу адреса…";
        _journal.Info($"Поиск адресов для «{row.Name}»: проверяю сертификаты, DNS, официальный сайт и источники…");

        try
        {
            var found = await AddressFinderService.FindAsync(
                row.Name,
                row.Hosts,
                ReadAiKey("DEEPSEEK_API_KEY", "deepseek_api_key"),
                ReadAiKey("GEMINI_API_KEY", "gemini_api_key"),
                LogMuted,
                _findCts.Token);

            var existing = new HashSet<string>(row.Hosts, StringComparer.OrdinalIgnoreCase);
            var result = found
                .Where(item => existing.Add(AddressService.Normalize(item.Value)))
                .ToList();

            row.Status = result.Count > 0 ? $"найдено {result.Count}" : previousStatus;
            _journal.Ok(result.Count > 0
                ? $"Поиск адресов для «{row.Name}»: найдено {result.Count} новых."
                : $"Поиск адресов для «{row.Name}» не дал новых результатов.");
            return result;
        }
        catch (OperationCanceledException)
        {
            row.Status = previousStatus;
            return Array.Empty<GameAddressRecord>();
        }
        catch (Exception ex)
        {
            row.Status = previousStatus;
            _journal.Error($"Поиск адресов: {ex.Message}");
            return Array.Empty<GameAddressRecord>();
        }
        finally
        {
            _findCts.Dispose();
            _findCts = null;
        }
    }

    public void AddFoundAddresses(GameOptRow row, IEnumerable<GameAddressRecord> addresses)
    {
        var list = addresses
            .Where(item => AddressService.Classify(AddressService.Normalize(item.Value)) != "invalid")
            .Select(item => new GameAddressRecord
            {
                Value = AddressService.Normalize(item.Value),
                Automatic = true,
                Source = string.IsNullOrWhiteSpace(item.Source) ? "найдено" : item.Source,
            })
            .ToList();

        if (list.Count == 0)
        {
            return;
        }

        var before = row.AddressCount;
        row.AddAddresses(list);
        PersistRow(row);
        UpdateOptimizeSummary();
        _journal.Ok($"В «{row.Name}» добавлено {row.AddressCount - before} адресов.");
    }

    public GameOptRow? AddDetectedGame(GameEntry game)
    {
        if (FindRow(game) is not null)
        {
            return null;
        }

        var recordId = "detected:" + game.Launcher + ":" + game.Id;
        var existing = _settings.GameCustomServices.FirstOrDefault(record =>
            record.Id.Equals(recordId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(record.Name)
                && record.Name.Equals(game.Name, StringComparison.CurrentCultureIgnoreCase)));
        if (existing is not null)
        {
            var existingRow = new GameOptRow(existing) { Status = "добавлена ранее" };
            AddRow(existingRow);
            UpdateOptimizeSummary();
            return existingRow;
        }

        var record = new GameServiceRecord
        {
            Id = "detected:" + game.Launcher + ":" + game.Id,
            Name = string.IsNullOrWhiteSpace(game.Name)
                ? Path.GetFileName(game.InstallPath)
                : game.Name,
            Kind = "game",
            Mode = "обход",
            Note = "Найдена автоматически",
            Path = game.InstallPath,
        };

        _settings.GameCustomServices.Add(record);
        var row = new GameOptRow(record) { Status = "Новая игра" };
        AddRow(row);
        SaveSettingsQuietly();
        UpdateOptimizeSummary();
        _journal.Muted($"В таблицу добавлена игра <{row.Name}>; ищу адреса.");
        return row;
    }

    private void AddRow(GameOptRow row)
    {
        AttachRow(row);
        OptimizeGames.Add(row);
    }

    private void AttachRow(GameOptRow row)
    {
        row.Changed += UpdateOptimizeSummary;
        row.Addresses.CollectionChanged += (_, _) =>
        {
            UpdateOptimizeSummary();
            OnPropertyChanged(nameof(HasHidden));
            OnPropertyChanged(nameof(HiddenText));
        };
    }

    private void MigrateLegacyCustomGames()
    {
        if (_settings.CustomGames.Count == 0)
        {
            return;
        }

        foreach (var element in _settings.CustomGames)
        {
            try
            {
                var definition = JsonSerializer.Deserialize<GameServerDef>(
                    element.GetRawText(),
                    SettingsStore.JsonOptions);
                if (definition is null || string.IsNullOrWhiteSpace(definition.Name))
                {
                    continue;
                }

                var record = new GameServiceRecord
                {
                    Id = "custom:" + Guid.NewGuid().ToString("N"),
                    Name = definition.Name,
                    Kind = "service",
                    Mode = definition.Exclude ? "исключение" : "обход",
                    Note = string.IsNullOrWhiteSpace(definition.Note) ? "добавлена вручную" : definition.Note,
                    Addresses = definition.Endpoints
                        .Select(ToHost)
                        .Where(host => host is not null)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(host => new GameAddressRecord
                        {
                            Value = host!,
                            Automatic = false,
                            Source = "вручную",
                        })
                        .ToList(),
                    ExcludeDomains = definition.ExcludeDomains.ToList(),
                };

                _settings.GameCustomServices.Add(record);
            }
            catch (JsonException)
            {
                // Повреждённая запись — пропускаем.
            }
        }

        _settings.CustomGames.Clear();
        SaveSettingsQuietly();
    }

    private void AddService()
    {
        var host = NormalizeAddress(ServiceUrl);
        if (host is null)
        {
            ZocMessageBox.Show(
                "Укажите адрес сервиса: домен, IP или ссылку https://…",
                "Добавить сервис",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var name = ServiceName.Trim();
        if (name.Length == 0)
        {
            name = host;
        }

        var existing = OptimizeGames.FirstOrDefault(row =>
            row.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (existing is not null)
        {
            ZocMessageBox.Show(
                $"Запись «{existing.Name}» уже есть в таблице.",
                "Добавить сервис",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            EditRequested?.Invoke(existing);
            return;
        }

        var record = new GameServiceRecord
        {
            Id = "custom:" + Guid.NewGuid().ToString("N"),
            Name = name,
            Kind = "service",
            Mode = "обход",
            Note = "добавлен вручную",
            Addresses =
            [
                new GameAddressRecord { Value = host, Automatic = false, Source = "вручную" },
            ],
        };

        _settings.GameCustomServices.Add(record);
        var row = new GameOptRow(record) { Status = "добавлена вручную" };
        AddRow(row);
        SaveSettingsQuietly();
        UpdateOptimizeSummary();

        ServiceName = string.Empty;
        ServiceUrl = string.Empty;
        _journal.Ok($"Добавлен сервис «{name}»: {host}.");
    }

    private void AddGameFromShortcut()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить игру в оптимизацию",
            Filter = "Ярлыки и программы (*.lnk;*.exe)|*.lnk;*.exe|Все файлы (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        AddGameFromPath(dialog.FileName);
    }

    public void AddGameFromPath(string selected)
    {
        var target = ResolveShortcut(selected) ?? selected;
        if (!File.Exists(target))
        {
            ZocMessageBox.Show(
                "Не удалось найти программу по выбранному ярлыку.",
                "Добавить игру",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var fullPath = SafeFullPath(target);
        var existingByPath = OptimizeGames.FirstOrDefault(row =>
            row.Path.Length > 0
            && SafeFullPath(row.Path).Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        if (existingByPath is not null)
        {
            ZocMessageBox.Show(
                $"Эта игра уже есть в таблице: «{existingByPath.Name}».",
                "Добавить игру",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            EditRequested?.Invoke(existingByPath);
            return;
        }

        var name = ReadProductName(fullPath);
        if (name.Length == 0)
        {
            name = System.IO.Path.GetFileNameWithoutExtension(fullPath);
        }

        var existingByName = OptimizeGames.FirstOrDefault(row =>
            row.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (existingByName is not null)
        {
            ZocMessageBox.Show(
                $"Запись «{name}» уже есть в таблице.",
                "Добавить игру",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            EditRequested?.Invoke(existingByName);
            return;
        }

        var record = new GameServiceRecord
        {
            Id = "custom:" + Guid.NewGuid().ToString("N"),
            Name = name,
            Kind = "game",
            Mode = "обход",
            Note = "добавлена из ярлыка",
            Path = fullPath,
        };

        _settings.GameCustomServices.Add(record);
        var row = new GameOptRow(record) { Status = "добавлена вручную" };
        AddRow(row);
        SaveSettingsQuietly();
        UpdateOptimizeSummary();
        _journal.Ok($"В оптимизацию добавлена игра «{name}» ({fullPath}).");
        EditRequested?.Invoke(row);
    }

    private void RestoreHidden()
    {
        if (_settings.GameHiddenServices.Count == 0)
        {
            return;
        }

        _settings.GameHiddenServices.Clear();
        SaveSettingsQuietly();

        // Перезагружаем встроенные записи в исходном порядке.
        foreach (var row in OptimizeGames.Where(row => row.IsBuiltIn).ToList())
        {
            OptimizeGames.Remove(row);
        }

        var index = 0;
        foreach (var definition in GameCatalog.Servers)
        {
            var row = new GameOptRow(definition);
            if (_settings.GameServiceOverrides.TryGetValue(row.Id, out var record))
            {
                row.ApplyRecord(record);
            }

            AttachRow(row);
            OptimizeGames.Insert(Math.Min(index, OptimizeGames.Count), row);
            index++;
        }

        UpdateOptimizeSummary();
        OnPropertyChanged(nameof(HasHidden));
        OnPropertyChanged(nameof(HiddenText));
        _journal.Ok("Скрытые записи возвращены в таблицу.");
    }

    private void PersistRow(GameOptRow row)
    {
        if (row.IsBuiltIn)
        {
            _settings.GameServiceOverrides[row.Id] = row.ToRecord();
        }
        else
        {
            var record = row.ToRecord();
            var index = _settings.GameCustomServices.FindIndex(item =>
                item.Id.Equals(row.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                _settings.GameCustomServices[index] = record;
            }
            else
            {
                _settings.GameCustomServices.Add(record);
            }
        }

        SaveSettingsQuietly();
    }

    private void SaveSettingsQuietly()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Настройки оптимизации не сохранены: " + ex.Message);
        }
    }

    private void ReportError(Exception ex) =>
        _journal.Error("Оптимизация игр: " + ex.Message);

    private bool RequireValid()
    {
        _zapret = new ZapretService(_settings.ZapretDir);
        if (_zapret.IsValid)
        {
            return true;
        }

        _journal.Warn("Сначала укажите корректную папку zapret в «Настройках».");
        return false;
    }

    private void UpdateOptimizeSummary()
    {
        var checkedRows = OptimizeGames.Where(row => row.IsChecked).ToList();
        var addresses = checkedRows.Sum(row => row.AddressCount);
        OptSummary = $"{OptimizeGames.Count} игр · {addresses} адресов";
        OptimizeButtonText = $"⚡  Применить адреса в Zapret ({checkedRows.Count})";
        OptimizeEnabled = checkedRows.Count > 0;
        OnPropertyChanged(nameof(AllGamesSelected));
    }

    private async Task OptimizeGamesAsync()
    {
        if (!RequireValid())
        {
            return;
        }

        var rows = OptimizeGames.Where(row => row.IsChecked).ToList();
        if (rows.Count == 0)
        {
            _journal.Warn("Отметьте игры или сервисы для оптимизации.");
            return;
        }

        try
        {
            _journal.Accent("Оптимизация игр: обновляю списки адресов…");

            var general = AddressService.ReadList(_zapret.Root, "list-general-user.txt");
            var exclude = AddressService.ReadList(_zapret.Root, "list-exclude-user.txt");
            var generalHosts = new List<string>();
            var excludeHosts = new List<string>();
            var removeFromGeneral = new List<string>();
            var removeFromExclude = new List<string>();

            foreach (var row in OptimizeGames)
            {
                var hosts = row.Hosts.ToList();

                if (!row.IsChecked)
                {
                    removeFromGeneral.AddRange(hosts);
                    removeFromExclude.AddRange(hosts);
                    continue;
                }

                if (row.Mode == "исключение")
                {
                    removeFromGeneral.AddRange(hosts);
                    excludeHosts.AddRange(hosts);
                    excludeHosts.AddRange(row.ExcludeDomains);
                    row.Status = "исключено";
                }
                else
                {
                    removeFromExclude.AddRange(hosts);
                    generalHosts.AddRange(hosts);
                    row.Status = "добавлено";
                }
            }

            general = AddressService.Remove(general, removeFromGeneral).Text;
            exclude = AddressService.Remove(exclude, removeFromExclude).Text;

            var (generalText, generalAdded) = AddressService.Merge(general, generalHosts);
            var (excludeText, excludeAdded) = AddressService.Merge(exclude, excludeHosts);
            AddressService.WriteList(_zapret.Root, "list-general-user.txt", generalText);
            AddressService.WriteList(_zapret.Root, "list-exclude-user.txt", excludeText);

            var filter = GameFilterFile.Read(_zapret.Root);
            GameFilterFile.Save(_zapret.Root, new GameFilter
            {
                Mode = "all",
                Tcp = filter.Tcp,
                Udp = filter.Udp,
            });

            try
            {
                Features.SetIpsetMode(_zapret.Root, "any");
            }
            catch (Exception)
            {
                // IPSet может быть занят.
            }

            const string customStrategy = "general (GAMES + DC YT Twitch)";
            if (_zapret.GetStrategies().Any(item => item.Name.Equals(customStrategy, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.GameStrategy = customStrategy;
                SettingsStore.Save(_settings);
                StrategySuggested?.Invoke();
            }

            UpdateOptimizeSummary();
            _journal.Ok(
                $"Оптимизация завершена: добавлено {generalAdded + excludeAdded} адресов. "
                + "Game Filter: TCP + UDP. Перезапустите службу, чтобы применить списки.");
        }
        catch (Exception ex)
        {
            _journal.Error("Оптимизация игр: " + ex.Message);
            ZocMessageBox.Show(ex.Message, "Оптимизация игр", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await Task.CompletedTask;
    }

    private static string? NormalizeAddress(string input)
    {
        var value = input.Trim();
        if (value.Length == 0)
        {
            return null;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host)
            && uri.Scheme is "http" or "https")
        {
            return uri.Host;
        }

        value = AddressService.Normalize(value).TrimEnd('/');
        return AddressService.Classify(value) is "domain" or "ip" or "cidr" ? value : null;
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

        return AddressService.Classify(value) is "domain" or "ip" or "cidr" ? value : null;
    }

    private static string ReadProductName(string path)
    {
        try
        {
            return (FileVersionInfo.GetVersionInfo(path).ProductName ?? string.Empty).Trim();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string? ResolveShortcut(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return null;
            }

            var shell = Activator.CreateInstance(shellType);
            var shortcut = shellType.InvokeMember(
                "CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                shell,
                [path]);
            var target = shortcut?.GetType().InvokeMember(
                "TargetPath",
                System.Reflection.BindingFlags.GetProperty,
                null,
                shortcut,
                null) as string;

            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : System.IO.Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void LogMuted(string line)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => _journal.Muted(line)));
            return;
        }

        _journal.Muted(line);
    }

    private string ReadAiKey(string environmentVariable, string settingsKey)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment.Trim();
        }

        if (_settings.Extra.TryGetValue(settingsKey, out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            return (element.GetString() ?? string.Empty).Trim();
        }

        return string.Empty;
    }

    private static string NormalizeName(string name)
    {
        var chars = name
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray();
        return new string(chars);
    }
}
