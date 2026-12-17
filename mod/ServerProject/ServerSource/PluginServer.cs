// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Серверная часть: видит игру и раз в период отдаёт состояние шарда своему клиенту-хосту через IGameNetwork
// (docs/протокол.md п.1 ★A). Сама в сеть между шардами не ходит: Steam у сервера в listen-режиме нет (EN18).
// Этап 3: перенос персонажа (TransferAgent) — кадры Transfer* через клиента-хоста; команда shards_transfer.
// Этап 4: экономика (EconomyAgent) — Bank, репутация, журнал в сейве; журнал ведёт клиент-хост (CLAUDE.md KO29).
// Этап 5: терминал дальней связи (TerminalAgent) — набранное -> операция журнала через того же хоста; чужое -> экран (J48).
// Наблюдаемость (J50): такт сервера (TickMeter вокруг ванильного шага), хуки мода — с замером времени, метрики шарда,
// команды shards_log [on|off] и shards_metrics (docs/испытания.md).
// J52: двойники имён команд только клиента (ModCommands) — ради прав хоста и игрока.
// J58: имя сервера шарда в браузере серверов (ServerNameAgent); J59: отпечаток кампании — меткой в сообщении сервера (KO40).
// J59: ключ кампании в сейве (EconomyAgent), отпечаток — клиентам в ShardStatus, ответы на вызов — своим клиентам (KO41).
// Этап 7 (J68, KO44): мир кампании (WorldAgent) — разница сейвов раунда в журнал, слитый мир — в сейв и загрузка в лобби.
// J72 (PL18, SV17): видимость команд на карте (TeamsAgent) — локация и терминал в ShardStatus, видимые — клиентам шарда.
// J86 (SH46–SH53): разделение на станции (SplitAgent) — отметки из окна мода, сейв другой стороны новому хосту;
// обратное слияние (MergeAgent) — шард у станции закрывается в прибывший.
using System.Diagnostics;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using CampaignShards.Coordinator;

namespace CampaignShards;

public partial class Plugin
{
    private ShardAgent? agent;
    private TransferAgent? transfer;
    private SelfTest? selfTest;
    private EconomyAgent? economy;
    private WorldAgent? world;
    private EconomySelfTest? economyTest;
    private TerminalAgent? terminal;
    private StorageAgent? storage;
    private EventClaimAgent? claims;
    private TerminalSelfTest? terminalTest;
    private TeamsAgent? teams;
    private ColdSelfTest? coldTest;
    private SplitAgent? split;
    private MergeAgent? merge;
    private FinaleAgent? finale;
    private readonly TickMeter meter = new();

    /// <summary>Хук мода после шага игры — с замером его времени (метрика mod.ms_s, CLAUDE.md OP7).</summary>
    private void Hook(Action<float> update)
    {
        var timed = meter.Timed(update);
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(dt => timed(dt));
    }

    public partial void InitProjectSpecific()
    {
        HookService.RegisterHook<PluginOnPreUpdateDelegate>(_ => meter.Pre());
        agent = new ShardAgent();
        Hook(agent.Update);
        if (Tm.Sink is { } sink) { sink.Shard = "s" + agent.ShardId; }
        Log($"shard agent started: shard={agent.ShardId}, status every {ShardAgent.Period.TotalSeconds:0}s");
        Tm.Gauge("tick.target", () => 1.0 / Timing.Step);
        Tm.Gauge("players", () => GameMain.Server?.ConnectedClients.Count);
        Tm.Gauge("players.ping_max_ms", () => GameMain.Server?.ConnectedClients.Select(c => (double)c.Ping).DefaultIfEmpty(0).Max());
        Tm.Gauge("round.running", () => GameMain.GameSession?.IsRunning == true ? 1 : 0);

        transfer = new TransferAgent(agent.ShardId);
        var t = transfer;
        GameNetwork.RegisterHandler<NetworkHeaders, ShardFrameNet>(NetworkHeaders.ShardFrame, t.OnFrame);
        Hook(_ => t.Update());
        HookService.RegisterHook<PluginClientJoinedRoundDelegate>(c =>
        {
            // J51: права выдаёт ваниль (хост или Data/clientpermissions.xml от ShardLauncher --lan); список команд плагину
            // не виден (Client.PermittedConsoleCommands — internal), поэтому в лог — флаги прав.
            Log($"{c.Name} joined the round, permissions: {c.Permissions}");
            t.OnClientJoinedRound(c);
        });
        // J90 (PE28–PE30, PE33): просьба ждёт сейва источника; «Уйти сейчас» — на аванпосте; бот — в резерв другой команды.
        GameNetwork.RegisterHandler<NetworkHeaders, TransferRequestNet>(NetworkHeaders.TransferRequest, (req, client) =>
            Log($"{client.Name} asked to move to shard {req.ToShard}: {t.Request(client, req.ToShard)}"));
        GameNetwork.RegisterHandler<NetworkHeaders, TransferRequestNet>(NetworkHeaders.TransferLeaveNow, (req, client) =>
            Log($"{client.Name} leaves now for shard {req.ToShard}: {t.LeaveNow(client, req.ToShard)}"));
        GameNetwork.RegisterHandler<NetworkHeaders, TransferBotNet>(NetworkHeaders.TransferBotReserve, (req, client) =>
            Log($"{client.Name}: bot {req.BotId} to the reserve of shard {req.ToShard}: {t.ReserveBot(client, req.BotId, req.ToShard)}"));
        // J105 (PE39–PE41): ответ на окно «ваш персонаж в другом шарде».
        GameNetwork.RegisterHandler<NetworkHeaders, ArrivalAnswerNet>(NetworkHeaders.ArrivalAnswer, t.OnArrivalAnswer);
        DebugConsole.RegisterCommand("shards_transfer", "shards_transfer [account or name] [shard]: move a player's character to another shard (server console).",
            CommandFlags.None, args => TransferCommand(t, args));

        economy = new EconomyAgent();
        var e = economy;
        // J68: мир и экономика — один хук на вид: порядок хуков одного вида не задан (EN168), а миру нужен раунд экономики
        // до её прибавки на сейве и своя карта до журнала.
        world = new WorldAgent { ToHost = e.SendToHost, CurrentRound = () => e.CurrentRound, EconomyLoading = () => e.LoadPending };
        var w = world;
        HookService.RegisterHook<PluginCampaignLoadDelegate>((mode, el, settings) =>
        {
            w.OnCampaignLoad(mode, el, settings);
            e.OnCampaignLoad(mode, el, settings);
            t.OnCampaignLoaded(); // J90: ушедший перед сейвом, которого не было, — назад из загруженного сейва
        });
        HookService.RegisterHook<PluginCampaignSaveDelegate>((mode, el) =>
        {
            w.OnCampaignSave(mode, el);
            e.OnCampaignSave(mode, el);
            t.OnCampaignSave(); // J76: решённые переносы осели в сейве
        });
        HookService.RegisterHook<PluginRoundEndedDelegate>(session =>
        {
            t.OnRoundEnded(); // J90: уход перед сейвом (до SavePlayers); порядок хуков одного вида не задан (EN168) — один хук
            w.OnRoundEnded(session);
        });
        e.WorldSink = w.OnHostFrame;
        e.BankShifted += w.OnBankShift;
        e.RepShifted += w.OnRepShift;
        Hook(_ => w.Update());
        Hook(_ => e.Update());
        GameNetwork.RegisterHandler<NetworkHeaders, EconomyFrameNet>(NetworkHeaders.Economy, e.OnFrame);
        GameNetwork.RegisterHandler<NetworkHeaders, CampaignProofNet>(NetworkHeaders.CampaignProof, e.OnProofRequest);
        // J104 (KO63, PE38): ключ канала прямого IP — только клиенту-хосту; точки входа других шардов — от него же.
        GameNetwork.RegisterHandler<NetworkHeaders, ChannelKeyNet>(NetworkHeaders.ChannelKey, (k, c) => ServerJoins.OnChannelKey(k, c, () => e.Key));
        GameNetwork.RegisterHandler<NetworkHeaders, JoinsNet>(NetworkHeaders.Joins, ServerJoins.OnFrame);
        // J109 (PE48): другие шарды кампании (имя, игроки, локация) — от клиента-хоста; игрокам — в TransferStatusNet.
        GameNetwork.RegisterHandler<NetworkHeaders, JoinsNet>(NetworkHeaders.ShardCards, ServerJoins.OnCards);
        agent.Campaign = () => e.Key?.Fingerprint ?? 0;
        t.Campaign = () => e.Key?.Fingerprint ?? 0; // J76: восстановление переноса после падения — только в той же кампании
        // J58: «<подлодка> 0001» в браузере серверов; J59: метка отпечатка кампании в сообщении сервера.
        var serverName = new ServerNameAgent(agent.ShardId, () => e.Key?.Fingerprint ?? 0);
        Hook(serverName.Update);

        terminal = new TerminalAgent { ToHost = e.SendToHost };
        var term = terminal;
        e.TerminalSink = term.OnHostFrame;
        // Q56: что показано на терминалах — в сейв рядом с экранами (порядок с хуками экономики не важен: элементы разные).
        HookService.RegisterHook<PluginCampaignLoadDelegate>((mode, el, settings) => term.OnCampaignLoad(el.TryUnwrap(out var x) ? x : null));
        HookService.RegisterHook<PluginCampaignSaveDelegate>((mode, el) => { if (mode == e.Campaign) { term.OnCampaignSave(el); } });
        Hook(_ => term.Update());
        Tm.Gauge("term.inbox", () => term.Inbox.Count);
        // J95 (SH62): общие хранилища аванпоста игроков — операции журнала через хоста, как строки терминала.
        storage = new StorageAgent(agent.ShardId) { ToHost = e.SendToHost };
        var st = storage;
        e.StorageSink = st.OnHostFrame;
        Hook(_ => st.Update());
        Tm.Gauge("storage.items", () => st.Items);
        // J96 (Q38): неповторяемые события — заявка первого завершившего, у остальных — в ванильный LevelData.
        claims = new EventClaimAgent { ToHost = e.SendToHost };
        var ec = claims;
        e.ClaimSink = ec.OnHostFrame;
        HookService.RegisterHook<PluginCampaignLoadDelegate>((mode, el, settings) => ec.OnCampaignLoad(el.TryUnwrap(out var x) ? x : null));
        HookService.RegisterHook<PluginCampaignSaveDelegate>((mode, el) => { if (mode == e.Campaign) { ec.OnCampaignSave(el); } });
        Hook(_ => ec.Update());
        // J72 (SV17): видимость команд на карте — флаг терминала в Heartbeat, список видимых — клиентам шарда.
        agent.Terminal = () => term.HasWorking;
        teams = new TeamsAgent(agent.ShardId, () => term.HasWorking);
        var tm = teams;
        GameNetwork.RegisterHandler<NetworkHeaders, TeamsNet>(NetworkHeaders.Teams, tm.OnFrame);
        Hook(_ => tm.Update());

        // J86 (SH46–SH53): разделение на станции. Миру — не применять в окне, которое держит разделение.
        split = new SplitAgent(agent.ShardId) { KnownShards = () => tm.Known.Select(k => k.Shard) };
        var sp = split;
        // SH50: обратное слияние — шард, пришедший к станции, принимает стоящий у неё; кадры ShardMerge — тем же каналом, что перенос.
        var ag = agent;
        // Закрытый шард — сразу «холодный» (статус хосту раньше кадра Leave): пул не раздают ему обратно (J86).
        merge = new MergeAgent(agent.ShardId, t, w)
        {
            Known = () => tm.Known,
            Leave = () => { ag.SendNow(); e.SendToHost(new EconomyFrame(EconomyKind.Leave)); },
        };
        var mg = merge;
        agent.Closed = () => mg.Closed;
        t.MergeFrames = mg.OnFrame;
        HookService.RegisterHook<PluginCampaignLoadDelegate>((mode, _, _) => mg.OnCampaignLoad(mode));
        Hook(_ => mg.Update());
        // SH51–SH52: финал на одном шарде — сброс у всех (ванильный EndCampaign на границе раунда; холодный — при подъёме).
        finale = new FinaleAgent(w) { ToHost = e.SendToHost, Hold = () => sp.Pending || mg.Pending };
        var fin = finale;
        e.FinaleSink = fin.OnHostFrame;
        HookService.RegisterHook<PluginCampaignLoadDelegate>((mode, _, _) => fin.OnCampaignLoad(mode));
        HookService.RegisterHook<PluginCampaignEndDelegate>(fin.OnCampaignEnd);
        Hook(_ => fin.Update());
        w.Hold = () => sp.Pending || mg.Pending || fin.Pending;
        HookService.RegisterHook<PluginCampaignLoadDelegate>((mode, _, _) => sp.OnCampaignLoad(mode));
        GameNetwork.RegisterHandler<NetworkHeaders, SplitMarkNet>(NetworkHeaders.SplitMark, sp.OnMark);
        GameNetwork.RegisterHandler<NetworkHeaders, SplitAckNet>(NetworkHeaders.SplitAck, sp.OnAck);
        Hook(_ => sp.Update());

        if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_STORAGE") == "1" && Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_BUS") is { Length: > 0 } sbus)
        {
            var stt = new StorageSelfTest(e, st, agent.ShardId, sbus);
            Hook(_ => stt.Update());
        }
        else if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_TERMINAL") == "1" && Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_BUS") is { Length: > 0 } tbus)
        {
            terminalTest = new TerminalSelfTest(e, term, tm, agent.ShardId, tbus);
            var tt = terminalTest;
            Hook(_ => tt.Update());
        }
        else if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_COLD") is "new" or "load" && Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_BUS") is { Length: > 0 } cbus)
        {
            coldTest = new ColdSelfTest(e, term, w, agent.ShardId, cbus, load: Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_COLD") == "load", sp, mg, fin);
            var ct = coldTest;
            Hook(_ => ct.Update());
        }
        else if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_ECONOMY") == "1" && Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_BUS") is { Length: > 0 } ebus)
        {
            economyTest = new EconomySelfTest(e, agent.ShardId, ebus);
            var et = economyTest;
            Hook(_ => et.Update());
        }
        else if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_SELFTEST") is { } selfTestMode && selfTestMode is "1" or "now" or "crash" or "recover")
        {
            selfTest = new SelfTest(t, selfTestMode);
            Hook(_ => selfTest.Update());
        }
        else if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_AUTOSTART") is { Length: > 0 } autostart)
        {
            var starter = new RoundStarter(waitForClient: autostart == "client");
            Hook(_ => starter.Update());
        }

        // Последним: конец шага — длительность шага и выборка метрик раз в период.
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(_ =>
        {
            meter.Post();
            Tm.Sink?.Tick();
        });
        DebugConsole.RegisterCommand("shards_log", "shards_log [on|off]: verbose mod log (every heartbeat and bus frame) on or off; without an argument — where the log and metrics are.",
            CommandFlags.None, args => Log(TelemetrySetup.LogCommand(args)),
            (client, _, args) => Reply(client, [TelemetrySetup.LogCommand(args)]));
        DebugConsole.RegisterCommand("shards_metrics", "shards_metrics: mod metrics of this shard right now (last sample).",
            CommandFlags.None, _ => TelemetrySetup.Summary().ForEach(Log),
            (client, _, _) => Reply(client, TelemetrySetup.Summary()));
        // J52: двойники команд только клиента — имя попадает в права хоста и в givecommandperm (ModCommands).
        foreach (string name in ModCommands.ClientOnly)
        {
            DebugConsole.RegisterCommand(name, $"{name}: client command of the mod (runs in the game console F3 of a client).",
                CommandFlags.None, _ => Log(ModCommands.TwinReply(name)),
                (client, _, _) => Reply(client, [ModCommands.TwinReply(name)]));
        }
    }

    /// <summary>Ответ клиенту, который ввёл команду у себя (ваниль переслала её серверу): строки — в его консоль.</summary>
    private static void Reply(Client client, List<string> lines)
    {
        foreach (string line in lines) { GameMain.Server?.SendConsoleMessage(line, client); }
    }

    /// <summary>Ручной вызов того же API, что позовёт дверь PE7: TransferManager.Begin(персонаж, шард).</summary>
    private static void TransferCommand(TransferAgent t, string[] args)
    {
        string? account = null;
        string shardArg = args.LastOrDefault() ?? "";
        if (args.Length == 2)
        {
            account = GameMain.Server?.ConnectedClients
                .FirstOrDefault(c => TransferAgent.KeyOf(c) == args[0] || c.Name.Equals(args[0], StringComparison.OrdinalIgnoreCase)) is { } c
                ? TransferAgent.KeyOf(c) : args[0];
        }
        if (account is null || !ushort.TryParse(shardArg, out ushort shard))
        {
            Log("usage: shards_transfer [account or name] [shard]");
            return;
        }
        var start = t.Manager.Begin(account, shard, t.Now);
        Log(start.Ok ? $"transfer started: {start.Transfer}" : $"transfer refused: {start.Error}");
    }

    public partial void DisposeProjectSpecific()
    {
        DebugConsole.DeregisterCommand("shards_transfer");
        DebugConsole.DeregisterCommand("shards_log");
        DebugConsole.DeregisterCommand("shards_metrics");
        foreach (string name in ModCommands.ClientOnly) { DebugConsole.DeregisterCommand(name); }

        agent = null;
        transfer = null;
        selfTest = null;
        economy = null;
        economyTest = null;
        terminal = null;
        terminalTest = null;
        teams = null;
    }
}

internal sealed class ShardAgent
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Номер шарда. Этап 2: из переменной среды CAMPAIGNSHARDS_SHARD_ID (её ставит tools/ShardLauncher), иначе 1.
    /// Кто выдаёт номер в настоящей кампании — журнал координатора, следующий этап.
    /// </summary>
    public readonly ushort ShardId =
        ushort.TryParse(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_SHARD_ID"), out ushort id) ? id : (ushort)1;

    /// <summary>Отпечаток кампании шарда для клиентов (KO39); 0 — кампании нет.</summary>
    public Func<ulong> Campaign { get; set; } = () => 0;

    /// <summary>Есть исправный включённый терминал дальней связи (J72, SV17) — в Heartbeat для видимости на карте.</summary>
    public Func<bool> Terminal { get; set; } = () => false;

    /// <summary>Шард закрыт слиянием (SH50): его кампания идёт в другом шарде — «холодный», пока игроки переходят (J86).</summary>
    public Func<bool> Closed { get; set; } = () => false;

    private readonly Process process = Process.GetCurrentProcess();
    private double sinceLast;
    private TimeSpan lastCpu = Process.GetCurrentProcess().TotalProcessorTime;
    private DateTime lastWall = DateTime.UtcNow;

    public void Update(float deltaTime)
    {
        sinceLast += deltaTime;
        if (sinceLast < Period.TotalSeconds) { return; }
        SendNow();
    }

    /// <summary>Статус хосту сейчас, не дожидаясь периода (перед кадром, который от него зависит).</summary>
    public void SendNow()
    {
        sinceLast = 0;
        var status = Collect();
        Plugin.Log($"shard status -> host client: {status.ToHeartbeat(0, 0)}");
        Plugin.GameNetwork.Broadcast(NetworkHeaders.ShardStatus, status);
    }

    private ShardStatusNet Collect()
    {
        int players = GameMain.Server?.ConnectedClients.Count ?? 0;
        // SH6: горячий — есть игроки; тёплый — процесс есть, игроков нет.
        var state = Closed() ? ShardState.Cold : players > 0 ? ShardState.Hot : ShardState.Warm;
        var map = GameMain.GameSession?.Campaign?.Map;
        string location = map?.CurrentLocation?.DisplayName.Value ?? "";
        // J72 (SV17): номер локации в Map.Locations — у шардов кампании одна карта; по нему клиент рисует чужую команду.
        int locationIndex = map?.CurrentLocationIndex ?? -1;
        // J109 (PE48): имя сервера (как в списке серверов) и кто играет — строкой окна мода у игроков других шардов.
        string names = string.Join("\n", (GameMain.Server?.ConnectedClients ?? []).Select(c => c.Name).Take(HeartbeatBody.MaxPlayerNames));
        return new ShardStatusNet(ShardId, (byte)state, (ushort)Math.Min(players, ushort.MaxValue), location, CpuPercent(), Campaign(),
            locationIndex, Terminal(), string.Join(ShardStatusNet.JoinSeparator, ServerJoins.Own()), GameMain.Server?.ServerName ?? "", names);
    }

    private byte CpuPercent()
    {
        process.Refresh();
        TimeSpan cpu = process.TotalProcessorTime;
        DateTime now = DateTime.UtcNow;
        double wall = (now - lastWall).TotalSeconds * Environment.ProcessorCount;
        double pct = wall > 0 ? (cpu - lastCpu).TotalSeconds / wall * 100 : 0;
        lastCpu = cpu;
        lastWall = now;
        return (byte)Math.Clamp(pct, 0, 100);
    }
}
