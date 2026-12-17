// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Канал прямого IP (LAN, виртуальные сети, проброс порта) — ванильная библиотека Lidgren игры, как у LidgrenServerPeer
// (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/Primitives/Peers/Server/LidgrenServerPeer.cs:33), из официального
// ссылочного пакета Barotrauma.ReferenceAssemblies.Libraries; без Harmony (ИЗМЕНЕНИЯ J104, CLAUDE.md KO62). Свой идентификатор
// приложения и свой UDP-порт (27571 и далее): ванильный клиент к узлу не подключится, узел — к ванильному серверу.
// Своего шифрования у Lidgren-соединения игры нет — приветствие соединения и каждый кадр запечатаны ключом кампании
// (FrameSeal, AES-GCM): чужая кампания не соединится, кадр не прочесть и не подделать.
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CampaignShards.Coordinator;
using Lidgren.Network;

namespace CampaignShards;

public sealed class LidgrenChannel : IChannel
{
    /// <summary>Порт по умолчанию — тот же номер, что виртуальный порт Steam relay координатора (KO21).</summary>
    public const int DefaultPort = 27571;

    /// <summary>Занят — следующий, до стольких попыток (несколько шардов на одной машине).</summary>
    public const int PortTries = 10;

    private const string AppIdentifier = "CampaignShards-coordinator";
    private const byte PurposeFrame = 1, PurposeHail = 2;
    private static readonly byte[] HailMagic = "CSH1"u8.ToArray();

    /// <summary>Кадров на соединение, ждущее связи: дальше — потеря (как переполнение сети), строка в лог.</summary>
    private const int PendingLimit = 4096;

    private sealed class Conn(NetConnection net, NodeAddress address, bool dialed)
    {
        public readonly NetConnection Net = net;
        public readonly NodeAddress Address = address;
        public readonly bool Dialed = dialed;
        public ulong Peer;
        public LinkState State = LinkState.Connecting;
        public readonly Queue<byte[]> Pending = new();
        public bool PendingWarned;
    }

    private readonly ulong localId;
    private readonly FrameSeal seal;
    private readonly Action<string> log;
    private readonly NetPeer net;
    private readonly Dictionary<IPEndPoint, Conn> byEndpoint = new();
    private readonly Dictionary<ulong, Conn> byPeer = new();
    private readonly Dictionary<IPEndPoint, LinkState> lastState = new();
    private readonly Queue<(ulong, NodeAddress, byte[])> inbox = new();
    private readonly Queue<(ulong, NodeAddress)> discovered = new();
    private readonly List<NodeAddress> local;

    /// <param name="bind">Слушать только этот адрес (тесты — 127.0.0.1); null — все.</param>
    /// <param name="announce">Объявлять эти адреса вместо адресов сетевых карт (проброс порта, внешний IP).</param>
    public LidgrenChannel(ulong localId, byte[] channelKey, int port, Action<string> log, IPAddress? bind = null, IReadOnlyList<IPEndPoint>? announce = null)
    {
        if (!FrameSeal.Supported) { throw new PlatformNotSupportedException("AES-GCM is not supported on this platform: direct IP channel disabled"); }
        this.localId = localId;
        this.log = log;
        seal = new FrameSeal(channelKey);
        net = StartPeer(port, bind ?? IPAddress.Any, log);
        Port = net.Port;
        local = announce is { Count: > 0 }
            ? announce.Select(NodeAddress.Lidgren).ToList()
            : (bind is not null && !bind.Equals(IPAddress.Any) ? [bind] : LanAddresses()).Select(a => NodeAddress.Lidgren(new IPEndPoint(a, Port))).ToList();
        log($"lidgren channel: udp {Port}, announce {string.Join(" ", local)}");
    }

    public ChannelKind Kind => ChannelKind.Lidgren;
    public int Port { get; }
    public IReadOnlyList<NodeAddress> LocalAddresses => local;

    private static NetPeer StartPeer(int port, IPAddress bind, Action<string> log)
    {
        for (int i = 0; ; i++)
        {
            var config = new NetPeerConfiguration(AppIdentifier)
            {
                AcceptIncomingConnections = true,
                AutoExpandMTU = false,
                MaximumConnections = 64,
                Port = port == 0 ? 0 : port + i,
                LocalAddress = bind,
                // Отказ набора — за ~5 с, обрыв — за 10 с: узлу (пропуск 3 heartbeat = 17,5 с, KO20) успеть перейти на другой канал.
                ResendHandshakeInterval = 1.0f,
                MaximumHandshakeAttempts = 5,
                PingInterval = 2.0f,
                ConnectionTimeout = 10.0f,
            };
            config.DisableMessageType(NetIncomingMessageType.DebugMessage | NetIncomingMessageType.WarningMessage | NetIncomingMessageType.Receipt
                | NetIncomingMessageType.ErrorMessage | NetIncomingMessageType.Error | NetIncomingMessageType.UnconnectedData
                | NetIncomingMessageType.VerboseDebugMessage
                | NetIncomingMessageType.NatIntroductionSuccess | NetIncomingMessageType.ConnectionLatencyUpdated);
            config.EnableMessageType(NetIncomingMessageType.ConnectionApproval);
            // J109 (KO69): поиск хостов кампании в ЛВС — ванильный механизм Lidgren (широковещательный запрос на порт).
            config.EnableMessageType(NetIncomingMessageType.DiscoveryRequest);
            config.EnableMessageType(NetIncomingMessageType.DiscoveryResponse);
            var peer = new NetPeer(config);
            try
            {
                peer.Start();
                return peer;
            }
            catch (SocketException e) when (port != 0 && i + 1 < PortTries)
            {
                log($"lidgren channel: udp {port + i} busy ({e.SocketErrorCode}), trying {port + i + 1}");
            }
        }
    }

    /// <summary>IPv4 включённых сетевых карт, кроме петли (LAN, Radmin VPN, ZeroTier — KO56): первым — с основным шлюзом.</summary>
    public static List<IPAddress> LanAddresses()
    {
        var found = new List<(IPAddress Ip, bool Gateway)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) { continue; }
                var props = nic.GetIPProperties();
                bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var u in props.UnicastAddresses)
                {
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address)) { found.Add((u.Address, gw)); }
                }
            }
        }
        catch (NetworkInformationException) { }
        return found.OrderByDescending(f => f.Gateway).Select(f => f.Ip).Distinct().ToList();
    }

    /// <summary>
    /// Личность из приветствия пира; null — чужой ключ кампании или чужой протокол (причина — в reason). Приветствие не привязано
    /// к сторонам (набирающий «ip:порт» личности пира не знает); повтор чужого приветствия даст лишь соединение, в котором без
    /// ключа не прочесть и не подписать ни кадра.
    /// </summary>
    private ulong? OpenHail(byte[] hail, out string reason)
    {
        byte[]? plain = seal.Open(FrameSeal.Aad(PurposeHail, 0, 0), hail);
        if (plain is null || plain.Length != HailMagic.Length + 10 || !plain.AsSpan(0, HailMagic.Length).SequenceEqual(HailMagic))
        {
            reason = "campaign key mismatch";
            return null;
        }
        ushort proto = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(HailMagic.Length));
        if (proto != CoordinatorNode.ProtocolVersion)
        {
            reason = $"protocol {proto} != {CoordinatorNode.ProtocolVersion}";
            return null;
        }
        reason = "";
        ulong id = BinaryPrimitives.ReadUInt64BigEndian(plain.AsSpan(HailMagic.Length + 2));
        return id == 0 || id == localId ? null : id;
    }

    private NetOutgoingMessage HailMessage()
    {
        var plain = new byte[HailMagic.Length + 2 + 8];
        HailMagic.CopyTo(plain, 0);
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(HailMagic.Length), CoordinatorNode.ProtocolVersion);
        BinaryPrimitives.WriteUInt64BigEndian(plain.AsSpan(HailMagic.Length + 2), localId);
        var m = net.CreateMessage();
        m.Write(seal.Seal(FrameSeal.Aad(PurposeHail, 0, 0), plain));
        return m;
    }

    public void Dial(NodeAddress to) => Open(to, 0);

    /// <summary>
    /// J109 (KO69): найти узлы своей кампании в ЛВС без адреса — широковещательный запрос Lidgren на порты узлов (27571 и
    /// следующие: несколько шардов на машине). Отвечает каждый узел со своим AppIdentifier приветствием, запечатанным ключом
    /// кампании; совпал ключ и протокол — набор адреса ответившего (чужая кампания не откроет ответ и не будет набрана).
    /// </summary>
    public void DiscoverLan()
    {
        for (int i = 0; i < PortTries; i++)
        {
            try { net.DiscoverLocalPeers(DefaultPort + i); }
            catch (Exception e) when (e is NetException or SocketException or InvalidOperationException) { log($"lidgren channel: lan discovery failed: {e.Message}"); return; }
        }
    }

    private void OnDiscoveryRequest(NetIncomingMessage inc) => net.SendDiscoveryResponse(HailMessage(), inc.SenderEndPoint);

    private void OnDiscoveryResponse(NetIncomingMessage inc)
    {
        if (OpenHail(inc.ReadBytes(inc.LengthBytes - inc.PositionInBytes), out _) is not { } id || byPeer.TryGetValue(id, out var known) && known.State == LinkState.Up) { return; }
        var at = NodeAddress.Lidgren(inc.SenderEndPoint);
        log($"lidgren channel: lan discovery found node {id} at {at}");
        Open(at, 0);
    }

    private Conn? Open(NodeAddress to, ulong peer)
    {
        if (to.IpEndPoint is not { } ep) { return null; }
        if (byEndpoint.TryGetValue(ep, out Conn? c) && c.State != LinkState.Down) { return c; }
        if (net.GetConnection(ep) is { } existing && existing.Status != NetConnectionStatus.Disconnected)
        {
            // Пир соединяется с нами сам (встречный набор) — его соединение и будет нашим.
            return byEndpoint.TryGetValue(ep, out c) ? c : null;
        }
        // Набор без известной личности (ручной «ip:порт»): получатель в приветствии — 0, пир примет и такое.
        NetConnection conn;
        try
        {
            conn = net.Connect(ep, HailMessage());
        }
        catch (NetException e)
        {
            log($"lidgren channel: connect {ep}: {e.Message}");
            return null;
        }
        var oldPending = byEndpoint.TryGetValue(ep, out var old) ? old.Pending : null;
        c = new Conn(conn, NodeAddress.Lidgren(ep), dialed: true) { Peer = peer };
        if (oldPending is not null) { while (oldPending.TryDequeue(out var f)) { c.Pending.Enqueue(f); } }
        byEndpoint[ep] = c;
        lastState[ep] = LinkState.Connecting;
        Tm.Info("channel", "lidgren.dial", ("to", ep.ToString()), ("peer", peer));
        return c;
    }

    public void Send(ulong peer, NodeAddress to, byte[] frame)
    {
        // Есть живое соединение с пиром (любым его адресом, в том числе его встречное) — им; иначе — соединиться по адресу.
        Conn? c = byPeer.TryGetValue(peer, out Conn? up) && up.State == LinkState.Up ? up : Open(to, peer);
        if (c is null)
        {
            log($"lidgren channel: no connection to {peer} at {to}, frame dropped");
            return;
        }
        if (c.State == LinkState.Up)
        {
            Transmit(c, frame);
            return;
        }
        if (c.Pending.Count >= PendingLimit)
        {
            if (!c.PendingWarned) { log($"lidgren channel: {to} still connecting, {PendingLimit} frames queued — dropping more"); c.PendingWarned = true; }
            Tm.Count("channel.lost_frames_s");
            return;
        }
        c.Pending.Enqueue(frame);
    }

    private void Transmit(Conn c, byte[] frame)
    {
        var m = net.CreateMessage(frame.Length + FrameSeal.Overhead);
        m.Write(seal.Seal(FrameSeal.Aad(PurposeFrame, localId, c.Peer), frame));
        var result = net.SendMessage(m, c.Net, NetDeliveryMethod.ReliableOrdered);
        if (result is NetSendResult.FailedNotConnected or NetSendResult.Dropped)
        {
            log($"lidgren channel: send to {c.Peer} at {c.Address}: {result}");
        }
        Tm.Count("channel.lidgren.tx_bytes_s", frame.Length);
    }

    public bool TryReceive(out ulong from, out NodeAddress via, out byte[] frame)
    {
        if (inbox.Count == 0) { Pump(); }
        if (inbox.TryDequeue(out var item))
        {
            (from, via, frame) = item;
            return true;
        }
        from = 0;
        via = default;
        frame = [];
        return false;
    }

    private void Pump()
    {
        NetIncomingMessage? inc;
        while ((inc = net.ReadMessage()) is not null)
        {
            try
            {
                switch (inc.MessageType)
                {
                    case NetIncomingMessageType.ConnectionApproval:
                        OnApproval(inc);
                        break;
                    case NetIncomingMessageType.StatusChanged:
                        OnStatus(inc);
                        break;
                    case NetIncomingMessageType.Data:
                        OnData(inc);
                        break;
                    case NetIncomingMessageType.DiscoveryRequest:
                        OnDiscoveryRequest(inc);
                        break;
                    case NetIncomingMessageType.DiscoveryResponse:
                        OnDiscoveryResponse(inc);
                        break;
                }
            }
            catch (Exception e) when (e is NetException or IndexOutOfRangeException or ArgumentException)
            {
                log($"lidgren channel: bad message from {inc.SenderEndPoint}: {e.Message}");
            }
            finally
            {
                net.Recycle(inc);
            }
        }
    }

    private void OnApproval(NetIncomingMessage inc)
    {
        var conn = inc.SenderConnection;
        byte[] hail = inc.ReadBytes(inc.LengthBytes - inc.PositionInBytes);
        if (OpenHail(hail, out string reason) is not { } peer)
        {
            log($"lidgren channel: refused {inc.SenderEndPoint}: {(reason.Length == 0 ? "bad identity" : reason)}");
            Tm.Warn("channel", "lidgren.refused", ("from", inc.SenderEndPoint?.ToString()), ("reason", reason));
            conn.Deny(reason.Length == 0 ? "refused" : reason);
            return;
        }
        var ep = conn.RemoteEndPoint;
        var c = new Conn(conn, NodeAddress.Lidgren(ep), dialed: false) { Peer = peer };
        if (byEndpoint.TryGetValue(ep, out var old) && old.State != LinkState.Up)
        {
            // Встречный набор: наш набор этому адресу ещё не прошёл — кадры, ждавшие его, уйдут этим соединением.
            while (old.Pending.TryDequeue(out var f)) { c.Pending.Enqueue(f); }
        }
        byEndpoint[ep] = c;
        conn.Approve(HailMessage());
    }

    private void OnStatus(NetIncomingMessage inc)
    {
        var status = (NetConnectionStatus)inc.ReadByte();
        string reason = inc.LengthBytes > inc.PositionInBytes ? inc.ReadString() : "";
        var conn = inc.SenderConnection;
        if (conn is null) { return; }
        var ep = conn.RemoteEndPoint;
        if (!byEndpoint.TryGetValue(ep, out Conn? c) || c.Net != conn) { return; }
        switch (status)
        {
            case NetConnectionStatus.Connected:
                if (c.Dialed)
                {
                    // Набирали мы: личность — из ответного приветствия пира.
                    byte[] hail = conn.RemoteHailMessage is { } h ? h.Data.AsSpan(0, h.LengthBytes).ToArray() : [];
                    if (OpenHail(hail, out string why) is not { } id || (c.Peer != 0 && c.Peer != id))
                    {
                        log($"lidgren channel: {ep} answered with a wrong identity ({(why.Length > 0 ? why : "not node " + c.Peer)}), disconnecting");
                        Tm.Warn("channel", "lidgren.identity", ("at", ep.ToString()), ("reason", why));
                        conn.Disconnect("identity");
                        c.State = LinkState.Down;
                        return;
                    }
                    bool firstTime = c.Peer == 0;
                    c.Peer = id;
                    if (firstTime) { discovered.Enqueue((id, c.Address)); }
                }
                c.State = LinkState.Up;
                lastState[ep] = LinkState.Up;
                if (!byPeer.TryGetValue(c.Peer, out var cur) || cur.State != LinkState.Up) { byPeer[c.Peer] = c; }
                log($"lidgren channel: connected {(c.Dialed ? "to" : "from")} node {c.Peer} at {ep}");
                Tm.Info("channel", "lidgren.up", ("peer", c.Peer), ("at", ep.ToString()), ("dialed", c.Dialed));
                while (c.Pending.TryDequeue(out var f)) { Transmit(c, f); }
                break;
            case NetConnectionStatus.Disconnected:
                c.State = LinkState.Down;
                lastState[ep] = LinkState.Down;
                if (byPeer.TryGetValue(c.Peer, out var p) && p == c)
                {
                    byPeer.Remove(c.Peer);
                    // Другое живое соединение с тем же пиром (встречное, второй адрес) — им.
                    if (byEndpoint.Values.FirstOrDefault(o => o.Peer == c.Peer && o.State == LinkState.Up) is { } other) { byPeer[c.Peer] = other; }
                }
                log($"lidgren channel: {(c.Peer == 0 ? "" : $"node {c.Peer} ")}at {ep} down: {reason}");
                Tm.Warn("channel", "lidgren.down", ("peer", c.Peer), ("at", ep.ToString()), ("reason", reason));
                break;
        }
    }

    private void OnData(NetIncomingMessage inc)
    {
        var conn = inc.SenderConnection;
        if (conn is null || !byEndpoint.TryGetValue(conn.RemoteEndPoint, out Conn? c) || c.Net != conn || c.Peer == 0) { return; }
        byte[] sealedFrame = inc.ReadBytes(inc.LengthBytes);
        if (seal.Open(FrameSeal.Aad(PurposeFrame, c.Peer, localId), sealedFrame) is not { } frame)
        {
            log($"lidgren channel: frame from {c.Peer} at {c.Address} failed the campaign seal, dropped");
            Tm.Error("channel", "lidgren.seal", ("peer", c.Peer), ("bytes", sealedFrame.Length));
            return;
        }
        Tm.Count("channel.lidgren.rx_bytes_s", frame.Length);
        inbox.Enqueue((c.Peer, c.Address, frame));
    }

    public LinkState State(ulong peer, NodeAddress to)
    {
        Pump();
        if (byPeer.TryGetValue(peer, out Conn? up) && up.State == LinkState.Up) { return LinkState.Up; }
        if (to.IpEndPoint is not { } ep) { return LinkState.Down; }
        if (byEndpoint.TryGetValue(ep, out Conn? c)) { return c.State; }
        return lastState.TryGetValue(ep, out LinkState s) ? s : LinkState.Idle;
    }

    public bool TryTakeDiscovered(out ulong peer, out NodeAddress at)
    {
        Pump();
        if (discovered.TryDequeue(out var d))
        {
            (peer, at) = d;
            return true;
        }
        peer = 0;
        at = default;
        return false;
    }

    public List<byte[]> TakeUnsent(ulong peer, NodeAddress to)
    {
        var list = new List<byte[]>();
        if (to.IpEndPoint is { } ep && byEndpoint.TryGetValue(ep, out Conn? c) && c.State != LinkState.Up)
        {
            while (c.Pending.TryDequeue(out var f)) { list.Add(f); }
        }
        return list;
    }

    public int? RttMs(ulong peer) =>
        byPeer.TryGetValue(peer, out Conn? c) && c.State == LinkState.Up ? (int)(c.Net.AverageRoundtripTime * 1000) : null;

    public void Dispose()
    {
        net.Shutdown("bye");
        seal.Dispose();
    }
}
