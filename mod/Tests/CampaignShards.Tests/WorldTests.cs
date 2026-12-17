// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Слияние мира без игры (этап 7, CLAUDE.md KO44; ИЗМЕНЕНИЯ J65, J66, J68): операция WorldDelta, разница карт, слияние веток,
// компенсация наград шага брошенной ветки. Карты — урезанный ванильный <map> (только поля, которые трогает слияние).
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;

namespace CampaignShards.Tests;

public sealed class WorldTests
{
    private const ulong A = 76561198000000001, B = 76561198000000002;

    private static XElement Loc(int i, string type = "outpost", int visited = 1, int since = 0) =>
        new("location", new XAttribute("i", i), new XAttribute("type", type), new XAttribute("originaltype", type),
            new XAttribute("Faction", "coalition"), new XAttribute("TimesVisited", visited), new XAttribute("WorldStepsSinceVisited", since),
            new XElement("store", new XAttribute("Identifier", "merchantoutpost"), new XElement("stock", new XAttribute("id", "fuelrod"), new XAttribute("qty", 10))),
            new XElement("missions", new XElement("mission", new XAttribute("prefabid", "salvage1"), new XAttribute("origin", i),
                new XAttribute("destinationindex", i), new XAttribute("worldstepssinceunlocked", 0), new XAttribute("selected", false))));

    private static XElement Map(int w, int current = 0) =>
        new("map", new XAttribute("version", "1.15.34.1"), new XAttribute("currentlocation", current), new XAttribute("worldstepcount", w),
            new XAttribute("seed", "cold"), Loc(0), Loc(1), Loc(2, "city", 0),
            new XElement("connection", new XAttribute("i", 0), new XAttribute("passed", false), new XAttribute("locked", false), new XAttribute("locations", "0,1")),
            new XElement("connection", new XAttribute("i", 1), new XAttribute("passed", false), new XAttribute("locked", true), new XAttribute("locations", "1,2")),
            new XElement("discovered", new XAttribute("indices", "0,1")),
            new XElement("visited", new XAttribute("indices", "0")));

    private static XElement L(XElement map, int i) => map.Elements("location").Single(l => l.Attribute("i")!.Value == i.ToString());

    /// <summary>Сейв шага: W + шаги, у всех посещённых WorldStepsSinceVisited +шаги (как Map.ProgressWorld).</summary>
    private static XElement Step(XElement map, int steps)
    {
        var m = new XElement(map);
        m.SetAttributeValue("worldstepcount", int.Parse(m.Attribute("worldstepcount")!.Value) + steps);
        foreach (var l in m.Elements("location")) { l.SetAttributeValue("WorldStepsSinceVisited", int.Parse(l.Attribute("WorldStepsSinceVisited")!.Value) + steps); }
        return m;
    }

    private static LedgerOp Round(ulong author, ulong counter, ushort shard, uint round, XElement prev, XElement snap, XElement next, long money = 0,
        IReadOnlyList<(string, long)>? rep = null, WorldState? journal = null)
    {
        var (basis, lineage) = (journal ?? new WorldState()).Current(shard);
        var blob = new WorldBlob(uint.Parse(prev.Attribute("worldstepcount")!.Value), basis, WorldState.Extend(lineage, shard, round), money, rep ?? [],
            WorldBlob.Pack(WorldMap.Diff(prev, snap, next)), WorldBlob.Pack(next));
        return new LedgerOp(author, counter, new VectorClock(), LedgerOpKind.WorldDelta, shard, WorldBlob.RoundOp, round,
            uint.Parse(next.Attribute("worldstepcount")!.Value), "", [], blob.Encode());
    }

    private static LedgerOp Applied(ulong author, ulong counter, ushort shard, uint round, WorldState journal, WorldMerged merged)
    {
        var comp = journal.CompensationFor(shard, round, merged);
        var blob = new WorldBlob(0, merged.Included, merged.Lineage, comp.Money, comp.Rep, [], []);
        return new LedgerOp(author, counter, new VectorClock(), LedgerOpKind.WorldDelta, shard, WorldBlob.AppliedOp, round, merged.W, "", [], blob.Encode());
    }

    private static ulong Hash(WorldState w)
    {
        var wr = new WireWriter();
        w.Write(wr);
        return BitConverter.ToUInt64(System.Security.Cryptography.SHA256.HashData(wr.ToArray()), 0);
    }

    [Fact]
    public void OpAndStateRoundTrip()
    {
        var m = Map(10);
        var op = Round(A, 1, 1, 1, m, m, Step(m, 2), 200, [("separatists", 2000)]);
        var back = LedgerOp.Decode(op.Encode());
        Assert.Equal(LedgerOpKind.WorldDelta, back.Kind);
        Assert.Equal(op.Blob, back.Blob);
        Assert.Equal(MsgType.WorldStep, back.WireType);

        var s = new LedgerState();
        s.Apply(back);
        var copy = LedgerState.Read(new WireReader(s.Encode()));
        Assert.Equal(s.Hash(), copy.Hash());
        Assert.Equal(12u, copy.World.Latest[1].W);
        Assert.Equal(200, copy.World.Unsettled[1][1].Money);
    }

    [Fact]
    public void CheckpointBeforeJ68StillLoads()
    {
        // Чекпойнт протокола 2: те же поля без раздела мира в конце.
        var w = new WireWriter();
        w.U16(1); w.U16(1); w.U64(5000);
        w.U16(0); w.U16(0); w.U16(1); w.U16(1); w.U32(3);
        var s = LedgerState.Read(new WireReader(w.ToArray()), worldOptional: true);
        Assert.Equal(5000, s.Quota(1));
        Assert.True(s.World.IsEmpty);
    }

    [Fact]
    public void DiffTakesGameNotStep()
    {
        var prev = Map(10);
        var snap = new XElement(prev);   // конец раунда: миссия 0 сыграна, открыта новая в 1, куплено 3 топливных стержня в 0, захват 2
        L(snap, 0).Element("missions")!.RemoveAll();
        L(snap, 1).Element("missions")!.Add(new XElement("mission", new XAttribute("prefabid", "beacon"), new XAttribute("origin", 1), new XAttribute("destinationindex", 2)));
        L(snap, 0).Element("store")!.Element("stock")!.SetAttributeValue("qty", 7);
        L(snap, 2).SetAttributeValue("type", "outpost_captured");
        var next = Step(snap, 2);
        L(next, 1).Element("missions")!.Elements("mission").Last().Add(new XAttribute("worldstepssinceunlocked", 2), new XAttribute("selected", false));
        L(next, 1).SetAttributeValue("TimesVisited", 2);
        L(next, 1).Add(new XElement("KilledCharacter", new XAttribute("id", 42), new XAttribute("WorldStepsSinceKilled", 0)));
        L(next, 1).SetAttributeValue("takenitems", "fuelrod;7;0;0");
        L(next, 1).Element("store")!.Element("stock")!.SetAttributeValue("qty", 20);   // шаговое пополнение — не игровое
        L(next, 0).SetAttributeValue("type", "city");                                     // шаговая смена — не игровое
        next.Element("discovered")!.SetAttributeValue("indices", "0,1,2");
        next.Elements("connection").First().SetAttributeValue("passed", true);

        var g = WorldMap.Diff(prev, snap, next);
        string Names() => string.Join(" ", g.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("mremove stock visit killed taken madd type disc pass", Names());
        Assert.Equal("-3", g.Element("stock")!.Attribute("d")!.Value);
        Assert.Equal("outpost_captured", g.Element("type")!.Attribute("type")!.Value);
        Assert.Equal("2", g.Element("type")!.Attribute("i")!.Value);
    }

    /// <summary>
    /// Общая точка W=10 -> ветка шарда 1 (2 шага, награда 200, убит 101 в локации 0, шаговая смена типа локации 2 в «city2»),
    /// ветка шарда 2 (1 шаг, награда 150 и восстановление +1, убит 202 и вынесено в локации 1, захват локации 2 в раунде).
    /// Итог одинаков при любом порядке доставки; W = 12; убитые обеих веток; захват бьёт шаговую смену ведущей;
    /// награды шага ведомой снимаются отметкой один раз.
    /// </summary>
    [Fact]
    public void TwoBranchesMeet()
    {
        var m0 = Map(10);
        var zero = Round(A, 1, 1, 1, m0, m0, m0);
        var j = new WorldState();
        j.Apply(zero);
        var common = j.Merge()!;
        Assert.True(j.NeedsApply(2, common));
        Assert.False(j.NeedsApply(1, common));
        var mark2 = Applied(B, 1, 2, 1, j, common);
        j.Apply(mark2);
        Assert.False(j.NeedsApply(2, common));

        var snapA = new XElement(m0);
        var nextA = Step(snapA, 2);
        L(nextA, 0).Add(new XElement("KilledCharacter", new XAttribute("id", 101), new XAttribute("WorldStepsSinceKilled", 0)));
        L(nextA, 2).SetAttributeValue("type", "city2");
        var opA = Round(A, 2, 1, 2, m0, snapA, nextA, 200, [], j);

        var snapB = new XElement(m0);
        L(snapB, 2).SetAttributeValue("type", "outpost_captured");
        L(snapB, 2).SetAttributeValue("Faction", "separatists");
        var nextB = Step(snapB, 1);
        L(nextB, 1).Add(new XElement("KilledCharacter", new XAttribute("id", 202), new XAttribute("WorldStepsSinceKilled", 0)));
        L(nextB, 1).SetAttributeValue("takenitems", "fuelrod;9;0;0");
        var opB = Round(B, 2, 2, 2, m0, snapB, nextB, 150, [("separatists", 1000)], j);

        var x = j.Copy();
        var y = j.Copy();
        x.Apply(opA); x.Apply(opB);
        y.Apply(opB); y.Apply(opA);
        Assert.Equal(Hash(x), Hash(y));
        var mx = x.Merge()!;
        var my = y.Merge()!;
        Assert.Equal(mx.Stamp, my.Stamp);
        Assert.Equal(WorldMap.Hash(mx.Map), WorldMap.Hash(my.Map));
        Assert.Equal(1, mx.Leader);
        Assert.Equal(12u, mx.W);
        Assert.Equal("12", mx.Map.Attribute("worldstepcount")!.Value);
        Assert.True(WorldMap.Killed(L(mx.Map, 0)).ContainsKey(101));
        Assert.True(WorldMap.Killed(L(mx.Map, 1)).ContainsKey(202));
        Assert.Equal(new[] { "fuelrod;9;0;0" }, WorldMap.Taken(L(mx.Map, 1)));
        Assert.Equal("outpost_captured", L(mx.Map, 2).Attribute("type")!.Value);   // игровое бьёт шаговое ведущей
        Assert.Equal("separatists", L(mx.Map, 2).Attribute("Faction")!.Value);
        Assert.True(x.NeedsApply(1, mx));
        Assert.True(x.NeedsApply(2, mx));

        // Компенсация: ведущей — ничего, ведомой — её награды шага.
        Assert.Equal(0, x.CompensationFor(1, 3, mx).Money);
        var c2 = x.CompensationFor(2, 3, mx);
        Assert.Equal(150, c2.Money);
        Assert.Equal(new[] { ("separatists", 1000L) }, c2.Rep);

        // Через состояние журнала: квота шарда 2 -150, репутация -1 — ровно один раз, второй отметкой не повторяется.
        var s = new LedgerState();
        foreach (var op in new[] { zero, mark2, opA, opB }) { s.Apply(op); }
        s.Apply(new LedgerOp(A, 9, new VectorClock(), LedgerOpKind.Rep, 1, 0, 2, 1000, "separatists", []));
        long q2 = s.Quota(2), rep = s.RepValue("separatists");
        var merged = s.World.Merge()!;
        var a1 = Applied(A, 3, 1, 3, s.World, merged);
        s.Apply(a1);
        var a2 = Applied(B, 3, 2, 3, s.World, merged);
        s.Apply(a2);
        Assert.Equal(q2 - 150, s.Quota(2));
        Assert.Equal(rep - 1000, s.RepValue("separatists"));
        Assert.False(s.World.NeedsApply(1, merged));
        Assert.False(s.World.NeedsApply(2, merged));
        var again = Applied(B, 4, 2, 4, s.World, merged);
        s.Apply(again);
        Assert.Equal(q2 - 150, s.Quota(2));

        // Карта шарда: своё (где стоит) — своё, остальное — слитое; отпечаток одинаков.
        var own2 = Map(11, current: 1);
        var mine = WorldMap.ForShard(merged.Map, own2);
        Assert.Equal("1", mine.Attribute("currentlocation")!.Value);
        Assert.Equal(WorldMap.Hash(merged.Map), WorldMap.Hash(mine));
    }

    /// <summary>
    /// Окно перехода (CLAUDE.md KO50; ИЗМЕНЕНИЯ J69): сервер применяет слитый мир, только если тот учёл его последний черновик — по строке
    /// WorldIncluded кадра WorldState (Included слитого мира по этому шарду). Мир до черновика откатил бы сыгранный раунд.
    /// </summary>
    [Fact]
    public void MergedCoversShardRoundOnlyAfterItsDraft()
    {
        var m0 = Map(10);
        var j = new WorldState();
        j.Apply(Round(A, 1, 1, 1, m0, m0, m0));
        j.Apply(Applied(B, 1, 2, 1, j, j.Merge()!));

        var next2 = Step(m0, 1);   // шард 2 ведёт: шаг мира
        L(next2, 1).Add(new XElement("KilledCharacter", new XAttribute("id", 303), new XAttribute("WorldStepsSinceKilled", 0)));
        j.Apply(Round(B, 2, 2, 2, m0, new XElement(m0), next2, journal: j));
        var stale = j.Merge()!;
        Assert.Equal(1u, stale.Included[1]);   // черновик раунда 2 шарда 1 ещё не дошёл — сервер шарда 1 ждёт

        var next1 = new XElement(m0);   // переход шарда 1 без шагов, с убитым
        L(next1, 0).Add(new XElement("KilledCharacter", new XAttribute("id", 404), new XAttribute("WorldStepsSinceKilled", 0)));
        j.Apply(Round(A, 2, 1, 2, m0, new XElement(m0), next1, journal: j));
        var fresh = j.Merge()!;
        Assert.Equal(2u, fresh.Included[1]);
        Assert.Equal(2, fresh.Leader);
        Assert.Equal(11u, fresh.W);
        Assert.True(j.NeedsApply(1, fresh));
        Assert.True(WorldMap.Killed(L(fresh.Map, 0)).ContainsKey(404));
        Assert.True(WorldMap.Killed(L(fresh.Map, 1)).ContainsKey(303));

        // Строка кадра переживает кодек.
        var f = new EconomyFrame(EconomyKind.WorldState, fresh.Leader, fresh.W, true, fresh.Stamp, "<map/>",
            [new ManifestLine(EconomyFrame.WorldIncluded, "1", (int)fresh.Included[1])]);
        var g = EconomyFrame.Decode(f.Encode());
        Assert.Equal(2, g.Manifest!.Single(l => l.Store == EconomyFrame.WorldIncluded).Quantity);
    }

    /// <summary>
    /// Q36 (ИЗМЕНЕНИЯ J73): шард 2 стоит в локации 2, ведущий шард 1 (в локации 0) шагом сменил ей тип, убрал магазин и миссии,
    /// поднял радиацию ей и соседу 1. Слитый мир: локация 2 — от шарда 2 (тип, магазин, миссии, радиация), плюс игровое веток,
    /// которых в его карте нет (убитый 101 ведущего, 303 шарда 3); соседу 1 радиация — не больше, чем у шарда 2. Шард 3 в той же
    /// локации с меньшим W — не хозяин. Итог одинаков при любом порядке доставки.
    /// </summary>
    [Fact]
    public void HotShardLocationKeepsItsOwnStep()
    {
        const ulong C = 76561198000000003;
        var m0 = Map(10);
        var zero = Round(A, 1, 1, 1, m0, m0, m0);
        var j = new WorldState();
        j.Apply(zero);
        j.Apply(Applied(B, 1, 2, 1, j, j.Merge()!));
        j.Apply(Applied(C, 1, 3, 1, j, j.Merge()!));

        var nextA = Step(m0, 3);   // ведущий: 3 шага, стоит в 0
        var a2 = L(nextA, 2);
        a2.SetAttributeValue("type", "abandoned");
        a2.Elements("store").Remove();
        a2.Element("missions")!.RemoveAll();
        a2.SetAttributeValue(WorldMap.TurnsInRadiationAttr, 5);
        L(nextA, 1).SetAttributeValue(WorldMap.TurnsInRadiationAttr, 3);
        L(nextA, 0).SetAttributeValue(WorldMap.TurnsInRadiationAttr, 4);   // сосед 1, не шарда 2 — от ведущего
        a2.Add(new XElement("KilledCharacter", new XAttribute("id", 101), new XAttribute("WorldStepsSinceKilled", 0)));
        var opA = Round(A, 2, 1, 2, m0, new XElement(m0), nextA, journal: j);

        var nextB = Step(m0, 2);   // шард 2 перешёл в 2: свою локацию шаг не трогает
        nextB.SetAttributeValue("currentlocation", 2);
        L(nextB, 2).Add(new XElement("KilledCharacter", new XAttribute("id", 202), new XAttribute("WorldStepsSinceKilled", 0)));
        var opB = Round(B, 2, 2, 2, m0, new XElement(m0), nextB, journal: j);

        var nextC = Step(m0, 1);   // шард 3 тоже в 2, W меньше
        nextC.SetAttributeValue("currentlocation", 2);
        L(nextC, 2).SetAttributeValue("type", "city_c");
        L(nextC, 2).Add(new XElement("KilledCharacter", new XAttribute("id", 303), new XAttribute("WorldStepsSinceKilled", 0)));
        var opC = Round(C, 2, 3, 2, m0, new XElement(m0), nextC, journal: j);

        var ops = new[] { opA, opB, opC };
        WorldMerged? first = null;
        foreach (var order in new[] { new[] { 0, 1, 2 }, [2, 1, 0], [1, 2, 0], [2, 0, 1] })
        {
            var x = j.Copy();
            foreach (int k in order) { x.Apply(ops[k]); }
            var m = x.Merge()!;
            first ??= m;
            Assert.Equal(first.Stamp, m.Stamp);
            Assert.Equal(WorldMap.Hash(first.Map), WorldMap.Hash(m.Map));
        }
        var mg = first!;
        Assert.Equal(1, mg.Leader);
        Assert.Equal(13u, mg.W);
        Assert.Equal(new[] { ((ushort)2, 2) }, mg.Spared);
        var l2 = L(mg.Map, 2);
        Assert.Equal("city", l2.Attribute("type")!.Value);                                   // тип — не «abandoned» ведущего
        Assert.Equal(10, WorldMap.Stock(l2)[("merchantoutpost", "fuelrod")]);                // магазин на месте
        Assert.True(WorldMap.Missions(l2).ContainsKey("salvage1|2|2"));                      // миссии не истекли
        Assert.Equal(0, WorldMap.TurnsInRadiation(l2));
        Assert.Equal(new[] { 101, 202, 303 }, WorldMap.Killed(l2).Keys.Order());              // игровое всех веток
        Assert.Equal(0, WorldMap.TurnsInRadiation(L(mg.Map, 1)));                            // сосед шарда 2 — как у него
        Assert.Equal(4, WorldMap.TurnsInRadiation(L(mg.Map, 0)));                            // остальное — от ведущего
        Assert.Equal("13", mg.Map.Attribute("worldstepcount")!.Value);

        // Ведущий стоит там же, где шард 2 (локация 0 у обоих в прочих тестах), — щадит сам, правило не нужно.
        var k0 = new WorldState();
        k0.Apply(zero);
        k0.Apply(Round(B, 2, 2, 1, m0, new XElement(m0), Step(m0, 1)));
        Assert.Empty(k0.Merge()!.Spared);
    }

    /// <summary>Первые раунды двух шардов, не видевших друг друга: состояние журнала одно при любом порядке (CRDT, KO11).</summary>
    [Fact]
    public void StateDoesNotDependOnOrder()
    {
        var m0 = Map(10);
        var mb = Step(m0, 1);
        L(mb, 1).Add(new XElement("KilledCharacter", new XAttribute("id", 7), new XAttribute("WorldStepsSinceKilled", 0)));
        var a = Round(A, 1, 1, 1, m0, m0, Step(m0, 1));
        var b = Round(B, 1, 2, 1, m0, m0, mb, 50);
        var x = new LedgerState();
        x.Apply(a); x.Apply(b);
        var y = new LedgerState();
        y.Apply(b); y.Apply(a);
        Assert.Equal(x.Hash(), y.Hash());
        Assert.Equal(2, x.World.Records.Count);
        // Равные W: ведущий — меньший номер шарда; игровое шарда 2 — поверх.
        var m = x.World.Merge()!;
        Assert.Equal(1, m.Leader);
        Assert.True(WorldMap.Killed(L(m.Map, 1)).ContainsKey(7));
        Assert.Equal(m.Stamp, y.World.Merge()!.Stamp);
    }

    // ---------------- Финал кампании (SH51–SH52, J86) ----------------

    [Fact]
    public void CampaignEnd_DropsWorldOfEarlierLoop_OrderIndependent()
    {
        var m = Map(10);
        var before = Round(A, 1, 1, 1, m, m, Step(m, 2));                         // петля 0: карта до сброса
        var end = new LedgerOp(B, 1, new VectorClock(), LedgerOpKind.CampaignEnd, 2, 0, 1, 0, "", []);
        var reset = Map(12);
        var after = Round(B, 2, 2, 2, reset, reset, Step(reset, 1)) with { Text = "1" };   // петля 1: шард 2 после финала
        Assert.Equal((0u, 1u), (LedgerOp.LoopOf(before), LedgerOp.LoopOf(after)));

        var back = LedgerOp.Decode(end.Encode());
        Assert.Equal((LedgerOpKind.CampaignEnd, 1u, MsgType.SyncBatch), (back.Kind, back.Round, back.WireType));
        Assert.Contains("campaign end", back.ToString());

        var x = new LedgerState();
        foreach (var op in new[] { before, end, after }) { x.Apply(op); }
        var y = new LedgerState();
        foreach (var op in new[] { end, before, after }) { y.Apply(op); }   // параллельная финалу операция прежней петли — тоже мимо
        Assert.Equal(1u, x.SavedRound(LedgerState.LoopKey));
        Assert.Equal([(ushort)2], x.World.Latest.Keys);
        Assert.Equal(x.Hash(), y.Hash());
        Assert.Equal(2, x.World.Merge()!.Leader);

        // Регистр-максимум: меньшая петля не опускает и мира не трогает.
        x.Apply(new LedgerOp(A, 2, new VectorClock(), LedgerOpKind.CampaignEnd, 1, 0, 0, 0, "", []));
        Assert.Equal(1u, x.SavedRound(LedgerState.LoopKey));
        Assert.Equal(x.Hash(), y.Hash());
        var copy = LedgerState.Read(new WireReader(x.Encode()));
        Assert.Equal(x.Hash(), copy.Hash());
    }
}
