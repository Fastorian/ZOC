using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class DnsPresetRow : ObservableObject
{
    private bool _isCurrent;

    public DnsPresetRow(DnsPreset preset, bool isCustom = false)
    {
        Preset = preset;
        IsCustom = isCustom;
    }

    public DnsPreset Preset { get; }
    public bool IsCustom { get; }
    public string Key => Preset.Key;
    public string Name => Preset.Name;
    public string Addresses => Preset.Addresses;
    public string Description => Preset.Description;
    public bool IsEncrypted => Preset.IsEncrypted;
    public string EncryptionLabel => "DoH";
    public string CustomLabel => "custom";
    public Brush CustomBrush => ThemeBrushes.Get("WarningBrush");
    public Brush CustomBackground => ThemeBrushes.Get("WarningBgBrush");

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (Set(ref _isCurrent, value))
            {
                OnPropertyChanged(nameof(CurrentText));
            }
        }
    }

    public string CurrentText => IsCurrent ? "● используется" : string.Empty;
}

public sealed class DnsResultRow
{
    public DnsResultRow(DnsMeasurement measurement)
    {
        Measurement = measurement;
    }

    public DnsMeasurement Measurement { get; }
    public string Name => Measurement.Preset.Name;
    public string Servers => Measurement.Preset.Addresses;
    public string Latency => Measurement.Latency;
    public string Min => Measurement.Ok ? $"{Measurement.MinMs:F0} мс" : "—";
    public string Lost => Measurement.Lost > 0 ? Measurement.Lost.ToString() : "—";
    public string Status => Measurement.Status;
    public double AvgValue => Measurement.Ok ? Measurement.AvgMs : double.MaxValue;
    public double MinValue => Measurement.MinMs;
    public int LostValue => Measurement.Lost;
    public Brush StatusBrush => ThemeBrushes.Get(Measurement.Ok ? "SuccessBrush" : "DangerBrush");
}

public sealed class DnsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private string _currentText = "Чтение текущего DNS…";
    private string _currentPresetName = "—";
    private string _customName = string.Empty;
    private string _customPrimary = string.Empty;
    private string _customSecondary = string.Empty;
    private string _customDoh = string.Empty;
    private bool _busy;
    private bool _refreshing;

    public DnsViewModel(AppSettings settings, Journal journal)
    {
        _settings = settings;
        _journal = journal;

        Presets = new ObservableCollection<DnsPresetRow>();
        Measurements = new ObservableCollection<DnsResultRow>();
        Measurements.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMeasurements));
        ReloadPresets();

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: ReportError);
        CheckCommand = new AsyncRelayCommand(CheckAsync, onError: ReportError);
        ApplyPresetCommand = new AsyncRelayCommand(
            parameter => ApplyPresetAsync(parameter as string ?? string.Empty),
            onError: ReportError);
        ApplyBestCommand = new AsyncRelayCommand(ApplyBestAsync, onError: ReportError);
        ResetCommand = new AsyncRelayCommand(ResetAsync, onError: ReportError);
        ApplyCustomCommand = new AsyncRelayCommand(ApplyCustomAsync, onError: ReportError);
        AddCustomCommand = new AsyncRelayCommand(AddCustomAsync, onError: ReportError);
        DeleteCustomCommand = new AsyncRelayCommand(
            parameter => DeleteCustomAsync(parameter as string ?? string.Empty),
            onError: ReportError);
    }

    public ObservableCollection<DnsPresetRow> Presets { get; }
    public ObservableCollection<DnsResultRow> Measurements { get; }
    public bool HasMeasurements => Measurements.Count > 0;

    public string CurrentText
    {
        get => _currentText;
        private set => Set(ref _currentText, value);
    }

    public string CurrentPresetName
    {
        get => _currentPresetName;
        private set => Set(ref _currentPresetName, value);
    }

    public string CustomName
    {
        get => _customName;
        set => Set(ref _customName, value);
    }

    public string CustomPrimary
    {
        get => _customPrimary;
        set => Set(ref _customPrimary, value);
    }

    public string CustomSecondary
    {
        get => _customSecondary;
        set => Set(ref _customSecondary, value);
    }

    public string CustomDoh
    {
        get => _customDoh;
        set => Set(ref _customDoh, value);
    }

    public bool IsBusy
    {
        get => _busy;
        private set => Set(ref _busy, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand CheckCommand { get; }
    public ICommand ApplyPresetCommand { get; }
    public ICommand ApplyBestCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand ApplyCustomCommand { get; }
    public ICommand AddCustomCommand { get; }
    public ICommand DeleteCustomCommand { get; }

    private void ReloadPresets()
    {
        Presets.Clear();
        foreach (var preset in DnsService.Presets)
        {
            Presets.Add(new DnsPresetRow(preset));
        }

        foreach (var custom in _settings.DnsCustomPresets)
        {
            if (string.IsNullOrWhiteSpace(custom.Primary)
                || !IPAddress.TryParse(custom.Primary, out _))
            {
                continue;
            }

            var description = string.IsNullOrWhiteSpace(custom.Description)
                ? (string.IsNullOrWhiteSpace(custom.DohTemplate)
                    ? "Пользовательский DNS."
                    : "Пользовательский DNS с шифрованием DoH.")
                : custom.Description;
            var preset = new DnsPreset(
                "custom:" + custom.Id,
                string.IsNullOrWhiteSpace(custom.Name) ? "Custom DNS" : custom.Name,
                custom.Primary.Trim(),
                custom.Secondary.Trim(),
                description,
                string.IsNullOrWhiteSpace(custom.DohTemplate) ? null : custom.DohTemplate.Trim());
            Presets.Add(new DnsPresetRow(preset, isCustom: true));
        }
    }

    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var rows = await DnsService.CurrentAsync();
            if (rows.Count == 0)
            {
                CurrentText = "Не удалось прочитать DNS-серверы.";
                CurrentPresetName = "—";
                foreach (var presetRow in Presets)
                {
                    presetRow.IsCurrent = false;
                }

                return;
            }

            CurrentText = string.Join(
                "\n",
                rows.Select(row => $"{row.Alias}: {string.Join(", ", row.Servers)}"));

            var currentServers = rows
                .SelectMany(row => row.Servers)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var firstServer = currentServers.FirstOrDefault();
            var currentPreset = firstServer is null
                ? null
                : Presets.FirstOrDefault(row =>
                    row.Preset.Primary.Equals(firstServer, StringComparison.OrdinalIgnoreCase)
                    && currentServers.All(server =>
                        row.Preset.Servers.Contains(server, StringComparer.OrdinalIgnoreCase)));

            CurrentPresetName = currentPreset?.Name ?? "не из списка";

            foreach (var row in Presets)
            {
                row.IsCurrent = currentPreset is not null && row.Key == currentPreset.Key;
            }
        }
        catch (Exception ex)
        {
            CurrentText = "Ошибка чтения DNS: " + ex.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task CheckAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        IsBusy = true;
        OperationManager.Current.SetTitle("Проверка скорости DNS");
        OperationManager.Current.ReportIndeterminate("Замер DNS-серверов…");
        try
        {
            _journal.Accent("Проверяю скорость DNS-серверов…");
            Measurements.Clear();
            var results = await DnsService.CheckAllAsync(
                Presets.Select(row => row.Preset),
                cancellationToken: OperationManager.Current.Token);
            Measurements.Clear();
            foreach (var measurement in results.OrderByDescending(item => item.Ok).ThenBy(item => item.AvgMs))
            {
                Measurements.Add(new DnsResultRow(measurement));
            }

            var working = results.Count(item => item.Ok);
            _journal.Ok($"Проверка DNS завершена: отвечают {working} из {results.Count}.");
        }
        finally
        {
            _busy = false;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private async Task ApplyPresetAsync(string key)
    {
        if (!RequireAdmin("смены DNS"))
        {
            return;
        }

        if (key.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
        {
            var id = key["custom:".Length..];
            var custom = _settings.DnsCustomPresets.FirstOrDefault(item =>
                item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (custom is null)
            {
                return;
            }

            var servers = new[] { custom.Primary, custom.Secondary }
                .Where(server => !string.IsNullOrWhiteSpace(server))
                .Select(server => server.Trim())
                .ToList();
            await RunActionAsync(
                $"Переключаю DNS на {custom.Name}…",
                () => DnsService.SetServersAsync(
                    servers,
                    dohTemplate: string.IsNullOrWhiteSpace(custom.DohTemplate) ? null : custom.DohTemplate.Trim()));
            return;
        }

        var preset = DnsService.FindByKey(key);
        if (preset is null)
        {
            return;
        }

        await RunActionAsync($"Переключаю DNS на {preset.Name}…", () => DnsService.ApplyPresetAsync(preset.Key));
    }

    private async Task ApplyCustomAsync()
    {
        if (!RequireAdmin("смены DNS"))
        {
            return;
        }

        if (!TryReadCustom(out var servers, out var dohTemplate))
        {
            return;
        }

        await RunActionAsync(
            $"Применяю DNS {string.Join(", ", servers)}…",
            () => DnsService.SetServersAsync(servers, dohTemplate: dohTemplate));
    }

    private async Task AddCustomAsync()
    {
        if (!TryReadCustom(out var servers, out var dohTemplate))
        {
            return;
        }

        var name = CustomName.Trim();
        if (name.Length == 0)
        {
            name = "Custom DNS";
        }

        var preset = new DnsCustomPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Primary = servers[0],
            Secondary = servers.Count > 1 ? servers[1] : string.Empty,
            DohTemplate = dohTemplate ?? string.Empty,
            Description = string.IsNullOrWhiteSpace(dohTemplate)
                ? "Пользовательский DNS."
                : "Пользовательский DNS с шифрованием DoH.",
        };

        _settings.DnsCustomPresets.Add(preset);
        SaveSettings();
        ReloadPresets();
        CustomName = string.Empty;
        CustomPrimary = string.Empty;
        CustomSecondary = string.Empty;
        CustomDoh = string.Empty;
        _journal.Ok($"Добавлен пользовательский DNS «{name}»: {string.Join(", ", servers)}.");
        await RefreshAsync();
    }

    private async Task DeleteCustomAsync(string key)
    {
        if (!key.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var id = key["custom:".Length..];
        var custom = _settings.DnsCustomPresets.FirstOrDefault(item =>
            item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (custom is null)
        {
            return;
        }

        var answer = ZocMessageBox.Show(
            $"Удалить пользовательский DNS «{custom.Name}»?",
            "Удаление DNS",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _settings.DnsCustomPresets.Remove(custom);
        SaveSettings();
        ReloadPresets();
        _journal.Muted($"Пользовательский DNS «{custom.Name}» удалён.");
        await RefreshAsync();
    }

    private bool TryReadCustom(out List<string> servers, out string? dohTemplate)
    {
        servers = new List<string>();
        dohTemplate = null;

        var primary = CustomPrimary.Trim();
        if (!IPAddress.TryParse(primary, out var primaryAddress)
            || primaryAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            MessageBox.Show("Укажите основной IPv4-адрес DNS, например 1.1.1.1.", "DNS");
            return false;
        }

        servers.Add(primary);
        var secondary = CustomSecondary.Trim();
        if (secondary.Length > 0)
        {
            if (!IPAddress.TryParse(secondary, out var secondaryAddress)
                || secondaryAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                MessageBox.Show("Дополнительный DNS должен быть IPv4-адресом.", "DNS");
                return false;
            }

            servers.Add(secondary);
        }

        var doh = CustomDoh.Trim();
        if (doh.Length > 0)
        {
            if (!Uri.TryCreate(doh, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                MessageBox.Show(
                    "DoH-шаблон должен быть ссылкой вида https://dns.example/dns-query.",
                    "DNS");
                return false;
            }

            dohTemplate = doh;
        }

        return true;
    }

    private void SaveSettings()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Настройки DNS не сохранены: " + ex.Message);
        }
    }

    private async Task ApplyBestAsync()
    {
        var best = Measurements
            .Where(row => row.Measurement.Ok)
            .OrderBy(row => row.Measurement.AvgMs)
            .FirstOrDefault();

        if (best is null)
        {
            MessageBox.Show("Сначала запустите проверку скорости DNS.", "DNS");
            return;
        }

        // ApplyPresetAsync сам разбирается с администратором и с
        // пользовательскими профилями custom:<id>.
        await ApplyPresetAsync(best.Measurement.Preset.Key);
    }

    private async Task ResetAsync()
    {
        if (!RequireAdmin("сброса DNS"))
        {
            return;
        }

        var answer = MessageBox.Show(
            "Вернуть автоматическое получение DNS (DHCP) на всех активных адаптерах?",
            "Сброс DNS",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Возвращаю автоматический DNS…", () => DnsService.ResetAsync());
    }

    private async Task RunActionAsync(string startMessage, Func<Task<string>> action)
    {
        if (_busy)
        {
            _journal.Warn("Дождитесь завершения текущей операции с DNS.");
            return;
        }

        _busy = true;
        IsBusy = true;
        _journal.Accent(startMessage);
        try
        {
            var message = await action();
            _journal.Ok(message);
        }
        catch (DnsException ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "DNS", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
        }
        finally
        {
            _busy = false;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private bool RequireAdmin(string action)
    {
        if (WindowsNative.IsAdmin())
        {
            return true;
        }

        _journal.Warn($"Для {action} нужны права администратора.");
        MessageBox.Show(
            $"Для {action} нужны права администратора.\nЗапустите ZOC от имени администратора.",
            "DNS",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private void ReportError(Exception ex)
    {
        _journal.Error(ex.Message);
    }
}
