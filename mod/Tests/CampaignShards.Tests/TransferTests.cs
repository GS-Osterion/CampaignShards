// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Этап 3 без окна: перенос персонажа между тремя «шардами» (узлы координатора + TransferManager) в одном процессе.
// Проверяется: пакет туда-обратно без потерь, две фазы, обрыв на каждом шаге (Begin, Accept, Commit, Abort),
// отказ цели, повтор операции. После каждого полушага — инвариант «ровно в одном месте, не дюп и не потеря».
// Лог: `dotnet test --logger "console;verbosity=detailed"`.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

/// <summary>Игровая сторона-заглушка: живые персонажи шарда (замороженный тоже живой здесь) и склад цели.</summary>
public sealed class FakeShard : IShardCharacters
{
    public readonly Dictionary<string, XElement> Live = new();
    public readonly HashSet<string> Frozen = new();
    public readonly Dictionary<OpId, XElement> Staged = new();
    /// <summary>Ванильный сейв шарда: с него поднимается мир после перезапуска процесса (J76).</summary>
    public readonly Dictionary<string, XElement> Save = new();
    /// <summary>Игровая сторона сделала, что требовала запись (в игре — TransferManager.MarkApplied).</summary>
    public Action<TransferRecord>? Applied;
    public int Activations, Releases, Recoveries;

    public XElement? SnapshotAndFreeze(string account, out string name, out string reason)
    {
        name = account;
        reason = "";
        if (!Live.TryGetValue(account, out var data)) { reason = "no such character here"; return null; }
        Frozen.Add(account);
        name = data.Attribute("name")?.Value ?? account;
        return new XElement(data);
    }

    /// <summary>J90: уход перед сейвом — персонажа в мире больше нет, он только в пакете записи источника.</summary>
    public XElement? SnapshotAndWithdraw(string account, out string name, out string reason)
    {
        var data = SnapshotAndFreeze(account, out name, out reason);
        if (data is null) { return null; }
        Frozen.Remove(account);
        Live.Remove(account);
        return data;
    }

    /// <summary>Цель отказывает с этой причиной (null — как обычно).</summary>
    public string? Refuse;

    public void Unfreeze(TransferRecord t) => Frozen.Remove(t.Account);

    public void Release(TransferRecord t)
    {
        Live.Remove(t.Account);
        Frozen.Remove(t.Account);
        Releases++;
    }

    public string? CanReceive(string account) => Refuse ?? (Live.ContainsKey(account) ? "character already lives here" : null);
    public void Stage(TransferRecord t) => Staged[t.Id] = t.Data!;

    public void Activate(TransferRecord t)
    {
        Live[t.Account] = new XElement(t.Data!); // как TransferAgent.Spawn: из пакета записи (после перезапуска склада в памяти нет)
        Staged.Remove(t.Id);
        Activations++;
        Applied?.Invoke(t);
    }

    public void Drop(TransferRecord t) => Staged.Remove(t.Id);

    /// <summary>
    /// Как TransferAgent.Recover: «здесь» — версия сейва, а нет её — пакет; «не здесь» — убрать то, что вернул сейв.
    /// J90: RestoreFromPackage — только пакет, вместо того, что есть (ваниль дала нового персонажа).
    /// </summary>
    public void Recover(TransferRecord t, bool mustBeHere)
    {
        Recoveries++;
        if (mustBeHere && t.RestoreFromPackage) { Live[t.Account] = new XElement(t.Data!); }
        else if (mustBeHere) { Live.TryAdd(t.Account, new XElement(t.Data!)); }
        else { Live.Remove(t.Account); }
        Applied?.Invoke(t);
    }
}

public sealed class TransferTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private const string Player = "STEAM_1:1:508792388";
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    /// <summary>
    /// Образец по форме ванильного CharacterCampaignData.Save (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/
    /// GameModes/CharacterCampaignData.cs:185): CharacterInfo с навыками, талантами и сохранёнными статами, инвентарь
    /// со слотами (руки, одежда, гарнитура, карта, сумка, слот генов HealthInterface с геном внутри), здоровье с
    /// аффликциями по конечностям, приказы, личный кошелёк. Значения выдуманы, форма — ванильная.
    /// </summary>
    public static readonly XElement Sample = XElement.Parse("""
        <CharacterCampaignData name="Лев Ковалёв" address="STEAM_1:1:508792388" accountid="STEAM_1:1:508792388" waitingforshuttle="False">
          <Character name="Лев Ковалёв" originalname="Лев Ковалёв" speciesname="human" tags="head1,male" salary="0" experiencepoints="5230" additionaltalentpoints="0" talentResetCount="0" hairindex="3" beardindex="1" moustacheindex="0" faceattachmentindex="-1" skincolor="255,215,200,255" haircolor="80,50,30,255" facialhaircolor="80,50,30,255" startitemsgiven="True" personality="curious" refundpoints="0" lastrewarddistribution="-1" permanentlydead="False" IsOnReserveBench="False" renamingenabled="False" missionscompletedsincedeath="4" hull="1043">
            <job identifier="mechanic" skillpoints="0"><skill identifier="weapons" level="22.5" /><skill identifier="mechanical" level="71.25" /><skill identifier="electrical" level="30" /><skill identifier="helm" level="15" /><skill identifier="medical" level="12.75" /></job>
            <savedstatvalues><savedstatvalue stattype="MaximumHealthMultiplier" statidentifier="genetic_tigerthresher" statvalue="0.1" removeondeath="True" /></savedstatvalues>
            <Talents version="1.15.34.1"><Talent identifier="unstoppablecuriosity" resettable="False" /><Talent identifier="mechanicalaptitude" resettable="False" /></Talents>
          </Character>
          <inventory>
            <Item name="" identifier="wrench" ID="2201" condition="100" i="5"><inventory /></Item>
            <Item name="" identifier="weldingtool" ID="2202" condition="87.5" i="6"><inventory><Item name="" identifier="weldingfueltank" ID="2203" condition="44" i="0" /></inventory></Item>
            <Item name="" identifier="mechanicclothes" ID="2204" i="4" />
            <Item name="" identifier="headset" ID="2205" i="2"><inventory><Item name="" identifier="batterycell" ID="2206" condition="91" i="0" /></inventory></Item>
            <Item name="" identifier="idcard" ID="2207" i="3" tags="id_mechanic,name:Лев Ковалёв" />
            <Item name="" identifier="toolbelt" ID="2208" i="8"><inventory><Item name="" identifier="fpgacircuit" ID="2209" i="0,1" /></inventory></Item>
            <Item name="" identifier="genesplicer" ID="2210" i="9"><inventory><Item name="" identifier="geneticmaterialtigerthresher" ID="2211" condition="60" i="0" /></inventory></Item>
          </inventory>
          <health><Affliction identifier="lacerations" strength="18.4" limb="RightArm" /><Affliction identifier="bloodloss" strength="6.1" /><Affliction identifier="genetic_tigerthresher" strength="60" /></health>
          <orders><order id="repairsystems" priority="1" targettype="0" /></orders>
          <wallet balance="1340"><rewarddistribution value="0" /></wallet>
        </CharacterCampaignData>
        """);

    private readonly InMemoryNetwork net = new();
    private TimeSpan now = TimeSpan.Zero;
    private readonly List<Shard> shards = new();

    private sealed record Shard(ushort Id, CoordinatorNode Node, TransferManager Manager, FakeShard Game);

    private Shard NewShard(ulong steamId, ushort shard, TransferOptions? options = null)
    {
        void Log(string m) => output.WriteLine(FormattableString.Invariant($"[t={now.TotalSeconds,5:0.0}s] [shard {shard}] {m}"));
        var node = new CoordinatorNode(
            new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = new HelloBody("1.15.34.1", "0.3.0", "A1B2C3", ["hash-vanilla"], NodeRole.ShardHost, shard) },
            net.Join(steamId), Log);
        node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, $"location-{shard}", 5, 0, 0);
        var game = new FakeShard();
        var manager = new TransferManager(shard, game, new NodeTransferLink(node), Log, options);
        node.TransferSink = (from, peer, type, payload) => manager.OnMessage(from, peer, type, payload, now);
        var s = new Shard(shard, node, manager, game);
        shards.Add(s);
        return s;
    }

    /// <summary>Три шарда: 1 — источник, 2 — цель, 3 — наблюдатель. Рукопожатие всех со всеми.</summary>
    private (Shard a, Shard b, Shard c) ThreeShards()
    {
        var a = NewShard(A, 1);
        var b = NewShard(B, 2);
        var c = NewShard(C, 3);
        a.Node.Connect(B);
        a.Node.Connect(C);
        b.Node.Connect(C);
        a.Game.Live[Player] = new XElement(Sample);
        Run(1);
        return (a, b, c);
    }

    private void Run(double seconds)
    {
        TimeSpan end = now + TimeSpan.FromSeconds(seconds);
        while (now < end)
        {
            foreach (var s in shards) { s.Node.Tick(now); s.Manager.Tick(now); }
            AssertOnePlace();
            now += TimeSpan.FromSeconds(0.5);
        }
    }

    /// <summary>Не дюп: живой (в т. ч. замороженный) не больше чем в одном шарде. Не потеря: живой где-то или на складе цели.</summary>
    private void AssertOnePlace()
    {
        int live = shards.Count(s => s.Game.Live.ContainsKey(Player));
        bool staged = shards.Any(s => s.Game.Staged.Values.Any(x => x.Attribute("accountid")?.Value == Player));
        Assert.True(live <= 1, $"duplicate: character alive in {live} shards at t={now}");
        Assert.True(live == 1 || staged, $"lost: character nowhere at t={now}");
    }

    private static MsgType TypeOf(byte[] frame) => Envelope.Decode(frame).Type;

    [Fact]
    public void Package_RoundTrip_NoLoss()
    {
        byte[] packed = TransferPackage.Pack(Sample);
        XElement back = TransferPackage.Unpack(packed);
        output.WriteLine($"xml {TransferPackage.Utf8(Sample).Length} B -> deflate {packed.Length} B");

        Assert.True(TransferPackage.SameXml(Sample, back));
        Assert.Empty(TransferPackage.Diff(Sample, back));
        Assert.Equal(TransferPackage.Hash(Sample), TransferPackage.Hash(back));
        Assert.True(packed.Length < TransferPackage.Utf8(Sample).Length);

        // Сравнение чувствительно: потерянный предмет или сдвиг навыка видны.
        var changed = new XElement(Sample);
        changed.Element("inventory")!.Elements().Last().Remove();
        changed.Descendants("skill").First().SetAttributeValue("level", "22.4");
        Assert.False(TransferPackage.SameXml(Sample, changed));
        var diff = TransferPackage.Diff(Sample, changed);
        diff.ForEach(output.WriteLine);
        Assert.Contains(diff, d => d.Contains("@level"));
        Assert.Contains(diff, d => d.Contains("child elements"));

        Assert.Throws<MalformedFrameException>(() => TransferPackage.Unpack([1, 2, 3, 4]));
    }

    [Fact]
    public void Transfer_HappyPath_CharacterMovesWhole_ObserverSeesOwner()
    {
        var (a, b, c) = ThreeShards();
        var start = a.Manager.Begin(Player, 2, now);
        Assert.True(start.Ok);
        Assert.Contains(Player, a.Game.Frozen);

        Run(2);

        Assert.False(a.Game.Live.ContainsKey(Player));
        Assert.True(TransferPackage.SameXml(Sample, b.Game.Live[Player]));
        Assert.Equal(1, b.Game.Activations);
        Assert.Equal(TransferState.Committed, start.Transfer!.State);
        Assert.Equal(B, start.Transfer.TargetPeer); // по нему клиент переподключается (PE3)
        Assert.Equal(((ushort)2, false), c.Manager.Owners[Player]);
        Assert.Equal(((ushort)2, false), a.Manager.Owners[Player]);
    }

    [Fact]
    public void BeginLost_SourceAbortsOnTimeout_CharacterStaysAtSource()
    {
        var (a, b, _) = ThreeShards();
        net.DropIf = (from, to, f) => TypeOf(f) == MsgType.TransferBegin;
        var start = a.Manager.Begin(Player, 2, now);

        Run(12);

        Assert.Equal(TransferState.Aborted, start.Transfer!.State);
        Assert.True(a.Game.Live.ContainsKey(Player));
        Assert.DoesNotContain(Player, a.Game.Frozen);
        Assert.Empty(b.Game.Staged);
        Assert.Equal(0, b.Game.Activations);
    }

    [Fact]
    public void AcceptLost_SourceAborts_TargetDropsStaged()
    {
        var (a, b, _) = ThreeShards();
        net.DropIf = (from, to, f) => TypeOf(f) == MsgType.TransferAccept;
        var start = a.Manager.Begin(Player, 2, now);

        Run(1);
        Assert.Single(b.Game.Staged); // на складе, но не живой
        Run(11);

        Assert.Equal(TransferState.Aborted, start.Transfer!.State);
        Assert.True(a.Game.Live.ContainsKey(Player));
        Assert.Empty(b.Game.Staged);
        Assert.Equal(TransferState.Aborted, b.Manager.Transfers[start.Transfer.Id].State);
    }

    [Fact]
    public void CommitLost_TargetAsksAgain_ThenActivatesOnce()
    {
        var (a, b, _) = ThreeShards();
        net.DropIf = (from, to, f) => TypeOf(f) == MsgType.TransferCommit;
        var start = a.Manager.Begin(Player, 2, now);

        Run(5);
        // Источник уже убрал у себя, цель держит на складе: персонаж «в пути», не потерян и не дюп.
        Assert.Equal(TransferState.Committed, start.Transfer!.State);
        Assert.False(a.Game.Live.ContainsKey(Player));
        Assert.Single(b.Game.Staged);

        net.DropIf = null;
        Run(3);

        Assert.True(b.Game.Live.ContainsKey(Player));
        Assert.Equal(1, b.Game.Activations);
        Assert.Equal(1, a.Game.Releases);
    }

    [Fact]
    public void AbortLost_TargetAsksAgain_GetsAbort()
    {
        var (a, b, _) = ThreeShards();
        net.DropIf = (from, to, f) => TypeOf(f) is MsgType.TransferAccept or MsgType.TransferAbort;
        var start = a.Manager.Begin(Player, 2, now);

        Run(12);
        Assert.Equal(TransferState.Aborted, start.Transfer!.State);
        Assert.Single(b.Game.Staged); // Abort не дошёл — склад ждёт

        net.DropIf = null;
        Run(3);

        Assert.Empty(b.Game.Staged);
        Assert.True(a.Game.Live.ContainsKey(Player));
        Assert.Equal(0, b.Game.Activations);
    }

    [Fact]
    public void SourceCutAfterBegin_NoDecisionUntilBack_ThenConsistent()
    {
        var (a, b, _) = ThreeShards();
        var start = a.Manager.Begin(Player, 2, now);
        net.Cut(A); // Begin уже в почтовом ящике цели, ответ теряется

        Run(20);
        Assert.Equal(TransferState.Aborted, start.Transfer!.State); // по таймауту
        Assert.Single(b.Game.Staged);

        net.Heal(A);
        Run(25); // heartbeat вернулся, повторный Accept цели -> Abort

        Assert.Empty(b.Game.Staged);
        Assert.True(a.Game.Live.ContainsKey(Player));
    }

    [Fact]
    public void TargetRefuses_SourceAbortsAtOnce()
    {
        var (a, b, _) = ThreeShards();
        // Цель с несовпавшим хешем пакета отвечает Nack, источник отменяет сразу, не дожидаясь таймаута.
        net.DropIf = (from, to, f) =>
        {
            var env = Envelope.Decode(f);
            if (env.Type != MsgType.TransferBegin || to != B) { return false; }
            var body = TransferBeginBody.Decode(env.Payload);
            var forged = body with { Hash = new byte[32] };
            net.Inject(to, from, (env with { Payload = forged.Encode() }).Encode());
            return true;
        };
        var start = a.Manager.Begin(Player, 2, now);
        Run(1.5);

        Assert.Equal(TransferState.Aborted, start.Transfer!.State);
        Assert.Contains("hash mismatch", start.Transfer.Reason);
        Assert.True(a.Game.Live.ContainsKey(Player));
        Assert.Empty(b.Game.Staged);
    }

    [Fact]
    public void RepeatedOperations_AppliedOnce()
    {
        var (a, b, _) = ThreeShards();
        int accepts = 0;
        net.DropIf = (from, to, f) => TypeOf(f) == MsgType.TransferAccept && ++accepts == 1; // первый Accept потерян
        var start = a.Manager.Begin(Player, 2, now);

        Run(5); // источник повторил Begin, цель ответила повторным Accept, перенос прошёл
        Assert.Equal(TransferState.Committed, start.Transfer!.State);
        Assert.Equal(1, b.Game.Activations);

        // Повтор тех же тел напрямую в менеджер: Begin, Commit, Accept — ничего не применяется второй раз.
        var t = start.Transfer;
        var beginBody = new TransferBeginBody(t.Id, t.Account, t.Name, 1, 2, t.Package, TransferPackage.Hash(t.Data!)).Encode();
        var refBody = new TransferRefBody(t.Id, t.Account, 1, 2, "").Encode();
        b.Manager.OnMessage(1, A, MsgType.TransferBegin, beginBody, now);
        b.Manager.OnMessage(1, A, MsgType.TransferCommit, refBody, now);
        a.Manager.OnMessage(2, B, MsgType.TransferAccept, refBody, now);
        Run(3);

        Assert.Equal(1, b.Game.Activations);
        Assert.Equal(1, a.Game.Releases);
        Assert.Empty(b.Game.Staged);
        Assert.True(b.Game.Live.ContainsKey(Player));
    }

    [Fact]
    public void Begin_Refusals_NoNetwork()
    {
        var (a, _, _) = ThreeShards();
        Assert.False(a.Manager.Begin(Player, 1, now).Ok);              // в себя
        Assert.False(a.Manager.Begin("STEAM_1:0:1", 2, now).Ok);      // персонажа здесь нет
        Assert.True(a.Manager.Begin(Player, 2, now).Ok);
        Assert.False(a.Manager.Begin(Player, 3, now).Ok);              // уже в пути
        Run(2);
        Assert.Single(shards[1].Game.Live);
    }

    [Fact]
    public void ForeignShard_CannotForgeDecision()
    {
        var (a, b, _) = ThreeShards();
        net.DropIf = (from, to, f) => TypeOf(f) == MsgType.TransferAccept; // настоящий Accept не дойдёт
        var start = a.Manager.Begin(Player, 2, now);
        Run(1);
        var t = start.Transfer!;
        var refBody = new TransferRefBody(t.Id, t.Account, 1, 2, "").Encode();
        a.Manager.OnMessage(3, C, MsgType.TransferAccept, refBody, now); // шард 3 выдаёт себя за цель
        b.Manager.OnMessage(3, C, MsgType.TransferCommit, refBody, now); // и за источник
        Assert.Equal(TransferState.Prepared, t.State);
        Assert.Equal(0, b.Game.Activations);
        Run(12);
        Assert.Equal(TransferState.Aborted, t.State);
        Assert.True(a.Game.Live.ContainsKey(Player));
    }

    [Fact]
    public void Begin_Body_RoundTrip()
    {
        var body = new TransferBeginBody(new OpId(1, 42), Player, "Лев", 1, 2, TransferPackage.Pack(Sample), TransferPackage.Hash(Sample));
        var back = TransferBeginBody.Decode(body.Encode());
        Assert.Equal(body.Id, back.Id);
        Assert.Equal(body.Package, back.Package);
        Assert.Equal(body.Hash, back.Hash);
        var r = new TransferRefBody(new OpId(1, 42), Player, 1, 2, "timeout");
        Assert.Equal(r, TransferRefBody.Decode(r.Encode()));
    }
}
