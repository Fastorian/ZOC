using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Zoc.App.Services;

/// <summary>
/// Открывает сервис как установленное приложение, если оно найдено,
/// иначе — как страницу в браузере.
/// </summary>
public static class DesktopAppLauncher
{
    private sealed record AppTarget(
        string FileName,
        string? Arguments = null,
        string? WorkingDirectory = null);

    private static readonly Lazy<Dictionary<string, string>> StartMenuIndex =
        new(BuildStartMenuIndex, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Индекс меню «Пуск» строится в фоне один раз, а не на каждый клик.</summary>
    public static void PrewarmStartMenu() => _ = Task.Run(async () =>
    {
        // Индексация меню «Пуск» не нужна в первую секунду запуска — откладываем,
        // чтобы не конкурировать с первым кадром и загрузкой библиотеки.
        await Task.Delay(3000).ConfigureAwait(false);
        _ = StartMenuIndex.Value;
    });

    public static string Open(string key, string name, bool isCustom, string? siteUrl)
    {
        var target = isCustom
            ? FindStartMenuApp(name)
            : Resolve(key) ?? FindStartMenuApp(name);

        if (target is not null)
        {
            try
            {
                Start(target);
                return "приложение";
            }
            catch (Exception)
            {
                // Приложение найдено, но не запустилось — открываем сайт.
            }
        }

        var url = isCustom && !string.IsNullOrWhiteSpace(siteUrl)
            ? siteUrl
            : HomeUrl(key, siteUrl);
        try
        {
            Start(new AppTarget(url));
            return "браузер";
        }
        catch (Exception)
        {
            return "не удалось открыть";
        }
    }

    private static AppTarget? Resolve(string key) => key.ToLowerInvariant() switch
    {
        "steam" => FindSteam(),
        "discord" => FindDiscord(),
        "telegram" => FindTelegram(),
        "twitch" => FindTwitch(),
        "claude" => FindClaude(),
        "chatgpt" => FindChatGpt(),
        _ => null,
    };

    private static AppTarget? FindSteam()
    {
        var steamPath = ReadRegistry(
                            RegistryHive.CurrentUser,
                            @"Software\Valve\Steam",
                            "SteamPath")
                        ?? ReadRegistry(
                            RegistryHive.LocalMachine,
                            @"SOFTWARE\WOW6432Node\Valve\Steam",
                            "InstallPath")
                        ?? ReadRegistry(
                            RegistryHive.LocalMachine,
                            @"SOFTWARE\Valve\Steam",
                            "InstallPath");

        var exe = ExistingFile(
            steamPath is null ? null : Path.Combine(steamPath, "steam.exe"),
            ProgramFile("Steam", "steam.exe"),
            ProgramFileX86("Steam", "steam.exe"));

        return exe is not null ? new AppTarget(exe) : Protocol("steam", "steam://open/main");
    }

    private static AppTarget? FindDiscord()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (folder, exeName) in new[]
                 {
                     ("Discord", "Discord.exe"),
                     ("DiscordPTB", "DiscordPTB.exe"),
                     ("DiscordCanary", "DiscordCanary.exe"),
                 })
        {
            var root = Path.Combine(local, folder);
            var update = Path.Combine(root, "Update.exe");
            if (File.Exists(update))
            {
                return new AppTarget(update, $"--processStart {exeName}", root);
            }

            var exe = FindAppExe(root, exeName);
            if (exe is not null)
            {
                return new AppTarget(exe, WorkingDirectory: Path.GetDirectoryName(exe));
            }
        }

        return Protocol("discord", "discord://");
    }

    private static AppTarget? FindTelegram()
    {
        var exe = ExistingFile(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Telegram Desktop",
                "Telegram.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Telegram Desktop",
                "Telegram.exe"),
            ProgramFile("Telegram Desktop", "Telegram.exe"),
            ProgramFileX86("Telegram Desktop", "Telegram.exe"));

        return exe is not null ? new AppTarget(exe) : Protocol("tg", "tg://");
    }

    private static AppTarget? FindTwitch()
    {
        var exe = ExistingFile(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Twitch",
                "Twitch.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "Twitch",
                "Twitch.exe"));

        return exe is not null
            ? new AppTarget(exe)
            : FindAppExe(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Twitch"),
                "Twitch.exe") is { } appExe
                ? new AppTarget(appExe)
                : Protocol("twitch", "twitch://");
    }

    private static AppTarget? FindClaude()
    {
        var exe = ExistingFile(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AnthropicClaude",
                "claude.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "Claude",
                "Claude.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Claude",
                "Claude.exe"));

        return exe is not null ? new AppTarget(exe) : Protocol("claude", "claude://");
    }

    private static AppTarget? FindChatGpt()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var exe = ExistingFile(
            Path.Combine(local, "Programs", "ChatGPT", "ChatGPT.exe"),
            Path.Combine(local, "ChatGPT", "ChatGPT.exe"),
            Path.Combine(local, "OpenAI", "ChatGPT", "ChatGPT.exe"),
            Path.Combine(local, "Microsoft", "WindowsApps", "ChatGPT.exe"));

        return exe is not null ? new AppTarget(exe) : Protocol("chatgpt", "chatgpt://");
    }

    private static AppTarget? FindStartMenuApp(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return StartMenuIndex.Value.TryGetValue(name, out var path)
            ? new AppTarget(path)
            : null;
    }

    private static Dictionary<string, string> BuildStartMenuIndex()
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.CommonStartMenu,
                     Environment.SpecialFolder.StartMenu,
                 })
        {
            try
            {
                var programs = Path.Combine(Environment.GetFolderPath(folder), "Programs");
                if (!Directory.Exists(programs))
                {
                    continue;
                }

                foreach (var path in Directory.EnumerateFiles(
                             programs,
                             "*.lnk",
                             SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    if (!string.IsNullOrWhiteSpace(name) && !index.ContainsKey(name))
                    {
                        index[name] = path;
                    }
                }
            }
            catch (Exception)
            {
                // Нет доступа к части меню «Пуск» — работаем без неё.
            }
        }

        return index;
    }

    private static string? FindAppExe(string root, string exeName)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return null;
            }

            var direct = Path.Combine(root, exeName);
            if (File.Exists(direct))
            {
                return direct;
            }

            return Directory
                .EnumerateDirectories(root, "app-*")
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => Path.Combine(path, exeName))
                .FirstOrDefault(File.Exists);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ExistingFile(params string?[] paths) =>
        paths
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Select(path => path!)
            .FirstOrDefault();

    private static string ProgramFile(params string[] parts)
    {
        try
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Path.Combine(parts));
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string ProgramFileX86(params string[] parts)
    {
        try
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(parts));
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string? ReadRegistry(RegistryHive hive, string path, string value)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(path);
            return key?.GetValue(value) as string;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static AppTarget? Protocol(string scheme, string uri)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(scheme + @"\shell\open\command");
            if (key?.GetValue(null) is string command && command.Length > 0)
            {
                return new AppTarget(uri);
            }
        }
        catch (Exception)
        {
            // Схема не зарегистрирована.
        }

        return null;
    }

    private static void Start(AppTarget target)
    {
        var info = new ProcessStartInfo(target.FileName)
        {
            UseShellExecute = true,
        };

        if (!string.IsNullOrEmpty(target.Arguments))
        {
            info.Arguments = target.Arguments;
        }

        if (!string.IsNullOrEmpty(target.WorkingDirectory))
        {
            info.WorkingDirectory = target.WorkingDirectory;
        }

        Process.Start(info);
    }

    /// <summary>Пользовательский адрес страницы для запасного открытия в браузере.</summary>
    public static string HomeUrl(string key, string? siteUrl) => key.ToLowerInvariant() switch
    {
        "youtube" => "https://www.youtube.com/",
        "discord" => "https://discord.com/app",
        "telegram" => "https://web.telegram.org/",
        "twitch" => "https://www.twitch.tv/",
        "steam" => "https://store.steampowered.com/",
        "chatgpt" => "https://chatgpt.com/",
        "claude" => "https://claude.ai/",
        "gemini" => "https://gemini.google.com/",
        "deepseek" => "https://chat.deepseek.com/",
        "grok" => "https://grok.com/",
        "qwen" => "https://chat.qwen.ai/",
        "avito" => "https://www.avito.ru/",
        "gosuslugi" => "https://www.gosuslugi.ru/",
        "vk" => "https://vk.com/",
        "yandex" => "https://yandex.ru/",
        _ => string.IsNullOrWhiteSpace(siteUrl) ? "https://www.google.com/" : siteUrl,
    };
}
