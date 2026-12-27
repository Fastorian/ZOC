using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;


namespace Zoc.Core;

/// <summary>
/// Обход цензуры Яндекс Музыки по публичной базе FkCensorData:
/// подменяет метаданные, возвращает альбомные треки, отдаёт
/// нецензурированный синхронизированный текст и ссылки на готовые
/// аудио-версии без цензуры.
/// </summary>
public static class CensorBypassService
{
    private const string ListUrl =
        "https://raw.githubusercontent.com/fcensor-data/FkCensorData/main/list_v2.json";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    private static readonly object LoadLock = new();
    private static readonly Dictionary<long, TrackOverride> Tracks = new();
    private static readonly Dictionary<long, string> Lyrics = new();
    private static readonly Dictionary<long, string> Audio = new();
    private static readonly Dictionary<long, List<long>> Albums = new();
    private static volatile bool _loaded;
    private static DateTime _lastAttempt = DateTime.MinValue;
    private static Task? _loadTask;

    public sealed record TrackOverride(string? Title, string? Artists, string? CoverUri);

    public static async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_loaded)
        {
            return;
        }

        Task load;
        lock (LoadLock)
        {
            if (_loaded)
            {
                return;
            }

            if (_loadTask is null)
            {
                // Короткий backoff только после реальной неудачной попытки.
                if (DateTime.UtcNow - _lastAttempt < TimeSpan.FromMinutes(2))
                {
                    return;
                }

                _loadTask = LoadCoreAsync();
            }

            load = _loadTask;
        }

        // Все параллельные вызовы ждут одну и ту же загрузку, а не
        // проскакивают мимо с пустой базой.
        await load.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task LoadCoreAsync()
    {
        try
        {
            var json = await LoadJsonAsync(CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("sources", out var sources)
                || sources.ValueKind != JsonValueKind.Array
                || sources.GetArrayLength() == 0)
            {
                return;
            }

            var source = sources[0];
            if (source.TryGetProperty("tracks", out var tracks)
                && tracks.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in tracks.EnumerateObject())
                {
                    if (!long.TryParse(property.Name, out var id)
                        || property.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var item = property.Value;
                    var title = GetString(item, "title");
                    var artists = GetArtists(item);
                    var cover = GetString(item, "coverUri");
                    if (item.TryGetProperty("__fckCensor", out var marker)
                        && marker.ValueKind == JsonValueKind.Object)
                    {
                        var lyrics = GetString(marker, "lyrics");
                        if (!string.IsNullOrWhiteSpace(lyrics))
                        {
                            Lyrics[id] = NormalizeUrl(lyrics);
                        }
                    }

                    if (title is not null || artists is not null || cover is not null)
                    {
                        Tracks[id] = new TrackOverride(title, artists, cover);
                    }
                }
            }

            if (source.TryGetProperty("albums", out var albums)
                && albums.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in albums.EnumerateObject())
                {
                    if (!long.TryParse(property.Name, out var albumId)
                        || property.Value.ValueKind != JsonValueKind.Object
                        || !property.Value.TryGetProperty("volumes", out var volumes)
                        || volumes.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var ids = new List<long>();
                    foreach (var volume in volumes.EnumerateArray())
                    {
                        if (volume.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var entry in volume.EnumerateArray())
                        {
                            if (entry.ValueKind != JsonValueKind.Object
                                || !entry.TryGetProperty("id", out var idValue))
                            {
                                continue;
                            }

                            long parsed;
                            if (idValue.ValueKind == JsonValueKind.String
                                && long.TryParse(idValue.GetString(), out parsed))
                            {
                                ids.Add(parsed);
                            }
                            else if (idValue.ValueKind == JsonValueKind.Number
                                     && idValue.TryGetInt64(out parsed))
                            {
                                ids.Add(parsed);
                            }
                        }
                    }

                    if (ids.Count > 0)
                    {
                        Albums[albumId] = ids;
                    }
                }
            }

            if (source.TryGetProperty("tracksStorages", out var storages)
                && storages.ValueKind == JsonValueKind.Array)
            {
                ParseAudioStorages(storages);
            }

            _loaded = true;
        }
        catch (Exception)
        {
            // База необязательна: без неё работает обычный Яндекс.
        }
        finally
        {
            _lastAttempt = DateTime.UtcNow;
            lock (LoadLock)
            {
                _loadTask = null;
            }
        }
    }

    /// <summary>База FkCensorData уже загружена и доступна для поиска замен.</summary>
    public static bool IsLoaded => _loaded;

    public static bool IsCensored(long id) =>
        _loaded && (Tracks.ContainsKey(id) || Lyrics.ContainsKey(id) || Audio.ContainsKey(id));

    /// <summary>Strong title/album marker, e.g. "Song (Censored)" or "Song [Clean Version]".</summary>
    /// <remarks>
    /// Только однозначные маркеры: «Clean», «Radio Edit» и «Edited» — это обычные
    /// версии, а не цензура, поэтому автопоиск по ним не запускается.
    /// </remarks>
    public static bool LooksCensored(string? title, string? album = null)
    {
        var text = ((title ?? string.Empty) + " " + (album ?? string.Empty)).Trim();
        return text.Length > 0
               && Regex.IsMatch(
                   text,
                   @"([\(\[]\s*(censored|clean version|tv version|bleep|family friendly)\s*[\)\]])|([-–—]\s*(censored|clean version|tv version)\s*$)",
                   RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static TrackOverride? GetTrackOverride(long id) =>
        _loaded && Tracks.TryGetValue(id, out var value) ? value : null;

    public static string? GetLyricsUrl(long id) =>
        _loaded && Lyrics.TryGetValue(id, out var value) ? value : null;

    /// <summary>
    /// Прямая ссылка на готовый аудиофайл без цензуры из tracksStorages
    /// (репозитории FkCensorData_01…FkCensorData_23), либо null.
    /// </summary>
    public static string? GetReplacementAudioUrl(long id) =>
        _loaded && Audio.TryGetValue(id, out var value) ? value : null;

    public static IReadOnlyList<long> GetAlbumTrackIds(long albumId) =>
        _loaded && Albums.TryGetValue(albumId, out var value) ? value : Array.Empty<long>();

    private static void ParseAudioStorages(JsonElement storages)
    {
        foreach (var storage in storages.EnumerateArray())
        {
            if (storage.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var template = GetString(storage, "urlTemplate");
            if (string.IsNullOrWhiteSpace(template))
            {
                continue;
            }

            template = NormalizeUrl(template.Trim());

            // Некоторые хранилища могут задавать явную карту tracks: id → файл/URL.
            if (storage.TryGetProperty("tracks", out var directTracks)
                && directTracks.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in directTracks.EnumerateObject())
                {
                    if (!long.TryParse(property.Name, out var id)
                        || id <= 0
                        || Audio.ContainsKey(id))
                    {
                        continue;
                    }

                    var url = BuildStorageUrl(template, property.Value);
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        Audio[id] = url;
                    }
                }
            }

            if (!storage.TryGetProperty("trackIds", out var trackIds)
                || trackIds.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in trackIds.EnumerateArray())
            {
                long id = 0;
                string? version = null;
                if (item.ValueKind == JsonValueKind.Number)
                {
                    if (!item.TryGetInt64(out id))
                    {
                        continue;
                    }
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    if (!long.TryParse(item.GetString(), out id))
                    {
                        continue;
                    }
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    if (item.TryGetProperty("id", out var idValue))
                    {
                        if (idValue.ValueKind == JsonValueKind.Number)
                        {
                            idValue.TryGetInt64(out id);
                        }
                        else if (idValue.ValueKind == JsonValueKind.String)
                        {
                            long.TryParse(idValue.GetString(), out id);
                        }
                    }

                    if (item.TryGetProperty("v", out var versionValue))
                    {
                        version = versionValue.ValueKind switch
                        {
                            JsonValueKind.String => versionValue.GetString(),
                            JsonValueKind.Number => versionValue.GetRawText(),
                            _ => null,
                        };
                    }
                }

                if (id <= 0 || Audio.ContainsKey(id))
                {
                    continue;
                }

                var url = template.Replace(
                    "%%",
                    id.ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    url += (url.Contains('?') ? "&" : "?")
                           + "v="
                           + Uri.EscapeDataString(version);
                }

                Audio[id] = url;
            }
        }
    }

    private static string? BuildStorageUrl(string template, JsonElement value)
    {
        string? version = null;
        string? raw;
        if (value.ValueKind == JsonValueKind.Object)
        {
            raw = null;
            if (value.TryGetProperty("url", out var urlValue))
            {
                raw = urlValue.ValueKind switch
                {
                    JsonValueKind.String => urlValue.GetString(),
                    JsonValueKind.Number => urlValue.GetRawText(),
                    _ => null,
                };
            }

            if (value.TryGetProperty("v", out var versionValue))
            {
                version = versionValue.ValueKind switch
                {
                    JsonValueKind.String => versionValue.GetString(),
                    JsonValueKind.Number => versionValue.GetRawText(),
                    _ => null,
                };
            }
        }
        else if (value.ValueKind == JsonValueKind.Number)
        {
            raw = value.GetRawText();
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            raw = value.GetString();
        }
        else
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var url = raw.Contains("://", StringComparison.Ordinal)
            ? raw
            : template.Replace("%%", raw, StringComparison.Ordinal);
        url = NormalizeUrl(url);
        if (!string.IsNullOrWhiteSpace(version))
        {
            url += (url.Contains('?') ? "&" : "?")
                   + "v="
                   + Uri.EscapeDataString(version);
        }

        return url;
    }

    private static async Task<string?> LoadJsonAsync(CancellationToken cancellationToken)
    {
        var cache = Path.Combine(AppPaths.DataDir, "cache", "fcensor.json");
        try
        {
            if (File.Exists(cache)
                && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < TimeSpan.FromHours(6))
            {
                return await File.ReadAllTextAsync(cache, cancellationToken).ConfigureAwait(false);
            }

            var json = await Http.GetStringAsync(ListUrl, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await File.WriteAllTextAsync(cache, json, cancellationToken).ConfigureAwait(false);
            return json;
        }
        catch (Exception)
        {
            try
            {
                return File.Exists(cache)
                    ? await File.ReadAllTextAsync(cache, cancellationToken).ConfigureAwait(false)
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private static string? GetArtists(JsonElement item)
    {
        if (!item.TryGetProperty("artists", out var artists)
            || artists.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = artists.EnumerateArray()
            .Select(artist => GetString(artist, "name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
        return names.Length == 0 ? null : string.Join(", ", names);
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string NormalizeUrl(string value) =>
        value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? value
            : "https://" + value.TrimStart('/');
}

