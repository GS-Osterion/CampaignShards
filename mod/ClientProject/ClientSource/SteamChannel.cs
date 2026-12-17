// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Канал Steam P2P между узлами — Steam relay-сокеты, как ванильный P2P (docs/протокол.md п.1 ★A), на своём виртуальном
// порту, чтобы не мешать ванильному (порт 0). Образец ванили: gh:Barotrauma/BarotraumaClient/ClientSource/Networking/
// Primitives/P2PSocket/SteamListenSocket.cs:128 (CreateRelaySocket), SteamConnectSocket.cs:80 (ConnectRelay).
// Личность пира = SteamID соединения, её проверяет Steam; шифрует Steam. Один из каналов MultiTransport (ИЗМЕНЕНИЯ J104).
// Steam есть только у процесса клиента (CLAUDE.md KO5). НЕ ПРОВЕРЕНО ВЖИВУЮ: нужны два Steam-аккаунта (Q22).
using System.Runtime.InteropServices;
using CampaignShards.Coordinator;
using Steamworks;
using Steamworks.Data;

namespace CampaignShards;

internal sealed class SteamChannel : IChannel
{
    /// <summary>Свой виртуальный порт relay-сокета (ваниль слушает порт 0).</summary>
    public const int VirtualPort = 27571;

    private readonly Queue<(ulong From, byte[] Frame)> inbox = new();
    private readonly Listener listener;
    private readonly Dictionary<ulong, Outgoing> outgoing = new();
    private readonly NodeAddress[] local;

    public SteamChannel()
    {
        listener = SteamNetworkingSockets.CreateRelaySocket<Listener>(VirtualPort)
                   ?? throw new InvalidOperationException("CreateRelaySocket failed");
        listener.Inbox = inbox;
        local = [NodeAddress.Steam(LocalId)];
    }

    public ChannelKind Kind => ChannelKind.Steam;

    public ulong LocalId => SteamClient.SteamId.Value;

    public IReadOnlyList<NodeAddress> LocalAddresses => local;

    /// <summary>RTT до пира по данным Steam (ConnectionStatus.Ping, gh:Libraries/Facepunch.Steamworks/Networking/Connection.cs:153) — метрика hb.rtt_ms (J50).</summary>
    public int? RttMs(ulong peer)
    {
        Connection? c = listener.ByPeer.TryGetValue(peer, out Connection incoming) ? incoming
            : outgoing.TryGetValue(peer, out Outgoing? o) && !o.Closed ? o.Connection : null;
        if (c is not { } conn) { return null; }
        int ping = conn.QuickStatus().Ping;
        return ping >= 0 ? ping : null;
    }

    public void Send(ulong peer, NodeAddress to, byte[] frame)
    {
        // Пир сам соединился с нами — отвечаем в его соединение; иначе открываем своё (Steam держит очередь, пока соединяется).
        if (listener.ByPeer.TryGetValue(peer, out Connection incoming))
        {
            incoming.SendMessage(frame, SendType.Reliable);
            return;
        }
        if (!outgoing.TryGetValue(peer, out Outgoing? conn) || conn.Closed)
        {
            conn = SteamNetworkingSockets.ConnectRelay<Outgoing>(peer, VirtualPort)
                   ?? throw new InvalidOperationException($"ConnectRelay to {peer} failed");
            conn.Peer = peer;
            conn.Inbox = inbox;
            outgoing[peer] = conn;
        }
        conn.Connection.SendMessage(frame, SendType.Reliable);
    }

    public bool TryReceive(out ulong from, out NodeAddress via, out byte[] frame)
    {
        if (inbox.Count == 0)
        {
            listener.Receive();
            foreach (var c in outgoing.Values) { c.Receive(); }
        }
        if (inbox.TryDequeue(out var item))
        {
            (from, frame) = item;
            via = NodeAddress.Steam(from);
            return true;
        }
        from = 0;
        via = default;
        frame = [];
        return false;
    }

    public LinkState State(ulong peer, NodeAddress to)
    {
        if (listener.ByPeer.ContainsKey(peer)) { return LinkState.Up; }
        if (!outgoing.TryGetValue(peer, out Outgoing? o)) { return LinkState.Idle; }
        return o.Closed ? LinkState.Down : o.Connected ? LinkState.Up : LinkState.Connecting;
    }

    /// <summary>Steam-адрес и есть личность — набирать нечего (MultiTransport сам считает такой адрес узнанным).</summary>
    public void Dial(NodeAddress to) { }

    public bool TryTakeDiscovered(out ulong peer, out NodeAddress at)
    {
        peer = 0;
        at = default;
        return false;
    }

    /// <summary>Очередь неотправленного держит Steam — достать её нельзя; закрытое соединение теряет кадры (как обрыв сети).</summary>
    public List<byte[]> TakeUnsent(ulong peer, NodeAddress to) => [];

    public void Dispose()
    {
        foreach (var c in outgoing.Values) { c.Close(); }
        listener.Close();
    }

    private static byte[] Copy(IntPtr data, int size)
    {
        var b = new byte[size];
        Marshal.Copy(data, b, 0, size);
        return b;
    }

    private sealed class Listener : SocketManager
    {
        public Queue<(ulong, byte[])> Inbox = null!;
        public readonly Dictionary<ulong, Connection> ByPeer = new();

        public override void OnConnected(Connection connection, ConnectionInfo info)
        {
            base.OnConnected(connection, info);
            ByPeer[info.Identity.SteamId.Value] = connection;
        }

        public override void OnDisconnected(Connection connection, ConnectionInfo info)
        {
            ByPeer.Remove(info.Identity.SteamId.Value);
            base.OnDisconnected(connection, info);
        }

        public override void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
            => Inbox.Enqueue((identity.SteamId.Value, Copy(data, size)));
    }

    private sealed class Outgoing : ConnectionManager
    {
        public ulong Peer;
        public Queue<(ulong, byte[])> Inbox = null!;
        public bool Closed;

        public override void OnDisconnected(ConnectionInfo info)
        {
            Closed = true;
            base.OnDisconnected(info);
        }

        public override void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
            => Inbox.Enqueue((Peer, Copy(data, size)));
    }
}
