// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Общие хранилища аванпоста игроков H&H (CLAUDE.md SH62, EN200–EN205; ИЗМЕНЕНИЯ J91, J95). Ядро без игры — собирается и в тестах.
//   вещь хранилища = «номер синхронизации» (строка, уникальна в кампании: шард.время.n), содержимое — ванильный XML Item.Save;
//   положить = операция Put (номер, ключ контейнера, XML) — у остальных вещь появляется; взять = Take (номер) — у остальных исчезает;
//   содержимое = 2P-множество (положенные минус взятые): номер не возвращается, повтор и порядок доставки итог не меняют;
//   двое взяли одну вещь — побеждает меньшая (время операции, номер шарда); проигравший теряет вещь (Revoke), ему — окно;
//   вход в локацию = Enter; присутствующие отвечают Snapshot (всё содержимое + взятые) — пришедший берёт его вместо своего сейва;
//   один в локации — ответа нет, через PendingTimeout остаётся своё (ваниль).
using System.Globalization;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public enum StorageAct : byte { Enter = 0, Put = 1, Take = 2, Snapshot = 3 }

/// <summary>
/// Операция хранилища (LedgerOpKind.Storage): Shard — автор, Location — номер локации на карте (Map.Locations), TimeMs — время
/// Unix в мс у автора, Id — номер вещи (Put/Take) или сессии (Enter — своя, Snapshot — на чей вход ответ), Blob — сжатый XML.
/// </summary>
public sealed record StorageOp(StorageAct Act, ushort Shard, int Location, long TimeMs, string Id, byte[] Blob)
{
    public static StorageOp? FromLedger(LedgerOp op) =>
        op.Kind != LedgerOpKind.Storage || op.Round > (uint)StorageAct.Snapshot ? null
        : new StorageOp((StorageAct)op.Round, op.Shard, op.To, op.Amount, op.Text, op.Blob ?? []);

    /// <summary>Порядок «кто взял первым» (J95): время операции, затем номер шарда — одинаков у всех шардов.</summary>
    public static bool Before(long timeA, ushort shardA, long timeB, ushort shardB) => timeA < timeB || (timeA == timeB && shardA < shardB);

    public override string ToString() => $"{Act} shard={Shard} loc={Location} id={Id} {Blob.Length} bytes";

    /// <summary>Кадр StorageOut/StorageIn между сервером шарда и хостом журнала (base64 в Xml кадра).</summary>
    public string ToFrame()
    {
        var w = new WireWriter();
        w.U8((byte)Act);
        w.U16(Shard);
        w.U32(unchecked((uint)Location));
        w.U64(unchecked((ulong)TimeMs));
        w.Str(Id);
        w.Bytes(Blob);
        return Convert.ToBase64String(w.ToArray());
    }

    public static StorageOp FromFrame(string base64)
    {
        var r = new WireReader(Convert.FromBase64String(base64));
        var act = (StorageAct)r.U8();
        if (act > StorageAct.Snapshot) { throw new MalformedFrameException($"unknown storage act {(byte)act}"); }
        var op = new StorageOp(act, r.U16(), unchecked((int)r.U32()), unchecked((long)r.U64()), r.Str(), r.Bytes());
        r.ExpectEnd();
        return op;
    }
}

/// <summary>
/// Что считается общим хранилищем (EN205, J95) — по свойствам предмета из кода игры, без списков идентификаторов (PL21):
/// стоит в аванпосте игроков и не лежит в инвентаре, с ним можно взаимодействовать, есть видимый ItemContainer, не подбирается
/// (ящики и сумки уходят с игроком — их содержимое едет с ними), без Powered (фабрикатор, разборщик, зарядки — станки,
/// индивидуальны, J91) и без компонентов не из сборки игры (рабочие места и генераторы DLC H&H).
/// </summary>
public readonly record struct StorageTraits(bool InPlayerOutpost, bool InInventory, bool Interactable, bool VisibleContainer, bool Pickable, bool Powered, bool ForeignComponent)
{
    public bool IsStorage => InPlayerOutpost && !InInventory && Interactable && VisibleContainer && !Pickable && !Powered && !ForeignComponent;
}

/// <summary>Вещь снимка: номер, ключ контейнера, ванильный XML вещи (с вложенными инвентарями).</summary>
public sealed record StorageItem(string Id, string Key, XElement Xml);

/// <summary>Содержимое Put и Snapshot: XML, сжатый как пакет переноса (TransferPackage).</summary>
public static class StorageBlob
{
    public static byte[] Put(string key, XElement item) => TransferPackage.Pack(new XElement("put", new XAttribute("k", key), item));

    public static (string Key, XElement Item)? ReadPut(byte[] blob)
    {
        var el = TransferPackage.Unpack(blob);
        return el.Attribute("k")?.Value is { } k && el.Elements().FirstOrDefault() is { } item ? (k, item) : null;
    }

    public static byte[] Snapshot(IEnumerable<StorageItem> items, IEnumerable<string> taken, IEnumerable<ushort> present) =>
        TransferPackage.Pack(new XElement("snap",
            new XAttribute("present", string.Join(",", present.Distinct().Order())),
            items.Select(i => new XElement("i", new XAttribute("s", i.Id), new XAttribute("k", i.Key), i.Xml)),
            taken.Select(t => new XElement("t", new XAttribute("s", t)))));

    public static (List<StorageItem> Items, List<string> Taken, List<ushort> Present) ReadSnapshot(byte[] blob)
    {
        var el = TransferPackage.Unpack(blob);
        var items = el.Elements("i")
            .Where(i => i.Attribute("s") is not null && i.Attribute("k") is not null && i.Elements().Any())
            .Select(i => new StorageItem(i.Attribute("s")!.Value, i.Attribute("k")!.Value, i.Elements().First()))
            .ToList();
        var taken = el.Elements("t").Select(t => t.Attribute("s")?.Value).OfType<string>().ToList();
        var present = (el.Attribute("present")?.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => ushort.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ushort v) ? v : (ushort)0)
            .Where(v => v != 0).ToList();
        return (items, taken, present);
    }
}

/// <summary>Игровая сторона хранилищ (StorageAgent на сервере; в тестах — словарь).</summary>
public interface IStorageWorld
{
    /// <summary>Вещь с этим номером сейчас лежит в общем хранилище этого шарда.</summary>
    bool Has(string id);
    /// <summary>Номера всех вещей в общих хранилищах шарда.</summary>
    IReadOnlyCollection<string> Ids { get; }
    /// <summary>Положить вещь из XML в контейнер с ключом key (нет такого контейнера — не класть, строка в лог).</summary>
    void Spawn(string id, string key, XElement xml);
    /// <summary>Убрать вещь из хранилища (её взял другой шард).</summary>
    void Remove(string id);
    /// <summary>Своё взятие проиграло: вещь пропадает, где бы ни была (рука, инвентарь, другое хранилище); игроку — окно.</summary>
    void Revoke(string id);
}

/// <summary>
/// Учёт хранилищ одного шарда в одной локации (сессия = от входа до конца раунда). Решает, что делать с операциями;
/// делает — IStorageWorld. Одинаковые операции в любом порядке дают одно содержимое (2P-множество, J95).
/// </summary>
public sealed class StorageBook(ushort shard, IStorageWorld world, Action<string>? log = null)
{
    /// <summary>Сколько ждать ответа на вход: никто не ответил — один в локации, своё содержимое (ваниль).</summary>
    public const long PendingTimeoutMs = 10_000;
    /// <summary>На вход отвечать, только если ему не больше: старый вход из догона журнала — не повод слать снимок.</summary>
    public const long AnswerWindowMs = 120_000;
    /// <summary>Операции раньше своего входа больше чем на это — из прошлых заходов, не применять.</summary>
    public const long StaleMs = 60_000;
    /// <summary>Сколько помнить свои взятия для гонки: доставка между шардами — секунды.</summary>
    public const long OwnTakeKeepMs = 120_000;

    private readonly Action<string> log = log ?? (_ => { });
    private readonly HashSet<string> taken = new(StringComparer.Ordinal);
    private readonly HashSet<ushort> present = new();
    private readonly List<StorageOp> queued = new();
    private readonly HashSet<string> ownPendingPuts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> ownTakes = new(StringComparer.Ordinal);

    public ushort Shard { get; } = shard;
    /// <summary>Локация сессии (номер на карте); -1 — не в аванпосте игроков.</summary>
    public int Location { get; private set; } = -1;
    public string Session { get; private set; } = "";
    public long SessionStart { get; private set; }
    /// <summary>Ждём снимка от присутствующих: чужие операции копятся, свои идут сразу.</summary>
    public bool Pending { get; private set; }
    public IReadOnlyCollection<string> Taken => taken;
    public IReadOnlyCollection<ushort> Present => present;
    public bool Active => Location >= 0;

    /// <summary>Вход в аванпост игроков: операция Enter (её — в журнал).</summary>
    public StorageOp Enter(int location, long nowMs)
    {
        Leave();
        Location = location;
        SessionStart = nowMs;
        Session = $"{Shard}.{nowMs.ToString(CultureInfo.InvariantCulture)}";
        Pending = true;
        log($"storage: enter location {location}, session {Session}: waiting for the contents of shards already here");
        return new StorageOp(StorageAct.Enter, Shard, location, nowMs, Session, []);
    }

    /// <summary>Конец раунда или уход: сессия кончилась, чужие операции больше не применяются.</summary>
    public void Leave()
    {
        Location = -1;
        Session = "";
        Pending = false;
        taken.Clear();
        present.Clear();
        queued.Clear();
        ownPendingPuts.Clear();
        ownTakes.Clear();
    }

    /// <summary>
    /// Слать ли свою операцию в журнал: один в локации (никого не видно и не ждём снимка) — нет, пришедший позже получит
    /// снимок (J95: журнал не копит перекладку того, кто один); вход и снимок — всегда.
    /// </summary>
    public bool Needed(StorageOp op) => op.Act is StorageAct.Enter or StorageAct.Snapshot || Pending || present.Count > 0;

    /// <summary>Свой игрок положил вещь — операция Put.</summary>
    public StorageOp LocalPut(string id, string key, XElement xml, long nowMs)
    {
        if (Pending) { ownPendingPuts.Add(id); }
        return new StorageOp(StorageAct.Put, Shard, Location, nowMs, id, StorageBlob.Put(key, xml));
    }

    /// <summary>Свой игрок взял вещь — операция Take; время — для гонки с чужим взятием той же вещи.</summary>
    public StorageOp LocalTake(string id, long nowMs)
    {
        taken.Add(id);
        ownTakes[id] = nowMs;
        return new StorageOp(StorageAct.Take, Shard, Location, nowMs, id, []);
    }

    /// <summary>Чужая операция. Вернёт Snapshot-ответ, если на неё надо ответить (содержимое — через <paramref name="contents"/>).</summary>
    public StorageOp? OnForeign(StorageOp op, long nowMs, Func<IEnumerable<StorageItem>> contents)
    {
        if (!Active || op.Shard == Shard || op.Location != Location) { return null; }
        switch (op.Act)
        {
            case StorageAct.Enter:
                if (op.TimeMs < nowMs - AnswerWindowMs) { log($"storage: enter {op.Id} of shard {op.Shard} is too old — no answer"); return null; }
                present.Add(op.Shard);
                // Пришли вдвоём: отвечает меньший номер шарда, он и есть основа; больший ждёт его ответа (J95).
                if (Pending && Shard > op.Shard) { return null; }
                if (Pending) { Settle("answered a newcomer with a smaller claim"); }
                var items = contents().ToList();
                log($"storage: shard {op.Shard} entered — snapshot of {items.Count} item(s), {taken.Count} taken");
                return new StorageOp(StorageAct.Snapshot, Shard, Location, nowMs, op.Id, StorageBlob.Snapshot(items, taken, present.Append(Shard)));
            case StorageAct.Snapshot:
                present.Add(op.Shard);   // ответил кому-то в этой локации — значит, он здесь
                if (op.Id != Session || !Pending) { return null; }
                Adopt(op);
                return null;
            case StorageAct.Put:
            case StorageAct.Take:
                if (op.TimeMs < SessionStart - StaleMs) { log($"storage: {op.Act} {op.Id} of shard {op.Shard} is from an earlier visit — skipped"); return null; }
                if (Pending) { queued.Add(op); return null; }
                if (!present.Contains(op.Shard)) { log($"storage: {op.Act} {op.Id} of shard {op.Shard}, which is not here — skipped"); return null; }
                Apply(op);
                return null;
        }
        return null;
    }

    /// <summary>Каждый тик: вход без ответа дольше PendingTimeoutMs — один в локации, своё содержимое остаётся.</summary>
    public void Tick(long nowMs)
    {
        if (Pending && nowMs - SessionStart >= PendingTimeoutMs) { Settle("no answer — alone here, own contents stay"); }
        if (ownTakes.Count > 0)
        {
            foreach (var id in ownTakes.Where(kv => nowMs - kv.Value > OwnTakeKeepMs).Select(kv => kv.Key).ToList()) { ownTakes.Remove(id); }
        }
    }

    private void Settle(string why)
    {
        Pending = false;
        ownPendingPuts.Clear();
        log($"storage: session {Session} settled ({why}); {queued.Count} queued op(s) applied");
        var q = queued.ToList();
        queued.Clear();
        foreach (var op in q.Where(o => present.Contains(o.Shard))) { Apply(op); }
    }

    private void Adopt(StorageOp snap)
    {
        var (items, snapTaken, snapPresent) = StorageBlob.ReadSnapshot(snap.Blob);
        present.Add(snap.Shard);
        foreach (ushort s in snapPresent.Where(s => s != Shard)) { present.Add(s); }
        foreach (var t in snapTaken) { taken.Add(t); }
        var want = items.Where(i => !taken.Contains(i.Id)).ToDictionary(i => i.Id, StringComparer.Ordinal);
        int removed = 0, spawned = 0;
        // Своё из сейва — убрать: содержимое теперь то, что у присутствующих; положенное своими после входа — оставить.
        foreach (var id in world.Ids.ToList())
        {
            if (want.ContainsKey(id) || (ownPendingPuts.Contains(id) && !taken.Contains(id))) { continue; }
            world.Remove(id);
            removed++;
        }
        foreach (var i in want.Values.Where(i => !world.Has(i.Id)))
        {
            world.Spawn(i.Id, i.Key, i.Xml);
            spawned++;
        }
        log($"storage: adopted snapshot of shard {snap.Shard}: {removed} own item(s) removed, {spawned} spawned, present [{string.Join(",", present.Order())}]");
        Settle($"snapshot of shard {snap.Shard}");
    }

    private void Apply(StorageOp op)
    {
        switch (op.Act)
        {
            case StorageAct.Put:
                if (taken.Contains(op.Id) || world.Has(op.Id)) { return; }
                if (StorageBlob.ReadPut(op.Blob) is not { } put) { log($"storage: put {op.Id} without contents — skipped"); return; }
                world.Spawn(op.Id, put.Key, put.Item);
                return;
            case StorageAct.Take:
                taken.Add(op.Id);
                if (world.Has(op.Id)) { world.Remove(op.Id); return; }
                if (ownTakes.TryGetValue(op.Id, out long mine) && StorageOp.Before(op.TimeMs, op.Shard, mine, Shard))
                {
                    // Взяли одновременно: первая по порядку — чужая (J95). Вещь у нас пропадает, игроку — окно.
                    ownTakes.Remove(op.Id);
                    log($"storage: {op.Id} was taken first by shard {op.Shard} — revoked here");
                    world.Revoke(op.Id);
                }
                return;
        }
    }
}
