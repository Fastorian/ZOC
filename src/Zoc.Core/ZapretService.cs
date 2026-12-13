using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed record Strategy(string Name, string Path);

public sealed record ZapretStatus(
    ServiceInfo Service,
    string? InstalledStrategy,
    IReadOnlyList<int> WinwsPids,
    ServiceInfo WinDivert,
    bool IsAdmin,
    string Autostart,
    string Version,
    GameFilter GameFilter,
    string IpsetMode,
    int IpsetCount,
    string? InstalledImage);

/// <summary>
/// Работа с папкой zapret-discord-youtube: стратегии, служба Windows,
/// отдельный запуск winws.exe, GameFilter, IPSet.
/// </summary>
public sealed class ZapretService
{
    public const string ServiceName = "zapret";
    private const string StrategyRegValue = "zapret-discord-youtube";

    private static readonly Regex VarRegex = new("%([^%]+)%", RegexOptions.Compiled);
    private static readonly Regex SetRegex = new(
        @"(?im)^\s*set\s+""?([A-Za-z0-9_]+)=(.*?)""?\s*$",
        RegexOptions.Compiled);

    private static readonly string[] UserLists =
    [
        "list-general-user.txt",
        "list-google-user.txt",
        "list-exclude-user.txt",
        "ipset-exclude-user.txt",
    ];

    private static readonly object _logGate = new();
    private static Process? _standalone;
    private static StreamWriter? _logWriter;

    public ZapretService(string root)
    {
        Root = root;
    }

    public string Root { get; }
    public string BinDir => Path.Combine(Root, "bin");
    public string ListsDir => Path.Combine(Root, "lists");
    public string LuaDir => Path.Combine(Root, "lua");
    public string UtilsDir => Path.Combine(Root, "utils");
    public string WinwsPath
    {
        get
        {
            var v2 = Path.Combine(BinDir, "winws2.exe");
            return File.Exists(v2) ? v2 : Path.Combine(BinDir, "winws.exe");
        }
    }

    /// <summary>Какое имя winws использует конкретная стратегия: winws.exe или winws2.exe.</summary>
    public string ResolveWinwsPath(string strategyName)
    {
        var v1 = Path.Combine(BinDir, "winws.exe");
        var v2 = Path.Combine(BinDir, "winws2.exe");

        try
        {
            var strategy = FindStrategy(strategyName);
            var text = TextFile.ReadSmart(strategy.Path);
            if (text.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(v2))
            {
                return v2;
            }

            if (text.Contains("winws.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(v1))
            {
                return v1;
            }
        }
        catch (Exception)
        {
            // Если стратегия не читается, выбираем по наличию файлов.
        }

        return File.Exists(v2) ? v2 : v1;
    }
    public string ServiceBatPath => Path.Combine(Root, "service.bat");

    public bool IsValid => File.Exists(WinwsPath) && File.Exists(ServiceBatPath);

    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (!Directory.Exists(Root))
        {
            return [$"Папка не найдена: {Root}"];
        }

        if (!File.Exists(WinwsPath))
        {
            problems.Add(@"В папке bin нет winws.exe или winws2.exe");
        }

        if (!Directory.Exists(BinDir) || !Directory.EnumerateFiles(BinDir, "*.sys").Any())
        {
            problems.Add(@"В папке bin нет WinDivert*.sys");
        }

        if (!Directory.Exists(ListsDir))
        {
            problems.Add("Не найдена папка lists");
        }

        if (!File.Exists(ServiceBatPath))
        {
            problems.Add("Не найден service.bat");
        }

        return problems;
    }

    public IReadOnlyList<string> EnsureUserLists()
    {
        var created = new List<string>();
        if (!Directory.Exists(ListsDir))
        {
            return created;
        }

        foreach (var name in UserLists)
        {
            var path = Path.Combine(ListsDir, name);
            if (File.Exists(path))
            {
                continue;
            }

            try
            {
                TextFile.WriteUtf8(path, "# ZOC: пользовательский список пуст\n");
                created.Add(path);
            }
            catch (Exception)
            {
                // Не критично.
            }
        }

        return created;
    }

    public void EnsureReady()
    {
        if (!Directory.Exists(Root))
        {
            throw new ZapretException(
                $"Папка zapret не найдена: {Root}. Укажите её в настройках или скачайте zapret заново.");
        }

        var problems = Validate();
        if (problems.Count > 0)
        {
            throw new ZapretException(
                "В папке zapret не хватает файлов:\n"
                + string.Join("\n", problems.Select(item => "• " + item))
                + "\n\nСкачайте zapret заново кнопкой «Скачать и установить zapret» в настройках.");
        }

        EnsureUserLists();
    }

    // ------------------------------------------------------------- стратегии
    public IReadOnlyList<Strategy> GetStrategies() => EnumerateStrategies(includeTemporary: false);

    private IReadOnlyList<Strategy> EnumerateStrategies(bool includeTemporary)
    {
        if (!Directory.Exists(Root))
        {
            return Array.Empty<Strategy>();
        }

        CustomStrategy.Ensure(Root);

        return Directory
            .EnumerateFiles(Root, "*.bat", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith("service", StringComparison.OrdinalIgnoreCase))
            .Where(path => includeTemporary
                           || !Path.GetFileName(path).StartsWith("_zoc_", StringComparison.OrdinalIgnoreCase))
            .Select(path => new Strategy(Path.GetFileNameWithoutExtension(path), path))
            .OrderBy(item => item.Name, NaturalStringComparer.Instance)
            .ToList();
    }

    public Strategy FindStrategy(string name) =>
        EnumerateStrategies(includeTemporary: name.StartsWith("_zoc_", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ZapretException($"Стратегия «{name}» не найдена");

    public IReadOnlyList<string> GetStrategyArgs(string strategyName, GameFilter? gameFilter = null)
    {
        var strategy = FindStrategy(strategyName);
        var filter = gameFilter ?? GameFilterFile.Read(Root);
        var (tcp, udp) = filter.EffectiveRanges();
        var text = TextFile.ReadSmart(strategy.Path);

        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["~dp0"] = Root + "\\",
            ["~n0"] = strategy.Name,
            ["cd"] = Root,
            ["bin"] = BinDir + "\\",
            ["lists"] = ListsDir + "\\",
            ["lua"] = LuaDir + "\\",
            ["gamefiltertcp"] = tcp,
            ["gamefilterudp"] = udp,
        };

        foreach (Match match in SetRegex.Matches(text))
        {
            variables.TryAdd(match.Groups[1].Value, match.Groups[2].Value);
        }

        // В новых версиях zapret стратегии используют переменные, которые
        // вычисляет service.bat (режим YouTube WS). Подставляем их сами,
        // иначе команда службы остаётся с %YoutubeWSOptions% / %YoutubeWSProfile%.
        if (text.Contains("%YoutubeWS", StringComparison.OrdinalIgnoreCase))
        {
            AddYoutubeWsVariables(variables);
        }

        string? segment = null;
        foreach (var line in MergeContinuations(text))
        {
            var index = line.IndexOf("winws2.exe", StringComparison.OrdinalIgnoreCase);
            var length = "winws2.exe".Length;
            if (index < 0)
            {
                index = line.IndexOf("winws.exe", StringComparison.OrdinalIgnoreCase);
                length = "winws.exe".Length;
            }

            if (index >= 0)
            {
                segment = line[(index + length)..];
                break;
            }
        }

        if (segment is null)
        {
            throw new ZapretException($"В файле {Path.GetFileName(strategy.Path)} не найдена команда запуска winws.exe");
        }

        segment = Expand(segment, variables).TrimStart();
        if (segment.StartsWith('"'))
        {
            segment = segment[1..];
        }

        var args = new List<string>();
        foreach (var raw in Tokenize(segment))
        {
            var token = raw.Trim();
            if (token.Length == 0 || token == "^")
            {
                continue;
            }

            args.Add(ResolvePathToken(token));
        }

        // winws не стартует, если аргумент ссылается на отсутствующий файл.
        // В старых версиях zapret нет части .bin-файлов (например,
        // tls_clienthello_www_sferum_ru.bin в 1.10.2), поэтому такие
        // необязательные аргументы отбрасываем.
        args = args
            .Where(token =>
            {
                var index = token.IndexOf('=');
                if (index < 0)
                {
                    return true;
                }

                var value = token[(index + 1)..];
                return !IsMissingFileToken(value);
            })
            .ToList();

        var leftovers = args.Where(token => token.Contains('%')).ToList();
        if (leftovers.Count > 0)
        {
            throw new ZapretException(
                "Не удалось подставить переменные в команду стратегии: "
                + string.Join(", ", leftovers.Take(3)));
        }

        if (args.Count == 0)
        {
            throw new ZapretException($"Пустая команда запуска в {Path.GetFileName(strategy.Path)}");
        }

        return args;
    }

    public string PreviewCommand(string strategyName)
    {
        var args = GetStrategyArgs(strategyName);
        return Quote(ResolveWinwsPath(strategyName)) + " " + string.Join(" ", args.Select(Quote));
    }

    private static string Quote(string value) => value.Contains(' ') ? $"\"{value}\"" : value;

    private static IEnumerable<string> MergeContinuations(string text)
    {
        var lines = new List<string>();
        var buffer = string.Empty;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');

            if (buffer.Length > 0)
            {
                // В стратегиях zapret 2.0 между строками с "^" стоят пустые
                // строки. Их нельзя считать концом команды.
                if (line.Trim().Length == 0)
                {
                    continue;
                }

                line = buffer + " " + line.Trim();
                buffer = string.Empty;
            }
            else if (line.Trim().Length == 0)
            {
                continue;
            }

            if (line.TrimEnd().EndsWith('^'))
            {
                buffer = line.TrimEnd()[..^1];
                continue;
            }

            lines.Add(line);
        }

        if (buffer.Length > 0)
        {
            lines.Add(buffer);
        }

        return lines;
    }

    /// <summary>
    /// Переменные YouTube WS вычисляются в service.bat при вызове
    /// «load_youtube_ws». ZOC не запускает service.bat, поэтому повторяем
    /// ту же логику: читаем выбранный режим и подставляем аргументы профиля.
    /// </summary>
    private void AddYoutubeWsVariables(Dictionary<string, string> variables)
    {
        var servicePath = Path.Combine(Root, "service.bat");
        if (!File.Exists(servicePath))
        {
            return;
        }

        string text;
        try
        {
            text = TextFile.ReadSmart(servicePath);
        }
        catch (Exception)
        {
            return;
        }

        var optionsTemplate = ExtractSetValue(text, "YoutubeWSOptions");
        var profileTemplate = ExtractSetValue(text, "YoutubeWSProfile");
        if (string.IsNullOrWhiteSpace(optionsTemplate)
            || string.IsNullOrWhiteSpace(profileTemplate))
        {
            return;
        }

        var mode = ReadYoutubeWsMode();
        if (mode.Equals("disabled", StringComparison.OrdinalIgnoreCase))
        {
            variables["YoutubeWSOptions"] = string.Empty;
            variables["YoutubeWSProfile"] = string.Empty;
            return;
        }

        var actions = string.Empty;
        var extra = string.Empty;
        foreach (Match match in Regex.Matches(
                     text,
                     @"(?im)^\s*call\s+:youtube_ws_mode\s+(\S+)\s+""([^""]*)""(?:\s+""([^""]*)"")?"))
        {
            if (!match.Groups[1].Value.Equals(mode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            actions = match.Groups[2].Value;
            extra = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
            break;
        }

        var options = optionsTemplate.Replace(
            "%YoutubeWSExtra%",
            extra,
            StringComparison.OrdinalIgnoreCase).Trim();
        if (extra.Length > 0 && !optionsTemplate.Contains("%YoutubeWSExtra%", StringComparison.OrdinalIgnoreCase))
        {
            options = options.Length > 0 ? options + " " + extra : extra;
        }

        variables["YoutubeWSOptions"] = options;
        variables["YoutubeWSProfile"] = profileTemplate
            .Replace("%YoutubeWSActions%", actions, StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private string ReadYoutubeWsMode()
    {
        var path = Path.Combine(Root, "utils", "youtube_ws.enabled");
        if (!File.Exists(path))
        {
            return "ws-disorder";
        }

        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("mode=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = trimmed["mode=".Length..].Trim();
                if (value.Length > 0)
                {
                    return value;
                }
            }
        }
        catch (Exception)
        {
            // Читаем значение по умолчанию.
        }

        return "ws-disorder";
    }

    // ------------------------------------------------- YouTube WS / fakes
    /// <summary>Режимы YouTube WS, объявленные в service.bat.</summary>
    public IReadOnlyList<string> GetYoutubeWsModes()
    {
        var modes = new List<string>();
        var servicePath = Path.Combine(Root, "service.bat");
        if (File.Exists(servicePath))
        {
            try
            {
                var text = TextFile.ReadSmart(servicePath);
                foreach (Match match in Regex.Matches(
                             text,
                             @"(?im)^\s*call\s+:youtube_ws_mode\s+([a-z0-9-]+)"))
                {
                    var mode = match.Groups[1].Value;
                    if (!modes.Contains(mode, StringComparer.OrdinalIgnoreCase))
                    {
                        modes.Add(mode);
                    }
                }
            }
            catch (Exception)
            {
                // Нет доступа к service.bat — покажем стандартный набор.
            }
        }

        if (modes.Count == 0)
        {
            modes.AddRange(["disabled", "ws-fake", "ws-disorder", "ws-disorder2"]);
        }

        if (!modes.Contains("disabled", StringComparer.OrdinalIgnoreCase))
        {
            modes.Insert(0, "disabled");
        }

        return modes;
    }

    public string GetYoutubeWsMode() => ReadYoutubeWsMode();

    public void SetYoutubeWsMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return;
        }

        var normalized = mode.Trim();
        if (!GetYoutubeWsModes().Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            throw new ZapretException("Неизвестный режим YouTube WS: " + normalized);
        }

        Directory.CreateDirectory(UtilsDir);
        var path = Path.Combine(UtilsDir, "youtube_ws.enabled");
        File.WriteAllText(path, "mode=" + normalized + "\r\n", new UTF8Encoding(false));
    }

    /// <summary>Список неактивных fake-файлов в bin.</summary>
    public IReadOnlyList<string> GetFakeFiles()
    {
        if (!Directory.Exists(BinDir))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory
                .EnumerateFiles(BinDir, "*.bin", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => !string.IsNullOrWhiteSpace(name)
                               && !name!.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase))
                .Select(name => name!)
                .OrderBy(name => name, NaturalStringComparer.Instance)
                .ToList();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Имя fake-файла, совпадающего по хешу с активным (discord/game).</summary>
    public string GetActiveFake(string type)
    {
        var activePath = Path.Combine(
            BinDir,
            type.Equals("game", StringComparison.OrdinalIgnoreCase)
                ? "ACTIVE_GAME_UDP.bin"
                : "ACTIVE_DISCORD_UDP.bin");
        if (!File.Exists(activePath))
        {
            return string.Empty;
        }

        try
        {
            var activeHash = HashFile(activePath);
            foreach (var name in GetFakeFiles())
            {
                var candidate = Path.Combine(BinDir, name + ".bin");
                if (File.Exists(candidate)
                    && string.Equals(HashFile(candidate), activeHash, StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }
        }
        catch (Exception)
        {
            // Не удалось посчитать хеши — считаем, что совпадений нет.
        }

        return string.Empty;
    }

    /// <summary>Заменяет активный fake-файл выбранным, сохраняя резервную копию.</summary>
    public void ReplaceActiveFake(string type, string fakeName)
    {
        if (string.IsNullOrWhiteSpace(fakeName))
        {
            throw new ZapretException("Не выбран fake-файл для замены.");
        }

        var isGame = type.Equals("game", StringComparison.OrdinalIgnoreCase);
        var source = Path.Combine(BinDir, fakeName + ".bin");
        if (!File.Exists(source))
        {
            throw new ZapretException($"Fake-файл «{fakeName}.bin» не найден.");
        }

        var target = Path.Combine(
            BinDir,
            isGame ? "ACTIVE_GAME_UDP.bin" : "ACTIVE_DISCORD_UDP.bin");

        string? backup = null;
        if (File.Exists(target))
        {
            try
            {
                var backupDir = Path.Combine(AppPaths.DataDir, "backups");
                Directory.CreateDirectory(backupDir);
                backup = Path.Combine(
                    backupDir,
                    $"{(isGame ? "ACTIVE_GAME_UDP" : "ACTIVE_DISCORD_UDP")}-{DateTime.Now:yyyyMMdd-HHmmss}.bin");
                File.Copy(target, backup, overwrite: true);
            }
            catch (Exception)
            {
                backup = null;
                // Резервная копия не критична для замены.
            }
        }

        var temp = target + ".zoc-tmp";
        try
        {
            File.Copy(source, temp, overwrite: true);
            if (File.Exists(target))
            {
                File.Replace(temp, target, null);
            }
            else
            {
                File.Move(temp, target);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
                // Временный файл удалится при следующей попытке.
            }

            if (!File.Exists(target) && backup is not null && File.Exists(backup))
            {
                try
                {
                    File.Copy(backup, target, overwrite: true);
                }
                catch (Exception)
                {
                    // Ниже пробросим исходную ошибку.
                }
            }

            throw;
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? ExtractSetValue(string text, string name)
    {
        var pattern = @"(?im)^\s*set\s+""?" + Regex.Escape(name) + @"=(.*?)""?\s*$";
        string? best = null;
        foreach (Match match in Regex.Matches(text, pattern))
        {
            var value = match.Groups[1].Value;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            // Пропускаем строки вида set "Name=%Name% ...": это не шаблон,
            // а повторное присваивание уже готового значения.
            if (value.Contains("%" + name + "%", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (best is null || value.Length > best.Length)
            {
                best = value;
            }
        }

        return best;
    }

    private static string Expand(string text, IReadOnlyDictionary<string, string> variables)
    {
        if (variables.TryGetValue("~dp0", out var root))
        {
            text = text.Replace("%~dp0", root, StringComparison.OrdinalIgnoreCase);
        }

        for (var i = 0; i < 10; i++)
        {
            var expanded = VarRegex.Replace(text, match =>
                variables.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);

            if (expanded == text)
            {
                return text;
            }

            text = expanded;
        }

        return text;
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var character in text)
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(character) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(character);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static bool IsMissingFileToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        var path = value.StartsWith('@') ? value[1..] : value;
        var extension = Path.GetExtension(path);
        if (!extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".list", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            return !File.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string ResolvePathToken(string token)
    {
        var hasDrive = Regex.IsMatch(token, "^[A-Za-z]:");
        var bases = new[] { BinDir, ListsDir, Root };

        if (token.StartsWith('@'))
        {
            var relative = token[1..];
            if (!hasDrive)
            {
                foreach (var baseDir in new[] { Root, BinDir, ListsDir })
                {
                    var candidate = Path.Combine(baseDir, relative);
                    if (File.Exists(candidate))
                    {
                        return "@" + candidate;
                    }
                }
            }

            return token;
        }

        if (token.StartsWith("--", StringComparison.Ordinal) && token.Contains('='))
        {
            var index = token.IndexOf('=');
            var option = token[..index];
            var value = token[(index + 1)..];
            if (value.Length > 0 && !Regex.IsMatch(value, "^[A-Za-z]:") && !value.StartsWith('@'))
            {
                foreach (var baseDir in bases)
                {
                    var candidate = Path.Combine(baseDir, value);
                    if (File.Exists(candidate))
                    {
                        return $"{option}={candidate}";
                    }
                }
            }

            return token;
        }

        if (!hasDrive && !token.StartsWith('-'))
        {
            foreach (var baseDir in bases)
            {
                var candidate = Path.Combine(baseDir, token);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return token;
    }

    // ---------------------------------------------------------------- служба
    public Task<ServiceInfo> GetServiceAsync(CancellationToken cancellationToken = default) =>
        WinService.QueryAsync(ServiceName, cancellationToken);

    public async Task<ServiceInfo> GetWinDivertAsync(CancellationToken cancellationToken = default)
    {
        var service = await WinService.QueryAsync("WinDivert", cancellationToken).ConfigureAwait(false);
        return service.Installed ? service : await WinService.QueryAsync("WinDivert14", cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> GetInstalledStrategyAsync(CancellationToken cancellationToken = default) =>
        WinService.RegistryValueAsync(ServiceName, StrategyRegValue, cancellationToken);

    public Task<string?> GetInstalledImagePathAsync(CancellationToken cancellationToken = default) =>
        WinService.RegistryValueAsync(ServiceName, "ImagePath", cancellationToken);

    public Task<string> GetServiceStartTypeAsync(CancellationToken cancellationToken = default) =>
        WinService.StartTypeAsync(ServiceName, cancellationToken);

    public async Task SetServiceStartTypeAsync(
        string startType,
        CancellationToken cancellationToken = default)
    {
        await ProcessRunner.RunAsync(
                "sc.exe",
                ["config", ServiceName, "start=", startType],
                20,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }


    public async Task<ZapretStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var serviceTask = GetServiceAsync(cancellationToken);
        var windivertTask = GetWinDivertAsync(cancellationToken);
        var strategyTask = GetInstalledStrategyAsync(cancellationToken);
        var autostartTask = WinService.StartTypeAsync(ServiceName, cancellationToken);
        var imageTask = GetInstalledImagePathAsync(cancellationToken);

        await Task.WhenAll(serviceTask, windivertTask, strategyTask, autostartTask, imageTask).ConfigureAwait(false);

        string ipsetMode;
        int ipsetCount;
        try
        {
            (ipsetMode, ipsetCount) = Features.IpsetStatus(Root);
        }
        catch (Exception)
        {
            ipsetMode = string.Empty;
            ipsetCount = 0;
        }

        return new ZapretStatus(
            serviceTask.Result,
            strategyTask.Result,
            GetWinwsPids(),
            windivertTask.Result,
            WindowsNative.IsAdmin(),
            autostartTask.Result,
            GetVersion(),
            GameFilterFile.Read(Root),
            ipsetMode,
            ipsetCount,
            imageTask.Result);
    }

    /// <summary>
    /// zapret включает TCP timestamps перед установкой службы: часть стратегий
    /// использует параметр tcp_ts. Ошибку не считаем критичной.
    /// </summary>
    private static async Task EnableTcpTimestampsAsync(CancellationToken cancellationToken)
    {
        if (!WindowsNative.IsAdmin())
        {
            return;
        }

        try
        {
            await ProcessRunner.RunAsync(
                    "netsh",
                    ["interface", "tcp", "set", "global", "timestamps=enabled"],
                    20,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Настройка вспомогательная.
        }
    }

    private static async Task RemoveWinDivertDriversAsync(CancellationToken cancellationToken)
    {
        foreach (var driverName in new[] { "WinDivert", "WinDivert14" })
        {
            var driver = await WinService.QueryAsync(driverName, cancellationToken).ConfigureAwait(false);
            if (!driver.Installed)
            {
                continue;
            }

            await ProcessRunner.RunAsync("net", ["stop", driverName], 20, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await ProcessRunner.RunAsync("sc.exe", ["delete", driverName], 20, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            for (var i = 0; i < 10; i++)
            {
                if (!(await WinService.QueryAsync(driverName, cancellationToken).ConfigureAwait(false)).Installed)
                {
                    break;
                }

                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<string> InstallServiceAsync(string strategyName, CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException("Для установки службы нужны права администратора");
        }

        EnsureReady();
        var strategy = FindStrategy(strategyName);
        var args = GetStrategyArgs(strategy.Name);
        var winwsPath = ResolveWinwsPath(strategy.Name);
        var isWinws2 = Path.GetFileName(winwsPath)
            .Equals("winws2.exe", StringComparison.OrdinalIgnoreCase);

        await EnableTcpTimestampsAsync(cancellationToken).ConfigureAwait(false);

        await StopServiceAsync(ignoreErrors: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        await StopWinwsAsync(cancellationToken).ConfigureAwait(false);
        await DeleteServiceAsync(cancellationToken).ConfigureAwait(false);

        // Как и service.bat из zapret: удаляем прежний драйвер WinDivert.
        // Иначе winws/winws2 может сразу завершиться из-за несовпадения
        // версии уже запущенного драйвера с файлом из новой папки.
        await RemoveWinDivertDriversAsync(cancellationToken).ConfigureAwait(false);

        var absoluteArgs = AbsolutizeArgs(args);
        var attempts = new List<(string Label, IReadOnlyList<string> Args, bool Chdir)>();
        if (isWinws2)
        {
            // winws2 поддерживает --chdir и требует его для относительных
            // путей из профиля YouTube WS. Если не сработает — пробуем
            // абсолютные пути, затем вариант без --chdir.
            attempts.Add(("--chdir", args, true));
            attempts.Add(("абсолютные пути", absoluteArgs, false));
            attempts.Add(("без --chdir", args, false));
            attempts.Add(("абсолютные пути + --chdir", absoluteArgs, true));
        }
        else
        {
            // Старый winws.exe не понимает --chdir, поэтому запускаем как есть.
            attempts.Add(("стандартный запуск", args, false));
            attempts.Add(("абсолютные пути", absoluteArgs, false));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        foreach (var attempt in attempts)
        {
            var commandLine = Quote(winwsPath)
                              + (attempt.Chdir ? " --chdir " : " ")
                              + string.Join(" ", attempt.Args.Select(Quote));
            if (!seen.Add(commandLine))
            {
                continue;
            }

            try
            {
                await DeleteServiceAsync(cancellationToken).ConfigureAwait(false);
                await RemoveWinDivertDriversAsync(cancellationToken).ConfigureAwait(false);

                var create = await ProcessRunner.RunAsync(
                        "sc.exe",
                        ["create", ServiceName, "binPath=", commandLine, "DisplayName=", "zapret", "start=", "auto"],
                        30,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (create.ExitCode != 0)
                {
                    errors.Add($"{attempt.Label}: sc create: {create.Output}");
                    continue;
                }

                await ProcessRunner.RunAsync(
                        "sc.exe",
                        ["description", ServiceName, "Zapret DPI bypass software"],
                        20,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                var reg = await ProcessRunner.RunAsync(
                        "reg",
                        [
                            "add", $@"HKLM\System\CurrentControlSet\Services\{ServiceName}",
                            "/v", StrategyRegValue, "/t", "REG_SZ", "/d", strategy.Name, "/f",
                        ],
                        20,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (reg.ExitCode != 0)
                {
                    errors.Add($"{attempt.Label}: reg add: {reg.Output}");
                    continue;
                }

                await ProcessRunner.RunAsync(
                        "sc.exe",
                        ["start", ServiceName],
                        30,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                var info = await WinService
                    .WaitStateAsync(ServiceName, ["RUNNING", "STOPPED"], 12, cancellationToken)
                    .ConfigureAwait(false);

                if (info.Running)
                {
                    await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
                    info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
                }

                if (info.Running)
                {
                    return $"Служба zapret установлена со стратегией «{strategy.Name}» и запущена";
                }

                var exitMatch = Regex.Match(info.Raw, @"WIN32_EXIT_CODE\s*:\s*(\d+)");
                var exitCode = exitMatch.Success ? exitMatch.Groups[1].Value : "0";
                errors.Add($"{attempt.Label}: служба остановилась"
                           + (exitCode == "0" ? string.Empty : $", код {exitCode}")
                           + $", состояние {info.StateRu}");
            }
            catch (Exception ex)
            {
                errors.Add($"{attempt.Label}: {ex.Message}");
            }
        }

        throw new ZapretException(
            "Не удалось установить службу zapret ни одним способом.\n"
            + string.Join("\n", errors)
            + "\nПроверьте папку zapret, журнал Windows и антивирус.");
    }

    private static async Task DeleteServiceAsync(CancellationToken cancellationToken)
    {
        await ProcessRunner.RunAsync("sc.exe", ["delete", ServiceName], 20, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < 20; i++)
        {
            var current = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
            if (!current.Installed)
            {
                return;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private IReadOnlyList<string> AbsolutizeArgs(IReadOnlyList<string> args)
    {
        var result = new List<string>(args.Count);
        foreach (var arg in args)
        {
            var index = arg.IndexOf('=');
            if (index > 0)
            {
                var option = arg[..index];
                var value = arg[(index + 1)..];
                if (value.StartsWith('@'))
                {
                    var path = value[1..];
                    if (!Path.IsPathRooted(path))
                    {
                        var resolved = false;
                        foreach (var baseDir in new[] { BinDir, Root })
                        {
                            var candidate = Path.GetFullPath(Path.Combine(baseDir, path));
                            if (File.Exists(candidate))
                            {
                                result.Add(option + "=@" + candidate);
                                resolved = true;
                                break;
                            }
                        }

                        if (resolved)
                        {
                            continue;
                        }
                    }
                }
            }

            result.Add(arg);
        }

        return result;
    }

    public async Task<string> StartServiceAsync(CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException("Для запуска службы нужны права администратора");
        }

        var info = await GetServiceAsync(cancellationToken).ConfigureAwait(false);
        if (!info.Installed)
        {
            throw new ZapretException("Служба zapret не установлена");
        }

        if (info.Running)
        {
            return "Служба zapret уже работает";
        }

        EnsureUserLists();
        if (WinService.ProcessRunning("winws.exe") || WinService.ProcessRunning("winws2.exe"))
        {
            await StopWinwsAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnableTcpTimestampsAsync(cancellationToken).ConfigureAwait(false);
        await ProcessRunner.RunAsync("sc.exe", ["start", ServiceName], 30, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        info = await WinService.WaitStateAsync(ServiceName, ["RUNNING"], 20, cancellationToken).ConfigureAwait(false);
        if (info.Running)
        {
            await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
            info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
        }

        if (!info.Running)
        {
            if (info.State == "STOPPED")
            {
                await RemoveWinDivertDriversAsync(cancellationToken).ConfigureAwait(false);
                await ProcessRunner.RunAsync("sc.exe", ["start", ServiceName], 30, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                info = await WinService.WaitStateAsync(ServiceName, ["RUNNING"], 15, cancellationToken)
                    .ConfigureAwait(false);

                if (info.Running)
                {
                    await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
                    info = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!info.Running)
            {
                var exitMatch = Regex.Match(info.Raw, @"WIN32_EXIT_CODE\s*:\s*(\d+)");
                var exitCode = exitMatch.Success ? exitMatch.Groups[1].Value : "0";
                var exitText = exitCode == "0" ? string.Empty : $" Код выхода: {exitCode}.";
                throw new ZapretException(
                    $"Не удалось запустить службу: {info.StateRu}.{exitText} "
                    + "Проверьте папку zapret, журнал Windows и антивирус.");
            }
        }

        return "Служба zapret запущена";
    }

    public async Task<string> StopServiceAsync(
        bool ignoreErrors = false,
        CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin() && !ignoreErrors)
        {
            throw new ZapretException("Для остановки службы нужны права администратора");
        }

        var info = await GetServiceAsync(cancellationToken).ConfigureAwait(false);
        if (!info.Installed)
        {
            if (ignoreErrors)
            {
                return "Служба не установлена";
            }

            throw new ZapretException("Служба zapret не установлена");
        }

        if (info.Stopped)
        {
            return "Служба zapret уже остановлена";
        }

        await ProcessRunner.RunAsync("sc.exe", ["stop", ServiceName], 30, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        info = await WinService.WaitStateAsync(ServiceName, ["STOPPED"], 20, cancellationToken).ConfigureAwait(false);

        if (info.State is "STOP_PENDING" or "RUNNING")
        {
            await StopWinwsAsync(cancellationToken).ConfigureAwait(false);
            info = await WinService.WaitStateAsync(ServiceName, ["STOPPED"], 10, cancellationToken).ConfigureAwait(false);
        }

        if (info.State == "STOPPED")
        {
            return "Служба zapret остановлена";
        }

        if (ignoreErrors)
        {
            return "Служба не остановилась";
        }

        throw new ZapretException($"Не удалось остановить службу (состояние: {info.StateRu})");
    }

    public async Task<string> RestartServiceAsync(CancellationToken cancellationToken = default)
    {
        await StopServiceAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        return await StartServiceAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> RemoveServiceAsync(CancellationToken cancellationToken = default)
    {
        if (!WindowsNative.IsAdmin())
        {
            throw new ZapretException("Для удаления службы нужны права администратора");
        }

        var messages = new List<string>();
        var info = await GetServiceAsync(cancellationToken).ConfigureAwait(false);

        if (info.Installed)
        {
            messages.Add(await StopServiceAsync(ignoreErrors: true, cancellationToken: cancellationToken)
                .ConfigureAwait(false));

            await ProcessRunner.RunAsync("sc.exe", ["delete", ServiceName], 20, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            for (var i = 0; i < 20; i++)
            {
                if (!(await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false)).Installed)
                {
                    break;
                }

                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            }

            var after = await WinService.QueryAsync(ServiceName, cancellationToken).ConfigureAwait(false);
            if (after.Installed)
            {
                throw new ZapretException(
                    $"Служба zapret ещё удаляется (состояние: {after.StateRu}). Повторите через несколько секунд.");
            }

            messages.Add("Служба zapret удалена");
        }
        else
        {
            messages.Add("Служба zapret не была установлена");
        }

        await StopWinwsAsync(cancellationToken).ConfigureAwait(false);

        foreach (var windivert in new[] { "WinDivert", "WinDivert14" })
        {
            var driver = await WinService.QueryAsync(windivert, cancellationToken).ConfigureAwait(false);
            if (!driver.Installed)
            {
                continue;
            }

            await ProcessRunner.RunAsync("net", ["stop", windivert], 20, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await ProcessRunner.RunAsync("sc.exe", ["delete", windivert], 20, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        return string.Join("; ", messages);
    }

    // ------------------------------------------------ запуск без установки
    /// <summary>
    /// Проверяет, что стратегия действительно запускает winws и процесс
    /// не завершается сразу. Используется автоподбором перед установкой службы.
    /// </summary>
    public async Task<bool> StrategyStartsAsync(string strategyName, CancellationToken cancellationToken = default)
    {
        try
        {
            await StandaloneStartAsync(strategyName, cancellationToken: cancellationToken).ConfigureAwait(false);
            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            var running = GetWinwsPids().Count > 0;
            await StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);
            return running;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            try
            {
                await StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // winws уже завершился.
            }

            return false;
        }
    }

    public async Task<int> StandaloneStartAsync(
        string strategyName,
        GameFilter? gameFilter = null,
        CancellationToken cancellationToken = default)
    {
        var service = await GetServiceAsync(cancellationToken).ConfigureAwait(false);
        if (service.Running)
        {
            throw new ZapretException(
                "Служба zapret уже запущена. Остановите её, прежде чем запускать стратегию отдельно");
        }

        EnsureReady();
        var args = GetStrategyArgs(strategyName, gameFilter);
        await StopWinwsAsync(cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(AppPaths.LogsDir);
        var logPath = Path.Combine(AppPaths.LogsDir, "winws.log");

        var psi = new ProcessStartInfo
        {
            FileName = ResolveWinwsPath(strategyName),
            WorkingDirectory = BinDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in args)
        {
            psi.ArgumentList.Add(argument);
        }

        lock (_logGate)
        {
            try
            {
                _logWriter?.Dispose();
            }
            catch (Exception)
            {
                // Поток уже закрыт.
            }

            _logWriter = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            CloseLog();
            throw new ZapretException("Не удалось запустить winws.exe: " + ex.Message);
        }

        _standalone = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var started = DateTime.UtcNow;
        while ((DateTime.UtcNow - started).TotalSeconds < 6)
        {
            if (process.HasExited)
            {
                var tail = WinwsLogTail();
                CloseLog();
                throw new ZapretException(
                    $"winws.exe завершился с кодом {process.ExitCode}. "
                    + (tail.Length > 0 ? tail : "Смотрите data/logs/winws.log"));
            }

            if ((DateTime.UtcNow - started).TotalSeconds > 1.2)
            {
                break;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(700, cancellationToken).ConfigureAwait(false);
        if (process.HasExited)
        {
            var tail = WinwsLogTail();
            CloseLog();
            throw new ZapretException("winws.exe неожиданно завершился. " + tail);
        }

        return process.Id;
    }

    private void AppendLog(string? line)
    {
        if (line is null)
        {
            return;
        }

        try
        {
            lock (_logGate)
            {
                _logWriter?.WriteLine(line);
            }
        }
        catch (Exception)
        {
            // Лог не должен ломать запуск.
        }
    }

    public string WinwsLogTail(int lines = 8)
    {
        try
        {
            var path = Path.Combine(AppPaths.LogsDir, "winws.log");
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            return string.Join(
                "\n",
                File.ReadLines(path, Encoding.UTF8).TakeLast(lines)).Trim();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    public async Task<bool> StopWinwsAsync(CancellationToken cancellationToken = default)
    {
        var killedLegacy = await WinService.KillProcessAsync("winws.exe", cancellationToken).ConfigureAwait(false);
        var killedV2 = await WinService.KillProcessAsync("winws2.exe", cancellationToken).ConfigureAwait(false);
        var killed = killedLegacy && killedV2;

        if (_standalone is not null)
        {
            try
            {
                if (!_standalone.HasExited)
                {
                    _standalone.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Процесс уже завершился.
            }

            _standalone.Dispose();
            _standalone = null;
        }

        CloseLog();
        return killed;
    }

    private void CloseLog()
    {
        lock (_logGate)
        {
            try
            {
                _logWriter?.Dispose();
            }
            catch (Exception)
            {
                // Поток уже закрыт.
            }

            _logWriter = null;
        }
    }

    // ---------------------------------------------------------------- прочее
    public IReadOnlyList<int> GetWinwsPids()
    {
        var pids = WinService.ProcessPids("winws.exe")
            .Concat(WinService.ProcessPids("winws2.exe"))
            .Distinct()
            .OrderBy(pid => pid)
            .ToList();
        return pids;
    }

    public string GetVersion()
    {
        try
        {
            // Тег, записанный ZOC при установке, важнее LOCAL_VERSION:
            // у 2.0.0-rc/rc2 в service.bat до сих пор указан 1.10.4.
            var marker = Path.Combine(Root, AppPaths.ZapretVersionMarker);
            if (File.Exists(marker))
            {
                var tag = File.ReadAllText(marker).Trim();
                if (tag.Length > 0)
                {
                    return tag;
                }
            }

            var text = TextFile.ReadSmart(ServiceBatPath);
            var match = Regex.Match(text, @"LOCAL_VERSION=([\w.\-]+)");
            return match.Success ? match.Groups[1].Value : "неизвестна";
        }
        catch (Exception)
        {
            return "неизвестна";
        }
    }

    private sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var left = Regex.Split(x.ToLowerInvariant(), "(\\d+)");
            var right = Regex.Split(y.ToLowerInvariant(), "(\\d+)");

            for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                var a = left[i];
                var b = right[i];

                if (a.Length == 0 || b.Length == 0)
                {
                    continue;
                }

                int comparison;
                if (long.TryParse(a, out var numberA) && long.TryParse(b, out var numberB))
                {
                    comparison = numberA.CompareTo(numberB);
                }
                else
                {
                    comparison = string.Compare(a, b, StringComparison.Ordinal);
                }

                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return left.Length.CompareTo(right.Length);
        }
    }
}
