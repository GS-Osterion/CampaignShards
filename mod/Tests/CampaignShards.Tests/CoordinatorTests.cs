// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Этап 2 без окна: два «шарда» (два узла координатора) в одном процессе через транспорт-заглушку.
// Проверяется: рукопожатие, heartbeat, пропуск трёх heartbeat = шард недоступен, возврат, отказы.
// Лог узлов виден в `dotnet test --logger "console;verbosity=detailed"`.
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class CoordinatorTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    private readonly InMemoryNetwork net = new();
    private TimeSpan now = TimeSpan.Zero;

    private static HelloBody Hello(ushort shard, string mod = "0.2.0") =>
        new("1.15.34.1", mod, "A1B2C3", ["hash-vanilla", "hash-campaignshards"], NodeRole.ShardHost, shard);

    private CoordinatorNode Shard(ulong id, ushort shard, string mod = "0.2.0", ICampaignProof? campaign = null)
    {
        string label = $"shard {shard}";
        var node = new CoordinatorNode(
            new NodeConfig { Proof = campaign ?? new LocalCampaignProof(Campaign), Self = Hello(shard, mod) },
            net.Join(id),
            msg => output.WriteLine(FormattableString.Invariant($"[t={now.TotalSeconds,5:0.0}s] [{label}] {msg}")));
        node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, (ushort)(shard + 1), $"location-{shard}", 12, 0, 0);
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
    public void TwoShards_Handshake_ThenHeartbeatsBothWays()
    {
        var a = Shard(A, 1);
        var b = Shard(B, 2);
        a.Connect(B);
        Run(12, a, b);

        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Equal((ushort)2, a.Peers[B].Hello!.ShardId);
        Assert.Equal((ushort)1, b.Peers[A].Hello!.ShardId);

        // 12 с при периоде 5 с: 2–3 heartbeat в каждую сторону.
        Assert.InRange(b.Peers[A].HeartbeatsReceived, 2, 3);
        Assert.InRange(a.Peers[B].HeartbeatsReceived, 2, 3);
        Assert.Equal(new HeartbeatBody(1, ShardState.Hot, 2, "location-1", 12, 0, 0), b.Peers[A].LastHeartbeat);
    }

    [Fact]
    public void ThreeMissedHeartbeats_ShardUnavailable_ThenBackOnReturn()
    {
        var a = Shard(A, 1);
        var b = Shard(B, 2);
        a.Connect(B);
        Run(11, a, b);
        TimeSpan lastHeard = b.Peers[A].LastHeartbeatAt!.Value;
        output.WriteLine($"--- shard 1 drops off the network; its last heartbeat reached shard 2 at t={lastHeard.TotalSeconds}s");
        net.Cut(A);

        // Пока не пропущено три периода (15 с) и не вышел допуск (2.5 с) — шард считается доступным.
        while (now <= lastHeard + TimeSpan.FromSeconds(15))
        {
            Run(0.5, a, b);
            Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        }
        // Пропущено три подряд (+ допуск) — недоступен.
        Run(4, a, b);
        Assert.Equal(PeerStatus.Unavailable, b.Peers[A].Status);
        Assert.Equal(PeerStatus.Unavailable, a.Peers[B].Status); // A тоже не слышит B

        output.WriteLine("--- shard 1 is back on the network");
        net.Heal(A);
        Run(6, a, b);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
    }

    [Fact]
    public void ModVersionMismatch_HelloRefused_NoHeartbeats()
    {
        var a = Shard(A, 1, mod: "0.2.0");
        var b = Shard(B, 2, mod: "0.3.0");
        a.Connect(B);
        Run(12, a, b);

        Assert.Equal(PeerStatus.Rejected, b.Peers[A].Status);
        Assert.Equal(PeerStatus.Rejected, a.Peers[B].Status);
        Assert.Contains("mod version", a.Peers[B].RejectReason);
        Assert.Equal(0, a.Peers[B].HeartbeatsReceived);
        Assert.Equal(0, b.Peers[A].HeartbeatsReceived);
    }

    [Fact]
    public void OtherCampaign_Refused()
    {
        var a = Shard(A, 1);
        var b = Shard(B, 2, campaign: new LocalCampaignProof(CampaignKey.Create()));
        a.Connect(B);
        Run(6, a, b);

        Assert.False(b.Peers.ContainsKey(A));
        Assert.NotEqual(PeerStatus.Ready, a.Peers[B].Status);
    }

    [Fact]
    public void EnvelopeFromDiffersFromTransportIdentity_Dropped()
    {
        var b = Shard(B, 2);
        var forged = new Envelope(CoordinatorNode.ProtocolVersion, Campaign.Fingerprint, A, new OpId(A, 1), new VectorClock(), MsgType.Hello, Hello(1).Encode());
        net.Inject(B, claimedFrom: C, forged.Encode());
        Run(1, b);

        Assert.Empty(b.Peers);
    }

    [Fact]
    public void PeerUpAfterHello_HelloRepeated_Handshake()
    {
        // Q91: шард 2 поднялся позже Hello шарда 1 (файловая шина — ящика ещё нет; relay — соединение закрылось).
        var a = Shard(A, 1);
        a.Connect(B);
        Run(3, a);
        Assert.Equal(1, net.Dropped);
        output.WriteLine("--- shard 2 comes up");
        var b = Shard(B, 2);
        Run(8, a, b);

        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Equal(2, a.Peers[B].HelloSent);
        Run(60, a, b);
        Assert.Equal(2, a.Peers[B].HelloSent);   // готов — повторов больше нет
    }

    [Fact]
    public void PeerSilentThenAnswersBothHellos_NoRejection()
    {
        // Пир молчал (relay в пути, процесс занят), потом ответил на оба Hello: второй HelloOk и второй HelloProof — лишние,
        // не отказ: вызов при повторе тот же, ответ на уже снятый вызов пропускается.
        var a = Shard(A, 1);
        var b = Shard(B, 2);
        a.Connect(B);
        Run(6, a);
        Assert.Equal(2, a.Peers[B].HelloSent);
        Run(6, a, b);

        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Null(a.Peers[B].RejectReason);
        Assert.Null(b.Peers[A].RejectReason);
    }

    [Fact]
    public void PeerNeverUp_HelloBackoff_NoStorm()
    {
        var a = Shard(A, 1);
        a.Connect(B);
        Run(300, a);
        // 0, 5, 15, 35, 75, 135, 195, 255 с — восемь за 5 минут, потом раз в минуту.
        Assert.Equal(8, net.Sent);
        Assert.Equal(PeerStatus.Connecting, a.Peers[B].Status);
    }

    [Fact]
    public void DuplicateOp_AppliedOnce()
    {
        var a = Shard(A, 1);
        var b = Shard(B, 2);
        a.Connect(B);
        Run(1, a, b);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        int before = b.Peers[A].HeartbeatsReceived;

        var hb = new Envelope(CoordinatorNode.ProtocolVersion, Campaign.Fingerprint, A, new OpId(A, 1000), new VectorClock(),
            MsgType.Heartbeat, new HeartbeatBody(1, ShardState.Warm, 0, "", 0, 0, 0).Encode()).Encode();
        net.Inject(B, A, hb);
        net.Inject(B, A, hb);
        Run(0.5, b);

        Assert.Equal(before + 1, b.Peers[A].HeartbeatsReceived);
    }

    [Fact]
    public void ReconcileType_Reserved_NotProcessedInStage2()
    {
        var a = Shard(A, 1);
        var b = Shard(B, 2);
        a.Connect(B);
        Run(1, a, b);
        var frame = new Envelope(CoordinatorNode.ProtocolVersion, Campaign.Fingerprint, A, new OpId(A, 500), new VectorClock(), MsgType.Reconcile, []).Encode();
        net.Inject(B, A, frame);
        Run(0.5, b);

        Assert.Equal(20, (int)MsgType.Reconcile);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
    }

    [Fact]
    public void Envelope_RoundTrip_AndTruncatedFrameRejected()
    {
        var clock = new VectorClock();
        clock.Tick(A);
        clock.Tick(A);
        clock.Tick(B);
        var env = new Envelope(1, Campaign.Fingerprint, A, new OpId(A, 7), clock, MsgType.Heartbeat,
            new HeartbeatBody(3, ShardState.Warm, 0, "Станция", 5, 40, 1200).Encode());

        byte[] bytes = env.Encode();
        var back = Envelope.Decode(bytes);

        Assert.Equal(env.Campaign, back.Campaign);
        Assert.Equal(env.Op, back.Op);
        Assert.Equal(ClockOrder.Equal, back.Clock.Compare(clock));
        Assert.Equal(HeartbeatBody.Decode(env.Payload), HeartbeatBody.Decode(back.Payload));
        Assert.Throws<MalformedFrameException>(() => Envelope.Decode(bytes[..^1]));
        Assert.Throws<MalformedFrameException>(() => Envelope.Decode([.. bytes, 0]));
    }

    [Fact]
    public void VectorClock_Order()
    {
        var x = new VectorClock();
        var y = new VectorClock();
        Assert.Equal(ClockOrder.Equal, x.Compare(y));

        x.Tick(A);
        Assert.Equal(ClockOrder.After, x.Compare(y));
        Assert.Equal(ClockOrder.Before, y.Compare(x));

        y.Tick(B);
        Assert.Equal(ClockOrder.Concurrent, x.Compare(y));

        y.Merge(x);
        Assert.Equal(ClockOrder.After, y.Compare(x));
        Assert.Equal(1UL, y[A]);
        Assert.Equal(1UL, y[B]);
    }
}
