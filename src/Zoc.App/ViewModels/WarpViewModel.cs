using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

/// <summary>Одна строка результата проверки узла WARP для карточки «Диагностика».</summary>
public sealed class WarpNodeRow
{
    private readonly bool _tcpOk;
    private readonly bool _tlsOk;

    public WarpNodeRow(WarpNodeProbe probe)
    {
        Address = probe.Address;
        _tcpOk = probe.TcpOk;
        _tlsOk = probe.TlsOk;
        StatusText = probe.TlsOk
            ? $"{probe.TlsMs} мс"
            : probe.TcpOk
                ? "TCP есть, TLS нет"
                : "недоступен";
        Detail = $"TCP 443: {(probe.TcpOk ? $"доступен, {probe.TcpMs} мс" : $"недоступен ({probe.Error})")}. "
                 + $"TLS: {(probe.TlsOk ? $"проходит, {probe.TlsMs} мс" : $"не проходит ({probe.Error})")}.";
    }

    public string Address { get; }
    public bool Ok => _tlsOk;
    public string StatusText { get; }
    public string Detail { get; }
    public Brush Brush => ThemeBrushes.Get(Ok ? "SuccessBrush" : _tcpOk ? "WarningBrush" : "DangerBrush");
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
    private string _modeHint = string.Empty;
    private string _serviceStateText = "—";
    private Brush _stateBrush = ThemeBrushes.Get("MutedBrush");
    private Brush _stateDotBrush = ThemeBrushes.Get("MutedBrush");
    private WarpModeRow? _selectedMode;
    private WarpProtocolOption? _selectedProtocol;

    private string _modeText = "—";
    private string _protocolText = "—";
    private string _registrationText = "неизвестно";
    private bool _registrationKnown;
    private bool _isRegistered;
    private string _versionText = string.Empty;
    private string _technicalDetails = string.Empty;
    private string _currentModeLabel = string.Empty;
    private string _proxyPortText = WarpService.DefaultProxyPort.ToString();
    private string _nodesSummary = string.Empty;
    private string _nodesCheckedText = string.Empty;
    private string _statsText = string.Empty;
    private string _statsCheckedText = string.Empty;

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
        UpdateCommand = new AsyncRelayCommand(UpdateWarpAsync, onError: ReportError);
        ClearDiagnosticsCommand = new RelayCommand(ClearDiagnostics);
        NodeResults = new ObservableCollection<WarpNodeRow>();

        _proxyPortText = NormalizeProxyPort(_settings.WarpProxyPort).ToString();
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
        private set
        {
            if (Set(ref _busyText, value))
            {
                OnPropertyChanged(nameof(HasBusyText));
            }
        }
    }

    public bool HasBusyText => _busyText.Length > 0;

    public string StateText
    {
        get => _stateText;
        private set => Set(ref _stateText, value);
    }

    public string DetailsText
    {
        get => _detailsText;
        private set
        {
            if (Set(ref _detailsText, value))
            {
                OnPropertyChanged(nameof(HasDetails));
            }
        }
    }

    public bool HasDetails => _detailsText.Length > 0;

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
                OnPropertyChanged(nameof(IsProxyModeSelected));
                NotifyApplyState();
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
                NotifyApplyState();
            }
        }
    }

    /// <summary>Текущий режим в статусе (например, «Только трафик»).</summary>
    public string ModeText
    {
        get => _modeText;
        private set => Set(ref _modeText, value);
    }

    /// <summary>Фактический протокол туннеля по данным warp-cli (MASQUE / WireGuard).</summary>
    public string ProtocolText
    {
        get => _protocolText;
        private set => Set(ref _protocolText, value);
    }

    public string RegistrationText
    {
        get => _registrationText;
        private set => Set(ref _registrationText, value);
    }

    public bool IsUnregistered => _registrationKnown && !_isRegistered;

    public Brush RegistrationBrush => ThemeBrushes.Get(
        !_registrationKnown ? "MutedBrush" : _isRegistered ? "SuccessBrush" : "WarningBrush");

    public Brush ServiceBrush => ThemeBrushes.Get(
        !ServiceInstalled ? "MutedBrush" : ServiceRunning ? "SuccessBrush" : "WarningBrush");

    public string VersionText
    {
        get => _versionText;
        private set
        {
            if (Set(ref _versionText, value))
            {
                OnPropertyChanged(nameof(HasVersion));
            }
        }
    }

    public bool HasVersion => _versionText.Length > 0;

    /// <summary>Технические подробности (путь к CLI, версия, команда режима) для карточки обслуживания.</summary>
    public string TechnicalDetails
    {
        get => _technicalDetails;
        private set
        {
            if (Set(ref _technicalDetails, value))
            {
                OnPropertyChanged(nameof(HasTechnicalDetails));
            }
        }
    }

    public bool HasTechnicalDetails => _technicalDetails.Length > 0;

    public bool IsProxyModeSelected =>
        string.Equals(_selectedMode?.Cli, "proxy", StringComparison.OrdinalIgnoreCase);

    public string ProxyPortText
    {
        get => _proxyPortText;
        set => Set(ref _proxyPortText, value);
    }

    /// <summary>Выбранный режим отличается от фактического (или сохранённого) — кнопка «Применить» активна.</summary>
    public bool IsModeDirty =>
        IsInstalled
        && _selectedMode is not null
        && !string.Equals(
            _selectedMode.Label,
            _currentModeLabel.Length > 0 ? _currentModeLabel : _settings.WarpMode,
            StringComparison.OrdinalIgnoreCase);

    public bool IsProtocolDirty =>
        _selectedProtocol is not null
        && !string.Equals(_selectedProtocol.Value, _settings.WarpProtocol ?? "auto", StringComparison.OrdinalIgnoreCase);

    public string ModeApplyText => IsModeDirty ? "Применить" : "Применено";

    public string ProtocolApplyText => IsProtocolDirty ? "Применить" : "Применено";

    public ObservableCollection<WarpNodeRow> NodeResults { get; }

    public string NodesSummary
    {
        get => _nodesSummary;
        private set => Set(ref _nodesSummary, value);
    }

    public string NodesCheckedText
    {
        get => _nodesCheckedText;
        private set => Set(ref _nodesCheckedText, value);
    }

    public string StatsText
    {
        get => _statsText;
        private set => Set(ref _statsText, value);
    }

    public string StatsCheckedText
    {
        get => _statsCheckedText;
        private set => Set(ref _statsCheckedText, value);
    }

    public bool HasNodeResults => NodeResults.Count > 0;

    public bool HasStats => _statsText.Length > 0;

    public bool HasDiagnostics => HasNodeResults || HasStats;

    public bool HasNoDiagnostics => !HasDiagnostics;

    public bool HasRegistrationInfo => _registrationKnown;

    public bool ServiceInstalled
    {
        get => _serviceInstalled;
        private set
        {
            if (Set(ref _serviceInstalled, value))
            {
                OnPropertyChanged(nameof(ServiceBrush));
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
                OnPropertyChanged(nameof(ServiceToggleHint));
                OnPropertyChanged(nameof(ServiceBrush));
                NotifyCommands();
            }
        }
    }

    public string ServiceStateText
    {
        get => _serviceStateText;
        private set => Set(ref _serviceStateText, value);
    }


    public bool WarpProcessRunning
    {
        get => _warpProcessRunning;
        private set
        {
            if (Set(ref _warpProcessRunning, value))
            {
                OnPropertyChanged(nameof(ServiceToggleText));
                OnPropertyChanged(nameof(ServiceToggleHint));
                NotifyCommands();
            }
        }
    }

    public string ServiceToggleText => ServiceRunning || WarpProcessRunning
        ? "Остановить службу"
        : "Запустить службу";

    public string ServiceToggleHint => ServiceRunning || WarpProcessRunning
        ? "Полностью остановить службу WARP и завершить процесс warp-svc.exe"
        : "Запустить службу Windows Cloudflare WARP";

    public bool ShowInstallButton => !IsInstalled;
    public bool ShowConnectButton => IsInstalled && !IsWarpConnected;
    public bool ShowDisconnectButton => IsInstalled && IsWarpConnected;
    public bool CanConnect => IsInstalled && !IsWarpConnected && !IsBusy;
    public bool CanDisconnect => IsInstalled && IsWarpConnected && !IsBusy;
    public bool CanRepair => IsInstalled && !IsBusy;
    public bool CanCheckNodes => IsInstalled && !IsBusy;
    public bool CanStats => IsInstalled && !IsBusy;
    public bool CanApplyMode => IsInstalled && SelectedMode is not null && !IsBusy && IsModeDirty;
    public bool CanApplyProtocol => IsInstalled && SelectedProtocol is not null && !IsBusy && IsProtocolDirty;
    public bool CanInstall => !IsBusy;
    public bool CanUpdate => IsInstalled && !IsBusy;
    public bool CanManage => IsInstalled && !IsBusy;
    public bool CanRegister => IsInstalled && !IsBusy;
    public bool CanToggleService => ServiceInstalled && !IsBusy;
    public bool CanClearDiagnostics => HasDiagnostics && !IsBusy;

    public ICommand RefreshCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RepairCommand { get; }
    public ICommand CheckNodesCommand { get; }
    public ICommand StatsCommand { get; }
    public ICommand ApplyModeCommand { get; }
    public ICommand ApplyProtocolCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand UpdateCommand { get; }
    public ICommand RegisterCommand { get; }
    public ICommand ToggleServiceCommand { get; }
    public ICommand ResetSettingsCommand { get; }
    public ICommand UninstallCommand { get; }
    public ICommand OpenDownloadCommand { get; }
    public ICommand OpenWarpAppCommand { get; }
    public ICommand ClearDiagnosticsCommand { get; }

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
            VersionText = cliPath is null ? string.Empty : WarpService.GetVersion(cliPath);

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

            IsWarpConnected = false;
            ResetLiveDetails(cliPath);

            if (!IsInstalled)
            {
                StateText = "WARP не установлен";
                StateBrush = ThemeBrushes.Get("MutedBrush");
                StateDotBrush = ThemeBrushes.Get("MutedBrush");
                DetailsText = "Установите Cloudflare WARP с официального сайта 1.1.1.1 — после установки вкладка заработает.";
                Hint = string.Empty;
                return;
            }

            if (!service.Installed)
            {
                StateText = "Служба WARP не установлена";
                StateBrush = ThemeBrushes.Get("WarningBrush");
                StateDotBrush = ThemeBrushes.Get("WarningBrush");
                DetailsText = "Установите или переустановите Cloudflare WARP — служба CloudflareWARP не найдена.";
                Hint = "После переустановки вкладка заработает без перезапуска ZOC.";
                return;
            }

            if (!service.Running)
            {
                if (WarpProcessRunning)
                {
                    StateText = "Служба остановлена, но процесс WARP висит";
                    StateBrush = ThemeBrushes.Get("DangerBrush");
                    StateDotBrush = ThemeBrushes.Get("DangerBrush");
                    DetailsText = "Служба Cloudflare WARP остановлена, но процесс warp-svc.exe ещё работает.";
                    Hint = "Откройте «Обслуживание WARP» и нажмите «Остановить службу», чтобы завершить процесс.";
                }
                else
                {
                    StateText = "Служба остановлена";
                    StateBrush = ThemeBrushes.Get("WarningBrush");
                    StateDotBrush = ThemeBrushes.Get("WarningBrush");
                    DetailsText = "Служба Cloudflare WARP остановлена — туннель и DNS WARP не работают.";
                    Hint = "Кнопка «Подключить» запустит службу автоматически.";
                }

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

            ModeText = string.IsNullOrEmpty(info.ModeLabel) ? "не определён" : info.ModeLabel;
            ProtocolText = string.IsNullOrEmpty(info.Protocol) ? "не определён" : info.Protocol;
            _currentModeLabel = info.ModeLabel ?? string.Empty;

            var registered = await WarpService.IsRegisteredAsync();
            ApplyRegistration(known: true, registered: registered);

            DetailsText = string.Empty;
            Hint = !registered
                ? "WARP не зарегистрирован — нажмите «Зарегистрировать WARP»."
                : connected ? string.Empty : "Нажмите «Подключить», чтобы включить WARP.";

            BuildTechnicalDetails(cliPath, info.ModeCli, info.Protocol);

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
            NotifyApplyState();
            NotifyCommands();
        }
    }

    private void ResetLiveDetails(string? cliPath)
    {
        ProtocolText = "—";
        ModeText = string.IsNullOrWhiteSpace(_settings.WarpMode) ? "—" : _settings.WarpMode;
        _currentModeLabel = string.Empty;
        ApplyRegistration(known: false, registered: false);
        BuildTechnicalDetails(cliPath, string.Empty, string.Empty);
    }

    private void ApplyRegistration(bool known, bool registered)
    {
        _registrationKnown = known;
        _isRegistered = registered;
        RegistrationText = !known
            ? "неизвестно"
            : registered ? "зарегистрирован" : "не зарегистрирован";
        OnPropertyChanged(nameof(IsUnregistered));
        OnPropertyChanged(nameof(RegistrationBrush));
        OnPropertyChanged(nameof(HasRegistrationInfo));
    }

    private void BuildTechnicalDetails(string? cliPath, string modeCli, string protocol)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(cliPath))
        {
            lines.Add("CLI: " + cliPath);
        }

        if (!string.IsNullOrWhiteSpace(VersionText))
        {
            lines.Add("Версия WARP: " + VersionText);
        }

        if (!string.IsNullOrWhiteSpace(modeCli))
        {
            lines.Add("Команда режима: warp-cli mode " + modeCli);
        }
        else if (!string.IsNullOrWhiteSpace(_settings.WarpMode))
        {
            lines.Add("Режим (настройка ZOC): " + _settings.WarpMode);
        }

        if (!string.IsNullOrWhiteSpace(protocol))
        {
            lines.Add("Протокол туннеля: " + protocol);
        }

        TechnicalDetails = string.Join(Environment.NewLine, lines);
    }

    private void NotifyApplyState()
    {
        OnPropertyChanged(nameof(IsModeDirty));
        OnPropertyChanged(nameof(ModeApplyText));
        OnPropertyChanged(nameof(CanApplyMode));
        OnPropertyChanged(nameof(IsProtocolDirty));
        OnPropertyChanged(nameof(ProtocolApplyText));
        OnPropertyChanged(nameof(CanApplyProtocol));
        OnPropertyChanged(nameof(IsProxyModeSelected));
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
        if (Application.Current?.MainWindow is { IsActive: false })
        {
            return;
        }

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

                // Если служба изменилась извне (например, из поп-апа или WARP),
                // обновляем и полное состояние туннеля.
                _ = RefreshAsync();
            }
            else if (service.Running && IsInstalled)
            {
                // Туннель могли подключить/отключить из приложения WARP или трея —
                // подхватываем изменение, не дожидаясь ручного обновления.
                var live = await WarpService.GetConnectionStateAsync();
                if (live is not null && live != IsWarpConnected && !_busy)
                {
                    _ = RefreshAsync();
                }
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
                "Сначала укажите папку zapret-discord-youtube в разделе Zapret → «Управление».",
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

        _busy = true;
        IsBusy = true;
        BusyText = "Проверяю узлы WARP…";
        _journal.Accent("Проверка узлов WARP…");
        try
        {
            var nodes = await WarpFixService.ProbeNodesAsync(OperationManager.Current.Token);
            NodeResults.Clear();
            foreach (var node in nodes)
            {
                NodeResults.Add(new WarpNodeRow(node));
            }

            var okCount = nodes.Count(node => node.TlsOk);
            NodesSummary = okCount > 0
                ? $"Доступно узлов по TLS: {okCount} из {nodes.Count}"
                : $"Ни один узел не пропускает TLS ({nodes.Count} проверено)";
            NodesCheckedText = "Проверено в " + DateTime.Now.ToString("HH:mm:ss");
            NotifyDiagnostics();

            if (okCount > 0)
            {
                _journal.Ok("Проверка узлов WARP: " + NodesSummary.ToLowerInvariant()
                            + " · " + string.Join(", ", nodes.Where(node => node.TlsOk).Select(node => node.Address + ":443")));
            }
            else
            {
                _journal.Warn("Проверка узлов WARP: " + NodesSummary + ". Проверьте, что zapret запущен и домены Cloudflare есть в обходе.");
            }
        }
        catch (OperationCanceledException)
        {
            _journal.Warn("Проверка узлов WARP — отменено.");
        }
        catch (Exception ex)
        {
            _journal.Error("Проверка узлов WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "Проверка узлов WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BusyText = string.Empty;
            IsBusy = false;
            _busy = false;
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

        _busy = true;
        IsBusy = true;
        BusyText = "Читаю статистику туннеля WARP…";
        _journal.Accent("Статистика WARP…");
        try
        {
            var result = await WarpService.GetTunnelStatsAsync();
            var text = result.Output.Trim();
            if (result.ExitCode != 0 || text.Length == 0)
            {
                StatsText = "WARP не подключён — статистика туннеля недоступна.";
                StatsCheckedText = "Проверено в " + DateTime.Now.ToString("HH:mm:ss");
                _journal.Warn("WARP не подключён — статистики нет.");
            }
            else
            {
                StatsText = text;
                StatsCheckedText = "Обновлено в " + DateTime.Now.ToString("HH:mm:ss");
                _journal.Ok("Статистика WARP получена.");
            }

            NotifyDiagnostics();
        }
        catch (OperationCanceledException)
        {
            _journal.Warn("Статистика WARP — отменено.");
        }
        catch (Exception ex)
        {
            _journal.Error("Статистика WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "Статистика WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BusyText = string.Empty;
            IsBusy = false;
            _busy = false;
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

        var proxyPort = 0;
        if (IsProxyModeSelected)
        {
            if (!TryParseProxyPort(ProxyPortText, out proxyPort))
            {
                MessageBox.Show(
                    $"Укажите порт прокси WARP числом от {WarpService.MinProxyPort} до {WarpService.MaxProxyPort}.",
                    "Режим WARP",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }

        await RunActionAsync($"Применяю режим WARP «{mode.Label}»…", async () =>
        {
            var message = await WarpService.SetModeAsync(mode.Cli, proxyPort, OperationManager.Current.Token);
            _settings.WarpMode = mode.Label;
            if (proxyPort > 0)
            {
                _settings.WarpProxyPort = proxyPort;
            }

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
            NotifyApplyState();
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
            "Установить Cloudflare WARP?\n\n"
            + "ZOC использует встроенный установщик, если он есть в сборке, иначе скачает официальный установщик Cloudflare. Установка займёт около минуты.",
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

    private async Task UpdateWarpAsync()
    {
        if (!IsInstalled)
        {
            OpenUrl(WarpService.DownloadUrl);
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            MessageBox.Show(
                "Для обновления Cloudflare WARP нужны права администратора.\n"
                + "Запустите ZOC от имени администратора.",
                "Обновление WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var current = string.IsNullOrWhiteSpace(VersionText) ? "текущей версии" : $"версии {VersionText}";
        var answer = MessageBox.Show(
            $"Скачать последнюю версию Cloudflare WARP и установить поверх {current}?\n\n"
            + "Установщик проверит подпись и выполнит обновление в тихом режиме. "
            + "Если WARP подключён, соединение на время обновления прервётся.",
            "Обновление WARP",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync(
            "Обновляю Cloudflare WARP…",
            () => WarpService.InstallAsync(Log, OperationManager.Current.Token));
    }

    private void ClearDiagnostics()
    {
        NodeResults.Clear();
        NodesSummary = string.Empty;
        NodesCheckedText = string.Empty;
        StatsText = string.Empty;
        StatsCheckedText = string.Empty;
        NotifyDiagnostics();
    }

    private void NotifyDiagnostics()
    {
        OnPropertyChanged(nameof(HasNodeResults));
        OnPropertyChanged(nameof(HasStats));
        OnPropertyChanged(nameof(HasDiagnostics));
        OnPropertyChanged(nameof(HasNoDiagnostics));
        OnPropertyChanged(nameof(CanClearDiagnostics));
    }

    private static int NormalizeProxyPort(int value) =>
        Math.Clamp(value <= 0 ? WarpService.DefaultProxyPort : value, WarpService.MinProxyPort, WarpService.MaxProxyPort);

    private static bool TryParseProxyPort(string? text, out int port)
    {
        port = 0;
        if (!int.TryParse((text ?? string.Empty).Trim(), out var parsed)
            || parsed < WarpService.MinProxyPort
            || parsed > WarpService.MaxProxyPort)
        {
            return false;
        }

        port = parsed;
        return true;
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
                       + "Нажмите «Починить WARP» либо «Обслуживание WARP» → «Запустить службу» — "
                       + "программа запустит её автоматически. Если ошибка повторится, откройте "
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
        OnPropertyChanged(nameof(ShowInstallButton));
        OnPropertyChanged(nameof(ShowConnectButton));
        OnPropertyChanged(nameof(ShowDisconnectButton));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(CanRepair));
        OnPropertyChanged(nameof(CanCheckNodes));
        OnPropertyChanged(nameof(CanStats));
        OnPropertyChanged(nameof(CanApplyMode));
        OnPropertyChanged(nameof(CanApplyProtocol));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(CanManage));
        OnPropertyChanged(nameof(CanRegister));
        OnPropertyChanged(nameof(CanToggleService));
        OnPropertyChanged(nameof(CanClearDiagnostics));
        OnPropertyChanged(nameof(IsModeDirty));
        OnPropertyChanged(nameof(IsProtocolDirty));
        OnPropertyChanged(nameof(ModeApplyText));
        OnPropertyChanged(nameof(ProtocolApplyText));
        OnPropertyChanged(nameof(HasNodeResults));
        OnPropertyChanged(nameof(HasStats));
        OnPropertyChanged(nameof(HasDiagnostics));
        OnPropertyChanged(nameof(HasNoDiagnostics));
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
