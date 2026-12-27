using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Discord Rich Presence через локальный IPC-канал Discord (без внешних библиотек).
/// Показывает текущий трек, исполнителя, источник и прогресс.
/// </summary>
public sealed class DiscordRpcService : IDisposable
{
    /// <summary>Встроенное приложение ZOC в Discord Developer Portal.</summary>
    public const string DefaultAppId = "1582035844980539444";

    private const string YandexIconUrl =
        "https://cdn.jsdelivr.net/gh/Fastorian/ZOC@main/src/Zoc.App/Assets/Services/yandex.png";
    private const string VkIconUrl =
        "https://cdn.jsdelivr.net/gh/Fastorian/ZOC@main/src/Zoc.App/Assets/Services/vk.png";

    private readonly AppSettings _settings;
    private readonly MusicPlayerViewModel _player;
    private CancellationTokenSource? _cts;
    private string _statusText = "Отключено";
    private bool _disposed;

    public event Action? StatusChanged;

    public DiscordRpcService(AppSettings settings, MusicPlayerViewModel player)
    {
        _settings = settings;
        _player = player;
    }

    public string StatusText => _statusText;

    public void RefreshConfiguration()
    {
        if (_disposed)
        {
            return;
        }

        CancelLoop();

        if (!_settings.DiscordRpcEnabled)
        {
            SetStatus("Отключено");
            return;
        }

        var appId = ResolveAppId();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => RunAsync(appId, token), token);
    }

    private static string ResolveAppId() => DefaultAppId;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelLoop();
    }

    private void CancelLoop()
    {
        var cts = _cts;
        _cts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Уже остановлен.
        }
    }

    private async Task RunAsync(string appId, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!_settings.DiscordRpcEnabled
                || !string.Equals(ResolveAppId(), appId, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                using var pipe = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                await HandshakeAsync(pipe, appId, cancellationToken).ConfigureAwait(false);
                SetStatus("Подключено к Discord");

                string? lastSignature = null;
                DateTime lastSentUtc = DateTime.MinValue;
                var lastPosition = 0.0;

                while (!cancellationToken.IsCancellationRequested
                       && _settings.DiscordRpcEnabled
                       && string.Equals(ResolveAppId(), appId, StringComparison.Ordinal))
                {
                    var now = DateTime.UtcNow;
                    var signature = BuildSignature();
                    var playing = _player.IsPlaying && _player.Current is not null;
                    var expectedPosition = lastPosition
                                           + (playing && lastSentUtc != DateTime.MinValue
                                               ? Math.Max(0, (now - lastSentUtc).TotalSeconds)
                                               : 0);
                    var seeked = Math.Abs(_player.PositionSeconds - expectedPosition) > 3.0;
                    var heartbeat = (now - lastSentUtc).TotalSeconds >= 15;

                    if (!string.Equals(signature, lastSignature, StringComparison.Ordinal)
                        || seeked
                        || heartbeat)
                    {
                        await SendActivityAsync(pipe, BuildActivity(), cancellationToken)
                            .ConfigureAwait(false);
                        lastSignature = signature;
                        lastSentUtc = now;
                        lastPosition = _player.PositionSeconds;
                    }

                    await Task.Delay(900, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    SetStatus("Ожидание Discord…");
                    try
                    {
                        await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
    }

    private string BuildSignature()
    {
        var track = _player.Current;
        if (track is null)
        {
            return "none";
        }

        return string.Join(
            "|",
            track.Key,
            _player.IsPlaying ? "1" : "0",
            _settings.DiscordRpcShowTitle ? "1" : "0",
            _settings.DiscordRpcShowArtist ? "1" : "0",
            _settings.DiscordRpcShowSource ? "1" : "0",
            _settings.DiscordRpcShowTime ? "1" : "0",
            _settings.DiscordRpcShowCover ? "1" : "0");
    }

    private Dictionary<string, object?>? BuildActivity()
    {
        var track = _player.Current;
        if (track is null)
        {
            return null;
        }

        var showTitle = _settings.DiscordRpcShowTitle;
        var showArtist = _settings.DiscordRpcShowArtist;
        var showSource = _settings.DiscordRpcShowSource;
        var showTime = _settings.DiscordRpcShowTime;
        var showCover = _settings.DiscordRpcShowCover;

        var title = (track.DisplayTitle ?? string.Empty).Trim();
        var artist = (track.DisplayArtist ?? string.Empty).Trim();
        var isYandex = string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase);
        var sourceName = isYandex ? "Яндекс Музыка" : "VK Музыка";
        var sourceIconUrl = isYandex ? YandexIconUrl : VkIconUrl;

        var details = showTitle && title.Length > 0
            ? title
            : "Слушает музыку в ZOC";
        var stateParts = new List<string>();
        if (showArtist && artist.Length > 0)
        {
            stateParts.Add(artist);
        }

        if (showSource)
        {
            stateParts.Add(sourceName);
        }

        var activity = new Dictionary<string, object?>
        {
            ["type"] = 2,
            ["details"] = Truncate(details, 128),
            ["instance"] = false,
        };

        if (stateParts.Count > 0)
        {
            activity["state"] = Truncate(string.Join(" · ", stateParts), 128);
        }

        var duration = _player.DurationSeconds;
        var position = Math.Max(0, _player.PositionSeconds);
        if (showTime && _player.IsPlaying && duration > 0.5)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var clampedPosition = (long)Math.Clamp(position, 0, Math.Max(0, duration - 1));
            var start = now - clampedPosition;
            var end = start + (long)Math.Ceiling(duration);
            if (end > start)
            {
                activity["timestamps"] = new Dictionary<string, object?>
                {
                    ["start"] = start,
                    ["end"] = end,
                };
            }
        }

        var assets = new Dictionary<string, object?>();
        var coverUrl = (track.ThumbUrl ?? string.Empty).Trim();
        if (showCover
            && coverUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && coverUrl.Length <= 512)
        {
            assets["large_image"] = coverUrl;
            assets["large_text"] = Truncate(
                title.Length > 0 ? title : "ZOC",
                128);
        }

        if (showSource)
        {
            assets["small_image"] = sourceIconUrl;
            assets["small_text"] = sourceName;
        }

        if (assets.Count > 0)
        {
            activity["assets"] = assets;
        }

        return activity;
    }

    private async Task SendActivityAsync(
        Stream pipe,
        Dictionary<string, object?>? activity,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = new Dictionary<string, object?>
            {
                ["pid"] = Environment.ProcessId,
                ["activity"] = activity,
            },
            ["nonce"] = Guid.NewGuid().ToString("N"),
        };
        var json = JsonSerializer.Serialize(payload);
        await WriteFrameAsync(pipe, 1, json, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var i = 0; i < 10; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(
                ".",
                $"discord-ipc-{i}",
                PipeDirection.InOut,
                PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(180, cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex)
            {
                lastError = ex;
                pipe.Dispose();
            }
        }

        throw new IOException("Discord IPC не найден.", lastError);
    }

    private static async Task HandshakeAsync(
        Stream pipe,
        string appId,
        CancellationToken cancellationToken)
    {
        var handshake = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["v"] = 1,
            ["client_id"] = appId,
        });
        await WriteFrameAsync(pipe, 0, handshake, cancellationToken).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var (opcode, payload) = await ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false);
        if (opcode == 2
            || payload.Contains("error", StringComparison.OrdinalIgnoreCase)
               && payload.Contains("code", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Discord отклонил подключение: " + payload);
        }
    }

    private static async Task WriteFrameAsync(
        Stream stream,
        int opcode,
        string json,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, opcode);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), bytes.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(int Opcode, string Payload)> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var opcode = BinaryPrimitives.ReadInt32LittleEndian(header);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length < 0 || length > 1024 * 1024)
        {
            throw new IOException("Некорректный кадр Discord IPC.");
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return (opcode, Encoding.UTF8.GetString(payload));
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private void SetStatus(string status)
    {
        if (string.Equals(_statusText, status, StringComparison.Ordinal))
        {
            return;
        }

        _statusText = status;
        StatusChanged?.Invoke();
    }
}
