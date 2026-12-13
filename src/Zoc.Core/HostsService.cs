using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed class HostsException : Exception
{
    public HostsException(string message) : base(message)
    {
    }
}

public sealed record HostsWriteResult(string? BackupPath, string Message);

public sealed record ResolvedHostsService(
    HostsServiceSite Service,
    IReadOnlyList<string> Entries,
    IReadOnlyList<string> Failed);

/// <summary>Файл hosts Windows и управляемый блок сервисов.</summary>
public static class HostsService
{
    public const string BlockStart = "# >>> Zapret Control: сервисы и сайты";
    public const string BlockEnd = "# <<< Zapret Control: сервисы и сайты";
    public const string GitHubBlockStart = "# >>> zapret-discord-youtube (added by Zapret GUI)";
    public const string GitHubBlockEnd = "# <<< zapret-discord-youtube";
    public const string GitHubHostsUrl =
        "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/hosts";

    private static readonly string[] DohEndpoints =
    [
        "https://cloudflare-dns.com/dns-query",
        "https://dns.google/resolve",
    ];

    private static readonly Regex SectionRegex = new(
        @"^#\s*\[([a-z0-9_\-]+)\]\s*(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static string HostsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public static string ReadText()
    {
        try
        {
            return TextFile.ReadSmart(HostsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HostsException("Не удалось прочитать hosts: " + ex.Message);
        }
    }

    public static HostsWriteResult WriteText(string text, bool backup = true)
    {
        var current = string.Empty;
        try
        {
            current = ReadText();
        }
        catch (HostsException)
        {
            // Файл может отсутствовать.
        }

        var backupPath = backup ? BackupText(current) : null;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (!normalized.EndsWith('\n'))
        {
            normalized += "\n";
        }

        normalized = normalized.Replace("\n", "\r\n");

        try
        {
            File.WriteAllText(HostsPath, normalized, new UTF8Encoding(false));
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new HostsException(
                "Не удалось записать hosts (нужны права администратора): " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or DirectoryNotFoundException)
        {
            throw new HostsException("Не удалось записать hosts: " + ex.Message);
        }

        _ = ProcessRunner.RunAsync("ipconfig", ["/flushdns"], 20);
        return new HostsWriteResult(backupPath, "Файл hosts сохранён: " + HostsPath);
    }

    public static string? BackupText(string text)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
            var path = Path.Combine(AppPaths.DataDir, $"hosts.backup-{stamp}");
            var index = 1;
            while (File.Exists(path))
            {
                path = Path.Combine(AppPaths.DataDir, $"hosts.backup-{stamp}-{index++}");
            }

            File.WriteAllText(path, text, new UTF8Encoding(false));
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static Dictionary<string, List<string>> ParseSections(string text)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var start = text.IndexOf(BlockStart, StringComparison.Ordinal);
        if (start < 0)
        {
            return sections;
        }

        var end = text.IndexOf(BlockEnd, start, StringComparison.Ordinal);
        var block = end < 0 ? text[start..] : text[start..end];

        string? current = null;
        foreach (var raw in block.Split('\n'))
        {
            var line = raw.Trim();
            if (line == BlockStart || line.Length == 0)
            {
                continue;
            }

            var match = SectionRegex.Match(line);
            if (match.Success)
            {
                current = match.Groups[1].Value.ToLowerInvariant();
                sections.TryAdd(current, new List<string>());
                continue;
            }

            if (current is not null && !line.StartsWith('#'))
            {
                sections[current].Add(line);
            }
        }

        return sections;
    }

    private static string RenderBlock(IReadOnlyDictionary<string, List<string>> sections)
    {
        var order = new List<string>();
        foreach (var service in HostsCatalog.Services)
        {
            if (sections.ContainsKey(service.Key))
            {
                order.Add(service.Key);
            }
        }

        foreach (var key in sections.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (!order.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                order.Add(key);
            }
        }

        var lines = new List<string>
        {
            BlockStart,
            "# Блок управляется программой Zapret Control.",
            "# Удаление блока вручную просто отключит добавленные записи.",
        };

        foreach (var key in order)
        {
            var entries = sections.TryGetValue(key, out var value) ? value : null;
            if (entries is null || entries.Count == 0)
            {
                continue;
            }

            var service = HostsCatalog.Find(key);
            lines.Add($"# [{key}] {service?.Name ?? key}");
            lines.AddRange(entries);
            lines.Add(string.Empty);
        }

        lines.Add(BlockEnd);
        return string.Join("\n", lines);
    }

    private static string ReplaceBlock(string text, IReadOnlyDictionary<string, List<string>> sections)
    {
        var start = text.IndexOf(BlockStart, StringComparison.Ordinal);
        if (start >= 0)
        {
            var end = text.IndexOf(BlockEnd, start, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new HostsException(
                    "В hosts есть начало блока Zapret Control, но нет конца. "
                    + "Исправьте файл вручную или восстановите из резервной копии.");
            }

            end += BlockEnd.Length;
            text = text[..start].TrimEnd('\r', '\n') + "\n" + text[end..].TrimStart('\r', '\n');
        }

        var block = sections.Count > 0 ? RenderBlock(sections) : string.Empty;
        return block.Length == 0
            ? text.TrimEnd('\r', '\n') + "\n"
            : text.TrimEnd('\r', '\n') + "\n\n" + block + "\n";
    }

    public static async Task<ResolvedHostsService> ResolveServiceAsync(
        HostsServiceSite service,
        double timeoutSeconds = 6.0,
        CancellationToken cancellationToken = default)
    {
        var entries = new List<string>();
        var failed = new List<string>();

        foreach (var domain in service.Domains)
        {
            var addresses = await ResolveDomainAsync(domain, timeoutSeconds, cancellationToken).ConfigureAwait(false);
            if (addresses.Count == 0)
            {
                failed.Add(domain);
                continue;
            }

            entries.Add($"{addresses[0]} {domain}");
        }

        return new ResolvedHostsService(service, entries, failed);
    }

    public static async Task<IReadOnlyList<string>> ResolveDomainAsync(
        string domain,
        double timeoutSeconds = 6.0,
        CancellationToken cancellationToken = default)
    {
        foreach (var endpoint in DohEndpoints)
        {
            try
            {
                var addresses = await DohLookupAsync(domain, endpoint, timeoutSeconds, cancellationToken)
                    .ConfigureAwait(false);
                if (addresses.Count > 0)
                {
                    return addresses;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Пробуем следующий DoH.
            }
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var system = await Dns.GetHostAddressesAsync(domain, timeout.Token).ConfigureAwait(false);
            var address = system.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork);
            if (address is not null && IsPublicIpv4(address.ToString()))
            {
                return [address.ToString()];
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Системный DNS не помог.
        }

        return Array.Empty<string>();
    }

    private static async Task<IReadOnlyList<string>> DohLookupAsync(
        string domain,
        string endpoint,
        double timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var url = $"{endpoint}?name={Uri.EscapeDataString(domain)}&type=A";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        request.Headers.TryAddWithoutValidation("User-Agent", "ZOC/1.0 (Windows)");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty("Answer", out var answers)
            || answers.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var addresses = new List<string>();
        foreach (var answer in answers.EnumerateArray())
        {
            if (!answer.TryGetProperty("type", out var type) || type.GetInt32() != 1)
            {
                continue;
            }

            var data = answer.TryGetProperty("data", out var value) ? value.GetString()?.Trim() : null;
            if (data is not null && IsPublicIpv4(data) && !addresses.Contains(data))
            {
                addresses.Add(data);
            }
        }

        return addresses;
    }

    public static bool IsPublicIpv4(string value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (bytes[0] is 0 or 10 or 127 || bytes[0] >= 224)
        {
            return false;
        }

        if (bytes[0] == 169 && bytes[1] == 254)
        {
            return false;
        }

        if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
        {
            return false;
        }

        if (bytes[0] == 192 && bytes[1] == 168)
        {
            return false;
        }

        if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
        {
            return false;
        }

        return true;
    }

    public static async Task<(HostsWriteResult Result, IReadOnlyList<ResolvedHostsService> Resolved)> AddServicesAsync(
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            throw new HostsException("Не выбран ни один сервис");
        }

        var services = keys
            .Select(HostsCatalog.Find)
            .Where(service => service is not null)
            .Select(service => service!)
            .ToList();

        if (services.Count == 0)
        {
            throw new HostsException("Неизвестные сервисы");
        }

        return await AddServicesAsync(services, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(HostsWriteResult Result, IReadOnlyList<ResolvedHostsService> Resolved)> AddServicesAsync(
        IReadOnlyList<HostsServiceSite> services,
        CancellationToken cancellationToken = default)
    {
        if (services.Count == 0)
        {
            throw new HostsException("Не выбран ни один сервис");
        }

        var text = ReadText();
        var sections = ParseSections(text);
        var resolved = new List<ResolvedHostsService>();
        var added = 0;

        foreach (var service in services)
        {
            var item = await ResolveServiceAsync(service, cancellationToken: cancellationToken).ConfigureAwait(false);
            resolved.Add(item);
            if (item.Entries.Count > 0)
            {
                var merged = item.Entries.ToList();
                if (item.Failed.Count > 0
                    && sections.TryGetValue(service.Key, out var previous))
                {
                    foreach (var domain in item.Failed)
                    {
                        var oldEntry = previous.FirstOrDefault(entry =>
                            entry.EndsWith(" " + domain, StringComparison.OrdinalIgnoreCase));
                        if (oldEntry is not null)
                        {
                            merged.Add(oldEntry);
                        }
                    }
                }

                sections[service.Key] = merged
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                added++;
            }
        }

        if (added == 0)
        {
            throw new HostsException(
                "Не удалось получить IP-адреса ни для одного домена. Проверьте интернет или попробуйте позже.");
        }

        var newText = ReplaceBlock(text, sections);
        var result = WriteText(newText);
        return (new HostsWriteResult(result.BackupPath, $"В hosts добавлено сервисов: {added}. {result.Message}"), resolved);
    }

    public static async Task<string> UpdateServiceAsync(
        HostsServiceSite service,
        CancellationToken cancellationToken = default)
    {
        var text = ReadText();
        var sections = ParseSections(text);
        var item = await ResolveServiceAsync(service, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (item.Entries.Count == 0)
        {
            throw new HostsException(
                "Не удалось получить IP-адреса для новых доменов. Проверьте интернет или попробуйте позже.");
        }

        var merged = item.Entries.ToList();
        if (item.Failed.Count > 0 && sections.TryGetValue(service.Key, out var previous))
        {
            foreach (var domain in item.Failed)
            {
                var oldEntry = previous.FirstOrDefault(entry =>
                    entry.EndsWith(" " + domain, StringComparison.OrdinalIgnoreCase));
                if (oldEntry is not null)
                {
                    merged.Add(oldEntry);
                }
            }
        }

        sections[service.Key] = merged.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = WriteText(ReplaceBlock(text, sections));
        return $"Записи «{service.Name}» обновлены в hosts. {result.Message}";
    }

    public static HostsWriteResult RemoveServices(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
        {
            throw new HostsException("Не выбран ни один сервис");
        }

        var text = ReadText();
        var sections = ParseSections(text);
        var removed = 0;

        foreach (var key in keys)
        {
            if (sections.Remove(key))
            {
                removed++;
            }
        }

        if (removed == 0)
        {
            return new HostsWriteResult(null, "Выбранные сервисы не найдены в hosts");
        }

        var result = WriteText(ReplaceBlock(text, sections));
        return new HostsWriteResult(result.BackupPath, $"Из hosts удалено сервисов: {removed}.");
    }

    public static HostsWriteResult RemoveAll()
    {
        var text = ReadText();
        if (!text.Contains(BlockStart, StringComparison.Ordinal))
        {
            return new HostsWriteResult(null, "В hosts нет блока Zapret Control");
        }

        var result = WriteText(ReplaceBlock(text, new Dictionary<string, List<string>>()));
        return new HostsWriteResult(result.BackupPath, "Блок сервисов удалён из hosts.");
    }

    public static string BackupCurrent()
    {
        var path = BackupText(ReadText());
        return path is null ? "Не удалось создать резервную копию hosts." : "Резервная копия hosts: " + path;
    }

    public static async Task<string> UpdateFromGitHubAsync(CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZOC/1.0");

        var downloaded = await client.GetStringAsync(GitHubHostsUrl, cancellationToken).ConfigureAwait(false);
        downloaded = downloaded.TrimStart('\uFEFF');

        if (downloaded.Trim().Length == 0
            || (!downloaded.Contains("youtube", StringComparison.OrdinalIgnoreCase)
                && !downloaded.Contains("discord", StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(downloaded, @"\d+\.\d+\.\d+\.\d+\s+\S+")))
        {
            throw new HostsException("Скачанный файл hosts пуст или повреждён");
        }

        var current = ReadText();
        var start = current.IndexOf(GitHubBlockStart, StringComparison.Ordinal);
        if (start >= 0)
        {
            var end = current.IndexOf(GitHubBlockEnd, start, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new HostsException(
                    "В hosts есть начало блока GitHub, но нет конца. "
                    + "Исправьте файл вручную или восстановите из резервной копии.");
            }

            end += GitHubBlockEnd.Length;
            current = current[..start].TrimEnd('\r', '\n') + "\n" + current[end..].TrimStart('\r', '\n');
        }

        var entries = downloaded
            .Split('\n')
            .Select(line => line.TrimEnd())
            .Where(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#'))
            .ToList();

        var block = GitHubBlockStart + "\n" + string.Join("\n", entries) + "\n" + GitHubBlockEnd;
        var newText = current.TrimEnd('\r', '\n') + "\n\n" + block + "\n";
        var result = WriteText(newText);
        return $"Hosts обновлён из GitHub: {entries.Count} записей. {result.Message}";
    }
}
