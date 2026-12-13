using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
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

public sealed class WarpModeRow : ObservableObject
{
    private bool _isCurrent;

    public WarpModeRow(string label, string cli)
    {
        Label = label;
        Cli = cli;
        Hint = cli switch
        {
            "tunnel_only" => "Весь интернет-трафик идёт через WARP, DNS остаётся системным. Подходит, когда нужен только туннель.",
            "doh" => "Через WARP идут только DNS-запросы по HTTPS (DoH), остальной трафик — напрямую. Удобно против подмены DNS.",
            "dot" => "Через WARP идут только DNS-запросы по TLS (DoT), остальной трафик — напрямую.",
            "warp" => "Классический режим WARP: и трафик, и DNS идут через туннель по UDP.",
            "warp+doh" => "Трафик и DNS через WARP, при этом DNS работает по HTTPS (DoH).",
            "warp+dot" => "Трафик и DNS через WARP, DNS работает по TLS (DoT).",
            "proxy" => "WARP запускает локальный прокси. Приложения должны обращаться к нему вручную — системный трафик сам не перенаправляется.",
            _ => string.Empty,
        };
    }

    public string Label { get; }
    public string Cli { get; }
    public string Hint { get; }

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

    public string CurrentText => IsCurrent ? "●" : string.Empty;

    public override string ToString() => Label;
}

public sealed class WarpProtocolOption
{
    public WarpProtocolOption(string label, string value)
    {
        Label = label;
        Value = value;
    }

    public string Label { get; }
    public string Value { get; }

    public override string ToString() => Label;
}

public sealed class WarpViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly Func<string> _selectedStrategy;

    private bool _busy;
    private string _busyText = string.Empty;
    private bool _installed;
    private bool _serviceInstalled;
    private bool _serviceRunning;
    private bool _warpProcessRunning;
    private bool _isWarpConnected;
    private readonly DispatcherTimer _serviceTimer;
    private bool _refreshingServiceState;
    private string _stateText = "Проверка состояния…";
    private string _detailsText = string.Empty;
    private string _hint = string.Empty;
    private string _modeLabel = "—";
    private string _protocolLabel = "—";
    private string _modeHint = string.Empty;
    private string _serviceStateText = "—";
    private Brush _stateBrush = ThemeBrushes.Get("MutedBrush");
    private Brush _stateDotBrush = ThemeBrushes.Get("MutedBrush");
    private Brush _serviceBrush = ThemeBrushes.Get("MutedBrush");
    private WarpModeRow? _selectedMode;
    private WarpProtocolOption? _selectedProtocol;

    public WarpViewModel(AppSettings settings, Journal journal, Func<string> selectedStrategy)
    {
        _settings = settings;
        _journal = journal;
        _selectedStrategy = selectedStrategy;

        Modes = new ObservableCollection<WarpModeRow>(
            WarpService.Modes.Select(mode => new WarpModeRow(mode.Label, mode.Cli)));

        ProtocolOptions = new ObservableCollection<WarpProtocolOption>
        {
            new("Авто (MASQUE → WireGuard)", "auto"),
            new("MASQUE", "masque"),
            new("WireGuard", "wireguard"),
        };

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: ReportError);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, onError: ReportError);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, onError: ReportError);
        RepairCommand = new AsyncRelayCommand(RepairAsync, onError: ReportError);
        CheckNodesCommand = new AsyncRelayCommand(CheckNodesAsync, onError: ReportError);
        StatsCommand = new AsyncRelayCommand(StatsAsync, onError: ReportError);
        ApplyModeCommand = new AsyncRelayCommand(ApplyModeAsync, onError: ReportError);
        ApplyProtocolCommand = new AsyncRelayCommand(ApplyProtocolAsync, onError: ReportError);
        InstallCommand = new AsyncRelayCommand(InstallAsync, onError: ReportError);
        RegisterCommand = new AsyncRelayCommand(RegisterAsync, onError: ReportError);
        ToggleServiceCommand = new AsyncRelayCommand(ToggleServiceAsync, onError: ReportError);
        ResetSettingsCommand = new AsyncRelayCommand(ResetSettingsAsync, onError: ReportError);
        UninstallCommand = new AsyncRelayCommand(UninstallAsync, onError: ReportError);
        OpenDownloadCommand = new RelayCommand(() => OpenUrl(WarpService.DownloadUrl));
        OpenWarpAppCommand = new RelayCommand(OpenWarpApp);

        SelectProtocol(_settings.WarpProtocol);
        SelectedMode = Modes.FirstOrDefault(mode =>
                           mode.Label.Equals(_settings.WarpMode, StringComparison.OrdinalIgnoreCase))
                       ?? Modes[0];

        _serviceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _serviceTimer.Tick += async (_, _) => await RefreshServiceStateAsync();
    }

    public ObservableCollection<WarpModeRow> Modes { get; }
    public ObservableCollection<WarpProtocolOption> ProtocolOptions { get; }

    public bool IsInstalled
    {
        get => _installed;
        private set
        {
            if (Set(ref _installed, value))
            {
                NotifyCommands();
            }
        }
    }

    public bool IsWarpConnected
    {
        get => _isWarpConnected;
        private set
        {
            if (Set(ref _isWarpConnected, value))
            {
                NotifyCommands();
            }
        }
    }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (Set(ref _busy, value))
            {
                NotifyCommands();
            }
        }
    }

    public string BusyText
    {
        get => _busyText;
        private set => Set(ref _busyText, value);
    }

    public string StateText
    {
        get => _stateText;
        private set => Set(ref _stateText, value);
    }

    public string DetailsText
    {
        get => _detailsText;
        private set => Set(ref _detailsText, value);
    }

    public string Hint
    {
        get => _hint;
        private set
        {
            if (Set(ref _hint, value))
            {
                OnPropertyChanged(nameof(HasHint));
            }
        }
    }

    public bool HasHint => Hint.Length > 0;

    public Brush StateBrush
    {
        get => _stateBrush;
        private set => Set(ref _stateBrush, value);
    }

    public Brush StateDotBrush
    {
        get => _stateDotBrush;
        private set => Set(ref _stateDotBrush, value);
    }

    public string ModeLabel
    {
        get => _modeLabel;
        private set => Set(ref _modeLabel, value);
    }

    public string ProtocolLabel
    {
        get => _protocolLabel;
        private set => Set(ref _protocolLabel, value);
    }

    public string ModeHint
    {
        get => _modeHint;
        private set => Set(ref _modeHint, value);
    }

    public WarpModeRow? SelectedMode
    {
        get => _selectedMode;
        set
        {
            if (Set(ref _selectedMode, value))
            {
                ModeHint = value?.Hint ?? string.Empty;
                OnPropertyChanged(nameof(CanApplyMode));
            }
        }
    }

    public WarpProtocolOption? SelectedProtocol
    {
        get => _selectedProtocol;
        set
        {
            if (Set(ref _selectedProtocol, value))
            {
                OnPropertyChanged(nameof(CanApplyProtocol));
            }
        }
    }

    public bool ServiceInstalled
    {
        get => _serviceInstalled;
        private set
        {
            if (Set(ref _serviceInstalled, value))
            {
                NotifyCommands();
            }
        }
    }

    public bool ServiceRunning
    {
        get => _serviceRunning;
        private set
        {
            if (Set(ref _serviceRunning, value))
            {
                OnPropertyChanged(nameof(ServiceToggleText));
                NotifyCommands();
            }
        }
    }

    public string ServiceStateText
    {
        get => _serviceStateText;
        private set => Set(ref _serviceStateText, value);
    }

    public Brush ServiceBrush
    {
        get => _serviceBrush;
        private set => Set(ref _serviceBrush, value);
    }

    public bool WarpProcessRunning
    {
        get => _warpProcessRunning;
        private set
        {
            if (Set(ref _warpProcessRunning, value))
            {
                OnPropertyChanged(nameof(ServiceToggleText));
                NotifyCommands();
            }
        }
    }

    public string ServiceToggleText => ServiceRunning || WarpProcessRunning
        ? "Остановить службу"
        : "Запустить службу";

    public bool CanConnect => IsInstalled && !IsWarpConnected && !IsBusy;
    public bool CanDisconnect => IsInstalled && IsWarpConnected && !IsBusy;
    public bool CanRepair => IsInstalled && !IsBusy;
    public bool CanCheckNodes => IsInstalled && !IsBusy;
    public bool CanStats => IsInstalled && !IsBusy;
    public bool CanApplyMode => IsInstalled && SelectedMode is not null && !IsBusy;
    public bool CanApplyProtocol => IsInstalled && SelectedProtocol is not null && !IsBusy;
    public bool CanInstall => !IsBusy;
    public bool CanRegister => IsInstalled && !IsBusy;
    public bool CanToggleService => ServiceInstalled && !IsBusy;

    public ICommand RefreshCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RepairCommand { get; }
    public ICommand CheckNodesCommand { get; }
    public ICommand StatsCommand { get; }
    public ICommand ApplyModeCommand { get; }
    public ICommand ApplyProtocolCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand RegisterCommand { get; }
    public ICommand ToggleServiceCommand { get; }
    public ICommand ResetSettingsCommand { get; }
    public ICommand UninstallCommand { get; }
    public ICommand OpenDownloadCommand { get; }
    public ICommand OpenWarpAppCommand { get; }

    public async Task RefreshAsync()
    {
        if (_busy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var cliPath = WarpService.FindCli();
            IsInstalled = cliPath is not null;

            var service = await WarpService.GetDaemonServiceAsync();
            ServiceInstalled = service.Installed;
            ServiceRunning = service.Running;
            WarpProcessRunning = WinService.ProcessRunning("warp-svc.exe");
            ServiceStateText = !service.Installed
                ? "не установлена"
                : service.Running
                    ? service.StateRu
                    : WarpProcessRunning
                        ? "остановлена, но процесс WARP висит"
                        : service.StateRu;
            ServiceBrush = ThemeBrushes.Get(
                !service.Installed
                    ? "MutedBrush"
                    : service.Running
                        ? "SuccessBrush"
                        : WarpProcessRunning ? "DangerBrush" : "WarningBrush");

            IsWarpConnected = false;

            if (!IsInstalled)
            {
                StateText = "WARP не установлен";
                StateBrush = ThemeBrushes.Get("MutedBrush");
                StateDotBrush = ThemeBrushes.Get("MutedBrush");
                DetailsText = "Установите Cloudflare WARP с официального сайта 1.1.1.1 — после установки вкладка заработает.";
                Hint = string.Empty;
                ModeLabel = "—";
                ProtocolLabel = "—";
                return;
            }

            if (!service.Installed)
            {
                StateText = "Служба WARP не установлена";
                StateBrush = ThemeBrushes.Get("WarningBrush");
                StateDotBrush = ThemeBrushes.Get("WarningBrush");
                DetailsText = "CLI: " + cliPath;
                Hint = "Переустановите Cloudflare WARP — служба CloudflareWARP не найдена.";
                return;
            }

            if (!service.Running)
            {
                if (WarpProcessRunning)
                {
                    StateText = "Служба остановлена, но процесс WARP висит";
                    StateBrush = ThemeBrushes.Get("DangerBrush");
                    StateDotBrush = ThemeBrushes.Get("DangerBrush");
                    DetailsText = "CLI: " + cliPath;
                    Hint = "Нажмите «Остановить службу», чтобы завершить процесс warp-svc.exe и освободить туннель.";
                }
                else
                {
                    StateText = "Служба остановлена";
                    StateBrush = ThemeBrushes.Get("WarningBrush");
                    StateDotBrush = ThemeBrushes.Get("WarningBrush");
                    DetailsText = "CLI: " + cliPath;
                    Hint = "«Подключить» запустит службу автоматически.";
                }

                ModeLabel = "—";
                ProtocolLabel = "—";
                return;
            }

            var info = await WarpService.GetStatusAsync();
            if (!string.IsNullOrEmpty(info.Error))
            {
                StateText = "Ошибка связи с WARP";
                StateBrush = ThemeBrushes.Get("DangerBrush");
                StateDotBrush = ThemeBrushes.Get("DangerBrush");
                DetailsText = info.Error;
                Hint = "Проверьте, что Cloudflare WARP запускается, и повторите.";
                return;
            }

            var connected = info.Connected == true;
            IsWarpConnected = connected;
            StateText = connected ? "Подключён" : "Отключён";
            StateBrush = ThemeBrushes.Get(connected ? "SuccessBrush" : "MutedBrush");
            StateDotBrush = ThemeBrushes.Get(connected ? "SuccessBrush" : "MutedBrush");

            var mode = string.IsNullOrEmpty(info.ModeLabel) ? "не определён" : info.ModeLabel;
            var details = $"Текущий режим: {mode}";
            if (!string.IsNullOrEmpty(info.ModeCli))
            {
                details += $"  ·  warp-cli mode {info.ModeCli}";
            }

            details += Environment.NewLine + "CLI: " + cliPath;
            DetailsText = details;
            Hint = connected ? string.Empty : "Нажмите «Подключить», чтобы включить WARP.";

            ModeLabel = mode;
            ProtocolLabel = string.IsNullOrEmpty(info.Protocol) ? "—" : info.Protocol;

            var current = Modes.FirstOrDefault(row =>
                row.Cli.Equals(info.ModeCli ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            if (current is not null)
            {
                SelectedMode = current;
            }

            SelectProtocol(_settings.WarpProtocol);
        }
        catch (Exception ex)
        {
            StateText = "Не удалось получить состояние WARP";
            StateBrush = ThemeBrushes.Get("DangerBrush");
            StateDotBrush = ThemeBrushes.Get("DangerBrush");
            DetailsText = ex.Message;
            _journal.Error("Состояние WARP: " + ex.Message);
        }
        finally
        {
            IsBusy = false;
            NotifyCommands();
        }
    }

    public void ResumeServiceMonitoring()
    {
        if (!_serviceTimer.IsEnabled)
        {
            _serviceTimer.Start();
        }
    }

    public void PauseServiceMonitoring() => _serviceTimer.Stop();

    private async Task RefreshServiceStateAsync()
    {
        if (_busy || _refreshingServiceState)
        {
            return;
        }

        if (!IsInstalled && !ServiceInstalled && !WarpProcessRunning)
        {
            return;
        }

        _refreshingServiceState = true;
        try
        {
            var service = await WarpService.GetDaemonServiceAsync();
            var processRunning = WinService.ProcessRunning("warp-svc.exe");
            var changed = service.Installed != ServiceInstalled
                          || service.Running != ServiceRunning
                          || processRunning != WarpProcessRunning;

            ServiceInstalled = service.Installed;
            ServiceRunning = service.Running;
            WarpProcessRunning = processRunning;

            var stateText = !service.Installed
                ? "не установлена"
                : service.Running
                    ? service.StateRu
                    : processRunning
                        ? "остановлена, но процесс WARP висит"
                        : service.StateRu;

            if (!string.Equals(ServiceStateText, stateText, StringComparison.Ordinal))
            {
                ServiceStateText = stateText;
            }

            if (changed)
            {
                ServiceBrush = ThemeBrushes.Get(
                    !service.Installed
                        ? "MutedBrush"
                        : service.Running
                            ? "SuccessBrush"
                            : processRunning ? "DangerBrush" : "WarningBrush");

                // Если служба изменилась извне (например, из поп-апа или WARP),
                // обновляем и полное состояние туннеля.
                _ = RefreshAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Таймер мог сработать во время закрытия приложения.
        }
        catch (Exception)
        {
            // Состояние уточнится при следующем тике.
        }
        finally
        {
            _refreshingServiceState = false;
        }
    }

    private Task ConnectAsync() => ConnectCoreAsync(confirm: true);

    public Task ConnectFromTrayAsync() => ConnectCoreAsync(confirm: false);

    private async Task ConnectCoreAsync(bool confirm)
    {
        if (WarpService.FindCli() is null)
        {
            OpenUrl(WarpService.DownloadUrl);
            return;
        }

        if (confirm)
        {
            var mode = SelectedMode?.Label ?? _settings.WarpMode;
            var answer = MessageBox.Show(
                $"Подключить Cloudflare WARP в режиме «{mode}»?",
                "Подключение WARP",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        await RunActionAsync(
            "Подключение WARP…",
            () => WarpService.ConnectAsync(
                SelectedProtocol?.Value ?? "auto",
                OperationManager.Current.Token));
    }

    private async Task DisconnectAsync()
    {
        if (!IsInstalled)
        {
            return;
        }

        await RunActionAsync("Отключение WARP…", () => WarpService.DisconnectAsync(OperationManager.Current.Token));
    }

    public async Task DisconnectFromTrayAsync()
    {
        if (WarpService.FindCli() is null)
        {
            return;
        }

        await RunActionAsync("Отключение WARP…", () => WarpService.DisconnectAsync(OperationManager.Current.Token));
    }

    private Task RepairAsync() => RepairCoreAsync(confirm: true);

    public Task RepairFromTrayAsync() => RepairCoreAsync(confirm: false);

    private async Task RepairCoreAsync(bool confirm)
    {
        if (WarpService.FindCli() is null)
        {
            OpenUrl(WarpService.DownloadUrl);
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для починки WARP нужны права администратора.");
            MessageBox.Show(
                "Для починки WARP нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Починка WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!AppPaths.IsZapretDir(_settings.ZapretDir))
        {
            MessageBox.Show(
                "Сначала укажите папку zapret-discord-youtube в «Настройках».",
                "Починка WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (confirm)
        {
            var answer = MessageBox.Show(
                "Будет сделано:\n\n"
                + "• домены Cloudflare WARP добавятся в список обхода zapret "
                + "(list-general-user.txt), а из исключений будут убраны;\n"
                + "• zapret запустится или перезапустится, чтобы списки применились;\n"
                + "• все адреса узлов Cloudflare из документации (162.159.192.0/24, "
                + "197.0/24, 198.0/24, 199.0/24) будут проверены по TCP и TLS;\n"
                + "• WARP переключится на MASQUE и подключится через доступный узел "
                + "(обычно 162.159.198.3:443, HTTP/2);\n"
                + "• будет проверен выход в интернет через WARP.\n\n"
                + "Продолжить?",
                "Починить WARP",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        if (_busy)
        {
            return;
        }

        IsBusy = true;
        BusyText = "Починка WARP…";
        OperationManager.Current.SetTitle("Починка WARP");
        _journal.Accent("Починка WARP…");
        try
        {
            var zapret = new ZapretService(_settings.ZapretDir);
            var result = await WarpFixService.RepairAsync(
                zapret,
                (message, kind) =>
                {
                    Log(message, kind);
                },
                _selectedStrategy(),
                OperationManager.Current.Token);

            _settings.WarpProtocol = "masque";
            try
            {
                SettingsStore.Save(_settings);
            }
            catch (Exception)
            {
                // Настройки сохранятся при следующем изменении.
            }

            SelectProtocol("masque");
            _journal.Ok(result);
            if (confirm)
            {
                MessageBox.Show(result, "Починка WARP", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
        {
            _journal.Warn("Починка WARP — отменено.");
        }
        catch (Exception ex)
        {
            _journal.Error("WARP: " + ex.Message);
            if (confirm)
            {
                MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            BusyText = string.Empty;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private async Task CheckNodesAsync()
    {
        if (!IsInstalled)
        {
            OpenUrl(WarpService.DownloadUrl);
            return;
        }

        if (_busy)
        {
            return;
        }

        IsBusy = true;
        _journal.Accent("Проверка узлов WARP…");
        try
        {
            var working = await WarpFixService.ProbeCloudflareAsync(Log);
            var message = working.Count > 0
                ? "Доступны узлы: " + string.Join(", ", working.Select(ip => $"{ip}:443"))
                : "Ни один узел WARP не пропускает TLS.";
            _journal.Ok(message);
            MessageBox.Show(
                message,
                "Проверка узлов WARP",
                MessageBoxButton.OK,
                working.Count > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            _journal.Error("Проверка узлов WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private async Task StatsAsync()
    {
        if (!IsInstalled)
        {
            OpenUrl(WarpService.DownloadUrl);
            return;
        }

        if (_busy)
        {
            return;
        }

        IsBusy = true;
        _journal.Accent("Статистика WARP…");
        try
        {
            var result = await WarpService.GetTunnelStatsAsync();
            var text = result.Output.Trim();
            if (result.ExitCode != 0 || text.Length == 0)
            {
                _journal.Warn("WARP не подключён — статистики нет.");
                return;
            }

            _journal.Ok("Статистика WARP получена.");
            MessageBox.Show(text, "Статистика WARP", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _journal.Error("Статистика WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private async Task ApplyModeAsync()
    {
        var mode = SelectedMode;
        if (mode is null)
        {
            return;
        }

        await RunActionAsync($"Применяю режим WARP «{mode.Label}»…", async () =>
        {
            var message = await WarpService.SetModeAsync(mode.Cli);
            _settings.WarpMode = mode.Label;
            try
            {
                SettingsStore.Save(_settings);
            }
            catch (Exception)
            {
                // Не критично.
            }

            return message;
        });
    }

    private async Task ApplyProtocolAsync()
    {
        var protocol = SelectedProtocol;
        if (protocol is null)
        {
            return;
        }

        _settings.WarpProtocol = protocol.Value;
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception)
        {
            // Не критично.
        }

        if (protocol.Value == "auto")
        {
            _journal.Ok("Протокол WARP: авто (MASQUE, при неудаче WireGuard).");
            return;
        }

        await RunActionAsync(
            $"Меняю протокол WARP на «{protocol.Label}»…",
            () => WarpService.SetProtocolAsync(protocol.Value));
    }

    private async Task InstallAsync()
    {
        if (!WindowsNative.IsAdmin())
        {
            MessageBox.Show(
                "Для установки Cloudflare WARP нужны права администратора.\n"
                + "Запустите ZOC от имени администратора.",
                "Cloudflare WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "Установить Cloudflare WARP из встроенного установщика?\n\n"
            + "Интернет для загрузки не нужен. Установка займёт около минуты.",
            "Cloudflare WARP",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync(
            "Установка Cloudflare WARP…",
            () => WarpService.InstallAsync(Log, OperationManager.Current.Token));
    }

    private async Task RegisterAsync()
    {
        if (!IsInstalled)
        {
            MessageBox.Show(
                "Сначала установите Cloudflare WARP.",
                "Регистрация WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            MessageBox.Show(
                "Для регистрации WARP нужны права администратора.\n"
                + "Запустите ZOC от имени администратора.",
                "Регистрация WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "Зарегистрировать WARP?\n\n"
            + "Если обычная регистрация не пройдёт, ZOC попробует сбросить регистрацию, "
            + "сменить API-адрес Cloudflare и перезапустить службу WARP.",
            "Регистрация WARP",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Регистрирую WARP…", () => WarpService.RegisterAsync(Log));
    }

    private async Task RunActionAsync(string startMessage, Func<Task<string>> action)
    {
        if (_busy)
        {
            return;
        }

        IsBusy = true;
        BusyText = startMessage;
        _journal.Accent(startMessage);
        try
        {
            var message = await action();
            _journal.Ok(message);
        }
        catch (OperationCanceledException)
        {
            _journal.Warn(startMessage.TrimEnd(':', '…', ' ') + " — отменено.");
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            HandleFailure(ex.Message);
        }
        finally
        {
            BusyText = string.Empty;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private static void HandleFailure(string message)
    {
        var friendly = message;
        if (message.Contains("Unable to connect to the CloudflareWARP daemon", StringComparison.OrdinalIgnoreCase)
            || message.Contains("os error 2", StringComparison.OrdinalIgnoreCase))
        {
            friendly = "Служба Cloudflare WARP остановлена или ещё не готова.\n\n"
                       + "Нажмите «Запустить службу» либо «Починить WARP» — программа "
                       + "запустит её автоматически. Если ошибка повторится, откройте "
                       + "Cloudflare WARP вручную и дождитесь его запуска.";
        }

        MessageBox.Show(friendly, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void Log(string message, string kind)
    {
        if (IsBusy)
        {
            SetBusyText(message);
        }

        switch (kind)
        {
            case "ok":
                _journal.Ok(message);
                break;
            case "warn":
                _journal.Warn(message);
                break;
            case "muted":
                _journal.Muted(message);
                break;
            default:
                _journal.Info(message);
                break;
        }
    }

    private void SetBusyText(string message)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsBusy)
                {
                    BusyText = message;
                }
            }));
            return;
        }

        BusyText = message;
    }

    private void SelectProtocol(string value)
    {
        var option = ProtocolOptions.FirstOrDefault(item =>
                         item.Value.Equals(value, StringComparison.OrdinalIgnoreCase))
                     ?? ProtocolOptions[0];
        SelectedProtocol = option;
    }

    private async Task ToggleServiceAsync()
    {
        if (!ServiceInstalled)
        {
            _journal.Warn("Служба Cloudflare WARP не установлена.");
            return;
        }

        var processRunning = WarpProcessRunning || WinService.ProcessRunning("warp-svc.exe");
        var start = !ServiceRunning && !processRunning;
        if (!start)
        {
            var answer = MessageBox.Show(
                "Остановить службу Cloudflare WARP?\n\n"
                + "Туннель и DNS WARP отключатся, служба и процесс warp-svc.exe будут завершены. "
                + "Интернет будет работать напрямую.",
                "Служба WARP",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        await RunActionAsync(
            start ? "Запускаю службу WARP…" : "Останавливаю службу WARP…",
            () => start
                ? WarpService.SetDaemonServiceRunningAsync(true)
                : WarpService.ForceStopDaemonAsync());
    }

    private async Task ResetSettingsAsync()
    {
        var answer = MessageBox.Show(
            "Сбросить настройки Cloudflare WARP к заводским?\n\n"
            + "Режим, протокол, MASQUE-параметры и переопределения сервера будут сброшены. Регистрация сохранится.\n\n"
            + "Если служба остановлена, она будет запущена для сброса.",
            "Сброс WARP",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Сбрасываю настройки WARP…", () => WarpService.ResetSettingsAsync());
    }

    private async Task UninstallAsync()
    {
        var answer = MessageBox.Show(
            "Полностью удалить Cloudflare WARP?\n\n"
            + "• WARP отключится, служба остановится;\n"
            + "• приложение, службы и настройки WARP будут удалены;\n"
            + "• интернет будет работать напрямую, без WARP.\n\n"
            + "Потребуются права администратора. Продолжить?",
            "Удаление WARP",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Удаляю Cloudflare WARP…", () => WarpService.UninstallAsync());
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(CanRepair));
        OnPropertyChanged(nameof(CanCheckNodes));
        OnPropertyChanged(nameof(CanStats));
        OnPropertyChanged(nameof(CanApplyMode));
        OnPropertyChanged(nameof(CanApplyProtocol));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanRegister));
        OnPropertyChanged(nameof(CanToggleService));
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Открытие сайта — вспомогательное действие.
        }
    }

    private void OpenWarpApp()
    {
        foreach (var path in new[]
                 {
                     @"C:\Program Files\Cloudflare\Cloudflare WARP\Cloudflare WARP.exe",
                     @"C:\Program Files (x86)\Cloudflare\Cloudflare WARP\Cloudflare WARP.exe",
                 })
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            catch (Exception)
            {
                // Пробуем следующий путь.
            }
        }

        OpenUrl(WarpService.DownloadUrl);
    }

    private void ReportError(Exception ex) => _journal.Error(ex.Message);
}
