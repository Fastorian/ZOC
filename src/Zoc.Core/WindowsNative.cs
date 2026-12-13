using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace Zoc.Core;

/// <summary>Одна копия на пользователя, права администратора, фокус уже открытого окна.</summary>
public static class WindowsNative
{
    public const string WindowTitle = "ZOC";
    private static readonly string MutexName =
        Environment.GetEnvironmentVariable("ZOC_INSTANCE_NAME") is { Length: > 0 } custom
            ? custom
            : @"Local\ZOC.CSharp.SingleInstance";

    private static Mutex? _mutex;

    public static bool IsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Пытается перезапустить программу с UAC. true — запущен новый процесс.</summary>
    public static bool TryElevate(string[] args)
    {
        if (IsAdmin())
        {
            return false;
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppPaths.AppDir,
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            psi.ArgumentList.Add("--elevated-attempt");

            Process.Start(psi);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Запускает программу с повышением прав. false — пользователь отменил UAC.</summary>
    public static bool TryRunElevated(string fileName, IEnumerable<string>? args = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppPaths.AppDir,
            };

            if (args is not null)
            {
                foreach (var arg in args)
                {
                    psi.ArgumentList.Add(arg);
                }
            }

            Process.Start(psi);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Захватывает единственный экземпляр. false — программа уже запущена.</summary>
    public static bool AcquireSingleInstance()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            if (!createdNew)
            {
                _mutex.Dispose();
                _mutex = null;
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            return true;
        }
    }

    public static void ReleaseSingleInstance()
    {
        try
        {
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch (Exception)
        {
            // Мьютекс уже освобождён.
        }
        finally
        {
            _mutex = null;
        }
    }

    public static bool IsAnotherInstanceRunning()
    {
        try
        {
            using var mutex = new Mutex(initiallyOwned: false, MutexName, out var createdNew);
            return !createdNew;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void FocusExistingWindow()
    {
        try
        {
            var handle = FindWindowW(null, WindowTitle);
            if (handle == IntPtr.Zero)
            {
                return;
            }

            ShowWindow(handle, 9); // SW_RESTORE
            SetForegroundWindow(handle);
        }
        catch (Exception)
        {
            // Окно могло закрыться.
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(
        IntPtr hWnd,
        uint message,
        uint action,
        IntPtr changeFilterStruct);

    /// <summary>
    /// Разрешает перетаскивание файлов из проводника в окно программы,
    /// запущенной с правами администратора (обход UIPI).
    /// </summary>
    public static void AllowFileDrop(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        const uint msgfltAllow = 1;
        foreach (var message in new uint[] { 0x0233, 0x004A, 0x0049 })
        {
            ChangeWindowMessageFilterEx(hWnd, message, msgfltAllow, IntPtr.Zero);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
