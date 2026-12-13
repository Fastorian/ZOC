using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Zoc.App.Services;

/// <summary>Дополнительные сведения о процессе для окна «Подробная информация».</summary>
public static class ProcessDetailsService
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;
    private const uint TokenQuery = 0x0008;
    private const int TokenUser = 1;
    private const int ErrorInsufficientBuffer = 122;

    public static string GetOwner(int pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token))
            {
                return string.Empty;
            }

            try
            {
                GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out var size);
                if (size == 0 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                {
                    return string.Empty;
                }

                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (!GetTokenInformation(token, TokenUser, buffer, size, out _))
                    {
                        return string.Empty;
                    }

                    var sid = Marshal.ReadIntPtr(buffer);
                    var name = new StringBuilder(256);
                    var domain = new StringBuilder(256);
                    uint nameLength = 256;
                    uint domainLength = 256;
                    if (!LookupAccountSid(
                            null,
                            sid,
                            name,
                            ref nameLength,
                            domain,
                            ref domainLength,
                            out _))
                    {
                        return string.Empty;
                    }

                    var account = name.ToString();
                    var domainName = domain.ToString();
                    return domainName.Length > 0 ? $"{domainName}\\{account}" : account;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch (Exception)
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>
    /// Командная строка процесса. Читается из PEB; для 32-битных процессов
    /// возвращается null — там другая структура.
    /// </summary>
    public static string? GetCommandLine(int pid)
    {
        var process = OpenProcess(
            ProcessQueryLimitedInformation | ProcessVmRead,
            false,
            pid);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (IsWow64Process(process, out var wow64) && wow64)
            {
                return null;
            }

            var info = new ProcessBasicInformation();
            var status = NtQueryInformationProcess(
                process,
                0,
                ref info,
                Marshal.SizeOf<ProcessBasicInformation>(),
                out _);
            if (status != 0 || info.PebBaseAddress == IntPtr.Zero)
            {
                return null;
            }

            // x64: PEB.ProcessParameters @ 0x20,
            // RTL_USER_PROCESS_PARAMETERS.CommandLine @ 0x70.
            if (!ReadPointer(process, info.PebBaseAddress + 0x20, out var parameters)
                || parameters == IntPtr.Zero)
            {
                return null;
            }

            var commandLineAddress = parameters + 0x70;
            if (!ReadUInt16(process, commandLineAddress, out var length)
                || length == 0
                || length > 32_766)
            {
                return null;
            }

            if (!ReadPointer(process, commandLineAddress + 8, out var buffer)
                || buffer == IntPtr.Zero)
            {
                return null;
            }

            var bytes = new byte[length];
            if (!ReadProcessMemory(process, buffer, bytes, (IntPtr)bytes.Length, out var read)
                || read.ToInt64() < bytes.Length)
            {
                return null;
            }

            return Encoding.Unicode.GetString(bytes);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} Б";
        }

        if (bytes < 1024d * 1024)
        {
            return $"{bytes / 1024d:F1} КБ";
        }

        if (bytes < 1024d * 1024 * 1024)
        {
            return $"{bytes / (1024d * 1024):F1} МБ";
        }

        return $"{bytes / (1024d * 1024 * 1024):F2} ГБ";
    }

    public static string FormatCpuTime(TimeSpan time)
    {
        if (time.TotalHours >= 1)
        {
            return $"{(int)time.TotalHours} ч {time.Minutes} мин {time.Seconds} с";
        }

        return time.TotalMinutes >= 1
            ? $"{(int)time.TotalMinutes} мин {time.Seconds} с"
            : $"{time.TotalSeconds:F1} с";
    }

    private static bool ReadPointer(IntPtr process, IntPtr address, out IntPtr value)
    {
        var buffer = new byte[IntPtr.Size];
        if (!ReadProcessMemory(process, address, buffer, (IntPtr)buffer.Length, out var read)
            || read.ToInt64() < buffer.Length)
        {
            value = IntPtr.Zero;
            return false;
        }

        value = IntPtr.Size == 8
            ? (IntPtr)BitConverter.ToInt64(buffer, 0)
            : (IntPtr)BitConverter.ToInt32(buffer, 0);
        return true;
    }

    private static bool ReadUInt16(IntPtr process, IntPtr address, out ushort value)
    {
        var buffer = new byte[2];
        if (!ReadProcessMemory(process, address, buffer, (IntPtr)buffer.Length, out var read)
            || read.ToInt64() < buffer.Length)
        {
            value = 0;
            return false;
        }

        value = BitConverter.ToUInt16(buffer, 0);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr process,
        IntPtr baseAddress,
        byte[] buffer,
        IntPtr size,
        out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr process, out bool wow64);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr process,
        int informationClass,
        ref ProcessBasicInformation information,
        int informationLength,
        out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr token,
        int informationClass,
        IntPtr information,
        uint informationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupAccountSid(
        string? systemName,
        IntPtr sid,
        StringBuilder name,
        ref uint nameLength,
        StringBuilder domain,
        ref uint domainLength,
        out int sidType);
}
