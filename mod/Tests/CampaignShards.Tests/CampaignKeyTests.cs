// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Идентификатор кампании, вариант А (CLAUDE.md KO39–KO42, ИЗМЕНЕНИЯ J59): чужой без секрета не входит, свой входит,
// секрет не встречается ни в одном кадре, сейв с ключом и без него, метка отпечатка в сообщении сервера.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class CampaignKeyTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Key = CampaignKey.FromHex("00112233445566778899aabbccddeeff")!;

    private readonly InMemoryNetwork net = new();
    private readonly List<string> logs = new();
    private TimeSpan now = TimeSpan.Zero;

    private CoordinatorNode Node(ulong id, ushort shard, ICampaignProof proof, NodeRole role = NodeRole.ShardHost)
    {
        var hello = new HelloBody("1.15.34.1", "0.3.0", "A1B2C3", ["hash-vanilla"], role, role == NodeRole.ShardHost ? shard : (ushort)0);
        string label = $"node {shard}";
        var node = new CoordinatorNode(new NodeConfig { Proof = proof, Self = hello }, net.Join(id), msg =>
        {
            logs.Add($"[{label}] {msg}");
            output.WriteLine($"[t={now.TotalSeconds,4:0.0}s] [{label}] {msg}");
        });
        node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, "x", 0, 0, 0);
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

    /// <summary>Ответ приходит не сразу — как у клиента, которому его считает свой сервер (KO41).</summary>
    private sealed class DeferredProof(CampaignKey key, ulong self) : ICampaignProof
    {
        private readonly Queue<Action> pending = new();
        public ulong Fingerprint => key.Fingerprint;
        public void Mac(byte[] nonce, ulong prover, ulong verifier, Action<byte[]?> done) =>
            pending.Enqueue(() => done(key.MacFor(self, nonce, prover, verifier)));
        public void Answer() { while (pending.TryDequeue(out var a)) { a(); } }
    }

    /// <summary>Ключ у «сервера», который может молчать: просьбы — через PendingProofs с таймаутом, как у клиента (KO53, J75).</summary>
    private sealed class ServerProof(CampaignKey key, ulong self, Action<string> log) : ICampaignProof
    {
        private readonly List<(uint Id, byte[] Nonce, ulong Prover, ulong Verifier)> asked = new();
        public PendingProofs Pending { get; } = new(TimeSpan.FromSeconds(10), log);
        public bool Silent { get; set; } = true;
        public ulong Fingerprint => key.Fingerprint;
        public void Mac(byte[] nonce, ulong prover, ulong verifier, Action<byte[]?> done) =>
            asked.Add((Pending.Add(done), nonce, prover, verifier));
        public void Tick(TimeSpan now)
        {
            if (!Silent)
            {
                foreach (var q in asked) { Pending.Complete(q.Id, key.MacFor(self, q.Nonce, q.Prover, q.Verifier)); }
                asked.Clear();
            }
            Pending.Tick(now);
        }
    }

    [Fact]
    public void PendingProofs_TimeoutRefuses_LateReplyDropped()
    {
        var p = new PendingProofs(TimeSpan.FromSeconds(10), logs.Add);
        var got = new List<byte[]?>();
        p.Tick(TimeSpan.Zero);
        uint slow = p.Add(got.Add);
        uint fast = p.Add(got.Add);
        p.Complete(fast, [1, 2]);
        Assert.Equal([1, 2], got.Single());
        p.Tick(TimeSpan.FromSeconds(9.5));
        Assert.Single(got);
        p.Tick(TimeSpan.FromSeconds(10));
        Assert.Equal(2, got.Count);
        Assert.Null(got[1]);
        Assert.Equal(0, p.Count);
        Assert.Contains(logs, l => l.Contains($"campaign proof request {slow}: no answer from the server in 10 s"));
        p.Complete(slow, [3]);   // запоздавший ответ — пропуск, обратный вызов не второй раз
        Assert.Equal(2, got.Count);
    }

    [Fact]
    public void SilentServer_ProofTimesOut_HandshakeNotStuck()
    {
        // Q73: сервер шарда не отвечает на CampaignProof (вышел, старый мод) -> раньше рукопожатие висело до переподключения узла.
        var a = Node(A, 1, new LocalCampaignProof(Key));
        var proof = new ServerProof(Key, B, msg => logs.Add("[proof B] " + msg));
        var b = Node(B, 0, proof, NodeRole.Player);
        a.Connect(B);
        for (int i = 0; i < 30; i++) { a.Tick(now); b.Tick(now); proof.Tick(now); now += TimeSpan.FromSeconds(0.5); }

        Assert.Contains(logs, l => l.StartsWith("[proof B]") && l.Contains("no answer from the server"));
        Assert.Equal(0, proof.Pending.Count);
        Assert.NotEqual(PeerStatus.Ready, a.Peers[B].Status);
        output.WriteLine($"after timeout: a->B {a.Peers[B].Status}, b->A {b.Peers[A].Status}");

        // Сервер снова отвечает: повтор Hello (KO37) доводит рукопожатие до конца без переподключения узла.
        proof.Silent = false;
        for (int i = 0; i < 240; i++) { a.Tick(now); b.Tick(now); proof.Tick(now); now += TimeSpan.FromSeconds(0.5); }
        output.WriteLine($"after server back: a->B {a.Peers[B].Status}, b->A {b.Peers[A].Status}");
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
    }

    [Fact]
    public void OwnCampaign_BothAdmitted()
    {
        var a = Node(A, 1, new LocalCampaignProof(Key));
        var b = Node(B, 2, new LocalCampaignProof(Key));
        a.Connect(B);
        Run(6, a, b);

        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.True(b.Peers[A].HeartbeatsReceived > 0);
    }

    [Fact]
    public void Impostor_RightFingerprintNoSecret_NotAdmitted_BothWays()
    {
        // Отпечаток виден в браузере серверов; секрета у самозванца нет — свой, случайный.
        var host = Node(A, 1, new LocalCampaignProof(Key));
        var impostor = Node(C, 9, new LocalCampaignProof(CampaignKey.Create(), fingerprint: Key.Fingerprint));
        impostor.Connect(A);
        Run(12, host, impostor);

        Assert.NotEqual(PeerStatus.Ready, host.Peers[C].Status);
        Assert.Equal(0, host.Peers[C].HeartbeatsReceived);
        Assert.Contains(logs, l => l.StartsWith("[node 1]") && l.Contains($"node {C} NOT ADMITTED: campaign proof failed"));
        // Самозванец тоже не считает хоста своим: ответ хоста не сходится с его «секретом».
        Assert.NotEqual(PeerStatus.Ready, impostor.Peers[A].Status);

        // И в обратную сторону: хост сам стучится к самозванцу — тот не доказывает, хост его не принимает.
        logs.Clear();
        host.Connect(C);
        Run(6, host, impostor);
        Assert.NotEqual(PeerStatus.Ready, host.Peers[C].Status);
        Assert.Contains(logs, l => l.StartsWith("[node 1]") && l.Contains("NOT ADMITTED"));
    }

    [Fact]
    public void OtherCampaign_RefusedByFingerprint()
    {
        var a = Node(A, 1, new LocalCampaignProof(Key));
        var b = Node(B, 2, new LocalCampaignProof(CampaignKey.Create()));
        b.Connect(A);
        Run(6, a, b);
        int sent = net.Sent;
        Run(6, a, b);

        Assert.Equal(sent, net.Sent);   // отказ не перекидывается Nack-ами без конца
        Assert.False(a.Peers.ContainsKey(B));
        Assert.NotEqual(PeerStatus.Ready, b.Peers[A].Status);
        Assert.Contains(logs, l => l.StartsWith("[node 1]") && l.Contains("refuse") && l.Contains(CampaignKey.Hex(Key.Fingerprint)));
    }

    [Fact]
    public void SecretNeverInAnyFrame()
    {
        var frames = new List<byte[]>();
        net.DropIf = (_, _, frame) => { frames.Add(frame); return false; };
        var a = Node(A, 1, new LocalCampaignProof(Key));
        var b = Node(B, 2, new LocalCampaignProof(Key));
        var impostor = Node(C, 3, new LocalCampaignProof(CampaignKey.Create(), Key.Fingerprint));
        a.Connect(B);
        impostor.Connect(A);
        Run(12, a, b, impostor);

        byte[] secret = Convert.FromHexString("00112233445566778899aabbccddeeff");
        Assert.True(frames.Count > 6);
        foreach (byte[] f in frames)
        {
            Assert.Equal(-1, f.AsSpan().IndexOf(secret));
            Assert.Equal(-1, f.AsSpan().IndexOf(secret.AsSpan(0, 8)));   // и половины секрета нет
        }
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
    }

    [Fact]
    public void BothConnectAtOnce_AndRestartedPeer_Admitted()
    {
        var a = Node(A, 1, new LocalCampaignProof(Key));
        var b = Node(B, 2, new LocalCampaignProof(Key));
        a.Connect(B);
        b.Connect(A);
        Run(3, a, b);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b.Peers[A].Status);
        Assert.DoesNotContain(logs, l => l.Contains("NOT ADMITTED"));

        // Узел B перезапущен (новая эпоха номеров, KO30) и снова стучится.
        var b2 = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Key), Self = b.Config.Self, SeqEpoch = 1 }, new InMemoryTransport(net, B), logs.Add);
        b2.Connect(A);
        Run(3, a, b2);
        Assert.Equal(PeerStatus.Ready, a.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, b2.Peers[A].Status);
    }

    [Fact]
    public void ProofComputedLater_ByOwnServer_Admitted()
    {
        // Игрок без сейва: ответ ему считает сервер его шарда; ответ приходит через несколько тактов.
        var host = Node(A, 1, new LocalCampaignProof(Key));
        var playerProof = new DeferredProof(Key, B);
        var player = Node(B, 0, playerProof, NodeRole.Player);
        player.Connect(A);
        for (int i = 0; i < 8; i++)
        {
            Run(0.5, host, player);
            if (i % 2 == 1) { playerProof.Answer(); }
        }
        Assert.Equal(PeerStatus.Ready, host.Peers[B].Status);
        Assert.Equal(PeerStatus.Ready, player.Peers[A].Status);
    }

    [Fact]
    public void ServerAnswersOnlyForItsOwnClient()
    {
        byte[] nonce = new byte[CampaignKey.NonceBytes];
        Assert.NotNull(Key.MacFor(B, nonce, prover: B, verifier: A));   // доказать себя
        Assert.NotNull(Key.MacFor(B, nonce, prover: A, verifier: B));   // проверить пира
        Assert.Null(Key.MacFor(C, nonce, prover: B, verifier: A));      // ответ за другого — нет
        Assert.Null(Key.MacFor(B, new byte[3], prover: B, verifier: A));
        Assert.NotEqual(Key.Mac(nonce, A, B), Key.Mac(nonce, B, A));     // направление входит в ответ
    }

    [Fact]
    public void Save_WithKey_SameCampaign_OldSave_KeyCreatedOnce()
    {
        // Сейв без ключа (до J59): ключ создаётся при загрузке и уходит в сейв.
        var oldSave = new XElement("MultiPlayerCampaign", new XElement(Ledger.XmlName));
        var key = CampaignKey.FromSave(oldSave, out bool created);
        Assert.True(created);
        key.WriteTo(oldSave);
        Assert.Single(oldSave.Elements(CampaignKey.XmlName));

        // Сейв с ключом: тот же отпечаток, второго элемента не появляется.
        var reloaded = CampaignKey.FromSave(XElement.Parse(oldSave.ToString()), out bool created2);
        Assert.False(created2);
        Assert.Equal(key.Fingerprint, reloaded.Fingerprint);
        reloaded.WriteTo(oldSave);
        Assert.Single(oldSave.Elements(CampaignKey.XmlName));

        // Новая кампания — новый случайный ключ; испорченный элемент — как нет ключа.
        Assert.NotEqual(key.Fingerprint, CampaignKey.FromSave(null, out _).Fingerprint);
        Assert.Null(CampaignKey.FromXml(new XElement(CampaignKey.XmlName, new XAttribute("secret", "zz"))));
        Assert.DoesNotContain(Convert.ToHexString(Convert.FromHexString("00112233445566778899aabbccddeeff")), Key.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Tag_InServerMessage()
    {
        ulong fp = Key.Fingerprint;
        string tag = CampaignTag.Format(fp);
        Assert.Equal(tag, CampaignTag.Apply("", fp, 2000));
        Assert.Equal("Welcome\n" + tag, CampaignTag.Apply("Welcome", fp, 2000));
        Assert.Equal("Welcome\n" + tag, CampaignTag.Apply("Welcome\n" + CampaignTag.Format(12345), fp, 2000));   // старая метка заменена
        Assert.Equal(fp, CampaignTag.Parse("Welcome\n" + tag));
        Assert.Null(CampaignTag.Parse("Welcome"));
        Assert.Equal("Welcome", CampaignTag.Strip("Welcome\n" + tag));
        string cut = CampaignTag.Apply(new string('x', 3000), fp, 2000);
        Assert.Equal(2000, cut.Length);
        Assert.EndsWith(tag, cut);
        Assert.Equal(fp, CampaignTag.Parse(cut));
    }
}
