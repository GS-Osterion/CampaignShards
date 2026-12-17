// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Хост шарда между журналом (LedgerService) и своей серверной частью (кадры EconomyFrame, ★A; CLAUDE.md KO29, J45):
// события игры -> операции журнала; чужие операции и сверка -> дельты Bank и репутации; журнал -> зеркало для сейва;
// строки терминала дальней связи: набранная -> операция Text, чужая -> серверу на экран (этап 5, J48);
// мир (этап 7, KO44, J68): черновик раунда -> операция WorldDelta, журнал -> слитый мир серверу, «применил» -> отметка.
// Без игры: живёт в клиенте-хосте (EconomyClient), а в самотесте сервера — в самом сервере (без Steam).
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public sealed class EconomyHost
{
    private readonly LedgerService ledger;
    private readonly Action<EconomyFrame> toServer;
    private readonly Action<string> log;
    private bool ready;
    // Слитые миры, отданные серверу, по отпечатку: отметка «применил» описывает тот, что сервер записал, а не новейший.
    private readonly Dictionary<string, WorldMerged> merges = new();
    private readonly Queue<string> mergeOrder = new();

    public EconomyHost(LedgerService ledger, Action<EconomyFrame> toServer, Action<string> log)
    {
        this.ledger = ledger;
        this.toServer = toServer;
        this.log = log;
        ledger.QuotaChanged += (delta, why) =>
        {
            if (ready) { toServer(new EconomyFrame(EconomyKind.QuotaDelta, delta, Text: why)); }
        };
        ledger.RepChanged += (faction, milli, why) =>
        {
            if (ready) { toServer(new EconomyFrame(EconomyKind.RepDelta, milli, Text: faction)); }
        };
        // Строки терминала идут и до Ready: связи не нужен общий банк (J48).
        ledger.TextReceived += op => toServer(TerminalIn(op));
        // Хранилища аванпоста игроков (J95): чужая операция — серверу; применять ли, решает он (StorageBook).
        ledger.StorageReceived += s => toServer(new EconomyFrame(EconomyKind.StorageIn, Xml: s.ToFrame()));
        // Заявки неповторяемых событий (Q38, J96): чужая — серверу, он внесёт её в ванильный LevelData.
        ledger.ClaimReceived += (level, claim, shard) => toServer(new EconomyFrame(EconomyKind.ClaimIn, level, shard, Text: claim));
        ledger.Persist = xml => toServer(new EconomyFrame(EconomyKind.Mirror, Round: ledger.CurrentRound, Xml: xml.ToString(SaveOptions.DisableFormatting)));
        ledger.WorldChanged += () =>
        {
            if (ready) { SendWorld(); }
        };
        // Финал (SH52, J86): петля выросла — серверу; после загрузки — тоже (холодный шард применит при подъёме).
        ledger.LoopChanged += loop =>
        {
            if (ready) { toServer(new EconomyFrame(EconomyKind.CampaignLoop, loop)); }
        };
    }

    /// <summary>Игра шарда и журнал сведены: Bank = квота, дельты идут в игру.</summary>
    public bool Ready => ready;

    /// <summary>Узел запущен — попросить у сервера Loaded (кампания могла загрузиться раньше).</summary>
    public void Start() => toServer(new EconomyFrame(EconomyKind.Hello));

    public void OnFrame(EconomyFrame f)
    {
        switch (f.Kind)
        {
            case EconomyKind.Loaded:
                OnLoaded(f);
                break;
            case EconomyKind.Spend:
                ledger.RecordSpend(f.Amount, "bank", f.Round, f.Manifest);
                break;
            case EconomyKind.Rep:
                ledger.RecordRep(f.Text, f.Amount);
                break;
            case EconomyKind.Saved:
                ledger.RecordIncome(f.Amount, f.Round);
                break;
            case EconomyKind.TerminalOut:
                var (name, text) = TerminalText.Unpack(f.Text);
                ledger.SendText((int)f.Amount, name, text);
                break;
            case EconomyKind.WorldRound:
                ledger.EmitWorldRound(f.Round, (uint)f.Amount, WorldBlob.Decode(Convert.FromBase64String(f.Xml)), LoopOf(f.Text));
                break;
            case EconomyKind.CampaignEnd:
                ledger.RecordCampaignEnd((uint)f.Amount);
                break;
            case EconomyKind.StorageOut:
                ledger.SendStorage(StorageOp.FromFrame(f.Xml));
                break;
            case EconomyKind.ClaimOut:
                ledger.SendClaim((ushort)f.Amount, f.Text);
                break;
            case EconomyKind.Leave:
                ledger.Leave();
                break;
            case EconomyKind.WorldApplied:
                if (merges.TryGetValue(f.Text, out var merged)) { ledger.EmitWorldApplied(f.Round, merged, (uint)Math.Max(0, f.Amount)); }
                else { log($"world: applied {f.Text} is unknown to the journal host — no mark"); }
                break;
        }
    }

    /// <summary>Слитый мир по журналу — серверу шарда; он решает, когда применить (в лобби, до раунда; EN173).</summary>
    public void SendWorld()
    {
        WorldMerged? m;
        try { m = ledger.State.World.Merge(); }
        catch (Exception e)
        {
            log($"world: merge failed: {e.Message}");
            Tm.Error("world", "merge.failed", ("error", e.Message));
            return;
        }
        if (m is null)
        {
            // Мира в журнале нет (новая кампания или финал сбросил его, J86): у сервера не должно остаться прежнего слитого.
            toServer(new EconomyFrame(EconomyKind.WorldState));
            return;
        }
        if (merges.TryAdd(m.Stamp, m))
        {
            mergeOrder.Enqueue(m.Stamp);
            while (mergeOrder.Count > 8) { merges.Remove(mergeOrder.Dequeue()); }
            if (m.Spared.Count > 0)
            {
                log($"world: merged {m.Stamp}: step of locations [{string.Join(" ", m.Spared.Select(x => $"{x.Location}<-s{x.Shard}"))}] from the shards standing there, not from the leader");
            }
        }
        bool need = ledger.State.World.NeedsApply(ledger.MyShard, m);
        Tm.Info("world", "merged", ("stamp", m.Stamp), ("leader", m.Leader), ("w", m.W), ("need_apply", need));
        uint mine = m.Included.TryGetValue(ledger.MyShard, out uint r) ? r : 0;
        toServer(new EconomyFrame(EconomyKind.WorldState, m.Leader, m.W, need, m.Stamp, m.Map.ToString(SaveOptions.DisableFormatting),
            [new ManifestLine(EconomyFrame.WorldIncluded, ledger.MyShard.ToString(System.Globalization.CultureInfo.InvariantCulture), unchecked((int)mine))]));
    }

    /// <summary>
    /// Кампания загружена: журнал из сейва — в узел; после догона Bank шарда := его квота по журналу, репутация — на
    /// сколько журнал ушёл с момента сейва, покупки потерянного раунда — обратно (KO23, EN100).
    /// </summary>
    private void OnLoaded(EconomyFrame f)
    {
        ready = false;
        var repAtSave = new Dictionary<string, long>();
        if (f.Xml.Length > 0)
        {
            var el = XElement.Parse(f.Xml);
            var atSave = new Ledger(0, 0);
            atSave.Merge(el);
            foreach (var faction in atSave.State.Rep.Keys) { repAtSave[faction] = atSave.State.RepValue(faction); }
            int n = ledger.Ledger.Merge(el);
            log($"journal: {n} entries from the save (round {f.Round})");
            Tm.Info("economy", "journal.loaded", ("ops", n), ("round", f.Round));
        }
        long bankAtLoad = f.Amount;
        if (f.IsNew) { ledger.OnNewCampaign(bankAtLoad); }
        else { ledger.OnCampaignLoaded(f.Round, long.TryParse(f.Text, out long income) ? income : 0); }
        ledger.WhenCaughtUp(() =>
        {
            long delta = ledger.MyQuota - bankAtLoad;
            if (delta != 0) { toServer(new EconomyFrame(EconomyKind.QuotaDelta, delta, Text: "load: bank = quota of the shard")); }
            foreach (var faction in ledger.State.Rep.Keys)
            {
                long d = ledger.State.RepValue(faction) - repAtSave.GetValueOrDefault(faction);
                if (d != 0) { toServer(new EconomyFrame(EconomyKind.RepDelta, d, Text: faction)); }
            }
            // Строки терминала: сервер мог упасть, не показав их или показав после сейва (Q56) — отдать последние; что
            // уже на экране по его сейву, он отсеет по номеру операции.
            var texts = ledger.RecentTexts();
            foreach (var op in texts) { toServer(TerminalIn(op)); }
            if (texts.Count > 0) { log($"terminal: {texts.Count} recent line(s) of other shards -> server (it skips what its save has shown)"); }
            var lost = ledger.TakeLostPurchases().SelectMany(op => op.Manifest).ToList();
            if (lost.Count > 0) { toServer(new EconomyFrame(EconomyKind.Redeliver, Manifest: lost)); }
            ready = true;
            SendWorld();
            if (ledger.Loop > 0) { toServer(new EconomyFrame(EconomyKind.CampaignLoop, ledger.Loop)); }
            log($"economy ready: shard {ledger.MyShard} quota {ledger.MyQuota}, common bank {ledger.State.Total}, round {ledger.CurrentRound}");
            Tm.Info("economy", "ready", ("quota", ledger.MyQuota), ("total", ledger.State.Total), ("round", ledger.CurrentRound));
        });
    }

    /// <summary>Петля сервера шарда в кадре WorldRound (J86): пусто — 0.</summary>
    private static uint LoopOf(string text) => uint.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint l) ? l : 0;

    /// <summary>Строка другого шарда серверу; Xml = номер операции — по нему сервер отсеивает показанное и уже ждущее (Q56).</summary>
    private static EconomyFrame TerminalIn(LedgerOp op) => new(EconomyKind.TerminalIn, op.To, op.Shard, Text: op.Text, Xml: op.Id.ToString());

    /// <summary>Строки shards_bank хоста — общая часть окна и F3 (ModPanel.Journal, J60).</summary>
    public IEnumerable<string> Status() => ModPanel.Journal(ledger, ready);
}
