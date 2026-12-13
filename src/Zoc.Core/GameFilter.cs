using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Zoc.Core;

public static class TextFile
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    static TextFile()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch (Exception)
        {
            // Старые системы без кодовых страниц.
        }
    }

    public static string ReadSmart(string path)
    {
        var data = File.ReadAllBytes(path);

        foreach (var encoding in new[] { StrictUtf8, Encoding.GetEncoding(1251), Encoding.GetEncoding(866) })
        {
            try
            {
                return encoding.GetString(data).TrimStart('\uFEFF');
            }
            catch (Exception)
            {
                // Пробуем следующую кодировку.
            }
        }

        return Encoding.UTF8.GetString(data);
    }

    public static void WriteUtf8(string path, string text)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, text, new UTF8Encoding(false));
    }
}

public sealed class GameFilter
{
    public string Mode { get; set; } = "disabled"; // disabled | tcp | udp | all
    public string Tcp { get; set; } = "1024-65535";
    public string Udp { get; set; } = "1024-65535";

    public string ModeRu => Mode switch
    {
        "disabled" => "Выключен",
        "tcp" => "Только TCP",
        "udp" => "Только UDP",
        "all" => "TCP и UDP",
        _ => Mode,
    };

    public (string Tcp, string Udp) EffectiveRanges() => Mode switch
    {
        "all" => (Tcp, Udp),
        "tcp" => (Tcp, "12"),
        "udp" => ("12", Udp),
        _ => ("12", "12"),
    };
}

public static class GameFilterFile
{
    public static GameFilter Read(string zapretRoot)
    {
        var filter = new GameFilter();
        var path = Path.Combine(zapretRoot, "utils", "game_filter.enabled");
        if (!File.Exists(path))
        {
            return filter;
        }

        try
        {
            foreach (var raw in TextFile.ReadSmart(path).Split('\n'))
            {
                var line = raw.Trim();
                var index = line.IndexOf('=');
                if (index <= 0)
                {
                    continue;
                }

                var key = line[..index].Trim().ToLowerInvariant();
                var value = line[(index + 1)..].Trim();
                switch (key)
                {
                    case "mode" when value is "disabled" or "tcp" or "udp" or "all":
                        filter.Mode = value;
                        break;
                    case "tcp" when value.Length > 0:
                        filter.Tcp = value;
                        break;
                    case "udp" when value.Length > 0:
                        filter.Udp = value;
                        break;
                }
            }
        }
        catch (Exception)
        {
            // Битый файл — значения по умолчанию.
        }

        return filter;
    }

    public static void Save(string zapretRoot, GameFilter filter)
    {
        var tcpError = ValidatePorts(filter.Tcp);
        var udpError = ValidatePorts(filter.Udp);
        if (tcpError is not null)
        {
            throw new ZapretException("TCP: " + tcpError);
        }

        if (udpError is not null)
        {
            throw new ZapretException("UDP: " + udpError);
        }

        if (filter.Mode is not ("disabled" or "tcp" or "udp" or "all"))
        {
            throw new ZapretException("Неизвестный режим Game Filter");
        }

        var path = Path.Combine(zapretRoot, "utils", "game_filter.enabled");
        TextFile.WriteUtf8(
            path,
            $"mode={filter.Mode}\ntcp={filter.Tcp.Replace(" ", string.Empty)}\nudp={filter.Udp.Replace(" ", string.Empty)}\n");
    }

    public static string? ValidatePorts(string value)
    {
        value = value.Replace(" ", string.Empty);
        if (value.Length == 0)
        {
            return "Укажите порты, например 1024-65535";
        }

        foreach (var item in value.Split(','))
        {
            if (item.Length == 0)
            {
                return $"Неверный формат: «{item}». Пример: 1024-1934,1936-65535";
            }

            if (item.Contains('-'))
            {
                var parts = item.Split('-', 2);
                if (!int.TryParse(parts[0], out var start) || !int.TryParse(parts[1], out var end))
                {
                    return $"Неверный формат: «{item}». Пример: 1024-1934,1936-65535";
                }

                if (start < 1 || end > 65535 || start > end)
                {
                    return $"Недопустимый диапазон: «{item}» (1–65535, начало ≤ конец)";
                }
            }
            else
            {
                if (!int.TryParse(item, out var port) || port < 1 || port > 65535)
                {
                    return $"Недопустимый порт: «{item}» (1–65535)";
                }
            }
        }

        return null;
    }
}
