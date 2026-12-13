using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Zoc.Core;

/// <summary>Хранит токен VK в настройках в защищённом виде (DPAPI, текущий пользователь Windows).</summary>
public static class VkTokenStore
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var input = new DataBlob
            {
                Size = bytes.Length,
                Data = Marshal.AllocHGlobal(bytes.Length),
            };

            try
            {
                Marshal.Copy(bytes, 0, input.Data, bytes.Length);
                if (!CryptProtectData(ref input, "ZOC VK token", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                {
                    return string.Empty;
                }

                try
                {
                    var protectedBytes = new byte[output.Size];
                    Marshal.Copy(output.Data, protectedBytes, 0, output.Size);
                    return Convert.ToBase64String(protectedBytes);
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public static string Unprotect(string protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return string.Empty;
        }

        try
        {
            var bytes = Convert.FromBase64String(protectedValue);
            var input = new DataBlob
            {
                Size = bytes.Length,
                Data = Marshal.AllocHGlobal(bytes.Length),
            };

            try
            {
                Marshal.Copy(bytes, 0, input.Data, bytes.Length);
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output))
                {
                    return string.Empty;
                }

                try
                {
                    var plain = new byte[output.Size];
                    Marshal.Copy(output.Data, plain, 0, output.Size);
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}
