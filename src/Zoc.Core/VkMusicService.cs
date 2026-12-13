using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.Core;

public delegate Task<string?> VkChallengeHandler(VkChallenge challenge, CancellationToken cancellationToken);

public sealed class VkApiException : Exception
{
    public VkApiException(int code, string message) : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}

/// <summary>
/// Клиент VK для музыки: вход по логину/паролю, любимые треки, плейлисты,
/// поиск, добавление и удаление треков.
/// </summary>
public sealed class VkMusicService
{
    private const string TokenUrl = "https://oauth.vk.com/token";
    private const string ApiUrl = "https://api.vk.ru/method/";
    private const string ApiVersion = "5.207";
    private const string ClientId = "2685278";
    private const string ClientSecret = "lxhD8OD7dMsqtXIm5IUY";
    private const string WebClientId = "6287487";
    private const string WebClientSecret = "QbYic1K3lEV5kTGiqlq2";
    private const string WebRedirectUri = "https://oauth.vk.com/blank.html";
    private const string KateUserAgent =
        "KateMobileAndroid/56 lite-460 (Android 4.4.2; SDK 19; x86; unknown Android SDK built for x86; en)";
    private const string AndroidUserAgent =
        "VKAndroidApp/8.154-99999 (Android 12; SDK 32; arm64-v8a; Pixel 6; ru; 2960x1440)";

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
    private static readonly object CachePolicyGate = new();
    private static readonly SemaphoreSlim CachePruneGate = new(1, 1);
    private static readonly HashSet<string> ProtectedCacheKeys =
        new(StringComparer.OrdinalIgnoreCase);
    private static long _playbackCacheLimitBytes = 2L * 1024 * 1024 * 1024;
    private static bool _protectedKeysReady;

    /// <summary>Меняет лимит аудиокэша; лимит не применяется к любимым трекам.</summary>
    public static void SetPlaybackCacheLimit(long bytes)
    {
        _playbackCacheLimitBytes = Math.Clamp(
            bytes,
            512L * 1024 * 1024,
            64L * 1024 * 1024 * 1024);
    }

    /// <summary>Ключи треков из «Любимых», которые автоочистка не трогает.</summary>
    public static void SetProtectedPlaybackKeys(IEnumerable<string> keys)
    {
        lock (CachePolicyGate)
        {
            ProtectedCacheKeys.Clear();
            foreach (var key in keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    ProtectedCacheKeys.Add(key);
                }
            }
        }
    }

    /// <summary>
    /// Разрешает автоочистку только после того, как любимые треки
    /// действительно загружены и защищённый набор сформирован.
    /// </summary>
    public static void SetProtectedKeysReady(bool ready)
    {
        _protectedKeysReady = ready;
    }

    private static bool IsProtectedCacheFile(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(stem))
        {
            return false;
        }

        lock (CachePolicyGate)
        {
            return ProtectedCacheKeys.Contains(stem);
        }
    }

    private static string CacheStem(VkAudioTrack track) =>
        string.IsNullOrWhiteSpace(track.Key)
            ? $"{track.OwnerId}_{track.Id}"
            : track.Key;

    public VkMusicService(string token, VkClientKind client = VkClientKind.Android)
    {
        Token = token ?? string.Empty;
        ClientKind = client;
    }

    public string Token { get; }

    public VkClientKind ClientKind { get; }

    public static async Task<VkAuthResult> ExchangeCodeAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return new VkAuthResult(false, null, 0, "Код авторизации VK пуст.");
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = WebClientId,
            ["client_secret"] = WebClientSecret,
            ["redirect_uri"] = WebRedirectUri,
            ["code"] = code.Trim(),
            ["v"] = ApiVersion,
        });
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://oauth.vk.com/access_token")
        {
            Content = content,
        };
        request.Headers.Accept.ParseAdd("application/json");

        try
        {
            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("access_token", out var tokenElement))
            {
                var token = tokenElement.GetString() ?? string.Empty;
                var userId = root.TryGetProperty("user_id", out var idElement)
                             && idElement.TryGetInt64(out var id)
                    ? id
                    : 0;
                return new VkAuthResult(true, token, userId, null);
            }

            var error = root.TryGetProperty("error_description", out var description)
                ? description.GetString()
                : root.TryGetProperty("error", out var errorElement)
                    ? errorElement.GetString()
                    : null;
            return new VkAuthResult(
                false,
                null,
                0,
                string.IsNullOrWhiteSpace(error)
                    ? "VK не выдал access_token по коду авторизации."
                    : error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new VkAuthResult(false, null, 0, "Обмен кода VK: " + ex.Message);
        }
    }

    public static async Task<VkAuthResult> LoginAsync(
        string login,
        string password,
        VkChallengeHandler? challengeHandler,
        CancellationToken cancellationToken = default)
    {
        var code = string.Empty;
        var captchaSid = string.Empty;
        var captchaKey = string.Empty;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret,
                ["username"] = login,
                ["password"] = password,
                ["scope"] = "audio,offline",
                ["2fa_supported"] = "1",
                ["force_sms"] = "1",
                ["v"] = ApiVersion,
            };

            if (code.Length > 0)
            {
                form["code"] = code;
            }

            if (captchaSid.Length > 0)
            {
                form["captcha_sid"] = captchaSid;
                form["captcha_key"] = captchaKey;
                form["success_token"] = captchaKey;
            }

            string body;
            try
            {
                using var content = new FormUrlEncodedContent(form);
                using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = content };
                request.Headers.UserAgent.ParseAdd(KateUserAgent);
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new VkAuthResult(false, null, 0, "Не удалось связаться с VK: " + ex.Message);
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("access_token", out var tokenElement))
            {
                var token = tokenElement.GetString() ?? string.Empty;
                var userId = root.TryGetProperty("user_id", out var idElement)
                             && idElement.TryGetInt64(out var id)
                    ? id
                    : 0;
                return new VkAuthResult(true, token, userId, null);
            }

            var error = root.TryGetProperty("error", out var errorElement)
                ? errorElement.GetString() ?? string.Empty
                : string.Empty;
            var description = root.TryGetProperty("error_description", out var descriptionElement)
                ? descriptionElement.GetString() ?? string.Empty
                : string.Empty;
            var errorType = root.TryGetProperty("error_type", out var typeElement)
                ? typeElement.GetString() ?? string.Empty
                : string.Empty;

            if (string.Equals(error, "need_captcha", StringComparison.OrdinalIgnoreCase))
            {
                captchaSid = root.TryGetProperty("captcha_sid", out var sidElement)
                    ? sidElement.GetString() ?? string.Empty
                    : string.Empty;
                var image = root.TryGetProperty("captcha_img", out var imageElement)
                    ? imageElement.GetString()
                    : root.TryGetProperty("redirect_uri", out var redirect)
                        ? redirect.GetString()
                        : null;
                if (challengeHandler is null)
                {
                    return new VkAuthResult(false, null, 0, "VK требует ввод капчи.");
                }

                var answer = await challengeHandler(
                        new VkChallenge(VkChallengeKind.Captcha, "Введите код с картинки", image),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new VkAuthResult(false, null, 0, "Вход отменён.");
                }

                captchaKey = answer.Trim();
                continue;
            }

            if (string.Equals(error, "need_validation", StringComparison.OrdinalIgnoreCase))
            {
                var sid = root.TryGetProperty("validation_sid", out var validationElement)
                    ? validationElement.GetString() ?? string.Empty
                    : string.Empty;
                var mask = root.TryGetProperty("phone_mask", out var maskElement)
                    ? maskElement.GetString()
                    : null;

                if (sid.Length == 0 || challengeHandler is null)
                {
                    return new VkAuthResult(false, null, 0, "VK требует двухфакторную авторизацию.");
                }

                // Попросить VK отправить код.
                try
                {
                    using var codeContent = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["sid"] = sid,
                        ["v"] = ApiVersion,
                        ["https"] = "1",
                    });
                    using var codeRequest = new HttpRequestMessage(
                        HttpMethod.Post,
                        ApiUrl + "auth.validatePhone")
                    {
                        Content = codeContent,
                    };
                    codeRequest.Headers.UserAgent.ParseAdd(KateUserAgent);
                    using var codeResponse = await Http.SendAsync(codeRequest, cancellationToken)
                        .ConfigureAwait(false);
                    await codeResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Код всё равно может прийти; дадим пользователю шанс ввести его.
                }

                var answer = await challengeHandler(
                        new VkChallenge(
                            VkChallengeKind.TwoFactor,
                            string.IsNullOrWhiteSpace(mask)
                                ? "Введите код из SMS или приложения VK"
                                : $"Введите код из SMS или приложения VK ({mask})",
                            null,
                            mask),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new VkAuthResult(false, null, 0, "Вход отменён.");
                }

                code = answer.Trim();
                continue;
            }

            if (string.Equals(error, "invalid_request", StringComparison.OrdinalIgnoreCase)
                && challengeHandler is not null)
            {
                var answer = await challengeHandler(
                        new VkChallenge(VkChallengeKind.TwoFactor, "Неверный код. Введите код ещё раз"),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new VkAuthResult(false, null, 0, "Вход отменён.");
                }

                code = answer.Trim();
                continue;
            }

            if (errorType.Contains("password_bruteforce", StringComparison.OrdinalIgnoreCase)
                || error.StartsWith("9;", StringComparison.Ordinal))
            {
                return new VkAuthResult(
                    false,
                    null,
                    0,
                    "VK временно ограничил вход после нескольких попыток. Попробуйте позже.");
            }

            if (string.Equals(error, "invalid_client", StringComparison.OrdinalIgnoreCase))
            {
                return new VkAuthResult(
                    false,
                    null,
                    0,
                    string.IsNullOrWhiteSpace(description)
                        ? "Неверный логин или пароль, либо VK отклонил вход."
                        : description);
            }

            return new VkAuthResult(
                false,
                null,
                0,
                string.IsNullOrWhiteSpace(description) ? "VK отклонил вход." : description);
        }

        return new VkAuthResult(false, null, 0, "Не удалось завершить вход в VK.");
    }

    public static async Task<(VkClientKind? Client, string? Error)> ProbeAudioAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var lastError = "VK не разрешил доступ к музыке для этого токена.";
        foreach (var client in new[] { VkClientKind.Android, VkClientKind.Kate })
        {
            var service = new VkMusicService(token, client);
            try
            {
                await service.CallAsync(
                        "audio.get",
                        new Dictionary<string, string> { ["count"] = "1" },
                        cancellationToken)
                    .ConfigureAwait(false);
                return (client, null);
            }
            catch (VkApiException ex)
            {
                lastError = ex.Message;
                if (ex.Code is 5 or 6 or 9)
                {
                    return (null, ex.Message);
                }
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
            }
        }

        return (null, lastError);
    }

    public async Task<VkAudioTrack> EnsurePlayableAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(track.Url))
        {
            return track;
        }

        var audioId = string.IsNullOrWhiteSpace(track.AccessKey)
            ? track.Key
            : $"{track.Key}_{track.AccessKey}";
        var response = await CallAsync(
                "audio.getById",
                new Dictionary<string, string> { ["audios"] = audioId },
                cancellationToken)
            .ConfigureAwait(false);
        var parsed = ParseTracks(response);
        var found = parsed.FirstOrDefault(item =>
            item.Key == track.Key
            && (string.IsNullOrWhiteSpace(track.AccessKey)
                || string.Equals(item.AccessKey, track.AccessKey, StringComparison.Ordinal)));
        if (found is null)
        {
            // VK иногда возвращает тот же трек без access_key. Принимаем
            // только однозначное совпадение по ключу, без случайного выбора.
            var sameKey = parsed.Where(item => item.Key == track.Key).ToList();
            if (sameKey.Count == 1)
            {
                found = sameKey[0];
            }
        }

        if (found is null || string.IsNullOrWhiteSpace(found.Url))
        {
            throw new VkApiException(0, "VK не вернул ссылку для воспроизведения этого трека.");
        }

        track.Url = found.Url;
        track.AccessKey = found.AccessKey;
        track.Album ??= found.Album;
        track.MainArtists ??= found.MainArtists;
        track.HasLyrics |= found.HasLyrics;
        track.IsExplicit |= found.IsExplicit;
        track.IsExplicitLegacy |= found.IsExplicitLegacy;
        track.IsCensored |= found.IsCensored;
        return track;
    }

    public static string? GetCachedPlaybackFile(VkAudioTrack track)
    {
        var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
        var stems = new[]
        {
            CacheStem(track),
            $"{track.OwnerId}_{track.Id}",
        };

        foreach (var stem in stems.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var extension in new[] { ".mp3", ".aac" })
            {
                var path = Path.Combine(directory, stem + extension);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    public static string CacheDirectory => Path.Combine(AppPaths.DataDir, "cache", "music");

    public static string CacheMetadataPath(string stem) =>
        Path.Combine(CacheDirectory, stem + ".track.json");

    public static void WriteCacheMetadata(VkAudioTrack track)
    {
        try
        {
            var stem = CacheStem(track);
            if (string.IsNullOrWhiteSpace(stem))
            {
                return;
            }

            var directory = CacheDirectory;
            Directory.CreateDirectory(directory);
            var metadata = new VkAudioTrack
            {
                Id = track.Id,
                OwnerId = track.OwnerId,
                Artist = track.Artist,
                Title = track.Title,
                Duration = track.Duration,
                Service = track.Service,
                Album = track.Album,
                MainArtists = track.MainArtists,
                HasLyrics = track.HasLyrics,
                IsExplicit = track.IsExplicit,
                IsExplicitLegacy = track.IsExplicitLegacy,
            };
            var json = JsonSerializer.Serialize(metadata, JsonOptions);
            var path = CacheMetadataPath(stem);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json);
                File.Move(temp, path, true);
            }
            finally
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
                    // Временный файл не критичен.
                }
            }
        }
        catch (Exception)
        {
            // Метаданные нужны только для удобного списка — кэш важнее.
        }
    }

    public static VkAudioTrack? ReadCacheMetadata(string stem)
    {
        try
        {
            var path = CacheMetadataPath(stem);
            if (!File.Exists(path))
            {
                return null;
            }

            var track = JsonSerializer.Deserialize<VkAudioTrack>(
                File.ReadAllText(path),
                JsonOptions);
            if (track is null || track.Id <= 0)
            {
                return null;
            }

            track.Url = string.Empty;
            track.ExternalId = null;
            track.IsLocalDownload = true;
            return track;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool HasCleanCachedPlayback(VkAudioTrack track)
    {
        var file = GetCachedPlaybackFile(track);
        return file is not null && IsCleanCacheFile(file);
    }

    /// <summary>
    /// Проверяет sidecar-метку «чистой» версии. Метка хранит длину файла,
    /// поэтому старые или подложные метки без длины не принимаются.
    /// </summary>
    public static bool IsCleanCacheFile(string path)
    {
        var marker = path + ".clean";
        try
        {
            if (!File.Exists(path) || !File.Exists(marker))
            {
                return false;
            }

            var text = File.ReadAllText(marker).Trim();
            var separator = text.LastIndexOf('|');
            if (separator <= 0
                || !long.TryParse(
                    text[(separator + 1)..],
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var length))
            {
                return false;
            }

            return new FileInfo(path).Length == length;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Держит кэш прослушанных треков в разумных пределах: старые файлы удаляются,
    /// чтобы папка cache/music не росла бесконечно.
    /// </summary>
    public static void PrunePlaybackCache(int maxFiles = 5000, long maxBytes = 0)
    {
        if (!CachePruneGate.Wait(0))
        {
            return;
        }

        try
        {
            var limitBytes = maxBytes > 0 ? maxBytes : _playbackCacheLimitBytes;
            var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
            if (!Directory.Exists(directory))
            {
                return;
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(2);
            var info = new DirectoryInfo(directory);

            // Обрезки неудачных загрузок и осиротевшие .clean-метки.
            foreach (var part in info.EnumerateFiles("*.part", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (part.LastWriteTimeUtc < DateTime.UtcNow - TimeSpan.FromMinutes(30))
                    {
                        part.Delete();
                    }
                }
                catch (Exception)
                {
                    // Обрезок занят — пропускаем.
                }
            }

            foreach (var mark in info.EnumerateFiles("*.clean", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var basePath = mark.FullName[..^6];
                    if (!File.Exists(basePath))
                    {
                        mark.Delete();
                    }
                }
                catch (Exception)
                {
                    // Метка занята — пропускаем.
                }
            }

            foreach (var mark in info.EnumerateFiles("*.censored", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    // Метка относится к аудиофайлу с тем же stem.
                    var stem = mark.FullName[..^9];
                    if (!File.Exists(stem + ".mp3") && !File.Exists(stem + ".aac"))
                    {
                        mark.Delete();
                    }
                }
                catch (Exception)
                {
                    // Метка занята — пропускаем.
                }
            }

            foreach (var meta in info.EnumerateFiles("*.track.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var stem = meta.FullName[..^11];
                    if (!File.Exists(stem + ".mp3") && !File.Exists(stem + ".aac"))
                    {
                        meta.Delete();
                    }
                }
                catch (Exception)
                {
                    // Метаданные не критичны.
                }
            }

            if (!_protectedKeysReady)
            {
                // Пока любимые не загружены, аудиофайлы не трогаем.
                return;
            }

            var files = info
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(file => string.Equals(file.Extension, ".mp3", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(file.Extension, ".aac", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();
            long total = files.Sum(file => file.Length);
            for (var i = files.Count - 1; i >= 0 && (i >= maxFiles || total > limitBytes); i--)
            {
                var file = files[i];
                if (file.LastWriteTimeUtc > cutoff || IsProtectedCacheFile(file.FullName))
                {
                    continue;
                }

                try
                {
                    var size = file.Length;
                    file.Delete();
                    total -= size;
                }
                catch (Exception)
                {
                    // Файл мог использоваться плеером — пропускаем.
                    continue;
                }

                try
                {
                    File.Delete(file.FullName + ".clean");
                    File.Delete(file.FullName + ".censored");
                    File.Delete(CacheMetadataPath(Path.GetFileNameWithoutExtension(file.Name)));
                }
                catch (Exception)
                {
                    // Метка не критична.
                }

            }
        }
        catch (Exception)
        {
            // Чистка кэша не должна мешать запуску музыки.
        }
        finally
        {
            CachePruneGate.Release();
        }
    }

    private static void ScheduleCachePrune()
    {
        _ = Task.Run(() => PrunePlaybackCache());
    }


    /// <summary>Скачивает трек во временный кеш и возвращает локальный файл для проигрывания.</summary>
    public async Task<string> PreparePlaybackFileAsync(
        VkAudioTrack track,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
        var stem = CacheStem(track);
        var mp3Path = Path.Combine(directory, stem + ".mp3");
        var aacPath = Path.Combine(directory, stem + ".aac");
        var knownClean = !track.IsCensored;
        if (File.Exists(mp3Path) && (knownClean || IsCleanCacheFile(mp3Path)))
        {
            WriteCacheMetadata(track);
            progress?.Report(100);
            return mp3Path;
        }

        if (File.Exists(aacPath) && (knownClean || IsCleanCacheFile(aacPath)))
        {
            WriteCacheMetadata(track);
            progress?.Report(100);
            return aacPath;
        }

        track = await EnsurePlayableAsync(track, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(directory);
        if (File.Exists(mp3Path) && (knownClean || IsCleanCacheFile(mp3Path)))
        {
            WriteCacheMetadata(track);
            progress?.Report(100);
            return mp3Path;
        }

        if (File.Exists(aacPath) && (knownClean || IsCleanCacheFile(aacPath)))
        {
            WriteCacheMetadata(track);
            progress?.Report(100);
            return aacPath;
        }

        if (string.IsNullOrWhiteSpace(track.Url))
        {
            throw new InvalidOperationException("Не удалось получить ссылку на трек.");
        }

        if (track.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var path = await DownloadHlsAsync(
                    track.Url,
                    Path.Combine(directory, stem),
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            WriteCacheMetadata(track);
            ScheduleCachePrune();
            return path;
        }

        var bytes = await GetBytesAsync(track.Url, cancellationToken).ConfigureAwait(false);
        await WriteAtomicAsync(mp3Path, bytes, cancellationToken).ConfigureAwait(false);
        if (!knownClean)
        {
            // Новый файл скачан из обычного источника: старые метки чистой
            // версии больше не относятся к этим байтам.
            TryDeleteSidecars(mp3Path);
        }

        WriteCacheMetadata(track);
        progress?.Report(100);
        ScheduleCachePrune();
        return mp3Path;
    }

    private static void TryDeleteSidecars(string path)
    {
        try
        {
            File.Delete(path + ".clean");
        }
        catch (Exception)
        {
            // Метка не критична.
        }
    }

    private static async Task WriteAtomicAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await File.WriteAllBytesAsync(part, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(part, path, true);
        }
        finally
        {
            try
            {
                if (File.Exists(part))
                {
                    File.Delete(part);
                }
            }
            catch (Exception)
            {
                // Обрезок удалится при следующей чистке кэша.
            }
        }
    }

    private async Task<string> DownloadHlsAsync(
        string url,
        string outputBasePath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var manifestUri = new Uri(url);
        var manifest = await GetStringAsync(manifestUri, cancellationToken).ConfigureAwait(false);

        if (manifest.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            var variant = manifest
                .Split('\n')
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0 && !line.StartsWith('#'))
                ?? throw new InvalidOperationException("VK вернул HLS-манифест без потока.");
            manifestUri = new Uri(manifestUri, variant);
            manifest = await GetStringAsync(manifestUri, cancellationToken).ConfigureAwait(false);
        }

        var segments = new List<HlsSegment>();
        var keyCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[]? currentKey = null;
        byte[]? currentIv = null;
        long sequence = 0;

        foreach (var raw in manifest.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                _ = long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], out sequence);
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var attributes = ParseHlsAttributes(line["#EXT-X-KEY:".Length..]);
                var method = attributes.TryGetValue("METHOD", out var methodValue)
                    ? methodValue
                    : string.Empty;
                if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                {
                    currentKey = null;
                    currentIv = null;
                    continue;
                }

                if (!method.Equals("AES-128", StringComparison.OrdinalIgnoreCase)
                    || !attributes.TryGetValue("URI", out var keyUri)
                    || string.IsNullOrWhiteSpace(keyUri))
                {
                    throw new InvalidOperationException("HLS использует неподдерживаемое шифрование.");
                }

                var keyUrl = new Uri(manifestUri, keyUri);
                if (!keyCache.TryGetValue(keyUrl.ToString(), out currentKey))
                {
                    var keyBytes = await GetBytesAsync(keyUrl.ToString(), cancellationToken)
                        .ConfigureAwait(false);
                    if (keyBytes.Length != 16)
                    {
                        throw new InvalidOperationException("VK вернул ключ HLS неверного размера.");
                    }

                    currentKey = keyBytes;
                    keyCache[keyUrl.ToString()] = keyBytes;
                }

                currentIv = attributes.TryGetValue("IV", out var ivValue)
                    ? ParseHlsIv(ivValue)
                    : null;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            segments.Add(new HlsSegment(
                new Uri(manifestUri, line),
                currentKey,
                currentIv,
                sequence++));
        }

        if (segments.Count == 0)
        {
            throw new InvalidOperationException("VK вернул пустой HLS-поток.");
        }

        var segmentData = new byte[segments.Count][];
        using (var gate = new SemaphoreSlim(4))
        {
            var completed = 0;
            var downloads = Enumerable.Range(0, segments.Count).Select(async index =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    segmentData[index] = await GetBytesAsync(
                            segments[index].Uri.ToString(),
                            cancellationToken)
                        .ConfigureAwait(false);
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(done * 70.0 / segments.Count);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(downloads).ConfigureAwait(false);
        }

        using var audio = new MemoryStream();
        var demuxer = new TsAudioDemuxer(audio);
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var data = segmentData[i];
            if (segment.Key is not null)
            {
                data = DecryptHls(data, segment.Key, segment.Iv ?? SequenceIv(segment.Sequence));
            }

            demuxer.Write(data);
            progress?.Report(70 + (i + 1) * 30.0 / segments.Count);
        }

        if (audio.Length == 0)
        {
            throw new InvalidOperationException("В HLS-потоке VK не найден аудиопоток.");
        }

        var extension = demuxer.AudioStreamType is 0x0F or 0x11 ? ".aac" : ".mp3";
        var path = outputBasePath + extension;
        await WriteAtomicAsync(path, audio.ToArray(), cancellationToken).ConfigureAwait(false);
        return path;
    }

    private async Task<string> GetStringAsync(string url, CancellationToken cancellationToken) =>
        await GetStringAsync(new Uri(url), cancellationToken).ConfigureAwait(false);

    private async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(request, ClientKind);
        request.Headers.Accept.ParseAdd("*/*");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> GetBytesAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(request, ClientKind);
        request.Headers.Accept.ParseAdd("*/*");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseHlsAttributes(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in Regex.Matches(value, "([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)")
                     .Cast<Match>())
        {
            var key = match.Groups[1].Value;
            var item = match.Groups[2].Value.Trim();
            if (item.StartsWith('"') && item.EndsWith('"') && item.Length >= 2)
            {
                item = item[1..^1];
            }

            result[key] = item;
        }

        return result;
    }

    private static byte[]? ParseHlsIv(string value)
    {
        var text = value.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        if (text.Length != 32)
        {
            return null;
        }

        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        var bytes = BitConverter.GetBytes(sequence);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(bytes);
        }

        Buffer.BlockCopy(bytes, 0, iv, iv.Length - bytes.Length, bytes.Length);
        return iv;
    }

    private static byte[] DecryptHls(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        var result = decryptor.TransformFinalBlock(data, 0, data.Length);
        if (result.Length > 0)
        {
            var padding = result[^1];
            if (padding is >= 1 and <= 16 && padding <= result.Length)
            {
                var valid = true;
                for (var i = result.Length - padding; i < result.Length; i++)
                {
                    if (result[i] != padding)
                    {
                        valid = false;
                        break;
                    }
                }

                if (valid)
                {
                    return result[..^padding];
                }
            }
        }

        return result;
    }

    private sealed record HlsSegment(Uri Uri, byte[]? Key, byte[]? Iv, long Sequence);

    private sealed class TsAudioDemuxer
    {
        private readonly MemoryStream _output;
        private int _pmtPid = -1;
        private int _audioPid = -1;

        public TsAudioDemuxer(MemoryStream output)
        {
            _output = output;
        }

        public byte? AudioStreamType { get; private set; }

        public void Write(byte[] data)
        {
            const int packetLength = 188;
            var offset = 0;
            while (offset + packetLength <= data.Length)
            {
                var packet = data.AsSpan(offset, packetLength);
                offset += packetLength;
                if (packet[0] != 0x47)
                {
                    continue;
                }

                var payloadStartFlag = (packet[1] & 0x40) != 0;
                var pid = ((packet[1] & 0x1F) << 8) | packet[2];
                var adaptationControl = (packet[3] & 0x30) >> 4;
                if (adaptationControl == 0)
                {
                    continue;
                }

                var payloadStart = 4;
                if (adaptationControl == 3)
                {
                    payloadStart = 5 + packet[4];
                }

                if (payloadStart >= packetLength)
                {
                    continue;
                }

                var payload = packet[payloadStart..];
                if (pid == 0 && payloadStartFlag)
                {
                    ParsePat(payload);
                }
                else if (pid == _pmtPid && payloadStartFlag)
                {
                    ParsePmt(payload);
                }
                else if (pid == _audioPid)
                {
                    AppendAudio(payload, payloadStartFlag);
                }
            }
        }

        private void ParsePat(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 8)
            {
                return;
            }

            var pointer = payload[0];
            if (pointer + 8 > payload.Length)
            {
                return;
            }

            var section = payload[(1 + pointer)..];
            if (section.Length < 8)
            {
                return;
            }

            var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
            var sectionEnd = Math.Min(section.Length, 3 + sectionLength - 4);
            var p = 8;
            while (p + 4 <= sectionEnd)
            {
                var program = (section[p] << 8) | section[p + 1];
                if (program != 0)
                {
                    _pmtPid = ((section[p + 2] & 0x1F) << 8) | section[p + 3];
                    return;
                }

                p += 4;
            }
        }

        private void ParsePmt(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 12)
            {
                return;
            }

            var pointer = payload[0];
            if (pointer + 12 > payload.Length)
            {
                return;
            }

            var section = payload[(1 + pointer)..];
            if (section.Length < 12)
            {
                return;
            }

            var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
            var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
            var p = 12 + programInfoLength;
            var sectionEnd = Math.Min(section.Length, 3 + sectionLength - 4);
            while (p + 5 <= sectionEnd)
            {
                var streamType = section[p];
                var pid = ((section[p + 1] & 0x1F) << 8) | section[p + 2];
                var infoLength = ((section[p + 3] & 0x0F) << 8) | section[p + 4];
                if (streamType is 0x03 or 0x04 or 0x0F or 0x11)
                {
                    _audioPid = pid;
                    AudioStreamType = streamType;
                    return;
                }

                p += 5 + infoLength;
            }
        }

        private void AppendAudio(ReadOnlySpan<byte> payload, bool payloadStartFlag)
        {
            if (payload.Length == 0)
            {
                return;
            }

            if (payloadStartFlag)
            {
                if (payload.Length < 9)
                {
                    return;
                }

                var headerDataLength = payload[8];
                var headerLength = 9 + headerDataLength;
                if (headerLength < payload.Length)
                {
                    _output.Write(payload[headerLength..]);
                }
            }
            else
            {
                _output.Write(payload);
            }
        }
    }

    public async Task<VkUserInfo?> GetUserInfoAsync(long userId, CancellationToken cancellationToken = default)    {
        var response = await CallAsync(
                "users.get",
                new Dictionary<string, string>
                {
                    ["user_ids"] = userId > 0 ? userId.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    ["fields"] = "photo_200",
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (response.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var users = JsonSerializer.Deserialize<List<VkUserInfo>>(response.GetRawText(), JsonOptions);
        return users?.FirstOrDefault();
    }

    public async Task<IReadOnlyList<VkFriend>> GetFriendsAsync(
        long userId,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "friends.get",
                new Dictionary<string, string>
                {
                    ["user_id"] = userId > 0 ? userId.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    ["fields"] = "photo_100,can_see_audio",
                    ["order"] = "hints",
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken)
            .ConfigureAwait(false);

        var items = response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("items", out var value)
            ? value
            : response;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkFriend>();
        }

        var friends = JsonSerializer.Deserialize<List<VkFriend>>(items.GetRawText(), JsonOptions);
        return friends ?? new List<VkFriend>();
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetFavoritesAsync(
        long userId,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.get",
                new Dictionary<string, string>
                {
                    ["owner_id"] = userId.ToString(CultureInfo.InvariantCulture),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<IReadOnlyList<VkPlaylist>> GetPlaylistsAsync(
        long userId,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.getPlaylists",
                new Dictionary<string, string>
                {
                    ["owner_id"] = userId.ToString(CultureInfo.InvariantCulture),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    ["extended"] = "1",
                },
                cancellationToken)
            .ConfigureAwait(false);

        var items = response;
        var profileNames = new Dictionary<long, string>();
        var groupNames = new Dictionary<long, string>();

        if (response.ValueKind == JsonValueKind.Object)
        {
            if (response.TryGetProperty("items", out var value))
            {
                items = value;
            }

            if (response.TryGetProperty("profiles", out var profiles)
                && profiles.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<VkUserInfo>>(profiles.GetRawText(), JsonOptions)
                           ?? new List<VkUserInfo>();
                foreach (var profile in list)
                {
                    if (!string.IsNullOrWhiteSpace(profile.DisplayName))
                    {
                        profileNames[profile.Id] = profile.DisplayName;
                    }
                }
            }

            if (response.TryGetProperty("groups", out var groups)
                && groups.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<VkGroupInfo>>(groups.GetRawText(), JsonOptions)
                           ?? new List<VkGroupInfo>();
                foreach (var group in list)
                {
                    if (!string.IsNullOrWhiteSpace(group.Name))
                    {
                        groupNames[group.Id] = group.Name;
                    }
                }
            }
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkPlaylist>();
        }

        var playlists = JsonSerializer.Deserialize<List<VkPlaylist>>(items.GetRawText(), JsonOptions)
                        ?? new List<VkPlaylist>();
        foreach (var playlist in playlists)
        {
            // Для сохранённого чужого плейлиста настоящий автор — original.owner_id.
            var authorId = playlist.Original?.OwnerId ?? playlist.OwnerId;
            playlist.AuthorId = authorId;
            if (profileNames.TryGetValue(authorId, out var authorName))
            {
                playlist.AuthorName = authorName;
            }
            else if (authorId < 0 && groupNames.TryGetValue(-authorId, out var groupName))
            {
                playlist.AuthorName = groupName;
            }
        }

        return playlists;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetPlaylistTracksAsync(
        VkPlaylist playlist,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, string>
        {
            ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
            ["album_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(playlist.AccessKey))
        {
            parameters["access_key"] = playlist.AccessKey!;
        }

        var response = await CallAsync("audio.get", parameters, cancellationToken).ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetMixAsync(
        long userId,
        int count = 50,
        CancellationToken cancellationToken = default)
    {
        var requested = Math.Clamp(count, 1, 100);
        VkApiException? authError = null;

        async Task<JsonElement> FetchStreamMixAsync()
        {
            try
            {
                return await CallAsync(
                        "audio.getStreamMixAudios",
                        new Dictionary<string, string>
                        {
                            ["mix_id"] = "common",
                            ["count"] = Math.Min(50, requested).ToString(CultureInfo.InvariantCulture),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VkApiException ex) when (ex.Code is 3 or 5)
            {
                authError ??= ex;
                return default;
            }
            catch (VkApiException)
            {
                return default;
            }
        }

        async Task<JsonElement> FetchRecommendationsAsync()
        {
            var parameters = new Dictionary<string, string>
            {
                ["count"] = requested.ToString(CultureInfo.InvariantCulture),
                ["offset"] = "0",
            };
            if (userId > 0)
            {
                parameters["user_id"] = userId.ToString(CultureInfo.InvariantCulture);
            }

            try
            {
                return await CallAsync("audio.getRecommendations", parameters, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VkApiException ex) when (ex.Code is 3 or 5)
            {
                authError ??= ex;
                return default;
            }
            catch (VkApiException)
            {
                return default;
            }
        }

        // Один запрос микса (3-5 треков) и один запрос рекомендаций (до 100) идут параллельно.
        // Раньше микс собирался десятком последовательных запросов, из-за чего загрузка занимала ~10 секунд.
        var responses = await Task.WhenAll(FetchStreamMixAsync(), FetchRecommendationsAsync())
            .ConfigureAwait(false);

        var result = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var response in responses)
        {
            if (response.ValueKind == JsonValueKind.Undefined)
            {
                continue;
            }

            foreach (var track in ParseTracks(response))
            {
                if (seen.Add(track.Key))
                {
                    result.Add(track);
                    if (result.Count >= requested)
                    {
                        return result;
                    }
                }
            }
        }

        if (result.Count == 0 && authError is not null)
        {
            throw authError;
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetRecommendationsAsync(
        long userId,
        int count = 20,
        int offset = 0,
        string? target = null,
        string? targetAudio = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, string>
        {
            ["count"] = Math.Clamp(count, 1, 100).ToString(CultureInfo.InvariantCulture),
            ["offset"] = Math.Max(0, offset).ToString(CultureInfo.InvariantCulture),
            ["shuffle"] = "1",
        };
        if (userId > 0)
        {
            parameters["user_id"] = userId.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            parameters["target"] = target;
        }

        if (!string.IsNullOrWhiteSpace(targetAudio))
        {
            parameters["target_audio"] = targetAudio;
        }

        var response = await CallAsync("audio.getRecommendations", parameters, cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<VkArtistInfo?> SearchArtistAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.searchArtists",
                new Dictionary<string, string>
                {
                    ["q"] = query.Trim(),
                    ["count"] = "5",
                    ["offset"] = "0",
                },
                cancellationToken)
            .ConfigureAwait(false);

        var items = response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("items", out var value)
            ? value
            : response;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        VkArtistInfo? fallback = null;
        foreach (var item in items.EnumerateArray())
        {
            var name = GetString(item, "name") ?? GetString(item, "title");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var photo = ExtractPhotoUrl(item, "photo")
                        ?? ExtractPhotoUrl(item, "photo_600")
                        ?? ExtractPhotoUrl(item, "photo_300");
            var banner = ExtractPhotoUrl(item, "banner")
                         ?? ExtractPhotoUrl(item, "banner_url")
                         ?? photo;
            var info = new VkArtistInfo
            {
                Id = GetId(item),
                Name = name,
                Domain = GetString(item, "domain"),
                PhotoUrl = photo,
                BannerUrl = banner,
                Description = GetString(item, "description") ?? GetString(item, "about"),
            };

            if (string.Equals(name.Trim(), query.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return info;
            }

            fallback ??= info;
        }

        return fallback;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetArtistTracksAsync(
        string artistId,
        string fallbackName,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(artistId))
        {
            try
            {
                var response = await CallAsync(
                        "audio.getAudiosByArtist",
                        new Dictionary<string, string>
                        {
                            ["artist_id"] = artistId,
                            ["count"] = count.ToString(CultureInfo.InvariantCulture),
                            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                var tracks = ParseTracks(response);
                if (tracks.Count > 0)
                {
                    return tracks;
                }
            }
            catch (VkApiException)
            {
                // Ниже откатываемся на поиск по имени.
            }
        }

        var fallback = await SearchAsync(fallbackName, count, offset, cancellationToken)
            .ConfigureAwait(false);
        return fallback
            .Where(track => track.DisplayArtist.Contains(
                fallbackName,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<IReadOnlyList<VkPlaylist>> GetArtistPlaylistsAsync(
        string artistName,
        string artistId = "",
        int count = 20,
        CancellationToken cancellationToken = default)
    {
        List<VkPlaylist>? playlists = null;
        try
        {
            var response = await CallAsync(
                    "audio.searchPlaylists",
                    new Dictionary<string, string>
                    {
                        ["q"] = artistName.Trim(),
                        ["count"] = count.ToString(CultureInfo.InvariantCulture),
                        ["offset"] = "0",
                        ["filters"] = "all",
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            var items = response.ValueKind == JsonValueKind.Object
                        && response.TryGetProperty("items", out var value)
                ? value
                : response;
            if (items.ValueKind == JsonValueKind.Array)
            {
                playlists = JsonSerializer.Deserialize<List<VkPlaylist>>(items.GetRawText(), JsonOptions);
            }
        }
        catch (VkApiException)
        {
            // Ниже попробуем альбомы исполнителя.
        }

        if (playlists is { Count: > 0 })
        {
            return playlists;
        }

        if (string.IsNullOrWhiteSpace(artistId))
        {
            return Array.Empty<VkPlaylist>();
        }

        try
        {
            var albumsResponse = await CallAsync(
                    "audio.getAlbumsByArtist",
                    new Dictionary<string, string>
                    {
                        ["artist_id"] = artistId,
                        ["count"] = count.ToString(CultureInfo.InvariantCulture),
                        ["offset"] = "0",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var albums = albumsResponse.ValueKind == JsonValueKind.Object
                         && albumsResponse.TryGetProperty("items", out var albumItems)
                ? albumItems
                : albumsResponse;
            if (albums.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<VkPlaylist>();
            }

            var result = new List<VkPlaylist>();
            foreach (var item in albums.EnumerateArray())
            {
                var album = new VkPlaylist
                {
                    Id = item.TryGetProperty("id", out var id) && id.TryGetInt64(out var albumId)
                        ? albumId
                        : 0,
                    OwnerId = item.TryGetProperty("owner_id", out var owner) && owner.TryGetInt64(out var ownerId)
                        ? ownerId
                        : 0,
                    Title = GetString(item, "title") ?? "Альбом",
                    Count = item.TryGetProperty("count", out var tracks) && tracks.TryGetInt32(out var trackCount)
                        ? trackCount
                        : 0,
                    AccessKey = GetString(item, "access_key"),
                };
                if (item.TryGetProperty("photo", out var photo))
                {
                    album.Photo = photo.Clone();
                }

                if (album.Id != 0)
                {
                    result.Add(album);
                }
            }

            return result;
        }
        catch (VkApiException)
        {
            return Array.Empty<VkPlaylist>();
        }
    }

    private static string GetId(JsonElement element)
    {
        if (element.TryGetProperty("id", out var id))
        {
            return id.ValueKind switch
            {
                JsonValueKind.String => id.GetString() ?? "",
                JsonValueKind.Number => id.GetRawText(),
                _ => "",
            };
        }

        return GetString(element, "domain") ?? "";
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ExtractPhotoUrl(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.Object:
                foreach (var key in new[] { "photo_600", "photo_300", "photo_270", "photo_135", "photo_68", "photo_34", "url" })
                {
                    if (value.TryGetProperty(key, out var nested)
                        && nested.ValueKind == JsonValueKind.String)
                    {
                        return nested.GetString();
                    }
                }

                return null;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    var url = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : ExtractPhotoUrl(item, "url")
                          ?? ExtractPhotoUrl(item, "photo_600")
                          ?? ExtractPhotoUrl(item, "photo_300");
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        return url;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    public async Task<IReadOnlyList<string>> GetLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var parameters = new Dictionary<string, string>
            {
                ["audio_id"] = $"{track.OwnerId}_{track.Id}",
            };
            if (!string.IsNullOrWhiteSpace(track.AccessKey))
            {
                parameters["access_key"] = track.AccessKey;
            }

            var response = await CallAsync(
                    "audio.getLyrics",
                    parameters,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!response.TryGetProperty("lyrics", out var lyrics)
                || !lyrics.TryGetProperty("text", out var text))
            {
                return Array.Empty<string>();
            }

            if (text.ValueKind == JsonValueKind.Array)
            {
                return text.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToArray();
            }

            if (text.ValueKind == JsonValueKind.String)
            {
                return (text.GetString() ?? string.Empty)
                    .Replace("\r\n", "\n")
                    .Replace('\r', '\n')
                    .Split('\n');
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Lyrics are optional: fall back to Genius.
        }

        return Array.Empty<string>();
    }

    public async Task<VkAudioTrack?> GetTrackByIdAsync(
        long ownerId,
        long audioId,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.getById",
                new Dictionary<string, string>
                {
                    ["audios"] = $"{ownerId}_{audioId}",
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response).FirstOrDefault();
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetTracksByIdsAsync(
        IReadOnlyList<string> audioIds,
        CancellationToken cancellationToken = default)
    {
        if (audioIds.Count == 0)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var result = new List<VkAudioTrack>();
        var cancelled = false;
        foreach (var chunk in audioIds.Chunk(50))
        {
            if (cancelled)
            {
                break;
            }

            try
            {
                var response = await CallAsync(
                        "audio.getById",
                        new Dictionary<string, string>
                        {
                            ["audios"] = string.Join(",", chunk),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                result.AddRange(ParseTracks(response));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Одна недоступная запись не должна отменять остальные:
                // повторяем пачку по одному id.
                foreach (var audioId in chunk)
                {
                    try
                    {
                        var single = await CallAsync(
                                "audio.getById",
                                new Dictionary<string, string>
                                {
                                    ["audios"] = audioId,
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                        result.AddRange(ParseTracks(single));
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                    catch (Exception)
                    {
                        // Пропускаем недоступную запись.
                    }
                }
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetAlbumTracksAsync(
        long ownerId,
        long albumId,
        string? accessKey = null,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, string>
        {
            ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
            ["album_id"] = albumId.ToString(CultureInfo.InvariantCulture),
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(accessKey))
        {
            parameters["access_key"] = accessKey;
        }

        var response = await CallAsync("audio.get", parameters, cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<IReadOnlyList<VkAudioTrack>> SearchAsync(
        string query,
        int count = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.search",
                new Dictionary<string, string>
                {
                    ["q"] = query.Trim(),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    ["sort"] = "0",
                    ["autocomplete"] = "1",
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public Task AddAsync(VkAudioTrack track, CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.add",
            TrackParameters(track),
            cancellationToken);

    public Task DeleteAsync(VkAudioTrack track, CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.delete",
            TrackParameters(track),
            cancellationToken);

    private static Dictionary<string, string> TrackParameters(VkAudioTrack track)
    {
        var parameters = new Dictionary<string, string>
        {
            ["audio_id"] = track.Id.ToString(CultureInfo.InvariantCulture),
            ["owner_id"] = track.OwnerId.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(track.AccessKey))
        {
            parameters["access_key"] = track.AccessKey;
        }

        return parameters;
    }

    public Task AddToPlaylistAsync(
        VkPlaylist playlist,
        VkAudioTrack track,
        CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.addToPlaylist",
            new Dictionary<string, string>
            {
                ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                ["audio_ids"] = track.Key,
            },
            cancellationToken);

    public Task RemoveFromPlaylistAsync(
        VkPlaylist playlist,
        VkAudioTrack track,
        CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.removeFromPlaylist",
            new Dictionary<string, string>
            {
                ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                ["audio_ids"] = track.Key,
            },
            cancellationToken);

    public async Task AddToPlaylistAsync(
        VkPlaylist playlist,
        IReadOnlyCollection<VkAudioTrack> tracks,
        CancellationToken cancellationToken = default)
    {
        foreach (var chunk in tracks.Chunk(50))
        {
            await CallAsync(
                    "audio.addToPlaylist",
                    new Dictionary<string, string>
                    {
                        ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                        ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                        ["audio_ids"] = string.Join(",", chunk.Select(track => track.Key)),
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            // Не отправляем сотни треков одним потоком — VK включает
            // flood control и тогда весь перенос откатывается.
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RemoveFromPlaylistAsync(
        VkPlaylist playlist,
        IReadOnlyCollection<VkAudioTrack> tracks,
        CancellationToken cancellationToken = default)
    {
        foreach (var chunk in tracks.Chunk(50))
        {
            await CallAsync(
                    "audio.removeFromPlaylist",
                    new Dictionary<string, string>
                    {
                        ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                        ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                        ["audio_ids"] = string.Join(",", chunk.Select(track => track.Key)),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<VkPlaylist?> CreatePlaylistAsync(
        long ownerId,
        string title,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.createPlaylist",
                new Dictionary<string, string>
                {
                    ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
                    ["title"] = title.Trim(),
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (response.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var playlist = JsonSerializer.Deserialize<VkPlaylist>(response.GetRawText(), JsonOptions);
        if (playlist is not null && playlist.Id != 0)
        {
            playlist.OwnerId = playlist.OwnerId != 0 ? playlist.OwnerId : ownerId;
            playlist.Title = string.IsNullOrWhiteSpace(playlist.Title) ? title.Trim() : playlist.Title;
            return playlist;
        }

        return null;
    }

    public async Task EditPlaylistTitleAsync(
        VkPlaylist playlist,
        string title,
        CancellationToken cancellationToken = default)
    {
        await CallAsync(
                "audio.editPlaylist",
                new Dictionary<string, string>
                {
                    ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                    ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                    ["title"] = title.Trim(),
                    ["description"] = playlist.Description ?? string.Empty,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> DeletePlaylistAsync(
        VkPlaylist playlist,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await CallAsync(
                    "audio.deletePlaylist",
                    new Dictionary<string, string>
                    {
                        ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                        ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<byte[]?> DownloadCaptchaAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            var fullUrl = url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? url
                : "https://vk.com" + (url.StartsWith('/') ? url : "/" + url);
            using var response = await Http.GetAsync(fullUrl, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<JsonElement> CallAsync(
        string method,
        Dictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Token))
        {
            throw new VkApiException(5, "Требуется вход в VK.");
        }

        var form = new Dictionary<string, string>(parameters)
        {
            ["access_token"] = Token,
            ["v"] = ApiVersion,
            ["lang"] = "ru",
            ["https"] = "1",
        };

        using var content = new FormUrlEncodedContent(form);
        using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl + method) { Content = content };
        ApplyHeaders(request, ClientKind);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)
            || (body[0] != '{' && body[0] != '['))
        {
            var preview = body.Length > 180 ? body[..180] : body;
            throw new VkApiException(
                0,
                "VK API вернул не JSON. Проверьте интернет/токен. Ответ: " + preview.Trim());
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            var code = error.TryGetProperty("error_code", out var codeElement)
                       && codeElement.TryGetInt32(out var c)
                ? c
                : 0;
            var message = error.TryGetProperty("error_msg", out var messageElement)
                ? messageElement.GetString() ?? "Ошибка VK."
                : "Ошибка VK.";
            throw new VkApiException(code, code == 5 ? "Сессия VK истекла. Войдите заново." : message);
        }

        return root.TryGetProperty("response", out var responseElement)
            ? responseElement.Clone()
            : default;
    }

    private static void ApplyHeaders(HttpRequestMessage request, VkClientKind client)
    {
        if (client == VkClientKind.Kate)
        {
            request.Headers.UserAgent.ParseAdd(KateUserAgent);
            return;
        }

        request.Headers.UserAgent.ParseAdd(AndroidUserAgent);
        request.Headers.Referrer = new Uri("https://id.vk.ru/");
        request.Headers.TryAddWithoutValidation("Origin", "https://id.vk.ru");
        request.Headers.TryAddWithoutValidation("X-VK-Android-Client", "new");
        request.Headers.TryAddWithoutValidation("X-Quic", "1");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
        request.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Platform", "\"Android\"");
        request.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", "?1");
        request.Headers.TryAddWithoutValidation(
            "Sec-Ch-Ua",
            "\"Google Chrome\";v=\"117\", \"Not;A=Brand\";v=\"8\", \"Chromium\";v=\"117\"");
    }

    private static IReadOnlyList<VkAudioTrack> ParseTracks(JsonElement response)
    {
        var items = response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("items", out var value)
            ? value
            : response;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioTrack>();
        }

        return JsonSerializer.Deserialize<List<VkAudioTrack>>(items.GetRawText(), JsonOptions)
               is { } tracks
            ? tracks.Select(track =>
            {
                track.IsCensored = CensorBypassService.LooksCensored(
                    track.Title,
                    track.Album?.Title);
                return track;
            }).ToList()
            : new List<VkAudioTrack>();
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }
}
