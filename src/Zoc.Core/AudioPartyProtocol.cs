using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

public sealed class AudioPartyException : Exception
{
    public AudioPartyException(string message)
        : base(message)
    {
    }
}

public static class AudioPartyProtocol
{
    public const int DiscoveryPort = 45842;
    public const int DefaultTcpPort = 45843;
    public const string DiscoveryPrefix = "ZOCAP1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const int RoomKeyIterations = 60000;

    /// <summary>
    /// Ключ комнаты, выводимый из логина и пароля (PBKDF2-SHA256). Хост хранит
    /// только ключ, а не пароль; тот же ключ получает каждый участник после входа,
    /// поэтому любой из них может принять комнату при смене хоста.
    /// </summary>
    public static string DeriveRoomKey(string login, string password)
    {
        var salt = Encoding.UTF8.GetBytes("ZOCAP-room-key|" + (login ?? string.Empty).Trim().ToLowerInvariant());
        var key = Rfc2898DeriveBytes.Pbkdf2(
            password ?? string.Empty,
            salt,
            RoomKeyIterations,
            HashAlgorithmName.SHA256,
            32);
        return Convert.ToBase64String(key);
    }

    public static string ComputeProof(string password, string nonce)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(password ?? string.Empty));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(nonce ?? string.Empty)));
    }

    public static bool VerifyProof(string password, string nonce, string? proof)
    {
        if (string.IsNullOrEmpty(proof))
        {
            return false;
        }

        try
        {
            var expected = Convert.FromBase64String(ComputeProof(password, nonce));
            var actual = Convert.FromBase64String(proof);
            return expected.Length == actual.Length
                   && CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string SanitizeName(string? name)
    {
        var value = (name ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            value = Environment.UserName;
        }

        var builder = new StringBuilder(Math.Min(value.Length, 32));
        foreach (var ch in value)
        {
            if (builder.Length >= 32)
            {
                break;
            }

            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? "Гость" : result;
    }

    public static double ClampSpeed(double speed)
    {
        if (double.IsNaN(speed) || double.IsInfinity(speed) || speed <= 0)
        {
            return 1.0;
        }

        return Math.Clamp(Math.Round(speed, 3), 0.5, 2.0);
    }

    public static string Serialize(AudioPartyMessage message) =>
        JsonSerializer.Serialize(message, JsonOptions);

    public static AudioPartyMessage? Deserialize(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AudioPartyMessage>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryParseDirectAddress(
        string? address,
        out string host,
        out int port)
    {
        host = string.Empty;
        port = DefaultTcpPort;
        var value = (address ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return false;
        }

        // Пользователь может ввести "192.168.1.10", "192.168.1.10:45843"
        // или "host:port". IPv6 без скобок не поддерживаем — для LAN хватает IPv4.
        var separator = value.LastIndexOf(':');
        if (separator > 0 && separator < value.Length - 1)
        {
            var portPart = value[(separator + 1)..];
            if (int.TryParse(portPart, out var parsedPort)
                && parsedPort is > 0 and <= 65535)
            {
                host = value[..separator].Trim().Trim('[', ']');
                port = parsedPort;
                return host.Length > 0;
            }
        }

        host = value.Trim('[', ']');
        return host.Length > 0;
    }
}

public sealed class AudioPartyMessage
{
    public string Type { get; set; } = string.Empty;
    public string? Action { get; set; }
    public string? RequestId { get; set; }
    public string? Login { get; set; }
    public string? Name { get; set; }
    public string? Nonce { get; set; }
    public string? Proof { get; set; }
    public string? Error { get; set; }
    public string? ParticipantId { get; set; }
    public string? HostName { get; set; }
    public string? RoomId { get; set; }
    public string? ItemId { get; set; }
    public int? TcpPort { get; set; }
    public bool? IsPlaying { get; set; }
    public bool? LanJoin { get; set; }
    public string? RoomKey { get; set; }
    public string? RejoinId { get; set; }
    public string? HostAddress { get; set; }
    public bool? AllowLan { get; set; }
    public AudioPartyHostSeed? HostSeed { get; set; }
    public double? PositionSeconds { get; set; }
    public double? Speed { get; set; }
    public long? ClientTimeMs { get; set; }
    public long? HostTimeMs { get; set; }
    public List<AudioPartyTrack>? Tracks { get; set; }
    public AudioPartyRoomSnapshot? Snapshot { get; set; }
    public List<AudioPartyParticipant>? Participants { get; set; }
    public List<AudioPartyQueueItem>? Queue { get; set; }
    public AudioPartyPlaybackState? State { get; set; }
}

public sealed class AudioPartyTrack
{
    public string Service { get; set; } = "vk";
    public long Id { get; set; }
    public long OwnerId { get; set; }
    public string? AccessKey { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int Duration { get; set; }
    public long AlbumId { get; set; }
    public string? AlbumTitle { get; set; }
    public string? ThumbUrl { get; set; }
    public bool HasLyrics { get; set; }
    public bool IsCensored { get; set; }
    public bool IsExplicit { get; set; }

    public static AudioPartyTrack FromTrack(VkAudioTrack track)
    {
        var service = string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase)
            ? "yandex"
            : "vk";
        return new AudioPartyTrack
        {
            Service = service,
            Id = track.Id,
            OwnerId = track.OwnerId,
            AccessKey = track.AccessKey,
            Title = track.DisplayTitle,
            Artist = track.DisplayArtist,
            Duration = track.Duration,
            AlbumId = track.Album?.Id ?? 0,
            AlbumTitle = track.Album?.Title,
            ThumbUrl = track.Album?.Thumb?.Best,
            HasLyrics = track.HasLyrics,
            IsCensored = track.IsCensored,
            IsExplicit = track.IsExplicit || track.IsExplicitLegacy,
        };
    }

    public VkAudioTrack ToTrack()
    {
        var track = new VkAudioTrack
        {
            Service = string.Equals(Service, "yandex", StringComparison.OrdinalIgnoreCase)
                ? "yandex"
                : "vk",
            Id = Id,
            OwnerId = OwnerId,
            AccessKey = AccessKey,
            Artist = Artist,
            Title = Title,
            Duration = Duration,
            HasLyrics = HasLyrics,
            IsCensored = IsCensored,
            IsExplicit = IsExplicit,
            IsExplicitLegacy = IsExplicit,
        };

        if (AlbumId > 0
            || !string.IsNullOrWhiteSpace(AlbumTitle)
            || !string.IsNullOrWhiteSpace(ThumbUrl))
        {
            track.Album = new VkAudioAlbum
            {
                Id = AlbumId,
                Title = AlbumTitle ?? string.Empty,
                Thumb = string.IsNullOrWhiteSpace(ThumbUrl)
                    ? null
                    : new VkAudioThumb
                    {
                        Photo600 = ThumbUrl,
                        Photo300 = ThumbUrl,
                        Photo270 = ThumbUrl,
                        Photo135 = ThumbUrl,
                        Photo68 = ThumbUrl,
                    },
            };
        }

        return track;
    }
}

public sealed class AudioPartyQueueItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public AudioPartyTrack Track { get; set; } = new();
    public string AddedBy { get; set; } = string.Empty;
}

public sealed class AudioPartyParticipant
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsHost { get; set; }
}

public sealed class AudioPartyPlaybackState
{
    public string? CurrentItemId { get; set; }
    public bool IsPlaying { get; set; }
    public double PositionSeconds { get; set; }
    public double Speed { get; set; } = 1.0;
    public long Sequence { get; set; }
}

public sealed class AudioPartyRoomSnapshot
{
    public string RoomId { get; set; } = string.Empty;
    public string Login { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public List<AudioPartyParticipant> Participants { get; set; } = new();
    public List<AudioPartyQueueItem> Queue { get; set; } = new();
    public AudioPartyPlaybackState State { get; set; } = new();
}

/// <summary>
/// Комната, найденная сканированием локальной сети: хост подтвердил, что
/// запрос пришёл из его же подсети, и разрешил вход без пароля.
/// </summary>
public sealed class AudioPartyLanRoom
{
    public string Login { get; init; } = string.Empty;
    public string HostName { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public string RoomId { get; init; } = string.Empty;
    public int Participants { get; init; }

    public string Title => $"Комната «{Login}»";

    public string Details => $"Хост: {HostName} • участников: {Participants} • {Host}:{Port}";
}

/// <summary>Состояние комнаты, которое передаётся новому хосту при смене хоста.</summary>
public sealed class AudioPartyHostSeed
{
    public string Login { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string RoomKey { get; set; } = string.Empty;
    public string RoomId { get; set; } = string.Empty;
    public string HostParticipantId { get; set; } = string.Empty;
    public string HostParticipantName { get; set; } = string.Empty;
    public bool AllowLanPasswordless { get; set; } = true;
    public List<AudioPartyParticipant> Participants { get; set; } = new();
    public List<AudioPartyQueueItem> Queue { get; set; } = new();
    public AudioPartyPlaybackState State { get; set; } = new();
}

/// <summary>Результат передачи прав хоста другому участнику.</summary>
public sealed class AudioPartyHostHandoffResult
{
    public bool Success { get; init; }
    public bool NoGuests { get; init; }
    public string? Error { get; init; }
    public string NewHostParticipantId { get; init; } = string.Empty;
    public string NewHostName { get; init; } = string.Empty;
    public string NewHostAddress { get; init; } = string.Empty;
    public int NewHostPort { get; init; }
}

/// <summary>Сообщение «хост сменился»: к кому и по какому адресу переподключаться.</summary>
public sealed class AudioPartyHostChange
{
    public string NewHostId { get; init; } = string.Empty;
    public string NewHostName { get; init; } = string.Empty;
    public string HostAddress { get; init; } = string.Empty;
    public int Port { get; init; }
}

/// <summary>Сохранённая комната: очередь и позиция, чтобы восстановить её при повторном создании.</summary>
public sealed class AudioPartySavedRoom
{
    public string Login { get; set; } = string.Empty;

    /// <summary>
    /// Ключ комнаты (PBKDF2 от логина и пароля, не сам пароль). Позволяет воссоздать
    /// комнату в один клик кнопкой «Создать снова»: гости с прежним паролем
    /// вычисляют такой же ключ и могут подключаться как обычно.
    /// </summary>
    public string RoomKey { get; set; } = string.Empty;

    public List<AudioPartyQueueItem> Queue { get; set; } = new();
    public string? CurrentItemId { get; set; }
    public double PositionSeconds { get; set; }
    public double Speed { get; set; } = 1.0;
    public DateTimeOffset SavedAt { get; set; }

    [JsonIgnore]
    public string Title => $"Комната «{Login}»";

    [JsonIgnore]
    public int TrackCount => Queue?.Count ?? 0;

    [JsonIgnore]
    public string Details
    {
        get
        {
            var count = TrackCount;
            var mod10 = count % 10;
            var mod100 = count % 100;
            var noun = mod10 == 1 && mod100 != 11
                ? "трек"
                : mod10 is >= 2 and <= 4 && mod100 is < 12 or > 14
                    ? "трека"
                    : "треков";
            return $"{count} {noun} • сохранена {SavedAt.ToLocalTime():dd.MM.yyyy HH:mm}";
        }
    }
}

public sealed class AudioPartyEndpoint
{
    public string Login { get; init; } = string.Empty;
    public string HostName { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public string RoomId { get; init; } = string.Empty;

    public IPEndPoint ToIpEndPoint()
    {
        if (IPAddress.TryParse(Host, out var ip))
        {
            return new IPEndPoint(ip, Port);
        }

        var addresses = Dns.GetHostAddresses(Host)
            .Where(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .ToArray();
        if (addresses.Length == 0)
        {
            throw new AudioPartyException("Не удалось определить адрес хоста комнаты.");
        }

        return new IPEndPoint(addresses[0], Port);
    }
}
