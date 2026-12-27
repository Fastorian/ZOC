using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Zoc.Core;

public static class TweakKeys
{
    public const string WindowsUpdate = "windows-update";
    public const string SmartScreen = "smartscreen";
    public const string Defender = "defender";
    public const string DeliveryOptimization = "delivery-optimization";
    public const string Telemetry = "telemetry";
    public const string Recommendations = "recommendations";
    public const string GameDvr = "game-dvr";
    public const string BingSearch = "bing-search";

    public static readonly string[] All =
    [
        WindowsUpdate,
        SmartScreen,
        Defender,
        DeliveryOptimization,
        Telemetry,
        Recommendations,
        GameDvr,
        BingSearch,
    ];
}

public sealed record TweakState(
    bool IsDisabled,
    bool IsAvailable,
    string Detail,
    bool NeedsAttention = false);

public sealed record TweakChangeResult(
    bool Success,
    bool IsDisabled,
    string Message,
    bool RequiresReboot = false);

/// <summary>
/// Обратимые переключатели служб и компонентов Windows: Центр обновлений, SmartScreen,
/// Microsoft Defender, оптимизация доставки, телеметрия, рекомендации, Game DVR и веб-поиск Bing.
/// Исходные типы запуска служб сохраняются в data\service-start-backup.txt, отключённые задачи
/// планировщика — в data\disabled-tasks.txt и возвращаются при включении. Отключённые службы
/// не запускаются после перезагрузки: у них Start=4, а задачи, которые могут их разбудить,
/// сняты с расписания до момента, пока пользователь сам не включит переключатель.
/// </summary>
public static class SystemTweaksService
{
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services\";
    private const string DefenderFeaturesKey = @"SOFTWARE\Microsoft\Windows Defender\Features";
    private const string ExplorerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer";
    private const string PolicyWindowsUpdate = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string PolicyWindowsUpdateAu = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
    private const string PolicyDataCollection = @"SOFTWARE\Policies\Microsoft\Windows\DataCollection";
    private const string PolicyCloudContent = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";
    private const string PolicySystem = @"SOFTWARE\Policies\Microsoft\Windows\System";
    private const string PolicyEdge = @"SOFTWARE\Policies\Microsoft\Edge";
    private const string PolicyGameDvr = @"SOFTWARE\Policies\Microsoft\Windows\GameDVR";
    private const string PolicyDefender = @"SOFTWARE\Policies\Microsoft\Windows Defender";
    private const string PolicyDefenderRealtime = @"SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection";

    private const string UserContentDeliveryManager = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    private const string UserGameConfigStore = @"System\GameConfigStore";
    private const string UserGameDvr = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string UserExplorerPolicy = @"Software\Policies\Microsoft\Windows\Explorer";
    private const string UserSearch = @"Software\Microsoft\Windows\CurrentVersion\Search";

    private const string PolicySmartScreenValue = "EnableSmartScreen";

    // Папки задач планировщика, которые могут заново запустить или включить службы.
    private const string WindowsUpdateTaskPattern =
        @"^\\Microsoft\\Windows\\(UpdateOrchestrator|WindowsUpdate|WaaSMedic|InstallService)\\";
    private const string DefenderTaskPattern = @"^\\Microsoft\\Windows\\Windows Defender\\";
    private const string DefenderGuardTaskName = "ZOC-DefenderGuard";
    private const string DefenderGuardCommand =
        "$ErrorActionPreference='SilentlyContinue'; "
        + "for($i=0; $i -lt 18; $i++){ "
        + "Set-MpPreference -DisableTamperProtection $true; "
        + "Set-MpPreference -DisableRealtimeMonitoring $true -DisableBehaviorMonitoring $true -DisableIOAVProtection $true -DisableScriptScanning $true; "
        + "$s=Get-MpComputerStatus; "
        + "if($s -and -not $s.RealTimeProtectionEnabled -and -not $s.BehaviorMonitorEnabled -and -not $s.IoavProtectionEnabled -and -not $s.OnAccessProtectionEnabled){ exit 0 }; "
        + "Start-Sleep -Seconds 5 };";

    private static readonly string[] WindowsUpdateServices = ["wuauserv", "UsoSvc", "WaaSMedicSvc"];
    private static readonly string[] ContentManagerValues =
    [
        "SubscribedContent-338388Enabled",
        "SubscribedContent-338389Enabled",
        "SystemPaneSuggestionsEnabled",
        "SilentInstalledAppsEnabled",
    ];

    private static readonly object SnapshotGate = new();
    private static readonly object TaskStoreGate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly record struct ServiceStartSnapshot(int Start, int? DelayedAutostart);

    private sealed record DefenderStatus(
        bool Available,
        bool AntivirusEnabled,
        bool RealtimeEnabled,
        bool BehaviorEnabled,
        bool IoavEnabled,
        bool OnAccessEnabled,
        bool TamperProtected)
    {
        public bool ProtectionOff =>
            !RealtimeEnabled && !BehaviorEnabled && !IoavEnabled && !OnAccessEnabled;
    }

    public static async Task<IReadOnlyDictionary<string, TweakState>> QueryAllAsync(
        CancellationToken cancellationToken = default)
    {
        var tasks = TweakKeys.All.Select(async key =>
        {
            var state = await QuerySafeAsync(key, cancellationToken).ConfigureAwait(false);
            return (key, state);
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.ToDictionary(item => item.key, item => item.state, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<TweakState> QueryAsync(string key, CancellationToken cancellationToken = default)
    {
        switch (key.ToLowerInvariant())
        {
            case TweakKeys.WindowsUpdate:
                return await Task.Run(QueryWindowsUpdate, cancellationToken).ConfigureAwait(false);
            case TweakKeys.SmartScreen:
                return await Task.Run(QuerySmartScreen, cancellationToken).ConfigureAwait(false);
            case TweakKeys.Defender:
                return await QueryDefenderAsync(cancellationToken).ConfigureAwait(false);
            case TweakKeys.DeliveryOptimization:
                return await Task.Run(QueryDeliveryOptimization, cancellationToken).ConfigureAwait(false);
            case TweakKeys.Telemetry:
                return await Task.Run(QueryTelemetry, cancellationToken).ConfigureAwait(false);
            case TweakKeys.Recommendations:
                return await Task.Run(QueryRecommendations, cancellationToken).ConfigureAwait(false);
            case TweakKeys.GameDvr:
                return await Task.Run(QueryGameDvr, cancellationToken).ConfigureAwait(false);
            case TweakKeys.BingSearch:
                return await Task.Run(QueryBingSearch, cancellationToken).ConfigureAwait(false);
            default:
                throw new ArgumentException("Неизвестный параметр: " + key, nameof(key));
        }
    }

    public static async Task<TweakChangeResult> SetDisabledAsync(
        string key,
        bool disabled,
        CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin()
            && !string.Equals(key, TweakKeys.BingSearch, StringComparison.OrdinalIgnoreCase))
        {
            return new TweakChangeResult(
                false,
                false,
                "Для изменения этого параметра нужны права администратора. Запустите ZOC от имени администратора.");
        }

        try
        {
            switch (key.ToLowerInvariant())
            {
                case TweakKeys.WindowsUpdate:
                    return await SetWindowsUpdateAsync(disabled, cancellationToken).ConfigureAwait(false);
                case TweakKeys.SmartScreen:
                    return await Task.Run(() => SetSmartScreen(disabled), cancellationToken).ConfigureAwait(false);
                case TweakKeys.Defender:
                    return await SetDefenderAsync(disabled, cancellationToken).ConfigureAwait(false);
                case TweakKeys.DeliveryOptimization:
                    return await SetDeliveryOptimizationAsync(disabled, cancellationToken).ConfigureAwait(false);
                case TweakKeys.Telemetry:
                    return await SetTelemetryAsync(disabled, cancellationToken).ConfigureAwait(false);
                case TweakKeys.Recommendations:
                    return await Task.Run(() => SetRecommendations(disabled), cancellationToken).ConfigureAwait(false);
                case TweakKeys.GameDvr:
                    return await Task.Run(() => SetGameDvr(disabled), cancellationToken).ConfigureAwait(false);
                case TweakKeys.BingSearch:
                    return await Task.Run(() => SetBingSearch(disabled), cancellationToken).ConfigureAwait(false);
                default:
                    throw new ArgumentException("Неизвестный параметр: " + key, nameof(key));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var state = await QuerySafeAsync(key, CancellationToken.None).ConfigureAwait(false);
            return new TweakChangeResult(false, state.IsDisabled, ex.Message);
        }
    }

    private static async Task<TweakState> QuerySafeAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TweakState(false, false, "Не удалось проверить состояние: " + ex.Message);
        }
    }

    // ============================ Центр обновлений Windows ============================

    private static TweakState QueryWindowsUpdate()
    {
        var wuOff = ReadServiceStart("wuauserv") == 4;
        var usoOff = ReadServiceStart("UsoSvc") == 4;
        var policyOff = ReadDword(RegistryHive.LocalMachine, PolicyWindowsUpdateAu, "NoAutoUpdate") == 1;
        var disabled = wuOff || policyOff;

        string detail;
        if (!disabled)
        {
            detail = "Автоматические обновления Windows включены.";
        }
        else if (wuOff && policyOff)
        {
            detail = "Служба Windows Update отключена, автоматические обновления запрещены политикой.";
        }
        else if (wuOff)
        {
            detail = "Служба Windows Update отключена.";
        }
        else
        {
            detail = "Автоматическая установка обновлений запрещена политикой.";
        }

        if (disabled && !usoOff)
        {
            detail += " Служба UsoSvc не отключена.";
        }

        return new TweakState(disabled, true, detail);
    }

    private static async Task<TweakChangeResult> SetWindowsUpdateAsync(bool disabled, CancellationToken cancellationToken)
    {
        var notes = new List<string>();

        if (disabled)
        {
            // Сначала снимаем задачи планировщика, которые могут заново запустить службы,
            // затем переводим сами службы в Disabled (Start=4). После перезагрузки они
            // не стартуют, пока пользователь не включит переключатель обратно.
            await DisableTasksForTweakAsync(TweakKeys.WindowsUpdate, WindowsUpdateTaskPattern, cancellationToken)
                .ConfigureAwait(false);

            foreach (var service in WindowsUpdateServices)
            {
                if (!ServiceExists(service))
                {
                    continue;
                }

                try
                {
                    RememberServiceStart(service);
                    WriteServiceStart(service, 4, delayedAutostart: null);
                    // WaaSMedicSvc умеет переписывать типы запуска служб обновлений.
                    // Если штатная остановка не сработала, завершаем его процесс, чтобы
                    // он не вернул Start обратно до перезагрузки.
                    await StopServiceAsync(service, cancellationToken, forceKill: service == "WaaSMedicSvc")
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or SecurityException)
                {
                    if (service == "wuauserv")
                    {
                        throw;
                    }

                    notes.Add($"Служба {service} защищена системой и не изменена.");
                }
            }

            SetDword(RegistryHive.LocalMachine, PolicyWindowsUpdateAu, "NoAutoUpdate", 1);
            SetDword(RegistryHive.LocalMachine, PolicyWindowsUpdate, "SetDisableUXWUAccess", 1);
            SetDword(RegistryHive.LocalMachine, PolicyWindowsUpdate, "DoNotConnectToWindowsUpdateInternetLocations", 1);

            var message = "Центр обновлений Windows отключён: службы остановлены и не запустятся после перезагрузки, задачи обновлений сняты, автоматические обновления запрещены политикой.";
            if (notes.Count > 0)
            {
                message += " " + string.Join(" ", notes.Distinct(StringComparer.Ordinal));
            }

            return new TweakChangeResult(true, true, message);
        }

        RestoreServiceOrFallback("wuauserv", fallbackStart: 3, fallbackDelayed: null, notes, required: true);
        RestoreServiceOrFallback("UsoSvc", fallbackStart: 2, fallbackDelayed: 0, notes, required: false);
        RestoreServiceOrFallback("WaaSMedicSvc", fallbackStart: 3, fallbackDelayed: null, notes, required: false);
        DeleteValue(RegistryHive.LocalMachine, PolicyWindowsUpdateAu, "NoAutoUpdate");
        DeleteValue(RegistryHive.LocalMachine, PolicyWindowsUpdate, "SetDisableUXWUAccess");
        DeleteValue(RegistryHive.LocalMachine, PolicyWindowsUpdate, "DoNotConnectToWindowsUpdateInternetLocations");
        await EnableTasksForTweakAsync(TweakKeys.WindowsUpdate, cancellationToken).ConfigureAwait(false);

        var restored = "Центр обновлений Windows включён: службы, задачи и политика возвращены в исходное состояние.";
        if (notes.Count > 0)
        {
            restored += " " + string.Join(" ", notes.Distinct(StringComparer.Ordinal));
        }

        return new TweakChangeResult(true, false, restored);
    }

    // ============================ Оптимизация доставки ============================

    private static TweakState QueryDeliveryOptimization()
    {
        var disabled = ReadServiceStart("DoSvc") == 4;
        return new TweakState(
            disabled,
            true,
            disabled
                ? "Служба оптимизации доставки (DoSvc) остановлена и отключена."
                : "Служба оптимизации доставки (DoSvc) работает.");
    }

    private static async Task<TweakChangeResult> SetDeliveryOptimizationAsync(bool disabled, CancellationToken cancellationToken)
    {
        const string service = "DoSvc";
        if (!ServiceExists(service))
        {
            throw new InvalidOperationException("Служба оптимизации доставки (DoSvc) не найдена в этой версии Windows.");
        }

        if (disabled)
        {
            RememberServiceStart(service);
            WriteServiceStart(service, 4, delayedAutostart: null);
            await StopServiceAsync(service, cancellationToken).ConfigureAwait(false);
            return new TweakChangeResult(
                true,
                true,
                "Оптимизация доставки отключена: служба DoSvc остановлена и не запустится после перезагрузки.");
        }

        var notes = new List<string>();
        RestoreServiceOrFallback(service, fallbackStart: 3, fallbackDelayed: null, notes, required: true);
        return new TweakChangeResult(
            true,
            false,
            "Оптимизация доставки включена: служба DoSvc возвращена в исходное состояние.");
    }

    // ============================ SmartScreen ============================

    private static TweakState QuerySmartScreen()
    {
        var explorerOff = string.Equals(
            ReadString(RegistryHive.LocalMachine, ExplorerKey, "SmartScreenEnabled"),
            "Off",
            StringComparison.OrdinalIgnoreCase);
        var policyOff = ReadDword(RegistryHive.LocalMachine, PolicySystem, PolicySmartScreenValue) == 0;
        var edgeOff = ReadDword(RegistryHive.LocalMachine, PolicyEdge, "SmartScreenEnabled") == 0;
        var disabled = explorerOff || policyOff || edgeOff;

        return new TweakState(
            disabled,
            true,
            disabled
                ? "SmartScreen отключён в Windows и Microsoft Edge."
                : "SmartScreen проверяет приложения, файлы и сайты.");
    }

    private static TweakChangeResult SetSmartScreen(bool disabled)
    {
        if (disabled)
        {
            WriteKey(RegistryHive.LocalMachine, ExplorerKey, key =>
                key.SetValue("SmartScreenEnabled", "Off", RegistryValueKind.String));
            SetDword(RegistryHive.LocalMachine, PolicySystem, PolicySmartScreenValue, 0);
            SetDword(RegistryHive.LocalMachine, PolicyEdge, "SmartScreenEnabled", 0);
            SetDword(RegistryHive.LocalMachine, PolicyEdge, "SmartScreenPuaEnabled", 0);

            return new TweakChangeResult(
                true,
                true,
                "SmartScreen отключён в Windows и Microsoft Edge. Предупреждения о нежелательных файлах и сайтах больше не появятся.");
        }

        WriteKey(RegistryHive.LocalMachine, ExplorerKey, key =>
            key.SetValue("SmartScreenEnabled", "Warn", RegistryValueKind.String));
        DeleteValue(RegistryHive.LocalMachine, PolicySystem, PolicySmartScreenValue);
        DeleteValue(RegistryHive.LocalMachine, PolicyEdge, "SmartScreenEnabled");
        DeleteValue(RegistryHive.LocalMachine, PolicyEdge, "SmartScreenPuaEnabled");

        return new TweakChangeResult(
            true,
            false,
            "SmartScreen включён: Windows и Microsoft Edge снова проверяют приложения, файлы и сайты.");
    }

    // ============================ Microsoft Defender ============================

    private static async Task<TweakState> QueryDefenderAsync(CancellationToken cancellationToken)
    {
        var policyOff = IsDefenderPolicyOff();
        var guardExists = await Task.Run(DefenderGuardTaskExists, cancellationToken).ConfigureAwait(false);
        var status = await GetDefenderStatusAsync(cancellationToken).ConfigureAwait(false);

        if (status.Available)
        {
            var protectionOff = status.ProtectionOff;
            if (protectionOff)
            {
                if (policyOff && !guardExists)
                {
                    // Политики ZOC уже записаны, защита снята, но сторожевая задача
                    // отсутствует (например, после старой версии ZOC). Следующее
                    // нажатие переключателя закрепит отключение после перезагрузки.
                    return new TweakState(
                        false,
                        true,
                        "Отключение Microsoft Defender не завершено: защита уже снята, но сторожевая задача ZOC-DefenderGuard не установлена. Переключите Defender, чтобы закрепить отключение после перезагрузки.",
                        NeedsAttention: true);
                }

                return new TweakState(
                    true,
                    true,
                    guardExists
                        ? "Microsoft Defender отключён: защита от подмены и защита в реальном времени неактивны, настройки закреплены после перезагрузки."
                        : "Защита Microsoft Defender отключена.");
            }

            if (policyOff || guardExists)
            {
                return new TweakState(
                    false,
                    true,
                    "Отключение Microsoft Defender не завершено: защита ещё активна. Переключите Defender, чтобы повторить отключение.",
                    NeedsAttention: true);
            }

            return new TweakState(
                false,
                true,
                status.TamperProtected
                    ? "Защита включена · защита от подмены (Tamper Protection) активна."
                    : "Защита включена и работает в реальном времени · защита от подмены отключена.");
        }

        if (policyOff && !guardExists)
        {
            return new TweakState(
                false,
                false,
                "Отключение Microsoft Defender не завершено: настройки записаны, но сторожевая задача ZOC-DefenderGuard не установлена. Переключите Defender, чтобы завершить отключение.",
                NeedsAttention: true);
        }

        var disabledFallback = policyOff || guardExists;
        return new TweakState(
            disabledFallback,
            false,
            disabledFallback
                ? "Microsoft Defender отключён: защита в реальном времени неактивна."
                : "Не удалось получить состояние Microsoft Defender.");
    }

    private static async Task<TweakChangeResult> SetDefenderAsync(bool disabled, CancellationToken cancellationToken)
    {
        if (disabled)
        {
            return await DisableDefenderAsync(cancellationToken).ConfigureAwait(false);
        }

        return await EnableDefenderAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TweakChangeResult> DisableDefenderAsync(CancellationToken cancellationToken)
    {
        // На Windows 11 24H2+ службы WinDefend/MDCoreSvc защищены PPL: их нельзя
        // остановить или перевести в Disabled ни администратору, ни SYSTEM, ни TrustedInstaller.
        // Отключаем защиту штатными настройками Defender, политиками, задачами и сторожевой
        // задачей, которая повторяет настройки при каждом запуске Windows.
        var before = await GetDefenderStatusAsync(cancellationToken).ConfigureAwait(false);
        var tamperBefore = before.Available ? before.TamperProtected : ReadTamperProtectionRegistry();

        // 1. Автоматически отключаем защиту от подмены (Tamper Protection).
        var tamperOff = await SetTamperProtectionAsync(disabled: true, cancellationToken).ConfigureAwait(false);
        if (!tamperOff.Success)
        {
            LogServiceWriteDiagnostic("Defender disable: tamper protection fallback failed");
            return new TweakChangeResult(false, false, tamperOff.Message);
        }

        // 2. Отключаем защиту в реальном времени. Если команда из админского процесса
        // не прошла, повторяем её из одноразовой задачи от SYSTEM.
        var preference = await RunDefenderRealtimePreferenceAsync(disable: true, cancellationToken).ConfigureAwait(false);
        if (preference.TimedOut || preference.ExitCode != 0)
        {
            LogServiceWriteDiagnostic("Defender disable: admin Set-MpPreference failed, trying SYSTEM task");
            await RunDefenderPreferencesViaSystemAsync(
                    "-DisableRealtimeMonitoring $true -DisableBehaviorMonitoring $true -DisableIOAVProtection $true -DisableScriptScanning $true",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // 3. Политики, задачи Defender и постоянная сторожевая задача на запуск Windows.
        WriteDefenderPolicy(disable: true);
        await DisableTasksForTweakAsync(TweakKeys.Defender, DefenderTaskPattern, cancellationToken)
            .ConfigureAwait(false);

        var guardRegistered = await Task.Run(TryRegisterDefenderGuard, cancellationToken).ConfigureAwait(false);
        if (!guardRegistered)
        {
            return new TweakChangeResult(
                false,
                false,
                "Не удалось создать сторожевую задачу ZOC-DefenderGuard, поэтому отключение не будет сохраняться после перезагрузки. Подробности: data\\logs\\service-write-debug.log.");
        }

        await Task.Delay(700, cancellationToken).ConfigureAwait(false);
        var after = await GetDefenderStatusAsync(cancellationToken).ConfigureAwait(false);
        if (after.Available && !after.ProtectionOff)
        {
            if (tamperBefore == true)
            {
                await SetTamperProtectionAsync(disabled: false, CancellationToken.None).ConfigureAwait(false);
            }

            LogServiceWriteDiagnostic("Defender disable: preferences did not turn off real-time protection");
            return new TweakChangeResult(
                false,
                false,
                "Windows не применил отключение защиты в реальном времени. Проверьте, не управляет ли Defender политика организации или сторонний антивирус. Подробности: data\\logs\\service-write-debug.log.");
        }

        return new TweakChangeResult(
            true,
            true,
            "Microsoft Defender отключён: защита от подмены и защита в реальном времени отключены, задачи Defender сняты, настройки закреплены политикой и сторожевой задачей ZOC-DefenderGuard — после перезагрузки защита снова не включится. Службы WinDefend и MDCoreSvc, защищённые Windows, могут оставаться в процессах, но защита не работает.");
    }

    private static async Task<TweakChangeResult> EnableDefenderAsync(CancellationToken cancellationToken)
    {
        UnregisterDefenderGuard();
        RemoveDefenderPolicy();

        // Удаляем устаревшие снимки служб Defender от старых версий ZOC: сами службы
        // никогда не менялись и не должны затрагиваться.
        foreach (var serviceName in new[] { "WinDefend", "MDCoreSvc", "WdNisSvc", "Sense" })
        {
            TakeServiceStartSnapshot(serviceName);
        }

        await EnableTasksForTweakAsync(TweakKeys.Defender, cancellationToken).ConfigureAwait(false);

        var enablePreference = await RunDefenderRealtimePreferenceAsync(disable: false, cancellationToken).ConfigureAwait(false);
        if (enablePreference.TimedOut || enablePreference.ExitCode != 0)
        {
            LogServiceWriteDiagnostic("Defender enable: admin Set-MpPreference failed, trying SYSTEM task");
            await RunDefenderPreferencesViaSystemAsync(
                    "-DisableRealtimeMonitoring $false -DisableBehaviorMonitoring $false -DisableIOAVProtection $false -DisableScriptScanning $false",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var tamperOn = await SetTamperProtectionAsync(disabled: false, cancellationToken).ConfigureAwait(false);
        await Task.Delay(700, cancellationToken).ConfigureAwait(false);
        var stateAfter = await GetDefenderStatusAsync(cancellationToken).ConfigureAwait(false);

        if (stateAfter.Available && stateAfter.AntivirusEnabled && stateAfter.RealtimeEnabled)
        {
            if (tamperOn.Success)
            {
                return new TweakChangeResult(
                    true,
                    false,
                    "Microsoft Defender включён: защита в реальном времени и защита от подмены (Tamper Protection) работают.");
            }

            return new TweakChangeResult(
                true,
                false,
                "Microsoft Defender включён, но защита от подмены не включилась автоматически. " + tamperOn.Message,
                RequiresReboot: true);
        }

        if (stateAfter.Available && !stateAfter.AntivirusEnabled)
        {
            return new TweakChangeResult(
                false,
                true,
                "Не удалось включить Microsoft Defender. Возможно, антивирус отключён политикой организации или заменён другим антивирусом.");
        }

        var message = "Настройки Microsoft Defender включены, сторожевая задача удалена. Если защита ещё не запустилась, перезагрузите компьютер или включите её в «Безопасности Windows» вручную.";
        if (!tamperOn.Success)
        {
            message += " " + tamperOn.Message;
        }

        return new TweakChangeResult(true, false, message, RequiresReboot: true);
    }

    private static async Task<bool> RunDefenderPreferencesViaSystemAsync(
        string preferenceArguments,
        CancellationToken cancellationToken)
    {
        var marker = Path.Combine(AppPaths.DataDir, "defender-pref-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }
        }
        catch (Exception)
        {
            // Маркер — только для проверки выполнения задачи.
        }

        var markerLiteral = "'" + marker.Replace("'", "''") + "'";
        var script = "$ErrorActionPreference='SilentlyContinue'; "
            + "try { Set-MpPreference " + preferenceArguments + " } catch { }; "
            + "try { Set-Content -LiteralPath " + markerLiteral + " -Value 'ok' -Force -ErrorAction SilentlyContinue } catch { }";
        try
        {
            return await Task.Run(
                    () => TryRunPowerShellAsSystem(script, () => File.Exists(marker)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(marker))
                {
                    File.Delete(marker);
                }
            }
            catch (Exception)
            {
                // Временный маркер не критичен.
            }
        }
    }

    /// <summary>
    /// Постоянная скрытая задача ZOC-DefenderGuard: при каждом запуске Windows от имени
    /// SYSTEM повторно отключает защиту от подмены и защиту в реальном времени. Гарантирует,
    /// что Defender не включится сам после перезагрузки, даже если Windows сбросит настройки.
    /// Удаляется при включении переключателя Defender в ZOC.
    /// </summary>
    private static bool TryRegisterDefenderGuard()
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(DefenderGuardCommand));
        var register =
            "$ErrorActionPreference='Stop'; "
            + "$action=New-ScheduledTaskAction -Execute \"$env:SystemRoot\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" "
            + "-Argument '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + encoded + "'; "
            + "$trigger=New-ScheduledTaskTrigger -AtStartup; "
            + "$principal=New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\\SYSTEM' -LogonType ServiceAccount -RunLevel Highest; "
            + "$settings=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden -ExecutionTimeLimit (New-TimeSpan -Minutes 5); "
            + "Register-ScheduledTask -TaskPath '\\' -TaskName '" + DefenderGuardTaskName + "' "
            + "-Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null;";
        try
        {
            var result = ProcessRunner.RunAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", register],
                25).GetAwaiter().GetResult();
            if (result.TimedOut || result.ExitCode != 0)
            {
                LogServiceWriteDiagnostic(
                    "Defender guard register failed: exit=" + result.ExitCode + ", " + ShortenForLog(result.Output));
                return false;
            }

            return DefenderGuardTaskExists();
        }
        catch (Exception ex)
        {
            LogServiceWriteDiagnostic("Defender guard register: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    private static void UnregisterDefenderGuard()
    {
        var cleanup = "$ErrorActionPreference='SilentlyContinue'; Unregister-ScheduledTask -TaskPath '\\' -TaskName '"
                      + DefenderGuardTaskName + "' -Confirm:$false;";
        try
        {
            ProcessRunner.RunAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", cleanup],
                15).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Задача могла отсутствовать.
        }
    }

    private static bool DefenderGuardTaskExists()
    {
        try
        {
            var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (File.Exists(Path.Combine(windowsDir, "System32", "Tasks", DefenderGuardTaskName)))
            {
                return true;
            }
        }
        catch (Exception)
        {
            // Проверим через schtasks.
        }

        try
        {
            var result = ProcessRunner.RunAsync("schtasks.exe", ["/Query", "/TN", DefenderGuardTaskName], 8)
                .GetAwaiter().GetResult();
            return !result.TimedOut && result.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsDefenderPolicyOff()
    {
        // Опираемся на действующие политики Real-Time Protection: устаревшие
        // DisableAntiSpyware/DisableAntiVirus на клиентских Windows 10/11 игнорируются.
        return ReadDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableRealtimeMonitoring") == 1
               || ReadDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableBehaviorMonitoring") == 1
               || ReadDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableIOAVProtection") == 1
               || ReadDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableScriptScanning") == 1;
    }

    private static void WriteDefenderPolicy(bool disable)
    {
        if (disable)
        {
            // Устаревшие DisableAntiSpyware/DisableAntiVirus на клиентских Windows 10/11
            // игнорируются, поэтому опираемся только на действующие политики Real-Time Protection.
            SetDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableRealtimeMonitoring", 1);
            SetDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableBehaviorMonitoring", 1);
            SetDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableIOAVProtection", 1);
            SetDword(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableScriptScanning", 1);
        }
    }

    private static void RemoveDefenderPolicy()
    {
        DeleteValue(RegistryHive.LocalMachine, PolicyDefender, "DisableAntiSpyware");
        DeleteValue(RegistryHive.LocalMachine, PolicyDefender, "DisableAntiVirus");
        DeleteValue(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableRealtimeMonitoring");
        DeleteValue(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableBehaviorMonitoring");
        DeleteValue(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableIOAVProtection");
        DeleteValue(RegistryHive.LocalMachine, PolicyDefenderRealtime, "DisableScriptScanning");
    }

    private static Task<ProcessResult> RunDefenderRealtimePreferenceAsync(bool disable, CancellationToken cancellationToken)
    {
        var flag = disable ? "$true" : "$false";
        return RunMpPreferenceCommandAsync(
            "-DisableRealtimeMonitoring " + flag
            + " -DisableBehaviorMonitoring " + flag
            + " -DisableIOAVProtection " + flag
            + " -DisableScriptScanning " + flag,
            cancellationToken);
    }

    private static Task<ProcessResult> RunMpPreferenceCommandAsync(string arguments, CancellationToken cancellationToken)
    {
        var script = "$ErrorActionPreference='Stop'; try { Set-MpPreference "
                     + arguments
                     + "; exit 0 } catch { Write-Output $_.Exception.Message; exit 1 }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return ProcessRunner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            25,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Отключает или включает защиту от подмены (Tamper Protection) без участия пользователя.
    /// Сначала используется штатный параметр Set-MpPreference -DisableTamperProtection, затем
    /// запасной путь — запись TamperProtection (4/5) в раздел Features одноразовой задачей
    /// от имени SYSTEM. После каждого шага состояние перепроверяется через Get-MpComputerStatus.
    /// </summary>
    private static async Task<(bool Success, string Message)> SetTamperProtectionAsync(
        bool disabled,
        CancellationToken cancellationToken)
    {
        var desiredProtected = !disabled;
        var current = await QueryTamperProtectionStateAsync(cancellationToken).ConfigureAwait(false);
        if (current == desiredProtected)
        {
            return (true, string.Empty);
        }

        var flag = disabled ? "$true" : "$false";
        var preference = await RunMpPreferenceCommandAsync("-DisableTamperProtection " + flag, cancellationToken)
            .ConfigureAwait(false);
        if (await WaitForTamperStateAsync(desiredProtected, attempts: 6, cancellationToken).ConfigureAwait(false))
        {
            return (true, string.Empty);
        }

        // Запасной путь для сборок Defender, где параметр -DisableTamperProtection
        // отсутствует или не применяется: TamperProtection = 4 (выкл.) / 5 (вкл.).
        var targetValue = disabled ? 4 : 5;
        var registryChanged = await Task.Run(
                () => TryWriteTamperProtectionViaSystemTask(targetValue),
                cancellationToken)
            .ConfigureAwait(false);
        if (registryChanged)
        {
            // После изменения реестра повторяем команду, чтобы WinDefend перечитал состояние.
            await RunMpPreferenceCommandAsync("-DisableTamperProtection " + flag, cancellationToken)
                .ConfigureAwait(false);
            if (await WaitForTamperStateAsync(desiredProtected, attempts: 6, cancellationToken).ConfigureAwait(false))
            {
                return (true, string.Empty);
            }
        }

        var reason = preference.TimedOut
            ? "команда PowerShell не ответила"
            : "Windows отклонил изменение";
        return (false, $"Не удалось {(disabled ? "отключить" : "включить")} защиту от подмены (Tamper Protection): {reason}. Возможно, параметр управляется политикой организации или Intune.");
    }

    private static async Task<bool?> QueryTamperProtectionStateAsync(CancellationToken cancellationToken)
    {
        var status = await GetDefenderStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status.Available)
        {
            return status.TamperProtected;
        }

        return ReadTamperProtectionRegistry();
    }

    private static bool? ReadTamperProtectionRegistry()
    {
        var value = ReadDword(RegistryHive.LocalMachine, DefenderFeaturesKey, "TamperProtection");
        return value switch
        {
            5 => true,
            4 => false,
            _ => null,
        };
    }

    private static async Task<bool> WaitForTamperStateAsync(
        bool desiredProtected,
        int attempts,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await QueryTamperProtectionStateAsync(cancellationToken).ConfigureAwait(false);
            if (current == desiredProtected)
            {
                return true;
            }

            await Task.Delay(450, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private static bool TryWriteTamperProtectionViaSystemTask(int value) =>
        TryWriteRegistryValueViaSystemTask(DefenderFeaturesKey, "TamperProtection", value);

    private static bool TryWriteRegistryValueViaSystemTask(string subKey, string valueName, int value)
    {
        var script = "$ErrorActionPreference='Stop'; "
            + "$base=[Microsoft.Win32.Registry]::LocalMachine; "
            + "$key=$base.OpenSubKey('" + subKey + "', $true); "
            + "if(-not $key){ $key=$base.CreateSubKey('" + subKey + "', $true) }; "
            + "if(-not $key){ exit 2 }; "
            + "$key.SetValue('" + valueName + "', " + value.ToString(CultureInfo.InvariantCulture)
            + ", [Microsoft.Win32.RegistryValueKind]::DWord); $key.Close()";
        return TryRunPowerShellAsSystem(
            script,
            () => ReadDword(RegistryHive.LocalMachine, subKey, valueName) == value);
    }

    private static bool TryWriteServiceStartViaSystemTask(string serviceName, int start, int? delayedAutostart)
    {
        var subKey = ServicesPath + serviceName;
        var startArg = StartArgForSc(start, delayedAutostart);
        var logPath = "'" + Path.Combine(AppPaths.LogsDir, "system-task-debug.log").Replace("'", "''") + "'";
        var script = "$ErrorActionPreference='SilentlyContinue'; "
            + "try { Add-Content -LiteralPath " + logPath + " -Value ('--- " + serviceName + " start=" + start + " ---') -ErrorAction SilentlyContinue } catch { }; "
            + "try { Add-Content -LiteralPath " + logPath + " -Value ([string](whoami)) -ErrorAction SilentlyContinue } catch { }; "
            + (startArg.Length > 0
                ? "try { & \"$env:SystemRoot\\System32\\sc.exe\" config " + serviceName + " start= " + startArg + " 2>&1 | Add-Content -LiteralPath " + logPath + " -ErrorAction SilentlyContinue } catch { }; "
                : string.Empty)
            + "try { "
            + "$base=[Microsoft.Win32.Registry]::LocalMachine; "
            + "$key=$base.OpenSubKey('" + subKey + "', $true); "
            + "if($key){ "
            + "$key.SetValue('Start', " + start.ToString(CultureInfo.InvariantCulture)
            + ", [Microsoft.Win32.RegistryValueKind]::DWord); "
            + (delayedAutostart.HasValue
                ? "$key.SetValue('DelayedAutostart', " + delayedAutostart.Value.ToString(CultureInfo.InvariantCulture)
                  + ", [Microsoft.Win32.RegistryValueKind]::DWord); "
                : "$key.DeleteValue('DelayedAutostart', $false); ")
            + "$key.Close(); 'registry write ok' | Add-Content -LiteralPath " + logPath + " -ErrorAction SilentlyContinue "
            + "} else { 'OpenSubKey returned null' | Add-Content -LiteralPath " + logPath + " -ErrorAction SilentlyContinue } "
            + "} catch { [string]$_.Exception.Message | Add-Content -LiteralPath " + logPath + " -ErrorAction SilentlyContinue }";
        return TryRunPowerShellAsSystem(
            script,
            () => ServiceStartMatches(serviceName, start, delayedAutostart));
    }

    /// <summary>
    /// Запасной путь для защищённых разделов реестра: создаёт одноразовую скрытую задачу
    /// планировщика от имени SYSTEM, запускает переданный PowerShell-скрипт, ждёт результат
    /// и сразу удаляет задачу. Нужен, когда Windows отклоняет запись даже от повышенного
    /// администратора (защита WinDefend, WaaSMedicSvc и раздела Features).
    /// </summary>
    private static bool TryRunPowerShellAsSystem(string script, Func<bool> verify)
    {
        var taskName = "ZOC-SystemWrite-" + Guid.NewGuid().ToString("N")[..10];
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var register =
            "$ErrorActionPreference='Stop'; "
            + "$action=New-ScheduledTaskAction -Execute \"$env:SystemRoot\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" "
            + "-Argument '-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded + "'; "
            + "$principal=New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\\SYSTEM' -LogonType ServiceAccount -RunLevel Highest; "
            + "$settings=New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden -ExecutionTimeLimit (New-TimeSpan -Minutes 2); "
            + "Register-ScheduledTask -TaskPath '\\' -TaskName '" + taskName
            + "' -Action $action -Principal $principal -Settings $settings -Force | Out-Null; "
            + "Start-ScheduledTask -TaskPath '\\' -TaskName '" + taskName + "';";

        try
        {
            var registerResult = ProcessRunner
                .RunAsync(
                    "powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", register],
                    25)
                .GetAwaiter()
                .GetResult();
            if (registerResult.TimedOut || registerResult.ExitCode != 0)
            {
                LogServiceWriteDiagnostic(
                    "SYSTEM task: регистрация не удалась, exit=" + registerResult.ExitCode + ", " + ShortenForLog(registerResult.Output));
                return false;
            }

            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                if (verify())
                {
                    return true;
                }

                Thread.Sleep(150);
            }

            if (verify())
            {
                return true;
            }

            LogServiceWriteDiagnostic("SYSTEM task: задача отработала, но значение не изменилось");
            return false;
        }
        catch (Exception ex)
        {
            LogServiceWriteDiagnostic("SYSTEM task: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            UnregisterSystemTask(taskName);
        }
    }

    private static void UnregisterSystemTask(string taskName)
    {
        var cleanup = "$ErrorActionPreference='SilentlyContinue'; Unregister-ScheduledTask -TaskPath '\\' -TaskName '"
                      + taskName + "' -Confirm:$false;";
        try
        {
            ProcessRunner
                .RunAsync(
                    "powershell.exe",
                    ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", cleanup],
                    12)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception)
        {
            // Задача одноразовая и скрытая; если не удалось удалить сразу, она больше не запускается.
        }
    }

    private static async Task<DefenderStatus> GetDefenderStatusAsync(CancellationToken cancellationToken)
    {
        const string script =
            "$ErrorActionPreference='Stop'; try { $s=Get-MpComputerStatus; "
            + "$tp=($s.PSObject.Properties['IsTamperProtected'] -ne $null -and [bool]$s.IsTamperProtected); "
            + "[pscustomobject]@{ available=$true; antivirus=[bool]$s.AntivirusEnabled; "
            + "realtime=[bool]$s.RealTimeProtectionEnabled; behavior=[bool]$s.BehaviorMonitorEnabled; "
            + "ioav=[bool]$s.IoavProtectionEnabled; onaccess=[bool]$s.OnAccessProtectionEnabled; tamper=[bool]$tp } | ConvertTo-Json -Compress "
            + "} catch { [pscustomobject]@{ available=$false; error=[string]$_.Exception.Message } | ConvertTo-Json -Compress }";
        var result = await ProcessRunner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            25,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.TimedOut || result.ExitCode != 0)
        {
            return new DefenderStatus(false, false, false, false, false, false, false);
        }

        try
        {
            var json = ExtractJsonObject(result.StdOut);
            if (json.Length == 0)
            {
                return new DefenderStatus(false, false, false, false, false, false, false);
            }

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("available", out var available)
                || !available.GetBoolean())
            {
                return new DefenderStatus(false, false, false, false, false, false, false);
            }

            return new DefenderStatus(
                true,
                ReadJsonBool(root, "antivirus"),
                ReadJsonBool(root, "realtime"),
                ReadJsonBool(root, "behavior"),
                ReadJsonBool(root, "ioav"),
                ReadJsonBool(root, "onaccess"),
                ReadJsonBool(root, "tamper"));
        }
        catch (Exception)
        {
            return new DefenderStatus(false, false, false, false, false, false, false);
        }
    }

    private static string ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : string.Empty;
    }

    private static bool ReadJsonBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var parsed) && parsed,
            _ => false,
        };
    }

    // ============================ Телеметрия ============================

    private static TweakState QueryTelemetry()
    {
        var serviceOff = ServiceExists("DiagTrack") && ReadServiceStart("DiagTrack") == 4;
        var policyOff = ReadDword(RegistryHive.LocalMachine, PolicyDataCollection, "AllowTelemetry") == 0;
        var disabled = serviceOff || policyOff;

        string detail;
        if (!disabled)
        {
            detail = "Служба диагностики работает, сбор телеметрии не ограничен.";
        }
        else if (serviceOff && policyOff)
        {
            detail = "Служба DiagTrack остановлена, телеметрия запрещена политикой.";
        }
        else if (serviceOff)
        {
            detail = "Служба DiagTrack остановлена и отключена.";
        }
        else
        {
            detail = "Сбор диагностических данных ограничен политикой.";
        }

        return new TweakState(disabled, true, detail);
    }

    private static async Task<TweakChangeResult> SetTelemetryAsync(bool disabled, CancellationToken cancellationToken)
    {
        const string service = "DiagTrack";
        var notes = new List<string>();

        if (disabled)
        {
            if (ServiceExists(service))
            {
                RememberServiceStart(service);
                WriteServiceStart(service, 4, delayedAutostart: null);
                await StopServiceAsync(service, cancellationToken).ConfigureAwait(false);
            }

            SetDword(RegistryHive.LocalMachine, PolicyDataCollection, "AllowTelemetry", 0);
            return new TweakChangeResult(
                true,
                true,
                "Телеметрия и диагностика отключены: служба DiagTrack остановлена и не запустится после перезагрузки, сбор данных ограничен политикой.");
        }

        RestoreServiceOrFallback(service, fallbackStart: 2, fallbackDelayed: null, notes, required: true);
        DeleteValue(RegistryHive.LocalMachine, PolicyDataCollection, "AllowTelemetry");

        var message = "Телеметрия и диагностика включены: служба DiagTrack и политика возвращены в исходное состояние.";
        if (notes.Count > 0)
        {
            message += " " + string.Join(" ", notes.Distinct(StringComparer.Ordinal));
        }

        return new TweakChangeResult(true, false, message);
    }

    // ============================ Реклама и рекомендации ============================

    private static TweakState QueryRecommendations()
    {
        var policyOff = ReadDword(RegistryHive.LocalMachine, PolicyCloudContent, "DisableWindowsConsumerFeatures") == 1;
        var suggestionsOff = ReadDword(RegistryHive.CurrentUser, UserContentDeliveryManager, "SubscribedContent-338388Enabled") == 0;
        var disabled = policyOff || suggestionsOff;

        return new TweakState(
            disabled,
            true,
            disabled
                ? "Рекламные карточки, советы и рекомендованные приложения отключены."
                : "Рекомендации и предложения Windows включены.");
    }

    private static TweakChangeResult SetRecommendations(bool disabled)
    {
        if (disabled)
        {
            SetDword(RegistryHive.LocalMachine, PolicyCloudContent, "DisableWindowsConsumerFeatures", 1);
            SetDword(RegistryHive.LocalMachine, PolicyCloudContent, "DisableConsumerAccountStateContent", 1);
            SetDword(RegistryHive.LocalMachine, PolicyCloudContent, "DisableSoftLanding", 1);
            foreach (var value in ContentManagerValues)
            {
                SetDword(RegistryHive.CurrentUser, UserContentDeliveryManager, value, 0);
            }

            return new TweakChangeResult(
                true,
                true,
                "Реклама и рекомендации Windows отключены: карточки, советы и предложенные приложения скрыты.");
        }

        DeleteValue(RegistryHive.LocalMachine, PolicyCloudContent, "DisableWindowsConsumerFeatures");
        DeleteValue(RegistryHive.LocalMachine, PolicyCloudContent, "DisableConsumerAccountStateContent");
        DeleteValue(RegistryHive.LocalMachine, PolicyCloudContent, "DisableSoftLanding");
        foreach (var value in ContentManagerValues)
        {
            DeleteValue(RegistryHive.CurrentUser, UserContentDeliveryManager, value);
        }

        return new TweakChangeResult(
            true,
            false,
            "Реклама и рекомендации Windows включены: стандартные предложения и советы возвращены.");
    }

    // ============================ Xbox Game DVR ============================

    private static TweakState QueryGameDvr()
    {
        var policyOff = ReadDword(RegistryHive.LocalMachine, PolicyGameDvr, "AllowGameDVR") == 0;
        var enabledValue = ReadDword(RegistryHive.CurrentUser, UserGameConfigStore, "GameDVR_Enabled");
        var disabled = policyOff || enabledValue == 0;

        return new TweakState(
            disabled,
            true,
            disabled
                ? "Фоновая запись игр (Game DVR) отключена. Панель Xbox Game Bar доступна."
                : "Фоновая запись игр (Game DVR) включена.");
    }

    private static TweakChangeResult SetGameDvr(bool disabled)
    {
        if (disabled)
        {
            SetDword(RegistryHive.LocalMachine, PolicyGameDvr, "AllowGameDVR", 0);
            SetDword(RegistryHive.CurrentUser, UserGameConfigStore, "GameDVR_Enabled", 0);
            SetDword(RegistryHive.CurrentUser, UserGameDvr, "AppCaptureEnabled", 0);

            return new TweakChangeResult(
                true,
                true,
                "Фоновая запись Xbox Game Bar отключена: Game DVR не расходует ресурсы в играх.");
        }

        DeleteValue(RegistryHive.LocalMachine, PolicyGameDvr, "AllowGameDVR");
        SetDword(RegistryHive.CurrentUser, UserGameConfigStore, "GameDVR_Enabled", 1);
        SetDword(RegistryHive.CurrentUser, UserGameDvr, "AppCaptureEnabled", 1);

        return new TweakChangeResult(
            true,
            false,
            "Фоновая запись Xbox Game Bar включена: Game DVR снова доступен в играх.");
    }

    // ============================ Веб-поиск Bing ============================

    private static TweakState QueryBingSearch()
    {
        var policyOff = ReadDword(RegistryHive.CurrentUser, UserExplorerPolicy, "DisableSearchBoxSuggestions") == 1;
        var bingOff = ReadDword(RegistryHive.CurrentUser, UserSearch, "BingSearchEnabled") == 0;
        var disabled = policyOff || bingOff;

        return new TweakState(
            disabled,
            true,
            disabled
                ? "Веб-поиск Bing отключён: «Пуск» ищет только локальные приложения, файлы и параметры."
                : "Веб-поиск Bing включён: в результатах «Пуск» появляются веб-подсказки.");
    }

    private static TweakChangeResult SetBingSearch(bool disabled)
    {
        if (disabled)
        {
            SetDword(RegistryHive.CurrentUser, UserExplorerPolicy, "DisableSearchBoxSuggestions", 1);
            SetDword(RegistryHive.CurrentUser, UserSearch, "BingSearchEnabled", 0);

            return new TweakChangeResult(
                true,
                true,
                "Веб-поиск Bing в меню «Пуск» отключён: остались только локальные результаты.");
        }

        DeleteValue(RegistryHive.CurrentUser, UserExplorerPolicy, "DisableSearchBoxSuggestions");
        SetDword(RegistryHive.CurrentUser, UserSearch, "BingSearchEnabled", 1);

        return new TweakChangeResult(
            true,
            false,
            "Веб-поиск Bing в меню «Пуск» включён: веб-подсказки снова появляются в результатах.");
    }

    // ============================ Службы Windows ============================

    private static bool ServiceExists(string serviceName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(ServicesPath + serviceName, writable: false);
            return key is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int? ReadServiceStart(string serviceName) =>
        ReadDword(RegistryHive.LocalMachine, ServicesPath + serviceName, "Start");

    private static void WriteServiceStart(string serviceName, int start, int? delayedAutostart)
    {
        var path = ServicesPath + serviceName;
        try
        {
            WriteKey(RegistryHive.LocalMachine, path, key => ApplyServiceStart(key, start, delayedAutostart));
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or SecurityException)
        {
            LogServiceWriteDiagnostic(
                $"service {serviceName} start={start}: direct failed ({ex.GetType().Name}: {ex.Message})");

            // 1. Штатная смена типа запуска через SCM (sc.exe config).
            if (TryConfigServiceStartViaSc(serviceName, start, delayedAutostart)
                && ServiceStartMatches(serviceName, start, delayedAutostart))
            {
                LogServiceWriteDiagnostic($"service {serviceName} start={start}: changed via sc.exe config");
                return;
            }

            // 2. Запись через одноразовую задачу планировщика от имени SYSTEM
            // (и повторный sc.exe config уже из-под SYSTEM).
            if (TryWriteServiceStartViaSystemTask(serviceName, start, delayedAutostart))
            {
                LogServiceWriteDiagnostic($"service {serviceName} start={start}: changed via SYSTEM task");
                return;
            }

            LogServiceWriteDiagnostic($"service {serviceName} start={start}: ALL fallbacks failed");
            throw new InvalidOperationException(
                "Windows отклонил изменение типа запуска службы "
                + serviceName
                + " даже с правами администратора и от имени SYSTEM. Возможно, служба защищена политикой организации или антивирусом. Подробности: data\\logs\\service-write-debug.log.",
                ex);
        }
    }

    private static void ApplyServiceStart(RegistryKey key, int start, int? delayedAutostart)
    {
        key.SetValue("Start", start, RegistryValueKind.DWord);
        if (delayedAutostart.HasValue)
        {
            key.SetValue("DelayedAutostart", delayedAutostart.Value, RegistryValueKind.DWord);
        }
        else
        {
            key.DeleteValue("DelayedAutostart", throwOnMissingValue: false);
        }
    }

    private static bool ServiceStartMatches(string serviceName, int start, int? delayedAutostart)
    {
        var currentStart = ReadServiceStart(serviceName);
        if (currentStart != start)
        {
            return false;
        }

        if (!delayedAutostart.HasValue)
        {
            return true;
        }

        return ReadDword(RegistryHive.LocalMachine, ServicesPath + serviceName, "DelayedAutostart") == delayedAutostart;
    }

    private static string StartArgForSc(int start, int? delayedAutostart) => start switch
    {
        0 => "boot",
        1 => "system",
        2 => delayedAutostart == 1 ? "delayed-auto" : "auto",
        3 => "demand",
        4 => "disabled",
        _ => string.Empty,
    };

    private static bool TryConfigServiceStartViaSc(string serviceName, int start, int? delayedAutostart)
    {
        var startArg = StartArgForSc(start, delayedAutostart);
        if (startArg.Length == 0)
        {
            return false;
        }

        try
        {
            var result = ProcessRunner
                .RunAsync("sc.exe", ["config", serviceName, "start=", startArg], 12)
                .GetAwaiter()
                .GetResult();
            return !result.TimedOut && result.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Останавливает службу. true — служба остановлена или уже не работает.</summary>
    private static async Task<bool> StopServiceAsync(
        string serviceName,
        CancellationToken cancellationToken,
        bool forceKill = false)
    {
        try
        {
            var info = await WinService.QueryAsync(serviceName, cancellationToken).ConfigureAwait(false);
            if (!info.Installed || !info.Running)
            {
                return true;
            }

            var stopResult = await ProcessRunner
                .RunAsync("sc.exe", ["stop", serviceName], 12, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (stopResult.TimedOut || stopResult.ExitCode != 0)
            {
                // SCM может отказать в остановке защищённой службы (например, WinDefend)
                // или служба уже остановлена — не ждём таймаут впустую.
                info = await WinService.QueryAsync(serviceName, cancellationToken).ConfigureAwait(false);
                if (!info.Installed || info.State == "STOPPED")
                {
                    return true;
                }

                if (!forceKill)
                {
                    return false;
                }
            }
            else
            {
                info = await WinService
                    .WaitStateAsync(serviceName, ["STOPPED"], forceKill ? 3 : 6, cancellationToken)
                    .ConfigureAwait(false);
                if (!info.Installed || info.State == "STOPPED")
                {
                    return true;
                }

                if (!forceKill)
                {
                    return false;
                }
            }

            // Запасной путь только для служб, которым SCM запрещает штатную остановку
            // (например, WaaSMedicSvc). Никогда не убиваем общие svchost-службы.
            var processId = await TryGetServiceProcessIdAsync(serviceName, cancellationToken).ConfigureAwait(false);
            if (processId <= 0)
            {
                return false;
            }

            await ProcessRunner
                .RunAsync("taskkill.exe", ["/F", "/PID", processId.ToString(CultureInfo.InvariantCulture)], 10, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            info = await WinService
                .WaitStateAsync(serviceName, ["STOPPED"], 4, cancellationToken)
                .ConfigureAwait(false);
            return !info.Installed || info.State == "STOPPED";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Останавливать службу не критично, если тип запуска уже изменён:
            // после перезагрузки она не стартует.
            return false;
        }
    }

    private static async Task<int> TryGetServiceProcessIdAsync(string serviceName, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner
                .RunAsync("sc.exe", ["queryex", serviceName], 8, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var match = Regex.Match(result.StdOut, @"PID\s*:\s*(\d+)", RegexOptions.IgnoreCase);
            return match.Success
                   && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                ? pid
                : 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Запускает службу и ждёт перехода в RUNNING. true — служба работает.</summary>
    private static async Task<bool> StartServiceAsync(string serviceName, CancellationToken cancellationToken)
    {
        try
        {
            var info = await WinService.QueryAsync(serviceName, cancellationToken).ConfigureAwait(false);
            if (!info.Installed)
            {
                return false;
            }

            if (info.State == "RUNNING")
            {
                return true;
            }

            await ProcessRunner
                .RunAsync("sc.exe", ["start", serviceName], 18, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            info = await WinService
                .WaitStateAsync(serviceName, ["RUNNING"], 10, cancellationToken)
                .ConfigureAwait(false);
            return info.State == "RUNNING";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RestoreServiceOrFallback(
        string serviceName,
        int fallbackStart,
        int? fallbackDelayed,
        List<string> notes,
        bool required)
    {
        if (!ServiceExists(serviceName))
        {
            TakeServiceStartSnapshot(serviceName);
            return;
        }

        try
        {
            var snapshot = TakeServiceStartSnapshot(serviceName);
            var currentStart = ReadServiceStart(serviceName);
            if (snapshot is null && currentStart != 4)
            {
                // Служба уже в обычном режиме, трогать её не нужно.
                return;
            }

            var start = snapshot?.Start ?? fallbackStart;
            if (start == 4)
            {
                start = fallbackStart;
            }

            var delayed = snapshot is not null ? snapshot.Value.DelayedAutostart : fallbackDelayed;
            WriteServiceStart(serviceName, start, delayed);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or SecurityException)
        {
            if (required)
            {
                throw;
            }

            notes.Add($"Служба {serviceName} защищена системой и не изменена.");
        }
    }

    // ============================ Задачи планировщика ============================

    /// <summary>
    /// Снимает с расписания задачи, которые могут заново запустить или включить службы
    /// (Windows Update Orchestrator, WaaSMedic, InstallService, задачи Windows Defender).
    /// Список успешно отключённых задач сохраняется, чтобы при включении переключателя
    /// вернуть только их и не трогать задачи, которые пользователь отключил сам.
    /// </summary>
    private static async Task DisableTasksForTweakAsync(
        string tweakKey,
        string taskPathPattern,
        CancellationToken cancellationToken)
    {
        var script =
            "$ErrorActionPreference='SilentlyContinue'; [Console]::OutputEncoding=[System.Text.Encoding]::UTF8; "
            + "$done=New-Object System.Collections.Generic.List[string]; "
            + "foreach($t in @(Get-ScheduledTask)){ "
            + "if($t.TaskPath -match '" + taskPathPattern + "' -and $t.State -ne 'Disabled'){ "
            + "try { Disable-ScheduledTask -TaskPath $t.TaskPath -TaskName $t.TaskName -ErrorAction Stop | Out-Null; "
            + "$done.Add([string]($t.TaskPath + $t.TaskName)) } catch { } } }; "
            + "ConvertTo-Json -InputObject @($done) -Compress";

        try
        {
            var result = await ProcessRunner.RunAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
                35,
                cancellationToken: cancellationToken,
                encoding: Encoding.UTF8).ConfigureAwait(false);
            if (result.TimedOut || result.ExitCode != 0)
            {
                return;
            }

            var disabled = ParseJsonStringList(result.StdOut);
            if (disabled.Count > 0)
            {
                AddDisabledTasks(tweakKey, disabled);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Задачи планировщика — дополнительная защита от самовключения служб;
            // тип запуска Start=4 уже выставлен, поэтому ошибку не прерываем.
        }
    }

    private static async Task EnableTasksForTweakAsync(string tweakKey, CancellationToken cancellationToken)
    {
        var tasks = TakeDisabledTasks(tweakKey);
        if (tasks.Count == 0)
        {
            return;
        }

        var list = string.Join(",", tasks.Select(EscapePowerShellSingleQuoted));
        var script =
            "$ErrorActionPreference='SilentlyContinue'; foreach($task in @(" + list + ")){ "
            + "$i=$task.LastIndexOf('\\'); if($i -ge 0){ try { "
            + "Enable-ScheduledTask -TaskPath $task.Substring(0,$i+1) -TaskName $task.Substring($i+1) -ErrorAction Stop | Out-Null "
            + "} catch { } } }";
        try
        {
            await ProcessRunner.RunAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
                45,
                cancellationToken: cancellationToken,
                encoding: Encoding.UTF8).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Если задача уже удалена Windows или недоступна, остальные всё равно включаем.
        }
    }

    private static string EscapePowerShellSingleQuoted(string value) =>
        "'" + value.Replace("'", "''") + "'";

    private static List<string> ParseJsonStringList(string text)
    {
        var result = new List<string>();
        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start < 0 || end <= start)
        {
            return result;
        }

        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    var value = element.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        result.Add(value);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Некорректный вывод PowerShell не должен ломать переключатель.
        }

        return result;
    }

    private static string TaskStoreFile => Path.Combine(AppPaths.DataDir, "disabled-tasks.txt");

    private static Dictionary<string, List<string>> LoadDisabledTasksCore()
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(TaskStoreFile))
            {
                return result;
            }

            foreach (var rawLine in File.ReadAllLines(TaskStoreFile, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var separator = line.IndexOf('|');
                if (separator <= 0 || separator >= line.Length - 1)
                {
                    continue;
                }

                var key = line[..separator].Trim();
                var task = line[(separator + 1)..].Trim();
                if (key.Length == 0 || task.Length == 0)
                {
                    continue;
                }

                if (!result.TryGetValue(key, out var tasks))
                {
                    tasks = new List<string>();
                    result[key] = tasks;
                }

                if (!tasks.Contains(task, StringComparer.OrdinalIgnoreCase))
                {
                    tasks.Add(task);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Повреждённый файл не должен мешать переключателям.
        }

        return result;
    }

    private static void SaveDisabledTasksCore(Dictionary<string, List<string>> data)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var builder = new StringBuilder();
            builder.AppendLine("# ZOC: задачи планировщика, отключённые вместе со службами (параметр|путь задачи)");
            foreach (var pair in data.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var task in pair.Value.OrderBy(task => task, StringComparer.OrdinalIgnoreCase))
                {
                    builder.Append(pair.Key).Append('|').Append(task).AppendLine();
                }
            }

            File.WriteAllText(TaskStoreFile, builder.ToString(), Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Без файла задач при включении просто не будут возвращены задачи планировщика.
        }
    }

    private static void AddDisabledTasks(string tweakKey, IEnumerable<string> tasks)
    {
        lock (TaskStoreGate)
        {
            var data = LoadDisabledTasksCore();
            if (!data.TryGetValue(tweakKey, out var existing))
            {
                existing = new List<string>();
                data[tweakKey] = existing;
            }

            var changed = false;
            foreach (var task in tasks)
            {
                if (!string.IsNullOrWhiteSpace(task)
                    && !existing.Contains(task, StringComparer.OrdinalIgnoreCase))
                {
                    existing.Add(task);
                    changed = true;
                }
            }

            if (changed)
            {
                SaveDisabledTasksCore(data);
            }
        }
    }

    private static List<string> TakeDisabledTasks(string tweakKey)
    {
        lock (TaskStoreGate)
        {
            var data = LoadDisabledTasksCore();
            if (!data.TryGetValue(tweakKey, out var tasks))
            {
                return new List<string>();
            }

            data.Remove(tweakKey);
            SaveDisabledTasksCore(data);
            return tasks;
        }
    }

    // ============================ Снимки исходного типа запуска ============================

    private static string SnapshotFile => Path.Combine(AppPaths.DataDir, "service-start-backup.txt");

    private static Dictionary<string, ServiceStartSnapshot> LoadSnapshotsCore()
    {
        var result = new Dictionary<string, ServiceStartSnapshot>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(SnapshotFile))
            {
                return result;
            }

            foreach (var rawLine in File.ReadAllLines(SnapshotFile, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var equals = line.IndexOf('=');
                if (equals <= 0)
                {
                    continue;
                }

                var name = line[..equals].Trim();
                var parts = line[(equals + 1)..].Split(';');
                if (name.Length == 0
                    || parts.Length < 1
                    || !int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                {
                    continue;
                }

                int? delayed = null;
                if (parts.Length > 1
                    && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var delayedValue))
                {
                    delayed = delayedValue;
                }

                result[name] = new ServiceStartSnapshot(start, delayed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Повреждённый или недоступный файл снимков не мешает работе переключателей.
        }

        return result;
    }

    private static void SaveSnapshotsCore(Dictionary<string, ServiceStartSnapshot> snapshots)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var builder = new StringBuilder();
            builder.AppendLine("# ZOC: исходный тип запуска служб (Start;DelayedAutostart)");
            foreach (var pair in snapshots.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append(pair.Key)
                    .Append('=')
                    .Append(pair.Value.Start.ToString(CultureInfo.InvariantCulture))
                    .Append(';')
                    .Append(pair.Value.DelayedAutostart?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
                    .AppendLine();
            }

            File.WriteAllText(SnapshotFile, builder.ToString(), Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Без файла снимков включение использует стандартные значения Windows.
        }
    }

    private static void RememberServiceStart(string serviceName)
    {
        lock (SnapshotGate)
        {
            var snapshots = LoadSnapshotsCore();
            if (snapshots.ContainsKey(serviceName))
            {
                return;
            }

            var start = ReadServiceStart(serviceName);
            if (start is null or 4)
            {
                return;
            }

            var delayed = ReadDword(RegistryHive.LocalMachine, ServicesPath + serviceName, "DelayedAutostart");
            snapshots[serviceName] = new ServiceStartSnapshot(start.Value, delayed);
            SaveSnapshotsCore(snapshots);
        }
    }

    private static ServiceStartSnapshot? TakeServiceStartSnapshot(string serviceName)
    {
        lock (SnapshotGate)
        {
            var snapshots = LoadSnapshotsCore();
            if (!snapshots.TryGetValue(serviceName, out var snapshot))
            {
                return null;
            }

            snapshots.Remove(serviceName);
            SaveSnapshotsCore(snapshots);
            return snapshot;
        }
    }

    // ============================ Реестр ============================

    private static int? ReadDword(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            var value = key?.GetValue(valueName);
            return value switch
            {
                int intValue => intValue,
                long longValue => unchecked((int)longValue),
                string stringValue when int.TryParse(stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ReadString(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void SetDword(RegistryHive hive, string subKey, string valueName, int value)
    {
        WriteKey(hive, subKey, key => key.SetValue(valueName, value, RegistryValueKind.DWord));
    }

    private static void DeleteValue(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException(
                "Нет доступа к реестру. Запустите ZOC от имени администратора.",
                ex);
        }
    }

    private static void WriteKey(RegistryHive hive, string subKey, Action<RegistryKey> write)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(subKey, writable: true)
                            ?? throw new InvalidOperationException("Не удалось открыть раздел реестра: " + subKey);
            write(key);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException(
                "Нет доступа к реестру. Запустите ZOC от имени администратора.",
                ex);
        }
    }

    // ============================ Привилегии, диагностика и P/Invoke ============================

    private static void LogServiceWriteDiagnostic(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            File.AppendAllText(
                Path.Combine(AppPaths.LogsDir, "service-write-debug.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine,
                Utf8NoBom);
        }
        catch (Exception)
        {
            // Диагностический журнал не должен влиять на работу переключателя.
        }
    }

    private static string ShortenForLog(string text)
    {
        var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= 400 ? singleLine : singleLine[..400];
    }

}
