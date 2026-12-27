using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.App.Services;

public sealed record AppUpdateInfo(
    Version Version,
    string Tag,
    string AssetName,
    string AssetUrl,
    string? ChecksumsUrl,
    long Size);

public static class AppUpdateService
{
    private const string Repository = "Fastorian/ZOC";
    private const string DownloadPrefix =
        "https://github.com/Fastorian/ZOC/releases/download/";
    private const string LegacyDownloadPrefix =
        "https://github.com/simplygaineager-ui/ZOC/releases/download/";

    public const string ReleasesPageUrl =
        "https://github.com/Fastorian/ZOC/releases";

    public static Version CurrentVersion =>
        Normalize(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0));

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    public static bool IsInstalled
    {
        get
        {
            try
            {
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")))
                {
                    return true;
                }

                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe))
                {
                    return false;
                }

                foreach (var folder in new[]
                         {
                             Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                             Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         })
                {
                    if (!string.IsNullOrEmpty(folder)
                        && exe.StartsWith(
                            folder + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // Считаем портативной версией.
            }

            return false;
        }
    }

    public static async Task<AppUpdateInfo?> CheckAsync(
        bool installed,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(20));
        using var response = await client
            .GetAsync(
                $"https://api.github.com/repos/{Repository}/releases/latest",
                cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException("В репозитории пока нет релизов.");
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException(
                "GitHub временно ограничил проверку обновлений. Повторите позже.");
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var document = await JsonDocument
            .ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = document.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagElement)
            ? tagElement.GetString()
            : null;
        var version = ParseVersion(tag);
        if (version is null || version <= CurrentVersion)
        {
            return null;
        }

        string? portableName = null;
        string? portableUrl = null;
        long portableSize = 0;
        string? setupName = null;
        string? setupUrl = null;
        long setupSize = 0;
        string? checksumsUrl = null;
        if (root.TryGetProperty("assets", out var assets)
            && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString()
                    : null;
                var url = asset.TryGetProperty("browser_download_url", out var urlElement)
                    ? urlElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name)
                    || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                if (name.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
                    && IsAllowedAssetUrl(url))
                {
                    checksumsUrl = url;
                    continue;
                }

                if (!IsAllowedAssetUrl(url)
                    || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var size = asset.TryGetProperty("size", out var sizeElement)
                           && sizeElement.TryGetInt64(out var parsedSize)
                    ? parsedSize
                    : 0;
                var isSetupAsset = name.Contains("setup", StringComparison.OrdinalIgnoreCase);
                if (isSetupAsset)
                {
                    // Предпочитаем полный self-contained установщик, если в релизе есть оба варианта.
                    if (setupName is null
                        || string.Equals(name, "ZOC-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        setupName = name;
                        setupUrl = url;
                        setupSize = size;
                    }
                }
                else if (string.Equals(name, "ZOC.exe", StringComparison.OrdinalIgnoreCase)
                         || name.StartsWith("ZOC-", StringComparison.OrdinalIgnoreCase))
                {
                    if (portableName is null
                        || string.Equals(name, "ZOC.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        portableName = name;
                        portableUrl = url;
                        portableSize = size;
                    }
                }
            }
        }

        // Установленной версии нужен установщик; если его нет — допускаем замену ZOC.exe.
        // Портативной версии нужен ZOC.exe; если его нет — можно поставить установщик.
        var assetName = installed
            ? setupName ?? portableName
            : portableName ?? setupName;
        var assetUrl = installed
            ? setupUrl ?? portableUrl
            : portableUrl ?? setupUrl;
        var assetSize = installed
            ? (setupName is not null ? setupSize : portableSize)
            : (portableName is not null ? portableSize : setupSize);
        if (assetName is null || assetUrl is null)
        {
            throw new InvalidOperationException(
                "В последнем релизе не найден файл обновления (ZOC-Setup.exe или ZOC.exe).");
        }

        return new AppUpdateInfo(
            version,
            tag ?? version.ToString(),
            assetName,
            assetUrl,
            checksumsUrl,
            assetSize);
    }

    public static async Task<string> DownloadAsync(
        AppUpdateInfo info,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedAssetUrl(info.AssetUrl))
        {
            throw new InvalidOperationException("Обновление отклонено: недопустимый адрес загрузки.");
        }

        if (string.IsNullOrWhiteSpace(info.AssetName)
            || info.AssetName != Path.GetFileName(info.AssetName)
            || info.AssetName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidOperationException("Обновление отклонено: недопустимое имя файла.");
        }

        if (!string.IsNullOrWhiteSpace(info.ChecksumsUrl)
            && !IsAllowedAssetUrl(info.ChecksumsUrl))
        {
            throw new InvalidOperationException(
                "Обновление отклонено: недопустимый адрес файла контрольных сумм.");
        }

        var directory = Path.Combine(
            Path.GetTempPath(),
            "ZOC-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, info.AssetName);
        using var client = CreateClient(TimeSpan.FromMinutes(30));
        using var response = await client
            .GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? info.Size;
        await using var source = await response.Content
            .ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var target = new FileStream(
            destination,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);
        var buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            if (total > 0)
            {
                progress?.Report(Math.Clamp(received / (double)total, 0, 1));
            }
        }

        var length = new FileInfo(destination).Length;
        if (length < 1_000_000
            || (info.Size > 0 && length != info.Size))
        {
            throw new InvalidOperationException("Скачанный файл обновления повреждён.");
        }

        await using (var check = File.OpenRead(destination))
        {
            var signature = new byte[2];
            if (await check.ReadAsync(signature, cancellationToken).ConfigureAwait(false) != 2
                || signature[0] != (byte)'M'
                || signature[1] != (byte)'Z')
            {
                throw new InvalidOperationException("Скачанный файл не является программой Windows.");
            }
        }

        if (!string.IsNullOrWhiteSpace(info.ChecksumsUrl))
        {
            var expected = await TryReadExpectedHashAsync(
                info.ChecksumsUrl,
                info.AssetName,
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(expected) || !IsHexSha256(expected))
            {
                throw new InvalidOperationException(
                    "Обновление отклонено: не найдена корректная контрольная сумма SHA-256 для " + info.AssetName + ".");
            }

            await using var file = File.OpenRead(destination);
            var actual = Convert.ToHexString(
                await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Контрольная сумма обновления не совпала. Файл удалён ради безопасности.");
            }
        }

        return destination;
    }

    public static void ApplyAndRestart(string downloadedFile, AppUpdateInfo info)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe))
        {
            currentExe = Path.Combine(AppContext.BaseDirectory, "ZOC.exe");
        }

        var scriptDirectory = Path.GetDirectoryName(downloadedFile)
                              ?? Path.Combine(Path.GetTempPath(), "ZOC-update");
        var scriptPath = Path.Combine(scriptDirectory, "apply-update.ps1");
        var expectedSize = info.Size > 0 ? info.Size : new FileInfo(downloadedFile).Length;
        var isSetup = info.AssetName.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase);
        var script = isSetup
            ? "Start-Sleep -Seconds 2\n"
              + "$ErrorActionPreference = 'Stop'\n"
              + "$setup = '" + PowerShellQuote(downloadedFile) + "'\n"
              + "$app = '" + PowerShellQuote(currentExe) + "'\n"
              + "$p = Start-Process -FilePath $setup -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -PassThru -Wait\n"
              + "if ($p.ExitCode -eq 0) {\n"
              + "    Start-Process -FilePath $app -WorkingDirectory (Split-Path -Parent $app)\n"
              + "} else {\n"
              + "    Set-Content -LiteralPath (Join-Path (Split-Path -Parent $app) 'zoc-update-failed.txt') "
              + "-Value ('Установщик завершился с кодом ' + $p.ExitCode) -Encoding UTF8\n"
              + "}\n"
              + "Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue\n"
              + "Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue\n"
            : "Start-Sleep -Seconds 2\n"
              + "$ErrorActionPreference = 'Stop'\n"
              + "$src = '" + PowerShellQuote(downloadedFile) + "'\n"
              + "$dst = '" + PowerShellQuote(currentExe) + "'\n"
              + "$new = \"$dst.new\"\n"
              + "$ok = $false\n"
              + "for ($i = 0; $i -lt 60; $i++) {\n"
              + "    try {\n"
              + "        Copy-Item -LiteralPath $src -Destination $new -Force -ErrorAction Stop\n"
              + "        if ((Get-Item -LiteralPath $new).Length -eq " + expectedSize + ") {\n"
              + "            Move-Item -LiteralPath $new -Destination $dst -Force -ErrorAction Stop\n"
              + "            $ok = $true\n"
              + "            break\n"
              + "        }\n"
              + "    } catch { }\n"
              + "    Start-Sleep -Milliseconds 500\n"
              + "}\n"
              + "if ($ok) {\n"
              + "    Start-Process -FilePath $dst -WorkingDirectory (Split-Path -Parent $dst)\n"
              + "} else {\n"
              + "    Set-Content -LiteralPath (Join-Path (Split-Path -Parent $dst) 'zoc-update-failed.txt') "
              + "-Value 'Не удалось заменить ZOC.exe.' -Encoding UTF8\n"
              + "}\n"
              + "Remove-Item -LiteralPath $src -Force -ErrorAction SilentlyContinue\n"
              + "Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue\n";
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var powershell = Path.Combine(
            Environment.SystemDirectory,
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        var startInfo = new ProcessStartInfo(powershell)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
        };
        Process.Start(startInfo);
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient
        {
            Timeout = timeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC-UpdateChecker/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static async Task<string?> TryReadExpectedHashAsync(
        string url,
        string assetName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(20));
            var text = await client.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            foreach (var line in text.Split('\n'))
            {
                if (!line.Contains(assetName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parts = line.Split(
                    ' ',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length > 0 && parts[0].Length == 64)
                {
                    return parts[0];
                }
            }
        }
        catch (Exception)
        {
            // Без файла контрольных сумм остаётся проверка размера и MZ.
        }

        return null;
    }

    private static bool IsAllowedAssetUrl(string url) =>
        url.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase)
        || url.StartsWith(LegacyDownloadPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsHexSha256(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        var match = Regex.Match(tag, @"(\d+\.\d+(?:\.\d+)?)");
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version)
            ? Normalize(version)
            : null;
    }

    private static Version Normalize(Version version) =>
        new(
            version.Major,
            version.Minor,
            Math.Max(0, version.Build));

    private static string PowerShellQuote(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);
}
