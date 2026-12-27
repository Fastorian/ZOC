using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.App.Wheel;
using Zoc.Core;

namespace Zoc.App;

public partial class App : Application
{
    static App()
    {
        AppDomain.CurrentDomain.AssemblyResolve += ResolveWpfAccessibility;
    }

    private static Assembly? ResolveWpfAccessibility(object? sender, ResolveEventArgs args)
    {
        var name = new AssemblyName(args.Name).Name;
        if (!string.Equals(name, "Accessibility", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var directory in new[]
                 {
                     AppContext.BaseDirectory,
                     RuntimeEnvironment.GetRuntimeDirectory(),
                 })
        {
            try
            {
                var candidate = Path.Combine(directory, "Accessibility.dll");
                if (File.Exists(candidate))
                {
                    return Assembly.LoadFrom(candidate);
                }
            }
            catch (Exception)
            {
                // Fall back to the embedded copy.
            }
        }

        try
        {
            using var stream = typeof(App).Assembly.GetManifestResourceStream(
                "Zoc.App.Assets.Accessibility.dll");
            if (stream is not null)
            {
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return Assembly.Load(buffer.ToArray());
            }
        }
        catch (Exception)
        {
            // Keep the default loader behavior.
        }

        return null;
    }

    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private TrayService? _tray;
    private TrayPopupWindow? _popup;
    private MusicOverlayWindow? _musicOverlay;
    private HotkeyService? _hotkeys;
    private GlobalVolumeWheelService? _volumeWheel;
    private ConverterWheelController? _converterWheel;
    private DispatcherTimer? _audioVolumeTimer;
    private Journal? _journal;
    private bool _allowExit;

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window && window is not Zoc.App.MainWindow)
        {
            ThemeService.ApplyOpaqueWindowResources(window.Resources);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args ?? Array.Empty<string>();
        var noElevate = args.Contains("--no-elevate", StringComparer.OrdinalIgnoreCase);
        var elevatedAttempt = args.Contains("--elevated-attempt", StringComparer.OrdinalIgnoreCase);
        var minimized = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SmoothScrollService.Attach();

        // Диалоги, сообщения и выпадающие меню не должны наследовать прозрачность
        // разделов основного окна — иначе текст на них плохо читается.
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnAnyWindowLoaded),
            handledEventsToo: true);

        if (WindowsNative.IsAnotherInstanceRunning())
        {
            WindowsNative.FocusExistingWindow();
            Shutdown();
            return;
        }

        if (!noElevate && !elevatedAttempt && !WindowsNative.IsAdmin())
        {
            if (WindowsNative.TryElevate(args))
            {
                Shutdown();
                return;
            }
        }

        if (!WindowsNative.AcquireSingleInstance())
        {
            WindowsNative.FocusExistingWindow();
            Shutdown();
            return;
        }

        try
        {
            AppPaths.EnsureDirs();
            _ = System.Threading.Tasks.Task.Run(AppPaths.RestrictDataPermissions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                "Не удалось создать папку данных:\n" + ex.Message,
                "ZOC — ошибка",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

        var settings = SettingsStore.Load();
        ThemeService.Apply(settings);
        UiAnimationSettings.Apply(settings.ReduceAnimations);

        _journal = new Journal();
        _journal.Ok("ZOC запущен. Папка: " + AppPaths.AppDir);
        _journal.Muted("Файл настроек: " + AppPaths.SettingsFile);
        _journal.Muted("Папка zapret: " + settings.ZapretDir);
        _journal.Ok(WindowsNative.IsAdmin()
            ? "Программа работает с правами администратора"
            : "Программа работает без прав администратора");

        if (AutostartService.MigrateToCurrentExe())
        {
            _journal.Ok("Автозапуск обновлён на текущий ZOC.exe.");
        }

        var status = new StatusService();
        _viewModel = new MainViewModel(settings, _journal, status);
        _window = new MainWindow(_viewModel) { Title = WindowsNative.WindowTitle };
        MainWindow = _window;

        try
        {
            ProcessAudioVolume.RestoreIfNeeded(settings);
        }
        catch (Exception)
        {
            // Микшер станет доступен после создания аудиосессии.
        }

        _audioVolumeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(700),
        };
        _audioVolumeTimer.Tick += (_, _) =>
        {
            // COM-перечисление аудиосессий нужно только когда реально играет музыка;
            // в простое не дёргаем его каждые 700 мс.
            if (!_allowExit && _viewModel is not null && _viewModel.Music.Player.IsPlaying)
            {
                ProcessAudioVolume.Synchronize(_viewModel.Settings);
            }
        };
        _audioVolumeTimer.Start();

        foreach (var arg in args)
        {
            if (arg.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase))
            {
                _viewModel.NavigateTo(arg[6..]);
            }
            else if (arg.StartsWith("--subtab=", StringComparison.OrdinalIgnoreCase))
            {
                _viewModel.Zapret.SelectSubTab(arg[9..]);
            }
        }

        try
        {
            _hotkeys = new HotkeyService(_window, settings, OnHotkey, _journal);
        }
        catch (Exception ex)
        {
            _journal.Warn("Горячие клавиши недоступны: " + ex.Message);
        }

        try
        {
            _volumeWheel = new GlobalVolumeWheelService(
                settings.VolumeWheelButton,
                delta => Dispatcher.BeginInvoke(new Action(() =>
                    _viewModel?.Music.Player.AdjustVolume(delta))));
            if (!_volumeWheel.Installed)
            {
                _journal.Warn("Не удалось включить громкость колесом мыши.");
            }
        }
        catch (Exception ex)
        {
            _journal.Warn("Громкость колесом мыши: " + ex.Message);
        }

        _viewModel.HotkeysChanged += () =>
        {
            _hotkeys?.Reload(settings);
            _volumeWheel?.SetButton(settings.VolumeWheelButton);
        };

        try
        {
            _converterWheel = new ConverterWheelController(settings, _journal);
            _converterWheel.Start();
        }
        catch (Exception ex)
        {
            _journal.Warn("Круговое меню конвертера недоступно: " + ex.Message);
        }

        _tray = new TrayService();
        _tray.ShowRequested += ShowMainWindow;
        _tray.PopupRequested += ShowTrayPopup;

        SessionEnding += (_, _) => PersistPlaybackState();

        _window.Closing += (_, closeArgs) =>
        {
            if (_allowExit)
            {
                return;
            }

            if (settings.MinimizeToTray)
            {
                closeArgs.Cancel = true;
                PersistPlaybackState();
                _window.HideToTray();
                return;
            }

            closeArgs.Cancel = true;
            ExitApp();
        };

        // Прогреваем скрытый поп-ап и все страницы до показа окна,
        // чтобы первый клик по трею и первая вкладка открывались без фризов.
        if (minimized)
        {
            _journal.Muted("Запуск свёрнутым в трей.");
        }
        else
        {
            _window.Show();
        }

        _ = _viewModel.Telegram.TryAutoStartAsync();
        _ = _viewModel.PrewarmTrayAsync();

        // Сначала возвращаем настройки zapret, если прошлая игровая сессия
        // не завершилась, затем прогреваем данные вкладки Zapret.
        _ = RecoverGameSessionAndWarmupAsync();

        if (args.Contains("--tray-preview", StringComparer.OrdinalIgnoreCase))
        {
            ShowTrayPopup();
        }
    }

    private async Task RecoverGameSessionAndWarmupAsync()
    {
        try
        {
            await _viewModel!.Games.RecoverSessionAsync();
        }
        catch (Exception)
        {
            // Восстановление сессии не должно мешать запуску.
            // Вкладка Zapret обновится сама при первом открытии.
        }
    }

    private void ShowMainWindow()
    {
        if (_allowExit)
        {
            return;
        }

        var popup = _popup;
        _popup = null;
        if (popup is not null)
        {
            try
            {
                popup.Close();
            }
            catch (InvalidOperationException)
            {
                // Попап уже закрывается — показываем окно на следующем кадре.
            }
        }

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (_allowExit || _window is null)
                {
                    return;
                }

                try
                {
                    _window.ShowFromTray();
                }
                catch (InvalidOperationException)
                {
                    // Окно уже закрывается/скрывается — не показываем ошибку.
                }
            }),
            DispatcherPriority.Background);
    }

    private void OnHotkey(string action)
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                switch (action)
                {
                    case "warp":
                    {
                        var status = await WarpService.GetStatusAsync();
                        var message = status.Connected == true
                            ? await WarpService.DisconnectAsync()
                            : await WarpService.ConnectAsync();
                        _journal?.Ok(message);
                        break;
                    }
                    case "maximize":
                        ShowMainWindow();
                        break;
                    case "music-playpause":
                        _viewModel?.Music.Player.TogglePlayCommand.Execute(null);
                        break;
                    case "music-next":
                        _viewModel?.Music.Player.NextCommand.Execute(null);
                        break;
                    case "music-prev":
                        _viewModel?.Music.Player.PreviousCommand.Execute(null);
                        break;
                    case "music-overlay":
                        ToggleMusicOverlay();
                        break;
                }
            }
            catch (Exception ex)
            {
                _journal?.Error("Горячая клавиша: " + ex.Message);
            }
        }));
    }

    private void ToggleMusicOverlay()
    {
        if (_viewModel is null)
        {
            return;
        }

        if (_musicOverlay is null)
        {
            var overlay = new MusicOverlayWindow(_viewModel.Music);
            overlay.Closed += (_, _) => _musicOverlay = null;
            _musicOverlay = overlay;
        }

        _musicOverlay.Toggle();
    }

    private void ShowTrayPopup()
    {
        if (_viewModel is null || _allowExit)
        {
            return;
        }

        var popup = _popup ?? CreateTrayPopup();
        if (popup is null)
        {
            return;
        }

        _popup = popup;
        if (popup.IsLoaded)
        {
            popup.Close();
            return;
        }

        popup.Show();
        popup.Activate();
        popup.Focus();
    }

    /// <summary>
    /// Заранее создаёт окно поп-апа, чтобы клик по трею не тратил время
    /// на разбор XAML, поиск ресурсов и первичную компоновку.
    /// </summary>
    private TrayPopupWindow? CreateTrayPopup()
    {
        if (_viewModel is null)
        {
            return null;
        }

        try
        {
            var popup = new TrayPopupWindow(_viewModel, ShowMainWindow, ExitApp);
            popup.Closed += (_, _) =>
            {
                _popup = null;
                if (!_allowExit)
                {
                    Dispatcher.BeginInvoke(
                        new Action(() => _popup ??= CreateTrayPopup()),
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }
            };
            _ = popup.WarmupAsync();
            return popup;
        }
        catch (Exception ex)
        {
            _journal?.Warn("Не удалось подготовить поп-ап трея: " + ex.Message);
            return null;
        }
    }

    private void PersistPlaybackState()
    {
        try
        {
            if (_viewModel is not null)
            {
                _viewModel.Music.SavePlaybackState();
                SettingsStore.Save(_viewModel.Settings);
            }
        }
        catch (Exception)
        {
            // Сохранение позиции — best effort.
        }
    }

    private void ExitApp()
    {
        if (_allowExit)
        {
            return;
        }

        _allowExit = true;
        _audioVolumeTimer?.Stop();
        _audioVolumeTimer = null;

        try
        {
            if (_viewModel is not null)
            {
                _viewModel.Music.SavePlaybackState();
                ProcessAudioVolume.Capture(_viewModel.Settings);
                SettingsStore.Save(_viewModel.Settings);
            }
        }
        catch (Exception)
        {
            // Громкость микшера — best effort.
        }

        _window?.Hide();

        try
        {
            _musicOverlay?.Close();
            _musicOverlay = null;
        }
        catch (Exception)
        {
            // Оверлей уже мог быть закрыт.
        }

        try
        {
            _volumeWheel?.Dispose();
            _volumeWheel = null;
        }
        catch (Exception)
        {
            // Хук уже мог быть снят.
        }

        try
        {
            _converterWheel?.Dispose();
            _converterWheel = null;
        }
        catch (Exception)
        {
            // Хуки уже могли быть сняты.
        }

        try
        {
            _viewModel?.Games.RestoreSessionOnExit();
        }
        catch (Exception)
        {
            // Сессия восстановится при следующем запуске.
        }

        try
        {
            // Даём фоновой очистке ETW завершиться, чтобы не оставить
            // активную сессию мониторинга после выхода.
            var networkShutdown = _viewModel?.Dashboard.ShutdownNetworkAsync();
            networkShutdown?.Wait(TimeSpan.FromMilliseconds(1800));
        }
        catch (Exception)
        {
            // ETW уже остановлен.
        }

        try
        {
            _viewModel?.Telegram.Dispose();
        }
        catch (Exception)
        {
            // Прокси уже остановлен.
        }

        try
        {
            _viewModel?.DiscordRpc.Dispose();
        }
        catch (Exception)
        {
            // Discord уже закрыт.
        }

        try
        {
            _window?.PersistGeometry();
        }
        catch (Exception)
        {
            // Окно уже закрыто.
        }

        try
        {
            _hotkeys?.Dispose();
            _hotkeys = null;
        }
        catch (Exception)
        {
            // Хоткеи уже сняты.
        }

        try
        {
            _tray?.Dispose();
            _tray = null;
        }
        catch (Exception)
        {
            // Трей уже закрыт.
        }

        WindowsNative.ReleaseSingleInstance();
        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _journal?.Error("Необработанная ошибка: " + e.Exception);

        try
        {
            MessageBox.Show(
                "Произошла ошибка:\n\n" + e.Exception.Message + "\n\nПодробности в журнале: " + AppPaths.AppLogFile,
                "ZOC — ошибка",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (Exception)
        {
            // Окно с ошибкой могло не открыться.
        }

        e.Handled = true;

        if (MainWindow is not { IsLoaded: true } || _tray is null)
        {
            // Ошибка на старте могла оставить процесс без окна и трея.
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _audioVolumeTimer?.Stop();
        _audioVolumeTimer = null;
        _viewModel?.DiscordRpc.Dispose();

        try
        {
            if (_viewModel is not null)
            {
                _viewModel.Music.SavePlaybackState();
                ProcessAudioVolume.Capture(_viewModel.Settings);
                SettingsStore.Save(_viewModel.Settings);
            }
        }
        catch (Exception)
        {
            // Best effort.
        }

        try
        {
            _volumeWheel?.Dispose();
            _volumeWheel = null;
        }
        catch (Exception)
        {
            // Хук уже мог быть снят.
        }

        try
        {
            _converterWheel?.Dispose();
            _converterWheel = null;
        }
        catch (Exception)
        {
            // Хуки уже могли быть сняты.
        }

        try
        {
            _hotkeys?.Dispose();
            _hotkeys = null;
        }
        catch (Exception)
        {
            // Хоткеи уже сняты.
        }

        try
        {
            _tray?.Dispose();
            _tray = null;
        }
        catch (Exception)
        {
            // Трей уже закрыт.
        }

        WindowsNative.ReleaseSingleInstance();
        base.OnExit(e);
    }
}
