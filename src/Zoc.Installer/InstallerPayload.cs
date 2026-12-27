using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Zoc.Installer;

/// <summary>
/// Доступ к встроенному классическому установщику Inno Setup.
/// </summary>
internal static class InstallerPayload
{
    public const string ResourceName = "ZOC-Setup-inner.exe";

    public static bool IsAvailable =>
        typeof(InstallerPayload).Assembly.GetManifestResourceInfo(ResourceName) is not null;

    public static string ExtractToTemp(out string tempDirectory)
    {
        using var stream = typeof(InstallerPayload).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                "Встроенный установщик не найден. Соберите установщик через build-installer.ps1.");

        tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "ZOC-Setup",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var path = Path.Combine(tempDirectory, "ZOC-Setup-inner.exe");
            using (var output = new FileStream(
                       path,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       1 << 20,
                       FileOptions.SequentialScan))
            {
                stream.CopyTo(output);
            }

            return path;
        }
        catch (Exception)
        {
            TryDeleteDirectory(tempDirectory);
            throw;
        }
    }

    public static void TryDeleteDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(150);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(150);
            }
        }
    }

    /// <summary>Корректно заключает аргумент командной строки в кавычки.</summary>
    public static string Quote(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }

        var trailingBackslashes = 0;
        for (var i = value.Length - 1; i >= 0 && value[i] == '\\'; i--)
        {
            trailingBackslashes++;
        }

        var builder = new StringBuilder(value.Length + 8);
        builder.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
            }
            else
            {
                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                }

                builder.Append(ch);
            }

            backslashes = 0;
        }

        if (backslashes > 0)
        {
            builder.Append('\\', backslashes * (trailingBackslashes > 0 ? 2 : 1));
        }

        builder.Append('"');
        return builder.ToString();
    }

    public static string QuoteIfNeeded(string argument)
    {
        foreach (var ch in argument)
        {
            if (char.IsWhiteSpace(ch) || ch == '"')
            {
                return Quote(argument);
            }
        }

        return argument;
    }
}
