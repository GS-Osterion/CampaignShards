// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Общая часть окна мода и команд F3 (J60, PL12): то, что окно показывает и что разбирает из ввода, — без игры и GUI.
// Узлы — через транспорт-заглушку, как в CoordinatorTests.
using CampaignShards.Coordinator;
using Xunit;

namespace CampaignShards.Tests;

public sealed class ModPanelTests
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003, P = 76561198000000009;
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    private readonly InMemoryNetwork net = new();
    private TimeSpan now = TimeSpan.Zero;

    private CoordinatorNode Node(ulong id, NodeRole role, ushort shard)
    {
        var node = new CoordinatorNode(
            new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = new HelloBody("1.15.34.1", "0.3.0", "A1", ["h"], role, shard) },
            net.Join(id), _ => { });
        if (role == NodeRole.ShardHost)
        {
            node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 3, $"location-{shard}", 10, 0, 0);
        }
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

    [Theory]
    [InlineData("76561198000000001", true, 76561198000000001UL)]
    [InlineData("  76561198000000001 ", true, 76561198000000001UL)]
    [InlineData("0", false, 0UL)]
    [InlineData("-5", false, 0UL)]
    [InlineData("abc", false, 0UL)]
    [InlineData("", false, 0UL)]
    [InlineData(null, false, 0UL)]
    public void SteamId_ParsedLikeConnectCommand(string? text, bool ok, ulong id)
    {
        Assert.Equal(ok, ModPanel.TryParseSteamId(text, out ulong got));
        if (ok) { Assert.Equal(id, got); }
    }

    [Theory]
    [InlineData("2", true, (ushort)2)]
    [InlineData(" 3 ", true, (ushort)3)]
    [InlineData("65536", false, (ushort)0)]
    [InlineData("x", false, (ushort)0)]
    [InlineData("+2", false, (ushort)0)]
    public void Shard_ParsedLikeTransferCommand(string text, bool ok, ushort shard)
    {
        Assert.Equal(ok, ModPanel.TryParseShard(text, out ushort got));
        if (ok) { Assert.Equal(shard, got); }
    }

    [Fact]
    public void FindFingerprint_ArgumentOrCurrentCampaign()
    {
        Assert.Equal(0x0123456789abcdefUL, ModPanel.FindFingerprint(["0123456789abcdef"], 42));
        Assert.Equal(42UL, ModPanel.FindFingerprint([], 42));
        Assert.Equal(42UL, ModPanel.FindFingerprint(["not-hex"], 42));
        Assert.Equal(0UL, ModPanel.FindFingerprint([], 0));
    }

    [Fact]
    public void FoundHost_LineIsTheOldFindOutput_AndConnectTakesItsSteamId()
    {
        var h = new FoundHost("Typhon 0002", "76561198000000002", "1", "8");
        Assert.Equal("  'Typhon 0002' host 76561198000000002, players 1/8 -> shards_connect 76561198000000002", h.Line);
        Assert.Equal(B, h.SteamId);
        Assert.Null(new FoundHost("x", "not-a-steamid", "0", "8").SteamId);
    }

    [Fact]
    public void Campaign_ShowsFingerprintShardRole()
    {
        Assert.Equal($"campaign {CampaignKey.Hex(Campaign.Fingerprint)}, shard 2, role host", ModPanel.Campaign(Campaign.Fingerprint, 2, host: true));
        Assert.EndsWith("role player", ModPanel.Campaign(Campaign.Fingerprint, 1, host: false));
        Assert.StartsWith("not in a shard", ModPanel.Campaign(0, 0, host: false));
    }

    [Fact]
    public void NotPermitted_IsTheVanillaConsoleRefusal()
    {
        // gh:Barotrauma/BarotraumaShared/SharedSource/DebugConsole.cs:2840 — ThrowError($"You're not permitted to use the command \"{firstCommand}\"!")
        Assert.Equal("You're not permitted to use the command \"shards_transfer\"!", ModPanel.NotPermitted("shards_transfer"));
    }

    [Fact]
    public void Status_WithoutNode_AndWithPeers()
    {
        Assert.Equal(["coordinator not started (use shards_connect)"], ModPanel.Status(null));

        var a = Node(A, NodeRole.ShardHost, 1);
        var b = Node(B, NodeRole.ShardHost, 2);
        a.Connect(B);
        Run(12, a, b);
        var lines = ModPanel.Status(a);
        Assert.StartsWith($"node {A} role=ShardHost shard=1 campaign {CampaignKey.Hex(Campaign.Fingerprint)}", lines[0]);
        Assert.Single(lines, l => l.StartsWith($"  peer {B}: Ready") && l.Contains("heartbeats="));
    }

    [Fact]
    public void TransferTargets_ReadyShardHostsExceptOwn_SortedWithHeartbeat()
    {
        var a = Node(A, NodeRole.ShardHost, 1);
        var b = Node(B, NodeRole.ShardHost, 3);
        var c = Node(C, NodeRole.ShardHost, 2);
        var p = Node(P, NodeRole.Player, 0);
        p.Connect(A);
        p.Connect(B);
        p.Connect(C);
        Run(12, a, b, c, p);

        Assert.Empty(ModPanel.TransferTargets(null, 1));
        // Игрок в шарде 1: цели — 2 и 3, по номеру; игрок-узел целью не бывает.
        var targets = ModPanel.TransferTargets(p, ownShard: 1);
        Assert.Equal([(ushort)2, (ushort)3], targets.Select(t => t.Shard));
        Assert.Equal("shard 2: Hot, players 3, location-2", targets[0].Line);

        // Недоступный шард (нет heartbeat) — не цель.
        net.Cut(B);
        Run(25, a, b, c, p);
        Assert.Equal([(ushort)2], ModPanel.TransferTargets(p, ownShard: 1).Select(t => t.Shard));
    }

    [Fact]
    public void Journal_PlayerAndHost_SameLines()
    {
        var a = Node(A, NodeRole.ShardHost, 1);
        var ledger = new LedgerService(a, 1, _ => { });
        var host = ModPanel.Journal(ledger, hostReady: false).ToList();
        Assert.StartsWith("journal: caught up=False, ready=False, delivered=", host[0]);
        Assert.Contains("reconciler", host[0]);
        Assert.StartsWith("  common bank 0", host[1]);

        var p = Node(P, NodeRole.Player, 0);
        var player = ModPanel.Journal(new LedgerService(p, 1, _ => { }), hostReady: null).ToList();
        Assert.StartsWith("journal (player): caught up=", player[0]);
        Assert.DoesNotContain("ready=", player[0]);
    }

    [Fact]
    public void Recent_KeepsLastLinesOfTheModLog()
    {
        for (int i = 0; i < ModPanel.RecentCapacity + 5; i++) { ModPanel.Remember($"line {i}"); }
        var recent = ModPanel.Recent();
        Assert.Equal(ModPanel.RecentCapacity, recent.Count);
        Assert.Equal($"line {ModPanel.RecentCapacity + 4}", recent[^1]);
    }
}
