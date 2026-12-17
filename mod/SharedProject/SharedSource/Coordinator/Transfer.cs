// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Перенос персонажа между шардами двумя фазами (CLAUDE.md PE2, PE10–PE12; docs/протокол.md п.3:
// TransferBegin / TransferAccept / TransferCommit / TransferAbort). Ядро не знает игры: снять, заморозить,
// убрать и создать персонажа делает IShardCharacters (в игре — серверная часть плагина), доставку — ITransferLink.
//
// Инвариант: персонаж ровно в одном месте, без дюпа и потери.
//   - источник снимает пакет и замораживает персонажа (Begin); до решения цель держит копию только «на складе» (Staged),
//     не живой;
//   - решение принимает ТОЛЬКО источник: Accept цели -> Commit (сначала убрать у себя, потом разослать),
//     нет Accept за AcceptTimeout или отказ цели -> Abort (разморозить у себя, разослать);
//   - потерянные кадры добираются повтором: источник повторяет Begin, цель — Accept («каково решение?»), источник
//     на повторный Accept отвечает уже принятым решением. Цель сама склад не бросает: решение могло уже состояться.
//   - падение процесса (Q29, J76): каждое состояние уходит в журнал на диск (ITransferStore) ДО действия и кадра.
//     При старте: источник Prepared -> Abort (решения не было, значит и Commit не уходил); цель Staged -> снова спрашивает;
//     решённая, но ещё не осевшая в ванильном сейве запись -> IShardCharacters.Recover («здесь» или «не здесь»).
//   - перенос на сейве (J90, PE28–PE30): персонаж уходит из мира источника перед его ванильным сейвом (TransferMode.AtSave):
//     снимок и уход — сразу, Commit — только когда есть и Accept цели, и сейв источника уже без персонажа (SavedOut).
//     Сейва не было (источник перезагрузил старый сейв, упал) -> Abort, персонаж — из сейва; был -> из пакета.
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

/// <summary>TransferBegin: персонаж (AccountId), откуда, куда, ванильный CharacterCampaignData в сжатом XML (протокол п.3).</summary>
/// <param name="Id">Номер переноса = op начала; его несут Accept, Commit и Abort. Источник задаёт его сам, чтобы повтор Begin был тем же переносом.</param>
public sealed record TransferBeginBody(OpId Id, string Account, string Name, ushort From, ushort To, byte[] Package, byte[] Hash)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        Id.Write(w);
        w.Str(Account);
        w.Str(Name);
        w.U16(From);
        w.U16(To);
        w.Bytes(Package);
        w.Bytes(Hash);
        return w.ToArray();
    }

    public static TransferBeginBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        var body = new TransferBeginBody(OpId.Read(r), r.Str(), r.Str(), r.U16(), r.U16(), r.Bytes(), r.Bytes());
        r.ExpectEnd();
        return body;
    }
}

/// <summary>TransferAccept, TransferCommit, TransferAbort: op начала, стороны, причина (у Abort).</summary>
public sealed record TransferRefBody(OpId Id, string Account, ushort From, ushort To, string Reason)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        Id.Write(w);
        w.Str(Account);
        w.U16(From);
        w.U16(To);
        w.Str(Reason);
        return w.ToArray();
    }

    public static TransferRefBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        var body = new TransferRefBody(OpId.Read(r), r.Str(), r.U16(), r.U16(), r.Str());
        r.ExpectEnd();
        return body;
    }
}

public enum TransferRole : byte { Source, Target, Observer }

/// <summary>Как персонаж уходит из мира источника (J90).</summary>
public enum TransferMode : byte
{
    /// <summary>Живой персонаж замораживается до решения (PE17, PE27): «Уйти сейчас» на аванпосте (PE30), консоль.</summary>
    Freeze,
    /// <summary>Убран сразу, решение — без ожидания: источник между раундами, сейв свежий (PE29).</summary>
    Withdraw,
    /// <summary>Убран перед ванильным сейвом источника, в тот же сейв; Commit — только после этого сейва (PE28).</summary>
    AtSave,
}

public enum TransferState : byte
{
    /// <summary>Источник: пакет снят, персонаж заморожен, ждём Accept.</summary>
    Prepared,
    /// <summary>Цель: пакет принят и проверен, персонаж НЕ живой — ждём Commit.</summary>
    Staged,
    Committed,
    Aborted,
}

public sealed class TransferRecord
{
    public required OpId Id { get; init; }
    public required string Account { get; init; }
    public required string Name { get; init; }
    public required ushort From { get; init; }
    public required ushort To { get; init; }
    public required TransferRole Role { get; init; }
    public TransferState State { get; internal set; }
    /// <summary>Сжатый пакет (у источника и цели; у наблюдателя — тоже, протокол п.3: Begin «всем»).</summary>
    public byte[] Package { get; internal set; } = [];
    public XElement? Data { get; internal set; }
    public TimeSpan BegunAt { get; internal set; }
    public TimeSpan? DecidedAt { get; internal set; }
    public string? Reason { get; internal set; }
    /// <summary>SteamID хоста цели — от него пришёл Accept; по нему клиент переподключается (PE3).</summary>
    public ulong TargetPeer { get; internal set; }
    /// <summary>Отпечаток кампании шарда на момент записи (KO40); восстановление после падения — только в той же кампании.</summary>
    public ulong Campaign { get; internal set; }
    /// <summary>Мир этого процесса уже отражает решение (убран, разморожен, создан у цели). Ванильный сейв после этого — «осел».</summary>
    public bool Applied { get; internal set; }
    /// <summary>Решение уже в ванильном сейве шарда: после падения делать нечего, пакет не нужен.</summary>
    public bool Settled { get; internal set; }
    /// <summary>Запись поднята из журнала после перезапуска процесса — или источник перезагрузил свой сейв (мир откатился к нему).</summary>
    public bool Recovered { get; internal set; }
    /// <summary>Как персонаж ушёл из мира источника (J90).</summary>
    public TransferMode Mode { get; init; }
    /// <summary>Источник, убран не заморозкой: вернуть его при Abort можно только из сейва или пакета.</summary>
    public bool Withdrawn => Mode != TransferMode.Freeze;
    /// <summary>Источник, AtSave: ванильный сейв источника уже записан без персонажа (хук сейва после ухода).</summary>
    public bool SavedOut { get; internal set; }
    /// <summary>AtSave: Accept цели пришёл до сейва — Commit ждёт сейва (только в памяти: после падения Prepared -> Abort).</summary>
    internal bool Accepted;
    /// <summary>AtSave: цель отказала до сейва — Abort после сейва (персонаж уже убран, мир в переходе: вернуть — после сейва, из пакета).</summary>
    internal string? Refused;
    internal TimeSpan? SavedAt;

    /// <summary>
    /// Recover(здесь) по этой записи — только из пакета (J90): персонаж убран не заморозкой, и мир не откатывался к сейву с ним
    /// (!Recovered) или сейв уже без него (SavedOut). Иначе — версия сейва, а нет её там — пакет.
    /// </summary>
    public bool RestoreFromPackage => Withdrawn && (SavedOut || !Recovered);
    /// <summary>Порядок записи в журнале шарда (последняя по персонажу решает при восстановлении).</summary>
    internal long Order;
    internal TimeSpan LastSentAt;
    internal byte[] BeginFrame = [];

    public override string ToString() => $"transfer {Id} '{Name}' ({Account}) shard {From} -> {To}: {Role} {State}{(Reason is null ? "" : " (" + Reason + ")")}";
}

/// <summary>Игровая сторона переноса. Все вызовы — из того же потока, что и Tick менеджера.</summary>
public interface IShardCharacters
{
    /// <summary>Источник: снять ванильный CharacterCampaignData и заморозить персонажа. null — нельзя (причина в reason).</summary>
    XElement? SnapshotAndFreeze(string account, out string name, out string reason);

    /// <summary>
    /// Источник, J90: снять CharacterCampaignData и сразу убрать персонажа и всё на нём из мира и данных кампании (без
    /// переподключения игрока). null — нельзя. Abort вернёт его через Recover(здесь), Commit — Release (только отправить игрока).
    /// </summary>
    XElement? SnapshotAndWithdraw(string account, out string name, out string reason);

    /// <summary>Источник, Abort заморозки: вернуть персонажа игроку как был.</summary>
    void Unfreeze(TransferRecord transfer);

    /// <summary>Источник, Commit: убрать персонажа и всё на нём из шарда и данных кампании (уже убранного — нет); отправить игрока к цели.</summary>
    void Release(TransferRecord transfer);

    /// <summary>Цель: можно ли принять (null — можно). Например, персонаж уже живёт здесь.</summary>
    string? CanReceive(string account);

    /// <summary>Цель, Begin: пакет на складе, персонаж ещё не живой.</summary>
    void Stage(TransferRecord transfer);

    /// <summary>Цель, Commit: персонаж свободен — создать при входе игрока.</summary>
    void Activate(TransferRecord transfer);

    /// <summary>Цель, Abort: склад очистить.</summary>
    void Drop(TransferRecord transfer);

    /// <summary>
    /// После перезапуска процесса (мир откатился к ванильному сейву): по решённой, но не осевшей записи персонаж должен
    /// быть здесь (<paramref name="mustBeHere"/>: из сейва, а нет его там — из пакета) или не здесь (убрать, если сейв вернул).
    /// J90: Abort убранного (Withdrawn) — тоже сюда; если мир не откатывался к сейву, где он есть (!Recovered), или сейв уже
    /// без него (SavedOut) — только из пакета, заменив то, что дала ваниль (нового персонажа с вещами профессии).
    /// Сделано — TransferManager.MarkApplied.
    /// </summary>
    void Recover(TransferRecord transfer, bool mustBeHere);
}

/// <summary>Доставка тел Transfer* между шардами. В игре — через клиент-хост и Steam relay (протокол п.1 ★A).</summary>
public interface ITransferLink
{
    /// <summary>Отправить шарду <paramref name="toShard"/>; 0 — всем шардам кампании.</summary>
    void Send(ushort toShard, MsgType type, byte[] payload);
}

public sealed class TransferOptions
{
    /// <summary>Как часто повторять Begin (источник) и Accept (цель), пока нет ответа. Прикидка, не замер.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Сколько источник ждёт Accept, прежде чем отменить перенос. Прикидка: два периода heartbeat.</summary>
    public TimeSpan AcceptTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

public readonly record struct TransferStart(TransferRecord? Transfer, string? Error)
{
    public bool Ok => Transfer is not null;
}

public sealed class TransferManager
{
    private readonly ushort self;
    private readonly IShardCharacters characters;
    private readonly ITransferLink link;
    private readonly Action<string> log;
    private readonly TransferOptions options;
    private readonly Dictionary<OpId, TransferRecord> transfers = new();
    private readonly Dictionary<string, (ushort Shard, bool InTransit)> owners = new();
    private readonly ITransferStore? store;
    private ulong seq;
    private long order;
    private bool recoveryPending;

    public TransferManager(ushort shardId, IShardCharacters characters, ITransferLink link, Action<string> log, TransferOptions? options = null, ITransferStore? store = null)
    {
        self = shardId;
        this.characters = characters;
        this.link = link;
        this.log = log;
        this.options = options ?? new TransferOptions();
        this.store = store;
        // Номер переноса не должен совпасть с номером до перезапуска процесса: старт счётчика — случайный.
        seq = (ulong)Random.Shared.NextInt64(1, long.MaxValue / 2);
        Tm.Gauge("transfer.active", () => transfers.Values.Count(t => t.State is TransferState.Prepared or TransferState.Staged && t.Role != TransferRole.Observer));
        Load();
    }

    /// <summary>Отпечаток кампании шарда (KO40) — в каждую запись; 0 — кампании нет (песочница самотеста).</summary>
    public Func<ulong> Campaign { get; set; } = () => 0;

    public ushort ShardId => self;
    public IReadOnlyDictionary<OpId, TransferRecord> Transfers => transfers;

    /// <summary>Где персонаж по известным этому шарду переносам: шард и «в пути» (основа владельцев персонажей KO15).</summary>
    public IReadOnlyDictionary<string, (ushort Shard, bool InTransit)> Owners => owners;

    /// <summary>Источник, Commit состоялся — персонаж убран здесь (для лога и замера).</summary>
    public event Action<TransferRecord>? Committed;
    /// <summary>Цель, Commit пришёл — персонаж свободен здесь.</summary>
    public event Action<TransferRecord>? Activated;
    public event Action<TransferRecord>? Aborted;

    /// <summary>
    /// Начать перенос персонажа <paramref name="account"/> в шард <paramref name="toShard"/>. Это и есть API для двери PE7:
    /// дверь лишь вызывает Begin. Ошибка — сразу, без сети; иначе ответ придёт событием Committed или Aborted.
    /// <paramref name="mode"/> (J90): заморозка (по умолчанию), уход сразу (между раундами) или уход перед сейвом источника.
    /// </summary>
    public TransferStart Begin(string account, ushort toShard, TimeSpan now, TransferMode mode = TransferMode.Freeze)
    {
        RecoverOnce(now);
        if (toShard == 0 || toShard == self) { return Fail($"bad target shard {toShard}"); }
        if (transfers.Values.FirstOrDefault(t => t.Account == account && t.State is TransferState.Prepared or TransferState.Staged) is { } busy)
        {
            return Fail($"already in transfer {busy.Id}");
        }

        // Уход меняет только мир в памяти: запись ниже ляжет на диск раньше любого сейва и кадра (упади процесс между ними —
        // мир с диска всё равно с персонажем, записи нет -> переноса не было).
        string name, reason;
        XElement? data = mode == TransferMode.Freeze
            ? characters.SnapshotAndFreeze(account, out name, out reason)
            : characters.SnapshotAndWithdraw(account, out name, out reason);
        if (data is null) { return Fail(reason); }

        byte[] package = TransferPackage.Pack(data);
        var t = new TransferRecord
        {
            Id = new OpId(self, ++seq), Account = account, Name = name, From = self, To = toShard,
            Role = TransferRole.Source, State = TransferState.Prepared, Package = package, Data = data, BegunAt = now, Mode = mode,
        };
        t.BeginFrame = new TransferBeginBody(t.Id, account, name, self, toShard, package, TransferPackage.Hash(data)).Encode();
        Add(t);
        owners[account] = (self, true);
        Persist(); // до первого кадра: упади процесс сейчас — после старта будет Abort, а не забытый замороженный персонаж
        string how = mode switch
        {
            TransferMode.Freeze => "character frozen",
            TransferMode.Withdraw => "character withdrawn (between rounds)",
            _ => "character withdrawn before the save, commit waits for the save",
        };
        log($"{t}: begin, {how}, package {package.Length} B (xml {TransferPackage.Utf8(data).Length} B)");
        Phase("begin", t, now, ("bytes", package.Length), ("mode", mode));
        SendBegin(t, now);
        return new TransferStart(t, null);

        TransferStart Fail(string why)
        {
            log($"transfer of {account} to shard {toShard} refused: {why}");
            Tm.Warn("transfer", "refused", ("account", account), ("to", toShard), ("reason", why));
            return new TransferStart(null, why);
        }
    }

    /// <summary>Тело Transfer* или Nack от шарда <paramref name="fromShard"/>; <paramref name="fromPeer"/> — SteamID его хоста.</summary>
    public void OnMessage(ushort fromShard, ulong fromPeer, MsgType type, byte[] payload, TimeSpan now)
    {
        RecoverOnce(now);
        try
        {
            switch (type)
            {
                case MsgType.TransferBegin:
                    var begin = TransferBeginBody.Decode(payload);
                    if (Spoofed(type, begin.From, fromShard)) { return; }
                    OnBegin(begin, now);
                    break;
                case MsgType.TransferAccept:
                    var accept = TransferRefBody.Decode(payload);
                    if (Spoofed(type, accept.To, fromShard)) { return; }
                    OnAccept(accept, fromPeer, now);
                    break;
                case MsgType.TransferCommit:
                    var commit = TransferRefBody.Decode(payload);
                    if (Spoofed(type, commit.From, fromShard)) { return; }
                    OnCommit(commit, now);
                    break;
                case MsgType.TransferAbort:
                    var abort = TransferRefBody.Decode(payload);
                    if (Spoofed(type, abort.From, fromShard)) { return; }
                    OnAbort(abort, now);
                    break;
                case MsgType.Nack: OnNack(AckBody.Decode(payload), fromShard, now); break;
                default: log($"transfer manager: ignore {type} from shard {fromShard}"); break;
            }
        }
        catch (MalformedFrameException e)
        {
            log($"drop malformed {type} from shard {fromShard}: {e.Message}");
            Tm.Error("transfer", "body.malformed", ("type", type), ("from", fromShard), ("error", e.Message));
        }
    }

    /// <summary>Begin, Commit, Abort шлёт только источник, Accept — только цель; чужой шард решение не подделает.</summary>
    private bool Spoofed(MsgType type, ushort expected, ushort fromShard)
    {
        if (expected == fromShard) { return false; }
        log($"drop {type} from shard {fromShard}: only shard {expected} may send it");
        Tm.Error("transfer", "spoofed", ("type", type), ("from", fromShard), ("expected", expected));
        return true;
    }

    public void Tick(TimeSpan now)
    {
        RecoverOnce(now);
        foreach (var t in transfers.Values.ToList())
        {
            if (t.Role == TransferRole.Source && t.State == TransferState.Prepared)
            {
                // J90: до сейва источника решать нечего (Commit ждёт сейва, Abort — тоже: персонаж уже убран, мир в переходе);
                // срок Accept — от сейва.
                bool waitsSave = t.Mode == TransferMode.AtSave && !t.SavedOut;
                if (!waitsSave && now - (t.SavedAt ?? t.BegunAt) >= options.AcceptTimeout)
                {
                    AbortAsSource(t, $"no accept from shard {t.To} in {options.AcceptTimeout.TotalSeconds:0}s", now);
                }
                else if (!t.Accepted && now - t.LastSentAt >= options.RetryInterval)
                {
                    log($"{t}: no accept yet, resend begin");
                    Phase("resend.begin", t, now);
                    SendBegin(t, now);
                }
            }
            else if (t.Role == TransferRole.Target && t.State == TransferState.Staged && now - t.LastSentAt >= options.RetryInterval)
            {
                // Цель не решает сама: решение могло уже состояться у источника. Повторный Accept = «каково решение?».
                log($"{t}: no decision yet, resend accept");
                Phase("resend.accept", t, now);
                SendRef(t, MsgType.TransferAccept, t.From, now);
            }
        }
    }

    private void OnBegin(TransferBeginBody b, TimeSpan now)
    {
        if (transfers.TryGetValue(b.Id, out var known))
        {
            if (known.Role == TransferRole.Target && known.State is TransferState.Staged or TransferState.Committed)
            {
                log($"{known}: repeated begin, resend accept");
                SendRef(known, MsgType.TransferAccept, known.From, now);
            }
            return; // повтор у наблюдателя или после Abort — ничего
        }

        if (b.To != self)
        {
            Add(new TransferRecord { Id = b.Id, Account = b.Account, Name = b.Name, From = b.From, To = b.To, Role = TransferRole.Observer, State = TransferState.Prepared, BegunAt = now });
            owners[b.Account] = (b.From, true);
            Persist();
            log($"observe transfer {b.Id} '{b.Name}' shard {b.From} -> {b.To}: in transit");
            Phase("observe", transfers[b.Id], now);
            return;
        }

        var t = new TransferRecord
        {
            Id = b.Id, Account = b.Account, Name = b.Name, From = b.From, To = b.To,
            Role = TransferRole.Target, State = TransferState.Staged, Package = b.Package, BegunAt = now,
        };
        string? refuse = null;
        try
        {
            t.Data = TransferPackage.Unpack(b.Package);
            if (!TransferPackage.Hash(t.Data).AsSpan().SequenceEqual(b.Hash)) { refuse = "package hash mismatch"; }
        }
        catch (MalformedFrameException e)
        {
            refuse = e.Message;
        }
        refuse ??= characters.CanReceive(b.Account);
        if (refuse is not null)
        {
            // Цель не пишет запись: источник отменит перенос сам и, если Nack потеряется, — по таймауту.
            log($"transfer {b.Id} '{b.Name}' from shard {b.From}: refuse: {refuse}");
            Tm.Warn("transfer", "refuse", ("id", b.Id), ("name", b.Name), ("from", b.From), ("to", b.To), ("reason", refuse));
            link.Send(b.From, MsgType.Nack, new AckBody(b.Id, refuse).Encode());
            return;
        }

        Add(t);
        owners[t.Account] = (t.From, true);
        Persist(); // склад на диске до Accept: после Accept источник может решить Commit и убрать персонажа у себя
        characters.Stage(t);
        log($"{t}: staged (not alive until commit), accept -> shard {t.From}");
        Phase("staged", t, now, ("bytes", b.Package.Length));
        SendRef(t, MsgType.TransferAccept, t.From, now);
    }

    private void OnAccept(TransferRefBody r, ulong fromPeer, TimeSpan now)
    {
        if (!transfers.TryGetValue(r.Id, out var t) || t.Role != TransferRole.Source)
        {
            if (r.From == self)
            {
                // Источник не знает перенос (например, перезапуск процесса): персонаж остался здесь -> только отмена.
                log($"accept for unknown transfer {r.Id} from shard {r.To}: answer abort");
                link.Send(r.To, MsgType.TransferAbort, (r with { Reason = "unknown transfer at source" }).Encode());
            }
            return;
        }

        switch (t.State)
        {
            case TransferState.Prepared:
                t.TargetPeer = fromPeer;
                if (t.Mode == TransferMode.AtSave && !t.SavedOut)
                {
                    // J90: цель готова, но сейв источника ещё с персонажем — Commit сейчас дал бы дюп при падении до сейва.
                    if (!t.Accepted) { log($"{t}: accepted, commit waits for the source save"); Phase("accepted.waiting", t, now); }
                    t.Accepted = true;
                    break;
                }
                Commit(t, now);
                break;
            case TransferState.Committed:
                log($"{t}: repeated accept, resend commit");
                SendRef(t, MsgType.TransferCommit, t.To, now);
                break;
            case TransferState.Aborted:
                log($"{t}: accept after abort, resend abort");
                SendRef(t, MsgType.TransferAbort, t.To, now);
                break;
        }
    }

    /// <summary>Источник решил Commit: решение — на диск, потом убрать у себя, потом разослать.</summary>
    private void Commit(TransferRecord t, TimeSpan now)
    {
        // Порядок важен: обрыв между шагами — цель спросит повтором Accept; падение процесса — решение уже в журнале,
        // после старта ответ тот же (Commit).
        t.State = TransferState.Committed;
        t.DecidedAt = now;
        Persist();
        characters.Release(t);
        t.Applied = true;
        Persist();
        owners[t.Account] = (t.To, false);
        log(FormattableString.Invariant($"{t}: commit, character released here after {(now - t.BegunAt).TotalMilliseconds:0} ms"));
        Phase("commit", t, now);
        Tm.Observe("transfer.commit_ms", (now - t.BegunAt).TotalMilliseconds);
        SendRef(t, MsgType.TransferCommit, 0, now);
        Committed?.Invoke(t);
    }

    private void OnCommit(TransferRefBody r, TimeSpan now)
    {
        if (!transfers.TryGetValue(r.Id, out var t))
        {
            owners[r.Account] = (r.To, false);
            return;
        }
        if (t.Role == TransferRole.Observer)
        {
            if (t.State != TransferState.Prepared) { return; }
            t.State = TransferState.Committed;
            t.Applied = true;
            owners[t.Account] = (t.To, false);
            Persist();
            log($"{t}");
            Phase("observed.commit", t, now);
            return;
        }
        if (t.Role != TransferRole.Target || t.State != TransferState.Staged) { return; } // повтор — уже применено

        t.State = TransferState.Committed;
        t.DecidedAt = now;
        owners[t.Account] = (t.To, false);
        Persist(); // Applied ставит игровая сторона, когда персонаж создан (MarkApplied); до тех пор пакет — на диске
        characters.Activate(t);
        log(FormattableString.Invariant($"{t}: activated here after {(now - t.BegunAt).TotalMilliseconds:0} ms since staged"));
        Phase("activated", t, now);
        Tm.Observe("transfer.activate_ms", (now - t.BegunAt).TotalMilliseconds);
        Activated?.Invoke(t);
    }

    private void OnAbort(TransferRefBody r, TimeSpan now)
    {
        if (!transfers.TryGetValue(r.Id, out var t))
        {
            // Abort раньше Begin (или Begin потерян): запомнить, чтобы поздний Begin не положил пакет на склад.
            Add(new TransferRecord { Id = r.Id, Account = r.Account, Name = "", From = r.From, To = r.To, Role = r.To == self ? TransferRole.Target : TransferRole.Observer, State = TransferState.Aborted, BegunAt = now, Reason = r.Reason, Applied = true });
            owners[r.Account] = (r.From, false);
            Persist();
            return;
        }
        if (t.Role == TransferRole.Source || t.State is TransferState.Aborted or TransferState.Committed) { return; }

        bool staged = t.Role == TransferRole.Target;
        t.State = TransferState.Aborted;
        t.DecidedAt = now;
        t.Reason = r.Reason;
        t.Applied = true;
        owners[t.Account] = (t.From, false);
        Persist();
        if (staged) { characters.Drop(t); }
        log($"{t}{(staged ? ": staged package dropped" : "")}");
        Phase("aborted", t, now, ("reason", r.Reason));
        Aborted?.Invoke(t);
    }

    private void OnNack(AckBody nack, ushort fromShard, TimeSpan now)
    {
        if (transfers.TryGetValue(nack.Ref, out var t) && t.Role == TransferRole.Source && t.State == TransferState.Prepared && fromShard == t.To)
        {
            string reason = $"shard {fromShard} refused: {nack.Reason}";
            if (t.Mode == TransferMode.AtSave && !t.SavedOut)
            {
                if (t.Refused is null) { log($"{t}: {reason}; abort after the source save"); }
                t.Refused = reason;
                return;
            }
            AbortAsSource(t, reason, now);
        }
    }

    private void AbortAsSource(TransferRecord t, string reason, TimeSpan now)
    {
        t.State = TransferState.Aborted;
        t.DecidedAt = now;
        t.Reason = reason;
        Persist();
        if (t.Recovered || t.Withdrawn)
        {
            // Процесс перезапущен или персонаж убран (J90): замороженного в памяти нет — Recover решит, из сейва он или из пакета.
            characters.Recover(t, mustBeHere: true);
        }
        else
        {
            characters.Unfreeze(t);
            t.Applied = true;
            Persist();
        }
        owners[t.Account] = (self, false);
        log($"{t}: abort, character {(t.Recovered || t.Withdrawn ? "restored" : "unfrozen")} here");
        Phase("abort", t, now, ("reason", reason));
        SendRef(t, MsgType.TransferAbort, 0, now);
        Aborted?.Invoke(t);
    }

    /// <summary>Игровая сторона сделала то, что запись требует от мира (персонаж создан у цели, восстановлен после падения).</summary>
    public void MarkApplied(TransferRecord t)
    {
        if (t.Applied) { return; }
        t.Applied = true;
        Persist();
    }

    /// <summary>
    /// J90: идёт ванильный сейв источника (хук сейва: данные персонажей уже собраны, MultiPlayerCampaign.cs:1729–1742) — кто
    /// ушёл перед ним (AtSave), в этом сейве уже без себя: SavedOut на диск сразу. Падение между хуком и записью файла сейва
    /// даст Abort и восстановление из пакета вместо версии старого сейва — не дюп и не потеря. Решения — в OnCampaignSaved.
    /// </summary>
    public void OnCampaignSaving(TimeSpan now)
    {
        RecoverOnce(now);
        var outs = transfers.Values.Where(t => t.Role == TransferRole.Source && t.State == TransferState.Prepared && t.Mode == TransferMode.AtSave && !t.SavedOut).ToList();
        if (outs.Count == 0) { return; }
        foreach (var t in outs) { t.SavedOut = true; }
        Persist();
        foreach (var t in outs) { log($"{t}: the source save is written without the character"); Phase("saved.out", t, now); }
    }

    /// <summary>
    /// J90: источник загрузил ванильный сейв (хук загрузки), а ушедший перед сейвом ещё не в сейве (SavedOut нет) — сейва
    /// не было (ваниль кончила раунд без сейва: живых нет, MultiPlayerCampaign.cs:446) -> переноса не было: Abort, персонаж — из
    /// загруженного сейва.
    /// </summary>
    public void OnCampaignLoaded(TimeSpan now)
    {
        RecoverOnce(now);
        foreach (var t in transfers.Values.Where(t => t.Role == TransferRole.Source && t.State == TransferState.Prepared && t.Mode == TransferMode.AtSave && !t.SavedOut).ToList())
        {
            t.Recovered = true; // мир откатился к сейву, где персонаж есть
            AbortAsSource(t, "the source loaded its save before the withdrawal was saved", now);
        }
    }

    /// <summary>
    /// Ванильный сейв шарда записан: решения, уже отражённые миром, осели в нём — после падения делать по ним нечего,
    /// пакеты не нужны. Звать ПОСЛЕ записи файла сейва (следующий такт после хука сейва). J90: здесь же — решение по
    /// ушедшим перед этим сейвом: Accept был -> Commit, отказ -> Abort, иначе ждать Accept (срок — от сейва).
    /// </summary>
    public void OnCampaignSaved(TimeSpan now)
    {
        RecoverOnce(now);
        Settle();
        foreach (var t in transfers.Values.Where(t => t.Role == TransferRole.Source && t.State == TransferState.Prepared && t.SavedOut && t.SavedAt is null).ToList())
        {
            t.SavedAt = now;
            if (t.Refused is { } refused) { AbortAsSource(t, refused, now); }
            else if (t.Accepted) { Commit(t, now); }
            else { log($"{t}: saved out, waiting for accept"); }
        }
    }

    private void Settle()
    {
        int settled = 0;
        foreach (var t in transfers.Values)
        {
            if (t.Settled || !t.Applied || t.State is TransferState.Prepared or TransferState.Staged) { continue; }
            t.Settled = true;
            t.Package = [];
            t.Data = null;
            settled++;
        }
        if (settled == 0) { return; }
        Prune();
        Persist();
        log($"transfer journal: {settled} decided transfers settled in the vanilla save");
    }

    private void Add(TransferRecord t)
    {
        t.Order = ++order;
        t.Campaign = Campaign();
        transfers[t.Id] = t;
    }

    /// <summary>Осевших решённых — не больше TransferJournal.KeepSettled (новейшие); нерешённые и неосевшие — все.</summary>
    private void Prune()
    {
        foreach (var t in transfers.Values.Where(t => t.Settled).OrderByDescending(t => t.Order).Skip(TransferJournal.KeepSettled).ToList())
        {
            transfers.Remove(t.Id);
        }
    }

    private void Persist()
    {
        if (store is null) { return; }
        try
        {
            store.Save(transfers.Values);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Диск не принял — перенос идёт как до J76 (только память); громко в лог: после падения этот перенос не восстановится.
            log($"transfer journal: save failed: {e.Message}");
            Tm.Error("transfer", "journal.save_failed", ("error", e.Message));
        }
    }

    private void Load()
    {
        if (store is null) { return; }
        var loaded = store.Load();
        foreach (var t in loaded.OrderBy(t => t.Order))
        {
            t.Recovered = true;
            transfers[t.Id] = t;
            order = Math.Max(order, t.Order);
            owners[t.Account] = t.State switch
            {
                TransferState.Committed => (t.To, false),
                TransferState.Aborted => (t.From, false),
                _ => (t.From, true),
            };
        }
        recoveryPending = loaded.Count > 0;
        if (loaded.Count > 0)
        {
            log($"transfer journal: {loaded.Count} records after restart ({loaded.Count(t => !t.Settled)} not settled in the vanilla save)");
            Tm.Info("transfer", "journal.loaded", ("records", loaded.Count), ("unsettled", loaded.Count(t => !t.Settled)));
        }
    }

    /// <summary>Записи, решение которых меняет мир шарда: где персонаж должен быть после отката мира к сейву.</summary>
    private static bool ShapesWorld(TransferRecord t) =>
        (t.Role == TransferRole.Source && t.State is TransferState.Prepared or TransferState.Committed or TransferState.Aborted)
        || (t.Role == TransferRole.Target && t.State == TransferState.Committed);

    /// <summary>
    /// Первый такт после перезапуска. Правило (J76): нет решения в журнале — его не было и Commit не уходил (решение пишется
    /// до кадра) -> Abort; склад цели -> спрашивать дальше; решённое, но не осевшее в сейве -> Recover по последней записи
    /// персонажа (мир откатился к сейву, решение надо применить к нему заново).
    /// </summary>
    private void RecoverOnce(TimeSpan now)
    {
        // До любого кадра, такта или Begin: иначе повтор Accept цели, пришедший раньше первого такта, закоммитил бы
        // запись Prepared из журнала (поймано самотестом --crash, J76).
        if (recoveryPending) { Recover(now); }
    }

    private void Recover(TimeSpan now)
    {
        recoveryPending = false;
        foreach (var t in transfers.Values.Where(t => t.Recovered && t.Role == TransferRole.Target && t.State == TransferState.Staged))
        {
            t.LastSentAt = now - options.RetryInterval; // спросить сразу
            log($"{t}: staged before restart, asking the source again");
            Phase("recover.staged", t, now);
        }

        var unsettled = transfers.Values.Where(t => t.Recovered && !t.Settled && ShapesWorld(t)).ToList();
        foreach (var t in unsettled) { t.Applied = false; }
        foreach (var group in unsettled.GroupBy(t => t.Account))
        {
            var last = group.MaxBy(t => t.Order)!;
            foreach (var older in group.Where(t => t != last))
            {
                older.Applied = true; // перекрыта поздней записью того же персонажа
                if (older.State == TransferState.Prepared) { older.State = TransferState.Aborted; older.Reason = "superseded"; }
            }
            if (last.State == TransferState.Prepared)
            {
                AbortAsSource(last, "source restarted before a decision", now); // внутри — Recover(здесь)
                continue;
            }
            bool here = !(last.Role == TransferRole.Source && last.State == TransferState.Committed);
            log($"{last}: decided before restart, not yet in the vanilla save -> the character must {(here ? "" : "not ")}be here");
            Phase("recover", last, now, ("here", here));
            characters.Recover(last, here);
        }
        Persist();
    }

    /// <summary>Фаза переноса в лог событий (J50): кто, откуда, куда, роль, мс от начала у этого шарда.</summary>
    private static void Phase(string phase, TransferRecord t, TimeSpan now, params (string, object?)[] extra)
    {
        var level = phase is "abort" or "aborted" ? TmLevel.Warn : TmLevel.Info;
        Tm.Sink?.Write(level, "transfer", phase,
            [("id", t.Id), ("name", t.Name), ("from", t.From), ("to", t.To), ("role", t.Role), ("ms", (now - t.BegunAt).TotalMilliseconds), .. extra]);
    }

    private void SendBegin(TransferRecord t, TimeSpan now)
    {

        t.LastSentAt = now;
        link.Send(0, MsgType.TransferBegin, t.BeginFrame);
    }

    private void SendRef(TransferRecord t, MsgType type, ushort to, TimeSpan now)
    {
        t.LastSentAt = now;
        link.Send(to, type, new TransferRefBody(t.Id, t.Account, t.From, t.To, t.Reason ?? "").Encode());
    }
}
