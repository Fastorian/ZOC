using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Zoc.Core;

/// <summary>
/// Хост комнаты «Аудиопати»: хранит авторитетную очередь и состояние
/// воспроизведения, принимает гостей по TCP и отвечает на UDP-обнаружение
/// комнаты по логину в локальной сети.
/// </summary>
public sealed class AudioPartyHost : IAsyncDisposable
{
    private sealed class GuestConnection
    {
        public required TcpClient Tcp { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }
        public required SemaphoreSlim SendGate { get; init; }
        public AudioPartyParticipant? Participant { get; set; }
        public string RemoteAddress { get; set; } = string.Empty;
        public bool Kicked { get; set; }

        public async Task SendAsync(string json, CancellationToken cancellationToken)
        {
            await SendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                await Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                SendGate.Release();
            }
        }
    }

    private readonly object _gate = new();
    private readonly string _login;
    private readonly string _roomKey;
    private readonly string _hostName;
    private readonly bool _allowLanPasswordless;
    private readonly string _roomId;
    private readonly AudioPartyParticipant _hostParticipant;
    private readonly List<AudioPartyQueueItem> _queue = new();
    private readonly List<AudioPartyParticipant> _participants = new();
    private readonly Dictionary<string, GuestConnection> _guests = new();
    private readonly HashSet<string> _seedPendingIds = new(StringComparer.Ordinal);
    private readonly Channel<AudioPartyMessage> _broadcast = Channel.CreateUnbounded<AudioPartyMessage>();
    private readonly CancellationTokenSource _cts = new();
    private AudioPartyPlaybackState _state = new();
    private long _sequence;
    private TcpListener? _listener;
    private UdpClient? _udp;
    private Task? _acceptTask;
    private Task? _discoveryTask;
    private Task? _broadcastTask;
    private Task? _announceTask;
    private bool _started;
    private bool _stopped;
    private string? _handoffTargetId;
    private TaskCompletionSource<int>? _handoffAck;

    private AudioPartyHost(string login, string roomKey, string hostName, bool allowLanPasswordless)
    {
        _login = login;
        _roomKey = roomKey;
        _hostName = hostName;
        _allowLanPasswordless = allowLanPasswordless;
        _roomId = Guid.NewGuid().ToString("N");
        _hostParticipant = new AudioPartyParticipant
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = hostName,
            IsHost = true,
        };
        _participants.Add(_hostParticipant);
    }

    private AudioPartyHost(AudioPartyHostSeed seed)
    {
        _login = (seed.Login ?? string.Empty).Trim();
        _roomKey = seed.RoomKey ?? string.Empty;
        _hostName = AudioPartyProtocol.SanitizeName(seed.HostName);
        _allowLanPasswordless = seed.AllowLanPasswordless;
        _roomId = string.IsNullOrWhiteSpace(seed.RoomId) ? Guid.NewGuid().ToString("N") : seed.RoomId;
        var hostId = string.IsNullOrWhiteSpace(seed.HostParticipantId)
            ? Guid.NewGuid().ToString("N")
            : seed.HostParticipantId!;
        var hostParticipantName = string.IsNullOrWhiteSpace(seed.HostParticipantName)
            ? _hostName
            : AudioPartyProtocol.SanitizeName(seed.HostParticipantName);
        _hostParticipant = new AudioPartyParticipant
        {
            Id = hostId,
            Name = hostParticipantName,
            IsHost = true,
        };
        _participants.Add(_hostParticipant);
        foreach (var participant in seed.Participants ?? new List<AudioPartyParticipant>())
        {
            if (participant is null
                || string.IsNullOrWhiteSpace(participant.Id)
                || string.Equals(participant.Id, hostId, StringComparison.Ordinal)
                || _participants.Any(p => string.Equals(p.Id, participant.Id, StringComparison.Ordinal)))
            {
                continue;
            }

            _participants.Add(new AudioPartyParticipant
            {
                Id = participant.Id,
                Name = AudioPartyProtocol.SanitizeName(participant.Name),
                IsHost = false,
            });
            _seedPendingIds.Add(participant.Id);
        }

        foreach (var item in seed.Queue ?? new List<AudioPartyQueueItem>())
        {
            if (item?.Track is null)
            {
                continue;
            }

            _queue.Add(CloneQueueItem(item));
        }

        var state = seed.State ?? new AudioPartyPlaybackState();
        var hasCurrent = !string.IsNullOrWhiteSpace(state.CurrentItemId)
                         && _queue.Any(item => string.Equals(item.Id, state.CurrentItemId, StringComparison.Ordinal));
        var currentItemId = hasCurrent
            ? state.CurrentItemId
            : _queue.FirstOrDefault()?.Id;
        _state = new AudioPartyPlaybackState
        {
            CurrentItemId = _queue.Count == 0 ? null : currentItemId,
            IsPlaying = _queue.Count > 0 && hasCurrent && state.IsPlaying,
            PositionSeconds = _queue.Count == 0 ? 0 : Math.Max(0, state.PositionSeconds),
            Speed = AudioPartyProtocol.ClampSpeed(state.Speed),
            Sequence = Math.Max(0, state.Sequence),
        };
        _sequence = _state.Sequence;
    }

    private static AudioPartyQueueItem CloneQueueItem(AudioPartyQueueItem item) => new()
    {
        Id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id,
        AddedBy = item.AddedBy ?? string.Empty,
        Track = new AudioPartyTrack
        {
            Service = item.Track.Service,
            Id = item.Track.Id,
            OwnerId = item.Track.OwnerId,
            AccessKey = item.Track.AccessKey,
            Title = item.Track.Title,
            Artist = item.Track.Artist,
            Duration = item.Track.Duration,
            AlbumId = item.Track.AlbumId,
            AlbumTitle = item.Track.AlbumTitle,
            ThumbUrl = item.Track.ThumbUrl,
            HasLyrics = item.Track.HasLyrics,
            IsCensored = item.Track.IsCensored,
            IsExplicit = item.Track.IsExplicit,
        },
    };

    public string Login => _login;
    public string HostName => _hostName;
    public string RoomId => _roomId;
    public string RoomKey => _roomKey;
    public int TcpPort { get; private set; } = AudioPartyProtocol.DefaultTcpPort;
    public string HostParticipantId => _hostParticipant.Id;
    public bool IsRunning => _started && !_stopped;
    public bool AllowsLanPasswordless => _allowLanPasswordless;

    /// <summary>Обновление авторитетного состояния/очереди/участников для UI хоста.</summary>
    public event Action<AudioPartyRoomSnapshot>? SnapshotChanged;

    /// <summary>Комната закрыта хостом или из-за ошибки.</summary>
    public event Action? Closed;

    public static Task<AudioPartyHost> StartAsync(
        string login,
        string password,
        string hostName,
        CancellationToken cancellationToken = default) =>
        StartAsync(login, password, hostName, allowLanPasswordless: true, cancellationToken);

    public static async Task<AudioPartyHost> StartAsync(
        string login,
        string password,
        string hostName,
        bool allowLanPasswordless,
        CancellationToken cancellationToken = default)
    {
        var cleanLogin = (login ?? string.Empty).Trim();
        if (cleanLogin.Length < 2)
        {
            throw new AudioPartyException("Логин комнаты должен содержать минимум 2 символа.");
        }

        if (cleanLogin.Length > 40
            || cleanLogin.Contains('|')
            || cleanLogin.Contains('\n')
            || cleanLogin.Contains('\r'))
        {
            throw new AudioPartyException(
                "Логин комнаты не должен содержать «|» и переводы строк (максимум 40 символов).");
        }

        if (string.IsNullOrWhiteSpace(password) || password.Trim().Length < 4)
        {
            throw new AudioPartyException("Пароль комнаты должен содержать минимум 4 символа.");
        }

        var roomKey = AudioPartyProtocol.DeriveRoomKey(cleanLogin, password);
        var host = new AudioPartyHost(
            cleanLogin,
            roomKey,
            AudioPartyProtocol.SanitizeName(hostName),
            allowLanPasswordless);
        await host.StartCoreAsync(cancellationToken).ConfigureAwait(false);
        return host;
    }

    /// <summary>
    /// Создание комнаты с готовым ключом (например, из сохранённой комнаты кнопкой
    /// «Создать снова»): пароль не нужен, гости с прежним паролем вычисляют тот же ключ.
    /// </summary>
    public static async Task<AudioPartyHost> StartWithKeyAsync(
        string login,
        string roomKey,
        string hostName,
        bool allowLanPasswordless = true,
        CancellationToken cancellationToken = default)
    {
        var cleanLogin = (login ?? string.Empty).Trim();
        if (cleanLogin.Length < 2)
        {
            throw new AudioPartyException("Логин комнаты должен содержать минимум 2 символа.");
        }

        if (cleanLogin.Length > 40
            || cleanLogin.Contains('|')
            || cleanLogin.Contains('\n')
            || cleanLogin.Contains('\r'))
        {
            throw new AudioPartyException(
                "Логин комнаты не должен содержать «|» и переводы строк (максимум 40 символов).");
        }

        if (string.IsNullOrWhiteSpace(roomKey))
        {
            throw new AudioPartyException(
                "В сохранённой комнате нет ключа — введите пароль и создайте комнату заново.");
        }

        var host = new AudioPartyHost(
            cleanLogin,
            roomKey,
            AudioPartyProtocol.SanitizeName(hostName),
            allowLanPasswordless);
        await host.StartCoreAsync(cancellationToken).ConfigureAwait(false);
        return host;
    }

    /// <summary>
    /// Включает TCP keep-alive, чтобы обрыв связи с участником (выключенный интернет,
    /// спящий ноутбук) обнаруживался за секунды, а не минуты.
    /// </summary>
    public static void ConfigureKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (Exception)
        {
            // Не все платформы поддерживают тонкую настройку keep-alive — не критично.
        }
    }

    /// <summary>
    /// Запуск комнаты на новом хосте (после передачи прав или потери старого хоста):
    /// логин, ключ комнаты, очередь, состояние и список участников берутся из снимка.
    /// </summary>
    public static async Task<AudioPartyHost> StartFromSeedAsync(
        AudioPartyHostSeed seed,
        CancellationToken cancellationToken = default)
    {
        if (seed is null)
        {
            throw new AudioPartyException("Нет данных для запуска комнаты.");
        }

        var cleanLogin = (seed.Login ?? string.Empty).Trim();
        if (cleanLogin.Length < 2
            || cleanLogin.Length > 40
            || cleanLogin.Contains('|')
            || cleanLogin.Contains('\n')
            || cleanLogin.Contains('\r'))
        {
            throw new AudioPartyException("Некорректный логин комнаты.");
        }

        if (string.IsNullOrWhiteSpace(seed.RoomKey))
        {
            throw new AudioPartyException("Нет ключа комнаты для приёма хоста.");
        }

        var host = new AudioPartyHost(seed);
        await host.StartCoreAsync(cancellationToken).ConfigureAwait(false);
        host.ScheduleSeedPrune();
        return host;
    }

    /// <summary>
    /// Проверяет, что удалённый адрес принадлежит той же IPv4-подсети, что и один
    /// из активных сетевых интерфейсов хоста (локальная сеть, Radmin VPN и т.п.).
    /// Loopback считается «своей» сетью.
    /// </summary>
    public static bool IsSameSubnet(IPAddress? remote)
    {
        if (remote is null)
        {
            return false;
        }

        if (remote.IsIPv4MappedToIPv6)
        {
            remote = remote.MapToIPv4();
        }

        if (IPAddress.IsLoopback(remote))
        {
            return true;
        }

        if (remote.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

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

                    var localBytes = unicast.Address.GetAddressBytes();
                    var maskBytes = unicast.IPv4Mask.GetAddressBytes();
                    var remoteBytes = remote.GetAddressBytes();
                    if (localBytes.Length != 4 || maskBytes.Length != 4 || remoteBytes.Length != 4)
                    {
                        continue;
                    }

                    var same = true;
                    for (var i = 0; i < 4; i++)
                    {
                        if ((localBytes[i] & maskBytes[i]) != (remoteBytes[i] & maskBytes[i]))
                        {
                            same = false;
                            break;
                        }
                    }

                    if (same)
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Не удалось перечислить интерфейсы — считаем, что сеть чужая.
        }

        return false;
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Exception? lastError = null;
        for (var port = AudioPartyProtocol.DefaultTcpPort;
             port < AudioPartyProtocol.DefaultTcpPort + 12;
             port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                TcpPort = port;
                break;
            }
            catch (SocketException ex)
            {
                lastError = ex;
            }
        }

        if (_listener is null)
        {
            throw new AudioPartyException(
                "Не удалось открыть порт комнаты (45843–45854). "
                + (lastError?.Message ?? string.Empty));
        }

        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, AudioPartyProtocol.DiscoveryPort));
            _udp.EnableBroadcast = true;
        }
        catch (SocketException ex)
        {
            _listener.Stop();
            _listener = null;
            throw new AudioPartyException(
                "Не удалось запустить обнаружение комнаты в локальной сети (UDP "
                + AudioPartyProtocol.DiscoveryPort
                + "): "
                + ex.Message);
        }

        lock (_gate)
        {
            _started = true;
        }

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _discoveryTask = Task.Run(() => DiscoveryLoopAsync(_cts.Token));
        _broadcastTask = Task.Run(() => BroadcastLoopAsync(_cts.Token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public AudioPartyRoomSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return BuildSnapshotLocked();
        }
    }

    public IReadOnlyList<string> GetLocalAddresses()
    {
        var result = new List<string>();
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
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.IsLoopback(unicast.Address))
                    {
                        result.Add(unicast.Address.ToString());
                    }
                }
            }
        }
        catch (Exception)
        {
            // Список адресов нужен только для подсказки в UI.
        }

        if (result.Count == 0)
        {
            result.Add("127.0.0.1");
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void AddTracks(IEnumerable<AudioPartyTrack> tracks, string addedBy)
    {
        var list = (tracks ?? Array.Empty<AudioPartyTrack>())
            .Where(track => !string.IsNullOrWhiteSpace(track.Title) || track.Id > 0)
            .ToList();
        if (list.Count == 0)
        {
            return;
        }

        var author = AudioPartyProtocol.SanitizeName(addedBy);
        AudioPartyRoomSnapshot snapshot;
        lock (_gate)
        {
            EnsureRunningLocked();
            var first = _queue.Count == 0 || string.IsNullOrWhiteSpace(_state.CurrentItemId);
            foreach (var track in list)
            {
                _queue.Add(new AudioPartyQueueItem
                {
                    Track = track,
                    AddedBy = author,
                });
            }

            if (first)
            {
                _state.CurrentItemId = _queue[0].Id;
                _state.PositionSeconds = 0;
                _state.Speed = 1.0;
                _state.IsPlaying = true;
            }

            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        EnqueueQueueAndState(snapshot);
        RaiseSnapshot(snapshot);
    }

    public void RemoveItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        AudioPartyRoomSnapshot? snapshot = null;
        lock (_gate)
        {
            EnsureRunningLocked();
            var index = _queue.FindIndex(item =>
                string.Equals(item.Id, itemId, StringComparison.Ordinal));
            if (index < 0)
            {
                return;
            }

            var wasCurrent = string.Equals(_state.CurrentItemId, itemId, StringComparison.Ordinal);
            _queue.RemoveAt(index);
            if (wasCurrent)
            {
                if (_queue.Count == 0)
                {
                    _state.CurrentItemId = null;
                    _state.IsPlaying = false;
                    _state.PositionSeconds = 0;
                }
                else
                {
                    var next = _queue[Math.Min(index, _queue.Count - 1)];
                    _state.CurrentItemId = next.Id;
                    _state.PositionSeconds = 0;
                    _state.IsPlaying = true;
                }
            }

            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            EnqueueQueueAndState(snapshot);
            RaiseSnapshot(snapshot);
        }
    }

    public void ClearQueue()
    {
        AudioPartyRoomSnapshot snapshot;
        lock (_gate)
        {
            EnsureRunningLocked();
            _queue.Clear();
            _state.CurrentItemId = null;
            _state.IsPlaying = false;
            _state.PositionSeconds = 0;
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        EnqueueQueueAndState(snapshot);
        RaiseSnapshot(snapshot);
    }

    /// <summary>
    /// Загружает сохранённую очередь в только что созданную комнату. Трек выбирается,
    /// но воспроизведение не запускается — хост сам решит, когда включить.
    /// </summary>
    public void LoadQueue(
        IEnumerable<AudioPartyQueueItem> items,
        string? currentItemId = null,
        double positionSeconds = 0,
        double speed = 1.0)
    {
        var restored = (items ?? Array.Empty<AudioPartyQueueItem>())
            .Where(item => item?.Track is not null
                           && (!string.IsNullOrWhiteSpace(item.Track.Title) || item.Track.Id > 0))
            .Select(CloneQueueItem)
            .ToList();
        AudioPartyRoomSnapshot snapshot;
        lock (_gate)
        {
            EnsureRunningLocked();
            _queue.Clear();
            _queue.AddRange(restored);
            var hasCurrent = !string.IsNullOrWhiteSpace(currentItemId)
                             && _queue.Any(item => string.Equals(item.Id, currentItemId, StringComparison.Ordinal));
            _state.CurrentItemId = _queue.Count == 0
                ? null
                : hasCurrent
                    ? currentItemId
                    : _queue[0].Id;
            _state.IsPlaying = false;
            _state.PositionSeconds = _queue.Count == 0 ? 0 : Math.Max(0, positionSeconds);
            _state.Speed = AudioPartyProtocol.ClampSpeed(speed);
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        EnqueueQueueAndState(snapshot);
        RaiseSnapshot(snapshot);
    }

    /// <summary>Удаляет участника из комнаты (только хост).</summary>
    public void KickParticipant(string participantId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(participantId))
        {
            return;
        }

        GuestConnection target;
        AudioPartyRoomSnapshot snapshot;
        lock (_gate)
        {
            EnsureRunningLocked();
            if (!_guests.TryGetValue(participantId, out var found))
            {
                return;
            }

            target = found;
            target.Kicked = true;
            _guests.Remove(participantId);
            _participants.RemoveAll(item => string.Equals(item.Id, participantId, StringComparison.Ordinal));
            _seedPendingIds.Remove(participantId);
            snapshot = BuildSnapshotLocked();
        }

        // Уведомляем удалённого и закрываем его соединение.
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await target.SendAsync(
                        AudioPartyProtocol.Serialize(new AudioPartyMessage
                        {
                            Type = "kicked",
                            Error = string.IsNullOrWhiteSpace(reason) ? "Хост удалил вас из комнаты." : reason,
                        }),
                        timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Участник уже отключился.
            }

            try
            {
                await Task.Delay(80, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Игнорируем.
            }

            try
            {
                target.Tcp.Close();
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        });

        // Убираем удалённого из локального списка гостей, чтобы цикл приёма не рассылал ему сообщения.
        EnqueueParticipants(snapshot);
        RaiseSnapshot(snapshot);
    }

    public void SelectItem(string itemId, bool play = true)
    {
        AudioPartyRoomSnapshot? snapshot = null;
        lock (_gate)
        {
            EnsureRunningLocked();
            if (string.IsNullOrWhiteSpace(itemId)
                || !_queue.Any(item => string.Equals(item.Id, itemId, StringComparison.Ordinal)))
            {
                return;
            }

            _state.CurrentItemId = itemId;
            _state.PositionSeconds = 0;
            _state.IsPlaying = play;
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            EnqueueState(snapshot.State);
            RaiseSnapshot(snapshot);
        }
    }

    public void SetPlaying(bool isPlaying)
    {
        AudioPartyRoomSnapshot? snapshot = null;
        lock (_gate)
        {
            EnsureRunningLocked();
            if (string.IsNullOrWhiteSpace(_state.CurrentItemId))
            {
                return;
            }

            _state.IsPlaying = isPlaying;
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            EnqueueState(snapshot.State);
            RaiseSnapshot(snapshot);
        }
    }

    public void Seek(double positionSeconds)
    {
        AudioPartyRoomSnapshot? snapshot = null;
        lock (_gate)
        {
            EnsureRunningLocked();
            if (string.IsNullOrWhiteSpace(_state.CurrentItemId))
            {
                return;
            }

            _state.PositionSeconds = ClampPositionLocked(positionSeconds);
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            EnqueueState(snapshot.State);
            RaiseSnapshot(snapshot);
        }
    }

    public void SetSpeed(double speed)
    {
        AudioPartyRoomSnapshot? snapshot = null;
        lock (_gate)
        {
            EnsureRunningLocked();
            _state.Speed = AudioPartyProtocol.ClampSpeed(speed);
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            EnqueueState(snapshot.State);
            RaiseSnapshot(snapshot);
        }
    }

    public void Skip(int direction)
    {
        AudioPartyRoomSnapshot? snapshot = null;
        lock (_gate)
        {
            EnsureRunningLocked();
            if (_queue.Count == 0)
            {
                return;
            }

            var currentIndex = _queue.FindIndex(item =>
                string.Equals(item.Id, _state.CurrentItemId, StringComparison.Ordinal));
            if (currentIndex < 0)
            {
                currentIndex = direction >= 0 ? -1 : 0;
            }

            var nextIndex = (currentIndex + direction) % _queue.Count;
            if (nextIndex < 0)
            {
                nextIndex += _queue.Count;
            }

            _state.CurrentItemId = _queue[nextIndex].Id;
            _state.PositionSeconds = 0;
            _state.IsPlaying = true;
            _state.Sequence = ++_sequence;
            snapshot = BuildSnapshotLocked();
        }

        if (snapshot is not null)
        {
            EnqueueState(snapshot.State);
            RaiseSnapshot(snapshot);
        }
    }

    /// <summary>
    /// Хост сообщает фактическое состояние своего плеера (локальные действия
    /// хоста или периодический heartbeat). Гостям отправляется обновление state.
    /// </summary>
    public void ReportLocalPlayback(
        string? currentItemId,
        bool isPlaying,
        double positionSeconds,
        double speed,
        bool forceBroadcast = false)
    {
        lock (_gate)
        {
            if (!_started || _stopped)
            {
                return;
            }

            var itemExists = !string.IsNullOrWhiteSpace(currentItemId)
                             && _queue.Any(item =>
                                 string.Equals(item.Id, currentItemId, StringComparison.Ordinal));
            if (!itemExists)
            {
                return;
            }

            var nextSpeed = AudioPartyProtocol.ClampSpeed(speed);
            var changed = !string.Equals(_state.CurrentItemId, currentItemId, StringComparison.Ordinal)
                          || _state.IsPlaying != isPlaying
                          || Math.Abs(_state.Speed - nextSpeed) > 0.001
                          || Math.Abs(_state.PositionSeconds - positionSeconds) > 0.05;
            _state.CurrentItemId = currentItemId;
            _state.IsPlaying = isPlaying;
            _state.PositionSeconds = ClampPositionLocked(positionSeconds);
            _state.Speed = nextSpeed;
            if (changed || forceBroadcast)
            {
                _state.Sequence = ++_sequence;
                EnqueueState(CloneStateLocked());
            }
        }
    }

    public void RequestFullSync()
    {
        lock (_gate)
        {
            if (!_started || _stopped)
            {
                return;
            }
        }

        RaiseSnapshot(GetSnapshot());
    }

    /// <summary>
    /// Передаёт комнату другому участнику: просит его поднять у себя хост с очередью,
    /// состоянием и списком участников, затем рассылает остальным новый адрес хоста
    /// и закрывает старую комнату без сообщения «room_closed».
    /// </summary>
    public async Task<AudioPartyHostHandoffResult> TransferHostAsync(
        string? preferredParticipantId,
        AudioPartyPlaybackState? handoffState,
        bool oldHostStaysAsGuest,
        CancellationToken cancellationToken = default)
    {
        GuestConnection target;
        AudioPartyParticipant targetParticipant;
        AudioPartyHostSeed seed;
        lock (_gate)
        {
            if (!_started || _stopped)
            {
                return new AudioPartyHostHandoffResult { Success = false, Error = "Комната уже закрыта." };
            }

            var candidate = _participants.FirstOrDefault(participant =>
                !participant.IsHost
                && _guests.ContainsKey(participant.Id)
                && (string.IsNullOrWhiteSpace(preferredParticipantId)
                    || string.Equals(participant.Id, preferredParticipantId, StringComparison.Ordinal)));
            if (candidate is null)
            {
                return new AudioPartyHostHandoffResult
                {
                    Success = false,
                    NoGuests = true,
                    Error = "В комнате нет других участников.",
                };
            }

            targetParticipant = candidate;
            target = _guests[candidate.Id];
            var state = handoffState is null
                ? CloneStateLocked()
                : new AudioPartyPlaybackState
                {
                    CurrentItemId = handoffState.CurrentItemId,
                    IsPlaying = handoffState.IsPlaying,
                    PositionSeconds = Math.Max(0, handoffState.PositionSeconds),
                    Speed = AudioPartyProtocol.ClampSpeed(handoffState.Speed),
                    Sequence = _sequence,
                };
            if (state.CurrentItemId is null
                || !_queue.Any(item => string.Equals(item.Id, state.CurrentItemId, StringComparison.Ordinal)))
            {
                state.CurrentItemId = null;
                state.IsPlaying = false;
                state.PositionSeconds = 0;
            }

            var participants = new List<AudioPartyParticipant>();
            foreach (var participant in _participants)
            {
                if (participant.IsHost)
                {
                    if (oldHostStaysAsGuest)
                    {
                        participants.Add(new AudioPartyParticipant
                        {
                            Id = participant.Id,
                            Name = participant.Name,
                            IsHost = false,
                        });
                    }

                    continue;
                }

                participants.Add(new AudioPartyParticipant
                {
                    Id = participant.Id,
                    Name = participant.Name,
                    IsHost = string.Equals(participant.Id, candidate.Id, StringComparison.Ordinal),
                });
            }

            seed = new AudioPartyHostSeed
            {
                Login = _login,
                HostName = candidate.Name,
                RoomKey = _roomKey,
                RoomId = _roomId,
                HostParticipantId = candidate.Id,
                HostParticipantName = candidate.Name,
                AllowLanPasswordless = _allowLanPasswordless,
                Participants = participants,
                Queue = _queue.Select(CloneQueueItem).ToList(),
                State = state,
            };
            _handoffTargetId = candidate.Id;
            _handoffAck = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            var request = AudioPartyProtocol.Serialize(new AudioPartyMessage
            {
                Type = "become_host_request",
                HostSeed = seed,
            });
            try
            {
                using var sendTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await target.SendAsync(request, sendTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return new AudioPartyHostHandoffResult
                {
                    Success = false,
                    Error = "Не удалось связаться с участником для передачи комнаты.",
                };
            }

            int newPort;
            using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var delayTask = Task.Delay(TimeSpan.FromSeconds(6), waitCts.Token);
                var finished = await Task.WhenAny(_handoffAck!.Task, delayTask).ConfigureAwait(false);
                if (finished != _handoffAck.Task)
                {
                    return new AudioPartyHostHandoffResult
                    {
                        Success = false,
                        Error = cancellationToken.IsCancellationRequested
                            ? "Передача комнаты отменена."
                            : "Участник не подтвердил приём комнаты. Попробуйте ещё раз.",
                    };
                }

                newPort = await _handoffAck.Task.ConfigureAwait(false);
                try
                {
                    waitCts.Cancel();
                }
                catch (Exception)
                {
                    // Игнорируем.
                }
            }

            if (newPort <= 0)
            {
                return new AudioPartyHostHandoffResult
                {
                    Success = false,
                    Error = "Участник отключился во время передачи комнаты.",
                };
            }

            if (newPort > 65535)
            {
                return new AudioPartyHostHandoffResult
                {
                    Success = false,
                    Error = "Некорректный порт нового хоста.",
                };
            }

            var newHostAddress = string.IsNullOrWhiteSpace(target.RemoteAddress) ? "127.0.0.1" : target.RemoteAddress;
            List<GuestConnection> guests;
            lock (_gate)
            {
                if (!_started || _stopped)
                {
                    return new AudioPartyHostHandoffResult { Success = false, Error = "Комната уже закрыта." };
                }

                guests = _guests.Values.ToList();
            }

            var changedMessage = AudioPartyProtocol.Serialize(new AudioPartyMessage
            {
                Type = "host_changed",
                ParticipantId = targetParticipant.Id,
                HostName = targetParticipant.Name,
                HostAddress = newHostAddress,
                TcpPort = newPort,
            });
            foreach (var guest in guests)
            {
                if (ReferenceEquals(guest, target))
                {
                    continue;
                }

                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
                    await guest.SendAsync(changedMessage, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Участник уже отключился.
                }
            }

            // Даём TCP-данным дойти до гостей, затем гасим старую комнату без room_closed.
            await Task.Delay(180, CancellationToken.None).ConfigureAwait(false);
            await ShutdownAfterHandoffAsync().ConfigureAwait(false);

            return new AudioPartyHostHandoffResult
            {
                Success = true,
                NewHostParticipantId = targetParticipant.Id,
                NewHostName = targetParticipant.Name,
                NewHostAddress = newHostAddress,
                NewHostPort = newPort,
            };
        }
        finally
        {
            lock (_gate)
            {
                _handoffAck = null;
                _handoffTargetId = null;
            }
        }
    }

    /// <summary>Закрывает транспорт старой комнаты после передачи хоста, не уведомляя «room_closed».</summary>
    private async Task ShutdownAfterHandoffAsync()
    {
        List<GuestConnection> guests;
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            guests = _guests.Values.ToList();
            _guests.Clear();
            _handoffAck?.TrySetCanceled();
        }

        try
        {
            _cts.Cancel();
        }
        catch (Exception)
        {
            // Уже отменено.
        }

        foreach (var guest in guests)
        {
            try
            {
                guest.Tcp.Close();
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        }

        try
        {
            _listener?.Stop();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        try
        {
            _udp?.Close();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        _broadcast.Writer.TryComplete();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// После приёма комнаты от старого хоста убираем из списка участников тех,
    /// кто так и не переподключился (например, тоже потерял связь).
    /// </summary>
    private void ScheduleSeedPrune()
    {
        if (_seedPendingIds.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12), _cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            AudioPartyRoomSnapshot? snapshot = null;
            lock (_gate)
            {
                if (!_started || _stopped || _seedPendingIds.Count == 0)
                {
                    return;
                }

                var removed = false;
                foreach (var id in _seedPendingIds.ToList())
                {
                    if (_guests.ContainsKey(id))
                    {
                        _seedPendingIds.Remove(id);
                        continue;
                    }

                    _participants.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal));
                    _seedPendingIds.Remove(id);
                    removed = true;
                }

                if (removed)
                {
                    snapshot = BuildSnapshotLocked();
                }
            }

            if (snapshot is not null)
            {
                EnqueueParticipants(snapshot);
                RaiseSnapshot(snapshot);
            }
        });
    }

    public async Task StopAsync(string? reason = null)
    {
        List<GuestConnection> guests;
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            guests = _guests.Values.ToList();
            _guests.Clear();
            _participants.Clear();
            _participants.Add(_hostParticipant);
        }

        try
        {
            _cts.Cancel();
        }
        catch (Exception)
        {
            // Уже отменено.
        }

        var closeMessage = AudioPartyProtocol.Serialize(new AudioPartyMessage
        {
            Type = "room_closed",
            Error = reason,
        });
        foreach (var guest in guests)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                await guest.SendAsync(closeMessage, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Гость уже отключился.
            }

            try
            {
                guest.Tcp.Close();
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        }

        try
        {
            _listener?.Stop();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        try
        {
            _udp?.Close();
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        _broadcast.Writer.TryComplete();
        Closed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private void EnsureRunningLocked()
    {
        if (!_started || _stopped)
        {
            throw new AudioPartyException("Комната уже закрыта.");
        }
    }

    private double ClampPositionLocked(double positionSeconds)
    {
        if (double.IsNaN(positionSeconds) || double.IsInfinity(positionSeconds) || positionSeconds < 0)
        {
            return 0;
        }

        var item = _queue.FirstOrDefault(entry =>
            string.Equals(entry.Id, _state.CurrentItemId, StringComparison.Ordinal));
        var duration = item?.Track.Duration ?? 0;
        if (duration > 0)
        {
            return Math.Min(positionSeconds, duration);
        }

        return positionSeconds;
    }

    private AudioPartyPlaybackState CloneStateLocked() => new()
    {
        CurrentItemId = _state.CurrentItemId,
        IsPlaying = _state.IsPlaying,
        PositionSeconds = _state.PositionSeconds,
        Speed = _state.Speed,
        Sequence = _state.Sequence,
    };

    private AudioPartyRoomSnapshot BuildSnapshotLocked() => new()
    {
        RoomId = _roomId,
        Login = _login,
        HostName = _hostName,
        Participants = _participants
            .Select(participant => new AudioPartyParticipant
            {
                Id = participant.Id,
                Name = participant.Name,
                IsHost = participant.IsHost,
            })
            .ToList(),
        Queue = _queue
            .Select(item => new AudioPartyQueueItem
            {
                Id = item.Id,
                AddedBy = item.AddedBy,
                Track = new AudioPartyTrack
                {
                    Service = item.Track.Service,
                    Id = item.Track.Id,
                    OwnerId = item.Track.OwnerId,
                    AccessKey = item.Track.AccessKey,
                    Title = item.Track.Title,
                    Artist = item.Track.Artist,
                    Duration = item.Track.Duration,
                    AlbumId = item.Track.AlbumId,
                    AlbumTitle = item.Track.AlbumTitle,
                    ThumbUrl = item.Track.ThumbUrl,
                    HasLyrics = item.Track.HasLyrics,
                    IsCensored = item.Track.IsCensored,
                    IsExplicit = item.Track.IsExplicit,
                },
            })
            .ToList(),
        State = CloneStateLocked(),
    };

    private void EnqueueQueueAndState(AudioPartyRoomSnapshot snapshot)
    {
        _broadcast.Writer.TryWrite(new AudioPartyMessage
        {
            Type = "queue",
            Queue = snapshot.Queue,
        });
        _broadcast.Writer.TryWrite(new AudioPartyMessage
        {
            Type = "state",
            State = snapshot.State,
        });
    }

    private void EnqueueState(AudioPartyPlaybackState state)
    {
        _broadcast.Writer.TryWrite(new AudioPartyMessage
        {
            Type = "state",
            State = state,
        });
    }

    private void EnqueueParticipants(AudioPartyRoomSnapshot snapshot)
    {
        _broadcast.Writer.TryWrite(new AudioPartyMessage
        {
            Type = "participants",
            Participants = snapshot.Participants,
        });
    }

    private void RaiseSnapshot(AudioPartyRoomSnapshot snapshot)
    {
        try
        {
            SnapshotChanged?.Invoke(snapshot);
        }
        catch (Exception)
        {
            // Ошибка UI-обработчика не должна ронять комнату.
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(() => HandleGuestAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleGuestAsync(TcpClient tcp, CancellationToken cancellationToken)
    {
        GuestConnection? connection = null;
        AudioPartyParticipant? participant = null;
        var registered = false;
        try
        {
            tcp.NoDelay = true;
            ConfigureKeepAlive(tcp.Client);
            var stream = tcp.GetStream();
            var reader = new StreamReader(
                stream,
                new UTF8Encoding(false),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 8192,
                leaveOpen: true);
            var writer = new StreamWriter(
                stream,
                new UTF8Encoding(false),
                bufferSize: 8192,
                leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            connection = new GuestConnection
            {
                Tcp = tcp,
                Reader = reader,
                Writer = writer,
                SendGate = new SemaphoreSlim(1, 1),
                RemoteAddress = NormalizeRemoteAddress(tcp),
            };

            var nonce = Convert.ToBase64String(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
            await connection.SendAsync(
                    AudioPartyProtocol.Serialize(new AudioPartyMessage
                    {
                        Type = "challenge",
                        Nonce = nonce,
                        HostName = _hostName,
                    }),
                    cancellationToken)
                .ConfigureAwait(false);

            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            authCts.CancelAfter(TimeSpan.FromSeconds(10));
            string? line;
            try
            {
                line = await reader.ReadLineAsync(authCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var auth = AudioPartyProtocol.Deserialize(line);
            if (auth is null || !string.Equals(auth.Type, "auth", StringComparison.OrdinalIgnoreCase))
            {
                await connection.SendAsync(
                        AudioPartyProtocol.Serialize(new AudioPartyMessage
                        {
                            Type = "auth_failed",
                            Error = "Некорректный запрос входа.",
                        }),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            var remoteAddress = (tcp.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address;
            var loginMatches = string.Equals(
                (auth.Login ?? string.Empty).Trim(),
                _login,
                StringComparison.OrdinalIgnoreCase);
            var lanJoinRequested = auth.LanJoin == true;
            // Вход без пароля разрешён только с адреса из той же подсети, что и хост,
            // и только если хост не отключил эту возможность.
            var lanJoinAllowed = lanJoinRequested
                                 && _allowLanPasswordless
                                 && IsSameSubnet(remoteAddress);
            var proofValid = !lanJoinRequested
                             && AudioPartyProtocol.VerifyProof(_roomKey, nonce, auth.Proof);
            if (!loginMatches || !(lanJoinAllowed || proofValid))
            {
                // Небольшая задержка перед отказом замедляет перебор паролей по сети.
                try
                {
                    await Task.Delay(600, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Задержка необязательна.
                }

                var error = loginMatches && lanJoinRequested && !lanJoinAllowed
                    ? "Вход без пароля недоступен: вы не в той же локальной сети или хост отключил его. Введите пароль."
                    : "Неверный логин или пароль комнаты.";
                await connection.SendAsync(
                        AudioPartyProtocol.Serialize(new AudioPartyMessage
                        {
                            Type = "auth_failed",
                            Error = error,
                        }),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }

            AudioPartyRoomSnapshot welcomeSnapshot;
            GuestConnection? replacedConnection = null;
            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                AudioPartyParticipant? rejoined = null;
                if (!string.IsNullOrWhiteSpace(auth.RejoinId))
                {
                    rejoined = _participants.FirstOrDefault(item =>
                        !item.IsHost
                        && string.Equals(item.Id, auth.RejoinId, StringComparison.Ordinal));
                }

                if (rejoined is not null)
                {
                    // Возврат участника (обрыв сети / смена хоста): сохраняем его место и имя.
                    // Если его старое соединение ещё числится живым — заменяем новым.
                    if (_guests.TryGetValue(rejoined.Id, out var oldConnection)
                        && !ReferenceEquals(oldConnection, connection))
                    {
                        oldConnection.Kicked = true;
                        replacedConnection = oldConnection;
                    }

                    participant = rejoined;
                }
                else
                {
                    participant = new AudioPartyParticipant
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = AudioPartyProtocol.SanitizeName(auth.Name),
                        IsHost = false,
                    };
                    if (_participants.Any(item =>
                            string.Equals(item.Name, participant.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        participant.Name = $"{participant.Name} ({_participants.Count + 1})";
                    }

                    _participants.Add(participant);
                }

                _seedPendingIds.Remove(participant.Id);
                connection.Participant = participant;
                welcomeSnapshot = BuildSnapshotLocked();
            }

            if (replacedConnection is not null)
            {
                try
                {
                    replacedConnection.Tcp.Close();
                }
                catch (Exception)
                {
                    // Старое соединение уже закрыто.
                }
            }

            await connection.SendAsync(
                    AudioPartyProtocol.Serialize(new AudioPartyMessage
                    {
                        Type = "welcome",
                        ParticipantId = participant.Id,
                        Snapshot = welcomeSnapshot,
                        RoomKey = _roomKey,
                        AllowLan = _allowLanPasswordless,
                    }),
                    cancellationToken)
                .ConfigureAwait(false);

            lock (_gate)
            {
                if (_stopped)
                {
                    return;
                }

                _guests[participant.Id] = connection;
                registered = true;
                welcomeSnapshot = BuildSnapshotLocked();
            }

            EnqueueParticipants(welcomeSnapshot);
            RaiseSnapshot(welcomeSnapshot);

            while (!cancellationToken.IsCancellationRequested)
            {
                string? incoming;
                try
                {
                    incoming = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    break;
                }

                if (incoming is null)
                {
                    break;
                }

                var message = AudioPartyProtocol.Deserialize(incoming);
                if (message is null)
                {
                    continue;
                }

                await HandleGuestMessageAsync(connection, participant, message, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Соединение закрылось — убираем гостя ниже.
        }
        finally
        {
            if (registered && participant is not null)
            {
                if (connection?.Kicked == true)
                {
                    // Удалённого уже убрали из списка (KickParticipant) либо это старое
                    // соединение, которое заменили при переподключении участника.
                    // Чужую (новую) запись в _guests не трогаем.
                    lock (_gate)
                    {
                        if (_guests.TryGetValue(participant.Id, out var currentConnection)
                            && ReferenceEquals(currentConnection, connection))
                        {
                            _guests.Remove(participant.Id);
                        }
                    }
                }
                else
                {
                    AudioPartyRoomSnapshot snapshot;
                    lock (_gate)
                    {
                        _guests.Remove(participant.Id);
                        _seedPendingIds.Remove(participant.Id);
                        _participants.RemoveAll(item =>
                            string.Equals(item.Id, participant.Id, StringComparison.Ordinal));
                        if (_handoffTargetId is not null
                            && string.Equals(_handoffTargetId, participant.Id, StringComparison.Ordinal))
                        {
                            // Участник, которому передавали комнату, отключился — отменяем передачу.
                            _handoffAck?.TrySetResult(-1);
                        }

                        snapshot = BuildSnapshotLocked();
                    }

                    EnqueueParticipants(snapshot);
                    RaiseSnapshot(snapshot);
                }
            }
            else if (participant is not null)
            {
                lock (_gate)
                {
                    _seedPendingIds.Remove(participant.Id);
                    _participants.RemoveAll(item =>
                        string.Equals(item.Id, participant.Id, StringComparison.Ordinal));
                }
            }

            try
            {
                tcp.Close();
            }
            catch (Exception)
            {
                // Игнорируем.
            }
        }
    }

    private async Task HandleGuestMessageAsync(
        GuestConnection connection,
        AudioPartyParticipant participant,
        AudioPartyMessage message,
        CancellationToken cancellationToken)
    {
        if (string.Equals(message.Type, "ping", StringComparison.OrdinalIgnoreCase))
        {
            var pong = AudioPartyProtocol.Serialize(new AudioPartyMessage
            {
                Type = "pong",
                ClientTimeMs = message.ClientTimeMs,
                HostTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
            try
            {
                await connection.SendAsync(pong, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Соединение закрылось.
            }

            return;
        }

        if (connection.Kicked)
        {
            return;
        }

        if (string.Equals(message.Type, "become_host_ack", StringComparison.OrdinalIgnoreCase))
        {
            if (message.TcpPort is { } ackPort)
            {
                TaskCompletionSource<int>? ack = null;
                lock (_gate)
                {
                    if (_handoffTargetId is not null
                        && string.Equals(_handoffTargetId, participant.Id, StringComparison.Ordinal))
                    {
                        ack = _handoffAck;
                    }
                }

                ack?.TrySetResult(ackPort);
            }

            return;
        }

        if (!string.Equals(message.Type, "request", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var action = (message.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "add":
                AddTracks(message.Tracks ?? new List<AudioPartyTrack>(), participant.Name);
                break;
            case "remove":
                RemoveItem(message.ItemId ?? string.Empty);
                break;
            case "clear":
                ClearQueue();
                break;
            case "select":
                SelectItem(message.ItemId ?? string.Empty, message.IsPlaying ?? true);
                break;
            case "toggle":
            {
                bool newValue;
                lock (_gate)
                {
                    newValue = !_state.IsPlaying;
                }

                SetPlaying(newValue);
                break;
            }
            case "setplaying":
                if (message.IsPlaying is { } isPlaying)
                {
                    SetPlaying(isPlaying);
                }

                break;
            case "seek":
                if (message.PositionSeconds is { } position)
                {
                    Seek(position);
                }

                break;
            case "speed":
                if (message.Speed is { } speed)
                {
                    SetSpeed(speed);
                }

                break;
            case "next":
                Skip(1);
                break;
            case "previous":
                Skip(-1);
                break;
            case "sync":
            {
                AudioPartyRoomSnapshot snapshot;
                lock (_gate)
                {
                    snapshot = BuildSnapshotLocked();
                }

                try
                {
                    await connection.SendAsync(
                            AudioPartyProtocol.Serialize(new AudioPartyMessage
                            {
                                Type = "snapshot",
                                Snapshot = snapshot,
                            }),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Соединение закрылось.
                }

                break;
            }
        }
    }

    private async Task DiscoveryLoopAsync(CancellationToken cancellationToken)
    {
        var udp = _udp;
        if (udp is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            try
            {
                var text = Encoding.UTF8.GetString(result.Buffer).Trim();
                var parts = text.Split('|');
                if (parts.Length < 2
                    || !string.Equals(parts[0], AudioPartyProtocol.DiscoveryPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(parts[1], "scan", StringComparison.OrdinalIgnoreCase))
                {
                    // Скан комнат в локальной сети: отвечаем только своим по подсети
                    // и только если вход без пароля разрешён.
                    if (!_allowLanPasswordless
                        || !IsSameSubnet(result.RemoteEndPoint.Address))
                    {
                        continue;
                    }

                    int participants;
                    lock (_gate)
                    {
                        if (!_started || _stopped)
                        {
                            continue;
                        }

                        participants = _participants.Count;
                    }

                    var offer = string.Join(
                        "|",
                        AudioPartyProtocol.DiscoveryPrefix,
                        "offer",
                        Uri.EscapeDataString(_login),
                        Uri.EscapeDataString(_hostName),
                        TcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _roomId,
                        participants.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var offerBytes = Encoding.UTF8.GetBytes(offer);
                    await udp.SendAsync(offerBytes, offerBytes.Length, result.RemoteEndPoint)
                        .ConfigureAwait(false);
                    continue;
                }

                if (parts.Length < 3
                    || !string.Equals(parts[1], "discover", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var requestedLogin = Uri.UnescapeDataString(parts[2]).Trim();
                if (!string.Equals(requestedLogin, _login, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var response = string.Join(
                    "|",
                    AudioPartyProtocol.DiscoveryPrefix,
                    "room",
                    Uri.EscapeDataString(_login),
                    Uri.EscapeDataString(_hostName),
                    TcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _roomId);
                var bytes = Encoding.UTF8.GetBytes(response);
                await udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Некорректный пакет обнаружения — пропускаем.
            }
        }
    }

    /// <summary>
    /// Периодически широковещательно объявляет комнату в локальных сетях. Это
    /// позволяет клиентам находить её даже там, где ответ на запрос (unicast)
    /// не доходит, а также сразу видеть комнату в списке «Комнаты в вашей сети».
    /// </summary>
    private async Task AnnounceLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var udp = _udp;
                if (udp is not null && _started && !_stopped)
                {
                    int participants;
                    lock (_gate)
                    {
                        participants = _participants.Count;
                    }

                    var payload = string.Join(
                        "|",
                        AudioPartyProtocol.DiscoveryPrefix,
                        "announce",
                        Uri.EscapeDataString(_login),
                        Uri.EscapeDataString(_hostName),
                        TcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _roomId,
                        participants.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _allowLanPasswordless ? "1" : "0");
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    foreach (var target in BuildAnnounceTargets())
                    {
                        try
                        {
                            await udp.SendAsync(bytes, bytes.Length, target).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // Часть интерфейсов может быть недоступна — пробуем остальные.
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Объявления не критичны.
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                break;
            }
        }
    }

    private static List<IPEndPoint> BuildAnnounceTargets()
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

    private static string NormalizeRemoteAddress(TcpClient tcp)
    {
        try
        {
            if (tcp.Client.RemoteEndPoint is IPEndPoint endPoint)
            {
                var address = endPoint.Address;
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                return address.ToString();
            }
        }
        catch (Exception)
        {
            // Игнорируем.
        }

        return string.Empty;
    }

    private async Task BroadcastLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _broadcast.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                var json = AudioPartyProtocol.Serialize(message);
                GuestConnection[] guests;
                lock (_gate)
                {
                    guests = _guests.Values.ToArray();
                }

                foreach (var guest in guests)
                {
                    try
                    {
                        await guest.SendAsync(json, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        try
                        {
                            guest.Tcp.Close();
                        }
                        catch (Exception)
                        {
                            // Игнорируем.
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Комната закрыта.
        }
        catch (Exception)
        {
            // Завершение фоновой рассылки.
        }
    }
}
