using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Экран «Обзор»: состояние и быстрые действия.</summary>
public sealed class DashboardViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly StatusService _status;
    private readonly TelegramViewModel _telegram;
    private readonly Action<string> _navigate;
    private readonly NetworkMonitorService _network;
    private readonly DispatcherTimer _networkTimer;
    private readonly Dictionary<int, NetworkProcessRow> _processRows = new();
    private readonly Dictionary<int, DateTime> _processSeen = new();
    private static readonly HttpClient DohHttp = new() { Timeout = TimeSpan.FromSeconds(6) };
    private double[] _downloadHistory = new double[60];
    private double[] _uploadHistory = new double[60];
    private string _downloadRateText = "0 Б/с";
    private string _uploadRateText = "0 Б/с";
    private string _networkHint = string.Empty;
    private bool _networkActive;
    private bool _networkPanelVisible;
    private bool _networkHostActive = true;
    private bool _isNetworkExpanded;
    private bool _networkSampleInFlight;
    private int _networkSampleGeneration;

    private string _heroTitle = "Проверяю состояние…";
    private string _heroHint = "ZOC проверит zapret, WARP, DNS и подскажет, что исправить.";
    private string _lastCheckText = "Проверок ещё не было.";
    private string _issuesText = "Проверяю…";
    private string _headerSummary = "zapret: -  ·  WARP: -";
    private string? _lastHealthCheckText;
    private bool _refreshing;
    private bool _servicesChecked;
    private bool _servicesChecking;
    private bool _servicesExpanded;
    private bool _isRemovalMode;
    private string _newServiceUrl = string.Empty;
    private string _servicesCheckedText = "ещё не проверялись";
    private string _servicesSummary = "Проверка идёт с вашего текущего подключения, включая ограничения по региону. Нажмите «Проверить», чтобы увидеть, что открывается.";

    public DashboardViewModel(
        AppSettings settings,
        Journal journal,
        StatusService status,
        ZapretViewModel zapret,
        TelegramViewModel telegram,
        Action<string> navigate)
    {
        _settings = settings;
        _journal = journal;
        _status = status;
        Zapret = zapret;
        _telegram = telegram;
        _navigate = navigate;

        Tiles = new ObservableCollection<StatusTile>
        {
            new("internet", "ИНТЕРНЕТ", "проверка…", ThemeBrushes.Get("MutedBrush")),
            new("dns", "DNS", "проверка…", ThemeBrushes.Get("MutedBrush")),
            new("zapret", "ZAPRET", "проверка…", ThemeBrushes.Get("MutedBrush")),
            new("warp", "WARP", "проверка…", ThemeBrushes.Get("MutedBrush")),
            new("telegram", "TELEGRAM", "проверка…", ThemeBrushes.Get("MutedBrush")),
        };

        CheckStatuses = new ObservableCollection<CheckStatusRow>();
        CheckActions = new ObservableCollection<CheckActionRow>();
        CheckActions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCheckActions));
        _servicesExpanded = settings.ServicesExpanded;
        var hidden = settings.HiddenServices
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var serviceRows = ServiceStatusService.Definitions
            .Where(definition => !hidden.Contains(definition.Key))
            .Select(definition => new ServiceTileRow(definition))
            .ToList();
        serviceRows.AddRange(settings.CustomServices.Select(entry =>
            new ServiceTileRow(CreateCustomDefinition(entry))));
        Services = new ObservableCollection<ServiceTileRow>(serviceRows);

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: ReportError);
        ToggleNetworkCommand = new RelayCommand(ToggleNetwork);
        HealthCheckCommand = new RelayCommand(
            StartHealthCheck,
            () => !OperationManager.Current.IsBusy);
        CheckStrategiesCommand = new RelayCommand(() => _navigate("zapret"));
        CheckServicesCommand = new AsyncRelayCommand(CheckServicesAsync, onError: ReportError);
        OpenServiceCommand = new RelayCommand(
            parameter => OpenServiceSolution(parameter as ServiceTileRow));
        AddServiceCommand = new RelayCommand(AddService);
        ToggleServicesCommand = new RelayCommand(ToggleServices);
        ToggleRemovalModeCommand = new RelayCommand(ToggleRemovalMode);
        RemoveServiceCommand = new RelayCommand(
            parameter => RemoveService(parameter as ServiceTileRow));
        RepairWarpCommand = new AsyncRelayCommand(RepairWarpAsync, onError: ReportError);
        RestartZapretCommand = new AsyncRelayCommand(RestartZapretAsync, onError: ReportError);
        InstallTileCommand = new AsyncRelayCommand(InstallTileAsync, onError: ReportError);
        TileCommand = new AsyncRelayCommand(
            parameter => ToggleTileAsync(parameter as string ?? string.Empty),
            onError: ReportError);

        NetworkProcesses = new ObservableCollection<NetworkProcessRow>();
        NetworkProcessesView = CollectionViewSource.GetDefaultView(NetworkProcesses);
        NetworkProcessesView.SortDescriptions.Add(
            new SortDescription(nameof(NetworkProcessRow.TotalBytesPerSecond), ListSortDirection.Descending));
        if (NetworkProcessesView is ListCollectionView processListView)
        {
            processListView.IsLiveSorting = true;
            processListView.LiveSortingProperties.Add(nameof(NetworkProcessRow.TotalBytesPerSecond));
        }
        _network = new NetworkMonitorService(journal);
        _networkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _networkTimer.Tick += (_, _) => _ = UpdateNetworkSampleAsync();
        _isNetworkExpanded = settings.NetworkExpanded;

        LastCheckText = BuildLastCheckText();
    }

    public ObservableCollection<StatusTile> Tiles { get; }
    public ObservableCollection<ServiceTileRow> Services { get; }
    public ObservableCollection<CheckStatusRow> CheckStatuses { get; }
    public ObservableCollection<CheckActionRow> CheckActions { get; }
    public bool HasCheckActions => CheckActions.Count > 0;
    public ObservableCollection<NetworkProcessRow> NetworkProcesses { get; }
    public ICollectionView NetworkProcessesView { get; }
    public IReadOnlyList<double> DownloadHistory => _downloadHistory;
    public IReadOnlyList<double> UploadHistory => _uploadHistory;

    public bool IsServicesChecking
    {
        get => _servicesChecking;
        private set => Set(ref _servicesChecking, value);
    }

    public bool IsServicesExpanded
    {
        get => _servicesExpanded;
        set
        {
            if (Set(ref _servicesExpanded, value))
            {
                OnPropertyChanged(nameof(ServicesToggleText));
                _settings.ServicesExpanded = value;
                SettingsStore.Save(_settings);
            }
        }
    }

    public string ServicesToggleText => IsServicesExpanded ? "Свернуть" : "Развернуть";

    public bool IsRemovalMode
    {
        get => _isRemovalMode;
        private set
        {
            if (Set(ref _isRemovalMode, value))
            {
                OnPropertyChanged(nameof(RemovalModeText));
            }
        }
    }

    public string RemovalModeText => IsRemovalMode ? "Готово" : "Убрать сервис";

    public string NewServiceUrl
    {
        get => _newServiceUrl;
        set => Set(ref _newServiceUrl, value);
    }

    public string ServicesCheckedText
    {
        get => _servicesCheckedText;
        private set => Set(ref _servicesCheckedText, value);
    }

    public string ServicesSummary
    {
        get => _servicesSummary;
        private set => Set(ref _servicesSummary, value);
    }
    public ZapretViewModel Zapret { get; }

    public string DownloadRateText
    {
        get => _downloadRateText;
        private set => Set(ref _downloadRateText, value);
    }

    public string UploadRateText
    {
        get => _uploadRateText;
        private set => Set(ref _uploadRateText, value);
    }

    public bool IsNetworkExpanded
    {
        get => _isNetworkExpanded;
        private set
        {
            if (!Set(ref _isNetworkExpanded, value))
            {
                return;
            }

            _settings.NetworkExpanded = value;
            try
            {
                SettingsStore.Save(_settings);
            }
            catch (Exception)
            {
                // Настройка не критична.
            }

            OnPropertyChanged(nameof(NetworkToggleGlyph));
            OnPropertyChanged(nameof(NetworkToggleHint));
            _networkSampleGeneration++;
            ApplyNetworkMode();
            if (_networkActive)
            {
                _ = UpdateNetworkSampleAsync();
            }
        }
    }

    public string NetworkToggleGlyph => IsNetworkExpanded ? "\uE70E" : "\uE70D";
    public string NetworkToggleHint => IsNetworkExpanded
        ? "Свернуть панель «Интернет»"
        : "Развернуть панель «Интернет»";

    private void ToggleNetwork() => IsNetworkExpanded = !IsNetworkExpanded;

    public string NetworkHint
    {
        get => _networkHint;
        private set => Set(ref _networkHint, value);
    }

    public string HeroTitle
    {
        get => _heroTitle;
        private set => Set(ref _heroTitle, value);
    }

    public string HeroHint
    {
        get => _heroHint;
        private set => Set(ref _heroHint, value);
    }

    public string LastCheckText
    {
        get => _lastCheckText;
        private set => Set(ref _lastCheckText, value);
    }

    public string IssuesText
    {
        get => _issuesText;
        private set => Set(ref _issuesText, value);
    }

    public string HeaderSummary
    {
        get => _headerSummary;
        private set => Set(ref _headerSummary, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand ToggleNetworkCommand { get; }
    public ICommand HealthCheckCommand { get; }
    public ICommand CheckStrategiesCommand { get; }
    public ICommand CheckServicesCommand { get; }
    public ICommand OpenServiceCommand { get; }
    public ICommand AddServiceCommand { get; }
    public ICommand ToggleServicesCommand { get; }
    public ICommand ToggleRemovalModeCommand { get; }
    public ICommand RemoveServiceCommand { get; }
    public ICommand RepairWarpCommand { get; }
    public ICommand RestartZapretCommand { get; }
    public ICommand InstallTileCommand { get; }
    public ICommand TileCommand { get; }

    public event Action<string>? HeaderChanged;

    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var snapshot = await _status.GetAsync(_settings);
            Apply(snapshot);
            LastCheckText = _lastHealthCheckText ?? BuildLastCheckText();
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Первая автопроверка сервисов — только когда «Обзор» реально открыт.</summary>
    public void EnsureServicesChecked()
    {
        if (_servicesChecked)
        {
            return;
        }

        _servicesChecked = true;
        _ = CheckServicesAsync();
    }

    private async Task CheckServicesAsync()
    {
        if (_servicesChecking)
        {
            return;
        }

        IsServicesChecking = true;
        ServicesCheckedText = "проверяю…";
        ServicesSummary = "Проверяю, что открывается с текущими настройками…";
        foreach (var service in Services)
        {
            service.MarkChecking();
        }

        try
        {
            var results = await ServiceStatusService.CheckAsync(
                Services.Select(service => service.Definition));
            var byKey = results.ToDictionary(result => result.Definition.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var service in Services)
            {
                if (byKey.TryGetValue(service.Key, out var result))
                {
                    service.Update(result);
                }
            }

            var ok = results.Count(result => result.Health == ServiceHealth.Ok);
            var partial = results.Count(result => result.Health == ServiceHealth.Partial);
            var bad = results.Count(result =>
                result.Health is ServiceHealth.Down or ServiceHealth.Region);
            ServicesSummary =
                $"Работает: {ok} · с ограничениями: {partial} · недоступно: {bad}. "
                + "Проверка выполнена с вашего текущего подключения. Нажмите на плитку, чтобы узнать причину.";
            ServicesCheckedText = $"проверено в {DateTime.Now:HH:mm}";
            _journal.Muted(
                $"Проверка сервисов: работает {ok}, частично {partial}, недоступно {bad}.");
        }
        catch (Exception ex)
        {
            ServicesSummary = "Не удалось проверить сервисы: " + ex.Message;
            ServicesCheckedText = "ошибка проверки";
            _journal.Warn("Проверка сервисов: " + ex.Message);
        }
        finally
        {
            IsServicesChecking = false;
        }
    }

    private void OpenServiceSolution(ServiceTileRow? service)
    {
        if (service is null)
        {
            return;
        }

        var dialog = new Zoc.App.ServiceActionWindow(service);
        if (Application.Current?.MainWindow is { } owner && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }

        dialog.ShowDialog();
        switch (dialog.Action)
        {
            case Zoc.App.ServiceAction.AutoFix:
                _ = AutoFixServiceAsync(service);
                break;
            case Zoc.App.ServiceAction.GoDns:
                _navigate("dns");
                break;
            case Zoc.App.ServiceAction.OpenSite:
                OpenServiceSite(service);
                break;
        }
    }

    private async Task AutoFixServiceAsync(ServiceTileRow service)
    {
        using var operation = OperationManager.Current.Begin($"Автопроверка «{service.Name}»");
        OperationManager.Current.Report(5, "Проверяю исходное состояние…");
        _journal.Accent(
            $"Автопроверка «{service.Name}»: Hosts, прямое подключение, Zapret, DNS…");

        var changed = new List<string>();
        var originalHosts = HostsService.ReadText();
        var hostsChanged = false;
        IReadOnlyList<(string Alias, IReadOnlyList<string> Servers)> originalDns =
            Array.Empty<(string, IReadOnlyList<string>)>();
        var dnsChanged = false;
        var originalZapret = Zapret.InstalledStrategy;
        var zapretChanged = false;
        var zapretStoppedByFix = false;
        var zapretStartTypeBefore = string.Empty;
        var ipv6DisabledAdapter = string.Empty;
        var warpConnectedByFix = false;
        var diagnostics = new AutoFixDiagnostics(
            string.Empty, false, Array.Empty<string>(), Array.Empty<string>(),
            null, null, null, Array.Empty<string>());
        var diagnosticNotes = new List<string>();

        async Task<bool> CompleteSuccessAsync()
        {
            OperationManager.Current.Report(100, "Готово.");
            operation.Complete(true);

            var apply = true;
            if (changed.Count > 0)
            {
                var dialog = new AutoFixResultWindow(
                    service.Name, service.Detail, changed, diagnosticNotes);
                if (Application.Current?.MainWindow is { } owner
                    && !ReferenceEquals(owner, dialog))
                {
                    dialog.Owner = owner;
                }

                apply = dialog.ShowDialog() == true;
            }

            if (apply)
            {
                _journal.Ok(changed.Count > 0
                    ? $"Автопроверка «{service.Name}»: доступ получен, изменения применены."
                    : $"Автопроверка «{service.Name}»: доступ уже есть, изменения не требовались.");
                _ = Zapret.RefreshAsync();
                return true;
            }

            await RollbackAsync();
            _journal.Muted(
                $"Автопроверка «{service.Name}»: настройки возвращены в исходное состояние.");
            await CheckSingleServiceAsync(service);
            MessageBox.Show(
                "Настройки возвращены в состояние до проверки.\n\n"
                + $"{service.Name}: {service.StateLabel}.",
                "Автоматическая проверка",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            _ = Zapret.RefreshAsync();
            return false;
        }

        async Task RollbackAsync()
        {
            if (hostsChanged)
            {
                try
                {
                    HostsService.WriteText(originalHosts);
                    _journal.Muted("Автопроверка: hosts восстановлен.");
                }
                catch (Exception ex)
                {
                    _journal.Warn(
                        "Автопроверка: не удалось восстановить hosts: " + ex.Message);
                }
            }

            if (dnsChanged)
            {
                foreach (var (alias, servers) in originalDns)
                {
                    try
                    {
                        if (servers.Count > 0)
                        {
                            await DnsService.SetServersAsync(servers, new[] { alias });
                        }
                        else
                        {
                            await DnsService.ResetAsync(new[] { alias });
                        }
                    }
                    catch (Exception ex)
                    {
                        _journal.Warn(
                            $"Автопроверка: не удалось вернуть DNS адаптера «{alias}»: {ex.Message}");
                    }
                }

                _journal.Muted("Автопроверка: DNS восстановлен.");
            }

            if (zapretChanged && !string.IsNullOrWhiteSpace(originalZapret))
            {
                try
                {
                    await Zapret.InstallStrategyAsync(originalZapret);
                    _journal.Muted("Автопроверка: стратегия Zapret восстановлена.");
                }
                catch (Exception ex)
                {
                    _journal.Warn(
                        "Автопроверка: не удалось вернуть стратегию Zapret: " + ex.Message);
                }
            }
            else if (zapretStoppedByFix)
            {
                try
                {
                    var zapret = new ZapretService(_settings.ZapretDir);
                    await zapret.SetServiceStartTypeAsync(
                        ToScStartType(zapretStartTypeBefore));
                    await zapret.StartServiceAsync();
                    _journal.Muted("Автопроверка: служба Zapret снова запущена.");
                }
                catch (Exception ex)
                {
                    _journal.Warn(
                        "Автопроверка: не удалось запустить службу Zapret: " + ex.Message);
                }
            }

            if (ipv6DisabledAdapter.Length > 0)
            {
                try
                {
                    await NetService.SetIpv6Async(ipv6DisabledAdapter, true);
                    _journal.Muted(
                        $"Автопроверка: IPv6 снова включён на «{ipv6DisabledAdapter}».");
                }
                catch (Exception ex)
                {
                    _journal.Warn("Автопроверка: не удалось включить IPv6: " + ex.Message);
                }
            }

            if (warpConnectedByFix)
            {
                try
                {
                    await WarpService.DisconnectAsync();
                    _journal.Muted("Автопроверка: WARP отключён.");
                }
                catch (Exception ex)
                {
                    _journal.Warn("Автопроверка: не удалось отключить WARP: " + ex.Message);
                }
            }
        }

        await CheckSingleServiceAsync(service);
        OperationManager.Current.Report(10, "Исходное состояние проверено.");
        if (service.Health == ServiceHealth.Ok)
        {
            operation.Complete(true);
            MessageBox.Show(
                $"{service.Name} уже открывается. Изменения не требуются.",
                "Автоматическая проверка",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // Диагностика: DNS, IPv4/IPv6 по отдельности, TLS по IP с SNI,
        // MTU/фрагментация, возможные блокировки winws.
        OperationManager.Current.Report(12, "Проверяю DNS, IPv4/IPv6, TLS, MTU…");
        try
        {
            diagnostics = await AutoFixDiagnosticsService.AnalyzeAsync(
                service.SiteUrl, _settings.ZapretDir);
            diagnosticNotes.AddRange(diagnostics.BuildSummary());
            foreach (var note in diagnosticNotes)
            {
                _journal.Muted("Диагностика: " + note);
            }
        }
        catch (Exception ex)
        {
            _journal.Warn($"Автопроверка: диагностика: {ex.Message}");
        }

        // 1. Hosts: убираем блокирующие записи и добавляем прямой маршрут по IP.
        OperationManager.Current.Report(15, "Проверяю DNS и Hosts…");
        var systemDnsOk = diagnostics.Host.Length > 0
            ? diagnostics.SystemDnsOk
            : await SystemDnsResolvesAsync(service.SiteUrl);
        try
        {
            var blockRemoved = RemoveHostsBlock(service.SiteUrl);
            var routeAdded = await AddHostsRouteAsync(service.SiteUrl);
            hostsChanged = blockRemoved || routeAdded;
            if (hostsChanged)
            {
                var host = HostOf(service.SiteUrl);
                changed.Add(routeAdded
                    ? systemDnsOk
                        ? $"Hosts: добавлен прямой маршрут для {host}."
                        : $"Hosts: добавлен прямой маршрут для {host}, системный DNS не отвечал."
                    : $"Hosts: удалены блокирующие записи для {host}.");
            }
        }
        catch (Exception ex)
        {
            _journal.Warn(
                $"Автопроверка Hosts для «{service.Name}»: {ex.Message}");
        }

        await CheckSingleServiceAsync(service);
        OperationManager.Current.Report(30, "Hosts проверен.");
        if (service.Health == ServiceHealth.Ok)
        {
            await CompleteSuccessAsync();
            return;
        }

        // 2. Если IPv4 работает, а IPv6 нет — пробуем отключить IPv6 на адаптере.
        if (WindowsNative.IsAdmin() && diagnostics.Ipv6OnlyProblem)
        {
            OperationManager.Current.Report(32, "Пробую IPv4 без IPv6…");
            try
            {
                var adapter = await NetService.ActiveAdapterAsync();
                if (adapter.Length > 0 && await NetService.Ipv6EnabledAsync(adapter))
                {
                    await NetService.SetIpv6Async(adapter, false);
                    await Task.Delay(800);
                    await CheckSingleServiceAsync(service);
                    if (service.Health == ServiceHealth.Ok)
                    {
                        ipv6DisabledAdapter = adapter;
                        changed.Add(
                            $"IPv6: отключён на адаптере «{adapter}» — "
                            + "сервис открывается по IPv4.");
                        await CompleteSuccessAsync();
                        return;
                    }

                    await NetService.SetIpv6Async(adapter, true);
                    _journal.Muted(
                        "Автопроверка: IPv6 возвращён, доступ не появился.");
                }
            }
            catch (Exception ex)
            {
                _journal.Warn($"Автопроверка IPv6: {ex.Message}");
            }
        }

        // 3. Проверяем, открывается ли сервис напрямую, без Zapret.
        if (WindowsNative.IsAdmin() && !string.IsNullOrWhiteSpace(_settings.ZapretDir))
        {
            OperationManager.Current.Report(35, "Проверяю соединение без Zapret…");
            var direct = await TryDirectConnectionAsync(service);
            if (direct.Ok)
            {
                zapretStoppedByFix = true;
                zapretStartTypeBefore = direct.StartType;
                changed.Add(
                    "Zapret: служба остановлена и переведена в ручной запуск — "
                    + "сервис открывается напрямую, без обхода.");
                OperationManager.Current.Report(60, "Прямое соединение работает.");
                await CompleteSuccessAsync();
                return;
            }
        }

        // 4. WARP: для сервисов, закрытых по региону или при блокировке TLS по IP.
        var warpWorthTrying = service.Definition.UnavailableInRussia
                              || service.Health == ServiceHealth.Region
                              || diagnostics.TlsBlocked;
        if (WindowsNative.IsAdmin() && warpWorthTrying)
        {
            try
            {
                var warp = await WarpService.GetStatusAsync(
                    OperationManager.Current.Token);
                if (warp.Installed && warp.Connected != true)
                {
                    OperationManager.Current.Report(50, "Пробую подключить WARP…");
                    await WarpService.ConnectAsync(
                        cancellationToken: OperationManager.Current.Token);
                    await CheckSingleServiceAsync(service);
                    if (service.Health == ServiceHealth.Ok)
                    {
                        warpConnectedByFix = true;
                        changed.Add(
                            "WARP: подключён — сервис открывается через Cloudflare WARP.");
                        await CompleteSuccessAsync();
                        return;
                    }

                    await WarpService.DisconnectAsync(
                        OperationManager.Current.Token);
                    _journal.Muted(
                        "Автопроверка: WARP не помог, соединение возвращено.");
                }
            }
            catch (Exception ex)
            {
                _journal.Warn($"Автопроверка WARP: {ex.Message}");
                try
                {
                    await WarpService.DisconnectAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // WARP мог не подключиться.
                }
            }
        }

        // 5. Zapret: пробуем лучшую стратегию из последнего теста.
        if (service.NavKey == "zapret")
        {
            _navigate("zapret");
            if (WindowsNative.IsAdmin() && !string.IsNullOrWhiteSpace(originalZapret))
            {
                var best = Zapret.TestResults
                    .FirstOrDefault(row => row.IsBest)
                    ?.Strategy;
                if (!string.IsNullOrWhiteSpace(best)
                    && !best.Equals(originalZapret, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        OperationManager.Current.Report(65, $"Пробую стратегию «{best}»…");
                        await Zapret.InstallStrategyAsync(best);
                        zapretChanged = true;
                        changed.Add($"Zapret: включена стратегия «{best}».");
                        await CheckSingleServiceAsync(service);
                        if (service.Health == ServiceHealth.Ok)
                        {
                            await CompleteSuccessAsync();
            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        _journal.Warn($"Автопроверка Zapret: {ex.Message}");
                    }
                }
            }
        }

        // 4. DNS: пробуем профили, которые чаще всего помогают ИИ-сервисам.
        if (service.NavKey == "dns")
        {
            if (WindowsNative.IsAdmin())
            {
                try
                {
                    originalDns = await DnsService.CurrentAsync();
                }
                catch (Exception ex)
                {
                    _journal.Warn($"Не удалось сохранить текущий DNS: {ex.Message}");
                }

                foreach (var key in new[] { "dns-ai", "cloudflare", "google" })
                {
                    try
                    {
                        OperationManager.Current.Report(75, "DNS " + DnsPresetName(key) + "…");
                        await DnsService.ApplyPresetAsync(key);
                        dnsChanged = true;
                        changed.Add($"DNS: применён профиль «{DnsPresetName(key)}».");
                        await CheckSingleServiceAsync(service);
                        if (service.Health == ServiceHealth.Ok)
                        {
                            await CompleteSuccessAsync();
            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        _journal.Warn($"Автопроверка DNS ({key}): {ex.Message}");
                    }
                }
            }
            else
            {
                _navigate("dns");
            }
        }

        await CheckSingleServiceAsync(service);
        OperationManager.Current.Report(90, "Проверяю результат.");
        if (service.Health == ServiceHealth.Ok)
        {
            await CompleteSuccessAsync();
            return;
        }

        // Не помогло — возвращаем hosts, DNS и стратегию Zapret.
        await RollbackAsync();
        OperationManager.Current.Report(100, "Готово.");
        operation.Complete(false);
        MessageBox.Show(
            "Необходимо включить VPN или поменять DNS-сервер на подходящий.\n\n"
            + $"{service.Name}: {service.Detail}\n\n"
            + "Изменения, сделанные автопроверкой, возвращены обратно.",
            "Автоматическая проверка",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    /// <summary>
    /// Временно останавливает службу Zapret и проверяет сервис без обхода.
    /// Если сервис открылся, служба остаётся остановленной до выбора
    /// пользователя в окне результата; иначе запускается обратно.
    /// </summary>
    private async Task<(bool Ok, string StartType)> TryDirectConnectionAsync(
        ServiceTileRow service)
    {
        var root = _settings.ZapretDir;
        if (!WindowsNative.IsAdmin() || string.IsNullOrWhiteSpace(root))
        {
            return (false, string.Empty);
        }

        var zapret = new ZapretService(root);
        try
        {
            var status = await zapret.GetStatusAsync();
            if (!status.Service.Installed || !status.Service.Running)
            {
                return (false, string.Empty);
            }
        }
        catch (Exception)
        {
            return (false, string.Empty);
        }

        var startType = "AUTO_START";
        try
        {
            var current = await zapret.GetServiceStartTypeAsync();
            if (!string.IsNullOrWhiteSpace(current))
            {
                startType = current;
            }
        }
        catch (Exception)
        {
            // Оставим значение по умолчанию.
        }

        var stopped = false;
        try
        {
            await zapret.StopServiceAsync(ignoreErrors: true);
            stopped = true;
            await Task.Delay(700);
            await CheckSingleServiceAsync(service);
            if (service.Health == ServiceHealth.Ok)
            {
                try
                {
                    await zapret.SetServiceStartTypeAsync("demand");
                }
                catch (Exception ex)
                {
                    _journal.Warn(
                        "Автопроверка: не удалось перевести Zapret в ручной запуск: "
                        + ex.Message);
                }

                _journal.Muted("Автопроверка: без Zapret сервис открывается.");
                return (true, startType);
            }
        }
        catch (Exception ex)
        {
            _journal.Warn($"Автопроверка: проверка без Zapret: {ex.Message}");
        }

        if (stopped)
        {
            try
            {
                await zapret.StartServiceAsync();
                _journal.Muted("Автопроверка: служба Zapret снова запущена.");
            }
            catch (Exception ex)
            {
                _journal.Warn(
                    "Автопроверка: не удалось запустить службу Zapret: " + ex.Message);
            }
        }

        return (false, startType);
    }

    private static string ToScStartType(string registryValue) => registryValue switch
    {
        "DEMAND_START" => "demand",
        "DISABLED" => "disabled",
        _ => "auto",
    };


    private static async Task<bool> SystemDnsResolvesAsync(string siteUrl)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(uri.Host);
            return addresses.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string HostOf(string siteUrl) =>
        Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri)
        && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : siteUrl;

    private static string DnsPresetName(string key) => key switch
    {
        "dns-ai" => "DNS-AI",
        "cloudflare" => "Cloudflare",
        "google" => "Google",
        _ => key,
    };

    private static bool RemoveHostsBlock(string siteUrl)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var text = HostsService.ReadText();
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        var changed = false;
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2
                || parts[0] is not ("0.0.0.0" or "127.0.0.1")
                || !parts.Skip(1).Any(name =>
                    name.Equals(uri.Host, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("." + uri.Host, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            lines.RemoveAt(index);
            changed = true;
        }

        if (changed)
        {
            HostsService.WriteText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }

        return changed;
    }

    private static async Task<bool> AddHostsRouteAsync(string siteUrl)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        var host = uri.Host;
        var text = HostsService.ReadText();
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        var alreadyRouted = lines.Any(line =>
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                return false;
            }

            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2
                   && parts[0] is not ("0.0.0.0" or "127.0.0.1")
                   && parts.Skip(1).Any(name =>
                       name.Equals(host, StringComparison.OrdinalIgnoreCase));
        });
        if (alreadyRouted)
        {
            return false;
        }

        var ips = await ResolvePublicIpsAsync(host);
        if (ips.Count == 0)
        {
            return false;
        }

        while (lines.Count > 0 && lines[^1].Trim().Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        lines.Add("# ZOC service route: " + host);
        foreach (var ip in ips.Take(4))
        {
            lines.Add(ip + " " + host);
        }

        HostsService.WriteText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
        return true;
    }

    private static async Task<IReadOnlyList<string>> ResolvePublicIpsAsync(string host)
    {
        var http = DohHttp;
        foreach (var url in new[]
                 {
                     $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(host)}&type=A",
                     $"https://dns.google/resolve?name={Uri.EscapeDataString(host)}&type=A",
                 })
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("accept", "application/dns-json");
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync());
                if (!document.RootElement.TryGetProperty("Answer", out var answers)
                    || answers.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var ips = answers.EnumerateArray()
                    .Where(answer =>
                        answer.TryGetProperty("type", out var type)
                        && type.GetInt32() == 1
                        && answer.TryGetProperty("data", out var data)
                        && data.ValueKind == JsonValueKind.String)
                    .Select(answer => answer.GetProperty("data").GetString() ?? string.Empty)
                    .Where(ip => !string.IsNullOrWhiteSpace(ip))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (ips.Count > 0)
                {
                    return ips;
                }
            }
            catch (Exception)
            {
                // Пробуем следующий DoH.
            }
        }

        return Array.Empty<string>();
    }

    private void OpenServiceSite(ServiceTileRow service)
    {
        if (string.IsNullOrWhiteSpace(service.SiteUrl))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(service.SiteUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _journal.Warn($"Не удалось открыть {service.SiteUrl}: {ex.Message}");
        }
    }

    public Task CheckServiceAsync(ServiceTileRow service) =>
        CheckSingleServiceAsync(service);

    private async Task CheckSingleServiceAsync(ServiceTileRow service)
    {
        service.MarkChecking();
        try
        {
            var results = await ServiceStatusService.CheckAsync(new[] { service.Definition });
            if (results.Count > 0)
            {
                service.Update(results[0]);
            }

            ServicesCheckedText = $"проверено в {DateTime.Now:HH:mm}";
        }
        catch (Exception ex)
        {
            _journal.Warn($"Проверка {service.Name}: {ex.Message}");
        }
    }

    private void AddService()
    {
        var raw = NewServiceUrl.Trim();
        if (raw.Length == 0)
        {
            ServicesSummary = "Введите ссылку на сервис, например https://example.com.";
            return;
        }

        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            raw = "https://" + raw;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            ServicesSummary = "Ссылка должна быть вида https://example.com.";
            return;
        }

        var url = uri.AbsoluteUri;
        if (Services.Any(service =>
                service.SiteUrl.Equals(url, StringComparison.OrdinalIgnoreCase)))
        {
            ServicesSummary = "Такой сервис уже есть в сетке.";
            return;
        }

        var name = BuildCustomServiceName(uri);
        var entry = new CustomServiceEntry
        {
            Name = name,
            Url = url,
            IconUrl = $"https://www.google.com/s2/favicons?domain={uri.Host}&sz=64",
        };
        _settings.CustomServices.Add(entry);
        SettingsStore.Save(_settings);

        var row = new ServiceTileRow(CreateCustomDefinition(entry));
        Services.Add(row);
        NewServiceUrl = string.Empty;
        ServicesSummary = $"Добавлен сервис «{name}». Проверяю доступ…";
        _ = CheckSingleServiceAsync(row);
    }

    private void ToggleServices()
    {
        IsServicesExpanded = !IsServicesExpanded;
    }

    private void ToggleRemovalMode()
    {
        if (!IsServicesExpanded)
        {
            IsServicesExpanded = true;
        }

        IsRemovalMode = !IsRemovalMode;
        ServicesSummary = IsRemovalMode
            ? "Наведите на плитку и нажмите в любом месте, чтобы убрать сервис. Когда закончите — «Готово»."
            : "Режим удаления выключен.";
    }

    private void RemoveService(ServiceTileRow? service)
    {
        if (service is null || !IsRemovalMode)
        {
            return;
        }

        if (!service.CanRemove)
        {
            ServicesSummary = $"Сервис «{service.Name}» удалить нельзя.";
            return;
        }

        Services.Remove(service);
        if (service.IsCustom)
        {
            var entry = _settings.CustomServices.FirstOrDefault(item =>
                item.Url.Equals(service.SiteUrl, StringComparison.OrdinalIgnoreCase));
            if (entry is not null)
            {
                _settings.CustomServices.Remove(entry);
            }
        }
        else if (!_settings.HiddenServices.Contains(service.Key, StringComparer.OrdinalIgnoreCase))
        {
            _settings.HiddenServices.Add(service.Key);
        }

        SettingsStore.Save(_settings);
        ServicesSummary = $"Сервис «{service.Name}» убран. Можно удалить ещё один или нажать «Готово».";
    }

    private static ServiceDefinition CreateCustomDefinition(CustomServiceEntry entry)
    {
        var uri = Uri.TryCreate(entry.Url, UriKind.Absolute, out var parsed)
            ? parsed
            : null;
        var name = string.IsNullOrWhiteSpace(entry.Name)
            ? BuildCustomServiceName(uri)
            : entry.Name.Trim();
        var iconUrl = string.IsNullOrWhiteSpace(entry.IconUrl)
            ? uri is null
                ? string.Empty
                : $"https://www.google.com/s2/favicons?domain={uri.Host}&sz=64"
            : entry.IconUrl;
        var initial = name.Length > 0
            ? name[..1].ToUpperInvariant()
            : "?";

        return new ServiceDefinition(
            "custom:" + (uri?.Host ?? name) + (uri?.AbsolutePath ?? string.Empty),
            name,
            initial,
            "#5B6475",
            "network",
            "Ваш сервис. Проверяется по указанной ссылке.",
            new[] { new ServicePoint("сайт", entry.Url) },
            iconUrl,
            true);
    }

    private static string BuildCustomServiceName(Uri? uri)
    {
        if (uri is null || string.IsNullOrWhiteSpace(uri.Host))
        {
            return "Мой сервис";
        }

        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Host[4..]
            : uri.Host;
        var label = host.Split('.')[0].Replace('-', ' ').Replace('_', ' ');
        if (label.Length == 0)
        {
            return host;
        }

        return label.Length <= 3
            ? label.ToUpperInvariant()
            : char.ToUpperInvariant(label[0]) + label[1..];
    }

    private void Apply(StatusSnapshot snapshot)
    {
        SetTile("internet", snapshot.Internet switch
        {
            null => "проверка…",
            true => "работает",
            false => "нет связи",
        }, snapshot.Internet switch
        {
            null => "MutedBrush",
            true => "SuccessBrush",
            false => "DangerBrush",
        });

        SetTile("dns", string.IsNullOrWhiteSpace(snapshot.Dns) ? "не прочитан" : snapshot.Dns,
            snapshot.Dns is "не прочитан" or "" ? "MutedBrush" : "SuccessBrush");

        if (!snapshot.ZapretValid)
        {
            SetTile("zapret", "не настроен", "DangerBrush");
        }
        else if (snapshot.ZapretRunning)
        {
            var strategy = snapshot.ZapretStrategy.Trim();
            SetTile("zapret", strategy.Length > 0 ? strategy[..Math.Min(30, strategy.Length)] : "работает", "SuccessBrush");
        }
        else
        {
            SetTile("zapret", "остановлен", "WarningBrush");
        }

        SetTileInstall("zapret", !snapshot.ZapretValid, "Установить zapret");
        SetTileInstall("warp", !snapshot.WarpInstalled, "Установить WARP");
        SetTileInstall("telegram", !snapshot.TelegramServiceInstalled, "Установить TelegramProxy");

        if (!snapshot.WarpInstalled)
        {
            SetTile("warp", "не установлен", "MutedBrush");
        }
        else if (!snapshot.WarpServiceRunning)
        {
            SetTile("warp", "служба остановлена", "WarningBrush");
        }
        else if (!string.IsNullOrEmpty(snapshot.WarpError))
        {
            SetTile("warp", "ошибка", "DangerBrush");
        }
        else if (snapshot.WarpConnected == true)
        {
            SetTile("warp", "подключён", "SuccessBrush");
        }
        else
        {
            SetTile("warp", "отключён", "WarningBrush");
        }

        if (!snapshot.TelegramServiceInstalled)
        {
            SetTile("telegram", "не установлена", "MutedBrush");
        }
        else if (!snapshot.TelegramServiceRunning)
        {
            SetTile("telegram", "остановлена", "WarningBrush");
        }
        else
        {
            SetTile("telegram", "работает", "SuccessBrush");
        }

        if (!snapshot.ZapretValid)
        {
            HeroTitle = "Сначала укажите папку zapret";
            HeroHint = "Откройте «Настройки» и выберите папку zapret-discord-youtube.";
        }
        else if (snapshot.ZapretRunning && snapshot.WarpInstalled && snapshot.WarpConnected == true)
        {
            HeroTitle = "Всё работает";
            HeroHint = "zapret запущен, WARP в порядке. Можно проверить стратегии или игры.";
        }
        else if (!snapshot.ZapretRunning)
        {
            HeroTitle = "zapret остановлен";
            HeroHint = "Нажмите «Проверить и починить всё» — ZOC запустит zapret и проверит WARP.";
        }
        else if (!snapshot.WarpInstalled)
        {
            HeroTitle = "zapret работает";
            HeroHint = "Cloudflare WARP не установлен. При необходимости установите его во вкладке WARP — остальные сервисы уже работают.";
        }
        else
        {
            HeroTitle = "Требуется внимание";
            HeroHint = "WARP не подключён. Нажмите «Проверить и починить всё» — ZOC попробует восстановить подключение.";
        }

        IssuesText = BuildIssues(snapshot);
        BuildCheckStatuses(snapshot);

        var zapretText = !snapshot.ZapretValid
            ? "не настроен"
            : snapshot.ZapretRunning ? "работает" : "остановлен";
        var warpText = !snapshot.WarpInstalled
            ? "не установлен"
            : !snapshot.WarpServiceRunning
                ? "служба остановлена"
                : snapshot.WarpConnected switch
                {
                    true => "подключён",
                    false => "отключён",
                    _ => "—",
                };

        HeaderSummary = $"zapret: {zapretText}  ·  WARP: {warpText}";
        HeaderChanged?.Invoke(HeaderSummary);
    }

    private static string BuildIssues(StatusSnapshot snapshot)
    {
        var issues = new List<string>();

        if (!snapshot.ZapretValid)
        {
            issues.Add("папка zapret не настроена");
        }
        else if (!snapshot.ZapretRunning)
        {
            issues.Add("zapret остановлен");
        }

        if (!snapshot.WarpInstalled)
        {
            issues.Add("WARP не установлен");
        }
        else if (!snapshot.WarpServiceRunning)
        {
            issues.Add("служба WARP остановлена");
        }
        else if (!string.IsNullOrEmpty(snapshot.WarpError))
        {
            issues.Add("WARP не отвечает");
        }
        else if (snapshot.WarpConnected == false)
        {
            issues.Add("WARP отключён");
        }

        return issues.Count == 0
            ? "Проблем не найдено. Все основные компоненты работают."
            : "Что исправить: " + string.Join(", ", issues) + ".";
    }

    private void AddCheckAction(string text, CheckState state) =>
        CheckActions.Add(new CheckActionRow(text, state));

    private void BuildCheckStatuses(StatusSnapshot snapshot)
    {
        CheckStatuses.Clear();

        var dnsValue = string.IsNullOrWhiteSpace(snapshot.Dns) || snapshot.Dns == "не задан"
            ? "не задан"
            : snapshot.Dns;
        var dnsState = dnsValue == "не задан" ? CheckState.Warn : CheckState.Ok;
        CheckStatuses.Add(new CheckStatusRow(
            "DNS", dnsValue, "DNS-серверы, которые использует система", dnsState));

        string warpValue;
        CheckState warpState;
        string warpDetail;
        if (!snapshot.WarpInstalled)
        {
            warpValue = "не установлен";
            warpState = CheckState.Muted;
            warpDetail = "Cloudflare WARP не установлен.";
        }
        else if (!snapshot.WarpServiceRunning)
        {
            warpValue = "служба остановлена";
            warpState = CheckState.Warn;
            warpDetail = "Служба Cloudflare WARP остановлена.";
        }
        else if (!string.IsNullOrEmpty(snapshot.WarpError))
        {
            warpValue = "ошибка";
            warpState = CheckState.Error;
            warpDetail = snapshot.WarpError;
        }
        else if (snapshot.WarpConnected == true)
        {
            warpValue = "подключён";
            warpState = CheckState.Ok;
            warpDetail = snapshot.WarpState;
        }
        else
        {
            warpValue = "отключён";
            warpState = CheckState.Warn;
            warpDetail = snapshot.WarpState;
        }

        CheckStatuses.Add(new CheckStatusRow("WARP", warpValue, warpDetail, warpState));

        var zapretValue = !snapshot.ZapretValid
            ? "не настроен"
            : snapshot.ZapretRunning ? "работает" : "остановлен";
        var zapretState = !snapshot.ZapretValid
            ? CheckState.Error
            : snapshot.ZapretRunning ? CheckState.Ok : CheckState.Warn;
        CheckStatuses.Add(new CheckStatusRow(
            "ZAPRET", zapretValue,
            string.IsNullOrWhiteSpace(snapshot.ZapretStrategy)
                ? "Служба zapret"
                : snapshot.ZapretStrategy,
            zapretState));

        var telegramValue = !snapshot.TelegramServiceInstalled
            ? "не установлена"
            : snapshot.TelegramServiceRunning ? "работает" : "остановлена";
        var telegramState = !snapshot.TelegramServiceInstalled
            ? CheckState.Muted
            : snapshot.TelegramServiceRunning ? CheckState.Ok : CheckState.Warn;
        CheckStatuses.Add(new CheckStatusRow(
            "TGPROXY", telegramValue,
            "Служба ZOC Telegram Proxy",
            telegramState));
    }

    private static string BuildLastCheckText()
    {
        try
        {
            var latest = Directory
                .EnumerateFiles(AppPaths.ResultsDir, "*.txt")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latest is not null)
            {
                return $"Последний отчёт: {latest.Name} · {latest.LastWriteTime:dd.MM HH:mm}";
            }
        }
        catch (Exception)
        {
            // Папка отчётов может быть недоступна.
        }

        return "Проверок ещё не было. Нажмите «Проверить и починить всё» или «Проверить стратегии».";
    }

    public Task ShutdownNetworkAsync()
    {
        _networkTimer.Stop();
        _networkActive = false;
        _networkSampleGeneration++;
        return _network.DisposeAsync();
    }

    /// <summary>
    /// Возобновляет мониторинг для панели «Интернет» на открытом «Обзоре».
    /// В свёрнутом виде ETW не запускается — опрашиваются только общие скорости.
    /// </summary>
    public void ResumeNetworkMonitoring()
    {
        if (_networkActive)
        {
            return;
        }

        _networkActive = true;
        _networkSampleGeneration++;
        _networkTimer.Start();
        ApplyNetworkMode();
        _ = UpdateNetworkSampleAsync();
    }

    public void PauseNetworkMonitoring()
    {
        _networkActive = false;
        _networkSampleGeneration++;
        _networkTimer.Stop();
        _network.Stop();
    }

    /// <summary>Секция «Интернет» видна в области прокрутки «Обзора».</summary>
    public void SetNetworkPanelVisible(bool visible)
    {
        if (_networkPanelVisible == visible)
        {
            return;
        }

        _networkPanelVisible = visible;
        ApplyNetworkMode();
    }

    /// <summary>Главное окно активно; в фоне ETW не запускаем.</summary>
    public void SetHostActive(bool active)
    {
        if (_networkHostActive == active)
        {
            return;
        }

        _networkHostActive = active;
        ApplyNetworkMode();
        if (_networkActive)
        {
            if (active)
            {
                if (!_networkTimer.IsEnabled)
                {
                    _networkTimer.Start();
                    _ = UpdateNetworkSampleAsync();
                }
            }
            else
            {
                _networkTimer.Stop();
            }
        }
    }

    private void ApplyNetworkMode()
    {
        if (!_networkActive)
        {
            return;
        }

        if (IsNetworkExpanded && _networkPanelVisible && _networkHostActive)
        {
            _network.Start();
        }
        else
        {
            // ETW запускаем только когда панель реально видна на экране:
            // иначе он обрабатывал бы каждый пакет системы вхолостую.
            _network.Stop();
        }
    }

    private async Task UpdateNetworkSampleAsync()
    {
        if (!_networkActive || _networkSampleInFlight)
        {
            return;
        }

        _networkSampleInFlight = true;
        var generation = _networkSampleGeneration;
        var expanded = IsNetworkExpanded && _networkPanelVisible && _networkHostActive;

        // Сбор метрик сети и процессов выполняем в фоне: перечисление
        // интерфейсов, процесса и MainModule не должно подвешивать UI.
        (NetworkSample? Sample, double Down, double Up, string? Error) snapshot;
        try
        {
            snapshot = await Task.Run(() =>
            {
                try
                {
                    if (expanded)
                    {
                        var sample = _network.Sample();
                        return ((NetworkSample?)sample,
                            sample.DownloadBytesPerSecond,
                            sample.UploadBytesPerSecond,
                            (string?)null);
                    }

                    var totals = _network.SampleTotals();
                    return ((NetworkSample?)null,
                        totals.DownloadBytesPerSecond,
                        totals.UploadBytesPerSecond,
                        (string?)null);
                }
                catch (Exception ex)
                {
                    return ((NetworkSample?)null, 0d, 0d, (string?)ex.Message);
                }
            }).ConfigureAwait(true);
        }
        finally
        {
            _networkSampleInFlight = false;
        }

        if (!_networkActive)
        {
            return;
        }

        if (generation != _networkSampleGeneration)
        {
            // Пока шёл замер, пользователь свернул/развернул панель —
            // сразу запускаем актуальный замер, не применяя устаревший.
            _ = UpdateNetworkSampleAsync();
            return;
        }

        if (snapshot.Error is not null)
        {
            NetworkHint = "Ошибка мониторинга сети: " + snapshot.Error;
            return;
        }

        DownloadRateText = NetworkProcessRow.FormatRate(snapshot.Down);
        UploadRateText = NetworkProcessRow.FormatRate(snapshot.Up);

        if (!expanded)
        {
            return;
        }

        var sample = snapshot.Sample;
        if (sample is null)
        {
            return;
        }

        var download = new double[_downloadHistory.Length];
        Array.Copy(_downloadHistory, 1, download, 0, download.Length - 1);
        download[^1] = sample.DownloadBytesPerSecond;
        _downloadHistory = download;

        var upload = new double[_uploadHistory.Length];
        Array.Copy(_uploadHistory, 1, upload, 0, upload.Length - 1);
        upload[^1] = sample.UploadBytesPerSecond;
        _uploadHistory = upload;
        OnPropertyChanged(nameof(DownloadHistory));
        OnPropertyChanged(nameof(UploadHistory));

        var seen = new HashSet<int>();
        var now = DateTime.UtcNow;
        foreach (var process in sample.Processes)
        {
            seen.Add(process.Pid);
            _processSeen[process.Pid] = now;
            if (!_processRows.TryGetValue(process.Pid, out var row))
            {
                row = new NetworkProcessRow(process.Pid, process.Name, process.Path);
                _processRows[process.Pid] = row;
                NetworkProcesses.Add(row);
            }
            else if (!row.Name.Equals(process.Name, StringComparison.Ordinal)
                     || !row.Path.Equals(process.Path, StringComparison.Ordinal))
            {
                row.UpdateMeta(process.Name, process.Path);
            }

            row.Update(process.DownloadBytesPerSecond, process.UploadBytesPerSecond);
        }

        foreach (var pair in _processRows.ToList())
        {
            if (seen.Contains(pair.Key))
            {
                continue;
            }

            pair.Value.DownBytesPerSecond = 0;
            pair.Value.UpBytesPerSecond = 0;
            if (!_processSeen.TryGetValue(pair.Key, out var lastSeen)
                || now - lastSeen > TimeSpan.FromSeconds(10))
            {
                _processRows.Remove(pair.Key);
                _processSeen.Remove(pair.Key);
                NetworkProcesses.Remove(pair.Value);
            }
        }

        // Сортировка теперь live (см. конструктор), полный Refresh каждую
        // секунду сбрасывал контейнеры и выделение в списке процессов.
        NetworkHint = !_network.PerProcessAvailable
            ? _network.IsStarting
                ? "Запуск мониторинга по процессам…"
                : string.IsNullOrWhiteSpace(_network.PerProcessError)
                    ? "Список по процессам недоступен."
                    : "Список по процессам недоступен: " + _network.PerProcessError
            : NetworkProcesses.Count == 0
                ? "Нет активных сетевых процессов."
                : string.Empty;
    }

    private void SetTile(string key, string value, string brushKey)
    {
        var tile = Tiles.FirstOrDefault(t => t.Key == key);
        if (tile is null)
        {
            return;
        }

        tile.Value = value;
        tile.DotBrush = ThemeBrushes.Get(brushKey);
    }

    private void SetTileInstall(string key, bool show, string text)
    {
        var tile = Tiles.FirstOrDefault(t => t.Key == key);
        if (tile is null)
        {
            return;
        }

        tile.ShowInstall = show;
        tile.InstallText = text;
    }

    private async Task InstallTileAsync(object? parameter)
    {
        switch (parameter as string)
        {
            case "warp":
                await InstallWarpFromTileAsync();
                break;
            case "zapret":
                await InstallZapretFromTileAsync();
                break;
            case "telegram":
                await InstallTelegramFromTileAsync();
                break;
        }
    }

    private async Task ToggleTileAsync(string key)
    {
        var token = OperationManager.Current.Token;
        switch (key)
        {
            case "internet":
                await RefreshAsync();
                _journal.Muted("Статусы обновлены.");
                return;
            case "dns":
                _navigate("dns");
                return;
            case "zapret":
                if (!WindowsNative.IsAdmin())
                {
                    _journal.Warn("Для управления службой zapret нужны права администратора.");
                    return;
                }

                if (!AppPaths.IsZapretDir(_settings.ZapretDir))
                {
                    _journal.Warn("Папка zapret не настроена — укажите её в разделе Zapret → «Управление».");
                    _navigate("zapret");
                    return;
                }

                var zapret = new ZapretService(_settings.ZapretDir);
                var service = await zapret.GetServiceAsync(token);
                if (!service.Installed)
                {
                    _journal.Warn("Служба zapret не установлена — установите её на вкладке Zapret.");
                    _navigate("zapret");
                    return;
                }

                OperationManager.Current.SetTitle(service.Running ? "Остановка zapret" : "Запуск zapret");
                var zapretMessage = service.Running
                    ? await zapret.StopServiceAsync(cancellationToken: token)
                    : await zapret.StartServiceAsync(token);
                _journal.Ok(zapretMessage);
                break;

            case "warp":
                if (WarpService.FindCli() is null)
                {
                    _journal.Warn("Cloudflare WARP не установлен.");
                    _navigate("warp");
                    return;
                }

                OperationManager.Current.SetTitle("Переключение WARP");
                var warp = await WarpService.GetStatusAsync(token);
                var warpMessage = warp.Connected == true
                    ? await WarpService.DisconnectAsync(token)
                    : await WarpService.ConnectAsync(_settings.WarpProtocol, token);
                _journal.Ok(warpMessage);
                break;

            case "telegram":
                await _telegram.RefreshAsync();
                if (!_telegram.ServiceInstalled)
                {
                    _journal.Warn("Служба TelegramProxy не установлена.");
                    _navigate("telegram");
                    return;
                }

                OperationManager.Current.SetTitle(
                    _telegram.IsRunning ? "Остановка Telegram-прокси" : "Запуск Telegram-прокси");
                await _telegram.ToggleFromTrayAsync();
                break;
        }

        await RefreshAsync();
    }

    private async Task InstallTelegramFromTileAsync()
    {
        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для установки службы TelegramProxy нужны права администратора.");
            MessageBox.Show(
                "Для установки службы TelegramProxy нужны права администратора.\n"
                + "Запустите ZOC от имени администратора.",
                "Telegram Proxy",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "Установить службу TelegramProxy и сразу применить прокси в Telegram?\n\n"
            + "Служба будет запускаться вместе с Windows и продолжит работать после закрытия ZOC.",
            "Telegram Proxy",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _journal.Accent("Установка службы TelegramProxy…");
            var message = await _telegram.InstallServiceAndApplyAsync();
            _journal.Ok(message);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _journal.Error("Telegram Proxy: " + ex.Message);
            MessageBox.Show(ex.Message, "Telegram Proxy", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task InstallWarpFromTileAsync()
    {
        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для установки WARP нужны права администратора.");
            MessageBox.Show(
                "Для установки WARP нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Cloudflare WARP",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "Установить Cloudflare WARP? ZOC использует встроенный установщик, если он есть в сборке, иначе скачает официальный установщик Cloudflare.",
            "Cloudflare WARP",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _journal.Accent("Установка Cloudflare WARP…");
            var message = await WarpService.InstallAsync(_journal.AddByKind);
            _journal.Ok(message);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _journal.Error("WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "Cloudflare WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task InstallZapretFromTileAsync()
    {
        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для установки zapret нужны права администратора.");
            MessageBox.Show(
                "Для установки zapret нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Установка zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "Скачать zapret, проверить все стратегии и установить лучшую?\n\n"
            + "Проверка всех стратегий занимает 1–3 минуты. "
            + "Текущая папка zapret будет заменена, старая сохранится в data/backups.",
            "Установка zapret",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var operation = OperationManager.Current;
        operation.SetTitle("Установка zapret и подбор стратегии");
        var token = operation.Token;
        var progress = new Progress<ZapretProgress>(value =>
            OperationManager.Current.Report(value.Percent, value.Status));

        try
        {
            _journal.Accent("Установка zapret и подбор лучшей стратегии…");
            var existing = new ZapretService(_settings.ZapretDir);
            var target = AppPaths.IsZapretDir(_settings.ZapretDir) ? _settings.ZapretDir : null;

            var directory = await ZapretUpdater.InstallLatestAsync(
                target,
                line => _journal.Muted(line),
                token,
                progress,
                async ct =>
                {
                    if (!existing.IsValid)
                    {
                        return;
                    }

                    var service = await existing.GetServiceAsync(ct);
                    if (service.Installed)
                    {
                        await existing.StopServiceAsync(ignoreErrors: true, cancellationToken: ct);
                    }

                    try
                    {
                        await existing.StopWinwsAsync(ct);
                    }
                    catch (Exception)
                    {
                        // winws уже остановлен.
                    }
                });

            _settings.ZapretDir = directory;
            SettingsStore.Save(_settings);
            _journal.Ok("zapret установлен: " + directory);

            var zapret = new ZapretService(directory);
            var strategies = zapret.GetStrategies().Select(strategy => strategy.Name).ToList();
            if (strategies.Count == 0)
            {
                throw new ZapretException("В папке zapret не найдены стратегии.");
            }

            var tester = new TesterService(zapret, _settings, _journal.AddByKind);
            var targets = tester.FastTargets(tester.LoadTargets(false));
            OperationManager.Current.Report(96, "Проверка стратегий…");
            _journal.Accent($"Проверяю стратегии: {strategies.Count} шт.");
            var session = await tester.RunAsync(
                strategies,
                targets,
                deep: false,
                baseline: true,
                cancellationToken: token);
            var best = session.Strategies
                .OrderByDescending(result => result.Passed)
                .ThenBy(result => result.AvgMs)
                .FirstOrDefault();

            if (best is null || best.Passed <= 0)
            {
                _journal.Warn("Ни одна стратегия не прошла проверку. Служба не установлена.");
                MessageBox.Show(
                    "zapret установлен, но ни одна стратегия не прошла проверку. "
                    + "Откройте вкладку Zapret и проверьте стратегии вручную.",
                    "Установка zapret",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                OperationManager.Current.Report(99, "Установка службы…");
                await zapret.InstallServiceAsync(best.Strategy, token);
                OperationManager.Current.Report(100, "Готово.");
                _journal.Ok(
                    $"Установлена лучшая стратегия «{best.Strategy}»: "
                    + $"{best.Passed}/{best.Total} целей, {best.AvgMs:F0} мс.");
                MessageBox.Show(
                    $"zapret установлен.\n\nЛучшая стратегия: {best.Strategy}\n"
                    + $"Цели: {best.Passed}/{best.Total} · среднее {best.AvgMs:F0} мс.",
                    "Установка zapret",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _journal.Error("Установка zapret: " + ex.Message);
            MessageBox.Show(ex.Message, "Установка zapret", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            await RefreshAsync();
        }
    }

    private void StartHealthCheck()
    {
        if (!AppPaths.IsZapretDir(_settings.ZapretDir))
        {
            _journal.Warn("Сначала укажите папку zapret в разделе Zapret → «Управление».");
            _navigate("zapret");
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для проверки и починки нужны права администратора.");
            MessageBox.Show(
                "Для проверки и починки нужны права администратора.\nЗапустите ZOC от имени администратора.",
                "Проверить и починить всё",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "Будет создан снимок, запущен zapret, очищен DNS-кэш и проверен WARP.\nПродолжить?",
            "Проверить и починить всё",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _ = RunHealthCheckWithOperationAsync();
    }

    private async Task RunHealthCheckWithOperationAsync()
    {
        var scope = OperationManager.Current.Begin("Проверка и починка");
        var success = false;
        try
        {
            await RunHealthCheckAsync();
            success = true;
        }
        catch (OperationCanceledException)
        {
            // Отменено пользователем.
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
        finally
        {
            scope.Complete(success);
        }
    }

    private async Task RunHealthCheckAsync()
    {
        _journal.Accent("Проверка и починка: начинаю…");
        CheckActions.Clear();
        AddCheckAction("Проверка запущена.", CheckState.Muted);
        var zapret = new ZapretService(_settings.ZapretDir);

        try
        {
            var snapshot = SnapshotService.Create(_settings.ZapretDir, "перед проверкой и починкой", out var snapshotErrors);
            _journal.Muted("Снимок создан: " + Path.GetFileName(snapshot));
            AddCheckAction("Снимок создан: " + Path.GetFileName(snapshot), CheckState.Ok);
            foreach (var error in snapshotErrors.Take(2))
            {
                _journal.Warn("Снимок: " + error);
                AddCheckAction("Снимок: " + error, CheckState.Warn);
            }

            var status = await zapret.GetStatusAsync();
            if (status.Service.Installed)
            {
                if (status.Service.Running)
                {
                    _journal.Ok("Служба zapret уже работает.");
                    AddCheckAction("Служба zapret уже работает.", CheckState.Ok);
                }
                else
                {
                    var message = await zapret.StartServiceAsync();
                    _journal.Ok(message);
                    AddCheckAction(message, CheckState.Ok);
                }
            }
            else
            {
                var strategy = ResolveStrategy(zapret, status.InstalledStrategy);
                if (strategy is null)
                {
                    _journal.Warn("Стратегии не найдены — служба zapret не установлена.");
                    AddCheckAction("Стратегии не найдены — служба zapret не установлена.", CheckState.Warn);
                }
                else
                {
                    _journal.Muted($"Устанавливаю службу со стратегией «{strategy}»…");
                    var message = await zapret.InstallServiceAsync(strategy);
                    _journal.Ok(message);
                    AddCheckAction(message, CheckState.Ok);
                }
            }

            await ProcessRunner.RunAsync("ipconfig", ["/flushdns"], 25);
            _journal.Ok("DNS-кэш очищен.");
            AddCheckAction("DNS-кэш очищен.", CheckState.Ok);

            if (WarpService.FindCli() is not null)
            {
                var warp = await WarpService.GetStatusAsync();
                if (warp.Connected == true)
                {
                    _journal.Ok("WARP уже подключён.");
                    AddCheckAction("WARP уже подключён.", CheckState.Ok);
                }
                else
                {
                    _journal.Muted("WARP отключён — запускаю починку…");
                    try
                    {
                        var warpZapret = new ZapretService(_settings.ZapretDir);
                        var message = await WarpFixService.RepairAsync(warpZapret, _journal.AddByKind);
                        _journal.Ok(message);
                        AddCheckAction(message, CheckState.Ok);
                        _settings.WarpProtocol = "masque";
                        SettingsStore.Save(_settings);
                    }
                    catch (Exception ex)
                    {
                        _journal.Warn("WARP: " + ex.Message);
                        AddCheckAction("WARP: " + ex.Message, CheckState.Warn);
                    }
                }
            }
            else
            {
                _journal.Muted("WARP не установлен — шаг пропущен.");
                AddCheckAction("WARP не установлен — шаг пропущен.", CheckState.Muted);
            }

            _journal.Ok("Проверка и починка завершены.");
            AddCheckAction("Проверка и починка завершены.", CheckState.Ok);
        }
        catch (Exception ex)
        {
            _journal.Error("Проверка и починка: " + ex.Message);
            AddCheckAction("Ошибка: " + ex.Message, CheckState.Error);
        }

        var hasIssues = CheckActions.Any(item => item.State is CheckState.Warn or CheckState.Error);
        _lastHealthCheckText =
            (hasIssues ? "Проверка завершена с замечаниями: " : "Проверка и починка завершена: ")
            + DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        await RefreshAsync();
    }

    private static string? ResolveStrategy(ZapretService zapret, string? installed)
    {
        var names = zapret.GetStrategies().Select(item => item.Name).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(installed)
            && names.Contains(installed, StringComparer.OrdinalIgnoreCase))
        {
            return installed;
        }

        return names.FirstOrDefault(name => name.StartsWith("ZOC Auto", StringComparison.OrdinalIgnoreCase))
               ?? names.FirstOrDefault(name => name.Equals("general", StringComparison.OrdinalIgnoreCase))
               ?? names[0];
    }

    private async Task RepairWarpAsync()
    {
        if (WarpService.FindCli() is null)
        {
            _journal.Warn("Cloudflare WARP не установлен.");
            return;
        }

        OperationManager.Current.SetTitle("Ремонт WARP");
        try
        {
            _journal.Accent("Чиню WARP…");
            var zapret = new ZapretService(_settings.ZapretDir);
            _journal.Ok(await WarpFixService.RepairAsync(
                zapret,
                _journal.AddByKind,
                cancellationToken: OperationManager.Current.Token));
            _settings.WarpProtocol = "masque";
            SettingsStore.Save(_settings);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _journal.Error("WARP: " + ex.Message);
            MessageBox.Show(ex.Message, "WARP", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private async Task RestartZapretAsync()
    {
        if (!AppPaths.IsZapretDir(_settings.ZapretDir))
        {
            _journal.Warn("Сначала укажите папку zapret.");
            return;
        }

        if (!WindowsNative.IsAdmin())
        {
            _journal.Warn("Для перезапуска службы нужны права администратора.");
            return;
        }

        var zapret = new ZapretService(_settings.ZapretDir);
        var token = OperationManager.Current.Token;
        OperationManager.Current.SetTitle("Перезапуск zapret");
        try
        {
            var status = await zapret.GetStatusAsync(token);
            if (status.Service.Installed)
            {
                _journal.Accent("Перезапуск службы zapret…");
                _journal.Ok(await zapret.RestartServiceAsync(token));
            }
            else
            {
                var strategy = ResolveStrategy(zapret, status.InstalledStrategy);
                if (strategy is null)
                {
                    _journal.Warn("Стратегии не найдены.");
                    return;
                }

                _journal.Accent("Установка службы zapret…");
                _journal.Ok(await zapret.InstallServiceAsync(strategy, token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Zapret", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private void ReportError(Exception ex) => _journal.Error("Ошибка проверки: " + ex.Message);
}

public enum CheckState
{
    Ok,
    Warn,
    Error,
    Muted,
}

public sealed record CheckStatusRow(string Label, string Value, string Detail, CheckState State);

public sealed record CheckActionRow(string Text, CheckState State);
