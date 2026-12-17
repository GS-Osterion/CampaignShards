// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Живой самотест «шард ушёл в холод и вернулся» без клиента и без окон (ИЗМЕНЕНИЯ J56; CLAUDE.md SH6, SH42, KO14, KO30).
// Включается CAMPAIGNSHARDS_COLD=new|load (ставит tools/ShardLauncher --cold). Узел координатора и журнал — прямо в сервере,
// связь — файловая шина (SelfTestNet: шина или Lidgren, как самотест экономики); игра настоящая: ванильная MultiPlayerCampaign, Bank,
// репутация, ванильный сейв и загрузка ТОГО ЖЕ сейва в новом процессе.
// Сценарий ведёт запускатель: процессы шардов он останавливает и поднимает сам, а шагам внутри шарда — командами в файле
// <bus>/cold/<шард>.cmd (одна строка; шард удаляет файл, когда взял команду):
//   save                       — ванильный сейв; «cold selftest: saved»
//   cold <доход>               — доход банка (ванильный Wallet.Give, как награда), сейв; «cold selftest: saved before going cold»
//   change <цикл> <трата> <реп> — трата из Bank (TryDeduct), репутация коалиции +реп (SetReputation), строка терминала
//                                на канал Channel (кадр TerminalOut, как ванильный Terminal после ввода), сейв; «… changed and saved»
//   observe <метка> [peer]     — дождаться (peer — готового пира) и неизменного 6 с хеша журнала; записать, что видно:
//                                «cold selftest observe <метка>: …» — общий банк, квоты, Bank, репутация, строки, хеш.
// Шард не сверяет с ожиданием: запись «как есть» — ответ на вопрос «что синхронизируется» (задание holod).
// Мир (этап 7, J68, сценарий --world; KO44): применение слитого мира — только командой (AutoApply выключен):
//   setrep <фракция> <значение>  — репутация в игре, ждать её в журнале; «cold selftest: rep set»
//   round <шагов> <награда> <метка> — как конец раунда без уровня: снимок (хук RoundEnded), в новую карту — убитый и
//                                вынесенное с меткой (в лобби их не бывает; «-» — без них), Bank +награда (как TimeLimit-миссия
//                                шага, EN163), ванильный Map.ProgressWorld на <шагов>, сейв; «cold selftest: round <метка> in the journal»
//   wapply                     — дождаться слитого мира, применить (сейв с картой + LoadCampaign), дождаться отметки в журнале
//   wobserve <метка> [peer]    — как observe, плюс мир: W, отпечаток карты, убитые и вынесенное с метками, данные персонажей.
//   wtransition <шагов> <метка> — окно перехода (CLAUDE.md KO50; ИЗМЕНЕНИЯ J69): начать раунд, если его нет; затем корутина «LevelTransition»
//                                с хвостом ванильного DoLevelTransition (EndRound -> шаг мира -> сейв -> EndGame -> 2,5 с ->
//                                TryStartGame; успешную ветку ваниль пускает только с живым игроком — его нет) и AutoApply
//                                на время команды; ждать раунд, отметку и «cold selftest: wtransition <метка> done …»
// Разделение, обратное слияние и финал (сценарий --split, J86) — команды в ColdSelfTest.Split.cs.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed partial class ColdSelfTest
{
    public const int Channel = 1234;
    public const string Operator = "Cold Operator";
    private static readonly Identifier Faction = "coalition".ToIdentifier();
    private static readonly TimeSpan Stable = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PeerSettle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ObserveLimit = TimeSpan.FromSeconds(60);

    private readonly EconomyAgent agent;
    private readonly TerminalAgent terminal;
    private readonly WorldAgent world;
    private readonly ushort shard;
    private readonly bool load;
    private readonly string bus;
    private readonly string cmdFile;
    private readonly string save;
    private readonly CoordinatorNode node;
    private readonly SelfTestNet net;
    private readonly LedgerService ledger;
    private readonly EconomyHost host;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int step;
    private TimeSpan wait;
    private TimeSpan nextConnect = TimeSpan.FromSeconds(1);
    private List<ushort>? connectTo;
    private ulong lastHash;
    private TimeSpan hashSince;
    // Текущая команда: слова и когда взята.
    private string[]? cmd;
    private TimeSpan cmdAt;
    private int cmdStep;
    private int saveStep;
    private DateTime savedAt;
    private TimeSpan? peerSince;
    private long totalBefore;
    private bool failed;

    public ColdSelfTest(EconomyAgent agent, TerminalAgent terminal, WorldAgent world, ushort shard, string bus, bool load,
        SplitAgent? split = null, MergeAgent? merge = null, FinaleAgent? finale = null)
    {
        this.agent = agent;
        this.terminal = terminal;
        this.world = world;
        this.split = split;
        this.merge = merge;
        this.finale = finale;
        world.AutoApply = false;
        this.shard = shard;
        this.load = load;
        this.bus = bus;
        cmdFile = Path.Combine(bus, "cold", $"{shard}.cmd");
        Directory.CreateDirectory(Path.GetDirectoryName(cmdFile)!);
        save = Path.GetFullPath($"cold_selftest_shard{shard}.save");
        ulong epoch = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hello = new HelloBody(GameMain.Version.ToString(), Plugin.ModVersion, "selftest", [], NodeRole.ShardHost, shard);
        if (Tm.Sink is { } sink) { sink.Node = "p" + FileBusLink.PeerOf(shard); }
        // Закрытый слиянием шард — холодный (как ShardAgent вживую): пул квоты ему не раздаётся (SH50, J86).
        node = new CoordinatorNode(new NodeConfig { Proof = (net = new SelfTestNet(bus, shard, clock)).Proof, Self = hello, SeqEpoch = epoch }, net.Transport, Plugin.Log)
        {
            HeartbeatSource = () => new HeartbeatBody(shard, merge?.Closed == true ? ShardState.Cold : ShardState.Hot, 1, "selftest", 0, 0, 0),
        };
        ledger = new LedgerService(node, epoch, Plugin.Log) { IsHot = () => merge?.Closed != true };
        host = new EconomyHost(ledger, agent.OnHostFrame, Plugin.Log);
        agent.ToHost = host.OnFrame;
        InitSplit();
        Plugin.Log($"cold selftest: shard {shard}, {(load ? "loading its save" : "new campaign")}, node {node.Id} {net.Describe}, epoch {epoch}");
    }

    private Wallet? Bank => agent.Campaign?.Bank;

    public void Update()
    {
        node.Tick(clock.Elapsed);
        ledger.Tick(clock.Elapsed);
        ConnectLivePeers();
        ulong h = ledger.State.Hash();
        if (h != lastHash) { lastHash = h; hashSince = clock.Elapsed; }
        if (failed || clock.Elapsed < wait) { return; }
        try
        {
            if (step < 3) { Start(); }
            else { Command(); }
        }
        catch (Exception e)
        {
            Fail($"step {step}, command {(cmd is null ? "-" : string.Join(' ', cmd))}: {e}");
        }
    }

    /// <summary>
    /// Узел сам Hello не повторяет (рукопожатие — только Connect), а живой пир не знает, что этот поднялся. Как вживую
    /// (shards_connect в клиенте), подключается ВЕРНУВШИЙСЯ — после загрузки своей кампании, к тем, кто жив в этот миг
    /// (есть их входящая папка шины), повторяя, пока рукопожатие не готово; живой сам не подключается. Новая кампания
    /// шарда 2 ждёт genesis — ей шард 1 нужен сразу. Порядок «сейв загружен -> догон» важен: см. ИЗМЕНЕНИЯ J56.
    /// </summary>
    private void ConnectLivePeers()
    {
        if (clock.Elapsed < nextConnect) { return; }
        nextConnect = clock.Elapsed + TimeSpan.FromSeconds(5);
        if (connectTo is null)
        {
            if (load && step < 2) { return; }
            string ledgerDir = Path.Combine(bus, "ledger");
            connectTo = !load
                ? (shard == 1 ? [] : [1])
                : Directory.GetDirectories(ledgerDir).Select(d => ushort.TryParse(Path.GetFileName(d), out ushort id) ? id : (ushort)0)
                    .Where(id => id != 0 && id != shard).ToList();
            Plugin.Log($"cold selftest: connecting to live shards [{string.Join(",", connectTo)}]");
        }
        foreach (ushort other in connectTo)
        {
            ulong peer = FileBusLink.PeerOf(other);
            if (node.Peers.TryGetValue(peer, out var p) && p.Status == PeerStatus.Ready) { continue; }
            net.Connect(node, other);
        }
    }

    private void Next(double waitSeconds = 0)
    {
        step++;
        wait = clock.Elapsed + TimeSpan.FromSeconds(waitSeconds);
    }

    // ---------------- Подъём: новая кампания или свой сейв ----------------

    private void Start()
    {
        switch (step)
        {
            case 0 when clock.Elapsed > TimeSpan.FromSeconds(3) && GameMain.Server is not null:
                if (load)
                {
                    UnpackSplit();
                    if (!File.Exists(save)) { Fail($"no save {save}"); return; }
                    Plugin.Log($"cold selftest: loading {save}");
                    MultiPlayerCampaign.LoadCampaign(CampaignDataPath.CreateRegular(save), client: null);
                    Next();
                }
                else if (shard == 1 || ledger.CaughtUp && ledger.State.Total > 0)
                {
                    StartCampaign();
                    Next();
                }
                break;
            case 1 when host.Ready && Bank is not null:
                Plugin.Log($"cold selftest: economy ready, {Summary()}");
                Next(load ? 0 : 2);
                break;
            case 2 when load || Leveled():
                Plugin.Log($"cold selftest: idle, {Summary()}");
                Next();
                break;
        }
    }

    /// <summary>Новая кампания: оба шарда в общем банке и выровнены (KO25), Bank = квота; шард 1 один (--split) — весь банк у него.</summary>
    private bool Leveled() =>
        solo
            ? ledger.State.Quota(1) > 0 && Bank is { } one && one.Balance == ledger.MyQuota
            : ledger.State.Quota(1) > 0 && ledger.State.Quota(2) > 0 && Bank is { } b && b.Balance == ledger.MyQuota
              && Math.Abs(ledger.State.Quota(1) - ledger.State.Quota(2)) * 4 < ledger.State.Total / 2;

    private void StartCampaign()
    {
        foreach (string f in Directory.GetFiles(Path.GetDirectoryName(save)!, $"cold_selftest_shard{shard}*")) { File.Delete(f); }
        var sub = GameMain.NetLobbyScreen?.SelectedSub is { IsCampaignCompatible: true } selected
            ? selected
            : SubmarineInfo.SavedSubmarines.Where(x => x.IsCampaignCompatible).OrderBy(x => x.Price).First();
        Plugin.Log($"cold selftest: new campaign {save}, sub {sub.Name}");
        MultiPlayerCampaign.StartNewCampaign(save, sub.FilePath, "cold", CampaignSettings.Empty);
    }

    // ---------------- Команды запускателя ----------------

    private void Command()
    {
        if (cmd is null)
        {
            if (!File.Exists(cmdFile)) { return; }
            string line;
            try { line = File.ReadAllText(cmdFile).Trim(); File.Delete(cmdFile); }
            catch (IOException) { return; }
            cmd = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            cmdAt = clock.Elapsed;
            cmdStep = 0;
            saveStep = 0;
            peerSince = null;
            Plugin.Log($"cold selftest: command '{line}'");
        }
        bool finished = cmd[0] switch
        {
            "save" => DoSave("saved"),
            "cold" => DoCold(long.Parse(cmd[1])),
            "change" => DoChange(int.Parse(cmd[1]), int.Parse(cmd[2]), float.Parse(cmd[3], System.Globalization.CultureInfo.InvariantCulture)),
            "observe" => DoObserve(cmd[1], cmd.Length > 2 && cmd[2] == "peer"),
            "setrep" => DoSetRep(cmd[1], float.Parse(cmd[2], System.Globalization.CultureInfo.InvariantCulture)),
            "round" => DoRound(int.Parse(cmd[1]), int.Parse(cmd[2]), cmd[3], cmd.Skip(4).ToArray()),
            "wapply" => DoWorldApply(),
            "wobserve" => DoObserve(cmd[1], cmd.Length > 2 && cmd[2] == "peer", worldToo: true),
            "wtransition" => DoTransition(int.Parse(cmd[1]), cmd[2]),
            _ => SplitCommand(cmd),
        };
        if (finished) { cmd = null; }
    }

    private bool DoSave(string marker)
    {
        if (saveStep == 0)
        {
            savedAt = DateTime.UtcNow.AddSeconds(-1);
            SaveUtil.SaveGame(GameMain.GameSession!.DataPath);
            saveStep = 1;
            wait = clock.Elapsed + TimeSpan.FromSeconds(3);   // отметка раунда (Saved -> операция) успевает к пирам
            return false;
        }
        // Ваниль ошибку сейва пишет в лог и молча выходит (SaveUtil.SaveGame, gh:Barotrauma/BarotraumaShared/SharedSource/Utils/SaveUtil.cs:183):
        // без своей temp_server в папке сейвов (AppData) файла нет — не записывать «сохранён» на пустом месте.
        if (!File.Exists(save) || File.GetLastWriteTimeUtc(save) < savedAt) { Fail($"save {save} was not written (see vanilla errors above)"); return true; }
        Plugin.Log($"cold selftest: {marker}, {Summary()}");
        return true;
    }

    private bool DoCold(long income)
    {
        if (cmdStep == 0)
        {
            Bank!.Give((int)income);
            Plugin.Log($"cold selftest: bank income {income} (reward) before going cold");
            cmdStep = 1;
            wait = clock.Elapsed + TimeSpan.FromSeconds(2);   // агент видит прибыль Bank как доход раунда (KO26)
            return false;
        }
        return DoSave("saved before going cold");
    }

    private bool DoChange(int cycle, int spend, float rep)
    {
        switch (cmdStep)
        {
            case 0:
                totalBefore = ledger.State.Total;
                if (!Bank!.TryDeduct(spend)) { Fail($"bank {Bank.Balance} cannot pay {spend}"); return true; }
                var f = agent.Campaign!.Factions.First(x => x.Prefab.Identifier == Faction);
                f.Reputation.SetReputation(f.Reputation.Value + rep);
                string text = $"cycle {cycle}: shard {shard} was here while the other was cold";
                agent.SendToHost(new EconomyFrame(EconomyKind.TerminalOut, Channel, Text: TerminalText.Pack(Operator, text)));
                Plugin.Log($"cold selftest: change {cycle}: spent {spend} from the bank, {Faction} +{rep}, terminal line on {Channel}: \"{text}\"");
                cmdStep = 1;
                return false;
            case 1 when ledger.State.Total == totalBefore - spend && ledger.Ledger.Tail.Any(op => op.Kind == LedgerOpKind.Text && op.Text.Contains($"cycle {cycle}:")):
                cmdStep = 2;
                return false;
            case 1 when clock.Elapsed - cmdAt > TimeSpan.FromSeconds(30):
                Fail($"change {cycle}: journal did not take the spend or the line (common bank {ledger.State.Total}, before {totalBefore})");
                return true;
            case 1:
                return false;
            default:
                return DoSave("changed and saved");
        }
    }

    // ---------------- Мир (J68) ----------------

    private bool DoSetRep(string faction, float value)
    {
        var f = agent.Campaign!.Factions.First(x => x.Prefab.Identifier == faction);
        if (cmdStep == 0)
        {
            f.Reputation.SetReputation(value);
            cmdStep = 1;
            return false;
        }
        if (ledger.State.RepValue(faction) == (long)Math.Round(f.Reputation.Value * 1000) || clock.Elapsed - cmdAt > TimeSpan.FromSeconds(20))
        {
            Plugin.Log(FormattableString.Invariant($"cold selftest: rep set, {faction} game {f.Reputation.Value:0.##} journal {ledger.State.RepValue(faction) / 1000.0:0.###}"));
            return true;
        }
        return false;
    }

    private bool DoRound(int steps, int reward, string tag, string[] extra)
    {
        switch (cmdStep)
        {
            case 0:
                var c = agent.Campaign!;
                world.Capture();
                if (tag != "-") { world.BeforeDiff = map => Inject(map, tag); }
                if (reward > 0) { Bank!.Give(reward); }
                // Как ванильный DoLevelTransition: переход по карте — после EndRound, до шага (EN167).
                if (extra is ["move", ..]) { MoveToNeighbour(c, tag); }
                c.Map.ProgressWorld(c, CampaignMode.TransitionType.None, steps);
                // Шаг ведущего бьёт локацию другого шарда (Q36): ванильными public-вызовами, как сделал бы Map.ProgressWorld
                // (смена типа EN164, очистка магазина EN163) — после шага, чтобы случайность шага его не перебила.
                if (extra is ["hit", var hitAt]) { HitLocation(c, int.Parse(hitAt), tag); }
                Plugin.Log($"cold selftest: round {tag}: reward {reward} (as a time-limit mission of the step), {steps} world steps, W now {c.Map.WorldStepCount}");
                cmdStep = 1;
                wait = clock.Elapsed + TimeSpan.FromSeconds(2);   // экономика видит доход и репутацию шага до сейва
                return false;
            case 1:
                if (!DoSave($"round {tag} saved")) { return false; }
                cmdStep = 2;
                return false;
            default:
                // Операция раунда в журнале (своя) — шаг сделан.
                if (ledger.State.World.Latest.TryGetValue(shard, out var l) && l.W == (uint)agent.Campaign!.Map.WorldStepCount)
                {
                    Plugin.Log($"cold selftest: round {tag} in the journal, {WorldSummary()}");
                    return true;
                }
                if (clock.Elapsed - cmdAt > TimeSpan.FromSeconds(30)) { Fail($"round {tag}: no WorldDelta of this shard in the journal"); return true; }
                return false;
        }
    }

    /// <summary>
    /// Q36 (ИЗМЕНЕНИЯ J73): переход в соседнюю локацию по открытому соединению, ванильными Map.SelectLocation + MoveToNextLocation
    /// (CreateStores, Visit). Не туда, где стоит другой шард по журналу, — иначе её щадит сам ведущий; с аванпостом — есть магазин.
    /// </summary>
    private void MoveToNeighbour(CampaignMode c, string tag)
    {
        var map = c.Map;
        var others = ledger.State.World.Latest.Where(kv => kv.Key != shard)
            .Select(kv => WorldMap.CurrentLocation(WorldBlob.Unpack(kv.Value.Blob.Map))).ToHashSet();
        var cur = map.CurrentLocation;
        var to = cur.Connections.Where(cn => !cn.Locked).Select(cn => cn.OtherLocation(cur))
            .Where(l => !others.Contains(map.Locations.IndexOf(l)))
            .OrderByDescending(l => l.Type.HasOutpost).ThenBy(l => map.Locations.IndexOf(l)).First();
        map.SelectLocation(to);
        map.MoveToNextLocation();
        Plugin.Log($"cold selftest: round {tag}: moved to location {map.CurrentLocationIndex} ({to.Type.Identifier}, stores {to.Stores?.Count ?? 0}), other shards at [{string.Join(",", others.Order())}]");
    }

    /// <summary>Шаг ведущего по чужой локации (EN163, EN164): смена типа public Map.ChangeLocationType (EN174) и очистка магазина.</summary>
    private static void HitLocation(CampaignMode c, int i, string tag)
    {
        var loc = c.Map.Locations[i];
        var was = loc.Type.Identifier;
        var natural = loc.Type.CanChangeTo.Select(ch => ch.ChangeToType).Where(t => t != was);
        var to = natural.Select(t => LocationType.Prefabs.TryGet(t, out var lt) ? lt : null).FirstOrDefault(lt => lt is not null)
            ?? LocationType.Prefabs.Where(lt => lt.Identifier != was && lt.HasOutpost == loc.Type.HasOutpost).OrderBy(lt => lt.Identifier.Value).First();
        bool changed = c.Map.ChangeLocationType(c, loc, to);
        loc.ClearStores();
        Plugin.Log($"cold selftest: round {tag}: hit location {i}: type {was} -> {loc.Type.Identifier} (changed {Yes(changed)}), stores cleared");
    }

    /// <summary>Что в лобби не случается: убитый NPC и вынесенный предмет в текущей локации — с меткой ветки.</summary>
    private static void Inject(XElement map, string tag)
    {
        string cur = map.Attribute("currentlocation")?.Value ?? "0";
        var loc = map.Elements("location").First(l => l.Attribute("i")?.Value == cur);
        loc.Add(new XElement("KilledCharacter", new XAttribute("id", KilledId(tag)), new XAttribute("WorldStepsSinceKilled", 0)));
        var taken = WorldMap.Taken(loc);
        taken.Add(TakenKey(tag));
        loc.SetAttributeValue("takenitems", string.Join(',', taken));
        Plugin.Log($"cold selftest: injected into location {cur}: killed {KilledId(tag)}, taken {TakenKey(tag)}");
    }

    private static int KilledId(string tag) => 900000 + tag[0];
    private static string TakenKey(string tag) => $"fuelrod;{60000 + tag[0]};0;0";

    private string charDataBefore = "";
    private bool lobbyWaitLogged;
    private TimeSpan applyAt;

    private bool DoWorldApply()
    {
        switch (cmdStep)
        {
            case 0:
                if (world.Stamp is null || !host.Ready)
                {
                    if (clock.Elapsed - cmdAt > TimeSpan.FromSeconds(60)) { Fail("wapply: no merged world from the journal in 60 s"); return true; }
                    return false;
                }
                // Загруженная МП-кампания на сервере сразу в раунде (EN180); лобби — когда пустой раунд кончится сам
                // (экипажа нет, возрождения нет: ~120 с, ванильный EndGame без перехода).
                if (world.NeedApply && !world.InLobby)
                {
                    if (!lobbyWaitLogged) { Plugin.Log("cold selftest: wapply waits for the lobby (the empty round ends by itself)"); lobbyWaitLogged = true; }
                    if (clock.Elapsed - cmdAt > TimeSpan.FromSeconds(240)) { Fail("wapply: no lobby in 240 s"); return true; }
                    return false;
                }
                lobbyWaitLogged = false;
                if (!world.NeedApply)
                {
                    Plugin.Log($"cold selftest: wapplied — nothing to apply, {WorldSummary()}");
                    return true;
                }
                charDataBefore = CharDataHash();
                Plugin.Log($"cold selftest: wapply {world.Stamp}, character data {charDataBefore}");
                if (!world.Apply()) { Fail("wapply: apply failed"); return true; }
                applyAt = clock.Elapsed;
                cmdStep = 1;
                return false;
            default:
                bool marked = ledger.State.World.Shards.TryGetValue(shard, out var s) && s.Applied && world.Settled && !world.NeedApply && host.Ready;
                if (marked && clock.Elapsed - hashSince >= TimeSpan.FromSeconds(3))
                {
                    string after = CharDataHash();
                    Plugin.Log($"cold selftest: wapplied, character data {charDataBefore} -> {after} {(after == charDataBefore ? "UNCHANGED" : "CHANGED")}, {WorldSummary()}");
                    return true;
                }
                if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(60)) { Fail($"wapply: no applied mark in the journal in 60 s, {WorldSummary()}"); return true; }
                return false;
        }
    }

    private bool tailReached;
    private bool windowSeen;

    /// <summary>Окно перехода (CLAUDE.md KO50; ИЗМЕНЕНИЯ J69): применение слитого мира между EndGame перехода и стартом следующего раунда.</summary>
    private bool DoTransition(int steps, string tag)
    {
        var server = GameMain.Server!;
        switch (cmdStep)
        {
            case 0:
                // Раунд должен идти: пустой раунд без игроков кончается сам (EN180) — тогда начать следующий, как ваниль.
                if (!server.GameStarted || GameMain.GameSession is not { IsRunning: true })
                {
                    if (CoroutineManager.IsCoroutineRunning("InitiateStartGame") || CoroutineManager.IsCoroutineRunning(WorldAgent.TransitionCoroutine)) { return false; }
                    if (clock.Elapsed - cmdAt > TimeSpan.FromSeconds(120)) { Fail("wtransition: no running round in 120 s"); return true; }
                    if (!lobbyWaitLogged) { Plugin.Log($"cold selftest: wtransition starts a round first: {server.TryStartGame()}"); lobbyWaitLogged = true; }
                    return false;
                }
                lobbyWaitLogged = false;
                tailReached = false;
                windowSeen = false;
                charDataBefore = CharDataHash();
                world.AutoApply = true;
                CoroutineManager.StartCoroutine(VanillaTransitionTail(steps, tag), WorldAgent.TransitionCoroutine);
                Plugin.Log($"cold selftest: wtransition {tag}: {WorldAgent.TransitionCoroutine} started, {steps} world steps");
                applyAt = clock.Elapsed;
                cmdStep = 1;
                return false;
            default:
                windowSeen |= world.InTransitionWindow;
                bool running = server.GameStarted && GameMain.GameSession is { IsRunning: true };
                bool marked = ledger.State.World.Shards.TryGetValue(shard, out var s) && s.Applied && world.Settled && !world.NeedApply;
                bool transitionOver = !CoroutineManager.IsCoroutineRunning(WorldAgent.TransitionCoroutine);
                if (transitionOver && running && (marked || tailReached) && clock.Elapsed - hashSince >= TimeSpan.FromSeconds(3))
                {
                    world.AutoApply = false;
                    string after = CharDataHash();
                    Plugin.Log($"cold selftest: wtransition {tag} done, window seen {Yes(windowSeen)}, applied in the window {Yes(marked && !tailReached)}, "
                        + $"vanilla tail ran {Yes(tailReached)}, round running {Yes(running)}, character data {charDataBefore} -> {after} "
                        + $"{(after == charDataBefore ? "UNCHANGED" : "CHANGED")}, {WorldSummary()}");
                    return true;
                }
                if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(120))
                {
                    world.AutoApply = false;
                    Fail($"wtransition {tag}: in 120 s transition over {Yes(transitionOver)}, round running {Yes(running)}, marked {Yes(marked)}, tail {Yes(tailReached)}, {WorldSummary()}");
                    return true;
                }
                return false;
        }
    }

    private static string Yes(bool b) => b ? "yes" : "no";

    /// <summary>
    /// Хвост ванильного MultiPlayerCampaign.DoLevelTransition, ветка успеха (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:409–479):
    /// EndRound (хук RoundEnded -> снимок мира), шаг мира, сейв (хук CampaignSave -> черновик WorldDelta), EndGame, ожидание
    /// EndTransitionDuration/2 = 2,5 с, TryStartGame. Убитый и вынесенное с меткой — как в round (уровня нет).
    /// </summary>
    private IEnumerable<CoroutineStatus> VanillaTransitionTail(int steps, string tag)
    {
        var c = agent.Campaign!;
        if (tag != "-") { world.BeforeDiff = map => Inject(map, tag); }
        GameMain.GameSession!.EndRound("", CampaignMode.TransitionType.SaveAndReturnToSameLocation);
        c.Map.ProgressWorld(c, CampaignMode.TransitionType.SaveAndReturnToSameLocation, steps);
        yield return CoroutineStatus.Running;
        SaveUtil.SaveGame(GameMain.GameSession.DataPath);
        GameMain.Server!.EndGame(CampaignMode.TransitionType.SaveAndReturnToSameLocation, wasSaved: true);
        Plugin.Log($"cold selftest: wtransition {tag}: transition saved, EndGame done, W {c.Map.WorldStepCount}, waiting 2.5 s as vanilla");
        // Ванильный WaitForSeconds — internal; то же ожидание — шагами корутины по часам.
        var until = clock.Elapsed + TimeSpan.FromSeconds(2.5);
        while (clock.Elapsed < until) { yield return CoroutineStatus.Running; }
        tailReached = true;
        Plugin.Log($"cold selftest: wtransition {tag}: vanilla tail reached TryStartGame — the window was not used: {GameMain.Server.TryStartGame()}");
        yield return CoroutineStatus.Success;
    }

    /// <summary>Данные персонажей кампании — отдельный файл рядом с сейвом (MultiPlayerCampaign.GetCharacterDataSavePath).</summary>
    private string CharDataHash()
    {
        string path = MultiPlayerCampaign.GetCharacterDataSavePath(save);
        return File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)), 0, 6).ToLowerInvariant() : "none";
    }

    /// <summary>Мир шарда по карте последнего сейва или загрузки (как её видит ваниль).</summary>
    private string WorldSummary()
    {
        var map = world.LastMap;
        if (map is null) { return "world: no map"; }
        var killed = WorldMap.Locations(map).Values.SelectMany(l => WorldMap.Killed(l).Keys).Where(id => id >= 900000)
            .Select(id => ((char)(id - 900000)).ToString()).Order();
        var taken = WorldMap.Locations(map).Values.SelectMany(WorldMap.Taken).Where(t => t.StartsWith("fuelrod;6"))
            .Select(t => ((char)(int.Parse(t.Split(';')[1]) - 60000)).ToString()).Order();
        var sep = agent.Campaign?.Factions.FirstOrDefault(x => x.Prefab.Identifier == "separatists");
        var w = ledger.State.World;
        string unsettled = string.Join(" ", w.Unsettled.SelectMany(kv => kv.Value.Select(r => $"s{kv.Key}r{r.Key}:{r.Value.Money}")));
        // Где стоит шард и что там (Q36): тип и отпечаток магазинов своей локации по карте сейва.
        int at = WorldMap.CurrentLocation(map);
        string here = WorldMap.Locations(map).TryGetValue(at, out var hl)
            ? $"{at} {hl.Attribute("type")?.Value} stores {StoresHash(hl)}" : $"{at} ? stores -";
        return FormattableString.Invariant($"world W {map.Attribute("worldstepcount")?.Value} maphash {WorldMap.Hash(map, skipCurrentStores: true)} killed [{string.Join(",", killed)}] taken [{string.Join(",", taken)}] here {here} ")
            + FormattableString.Invariant($"separatists game {sep?.Reputation.Value ?? float.NaN:0.##} journal {ledger.State.RepValue("separatists") / 1000.0:0.###} ")
            + $"chardata {CharDataHash()} stamp {world.Stamp ?? "-"} unsettled [{unsettled}] records {w.Records.Count}";
    }

    /// <summary>Отпечаток магазинов локации: «нет магазинов» — «none» (ClearStores, Location.cs:2569), иначе хеш элементов store.</summary>
    private static string StoresHash(XElement loc)
    {
        var stores = loc.Elements("store").ToList();
        if (stores.Count == 0) { return "none"; }
        string s = string.Concat(stores.Select(e => e.ToString(SaveOptions.DisableFormatting)));
        return $"{stores.Count}x{Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)), 0, 4).ToLowerInvariant()}";
    }

    private bool DoObserve(string tag, bool needPeer, bool worldToo = false, bool splitToo = false)
    {
        // После рукопожатия догон (SyncRequest/SyncBatch, KO30) ещё в пути — ждать пира не меньше PeerSettle и хеш без перемен Stable.
        if (node.Peers.Values.Any(p => p.Status == PeerStatus.Ready)) { peerSince ??= clock.Elapsed; }
        bool peer = peerSince is { } since && clock.Elapsed - since >= PeerSettle;
        bool settled = (!needPeer || peer) && ledger.CaughtUp && host.Ready && clock.Elapsed - hashSince >= Stable;
        bool late = clock.Elapsed - cmdAt > ObserveLimit;
        if (!settled && !late) { return false; }
        if (worldToo && world.LastMap is { } lm) { lm.Save($"{save}.map.{tag}.xml"); }   // разбор расхождений отпечатков
        Plugin.Log($"cold selftest observe {tag}: {(late && !settled ? "NOT SETTLED in 60 s, " : "")}{Summary()}{(worldToo ? ", " + WorldSummary() : "")}{(splitToo ? ", " + SplitSummary() : "")}");
        return true;
    }

    /// <summary>Что видит шард: журнал (общий банк, квоты, раунды, строки) и игра (Bank, репутация), хеш журнала.</summary>
    private string Summary()
    {
        var s = ledger.State;
        var f = agent.Campaign?.Factions.FirstOrDefault(x => x.Prefab.Identifier == Faction);
        var texts = ledger.Ledger.Tail.Where(op => op.Kind == LedgerOpKind.Text)
            .Select(op => $"s{op.Shard}:\"{TerminalText.Unpack(op.Text).Text}\"").ToList();
        var incomes = ledger.Ledger.Tail.Where(op => op is { Kind: LedgerOpKind.Spend, Amount: > 0 })
            .Select(op => $"s{op.Shard}r{op.Round}+{op.Amount}").ToList();
        int peers = node.Peers.Values.Count(p => p.Status == PeerStatus.Ready);
        return FormattableString.Invariant(
            $"common bank {s.Total}, quotas {string.Join(" ", s.Quotas.Select(kv => $"{LedgerOp.Party(kv.Key)}={kv.Value}"))}, bank {Bank?.Balance.ToString() ?? "-"}, ")
            + FormattableString.Invariant($"{Faction} game {f?.Reputation.Value ?? float.NaN:0.##} journal {s.RepValue(Faction.Value) / 1000.0:+0.###;-0.###;0}, ")
            + $"saved rounds {string.Join(" ", s.Saved.Where(kv => kv.Key != LedgerState.LoopKey).Select(kv => $"s{kv.Key}={kv.Value}"))}, incomes [{string.Join(" ", incomes)}], "
            + $"text ops {texts.Count} [{string.Join(" ", texts)}], terminal inbox {terminal.Inbox.Count}, "
            + $"peers ready {peers}, delivered {ledger.Ledger.Delivered}, tail {ledger.Ledger.Tail.Count}, hash {s.Hash():x16}";
    }

    private void Fail(string why)
    {
        Plugin.Log($"cold selftest FAIL: {why}");
        failed = true;
    }
}
