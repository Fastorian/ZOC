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
    private const string Repository = "simplygaineager-ui/ZOC";
    private const string DownloadPrefix =
        "https://github.com/simplygaineager-ui/ZOC/releases/download/";

    public static Version CurrentVersion =>
        Normalize(Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0));

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    public static async Task<AppUpdateInfo?> CheckAsync(CancellationToken cancellationToken)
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

        string? assetName = null;
        string? assetUrl = null;
        string? checksumsUrl = null;
        long assetSize = 0;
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

                if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
                    && IsAllowedAssetUrl(url))
                {
                    checksumsUrl = url;
                    continue;
                }

                if (!string.Equals(name, "ZOC.exe", StringComparison.OrdinalIgnoreCase)
                    || !IsAllowedAssetUrl(url))
                {
                    continue;
                }

                assetName = name;
                assetUrl = url;
                assetSize = asset.TryGetProperty("size", out var sizeElement)
                            && sizeElement.TryGetInt64(out var size)
                    ? size
                    : 0;
            }
        }

        if (assetName is null || assetUrl is null)
        {
            throw new InvalidOperationException(
                "В последнем релизе нет файла ZOC.exe для автообновления.");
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
            if (!string.IsNullOrWhiteSpace(expected))
            {
                await using var file = File.OpenRead(destination);
                var actual = Convert.ToHexString(
                    await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "Контрольная сумма обновления не совпала.");
                }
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
        var script = "Start-Sleep -Seconds 2\n"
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
        url.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase);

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
