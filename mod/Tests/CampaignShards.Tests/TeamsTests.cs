// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Видимость команд на карте (J72, CLAUDE.md SV17): хвост Heartbeat (номер локации, флаг терминала) — туда-обратно и со старым
// форматом; список TeamSighting из узла координатора; правило «у обеих команд»; кадр Teams — туда-обратно и отказ на мусоре.
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class TeamsTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    private readonly InMemoryNetwork net = new();
    private TimeSpan now = TimeSpan.Zero;

    private CoordinatorNode Shard(ulong id, ushort shard, int location, bool terminal)
    {
        var hello = new HelloBody("1.15.34.1", "0.2.0", "A1B2C3", ["hash"], NodeRole.ShardHost, shard);
        var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = hello }, net.Join(id),
            msg => output.WriteLine($"[shard {shard}] {msg}"));
        node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, $"location-{location}", 0, 0, 0, location, terminal);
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
    public void Heartbeat_LocationAndTerminal_RoundTrip()
    {
        var hb = new HeartbeatBody(3, ShardState.Hot, 2, "Outpost", 10, 7, 99, 42, true);
        Assert.Equal(hb, HeartbeatBody.Decode(hb.Encode()));
        var none = hb with { LocationIndex = -1, Terminal = false };
        Assert.Equal(none, HeartbeatBody.Decode(none.Encode()));
    }

    [Fact]
    public void Heartbeat_OldFormatWithoutTail_DecodesAsUnknown()
    {
        var hb = new HeartbeatBody(3, ShardState.Hot, 2, "Outpost", 10, 7, 99, 42, true);
        byte[] full = hb.Encode();
        // хвост J72: U32 номер локации + U8 терминал; хвост J104: U8 число точек входа (0); хвост J109: U16 длина имени (0) + U8 число имён (0); хвост J111: U8 число соседей (0)
        byte[] old = full[..^10];
        var decoded = HeartbeatBody.Decode(old);
        Assert.Equal(-1, decoded.LocationIndex);
        Assert.False(decoded.Terminal);
        Assert.Equal(hb with { LocationIndex = -1, Terminal = false }, decoded);
    }

    [Fact]
    public void Heartbeat_HalfTail_IsMalformed()
    {
        byte[] full = new HeartbeatBody(3, ShardState.Hot, 2, "Outpost", 10, 7, 99, 42, true).Encode();
        Assert.Throws<MalformedFrameException>(() => HeartbeatBody.Decode(full[..^2]));   // ^1 — формат протокола 4–5, он законен
    }

    [Fact]
    public void FromPeers_OtherShardsFromHeartbeat_NotOwn()
    {
        var a = Shard(A, 1, 5, true);
        var b = Shard(B, 2, 8, true);
        var c = Shard(C, 3, 11, false);
        a.Connect(B);
        a.Connect(C);
        Run(12, a, b, c);

        var known = TeamSighting.FromPeers(a.Peers.Values, ownShard: 1);
        Assert.Equal([new TeamSighting(2, 8, "location-8", true), new TeamSighting(3, 11, "location-11", false)], known);
        Assert.DoesNotContain(TeamSighting.FromPeers(b.Peers.Values, ownShard: 2), s => s.Shard == 2);
    }

    [Fact]
    public void Visible_OnlyWhenBothCrewsHaveTerminal()
    {
        List<TeamSighting> known = [new(2, 8, "Outpost", true), new(3, 11, "Colony", false), new(1, 5, "Own", true)];

        Assert.Empty(TeamSighting.Visible(ownTerminal: false, known, ownShard: 1));
        var visible = TeamSighting.Visible(ownTerminal: true, known, ownShard: 1);
        Assert.Equal([new TeamSighting(2, 8, "Outpost", true)], visible);
        Assert.Equal("shard 2 — Outpost", visible[0].Line);
        Assert.Equal("shard 4 — ?", new TeamSighting(4, -1, "", true).Line);
    }

    [Fact]
    public void Frame_RoundTrip_AndRejectsGarbage()
    {
        List<TeamSighting> list = [new(2, 8, "Outpost", true), new(3, -1, "", true)];
        Assert.Equal(list, TeamSighting.Decode(TeamSighting.Encode(list)));
        Assert.Empty(TeamSighting.Decode(TeamSighting.Encode([])));

        byte[] good = TeamSighting.Encode(list);
        Assert.Throws<MalformedFrameException>(() => TeamSighting.Decode(good[..^1]));
        Assert.Throws<MalformedFrameException>(() => TeamSighting.Decode([.. good, 0]));
        Assert.Throws<MalformedFrameException>(() => TeamSighting.Decode([0xFF, 0xFF]));   // 65535 > Max

        var many = Enumerable.Range(1, TeamSighting.Max + 10).Select(i => new TeamSighting((ushort)i, i, "", true)).ToList();
        Assert.Equal(TeamSighting.Max, TeamSighting.Decode(TeamSighting.Encode(many)).Count);
    }
}
