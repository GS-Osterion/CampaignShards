// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Q29 (J76, CLAUDE.md PE23–PE26): падение процесса шарда посреди переноса. Перезапуск = новый TransferManager и мир из
// ванильного сейва шарда (FakeShard.Save), журнал переносов — тот же ITransferStore. Проверяется: после перезапуска любой
// стороны перенос доходит до одного исхода, персонаж ровно в одном шарде — не дюп и не потеря.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

/// <summary>Журнал в памяти — как файл: переживает «процесс», хранит копию (сериализация туда-обратно).</summary>
public sealed class MemoryTransferStore : ITransferStore
{
    public XElement? Saved;
    public int Saves;
    public IReadOnlyList<TransferRecord> Load() => Saved is null ? [] : TransferJournal.FromXml(new XElement(Saved));
    public void Save(IEnumerable<TransferRecord> records) { Saved = TransferJournal.ToXml(records); Saves++; }
}

public sealed class TransferRestartTests(ITestOutputHelper output)
{
    private const string Player = "STEAM_1:1:508792388";
    private static readonly XElement Sample = TransferTests.Sample;
    private const ulong Campaign = 0x6b0c8f6e2f4a4a51;

    private sealed class Node
    {
        public required ushort Id;
        public required MemoryTransferStore Store;
        public FakeShard Game = new();
        public TransferManager? Manager; // null — процесс мёртв
    }

    private readonly Dictionary<ushort, Node> nodes = new();
    private readonly Queue<(ushort From, ushort To, MsgType Type, byte[] Payload)> wire = new();
    private TimeSpan now = TimeSpan.Zero;
    public Func<MsgType, bool>? DropIf;

    private sealed class Link(TransferRestartTests net, ushort from) : ITransferLink
    {
        public void Send(ushort toShard, MsgType type, byte[] payload)
        {
            foreach (var to in net.nodes.Keys.Where(k => k != from && (toShard == 0 || k == toShard)))
            {
                net.wire.Enqueue((from, to, type, payload));
            }
        }
    }

    private Node Shard(ushort id)
    {
        var n = new Node { Id = id, Store = new MemoryTransferStore() };
        nodes[id] = n;
        Boot(n, []);
        return n;
    }

    /// <summary>Падение процесса: мир и память пропали; на диске — журнал и ванильный сейв (последний сейв).</summary>
    private void Kill(Node n)
    {
        output.WriteLine($"--- shard {n.Id} process killed");
        n.Manager = null;
    }

    private void Restart(Node n, Dictionary<string, XElement> save)
    {
        output.WriteLine($"--- shard {n.Id} restarted from its save ({save.Count} characters)");
        Boot(n, save);
    }

    /// <summary>Процесс поднимается: мир — из ванильного сейва, журнал — с «диска» (тот же Store).</summary>
    private void Boot(Node n, Dictionary<string, XElement> save)
    {
        n.Game = new FakeShard();
        foreach (var (k, v) in save) { n.Game.Save[k] = v; n.Game.Live[k] = new XElement(v); }
        void Log(string m) => output.WriteLine(FormattableString.Invariant($"[t={now.TotalSeconds,5:0.0}s] [shard {n.Id}] {m}"));
        var m = new TransferManager(n.Id, n.Game, new Link(this, n.Id), Log, store: n.Store) { Campaign = () => Campaign };
        n.Manager = m;
        n.Game.Applied = t => m.MarkApplied(t);
    }

    /// <summary>
    /// Ванильный сейв шарда, как в игре: хук сейва (OnCampaignSaving) -> файл с живыми персонажами -> следующий такт
    /// (OnCampaignSaved: осевшее и решения J90 по ушедшим перед сейвом).
    /// </summary>
    private Dictionary<string, XElement> SaveOf(Node n)
    {
        n.Manager!.OnCampaignSaving(now);
        var save = n.Game.Live.ToDictionary(kv => kv.Key, kv => new XElement(kv.Value));
        n.Manager.OnCampaignSaved(now);
        return save;
    }

    private void Run(double seconds, bool check = true)
    {
        TimeSpan end = now + TimeSpan.FromSeconds(seconds);
        while (now < end)
        {
            foreach (var n in nodes.Values) { n.Manager?.Tick(now); }
            while (wire.TryDequeue(out var f))
            {
                if (DropIf?.Invoke(f.Type) == true || nodes[f.To].Manager is not { } m) { continue; } // мёртвому кадры не доходят
                m.OnMessage(f.From, f.From, f.Type, f.Payload, now);
            }
            if (check) { AssertOnePlace(); }
            now += TimeSpan.FromSeconds(0.5);
        }
    }

    /// <summary>
    /// Не дюп: живой не больше чем в одном шарде. Не потеря: живой где-то, на складе цели или (J90) в пакете ушедшего у
    /// источника, пока решения нет — всё это в журнале на диске.
    /// </summary>
    private void AssertOnePlace()
    {
        int live = nodes.Values.Count(n => n.Manager is not null && n.Game.Live.ContainsKey(Player));
        bool inTransit = nodes.Values.Any(n => n.Manager?.Transfers.Values.Any(t => t.Account == Player
            && ((t.Role == TransferRole.Target && t.State == TransferState.Staged) || (t.Role == TransferRole.Source && t.Withdrawn && t.State == TransferState.Prepared))) == true);
        Assert.True(live <= 1, $"duplicate: character alive in {live} shards at t={now}");
        Assert.True(live == 1 || inTransit, $"lost: character nowhere at t={now}");
    }

    private ushort WhereAlive() => nodes.Values.Single(n => n.Game.Live.ContainsKey(Player)).Id;

    private (Node a, Node b) Two(bool inSourceSave = true)
    {
        var a = Shard(1);
        var b = Shard(2);
        a.Game.Live[Player] = new XElement(Sample);
        if (inSourceSave) { a.Game.Save[Player] = new XElement(Sample); }
        return (a, b);
    }

    [Fact]
    public void SourceDiesBeforeDecision_RestartAborts_CharacterFromSave_TargetDrops()
    {
        var (a, b) = Two();
        var save = SaveOf(a); // персонаж в сейве источника (обычная кампания)
        DropIf = t => t == MsgType.TransferAccept; // решения не будет: Accept не доходит
        var start = a.Manager!.Begin(Player, 2, now);
        Run(1);
        Assert.Single(b.Manager!.Transfers.Values, t => t.State == TransferState.Staged);

        Kill(a);
        DropIf = null;
        Run(4, check: false); // цель на складе, спрашивает мёртвого
        Restart(a, save);
        Run(5);

        Assert.Equal(1, WhereAlive());
        Assert.True(TransferPackage.SameXml(Sample, a.Game.Live[Player]));
        Assert.Equal(TransferState.Aborted, a.Manager!.Transfers[start.Transfer!.Id].State);
        Assert.Equal(TransferState.Aborted, b.Manager!.Transfers[start.Transfer.Id].State);
        Assert.Equal(0, b.Game.Activations);
        Assert.Equal(1, a.Game.Recoveries);
    }

    [Fact]
    public void SourceRestarted_AcceptArrivesBeforeFirstTick_StillAborts()
    {
        // Поймано самотестом --crash: повтор Accept цели пришёл перезапущенному источнику раньше его первого такта.
        var (a, b) = Two();
        var save = SaveOf(a);
        DropIf = t => t == MsgType.TransferAccept;
        var start = a.Manager!.Begin(Player, 2, now);
        Run(1);
        Kill(a);
        DropIf = null;
        Restart(a, save);
        now += TimeSpan.FromSeconds(30);
        b.Manager!.Tick(now); // цель повторяет Accept
        Assert.Contains(wire, f => f.Type == MsgType.TransferAccept && f.To == 1);
        while (wire.TryDequeue(out var f)) { nodes[f.To].Manager?.OnMessage(f.From, f.From, f.Type, f.Payload, now); } // без такта источника
        Run(3);

        Assert.Equal(TransferState.Aborted, a.Manager!.Transfers[start.Transfer!.Id].State);
        Assert.Equal(1, WhereAlive());
        Assert.Equal(0, a.Game.Releases);
        Assert.Equal(0, b.Game.Activations);
    }

    [Fact]
    public void SourceDiesBeforeDecision_NotInSave_RestoredFromPackage()
    {
        var (a, b) = Two(inSourceSave: false); // персонажа нет в сейве (песочница самотеста, новый персонаж)
        var changed = new XElement(Sample);
        changed.Element("wallet")!.SetAttributeValue("balance", "777");
        a.Game.Live[Player] = changed;
        DropIf = t => t == MsgType.TransferAccept;
        a.Manager!.Begin(Player, 2, now);
        Run(1);

        Kill(a);
        Restart(a, []);
        DropIf = null;
        Run(5);

        Assert.Equal(1, WhereAlive());
        Assert.True(TransferPackage.SameXml(changed, a.Game.Live[Player])); // со снимком
        Assert.Empty(b.Game.Live);
    }

    [Fact]
    public void SourceDiesAfterCommitDecision_TargetGetsCommit_SaveCopyRemovedAtSource()
    {
        var (a, b) = Two();
        var save = SaveOf(a);
        DropIf = t => t == MsgType.TransferCommit; // источник решил и убрал у себя, цель решения не узнала
        var start = a.Manager!.Begin(Player, 2, now);
        Run(1);
        Assert.Equal(TransferState.Committed, start.Transfer!.State);

        Kill(a); // до сейва: сейв источника всё ещё с персонажем
        DropIf = null;
        Run(3, check: false);
        Restart(a, save);
        Run(5);

        Assert.Equal(2, WhereAlive());
        Assert.False(a.Game.Live.ContainsKey(Player)); // копию из сейва убрал Recover(не здесь)
        Assert.Equal(1, b.Game.Activations);
        Assert.True(TransferPackage.SameXml(Sample, b.Game.Live[Player]));
    }

    [Fact]
    public void TargetDiesWhileStaged_AfterCommit_ActivatesFromJournal()
    {
        var (a, b) = Two();
        var targetSave = SaveOf(b); // сейв цели без персонажа
        DropIf = t => t == MsgType.TransferCommit;
        var start = a.Manager!.Begin(Player, 2, now);
        Run(1);
        Assert.Equal(TransferState.Committed, start.Transfer!.State); // источник уже убрал

        Kill(b); // склад цели был только в памяти до J76 — здесь он в журнале
        DropIf = null;
        Run(3, check: false);
        Restart(b, targetSave);
        Run(5);

        Assert.Equal(2, WhereAlive());
        Assert.True(TransferPackage.SameXml(Sample, b.Game.Live[Player]));
        Assert.Equal(TransferState.Committed, b.Manager!.Transfers[start.Transfer.Id].State);
    }

    [Fact]
    public void TargetDiesAfterActivate_BeforeSave_RestoredFromJournal()
    {
        var (a, b) = Two();
        var targetSave = SaveOf(b);
        a.Manager!.Begin(Player, 2, now);
        Run(2);
        Assert.Equal(2, WhereAlive());

        Kill(b); // создан у цели, но сейв цели его ещё не видел
        Restart(b, targetSave);
        Run(2);

        Assert.Equal(2, WhereAlive());
        Assert.Equal(1, b.Game.Recoveries);
    }

    [Fact]
    public void SettledInSave_NoRecovery_PackageDropped()
    {
        var (a, b) = Two();
        a.Manager!.Begin(Player, 2, now);
        Run(2);
        var targetSave = SaveOf(b); // сейв цели уже с персонажем: запись осела
        var sourceSave = SaveOf(a);
        var rec = b.Manager!.Transfers.Values.Single();
        Assert.True(rec.Settled);
        Assert.Empty(rec.Package);

        Kill(a);
        Kill(b);
        Restart(a, sourceSave);
        Restart(b, targetSave);
        Run(3);

        Assert.Equal(2, WhereAlive());
        Assert.Equal(0, a.Game.Recoveries + b.Game.Recoveries);
    }

    [Fact]
    public void BothDie_BeforeDecision_OneOutcome()
    {
        var (a, b) = Two();
        var sourceSave = SaveOf(a);
        var targetSave = SaveOf(b);
        DropIf = t => t == MsgType.TransferAccept;
        var start = a.Manager!.Begin(Player, 2, now);
        Run(1);
        Kill(a);
        Kill(b);
        DropIf = null;
        Restart(b, targetSave); // цель поднялась первой и спрашивает
        Run(3, check: false);
        Restart(a, sourceSave);
        Run(5);

        Assert.Equal(1, WhereAlive());
        Assert.Equal(TransferState.Aborted, b.Manager!.Transfers[start.Transfer!.Id].State);
    }

    // ---- J90: перенос на сейве (PE28–PE29) ------------------------------------------------------------------------

    [Fact]
    public void AtSave_AcceptBeforeSave_CommitOnlyAfterTheSave()
    {
        var (a, b) = Two();
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.AtSave);
        Assert.False(a.Game.Live.ContainsKey(Player)); // ушёл из мира сразу, до сейва
        Run(3);
        Assert.Equal(TransferState.Prepared, start.Transfer!.State); // Accept был, а Commit ждёт сейва
        Assert.Equal(0, a.Game.Releases);
        Assert.Equal(0, b.Game.Activations);
        Assert.Single(b.Manager!.Transfers.Values, t => t.State == TransferState.Staged);

        var save = SaveOf(a);
        Assert.False(save.ContainsKey(Player)); // сейв уже без него
        Assert.True(start.Transfer.SavedOut);
        Assert.Equal(TransferState.Committed, start.Transfer.State); // решение — на такт после сейва
        Run(2);
        Assert.Equal(2, WhereAlive());
        Assert.True(TransferPackage.SameXml(Sample, b.Game.Live[Player]));
    }

    [Fact]
    public void AtSave_SourceDiesBeforeTheSave_NoTransfer_CharacterFromOldSave()
    {
        var (a, b) = Two();
        var save = SaveOf(a); // прошлый сейв — с персонажем
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.AtSave);
        Run(2); // цель приняла, Commit ждёт сейва
        Kill(a);
        Run(3, check: false);
        Restart(a, save);
        Run(5);

        Assert.Equal(1, WhereAlive());
        Assert.True(TransferPackage.SameXml(Sample, a.Game.Live[Player]));
        Assert.Equal(TransferState.Aborted, a.Manager!.Transfers[start.Transfer!.Id].State);
        Assert.Equal(TransferState.Aborted, b.Manager!.Transfers[start.Transfer.Id].State);
        Assert.Equal(0, b.Game.Activations);
    }

    [Fact]
    public void AtSave_SourceDiesAfterTheSave_BeforeDecision_RestoredFromPackage()
    {
        var (a, b) = Two();
        SaveOf(a);
        var changed = new XElement(Sample); // за раунд: деньги, раны
        changed.Element("wallet")!.SetAttributeValue("balance", "777");
        a.Game.Live[Player] = changed;
        DropIf = t => t == MsgType.TransferAccept; // решения не будет
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.AtSave);
        Run(1);
        var save = SaveOf(a); // сейв конца раунда — без персонажа
        Assert.False(save.ContainsKey(Player));
        Kill(a);
        DropIf = null;
        Restart(a, save);
        var back = a.Manager!.Transfers[start.Transfer!.Id];
        Assert.Equal((TransferMode.AtSave, true), (back.Mode, back.SavedOut)); // журнал помнит способ и сейв
        Run(5);

        Assert.Equal(1, WhereAlive());
        Assert.True(TransferPackage.SameXml(changed, a.Game.Live[Player])); // из пакета, с прожитым за раунд
        Assert.Equal(TransferState.Aborted, b.Manager!.Transfers[start.Transfer.Id].State);
        Assert.Empty(b.Game.Live);
    }

    [Fact]
    public void AtSave_SaveFailed_SourceReloadsOldSave_NoTransfer()
    {
        // Ваниль кончила раунд без сейва (живых нет) и загрузила старый сейв (MultiPlayerCampaign.cs:446): хук загрузки.
        var (a, b) = Two();
        var save = SaveOf(a);
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.AtSave);
        Run(2);
        foreach (var (k, v) in save) { a.Game.Live[k] = new XElement(v); }
        a.Manager.OnCampaignLoaded(now);
        Run(5);

        Assert.Equal(1, WhereAlive());
        Assert.True(TransferPackage.SameXml(Sample, a.Game.Live[Player]));
        Assert.Equal(TransferState.Aborted, start.Transfer!.State);
        Assert.Equal(TransferState.Aborted, b.Manager!.Transfers[start.Transfer.Id].State);
        Assert.Equal(0, b.Game.Activations);
    }

    [Fact]
    public void AtSave_TargetSilent_NoTimeoutBeforeSave_AfterSaveAbortsFromPackage_ReplacingVanillaNewCharacter()
    {
        var (a, b) = Two();
        DropIf = t => t == MsgType.TransferAccept;
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.AtSave);
        Run(30);
        Assert.Equal(TransferState.Prepared, start.Transfer!.State); // до сейва срок не идёт
        SaveOf(a);
        var fresh = XElement.Parse("<CharacterCampaignData name=\"new hire\" accountid=\"STEAM_1:1:508792388\" />");
        a.Game.Live[Player] = fresh; // ваниль на новом раунде дала новенького с вещами профессии
        Run(11);

        Assert.Equal(TransferState.Aborted, start.Transfer.State);
        Assert.True(start.Transfer.RestoreFromPackage);
        Assert.True(TransferPackage.SameXml(Sample, a.Game.Live[Player])); // заменён пакетом
    }

    [Fact]
    public void AtSave_TargetRefusesBeforeSave_AbortOnlyAfterTheSave()
    {
        var (a, b) = Two();
        b.Game.Refuse = "test refusal";
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.AtSave);
        Run(2);
        Assert.Equal(TransferState.Prepared, start.Transfer!.State);
        SaveOf(a);
        Assert.Equal(TransferState.Aborted, start.Transfer.State);
        Assert.Contains("test refusal", start.Transfer.Reason);
        Assert.Equal(1, WhereAlive());
        Assert.True(TransferPackage.SameXml(Sample, a.Game.Live[Player]));
    }

    [Fact]
    public void Withdraw_BetweenRounds_CommitsAtOnce_DieBeforeSave_SaveCopyRemoved()
    {
        var (a, b) = Two();
        var save = SaveOf(a); // сейв с персонажем; лобби
        var start = a.Manager!.Begin(Player, 2, now, TransferMode.Withdraw);
        Run(2);
        Assert.Equal(TransferState.Committed, start.Transfer!.State); // без ожидания сейва
        Assert.Equal(2, WhereAlive());
        Kill(a);
        Restart(a, save); // сейв вернул персонажа — его надо убрать
        Run(2);
        Assert.Equal(2, WhereAlive());
    }

    [Fact]
    public void Journal_RoundTrip_AndFileStore()
    {
        var (a, _) = Two();
        DropIf = t => t == MsgType.TransferAccept;
        var start = a.Manager!.Begin(Player, 2, now);
        var t = start.Transfer!;

        var back = TransferJournal.FromXml(TransferJournal.ToXml([t])).Single();
        Assert.Equal((t.Id, t.Account, t.Name, t.From, t.To, t.Role, t.State, t.Campaign), (back.Id, back.Account, back.Name, back.From, back.To, back.Role, back.State, back.Campaign));
        Assert.Equal(Campaign, back.Campaign);
        Assert.Equal(t.Package, back.Package);
        Assert.True(TransferPackage.SameXml(t.Data!, back.Data!));

        string dir = Path.Combine(Path.GetTempPath(), "cs_transfer_journal_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var logs = new List<string>();
            var store = new TransferFileStore(Path.Combine(dir, "campaignshards_transfers_s1.xml"), logs.Add);
            Assert.Empty(store.Load());
            store.Save([t]);
            Assert.Equal(t.Id, store.Load().Single().Id);
            Assert.False(File.Exists(store.Path + ".tmp"));

            File.WriteAllText(store.Path, "<campaignshardstransfers version=\"1\"><transfer origin=\"x\"");
            Assert.Empty(store.Load()); // битый — не валит, копия .bad для разбора
            Assert.True(File.Exists(store.Path + ".bad"));
            Assert.Contains(logs, l => l.Contains("unreadable"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WriteAhead_DecisionOnDiskBeforeRelease()
    {
        var (a, b) = Two();
        bool committedOnDiskAtRelease = false;
        var game = a.Game;
        var store = a.Store;
        // Release зовётся после записи решения: в журнале на диске в этот момент уже Committed.
        a.Manager = new TransferManager(1, new ProbeShard(game, () =>
            committedOnDiskAtRelease = TransferJournal.FromXml(store.Saved!).Single().State == TransferState.Committed), new Link(this, 1), output.WriteLine, store: store);
        a.Manager.Begin(Player, 2, now);
        Run(2);
        Assert.True(committedOnDiskAtRelease);
        Assert.Equal(2, WhereAlive());
        Assert.True(b.Store.Saves > 0);
    }

    private sealed class ProbeShard(FakeShard inner, Action onRelease) : IShardCharacters
    {
        public XElement? SnapshotAndFreeze(string account, out string name, out string reason) => inner.SnapshotAndFreeze(account, out name, out reason);
        public XElement? SnapshotAndWithdraw(string account, out string name, out string reason) => inner.SnapshotAndWithdraw(account, out name, out reason);
        public void Unfreeze(TransferRecord t) => inner.Unfreeze(t);
        public void Release(TransferRecord t) { onRelease(); inner.Release(t); }
        public string? CanReceive(string account) => inner.CanReceive(account);
        public void Stage(TransferRecord t) => inner.Stage(t);
        public void Activate(TransferRecord t) => inner.Activate(t);
        public void Drop(TransferRecord t) => inner.Drop(t);
        public void Recover(TransferRecord t, bool mustBeHere) => inner.Recover(t, mustBeHere);
    }
}
