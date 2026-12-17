// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Слияние мира кампании (этап 7, CLAUDE.md KO44; ИЗМЕНЕНИЯ J65, J66, J68). Ядро без игры: только XML ванильного <map>.
//   операция WorldDelta на сейве шарда после раунда = игровое (прошлый сейв -> конец раунда, граница — хук RoundEnded, EN167)
//     + карта целиком после шага (из неё берётся шаговое, если шард — ведущий);
//   слитый мир = карта ведущего (больше всех WorldStepCount; равенство — меньший номер шарда) + игровое всех веток, которого в ней
//     ещё нет; WorldStepCount = max (EN179); своё у шарда (где стоит, куда выбран курс, выбранные миссии) не сливается;
//     локация, где стоит другой шард, — шаговое от него, не от ведущего (Q36, J73; ваниль щадит свою CurrentLocation, EN89);
//   отметка «применил» — шард загрузил слитый мир; с ней — компенсация наград шага, если его ветка брошена (J66, Q77).
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

/// <summary>Отрезок истории шагов: шаги шарда Shard его раундов From…To.</summary>
public readonly record struct WorldSegment(ushort Shard, uint From, uint To);

/// <summary>Тело операции WorldDelta (Blob). Круглая — всё; отметка «применил» — без Game и Map.</summary>
public sealed record WorldBlob(
    uint WBefore,
    IReadOnlyDictionary<ushort, uint> Basis,
    IReadOnlyList<WorldSegment> Lineage,
    long Money,
    IReadOnlyList<(string Faction, long Milli)> Rep,
    byte[] Game,
    byte[] Map)
{
    /// <summary>LedgerOp.To круглой операции: разница сейвов после раунда.</summary>
    public const ushort RoundOp = 0;
    /// <summary>LedgerOp.To отметки: шард загрузил слитый мир (Basis = что в нём есть, Money/Rep = компенсация).</summary>
    public const ushort AppliedOp = 1;
    private const byte Version = 1;

    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8(Version);
        w.U32(WBefore);
        WorldState.WriteVector(w, Basis);
        WorldState.WriteLineage(w, Lineage);
        w.U64(unchecked((ulong)Money));
        w.U16((ushort)Rep.Count);
        foreach (var (f, m) in Rep) { w.Str(f); w.U64(unchecked((ulong)m)); }
        w.Bytes(Game);
        w.Bytes(Map);
        return w.ToArray();
    }

    public static WorldBlob Decode(byte[] b)
    {
        var r = new WireReader(b);
        if (r.U8() != Version) { throw new MalformedFrameException("unknown world blob version"); }
        uint wb = r.U32();
        var basis = WorldState.ReadVector(r);
        var lineage = WorldState.ReadLineage(r);
        long money = unchecked((long)r.U64());
        var rep = new List<(string, long)>();
        for (int i = 0, n = r.U16(); i < n; i++) { rep.Add((r.Str(), unchecked((long)r.U64()))); }
        var game = r.Bytes();
        var map = r.Bytes();
        r.ExpectEnd();
        return new WorldBlob(wb, basis, lineage, money, rep, game, map);
    }

    public static byte[] Pack(XElement el)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(el.ToString(SaveOptions.DisableFormatting));
            gz.Write(bytes, 0, bytes.Length);
        }
        return ms.ToArray();
    }

    public static XElement Unpack(byte[] gz)
    {
        using var ms = new MemoryStream(gz);
        using var z = new GZipStream(ms, CompressionMode.Decompress);
        using var sr = new StreamReader(z, Encoding.UTF8);
        return XElement.Parse(sr.ReadToEnd());
    }
}

/// <summary>Компенсация наград шага брошенной ветки (J66): снять с квоты шарда и с репутации.</summary>
public sealed record WorldCompensation(long Money, IReadOnlyList<(string Faction, long Milli)> Rep);

/// <summary>Слитый мир: карта и что о ней знать, чтобы применить и отметить.</summary>
public sealed record WorldMerged(
    ushort Leader, uint LeaderRound, uint W, IReadOnlyDictionary<ushort, uint> Included, IReadOnlyList<WorldSegment> Lineage, XElement Map)
{
    /// <summary>Отпечаток слитого мира: одинаков у всех узлов с одинаковым журналом.</summary>
    public string Stamp => $"L{Leader}r{LeaderRound} W{W} I[{string.Join(",", Included.Select(kv => $"{kv.Key}:{kv.Value}"))}]";

    /// <summary>Локации других шардов, чьё шаговое взято от них, а не от ведущего (Q36, J73): (шард, номер локации).</summary>
    public IReadOnlyList<(ushort Shard, int Location)> Spared { get; init; } = [];
}

/// <summary>
/// Мир в состоянии журнала (CRDT): у каждого шарда последняя круглая операция (её карта) и текущее «что в его карте»;
/// игровое круглых операций, которого ещё нет у кого-то из шардов; награды шага, ещё не сведённые отметкой.
/// Регистры берут большее по (раунд, вид, автор, счётчик), множества только растут; несведённые награды шарда снимает его же
/// отметка (операции одного автора доставляются по порядку) — поэтому итог не зависит от порядка доставки.
/// </summary>
public sealed class WorldState
{
    public sealed record RoundEntry(uint Round, ulong Author, ulong Counter, uint W, WorldBlob Blob);
    public sealed record ShardEntry(uint Round, bool Applied, ulong Author, ulong Counter, uint W,
        IReadOnlyDictionary<ushort, uint> Included, IReadOnlyList<WorldSegment> Lineage);
    public sealed record GameRecord(ulong Author, ulong Counter, uint WBefore, byte[] Game);
    public sealed record StepReward(long Money, IReadOnlyList<(string Faction, long Milli)> Rep);

    public SortedDictionary<ushort, RoundEntry> Latest { get; } = new();
    public SortedDictionary<ushort, ShardEntry> Shards { get; } = new();
    public SortedDictionary<(ushort Shard, uint Round), GameRecord> Records { get; } = new();
    public SortedDictionary<ushort, SortedDictionary<uint, StepReward>> Unsettled { get; } = new();
    public SortedDictionary<ushort, uint> Settled { get; } = new();

    public bool IsEmpty => Latest.Count == 0 && Shards.Count == 0;

    /// <summary>Короткая подпись — заметить, что мир изменился, без сравнения карт.</summary>
    public string Signature() =>
        string.Join(";", Latest.Select(kv => $"{kv.Key}:{kv.Value.Round}:{kv.Value.Counter}"))
        + "|" + string.Join(";", Shards.Select(kv => $"{kv.Key}:{kv.Value.Round}:{kv.Value.Applied}:{kv.Value.Counter}"))
        + "|" + Records.Count;

    /// <summary>Что есть в карте после круглой операции: основа + все свои раунды до неё (своя карта копит своё игровое).</summary>
    public static Dictionary<ushort, uint> IncludedOf(ushort shard, uint round, IReadOnlyDictionary<ushort, uint> basis)
    {
        var d = new Dictionary<ushort, uint>(basis);
        d[shard] = Math.Max(d.TryGetValue(shard, out uint v) ? v : 0, round);
        return d;
    }

    public static bool Covers(IReadOnlyDictionary<ushort, uint> v, ushort shard, uint round) => v.TryGetValue(shard, out uint r) && r >= round;

    public static bool InLineage(IReadOnlyList<WorldSegment> lineage, ushort shard, uint round) =>
        lineage.Any(s => s.Shard == shard && s.From <= round && round <= s.To);

    /// <summary>История шагов карты после своего раунда: продолжить свой отрезок или начать новый.</summary>
    public static List<WorldSegment> Extend(IReadOnlyList<WorldSegment> lineage, ushort shard, uint round)
    {
        var l = lineage.ToList();
        if (l.Count > 0 && l[^1].Shard == shard) { l[^1] = l[^1] with { To = round }; }
        else { l.Add(new WorldSegment(shard, round, round)); }
        return l;
    }

    private static int Cmp((uint, int, ulong, ulong) a, (uint, int, ulong, ulong) b) => a.CompareTo(b);

    /// <summary>Применить операцию WorldDelta; у отметки «применил» вернуть компенсацию (ровно один раз — операция доставляется один раз).</summary>
    public WorldCompensation? Apply(LedgerOp op)
    {
        var blob = WorldBlob.Decode(op.Blob ?? []);
        uint w = unchecked((uint)op.Amount);
        bool applied = op.To == WorldBlob.AppliedOp;
        var key = (op.Round, applied ? 1 : 0, op.Author, op.Counter);
        if (!applied)
        {
            if (!Latest.TryGetValue(op.Shard, out var l) || Cmp((l.Round, 0, l.Author, l.Counter), key) < 0)
            {
                Latest[op.Shard] = new RoundEntry(op.Round, op.Author, op.Counter, w, blob);
            }
            var rk = (op.Shard, op.Round);
            if (!Records.TryGetValue(rk, out var g) || (g.Author, g.Counter).CompareTo((op.Author, op.Counter)) < 0)
            {
                Records[rk] = new GameRecord(op.Author, op.Counter, blob.WBefore, blob.Game);
            }
            if (op.Round > (Settled.TryGetValue(op.Shard, out uint st) ? st : 0) && (blob.Money != 0 || blob.Rep.Count > 0))
            {
                if (!Unsettled.TryGetValue(op.Shard, out var u)) { Unsettled[op.Shard] = u = new(); }
                u[op.Round] = new StepReward(blob.Money, blob.Rep);
            }
        }
        var included = applied ? new Dictionary<ushort, uint>(blob.Basis) : IncludedOf(op.Shard, op.Round, blob.Basis);
        if (!Shards.TryGetValue(op.Shard, out var s) || Cmp((s.Round, s.Applied ? 1 : 0, s.Author, s.Counter), key) < 0)
        {
            Shards[op.Shard] = new ShardEntry(op.Round, applied, op.Author, op.Counter, w, included, blob.Lineage);
        }
        WorldCompensation? comp = null;
        if (applied)
        {
            Settled[op.Shard] = Math.Max(Settled.TryGetValue(op.Shard, out uint st) ? st : 0, op.Round);
            if (Unsettled.TryGetValue(op.Shard, out var u))
            {
                foreach (uint r in u.Keys.Where(r => r <= op.Round).ToList()) { u.Remove(r); }
                if (u.Count == 0) { Unsettled.Remove(op.Shard); }
            }
            comp = new WorldCompensation(blob.Money, blob.Rep);
        }
        // Игровое не чистится: «уже есть у всех известных шардов» зависит от порядка доставки (шард, чьей круглой операции
        // ещё не видно, мог её не иметь) — CRDT разошёлся бы. Записи малы (разница раунда), растут на раунд; карта (основной
        // вес) — одна на шард в Latest. Чистка по устойчивому условию — вопрос (CLAUDE.md Q78).
        return comp;
    }

    /// <summary>
    /// Слитый мир (KO44, предложение J65 §3): карта ведущего + игровое веток, которого в ней нет, по порядку (шард, раунд).
    /// null — круглых операций ещё нет.
    /// </summary>
    public WorldMerged? Merge()
    {
        if (Latest.Count == 0) { return null; }
        var (leader, top) = Latest.OrderByDescending(kv => kv.Value.W).ThenBy(kv => kv.Key).First();
        var map = WorldBlob.Unpack(top.Blob.Map);
        var included = IncludedOf(leader, top.Round, top.Blob.Basis);
        foreach (var ((shard, round), rec) in Records)
        {
            if (Covers(included, shard, round)) { continue; }
            WorldMap.ApplyGame(map, WorldBlob.Unpack(rec.Game), top.W, rec.WBefore);
            included[shard] = Math.Max(included.TryGetValue(shard, out uint v) ? v : 0, round);
        }
        var spared = SpareShardLocations(map, leader, top.W);
        map.SetAttributeValue("worldstepcount", top.W);
        return new WorldMerged(leader, top.Round, top.W, new SortedDictionary<ushort, uint>(included), top.Blob.Lineage, map) { Spared = spared };
    }

    /// <summary>
    /// Локации, где стоят другие шарды (CLAUDE.md Q36 -> KO51; ИЗМЕНЕНИЯ J73). Шаг ведущего щадит только его CurrentLocation (EN89):
    /// локации шарда X он сменил бы тип, почистил магазин, истёк миссии, поднял радиацию — у X под ногами. Ваниль X щадит свою
    /// CurrentLocation сама, поэтому «шаговое» этой локации берётся от X: её элемент из последней карты X (круглая операция) + игровое
    /// записей, которых в карте X нет, по порядку (шард, раунд). Радиация — от ведущего, но соседям локации X — не больше, чем у X
    /// (ваниль не двигает её у CurrentLocation и соседей, Radiation.cs:72). Где стоит X — атрибут currentlocation его карты в
    /// журнале (не Heartbeat): итог — функция состояния журнала, от порядка доставки не зависит. Горячий или холодный X — журнал
    /// не знает (KO38): щадится место каждого шарда с круглой операцией, пока он не уйдёт или там не встанет шард с большим W.
    /// </summary>
    private List<(ushort Shard, int Location)> SpareShardLocations(XElement map, ushort leader, uint wMerged)
    {
        var locs = WorldMap.Locations(map);
        int leaderAt = WorldMap.CurrentLocation(map);
        // Одна локация — один хозяин: больший W, равные — меньший номер шарда (как ведущий, KO47).
        var owners = new SortedDictionary<int, (ushort Shard, RoundEntry Entry, XElement Map)>();
        foreach (var (shard, entry) in Latest.OrderByDescending(kv => kv.Value.W).ThenBy(kv => kv.Key))
        {
            if (shard == leader) { continue; }
            var own = WorldBlob.Unpack(entry.Blob.Map);
            int at = WorldMap.CurrentLocation(own);
            if (at < 0 || at == leaderAt || !locs.ContainsKey(at) || owners.ContainsKey(at)) { continue; }
            owners[at] = (shard, entry, own);
        }
        foreach (var (at, (shard, entry, own)) in owners)
        {
            if (!WorldMap.Locations(own).TryGetValue(at, out var ownLoc)) { continue; }
            var loc = new XElement(ownLoc);
            var inOwn = IncludedOf(shard, entry.Round, entry.Blob.Basis);
            foreach (var ((s, r), rec) in Records)
            {
                if (Covers(inOwn, s, r)) { continue; }
                WorldMap.ApplyGameAt(loc, at, WorldBlob.Unpack(rec.Game), wMerged, rec.WBefore);
            }
            locs[at].ReplaceWith(loc);
        }
        // Радиация соседей — после всех замен: минимум по всем хозяевам, от порядка не зависит.
        locs = WorldMap.Locations(map);
        foreach (var (at, (_, _, own)) in owners)
        {
            var ownLocs = WorldMap.Locations(own);
            foreach (int n in WorldMap.Neighbours(map, at))
            {
                if (!locs.TryGetValue(n, out var nl) || !ownLocs.TryGetValue(n, out var ol)) { continue; }
                int mine = WorldMap.TurnsInRadiation(ol);
                if (mine < WorldMap.TurnsInRadiation(nl)) { nl.SetAttributeValue(WorldMap.TurnsInRadiationAttr, mine); }
            }
        }
        return owners.Select(kv => (kv.Value.Shard, kv.Key)).ToList();
    }

    /// <summary>Нужно ли шарду загрузить слитый мир: его карта не та же история шагов или в ней нет чьего-то игрового.</summary>
    public bool NeedsApply(ushort shard, WorldMerged merged)
    {
        if (!Shards.TryGetValue(shard, out var s)) { return true; }
        return s.W != merged.W || !s.Lineage.SequenceEqual(merged.Lineage)
            || merged.Included.Any(kv => !Covers(s.Included, kv.Key, kv.Value));
    }

    /// <summary>Компенсация шарда при применении (J66): награды его несведённых раундов, чьих шагов нет в истории слитого мира.</summary>
    public WorldCompensation CompensationFor(ushort shard, uint uptoRound, WorldMerged merged)
    {
        long money = 0;
        var rep = new SortedDictionary<string, long>(StringComparer.Ordinal);
        if (Unsettled.TryGetValue(shard, out var u))
        {
            foreach (var (round, reward) in u.Where(kv => kv.Key <= uptoRound))
            {
                if (InLineage(merged.Lineage, shard, round)) { continue; }
                money += reward.Money;
                foreach (var (f, m) in reward.Rep) { rep[f] = (rep.TryGetValue(f, out long x) ? x : 0) + m; }
            }
        }
        return new WorldCompensation(money, rep.Where(kv => kv.Value != 0).Select(kv => (kv.Key, kv.Value)).ToList());
    }

    /// <summary>Основа и история для следующей круглой операции шарда: из его текущей записи (круглой или отметки).</summary>
    public (IReadOnlyDictionary<ushort, uint> Basis, IReadOnlyList<WorldSegment> Lineage) Current(ushort shard) =>
        Shards.TryGetValue(shard, out var s) ? (s.Included, s.Lineage) : (new Dictionary<ushort, uint>(), []);

    public WorldState Copy()
    {
        var c = new WorldState();
        foreach (var (k, v) in Latest) { c.Latest[k] = v; }
        foreach (var (k, v) in Shards) { c.Shards[k] = v; }
        foreach (var (k, v) in Records) { c.Records[k] = v; }
        foreach (var (k, v) in Unsettled) { c.Unsettled[k] = new SortedDictionary<uint, StepReward>(v); }
        foreach (var (k, v) in Settled) { c.Settled[k] = v; }
        return c;
    }

    // ---------- Запись: каноническая (словари отсортированы) — входит в хеш состояния журнала (KO11). ----------

    public static void WriteVector(WireWriter w, IReadOnlyDictionary<ushort, uint> v)
    {
        w.U16((ushort)v.Count);
        foreach (var (k, r) in v.OrderBy(kv => kv.Key)) { w.U16(k); w.U32(r); }
    }

    public static Dictionary<ushort, uint> ReadVector(WireReader r)
    {
        var d = new Dictionary<ushort, uint>();
        for (int i = 0, n = r.U16(); i < n; i++) { d[r.U16()] = r.U32(); }
        return d;
    }

    public static void WriteLineage(WireWriter w, IReadOnlyList<WorldSegment> l)
    {
        w.U16((ushort)l.Count);
        foreach (var s in l) { w.U16(s.Shard); w.U32(s.From); w.U32(s.To); }
    }

    public static List<WorldSegment> ReadLineage(WireReader r)
    {
        var l = new List<WorldSegment>();
        for (int i = 0, n = r.U16(); i < n; i++) { l.Add(new WorldSegment(r.U16(), r.U32(), r.U32())); }
        return l;
    }

    public void Write(WireWriter w)
    {
        w.U16((ushort)Latest.Count);
        foreach (var (k, v) in Latest) { w.U16(k); w.U32(v.Round); w.U64(v.Author); w.U64(v.Counter); w.U32(v.W); w.Bytes(v.Blob.Encode()); }
        w.U16((ushort)Shards.Count);
        foreach (var (k, v) in Shards)
        {
            w.U16(k); w.U32(v.Round); w.U8(v.Applied ? (byte)1 : (byte)0); w.U64(v.Author); w.U64(v.Counter); w.U32(v.W);
            WriteVector(w, v.Included);
            WriteLineage(w, v.Lineage);
        }
        w.U32((uint)Records.Count);
        foreach (var ((s, r), v) in Records) { w.U16(s); w.U32(r); w.U64(v.Author); w.U64(v.Counter); w.U32(v.WBefore); w.Bytes(v.Game); }
        w.U16((ushort)Unsettled.Count);
        foreach (var (s, u) in Unsettled)
        {
            w.U16(s);
            w.U16((ushort)u.Count);
            foreach (var (r, rw) in u)
            {
                w.U32(r); w.U64(unchecked((ulong)rw.Money));
                w.U16((ushort)rw.Rep.Count);
                foreach (var (f, m) in rw.Rep) { w.Str(f); w.U64(unchecked((ulong)m)); }
            }
        }
        w.U16((ushort)Settled.Count);
        foreach (var (s, r) in Settled) { w.U16(s); w.U32(r); }
    }

    public static WorldState Read(WireReader r)
    {
        var s = new WorldState();
        for (int i = 0, n = r.U16(); i < n; i++)
        {
            ushort k = r.U16();
            s.Latest[k] = new RoundEntry(r.U32(), r.U64(), r.U64(), r.U32(), WorldBlob.Decode(r.Bytes()));
        }
        for (int i = 0, n = r.U16(); i < n; i++)
        {
            ushort k = r.U16();
            uint round = r.U32();
            bool applied = r.U8() == 1;
            ulong a = r.U64(), c = r.U64();
            uint w = r.U32();
            s.Shards[k] = new ShardEntry(round, applied, a, c, w, ReadVector(r), ReadLineage(r));
        }
        uint nr = r.U32();
        if (nr > 1_000_000) { throw new MalformedFrameException("world records too many"); }
        for (uint i = 0; i < nr; i++)
        {
            ushort sh = r.U16();
            uint round = r.U32();
            s.Records[(sh, round)] = new GameRecord(r.U64(), r.U64(), r.U32(), r.Bytes());
        }
        for (int i = 0, n = r.U16(); i < n; i++)
        {
            ushort sh = r.U16();
            var u = new SortedDictionary<uint, StepReward>();
            for (int j = 0, m = r.U16(); j < m; j++)
            {
                uint round = r.U32();
                long money = unchecked((long)r.U64());
                var rep = new List<(string, long)>();
                for (int q = 0, nq = r.U16(); q < nq; q++) { rep.Add((r.Str(), unchecked((long)r.U64()))); }
                u[round] = new StepReward(money, rep);
            }
            s.Unsettled[sh] = u;
        }
        for (int i = 0, n = r.U16(); i < n; i++) { s.Settled[r.U16()] = r.U32(); }
        return s;
    }

    public List<string> DiffTo(WorldState t)
    {
        var lines = new List<string>();
        foreach (ushort k in Latest.Keys.Union(t.Latest.Keys).Order())
        {
            string a = Latest.TryGetValue(k, out var x) ? $"r{x.Round} W{x.W}" : "-", b = t.Latest.TryGetValue(k, out var y) ? $"r{y.Round} W{y.W}" : "-";
            if (a != b) { lines.Add($"world shard {k} map {a} -> {b}"); }
        }
        if (Records.Count != t.Records.Count) { lines.Add($"world records {Records.Count} -> {t.Records.Count}"); }
        return lines;
    }
}

/// <summary>
/// Ванильный &lt;map&gt; сейва как XML (формат — gh:Barotrauma/BarotraumaShared/SharedSource/Map/Map/Map.cs:2104, Location.cs:2660):
/// разница «прошлый сейв -> конец раунда -> новый сейв» (игровое) и наложение игрового на чужую карту.
/// </summary>
public static class WorldMap
{
    /// <summary>Атрибуты &lt;map&gt;, которые у каждого шарда свои: где стоит, куда идёт (KO44: не сливаются).</summary>
    public static readonly string[] OwnAttributes = ["version", "currentlocation", "selectedlocation", "currentlocationconnection"];

    public static Dictionary<int, XElement> Locations(XElement map) => Indexed(map, "location");
    public static Dictionary<int, XElement> Connections(XElement map) => Indexed(map, "connection");

    private static Dictionary<int, XElement> Indexed(XElement map, string name)
    {
        var d = new Dictionary<int, XElement>();
        foreach (var e in map.Elements(name)) { if (int.TryParse(e.Attribute("i")?.Value, out int i)) { d[i] = e; } }
        return d;
    }

    private static int Int(XElement e, string attr, int def = 0) => int.TryParse(e.Attribute(attr)?.Value, out int v) ? v : def;
    private static bool Bool(XElement e, string attr) => bool.TryParse(e.Attribute(attr)?.Value, out bool v) && v;

    public static List<int> Indices(XElement map, string element, string attr = "indices")
    {
        string? s = map.Element(element)?.Attribute(attr)?.Value;
        return string.IsNullOrEmpty(s) ? [] : s.Split(',').Select(x => int.TryParse(x, out int v) ? v : -1).Where(v => v >= 0).ToList();
    }

    /// <summary>Убитые NPC локации: Identifier -> WorldStepsSinceKilled (Location.cs:891, элемент KilledCharacter).</summary>
    public static Dictionary<int, int> Killed(XElement loc)
    {
        var d = new Dictionary<int, int>();
        foreach (var e in loc.Elements().Where(e => e.Name.LocalName.Equals("killedcharacter", StringComparison.OrdinalIgnoreCase)))
        {
            d[Int(e, "id")] = Int(e, "WorldStepsSinceKilled");
        }
        return d;
    }

    /// <summary>Вынесенное с аванпоста: «префаб;OriginalID;контейнер;модуль» (Location.cs:2757, ключ устойчив — EN177).</summary>
    public static List<string> Taken(XElement loc)
    {
        string? s = loc.Attribute("takenitems")?.Value;
        return string.IsNullOrEmpty(s) ? [] : s.Split(',').ToList();
    }

    /// <summary>Ключ миссии (J65 §2): префаб, откуда, куда — индексами локаций; «шаг открытия» хранится рядом.</summary>
    public static string MissionKey(XElement m) => $"{m.Attribute("prefabid")?.Value}|{m.Attribute("origin")?.Value}|{m.Attribute("destinationindex")?.Value}";

    public static Dictionary<string, XElement> Missions(XElement loc)
    {
        var d = new Dictionary<string, XElement>();
        foreach (var m in loc.Element("missions")?.Elements("mission") ?? []) { d.TryAdd(MissionKey(m), m); }
        return d;
    }

    /// <summary>Остаток магазинов локации: (магазин, предмет) -> штук (StoreInfo.Save, Location.cs:734).</summary>
    public static Dictionary<(string Store, string Item), int> Stock(XElement loc)
    {
        var d = new Dictionary<(string, string), int>();
        foreach (var st in loc.Elements("store"))
        {
            string store = st.Attribute("Identifier")?.Value ?? "";
            foreach (var it in st.Elements("stock")) { d[(store, it.Attribute("id")?.Value ?? "")] = Int(it, "qty"); }
        }
        return d;
    }

    private static readonly string[] TypeAttributes = ["type", "Faction", "SecondaryFaction"];

    /// <summary>
    /// Игровое раунда (J65 §2–§3). <paramref name="prev"/> — карта прошлого сейва, <paramref name="round"/> — снимок на
    /// хуке RoundEnded (только типы, фракции, магазины и миссии — EN170), <paramref name="next"/> — карта нового сейва.
    /// Только растущее и только изменения раунда: шаговое отсюда не берётся.
    /// </summary>
    public static XElement Diff(XElement prev, XElement round, XElement next)
    {
        var game = new XElement("game");
        uint wAfter = (uint)Int(next, "worldstepcount");
        var pl = Locations(prev);
        var rl = Locations(round);
        foreach (var (i, n) in Locations(next).OrderBy(kv => kv.Key))
        {
            if (!pl.TryGetValue(i, out var p)) { continue; }
            int dv = Int(n, "TimesVisited") - Int(p, "TimesVisited");
            if (dv > 0)
            {
                game.Add(new XElement("visit", new XAttribute("i", i), new XAttribute("dt", dv),
                    new XAttribute("last", Math.Max(0, (int)wAfter - Int(n, "WorldStepsSinceVisited")))));
            }
            var pk = Killed(p);
            var nk = Killed(n);
            foreach (var (id, steps) in nk.Where(kv => !pk.ContainsKey(kv.Key)).OrderBy(kv => kv.Key))
            {
                game.Add(new XElement("killed", new XAttribute("i", i), new XAttribute("id", id), new XAttribute("steps", steps)));
            }
            foreach (int id in pk.Keys.Where(id => !nk.ContainsKey(id)).Order())
            {
                game.Add(new XElement("unkilled", new XAttribute("i", i), new XAttribute("id", id)));
            }
            var pt = Taken(p).ToHashSet();
            foreach (string t in Taken(n).Where(t => !pt.Contains(t)))
            {
                game.Add(new XElement("taken", new XAttribute("i", i), new XAttribute("v", t)));
            }
            if (!rl.TryGetValue(i, out var r)) { continue; }
            // Смена типа в раунде (захват, миссия) — игровое, бьёт шаговое ведущего (J63, J65 §3).
            if (r.Attribute("type")?.Value is { } rt && rt != p.Attribute("type")?.Value)
            {
                var te = new XElement("type", new XAttribute("i", i));
                foreach (string a in TypeAttributes) { if (r.Attribute(a) is { } v) { te.SetAttributeValue(a, v.Value); } }
                if (n.Attribute("originaltype") is { } ot) { te.SetAttributeValue("originaltype", ot.Value); }
                game.Add(te);
            }
            var pm = Missions(p);
            var rm = Missions(r);
            var nm = Missions(n);
            foreach (string k in pm.Keys.Where(k => !rm.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                game.Add(new XElement("mremove", new XAttribute("i", i), new XAttribute("key", k)));
            }
            foreach (string k in rm.Keys.Where(k => !pm.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                if (nm.TryGetValue(k, out var full)) { game.Add(new XElement("madd", new XAttribute("i", i), new XElement(full))); }
            }
            var ps = Stock(p);
            foreach (var (key, q) in Stock(r).OrderBy(kv => kv.Key))
            {
                int d = q - (ps.TryGetValue(key, out int pq) ? pq : 0);
                if (d != 0) { game.Add(new XElement("stock", new XAttribute("i", i), new XAttribute("store", key.Store), new XAttribute("item", key.Item), new XAttribute("d", d))); }
            }
        }
        foreach (var (el, attr, name) in new[] { ("discovered", "indices", "disc"), ("visited", "indices", "vis"), ("visited", "visitedRemotelyIndices", "visr") })
        {
            var had = Indices(prev, el, attr).ToHashSet();
            foreach (int i in Indices(next, el, attr).Where(i => !had.Contains(i))) { game.Add(new XElement(name, new XAttribute("i", i))); }
        }
        var pc = Connections(prev);
        foreach (var (c, n) in Connections(next).OrderBy(kv => kv.Key))
        {
            if (!pc.TryGetValue(c, out var p)) { continue; }
            if (Bool(n, "passed") && !Bool(p, "passed")) { game.Add(new XElement("pass", new XAttribute("c", c))); }
            if (!Bool(n, "locked") && Bool(p, "locked")) { game.Add(new XElement("unlock", new XAttribute("c", c))); }
        }
        return game;
    }

    /// <summary>
    /// Наложить игровое ветки на карту (J65 §3): множества — объединение, счётчики посещений — сумма и самое недавнее посещение,
    /// миссии — снять сыгранные и добавить открытые в раунде (возраст — от шага открытия), остаток магазина — дельта, не ниже 0.
    /// </summary>
    public static void ApplyGame(XElement map, XElement game, uint wMerged, uint wBefore)
    {
        var locs = Locations(map);
        var conns = Connections(map);
        foreach (var e in game.Elements())
        {
            int i = Int(e, e.Name.LocalName is "pass" or "unlock" ? "c" : "i", -1);
            XElement? loc = locs.TryGetValue(i, out var l) ? l : null;
            switch (e.Name.LocalName)
            {
                case "visit" when loc is not null:
                    loc.SetAttributeValue("TimesVisited", Int(loc, "TimesVisited") + Int(e, "dt"));
                    int since = Math.Max(0, (int)wMerged - Int(e, "last"));
                    loc.SetAttributeValue("WorldStepsSinceVisited", Math.Min(Int(loc, "WorldStepsSinceVisited", since), since));
                    break;
                case "killed" when loc is not null:
                    if (!Killed(loc).ContainsKey(Int(e, "id")))
                    {
                        loc.Add(new XElement("KilledCharacter", new XAttribute("id", Int(e, "id")), new XAttribute("WorldStepsSinceKilled", Int(e, "steps"))));
                    }
                    break;
                case "unkilled" when loc is not null:
                    loc.Elements().Where(k => k.Name.LocalName.Equals("killedcharacter", StringComparison.OrdinalIgnoreCase) && Int(k, "id") == Int(e, "id")).Remove();
                    break;
                case "taken" when loc is not null:
                    var taken = Taken(loc);
                    string v = e.Attribute("v")?.Value ?? "";
                    if (v.Length > 0 && !taken.Contains(v)) { taken.Add(v); loc.SetAttributeValue("takenitems", string.Join(',', taken)); }
                    break;
                case "type" when loc is not null:
                    foreach (string a in TypeAttributes.Append("originaltype")) { loc.SetAttributeValue(a, e.Attribute(a)?.Value); }
                    break;
                case "mremove" when loc is not null:
                    string key = e.Attribute("key")?.Value ?? "";
                    loc.Element("missions")?.Elements("mission").Where(m => MissionKey(m) == key).Take(1).ToList().ForEach(m => m.Remove());
                    break;
                case "madd" when loc is not null && e.Element("mission") is { } add:
                    if (Missions(loc).ContainsKey(MissionKey(add))) { break; }
                    var copy = new XElement(add);
                    copy.SetAttributeValue("worldstepssinceunlocked", Math.Max(0, (int)wMerged - (int)wBefore));
                    copy.SetAttributeValue("selected", false);
                    var missions = loc.Element("missions");
                    if (missions is null) { loc.Add(missions = new XElement("missions")); }
                    missions.Add(copy);
                    break;
                case "stock" when loc is not null:
                    string store = e.Attribute("store")?.Value ?? "", item = e.Attribute("item")?.Value ?? "";
                    var se = loc.Elements("store").FirstOrDefault(s => s.Attribute("Identifier")?.Value == store);
                    if (se is null) { break; }
                    var it = se.Elements("stock").FirstOrDefault(s => s.Attribute("id")?.Value == item);
                    int q = Math.Max(0, (it is null ? 0 : Int(it, "qty")) + Int(e, "d"));
                    if (it is not null) { it.SetAttributeValue("qty", q); }
                    else if (q > 0) { se.Add(new XElement("stock", new XAttribute("id", item), new XAttribute("qty", q))); }
                    break;
                case "disc":
                    AddIndex(map, "discovered", "indices", i);
                    break;
                case "vis":
                    AddIndex(map, "visited", "indices", i);
                    break;
                case "visr":
                    AddIndex(map, "visited", "visitedRemotelyIndices", i);
                    break;
                case "pass" when conns.TryGetValue(i, out var cp):
                    cp.SetAttributeValue("passed", true);
                    break;
                case "unlock" when conns.TryGetValue(i, out var cu):
                    cu.SetAttributeValue("locked", false);
                    break;
            }
        }
    }

    /// <summary>Игровое, которое живёт внутри элемента локации (остальное — списки и проходы карты).</summary>
    private static readonly HashSet<string> LocationOps = ["visit", "killed", "unkilled", "taken", "type", "mremove", "madd", "stock"];

    /// <summary>
    /// Наложить игровое ветки только на одну локацию: <paramref name="loc"/> — отдельный элемент (без родителя) с номером
    /// <paramref name="i"/>; правится на месте (Q36, J73).
    /// </summary>
    public static void ApplyGameAt(XElement loc, int i, XElement game, uint wMerged, uint wBefore)
    {
        if (loc.Parent is not null) { throw new ArgumentException("location must be detached", nameof(loc)); }
        var mine = game.Elements().Where(e => LocationOps.Contains(e.Name.LocalName) && Int(e, "i", -1) == i).Select(e => new XElement(e)).ToList();
        if (mine.Count == 0) { return; }
        var host = new XElement("map", loc);   // элемент без родителя входит сам, не копией
        ApplyGame(host, new XElement("game", mine), wMerged, wBefore);
        loc.Remove();
    }

    public static int CurrentLocation(XElement map) => Int(map, "currentlocation", -1);

    /// <summary>Соседи локации по соединениям карты (атрибут locations «a,b», Map.Save).</summary>
    public static SortedSet<int> Neighbours(XElement map, int i)
    {
        var n = new SortedSet<int>();
        foreach (var c in map.Elements("connection"))
        {
            var ends = (c.Attribute("locations")?.Value ?? "").Split(',');
            if (ends.Length != 2 || !int.TryParse(ends[0], out int a) || !int.TryParse(ends[1], out int b)) { continue; }
            if (a == i && b != i) { n.Add(b); }
            else if (b == i && a != i) { n.Add(a); }
        }
        return n;
    }

    /// <summary>Location.TurnsInRadiation в сейве (gh:Barotrauma/BarotraumaShared/SharedSource/Map/Map/Location.cs:2675; нет — 0, :1188).</summary>
    public const string TurnsInRadiationAttr = "turnsinradiation";
    public static int TurnsInRadiation(XElement loc) => Int(loc, TurnsInRadiationAttr);

    private static void AddIndex(XElement map, string element, string attr, int i)
    {
        if (i < 0) { return; }
        var list = Indices(map, element, attr);
        if (list.Contains(i)) { return; }
        list.Add(i);
        var el = map.Element(element);
        if (el is null)
        {
            el = new XElement(element);
            if (element == "discovered") { el.SetAttributeValue("trackedvisitedemptylocations", true); }
            map.Add(el);
        }
        el.SetAttributeValue(attr, string.Join(',', list));
    }

    /// <summary>
    /// Слитая карта для своего сейва: своё у шарда — из его карты (где стоит, курс, версия, выбранные миссии), остальное — слитое.
    /// </summary>
    public static XElement ForShard(XElement merged, XElement own)
    {
        var map = new XElement(merged);
        foreach (string a in OwnAttributes) { map.SetAttributeValue(a, own.Attribute(a)?.Value); }
        var ownLocs = Locations(own);
        foreach (var (i, loc) in Locations(map))
        {
            var ownMissions = ownLocs.TryGetValue(i, out var ol) ? Missions(ol) : [];
            foreach (var m in loc.Element("missions")?.Elements("mission") ?? [])
            {
                m.SetAttributeValue("selected", ownMissions.TryGetValue(MissionKey(m), out var om) && Bool(om, "selected"));
            }
        }
        return map;
    }

    /// <summary>
    /// Отпечаток мира без своего у шарда: у слитых шардов должен совпасть (самотест, KO44). Не входят — то, что ваниль
    /// меняет сама при загрузке (самотест J68, сравнение сейвов до и после LoadCampaign): таймеры близости (пишутся, не
    /// читаются — EN175), порядок истории событий уровня (загрузка ставит в порядке префабов); по просьбе — магазины своей
    /// текущей локации (сток пересобирается загрузкой и стартом раунда; Q88) — сравнимо только у шардов в одной локации.
    /// </summary>
    public static string Hash(XElement map, bool skipCurrentStores = false)
    {
        var m = new XElement(map);
        string? cur = m.Attribute("currentlocation")?.Value;
        foreach (string a in OwnAttributes) { m.Attribute(a)?.Remove(); }
        foreach (var e in m.Descendants("mission")) { e.Attribute("selected")?.Remove(); }
        foreach (var loc in m.Elements("location"))
        {
            foreach (var a in loc.Attributes().Where(a => a.Name.LocalName.StartsWith("proximitytimer", StringComparison.Ordinal)).ToList()) { a.Remove(); }
            if (skipCurrentStores && loc.Attribute("i")?.Value == cur) { loc.Elements("store").Remove(); }
        }
        foreach (var lv in m.Descendants("Level"))
        {
            if (lv.Attribute("eventhistory") is { } eh) { eh.Value = string.Join(",", eh.Value.Split(',').Order(StringComparer.Ordinal)); }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.ToString(SaveOptions.DisableFormatting))), 0, 8).ToLowerInvariant();
    }
}
