// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Заявки неповторяемых событий без игры (Q38, CLAUDE.md SH63, ИЗМЕНЕНИЯ J96): EventClaims (повторы, сейв, уровни)
// и путь через журнал (LedgerService): заявка доходит до другого шарда, автору не возвращается, хеш состояния не меняется.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class EventClaimTests(ITestOutputHelper output)
{
    [Fact]
    public void Claims_RepeatIsIgnored_InvalidIsRejected()
    {
        var c = new EventClaims();
        ushort lv = EventClaims.LocationLevel(12);
        Assert.True(c.Add(lv, EventClaims.ForEvent("abandonedoutpost_hostages")));
        Assert.False(c.Add(lv, EventClaims.ForEvent("abandonedoutpost_hostages")));
        Assert.True(c.Add(EventClaims.LocationLevel(13), EventClaims.ForEvent("abandonedoutpost_hostages")));
        Assert.True(c.Add(lv, EventClaims.ForSet("outpostevents")));
        Assert.False(c.Add(lv, "event:"));
        Assert.False(c.Add(lv, "monster:crawler"));
        Assert.False(c.Add(lv, "set:" + new string('x', 300)));
        Assert.Equal(3, c.Count);
        Assert.Equal(2, c.Kept.Count);          // в сейв — только «event:»; «set:» ваниль сама снимает шагом мира
    }

    [Fact]
    public void Levels_LocationAndConnection_Decode()
    {
        Assert.Equal((false, 5), EventClaims.Decode(EventClaims.LocationLevel(5)));
        Assert.Equal((true, 5), EventClaims.Decode(EventClaims.ConnectionLevel(5)));
        Assert.NotEqual(EventClaims.LocationLevel(5), EventClaims.ConnectionLevel(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => EventClaims.ConnectionLevel(0x8000));
    }

    [Fact]
    public void Save_RoundTrips_AndVanillaSaveGivesNothing()
    {
        var c = new EventClaims();
        c.Add(EventClaims.ConnectionLevel(3), EventClaims.ForEvent("wreck_survivor"));
        c.Add(EventClaims.LocationLevel(4), EventClaims.ForSet("outpostevents"));
        var mode = new XElement("MultiPlayerCampaign", new XElement("Map"), c.ToXml());
        var back = EventClaims.FromSave(mode);
        Assert.Equal(1, back.Count);
        Assert.True(back.Has(EventClaims.ConnectionLevel(3), "event:wreck_survivor"));
        Assert.Equal(0, EventClaims.FromSave(new XElement("MultiPlayerCampaign", new XElement("Map"))).Count);
        Assert.Equal(0, EventClaims.FromSave(null).Count);
    }

    [Fact]
    public void Kept_IsBounded()
    {
        var c = new EventClaims();
        for (int i = 0; i < EventClaims.MaxKept + 10; i++) { c.Add(EventClaims.LocationLevel(1), EventClaims.ForEvent("e" + i)); }
        Assert.Equal(EventClaims.MaxKept, c.Kept.Count);
        Assert.Equal("event:e10", c.Kept[0].Claim);
    }

    [Fact]
    public void ThroughLedger_OtherShardGetsTheClaim_AuthorDoesNot()
    {
        var campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;
        var net = new InMemoryNetwork();
        var t = TimeSpan.Zero;
        ulong epoch = 1_800_000_000;
        (CoordinatorNode node, LedgerService svc, List<(ushort, string, ushort)> got) Make(ulong id, ushort shard)
        {
            var hello = new HelloBody("1.15.34.1", "0.5.0", "A1B2C3", ["hash-vanilla", "hash-campaignshards"], NodeRole.ShardHost, shard);
            ulong e = epoch++;
            var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(campaign), Self = hello, SeqEpoch = e }, net.Join(id), m => output.WriteLine($"[{shard}] {m}"));
            var svc = new LedgerService(node, e, m => output.WriteLine($"[{shard}] {m}"), new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2) });
            node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, $"location-{shard}", 10, 0, 0);
            svc.IsHot = () => true;
            var got = new List<(ushort, string, ushort)>();
            svc.ClaimReceived += (l, c, s) => got.Add((l, c, s));
            return (node, svc, got);
        }
        var a = Make(76561198000000001, 1);
        Assert.True(a.svc.Genesis(10000));
        var b = Make(76561198000000002, 2);
        b.node.Connect(76561198000000001);
        void Run(double sec) { var end = t + TimeSpan.FromSeconds(sec); while (t < end) { foreach (var x in new[] { a, b }) { x.node.Tick(t); x.svc.Tick(t); } t += TimeSpan.FromSeconds(0.5); } }
        Run(30);
        ulong hash = a.svc.State.Hash();
        ushort lv = EventClaims.ConnectionLevel(7);
        a.svc.SendClaim(lv, EventClaims.ForEvent("wreck_survivor"));
        Run(3);
        Assert.Equal((lv, "event:wreck_survivor", (ushort)1), Assert.Single(b.got));
        Assert.Empty(a.got);
        Assert.Equal(hash, a.svc.State.Hash());
        Assert.Equal(a.svc.State.Hash(), b.svc.State.Hash());
    }
}
