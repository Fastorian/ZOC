using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Zoc.Installer;

public partial class MainWindow : Window
{
    private enum WizardPage
    {
        Welcome,
        Options,
        Progress,
        Finish,
    }

    private enum ProgressStage
    {
        Preparing,
        Elevating,
        Extracting,
        Copying,
        Finishing,
        Done,
    }

    private const string ZocExeName = "ZOC.exe";

    private static readonly Brush StepBarDimBrush = CreateFrozenBrush(0x24, 0xFF, 0xFF, 0xFF);

    private readonly DispatcherTimer _progressTimer;
    private readonly UIElement[] _pages;

    private long _payloadBytes;
    private WizardPage _currentPage = WizardPage.Welcome;

    private bool _isInstalling;
    private string? _tempDirectory;
    private string? _currentLogPath;
    private string _selectedInstallDirectory = string.Empty;

    private ProgressStage? _stage;
    private double _progressTarget;
    private double _progressDisplayed;
    private int _lastShownPercent = -1;
    private DateTime _installStartedAt;
    private DateTime _processStartedAt;
    private DateTime _lastProcessPoll;
    private bool _processStarted;
    private bool _zocWasRunning;

    public MainWindow()
    {
        InitializeComponent();

        _pages = new UIElement[] { WelcomePage, OptionsPage, ProgressPage, FinishPage };
        _progressTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _progressTimer.Tick += ProgressTimer_Tick;

        ShellContent.SizeChanged += (_, _) => UpdateShellClip();
        Closed += (_, _) => _progressTimer.Stop();
    }

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // ------------------------------------------------------------------
    // Жизненный цикл окна
    // ------------------------------------------------------------------

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateShellClip();
        _payloadBytes = ReadPayloadBytes();
        _selectedInstallDirectory = GetDefaultInstallDirectory();
        PathTextBox.Text = _selectedInstallDirectory;

        var version = GetDisplayVersion();
        WelcomeBadgeText.Text = $"ZOC {version} · Установщик";
        WelcomeSizeText.Text = $"≈ {FormatSizeMb(_payloadBytes)} · версия {version}";

        StartAmbientAnimations();
        ShowPage(WizardPage.Welcome);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isInstalling)
        {
            e.Cancel = true;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            HandlePrimaryEnter(e);
            return;
        }

        if (e.Key != Key.Escape)
        {
            return;
        }

        if (_currentPage == WizardPage.Options && !_isInstalling)
        {
            ShowPage(WizardPage.Welcome, backward: true);
            e.Handled = true;
        }
        else if (_currentPage == WizardPage.Welcome && !_isInstalling)
        {
            Close();
            e.Handled = true;
        }
        else if (_currentPage == WizardPage.Finish)
        {
            Close();
            e.Handled = true;
        }
        else if (_currentPage == WizardPage.Progress
                 && ErrorContentPanel.Visibility == Visibility.Visible
                 && !_isInstalling)
        {
            LeaveErrorPanel();
            e.Handled = true;
        }
    }

    private void HandlePrimaryEnter(KeyEventArgs e)
    {
        // Если фокус на видимом элементе управления (кнопка, поле, чекбокс),
        // Enter должен обрабатываться самим элементом обычным образом.
        var hasFocusedControl = Keyboard.FocusedElement switch
        {
            Button { IsVisible: true } => true,
            TextBox { IsVisible: true } => true,
            CheckBox { IsVisible: true } => true,
            _ => false,
        };
        if (hasFocusedControl)
        {
            return;
        }

        if (_currentPage == WizardPage.Welcome && !_isInstalling)
        {
            StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        }
        else if (_currentPage == WizardPage.Options && !_isInstalling)
        {
            InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        }
        else if (_currentPage == WizardPage.Progress
                 && ErrorContentPanel.Visibility == Visibility.Visible
                 && !_isInstalling)
        {
            RetryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        }
        else if (_currentPage == WizardPage.Finish)
        {
            FinishPrimaryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        }
    }

    private void UpdateShellClip()
    {
        var width = ShellContent.ActualWidth;
        var height = ShellContent.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        ShellContent.Clip = new RectangleGeometry(new Rect(0, 0, width, height), 21, 21);
    }

    private void StartAmbientAnimations()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        BackdropRotate.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(-2.2, 2.2, TimeSpan.FromSeconds(26))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });

        OrbitRotate.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(38))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            });
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Кнопку мыши отпустили до начала перетаскивания.
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInstalling)
        {
            Close();
        }
    }

    // ------------------------------------------------------------------
    // Навигация по страницам
    // ------------------------------------------------------------------

    private void ShowPage(WizardPage page, bool backward = false)
    {
        _currentPage = page;
        UIElement target = page switch
        {
            WizardPage.Welcome => WelcomePage,
            WizardPage.Options => OptionsPage,
            WizardPage.Progress => ProgressPage,
            WizardPage.Finish => FinishPage,
            _ => WelcomePage,
        };

        foreach (var candidate in _pages)
        {
            if (ReferenceEquals(candidate, target))
            {
                continue;
            }

            candidate.BeginAnimation(OpacityProperty, null);
            candidate.Visibility = Visibility.Collapsed;
        }

        UpdateStepIndicator(page);
        target.Visibility = Visibility.Visible;

        if (!SystemParameters.ClientAreaAnimation)
        {
            target.BeginAnimation(OpacityProperty, null);
            target.Opacity = 1;
            target.RenderTransform = Transform.Identity;
            return;
        }

        var offset = backward ? -12d : 14d;
        var transform = new TranslateTransform(0, offset);
        target.RenderTransform = transform;
        target.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        transform.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(offset, 0, TimeSpan.FromMilliseconds(310))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private void UpdateStepIndicator(WizardPage page)
    {
        var activeSteps = page switch
        {
            WizardPage.Welcome => 1,
            WizardPage.Options => 2,
            WizardPage.Progress => 3,
            WizardPage.Finish => 3,
            _ => 1,
        };

        StepText.Text = page switch
        {
            WizardPage.Welcome => "01 / 03",
            WizardPage.Options => "02 / 03",
            WizardPage.Progress => "03 / 03",
            WizardPage.Finish => "Готово",
            _ => string.Empty,
        };

        var accent = (Brush)FindResource("AccentBrush");
        StepBar1.Background = activeSteps >= 1 ? accent : StepBarDimBrush;
        StepBar2.Background = activeSteps >= 2 ? accent : StepBarDimBrush;
        StepBar3.Background = activeSteps >= 3 ? accent : StepBarDimBrush;
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        ShowOptionsError(string.Empty);
        ShowPage(WizardPage.Options);
    }

    private void OptionsBackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        ShowPage(WizardPage.Welcome, backward: true);
    }

    // ------------------------------------------------------------------
    // Настройки установки
    // ------------------------------------------------------------------

    private void PathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ShowOptionsError(string.Empty);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку для установки ZOC",
            Multiselect = false,
        };

        var initial = FindInitialBrowseDirectory(PathTextBox.Text);
        if (initial is not null)
        {
            dialog.InitialDirectory = initial;
        }

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        var target = BuildInstallPathFromBrowsedFolder(dialog.FolderName);
        PathTextBox.Text = target;
        PathTextBox.CaretIndex = target.Length;
        ShowOptionsError(string.Empty);
    }

    private static string? FindInitialBrowseDirectory(string currentPath)
    {
        try
        {
            var raw = currentPath.Trim().Trim('"').Trim();
            if (raw.Length == 0)
            {
                return null;
            }

            if (raw.Contains('%'))
            {
                raw = Environment.ExpandEnvironmentVariables(raw);
            }

            if (!Path.IsPathRooted(raw))
            {
                return null;
            }

            var full = Path.GetFullPath(raw);
            if (Directory.Exists(full))
            {
                return full;
            }

            var parent = Path.GetDirectoryName(full);
            return !string.IsNullOrEmpty(parent) && Directory.Exists(parent) ? parent : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string BuildInstallPathFromBrowsedFolder(string folder)
    {
        var trimmed = folder.Trim().Trim('"');
        if (trimmed.Length == 0)
        {
            return folder;
        }

        var withoutTrailing = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(withoutTrailing);
        if (string.Equals(leaf, "ZOC", StringComparison.OrdinalIgnoreCase))
        {
            return withoutTrailing;
        }

        return Path.Combine(trimmed, "ZOC");
    }

    private void ShowOptionsError(string message)
    {
        if (OptionsErrorText is null)
        {
            return;
        }

        OptionsErrorText.Text = message;
        OptionsErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool TryResolveInstallDirectory(out string directory, out string error)
    {
        if (!TryNormalizeDirectory(PathTextBox.Text, out directory, out error))
        {
            return false;
        }

        if (File.Exists(directory))
        {
            directory = string.Empty;
            error = "По этому пути уже находится файл. Укажите другую папку.";
            return false;
        }

        return true;
    }

    private static bool TryNormalizeDirectory(string rawInput, out string directory, out string error)
    {
        directory = string.Empty;
        error = string.Empty;

        var raw = (rawInput ?? string.Empty).Trim().Trim('"').Trim();
        if (raw.Length == 0)
        {
            error = "Укажите папку для установки ZOC.";
            return false;
        }

        if (raw.Contains('%'))
        {
            raw = Environment.ExpandEnvironmentVariables(raw);
        }

        if (!Path.IsPathRooted(raw))
        {
            error = "Укажите полный путь, например C:\\Program Files\\ZOC.";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch (Exception)
        {
            error = "Путь содержит недопустимые символы. Проверьте его и попробуйте снова.";
            return false;
        }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        var rootWithoutTrailing = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var withoutTrailing = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(withoutTrailing, rootWithoutTrailing, StringComparison.OrdinalIgnoreCase))
        {
            error = "Выберите папку, а не корень диска — например, D:\\ZOC.";
            return false;
        }

        if (withoutTrailing.Length > 230)
        {
            error = "Слишком длинный путь. Выберите папку с более коротким путём.";
            return false;
        }

        if (withoutTrailing.Length > root.Length)
        {
            var remainder = withoutTrailing.Substring(root.Length);
            var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            foreach (var segment in remainder.Split(separators, StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    error = "Путь содержит недопустимые символы. Проверьте его и попробуйте снова.";
                    return false;
                }
            }
        }

        directory = withoutTrailing;
        return true;
    }

    private static string GetDefaultInstallDirectory()
    {
        var previous = TryGetPreviousInstallDirectory();
        if (!string.IsNullOrWhiteSpace(previous))
        {
            return previous;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrWhiteSpace(programFiles))
        {
            programFiles = @"C:\Program Files";
        }

        return Path.Combine(programFiles, "ZOC");
    }

    private static string? TryGetPreviousInstallDirectory()
    {
        const string uninstallKey =
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{A7B4C1D2-3E5F-4A6B-8C9D-0E1F2A3B4C5D}_is1";

        var locations = new (RegistryHive Hive, RegistryView View)[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Default),
        };

        foreach (var (hive, view) in locations)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(uninstallKey);
                if (key?.GetValue("InstallLocation") is not string location)
                {
                    continue;
                }

                if (TryNormalizeDirectory(location, out var normalized, out _)
                    && Directory.Exists(normalized))
                {
                    return normalized;
                }
            }
            catch (Exception)
            {
                // Нет доступа к ветке реестра — используем путь по умолчанию.
            }
        }

        return null;
    }

    private static string GetDisplayVersion()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        return version is null ? "1.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static long ReadPayloadBytes()
    {
        var attribute = typeof(MainWindow).Assembly
            .GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .OfType<AssemblyMetadataAttribute>()
            .FirstOrDefault(item => string.Equals(item.Key, "ZocPayloadBytes", StringComparison.Ordinal));

        if (attribute is not null
            && long.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
            && bytes > 0)
        {
            return bytes;
        }

        return 106_000_000L;
    }

    private static string FormatSizeMb(long bytes)
    {
        var megabytes = Math.Ceiling(bytes / 1024.0 / 1024.0) + 5;
        return $"{megabytes:0} МБ";
    }

    private static bool IsZocProcessRunning()
    {
        try
        {
            return Process.GetProcessesByName("ZOC").Any(process =>
            {
                try
                {
                    return !process.HasExited;
                }
                catch (Exception)
                {
                    return true;
                }
            });
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Запуск установки
    // ------------------------------------------------------------------

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        if (!TryResolveInstallDirectory(out var directory, out var error))
        {
            ShowOptionsError(error);
            return;
        }

        ShowOptionsError(string.Empty);
        _selectedInstallDirectory = directory;
        if (!string.Equals(PathTextBox.Text, directory, StringComparison.Ordinal))
        {
            PathTextBox.Text = directory;
        }

        await StartInstallationAsync(directory, DesktopShortcutCheckBox.IsChecked == true);
    }

    private async Task StartInstallationAsync(string directory, bool desktopShortcut)
    {
        if (_isInstalling)
        {
            return;
        }

        _isInstalling = true;
        _zocWasRunning = IsZocProcessRunning();
        _selectedInstallDirectory = directory;
        CloseButton.IsEnabled = false;

        ProgressContentPanel.Visibility = Visibility.Visible;
        ErrorContentPanel.Visibility = Visibility.Collapsed;
        ResetProgressUi();
        ShowPage(WizardPage.Progress);
        StartProgressTimer();

        _currentLogPath = CreateLogPath();
        SetStage(ProgressStage.Preparing);

        try
        {
            var (innerSetup, tempDirectory) = await Task.Run(() =>
            {
                var path = InstallerPayload.ExtractToTemp(out var createdDirectory);
                return (Path: path, Directory: createdDirectory);
            });
            _tempDirectory = tempDirectory;

            SetStage(ProgressStage.Elevating);
            _progressTarget = Math.Max(_progressTarget, 8);

            var arguments = BuildUiArguments(directory, desktopShortcut, _currentLogPath);
            Process? process;
            try
            {
                process = InnerSetupRunner.Start(innerSetup, arguments, tempDirectory);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                HandleElevationCancelled();
                return;
            }

            if (process is null)
            {
                throw new InvalidOperationException("Не удалось запустить встроенный установщик ZOC.");
            }

            int exitCode;
            using (process)
            {
                _processStarted = true;
                _processStartedAt = DateTime.UtcNow;
                _lastProcessPoll = DateTime.MinValue;
                _progressTarget = Math.Max(_progressTarget, 12);
                SetStage(ProgressStage.Extracting);

                exitCode = await WaitForExitAsync(process);
            }

            if (exitCode != 0)
            {
                ShowInstallError(DescribeExitCode(exitCode));
                return;
            }

            await CompleteSuccessfulInstallAsync();
        }
        catch (Exception ex)
        {
            ShowInstallError("Не удалось завершить установку: " + ex.Message);
        }
        finally
        {
            InstallerPayload.TryDeleteDirectory(_tempDirectory);
            _tempDirectory = null;
        }
    }

    private static string BuildUiArguments(string directory, bool desktopShortcut, string logPath)
    {
        var arguments = new List<string>
        {
            "/VERYSILENT",
            "/SUPPRESSMSGBOXES",
            "/NORESTART",
            "/SP-",
            "/CLOSEAPPLICATIONS",
            "/DIR=" + InstallerPayload.Quote(directory),
            "/MERGETASKS=" + InstallerPayload.Quote(desktopShortcut ? "desktopicon" : "!desktopicon"),
            "/LOG=" + InstallerPayload.Quote(logPath),
        };
        return string.Join(" ", arguments);
    }

    private static string CreateLogPath()
    {
        return Path.Combine(
            Path.GetTempPath(),
            $"ZOC-Setup-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
    }

    private static Task<int> WaitForExitAsync(Process process)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            try
            {
                completion.TrySetResult(process.ExitCode);
            }
            catch (InvalidOperationException)
            {
                completion.TrySetResult(-1);
            }
        };

        try
        {
            if (process.HasExited)
            {
                completion.TrySetResult(process.ExitCode);
            }
        }
        catch (InvalidOperationException)
        {
            // Процесс уже завершился и был освобождён.
        }

        return completion.Task;
    }

    private async Task CompleteSuccessfulInstallAsync()
    {
        _progressTarget = 100;
        SetStage(ProgressStage.Done);

        var waitStarted = Environment.TickCount64;
        while (_progressDisplayed < 99.4 && Environment.TickCount64 - waitStarted < 1800)
        {
            await Task.Delay(16);
        }

        _progressTimer.Stop();
        _progressDisplayed = 100;
        ApplyProgressVisual(100);
        await Task.Delay(240);

        if (!_isInstalling)
        {
            return;
        }

        ShowFinishPage();
    }

    private void ShowFinishPage()
    {
        _isInstalling = false;
        CloseButton.IsEnabled = true;

        FinishPathText.Text = _selectedInstallDirectory;
        FinishSubtitleText.Text = DesktopShortcutCheckBox.IsChecked == true
            ? "ZOC готов к работе. Ярлыки уже ждут на рабочем столе и в меню «Пуск»."
            : "ZOC готов к работе. Ярлык уже ждёт в меню «Пуск».";
        FinishErrorText.Visibility = Visibility.Collapsed;
        LaunchCheckBox.IsChecked = true;
        UpdateFinishPrimaryButton();

        ShowPage(WizardPage.Finish);
    }

    private void HandleElevationCancelled()
    {
        _isInstalling = false;
        CloseButton.IsEnabled = true;
        _progressTimer.Stop();
        ShowPage(WizardPage.Options, backward: true);
        ShowOptionsError("Установка отменена. Чтобы продолжить, подтвердите запрос прав администратора.");
    }

    private void ShowInstallError(string message)
    {
        _progressTimer.Stop();
        _isInstalling = false;
        CloseButton.IsEnabled = true;

        ProgressContentPanel.Visibility = Visibility.Collapsed;
        ErrorContentPanel.Visibility = Visibility.Visible;
        ErrorMessageText.Text = message;

        var hasLog = !string.IsNullOrWhiteSpace(_currentLogPath) && File.Exists(_currentLogPath);
        LogPathText.Text = hasLog ? "Журнал установки: " + _currentLogPath : string.Empty;
        LogPathText.Visibility = hasLog ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string DescribeExitCode(int code)
    {
        var summary = code switch
        {
            1 => "Не удалось запустить установку. Проверьте, что система соответствует требованиям, и попробуйте снова.",
            2 or 5 => "Установка была отменена. Попробуйте ещё раз.",
            3 or 4 => "Критическая ошибка установки. Проверьте свободное место на диске и права доступа к папке.",
            _ => "Установщик завершился с ошибкой. Попробуйте ещё раз или перезагрузите компьютер.",
        };
        return $"{summary} Код ошибки: {code}.";
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        await StartInstallationAsync(_selectedInstallDirectory, DesktopShortcutCheckBox.IsChecked == true);
    }

    private void ErrorBackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        LeaveErrorPanel();
    }

    private void LeaveErrorPanel()
    {
        ProgressContentPanel.Visibility = Visibility.Visible;
        ErrorContentPanel.Visibility = Visibility.Collapsed;
        ShowPage(WizardPage.Options, backward: true);
        ShowOptionsError("Установка не завершена. Проверьте настройки и попробуйте снова.");
    }

    // ------------------------------------------------------------------
    // Прогресс
    // ------------------------------------------------------------------

    private void ResetProgressUi()
    {
        _stage = null;
        _progressDisplayed = 3;
        _progressTarget = 3;
        _lastShownPercent = -1;
        _processStarted = false;
        _processStartedAt = DateTime.MinValue;
        _lastProcessPoll = DateTime.MinValue;
        _installStartedAt = DateTime.UtcNow;

        PercentText.Text = "0%";
        StageText.Text = "Готовим установку…";
        StageDetailText.Text = "Распаковываем встроенный установщик ZOC.";
        ElapsedText.Text = "00:00";
        InstallProgressBar.Value = 0;
        ProgressRingArc.Data = Geometry.Empty;
        ProgressRingDot.Visibility = Visibility.Collapsed;
    }

    private void StartProgressTimer()
    {
        _installStartedAt = DateTime.UtcNow;
        _progressTimer.Start();
    }

    private void SetStage(ProgressStage stage)
    {
        if (_stage == stage)
        {
            return;
        }

        _stage = stage;
        switch (stage)
        {
            case ProgressStage.Preparing:
                StageText.Text = "Готовим установку…";
                StageDetailText.Text = "Распаковываем встроенный установщик ZOC.";
                break;
            case ProgressStage.Elevating:
                StageText.Text = "Ожидаем подтверждение…";
                StageDetailText.Text = _zocWasRunning
                    ? "Подтвердите запуск в окне контроля учётных записей Windows. Запущенный ZOC будет закрыт автоматически."
                    : "Подтвердите запуск в окне контроля учётных записей Windows.";
                break;
            case ProgressStage.Extracting:
                StageText.Text = _zocWasRunning
                    ? "Закрываем ZOC и распаковываем файлы…"
                    : "Распаковываем файлы…";
                StageDetailText.Text = _zocWasRunning
                    ? "Автоматически закрываем запущенную программу и готовим файлы к установке."
                    : "Готовим ZOC и компоненты к установке.";
                break;
            case ProgressStage.Copying:
                StageText.Text = "Копируем ZOC…";
                StageDetailText.Text = "Распаковываем приложение в папку установки.";
                break;
            case ProgressStage.Finishing:
                StageText.Text = "Завершаем установку…";
                StageDetailText.Text = "Создаём ярлыки и регистрируем программу в системе.";
                break;
            case ProgressStage.Done:
                StageText.Text = "Готово!";
                StageDetailText.Text = "ZOC успешно установлен.";
                break;
        }
    }

    private void ProgressTimer_Tick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;

        if (_processStarted
            && _stage is ProgressStage.Extracting or ProgressStage.Copying or ProgressStage.Finishing)
        {
            if (_lastProcessPoll == DateTime.MinValue
                || now - _lastProcessPoll >= TimeSpan.FromMilliseconds(180))
            {
                _lastProcessPoll = now;
                var installedBytes = ReadInstalledPayloadSize();
                if (installedBytes > 0)
                {
                    var fraction = Math.Clamp((double)installedBytes / Math.Max(1L, _payloadBytes), 0.0, 1.0);
                    _progressTarget = Math.Max(_progressTarget, 12 + 78 * fraction);
                    SetStage(fraction >= 0.9 ? ProgressStage.Finishing : ProgressStage.Copying);
                }
            }

            if (_stage is ProgressStage.Extracting or ProgressStage.Copying)
            {
                var elapsed = Math.Max(0, (now - _processStartedAt).TotalSeconds);
                var timeTarget = 12 + 70 * (1 - Math.Exp(-elapsed / 7.0));
                _progressTarget = Math.Max(_progressTarget, Math.Min(timeTarget, 82));
            }
        }

        if (_progressDisplayed < _progressTarget)
        {
            _progressDisplayed += (_progressTarget - _progressDisplayed) * 0.16;
            if (_progressTarget - _progressDisplayed < 0.2)
            {
                _progressDisplayed = _progressTarget;
            }
        }

        _progressDisplayed = Math.Clamp(_progressDisplayed, 0, 100);
        ApplyProgressVisual(_progressDisplayed);
        ElapsedText.Text = FormatElapsed(now - _installStartedAt);
    }

    private long ReadInstalledPayloadSize()
    {
        try
        {
            var file = new FileInfo(Path.Combine(_selectedInstallDirectory, ZocExeName));
            return file.Exists ? file.Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        var totalSeconds = Math.Max(0, (int)elapsed.TotalSeconds);
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    private void ApplyProgressVisual(double value)
    {
        value = Math.Clamp(value, 0, 100);
        InstallProgressBar.Value = value;

        var percent = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        if (percent != _lastShownPercent)
        {
            _lastShownPercent = percent;
            PercentText.Text = percent + "%";
        }

        UpdateProgressRing(value);
    }

    private void UpdateProgressRing(double percent)
    {
        const double center = 120;
        const double radius = 114;

        if (percent <= 0.05)
        {
            ProgressRingArc.Data = Geometry.Empty;
            ProgressRingDot.Visibility = Visibility.Collapsed;
            return;
        }

        var sweep = Math.Clamp(percent, 0, 100) / 100.0 * 360.0;
        if (sweep >= 359.5)
        {
            sweep = 359.5;
        }

        var start = PointOnCircle(center, center, radius, -90);
        var end = PointOnCircle(center, center, radius, -90 + sweep);

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(start, isFilled: false, isClosed: false);
            context.ArcTo(
                end,
                new Size(radius, radius),
                rotationAngle: 0,
                isLargeArc: sweep > 180,
                sweepDirection: SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }

        geometry.Freeze();
        ProgressRingArc.Data = geometry;

        if (percent >= 99.6)
        {
            ProgressRingDot.Visibility = Visibility.Collapsed;
            return;
        }

        ProgressRingDot.Visibility = Visibility.Visible;
        Canvas.SetLeft(ProgressRingDot, end.X - ProgressRingDot.Width / 2);
        Canvas.SetTop(ProgressRingDot, end.Y - ProgressRingDot.Height / 2);
    }

    private static Point PointOnCircle(double centerX, double centerY, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180.0;
        return new Point(centerX + radius * Math.Cos(radians), centerY + radius * Math.Sin(radians));
    }

    // ------------------------------------------------------------------
    // Финальный экран
    // ------------------------------------------------------------------

    private void LaunchCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (FinishPrimaryButton is null)
        {
            return;
        }

        UpdateFinishPrimaryButton();
        if (FinishErrorText is not null)
        {
            FinishErrorText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateFinishPrimaryButton()
    {
        FinishPrimaryButton.Content = LaunchCheckBox.IsChecked == true ? "Запустить ZOC" : "Завершить";
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_selectedInstallDirectory))
        {
            ShowFinishError("Папка установки не найдена.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", InstallerPayload.Quote(_selectedInstallDirectory))
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ShowFinishError("Не удалось открыть папку: " + ex.Message);
        }
    }

    private void FinishPrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (LaunchCheckBox.IsChecked == true)
        {
            var executable = Path.Combine(_selectedInstallDirectory, ZocExeName);
            if (!File.Exists(executable))
            {
                ShowFinishError("Не удалось найти ZOC.exe в папке установки.");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(executable)
                {
                    WorkingDirectory = _selectedInstallDirectory,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                ShowFinishError("Не удалось запустить ZOC: " + ex.Message);
                return;
            }
        }

        Close();
    }

    private void ShowFinishError(string message)
    {
        FinishErrorText.Text = message;
        FinishErrorText.Visibility = Visibility.Visible;
    }
}
