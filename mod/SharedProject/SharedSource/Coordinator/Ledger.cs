// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Журнал операций общего банка и репутации (этап 4, CLAUDE.md KO4, KO3, KO9, KO13–KO17, KO24–KO31; ИЗМЕНЕНИЯ J45).
//   операция = автор (SteamID узла) + счётчик + векторные часы зависимостей; применяется один раз, в причинном порядке;
//   состояние = сумма действий операций (CRDT): квоты банка по шардам и пул, PN-счётчики репутации, участники;
//   чекпойнт = свёрнутое состояние по стабильному вектору, хвост — несвёрнутые операции (docs/протокол.md п.5 ★A).
// Ядро без игры: ни одного типа Barotrauma — собирается и в тестах.
using System.Security.Cryptography;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public enum LedgerOpKind : byte
{
    /// <summary>Участник кампании: порядок входа (KO13) — по ключу входа = счётчику этой операции.</summary>
    Member = 0,
    /// <summary>Изменение квоты своего шарда: Amount &lt; 0 — трата сразу, &gt; 0 — доход на границе раунда (KO23, KO26).</summary>
    Spend = 1,
    /// <summary>Перевод квоты: Shard = откуда (0 — пул), To = куда (0 — пул) (KO4, KO14).</summary>
    Grant = 2,
    /// <summary>Репутация фракции Text: Amount — дельта в тысячных долях (PN-счётчик, KO3).</summary>
    Rep = 3,
    /// <summary>
    /// Строка терминала дальней связи (этап 5, SV9): Shard = шард автора, To = частота 0…10000, Text = TerminalText.Pack(кто, текст).
    /// Состояния не меняет — журнал здесь только доставляет и догоняет, как почту (SV7; ИЗМЕНЕНИЯ J48).
    /// </summary>
    Text = 4,
    /// <summary>
    /// Мир шарда после сейва (этап 7, CLAUDE.md KO44; ИЗМЕНЕНИЯ J68): Shard = шард, Round = его раунд, Amount = WorldStepCount после,
    /// To = WorldBlob.RoundOp (разница сейвов: игровое + карта) или WorldBlob.AppliedOp (шард применил слитый мир; компенсация
    /// наград шага брошенной ветки, J66), Blob = WorldBlob. Денег и репутации круглая операция не меняет; отметка — меняет.
    /// </summary>
    WorldDelta = 5,
    /// <summary>
    /// Конец кампании (финал SH51–SH52, ИЗМЕНЕНИЯ J86): Shard = шард, где одолели финал, Round = номер петли после него
    /// (ванильный campaign.endings). Регистр-максимум Saved[LoopKey]: шард с меньшей петлёй применит ванильный EndCampaign
    /// на ближайшей границе раунда, холодный — при подъёме. Денег и репутации операция не меняет: сброс репутации у шарда
    /// финала журнал получает обычными Rep, как всякое изменение игры.
    /// </summary>
    CampaignEnd = 6,
    /// <summary>
    /// Хранилище аванпоста игроков H&H (SH62, ИЗМЕНЕНИЯ J95): Shard = шард автора, To = номер локации, Round = StorageAct
    /// (вход, положил, взял, снимок), Amount = время Unix в мс у автора, Text = номер вещи или сессии, Blob = сжатый XML (StorageBlob).
    /// Состояния не меняет — журнал доставляет и догоняет, как строки терминала; применяет сервер шарда (StorageBook).
    /// </summary>
    Storage = 7,
    /// <summary>
    /// Заявка неповторяемого события (Q38, ИЗМЕНЕНИЯ J96): Shard = шард, у которого событие завершилось первым, To = уровень
    /// (номер локации или 0x8000 | номер перехода), Text = «event:<префаб>» (OncePerLevel) или «set:<набор>» (Exhaustible).
    /// Состояния не меняет; у остальных шардов сервер вносит её в ванильный LevelData — там событие больше не выбирается (EN206).
    /// </summary>
    EventClaim = 8,
}

/// <summary>Строка покупки для «потерянного раунда»: магазин, предмет, сколько (EN100, KO23).</summary>
public readonly record struct ManifestLine(string Store, string Item, int Quantity);

public sealed record LedgerOp(
    ulong Author, ulong Counter, VectorClock Deps, LedgerOpKind Kind,
    ushort Shard, ushort To, uint Round, long Amount, string Text, IReadOnlyList<ManifestLine> Manifest, byte[]? Blob = null)
{
    public OpId Id => new(Author, Counter);

    public MsgType WireType => Kind switch
    {
        LedgerOpKind.Spend => MsgType.Spend,
        LedgerOpKind.Grant => MsgType.QuotaGrant,
        LedgerOpKind.Rep => MsgType.RepDelta,
        LedgerOpKind.Text => MsgType.TerminalText,
        LedgerOpKind.WorldDelta => MsgType.WorldStep,   // номер был зарезервирован в J24
        // Участник — одиночная пачка SyncBatch: отдельного типа в протоколе J24 нет, а новый номер — правка протокола.
        _ => MsgType.SyncBatch,
    };

    public void Write(WireWriter w)
    {
        w.U64(Author);
        w.U64(Counter);
        Deps.Write(w);
        w.U8((byte)Kind);
        w.U16(Shard);
        w.U16(To);
        w.U32(Round);
        w.U64(unchecked((ulong)Amount));
        w.Str(Text);
        w.U16((ushort)Manifest.Count);
        foreach (var m in Manifest)
        {
            w.Str(m.Store);
            w.Str(m.Item);
            w.U32(unchecked((uint)m.Quantity));
        }
        // Хвост только у нового вида: запись старых видов не изменилась (ИЗМЕНЕНИЯ J68).
        if (Kind is LedgerOpKind.WorldDelta or LedgerOpKind.Storage) { w.Bytes(Blob ?? []); }
    }

    public static LedgerOp Read(WireReader r)
    {
        ulong author = r.U64(), counter = r.U64();
        var deps = VectorClock.Read(r);
        var kind = (LedgerOpKind)r.U8();
        if (kind > LedgerOpKind.EventClaim) { throw new MalformedFrameException($"unknown ledger op kind {(byte)kind}"); }
        ushort shard = r.U16(), to = r.U16();
        uint round = r.U32();
        long amount = unchecked((long)r.U64());
        string text = r.Str();
        int n = r.U16();
        var manifest = new ManifestLine[n];
        for (int i = 0; i < n; i++) { manifest[i] = new ManifestLine(r.Str(), r.Str(), unchecked((int)r.U32())); }
        byte[]? blob = kind is LedgerOpKind.WorldDelta or LedgerOpKind.Storage ? r.Bytes() : null;
        return new LedgerOp(author, counter, deps, kind, shard, to, round, amount, text, manifest, blob);
    }

    public byte[] Encode()
    {
        var w = new WireWriter();
        Write(w);
        return w.ToArray();
    }

    public static LedgerOp Decode(byte[] b)
    {
        var r = new WireReader(b);
        var op = Read(r);
        r.ExpectEnd();
        return op;
    }

    public override string ToString() => Kind switch
    {
        LedgerOpKind.Member => $"{Id} member shard={Shard}",
        LedgerOpKind.Spend => $"{Id} spend shard={Shard} round={Round} {Amount:+#;-#;0} ({Text}){(Manifest.Count > 0 ? $" items={Manifest.Count}" : "")}",
        LedgerOpKind.Grant => $"{Id} grant {Amount} {Party(Shard)} -> {Party(To)}",
        LedgerOpKind.Rep => $"{Id} rep {Text} {Amount / 1000.0:+0.###;-0.###}",
        LedgerOpKind.Text => $"{Id} text shard={Shard} channel={To} {TerminalText.Unpack(Text).Text.Length} chars",
        LedgerOpKind.WorldDelta => $"{Id} world {(To == WorldBlob.AppliedOp ? "applied" : "round")} shard={Shard} round={Round} W={Amount} {Blob?.Length ?? 0} bytes",
        LedgerOpKind.CampaignEnd => $"{Id} campaign end shard={Shard} loop={Round}",
        LedgerOpKind.EventClaim => $"{Id} event claim shard={Shard} level={To} {Text}",
        LedgerOpKind.Storage => $"{Id} storage {(StorageAct)Round} shard={Shard} loc={To} id={Text} {Blob?.Length ?? 0} bytes",
        _ => $"{Id} {Kind}",
    };

    /// <summary>Петля кампании операции мира (J86): Text = номер петли сервера шарда, пусто — 0 (до финала и до J86).</summary>
    public static uint LoopOf(LedgerOp op) => uint.TryParse(op.Text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint l) ? l : 0;

    public static string Party(ushort p) => p == LedgerState.Pool ? "pool" : "shard " + p;
}

/// <summary>
/// Состояние журнала — только суммы, поэтому порядок операций не важен (CRDT), а свёртка — сложение.
/// Квоты: 0 = общий пул, N = шард N. Репутация: PN-счётчик в тысячных (P и N растут только вверх). Участники: SteamID -> ключ входа.
/// </summary>
public sealed class LedgerState
{
    public const ushort Pool = 0;
    /// <summary>
    /// Ключ петли кампании в Saved (финал SH51–SH52, J86): регистр-максимум «сколько раз кампания кончалась» — в том же
    /// словаре, чтобы чекпойнт не менял формат; шардом не бывает (номер шарда выдаёт SplitRule.NextShard — без него).
    /// </summary>
    public const ushort LoopKey = 0xFFFF;

    public SortedDictionary<ushort, long> Quotas { get; } = new();
    public SortedDictionary<string, (long P, long N)> Rep { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<ulong, (ulong JoinKey, ushort Shard)> Members { get; } = new();
    /// <summary>
    /// Последний сохранённый раунд шарда (регистр-максимум). Доход публикуется только на границе раунда (KO23),
    /// поэтому операция дохода (автор «шард S», J70; до J70 — неотрицательный Spend) и есть отметка «раунд R сохранён»;
    /// покупки раундов после неё не сворачиваются.
    /// </summary>
    public SortedDictionary<ushort, uint> Saved { get; } = new();
    /// <summary>Мир кампании: последние карты шардов и несведённое игровое (WorldState, KO44, J68).</summary>
    public WorldState World { get; private set; } = new();
    public uint SavedRound(ushort shard) => Saved.TryGetValue(shard, out uint r) ? r : 0;

    public long Quota(ushort party) => Quotas.TryGetValue(party, out long q) ? q : 0;
    public long Total => Quotas.Values.Sum();
    public long RepValue(string faction) => Rep.TryGetValue(faction, out var pn) ? pn.P - pn.N : 0;

    public void Apply(LedgerOp op)
    {
        switch (op.Kind)
        {
            case LedgerOpKind.Member:
                if (!Members.TryGetValue(op.Author, out var m) || op.Counter < m.JoinKey)
                {
                    Members[op.Author] = (op.Counter, op.Shard);
                }
                break;
            case LedgerOpKind.Spend:
                Quotas[op.Shard] = Quota(op.Shard) + op.Amount;
                // Доход раунда: автор «шард S» (J70) — бывает и < 0 (личная доля потерянного раунда, Q49); до J70 — неотрицательный Spend.
                if ((op.Amount >= 0 || Ledger.IsIncomeAuthor(op.Author)) && op.Round > SavedRound(op.Shard)) { Saved[op.Shard] = op.Round; }
                break;
            case LedgerOpKind.Grant:
                Quotas[op.Shard] = Quota(op.Shard) - op.Amount;
                Quotas[op.To] = Quota(op.To) + op.Amount;
                break;
            case LedgerOpKind.Rep:
                var pn = Rep.TryGetValue(op.Text, out var v) ? v : (0, 0);
                Rep[op.Text] = op.Amount >= 0 ? (pn.P + op.Amount, pn.N) : (pn.P, pn.N - op.Amount);
                break;
            case LedgerOpKind.CampaignEnd:
                if (op.Round > SavedRound(LoopKey))
                {
                    Saved[LoopKey] = op.Round;
                    // Мир прежней петли — карта до сброса: после финала её не сливать (J86). От порядка доставки итог не зависит:
                    // операция мира новой петли причинно после этой (шард пометил её петлёй, лишь применив финал).
                    World = new WorldState();
                }
                break;
            case LedgerOpKind.WorldDelta:
                if (LedgerOp.LoopOf(op) < SavedRound(LoopKey)) { break; }
                // Отметка «применил» снимает с шарда награды шага брошенной ветки (J66): деньги — из квоты, репутация — в N.
                if (World.Apply(op) is { } c)
                {
                    Quotas[op.Shard] = Quota(op.Shard) - c.Money;
                    foreach (var (faction, milli) in c.Rep)
                    {
                        var x = Rep.TryGetValue(faction, out var y) ? y : (0, 0);
                        Rep[faction] = milli >= 0 ? (x.Item1, x.Item2 + milli) : (x.Item1 - milli, x.Item2);
                    }
                }
                break;
        }
    }

    /// <summary>Участники в порядке входа (KO13): ключ входа, затем SteamID.</summary>
    public IEnumerable<ulong> JoinOrder => Members.OrderBy(kv => kv.Value.JoinKey).ThenBy(kv => kv.Key).Select(kv => kv.Key);

    public LedgerState Copy()
    {
        var c = new LedgerState();
        foreach (var (k, v) in Quotas) { c.Quotas[k] = v; }
        foreach (var (k, v) in Rep) { c.Rep[k] = v; }
        foreach (var (k, v) in Members) { c.Members[k] = v; }
        foreach (var (k, v) in Saved) { c.Saved[k] = v; }
        c.World = World.Copy();
        return c;
    }

    public void Write(WireWriter w)
    {
        w.U16((ushort)Quotas.Count);
        foreach (var (k, v) in Quotas) { w.U16(k); w.U64(unchecked((ulong)v)); }
        w.U16((ushort)Rep.Count);
        foreach (var (k, v) in Rep) { w.Str(k); w.U64(unchecked((ulong)v.P)); w.U64(unchecked((ulong)v.N)); }
        w.U16((ushort)Members.Count);
        foreach (var (k, v) in Members) { w.U64(k); w.U64(v.JoinKey); w.U16(v.Shard); }
        w.U16((ushort)Saved.Count);
        foreach (var (k, v) in Saved) { w.U16(k); w.U32(v); }
        World.Write(w);
    }

    /// <summary>
    /// <paramref name="worldOptional"/>: чекпойнт из сейва до J68 кончается без раздела мира (читать, только если байты остались);
    /// в протоколе 3 раздел есть всегда.
    /// </summary>
    public static LedgerState Read(WireReader r, bool worldOptional = false)
    {
        var s = new LedgerState();
        for (int i = 0, n = r.U16(); i < n; i++) { s.Quotas[r.U16()] = unchecked((long)r.U64()); }
        for (int i = 0, n = r.U16(); i < n; i++) { s.Rep[r.Str()] = (unchecked((long)r.U64()), unchecked((long)r.U64())); }
        for (int i = 0, n = r.U16(); i < n; i++) { s.Members[r.U64()] = (r.U64(), r.U16()); }
        for (int i = 0, n = r.U16(); i < n; i++) { s.Saved[r.U16()] = r.U32(); }
        if (!worldOptional || !r.AtEnd) { s.World = WorldState.Read(r); }
        return s;
    }

    public byte[] Encode()
    {
        var w = new WireWriter();
        Write(w);
        return w.ToArray();
    }

    /// <summary>Хеш состояния для сверки KO11: первые 8 байт SHA-256 канонической записи (словари отсортированы).</summary>
    public ulong Hash() => BitConverter.ToUInt64(SHA256.HashData(Encode()), 0);

    /// <summary>Строки «что разошлось»: моё -> эталон (для лога мода, KO11, J27).</summary>
    public List<string> DiffTo(LedgerState target)
    {
        var lines = new List<string>();
        foreach (ushort k in Quotas.Keys.Union(target.Quotas.Keys).Order())
        {
            if (Quota(k) != target.Quota(k)) { lines.Add($"quota {LedgerOp.Party(k)} {Quota(k)} -> {target.Quota(k)}"); }
        }
        foreach (string k in Rep.Keys.Union(target.Rep.Keys).Order(StringComparer.Ordinal))
        {
            var a = Rep.TryGetValue(k, out var x) ? x : (0, 0);
            var b = target.Rep.TryGetValue(k, out var y) ? y : (0, 0);
            if (a != b) { lines.Add($"rep {k} P/N {a.Item1}/{a.Item2} -> {b.Item1}/{b.Item2}"); }
        }
        foreach (ulong k in Members.Keys.Union(target.Members.Keys).Order())
        {
            bool a = Members.TryGetValue(k, out var x), b = target.Members.TryGetValue(k, out var y);
            if (a != b || x != y) { lines.Add($"member {k} {(a ? x.JoinKey.ToString() : "-")} -> {(b ? y.JoinKey.ToString() : "-")}"); }
        }
        foreach (ushort k in Saved.Keys.Union(target.Saved.Keys).Order())
        {
            if (SavedRound(k) != target.SavedRound(k)) { lines.Add($"saved round shard {k} {SavedRound(k)} -> {target.SavedRound(k)}"); }
        }
        lines.AddRange(World.DiffTo(target.World));
        return lines;
    }

    /// <summary>Сдвинуть так, чтобы <paramref name="from"/> стало <paramref name="to"/>: this += to − from (правка чекпойнта при сверке).</summary>
    public void Shift(LedgerState from, LedgerState to)
    {
        foreach (ushort k in from.Quotas.Keys.Union(to.Quotas.Keys).ToList())
        {
            Quotas[k] = Quota(k) + to.Quota(k) - from.Quota(k);
        }
        foreach (string k in from.Rep.Keys.Union(to.Rep.Keys).ToList())
        {
            var mine = Rep.TryGetValue(k, out var m) ? m : (0, 0);
            var a = from.Rep.TryGetValue(k, out var x) ? x : (0, 0);
            var b = to.Rep.TryGetValue(k, out var y) ? y : (0, 0);
            Rep[k] = (mine.Item1 + b.Item1 - a.Item1, mine.Item2 + b.Item2 - a.Item2);
        }
        Members.Clear();
        foreach (var (k, v) in to.Members) { Members[k] = v; }
        Saved.Clear();
        foreach (var (k, v) in to.Saved) { Saved[k] = v; }
        World = to.World.Copy();
    }
}

/// <summary>Пачка SyncBatch: при нужде — чекпойнт целиком (догоняющий отстал за свёртку, J24 п.5), затем операции.</summary>
public sealed record SyncBatchBody(VectorClock? CheckpointClock, LedgerState? Checkpoint, IReadOnlyList<LedgerOp> Ops)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8(CheckpointClock is null ? (byte)0 : (byte)1);
        if (CheckpointClock is not null)
        {
            CheckpointClock.Write(w);
            Checkpoint!.Write(w);
        }
        w.U32((uint)Ops.Count);
        foreach (var op in Ops) { op.Write(w); }
        return w.ToArray();
    }

    public static SyncBatchBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        VectorClock? cc = null;
        LedgerState? cp = null;
        if (r.U8() == 1)
        {
            cc = VectorClock.Read(r);
            cp = LedgerState.Read(r);
        }
        uint n = r.U32();
        if (n > 1_000_000) { throw new MalformedFrameException("sync batch too large"); }
        var ops = new List<LedgerOp>((int)n);
        for (uint i = 0; i < n; i++) { ops.Add(LedgerOp.Read(r)); }
        r.ExpectEnd();
        return new SyncBatchBody(cc, cp, ops);
    }
}

public enum ApplyResult { Applied, Duplicate, Buffered }

/// <summary>
/// Журнал одного узла: доставленный вектор, чекпойнт, хвост, буфер операций с недоставленными зависимостями,
/// материализованное состояние. Все узлы кампании держат одинаковые журналы (KO1); порядок применения не важен
/// для сумм, но причинный порядок держит хвост префиксно-замкнутым — без этого свёртка и догон неверны.
/// </summary>
public sealed class Ledger
{
    private readonly List<LedgerOp> tail = new();
    private readonly List<LedgerOp> buffer = new();
    private readonly HashSet<OpId> tailIds = new();

    public Ledger(ulong self, ulong epochSeconds)
    {
        Self = self;
        // Счётчик = (секунды Unix старта процесса << 32) | n. После падения процесса сейв мог не дожить до операций
        // последнего раунда, а пиры их видели: новые номера всё равно больше старых — номер не повторится (J45).
        Epoch = epochSeconds << 32;
    }

    public ulong Self { get; }
    public ulong Epoch { get; }
    private uint n;

    /// <summary>Доставлено: для каждого автора — счётчик последней применённой операции.</summary>
    public VectorClock Delivered { get; private set; } = new();
    public VectorClock CheckpointClock { get; private set; } = new();
    public LedgerState Checkpoint { get; private set; } = new();
    public LedgerState State { get; private set; } = new();
    public IReadOnlyList<LedgerOp> Tail => tail;
    public int Buffered => buffer.Count;

    /// <summary>Операция применена (своя или чужая) — для игровой стороны и лога.</summary>
    public event Action<LedgerOp>? Applied;

    /// <summary>Идёт вливание сохранённого журнала (Merge): применённое уже было показано до сейва — строки терминала не повторять (J48).</summary>
    public bool Replaying { get; private set; }

    // ---------- Архив строк терминала (Q54) ----------

    /// <summary>Сколько строк частоты держит архив: столько помнит ванильный экран терминала (Terminal.MaxMessages, EN125).</summary>
    public const int TextKeepPerChannel = 60;

    private readonly List<LedgerOp> textArchive = new();

    /// <summary>
    /// Строки терминала (операции Text), свёрнутые в чекпойнт: последние <see cref="TextKeepPerChannel"/> на частоту (Q54).
    /// Состояние журнала (суммы) их не несёт — архив идёт рядом с чекпойнтом: отставшему за свёртку — в той же пачке
    /// SyncBatch, в сейв — элементами text. На хеш и сверку не влияет.
    /// </summary>
    public IReadOnlyList<LedgerOp> TextArchive => textArchive;

    /// <summary>Строка терминала пришла только из архива чужого чекпойнта (мы отстали за свёртку; Q54) — её ещё не видели.</summary>
    public event Action<LedgerOp>? TextFromCheckpoint;

    /// <summary>Положить строку в архив; false — уже есть или сразу вытеснена более новыми той же частоты.</summary>
    private bool Archive(LedgerOp op)
    {
        if (op.Kind != LedgerOpKind.Text || textArchive.Any(a => a.Id == op.Id)) { return false; }
        textArchive.Add(op);
        var same = textArchive.Where(a => a.To == op.To).ToList();
        for (int i = 0; i < same.Count - TextKeepPerChannel; i++) { textArchive.Remove(same[i]); }
        return textArchive.Contains(op);
    }

    /// <summary>Последние строки терминала журнала (архив, затем хвост): не больше <see cref="TextKeepPerChannel"/> на частоту.</summary>
    public List<LedgerOp> RecentTexts()
    {
        var all = textArchive.Concat(tail.Where(op => op.Kind == LedgerOpKind.Text)).DistinctBy(op => op.Id).ToList();
        var left = new Dictionary<ushort, int>();
        var keep = new List<LedgerOp>();
        for (int i = all.Count - 1; i >= 0; i--)
        {
            int n = left.TryGetValue(all[i].To, out int v) ? v : 0;
            if (n >= TextKeepPerChannel) { continue; }
            left[all[i].To] = n + 1;
            keep.Add(all[i]);
        }
        keep.Reverse();
        return keep;
    }

    /// <summary>Новая своя операция. Зависимости = доставленный вектор; свой предыдущий — в нём же.</summary>
    public LedgerOp Create(LedgerOpKind kind, ushort shard, ushort to, uint round, long amount, string text, IReadOnlyList<ManifestLine>? manifest = null, byte[]? blob = null)
    {
        ulong counter = Math.Max(Epoch | ++n, Delivered[Self] + 1);
        var op = new LedgerOp(Self, counter, Delivered.Copy(), kind, shard, to, round, amount, text, manifest ?? [], blob);
        var res = Receive(op);
        if (res != ApplyResult.Applied) { throw new InvalidOperationException($"own op {op.Id} not applied: {res}"); }
        return op;
    }

    /// <summary>
    /// Автор операций дохода раунда шарда (CLAUDE.md KO52; ИЗМЕНЕНИЯ J70, J74): не SteamID узла, а «шард S» — номер операции = (шард, номер раунда), один и
    /// тот же у любого, кто её публикует. Шард, поднятый из сейва без пиров, публикует доход раунда, который пиры уже видели
    /// (отметка уходит после записи сейва и в сейв не попадает, KO29), — тем же номером: везде дубль, не второй доход.
    /// SteamID пользователей начинаются с 0x0110…, этот диапазон их не задевает. Старые операции дохода (автор — узел) остаются как есть.
    /// </summary>
    public static ulong IncomeAuthor(ushort shard) => IncomeAuthorBase | shard;
    public const ulong IncomeAuthorBase = 0xFFFF_FFFF_FFFF_0000UL;
    public static bool IsIncomeAuthor(ulong author) => (author & IncomeAuthorBase) == IncomeAuthorBase;

    /// <summary>Операция дохода раунда — по форме Spend(+) (KO26), счётчик = раунд. null — доход этого раунда шарда в журнале уже есть.</summary>
    public LedgerOp? CreateIncome(ushort shard, uint round, long amount, string text)
    {
        var op = new LedgerOp(IncomeAuthor(shard), round, Delivered.Copy(), LedgerOpKind.Spend, shard, 0, round, amount, text, []);
        return Receive(op) switch
        {
            ApplyResult.Applied => op,
            ApplyResult.Duplicate => null,
            var res => throw new InvalidOperationException($"own income {op.Id} not applied: {res}"),
        };
    }

    /// <summary>Принять операцию (свою, от пира или из пачки). Зависимости не доставлены — в буфер до их прихода.</summary>
    public ApplyResult Receive(LedgerOp op)
    {
        if (op.Counter <= Delivered[op.Author] || tailIds.Contains(op.Id) || buffer.Any(b => b.Id == op.Id))
        {
            return ApplyResult.Duplicate;
        }
        if (!Deliverable(op))
        {
            buffer.Add(op);
            return ApplyResult.Buffered;
        }
        Deliver(op);
        Flush();
        return ApplyResult.Applied;
    }

    /// <summary>Доставить из буфера всё, что стало можно (пришедшая операция или чекпойнт открыли зависимости).</summary>
    private void Flush()
    {
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach (var b in buffer.ToList())
            {
                if (b.Counter <= Delivered[b.Author]) { buffer.Remove(b); progress = true; continue; }
                if (Deliverable(b))
                {
                    buffer.Remove(b);
                    Deliver(b);
                    progress = true;
                }
            }
        }
    }

    private bool Deliverable(LedgerOp op) => op.Deps.Counters.All(kv => Delivered[kv.Key] >= kv.Value);

    private void Deliver(LedgerOp op)
    {
        tail.Add(op);
        tailIds.Add(op.Id);
        State.Apply(op);
        var d = Delivered.Copy();
        d.Set(op.Author, op.Counter);
        Delivered = d;
        Applied?.Invoke(op);
    }

    /// <summary>Чего нет у того, чей доставленный вектор <paramref name="theirs"/>: чекпойнт целиком, если он отстал за свёртку.</summary>
    public SyncBatchBody MissingFor(VectorClock theirs)
    {
        bool behindCheckpoint = CheckpointClock.Counters.Any(kv => theirs[kv.Key] < kv.Value);
        if (behindCheckpoint)
        {
            // Строки терминала, свёрнутые в чекпойнт, — впереди операций (Q54): их номера не выше вектора чекпойнта, узел
            // до Q54 примет их за дубли и пропустит.
            var texts = textArchive.Where(op => op.Counter > theirs[op.Author]);
            return new SyncBatchBody(CheckpointClock.Copy(), Checkpoint.Copy(), texts.Concat(tail).ToList());
        }
        return new SyncBatchBody(null, null, tail.Where(op => op.Counter > theirs[op.Author]).ToList());
    }

    /// <summary>Принять пачку; вернуть, сколько операций применено.</summary>
    public int ReceiveBatch(SyncBatchBody batch)
    {
        int applied = 0;
        var seen = Delivered.Copy();
        if (batch.CheckpointClock is { } cc && batch.Checkpoint is { } cp)
        {
            AdoptCheckpoint(cc, cp);
            applied++;
        }
        foreach (var op in batch.Ops)
        {
            if (op.Kind == LedgerOpKind.Text && batch.CheckpointClock is { } c && op.Counter <= c[op.Author])
            {
                // Из архива отправителя (Q54): свёрнута у него в чекпойнт. Не видели — в свой архив и на экран.
                if (op.Counter > seen[op.Author] && !tailIds.Contains(op.Id) && Archive(op)) { TextFromCheckpoint?.Invoke(op); }
                continue;
            }
            if (Receive(op) == ApplyResult.Applied) { applied++; }
        }
        Flush();
        return applied;
    }

    /// <summary>
    /// Чужой чекпойнт новее нашего (мы отстали за свёртку): берём его, а свои операции за его вектором оставляем хвостом.
    /// Свои операции до вектора в нём уже учтены (хвост префиксно-замкнут).
    /// </summary>
    private void AdoptCheckpoint(VectorClock cc, LedgerState cp)
    {
        // Только строго новее: при параллельных чекпойнтах часть наших свёрнутых операций в чужом не учтена —
        // тогда берём лишь операции, а расхождение поправит сверка KO11.
        if (cc.Compare(CheckpointClock) != ClockOrder.After) { return; }
        var keep = tail.Where(op => op.Counter > cc[op.Author]).ToList();
        foreach (var op in tail.Where(op => op.Counter <= cc[op.Author])) { Archive(op); }   // свои строки, свёрнутые чужим чекпойнтом (Q54)
        CheckpointClock = cc.Copy();
        Checkpoint = cp.Copy();
        var delivered = cc.Copy();
        delivered.Merge(Delivered);
        tail.Clear();
        tailIds.Clear();
        State = Checkpoint.Copy();
        foreach (var op in keep)
        {
            tail.Add(op);
            tailIds.Add(op.Id);
            State.Apply(op);
        }
        Delivered = delivered;
        buffer.RemoveAll(b => b.Counter <= Delivered[b.Author]);
    }

    /// <summary>Свёртка по стабильному вектору: операции, которые видели все учтённые, — в чекпойнт (docs/протокол.md п.5 ★A).</summary>
    public int Fold(VectorClock stable)
    {
        var cut = new VectorClock();
        foreach (var (author, c) in Delivered.Counters) { cut.Set(author, Math.Min(c, stable[author])); }
        // Покупка с манифестом в раунде, который шард ещё не сохранил, нужна для «потерянного раунда» (KO23, EN100):
        // её и всё после неё у того же автора не сворачивать; зависимые от несвёрнутого — тоже (срез причинно-замкнут).
        bool lowered = true;
        while (lowered)
        {
            lowered = false;
            foreach (var op in tail.Where(op => op.Counter <= cut[op.Author]).OrderBy(op => op.Counter))
            {
                bool keep = op is { Kind: LedgerOpKind.Spend, Amount: < 0, Manifest.Count: > 0 } && op.Round > State.SavedRound(op.Shard);
                bool depOpen = op.Deps.Counters.Any(kv => kv.Key != op.Author && kv.Value > cut[kv.Key]);
                if (keep || depOpen)
                {
                    cut.Set(op.Author, op.Counter - 1);
                    lowered = true;
                    break;
                }
            }
        }
        var folded = tail.Where(op => op.Counter <= cut[op.Author]).ToList();
        if (folded.Count == 0) { return 0; }
        foreach (var op in folded)
        {
            Checkpoint.Apply(op);
            tail.Remove(op);
            tailIds.Remove(op.Id);
            Archive(op);   // строка терминала — в архив (Q54); прочее архив не берёт
        }
        // Вектор чекпойнта — номера реально свёрнутых операций (номера с разрывами, иначе догоняющий казался бы отставшим).
        var cc = CheckpointClock.Copy();
        foreach (var op in folded) { if (op.Counter > cc[op.Author]) { cc.Set(op.Author, op.Counter); } }
        CheckpointClock = cc;
        return folded.Count;
    }

    /// <summary>Сверка KO11: при равных векторах взять эталонное состояние; вернуть строки расхождения (пусто — совпало).</summary>
    public List<string> CorrectTo(LedgerState target)
    {
        var diff = State.DiffTo(target);
        if (diff.Count == 0) { return diff; }
        Checkpoint.Shift(State, target);
        State = target.Copy();
        return diff;
    }

    /// <summary>Только для тестов и отладки: испортить состояние, будто его повредила ошибка (сверка должна поправить).</summary>
    public void CorruptForTest(Action<LedgerState> corrupt) => corrupt(State);

    // ---------- Хранение: один и тот же XML у хоста в сейве и у игрока в файле (docs/протокол.md п.5 ★A). ----------

    public const string XmlName = "CampaignShardsJournal";

    public XElement ToXml(ulong campaign, uint round)
    {
        var w = new WireWriter();
        CheckpointClock.Write(w);
        Checkpoint.Write(w);
        var el = new XElement(XmlName,
            new XAttribute("campaign", CampaignKey.Hex(campaign)),
            new XAttribute("round", round),
            new XAttribute("checkpoint", Convert.ToBase64String(w.ToArray())));
        foreach (var op in tail.Concat(buffer)) { el.Add(new XElement("op", Convert.ToBase64String(op.Encode()))); }
        // Архив строк терминала (Q54): мод до Q54 элемент text не читает — сейв открывается.
        foreach (var op in textArchive) { el.Add(new XElement("text", Convert.ToBase64String(op.Encode()))); }
        return el;
    }

    /// <summary>Влить сохранённый журнал (сейв хоста или файл игрока) в текущий: чекпойнт новее — взять, операции — объединить.</summary>
    public int Merge(XElement el)
    {
        var r = new WireReader(Convert.FromBase64String(el.Attribute("checkpoint")?.Value ?? ""));
        var cc = VectorClock.Read(r);
        var cp = LedgerState.Read(r, worldOptional: true);
        r.ExpectEnd();
        var ops = el.Elements("op").Select(o => LedgerOp.Decode(Convert.FromBase64String(o.Value))).ToList();
        Replaying = true;
        try
        {
            int n = ReceiveBatch(new SyncBatchBody(cc.Counters.Count > 0 ? cc : null, cc.Counters.Count > 0 ? cp : null, ops));
            // Архив строк из сейва: уже показанное до сейва — без события (Replaying).
            foreach (var t in el.Elements("text"))
            {
                var op = LedgerOp.Decode(Convert.FromBase64String(t.Value));
                if (!tailIds.Contains(op.Id)) { Archive(op); }
            }
            return n;
        }
        finally { Replaying = false; }
    }

    public static uint RoundOf(XElement el) => uint.TryParse(el.Attribute("round")?.Value, out uint v) ? v : 0;
}
