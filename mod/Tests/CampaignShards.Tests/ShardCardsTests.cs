// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Переход между шардами без ввода (J109, CLAUDE.md PE48, KO69): хвост Heartbeat (имя сервера, игроки) — туда-обратно, старый
// формат, предел; карточки шардов из узла хоста; кадр ShardCards и строка TransferStatusNet.Shards — туда-обратно и отказ на мусоре;
// кнопки строки шарда (MoveChoice); запомненные хосты кампании (PeerBook).
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class ShardCardsTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    private readonly InMemoryNetwork net = new();
    private TimeSpan now = TimeSpan.Zero;

    private CoordinatorNode Shard(ulong id, ushort shard, string name, string[] players, string[] joins, bool linkNeighbours = false)
    {
        var hello = new HelloBody("1.15.38.1", "0.8.0", "A1B2C3", ["hash"], NodeRole.ShardHost, shard);
        var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = hello, LinkNeighbours = linkNeighbours }, net.Join(id),
            msg => output.WriteLine($"[shard {shard}] {msg}"));
        node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, (ushort)players.Length, $"location-{shard}", 0, 0, 0, shard, true)
        {
            Joins = joins,
            Name = name,
            PlayerNames = players,
        };
        return node;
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
    public void Heartbeat_NameAndPlayers_RoundTrip()
    {
        var hb = new HeartbeatBody(3, ShardState.Hot, 2, "Outpost", 10, 7, 99, 42, true)
        {
            Joins = ["192.0.2.8:27015"],
            Name = "Humpback — шард 3",
            PlayerNames = ["Вася", "Petya"],
        };
        var back = HeartbeatBody.Decode(hb.Encode());
        Assert.Equal(hb.Name, back.Name);
        Assert.Equal(hb.PlayerNames, back.PlayerNames);
        Assert.Equal(hb.Joins, back.Joins);
        var plain = new HeartbeatBody(3, ShardState.Hot, 2, "Outpost", 10, 7, 99, 42, true);
        Assert.Equal(plain, HeartbeatBody.Decode(plain.Encode()));
    }

    [Fact]
    public void Heartbeat_Protocol8WithoutNames_DecodesEmpty()
    {
        // Протокол 6–8: хвост кончается на точках входа.
        var w = new WireWriter();
        w.U16(2); w.U8((byte)ShardState.Hot); w.U16(3); w.Str("x"); w.U8(1); w.U16(2); w.U32(3); w.U32(7); w.U8(1);
        w.U8(1); w.Str("STEAM_1:0:1");
        var hb = HeartbeatBody.Decode(w.ToArray());
        Assert.Equal("", hb.Name);
        Assert.Empty(hb.PlayerNames);
        Assert.Equal(["STEAM_1:0:1"], hb.Joins);
    }

    [Fact]
    public void Heartbeat_TooManyNames_IsMalformed()
    {
        var w = new WireWriter();
        w.U16(2); w.U8((byte)ShardState.Hot); w.U16(3); w.Str("x"); w.U8(1); w.U16(2); w.U32(3); w.U32(7); w.U8(1);
        w.U8(0); w.Str("name"); w.U8(HeartbeatBody.MaxPlayerNames + 1);
        for (int i = 0; i <= HeartbeatBody.MaxPlayerNames; i++) { w.Str("p" + i); }
        Assert.Throws<MalformedFrameException>(() => HeartbeatBody.Decode(w.ToArray()));
    }

    [Fact]
    public void FromPeers_CardsOfOtherShards_WithNameAndPlayers()
    {
        var a = Shard(A, 1, "Alpha", ["Host"], ["STEAM_1:0:1"]);
        var b = Shard(B, 2, "Bravo", ["Вася", "Петя"], ["192.0.2.8:27015"]);
        var c = Shard(C, 3, "Charlie", [], []);
        a.Connect(B);
        a.Connect(C);
        Run(12, a, b, c);

        var cards = ShardCard.FromPeers(a.Peers.Values, ownShard: 1);
        Assert.Equal(
            [
                new ShardCard(2, ShardState.Hot, 2, "location-2", "Bravo", "Вася, Петя", Reachable: true),
                new ShardCard(3, ShardState.Hot, 0, "location-3", "Charlie", "", Reachable: false),   // нет точек входа
            ],
            cards);
        Assert.DoesNotContain(ShardCard.FromPeers(b.Peers.Values, ownShard: 2), x => x.Shard == 2);
    }

    [Fact]
    public void Cards_FrameAndStatusString_RoundTrip()
    {
        List<ShardCard> cards =
        [
            new(2, ShardState.Hot, 2, "Outpost", "Bravo", "Вася, Петя"),
            new(5, ShardState.Cold, 0, "", "", "", Reachable: false),
        ];
        Assert.Equal(cards, ShardCard.Decode(ShardCard.Encode(cards)));
        Assert.Equal(cards, ShardCard.Unpack(ShardCard.Pack(cards)));
        // Табы и переводы строк в имени не ломают строку статуса.
        var odd = new ShardCard(7, ShardState.Hot, 1, "a\tb", "x\ny", "p\r");
        Assert.Equal(odd with { Location = "a b", Name = "x y", PlayerNames = "p " }, Assert.Single(ShardCard.Unpack(ShardCard.Pack([odd]))));
        Assert.Empty(ShardCard.Unpack(null));
        Assert.Empty(ShardCard.Unpack("garbage\n0\t1\t1\ta\tb\tc\t1\n2\t1"));   // мусор, шард 0, мало полей — пропуск
    }

    [Fact]
    public void Cards_FrameGarbage_IsMalformed()
    {
        var w = new WireWriter();
        w.U16(ShardCard.Max + 1);
        Assert.Throws<MalformedFrameException>(() => ShardCard.Decode(w.ToArray()));
        byte[] ok = ShardCard.Encode([new ShardCard(2, ShardState.Hot, 1, "x", "y", "z")]);
        Assert.Throws<MalformedFrameException>(() => ShardCard.Decode([.. ok, 0]));
    }

    [Fact]
    public void MoveChoice_ButtonsFollowRoundAndOutpost()
    {
        var card = new ShardCard(2, ShardState.Hot, 1, "Outpost", "Bravo", "Вася");
        Assert.Equal(MoveActions.Now, MoveChoice.For(card, roundRunning: false, canLeaveNow: false, pending: 0));
        Assert.Equal(MoveActions.AtRoundEnd, MoveChoice.For(card, roundRunning: true, canLeaveNow: false, pending: 0));
        Assert.Equal(MoveActions.AtRoundEnd | MoveActions.LeaveNow, MoveChoice.For(card, roundRunning: true, canLeaveNow: true, pending: 0));
        Assert.Equal(MoveActions.Cancel, MoveChoice.For(card, roundRunning: true, canLeaveNow: true, pending: 2));
        Assert.Equal(MoveActions.AtRoundEnd, MoveChoice.For(card, roundRunning: true, canLeaveNow: false, pending: 3));   // в другой — заменить просьбу
        Assert.Equal(MoveActions.None, MoveChoice.For(card with { Reachable = false }, roundRunning: false, canLeaveNow: true, pending: 0));
        Assert.Equal(MoveActions.Cancel, MoveChoice.For(card with { Reachable = false }, roundRunning: true, canLeaveNow: false, pending: 2));
    }

    [Fact]
    public void NoRoute_RefusedBeforeTransfer_SameConditionAsGreyLine()
    {
        // J111 (Q121): цель на связи, но адреса для вида связи игрока нет — отказ сразу, код noroute (а не тихое ожидание).
        Assert.Equal(MoveRefusal.NoRoute, MoveRefusal.Check(to: 3, self: 1, connected: true, route: false));
        Assert.Null(MoveRefusal.Check(to: 2, self: 1, connected: true, route: true));
        Assert.Equal(MoveRefusal.Offline, MoveRefusal.Check(to: 3, self: 1, connected: false, route: false));   // не на связи — прежний отказ
        Assert.Equal(MoveRefusal.Self, MoveRefusal.Check(to: 1, self: 1, connected: true, route: true));
        Assert.Equal(MoveRefusal.Self, MoveRefusal.Check(to: 0, self: 1, connected: true, route: true));
        // Код доходит до окна игрока как есть (не сворачивается в failed).
        Assert.Equal((MoveRefusal.NoRoute, (ushort)3), MoveRefusal.Unpack(MoveRefusal.Pack(MoveRefusal.NoRoute, 3)));
        // Серая строка того же шарда: Charlie без точек входа — Reachable=false, кнопки нет; отказ — тем же условием.
        var a = Shard(A, 1, "Alpha", ["Host"], ["STEAM_1:0:1"]);
        var c = Shard(C, 3, "Charlie", [], []);
        a.Connect(C);
        Run(12, a, c);
        var charlie = Assert.Single(ShardCard.FromPeers(a.Peers.Values, ownShard: 1));
        Assert.False(charlie.Reachable);
        Assert.Equal(MoveActions.None, MoveChoice.For(charlie, roundRunning: false, canLeaveNow: true, pending: 0));
        Assert.Equal(MoveRefusal.NoRoute, MoveRefusal.Check(charlie.Shard, 1, connected: true, route: charlie.Reachable));
    }

    [Fact]
    public void HiddenShard_VisibleToNeighboursThroughThird()
    {
        // J111 (KO71): B и C не в списке Steam и не в одной ЛВС — оба знают только A. A раздаёт соседей в Heartbeat ->
        // B и C связываются сами, видят друг друга карточкой, переход между ними возможен.
        var a = Shard(A, 1, "Alpha", ["Host"], ["STEAM_1:0:1"], linkNeighbours: true);
        var b = Shard(B, 2, "Bravo", ["Вася"], ["STEAM_1:0:2"], linkNeighbours: true);
        var c = Shard(C, 3, "Charlie", ["Петя"], ["192.168.7.20:27015"], linkNeighbours: true);
        b.Connect(A);
        c.Connect(A);
        Run(30, a, b, c);

        Assert.Equal(PeerStatus.Ready, b.Peers[C].Status);
        Assert.Equal(PeerStatus.Ready, c.Peers[B].Status);
        Assert.Contains(ShardCard.FromPeers(b.Peers.Values, ownShard: 2), x => x.Shard == 3 && x.Name == "Charlie" && x.Reachable);
        Assert.Contains(ShardCard.FromPeers(c.Peers.Values, ownShard: 3), x => x.Shard == 2 && x.Name == "Bravo" && x.Reachable);
        // Соседи едут в Heartbeat: у B в последнем Heartbeat от A — C (сам получатель не повторяется).
        Assert.Equal([C], b.Peers[A].LastHeartbeat!.Neighbours.Select(n => n.Id));
    }

    [Fact]
    public void Neighbours_OffByDefault_HeartbeatTailRoundTrip()
    {
        var a = Shard(A, 1, "Alpha", [], ["STEAM_1:0:1"]);
        var b = Shard(B, 2, "Bravo", [], []);
        var c = Shard(C, 3, "Charlie", [], []);
        b.Connect(A);
        c.Connect(A);
        Run(30, a, b, c);
        Assert.False(b.Peers.ContainsKey(C));   // без LinkNeighbours — только явные Connect, как прежде

        Assert.True(NodeAddress.TryParse("lidgren:192.168.7.20:27571", out var lan));
        var hb = new HeartbeatBody(1, ShardState.Hot, 1, "x", 0, 0, 0)
        {
            Neighbours = [new Neighbour(B, [NodeAddress.Steam(B)]), new Neighbour(C, [lan, NodeAddress.Steam(C)])],
        };
        var back = HeartbeatBody.Decode(hb.Encode());
        Assert.Equal(hb.Neighbours, back.Neighbours);
        // Протокол 9 (без хвоста соседей) читается как «соседей нет».
        var plain = new HeartbeatBody(1, ShardState.Hot, 1, "x", 0, 0, 0) { Name = "n" };
        byte[] p9 = plain.Encode()[..^1];
        Assert.Empty(HeartbeatBody.Decode(p9).Neighbours);
        // Предел соседей.
        var w = new WireWriter();
        w.U16(2); w.U8((byte)ShardState.Hot); w.U16(3); w.Str("x"); w.U8(1); w.U16(2); w.U32(3); w.U32(7); w.U8(1);
        w.U8(0); w.Str(""); w.U8(0); w.U8(HeartbeatBody.MaxNeighbours + 1);
        Assert.Throws<MalformedFrameException>(() => HeartbeatBody.Decode(w.ToArray()));
    }

    [Fact]
    public void SteamJoin_IsHostNodeId()
    {
        // J111: игрок запоминает хоста своего шарда по точке входа P2P (ShardStatus.Joins) — «STEAM_1:Y:Z» -> SteamID64.
        Assert.Equal(76561198000000001UL, JoinPoints.SteamIdOf("STEAM_1:1:19867136"));
        Assert.Equal(76561198000000002UL, JoinPoints.SteamIdOf("STEAM_1:0:19867137"));
        Assert.Null(JoinPoints.SteamIdOf("192.0.2.8:27015"));
        Assert.Null(JoinPoints.SteamIdOf("STEAM_1:2:5"));
        Assert.Null(JoinPoints.SteamIdOf("STEAM_1:0:-5"));
        Assert.Null(JoinPoints.SteamIdOf("STEAM_1:0"));
    }

    [Fact]
    public void PeerBook_RemembersFreshFirst_NoBus_Capped()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cs_peerbook_" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, PeerBook.FileName(0x6b0c8f6e2f4a4a51));
        try
        {
            Assert.Empty(PeerBook.Load(path));
            Assert.True(NodeAddress.TryParse("lidgren:192.0.2.8:27100", out var lan));
            var steam = NodeAddress.Steam(B);
            Assert.True(NodeAddress.TryParse("bus:2", out var bus));
            Assert.True(PeerBook.Remember(path, B, [lan, steam, bus]));
            Assert.Equal([(B, lan), (B, steam)], PeerBook.Load(path));
            Assert.False(PeerBook.Remember(path, B, [lan, steam]));   // ничего нового — файл не трогаем

            Assert.True(PeerBook.Remember(path, C, [NodeAddress.Steam(C)]));
            Assert.Equal([(C, NodeAddress.Steam(C)), (B, lan), (B, steam)], PeerBook.Load(path));

            File.AppendAllLines(path, ["мусор", "0 steam:1", "5 bus:3"]);
            Assert.Equal(3, PeerBook.Load(path).Count);

            const ulong Base = 76561198100000000;
            for (ulong p = 1; p <= PeerBook.Max + 5; p++) { PeerBook.Remember(path, Base + p, [NodeAddress.Steam(Base + p)]); }
            var all = PeerBook.Load(path);
            Assert.Equal(PeerBook.Max, all.Count);
            Assert.Equal(Base + PeerBook.Max + 5, all[0].Peer);
        }
        finally
        {
            if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); }
        }
    }
}
