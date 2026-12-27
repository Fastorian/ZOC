using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed record TelegramPreset(
    string Name,
    string Hint,
    int BufferKb,
    int PoolSize,
    bool CfProxy,
    bool H2,
    bool NoSecure);

public sealed class TelegramViewModel : ObservableObject
{
    public static readonly IReadOnlyList<TelegramPreset> BuiltInPresets =
    [
        new("Light", "Прямой WebSocket без CF-фолбэка, минимум ресурсов.", 128, 2, false, true, false),
        new("Light#2", "Лёгкий режим с CF-фолбэком.", 192, 3, true, true, false),
        new("Standard", "Обычный режим: CF-фолбэк, H2, средний пул.", 256, 4, true, true, false),
        new("Standard+", "Больше соединений и буфер для нестабильной сети.", 512, 6, true, true, false),
        new("Maximum", "Максимальный запас: большой пул, буфер и CF через :80.", 1024, 8, true, true, true),
    ];

    private readonly AppSettings _settings;
    private readonly Journal _journal;
    private readonly TelegramService _service;
    private readonly DispatcherTimer _timer;

    private bool _busy;
    private bool _running;
    private string _statusText = "Остановлен";
    private Brush _statusBrush = ThemeBrushes.Get("MutedBrush");
    private Brush _statusDotBrush = ThemeBrushes.Get("MutedBrush");
    private string _host;
    private string _port;
    private string _secret;
    private string _dcIps;
    private string _cfDomains;
    private string _workerDomains;
    private string _fakeTls;
    private string _logText = string.Empty;
    private string _pidText = "—";
    private string _uptimeText = "—";
    private bool _verbose;
    private bool _cfProxy;
    private bool _h2;
    private bool _noSecure;
    private bool _forceTestDc;
    private bool _proxyProtocol;
    private bool _autoStart;
    private bool _serviceMode;
    private bool _serviceInstalled;
    private string _serviceStatusText = "Не установлена";
    private Brush _serviceStatusBrush = ThemeBrushes.Get("MutedBrush");
    private int _bufferKb;
    private int _poolSize;
    private int _logMaxMb;

    public TelegramViewModel(AppSettings settings, Journal journal)
    {
        _settings = settings;
        _journal = journal;
        _service = new TelegramService(settings);
        _service.Log += OnServiceLog;
        _service.StateChanged += OnServiceStateChanged;

        _host = settings.TelegramHost;
        _port = settings.TelegramPort.ToString();
        _secret = _service.EnsureSecret();
        _dcIps = settings.TelegramDcIps;
        _cfDomains = settings.TelegramCfDomains;
        _workerDomains = settings.TelegramWorkerDomains;
        _fakeTls = settings.TelegramFakeTls;
        _verbose = settings.TelegramVerbose;
        _cfProxy = settings.TelegramCfProxy;
        _h2 = settings.TelegramH2;
        _noSecure = settings.TelegramNoSecure;
        _forceTestDc = settings.TelegramForceTestDc;
        _proxyProtocol = settings.TelegramProxyProtocol;
        _autoStart = settings.TelegramAutoStart;
        _serviceMode = settings.TelegramService;
        _bufferKb = settings.TelegramBufferKb;
        _poolSize = settings.TelegramPoolSize;
        _logMaxMb = settings.TelegramLogMaxMb;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: ReportError);
        StartCommand = new AsyncRelayCommand(StartAsync, onError: ReportError);
        StopCommand = new AsyncRelayCommand(StopAsync, onError: ReportError);
        RestartCommand = new AsyncRelayCommand(RestartAsync, onError: ReportError);
        SaveCommand = new AsyncRelayCommand(SaveAsync, onError: ReportError);
        InstallServiceCommand = new AsyncRelayCommand(InstallServiceAsync, onError: ReportError);
        RemoveServiceCommand = new AsyncRelayCommand(RemoveServiceAsync, onError: ReportError);
        ApplyPresetCommand = new AsyncRelayCommand(
            parameter => ApplyPresetAsync(parameter as string ?? string.Empty),
            onError: ReportError);
        CopyLinkCommand = new RelayCommand(CopyLink);
        CopySecretCommand = new RelayCommand(CopySecret);
        OpenTelegramCommand = new RelayCommand(OpenTelegram);
        OpenLogsCommand = new RelayCommand(OpenLogs);
        GenerateSecretCommand = new RelayCommand(GenerateSecret);
        OpenProjectCommand = new RelayCommand(() =>
            OpenUrl("https://github.com/Flowseal/tg-ws-proxy"));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await UpdateLiveStateAsync();

        // Статус обновляется при входе в раздел (NavigateTo → RefreshAsync),
        // чтобы не запускать опрос службы/лога на старте приложения.
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set => Set(ref _statusBrush, value);
    }

    public Brush StatusDotBrush
    {
        get => _statusDotBrush;
        private set => Set(ref _statusDotBrush, value);
    }

    public bool IsRunning
    {
        get => _running;
        private set
        {
            if (Set(ref _running, value))
            {
                NotifyCommands();
                OnPropertyChanged(nameof(StatusText));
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

    public string Host
    {
        get => _host;
        set
        {
            if (Set(ref _host, value))
            {
                OnPropertyChanged(nameof(AddressText));
                OnPropertyChanged(nameof(Link));
            }
        }
    }

    public string Port
    {
        get => _port;
        set
        {
            if (Set(ref _port, value))
            {
                OnPropertyChanged(nameof(AddressText));
                OnPropertyChanged(nameof(Link));
            }
        }
    }

    public string Secret
    {
        get => _secret;
        set
        {
            if (Set(ref _secret, value))
            {
                OnPropertyChanged(nameof(LinkSecret));
                OnPropertyChanged(nameof(Link));
            }
        }
    }

    public string DcIps
    {
        get => _dcIps;
        set => Set(ref _dcIps, value);
    }

    public string CfDomains
    {
        get => _cfDomains;
        set => Set(ref _cfDomains, value);
    }

    public string WorkerDomains
    {
        get => _workerDomains;
        set => Set(ref _workerDomains, value);
    }

    public string FakeTls
    {
        get => _fakeTls;
        set => Set(ref _fakeTls, value);
    }

    public string LogText
    {
        get => _logText;
        private set => Set(ref _logText, value);
    }

    public string PidText
    {
        get => _pidText;
        private set => Set(ref _pidText, value);
    }

    public string UptimeText
    {
        get => _uptimeText;
        private set => Set(ref _uptimeText, value);
    }

    public bool Verbose
    {
        get => _verbose;
        set => Set(ref _verbose, value);
    }

    public bool CfProxy
    {
        get => _cfProxy;
        set => Set(ref _cfProxy, value);
    }

    public bool H2
    {
        get => _h2;
        set => Set(ref _h2, value);
    }

    public bool NoSecure
    {
        get => _noSecure;
        set => Set(ref _noSecure, value);
    }

    public bool ForceTestDc
    {
        get => _forceTestDc;
        set => Set(ref _forceTestDc, value);
    }

    public bool ProxyProtocol
    {
        get => _proxyProtocol;
        set => Set(ref _proxyProtocol, value);
    }

    public bool AutoStart
    {
        get => _autoStart;
        set => Set(ref _autoStart, value);
    }

    public bool ServiceInstalled => _serviceInstalled;
    public bool CanInstallService => !_serviceMode || !_serviceInstalled;
    public bool CanRemoveService => _serviceMode;

    public string ServiceStatusText
    {
        get => _serviceStatusText;
        private set => Set(ref _serviceStatusText, value);
    }

    public Brush ServiceStatusBrush
    {
        get => _serviceStatusBrush;
        private set => Set(ref _serviceStatusBrush, value);
    }

    public int BufferKb
    {
        get => _bufferKb;
        set => Set(ref _bufferKb, value);
    }

    public int PoolSize
    {
        get => _poolSize;
        set => Set(ref _poolSize, value);
    }

    public int LogMaxMb
    {
        get => _logMaxMb;
        set => Set(ref _logMaxMb, value);
    }

    public IReadOnlyList<TelegramPreset> Presets => BuiltInPresets;

    public string AddressText => $"{Host}:{Port}";
    public string LinkSecret => "dd" + TelegramService.NormalizeSecret(Secret);

    public string Link
    {
        get
        {
            var host = Host.Trim();
            if (host is "0.0.0.0" or "::" or "")
            {
                host = "127.0.0.1";
            }

            if (!int.TryParse(Port.Trim(), out var port) || port is < 1 or > 65535)
            {
                port = 1443;
            }

            var secret = TelegramService.NormalizeSecret(Secret);
            return $"tg://proxy?server={Uri.EscapeDataString(host)}&port={port}&secret={Uri.EscapeDataString("dd" + secret)}";
        }
    }

    public bool CanStart => !IsRunning && !IsBusy;
    public bool CanStop => IsRunning && !IsBusy;
    public bool CanRestart => IsRunning && !IsBusy;

    public ICommand RefreshCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand RestartCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand InstallServiceCommand { get; }
    public ICommand RemoveServiceCommand { get; }
    public ICommand ApplyPresetCommand { get; }
    public ICommand CopyLinkCommand { get; }
    public ICommand CopySecretCommand { get; }
    public ICommand OpenTelegramCommand { get; }
    public ICommand OpenLogsCommand { get; }
    public ICommand GenerateSecretCommand { get; }
    public ICommand OpenProjectCommand { get; }

    public Task ToggleFromTrayAsync() =>
        IsRunning ? StopAsync() : StartAsync();

    public async Task TryAutoStartAsync()
    {
        if (!_settings.TelegramAutoStart || IsRunning)
        {
            return;
        }

        try
        {
            await StartAsync();
        }
        catch (Exception ex)
        {
            _journal.Warn("Telegram-прокси не запустился автоматически: " + ex.Message);
        }
    }

    public async Task RefreshAsync()
    {
        var currentPort = _settings.TelegramPort.ToString();
        if (Port != currentPort)
        {
            Port = currentPort;
        }

        if (_serviceMode)
        {
            await RefreshServiceInfoAsync();
        }

        IsRunning = _service.IsRunning;
        UpdateLiveState();

        if (_serviceMode)
        {
            var tail = _service.ReadLogTail();
            if (!string.IsNullOrWhiteSpace(tail))
            {
                LogText = tail;
            }
        }

        if (IsRunning)
        {
            await RefreshRunningStatusAsync().ConfigureAwait(true);
        }
        else
        {
            StatusText = "Остановлен";
            StatusBrush = ThemeBrushes.Get("MutedBrush");
            StatusDotBrush = ThemeBrushes.Get("MutedBrush");
            PidText = "—";
            UptimeText = "—";
        }
    }

    /// <summary>
    /// Проверяет, слушает ли прокси порт, и переводит статус из «Запускается…»
    /// в «Работает» без необходимости перезаходить в раздел.
    /// </summary>
    private async Task RefreshRunningStatusAsync()
    {
        if (!IsRunning)
        {
            return;
        }

        var open = await _service.IsPortOpenAsync().ConfigureAwait(true);
        if (!IsRunning)
        {
            return;
        }

        StatusText = open
            ? (_serviceMode ? "Служба работает" : "Работает")
            : "Запускается…";
        StatusBrush = ThemeBrushes.Get(open ? "SuccessBrush" : "WarningBrush");
        StatusDotBrush = ThemeBrushes.Get(open ? "SuccessBrush" : "WarningBrush");
    }

    public void ResumeLiveMonitoring()
    {
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    public void PauseLiveMonitoring() => _timer.Stop();

    private bool _liveUpdateInProgress;

    private async Task UpdateLiveStateAsync()
    {
        if (Application.Current?.MainWindow is { IsActive: false })
        {
            return;
        }

        if (_liveUpdateInProgress)
        {
            return;
        }

        _liveUpdateInProgress = true;
        try
        {
            if (_serviceMode)
            {
                await RefreshServiceInfoAsync();
                if (_service.IsRunning)
                {
                    var tail = await Task.Run(() => _service.ReadLogTail()).ConfigureAwait(true);
                    if (!string.IsNullOrWhiteSpace(tail))
                    {
                        LogText = tail;
                    }
                }
            }

            UpdateLiveState();
            await RefreshRunningStatusAsync().ConfigureAwait(true);
        }
        finally
        {
            _liveUpdateInProgress = false;
        }
    }

    private async Task RefreshServiceInfoAsync()
    {
        try
        {
            var info = await _service.RefreshServiceStateAsync();
            if (_serviceMode != _settings.TelegramService)
            {
                SetServiceMode(_settings.TelegramService);
            }

            var installedChanged = _serviceInstalled != info.Installed;
            _serviceInstalled = info.Installed;
            ServiceStatusText = info.Installed
                ? info.StateRu
                : "Не установлена";
            ServiceStatusBrush = ThemeBrushes.Get(
                info.Running ? "SuccessBrush" : info.Installed ? "WarningBrush" : "MutedBrush");
            OnPropertyChanged(nameof(ServiceInstalled));
            if (installedChanged)
            {
                OnPropertyChanged(nameof(CanInstallService));
            }
        }
        catch (Exception ex)
        {
            ServiceStatusText = "Служба: " + ex.Message;
            ServiceStatusBrush = ThemeBrushes.Get("DangerBrush");
        }
    }

    private void UpdateLiveState()
    {
        var running = _service.IsRunning;
        if (running != IsRunning)
        {
            IsRunning = running;
        }

        if (running)
        {
            PidText = _service.ProcessId?.ToString() ?? "—";
            var uptime = _service.Uptime;
            UptimeText = uptime <= TimeSpan.Zero
                ? "—"
                : $"{(int)uptime.TotalHours:00}:{uptime.Minutes:00}:{uptime.Seconds:00}";
        }
        else
        {
            PidText = "—";
            UptimeText = "—";
            if (!IsBusy && StatusText != "Остановлен")
            {
                StatusText = "Остановлен";
                StatusBrush = ThemeBrushes.Get("MutedBrush");
                StatusDotBrush = ThemeBrushes.Get("MutedBrush");
            }
        }
    }

    private async Task StartAsync()
    {
        if (!ApplySettings())
        {
            return;
        }

        await RunActionAsync("Запускаю Telegram-прокси…", async () =>
        {
            var message = await _service.StartAsync().ConfigureAwait(true);
            // Даём прокси время открыть порт, чтобы статус сразу стал «Работает».
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline)
            {
                if (await _service.IsPortOpenAsync().ConfigureAwait(true))
                {
                    break;
                }

                await Task.Delay(200).ConfigureAwait(true);
            }

            return message;
        });
    }

    private async Task StopAsync()
    {
        await RunActionAsync("Останавливаю Telegram-прокси…", () => _service.StopAsync());
    }

    private async Task RestartAsync()
    {
        if (!ApplySettings())
        {
            return;
        }

        await RunActionAsync("Перезапускаю Telegram-прокси…", () => _service.RestartAsync());
    }

    private async Task SaveAsync()
    {
        if (!ApplySettings())
        {
            return;
        }

        if (_serviceMode)
        {
            await RunActionAsync("Обновляю настройки службы Telegram…", () => _service.UpdateServiceConfigAsync());
        }
        else if (IsRunning)
        {
            await RunActionAsync("Сохраняю настройки и перезапускаю прокси…", () => _service.RestartAsync());
        }
        else
        {
            _journal.Ok("Настройки Telegram-прокси сохранены.");
        }
    }

    private async Task ApplyPresetAsync(string name)
    {
        var preset = BuiltInPresets.FirstOrDefault(item =>
            item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            return;
        }

        BufferKb = preset.BufferKb;
        PoolSize = preset.PoolSize;
        CfProxy = preset.CfProxy;
        H2 = preset.H2;
        NoSecure = preset.NoSecure;

        if (!ApplySettings())
        {
            return;
        }

        if (_serviceMode)
        {
            await RunActionAsync(
                $"Применяю пресет Telegram «{preset.Name}»…",
                () => _service.UpdateServiceConfigAsync());
        }
        else if (IsRunning)
        {
            await RunActionAsync(
                $"Применяю пресет Telegram «{preset.Name}» и перезапускаю прокси…",
                () => _service.RestartAsync());
        }
        else
        {
            _journal.Ok($"Пресет «{preset.Name}» применён. Запустите прокси.");
        }
    }

    public async Task<string> InstallServiceAndApplyAsync()
    {
        if (!ApplySettings())
        {
            throw new InvalidOperationException("Проверьте настройки Telegram-прокси.");
        }

        var message = await _service.InstallServiceAsync();
        SetServiceMode(true);
        await RefreshAsync();
        OpenTelegram();
        return message + " Ссылка открыта в Telegram.";
    }

    private async Task InstallServiceAsync()
    {
        if (!ApplySettings())
        {
            return;
        }

        await RunActionAsync("Устанавливаю службу Telegram…", async () =>
        {
            var message = await _service.InstallServiceAsync();
            SetServiceMode(true);
            return message;
        });
    }

    private async Task RemoveServiceAsync()
    {
        var answer = MessageBox.Show(
            "Удалить службу Windows Telegram-прокси?\n\n"
            + "После закрытия ZOC прокси перестанет работать, пока служба не будет установлена снова.",
            "Telegram",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunActionAsync("Удаляю службу Telegram…", async () =>
        {
            var message = await _service.RemoveServiceAsync();
            SetServiceMode(false);
            return message;
        });
    }

    private void SetServiceMode(bool value)
    {
        if (_serviceMode == value)
        {
            return;
        }

        _serviceMode = value;
        _settings.TelegramService = value;
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception)
        {
            // Настройка сохранится при следующем изменении.
        }

        if (!value)
        {
            _serviceInstalled = false;
            ServiceStatusText = "Не установлена";
            ServiceStatusBrush = ThemeBrushes.Get("MutedBrush");
            OnPropertyChanged(nameof(ServiceInstalled));
        }

        OnPropertyChanged(nameof(CanInstallService));
        OnPropertyChanged(nameof(CanRemoveService));
        NotifyCommands();
    }

    private bool ApplySettings()
    {
        if (!int.TryParse(Port.Trim(), out var port) || port is < 1 or > 65535)
        {
            MessageBox.Show("Порт должен быть числом от 1 до 65535.", "Telegram", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var host = Host.Trim();
        if (host.Length == 0)
        {
            MessageBox.Show("Укажите хост прослушивания, например 127.0.0.1.", "Telegram", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var secret = TelegramService.NormalizeSecret(Secret);
        if (!secret.All(Uri.IsHexDigit) || secret.Length != 32)
        {
            MessageBox.Show("Секрет должен состоять из 32 шестнадцатеричных символов.", "Telegram", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        _settings.TelegramHost = host;
        _settings.TelegramPort = port;
        _settings.TelegramSecret = secret.ToLowerInvariant();
        _settings.TelegramDcIps = DcIps.Trim();
        _settings.TelegramCfDomains = CfDomains.Trim();
        _settings.TelegramWorkerDomains = WorkerDomains.Trim();
        _settings.TelegramFakeTls = FakeTls.Trim();
        _settings.TelegramVerbose = Verbose;
        _settings.TelegramCfProxy = CfProxy;
        _settings.TelegramH2 = H2;
        _settings.TelegramNoSecure = NoSecure;
        _settings.TelegramForceTestDc = ForceTestDc;
        _settings.TelegramProxyProtocol = ProxyProtocol;
        _settings.TelegramAutoStart = AutoStart;
        _settings.TelegramService = _serviceMode;
        _settings.TelegramBufferKb = Math.Clamp(BufferKb, 4, 4096);
        _settings.TelegramPoolSize = Math.Clamp(PoolSize, 0, 64);
        _settings.TelegramLogMaxMb = Math.Clamp(LogMaxMb, 1, 100);

        Secret = _settings.TelegramSecret;
        Port = port.ToString();
        Host = host;
        OnPropertyChanged(nameof(Link));

        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            _journal.Warn("Настройки Telegram не сохранились: " + ex.Message);
        }

        return true;
    }

    private async Task RunActionAsync(string startMessage, Func<Task<string>> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _journal.Accent(startMessage);
        try
        {
            var message = await action();
            _journal.Ok(message);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _journal.Error("Telegram: " + ex.Message);
            MessageBox.Show(ex.Message, "Telegram", MessageBoxButton.OK, MessageBoxImage.Error);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CopyLink()
    {
        try
        {
            Clipboard.SetText(Link);
            _journal.Ok("Ссылка Telegram-прокси скопирована.");
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось скопировать ссылку: " + ex.Message);
        }
    }

    private void CopySecret()
    {
        try
        {
            Clipboard.SetText(LinkSecret);
            _journal.Ok("Секрет Telegram-прокси скопирован.");
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось скопировать секрет: " + ex.Message);
        }
    }

    private void OpenTelegram()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Link) { UseShellExecute = true });
            _journal.Info("Открываю ссылку подключения в Telegram…");
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось открыть Telegram: " + ex.Message);
            MessageBox.Show(
                "Не удалось открыть Telegram. Скопируйте ссылку и откройте её вручную.",
                "Telegram",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OpenLogs()
    {
        try
        {
            var path = _service.LogPath;
            if (System.IO.File.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else
            {
                _journal.Warn("Файл лога Telegram-прокси ещё не создан.");
            }
        }
        catch (Exception ex)
        {
            _journal.Error("Не удалось открыть лог: " + ex.Message);
        }
    }

    private void GenerateSecret()
    {
        Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _journal.Ok("Сгенерирован новый секрет Telegram-прокси.");
        OnPropertyChanged(nameof(LinkSecret));
        OnPropertyChanged(nameof(Link));
    }

    private void OnServiceLog(string message, string kind)
    {
        var important = string.Equals(kind, "error", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("слушает", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("остановлен", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("не удалось", StringComparison.OrdinalIgnoreCase)
                        || message.Contains("не запустился", StringComparison.OrdinalIgnoreCase);
        if (important)
        {
            _journal.AddByKind(message, kind);
        }

        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => AppendLog(message)));
        }
        else
        {
            AppendLog(message);
        }
    }

    private void AppendLog(string message)
    {
        var text = LogText.Length == 0 ? message : LogText + Environment.NewLine + message;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 200)
        {
            text = string.Join(Environment.NewLine, lines.TakeLast(200));
        }

        LogText = text;
    }

    private void OnServiceStateChanged()
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() =>
            {
                IsRunning = _service.IsRunning;
                UpdateLiveState();
            }));
            return;
        }

        IsRunning = _service.IsRunning;
        UpdateLiveState();
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanRestart));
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

    private void ReportError(Exception ex) => _journal.Error(ex.Message);

    public void Dispose()
    {
        _timer.Stop();
        _service.Log -= OnServiceLog;
        _service.StateChanged -= OnServiceStateChanged;
        _service.Dispose();
    }
}
