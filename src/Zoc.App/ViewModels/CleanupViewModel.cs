using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class CleanupTaskItem : ObservableObject
{
    private bool _isBusy;
    private bool _hasStatus;
    private string _statusText = string.Empty;
    private string _detail = "Ожидание сканирования…";
    private long _bytes;
    private int _files;

    public CleanupTaskItem(
        string key,
        string title,
        string description,
        string glyph,
        string confirmTitle,
        string confirmText,
        bool showBadge,
        string badgeText)
    {
        Key = key;
        Title = title;
        Description = description;
        Glyph = glyph;
        ConfirmTitle = confirmTitle;
        ConfirmText = confirmText;
        ShowBadge = showBadge;
        BadgeText = badgeText;
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public string Glyph { get; }
    public string ConfirmTitle { get; }
    public string ConfirmText { get; }
    public bool ShowBadge { get; }
    public string BadgeText { get; }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanRun));
                OnPropertyChanged(nameof(ActionText));
            }
        }
    }

    public bool CanRun => !_isBusy;
    public string ActionText => _isBusy ? "Очищаем…" : "Очистить";

    public long Bytes
    {
        get => _bytes;
        private set
        {
            if (Set(ref _bytes, value))
            {
                OnPropertyChanged(nameof(SizeText));
            }
        }
    }

    public int Files
    {
        get => _files;
        private set => Set(ref _files, value);
    }

    public string SizeText => StorageCategory.FormatSize(Bytes);

    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public bool HasStatus
    {
        get => _hasStatus;
        private set => Set(ref _hasStatus, value);
    }

    public void ApplyScan(CleanupScan scan)
    {
        Bytes = scan.Bytes;
        Files = scan.Files;

        if (scan.Key == SystemCleanupService.RecycleBinKey)
        {
            var existing = scan.Locations.Where(location => location.Exists).ToList();
            Detail = existing.Count == 0
                ? "Корзина пуста или недоступна."
                : string.Join(
                    " · ",
                    existing.Select(location =>
                        $"{location.Name}: {(location.Files > 0 ? StorageCategory.FormatSize(location.Bytes) : "пусто")}"));
            return;
        }

        Detail = string.Join(
            " · ",
            scan.Locations.Select(location => $"{location.Name}: {StorageCategory.FormatSize(location.Bytes)}"));
        if (scan.Locations.All(location => !location.Exists))
        {
            Detail = "Папки не найдены — очищать нечего.";
        }
    }

    public void SetStatus(string text, bool visible = true)
    {
        StatusText = text;
        HasStatus = visible;
    }
}

public sealed class TweakToggleItem : ObservableObject
{
    private bool _isOn;
    private bool _hasState;
    private bool _isBusy;
    private bool _needsAttention;
    private string _detail = "Проверяем состояние…";

    public TweakToggleItem(
        string key,
        string title,
        string description,
        string glyph,
        bool requiresAdmin,
        string confirmTitle,
        string confirmText)
    {
        Key = key;
        Title = title;
        Description = description;
        Glyph = glyph;
        RequiresAdmin = requiresAdmin;
        ConfirmTitle = confirmTitle;
        ConfirmText = confirmText;
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }
    public string Glyph { get; }
    public bool RequiresAdmin { get; }
    public string ConfirmTitle { get; }
    public string ConfirmText { get; }

    /// <summary>true — параметр отключён (переключатель включён).</summary>
    public bool IsOn
    {
        get => _isOn;
        private set
        {
            if (Set(ref _isOn, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    public bool HasState => _hasState;
    public bool IsBusy => _isBusy;
    public bool NeedsAttention => _needsAttention;
    public bool CanToggle => _hasState && !_isBusy;

    public string StateText => _isBusy
        ? "Применяем…"
        : !_hasState
            ? "Проверка…"
            : _needsAttention
                ? "Не завершено"
                : IsOn
                    ? "Отключено"
                    : "Включено";

    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    public void ApplyState(TweakState state, string? detailOverride = null)
    {
        _isBusy = false;
        _hasState = true;
        _isOn = state.IsDisabled;
        _needsAttention = state.NeedsAttention;
        _detail = string.IsNullOrWhiteSpace(detailOverride) ? state.Detail : detailOverride!;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(HasState));
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(NeedsAttention));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(Detail));
    }

    public void SetBusy(bool busy)
    {
        if (_isBusy == busy)
        {
            return;
        }

        _isBusy = busy;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(StateText));
    }
}

public sealed class CleanupViewModel : ObservableObject
{
    private readonly Journal _journal;
    private readonly List<TweakToggleItem> _allTweaks = new();
    private bool _refreshing;
    private bool _isScanning;
    private long _totalBytes;
    private int _disabledTweaks;
    private string _cleanupStatusText = "Сканируем временные файлы и проверяем состояние служб…";

    public CleanupViewModel(Journal journal)
    {
        _journal = journal;

        CleanupItems = new ObservableCollection<CleanupTaskItem>
        {
            new(
                SystemCleanupService.TempKey,
                "Папка Temp",
                "Временные файлы пользователя и Windows. Занятые системой файлы будут пропущены, служебный кэш .NET не тронут.",
                "\uE8B7",
                string.Empty,
                string.Empty,
                showBadge: false,
                string.Empty),
            new(
                SystemCleanupService.DriversKey,
                "Временные файлы драйверов",
                "Остатки распаковки установщиков видеодрайверов AMD, Intel и NVIDIA. Установленные драйверы не затрагиваются.",
                "\uE7F8",
                string.Empty,
                string.Empty,
                showBadge: false,
                string.Empty),
            new(
                SystemCleanupService.WindowsUpdateCacheKey,
                "Кэш обновлений Windows",
                "Скачанные пакеты в SoftwareDistribution\\Download. Службы Windows Update и BITS временно останавливаются.",
                "\uE896",
                "Очистка кэша обновлений",
                "Очистить кэш обновлений Windows?\n\nСлужбы Windows Update и BITS будут временно остановлены, скачанные пакеты удалены. Уже установленные обновления не пострадают.",
                showBadge: false,
                string.Empty),
            new(
                SystemCleanupService.RecycleBinKey,
                "Корзина",
                "Удаляет всё содержимое корзины на локальных дисках текущего пользователя без возможности восстановления.",
                "\uE74D",
                "Очистка корзины",
                "Очистить корзину?\n\nФайлы в корзине будут удалены безвозвратно. Продолжить?",
                showBadge: true,
                "Безвозвратно"),
            new(
                SystemCleanupService.ErrorReportsKey,
                "Отчёты об ошибках и дампы",
                "Архивы отчётов Windows об ошибках и файлы дампов аварийных завершений программ.",
                "\uE7BA",
                string.Empty,
                string.Empty,
                showBadge: false,
                string.Empty),
        };

        SecurityTweaks = new ObservableCollection<TweakToggleItem>
        {
            new(
                TweakKeys.WindowsUpdate,
                "Центр обновлений Windows",
                "Отключает автоматическую установку обновлений, службы и задачи Windows Update. После перезагрузки они не включатся сами, пока вы не вернёте переключатель.",
                "\uE895",
                requiresAdmin: true,
                "Отключение Центра обновлений Windows",
                "Windows перестанет автоматически получать обновления безопасности и исправления.\n\nСлужбы Windows Update будут остановлены, задачи обновлений сняты, а автоматическая установка запрещена политикой. После перезагрузки они не включатся сами. Вернуть всё обратно можно этим же переключателем.\n\nПродолжить?"),
            new(
                TweakKeys.SmartScreen,
                "SmartScreen",
                "Отключает проверку приложений и сайтов SmartScreen в Windows и Microsoft Edge. Предупреждения о нежелательных файлах и страницах больше не появятся.",
                "\uE72E",
                requiresAdmin: true,
                "Отключение SmartScreen",
                "Отключить SmartScreen?\n\nWindows и Microsoft Edge перестанут предупреждать о нежелательных приложениях, файлах и сайтах. Скачивайте программы только из проверенных источников.\n\nПродолжить?"),
            new(
                TweakKeys.Defender,
                "Microsoft Defender",
                "Автоматически отключает защиту от подмены (Tamper Protection), защиту в реальном времени, поведенческий анализ и проверку скриптов. Настройки закрепляются политикой и сторожевой задачей и сохраняются после перезагрузки.",
                "\uEA18",
                requiresAdmin: true,
                "Отключение Microsoft Defender",
                "Отключить Microsoft Defender?\n\nZOC сам отключит защиту от подмены (Tamper Protection) и защиту в реальном времени. Настройки будут закреплены политикой и сторожевой задачей ZOC-DefenderGuard, которая при каждом запуске Windows снова отключает защиту, пока вы не включите переключатель обратно. Службы Defender, защищённые Windows, могут оставаться в процессах, но защита работать не будет.\n\nКомпьютер останется без встроенной защиты от вирусов и угроз. Это снижает безопасность системы — включайте обратно, когда закончите. Продолжить?"),
            new(
                TweakKeys.DeliveryOptimization,
                "Оптимизация доставки",
                "Отключает службу DoSvc, которая раздаёт обновления и приложения другим компьютерам и скачивает их частями. После перезагрузки она не запустится сама. Загрузки из Microsoft Store могут идти медленнее.",
                "\uE896",
                requiresAdmin: true,
                "Отключение оптимизации доставки",
                "Отключить службу оптимизации доставки (DoSvc)?\n\nОна помогает быстрее скачивать обновления Windows и приложения из Microsoft Store, но использует интернет и ресурсы компьютера. Продолжить?"),
        };

        PrivacyTweaks = new ObservableCollection<TweakToggleItem>
        {
            new(
                TweakKeys.Telemetry,
                "Телеметрия и диагностика",
                "Останавливает службу DiagTrack и запрещает сбор диагностических данных политикой. После перезагрузки служба не запустится сама. Может ограничить работу некоторых средств диагностики Windows.",
                "\uE9D9",
                requiresAdmin: true,
                "Отключение телеметрии",
                "Отключить телеметрию и диагностику Windows?\n\nСлужба DiagTrack будет остановлена и отключена, а сбор диагностических данных ограничен политикой. Продолжить?"),
            new(
                TweakKeys.Recommendations,
                "Реклама и рекомендации",
                "Убирает рекламные карточки, советы и рекомендованные приложения в меню «Пуск», уведомлениях и на экране блокировки.",
                "\uE8EC",
                requiresAdmin: true,
                string.Empty,
                string.Empty),
            new(
                TweakKeys.GameDvr,
                "Фоновая запись Xbox Game Bar",
                "Отключает фоновую запись игр (Game DVR), чтобы она не расходовала ресурсы. Сама панель Xbox Game Bar остаётся доступной.",
                "\uE7FC",
                requiresAdmin: true,
                string.Empty,
                string.Empty),
            new(
                TweakKeys.BingSearch,
                "Веб-поиск Bing в «Пуске»",
                "Оставляет в поиске меню «Пуск» только локальные приложения, файлы и параметры — без веб-подсказок и результатов Bing.",
                "\uE721",
                requiresAdmin: false,
                string.Empty,
                string.Empty),
        };

        _allTweaks.AddRange(SecurityTweaks);
        _allTweaks.AddRange(PrivacyTweaks);

        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(force: true), onError: ReportError);
        CleanAllCommand = new AsyncRelayCommand(CleanAllAsync, onError: ReportError);
        RunCleanupCommand = new AsyncRelayCommand(RunCleanupAsync, onError: ReportError);
        ToggleTweakCommand = new AsyncRelayCommand(ToggleTweakAsync, onError: ReportError);
    }

    public ObservableCollection<CleanupTaskItem> CleanupItems { get; }
    public ObservableCollection<TweakToggleItem> SecurityTweaks { get; }
    public ObservableCollection<TweakToggleItem> PrivacyTweaks { get; }

    public ICommand RefreshCommand { get; }
    public ICommand CleanAllCommand { get; }
    public ICommand RunCleanupCommand { get; }
    public ICommand ToggleTweakCommand { get; }

    public bool IsAdmin => WindowsNative.IsAdmin();
    public bool ShowAdminWarning => !IsAdmin;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (Set(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(CanRefresh));
                OnPropertyChanged(nameof(CanCleanAll));
                OnPropertyChanged(nameof(TotalCleanablePillText));
            }
        }
    }

    public bool CanRefresh => !_isScanning;
    public bool CanCleanAll => !_isScanning && _totalBytes > 0;

    public long TotalCleanableBytes
    {
        get => _totalBytes;
        private set
        {
            if (Set(ref _totalBytes, value))
            {
                OnPropertyChanged(nameof(TotalCleanableText));
                OnPropertyChanged(nameof(TotalCleanablePillText));
                OnPropertyChanged(nameof(CanCleanAll));
            }
        }
    }

    public string TotalCleanableText => StorageCategory.FormatSize(TotalCleanableBytes);
    public string TotalCleanablePillText => IsScanning
        ? "Считаем свободное место…"
        : $"Можно освободить: {TotalCleanableText}";

    public int DisabledTweaksCount
    {
        get => _disabledTweaks;
        private set
        {
            if (Set(ref _disabledTweaks, value))
            {
                OnPropertyChanged(nameof(DisabledTweaksPillText));
            }
        }
    }

    public string DisabledTweaksPillText => $"Отключено: {DisabledTweaksCount} из {_allTweaks.Count}";

    public string CleanupStatusText
    {
        get => _cleanupStatusText;
        private set => Set(ref _cleanupStatusText, value);
    }

    private DateTime _lastRefreshUtc = DateTime.MinValue;

    public async Task RefreshAsync(bool force = false)
    {
        if (_refreshing)
        {
            return;
        }

        if (!force && DateTime.UtcNow - _lastRefreshUtc < TimeSpan.FromSeconds(15))
        {
            // Повторный вход в раздел не запускает новый обход временных папок и реестра.
            return;
        }

        _refreshing = true;
        IsScanning = true;
        CleanupStatusText = "Сканируем временные файлы и проверяем состояние служб…";

        try
        {
            var tweaksTask = SystemTweaksService.QueryAllAsync();
            var scanTasks = CleanupItems
                .Select(item => SystemCleanupService.ScanAsync(item.Key))
                .ToList();

            await Task.WhenAll(scanTasks.Cast<Task>().Append(tweaksTask));

            for (var index = 0; index < CleanupItems.Count; index++)
            {
                CleanupItems[index].ApplyScan(await scanTasks[index]);
            }

            var states = await tweaksTask;
            foreach (var item in _allTweaks)
            {
                item.ApplyState(
                    states.TryGetValue(item.Key, out var state)
                        ? state
                        : new TweakState(false, false, "Состояние неизвестно."));
            }

            UpdateSummary();
            _lastRefreshUtc = DateTime.UtcNow;
            CleanupStatusText = TotalCleanableBytes > 0
                ? $"Можно освободить {TotalCleanableText}. Занятые системой файлы будут пропущены."
                : "Временные файлы не найдены — очищать нечего.";
            _journal.Info(
                $"Очистка и службы: можно освободить {TotalCleanableText}, отключено параметров — {DisabledTweaksCount} из {_allTweaks.Count}.");
        }
        catch (Exception ex)
        {
            CleanupStatusText = "Не удалось обновить данные: " + ex.Message;
            _journal.Warn("Не удалось обновить раздел «Очистка и службы»: " + ex.Message);
        }
        finally
        {
            IsScanning = false;
            _refreshing = false;
        }
    }

    private void UpdateSummary()
    {
        TotalCleanableBytes = CleanupItems.Sum(item => item.Bytes);
        DisabledTweaksCount = _allTweaks.Count(item => item.IsOn);
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task CleanAllAsync()
    {
        if (!RequireAdmin("очистки файлов"))
        {
            return;
        }

        var pending = CleanupItems
            .Where(item => item.Bytes > 0 || item.Files > 0)
            .ToList();
        if (pending.Count == 0)
        {
            ZocMessageBox.Show(
                "Очищать нечего: временные файлы не найдены.",
                "Очистка диска",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var list = string.Join(Environment.NewLine, pending.Select(item => $"• {item.Title} — {item.SizeText}"));
        var parts = new List<string>
        {
            "Очистить временные файлы?" + Environment.NewLine + Environment.NewLine + list,
        };
        if (pending.Any(item => item.Key == SystemCleanupService.RecycleBinKey))
        {
            parts.Add("Файлы из корзины будут удалены безвозвратно.");
        }

        parts.Add("Занятые системой файлы останутся нетронутыми.");

        var answer = ZocMessageBox.Show(
            string.Join(Environment.NewLine + Environment.NewLine, parts),
            "Очистка диска",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _journal.Accent("Очистка временных файлов…");
        long totalFreed = 0;
        var removed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var item in pending)
        {
            var (success, result) = await RunCleanupCoreAsync(item, notifyError: false);
            if (!success || result is null)
            {
                failed++;
                continue;
            }

            totalFreed += result.FreedBytes;
            removed += result.RemovedFiles;
            skipped += result.SkippedObjects;
        }

        UpdateSummary();
        var summary = $"Готово: освобождено {StorageCategory.FormatSize(totalFreed)}, удалено файлов: {removed}"
                  + (skipped > 0 ? $", пропущено занятых: {skipped}" : string.Empty)
                  + (failed > 0 ? $". Не удалось очистить категорий: {failed}" : string.Empty)
                  + ".";
        CleanupStatusText = summary;
        if (failed > 0)
        {
            _journal.Warn(summary);
        }
        else
        {
            _journal.Ok(summary);
        }
    }

    private async Task RunCleanupAsync(object? parameter)
    {
        if (parameter is not CleanupTaskItem item)
        {
            return;
        }

        if (!RequireAdmin("очистки файлов"))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(item.ConfirmText))
        {
            var answer = ZocMessageBox.Show(
                item.ConfirmText,
                string.IsNullOrWhiteSpace(item.ConfirmTitle) ? "Очистка диска" : item.ConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        _journal.Accent("Очистка: " + item.Title + "…");
        var (success, result) = await RunCleanupCoreAsync(item, notifyError: true);
        UpdateSummary();
        if (!success || result is null)
        {
            CleanupStatusText = $"{item.Title}: не удалось выполнить очистку.";
            return;
        }

        var summary = $"{item.Title}: освобождено {StorageCategory.FormatSize(result.FreedBytes)}, удалено файлов: {result.RemovedFiles}"
                      + (result.SkippedObjects > 0 ? $", пропущено занятых: {result.SkippedObjects}" : string.Empty)
                      + ".";
        CleanupStatusText = summary;
        _journal.Ok(summary);
    }

    private async Task<(bool Success, CleanupRunResult? Result)> RunCleanupCoreAsync(
        CleanupTaskItem item,
        bool notifyError)
    {
        item.IsBusy = true;
        item.SetStatus("Очищаем…");

        try
        {
            var result = await SystemCleanupService.CleanAsync(item.Key);
            var scan = await SystemCleanupService.ScanAsync(item.Key);
            item.ApplyScan(scan);

            foreach (var note in result.Notes)
            {
                _journal.Muted(note);
            }

            var status = $"Освобождено {StorageCategory.FormatSize(result.FreedBytes)} · удалено файлов: {result.RemovedFiles}"
                         + (result.SkippedObjects > 0 ? $" · пропущено занятых: {result.SkippedObjects}" : string.Empty);
            item.SetStatus(status);
            return (true, result);
        }
        catch (Exception ex)
        {
            item.SetStatus("Ошибка: " + ex.Message);
            _journal.Error($"Очистка «{item.Title}»: {ex.Message}");
            if (notifyError)
            {
                ZocMessageBox.Show(ex.Message, "Очистка диска", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            return (false, null);
        }
        finally
        {
            item.IsBusy = false;
            UpdateSummary();
        }
    }

    private async Task ToggleTweakAsync(object? parameter)
    {
        if (parameter is not TweakToggleItem item)
        {
            return;
        }

        var targetDisabled = !item.IsOn;
        if (item.RequiresAdmin
            && !RequireAdmin($"{(targetDisabled ? "отключения" : "включения")} «{item.Title}»"))
        {
            return;
        }

        if (targetDisabled && !string.IsNullOrWhiteSpace(item.ConfirmText))
        {
            var answer = ZocMessageBox.Show(
                item.ConfirmText,
                string.IsNullOrWhiteSpace(item.ConfirmTitle) ? "Службы Windows" : item.ConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        item.SetBusy(true);
        _journal.Accent($"{(targetDisabled ? "Отключаю" : "Включаю")}: {item.Title}…");

        try
        {
            var result = await SystemTweaksService.SetDisabledAsync(item.Key, targetDisabled);
            TweakState state;
            try
            {
                state = await SystemTweaksService.QueryAsync(item.Key);
            }
            catch (Exception ex)
            {
                state = new TweakState(result.IsDisabled, false, "Не удалось проверить состояние: " + ex.Message);
            }

            item.ApplyState(state, result.Success && !result.RequiresReboot ? null : result.Message);
            UpdateSummary();

            if (result.Success)
            {
                _journal.Ok(result.Message);
                if (result.RequiresReboot)
                {
                    _journal.Warn("Для полного применения может потребоваться перезагрузка Windows.");
                }
            }
            else
            {
                _journal.Error(result.Message);
                ZocMessageBox.Show(result.Message, item.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            ZocMessageBox.Show(ex.Message, item.Title, MessageBoxButton.OK, MessageBoxImage.Error);
            try
            {
                item.ApplyState(await SystemTweaksService.QueryAsync(item.Key));
            }
            catch (Exception)
            {
                item.SetBusy(false);
            }
        }
        finally
        {
            UpdateSummary();
        }
    }

    private bool RequireAdmin(string action)
    {
        if (WindowsNative.IsAdmin())
        {
            return true;
        }

        var message = $"Для {action} нужны права администратора.\nЗапустите ZOC от имени администратора.";
        _journal.Warn(message.Replace('\n', ' '));
        ZocMessageBox.Show(message, "Очистка и службы", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void ReportError(Exception ex) => _journal.Error(ex.Message);
}
