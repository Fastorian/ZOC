using System;
using System.IO;
using System.Linq;

namespace Zoc.Core;

/// <summary>IPSet, hosts и другие вспомогательные функции zapret.</summary>
public static class Features
{
    public const string IpsetMarker = "203.0.113.113/32";

    public static (string Mode, int Count) IpsetStatus(string zapretRoot)
    {
        var path = Path.Combine(zapretRoot, "lists", "ipset-all.txt");
        if (!File.Exists(path))
        {
            return ("missing", 0);
        }

        try
        {
            var lines = TextFile.ReadSmart(path)
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith('#'))
                .ToList();

            if (lines.Count == 0)
            {
                return ("any", 0);
            }

            if (lines.Count == 1 && lines[0].StartsWith(IpsetMarker, StringComparison.Ordinal))
            {
                return ("none", 1);
            }

            return ("loaded", lines.Count);
        }
        catch (Exception)
        {
            return ("missing", 0);
        }
    }

    public static string IpsetStatusRu(string mode) => mode switch
    {
        "loaded" => "Загружен",
        "none" => "Отключён",
        "any" => "Любой IP",
        "missing" => "Файл отсутствует",
        _ => mode,
    };

    public static string SetIpsetMode(string zapretRoot, string mode)
    {
        if (mode is not ("loaded" or "none" or "any"))
        {
            throw new ZapretException("Неизвестный режим ipset");
        }

        var lists = Path.Combine(zapretRoot, "lists");
        var path = Path.Combine(lists, "ipset-all.txt");
        var backup = Path.Combine(lists, "ipset-all.txt.backup");
        var (current, _) = IpsetStatus(zapretRoot);

        if (current == mode)
        {
            return $"IPSet уже в режиме «{IpsetStatusRu(mode)}»";
        }

        if (mode == "loaded")
        {
            if (!File.Exists(backup))
            {
                throw new ZapretException(
                    "Нет резервной копии ipset-all.txt.backup. Обновите список ipset из GitHub");
            }

            if (TextFile.ReadSmart(backup).Trim().Length == 0)
            {
                throw new ZapretException("Резервная копия ipset пуста. Обновите список из GitHub");
            }

            File.Copy(backup, path, overwrite: true);
            return "IPSet переключён в режим «Загружен»";
        }

        Directory.CreateDirectory(lists);
        if (current == "loaded")
        {
            File.Copy(path, backup, overwrite: true);
        }

        if (mode == "none")
        {
            TextFile.WriteUtf8(path, IpsetMarker + "\n");
            return "IPSet переключён в режим «Отключён» (используется заглушка)";
        }

        TextFile.WriteUtf8(path, string.Empty);
        return "IPSet переключён в режим «Любой IP» (фильтр по ipset отключён)";
    }
}
