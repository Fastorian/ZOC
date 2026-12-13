using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public sealed record ProviderInfo(
    string Ip = "",
    string Asn = "",
    string Org = "",
    string City = "",
    string Country = "")
{
    public string Label => Asn.Length > 0 && Org.Length > 0
        ? $"{Asn} {Org}"
        : Org.Length > 0 ? Org : Asn.Length > 0 ? Asn : "Universal";
}

public sealed record AutoCandidate(
    int Split = 664,
    string Method = "multisplit",
    int SplitPos = 1,
    string Fooling = "ts",
    string Fake = "sferum",
    int Repeats = 8,
    string? Tag = null)
{
    public string Label
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Tag))
            {
                return Tag!;
            }

            var parts = new List<string> { Method, Split.ToString(CultureInfo.InvariantCulture) };
            if (Method == "multisplit")
            {
                parts.Add("pos=" + SplitPos.ToString(CultureInfo.InvariantCulture));
            }

            parts.Add("fake=" + Fake);
            parts.Add("fooling=" + Fooling);
            return string.Join(" · ", parts);
        }
    }
}

public sealed record AutoProbe(string Label, string Code, bool Ok, int Ms, string Note = "");

public sealed record AutoServiceResult(
    string Label,
    bool Ok,
    double Score,
    IReadOnlyList<AutoProbe> Details)
{
    public string Codes => string.Join(
        " ",
        Details.Select(item => $"{item.Label}={(item.Code.Length > 0 ? item.Code : "-")}"));
}

public sealed record AutoCandidateResult(
    AutoCandidate Candidate,
    IReadOnlyDictionary<string, AutoServiceResult> Services,
    double Score);

public sealed record AutoTuneResult(
    ProviderInfo Provider,
    IReadOnlyDictionary<string, AutoServiceResult> Baseline,
    IReadOnlyList<AutoCandidateResult> Candidates,
    AutoCandidate? Best,
    IReadOnlyDictionary<string, AutoServiceResult> Final,
    double FinalScore,
    double BaselineScore,
    string StrategyName,
    string ReportPath,
    bool IpBlock,
    bool RestoredOriginal)
{
    public bool Improved => FinalScore > BaselineScore || BaselineScore <= 0;
}

/// <summary>
/// Автоподбор стратегии под провайдера: определение ASN, генерация вариантов DPI-обхода,
/// проверка реальных сервисов и установка лучшего варианта.
/// </summary>
public static class AutoStrategyService
{
    private const string CandidateName = "_zoc_candidate";
    private const string AutoMarker = ":: ZOC Auto managed strategy";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = CreateClient();

    private static readonly Regex GoogleRuleRegex = new(
        "--filter-tcp=443 --hostlist(?:-domains)?=\"%LISTS%list-google\\.txt\"[^\\n]*?--new \\^",
        RegexOptions.Compiled);

    private static readonly Regex InvalidNameChars = new(@"[<>:""/\\|?*]+", RegexOptions.Compiled);
    private static readonly Regex SpacesRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex OrgRegex = new(@"^(AS\d+)\s+(.*)$", RegexOptions.Compiled);

    private static readonly (string Service, string Label, string Url, bool Strict, bool Head)[] Jobs =
    [
        ("YouTube", "YouTube page", "https://www.youtube.com/", true, true),
        ("YouTube", "YouTube Shorts", "https://www.youtube.com/shorts/Pc-wm5TdO8s", true, true),
        ("YouTube", "YouTube CDN", "https://redirector.googlevideo.com/generate_204", true, true),
        ("Discord", "Discord API", "https://discord.com/api/v10/gateway", true, true),
        ("Discord", "Discord CDN", "https://cdn.discordapp.com/embed/avatars/0.png", true, true),
        ("Discord", "Discord voice", "https://discord.com/api/v10/voice/regions", false, true),
        ("Twitch", "Twitch page", "https://www.twitch.tv/", false, false),
        ("Twitch", "Twitch GQL", "https://gql.twitch.tv/", false, true),
        ("Twitch", "Twitch CDN", "https://static.twitchcdn.net/", false, true),
        ("Steam", "Steam store", "https://store.steampowered.com/", false, false),
        ("Steam", "Steam CDN", "https://cdn.akamai.steamstatic.com/steam/apps/730/header.jpg", true, true),
    ];

    private static readonly string[] ServiceOrder = ["YouTube", "Discord", "Twitch", "Steam"];

    private static readonly JsonSerializerOptions ReportOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<ProviderInfo> DetectProviderAsync(CancellationToken cancellationToken = default)
    {
        var ipInfo = await TryIpInfoAsync(cancellationToken).ConfigureAwait(false);
        if (ipInfo is not null)
        {
            return ipInfo;
        }

        return await TryIpWhoIsAsync(cancellationToken).ConfigureAwait(false) ?? new ProviderInfo();
    }

    private static async Task<ProviderInfo?> TryIpInfoAsync(CancellationToken cancellationToken)
    {
        try
        {
            var url = "https://ipinfo.io/json?nocache="
                      + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            using var document = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                return null;
            }

            var root = document.RootElement;
            var org = ReadString(root, "org");
            var ip = ReadString(root, "ip");
            if (org.Length == 0 && ip.Length == 0)
            {
                return null;
            }

            var asn = string.Empty;
            var name = org;
            var match = OrgRegex.Match(org);
            if (match.Success)
            {
                asn = match.Groups[1].Value;
                name = match.Groups[2].Value.Trim();
            }

            return new ProviderInfo(
                ip,
                asn,
                name,
                ReadString(root, "city"),
                ReadString(root, "country"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<ProviderInfo?> TryIpWhoIsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync("https://ipwho.is/", cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                return null;
            }

            var root = document.RootElement;
            if (root.TryGetProperty("success", out var success)
                && success.ValueKind == JsonValueKind.False)
            {
                return null;
            }

            var asn = string.Empty;
            var org = string.Empty;
            if (root.TryGetProperty("connection", out var connection)
                && connection.ValueKind == JsonValueKind.Object)
            {
                if (connection.TryGetProperty("asn", out var asnValue))
                {
                    if (asnValue.ValueKind == JsonValueKind.Number && asnValue.TryGetInt32(out var number))
                    {
                        asn = "AS" + number.ToString(CultureInfo.InvariantCulture);
                    }
                    else if (asnValue.ValueKind == JsonValueKind.String)
                    {
                        asn = (asnValue.GetString() ?? string.Empty).Trim();
                    }
                }

                org = ReadString(connection, "org");
                if (org.Length == 0)
                {
                    org = ReadString(connection, "isp");
                }
            }

            var ip = ReadString(root, "ip");
            if (ip.Length == 0 && asn.Length == 0 && org.Length == 0)
            {
                return null;
            }

            return new ProviderInfo(
                ip,
                asn,
                org,
                ReadString(root, "city"),
                ReadString(root, "country_code"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var response = await Client
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await JsonDocument
                .ParseAsync(stream, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static async Task<AutoTuneResult> RunAsync(
        ZapretService zapret,
        ProviderInfo provider,
        Action<string, string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (!zapret.IsValid)
        {
            throw new ZapretException("Папка zapret не настроена");
        }

        var root = zapret.Root;
        var ct = cancellationToken;

        var isWinws2 = File.Exists(Path.Combine(root, "bin", "winws2.exe"))
                       && !File.Exists(Path.Combine(root, "bin", "winws.exe"));

        var original = await zapret.GetInstalledStrategyAsync(ct).ConfigureAwait(false);
        var hasOriginal = !string.IsNullOrWhiteSpace(original)
                          && File.Exists(Path.Combine(root, original + ".bat"));
        var originalFilter = GameFilterFile.Read(root);
        var service = await zapret.GetServiceAsync(ct).ConfigureAwait(false);
        var serviceWasRunning = service.Installed && service.Running;

        log?.Invoke(
            $"Провайдер: {provider.Label}"
            + (provider.City.Length > 0 ? $" · {provider.City}, {provider.Country}" : string.Empty),
            "ok");
        log?.Invoke($"Исходная стратегия: {(hasOriginal ? original : "нет")}", "muted");
        log?.Invoke(
            $"Game Filter: {originalFilter.ModeRu}; на время подбора включим TCP+UDP.",
            "muted");

        var candidatePath = Path.Combine(root, CandidateName + ".bat");
        var installedFinal = false;
        var restored = false;
        var finalName = string.Empty;
        byte[]? originalBytes = null;

        void RestoreOriginalFile()
        {
            if (originalBytes is null || !hasOriginal)
            {
                return;
            }

            try
            {
                File.WriteAllBytes(Path.Combine(root, original! + ".bat"), originalBytes);
            }
            catch (Exception)
            {
                // Файл стратегии мог быть занят.
            }
        }

        async Task<bool> TryRestoreWorkingServiceAsync()
        {
            try
            {
                if (hasOriginal)
                {
                    RestoreOriginalFile();
                    await zapret.InstallServiceAsync(original!, CancellationToken.None).ConfigureAwait(false);
                    finalName = original!;
                    return true;
                }

                if (File.Exists(Path.Combine(root, "general.bat")))
                {
                    await zapret.InstallServiceAsync("general", CancellationToken.None).ConfigureAwait(false);
                    finalName = "general";
                    return true;
                }

                if (serviceWasRunning)
                {
                    await zapret.StartServiceAsync(CancellationToken.None).ConfigureAwait(false);
                    return true;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("Не удалось вернуть службу: " + ex.Message, "warn");
            }

            return false;
        }
        var baseline = new Dictionary<string, AutoServiceResult>(StringComparer.OrdinalIgnoreCase);
        var tested = new List<AutoCandidateResult>();
        AutoCandidate? best = null;
        var bestScore = -1.0;
        var final = new Dictionary<string, AutoServiceResult>(StringComparer.OrdinalIgnoreCase);
        var baselineScore = 0.0;
        var finalScore = 0.0;
        var ipBlock = false;

        try
        {
            try
            {
                GameFilterFile.Save(
                    root,
                    new GameFilter { Mode = "all", Tcp = originalFilter.Tcp, Udp = originalFilter.Udp });
            }
            catch (Exception ex)
            {
                log?.Invoke("Game Filter не изменён: " + ex.Message, "warn");
            }

            if (service.Running)
            {
                try
                {
                    await zapret.StopServiceAsync(ignoreErrors: true, cancellationToken: ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log?.Invoke("Служба не остановилась: " + ex.Message, "warn");
                }
            }

            await zapret.StopWinwsAsync(ct).ConfigureAwait(false);

            log?.Invoke("Проверяю исходную стратегию…", "muted");
            try
            {
                baseline = await EvaluateAsync(zapret, hasOriginal ? original : null, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log?.Invoke("Исходную стратегию проверить не удалось: " + ex.Message, "warn");
                baseline = new Dictionary<string, AutoServiceResult>(StringComparer.OrdinalIgnoreCase);
            }

            baselineScore = Score(baseline);
            if (baseline.Count > 0)
            {
                log?.Invoke("Было: " + FormatServices(baseline), "muted");
            }

            var candidates = isWinws2
                ? CandidateV2Files(root, original, includeOriginal: baselineScore <= 0)
                : CandidateVariants();
            if (candidates.Count == 0)
            {
                throw new ZapretException(
                    "В папке zapret 2.0 не найдены подходящие стратегии general*.bat для автоподбора.");
            }


            for (var index = 0; index < candidates.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = candidates[index];
                log?.Invoke($"[{index + 1}/{candidates.Count}] {candidate.Label}…", "info");

                Dictionary<string, AutoServiceResult> results;
                try
                {
                    if (isWinws2)
                    {
                        await zapret.StandaloneStartAsync(candidate.Tag!, cancellationToken: ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        WriteCandidate(root, provider, candidate);
                        await zapret.StandaloneStartAsync(CandidateName, cancellationToken: ct)
                            .ConfigureAwait(false);
                    }
                    await Task.Delay(1100, ct).ConfigureAwait(false);
                    if (zapret.GetWinwsPids().Count == 0)
                    {
                        log?.Invoke(
                            $"Кандидат {candidate.Label}: winws завершился сразу, вариант пропущен.",
                            "warn");
                        results = new Dictionary<string, AutoServiceResult>(StringComparer.OrdinalIgnoreCase);
                    }
                    else
                    {
                        results = await CheckServicesAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"Кандидат {candidate.Label}: {ex.Message}", "warn");
                    results = new Dictionary<string, AutoServiceResult>(StringComparer.OrdinalIgnoreCase);
                }
                finally
                {
                    try
                    {
                        await zapret.StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // winws мог уже завершиться.
                    }
                }

                var score = Score(results);
                tested.Add(new AutoCandidateResult(candidate, results, score));
                log?.Invoke(
                    $"[{index + 1}/{candidates.Count}] {candidate.Label}: {score:F0} — "
                    + FormatServices(results),
                    "muted");

                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }

                var youtubeOk = results.TryGetValue("YouTube", out var youtube) && youtube.Ok;
                var discordOk = results.TryGetValue("Discord", out var discord) && discord.Ok;
                if (youtubeOk && discordOk && score >= 80)
                {
                    log?.Invoke("Найден вариант с рабочими YouTube и Discord.", "ok");
                    break;
                }
            }

            if (best is null)
            {
                throw new ZapretException("Ни один вариант не удалось проверить");
            }

            log?.Invoke("Устанавливаю лучшую стратегию…", "info");
            var plannedName = StrategyName(provider);
            if (hasOriginal && original!.Equals(plannedName, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    originalBytes = File.ReadAllBytes(Path.Combine(root, original + ".bat"));
                }
                catch (Exception)
                {
                    originalBytes = null;
                }
            }

            var (_, name) = isWinws2
                ? WriteV2Final(root, provider, best)
                : WriteFinal(root, provider, best);
            finalName = name;
            log?.Invoke($"Лучший вариант: {best.Label} → {finalName}", "ok");

            var finalStarts = await zapret.StrategyStartsAsync(finalName, ct).ConfigureAwait(false);
            if (!finalStarts)
            {
                log?.Invoke(
                    "Подобранная стратегия не запустилась на этой версии zapret — возвращаю рабочую.",
                    "warn");
                if (!await TryRestoreWorkingServiceAsync().ConfigureAwait(false))
                {
                    throw new ZapretException(
                        "Подобранная стратегия не запускается, а вернуть рабочую службу не удалось.");
                }

                installedFinal = true;
                restored = true;
                SaveFilter(root, originalFilter);
            }
            else
            {
                try
                {
                    await zapret.InstallServiceAsync(finalName, ct).ConfigureAwait(false);
                    installedFinal = true;
                }
                catch (Exception ex)
                {
                    log?.Invoke("Не удалось установить подобранную стратегию: " + ex.Message, "warn");
                    if (!await TryRestoreWorkingServiceAsync().ConfigureAwait(false))
                    {
                        throw;
                    }

                    installedFinal = true;
                    restored = true;
                    SaveFilter(root, originalFilter);
                }
            }

            await Task.Delay(1200, ct).ConfigureAwait(false);
            final = await CheckServicesAsync(ct).ConfigureAwait(false);
            finalScore = Score(final);
            ipBlock = DetectIpBlock(final);
            log?.Invoke("После установки: " + FormatServices(final), "ok");

            if (!restored && hasOriginal && finalScore <= baselineScore && baselineScore > 0)
            {
                log?.Invoke("Итог не лучше исходного — возвращаю прежнюю стратегию.", "warn");
                RestoreOriginalFile();
                await zapret.InstallServiceAsync(original!, CancellationToken.None).ConfigureAwait(false);
                installedFinal = true;
                finalName = original!;
                final = await CheckServicesAsync(CancellationToken.None).ConfigureAwait(false);
                finalScore = Score(final);
                ipBlock = DetectIpBlock(final);
                SaveFilter(root, originalFilter);
                restored = true;
            }

            var reportPath = WriteReport(
                provider,
                baseline,
                tested,
                best,
                final,
                baselineScore,
                finalScore,
                ipBlock,
                restored);

            return new AutoTuneResult(
                provider,
                baseline,
                tested,
                best,
                final,
                finalScore,
                baselineScore,
                finalName,
                reportPath,
                ipBlock,
                restored);
        }
        catch
        {
            try
            {
                await zapret.StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // winws мог уже завершиться.
            }

            try
            {
                if (!installedFinal)
                {
                    if (hasOriginal)
                    {
                        RestoreOriginalFile();
                        await zapret.InstallServiceAsync(original!, CancellationToken.None).ConfigureAwait(false);
                    }
                    else if (serviceWasRunning)
                    {
                        await zapret.StartServiceAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("Не удалось вернуть службу: " + ex.Message, "warn");
            }

            SaveFilter(root, originalFilter);
            throw;
        }
        finally
        {
            try
            {
                if (File.Exists(candidatePath))
                {
                    File.Delete(candidatePath);
                }
            }
            catch (Exception)
            {
                // Временный файл не критичен.
            }
        }
    }

    public static IReadOnlyList<AutoCandidate> CandidateVariants()
    {
        var variants = new List<AutoCandidate>
        {
            new(),
            new(Split: 652),
            new(Split: 676),
            new(Split: 664, Fake: "google"),
            new(Split: 664, Fake: "stun"),
            new(Split: 664, Fooling: "md5sig"),
            new(Split: 664, Fooling: "badseq"),
            new(Split: 660),
            new(Method: "split2"),
            new(Method: "disorder"),
            new(Method: "hostfakesplit"),
            new(Method: "fake", Repeats: 6),
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return variants
            .Where(item => seen.Add(
                $"{item.Method}|{item.Split}|{item.SplitPos}|{item.Fooling}|{item.Fake}|{item.Repeats}"))
            .ToList();
    }

    public static string BuildStrategyText(ProviderInfo provider, AutoCandidate candidate, string? root = null)
    {
        var text = CustomStrategy.Template;
        text = text.Replace(
            ":: Zapret GUI: игры + Discord + YouTube + Twitch",
            $":: ZOC Auto: {provider.Label} · {candidate.Label}",
            StringComparison.Ordinal);
        text = text.Replace(CustomStrategy.ManagedMarker, AutoMarker, StringComparison.Ordinal);

        if (!GoogleRuleRegex.IsMatch(text))
        {
            throw new ZapretException("Не найдено правило list-google в шаблоне стратегии");
        }

        return GoogleRuleRegex.Replace(text, YouTubeRule(candidate, root), 1);
    }

    public static string WriteCandidate(string root, ProviderInfo provider, AutoCandidate candidate)
    {
        CustomStrategy.Ensure(root);
        var path = Path.Combine(root, CandidateName + ".bat");
        TextFile.WriteUtf8(path, BuildStrategyText(provider, candidate, root));
        return path;
    }

    public static (string Path, string Name) WriteFinal(
        string root,
        ProviderInfo provider,
        AutoCandidate candidate)
    {
        CustomStrategy.Ensure(root);
        var name = StrategyName(provider);
        var path = Path.Combine(root, name + ".bat");
        TextFile.WriteUtf8(path, BuildStrategyText(provider, candidate, root));
        return (path, name);
    }

    private static IReadOnlyList<AutoCandidate> CandidateV2Files(
        string root,
        string? original,
        bool includeOriginal)
    {
        var preferred = new[]
        {
            "general",
            "general (ALT2)",
            "general (ALT4)",
            "general (ALT6)",
            "general (ALT7)",
            "general (ALT9)",
            "general (ALT10)",
            "general (ALT11)",
            "general (ALT12)",
            "general (ALT13)",
            "general (ALT14)",
            "general (FAKE TLS AUTO)",
            "general (FAKE TLS AUTO ALT)",
            "general (EXP)",
            "general (SIMPLE FAKE ALT2)",
        };

        var files = new List<(string Name, string Text)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "general*.bat", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Contains("ZOC Auto", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = TextFile.ReadSmart(path);
                if (!text.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase)
                    || !text.Contains("--lua-desync=", StringComparison.Ordinal)
                    || !text.Contains("--name=\"Youtube\"", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                files.Add((name, text));
            }
        }
        catch (Exception)
        {
            return Array.Empty<AutoCandidate>();
        }

        var byName = files
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var result = new List<AutoCandidate>();
        var signatures = new HashSet<string>(StringComparer.Ordinal);

        void Add(string name)
        {
            if (!byName.TryGetValue(name, out var file))
            {
                return;
            }

            if (!includeOriginal
                && original is not null
                && string.Equals(name, original, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var signature = string.Join(
                "\n",
                file.Text.Split('\n')
                    .Where(line => line.Contains("--lua-desync=", StringComparison.Ordinal))
                    .Select(line => line.Trim()));
            if (!signatures.Add(signature))
            {
                return;
            }

            result.Add(new AutoCandidate(Method: "winws2", Tag: name));
        }

        foreach (var name in preferred)
        {
            Add(name);
        }

        foreach (var name in byName.Keys.OrderBy(item => item, StringComparer.CurrentCultureIgnoreCase))
        {
            Add(name);
        }

        return result.Take(14).ToList();
    }

    private static (string Path, string Name) WriteV2Final(
        string root,
        ProviderInfo provider,
        AutoCandidate candidate)
    {
        var sourceName = candidate.Tag
                         ?? throw new ZapretException("Не выбрана стратегия zapret 2.0.");
        var sourcePath = Path.Combine(root, sourceName + ".bat");
        if (!File.Exists(sourcePath))
        {
            throw new ZapretException($"Стратегия <{sourceName}> для zapret 2.0 не найдена.");
        }

        var text = TextFile.ReadSmart(sourcePath);
        var marker = ":: ZOC Auto managed strategy (winws2)"
                     + Environment.NewLine
                     + ":: Based on " + sourceName;
        var echoIndex = text.IndexOf("@echo off", StringComparison.OrdinalIgnoreCase);
        text = echoIndex >= 0
            ? text.Insert(echoIndex + "@echo off".Length, Environment.NewLine + marker)
            : marker + Environment.NewLine + text;

        var name = StrategyName(provider);
        var path = Path.Combine(root, name + ".bat");
        TextFile.WriteUtf8(path, text);
        return (path, name);
    }


    public static string StrategyName(ProviderInfo provider)
    {
        var label = provider.Label.Length > 0 ? provider.Label : "Universal";
        label = InvalidNameChars.Replace(label, string.Empty);
        label = SpacesRegex.Replace(label, " ").Trim();
        if (label.Length > 70)
        {
            label = label[..70].TrimEnd();
        }

        return $"ZOC Auto ({label})";
    }

    private static async Task<Dictionary<string, AutoServiceResult>> EvaluateAsync(
        ZapretService zapret,
        string? strategy,
        CancellationToken cancellationToken)
    {
        try
        {
            if (strategy is not null)
            {
                await zapret.StandaloneStartAsync(strategy, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await zapret.StopWinwsAsync(cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(1100, cancellationToken).ConfigureAwait(false);
            return await CheckServicesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await zapret.StopWinwsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // winws мог уже завершиться.
            }
        }
    }

    private static async Task<Dictionary<string, AutoServiceResult>> CheckServicesAsync(
        CancellationToken cancellationToken)
    {
        var probes = new AutoProbe[Jobs.Length];
        using var gate = new SemaphoreSlim(3, 3);
        var tasks = Jobs
            .Select(async (job, index) =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    probes[index] = await ProbeWithRetryAsync(job, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            })
            .ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var results = new Dictionary<string, AutoServiceResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in ServiceOrder)
        {
            var details = Jobs
                .Select((job, index) => (job, probe: probes[index]))
                .Where(item => item.job.Service == service)
                .Select(item => item.probe)
                .ToList();

            // Корень static.twitchcdn.net периодически отвечает таймаутом сам по себе;
            // для Twitch достаточно страницы и GQL, CDN остаётся в отчёте.
            var required = service == "Twitch"
                ? details
                    .Where(item => !item.Label.Contains("CDN", StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : details;

            var ok = required.Count > 0 && required.All(item => item.Ok);
            var weight = service switch
            {
                "YouTube" => 40.0,
                "Discord" => 30.0,
                "Twitch" => 15.0,
                "Steam" => 15.0,
                _ => 0.0,
            };

            results[service] = new AutoServiceResult(service, ok, ok ? weight : 0, details);
        }

        return results;
    }

    private static async Task<AutoProbe> ProbeWithRetryAsync(
        (string Service, string Label, string Url, bool Strict, bool Head) job,
        CancellationToken cancellationToken)
    {
        var first = await ProbeAsync(job.Label, job.Url, job.Strict, job.Head, cancellationToken)
            .ConfigureAwait(false);
        if (first.Ok || cancellationToken.IsCancellationRequested)
        {
            return first;
        }

        var transient = first.Code == "000" || first.Code.StartsWith('5');
        if (!transient)
        {
            return first;
        }

        try
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return first;
        }

        return await ProbeAsync(job.Label, job.Url, job.Strict, job.Head, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<AutoProbe> ProbeAsync(
        string label,
        string url,
        bool strict,
        bool head,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");
            // Каждый вариант проверяем на новом соединении: иначе остаётся TLS-сессия
            // от предыдущей стратегии и результат относится не к текущему кандидату.
            request.Headers.ConnectionClose = true;

            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            stopwatch.Stop();
            var code = (int)response.StatusCode;
            var ok = strict ? code is >= 200 and < 400 : code is >= 100 and < 500;
            return new AutoProbe(label, code.ToString(CultureInfo.InvariantCulture), ok, Elapsed(stopwatch));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AutoProbe(label, "000", false, Elapsed(stopwatch), "таймаут");
        }
        catch (Exception ex)
        {
            var note = ex.Message.Length > 120 ? ex.Message[..120] : ex.Message;
            return new AutoProbe(label, "000", false, Elapsed(stopwatch), note);
        }
    }

    private static int Elapsed(Stopwatch stopwatch)
    {
        stopwatch.Stop();
        return (int)stopwatch.ElapsedMilliseconds;
    }

    private static double Score(IReadOnlyDictionary<string, AutoServiceResult> results) =>
        Math.Round(results.Values.Sum(item => item.Score), 1);

    private static string FormatServices(IReadOnlyDictionary<string, AutoServiceResult> results) =>
        results.Count == 0
            ? "нет данных"
            : string.Join(
                "; ",
                results.Select(item => $"{item.Key}: {(item.Value.Ok ? "OK" : "FAIL")} ({item.Value.Codes})"));

    private static bool DetectIpBlock(IReadOnlyDictionary<string, AutoServiceResult> results)
    {
        if (!results.TryGetValue("YouTube", out var youtube) || youtube.Details.Count == 0)
        {
            return false;
        }

        var pageOk = youtube.Details.Any(item =>
            item.Label.Contains("page", StringComparison.OrdinalIgnoreCase) && item.Ok);
        var cdn = youtube.Details.FirstOrDefault(item =>
            item.Label.Contains("cdn", StringComparison.OrdinalIgnoreCase));
        return pageOk && cdn is not null && !cdn.Ok;
    }

    private static string YouTubeRule(AutoCandidate candidate, string? root = null)
    {
        const string prefix =
            "--filter-tcp=443 --hostlist-domains=\"%LISTS%list-google.txt\" --ip-id=zero ";
        var badseq = candidate.Fooling == "badseq"
            ? "--dpi-desync-badseq-increment=1000 "
            : string.Empty;
        var common =
            $"--dpi-desync-fooling={candidate.Fooling} --dpi-desync-repeats={candidate.Repeats} {badseq}";

        switch (candidate.Method)
        {
            case "multisplit":
            {
                var (pattern, fakes) = FakeArgs(candidate.Fake, root);
                return $"{prefix}--dpi-desync=fake,multisplit "
                       + $"--dpi-desync-split-seqovl={candidate.Split} "
                       + $"--dpi-desync-split-pos={candidate.SplitPos} {common}{pattern}{fakes} --new ^";
            }

            case "split2":
            {
                var (_, fakes) = FakeArgs(candidate.Fake, root);
                return $"{prefix}--dpi-desync=fake,split2 "
                       + $"--dpi-desync-split-pos={candidate.SplitPos} {common}{fakes} --new ^";
            }

            case "disorder":
                return $"{prefix}--dpi-desync=disorder "
                       + $"--dpi-desync-split-pos={candidate.SplitPos} {common}--new ^";

            case "hostfakesplit":
                return $"{prefix}--dpi-desync=hostfakesplit "
                       + "--dpi-desync-fooling=ts "
                       + "--dpi-desync-hostfakesplit-mod=host=www.google.com --new ^";

            default:
            {
                var (_, fakes) = FakeArgs(candidate.Fake, root);
                return $"{prefix}--dpi-desync=fake {common}{fakes} --new ^";
            }
        }
    }

    private static (string Pattern, string Fakes) FakeArgs(string fake, string? root = null)
    {
        const string googlePattern =
            "--dpi-desync-split-seqovl-pattern=\"%BIN%tls_clienthello_www_google_com.bin\" ";
        const string googleFake =
            "--dpi-desync-fake-tls=\"%BIN%tls_clienthello_www_google_com.bin\"";
        const string sferumPattern =
            "--dpi-desync-split-seqovl-pattern=\"%BIN%tls_clienthello_www_sferum_ru.bin\" ";
        const string stunPattern =
            "--dpi-desync-split-seqovl-pattern=\"%BIN%stun.bin\" ";
        const string stunFakes =
            "--dpi-desync-fake-tls=\"%BIN%stun2.bin\" --dpi-desync-fake-tls=\"%BIN%stun.bin\"";
        const string sferumFakes =
            "--dpi-desync-fake-tls=\"%BIN%stun2.bin\" "
            + "--dpi-desync-fake-tls=\"%BIN%tls_clienthello_www_sferum_ru.bin\"";

        // В старых версиях zapret (например, 1.10.2) нет части .bin-файлов.
        // Берём только те, что реально лежат в bin выбранной версии.
        bool Exists(string name) =>
            root is null || File.Exists(Path.Combine(root, "bin", name));

        var hasSferum = Exists("tls_clienthello_www_sferum_ru.bin");
        var hasGoogle = Exists("tls_clienthello_www_google_com.bin");
        var pattern = hasSferum ? sferumPattern : hasGoogle ? googlePattern : stunPattern;
        var defaultFakes = hasSferum ? sferumFakes : hasGoogle ? googleFake : stunFakes;

        return fake switch
        {
            "google" when hasGoogle => (googlePattern, googleFake),
            "stun" => (pattern, stunFakes),
            _ => (pattern, defaultFakes),
        };
    }

    private static string WriteReport(
        ProviderInfo provider,
        IReadOnlyDictionary<string, AutoServiceResult> baseline,
        IReadOnlyList<AutoCandidateResult> candidates,
        AutoCandidate best,
        IReadOnlyDictionary<string, AutoServiceResult> final,
        double baselineScore,
        double finalScore,
        bool ipBlock,
        bool restored)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var payload = new
        {
            date = stamp,
            provider = new
            {
                ip = provider.Ip,
                asn = provider.Asn,
                org = provider.Org,
                city = provider.City,
                country = provider.Country,
            },
            baseline_score = baselineScore,
            final_score = finalScore,
            ip_block = ipBlock,
            restored_original = restored,
            baseline = ToReport(baseline),
            candidates = candidates.Select(item => new
            {
                candidate = item.Candidate.Label,
                score = item.Score,
                services = ToReport(item.Services),
            }),
            best = best.Label,
            final = ToReport(final),
        };

        Directory.CreateDirectory(AppPaths.ResultsDir);
        var path = Path.Combine(AppPaths.ResultsDir, $"auto_strategy_{stamp}.json");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(payload, ReportOptions),
            new UTF8Encoding(false));
        return path;
    }

    private static Dictionary<string, object> ToReport(
        IReadOnlyDictionary<string, AutoServiceResult> results) =>
        results.ToDictionary(
            item => item.Key,
            item => (object)new { ok = item.Value.Ok, codes = item.Value.Codes });

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static void SaveFilter(string root, GameFilter filter)
    {
        try
        {
            GameFilterFile.Save(root, filter);
        }
        catch (Exception)
        {
            // Возврат фильтра — вспомогательное действие.
        }
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
