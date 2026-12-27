using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Общий слой загрузки байтов изображений для обложек, аватарок и палитры трека.
/// Одинаковые URL скачиваются один раз (общий in-flight запрос), результат
/// сохраняется на диск в data\cache\covers\music и переиспользуется после
/// переключения сервисов, вытеснения из памяти и перезапуска приложения.
/// </summary>
public static class ImageBytesCache
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim Gate = new(12, 12);
    private static readonly ConcurrentDictionary<string, Task<byte[]?>> InFlight = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> Failures = new(StringComparer.Ordinal);
    private static readonly string DiskCacheDir = Path.Combine(AppPaths.DataDir, "cache", "covers", "music");
    private const long DiskCacheLimitBytes = 192L * 1024 * 1024;
    private const int DiskCacheLimitFiles = 3500;
    private const int FailureCooldownMs = 30_000;
    private static int _diskWrites;
    private static int _pruning;

    /// <summary>
    /// Возвращает байты изображения. Отмена вызывающего кода не прерывает общий
    /// запрос — он всё равно пригодится другим карточкам и попадёт в кэш.
    /// </summary>
    public static async Task<byte[]?> GetAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (Failures.TryGetValue(url, out var failedAt)
            && Environment.TickCount64 - failedAt < FailureCooldownMs)
        {
            return null;
        }

        var task = InFlight.GetOrAdd(url, static key => LoadAsync(key));
        _ = task.ContinueWith(
            completed =>
            {
                if (InFlight.TryGetValue(url, out var current)
                    && ReferenceEquals(current, completed))
                {
                    InFlight.TryRemove(url, out _);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return cancellationToken.CanBeCanceled
            ? await task.WaitAsync(cancellationToken).ConfigureAwait(false)
            : await task.ConfigureAwait(false);
    }

    /// <summary>Помечает URL как временно недоступный и удаляет битый дисковый файл.</summary>
    public static void ReportDecodeFailure(string url)
    {
        Failures[url] = Environment.TickCount64;
        TryDeleteDiskFile(url);
    }

    private static async Task<byte[]?> LoadAsync(string url)
    {
        try
        {
            var cached = await TryReadDiskAsync(url).ConfigureAwait(false);
            if (cached is { Length: > 0 })
            {
                return cached;
            }

            byte[]? downloaded = null;
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                downloaded = await DownloadWithRetryAsync(url).ConfigureAwait(false);
            }
            finally
            {
                Gate.Release();
            }

            if (downloaded is null || downloaded.Length == 0)
            {
                RememberFailure(url);
                return null;
            }

            QueueDiskWrite(url, downloaded);
            return downloaded;
        }
        catch (Exception)
        {
            RememberFailure(url);
            return null;
        }
    }

    private static async Task<byte[]?> DownloadWithRetryAsync(string url)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var response = await Http
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound
                                                       or HttpStatusCode.Forbidden
                                                       or HttpStatusCode.BadRequest
                                                       or HttpStatusCode.Unauthorized
                                                       or HttpStatusCode.Gone)
            {
                // Постоянная ошибка — повторять бессмысленно.
                return null;
            }
            catch (Exception) when (attempt == 0)
            {
                // Кратковременный обрыв или таймаут — одна повторная попытка.
                await Task.Delay(250).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        return null;
    }

    private static void RememberFailure(string url)
    {
        Failures[url] = Environment.TickCount64;
        if (Failures.Count > 2000)
        {
            var cutoff = Environment.TickCount64 - FailureCooldownMs;
            foreach (var pair in Failures)
            {
                if (pair.Value < cutoff)
                {
                    Failures.TryRemove(pair.Key, out _);
                }
            }
        }
    }

    private static async Task<byte[]?> TryReadDiskAsync(string url)
    {
        var path = DiskPathFor(url);
        if (path is null)
        {
            return null;
        }

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                TryDeletePath(path);
                return null;
            }

            try
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch (Exception)
            {
                // Отметка времени нужна только для LRU-очистки.
            }

            return bytes;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void QueueDiskWrite(string url, byte[] bytes)
    {
        var path = DiskPathFor(url);
        if (path is null || bytes.Length == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            string? temp = null;
            try
            {
                if (File.Exists(path))
                {
                    return;
                }

                Directory.CreateDirectory(DiskCacheDir);
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
                temp = null;
            }
            catch (Exception)
            {
                if (temp is not null)
                {
                    TryDeletePath(temp);
                }
            }
            finally
            {
                if (Interlocked.Increment(ref _diskWrites) % 48 == 0)
                {
                    PruneDiskCache();
                }
            }
        });
    }

    private static void TryDeleteDiskFile(string url)
    {
        var path = DiskPathFor(url);
        if (path is not null)
        {
            TryDeletePath(path);
        }
    }

    private static void TryDeletePath(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Файл может быть занят или уже удалён.
        }
    }

    private static string? DiskPathFor(string url)
    {
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
            return Path.Combine(DiskCacheDir, hash + ".img");
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void PruneDiskCache()
    {
        if (Interlocked.Exchange(ref _pruning, 1) == 1)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var directory = new DirectoryInfo(DiskCacheDir);
                if (!directory.Exists)
                {
                    return;
                }

                var files = directory.GetFiles("*.img");
                long total = 0;
                foreach (var file in files)
                {
                    total += file.Length;
                }

                if (total <= DiskCacheLimitBytes && files.Length <= DiskCacheLimitFiles)
                {
                    return;
                }

                var targetBytes = DiskCacheLimitBytes * 85 / 100;
                var targetFiles = DiskCacheLimitFiles * 85 / 100;
                var count = files.Length;
                foreach (var file in files.OrderBy(item => item.LastWriteTimeUtc))
                {
                    var length = file.Length;
                    try
                    {
                        file.Delete();
                        total -= length;
                        count--;
                    }
                    catch (Exception)
                    {
                        // Занятый файл пропускаем.
                    }

                    if (total <= targetBytes && count <= targetFiles)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
                // Очистка кэша не должна влиять на загрузку изображений.
            }
            finally
            {
                Interlocked.Exchange(ref _pruning, 0);
            }
        });
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = 32,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36");
        client.DefaultRequestVersion = HttpVersion.Version20;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        return client;
    }
}
