// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Служба журнала на узле координатора (этап 4; CLAUDE.md KO24–KO31, ИЗМЕНЕНИЯ J45). Узел есть у каждого (KO10):
//   догон при старте — SyncRequest каждому пиру, свои операции до догона ждут (KO15); потом каждые 30 с снова (вектор
//   заодно сообщает пирам, что у нас есть, — по нему стабильный вектор свёртки);
//   своя операция — в журнал, сразу всем (KO10, KO16); чужая — причинно, через буфер;
//   квоты: выравнивание по горячим шардам, пул раздаёт сверщик (KO4, KO14, KO25);
//   сверка раз в 10 минут — сверщик с заменой, только догнавший, правка тихо + строка в лог (KO11, KO17, J27).
// Время передаётся снаружи (Tick(now)) — тесты детерминированы.
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public sealed class LedgerOptions
{
    /// <summary>Повтор SyncRequest всем: лечит потерянные рассылки и сообщает наш вектор (прикидка, не замер).</summary>
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Сколько ждать ответов на SyncRequest при старте, прежде чем писать свои операции (KO15).</summary>
    public TimeSpan StartupSyncWait { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Сверка KO11: «раз в 10 минут» (Lenin40k, J25).</summary>
    public TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Как часто держатель квоты смотрит, не отдать ли излишек (успеть увидеть чужие переводы).</summary>
    public TimeSpan LevelingInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Сворачивать, когда хвост длиннее.</summary>
    public int FoldMinTail { get; init; } = 64;
    /// <summary>Порог J24 п.5: участник, не видевший больше стольких операций хвоста, в стабильный вектор не входит.</summary>
    public int FoldLagOps { get; init; } = 500;
}

public enum ReconcileKind : byte { Probe = 0, Ahead = 1, Fixed = 2 }

/// <summary>Сверка KO11 (тип 20, KO19): Probe — вектор, хеш и состояние сверщика; Ahead — «у меня больше»; Fixed — что поправлено.</summary>
public sealed record ReconcileBody(ReconcileKind Kind, VectorClock Clock, ulong Hash, LedgerState? State, string Text)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8((byte)Kind);
        Clock.Write(w);
        w.U64(Hash);
        w.U8(State is null ? (byte)0 : (byte)1);
        State?.Write(w);
        w.Str(Text);
        return w.ToArray();
    }

    public static ReconcileBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        var kind = (ReconcileKind)r.U8();
        var clock = VectorClock.Read(r);
        ulong hash = r.U64();
        var state = r.U8() == 1 ? LedgerState.Read(r) : null;
        string text = r.Str();
        r.ExpectEnd();
        return new ReconcileBody(kind, clock, hash, state, text);
    }
}

public sealed class LedgerService
{
    private readonly CoordinatorNode node;
    private readonly LedgerOptions options;
    private readonly Action<string> log;
    private readonly Dictionary<ulong, VectorClock> known = new();
    private readonly HashSet<ulong> outstanding = new();
    private readonly List<Action> waiting = new();
    private readonly HashSet<OpId> redelivered = new();
    private TimeSpan? startedAt;
    private TimeSpan nextSync, nextLeveling, nextReconcile;
    private bool dirty;
    private uint savedRoundAtLoad;
    private ulong loadMark;
    private bool loaded;
    private ulong? lastReconciler;

    public LedgerService(CoordinatorNode node, ulong epochSeconds, Action<string> log, LedgerOptions? options = null)
    {
        this.node = node;
        this.log = log;
        this.options = options ?? new LedgerOptions();
        Ledger = new Ledger(node.Id, epochSeconds);
        node.LedgerSink = OnMessage;
        // Метрики журнала (J50): длина хвоста и всего операций, отставание от каждого пира в обе стороны, квоты, сверщик.
        // Счётчики векторных часов несут эпоху автора (Ledger.Create: Epoch | n) — их сумма не число операций; считаем применённые.
        long applied = 0;
        Ledger.Applied += _ => applied++;
        Tm.Gauge("ledger.applied", () => applied);
        Tm.Gauge("ledger.tail", () => Ledger.Tail.Count);
        Tm.Gauge("ledger.buffered", () => Ledger.Buffered);
        Tm.Gauge("ledger.caught_up", () => CaughtUp ? 1 : 0);
        Tm.Gauge("ledger.reconciler", () => IsReconciler ? 1 : 0);
        Tm.Gauge("bank.total", () => State.Total);
        Tm.Gauge("bank.pool", () => State.Quota(LedgerState.Pool));
        Tm.Gauge("bank.quota", () => IsShardHost ? MyQuota : null);
        Tm.GaugeSet("bank.quota_of", () => State.Quotas.Where(kv => kv.Key != LedgerState.Pool).Select(kv => ("s" + kv.Key, (double)kv.Value)).ToList());
        Tm.GaugeSet("ledger.lag", () => LagByPeer(theirs: false));
        Tm.GaugeSet("ledger.behind", () => LagByPeer(theirs: true));
        node.PeerReady += (peer, now) => RequestSync(peer.Id);
        Ledger.Applied += OnText;
        Ledger.TextFromCheckpoint += OnText;   // отстал за свёртку: строка пришла архивом чекпойнта (Q54)
        Ledger.Applied += OnStorage;
        Ledger.Applied += OnClaim;
    }

    private void OnStorage(LedgerOp op)
    {
        // Хранилища (J95): из сейва — прошлое, не применять; своё сервер уже сделал сам.
        if (op.Kind != LedgerOpKind.Storage || Ledger.Replaying || (IsShardHost && op.Shard == MyShard)) { return; }
        if (StorageOp.FromLedger(op) is { } s) { StorageReceived?.Invoke(s); }
    }

    private void OnClaim(LedgerOp op)
    {
        if (op.Kind != LedgerOpKind.EventClaim || Ledger.Replaying || (IsShardHost && op.Shard == MyShard)) { return; }
        ClaimReceived?.Invoke(op.To, op.Text, op.Shard);
    }

    /// <summary>Заявка неповторяемого события другим шардом (уровень, «event:…»/«set:…», шард) — Q38, J96.</summary>
    public event Action<ushort, string, ushort>? ClaimReceived;

    /// <summary>Своя заявка события (Q38, J96) — в журнал и всем.</summary>
    public void SendClaim(ushort level, string claim)
    {
        if (!IsShardHost) { return; }
        Emit(LedgerOpKind.EventClaim, MyShard, level, 0, 0, claim, null, gameSourced: false);
    }

    /// <summary>Операция хранилища аванпоста игроков от другого шарда доставлена (вживую или догоном), не из сейва (SH62, J95).</summary>
    public event Action<StorageOp>? StorageReceived;

    /// <summary>Своя операция хранилища (J95) — в журнал и всем; до догона ждёт, как прочие.</summary>
    public void SendStorage(StorageOp s)
    {
        if (!IsShardHost) { return; }
        Emit(LedgerOpKind.Storage, MyShard, unchecked((ushort)s.Location), (uint)s.Act, s.TimeMs, s.Id, null, gameSourced: false, s.Blob);
    }

    private void OnText(LedgerOp op)
    {
        // Строка терминала (J48): из сейва — уже была показана; своя — уже ушла ванильным WifiComponent по шарду (нет эха).
        if (op.Kind != LedgerOpKind.Text || Ledger.Replaying || (IsShardHost && op.Shard == MyShard)) { return; }
        TextReceived?.Invoke(op);
    }

    public Ledger Ledger { get; }
    public ulong Self => node.Id;
    public bool IsShardHost => node.Config.Self.Role == NodeRole.ShardHost;
    public ushort MyShard => IsShardHost ? node.Config.Self.ShardId : (ushort)0;
    public LedgerState State => Ledger.State;
    public long MyQuota => IsShardHost ? State.Quota(MyShard) : 0;

    /// <summary>Номер текущего раунда шарда = сохранённый + 1 («раунд» = промежуток между сейвами, KO27).</summary>
    public uint CurrentRound => IsShardHost ? State.SavedRound(MyShard) + 1 : 0;

    /// <summary>Догнал при старте: свои операции можно писать (KO15).</summary>
    public bool CaughtUp { get; private set; }

    /// <summary>Мой шард горячий (есть игроки). У хоста — из состояния своего шарда; null — не горячий.</summary>
    public Func<bool>? IsHot { get; set; }

    /// <summary>Квота моего шарда изменилась НЕ от моей же игры (перевод, чужая операция, сверка) — банк шарда сдвинуть на дельту.</summary>
    public event Action<long, string>? QuotaChanged;

    /// <summary>Репутация фракции изменилась не от моей игры — сдвинуть на дельту (тысячные).</summary>
    public event Action<string, long, string>? RepChanged;

    /// <summary>Строка терминала дальней связи от другого шарда доставлена (вживую или догоном), не из сейва и не своя (SV9, J48).</summary>
    public event Action<LedgerOp>? TextReceived;

    /// <summary>
    /// Последние строки других шардов в журнале (архив свёрнутых и хвост, ≤ 60 на частоту; Q54) — серверу шарда после
    /// загрузки: что из них уже на экране, решает он по своему сейву (Q56).
    /// </summary>
    public List<LedgerOp> RecentTexts() => Ledger.RecentTexts().Where(op => !(IsShardHost && op.Shard == MyShard)).ToList();

    /// <summary>Мир в журнале изменился (операция WorldDelta своя или чужая, чекпойнт) — пересчитать слитый мир (KO44, J68).</summary>
    public event Action? WorldChanged;

    /// <summary>Петля кампании в журнале выросла (финал SH51–SH52, J86): серверу — применить ванильный EndCampaign на границе раунда.</summary>
    public event Action<uint>? LoopChanged;

    /// <summary>Сколько раз кампания кончалась по журналу (ванильный campaign.endings у шарда, где был финал).</summary>
    public uint Loop => State.SavedRound(LedgerState.LoopKey);

    /// <summary>Шард одолел финал (ванильный EndCampaign): петля <paramref name="loop"/> — всем шардам (SH52).</summary>
    public void RecordCampaignEnd(uint loop)
    {
        if (!IsShardHost) { return; }
        if (loop <= Loop)
        {
            log($"campaign end: loop {loop} is already in the journal (loop {Loop}) — this shard applied it");
            return;
        }
        Emit(LedgerOpKind.CampaignEnd, MyShard, 0, loop, 0, "", null, gameSourced: false);
    }

    /// <summary>Записать журнал: у игрока — свой файл, у хоста — в сейв через серверную часть (docs/протокол.md п.5 ★A).</summary>
    public Action<XElement>? Persist { get; set; }

    /// <summary>Строки сверки «что разошлось и у кого» — их же пишет лог мода (KO11, J27).</summary>
    public List<string> Corrections { get; } = new();

    // ---------------- Игровая сторона шарда ----------------

    /// <summary>Создатель кампании: участник и стартовые деньги банка в квоту своего шарда.</summary>
    public bool Genesis(long initialMoney)
    {
        if (!IsShardHost || State.Members.Count > 0 || State.Quotas.Count > 0)
        {
            log($"genesis skipped: journal not empty (members={State.Members.Count}, parties={State.Quotas.Count})");
            return false;
        }
        Emit(LedgerOpKind.Member, MyShard, 0, 0, 0, "", null, gameSourced: false);
        // gameSourced: стартовые деньги уже в Bank шарда — игре сдвигать нечего.
        Emit(LedgerOpKind.Spend, MyShard, 0, 0, initialMoney, "genesis", null, gameSourced: true);
        return true;
    }

    /// <summary>Трата в пределах квоты (KO4): больше квоты — отказ. В игре предел держит сам ванильный банк (банк = квота).</summary>
    public bool TrySpend(long price, string reason, uint round, IReadOnlyList<ManifestLine>? manifest = null)
    {
        if (!IsShardHost || price <= 0) { return false; }
        if (!CaughtUp || price > MyQuota)
        {
            log($"spend {price} refused: {(CaughtUp ? $"quota of shard {MyShard} is {MyQuota}" : "not caught up yet")}");
            Tm.Warn("ledger", "spend.refused", ("price", price), ("quota", MyQuota), ("caught_up", CaughtUp), ("reason", reason));
            return false;
        }
        Emit(LedgerOpKind.Spend, MyShard, 0, round, -price, reason, manifest, gameSourced: true);
        return true;
    }

    /// <summary>Трата уже случилась в игре (ванильный банк её пропустил) — записать сразу (KO23).</summary>
    public void RecordSpend(long price, string reason, uint round, IReadOnlyList<ManifestLine>? manifest = null)
    {
        if (!IsShardHost || price <= 0) { return; }
        if (price > MyQuota)
        {
            log($"spend {price} over quota {MyQuota} of shard {MyShard}: paid from income not yet published (KO23)");
            Tm.Warn("ledger", "spend.over_quota", ("price", price), ("quota", MyQuota), ("reason", reason));
        }
        Emit(LedgerOpKind.Spend, MyShard, 0, round, -price, reason, manifest, gameSourced: true);
    }

    /// <summary>Граница раунда (сейв): доход раунда в общий банк (KO23); 0 — тоже пишется: это отметка «раунд сохранён».</summary>
    /// <remarks>Номер операции — из (шард, раунд) (J70): повтор после подъёма из сейва — дубль, не второй доход.</remarks>
    public void RecordIncome(long amount, uint round)
    {
        if (!IsShardHost) { return; }
        WhenCaughtUp(() =>
        {
            // Доход может быть < 0: личная доля смешанной оплаты потерянного раунда, доплаченная банком (ShardBank.OweIncome, Q49).
            var op = Ledger.CreateIncome(MyShard, round, amount, "round income");
            if (op is null)
            {
                // Доход раунда с этим номером в журнале уже есть: после подъёма из сейва — тот же, отброшен; после загрузки
                // резервной копии сейва — брошенной ветки (Q97). Ванильный Bank уже несёт его — снять, Bank = квота (KO26).
                log($"income of round {round} of shard {MyShard} is already in the journal: {amount} not counted again (J70)");
                Tm.Info("ledger", "income.duplicate", ("round", round), ("amount", amount));
                if (amount != 0) { QuotaChanged?.Invoke(-amount, $"income of round {round} already in the journal"); }
                return;
            }
            Save();
            int n = node.Broadcast(op.WireType, op.Encode());
            log($"op -> {n} peers: {op}");
            Tm.Info("ledger", "op.sent", [.. OpFields(op), ("peers", n)]);
        });
    }

    /// <summary>Репутация изменилась в игре — сразу всем (SH32, KO3).</summary>
    public void RecordRep(string faction, long deltaMilli)
    {
        if (!IsShardHost || deltaMilli == 0) { return; }
        Emit(LedgerOpKind.Rep, MyShard, 0, 0, deltaMilli, faction, null, gameSourced: true);
    }

    /// <summary>Перевод квоты — отдельная операция (KO4). Отдавать можно только своё: квоту своего шарда, пул — сверщик.</summary>
    public bool TryGrant(ushort from, ushort to, long amount)
    {
        if (amount <= 0 || from == to) { return false; }
        bool mine = from == LedgerState.Pool ? IsReconciler : IsShardHost && from == MyShard;
        if (!mine || !CaughtUp || State.Quota(from) < amount)
        {
            log($"grant {amount} {LedgerOp.Party(from)} -> {LedgerOp.Party(to)} refused: {(!mine ? "not the holder" : !CaughtUp ? "not caught up" : $"holder has {State.Quota(from)}")}");
            Tm.Warn("ledger", "grant.refused", ("from", from), ("to", to), ("amount", amount), ("reason", !mine ? "not the holder" : !CaughtUp ? "not caught up" : "short"));
            return false;
        }
        Emit(LedgerOpKind.Grant, from, to, 0, amount, "", null, gameSourced: false);
        return true;
    }

    /// <summary>
    /// Строка с терминала дальней связи этого шарда — всем шардам (SV2, SV9). До догона ждёт (KO15), спящим шардам
    /// достанется догоном (SV7). Пустой текст не шлётся; длинный режется до ванильных 200 символов.
    /// </summary>
    public bool SendText(int channel, string name, string text)
    {
        text = TerminalText.ClampText(text);
        if (!IsShardHost || text.Length == 0) { return false; }
        Emit(LedgerOpKind.Text, MyShard, TerminalText.ClampChannel(channel), CurrentRound, 0, TerminalText.Pack(name, text), null, gameSourced: true);
        return true;
    }

    /// <summary>Шард уходит в холод: его квота — в общий пул (KO14).</summary>
    public void Leave()
    {
        if (IsShardHost && MyQuota > 0)
        {
            log($"shard {MyShard} goes cold: quota {MyQuota} back to the pool");
            Tm.Info("ledger", "cold", ("quota", MyQuota));
            Emit(LedgerOpKind.Grant, MyShard, LedgerState.Pool, 0, MyQuota, "", null, gameSourced: false);
        }
    }

    /// <summary>
    /// Круглая операция мира (KO44, J68): черновик от сервера — игровое, карта, награды шага; основа и история шагов —
    /// из журнала (что уже в карте шарда), поэтому серверу их хранить не нужно.
    /// </summary>
    public void EmitWorldRound(uint round, uint wAfter, WorldBlob draft, uint loop = 0) => WhenCaughtUp(() =>
    {
        var (basis, lineage) = State.World.Current(MyShard);
        var blob = draft with { Basis = basis, Lineage = WorldState.Extend(lineage, MyShard, round) };
        Emit(LedgerOpKind.WorldDelta, MyShard, WorldBlob.RoundOp, round, wAfter, LoopText(loop), null, gameSourced: false, blob.Encode());
    });

    /// <summary>Петля операции мира (J86): пусто — 0, как у операций до J86.</summary>
    private static string LoopText(uint loop) => loop == 0 ? "" : loop.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Отметка «шард загрузил слитый мир <paramref name="merged"/>»: что теперь в его карте, его история шагов и компенсация
    /// наград шага брошенной ветки (J66, Q77) — квоту и репутацию сдвигает само состояние журнала, игре — дельтами.
    /// </summary>
    public void EmitWorldApplied(uint round, WorldMerged merged, uint loop = 0) => WhenCaughtUp(() =>
    {
        var comp = State.World.CompensationFor(MyShard, round, merged);
        var blob = new WorldBlob(0, merged.Included, merged.Lineage, comp.Money, comp.Rep, [], []);
        if (comp.Money != 0 || comp.Rep.Count > 0)
        {
            log($"world: branch of shard {MyShard} dropped — step rewards back: money {comp.Money}, rep {string.Join(" ", comp.Rep.Select(r => $"{r.Faction}{r.Milli / 1000.0:+0.###;-0.###}"))}");
        }
        Emit(LedgerOpKind.WorldDelta, MyShard, WorldBlob.AppliedOp, round, merged.W, LoopText(loop), null, gameSourced: false, blob.Encode());
    });

    /// <summary>Выполнить, когда журнал догнан (KO15); уже догнан — сразу.</summary>
    public void WhenCaughtUp(Action action)
    {
        if (CaughtUp) { action(); }
        else { waiting.Add(action); }
    }

    /// <summary>Новая кампания на этом шарде: журнал пуст после догона — создать (стартовые деньги в квоту), иначе войти.</summary>
    public void OnNewCampaign(long initialMoney) => WhenCaughtUp(() =>
    {
        if (State.Members.Count == 0 && State.Quotas.Count == 0) { Genesis(initialMoney); }
        else { log($"new campaign on shard {MyShard}: journal already has {State.Members.Count} members, joining it (bank = quota)"); }
    });

    /// <summary>
    /// Кампания загружена из сейва: сохранённый раунд шарда; что куплено после него — «потерянный раунд».
    /// <paramref name="unpublishedIncome"/>: доход того сейва, если до падения он не дошёл в журнал (окно между сейвом и рассылкой).
    /// </summary>
    public void OnCampaignLoaded(uint savedRound, long unpublishedIncome = 0)
    {
        loaded = true;
        savedRoundAtLoad = savedRound;
        loadMark = Ledger.Delivered[Self];
        redelivered.Clear();
        WhenCaughtUp(() =>
        {
            if (IsShardHost && savedRound > State.SavedRound(MyShard))
            {
                log($"save of round {savedRound} is not in the journal (crash right after the save): publishing its income {unpublishedIncome}");
                RecordIncome(unpublishedIncome, savedRound);
            }
        });
    }

    /// <summary>
    /// Покупки своего шарда из раундов, которые не дожили до сейва (KO23, EN100): деньги по журналу списаны, а вещей в
    /// сейве нет — ваниль выдаст их в следующем раунде как недоставленные PurchasedItems. Каждую — один раз за загрузку.
    /// </summary>
    public List<LedgerOp> TakeLostPurchases()
    {
        if (!loaded || !IsShardHost) { return []; }
        var lost = Ledger.Tail
            .Where(op => op is { Kind: LedgerOpKind.Spend, Amount: < 0, Manifest.Count: > 0 } && op.Shard == MyShard && op.Round > savedRoundAtLoad)
            .Where(op => !(op.Author == Self && op.Counter > loadMark && op.Counter >= Ledger.Epoch))
            .Where(op => redelivered.Add(op.Id))
            .ToList();
        foreach (var op in lost)
        {
            log($"lost round {op.Round}: purchase {op.Id} paid by the journal, items back as undelivered ({op.Manifest.Count} lines)");
            Tm.Info("ledger", "lost_round.purchase", ("round", op.Round), ("op", op.Id), ("amount", op.Amount), ("lines", op.Manifest.Count));
        }
        return lost;
    }

    // ---------------- Сеть ----------------

    public void Tick(TimeSpan now)
    {
        if (startedAt is null)
        {
            startedAt = now;
            nextSync = now + options.SyncInterval;
            nextLeveling = now;
            nextReconcile = now + options.ReconcileInterval;
        }

        if (!CaughtUp && now - startedAt >= options.StartupSyncWait && (outstanding.Count == 0 || now - startedAt >= options.StartupSyncWait * 3))
        {
            CaughtUp = true;
            log($"ledger caught up: delivered={Ledger.Delivered} {(outstanding.Count > 0 ? $"(no answer from {outstanding.Count} peers)" : "")}");
            Tm.Info("ledger", "caughtup", ("ops", Ledger.Delivered.Counters.Values.Aggregate(0UL, (a, b) => a + b)), ("wait_s", (now - startedAt.Value).TotalSeconds),
                ("unanswered", outstanding.Count), ("vector", Ledger.Delivered.ToString()));
            outstanding.Clear();
            if (!State.Members.ContainsKey(Self) && (State.Members.Count > 0 || !IsShardHost))
            {
                Emit(LedgerOpKind.Member, MyShard, 0, 0, 0, "", null, gameSourced: false);
            }
            foreach (var a in waiting) { a(); }
            waiting.Clear();
        }

        if (now >= nextSync)
        {
            nextSync = now + options.SyncInterval;
            foreach (var p in ReadyPeers()) { RequestSync(p.Id); }
        }

        TryFold();

        if (CaughtUp && now >= nextLeveling)
        {
            nextLeveling = now + options.LevelingInterval;
            Level();
        }

        if (CaughtUp && now >= nextReconcile)
        {
            nextReconcile = now + options.ReconcileInterval;
            if (IsReconciler) { StartReconcile(); }
        }

        if (dirty) { Save(); }

        // Выбор сверщика (KO11, J27) — событие при каждой смене.
        ulong? reconciler = Reconciler();
        if (reconciler != lastReconciler)
        {
            Tm.Info("ledger", "reconciler", ("who", reconciler), ("self", reconciler == Self), ("before", lastReconciler));
            lastReconciler = reconciler;
        }
    }

    /// <summary>Отставание по пирам: theirs=false — сколько наших операций хвоста пир ещё не видел; true — сколько его мы.</summary>
    private List<(string, double)> LagByPeer(bool theirs)
    {
        var rows = new List<(string, double)>();
        foreach (var (id, v) in known)
        {
            string label = node.Peers.TryGetValue(id, out var p) ? p.Label : "p" + id;
            double lag = theirs
                ? v.Counters.Sum(kv => (double)(kv.Value > Ledger.Delivered[kv.Key] ? kv.Value - Ledger.Delivered[kv.Key] : 0))
                : Ledger.Tail.Count(op => op.Counter > v[op.Author]);
            rows.Add((label, lag));
        }
        return rows;
    }

    private IEnumerable<PeerInfo> ReadyPeers() => node.Peers.Values.Where(p => p.Status == PeerStatus.Ready);

    private void RequestSync(ulong peer)
    {
        if (!CaughtUp) { outstanding.Add(peer); }
        var w = new WireWriter();
        Ledger.Delivered.Write(w);
        node.Send(peer, MsgType.SyncRequest, w.ToArray());
    }

    private void OnMessage(PeerInfo peer, Envelope env, TimeSpan now)
    {
        switch (env.Type)
        {
            case MsgType.SyncRequest:
            {
                var r = new WireReader(env.Payload);
                var theirs = VectorClock.Read(r);
                r.ExpectEnd();
                Know(peer.Id, theirs);
                node.Send(peer.Id, MsgType.SyncBatch, Ledger.MissingFor(theirs).Encode());
                break;
            }
            case MsgType.SyncBatch:
            {
                var batch = SyncBatchBody.Decode(env.Payload);
                outstanding.Remove(peer.Id);
                int n = Mutate(() => Ledger.ReceiveBatch(batch), $"sync from {peer.Id}");
                if (n > 0 || batch.Checkpoint is not null)
                {
                    log($"sync <- {peer.Id}: {batch.Ops.Count} ops{(batch.Checkpoint is null ? "" : " + checkpoint")}, applied {n}, delivered={Ledger.Delivered}");
                    Tm.Info("ledger", "sync.recv", ("from", peer.Label), ("ops", batch.Ops.Count), ("applied", n), ("checkpoint", batch.Checkpoint is not null), ("vector", Ledger.Delivered.ToString()));
                }
                else { Tm.Dbg("ledger", "sync.recv", ("from", peer.Label), ("ops", batch.Ops.Count), ("applied", 0)); }
                break;
            }
            case MsgType.Spend:
            case MsgType.QuotaGrant:
            case MsgType.RepDelta:
            case MsgType.TerminalText:
            case MsgType.WorldStep:
            {
                var op = LedgerOp.Decode(env.Payload);
                // Доход раунда (J70) — автор «шард S»: живым его шлёт только хост этого шарда. Бывает < 0 (Q49).
                bool ownIncome = Ledger.IsIncomeAuthor(op.Author) && op is { Kind: LedgerOpKind.Spend }
                    && op.Author == Ledger.IncomeAuthor(op.Shard) && op.Counter == op.Round
                    && peer.Hello is { Role: NodeRole.ShardHost } h && h.ShardId == op.Shard;
                if ((op.Author != peer.Id && !ownIncome) || op.WireType != env.Type)
                {
                    log($"drop {env.Type} from {peer.Id}: op {op.Id} {op.Kind} is not its own live op");
                    Tm.Error("ledger", "op.foreign", ("from", peer.Label), ("op", op.Id), ("kind", op.Kind));
                    break;
                }
                var known = op.Deps.Copy();
                known.Set(op.Author, op.Counter);
                Know(peer.Id, known);
                Mutate(() => Validate(op, Ledger.Receive(op)), op.ToString());
                break;
            }
            case MsgType.Reconcile:
                OnReconcile(peer, ReconcileBody.Decode(env.Payload));
                break;
        }
    }

    private int Validate(LedgerOp op, ApplyResult res)
    {
        if (res != ApplyResult.Applied) { return 0; }
        log($"op <- {op}");
        Tm.Info("ledger", "op.recv", OpFields(op));
        if (op.Kind == LedgerOpKind.Grant && op.Shard != LedgerState.Pool && State.Members.TryGetValue(op.Author, out var m) && m.Shard != op.Shard)
        {
            log($"suspicious: {op.Author} (member of shard {m.Shard}) moved quota of shard {op.Shard}");
            Tm.Warn("ledger", "suspicious", ("author", op.Author), ("member_of", m.Shard), ("shard", op.Shard), ("op", op.Id));
        }
        foreach (ushort party in new[] { op.Shard, op.To }.Distinct())
        {
            if (State.Quota(party) < 0)
            {
                log($"overdraft: {LedgerOp.Party(party)} quota {State.Quota(party)} after {op.Id}");
                Tm.Warn("ledger", "overdraft", ("party", party), ("quota", State.Quota(party)), ("op", op.Id));
            }
        }
        return 1;
    }

    private void Know(ulong peer, VectorClock v)
    {
        if (!known.TryGetValue(peer, out var k)) { known[peer] = v.Copy(); }
        else { k.Merge(v); }
    }

    // ---------------- Свои операции ----------------

    private void Emit(LedgerOpKind kind, ushort shard, ushort to, uint round, long amount, string text, IReadOnlyList<ManifestLine>? manifest, bool gameSourced, byte[]? blob = null)
    {
        if (!CaughtUp && kind != LedgerOpKind.Member && !(kind == LedgerOpKind.Spend && text == "genesis"))
        {
            // KO15: до догона — не писать; трата уже случилась в игре и попадёт в журнал сразу после догона.
            waiting.Add(() => Emit(kind, shard, to, round, amount, text, manifest, gameSourced, blob));
            return;
        }
        LedgerOp? op = null;
        if (gameSourced) { op = Ledger.Create(kind, shard, to, round, amount, text, manifest, blob); }
        else { Mutate(() => { op = Ledger.Create(kind, shard, to, round, amount, text, manifest, blob); return 1; }, "own " + kind); }
        Save();
        int n = node.Broadcast(op!.WireType, op.WireType == MsgType.SyncBatch ? new SyncBatchBody(null, null, [op]).Encode() : op.Encode());
        log($"op -> {n} peers: {op}");
        Tm.Info("ledger", "op.sent", [.. OpFields(op), ("peers", n)]);
    }

    /// <summary>Поля операции для лога событий: вид (spend: трата < 0, доход/genesis > 0; grant — перевод квоты), суммы, текст — длиной.</summary>
    private static (string, object?)[] OpFields(LedgerOp op) =>
    [
        ("kind", op.Kind), ("op", op.Id), ("shard", op.Shard), ("to", op.To), ("round", op.Round), ("amount", op.Amount),
        op.Kind == LedgerOpKind.Text ? ("chars", op.Text.Length) : ("reason", op.Text),
    ];

    /// <summary>Изменить журнал и сообщить игре дельты своей квоты и репутации, которых сама игра не делала.</summary>
    private int Mutate(Func<int> change, string why)
    {
        var before = State.Copy();
        int n = change();
        dirty = true;
        if (before.World.Signature() != State.World.Signature()) { WorldChanged?.Invoke(); }
        if (State.SavedRound(LedgerState.LoopKey) > before.SavedRound(LedgerState.LoopKey)) { LoopChanged?.Invoke(Loop); }
        if (IsShardHost)
        {
            long dq = State.Quota(MyShard) - before.Quota(MyShard);
            if (dq != 0)
            {
                Tm.Info("ledger", "quota.changed", ("delta", dq), ("quota", State.Quota(MyShard)), ("why", why));
                QuotaChanged?.Invoke(dq, why);
            }
            foreach (string f in State.Rep.Keys.Union(before.Rep.Keys).ToList())
            {
                long dr = State.RepValue(f) - before.RepValue(f);
                if (dr != 0) { RepChanged?.Invoke(f, dr, why); }
            }
        }
        return n;
    }

    private void Save()
    {
        dirty = false;
        // round = последний сохранённый раунд своего шарда: по нему после загрузки видно, какие покупки «потеряны».
        Persist?.Invoke(Ledger.ToXml(node.Config.Campaign, IsShardHost ? State.SavedRound(MyShard) : 0));
    }

    // ---------------- Квоты: выравнивание (KO25) ----------------

    /// <summary>Горячие шарды: свой (если игроки есть) и пиры-хосты с heartbeat «горячий».</summary>
    public SortedSet<ushort> HotShards()
    {
        var hot = new SortedSet<ushort>();
        if (IsShardHost && IsHot?.Invoke() == true) { hot.Add(MyShard); }
        foreach (var p in ReadyPeers())
        {
            if (p.Hello is { Role: NodeRole.ShardHost } h && p.LastHeartbeat is { State: ShardState.Hot }) { hot.Add(h.ShardId); }
        }
        return hot;
    }

    /// <summary>
    /// Справедливая доля = весь банк / число горячих шардов. Сверщик раздаёт пул горячим поровну. Не горячий отдаёт всю
    /// квоту горячим поровну. Горячий отдаёт излишек сверх доли, если он не меньше четверти доли, тем горячим, у кого меньше
    /// ¾ доли (зазор против переводов туда-обратно по мелочи). Отдаёт только своё —
    /// перерасхода не бывает (эскроу, KO4); одновременные раздачи лишь чуть смещают доли, следующий шаг выровняет.
    /// </summary>
    private void Level()
    {
        var hot = HotShards();
        if (hot.Count == 0) { return; }
        long total = State.Total;
        long fair = total / hot.Count;

        long pool = State.Quota(LedgerState.Pool);
        if (pool > 0 && IsReconciler)
        {
            long share = pool / hot.Count, rest = pool - share * hot.Count;
            foreach (ushort s in hot)
            {
                long give = share + (s == hot.Min ? rest : 0);
                if (give > 0) { Emit(LedgerOpKind.Grant, LedgerState.Pool, s, 0, give, "", null, gameSourced: false); }
            }
            return;
        }

        if (!IsShardHost || MyQuota <= 0) { return; }
        if (!hot.Contains(MyShard))
        {
            // Не горячий отдаёт горячим ВСЮ квоту, без порога «нуждающихся» (J86): иначе остаток не горячего держится за ним,
            // пока горячие не ниже ¾ доли, — до четверти банка. Так застревал пул, который сверщик раздал закрытому слиянием
            // шарду после его Leave, пока его heartbeat ещё был «горячий» (самотест --split).
            var takers = hot.ToList();
            long left = MyQuota, each = MyQuota / takers.Count;
            for (int i = 0; i < takers.Count; i++)
            {
                long give = i == takers.Count - 1 ? left : each;
                left -= give;
                if (give > 0) { Emit(LedgerOpKind.Grant, MyShard, takers[i], 0, give, "", null, gameSourced: false); }
            }
            return;
        }
        long excess = MyQuota - fair;
        var needy = hot.Where(s => s != MyShard && State.Quota(s) < fair * 3 / 4).ToDictionary(s => s, s => fair - State.Quota(s));
        if (excess < fair / 4 || excess <= 0 || needy.Count == 0) { return; }
        long deficit = needy.Values.Sum();
        foreach (var (s, d) in needy)
        {
            long give = Math.Min(d, excess * d / deficit);
            if (give > 0) { Emit(LedgerOpKind.Grant, MyShard, s, 0, give, "", null, gameSourced: false); }
        }
    }

    // ---------------- Свёртка (J24 п.5) ----------------

    /// <summary>Стабильный вектор: минимум доставленного у себя и у всех участников, кроме отставших дольше порога.</summary>
    public VectorClock StableVector()
    {
        var clocks = new List<VectorClock> { Ledger.Delivered };
        foreach (ulong m in State.Members.Keys.Where(m => m != Self))
        {
            var v = known.TryGetValue(m, out var k) ? k : new VectorClock();
            int unseen = Ledger.Tail.Count(op => op.Counter > v[op.Author]);
            if (unseen > options.FoldLagOps) { continue; }
            clocks.Add(v);
        }
        return VectorClock.Min(clocks);
    }

    public int TryFold(bool force = false)
    {
        if (!force && Ledger.Tail.Count < options.FoldMinTail) { return 0; }
        int n = Ledger.Fold(StableVector());
        if (n > 0)
        {
            dirty = true;
            log($"fold: {n} ops into checkpoint {Ledger.CheckpointClock}, tail {Ledger.Tail.Count}");
            Tm.Info("ledger", "fold", ("ops", n), ("tail", Ledger.Tail.Count), ("checkpoint", Ledger.CheckpointClock.ToString()));
        }
        return n;
    }

    // ---------------- Сверка KO11 ----------------

    /// <summary>Сверщик: изначальный хост (первый вошедший), нет его в сети — раньше всех вошедший онлайн (KO11, J27).</summary>
    public ulong? Reconciler()
    {
        var online = ReadyPeers().Select(p => p.Id).Append(Self).ToHashSet();
        foreach (ulong m in State.JoinOrder)
        {
            if (online.Contains(m)) { return m; }
        }
        return null;
    }

    public bool IsReconciler => Reconciler() == Self;

    /// <summary>Сверка: только догнав всех онлайн (KO17) — иначе сначала догнать и отложить.</summary>
    public bool StartReconcile()
    {
        var behind = ReadyPeers().Where(p => known.TryGetValue(p.Id, out var v) && !Ledger.Delivered.Covers(v)).ToList();
        if (behind.Count > 0)
        {
            log($"reconcile postponed: behind {string.Join(",", behind.Select(p => p.Id))} (KO17)");
            Tm.Info("reconcile", "postponed", ("behind", string.Join(",", behind.Select(p => p.Label))));
            foreach (var p in behind) { RequestSync(p.Id); }
            return false;
        }
        var body = new ReconcileBody(ReconcileKind.Probe, Ledger.Delivered.Copy(), State.Hash(), State.Copy(), "");
        int n = node.Broadcast(MsgType.Reconcile, body.Encode());
        log($"reconcile probe -> {n} peers: delivered={Ledger.Delivered} hash={body.Hash:x16}");
        Tm.Info("reconcile", "probe", ("peers", n), ("hash", body.Hash.ToString("x16")), ("vector", Ledger.Delivered.ToString()));
        return true;
    }

    private void OnReconcile(PeerInfo peer, ReconcileBody body)
    {
        Know(peer.Id, body.Clock);
        switch (body.Kind)
        {
            case ReconcileKind.Probe:
                if (Reconciler() != peer.Id)
                {
                    log($"reconcile probe from {peer.Id} ignored: reconciler here is {Reconciler()?.ToString() ?? "none"}");
                    Tm.Warn("reconcile", "probe.ignored", ("from", peer.Label), ("reconciler", Reconciler()));
                    return;
                }
                switch (Ledger.Delivered.Compare(body.Clock))
                {
                    case ClockOrder.Equal:
                        if (State.Hash() == body.Hash || body.State is null)
                        {
                            Tm.Dbg("reconcile", "match", ("from", peer.Label), ("hash", body.Hash.ToString("x16")));
                            return;
                        }
                        var diff = new List<string>();
                        ulong hashBefore = State.Hash();
                        long totalBefore = State.Total;
                        Mutate(() => { diff = Ledger.CorrectTo(body.State); return diff.Count; }, $"reconcile by {peer.Id}");
                        string text = string.Join("; ", diff);
                        Corrections.Add($"corrected by {peer.Id}: {text}");
                        log($"reconcile: state differed from reconciler {peer.Id}, corrected quietly: {text}");
                        // Расхождение до/после (KO11, J27): хэш и банк до правки, после — и что разошлось.
                        Tm.Warn("reconcile", "corrected", ("by", peer.Label), ("hash_before", hashBefore.ToString("x16")), ("hash_after", State.Hash().ToString("x16")),
                            ("reconciler_hash", body.Hash.ToString("x16")), ("total_before", totalBefore), ("total_after", State.Total), ("diffs", diff.Count), ("diff", text));
                        node.Send(peer.Id, MsgType.Reconcile, new ReconcileBody(ReconcileKind.Fixed, Ledger.Delivered.Copy(), State.Hash(), null, text).Encode());
                        break;
                    case ClockOrder.Before:
                        RequestSync(peer.Id);
                        break;
                    default:
                        node.Send(peer.Id, MsgType.Reconcile, new ReconcileBody(ReconcileKind.Ahead, Ledger.Delivered.Copy(), State.Hash(), null, "").Encode());
                        RequestSync(peer.Id);
                        break;
                }
                break;
            case ReconcileKind.Ahead:
                log($"reconcile: peer {peer.Id} is ahead, catching up first (KO17)");
                Tm.Info("reconcile", "peer_ahead", ("peer", peer.Label));
                RequestSync(peer.Id);
                break;
            case ReconcileKind.Fixed:
                Corrections.Add($"peer {peer.Id} corrected: {body.Text}");
                log($"reconcile: peer {peer.Id} differed and was corrected: {body.Text}");
                Tm.Warn("reconcile", "peer_corrected", ("peer", peer.Label), ("hash_after", body.Hash.ToString("x16")), ("diff", body.Text));

                break;
        }
    }
}
