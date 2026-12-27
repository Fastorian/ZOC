using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Zoc.Core;

/// <summary>
/// Клиент комнаты «Аудиопати»: находит комнату по логину в локальной сети
/// (UDP broadcast + широковещательные объявления хоста), проходит проверку
/// ключа комнаты по HMAC-запросу и получает авторитетные обновления
/// очереди/воспроизведения от хоста.
/// </summary>
public sealed class AudioPartyClient : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveTask;
    private int _closed;
    private int _kicked;
    private int _roomClosed;

    private AudioPartyClient(
        TcpClient tcp,
        StreamReader reader,
        StreamWriter writer,
        string login,
        string hostName,
        string roomId,
        string participantId,
        string roomKey,
        bool allowLanPasswordless,
        AudioPartyRoomSnapshot initialSnapshot,
        string serverAddress,
        int serverPort)
    {
        _tcp = tcp;
        _reader = reader;
        _writer = writer;
        Login = login;
        HostName = hostName;
        RoomId = roomId;
        ParticipantId = participantId;
        RoomKey = roomKey;
        AllowLanPasswordless = allowLanPasswordless;
        InitialSnapshot = initialSnapshot;
        ServerAddress = serverAddress;
        ServerPort = serverPort;
    }

    public string Login { get; }
    public string HostName { get; }
    public string RoomId { get; }
    public string ParticipantId { get; }
    public string RoomKey { get; }
    public bool AllowLanPasswordless { get; }

    /// <summary>Адрес и порт хоста, к которому подключён клиент (для переподключения при обрыве).</summary>
    public string ServerAddress { get; }
    public int ServerPort { get; }
    public AudioPartyRoomSnapshot InitialSnapshot { get; }
    public bool IsConnected => Volatile.Read(ref _closed) == 0;
    public bool KickedByHost => Volatile.Read(ref _kicked) == 1;

    /// <summary>Хост явно закрыл комнату (сообщение room_closed), а не оборвалась связь.</summary>
    public bool RoomClosedByHost => Volatile.Read(ref _roomClosed) == 1;

    public event Action<AudioPartyRoomSnapshot>? SnapshotReceived;
    public event Action<List<AudioPartyParticipant>>? ParticipantsChanged;
    public event Action<List<AudioPartyQueueItem>>? QueueChanged;
    public event Action<AudioPartyPlaybackState>? StateReceived;
    public event Action<string?>? Disconnected;
    public event Action<AudioPartyHostSeed>? BecomeHostRequested;
    public event Action<AudioPartyHostChange>? HostChanged;

    // ===================== Обнаружение комнат =====================

    public static async Task<AudioPartyEndpoint?> DiscoverAsync(
        string login,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var cleanLogin = (login ?? string.Empty).Trim();
        if (cleanLogin.Length == 0)
        {
            return null;
        }

        var packet = Encoding.UTF8.GetBytes(
            AudioPartyProtocol.DiscoveryPrefix + "|discover|" + Uri.EscapeDataString(cleanLogin));
        var targets = BuildDiscoveryTargets();
        var timeoutMs = Math.Max(400, (int)timeout.TotalMilliseconds);
        var deadline = Environment.TickCount64 + timeoutMs;

        using var request = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        request.EnableBroadcast = true;
        // Второй сокет слушает широковещательные объявления хостов на порту обнаружения:
        // так комната находится, даже если unicast-ответ на запрос не доходит.
        using var announce = TryCreateBroadcastListener();
        try
        {
            var lastSent = 0L;
            while (Environment.TickCount64 < deadline)
            {
                var now = Environment.TickCount64;
                if (now - lastSent >= 450)
                {
                    lastSent = now;
                    await SendToTargetsAsync(request, packet, targets).ConfigureAwait(false);
                }

                var wait = (int)Math.Min(140, Math.Max(1, deadline - Environment.TickCount64));
                var reply = await TryReceiveAsync(request, wait, cancellationToken).ConfigureAwait(false);
                while (reply is not null)
                {
                    var endpoint = ParseRoomReply(reply.Value, cleanLogin);
                    if (endpoint is not null)
                    {
                        return endpoint;
                    }

                    reply = await TryReceiveAsync(request, 1, cancellationToken).ConfigureAwait(false);
                }

                if (announce is not null)
                {
                    var waitAnnounce = (int)Math.Min(70, Math.Max(1, deadline - Environment.TickCount64));
                    var announcement = await TryReceiveAsync(announce, waitAnnounce, cancellationToken).ConfigureAwait(false);
                    while (announcement is not null)
                    {
                        if (TryParseAnnouncement(announcement.Value, requireLan: false, out var info)
                            && string.Equals(info.Login, cleanLogin, StringComparison.OrdinalIgnoreCase))
                        {
                            return info.ToEndpoint();
                        }

                        announcement = await TryReceiveAsync(announce, 1, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Комната не найдена.
        }

        return null;
    }

    /// <summary>
    /// Сканирует локальные сети, к которым подключён пользователь, и возвращает
    /// комнаты, хосты которых находятся в той же подсети и разрешают вход без пароля.
    /// Учитываются и ответы на запрос, и периодические объявления хостов.
    /// </summary>
    public static async Task<IReadOnlyList<AudioPartyLanRoom>> ScanAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var packet = Encoding.UTF8.GetBytes(AudioPartyProtocol.DiscoveryPrefix + "|scan");
        var targets = BuildDiscoveryTargets();
        var timeoutMs = Math.Max(300, (int)timeout.TotalMilliseconds);
        var deadline = Environment.TickCount64 + timeoutMs;
        var rooms = new Dictionary<string, AudioPartyLanRoom>(StringComparer.Ordinal);

        using var request = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        request.EnableBroadcast = true;
        using var announce = TryCreateBroadcastListener();
        try
        {
            var lastSent = 0L;
            while (Environment.TickCount64 < deadline)
            {
                var now = Environment.TickCount64;
                if (now - lastSent >= 450)
                {
                    lastSent = now;
                    await SendToTargetsAsync(request, packet, targets).ConfigureAwait(false);
                }

                var wait = (int)Math.Min(140, Math.Max(1, deadline - Environment.TickCount64));
                var reply = await TryReceiveAsync(request, wait, cancellationToken).ConfigureAwait(false);
                while (reply is not null)
                {
                    var text = Encoding.UTF8.GetString(reply.Value.Buffer).Trim();
                    var parts = text.Split('|');
                    if (parts.Length >= 7
                        && string.Equals(parts[0], AudioPartyProtocol.DiscoveryPrefix, StringComparison.Ordinal)
                        && string.Equals(parts[1], "offer", StringComparison.OrdinalIgnoreCase)
                        && TryParseRoomFields(parts, 2, reply.Value.RemoteEndPoint.Address, out var offer))
                    {
                        AddLanRoom(rooms, offer);
                    }

                    reply = await TryReceiveAsync(request, 1, cancellationToken).ConfigureAwait(false);
                }

                if (announce is not null)
                {
                    var waitAnnounce = (int)Math.Min(70, Math.Max(1, deadline - Environment.TickCount64));
                    var announcement = await TryReceiveAsync(announce, waitAnnounce, cancellationToken).ConfigureAwait(false);
                    while (announcement is not null)
                    {
                        if (TryParseAnnouncement(announcement.Value, requireLan: true, out var info))
                        {
                            AddLanRoom(rooms, info.ToLanRoom());
                        }

                        announcement = await TryReceiveAsync(announce, 1, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Сканирование не критично — возвращаем то, что успели найти.
        }

        return rooms.Values
            .OrderBy(room => room.Login, StringComparer.OrdinalIgnoreCase)
            .ThenBy(room => room.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void AddLanRoom(Dictionary<string, AudioPartyLanRoom> rooms, AudioPartyLanRoom candidate)
    {
        // Одна и та же комната может ответить несколько раз: на loopback и на
        // широковещательный запрос (с разными обратными адресами). Дубликаты
        // схлопываем, предпочитая реальный сетевой адрес loopback-адресу.
        var key = string.IsNullOrEmpty(candidate.RoomId)
            ? candidate.Login.ToLowerInvariant() + "|" + candidate.Host + ":" + candidate.Port
            : candidate.RoomId;
        if (!rooms.TryGetValue(key, out var existing))
        {
            rooms[key] = candidate;
            return;
        }

        var existingIsLoopback = IPAddress.TryParse(existing.Host, out var existingIp)
                                 && IPAddress.IsLoopback(existingIp);
        var candidateIsLoopback = IPAddress.TryParse(candidate.Host, out var candidateIp)
                                  && IPAddress.IsLoopback(candidateIp);
        if (existingIsLoopback && !candidateIsLoopback)
        {
            rooms[key] = candidate;
        }
    }

    private struct LanRoomInfo
    {
        public string Login;
        public string HostName;
        public string Host;
        public int Port;
        public string RoomId;
        public int Participants;

        public readonly AudioPartyEndpoint ToEndpoint() => new()
        {
            Login = Login,
            HostName = HostName,
            Host = Host,
            Port = Port,
            RoomId = RoomId,
        };

        public readonly AudioPartyLanRoom ToLanRoom() => new()
        {
            Login = Login,
            HostName = HostName,
            Host = Host,
            Port = Port,
            RoomId = RoomId,
            Participants = Participants,
        };
    }

    private static AudioPartyEndpoint? ParseRoomReply(UdpReceiveResult result, string expectedLogin)
    {
        var text = Encoding.UTF8.GetString(result.Buffer).Trim();
        var parts = text.Split('|');
        if (parts.Length < 6
            || !string.Equals(parts[0], AudioPartyProtocol.DiscoveryPrefix, StringComparison.Ordinal)
            || !string.Equals(parts[1], "room", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!TryParseRoomFields(parts, 2, result.RemoteEndPoint.Address, out var info))
        {
            return null;
        }

        return string.Equals(info.Login, expectedLogin, StringComparison.OrdinalIgnoreCase)
            ? new AudioPartyEndpoint
            {
                Login = info.Login,
                HostName = info.HostName,
                Host = info.Host,
                Port = info.Port,
                RoomId = info.RoomId,
            }
            : null;
    }

    /// <summary>Разбирает поля login|hostName|port|roomId|participants, начиная с индекса offset.</summary>
    private static bool TryParseRoomFields(
        string[] parts,
        int offset,
        IPAddress remoteAddress,
        out AudioPartyLanRoom room)
    {
        room = null!;
        if (parts.Length < offset + 5)
        {
            return false;
        }

        var login = Uri.UnescapeDataString(parts[offset]).Trim();
        if (login.Length == 0)
        {
            return false;
        }

        if (!int.TryParse(parts[offset + 2], out var port) || port is <= 0 or > 65535)
        {
            return false;
        }

        _ = int.TryParse(parts[offset + 4], out var participants);
        room = new AudioPartyLanRoom
        {
            Login = login,
            HostName = Uri.UnescapeDataString(parts[offset + 1]),
            Host = NormalizeHost(remoteAddress),
            Port = port,
            RoomId = parts[offset + 3].Trim(),
            Participants = participants,
        };
        return true;
    }

    private static bool TryParseAnnouncement(UdpReceiveResult result, bool requireLan, out LanRoomInfo info)
    {
        info = default;
        var text = Encoding.UTF8.GetString(result.Buffer).Trim();
        var parts = text.Split('|');
        // announce|login|hostName|port|roomId|participants|allowLan(1/0)
        if (parts.Length < 8
            || !string.Equals(parts[0], AudioPartyProtocol.DiscoveryPrefix, StringComparison.Ordinal)
            || !string.Equals(parts[1], "announce", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (requireLan && !string.Equals(parts[7], "1", StringComparison.Ordinal))
        {
            return false;
        }

        var login = Uri.UnescapeDataString(parts[2]).Trim();
        if (login.Length == 0)
        {
            return false;
        }

        if (!int.TryParse(parts[4], out var port) || port is <= 0 or > 65535)
        {
            return false;
        }

        _ = int.TryParse(parts[6], out var participants);
        info = new LanRoomInfo
        {
            Login = login,
            HostName = Uri.UnescapeDataString(parts[3]),
            Host = NormalizeHost(result.RemoteEndPoint.Address),
            Port = port,
            RoomId = parts[5].Trim(),
            Participants = participants,
        };
        return true;
    }

    private static string NormalizeHost(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.ToString();
    }

    private static async Task SendToTargetsAsync(UdpClient udp, byte[] packet, List<IPEndPoint> targets)
    {
        foreach (var target in targets)
        {
            try
            {
                await udp.SendAsync(packet, packet.Length, target).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Часть интерфейсов может быть недоступна — пробуем остальные.
            }
        }
    }

    private static async Task<UdpReceiveResult?> TryReceiveAsync(
        UdpClient udp,
        int waitMs,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Math.Max(1, waitMs));
        try
        {
            return await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Сокет для приёма широковещательных объявлений хостов на порту обнаружения.
    /// Если порт уже занят другим экземпляром без общего доступа — просто вернёт null,
    /// обнаружение продолжит работать через unicast-ответы.
    /// </summary>
    private static UdpClient? TryCreateBroadcastListener()
    {
        try
        {
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, AudioPartyProtocol.DiscoveryPort));
            udp.EnableBroadcast = true;
            return udp;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ===================== Подключение =====================

    public static Task<AudioPartyClient> ConnectAsync(
        string login,
        string password,
        string name,
        string? directAddress = null,
        CancellationToken cancellationToken = default) =>
        ConnectCoreAsync(login, password, name, directAddress, allowLanWithoutPassword: false, null, null, cancellationToken);

    /// <summary>
    /// Подключение без пароля: хост пустит только если запрос пришёл из его же
    /// локальной сети (подсети) и вход без пароля не отключён.
    /// </summary>
    public static Task<AudioPartyClient> ConnectLanAsync(
        string login,
        string name,
        string? directAddress = null,
        CancellationToken cancellationToken = default) =>
        ConnectCoreAsync(login, string.Empty, name, directAddress, allowLanWithoutPassword: true, null, null, cancellationToken);

    /// <summary>
    /// Переподключение после смены хоста: вместо пароля используется ключ комнаты,
    /// полученный при первом входе, и прежний Id участника, чтобы сохранить место в списке.
    /// </summary>
    public static Task<AudioPartyClient> ConnectWithKeyAsync(
        string login,
        string roomKey,
        string name,
        string? directAddress,
        string? rejoinParticipantId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(roomKey))
        {
            throw new AudioPartyException("Нет ключа комнаты для переподключения.");
        }

        return ConnectCoreAsync(
            login,
            string.Empty,
            name,
            directAddress,
            allowLanWithoutPassword: false,
            roomKey,
            rejoinParticipantId,
            cancellationToken);
    }

    private static async Task<AudioPartyClient> ConnectCoreAsync(
        string login,
        string password,
        string name,
        string? directAddress,
        bool allowLanWithoutPassword,
        string? roomKeyOverride,
        string? rejoinParticipantId,
        CancellationToken cancellationToken)
    {
        var cleanLogin = (login ?? string.Empty).Trim();
        if (cleanLogin.Length == 0)
        {
            throw new AudioPartyException("Введите логин комнаты.");
        }

        if (!allowLanWithoutPassword && string.IsNullOrWhiteSpace(roomKeyOverride) && string.IsNullOrWhiteSpace(password))
        {
            throw new AudioPartyException("Введите пароль комнаты.");
        }

        var roomKey = !string.IsNullOrWhiteSpace(roomKeyOverride)
            ? roomKeyOverride!
            : AudioPartyProtocol.DeriveRoomKey(cleanLogin, password);

        AudioPartyEndpoint? endpoint;
        if (AudioPartyProtocol.TryParseDirectAddress(directAddress, out var directHost, out var directPort))
        {
            endpoint = new AudioPartyEndpoint
            {
                Login = cleanLogin,
                HostName = directHost,
                Host = directHost,
                Port = directPort,
                RoomId = string.Empty,
            };
        }
        else
        {
            endpoint = await DiscoverAsync(cleanLogin, TimeSpan.FromMilliseconds(2600), cancellationToken)
                .ConfigureAwait(false);
            if (endpoint is null)
            {
                throw new AudioPartyException(
                    "Комната с таким логином не найдена в локальной сети. "
                    + "Проверьте логин или укажите адрес хоста (IP:порт), если вы не в одной сети.");
            }
        }

        var cleanName = AudioPartyProtocol.SanitizeName(name);
        var tcp = new TcpClient();
        StreamReader? reader = null;
        StreamWriter? writer = null;
        try
        {
            var ipEndPoint = endpoint.ToIpEndPoint();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(6));
            await tcp.ConnectAsync(ipEndPoint.Address, ipEndPoint.Port, connectCts.Token)
                .ConfigureAwait(false);
            tcp.NoDelay = true;
            AudioPartyHost.ConfigureKeepAlive(tcp.Client);

            var stream = tcp.GetStream();
            reader = new StreamReader(
                stream,
                new UTF8Encoding(false),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 8192,
                leaveOpen: true);
            writer = new StreamWriter(
                stream,
                new UTF8Encoding(false),
                bufferSize: 8192,
                leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };

            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            authCts.CancelAfter(TimeSpan.FromSeconds(10));

            var challengeLine = await reader.ReadLineAsync(authCts.Token).ConfigureAwait(false);
            var challenge = AudioPartyProtocol.Deserialize(challengeLine);
            if (challenge is null
                || !string.Equals(challenge.Type, "challenge", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(challenge.Nonce))
            {
                throw new AudioPartyException("Хост комнаты вернул некорректный ответ.");
            }

            var authMessage = new AudioPartyMessage
            {
                Type = "auth",
                Login = cleanLogin,
                Name = cleanName,
                Proof = allowLanWithoutPassword
                    ? null
                    : AudioPartyProtocol.ComputeProof(roomKey, challenge.Nonce),
                LanJoin = allowLanWithoutPassword ? true : null,
                RejoinId = string.IsNullOrWhiteSpace(rejoinParticipantId) ? null : rejoinParticipantId,
            };
            await writer.WriteLineAsync(AudioPartyProtocol.Serialize(authMessage).AsMemory(), authCts.Token)
                .ConfigureAwait(false);
            await writer.FlushAsync(authCts.Token).ConfigureAwait(false);

            var welcomeLine = await reader.ReadLineAsync(authCts.Token).ConfigureAwait(false);
            var welcome = AudioPartyProtocol.Deserialize(welcomeLine);
            if (welcome is null)
            {
                throw new AudioPartyException("Хост комнаты не ответил на вход.");
            }

            if (string.Equals(welcome.Type, "auth_failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new AudioPartyException(
                    string.IsNullOrWhiteSpace(welcome.Error)
                        ? "Неверный логин или пароль комнаты."
                        : welcome.Error);
            }

            if (!string.Equals(welcome.Type, "welcome", StringComparison.OrdinalIgnoreCase)
                || welcome.Snapshot is null
                || string.IsNullOrWhiteSpace(welcome.ParticipantId))
            {
                throw new AudioPartyException("Не удалось войти в комнату: неожиданный ответ хоста.");
            }

            var client = new AudioPartyClient(
                tcp,
                reader,
                writer,
                welcome.Snapshot.Login,
                welcome.Snapshot.HostName,
                welcome.Snapshot.RoomId,
                welcome.ParticipantId,
                string.IsNullOrWhiteSpace(welcome.RoomKey) ? roomKey : welcome.RoomKey!,
                welcome.AllowLan ?? true,
                welcome.Snapshot,
                ipEndPoint.Address.ToString(),
                ipEndPoint.Port);
            reader = null;
            writer = null;

            client._receiveTask = Task.Run(() => client.ReceiveLoopAsync(client._cts.Token));
            return client;
        }
        catch
        {
            try
            {
                writer?.Dispose();
            }
            catch (Exception)
            {
                // Игнорируем.
            }

            try
            {
                reader?.Dispose();
            }
            catch (Exception)
            {
                // Игнорируем.
            }

            try
            {
                tcp.Close();
            }
            catch (Exception)
            {
                // Игнорируем.
            }

            throw;
        }
    }

    // ===================== Запросы =====================

    public Task AddTracksAsync(IReadOnlyList<AudioPartyTrack> tracks, CancellationToken cancellationToken = default)
    {
        var list = tracks?.ToList() ?? new List<AudioPartyTrack>();
        return SendRequestAsync("add", message => message.Tracks = list, cancellationToken);
    }

    public Task RemoveItemAsync(string itemId, CancellationToken cancellationToken = default) =>
        SendRequestAsync("remove", message => message.ItemId = itemId, cancellationToken);

    public Task ClearQueueAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("clear", null, cancellationToken);

    public Task SelectItemAsync(string itemId, bool play = true, CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            "select",
            message =>
            {
                message.ItemId = itemId;
                message.IsPlaying = play;
            },
            cancellationToken);

    public Task SetPlayingAsync(bool isPlaying, CancellationToken cancellationToken = default) =>
        SendRequestAsync("setplaying", message => message.IsPlaying = isPlaying, cancellationToken);

    public Task TogglePlayingAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("toggle", null, cancellationToken);

    public Task SeekAsync(double positionSeconds, CancellationToken cancellationToken = default) =>
        SendRequestAsync("seek", message => message.PositionSeconds = positionSeconds, cancellationToken);

    public Task SetSpeedAsync(double speed, CancellationToken cancellationToken = default) =>
        SendRequestAsync("speed", message => message.Speed = speed, cancellationToken);

    public Task NextAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("next", null, cancellationToken);

    public Task PreviousAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("previous", null, cancellationToken);

    public Task RequestSyncAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("sync", null, cancellationToken);

    /// <summary>Подтверждение старом хосту: новый хост поднят и слушает указанный порт.</summary>
    public Task SendBecomeHostAckAsync(int port, CancellationToken cancellationToken = default) =>
        SendMessageAsync(
            new AudioPartyMessage
            {
                Type = "become_host_ack",
                TcpPort = port,
            },
            cancellationToken);

    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (Exception)
        {
            // Уже отменено.
        }

        try
        {
            _tcp.Close();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        try
        {
            if (_receiveTask is not null)
            {
                await _receiveTask.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Получатель уже завершился.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _sendGate.Dispose();
        _cts.Dispose();
    }

    private Task SendRequestAsync(
        string action,
        Action<AudioPartyMessage>? fill,
        CancellationToken cancellationToken)
    {
        var message = new AudioPartyMessage
        {
            Type = "request",
            Action = action,
        };
        fill?.Invoke(message);
        return SendMessageAsync(message, cancellationToken);
    }

    private async Task SendMessageAsync(AudioPartyMessage message, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            return;
        }

        var json = AudioPartyProtocol.Serialize(message);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        try
        {
            await _sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await _writer.WriteLineAsync(json.AsMemory(), linked.Token).ConfigureAwait(false);
                await _writer.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            MarkDisconnected("Соединение с комнатой потеряно.");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        string? reason = null;
        var suppressDisconnect = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    reason = "Соединение с комнатой потеряно.";
                    break;
                }

                if (line is null)
                {
                    reason = "Хост закрыл комнату.";
                    break;
                }

                var message = AudioPartyProtocol.Deserialize(line);
                if (message is null)
                {
                    continue;
                }

                switch ((message.Type ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "snapshot":
                        if (message.Snapshot is not null)
                        {
                            Raise(() => SnapshotReceived?.Invoke(message.Snapshot));
                        }

                        break;
                    case "participants":
                        if (message.Participants is not null)
                        {
                            Raise(() => ParticipantsChanged?.Invoke(message.Participants));
                        }

                        break;
                    case "queue":
                        if (message.Queue is not null)
                        {
                            Raise(() => QueueChanged?.Invoke(message.Queue));
                        }

                        break;
                    case "state":
                        if (message.State is not null)
                        {
                            Raise(() => StateReceived?.Invoke(message.State));
                        }

                        break;
                    case "become_host_request":
                        if (message.HostSeed is not null)
                        {
                            Raise(() => BecomeHostRequested?.Invoke(message.HostSeed));
                        }

                        break;
                    case "host_changed":
                        if (!string.IsNullOrWhiteSpace(message.ParticipantId)
                            && !string.IsNullOrWhiteSpace(message.HostAddress)
                            && message.TcpPort is { } newHostPort)
                        {
                            var info = new AudioPartyHostChange
                            {
                                NewHostId = message.ParticipantId!,
                                NewHostName = message.HostName ?? string.Empty,
                                HostAddress = message.HostAddress!,
                                Port = newHostPort,
                            };
                            Raise(() => HostChanged?.Invoke(info));
                        }

                        // Старый хост сейчас закроет соединение; дальше события не нужны,
                        // а «обрыв» обрабатывает обработчик HostChanged.
                        suppressDisconnect = true;
                        return;
                    case "kicked":
                        Interlocked.Exchange(ref _kicked, 1);
                        reason = string.IsNullOrWhiteSpace(message.Error)
                            ? "Хост удалил вас из комнаты."
                            : message.Error;
                        MarkDisconnected(reason);
                        return;
                    case "room_closed":
                        Interlocked.Exchange(ref _roomClosed, 1);
                        reason = string.IsNullOrWhiteSpace(message.Error)
                            ? "Хост закрыл комнату."
                            : message.Error;
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Клиент закрыт.
        }
        catch (Exception)
        {
            reason ??= "Соединение с комнатой потеряно.";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested && !suppressDisconnect)
            {
                MarkDisconnected(reason);
            }
        }
    }

    private void MarkDisconnected(string? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        try
        {
            _tcp.Close();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        Raise(() => Disconnected?.Invoke(reason));
    }

    private static void Raise(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            // Ошибка обработчика не должна ломать соединение.
        }
    }

    private static List<IPEndPoint> BuildDiscoveryTargets()
    {
        var result = new List<IPEndPoint>
        {
            new(IPAddress.Broadcast, AudioPartyProtocol.DiscoveryPort),
            new(IPAddress.Loopback, AudioPartyProtocol.DiscoveryPort),
        };

        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up
                    || network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in network.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork
                        || unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    var addressBytes = unicast.Address.GetAddressBytes();
                    var maskBytes = unicast.IPv4Mask.GetAddressBytes();
                    if (addressBytes.Length != 4 || maskBytes.Length != 4)
                    {
                        continue;
                    }

                    var broadcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcastBytes[i] = (byte)(addressBytes[i] | (byte)~maskBytes[i]);
                    }

                    result.Add(new IPEndPoint(new IPAddress(broadcastBytes), AudioPartyProtocol.DiscoveryPort));
                }
            }
        }
        catch (Exception)
        {
            // Остаются 255.255.255.255 и loopback.
        }

        return result
            .GroupBy(endpoint => endpoint.Address.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }
}
