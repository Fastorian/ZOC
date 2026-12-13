using System;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Zoc.Core;

/// <summary>Автозапуск через HKCU\Software\Microsoft\Windows\CurrentVersion\Run.</summary>
public static class AutostartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ZapretControl";
    private const string MinimizedFlag = "--minimized";

    public static string LaunchCommand(bool minimized = true)
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppPaths.AppDir, "ZOC.exe");
        var command = $"\"{exe}\"";
        if (minimized)
        {
            command += " " + MinimizedFlag;
        }

        return command;
    }

    public static string GetValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return (key?.GetValue(ValueName) as string ?? string.Empty).Trim();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public static bool IsEnabled => GetValue().Length > 0;

    public static bool IsMinimized => GetValue().Contains(MinimizedFlag, StringComparison.OrdinalIgnoreCase);

    /// <summary>Обновляет старую запись автозапуска (Python/ZapretControl/другой путь) на текущий exe.</summary>
    public static bool MigrateToCurrentExe()
    {
        var value = GetValue();
        var exe = Environment.ProcessPath;
        if (value.Length == 0 || string.IsNullOrEmpty(exe))
        {
            return false;
        }

        if (value.Contains($"\"{exe}\"", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!value.Contains("ZOC", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("ZapretControl", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("main.py", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("python", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            Set(true, value.Contains(MinimizedFlag, StringComparison.OrdinalIgnoreCase));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string Set(bool enabled, bool minimized = true)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                            ?? throw new IOException("Не удалось открыть раздел автозапуска");

            if (enabled)
            {
                key.SetValue(ValueName, LaunchCommand(minimized), RegistryValueKind.String);
                return "Автозапуск вместе с Windows включён";
            }

            try
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            catch (Exception)
            {
                // Значения уже нет.
            }

            return "Автозапуск вместе с Windows выключен";
        }
        catch (Exception ex)
        {
            throw new IOException(
                enabled
                    ? "Не удалось включить автозапуск: " + ex.Message
                    : "Не удалось выключить автозапуск: " + ex.Message);
        }
    }
}
