using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Собирает один текстовый файл с диагностикой для отправки разработчику.
/// Секреты вырезаются до записи.
/// </summary>
public static class DiagnosticsService
{
    public static async Task<string> CollectAsync(
        AppSettings settings,
        Journal journal,
        CancellationToken cancellationToken = default)
    {
        var builder = new StringBuilder();
        void Section(string title) =>
            builder.AppendLine().AppendLine("=== " + title + " ===");

        builder.AppendLine("ZOC diagnostics")
            .AppendLine("Создано: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

        Section("Система");
        builder.AppendLine("ZOC: " + GetZocVersion());
        builder.AppendLine("Windows: " + Environment.OSVersion.VersionString);
        builder.AppendLine("64-bit: " + Environment.Is64BitOperatingSystem);
        builder.AppendLine("Права администратора: " + WindowsNative.IsAdmin());
        builder.AppendLine("Пользователь: " + Environment.UserDomainName + "\\" + Environment.UserName);

        Section("zapret");
        try
        {
            builder.AppendLine("Папка: " + (settings.ZapretDir.Length > 0 ? settings.ZapretDir : "(не выбрана)"));
            if (!string.IsNullOrWhiteSpace(settings.ZapretDir))
            {
                var zapret = new ZapretService(settings.ZapretDir);
                var status = await zapret.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                builder.AppendLine("Версия: " + status.Version);
                builder.AppendLine("Стратегия: " + (status.InstalledStrategy ?? "(нет)"));
                builder.AppendLine("Служба: " + status.Service.StateRu);
                builder.AppendLine("Автозапуск: " + status.Autostart);
                builder.AppendLine("Game Filter: " + status.GameFilter.ModeRu);
                builder.AppendLine("IPSet: " + status.IpsetMode + " (" + status.IpsetCount + ")");
                builder.AppendLine("winws PID: " + string.Join(", ", status.WinwsPids));
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("Ошибка: " + ex.Message);
        }

        Section("Службы");
        foreach (var name in new[] { "zapret", "WinDivert", "WinDivert14", "CloudflareWARP", "ZapretControl" })
        {
            try
            {
                var service = await WinService.QueryAsync(name, cancellationToken).ConfigureAwait(false);
                builder.AppendLine(
                    $"{name}: установлена={service.Installed}, состояние={service.StateRu}");
            }
            catch (Exception ex)
            {
                builder.AppendLine($"{name}: ошибка {ex.Message}");
            }
        }

        Section("WARP");
        try
        {
            var warp = await WarpService.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            builder.AppendLine("Установлен: " + warp.Installed);
            builder.AppendLine("Подключён: " + (warp.Connected?.ToString() ?? "неизвестно"));
            builder.AppendLine("Состояние: " + warp.State);
            builder.AppendLine("Режим: " + warp.ModeCli + " (" + warp.ModeLabel + ")");
            builder.AppendLine("Протокол: " + warp.Protocol);
        }
        catch (Exception ex)
        {
            builder.AppendLine("Ошибка: " + ex.Message);
        }

        Section("DNS");
        try
        {
            var dns = await DnsService.CurrentAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (alias, servers) in dns)
            {
                builder.AppendLine($"{alias}: {string.Join(", ", servers)}");
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("Ошибка: " + ex.Message);
        }

        Section("IPv6");
        try
        {
            var adapter = await NetService.ActiveAdapterAsync(cancellationToken).ConfigureAwait(false);
            builder.AppendLine("Адаптер: " + (adapter.Length > 0 ? adapter : "(не найден)"));
            if (adapter.Length > 0)
            {
                builder.AppendLine("IPv6 включён: " +
                                   await NetService.Ipv6EnabledAsync(adapter, cancellationToken)
                                       .ConfigureAwait(false));
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("Ошибка: " + ex.Message);
        }

        Section("sc query zapret");
        await AppendCommandAsync(builder, "sc.exe", ["query", "zapret"], cancellationToken)
            .ConfigureAwait(false);

        Section("netsh interface tcp show global");
        await AppendCommandAsync(builder, "netsh.exe",
                ["interface", "tcp", "show", "global"], cancellationToken)
            .ConfigureAwait(false);

        Section("ipconfig /all");
        await AppendCommandAsync(builder, "ipconfig.exe", ["/all"], cancellationToken)
            .ConfigureAwait(false);

        Section("Журнал (последние 500 строк)");
        foreach (var entry in journal.Entries.TakeLast(500))
        {
            builder.Append('[').Append(entry.TimeText).Append("] ")
                .Append(SecretRedactor.Redact(entry.Message)).AppendLine();
        }

        Section("settings.json (секреты вырезаны)");
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var settingsText = await File.ReadAllTextAsync(AppPaths.SettingsFile, cancellationToken)
                    .ConfigureAwait(false);
                settingsText = SecretRedactor.Redact(settingsText);
                const int maxSettingsChars = 512_000;
                if (settingsText.Length > maxSettingsChars)
                {
                    builder.AppendLine(settingsText[..maxSettingsChars]);
                    builder.AppendLine(
                        $"... (настройки обрезаны: {settingsText.Length} символов, показаны первые {maxSettingsChars})");
                }
                else
                {
                    builder.AppendLine(settingsText);
                }
            }
            else
            {
                builder.AppendLine("Файл настроек не найден.");
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("Ошибка чтения настроек: " + ex.Message);
        }

        var dir = Path.Combine(AppPaths.DataDir, "diagnostics");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(
            dir,
            "diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
        await File.WriteAllTextAsync(path, builder.ToString(), new UTF8Encoding(true), cancellationToken)
            .ConfigureAwait(false);
        return path;
    }

    private static async Task AppendCommandAsync(
        StringBuilder builder,
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                    fileName,
                    arguments,
                    25,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.StdOut))
            {
                builder.AppendLine(result.StdOut.Trim());
            }

            if (result.ExitCode != 0)
            {
                builder.AppendLine("(код выхода: " + result.ExitCode + ")");
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("Ошибка: " + ex.Message);
        }
    }

    private static string GetZocVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                var version = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(version.FileVersion))
                {
                    return version.FileVersion;
                }

                if (!string.IsNullOrWhiteSpace(version.ProductVersion))
                {
                    return version.ProductVersion;
                }
            }
        }
        catch (Exception)
        {
            // Версия не критична для отчёта.
        }

        return typeof(DiagnosticsService).Assembly.GetName().Version?.ToString() ?? "неизвестно";
    }
}
