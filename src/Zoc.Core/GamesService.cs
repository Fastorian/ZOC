using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Zoc.Core;

public sealed record CustomLauncherGame(string Name, string Path);

public sealed record GameEntry(string Name, string Id, string Launcher, string InstallPath, string LocalCover = "")
{
    public string CoverUrl => Launcher == "steam" && Id.All(char.IsDigit)
        ? $"https://cdn.cloudflare.steamstatic.com/steam/apps/{Id}/header.jpg"
        : string.Empty;

    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
}

/// <summary>Библиотека установленных игр Steam/Epic и запуск с обходом.</summary>
public static class GamesService
{
    private const string SteamRegistry = @"Software\Valve\Steam";

    private static readonly Regex PathRegex = new(
        @"""path""\s+""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AppIdRegex = new(
        @"""appid""\s+""(\d+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NameRegex = new(
        @"""name""\s+""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InstallDirRegex = new(
        @"""installdir""\s+""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<GameEntry> Scan(AppSettings? settings = null)
    {
        var games = new Dictionary<string, GameEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in ScanSteam())
        {
            games[game.Launcher + ":" + game.Id] = game;
        }

        foreach (var game in ScanEpic())
        {
            games[game.Launcher + ":" + game.Id] = game;
        }

        foreach (var game in ScanGog())
        {
            AddUnique(games, game);
        }

        foreach (var game in ScanUbisoft())
        {
            AddUnique(games, game);
        }

        foreach (var game in ScanBattleNet())
        {
            AddUnique(games, game);
        }

        foreach (var game in ScanXbox())
        {
            AddUnique(games, game);
        }

        if (settings?.CustomLauncherGames is { } customGames)
        {
            foreach (var custom in customGames)
            {
                if (string.IsNullOrWhiteSpace(custom.Path) || !File.Exists(custom.Path))
                {
                    continue;
                }

                var path = Path.GetFullPath(custom.Path);
                var name = string.IsNullOrWhiteSpace(custom.Name)
                    ? Path.GetFileNameWithoutExtension(path)
                    : custom.Name.Trim();
                if (name.Length == 0)
                {
                    name = Path.GetFileNameWithoutExtension(path);
                }

                games["custom:" + path.ToLowerInvariant()] =
                    new GameEntry(name, path, "custom", path);
            }
        }

        return games.Values
            .OrderBy(game => game.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static string? ResolveGameStrategy(ZapretService zapret, AppSettings settings)
    {
        var names = zapret.GetStrategies().Select(item => item.Name).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        string? ByPredicate(Func<string, bool> predicate) => names.FirstOrDefault(predicate);

        var configured = (settings.GameStrategy ?? string.Empty).Trim();
        if (configured.Length > 0)
        {
            var match = ByPredicate(name => name.Equals(configured, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return ByPredicate(name => name.Contains("GAMES + DC YT Twitch", StringComparison.OrdinalIgnoreCase))
               ?? ByPredicate(name => name.StartsWith("ZOC Auto", StringComparison.OrdinalIgnoreCase))
               ?? ByPredicate(name => name.Equals("general", StringComparison.OrdinalIgnoreCase))
               ?? names[0];
    }

    public static Process? Launch(GameEntry game, string? arguments = null)
    {
        var extra = (arguments ?? string.Empty).Trim();

        if (game.Launcher is "custom" or "gog" or "xbox" or "battlenet" or "ubisoft")
        {
            if (!File.Exists(game.InstallPath))
            {
                throw new ZapretException("Файл игры не найден: " + game.InstallPath);
            }

            var custom = new ProcessStartInfo(game.InstallPath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(game.InstallPath) ?? string.Empty,
            };
            if (extra.Length > 0)
            {
                custom.Arguments = extra;
            }

            return Process.Start(custom);
        }

        if (game.Launcher == "steam" && extra.Length > 0 && FindSteamExe() is { } steamExe)
        {
            // Steam умеет передавать аргументы только через steam.exe -applaunch.
            return Process.Start(new ProcessStartInfo(steamExe)
            {
                Arguments = $"-applaunch {game.Id} {extra}",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(steamExe) ?? string.Empty,
            });
        }

        var uri = game.Launcher switch
        {
            "steam" => $"steam://rungameid/{game.Id}",
            "epic" => $"com.epicgames.launcher://apps/{game.Id}?action=launch&silent=true",
            _ => string.Empty,
        };

        if (uri.Length == 0)
        {
            throw new ZapretException("Неизвестный лаунчер игры");
        }

        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        return null;
    }

    private static string? FindSteamExe()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SteamRegistry);
            if (key?.GetValue("SteamPath") is string steamPath && steamPath.Length > 0)
            {
                var exe = Path.Combine(steamPath.Replace('/', '\\'), "steam.exe");
                if (File.Exists(exe))
                {
                    return exe;
                }
            }
        }
        catch (Exception)
        {
            // Реестр недоступен — проверим стандартные пути.
        }

        foreach (var path in new[]
                 {
                     @"C:\Program Files (x86)\Steam\steam.exe",
                     @"C:\Program Files\Steam\steam.exe",
                 })
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Проверяет, запущен ли сейчас процесс из папки игры.</summary>
    public static bool IsGameRunning(GameEntry game)
    {
        try
        {
            var path = game.InstallPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            if (File.Exists(path))
            {
                path = Path.GetDirectoryName(path) ?? path;
            }

            return Directory.Exists(path) && CountGameProcesses(path) > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Ждёт закрытия игры. Для Steam/Epic следит за процессами в папке установки.</summary>
    public static async Task<bool> WaitForGameExitAsync(
        GameEntry game,
        Process? launched,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        if (game.Launcher == "custom" && launched is not null)
        {
            try
            {
                await launched.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Процесс уже закрыт или недоступен.
            }

            var directory = Path.GetDirectoryName(game.InstallPath) ?? string.Empty;
            if (Directory.Exists(directory) && CountGameProcesses(directory) > 0)
            {
                return await WaitForDirectoryIdleAsync(directory, log, cancellationToken, alreadySeen: true)
                    .ConfigureAwait(false);
            }

            return true;
        }

        var installPath = game.InstallPath;
        if (File.Exists(installPath))
        {
            installPath = Path.GetDirectoryName(installPath) ?? installPath;
        }

        if (!Directory.Exists(installPath))
        {
            log("Не удалось определить папку игры — процесс не отслеживается.");
            return false;
        }

        return await WaitForDirectoryIdleAsync(installPath, log, cancellationToken, alreadySeen: false)
            .ConfigureAwait(false);
    }

    private static async Task<bool> WaitForDirectoryIdleAsync(
        string directory,
        Action<string> log,
        CancellationToken cancellationToken,
        bool alreadySeen)
    {
        var seen = alreadySeen;
        var idleChecks = 0;
        var started = DateTime.UtcNow;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var running = CountGameProcesses(directory);
            if (running > 0)
            {
                seen = true;
                idleChecks = 0;
            }
            else if (seen)
            {
                idleChecks++;
                if (idleChecks >= 4)
                {
                    return true;
                }
            }
            else if ((DateTime.UtcNow - started).TotalMinutes > 5)
            {
                log("Игра не запустилась за 5 минут — слежение за процессом остановлено.");
                return false;
            }

            await Task.Delay(3000, cancellationToken).ConfigureAwait(false);
        }
    }

    private static int CountGameProcesses(string directory)
    {
        var count = 0;
        var prefix = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var currentId = Environment.ProcessId;

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == currentId)
                {
                    continue;
                }

                var path = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(path)
                    || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Contains("crash", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("report", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("unins", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("setup", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("vcredist", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                count++;
            }
            catch (Exception)
            {
                // Нет доступа к процессу — пропускаем.
            }
            finally
            {
                process.Dispose();
            }
        }

        return count;
    }

    private static IEnumerable<GameEntry> ScanSteam()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mainRoot = string.Empty;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SteamRegistry);
            if (key?.GetValue("SteamPath") is string steamPath && steamPath.Length > 0)
            {
                mainRoot = steamPath.Replace('/', '\\');
                roots.Add(mainRoot);
            }
        }
        catch (Exception)
        {
            // Реестр недоступен.
        }

        roots.Add(@"C:\Program Files (x86)\Steam");
        roots.Add(@"C:\Program Files\Steam");

        if (mainRoot.Length == 0)
        {
            mainRoot = roots.FirstOrDefault(Directory.Exists) ?? string.Empty;
        }

        foreach (var root in roots.ToList())
        {
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf))
            {
                continue;
            }

            try
            {
                var text = File.ReadAllText(vdf);
                foreach (Match match in PathRegex.Matches(text))
                {
                    var path = Regex.Unescape(match.Groups[1].Value).Replace("\\\\", "\\");
                    if (Directory.Exists(path))
                    {
                        roots.Add(path);
                    }
                }
            }
            catch (Exception)
            {
                // Библиотека не читается.
            }
        }

        var games = new List<GameEntry>();
        foreach (var root in roots)
        {
            var steamApps = Path.Combine(root, "steamapps");
            if (!Directory.Exists(steamApps))
            {
                continue;
            }

            IEnumerable<string> manifests;
            try
            {
                manifests = Directory.EnumerateFiles(steamApps, "appmanifest_*.acf");
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var manifest in manifests)
            {
                try
                {
                    var text = File.ReadAllText(manifest);
                    var idMatch = AppIdRegex.Match(text);
                    var nameMatch = NameRegex.Match(text);
                    if (!idMatch.Success || !nameMatch.Success)
                    {
                        continue;
                    }

                    var name = nameMatch.Groups[1].Value.Trim();
                    var id = idMatch.Groups[1].Value;
                    if (name.Length == 0
                        || name.Contains("Steamworks", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Proton", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var common = Path.Combine(steamApps, "common");
                    var installDir = InstallDirRegex.Match(text);
                    var installPath = installDir.Success
                        ? Path.Combine(common, installDir.Groups[1].Value.Trim())
                        : common;
                    if (!Directory.Exists(installPath))
                    {
                        installPath = common;
                    }

                    games.Add(new GameEntry(
                        name,
                        id,
                        "steam",
                        installPath,
                        FindSteamCover(mainRoot, id)));
                }
                catch (Exception)
                {
                    // Один битый манифест не должен ломать сканирование.
                }
            }
        }

        return games;
    }

    private static void AddUnique(
        Dictionary<string, GameEntry> games,
        GameEntry game)
    {
        if (string.IsNullOrWhiteSpace(game.InstallPath))
        {
            return;
        }

        var path = NormalizePath(game.InstallPath);
        if (games.Values.Any(existing =>
                NormalizePath(existing.InstallPath).Equals(path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        games[game.Launcher + ":" + game.Id] = game;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToLowerInvariant();
        }
        catch (Exception)
        {
            return path.ToLowerInvariant();
        }
    }

    private static IEnumerable<GameEntry> ScanGog()
    {
        var games = new List<GameEntry>();
        foreach (var root in new[]
                 {
                     @"SOFTWARE\WOW6432Node\GOG.com\Games",
                     @"SOFTWARE\GOG.com\Games",
                 })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(root);
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetSubKeyNames())
                {
                    using var gameKey = key.OpenSubKey(name);
                    if (gameKey is null)
                    {
                        continue;
                    }

                    var installDir = gameKey.GetValue("path") as string;
                    var relativeExe = gameKey.GetValue("exe") as string;
                    if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
                    {
                        continue;
                    }

                    var exe = !string.IsNullOrWhiteSpace(relativeExe)
                        ? Path.Combine(installDir, relativeExe)
                        : FindGameExe(installDir, gameKey.GetValue("gameName") as string);
                    if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                    {
                        continue;
                    }

                    var displayName = gameKey.GetValue("gameName") as string;
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = Path.GetFileName(installDir.TrimEnd('\\'));
                    }

                    games.Add(new GameEntry(displayName, "gog:" + name, "gog", exe));
                }
            }
            catch (Exception)
            {
                // GOG не установлен или реестр недоступен.
            }
        }

        return games;
    }

    private static IEnumerable<GameEntry> ScanUbisoft()
    {
        var games = new List<GameEntry>();
        foreach (var root in new[]
                 {
                     @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs",
                     @"SOFTWARE\Ubisoft\Launcher\Installs",
                 })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(root);
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetSubKeyNames())
                {
                    using var gameKey = key.OpenSubKey(name);
                    var installDir = gameKey?.GetValue("InstallDir") as string;
                    if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
                    {
                        continue;
                    }

                    var exe = FindGameExe(installDir, null);
                    if (string.IsNullOrWhiteSpace(exe))
                    {
                        continue;
                    }

                    var displayName = Path.GetFileName(installDir.TrimEnd('\\'));
                    games.Add(new GameEntry(displayName, "ubisoft:" + name, "ubisoft", exe));
                }
            }
            catch (Exception)
            {
                // Ubisoft Connect не установлен.
            }
        }

        return games;
    }

    private static IEnumerable<GameEntry> ScanBattleNet()
    {
        var games = new List<GameEntry>();
        foreach (var root in new[]
                 {
                     @"SOFTWARE\WOW6432Node\Blizzard Entertainment",
                     @"SOFTWARE\Blizzard Entertainment",
                 })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(root);
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetSubKeyNames())
                {
                    if (name.Contains("Battle.net", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Agent", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    using var gameKey = key.OpenSubKey(name);
                    var installDir = gameKey?.GetValue("InstallLocation") as string;
                    if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
                    {
                        continue;
                    }

                    var exe = FindGameExe(installDir, name);
                    if (string.IsNullOrWhiteSpace(exe))
                    {
                        continue;
                    }

                    games.Add(new GameEntry(name, "battlenet:" + name, "battlenet", exe));
                }
            }
            catch (Exception)
            {
                // Battle.net не установлен.
            }
        }

        return games;
    }

    private static IEnumerable<GameEntry> ScanXbox()
    {
        var games = new List<GameEntry>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                var root = Path.Combine(drive.RootDirectory.FullName, "XboxGames");
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (var folder in Directory.EnumerateDirectories(root))
                {
                    var content = Path.Combine(folder, "Content");
                    var exe = FindGameExe(Directory.Exists(content) ? content : folder, null);
                    if (string.IsNullOrWhiteSpace(exe))
                    {
                        continue;
                    }

                    games.Add(new GameEntry(
                        Path.GetFileName(folder.TrimEnd('\\')),
                        "xbox:" + Path.GetFileName(folder),
                        "xbox",
                        exe));
                }
            }
            catch (Exception)
            {
                // Папка XboxGames недоступна.
            }
        }

        return games;
    }

    private static string FindGameExe(string folder, string? preferredName)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return string.Empty;
            }

            var files = Directory.EnumerateFiles(folder, "*.exe", SearchOption.AllDirectories)
                .Where(path =>
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    return !name.Contains("crash", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("report", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("unins", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("setup", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("launcher", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("helper", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("redist", StringComparison.OrdinalIgnoreCase)
                           && !name.Contains("dotnet", StringComparison.OrdinalIgnoreCase);
                })
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.Length)
                .Take(30)
                .ToList();
            if (files.Count == 0)
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(preferredName))
            {
                var preferred = files.FirstOrDefault(file =>
                    Path.GetFileNameWithoutExtension(file.Name)
                        .Contains(preferredName, StringComparison.OrdinalIgnoreCase));
                if (preferred is not null)
                {
                    return preferred.FullName;
                }
            }

            return files[0].FullName;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string FindSteamCover(string steamRoot, string appId)
    {
        if (steamRoot.Length == 0)
        {
            return string.Empty;
        }

        var cache = Path.Combine(steamRoot, "appcache", "librarycache");
        var path = Path.Combine(cache, $"{appId}_header.jpg");
        return File.Exists(path) ? path : string.Empty;
    }

    private static IEnumerable<GameEntry> ScanEpic()
    {
        var games = new List<GameEntry>();
        var manifest = @"C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat";
        if (!File.Exists(manifest))
        {
            return games;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            if (!document.RootElement.TryGetProperty("InstallationList", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return games;
            }

            foreach (var item in list.EnumerateArray())
            {
                var appName = item.TryGetProperty("AppName", out var app) ? app.GetString() : null;
                var displayName = item.TryGetProperty("AppDisplayName", out var name) ? name.GetString() : null;
                var location = item.TryGetProperty("InstallLocation", out var path) ? path.GetString() : null;

                if (string.IsNullOrWhiteSpace(appName) || string.IsNullOrWhiteSpace(displayName))
                {
                    continue;
                }

                games.Add(new GameEntry(displayName, appName, "epic", location ?? string.Empty));
            }
        }
        catch (Exception)
        {
            // Epic не установлен или файл битый.
        }

        return games;
    }
}
