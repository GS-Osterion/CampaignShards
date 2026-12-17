// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Живой самотест общего кошелька без клиента и без окон (этап 4; CLAUDE.md KO24–KO31, ИЗМЕНЕНИЯ J45). Включается
// CAMPAIGNSHARDS_ECONOMY=1 (ставит tools/ShardLauncher --economy). Узел координатора и журнал — прямо в сервере,
// связь шардов — файловая шина вместо Steam relay; игра настоящая: ванильная кампания, Bank, репутация, сейв.
//   шард 1: новая кампания -> журнал пуст -> genesis (стартовые деньги банка); репутация фракции +5 ванильным SetReputation;
//   шард 2: ждёт genesis в журнале, новая кампания -> вход в общий банк (Bank := квота, выравнивание даёт половину);
//           трата 500 из Bank; сейв (журнал в сейве хуком); ещё трата 300; конец раунда без сейва и загрузка
//           этого сейва (журнал из сейва, трата 300 потерянного раунда остаётся, Bank := квота).
//   оба: общий банк = старт − 800, Bank = своя квота, у шарда 2 репутация фракции выросла на 5. «economy selftest PASS».
using System.Diagnostics;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class EconomySelfTest
{
    private const int Spend = 500;
    private const int LostSpend = 300;   // трата в раунде, который не доживёт до сейва (KO27)
    private const int TotalSpent = Spend + LostSpend;
    private const float RepGain = 5f;
    private static readonly Identifier Faction = "coalition".ToIdentifier();

    private readonly EconomyAgent agent;
    private readonly ushort shard;
    private readonly CoordinatorNode node;
    private readonly SelfTestNet net;
    private bool helloSent;
    private readonly LedgerService ledger;
    private readonly EconomyHost host;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int step;
    private TimeSpan wait;
    private long genesisMoney;
    private float repBefore;
    private bool done;

    public EconomySelfTest(EconomyAgent agent, ushort shard, string bus)
    {
        this.agent = agent;
        this.shard = shard;
        ulong epoch = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hello = new HelloBody(GameMain.Version.ToString(), Plugin.ModVersion, "selftest", [], NodeRole.ShardHost, shard);
        if (Tm.Sink is { } sink) { sink.Node = "p" + FileBusLink.PeerOf(shard); }
        node = new CoordinatorNode(new NodeConfig { Proof = (net = new SelfTestNet(bus, shard, clock)).Proof, Self = hello, SeqEpoch = epoch }, net.Transport, Plugin.Log)
        {
            HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, "selftest", 0, 0, 0),
        };
        ledger = new LedgerService(node, epoch, Plugin.Log) { IsHot = () => true };
        host = new EconomyHost(ledger, agent.OnHostFrame, Plugin.Log);
        agent.ToHost = host.OnFrame;
        ConnectWhenUp();
        Plugin.Log($"economy selftest: shard {shard}, node {node.Id} {net.Describe}");
    }

    private Wallet? Bank => agent.Campaign?.Bank;

    // J59: шарды стартуют параллельно; Hello шарду 1, чья папка шины ещё не создана, пропал бы молча (FileBusChannel.Send),
    // повтор Hello есть с J74 (KO37), но сразу после подъёма шарда 1 рукопожатие быстрее — шлём, когда он поднялся.
    private void ConnectWhenUp()
    {
        if (shard == 1 || helloSent || !net.IsUp(1)) { return; }
        helloSent = true;
        net.Connect(node, 1);
    }

    public void Update()
    {
        ConnectWhenUp();
        node.Tick(clock.Elapsed);
        ledger.Tick(clock.Elapsed);
        if (done || clock.Elapsed < wait) { return; }
        if (clock.Elapsed > TimeSpan.FromSeconds(150)) { Fail($"timeout at step {step}"); return; }
        try
        {
            if (shard == 1) { Shard1(); } else { Shard2(); }
        }
        catch (Exception e)
        {
            Fail($"step {step}: {e}");
        }
    }

    private void Next(double waitSeconds = 0)
    {
        step++;
        wait = clock.Elapsed + TimeSpan.FromSeconds(waitSeconds);
    }

    private void Shard1()
    {
        switch (step)
        {
            case 0 when clock.Elapsed > TimeSpan.FromSeconds(3) && GameMain.Server is not null:
                StartCampaign();
                Next();
                break;
            case 1 when host.Ready && Bank is { } b:
                genesisMoney = ledger.State.Total;
                Plugin.Log($"economy selftest: genesis {genesisMoney}, bank {b.Balance}");
                // Шард 2 мог уже войти и получить половину — сверяется Bank с квотой, а не со стартом.
                if (genesisMoney <= 0 || b.Balance != ledger.MyQuota) { Fail($"genesis {genesisMoney}: bank {b.Balance} != quota {ledger.MyQuota}"); return; }
                Next();
                break;
            case 2 when ledger.State.Quota(2) > 0:
                // Шард 2 вошёл и получил долю — репутация меняется ванильным вызовом, как от события.
                var f = agent.Campaign!.Factions.First(x => x.Prefab.Identifier == Faction);
                f.Reputation.SetReputation(f.Reputation.Value + RepGain);
                Plugin.Log($"economy selftest: reputation {Faction} +{RepGain} here");
                Next();
                break;
            case 3 when ledger.State.Total == genesisMoney - TotalSpent && ledger.State.Rep.ContainsKey(Faction.Value):
                Next(5);
                break;
            case 4:
                Check(genesisMoney - TotalSpent, repShouldGrow: false);
                break;
        }
    }

    private void Shard2()
    {
        switch (step)
        {
            case 0 when GameMain.Server is not null && ledger.CaughtUp && ledger.State.Total > 0:
                genesisMoney = ledger.State.Total;
                StartCampaign();
                Next();
                break;
            case 1 when host.Ready && Bank is { } b:
                // К Ready в игру уже применено всё из журнала — исходная ванильная = текущая минус журнальная.
                repBefore = agent.Campaign!.Factions.First(x => x.Prefab.Identifier == Faction).Reputation.Value
                    - ledger.State.RepValue(Faction.Value) / 1000f;
                Plugin.Log($"economy selftest: joined the common bank {ledger.State.Total}, quota {ledger.MyQuota}, bank {b.Balance}");
                Next(15);   // выравнивание: шард 1 отдаёт излишек
                break;
            case 2 when Bank is { } b && ledger.MyQuota > 0 && b.Balance == ledger.MyQuota:
                Plugin.Log($"economy selftest: leveled, quota {ledger.MyQuota} = bank {b.Balance}; spending {Spend} from the bank");
                if (!b.TryDeduct(Spend)) { Fail($"bank {b.Balance} cannot pay {Spend}"); return; }
                Next(3);
                break;
            case 3 when ledger.State.Total == genesisMoney - Spend:
                Plugin.Log($"economy selftest: spend in the journal, common bank {ledger.State.Total}; saving");
                SaveUtil.SaveGame(GameMain.GameSession!.DataPath);
                Next(3);
                break;
            case 4 when Bank is { } b:
                Plugin.Log($"economy selftest: spending {LostSpend} more — this round will not be saved");
                if (!b.TryDeduct(LostSpend)) { Fail($"bank {b.Balance} cannot pay {LostSpend}"); return; }
                Next(3);
                break;
            case 5 when ledger.State.Total == genesisMoney - TotalSpent:
                Plugin.Log("economy selftest: ending the round without saving, then loading the save back");
                GameMain.Server!.EndGame();
                Next(3);
                break;
            case 6:
                MultiPlayerCampaign.LoadCampaign(GameMain.GameSession!.DataPath, client: null);
                Next(5);
                break;
            case 7 when host.Ready && ledger.State.Rep.ContainsKey(Faction.Value):
                Check(genesisMoney - TotalSpent, repShouldGrow: true);
                break;
        }
    }

    private void StartCampaign()
    {
        string save = Path.GetFullPath($"economy_selftest_shard{shard}.save");
        foreach (string f in Directory.GetFiles(Path.GetDirectoryName(save)!, $"economy_selftest_shard{shard}*")) { File.Delete(f); }
        // Выбранной подлодки у сервера без клиента может не быть — первая ванильная, годная для кампании.
        var sub = GameMain.NetLobbyScreen?.SelectedSub is { IsCampaignCompatible: true } selected
            ? selected
            : SubmarineInfo.SavedSubmarines.Where(x => x.IsCampaignCompatible).OrderBy(x => x.Price).First();
        Plugin.Log($"economy selftest: new campaign {save}, sub {sub.Name}");
        MultiPlayerCampaign.StartNewCampaign(save, sub.FilePath, "economy", CampaignSettings.Empty);
    }

    private void Check(long total, bool repShouldGrow)
    {
        var f = agent.Campaign!.Factions.First(x => x.Prefab.Identifier == Faction);
        long bank = Bank!.Balance;
        var errors = new List<string>();
        if (ledger.State.Total != total) { errors.Add($"common bank {ledger.State.Total} != {total}"); }
        if (bank != ledger.MyQuota) { errors.Add($"bank {bank} != quota {ledger.MyQuota}"); }
        if (ledger.State.RepValue(Faction.Value) != (long)(RepGain * 1000)) { errors.Add($"journal reputation {ledger.State.RepValue(Faction.Value)} != {RepGain * 1000}"); }
        if (repShouldGrow && Math.Abs(f.Reputation.Value - repBefore - RepGain) > 0.01f) { errors.Add($"reputation {repBefore} -> {f.Reputation.Value}, expected +{RepGain}"); }
        string summary = $"common bank {ledger.State.Total}, quotas {string.Join(" ", ledger.State.Quotas.Select(kv => $"{LedgerOp.Party(kv.Key)}={kv.Value}"))}, bank {bank}, {Faction} {f.Reputation.Value:0.##}, hash {ledger.State.Hash():x16}";
        if (errors.Count == 0) { Plugin.Log($"economy selftest PASS: {summary}"); done = true; }
        else { Fail(string.Join("; ", errors) + " | " + summary); }
    }

    private void Fail(string why)
    {
        Plugin.Log($"economy selftest FAIL: {why}");
        done = true;
    }
}
