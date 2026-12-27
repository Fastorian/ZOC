using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class HostsServiceRow : ObservableObject
{
    private bool _isChecked;
    private bool _isAdded;

    public HostsServiceRow(HostsServiceSite service)
    {
        Service = service;
    }

    public HostsServiceSite Service { get; }
    public string Key => Service.Key;
    public string Name => Service.Name;
    public string Note => Service.Note;
    public string DomainsCount => Service.Domains.Count.ToString();
    public int DomainsNumber => Service.Domains.Count;

    public bool IsChecked
    {
        get => _isChecked;
        set => Set(ref _isChecked, value);
    }

    public bool IsAdded
    {
        get => _isAdded;
        set
        {
            if (Set(ref _isAdded, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusValue));
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public string StatusText => IsAdded ? "добавлен" : "—";
    public int StatusValue => IsAdded ? 1 : 0;
    public Brush StatusBrush => ThemeBrushes.Get(IsAdded ? "SuccessBrush" : "MutedBrush");
}

public sealed class HostsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private string _statusText = "Чтение файла hosts…";
    private string _search = string.Empty;
    private string _editorText = string.Empty;
    private bool _editorDirty;
    private bool _loadingEditor;
    private bool _busy;
    private HostsServiceRow? _selectedRow;
    private CancellationTokenSource? _cts;
    private bool _isEditorVisible;

    public HostsViewModel(AppSettings settings, Journal journal)
    {
        _settings = settings;
        _journal = journal;

        Rows = new ObservableCollection<HostsServiceRow>();
        InitRows();
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = FilterRow;

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        AddSelectedCommand = new AsyncRelayCommand(AddSelectedAsync, onError: ReportError);
        AddAllCommand = new AsyncRelayCommand(AddAllAsync, onError: ReportError);
        RemoveSelectedCommand = new AsyncRelayCommand(RemoveSelectedAsync, onError: ReportError);
        RemoveAllCommand = new AsyncRelayCommand(RemoveAllAsync, onError: ReportError);
        SaveEditorCommand = new AsyncRelayCommand(SaveEditorAsync, onError: ReportError);
        BackupCommand = new RelayCommand(Backup);
        OpenNotepadCommand = new RelayCommand(OpenNotepad);
        CancelCommand = new RelayCommand(Cancel);
        ToggleEditorCommand = new RelayCommand(() => IsEditorVisible = !IsEditorVisible);
        RestoreHiddenCommand = new AsyncRelayCommand(RestoreHiddenAsync, onError: ReportError);
    }

    public ObservableCollection<HostsServiceRow> Rows { get; }
    public ICollectionView RowsView { get; }

    public HostsServiceRow? SelectedRow
    {
        get => _selectedRow;
        set => Set(ref _selectedRow, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public string Search
    {
        get => _search;
        set
        {
            if (Set(ref _search, value))
            {
                RowsView.Refresh();
            }
        }
    }

    public string EditorText
    {
        get => _editorText;
        set
        {
            if (Set(ref _editorText, value) && !_loadingEditor)
            {
                EditorDirty = true;
            }
        }
    }

    public bool EditorDirty
    {
        get => _editorDirty;
        private set => Set(ref _editorDirty, value);
    }

    public bool IsBusy
    {
        get => _busy;
        private set => Set(ref _busy, value);
    }

    public int SelectedCount => Rows.Count(row => row.IsChecked);
    public int AddedCount => Rows.Count(row => row.IsAdded);
    public int TotalCount => Rows.Count;
    public string BlockStateText => AddedCount > 0 ? "Блок ZOC активен" : "Блок ZOC не создан";
    public bool CanAddSelected => Rows.Any(row => row.IsChecked);
    public bool CanRemoveSelected => Rows.Any(row => row.IsChecked && row.IsAdded);
    public bool CanRemoveAll => Rows.Any(row => row.IsAdded);

    public bool IsEditorVisible
    {
        get => _isEditorVisible;
        set
        {
            if (Set(ref _isEditorVisible, value))
            {
                OnPropertyChanged(nameof(EditorToggleText));
            }
        }
    }

    public string EditorToggleText => IsEditorVisible ? "Скрыть редактор" : "Показать редактор";

    public ICommand RefreshCommand { get; }
    public ICommand AddSelectedCommand { get; }
    public ICommand AddAllCommand { get; }
    public ICommand RemoveSelectedCommand { get; }
    public ICommand RemoveAllCommand { get; }
    public ICommand SaveEditorCommand { get; }
    public ICommand BackupCommand { get; }
    public ICommand OpenNotepadCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ToggleEditorCommand { get; }
    public ICommand RestoreHiddenCommand { get; }

    public bool HasHidden => _settings.HostsHiddenServices.Count > 0;
    public string HiddenText => $"Вернуть скрытые ({_settings.HostsHiddenServices.Count})";

    private void InitRows()
    {
        Rows.Clear();
        SelectedRow = null;
        var catalogKeys = HostsCatalog.Services
            .Select(service => service.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Чистим следы удалённых сервисов.
        var dirty = _settings.HostsHiddenServices.RemoveAll(
                        key => !catalogKeys.Contains(key)) > 0;
        foreach (var staleOverride in _settings.HostsServiceOverrides.Keys
                     .Where(key => !catalogKeys.Contains(key))
                     .ToList())
        {
            _settings.HostsServiceOverrides.Remove(staleOverride);
            dirty = true;
        }

        var hidden = new HashSet<string>(_settings.HostsHiddenServices, StringComparer.OrdinalIgnoreCase);

        foreach (var catalog in HostsCatalog.Services)
        {
            if (hidden.Contains(catalog.Key))
            {
                continue;
            }

            var site = catalog;
            if (_settings.HostsServiceOverrides.TryGetValue(catalog.Key, out var custom)
                && custom.Domains.Count > 0)
            {
                var domains = custom.Domains
                    .Select(AddressService.Normalize)
                    .Where(value => value.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (domains.Count > 0)
                {
                    var name = SafeText(custom.Name, catalog.Name, 80);
                    var note = SafeText(custom.Note, catalog.Note, 200);
                    if (!string.Equals(name, custom.Name, StringComparison.Ordinal)
                        || !string.Equals(note, custom.Note, StringComparison.Ordinal))
                    {
                        // Старые версии иногда сохраняли в настройки повреждённый
                        // текст. Возвращаем каталожное описание и чистим файл.
                        custom.Name = name == catalog.Name ? string.Empty : name;
                        custom.Note = note == catalog.Note ? string.Empty : note;
                        dirty = true;
                    }

                    site = new HostsServiceSite(
                        catalog.Key,
                        name,
                        domains,
                        note);
                }
            }

            var row = new HostsServiceRow(site);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(HostsServiceRow.IsChecked) or nameof(HostsServiceRow.IsAdded))
                {
                    OnPropertyChanged(nameof(CanAddSelected));
                    OnPropertyChanged(nameof(CanRemoveSelected));
                    OnPropertyChanged(nameof(CanRemoveAll));
                    OnPropertyChanged(nameof(SelectedCount));
                    if (args.PropertyName == nameof(HostsServiceRow.IsAdded))
                    {
                        OnPropertyChanged(nameof(AddedCount));
                        OnPropertyChanged(nameof(BlockStateText));
                    }
                }
            };
            Rows.Add(row);
        }

        OnPropertyChanged(nameof(HasHidden));
        OnPropertyChanged(nameof(HiddenText));
        OnPropertyChanged(nameof(AddedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(BlockStateText));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CanAddSelected));
        OnPropertyChanged(nameof(CanRemoveSelected));
        OnPropertyChanged(nameof(CanRemoveAll));
        if (dirty)
        {
            SaveSettings();
        }
    }

    public async Task EditRowAsync(HostsServiceRow row)
    {
        var dialog = new HostsServiceEditorWindow(
            "Редактировать сервис",
            row.Name,
            row.Note,
            row.Service.Domains)
        {
            Owner = Application.Current?.MainWindow,
        };

        if (dialog.ShowDialog() != true || dialog.Result is not { } result)
        {
            return;
        }

        var wasAdded = row.IsAdded;
        _settings.HostsServiceOverrides[row.Key] = new HostsServiceOverride
        {
            Name = result.Name,
            Note = result.Note,
            Domains = result.Domains,
        };
        SaveSettings();
        InitRows();
        await RefreshAsync();
        _journal.Ok($"Сервис «{result.Name}» сохранён: {result.Domains.Count} доменов.");
        if (wasAdded)
        {
            await UpdateHostsIfNeededAsync(row.Key);
        }
    }

    public async Task DeleteRowAsync(HostsServiceRow row)
    {
        var answer = MessageBox.Show(
            $"Удалить сервис «{row.Name}» из таблицы?",
            "Удаление сервиса",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var removeFromHosts = false;
        if (row.IsAdded)
        {
            removeFromHosts = MessageBox.Show(
                "Сервис сейчас добавлен в hosts. Удалить также его записи из hosts?",
                "Удаление сервиса",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes;
        }

        if (removeFromHosts && !RequireAdmin("удаления записей hosts"))
        {
            return;
        }

        if (!_settings.HostsHiddenServices.Contains(row.Key, StringComparer.OrdinalIgnoreCase))
        {
            _settings.HostsHiddenServices.Add(row.Key);
        }

        SaveSettings();
        InitRows();
        await RefreshAsync();

        if (removeFromHosts)
        {
            await RunActionAsync(
                $"Удаляю «{row.Name}» из hosts…",
                () => Task.Run(() => HostsService.RemoveServices([row.Key]).Message));
        }

        _journal.Muted($"Сервис «{row.Name}» скрыт из таблицы.");
    }

    public async Task RestoreHiddenAsync()
    {
        if (_settings.HostsHiddenServices.Count == 0)
        {
            return;
        }

        _settings.HostsHiddenServices.Clear();
        SaveSettings();
        InitRows();
        await RefreshAsync();
        _journal.Ok("Скрытые сервисы возвращены в таблицу.");
    }

    public async Task UpdateRowAsync(HostsServiceRow row)
    {
        if (_busy)
        {
            _journal.Warn("Дождитесь завершения текущей операции с hosts.");
            return;
        }

        _busy = true;
        IsBusy = true;
        var wasAdded = row.IsAdded;
        _journal.Accent($"Ищу актуальные домены для «{row.Name}»…");

        try
        {
            var found = await AddressFinderService.FindAsync(
                row.Name,
                row.Service.Domains,
                ReadAiKey("DEEPSEEK_API_KEY", "deepseek_api_key"),
                ReadAiKey("GEMINI_API_KEY", "gemini_api_key"),
                LogMuted,
                CancellationToken.None);

            var existing = new HashSet<string>(row.Service.Domains, StringComparer.OrdinalIgnoreCase);
            var added = found
                .Select(item => AddressService.Normalize(item.Value))
                .Where(value => AddressService.Classify(value) == "domain" && existing.Add(value))
                .Take(40)
                .ToList();

            if (added.Count == 0)
            {
                MessageBox.Show(
                    "Новых доменов для этого сервиса не найдено.",
                    "Обновление сервиса",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var answer = MessageBox.Show(
                $"Найдено новых доменов: {added.Count}. Добавить их в «{row.Name}»?\n\n"
                + string.Join(", ", added.Take(8))
                + (added.Count > 8 ? "…" : string.Empty),
                "Обновление сервиса",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            var domains = row.Service.Domains
                .Concat(added)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _settings.HostsServiceOverrides[row.Key] = new HostsServiceOverride
            {
                Name = row.Name,
                Note = row.Note,
                Domains = domains,
            };
            SaveSettings();
            InitRows();
            await RefreshAsync();
            _journal.Ok($"Сервис «{row.Name}» обновлён: добавлено доменов {added.Count}.");

            if (wasAdded)
            {
                await UpdateHostsIfNeededAsync(row.Key);
            }
        }
        catch (Exception ex)
        {
            _journal.Error("Обновление сервиса: " + ex.Message);
            MessageBox.Show(ex.Message, "Hosts", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            IsBusy = false;
        }
    }

    private async Task UpdateHostsIfNeededAsync(string key)
    {
        var row = Rows.FirstOrDefault(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (row is null || !row.IsAdded)
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Обновить записи сервиса «{row.Name}» в hosts с новыми доменами?",
            "Hosts",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes || !RequireAdmin("обновления hosts"))
        {
            return;
        }

        try
        {
            _journal.Accent($"Обновляю «{row.Name}» в hosts…");
            var message = await HostsService.UpdateServiceAsync(row.Service);
            _journal.Ok(message);
        }
        catch (Exception ex)
        {
            _journal.Error("Hosts: " + ex.Message);
            MessageBox.Show(ex.Message, "Hosts", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            await RefreshAsync();
        }
    }

    private void SaveSettings()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Настройки hosts не сохранены: " + ex.Message);
        }
    }

    /// <summary>
    /// Отсекает повреждённый текст из старых настроек: слишком длинные строки,
    /// строки с символами замены и мусорные последовательности.
    /// </summary>
    private static string SafeText(string? value, string fallback, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var text = value.Trim();
        if (text.Length > maxLength)
        {
            return fallback;
        }

        var bad = 0;
        foreach (var ch in text)
        {
            if (ch is '\uFFFD' or '\u0000' or '?')
            {
                bad++;
            }
        }

        if (bad > 2 || text.Contains("Р Р", StringComparison.Ordinal))
        {
            return fallback;
        }

        return text;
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

    public async Task RefreshAsync()
    {
        await Task.Yield();

        try
        {
            // Чтение и разбор hosts — файловый I/O, уводим с UI-потока.
            var (text, sections) = await Task.Run(() =>
            {
                var hostsText = HostsService.ReadText();
                return (hostsText, HostsService.ParseSections(hostsText));
            }).ConfigureAwait(true);

            foreach (var row in Rows)
            {
                row.IsAdded = sections.TryGetValue(row.Key, out var entries) && entries.Count > 0;
            }

            // Если таблица отсортирована по статусу, после обновления файла
            // порядок строк должен соответствовать новым значениям.
            RowsView.Refresh();

            // Если сервис был в hosts, а потом его удалили из списка скрытых,
            // состояние строки всё равно берём из реального файла.

            var added = Rows.Count(row => row.IsAdded);
            StatusText = added > 0
                ? $"В hosts добавлено сервисов: {added}. Файл: {HostsService.HostsPath}"
                : $"Блок Zapret Control в hosts не найден. Файл: {HostsService.HostsPath}";
            if (EditorDirty)
            {
                StatusText += " В редакторе есть несохранённые изменения.";
            }

            if (!EditorDirty)
            {
                _loadingEditor = true;
                EditorText = text;
                _loadingEditor = false;
                EditorDirty = false;
            }
        }
        catch (HostsException ex)
        {
            StatusText = ex.Message;
            _journal.Error(ex.Message);
        }
        catch (Exception ex)
        {
            StatusText = "Не удалось прочитать hosts: " + ex.Message;
            _journal.Error(StatusText);
        }
    }

    private async Task AddSelectedAsync()
    {
        var services = Rows.Where(row => row.IsChecked).Select(row => row.Service).ToList();
        if (services.Count == 0)
        {
            MessageBox.Show("Отметьте сервисы в списке.", "Hosts");
            return;
        }

        if (!RequireAdmin("записи hosts"))
        {
            return;
        }

        await RunActionAsync(
            $"Разрешаю домены и добавляю в hosts ({services.Count} сервисов)…",
            async () =>
            {
                using var cts = new CancellationTokenSource();
                _cts = cts;
                try
                {
                    var (result, resolved) = await HostsService.AddServicesAsync(services, cts.Token);
                    var failed = resolved.Sum(item => item.Failed.Count);
                    var message = result.Message;
                    if (failed > 0)
                    {
                        message += $" Доменов без IP: {failed}.";
                    }

                    return message;
                }
                finally
                {
                    _cts = null;
                }
            });
    }

    private async Task AddAllAsync()
    {
        var services = Rows.Select(row => row.Service).ToList();
        if (services.Count == 0)
        {
            MessageBox.Show("В таблице нет сервисов для добавления.", "Hosts");
            return;
        }

        var answer = MessageBox.Show(
            $"Добавить в hosts все {services.Count} сервисов?\n\n"
            + "Для каждого домена будет запрошен IP через DNS-over-HTTPS. Это может занять несколько минут.",
            "Hosts",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes || !RequireAdmin("записи hosts"))
        {
            return;
        }

        await RunActionAsync(
            "Разрешаю домены всех сервисов…",
            async () =>
            {
                using var cts = new CancellationTokenSource();
                _cts = cts;
                try
                {
                    var (result, resolved) = await HostsService.AddServicesAsync(services, cts.Token);
                    var failed = resolved.Sum(item => item.Failed.Count);
                    return result.Message + (failed > 0 ? $" Доменов без IP: {failed}." : string.Empty);
                }
                finally
                {
                    _cts = null;
                }
            });
    }

    private async Task RemoveSelectedAsync()    {
        var keys = Rows.Where(row => row.IsChecked && row.IsAdded).Select(row => row.Key).ToList();
        if (keys.Count == 0)
        {
            MessageBox.Show("Отметьте добавленные сервисы, которые нужно убрать.", "Hosts");
            return;
        }

        if (!RequireAdmin("записи hosts"))
        {
            return;
        }

        var confirm = MessageBox.Show(
            $"Удалить из hosts выбранные сервисы ({keys.Count})?\n\n"
            + "Записи вне управляемого блока останутся без изменений.",
            "Hosts",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync(
            $"Удаляю сервисы из hosts ({keys.Count})…",
            () => Task.FromResult(HostsService.RemoveServices(keys).Message));
    }

    private async Task RemoveAllAsync()
    {
        var answer = MessageBox.Show(
            "Удалить из hosts весь блок Zapret Control?\n\n"
            + "Пользовательские записи вне блока останутся без изменений.",
            "Hosts",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes || !RequireAdmin("записи hosts"))
        {
            return;
        }

        await RunActionAsync(
            "Удаляю блок сервисов из hosts…",
            () => Task.FromResult(HostsService.RemoveAll().Message));
    }

    private async Task SaveEditorAsync()
    {
        if (!RequireAdmin("записи hosts"))
        {
            return;
        }

        await RunActionAsync(
            "Сохраняю файл hosts…",
            () =>
            {
                var result = HostsService.WriteText(EditorText);
                EditorDirty = false;
                return Task.FromResult(result.Message);
            });
    }

    private void Backup()
    {
        try
        {
            _journal.Ok(HostsService.BackupCurrent());
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
        }
    }

    private void OpenNotepad()
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{HostsService.HostsPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось открыть Блокнот: " + ex.Message);
        }
    }

    private async Task RunActionAsync(string startMessage, Func<Task<string>> action)
    {
        if (_busy)
        {
            _journal.Warn("Дождитесь завершения текущей операции с hosts.");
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
        catch (OperationCanceledException)
        {
            _journal.Warn("Операция с hosts отменена.");
        }
        catch (HostsException ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Hosts", MessageBoxButton.OK, MessageBoxImage.Error);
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

    private void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Операция уже завершилась.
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
            "Hosts",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private bool FilterRow(object item) =>
        item is HostsServiceRow row
        && (string.IsNullOrWhiteSpace(_search)
            || row.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)
            || row.Note.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase));

    private void ReportError(Exception ex) => _journal.Error(ex.Message);
}
