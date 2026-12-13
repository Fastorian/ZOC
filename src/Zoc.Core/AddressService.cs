using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace Zoc.Core;

public sealed record AddressReport(
    int Total,
    int Unique,
    int Duplicates,
    int Invalid,
    int Domains,
    int Ips,
    int Cidrs,
    string Summary);

/// <summary>Пользовательские списки адресов zapret: проверка, чистка, добавление сервисов.</summary>
public static class AddressService
{
    public static readonly IReadOnlyList<string> Lists =
    [
        "list-general-user.txt",
        "list-google-user.txt",
        "list-exclude-user.txt",
        "ipset-exclude-user.txt",
    ];

    private static readonly Regex DomainRegex = new(
        @"^[A-Za-z0-9_](?:[A-Za-z0-9_-]*[A-Za-z0-9_])?(?:\.[A-Za-z0-9_](?:[A-Za-z0-9_-]*[A-Za-z0-9_])?)*\.?$",
        RegexOptions.Compiled);

    public static readonly Dictionary<string, string[]> CoreHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["YouTube"] =
        [
            "youtube.com", "www.youtube.com", "youtu.be", "googlevideo.com",
            "redirector.googlevideo.com", "youtubei.googleapis.com", "i.ytimg.com", "yt3.ggpht.com",
        ],
        ["Discord"] =
        [
            "discord.com", "discordapp.com", "discordapp.net", "cdn.discordapp.com",
            "gateway.discord.gg", "discord.gg", "discord.media",
        ],
        ["Twitch"] = ["twitch.tv", "www.twitch.tv", "ttvnw.net", "jtvnw.net"],
        ["Steam"] =
        [
            "steampowered.com", "store.steampowered.com", "steamcommunity.com",
            "steamstatic.com", "steamcontent.com",
        ],
        ["GitHub"] = ["github.com", "api.github.com", "githubusercontent.com", "githubassets.com"],
        ["Instagram"] = ["instagram.com", "cdninstagram.com"],
        ["Google"] = ["google.com", "www.google.com", "googleapis.com", "gstatic.com"],
        ["Cloudflare"] = ["cloudflare.com", "cloudflare-dns.com"],
    };

    public static AddressReport Analyze(string text)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        var unique = 0;
        var duplicates = 0;
        var invalid = 0;
        var domains = 0;
        var ips = 0;
        var cidrs = 0;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            total++;
            var value = Normalize(line);
            var kind = Classify(value);

            switch (kind)
            {
                case "domain":
                    domains++;
                    break;
                case "ip":
                    ips++;
                    break;
                case "cidr":
                    cidrs++;
                    break;
                default:
                    invalid++;
                    break;
            }

            if (kind == "invalid")
            {
                continue;
            }

            if (seen.Add(value))
            {
                unique++;
            }
            else
            {
                duplicates++;
            }
        }

        var summary = $"всего {total} · уникальных {unique} · повторов {duplicates} · ошибок {invalid}"
                      + $" · домены {domains} · IP {ips} · подсети {cidrs}";
        return new AddressReport(total, unique, duplicates, invalid, domains, ips, cidrs, summary);
    }

    public static string Normalize(string line)
    {
        var value = line.Trim();
        var hash = value.IndexOf('#');
        if (hash >= 0)
        {
            value = value[..hash].Trim();
        }

        return value;
    }

    public static string Classify(string value)
    {
        if (value.Length == 0)
        {
            return "invalid";
        }

        if (value.Contains('/'))
        {
            var parts = value.Split('/');
            if (parts.Length == 2
                && IPAddress.TryParse(parts[0], out var cidrAddress)
                && int.TryParse(parts[1], out var prefix)
                && prefix >= 0
                && prefix <= (cidrAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128))
            {
                return "cidr";
            }
        }

        if (IPAddress.TryParse(value, out _))
        {
            return "ip";
        }

        return DomainRegex.IsMatch(value) && value.Contains('.') ? "domain" : "invalid";
    }

    public static string Clean(string text, out int removed)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        removed = 0;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                output.Add(line);
                continue;
            }

            var value = Normalize(line);
            if (Classify(value) == "invalid" || !seen.Add(value))
            {
                removed++;
                continue;
            }

            output.Add(value);
        }

        return string.Join("\n", output).TrimEnd() + "\n";
    }

    public static (string Text, int Added) Merge(string existing, IEnumerable<string> incoming)
    {
        var seen = new HashSet<string>(
            existing.Split('\n')
                .Select(Normalize)
                .Where(value => value.Length > 0 && !value.StartsWith('#'))
                .Select(value => value.ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        var added = 0;
        var builder = new System.Text.StringBuilder(existing.TrimEnd());
        if (builder.Length > 0)
        {
            builder.AppendLine();
        }

        foreach (var item in incoming)
        {
            var value = Normalize(item);
            if (value.Length == 0 || !seen.Add(value))
            {
                continue;
            }

            builder.AppendLine(value);
            added++;
        }

        return (builder.ToString(), added);
    }

    public static string ReadList(string zapretRoot, string fileName)
    {
        var path = Path.Combine(zapretRoot, "lists", fileName);
        return File.Exists(path) ? TextFile.ReadSmart(path) : string.Empty;
    }

    /// <summary>Встроенный набор рекомендуемых адресов для list-general-user.txt.</summary>
    public static IReadOnlyList<string> LoadRecommended()
    {
        var assembly = typeof(AddressService).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(
                "list-general-author.txt.gz",
                StringComparison.OrdinalIgnoreCase));
        if (resource is null)
        {
            return Array.Empty<string>();
        }

        using var stream = assembly.GetManifestResourceStream(resource);
        if (stream is null)
        {
            return Array.Empty<string>();
        }

        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            var value = Normalize(line);
            if (value.Length == 0 || value.StartsWith('#'))
            {
                continue;
            }

            if (Classify(value) == "invalid" || !seen.Add(value))
            {
                continue;
            }

            result.Add(value);
        }

        return result;
    }

    public static (string Text, int Removed) Remove(string existing, IEnumerable<string> values)
    {
        var remove = new HashSet<string>(
            values.Select(Normalize).Where(value => value.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        if (remove.Count == 0)
        {
            return (existing, 0);
        }

        var removed = 0;
        var output = new List<string>();
        foreach (var raw in existing.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var normalized = Normalize(line);
            if (normalized.Length > 0 && remove.Contains(normalized))
            {
                removed++;
                continue;
            }

            output.Add(line);
        }

        return removed == 0
            ? (existing, 0)
            : (string.Join("\n", output).TrimEnd() + "\n", removed);
    }

    public static void WriteList(string zapretRoot, string fileName, string text) =>
        TextFile.WriteUtf8(Path.Combine(zapretRoot, "lists", fileName), text);
}
