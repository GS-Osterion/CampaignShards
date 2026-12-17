// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Общие хранилища аванпоста игроков без игры (CLAUDE.md SH62, ИЗМЕНЕНИЯ J95): StorageBook шардов с игрой-заглушкой
// (словарь «номер -> ключ контейнера, XML»), доставка операций в выбранном порядке; плюс путь через журнал (LedgerService).
// Сценарии: положил/взял у всех, гонка (первый взявший побеждает), повторы и обратный порядок, вход со снимком, один в
// локации, вход двоих разом, старые операции, станки не хранилища. Лог: `dotnet test --logger "console;verbosity=detailed"`.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class StorageTests(ITestOutputHelper output)
{
    private const int Loc = 7;
    private const string Cabinet = "suppliescabinet@120,-40#0";
    private long now = 1_800_000_000_000;

    private sealed class World : IStorageWorld
    {
        public readonly Dictionary<string, (string Key, XElement Xml)> Items = new();
        public readonly List<string> Revoked = new();
        public readonly HashSet<string> Keys = new() { Cabinet };
        public bool Has(string id) => Items.ContainsKey(id);
        public IReadOnlyCollection<string> Ids => Items.Keys.ToList();
        public void Spawn(string id, string key, XElement xml) { if (Keys.Contains(key)) { Items[id] = (key, xml); } }
        public void Remove(string id) => Items.Remove(id);
        public void Revoke(string id) => Revoked.Add(id);
    }

    private sealed class Shard(ushort id, StorageBook book, World world)
    {
        public readonly ushort Id = id;
        public readonly StorageBook Book = book;
        public readonly World World = world;
        public readonly List<StorageOp> Out = new();
        public IEnumerable<StorageItem> Contents() => World.Items.Select(kv => new StorageItem(kv.Key, kv.Value.Key, kv.Value.Xml));
    }

    private Shard Make(ushort id)
    {
        var w = new World();
        return new Shard(id, new StorageBook(id, w, m => output.WriteLine($"[shard {id}] {m}")), w);
    }

    private static XElement Item(string name) => new("Item", new XAttribute("identifier", name), new XAttribute("ID", 1234));

    /// <summary>Свой игрок положил: вещь в мире шарда и операция наружу.</summary>
    private void Put(Shard s, string id, string name)
    {
        s.World.Items[id] = (Cabinet, Item(name));
        s.Out.Add(s.Book.LocalPut(id, Cabinet, Item(name), now));
    }

    /// <summary>Свой игрок взял: вещь ушла из хранилища к нему в руки.</summary>
    private void Take(Shard s, string id)
    {
        s.World.Items.Remove(id);
        s.Out.Add(s.Book.LocalTake(id, now));
    }

    /// <summary>Доставить операции from -> to (ответы to уходят в его Out).</summary>
    private void Deliver(Shard from, Shard to, IEnumerable<StorageOp>? ops = null)
    {
        foreach (var op in (ops ?? from.Out).ToList())
        {
            if (to.Book.OnForeign(op, now, to.Contents) is { } answer) { to.Out.Add(answer); }
        }
    }

    /// <summary>Шард вошёл в локацию и никого не нашёл: через PendingTimeoutMs — своё содержимое.</summary>
    private void EnterAlone(Shard s, params string[] baseIds)
    {
        foreach (var id in baseIds) { s.World.Items[id] = (Cabinet, Item("base-" + id)); }
        s.Out.Add(s.Book.Enter(Loc, now));
        s.Book.Tick(now + StorageBook.PendingTimeoutMs);
        Assert.False(s.Book.Pending);
    }

    /// <summary>A стоит в локации с вещами; B входит, получает снимок A.</summary>
    private (Shard a, Shard b) TwoHere(params string[] baseIds)
    {
        var a = Make(1);
        EnterAlone(a, baseIds);
        var b = Make(2);
        b.World.Items["2.own"] = (Cabinet, Item("b-save-copy"));
        b.Out.Add(b.Book.Enter(Loc, now));
        Deliver(b, a);                                   // A видит вход B и отвечает снимком
        Deliver(a, b, a.Out.Where(o => o.Act == StorageAct.Snapshot));
        Assert.False(b.Book.Pending);
        a.Out.Clear(); b.Out.Clear();
        return (a, b);
    }

    // ---------------- 1. Положил / взял ----------------

    [Fact]
    public void Put_AppearsAtOthers_Take_DisappearsEverywhere()
    {
        var (a, b) = TwoHere("x");
        Put(a, "1.p1", "oxygentank");
        Deliver(a, b);
        Assert.True(b.World.Has("1.p1"));
        Assert.Equal("oxygentank", b.World.Items["1.p1"].Xml.Attribute("identifier")!.Value);

        b.Out.Clear();
        Take(b, "1.p1");
        Deliver(b, a);
        Assert.False(a.World.Has("1.p1"));
        Assert.False(b.World.Has("1.p1"));
        Assert.Empty(a.World.Revoked);
        Assert.Empty(b.World.Revoked);
    }

    // ---------------- 2. Гонка ----------------

    [Fact]
    public void Race_FirstTakeWins_LoserLosesTheItem()
    {
        var (a, b) = TwoHere("x");
        Assert.True(b.World.Has("1.x") || b.World.Has("x"));
        string id = b.World.Ids.Single();
        // Оба взяли одну вещь, пока операции в пути: A на 40 мс раньше.
        Take(a, id);
        now += 40;
        Take(b, id);
        Deliver(a, b);
        Deliver(b, a);
        Assert.Equal([id], b.World.Revoked);             // B проиграл — вещь у него пропадает, ему окно
        Assert.Empty(a.World.Revoked);                   // A забрал
    }

    [Fact]
    public void Race_SameMillisecond_SmallerShardWins()
    {
        var (a, b) = TwoHere("x");
        string id = b.World.Ids.Single();
        Take(b, id);
        Take(a, id);
        Deliver(b, a);
        Deliver(a, b);
        Assert.Equal([id], b.World.Revoked);
        Assert.Empty(a.World.Revoked);
    }

    // ---------------- 3. Повторы и порядок ----------------

    [Fact]
    public void RepeatedAndReorderedOps_GiveTheSameContents()
    {
        var (a, b) = TwoHere();
        Put(a, "1.p1", "crowbar");
        Put(a, "1.p2", "wrench");
        Take(a, "1.p1");
        var ops = a.Out.ToList();
        // Задом наперёд и дважды: взятие раньше положения — вещь не появляется никогда.
        Deliver(a, b, Enumerable.Reverse(ops));
        Deliver(a, b, ops);
        Deliver(a, b, ops);
        Assert.Equal(["1.p2"], b.World.Ids);
        Assert.Equal(a.World.Ids.Order(), b.World.Ids.Order());
        Assert.Empty(b.World.Revoked);
    }

    // ---------------- 4. Вход ----------------

    [Fact]
    public void Entry_TakesContentsOfShardAlreadyHere_NotOwnSave()
    {
        var a = Make(1);
        EnterAlone(a, "1.a", "1.b");
        Take(a, "1.b");
        Put(a, "1.c", "toolbox");
        a.Out.Clear();

        var b = Make(2);
        b.World.Items["2.0.1"] = (Cabinet, Item("b-save-copy-of-a"));   // свой сейв B — старая копия тех же шкафов
        b.Out.Add(b.Book.Enter(Loc, now));
        Assert.True(b.Book.Pending);
        Put(b, "2.0.9", "flare");                       // игрок B успел положить своё до снимка
        Deliver(b, a);
        var snap = Assert.Single(a.Out, o => o.Act == StorageAct.Snapshot);
        Deliver(a, b, [snap]);

        Assert.False(b.Book.Pending);
        Assert.Equal(["1.a", "1.c", "2.0.9"], b.World.Ids.Order());
        Assert.Equal(["1.a", "1.c", "2.0.9"], a.World.Ids.Order());   // положенное B до снимка A получил его операцией
        Assert.Contains("1.b", b.Book.Taken);
        Assert.Equal([(ushort)1], b.Book.Present);
    }

    [Fact]
    public void Alone_NoAnswer_OwnContentsStay()
    {
        var a = Make(1);
        a.World.Items["1.a"] = (Cabinet, Item("crate"));
        a.Book.Enter(Loc, now);
        a.Book.Tick(now + StorageBook.PendingTimeoutMs - 1);
        Assert.True(a.Book.Pending);
        a.Book.Tick(now + StorageBook.PendingTimeoutMs);
        Assert.False(a.Book.Pending);
        Assert.Equal(["1.a"], a.World.Ids);
        // Один в локации: своя перекладка в журнал не идёт, вход и снимок — всегда.
        Assert.False(a.Book.Needed(a.Book.LocalPut("1.b", Cabinet, Item("b"), now)));
        Assert.True(a.Book.Needed(new StorageOp(StorageAct.Snapshot, 1, Loc, now, "2.x", [])));
    }

    [Fact]
    public void TwoEnterAtOnce_SmallerShardIsTheBase()
    {
        var a = Make(1);
        var b = Make(2);
        a.World.Items["1.a"] = (Cabinet, Item("from-a"));
        b.World.Items["2.a"] = (Cabinet, Item("from-b"));
        a.Out.Add(a.Book.Enter(Loc, now));
        b.Out.Add(b.Book.Enter(Loc, now));
        Deliver(a, b);                                   // B (больший) не отвечает A — ждёт
        Assert.DoesNotContain(b.Out, o => o.Act == StorageAct.Snapshot);
        Deliver(b, a);                                   // A (меньший) отвечает B и сам перестаёт ждать
        Assert.False(a.Book.Pending);
        Deliver(a, b, a.Out.Where(o => o.Act == StorageAct.Snapshot));
        Assert.False(b.Book.Pending);
        Assert.Equal(["1.a"], a.World.Ids);
        Assert.Equal(["1.a"], b.World.Ids);
    }

    [Fact]
    public void OtherLocation_AndEarlierVisit_AreIgnored()
    {
        var (a, b) = TwoHere();
        var elsewhere = new StorageOp(StorageAct.Put, 1, Loc + 1, now, "1.z", StorageBlob.Put(Cabinet, Item("z")));
        var old = new StorageOp(StorageAct.Put, 1, Loc, now - StorageBook.StaleMs - 1_000_000, "1.old", StorageBlob.Put(Cabinet, Item("old")));
        Deliver(a, b, [elsewhere, old]);
        Assert.Empty(b.World.Ids);
    }

    // ---------------- 5. Станки не хранилища ----------------

    [Fact]
    public void Stations_AreNotStorages()
    {
        var cabinet = new StorageTraits(InPlayerOutpost: true, InInventory: false, Interactable: true, VisibleContainer: true, Pickable: false, Powered: false, ForeignComponent: false);
        Assert.True(cabinet.IsStorage);
        Assert.False((cabinet with { Powered = true }).IsStorage);           // фабрикатор, разборщик (Powered)
        Assert.False((cabinet with { ForeignComponent = true }).IsStorage);  // рабочее место DLC H&H
        Assert.False((cabinet with { Pickable = true }).IsStorage);          // ящик или сумка — едет с игроком
        Assert.False((cabinet with { InPlayerOutpost = false }).IsStorage);  // обычный аванпост, подлодка
        Assert.False((cabinet with { InInventory = true }).IsStorage);       // вложенный контейнер — часть вещи
    }

    [Fact]
    public void OpForUnknownContainer_ChangesNothing()
    {
        var (a, b) = TwoHere();
        var op = new StorageOp(StorageAct.Put, 1, Loc, now, "1.f", StorageBlob.Put("fabricator@0,0#0", Item("steel")));
        Deliver(a, b, [op]);
        Assert.Empty(b.World.Ids);
    }

    // ---------------- 6. Через журнал ----------------

    [Fact]
    public void StorageOp_RoundTrips_LedgerAndFrame()
    {
        var put = new StorageOp(StorageAct.Put, 3, Loc, now, "3.17.4", StorageBlob.Put(Cabinet, Item("divingsuit")));
        var back = StorageOp.FromFrame(put.ToFrame());
        Assert.Equal(put.Id, back.Id);
        Assert.Equal(put.Blob, back.Blob);
        Assert.Equal(put.TimeMs, back.TimeMs);

        var op = new LedgerOp(77, 5, new VectorClock(), LedgerOpKind.Storage, 3, Loc, (uint)StorageAct.Put, now, "3.17.4", [], put.Blob);
        var w = new WireWriter();
        op.Write(w);
        var r = new WireReader(w.ToArray());
        var decoded = LedgerOp.Read(r);
        var s = StorageOp.FromLedger(decoded)!;
        Assert.Equal(StorageAct.Put, s.Act);
        Assert.Equal(Loc, s.Location);
        Assert.Equal("divingsuit", StorageBlob.ReadPut(s.Blob)!.Value.Item.Attribute("identifier")!.Value);
    }

    [Fact]
    public void ThroughLedger_OtherShardGetsIt_SenderDoesNot()
    {
        var campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;
        var net = new InMemoryNetwork();
        var t = TimeSpan.Zero;
        ulong epoch = 1_800_000_000;
        (CoordinatorNode node, LedgerService svc, List<StorageOp> got) Make(ulong id, ushort shard)
        {
            var hello = new HelloBody("1.15.34.1", "0.5.0", "A1B2C3", ["hash-vanilla", "hash-campaignshards"], NodeRole.ShardHost, shard);
            ulong e = epoch++;
            var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(campaign), Self = hello, SeqEpoch = e }, net.Join(id), m => output.WriteLine($"[{shard}] {m}"));
            var svc = new LedgerService(node, e, m => output.WriteLine($"[{shard}] {m}"), new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2) });
            node.HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, $"location-{shard}", 10, 0, 0);
            svc.IsHot = () => true;
            var got = new List<StorageOp>();
            svc.StorageReceived += got.Add;
            return (node, svc, got);
        }
        var a = Make(76561198000000001, 1);
        Assert.True(a.svc.Genesis(10000));
        var b = Make(76561198000000002, 2);
        b.node.Connect(76561198000000001);
        void Run(double sec) { var end = t + TimeSpan.FromSeconds(sec); while (t < end) { foreach (var x in new[] { a, b }) { x.node.Tick(t); x.svc.Tick(t); } t += TimeSpan.FromSeconds(0.5); } }
        Run(30);
        long hash = a.svc.State.Hash().GetHashCode();
        a.svc.SendStorage(new StorageOp(StorageAct.Put, 1, Loc, now, "1.9.1", StorageBlob.Put(Cabinet, Item("handheldsonar"))));
        Run(3);
        var op = Assert.Single(b.got);
        Assert.Equal("1.9.1", op.Id);
        Assert.Equal(StorageAct.Put, op.Act);
        Assert.Empty(a.got);                                       // своё не возвращается
        Assert.Equal(a.svc.State.Hash(), b.svc.State.Hash());      // состояние журнала (банк, хеш) не меняется
        Assert.Equal(hash, a.svc.State.Hash().GetHashCode());
    }
}
