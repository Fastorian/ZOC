using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

/// <summary>Nexus Mods: поиск через публичный GraphQL API, без обязательного ключа.</summary>
public sealed class NexusService
{
    private const string GraphQlUrl = "https://api.nexusmods.com/v2/graphql";
    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string GamesCachePath =>
        Path.Combine(AppPaths.DataDir, "cache", "nexus-games.json");

    private readonly Dictionary<string, NexusGameInfo?> _gameCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object DiskCacheLock = new();
    private static Dictionary<string, NexusGameInfo?>? _diskCache;

    private static void EnsureDiskCacheLoaded()
    {
        if (_diskCache is not null)
        {
            return;
        }

        lock (DiskCacheLock)
        {
            if (_diskCache is not null)
            {
                return;
            }

            try
            {
                if (File.Exists(GamesCachePath))
                {
                    _diskCache = JsonSerializer.Deserialize<Dictionary<string, NexusGameInfo?>>(
                                     File.ReadAllText(GamesCachePath, Encoding.UTF8),
                                     JsonOptions)
                                 ?? new Dictionary<string, NexusGameInfo?>(
                                     StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    _diskCache = new Dictionary<string, NexusGameInfo?>(
                        StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception)
            {
                _diskCache = new Dictionary<string, NexusGameInfo?>(
                    StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private static bool TryGetDiskCache(string key, out NexusGameInfo? info)
    {
        EnsureDiskCacheLoaded();
        lock (DiskCacheLock)
        {
            return _diskCache!.TryGetValue(key, out info);
        }
    }

    private static void SetDiskCache(string key, NexusGameInfo? info)
    {
        EnsureDiskCacheLoaded();
        lock (DiskCacheLock)
        {
            _diskCache![key] = info;
        }
    }

    public void PersistGamesCache()
    {
        EnsureDiskCacheLoaded();
        lock (DiskCacheLock)
        {
            try
            {
                var directory = Path.GetDirectoryName(GamesCachePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var temp = GamesCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(
                    temp,
                    JsonSerializer.Serialize(_diskCache, JsonOptions),
                    new UTF8Encoding(false));
                File.Move(temp, GamesCachePath, overwrite: true);
            }
            catch (Exception)
            {
                // Кеш не критичен.
            }
        }
    }

    public async Task<NexusGameInfo?> FindGameAsync(
        string gameName,
        CancellationToken cancellationToken)
    {
        var key = CoopCatalogService.NormalizeTitle(gameName);
        if (key.Length == 0)
        {
            return null;
        }

        if (_gameCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (TryGetDiskCache(key, out var diskCached))
        {
            _gameCache[key] = diskCached;
            return diskCached;
        }

        foreach (var op in new[] { "EQUALS", "MATCHES" })
        {
            try
            {
                var query = @"query($filter: GamesSearchFilter) {
  games(filter: $filter, count: 10) {
    totalCount
    nodes { id name domainName modCount }
  }
}";
                var variables = new
                {
                    filter = new
                    {
                        name = new[] { new { value = gameName.Trim(), op } },
                    },
                };
                var response = await QueryAsync<GamesData>(query, variables, null, cancellationToken)
                    .ConfigureAwait(false);
                var node = response?.Games?.Nodes?.FirstOrDefault(item =>
                    CoopCatalogService.NormalizeTitle(item.Name) == key
                    || CoopCatalogService.NormalizeTitle(item.DomainName) == key);
                if (node is not null)
                {
                    var result = new NexusGameInfo(
                        node.Id,
                        node.Name,
                        node.DomainName,
                        node.ModCount);
                    _gameCache[key] = result;
                    SetDiskCache(key, result);
                    return result;
                }
            }
            catch (Exception)
            {
                // Попробуем следующий вариант.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        _gameCache[key] = null;
        SetDiskCache(key, null);
        return null;
    }

    public async Task<NexusSearchResult> SearchAsync(
        NexusGameInfo game,
        string apiKey,
        string term,
        string sort,
        int page,
        CancellationToken cancellationToken)
    {
        var count = 20;
        var offset = Math.Max(0, page - 1) * count;
        var filter = new Dictionary<string, object?>
        {
            ["gameDomainName"] = new[] { new { value = game.DomainName, op = "EQUALS" } },
        };
        if (!string.IsNullOrWhiteSpace(term))
        {
            filter["nameStemmed"] = new[] { new { value = term.Trim(), op = "MATCHES" } };
        }

        var sortField = sort switch
        {
            "downloads" => "downloads",
            "name" => "name",
            "newest" => "updatedAt",
            _ => string.IsNullOrWhiteSpace(term) ? "endorsements" : "relevance",
        };
        var sortDirection = sort == "name" ? "ASC" : "DESC";
        var sortValue = new Dictionary<string, object?>
        {
            [sortField] = new { direction = sortDirection },
        };

        const string query = @"query($filter: ModsFilter, $sort: [ModsSort!], $offset: Int, $count: Int) {
  mods(filter: $filter, sort: $sort, offset: $offset, count: $count) {
    totalCount
    nodes {
      modId
      name
      author
      summary
      description
      version
      downloads
      endorsements
      fileSize
      pictureUrl
      thumbnailUrl
      category
      updatedAt
      modRequirements {
        nexusRequirements {
          nodes { modId modName url gameId }
        }
      }
    }
  }
}";

        try
        {
            var response = await QueryAsync<ModsData>(
                query,
                new { filter, sort = new[] { sortValue }, offset, count },
                apiKey,
                cancellationToken).ConfigureAwait(false);

            var pageData = response?.Mods;
            if (pageData?.Nodes is null)
            {
                return new NexusSearchResult(Array.Empty<ModCatalogItem>(), false, "Nexus вернул пустой ответ.");
            }

            var items = pageData.Nodes.Select(node => MapMod(node, game.DomainName)).ToList();
            if (sort == "newest")
            {
                items = items
                    .OrderByDescending(item => ParseDate(item.UpdatedAt) ?? DateTimeOffset.MinValue)
                    .ToList();
            }

            await AttachRequirementsAsync(game, items, pageData.Nodes, apiKey, cancellationToken)
                .ConfigureAwait(false);

            var total = pageData.TotalCount;
            return new NexusSearchResult(
                items,
                false,
                null,
                total,
                page,
                offset + items.Count < total);
        }
        catch (NexusAuthException)
        {
            return new NexusSearchResult(Array.Empty<ModCatalogItem>(), true, "Nexus отклонил API-ключ.");
        }
        catch (Exception ex)
        {
            return new NexusSearchResult(Array.Empty<ModCatalogItem>(), false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<ModCatalogItem>> GetDetailsAsync(
        NexusGameInfo game,
        IReadOnlyList<string> modIds,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var ids = modIds
            .Select(value =>
            {
                var tail = value.Contains(':') ? value[(value.LastIndexOf(':') + 1)..] : value;
                return long.TryParse(tail, out var id) ? id : 0;
            })
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        if (ids.Count == 0)
        {
            return Array.Empty<ModCatalogItem>();
        }

        var nodes = await GetModsByIdsAsync(game, ids, apiKey, cancellationToken)
            .ConfigureAwait(false);
        return nodes.Select(node => MapMod(node, game.DomainName)).ToList();
    }

    private async Task AttachRequirementsAsync(
        NexusGameInfo game,
        IReadOnlyList<ModCatalogItem> items,
        IReadOnlyList<GqlMod> nodes,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var requirementIds = nodes
            .SelectMany(node => node.ModRequirements?.NexusRequirements?.Nodes ?? new List<GqlRequirement>())
            .Select(requirement => long.TryParse(requirement.ModId, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        if (requirementIds.Count == 0)
        {
            return;
        }

        var details = await GetModsByIdsAsync(game, requirementIds, apiKey, cancellationToken)
            .ConfigureAwait(false);
        foreach (var node in nodes)
        {
            var item = items.FirstOrDefault(entry => entry.Slug == node.ModId.ToString());
            if (item is null)
            {
                continue;
            }

            foreach (var requirement in node.ModRequirements?.NexusRequirements?.Nodes ?? new List<GqlRequirement>())
            {
                if (!long.TryParse(requirement.ModId, out var requirementId))
                {
                    continue;
                }

                var detail = details.FirstOrDefault(entry => entry.ModId == requirementId);
                item.RequiredMods.Add(new ModDependencyInfo
                {
                    Id = $"nexus:{game.DomainName}:{requirementId}",
                    Name = detail?.Name ?? requirement.ModName,
                    Author = detail?.Author ?? "",
                    Version = detail?.Version ?? "",
                    IconUrl = detail?.PictureUrl ?? "",
                    PageUrl = requirement.Url.Length > 0
                        ? requirement.Url
                        : $"https://www.nexusmods.com/{game.DomainName}/mods/{requirementId}",
                    FileSize = detail?.FileSize ?? 0,
                });
            }
        }
    }

    private async Task<IReadOnlyList<GqlMod>> GetModsByIdsAsync(
        NexusGameInfo game,
        IReadOnlyList<long> ids,
        string apiKey,
        CancellationToken cancellationToken)
    {
        const string query = @"query($filter: ModsFilter, $count: Int) {
  mods(filter: $filter, count: $count) {
    nodes {
      modId name author version fileSize pictureUrl thumbnailUrl
    }
  }
}";
        var result = new List<GqlMod>();
        using var gate = new SemaphoreSlim(4);
        var tasks = ids.Distinct().Select(async id =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var variables = new
                {
                    filter = new
                    {
                        gameId = new[] { new { value = game.Id.ToString(), op = "EQUALS" } },
                        modId = new[] { new { value = id.ToString(), op = "EQUALS" } },
                    },
                    count = 3,
                };
                var response = await QueryAsync<ModsData>(query, variables, apiKey, cancellationToken)
                    .ConfigureAwait(false);
                var node = response?.Mods?.Nodes?.FirstOrDefault(item => item.ModId == id);
                if (node is not null)
                {
                    lock (result)
                    {
                        result.Add(node);
                    }
                }
            }
            catch (Exception)
            {
                // Пропускаем недоступный мод, остальные всё равно загрузим.
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return result;
    }

    private static ModCatalogItem MapMod(GqlMod mod, string domain) => new()
    {
        Source = ModSource.Nexus,
        Id = $"nexus:{domain}:{mod.ModId}",
        Slug = mod.ModId.ToString(),
        Name = mod.Name,
        Author = mod.Author,
        Description = string.IsNullOrWhiteSpace(mod.Summary) ? mod.Description : mod.Summary,
        Version = mod.Version,
        Category = mod.Category,
        IconUrl = string.IsNullOrWhiteSpace(mod.PictureUrl) ? mod.ThumbnailUrl : mod.PictureUrl,
        PageUrl = $"https://www.nexusmods.com/{domain}/mods/{mod.ModId}",
        Downloads = mod.Downloads,
        Rating = mod.Endorsements,
        FileSize = mod.FileSize,
        UpdatedAt = mod.UpdatedAt,
    };

    private static DateTimeOffset? ParseDate(string value) =>
        DateTimeOffset.TryParse(
            value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;

    private static async Task<T?> QueryAsync<T>(
        string query,
        object variables,
        string? apiKey,
        CancellationToken cancellationToken) where T : class
    {
        var payload = JsonSerializer.Serialize(new { query, variables }, JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());
        }

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new NexusAuthException();
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var envelope = JsonSerializer.Deserialize<GraphQlEnvelope<T>>(json, JsonOptions);
        if (envelope?.Data is null)
        {
            throw new InvalidOperationException(
                envelope?.Errors?.FirstOrDefault()?.Message ?? "Nexus вернул пустой ответ.");
        }

        return envelope.Data;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZOC/1.0 (+https://www.nexusmods.com)");
        return client;
    }

    private sealed class NexusAuthException : Exception
    {
    }

    private sealed class GraphQlEnvelope<T>
    {
        [JsonPropertyName("data")]
        public T? Data { get; set; }

        [JsonPropertyName("errors")]
        public List<GraphQlError>? Errors { get; set; }
    }

    private sealed class GraphQlError
    {
        [JsonPropertyName("message")]
        public string Message { get; set; } = "";
    }

    private sealed class GamesData
    {
        [JsonPropertyName("games")]
        public GqlGamePage? Games { get; set; }
    }

    private sealed class GqlGamePage
    {
        [JsonPropertyName("totalCount")]
        public int TotalCount { get; set; }

        [JsonPropertyName("nodes")]
        public List<GqlGame>? Nodes { get; set; }
    }

    private sealed class GqlGame
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("domainName")]
        public string DomainName { get; set; } = "";

        [JsonPropertyName("modCount")]
        public int ModCount { get; set; }
    }

    private sealed class ModsData
    {
        [JsonPropertyName("mods")]
        public GqlModPage? Mods { get; set; }
    }

    private sealed class GqlModPage
    {
        [JsonPropertyName("totalCount")]
        public int TotalCount { get; set; }

        [JsonPropertyName("nodes")]
        public List<GqlMod>? Nodes { get; set; }
    }

    private sealed class GqlMod
    {
        [JsonPropertyName("modId")]
        public long ModId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("author")]
        public string Author { get; set; } = "";

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("version")]
        public string Version { get; set; } = "";

        [JsonPropertyName("downloads")]
        public long Downloads { get; set; }

        [JsonPropertyName("endorsements")]
        public long Endorsements { get; set; }

        [JsonPropertyName("fileSize")]
        public long FileSize { get; set; }

        [JsonPropertyName("pictureUrl")]
        public string PictureUrl { get; set; } = "";

        [JsonPropertyName("thumbnailUrl")]
        public string ThumbnailUrl { get; set; } = "";

        [JsonPropertyName("category")]
        public string Category { get; set; } = "";

        [JsonPropertyName("updatedAt")]
        public string UpdatedAt { get; set; } = "";

        [JsonPropertyName("modRequirements")]
        public GqlModRequirements? ModRequirements { get; set; }
    }

    private sealed class GqlModRequirements
    {
        [JsonPropertyName("nexusRequirements")]
        public GqlRequirementPage? NexusRequirements { get; set; }
    }

    private sealed class GqlRequirementPage
    {
        [JsonPropertyName("nodes")]
        public List<GqlRequirement>? Nodes { get; set; }
    }

    private sealed class GqlRequirement
    {
        [JsonPropertyName("modId")]
        public string ModId { get; set; } = "";

        [JsonPropertyName("modName")]
        public string ModName { get; set; } = "";

        [JsonPropertyName("url")]
        public string Url { get; set; } = "";

        [JsonPropertyName("gameId")]
        public string GameId { get; set; } = "";
    }
}

public sealed record NexusGameInfo(int Id, string Name, string DomainName, int ModCount);
