// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Каналы связи узлов (ИЗМЕНЕНИЯ J104, CLAUDE.md KO61–KO66): выбор канала к каждому соседу, переход при отказе с пересылкой
// неотправленного, разные каналы разным соседям, повтор отказавшего, адреса в Hello, точки входа игроков, печать кадров
// ключом кампании и настоящий Lidgren игры на петле (чужой ключ не соединяется).
using System.Diagnostics;
using System.Net;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

/// <summary>Сеть поддельных каналов: связь вида <c>kind</c> между двумя узлами можно оборвать и восстановить.</summary>
public sealed class FakeChannelNet
{
    private readonly Dictionary<(ChannelKind, ulong), FakeChannel> channels = new();
    private readonly HashSet<(ChannelKind, ulong, ulong)> broken = new();

    public FakeChannel Add(ChannelKind kind, ulong self) => channels[(kind, self)] = new FakeChannel(this, kind, self);

    public void Break(ChannelKind kind, ulong a, ulong b) { broken.Add((kind, a, b)); broken.Add((kind, b, a)); }

    public void Heal(ChannelKind kind, ulong a, ulong b)
    {
        broken.Remove((kind, a, b));
        broken.Remove((kind, b, a));
        if (channels.TryGetValue((kind, a), out var x)) { x.Failed.Remove(b); }
        if (channels.TryGetValue((kind, b), out var y)) { y.Failed.Remove(a); }
    }

    internal bool IsBroken(ChannelKind kind, ulong from, ulong to) => broken.Contains((kind, from, to)) || !channels.ContainsKey((kind, to));

    internal FakeChannel Of(ChannelKind kind, ulong id) => channels[(kind, id)];
}

public sealed class FakeChannel(FakeChannelNet net, ChannelKind kind, ulong self) : IChannel
{
    public readonly HashSet<ulong> Failed = new();
    private readonly Queue<(ulong, NodeAddress, byte[])> inbox = new();
    private readonly Dictionary<ulong, List<byte[]>> unsent = new();
    public int SentFrames { get; private set; }

    public ChannelKind Kind => kind;
    public NodeAddress Address => kind == ChannelKind.Steam ? NodeAddress.Steam(self) : new NodeAddress(kind, "n" + self);
    public IReadOnlyList<NodeAddress> LocalAddresses => [Address];

    public void Send(ulong peer, NodeAddress to, byte[] frame)
    {
        if (net.IsBroken(kind, self, peer))
        {
            // Как Lidgren: кадр ждёт связи, связь отказывает — отказ виден со следующего вызова State.
            Failed.Add(peer);
            if (!unsent.TryGetValue(peer, out var list)) { unsent[peer] = list = new(); }
            list.Add(frame);
            return;
        }
        SentFrames++;
        net.Of(kind, peer).inbox.Enqueue((self, Address, frame));
    }

    public bool TryReceive(out ulong from, out NodeAddress via, out byte[] frame)
    {
        if (inbox.TryDequeue(out var item))
        {
            (from, via, frame) = item;
            return true;
        }
        (from, via, frame) = (0, default, []);
        return false;
    }

    public LinkState State(ulong peer, NodeAddress to) => Failed.Contains(peer) ? LinkState.Down : LinkState.Up;
    public void Dial(NodeAddress to) { }
    public bool TryTakeDiscovered(out ulong peer, out NodeAddress at) { (peer, at) = (0, default); return false; }

    public List<byte[]> TakeUnsent(ulong peer, NodeAddress to)
    {
        var list = unsent.Remove(peer, out var l) ? l : [];
        return list;
    }

    public int? RttMs(ulong peer) => null;
    public void Dispose() { }
}

public sealed class ChannelTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Key = CampaignKey.FromHex("00112233445566778899aabbccddeeff")!;

    private readonly FakeChannelNet net = new();
    private readonly List<string> logs = new();
    private TimeSpan now = TimeSpan.Zero;

    private Action<string> Log(string label) => msg =>
    {
        logs.Add($"[{label}] {msg}");
        output.WriteLine($"[t={now.TotalSeconds,5:0.0}s] [{label}] {msg}");
    };

    private (CoordinatorNode Node, MultiTransport Transport) Node(ulong id, ushort shard, params ChannelKind[] kinds)
    {
        var t = new MultiTransport(id, kinds.Select(k => (IChannel)net.Add(k, id)).ToList(), () => now, Log($"node {shard}"));
        var hello = new HelloBody("1.15.38.1", "0.5.0", "A1B2C3", ["hash-vanilla"], NodeRole.ShardHost, shard);
        int beat = 0;
        var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Key), Self = hello }, t, Log($"node {shard}"))
        {
            HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, (ushort)++beat, "x", 0, 0, 0),
        };
        return (node, t);
    }

    private void Run(double seconds, params CoordinatorNode[] nodes)
    {
        TimeSpan end = now + TimeSpan.FromSeconds(seconds);
        while (now < end)
        {
            foreach (var n in nodes) { n.Tick(now); }
            now += TimeSpan.FromSeconds(0.5);
        }
    }

    [Fact]
    public void NodeAddressParsesAllForms()
    {
        Assert.True(NodeAddress.TryParse("76561198000000001", out var s));
        Assert.Equal(NodeAddress.Steam(A), s);
        Assert.True(NodeAddress.TryParse("192.0.2.8:27571", out var l));
        Assert.Equal(ChannelKind.Lidgren, l.Kind);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.8"), 27571), l.IpEndPoint);
        Assert.True(NodeAddress.TryParse("lidgren:10.0.0.1:1", out var l2));
        Assert.Equal("lidgren:10.0.0.1:1", l2.ToString());
        Assert.True(NodeAddress.TryParse("bus:2", out var b));
        Assert.Equal(ChannelKind.Bus, b.Kind);
        Assert.False(NodeAddress.TryParse("vpn.example.org:27571", out _));   // имена не разрешаются: только IP
        Assert.False(NodeAddress.TryParse("", out _));
        Assert.False(NodeAddress.TryParse("12345", out _));
    }

    [Fact]
    public void HelloCarriesAddressesAndOldFormatStillDecodes()
    {
        var hello = new HelloBody("g", "m", "h", ["c"], NodeRole.ShardHost, 3)
        {
            Nonce = new byte[16], Proof = [1, 2],
            Addresses = [NodeAddress.Steam(A), new NodeAddress(ChannelKind.Lidgren, "192.0.2.8:27571")],
        };
        var back = HelloBody.Decode(hello.Encode());
        Assert.Equal(hello.Addresses, back.Addresses);
        Assert.Equal(3, back.ShardId);

        // Протокол 5: тело кончается на Proof — адресов нет.
        var w = new WireWriter();
        w.Str("g"); w.Str("m"); w.Str("h"); w.U16(1); w.Str("c"); w.U8((byte)NodeRole.ShardHost); w.U16(3); w.Bytes(new byte[16]); w.Bytes([1, 2]);
        Assert.Empty(HelloBody.Decode(w.ToArray()).Addresses);
    }

    [Fact]
    public void HeartbeatCarriesJoinsAndOldFormatStillDecodes()
    {
        var hb = new HeartbeatBody(2, ShardState.Hot, 3, "x", 1, 2, 3, 7, true) { Joins = ["STEAM_1:0:1", "192.0.2.8:27015"] };
        var back = HeartbeatBody.Decode(hb.Encode());
        Assert.Equal(hb.Joins, back.Joins);
        Assert.Equal(7, back.LocationIndex);
        var plain = new HeartbeatBody(2, ShardState.Hot, 3, "x", 1, 2, 3, 7, true);
        Assert.Equal(plain, HeartbeatBody.Decode(plain.Encode()));

        // Протокол 4–5: хвост кончается на терминале.
        var w = new WireWriter();
        w.U16(2); w.U8((byte)ShardState.Hot); w.U16(3); w.Str("x"); w.U8(1); w.U16(2); w.U32(3); w.U32(7); w.U8(1);
        Assert.Empty(HeartbeatBody.Decode(w.ToArray()).Joins);
    }

    [Fact]
    public void PreferredChannelIsChosenWhenBothAreKnown()
    {
        var (a, ta) = Node(A, 1, ChannelKind.Lidgren, ChannelKind.Steam);
        var (b, tb) = Node(B, 2, ChannelKind.Lidgren, ChannelKind.Steam);
        ta.Learn(B, [NodeAddress.Steam(B), new NodeAddress(ChannelKind.Lidgren, "n" + B)]);
        a.Connect(B);
        Run(3, a, b);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Equal(ChannelKind.Lidgren, ta.RouteOf(B)!.Value.Kind);
        Assert.Equal(ChannelKind.Lidgren, tb.RouteOf(A)!.Value.Kind);
        // Адреса из Hello: B знает оба адреса A, хотя ему их никто не задавал.
        Assert.Equal(2, tb.KnownOf(A).Count);
    }

    [Fact]
    public void FailoverToAnotherChannelResendsUnsentAndKeepsThePeer()
    {
        var (a, ta) = Node(A, 1, ChannelKind.Lidgren, ChannelKind.Steam);
        var (b, tb) = Node(B, 2, ChannelKind.Lidgren, ChannelKind.Steam);
        ta.Learn(B, [new NodeAddress(ChannelKind.Lidgren, "n" + B)]);
        a.Connect(B);
        Run(12, a, b);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(ChannelKind.Lidgren, ta.RouteOf(B)!.Value.Kind);

        net.Break(ChannelKind.Lidgren, A, B);
        ushort before = b.Peers[A].LastHeartbeat!.Players;
        Run(30, a, b);
        Assert.Equal(ChannelKind.Steam, ta.RouteOf(B)!.Value.Kind);
        Assert.Equal(ChannelKind.Steam, tb.RouteOf(A)!.Value.Kind);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        // Heartbeat идут дальше, без пропуска: кадр, застрявший в оборванном канале, переслан Steam.
        ushort after = b.Peers[A].LastHeartbeat!.Players;
        Assert.True(after > before, $"heartbeats stopped: {before} -> {after}");
        Assert.Contains(logs, l => l.Contains("-> steam:") && l.Contains("(down)"));
        Assert.DoesNotContain(logs, l => l.Contains("drop") && l.Contains("seq"));
    }

    [Fact]
    public void EachNeighbourGetsItsOwnChannel()
    {
        var (a, ta) = Node(A, 1, ChannelKind.Lidgren, ChannelKind.Steam);
        var (b, _) = Node(B, 2, ChannelKind.Lidgren);
        var (c, _) = Node(C, 3, ChannelKind.Steam);
        ta.Learn(B, [new NodeAddress(ChannelKind.Lidgren, "n" + B)]);
        a.Connect(B);
        a.ConnectAddress(NodeAddress.Steam(C));
        Run(3, a, b, c);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, a.Peers[C].Status);
        Assert.Equal(ChannelKind.Lidgren, ta.RouteOf(B)!.Value.Kind);
        Assert.Equal(ChannelKind.Steam, ta.RouteOf(C)!.Value.Kind);
        // C не понимает Lidgren — адрес Lidgren из Hello A ему не нужен и не запомнен.
        Assert.Equal(PeerStatus.Ready, c.Peers[A].Status);
    }

    [Fact]
    public void FailedAddressIsRetriedAfterTheCooldown()
    {
        var la = net.Add(ChannelKind.Lidgren, A);
        var sa = net.Add(ChannelKind.Steam, A);
        net.Add(ChannelKind.Lidgren, B);
        net.Add(ChannelKind.Steam, B);
        var t = new MultiTransport(A, [la, sa], () => now, Log("A"));
        t.Learn(B, [new NodeAddress(ChannelKind.Lidgren, "n" + B), NodeAddress.Steam(B)]);

        net.Break(ChannelKind.Lidgren, A, B);
        t.Send(B, [1]);   // уходит в Lidgren и застревает
        t.Send(B, [2]);   // Lidgren в отказе -> Steam, кадр 1 переслан
        Assert.Equal(ChannelKind.Steam, t.RouteOf(B)!.Value.Kind);
        Assert.Equal(2, sa.SentFrames);

        // Lidgren поднялся, Steam оборвался: до срока повтора Lidgren не пробуется — кадр теряется в Steam...
        net.Heal(ChannelKind.Lidgren, A, B);
        net.Break(ChannelKind.Steam, A, B);
        now += TimeSpan.FromSeconds(5);
        t.Send(B, [3]);
        t.Send(B, [4]);
        Assert.Equal(ChannelKind.Steam, t.RouteOf(B)!.Value.Kind);
        // ...после срока — снова Lidgren, застрявшее в Steam переслано им.
        now += t.RetryDown;
        t.Send(B, [5]);
        Assert.Equal(ChannelKind.Lidgren, t.RouteOf(B)!.Value.Kind);
        Assert.Equal(2, la.SentFrames);   // кадр 3 (застрял в Steam) и кадр 5; кадр 4 потерян — пути не было
    }

    [Fact]
    public void ChannelAddedLaterLearnsAddressesHeardBefore()
    {
        var sa = net.Add(ChannelKind.Steam, A);
        var t = new MultiTransport(A, [sa], () => now, Log("A"));
        t.Learn(B, [new NodeAddress(ChannelKind.Lidgren, "n" + B), NodeAddress.Steam(B)]);
        Assert.Single(t.KnownOf(B));
        t.AddChannel(net.Add(ChannelKind.Lidgren, A), 0);
        Assert.Equal(ChannelKind.Lidgren, t.KnownOf(B)[0].Kind);
        Assert.Equal(2, t.LocalAddresses.Count);
    }

    [Fact]
    public void SteamAddressOfAnotherIdentityIsIgnored()
    {
        var t = new MultiTransport(A, [net.Add(ChannelKind.Steam, A)], () => now, Log("A"));
        t.Learn(B, [NodeAddress.Steam(C)]);   // Hello пира B не может направить наши кадры пиру C
        Assert.Empty(t.KnownOf(B));
    }

    [Fact]
    public void JoinPointMatchesThePlayersKindOfConnection()
    {
        string[] joins = ["STEAM_1:0:12345", "192.0.2.8:27015", "26.10.0.5:27015"];
        Assert.Equal("STEAM_1:0:12345", JoinPoints.Pick(joins, playerViaSteam: true, null));
        Assert.Equal("192.0.2.8:27015", JoinPoints.Pick(joins, false, IPAddress.Parse("192.0.2.20")));
        Assert.Equal("26.10.0.5:27015", JoinPoints.Pick(joins, false, IPAddress.Parse("26.10.3.7")));   // виртуальная сеть
        Assert.Equal("192.0.2.8:27015", JoinPoints.Pick(joins, false, null));
        // Нужного вида у цели нет — любой её адрес.
        Assert.Equal("10.0.0.1:27015", JoinPoints.Pick(["10.0.0.1:27015"], true, null));
        Assert.Equal("STEAM_1:0:1", JoinPoints.Pick(["STEAM_1:0:1"], false, IPAddress.Loopback));
        Assert.Null(JoinPoints.Pick([], false, null));
        Assert.Equal("127.0.0.1:27016", JoinPoints.Pick(["192.0.2.8:27016", "127.0.0.1:27016"], false, IPAddress.Loopback));

        var map = new Dictionary<ushort, IReadOnlyList<string>> { [2] = joins, [3] = [] };
        var back = JoinPoints.Decode(JoinPoints.Encode(map));
        Assert.Equal(joins, back[2]);
        Assert.Empty(back[3]);
    }

    [Fact]
    public void SealRejectsWrongKeyAndWrongParties()
    {
        using var seal = new FrameSeal(Key.ChannelKey());
        using var other = new FrameSeal(CampaignKey.Create().ChannelKey());
        byte[] plain = [1, 2, 3, 4];
        byte[] sealedFrame = seal.Seal(FrameSeal.Aad(1, A, B), plain);
        Assert.Equal(plain, seal.Open(FrameSeal.Aad(1, A, B), sealedFrame));
        Assert.Null(other.Open(FrameSeal.Aad(1, A, B), sealedFrame));   // чужая кампания
        Assert.Null(seal.Open(FrameSeal.Aad(1, C, B), sealedFrame));    // выдать за другого отправителя
        Assert.Null(seal.Open(FrameSeal.Aad(1, A, C), sealedFrame));    // переадресовать
        sealedFrame[^1] ^= 1;
        Assert.Null(seal.Open(FrameSeal.Aad(1, A, B), sealedFrame));    // испорчен
        Assert.NotEqual(Key.ChannelKey(), CampaignKey.Create().ChannelKey());
        Assert.Equal(Key.ChannelKey(), CampaignKey.FromHex("00112233445566778899aabbccddeeff")!.ChannelKey());
    }

    /// <summary>Настоящий Lidgren игры на 127.0.0.1: набор по «ip:порт», личность из приветствия, рукопожатие узлов, Heartbeat.</summary>
    [Fact]
    public void LidgrenLoopbackHandshakeAndForeignKeyRefused()
    {
        if (!FrameSeal.Supported) { output.WriteLine("AES-GCM unsupported here — skipped"); return; }
        var clock = Stopwatch.StartNew();
        LidgrenChannel Chan(ulong id, CampaignKey key, string label) => new(id, key.ChannelKey(), 0, Log(label), IPAddress.Loopback);
        var ca = Chan(A, Key, "lidgren A");
        var cb = Chan(B, Key, "lidgren B");
        var cc = Chan(C, CampaignKey.Create(), "lidgren C");
        var ta = new MultiTransport(A, [ca], () => clock.Elapsed, Log("A"));
        var tb = new MultiTransport(B, [cb], () => clock.Elapsed, Log("B"));
        var tc = new MultiTransport(C, [cc], () => clock.Elapsed, Log("C"));
        try
        {
            var hello = new HelloBody("1.15.38.1", "0.5.0", "h", [], NodeRole.ShardHost, 1);
            var a = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Key), Self = hello }, ta, Log("node A"))
            {
                HeartbeatSource = () => new HeartbeatBody(1, ShardState.Hot, 1, "x", 0, 0, 0),
            };
            var b = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Key), Self = hello with { ShardId = 2 } }, tb, Log("node B"))
            {
                HeartbeatSource = () => new HeartbeatBody(2, ShardState.Hot, 1, "x", 0, 0, 0),
            };
            var c = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Key), Self = hello with { ShardId = 3 } }, tc, Log("node C"));

            var bAddr = cb.LocalAddresses.Single();
            Assert.Equal(IPAddress.Loopback, bAddr.IpEndPoint!.Address);
            a.ConnectAddress(bAddr);
            c.ConnectAddress(bAddr);
            var deadline = clock.Elapsed + TimeSpan.FromSeconds(15);
            while (clock.Elapsed < deadline && !(a.Peers.TryGetValue(B, out var pb) && pb.Status == PeerStatus.Ready && b.Peers.TryGetValue(A, out var pa) && pa.LastHeartbeat is not null))
            {
                a.Tick(clock.Elapsed);
                b.Tick(clock.Elapsed);
                c.Tick(clock.Elapsed);
                Thread.Sleep(10);
            }
            Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
            Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
            Assert.NotNull(b.Peers[A].LastHeartbeat);
            Assert.Equal(ChannelKind.Lidgren, tb.RouteOf(A)!.Value.Kind);
            // Чужой ключ кампании: соединение отклонено в приветствии, узел C так и не узнал B.
            Assert.False(c.Peers.ContainsKey(B));
            Assert.False(b.Peers.ContainsKey(C));
            Assert.Contains(logs, l => l.Contains("[lidgren B]") && l.Contains("refused") && l.Contains("campaign key mismatch"));
        }
        finally
        {
            ta.Dispose();
            tb.Dispose();
            tc.Dispose();
        }
    }
}
