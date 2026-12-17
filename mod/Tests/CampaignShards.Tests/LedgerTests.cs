// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Этап 4 без окна: общий кошелёк и журнал операций (CLAUDE.md KO24–KO31, ИЗМЕНЕНИЯ J45). Узлы координатора с LedgerService
// в одном процессе через транспорт-заглушку; игра заменена ShardBank (банк шарда) и ручными вызовами.
// Сценарии: квоты и перерасход, одновременные траты, продажа + потерянный раунд, уход/возврат с догоном, свёртка,
// сверка с расхождением. Лог: `dotnet test --logger "console;verbosity=detailed"`.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class LedgerTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    private readonly InMemoryNetwork net = new();
    private readonly List<Shard> all = new();
    private TimeSpan now = TimeSpan.Zero;
    private ulong epoch = 1_800_000_000;

    private sealed class Shard
    {
        public required CoordinatorNode Node;
        public required LedgerService Svc;
        public required ushort Id;
        public bool Hot = true;
        public bool Alive = true;
        public XElement? Saved;
        public List<string> Log = new();
        public long Bank => Svc.MyQuota;
    }

    private Shard Make(ulong id, ushort shard, LedgerOptions? options = null)
    {
        string label = $"shard {shard}";
        var hello = new HelloBody("1.15.34.1", "0.4.0", "A1B2C3", ["hash-vanilla", "hash-campaignshards"], NodeRole.ShardHost, shard);
        Shard? s = null;
        void Log(string msg)
        {
            output.WriteLine(FormattableString.Invariant($"[t={now.TotalSeconds,6:0.0}s] [{label}] {msg}"));
            s?.Log.Add(msg);
        }
        ulong e = epoch++;
        var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = hello, SeqEpoch = e }, net.Join(id), Log);
        var svc = new LedgerService(node, e, Log, options ?? new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2) });
        s = new Shard { Node = node, Svc = svc, Id = shard };
        node.HeartbeatSource = () => new HeartbeatBody(shard, s.Hot ? ShardState.Hot : ShardState.Cold, (ushort)(s.Hot ? 1 : 0), $"location-{shard}", 10, 0, 0);
        svc.IsHot = () => s.Hot;
        all.Add(s);
        return s;
    }

    private void Run(double seconds)
    {
        TimeSpan end = now + TimeSpan.FromSeconds(seconds);
        while (now < end)
        {
            foreach (var s in all.Where(s => s.Alive).ToList())
            {
                s.Node.Tick(now);
                s.Svc.Tick(now);
            }
            now += TimeSpan.FromSeconds(0.5);
        }
    }

    /// <summary>Шард 1 создаёт кампанию с 10000 в банке, остальные подключаются к нему и друг к другу.</summary>
    private (Shard a, Shard b) TwoShards(long money = 10000, LedgerOptions? options = null)
    {
        var a = Make(A, 1, options);
        Assert.True(a.Svc.Genesis(money));
        var b = Make(B, 2, options);
        b.Node.Connect(A);
        Run(30);
        return (a, b);
    }

    private static void AssertSame(params Shard[] shards)
    {
        foreach (var s in shards.Skip(1))
        {
            Assert.Equal(shards[0].Svc.State.DiffTo(s.Svc.State), []);
            Assert.Equal(shards[0].Svc.State.Hash(), s.Svc.State.Hash());
        }
    }

    // ---------------- 1. Квоты и перерасход ----------------

    [Fact]
    public void Quotas_LevelAcrossHotShards_SpendWithinQuota_OverdraftRefused()
    {
        var (a, b) = TwoShards();
        AssertSame(a, b);
        Assert.Equal(10000, a.Svc.State.Total);
        // Выравнивание: держатель отдал излишек второму горячему шарду (KO25).
        Assert.Equal(5000, a.Bank);
        Assert.Equal(5000, b.Bank);

        Assert.True(b.Svc.TrySpend(3000, "fabricator", b.Svc.CurrentRound));
        Assert.False(b.Svc.TrySpend(2500, "sub upgrade", b.Svc.CurrentRound));   // квота 2000 < 2500 — отказ, банк цел
        Run(2);
        AssertSame(a, b);
        Assert.Equal(7000, a.Svc.State.Total);
        Assert.Contains(b.Log, l => l.Contains("spend 2500 refused"));

        // Чужой перевод своей квоты нельзя: шард 2 не может отдать квоту шарда 1 (эскроу, KO4).
        Assert.False(b.Svc.TryGrant(1, 2, 100));
    }

    [Fact]
    public void Quotas_ShardGoesCold_QuotaBackToPool_PoolSpreadToHot()
    {
        var (a, b) = TwoShards();
        var c = Make(C, 3);
        c.Node.Connect(A);
        c.Node.Connect(B);
        Run(40);
        AssertSame(a, b, c);
        Assert.Equal(10000, a.Svc.State.Total);
        output.WriteLine($"--- quotas {a.Bank}/{b.Bank}/{c.Bank}");
        Assert.All(new[] { a, b, c }, s => Assert.InRange(s.Bank, 2500, 4500));

        // Шард 3 опустел: квота в пул (KO14); сверщик (шард 1 — создатель) раздаёт пул горячим.
        c.Hot = false;
        c.Svc.Leave();
        Run(30);
        AssertSame(a, b, c);
        Assert.Equal(0, c.Bank);
        Assert.Equal(0, a.Svc.State.Quota(LedgerState.Pool));
        Assert.Equal(10000, a.Bank + b.Bank);
        Assert.Equal(A, a.Svc.Reconciler());
    }

    [Fact]
    public void Quotas_RemoteOverdraft_IsLoggedNotHidden()
    {
        var (a, b) = TwoShards();
        // Игра шарда 2 уже потратила (ваниль пропустила из неопубликованного дохода): в журнал всё равно, квота в минус.
        b.Svc.RecordSpend(6000, "store", b.Svc.CurrentRound);
        Run(2);
        AssertSame(a, b);
        Assert.Equal(-1000, b.Bank);
        Assert.Contains(a.Log, l => l.Contains("overdraft: shard 2 quota -1000"));
    }

    // ---------------- 2. Одновременные траты двух шардов ----------------

    [Fact]
    public void TwoShards_SpendAtTheSameTime_BothCountedOnce_StatesEqual()
    {
        var (a, b) = TwoShards();
        for (int i = 0; i < 10; i++)
        {
            Assert.True(a.Svc.TrySpend(100 + i, "store A", a.Svc.CurrentRound));
            Assert.True(b.Svc.TrySpend(200 + i, "store B", b.Svc.CurrentRound));
            // Одновременно: оба пишут до того, как увидят чужое.
        }
        Run(3);
        AssertSame(a, b);
        long spent = Enumerable.Range(0, 10).Sum(i => 300 + 2 * i);
        Assert.Equal(10000 - spent, a.Svc.State.Total);
        Assert.Equal(5000 - 1045, a.Bank);
        Assert.Equal(5000 - 2045, b.Bank);
        Assert.True(a.Svc.Ledger.Delivered.Covers(b.Svc.Ledger.Delivered) && b.Svc.Ledger.Delivered.Covers(a.Svc.Ledger.Delivered));
    }

    // ---------------- 3. Продажа + потерянный раунд ----------------

    [Fact]
    public void Sale_ToBankAtRoundBoundary_PurchaseInLostRound_ItemsBackAsUndelivered()
    {
        var (a, b) = TwoShards();
        var bank = new ShardBank();
        var cart = new Dictionary<(string, string), int>();
        Assert.Equal(0, bank.Reset(a.Bank, a.Bank, cart));

        // Раунд 1: продажа +800 — в банке шарда сразу, в общем банке только на сейве (KO23).
        Assert.Null(bank.Observe(a.Bank + 800, cart));
        Run(2);
        Assert.Equal(10000, b.Svc.State.Total);
        a.Svc.RecordIncome(bank.TakeIncome(), a.Svc.CurrentRound);   // сейв раунда 1
        a.Saved = a.Svc.Ledger.ToXml(Campaign.Fingerprint, a.Svc.State.SavedRound(1));
        Run(2);
        Assert.Equal(10800, b.Svc.State.Total);
        Assert.Equal(1u, Ledger.RoundOf(a.Saved));

        // Раунд 2: покупка 1200 — сразу в журнал с манифестом; продажа 300 — ждёт сейва. Сервер падает до сейва.
        cart[("outpost-store", "oxygentank")] = 3;
        cart[("outpost-store", "harpoongun")] = 1;
        var spend = bank.Observe(bank.Expected - 1200, cart);
        Assert.NotNull(spend);
        a.Svc.RecordSpend(spend!.Value.Spent, "store", a.Svc.CurrentRound, spend.Value.Manifest);
        Assert.Null(bank.Observe(bank.Expected + 300, cart));
        Run(2);
        Assert.Equal(9600, b.Svc.State.Total);
        output.WriteLine("--- shard 1 server crashes in round 2, restarts from the round 1 save");
        a.Alive = false;
        net.Cut(A);
        Run(5);
        all.Remove(a);

        var a2 = Make(A, 1);
        net.Heal(A);
        a2.Svc.Ledger.Merge(a.Saved!);
        a2.Svc.OnCampaignLoaded(Ledger.RoundOf(a.Saved!));
        a2.Node.Connect(B);
        Run(10);
        AssertSame(a2, b);
        // Покупка потерянного раунда оплачена по журналу; вещи — обратно недоставленными (EN100). Продажа 300 потеряна с раундом.
        var lost = a2.Svc.TakeLostPurchases();
        var op = Assert.Single(lost);
        Assert.Equal(-1200, op.Amount);
        Assert.Equal([new ManifestLine("outpost-store", "harpoongun", 1), new ManifestLine("outpost-store", "oxygentank", 3)], op.Manifest);
        Assert.Empty(a2.Svc.TakeLostPurchases());   // второй раз не отдаёт
        Assert.Equal(9600, a2.Svc.State.Total);
        Assert.Equal(2u, a2.Svc.CurrentRound);

        // Банк после загрузки = квота по журналу, а не банк из сейва.
        var bank2 = new ShardBank();
        long shift = bank2.Reset(bankNow: 5000 + 800, a2.Bank, cart: new Dictionary<(string, string), int>());
        Assert.Equal(a2.Bank - 5800, shift);

        // Переигранный раунд 2 сохранён — покупка больше не «потерянная» и сворачивается.
        a2.Svc.RecordIncome(0, a2.Svc.CurrentRound);
        Run(2);
        a2.Svc.OnCampaignLoaded(2);
        Assert.Empty(a2.Svc.TakeLostPurchases());
        Assert.True(a2.Svc.TryFold(force: true) > 0);
        Assert.DoesNotContain(a2.Svc.Ledger.Tail, o => o.Manifest.Count > 0);
    }

    // ---------------- 3б. Смешанная оплата в потерянном раунде (EN118, Q49) ----------------

    [Fact]
    public void MixedPayment_InLostRound_PersonalShareIsPaidByTheBank_OnceEvenAfterSecondCrash()
    {
        var (a, b) = TwoShards();
        var bank = new ShardBank();
        var cart = new Dictionary<(string, string), int>();
        bank.Reset(a.Bank, a.Bank, cart);
        a.Svc.RecordIncome(0, a.Svc.CurrentRound);   // сейв раунда 1
        a.Saved = a.Svc.Ledger.ToXml(Campaign.Fingerprint, 1);
        Run(2);

        // Только личным кошельком: банк не тронут — в журнал нечего писать, откат вернёт и деньги, и корзину.
        cart[("outpost-store", "flare")] = 2;
        Assert.Null(bank.Observe(bank.Expected, cart, personalPaid: 60));

        // Раунд 2: покупка 1000 = 400 личным кошельком + 600 банком (EN118). В манифесте — вещи и личная доля.
        cart[("outpost-store", "harpoongun")] = 1;
        var spend = bank.Observe(bank.Expected - 600, cart, personalPaid: 400);
        Assert.NotNull(spend);
        Assert.Equal(600, spend!.Value.Spent);
        Assert.Equal([new ManifestLine("outpost-store", "harpoongun", 1), new ManifestLine(ShardBank.PersonalShare, "", 400)], spend.Value.Manifest);
        a.Svc.RecordSpend(spend.Value.Spent, "bank", a.Svc.CurrentRound, spend.Value.Manifest);
        Run(2);
        Assert.Equal(9400, b.Svc.State.Total);

        // Два падения подряд до сейва: каждая загрузка возвращает вещи и доплату — в игре, которую откатывает следующее падение.
        Shard cur = a;
        for (int crash = 1; crash <= 2; crash++)
        {
            output.WriteLine($"--- crash {crash}: shard 1 restarts from the round 1 save");
            cur.Alive = false;
            net.Cut(A);
            Run(5);
            all.Remove(cur);
            cur = Make(A, 1);
            net.Heal(A);
            cur.Svc.Ledger.Merge(a.Saved!);
            cur.Svc.OnCampaignLoaded(1);
            cur.Node.Connect(B);
            Run(10);
            var op = Assert.Single(cur.Svc.TakeLostPurchases());
            Assert.Equal(400, ShardBank.PersonalShareOf(op.Manifest));
        }

        // Загрузка: Bank = квота; вещи вернулись все — личную долю доплачивает банк шарда вычетом из дохода раунда.
        var bank2 = new ShardBank();
        bank2.Reset(cur.Bank, cur.Bank, new Dictionary<(string, string), int>());
        bank2.OweIncome(400);
        Assert.Equal(-400, bank2.ApplyQuotaDelta(-400));
        Assert.Null(bank2.Observe(bank2.Expected + 150, new Dictionary<(string, string), int>()));   // награда в переигранном раунде
        long income = bank2.TakeIncome();
        Assert.Equal(-250, income);
        cur.Svc.RecordIncome(income, 2);
        Run(2);
        // Общий банк: 10000 − 600 банком − 400 доплата + 150 награда; вещи — у экипажа один раз.
        Assert.Equal(9150, b.Svc.State.Total);
        Assert.Equal(2u, b.Svc.State.SavedRound(1));   // доход < 0 — тоже отметка «раунд сохранён»
        AssertSame(cur, b);
        cur.Svc.OnCampaignLoaded(2);
        Assert.Empty(cur.Svc.TakeLostPurchases());     // покупка больше не «потерянная»
        // Повтор того же сейва (подъём после падения сразу за сейвом) — дубль, не второй вычет (J70).
        cur.Svc.RecordIncome(income, 2);
        Run(2);
        Assert.Equal(9150, b.Svc.State.Total);
    }

    // ---------------- 3а. Доход раунда: номер из (шард, раунд) (J70, Q67) ----------------

    [Fact]
    public void ColdShard_IncomeRepublishedFromSave_IsDuplicate_StatesEqual()
    {
        // Самотест --cold (J56) в малом: сейв записан, отметка дохода ушла пирам ПОСЛЕ него и в сейв не попала;
        // шард поднят из сейва один и публикует доход заново (KO29) — тем же номером.
        var (a, b) = TwoShards();
        a.Saved = a.Svc.Ledger.ToXml(Campaign.Fingerprint, 1);
        a.Saved.SetAttributeValue("income", 100);
        a.Svc.RecordIncome(100, 1);
        Run(2);
        Assert.Equal(10100, b.Svc.State.Total);
        output.WriteLine("--- shard 1 stops; comes back from its save alone");
        a.Alive = false;
        net.Cut(A);
        all.Remove(a);
        Run(5);

        var a2 = Make(A, 1);
        net.Heal(A);
        a2.Svc.Ledger.Merge(a.Saved);
        a2.Svc.OnCampaignLoaded(Ledger.RoundOf(a.Saved), 100);
        Run(5);
        Assert.Contains(a2.Log, l => l.Contains("publishing its income 100"));
        Assert.Equal(10100, a2.Svc.State.Total);

        output.WriteLine("--- shard 1 connects to shard 2");
        a2.Node.Connect(B);
        Run(40);
        AssertSame(a2, b);
        Assert.Equal(10100, b.Svc.State.Total);   // до J70: 10200 у пира, хеши разные
        Assert.Equal(1u, b.Svc.State.SavedRound(1));
    }

    [Fact]
    public void IncomeOfSavedRoundAgain_Duplicate_BankShiftedBack()
    {
        // Резервная копия сейва (Q97): раунд с тем же номером сохранён снова — доход не второй раз, Bank шарда = квота.
        var (a, b) = TwoShards();
        var shifts = new List<long>();
        a.Svc.QuotaChanged += (d, _) => shifts.Add(d);
        a.Svc.RecordIncome(300, 1);
        a.Svc.RecordIncome(200, 2);
        Run(2);
        a.Svc.RecordIncome(250, 1);
        Run(2);
        AssertSame(a, b);
        Assert.Equal(10500, b.Svc.State.Total);
        Assert.Equal([-250L], shifts);
        Assert.Contains(a.Log, l => l.Contains("income of round 1 of shard 1 is already in the journal"));
    }

    [Fact]
    public void IncomeOfOtherShard_LiveFromNonHost_Dropped()
    {
        var (a, b) = TwoShards();
        var forged = new LedgerOp(Ledger.IncomeAuthor(1), 7, b.Svc.Ledger.Delivered.Copy(), LedgerOpKind.Spend, 1, 0, 7, 5000, "round income", []);
        b.Node.Broadcast(MsgType.Spend, forged.Encode());
        Run(2);
        Assert.Equal(10000, a.Svc.State.Total);
        Assert.Contains(a.Log, l => l.Contains("is not its own live op"));
    }

    // ---------------- 4. Уход и возвращение шарда с догоном журнала ----------------

    [Fact]
    public void ShardLeavesAndReturns_CatchesUpTheJournal()
    {
        var (a, b) = TwoShards();
        output.WriteLine("--- shard 2 drops off the network");
        net.Cut(B);
        for (int i = 0; i < 5; i++) { Assert.True(a.Svc.TrySpend(100, "store", a.Svc.CurrentRound)); }
        a.Svc.RecordRep("coalition", 2500);
        // Шард 2 тоже живёт в своём раунде — в своих пределах.
        Assert.True(b.Svc.TrySpend(700, "store", b.Svc.CurrentRound));
        b.Svc.RecordRep("coalition", -1000);
        Run(20);
        Assert.NotEqual(a.Svc.State.Hash(), b.Svc.State.Hash());

        output.WriteLine("--- shard 2 is back");
        net.Heal(B);
        Run(40);
        AssertSame(a, b);
        Assert.Equal(10000 - 500 - 700, a.Svc.State.Total);
        Assert.Equal(1500, b.Svc.State.RepValue("coalition"));
        Assert.Equal((2500, 1000), b.Svc.State.Rep["coalition"]);   // PN-счётчик: P и N раздельно (KO3)
    }

    [Fact]
    public void ShardRestarts_OwnOpsFromPeers_CountersDoNotRepeat()
    {
        var (a, b) = TwoShards();
        Assert.True(b.Svc.TrySpend(400, "store", b.Svc.CurrentRound));
        Run(2);
        ulong before = b.Svc.Ledger.Delivered[B];
        b.Alive = false;
        net.Cut(B);
        all.Remove(b);

        // Шард 2 перезапущен без своего файла: свои операции берёт у пиров, новые номера — из новой эпохи.
        var b2 = Make(B, 2);
        net.Heal(B);
        b2.Node.Connect(A);
        Run(10);
        AssertSame(a, b2);
        Assert.True(b2.Svc.TrySpend(100, "store", b2.Svc.CurrentRound));
        Run(2);
        AssertSame(a, b2);
        Assert.True(a.Svc.Ledger.Delivered[B] > before);
        Assert.Equal(9500, a.Svc.State.Total);
    }

    // ---------------- 5. Свёртка ----------------

    [Fact]
    public void Folding_StableOpsIntoCheckpoint_LateJoinerGetsCheckpoint_LaggardSkipped()
    {
        var options = new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2), FoldMinTail = 20, FoldLagOps = 30 };
        var (a, b) = TwoShards(options: options);
        for (int i = 0; i < 40; i++)
        {
            Assert.True(a.Svc.TrySpend(10, "store", a.Svc.CurrentRound));
            Assert.True(b.Svc.TrySpend(10, "store", b.Svc.CurrentRound));
            Run(0.5);
        }
        Run(35);   // SyncRequest сообщил векторы — стабильный вектор известен обоим
        AssertSame(a, b);
        output.WriteLine($"--- tails {a.Svc.Ledger.Tail.Count}/{b.Svc.Ledger.Tail.Count}, checkpoint {a.Svc.Ledger.CheckpointClock}");
        Assert.True(a.Svc.Ledger.Tail.Count < 20);
        Assert.True(a.Svc.Ledger.CheckpointClock.Counters.Count > 0);
        Assert.Equal(10000 - 800, a.Svc.State.Total);

        // Новый шард догоняет чекпойнтом, а не всей историей.
        var c = Make(C, 3, options);
        c.Node.Connect(A);
        c.Node.Connect(B);
        Run(30);
        AssertSame(a, b, c);
        Assert.Contains(c.Log, l => l.Contains("+ checkpoint"));

        // Отставший дольше порога не держит свёртку: шард 3 отрезан, 1 и 2 пишут дальше и сворачивают.
        net.Cut(C);
        for (int i = 0; i < 40; i++)
        {
            Assert.True(a.Svc.TrySpend(1, "store", a.Svc.CurrentRound));
            Run(0.5);
        }
        Run(35);
        Assert.True(a.Svc.Ledger.Tail.Count < 30, $"tail {a.Svc.Ledger.Tail.Count}: laggard held the fold");
        net.Heal(C);
        Run(40);
        AssertSame(a, b, c);
    }

    // ---------------- 6. Сверка с расхождением ----------------

    [Fact]
    public void Reconcile_DivergedStateCorrectedQuietly_LineInModLog()
    {
        var (a, b) = TwoShards();
        Assert.True(b.Svc.TrySpend(250, "store", b.Svc.CurrentRound));
        Run(2);
        AssertSame(a, b);
        long quotaB = b.Bank;
        long shiftedBy = 0;
        b.Svc.QuotaChanged += (d, why) => shiftedBy += d;

        // Ошибка испортила состояние у шарда 2 (векторы те же — по ним не видно).
        b.Svc.Ledger.CorruptForTest(s => s.Quotas[2] += 777);
        Assert.NotEqual(a.Svc.State.Hash(), b.Svc.State.Hash());

        Run(10 * 60 + 5);   // KO11: раз в 10 минут
        AssertSame(a, b);
        Assert.Equal(quotaB, b.Bank);
        Assert.Equal(-777, shiftedBy);   // игра шарда 2 сдвинет Bank обратно
        Assert.Contains(b.Svc.Corrections, l => l.Contains("quota shard 2"));
        Assert.Contains(a.Svc.Corrections, l => l.Contains("quota shard 2"));
        Assert.Contains(b.Log, l => l.StartsWith("reconcile: state differed"));
    }

    [Fact]
    public void Reconcile_ReconcilerReplaced_AndOnlyCaughtUpActs()
    {
        var (a, b) = TwoShards();
        var c = Make(C, 3);
        c.Node.Connect(A);
        c.Node.Connect(B);
        Run(40);
        Assert.Equal(A, b.Svc.Reconciler());

        // Создатель вышел — сверщик следующий по порядку входа (J27).
        a.Alive = false;
        net.Cut(A);
        Run(20);
        Assert.Equal(B, b.Svc.Reconciler());
        Assert.Equal(B, c.Svc.Reconciler());

        // Сверщик отстал (не видел трату шарда 3) — сначала догоняет, потом сверяет (KO17).
        net.Cut(B);
        Assert.True(c.Svc.TrySpend(100, "store", c.Svc.CurrentRound));
        Run(2);
        net.Heal(B);
        Run(1);
        c.Svc.Ledger.CorruptForTest(s => s.Rep["coalition"] = (5, 0));
        Run(10 * 60 + 5);
        AssertSame(b, c);
        Assert.Equal(0, c.Svc.State.RepValue("coalition"));
    }

    // ---------------- Формат ----------------

    [Fact]
    public void Journal_XmlRoundTrip_AndOpWire()
    {
        var (a, b) = TwoShards();
        a.Svc.RecordRep("separatists", -1500);
        Assert.True(a.Svc.TrySpend(10, "store", 1, [new ManifestLine("s", "i", 2)]));
        Run(2);
        var xml = XElement.Parse(a.Svc.Ledger.ToXml(Campaign.Fingerprint, 3).ToString());
        var fresh = new Ledger(C, 1);
        fresh.Merge(xml);
        Assert.Equal(a.Svc.State.Hash(), fresh.State.Hash());
        Assert.Equal(3u, Ledger.RoundOf(xml));
        foreach (var op in a.Svc.Ledger.Tail) { Assert.Equal(op.ToString(), LedgerOp.Decode(op.Encode()).ToString()); }
    }
    [Fact]
    public void EconomyFrame_RoundTrip_AndBankDebtBelowZero()
    {
        var f = new EconomyFrame(EconomyKind.Loaded, -42, 7, true, "income", new string('x', 70000), [new ManifestLine("s", "i", 3)]);
        var g = EconomyFrame.Decode(f.Encode());
        Assert.Equal((f.Kind, f.Amount, f.Round, f.IsNew, f.Text, f.Xml), (g.Kind, g.Amount, g.Round, g.IsNew, g.Text, g.Xml));
        Assert.Equal(f.Manifest, g.Manifest);

        // Ванильный Bank не бывает < 0: квота -300 — Bank 0 и долг 300, следующий приход сначала гасит долг.
        var bank = new ShardBank();
        bank.Reset(1000, 1000, new Dictionary<(string, string), int>());
        Assert.Equal(-1000, bank.ApplyQuotaDelta(-1300));
        Assert.Equal(300, bank.Owed);
        Assert.Equal(200, bank.ApplyQuotaDelta(500));
        Assert.Equal(0, bank.Owed);
        Assert.Equal(200, bank.Expected);
    }

    [Fact]
    public void CrashRightAfterSave_IncomeFromTheSaveStillReachesTheJournal()
    {
        var (a, b) = TwoShards();
        // Сейв раунда 1 записан с доходом 900, а до рассылки операции сервер упал.
        var saved = a.Svc.Ledger.ToXml(Campaign.Fingerprint, 1);
        a.Alive = false;
        net.Cut(A);
        Run(2);
        all.Remove(a);

        var a2 = Make(A, 1);
        net.Heal(A);
        a2.Svc.Ledger.Merge(saved);
        a2.Svc.OnCampaignLoaded(1, unpublishedIncome: 900);
        a2.Node.Connect(B);
        Run(10);
        AssertSame(a2, b);
        Assert.Equal(10900, b.Svc.State.Total);
        Assert.Equal(1u, b.Svc.State.SavedRound(1));
        Assert.Equal(2u, a2.Svc.CurrentRound);
    }

    // ---------------- Финал кампании (SH51–SH52, J86) ----------------

    [Fact]
    public void CampaignEnd_LoopReachesOtherShard_OnceAndMoneyUntouched()
    {
        var (a, b) = TwoShards();
        var seen = new List<uint>();
        b.Svc.LoopChanged += seen.Add;
        a.Svc.RecordCampaignEnd(1);
        Run(5);
        Assert.Equal((1u, 1u), (a.Svc.Loop, b.Svc.Loop));
        Assert.Equal([1u], seen);

        // Шард 2 применил финал и сам сообщил ту же петлю (его EndCampaign под applying не шлёт, но и повтор безвреден).
        b.Svc.RecordCampaignEnd(1);
        Run(5);
        Assert.Equal([1u], seen);
        Assert.Contains(b.Log, l => l.Contains("already in the journal"));
        Assert.Equal(10000, a.Svc.State.Total);
        AssertSame(a, b);
    }
}
