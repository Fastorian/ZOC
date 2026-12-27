using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zoc.Core;

/// <summary>
/// Загружает и кеширует каталог кооперативных модов с coopanything.app.
/// Сайт отдаёт данные в data/recomps.js, поэтому разбираем присваивание
/// window.RECOMPOS = [...] как JSON.
/// </summary>
public sealed class CoopCatalogService
{
    public const string CatalogUrl = "https://coopanything.app/data/recomps.js";

    // Основной источник — CDN с актуальным снимком каталога. Сайт
    // coopanything.app периодически отвечает слишком медленно.
    private static readonly string[] CatalogUrls =
    {
        "https://cdn.jsdelivr.net/gh/cranebeaker/coopanything-site@main/data/recomps.js",
        "https://raw.githubusercontent.com/cranebeaker/coopanything-site/main/data/recomps.js",
        CatalogUrl,
    };

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex EditionSuffix = new(
        @"\b(definitive|enhanced|complete|ultimate|premium|deluxe|gold|special|legendary|game of the year|goty|remastered|directors cut|director s cut|anniversary)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private IReadOnlyList<CoopModInfo>? _memory;
    private int _backgroundRefresh;

    public event Action<IReadOnlyList<CoopModInfo>>? Refreshed;

    public static string CachePath =>
        Path.Combine(AppPaths.DataDir, "cache", "coop-catalog.json");

    public async Task<CoopCatalogResult> LoadAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_memory is { Count: > 0 } && !force)
        {
            return new CoopCatalogResult(_memory, true, null);
        }

        var cache = CachePath;
        if (!force && TryReadCache(cache, out var cached, out _))
        {
            // Старый кеш показываем сразу, а свежий каталог догружаем в фоне.
            _memory = cached;
            if (!IsCacheFresh(cache))
            {
                _ = RefreshInBackgroundAsync();
            }

            return new CoopCatalogResult(cached, true, null);
        }

        try
        {
            var text = await DownloadCatalogAsync(cancellationToken).ConfigureAwait(false);
            var mods = ParseCatalog(text);
            if (mods.Count == 0)
            {
                throw new InvalidOperationException("Каталог CO-OP пуст или имеет незнакомый формат.");
            }

            _memory = mods;
            TryWriteCache(cache, mods);
            Refreshed?.Invoke(mods);
            return new CoopCatalogResult(mods, true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (TryReadCache(cache, out var fallback, out _))
            {
                _memory = fallback;
                return new CoopCatalogResult(fallback, true, ex.Message);
            }

            _memory = Array.Empty<CoopModInfo>();
            return new CoopCatalogResult(Array.Empty<CoopModInfo>(), false, ex.Message);
        }
    }

    private async Task RefreshInBackgroundAsync()
    {
        if (Interlocked.CompareExchange(ref _backgroundRefresh, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var text = await DownloadCatalogAsync(CancellationToken.None).ConfigureAwait(false);
            var mods = ParseCatalog(text);
            if (mods.Count == 0)
            {
                return;
            }

            _memory = mods;
            TryWriteCache(CachePath, mods);
            Refreshed?.Invoke(mods);
        }
        catch (Exception)
        {
            // Сайт может быть недоступен — оставляем кеш.
        }
        finally
        {
            Interlocked.Exchange(ref _backgroundRefresh, 0);
        }
    }

    public static IReadOnlyList<CoopModInfo> ParseCatalog(string text)
    {
        var match = Regex.Match(
            text,
            @"window\.RECOMPS\s*=\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return Array.Empty<CoopModInfo>();
        }

        var start = match.Index + match.Length;
        var end = text.LastIndexOf("];", StringComparison.Ordinal);
        if (end <= start)
        {
            return Array.Empty<CoopModInfo>();
        }

        var json = text[start..(end + 1)];
        return JsonSerializer.Deserialize<List<CoopModInfo>>(json, JsonOptions)
               ?? new List<CoopModInfo>();
    }

    /// <summary>Ищет проекты по названию игры. Совпадение — по нормализованному имени.</summary>
    public static IReadOnlyList<CoopModInfo> FindForGame(
        IReadOnlyList<CoopModInfo> all,
        string gameName)
    {
        if (all.Count == 0 || string.IsNullOrWhiteSpace(gameName))
        {
            return Array.Empty<CoopModInfo>();
        }

        var exact = NormalizeTitle(gameName);
        var baseTitle = RemoveEditionSuffix(exact);

        return all
            .Where(mod =>
            {
                var title = NormalizeTitle(mod.Title);
                var titleBase = RemoveEditionSuffix(title);
                return title == exact
                       || title == baseTitle
                       || titleBase == exact
                       || titleBase == baseTitle;
            })
            .OrderByDescending(mod => mod.CoopPct)
            .ThenBy(mod => mod.Project, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static string NormalizeTitle(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var space = false;
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (space && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(ch);
                space = false;
            }
            else
            {
                space = true;
            }
        }

        return builder.ToString().Trim();
    }

    private static string RemoveEditionSuffix(string value) =>
        EditionSuffix.Replace(value, " ").Replace("  ", " ").Trim();

    private static bool IsCacheFresh(string path)
    {
        try
        {
            return File.Exists(path)
                   && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromHours(24);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryReadCache(
        string path,
        out IReadOnlyList<CoopModInfo> mods,
        out string? error)
    {
        mods = Array.Empty<CoopModInfo>();
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<CoopModInfo>>(json, JsonOptions);
            if (list is not { Count: > 0 })
            {
                return false;
            }

            mods = list;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void TryWriteCache(string path, IReadOnlyList<CoopModInfo> mods)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(
                temp,
                JsonSerializer.Serialize(mods, JsonOptions),
                new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception)
        {
            // Кеш не критичен: данные останутся в памяти до выхода.
        }
    }

    private static async Task<string> DownloadCatalogAsync(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        Exception? lastError = null;
        foreach (var url in CatalogUrls)
        {
            try
            {
                var text = await Http.GetStringAsync(url, budget.Token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text) && ParseCatalog(text).Count > 0)
                {
                    return text;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("CO-OP каталог недоступен.");
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0 (+https://coopanything.app)");
        return client;
    }
}
