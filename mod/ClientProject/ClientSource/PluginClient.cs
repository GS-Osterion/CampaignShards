// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Клиентская часть: узел координатора у каждого игрока (docs/протокол.md п.1 ★A, CLAUDE.md KO10).
// Хост шарда берёт состояние от своей серверной части (IGameNetwork) и рассылает Heartbeat другим шардам по Steam relay.
// Этап 3: хост — туннель кадров Transfer* между своим сервером и другими шардами; любой игрок — переподключение к цели
// переноса теми же шагами, что ванильный ConnectCommand (EN48, EN76), и замер времени перехода (PE9).
// Этап 4: журнал операций и общий кошелёк (EconomyClient) на том же узле; shards_bank — состояние журнала.
// J52: все команды F3 клиента — DoNotRelayToServer: с правом выполняются здесь; право на имя даёт двойник на сервере (ModCommands).
// Этап 5: строки терминала дальней связи — через тот же журнал; от сервера — кадр TerminalLine на экран (J48).
// J59 (KO39–KO42): узел — только в шарде с кампанией; отпечаток — из ShardStatus, ответы на вызов считает свой сервер (секрета
// у клиента не бывает); shards_find — живые хосты той же кампании по метке в сообщении сервера (Steam-лобби, как ванильный браузер).
// J60 (PL12): окно мода кнопкой в меню паузы (ModWindow) зовёт те же методы, что команды F3; строки — общая часть ModPanel.
// J72 (PL18, SV17): хост шлёт своему серверу другие шарды по Heartbeat; сервер отбирает видимых (терминал у обеих) — клиенты
// рисуют их на карте кампании (TeamsOnMap) и пишут в окне мода.
// J86 (SH46–SH53): разделение на станции — SplitClient (отметка, приём сейва новым хостом, переход к новому хосту).
// J109 (PE48, KO69, PE22): хост шарда поднимает узел сам и сам ищет другие хосты — запомненные адреса (PeerBook), ЛВС (Lidgren
// discovery), Steam-лобби кампании; отдаёт своему серверу карточки шардов (игрокам — список «Перейти»). Переход модом —
// переподключение и вход в идущий раунд без кнопки: ванильный SendJoinOngoingRequest(null), как ваниль сама при повторе старта
// раунда (gh:Barotrauma/BarotraumaClient/ClientSource/Networking/GameClient.cs:1936).
using System.Diagnostics;
using System.Security.Cryptography;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using CampaignShards.Coordinator;

namespace CampaignShards;

public partial class Plugin
{
    private ClientCoordinator? coordinator;
    private ModWindow? window;
    private SplitClient? split;

    public partial void InitProjectSpecific()
    {
        // J75 (SH45; Q69, Q72): сервер хоста упал с именем шарда и меткой в serversettings.xml -> вернуть до окна «Создать сервер».
        SettingsRestore.RecoverAfterCrash(ServerSettings.SettingsFile, SettingsRestore.MarkerFile, SettingsRestore.IsAlive, Log);
        coordinator = new ClientCoordinator();
        GameNetwork.RegisterHandler<NetworkHeaders, ShardStatusNet>(NetworkHeaders.ShardStatus, coordinator.OnShardStatus);
        GameNetwork.RegisterHandler<NetworkHeaders, ShardFrameNet>(NetworkHeaders.ShardFrame, coordinator.OnShardFrame);
        GameNetwork.RegisterHandler<NetworkHeaders, ReconnectNet>(NetworkHeaders.Reconnect, coordinator.OnReconnect);
        GameNetwork.RegisterHandler<NetworkHeaders, EconomyFrameNet>(NetworkHeaders.Economy, f => coordinator.Economy?.OnFrame(f));
        GameNetwork.RegisterHandler<NetworkHeaders, TerminalLineNet>(NetworkHeaders.TerminalLine, ShowTerminalLine);
        // J95 (SH62): вещь общего хранилища раньше взял другой экипаж — у вас она пропала; ванильное окно (ID9).
        GameNetwork.RegisterHandler<NetworkHeaders, StorageLostNet>(NetworkHeaders.StorageLost, lost =>
            new GUIMessageBox(TextManager.Get("campaignshards.storage.lost.title"),
                TextManager.GetWithVariables("campaignshards.storage.lost.text", ("[item]", lost.ItemName))));
        // J105 (PE39): ваш персонаж в другом шарде — ванильное окно выбора.
        GameNetwork.RegisterHandler<NetworkHeaders, ArrivalChoiceNet>(NetworkHeaders.ArrivalChoice, ArrivalClient.OnChoice);
        // J101 (Q107): сверка времени Windows выключена — один раз ванильное окно с советом.
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(ClockCheck.Update);
        GameNetwork.RegisterHandler<NetworkHeaders, CampaignProofNet>(NetworkHeaders.CampaignProof, coordinator.OnProof);
        GameNetwork.RegisterHandler<NetworkHeaders, TeamsNet>(NetworkHeaders.Teams, coordinator.OnTeams);
        GameNetwork.RegisterHandler<NetworkHeaders, ChannelKeyNet>(NetworkHeaders.ChannelKey, coordinator.OnChannelKey);
        // J72 (PL18, SV17): чужие команды на карте кампании — официальный хук отрисовки локации (Map.cs:1183), без Harmony.
        HookService.RegisterHook<PluginCampaignMapDrawLocationDelegate>(TeamsOnMap.Draw);
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(coordinator.Update);
        // Наблюдаемость клиента (J50): ванильный счётчик кадров, пинг до сервера, выборка метрик раз в период.
        Tm.Gauge("fps", () => GameMain.PerformanceCounter?.AverageFramesPerSecond);
        Tm.Gauge("server.ping_ms", () => GameMain.Client is { } c && c.Ping.TryUnwrap(out int p) ? p : null);
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(_ => Tm.Sink?.Tick());
        // J60: кнопка в ванильном меню паузы и окно мода — официальные хуки обновления и ESC, без Harmony (EN157–EN159).
        // J86 (SH47–SH53): разделение на станции — отметки в окне мода, сейв нового шарда новому хосту, остальным — куда идти.
        split = new SplitClient(coordinator);
        GameNetwork.RegisterHandler<NetworkHeaders, SplitStatusNet>(NetworkHeaders.SplitStatus, split.OnStatus);
        GameNetwork.RegisterHandler<NetworkHeaders, SplitSaveNet>(NetworkHeaders.SplitSave, split.OnSave);
        GameNetwork.RegisterHandler<NetworkHeaders, SplitLeaveNet>(NetworkHeaders.SplitLeave, split.OnLeave);
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(_ => split.Update());
        // J90 (PE28–PE33): просьба переноса ждёт сохранения источника, «Уйти сейчас», бот в резерв — из окна мода.
        var transfer = new TransferClient();
        GameNetwork.RegisterHandler<NetworkHeaders, TransferStatusNet>(NetworkHeaders.TransferStatus, transfer.OnStatus);
        window = new ModWindow(coordinator, split, transfer);
        coordinator.Reconnecting += window.Close;
        ModConfirm.ReopenWindow = window.Open;
        HookService.RegisterHook<PluginOnPostUpdateDelegate>(window.Update);
        HookService.RegisterHook<PluginHandleEscapeKeyDelegate>(window.OnEscape);
        DebugConsole.RegisterCommand("shards_log_client", "shards_log_client [on|off]: verbose log of the mod on this client (coordinator node, heartbeats, bus frames).",
            CommandFlags.DoNotRelayToServer, args => Log(TelemetrySetup.LogCommand(args)));
        DebugConsole.RegisterCommand("shards_metrics_client", "shards_metrics_client: mod metrics of this client right now (coordinator node, journal, bus).",
            CommandFlags.DoNotRelayToServer, _ => TelemetrySetup.Summary().ForEach(Log));
        DebugConsole.RegisterCommand("shards_connect", "shards_connect [steamid64|ip:port]: handshake with another shard host's coordinator node — over Steam P2P or direct IP (LAN, VPN).",
            CommandFlags.DoNotRelayToServer, coordinator.ConnectCommand);
        DebugConsole.RegisterCommand("shards_find", "shards_find [fingerprint]: live hosts of this campaign (or of the given 16-hex fingerprint) in the Steam server list.",
            CommandFlags.DoNotRelayToServer, coordinator.FindCommand);
        DebugConsole.RegisterCommand("shards_status", "shards_status: coordinator peers, handshakes and last heartbeats.",
            CommandFlags.DoNotRelayToServer, _ => coordinator.StatusLines().ForEach(Log));
        DebugConsole.RegisterCommand("shards_bank", "shards_bank: shared campaign bank — quotas of shards, reputation, journal (stage 4).",
            CommandFlags.DoNotRelayToServer, _ => coordinator.BankLines().ForEach(Log));
        DebugConsole.RegisterCommand("shards_transfer", "shards_transfer [shard]: move your character, with everything on it, to another shard (what the door will do).",
            CommandFlags.DoNotRelayToServer, ClientCoordinator.TransferCommand);
        DebugConsole.RegisterCommand("shards_window", "shards_window: open the mod window (the same as the button in the pause menu).",
            CommandFlags.DoNotRelayToServer, _ => window.Open());
    }

    /// <summary>Строка от сервера на экран терминала дальней связи: тот же ванильный signal_in, что у сервера (J48).</summary>
    private static void ShowTerminalLine(TerminalLineNet line)
    {
        if (Entity.FindEntityByID(line.ItemId) is Item item && LongRangeTerminal.Is(item)) { LongRangeTerminal.Show(item, line.Line); }
    }

    public partial void DisposeProjectSpecific()
    {
        DebugConsole.DeregisterCommand("shards_connect");
        DebugConsole.DeregisterCommand("shards_status");
        DebugConsole.DeregisterCommand("shards_find");
        DebugConsole.DeregisterCommand("shards_transfer");
        DebugConsole.DeregisterCommand("shards_bank");
        DebugConsole.DeregisterCommand("shards_log_client");
        DebugConsole.DeregisterCommand("shards_metrics_client");
        DebugConsole.DeregisterCommand("shards_window");
        window?.Close();
        ModConfirm.ReopenWindow = null;
        window = null;
        split = null;
        coordinator?.Dispose();
        coordinator = null;
    }
}

internal sealed class ClientCoordinator : IDisposable
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private CoordinatorNode? node;
    private MultiTransport? transport;
    private ShardStatusNet? lastStatus;
    private byte[]? channelKey;
    private object? channelKeyAskedOf;   // клиент (подключение), у чьего сервера ключ уже спрошен

    private ReconnectNet? pendingReconnect;
    private ServerCampaignProof? proof;
    private Task<List<FoundHost>>? finding;
    private ulong findingFor;
    private (Stopwatch Watch, ushort Shard)? arriving;
    // J109 (PE22): переподключились модом — войти в идущий раунд самим, пока срок не вышел.
    private TimeSpan? autoJoinUntil;
    private GameClient? autoJoinClient;   // J111: клиент переподключения модом — автовход только в него
    private TimeSpan nextAutoLink;
    private TimeSpan nextQuietFind;
    private bool quietFind;

    /// <summary>Модом начато переподключение (перенос, разделение): окна мода закрыть.</summary>
    public event Action? Reconnecting;

    public EconomyClient? Economy { get; private set; }

    /// <summary>Последнее состояние своего шарда от сервера (ShardStatus); null — не в шарде с модом.</summary>
    public ShardStatusNet? LastStatus => lastStatus;

    public CoordinatorNode? Node => node;

    /// <summary>Итог последнего shards_find: отпечаток, по которому искали, и найденные хосты (null — ещё не искали).</summary>
    public (ulong Fingerprint, List<FoundHost> Hosts)? Found { get; private set; }

    public bool Searching => finding is { IsCompleted: false };

    /// <summary>Хост шарда — тот, кто владеет сервером (listen-server) и получил его состояние (этап 2).</summary>
    public bool IsShardHost => GameMain.Client?.IsServerOwner == true && lastStatus is not null;

    public List<string> StatusLines() => ModPanel.Status(node);

    public List<string> BankLines() => Economy?.Status().ToList() ?? ["journal not started (use shards_connect)"];

    public void OnShardStatus(ShardStatusNet status)
    {
        lastStatus = status;
        // J104 (KO63): хост шарда просит у своего сервера ключ канала прямого IP — один раз за подключение.
        if (GameMain.Client is { IsServerOwner: true } gc && channelKeyAskedOf != gc && status.Campaign != 0)
        {
            channelKeyAskedOf = gc;
            Plugin.GameNetwork.Send(NetworkHeaders.ChannelKey, new ChannelKeyNet { Key = [] });
        }
        RememberOwnHost(status);
    }

    private object? hostRememberedOf;   // клиент (подключение), чей хост уже записан в PeerBook

    /// <summary>
    /// J111 (KO71): игрок шарда кампании запоминает хоста своего шарда — точка входа P2P «STEAM_1:…» = SteamID хоста = id его
    /// узла. Станет сам хостом (разделение SH53, свой сервер этой кампании) — его автосвязь (KO69) сразу наберёт прежнего хоста,
    /// и тот запомнит нового по рукопожатию: скрытым шардам не нужен ни список Steam, ни одна ЛВС. Раз за подключение.
    /// </summary>
    private void RememberOwnHost(ShardStatusNet status)
    {
        if (GameMain.Client is not { IsServerOwner: false } gc || hostRememberedOf == gc || status.Campaign == 0) { return; }
        hostRememberedOf = gc;
        foreach (string join in (status.Joins ?? "").Split(ShardStatusNet.JoinSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (JoinPoints.SteamIdOf(join) is not { } host) { continue; }
            if (PeerBook.Remember(PeerBookPath(status.Campaign), host, [NodeAddress.Steam(host)]))
            {
                Plugin.Log($"coordinator: remembered host {host} of shard {status.ShardId} (campaign {CampaignKey.Hex(status.Campaign)})");
            }
        }
    }

    /// <summary>Ключ канала прямого IP от своего сервера (только хосту шарда): узел уже есть — канал добавляется к нему.</summary>
    public void OnChannelKey(ChannelKeyNet reply)
    {
        if (reply.Key is not { Length: FrameSeal.KeyBytes } key)
        {
            Plugin.Log("direct IP channel: the server refused the channel key — Steam P2P only");
            return;
        }
        channelKey = key;
        if (transport is not null && node is not null) { AddDirectChannel(transport, node.Id); }
    }

    /// <summary>Канал прямого IP узла хоста (LidgrenChannel, J104): первым по предпочтению; не поднялся — Steam остаётся.</summary>
    private void AddDirectChannel(MultiTransport t, ulong self)
    {
        if (channelKey is null || t.Channels.Any(c => c.Kind == ChannelKind.Lidgren)) { return; }
        try
        {
            int port = int.TryParse(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_NET_PORT"), out int p) ? p : LidgrenChannel.DefaultPort;
            t.AddChannel(new LidgrenChannel(self, channelKey, port, Plugin.Log), 0);
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or PlatformNotSupportedException or Lidgren.Network.NetException)
        {
            Plugin.Log($"direct IP channel not started: {e.Message} — Steam P2P only");
            Tm.Warn("channel", "lidgren.start", ("error", e.Message));
        }
    }

    public void OnProof(CampaignProofNet reply) => proof?.OnReply(reply);

    private TimeSpan nextTeamsSend;

    /// <summary>Видимые команды других шардов от своего сервера (J72): у обеих команд терминал дальней связи.</summary>
    public List<TeamSighting> VisibleTeams { get; private set; } = [];

    public void OnTeams(TeamsNet frame)
    {
        try { VisibleTeams = TeamSighting.Decode(frame.Payload ?? []); }
        catch (MalformedFrameException e) { Plugin.Log($"drop teams frame: {e.Message}"); }
        TeamsOnMap.Visible = VisibleTeams;
    }

    /// <summary>Хост шарда: что узел знает о других шардах по Heartbeat — своему серверу, раз в период (J72).</summary>
    private void SendTeams()
    {
        if (node is null || !IsShardHost || clock.Elapsed < nextTeamsSend) { return; }
        nextTeamsSend = clock.Elapsed + TimeSpan.FromSeconds(2);
        var known = TeamSighting.FromPeers(node.Peers.Values, lastStatus?.ShardId ?? 0);
        Plugin.GameNetwork.Send(NetworkHeaders.Teams, new TeamsNet { Payload = TeamSighting.Encode(known) });
        // J104 (PE38): точки входа других шардов — серверу, чтобы переносить игрока тем же видом связи.
        var joins = JoinPoints.FromPeers(node.Peers.Values, lastStatus?.ShardId ?? 0);
        Plugin.GameNetwork.Send(NetworkHeaders.Joins, new JoinsNet { Payload = JoinPoints.Encode(joins) });
        // J109 (PE48): шарды кампании для окна мода игроков — имя сервера, кто играет, локация.
        var cards = ShardCard.FromPeers(node.Peers.Values, lastStatus?.ShardId ?? 0);
        Plugin.GameNetwork.Send(NetworkHeaders.ShardCards, new JoinsNet { Payload = ShardCard.Encode(cards) });
    }

    /// <summary>Файл запомненных хостов кампании (KO69): рядом с ванильными данными игры, Data/CampaignShards.</summary>
    private static string PeerBookPath(ulong campaign) => Path.Combine("Data", "CampaignShards", PeerBook.FileName(campaign));

    /// <summary>
    /// J109 (KO69): хост шарда сам поднимает узел и раз в период ищет другие хосты кампании — запомненные адреса, ЛВС, Steam-лобби;
    /// ручной shards_connect остаётся для чужой сети без Steam-лобби (приватный сервер за VPN — один раз, дальше адрес помнится).
    /// </summary>
    private void AutoLink()
    {
        if (!IsShardHost || lastStatus is not { Campaign: not 0 } st || clock.Elapsed < nextAutoLink) { return; }
        nextAutoLink = clock.Elapsed + TimeSpan.FromSeconds(30);
        if (!Steamworks.SteamClient.IsValid) { return; }
        if (node is null && EnsureNode() is null) { return; }
        bool lidgren = transport!.Channels.Any(c => c.Kind == ChannelKind.Lidgren);
        foreach (var (peer, address) in PeerBook.Load(PeerBookPath(st.Campaign)))
        {
            if (peer == node!.Id || (node.Peers.TryGetValue(peer, out var p) && p.Status is PeerStatus.Ready or PeerStatus.Connecting)) { continue; }
            if (address.Kind == ChannelKind.Steam) { node.Connect(peer); }
            else if (address.Kind == ChannelKind.Lidgren && lidgren) { node.ConnectAddress(address); }
        }
        foreach (var lan in transport.Channels.OfType<LidgrenChannel>()) { lan.DiscoverLan(); }
        // Steam-лобби — реже (до 10 запросов по 50, как ванильный браузер): раз в 2 мин.
        if (finding is null && clock.Elapsed >= nextQuietFind)
        {
            nextQuietFind = clock.Elapsed + TimeSpan.FromMinutes(2);
            quietFind = true;
            findingFor = st.Campaign;
            finding = FindHosts(st.Campaign);
        }
    }

    /// <summary>Хост связался с другим хостом — запомнить его адреса для следующего запуска (KO69).</summary>
    private void OnPeerReady(PeerInfo peer, TimeSpan now)
    {
        if (transport is null || lastStatus is not { Campaign: not 0 } st || peer.Hello is not { Role: NodeRole.ShardHost }) { return; }
        var addresses = transport.KnownOf(peer.Id).Append(NodeAddress.Steam(peer.Id));
        if (PeerBook.Remember(PeerBookPath(st.Campaign), peer.Id, addresses)) { Plugin.Log($"coordinator: remembered host {peer.Id} of campaign {CampaignKey.Hex(st.Campaign)}"); }
    }

    /// <summary>
    /// J109 (PE22): после переподключения модом — в идущий раунд без кнопки «Присоединиться», когда сейв кампании уже пришёл
    /// (иначе ваниль сама покажет «идёт передача сейва»); окно выбора персонажа (ArrivalClient) открыто — ждём ответа игрока.
    /// </summary>
    private void AutoJoin()
    {
        if (autoJoinUntil is not { } until) { return; }
        // J111 (Q120): подключение модом закончилось (отмена в ванильном окне «Нужен пароль», неверный пароль, обрыв) —
        // автовход только в тот сервер, куда переподключали, не в следующий, куда игрок зайдёт сам.
        if (GameMain.Client is null || GameMain.Client != autoJoinClient)
        {
            autoJoinUntil = null;
            Plugin.Log("transfer: the reconnect was left (password cancelled or disconnected) — no auto join; the character waits on the target shard");
            return;
        }
        if (clock.Elapsed > until) { autoJoinUntil = null; Plugin.Log("transfer: auto join timed out — use the vanilla Join button"); return; }
        if (GameMain.Client is not { GameStarted: true } c || Screen.Selected != GameMain.NetLobbyScreen || Character.Controlled is not null || ArrivalClient.Open) { return; }
        if (GameMain.GameSession?.GameMode is MultiPlayerCampaign mp && mp.PendingSaveID != mp.LastSaveID) { return; }
        autoJoinUntil = null;
        Plugin.Log("transfer: joining the running round");
        c.SendJoinOngoingRequest(null);
    }

    /// <summary>
    /// Живые хосты кампании (KO42): Steam-лобби listen-серверов в режиме кампании — так их берёт ванильный браузер
    /// (SteamP2PServerProvider: до 10 запросов по 50, EN155); своя кампания — метка «[CampaignShards …]» в сообщении сервера.
    /// </summary>
    public void FindCommand(string[] args) => Find(ModPanel.FindFingerprint(args, lastStatus?.Campaign ?? 0));

    public void Find(ulong fp)
    {
        if (fp == 0)
        {
            Plugin.Log("usage: shards_find [fingerprint] — or join a shard of the campaign first");
            return;
        }
        if (!Steamworks.SteamClient.IsValid) { Plugin.Log("shards_find: Steam is not running"); return; }
        if (finding is { IsCompleted: false }) { Plugin.Log("shards_find: still searching"); return; }
        Plugin.Log($"shards_find: searching the Steam server list for campaign {CampaignKey.Hex(fp)}...");
        findingFor = fp;
        finding = FindHosts(fp);
    }

    private static async Task<List<FoundHost>> FindHosts(ulong fp)
    {
        var found = new List<FoundHost>();
        var seen = new HashSet<string>();
        var query = Steamworks.SteamMatchmaking.CreateLobbyQuery()
            .FilterDistanceWorldwide()
            .WithKeyValue("gamemode", "multiplayercampaign")
            .WithMaxResults(50);
        for (int request = 0; request < 10; request++)
        {
            var lobbies = await query.RequestAsync();
            if (lobbies is null || lobbies.Length == 0) { break; }
            foreach (var lobby in lobbies)
            {
                string owner = lobby.GetData("lobbyowner") ?? "";
                query = query.WithoutKeyValue("lobbyowner", owner);
                if (!seen.Add(owner) || CampaignTag.Parse(lobby.GetData("message")) != fp) { continue; }
                string id = SteamId.Parse(owner).TryUnwrap(out var sid) ? sid.Value.ToString() : owner;
                found.Add(new FoundHost(lobby.GetData("servername") ?? "", id, lobby.GetData("playercount") ?? "?", lobby.GetData("maxplayers") ?? "?"));
            }
        }
        return found;
    }

    public static void TransferCommand(string[] args)
    {
        if (args.Length != 1 || !ModPanel.TryParseShard(args[0], out ushort shard))
        {
            Plugin.Log("usage: shards_transfer [shard]");
            return;
        }
        Transfer(shard);
    }

    public static void Transfer(ushort shard)
    {
        if (GameMain.Client is null)
        {
            Plugin.Log("shards_transfer: not connected to a shard");
            return;
        }
        Plugin.GameNetwork.Send(NetworkHeaders.TransferRequest, new TransferRequestNet(shard));
        Plugin.Log($"asked the server to move your character to shard {shard}");
    }

    /// <summary>Сервер -> хост: переслать тело другому шарду (Shard = кому, 0 = всем).</summary>
    public void OnShardFrame(ShardFrameNet frame)
    {
        if (node is null || node.Config.Self.Role != NodeRole.ShardHost)
        {
            Plugin.Log($"transfer frame {(MsgType)frame.Type} -> shard {frame.Shard}: this client is not a running shard host (shards_connect), dropped");
            return;
        }
        node.SendToShard(frame.Shard, (MsgType)frame.Type, frame.Payload ?? []);
    }

    /// <summary>Сервер: перенос состоялся. Переподключаться — вне обработчика сообщения, на следующем кадре.</summary>
    public void OnReconnect(ReconnectNet target)
    {
        Plugin.Log($"transfer committed: reconnecting to shard {target.ToShard} at {target.Endpoint}");
        pendingReconnect = target;
    }

    public void Update(float deltaTime)
    {
        if (finding is { IsCompleted: true } quiet && quietFind)
        {
            // J109 (KO69): тихий поиск хостов — найденные хосты кампании сразу в рукопожатие, без строк shards_find.
            finding = null;
            quietFind = false;
            if (quiet.IsCompletedSuccessfully && node is not null)
            {
                foreach (ulong id in quiet.Result.Select(h => h.SteamId ?? 0).Where(id => id != 0 && id != node.Id))
                {
                    if (node.Peers.TryGetValue(id, out var p) && p.Status is PeerStatus.Ready or PeerStatus.Connecting) { continue; }
                    Plugin.Log($"coordinator: host {id} of this campaign found in the Steam server list — handshake");
                    node.Connect(id);
                }
            }
        }
        else if (finding is { IsCompleted: true } f)
        {
            finding = null;
            if (f.IsCompletedSuccessfully)
            {
                Found = (findingFor, f.Result);
                Plugin.Log(f.Result.Count == 0 ? "shards_find: no live hosts of this campaign found" : $"shards_find: {f.Result.Count} live host(s) of this campaign:");
                f.Result.ForEach(h => Plugin.Log(h.Line));
            }
            else { Plugin.Log($"shards_find: Steam query failed: {f.Exception?.GetBaseException().Message}"); }
        }
        proof?.Tick(clock.Elapsed);
        node?.Tick(clock.Elapsed);
        Economy?.Tick(clock.Elapsed);
        AutoLink();
        SendTeams();
        AutoJoin();
        if (pendingReconnect is { } target)
        {
            pendingReconnect = null;
            Reconnect(target);
        }
        if (arriving is { } a && Character.Controlled is { Removed: false })
        {
            // PE9: от команды «переподключиться» до управления персонажем в шарде-цели.
            Plugin.Log(FormattableString.Invariant($"transfer arrival: in control of '{Character.Controlled.Name}' on shard {a.Shard} after {a.Watch.Elapsed.TotalSeconds:0.0} s"));
            Tm.Info("transfer", "arrival.control", ("shard", a.Shard), ("name", Character.Controlled.Name), ("ms", a.Watch.Elapsed.TotalMilliseconds));
            Tm.Observe("transfer.arrival_ms", a.Watch.Elapsed.TotalMilliseconds);
            arriving = null;
        }
    }

    /// <summary>
    /// Шаги ванильной обработки ConnectCommand (gh:Barotrauma/BarotraumaClient/ClientSource/GameMain.cs:823–861):
    /// Quit, Client = null, главное меню, new GameClient(имя, адрес, имя сервера, без ключа владельца).
    /// Сам ConnectCommand и GameMain.ConnectCommand — internal, плагину недоступны (EN76).
    /// </summary>
    private void Reconnect(ReconnectNet target)
    {
        if (!Endpoint.Parse(target.Endpoint).TryUnwrap(out var endpoint))
        {
            Plugin.Log($"transfer: cannot parse endpoint '{target.Endpoint}', join shard {target.ToShard} manually");
            return;
        }
        string name = GameMain.Client?.Name ?? "";
        Reconnecting?.Invoke();
        GameMain.Client?.Quit();
        GameMain.Client = null;
        GameMain.MainMenuScreen.Select();
        // J110: имя сервера на ванильном экране подключения — имя сервера шарда (как в окне мода), не служебная строка.
        string serverName = string.IsNullOrEmpty(target.ServerName) ? TransferClient.Title(target.ToShard) : target.ServerName;
        GameMain.Client = new GameClient(name, endpoint, serverName, Option<int>.None());
        arriving = (Stopwatch.StartNew(), target.ToShard);
        autoJoinUntil = clock.Elapsed + TimeSpan.FromMinutes(3);
        autoJoinClient = GameMain.Client;
    }

    public void ConnectCommand(string[] args)
    {
        if (args.Length != 1 || !NodeAddress.TryParse(args[0], out NodeAddress address))
        {
            Plugin.Log("usage: shards_connect [steamid64|ip:port]");
            return;
        }
        if (address.Kind == ChannelKind.Steam && ulong.TryParse(address.Value, out ulong peer)) { Connect(peer); }
        else if (EnsureNode() is { } n) { n.ConnectAddress(address); }
    }

    public void Connect(ulong peer)
    {
        if (EnsureNode() is { } n) { n.Connect(peer); }
    }

    private CoordinatorNode? EnsureNode()
    {
        if (node is not null) { return node; }
        if (!Steamworks.SteamClient.IsValid)
        {
            Plugin.Log("Steam is not running: coordinator needs Steam relay (docs/протокол.md 1A)");
            return null;
        }

        // J59: узел — только в шарде кампании: отпечаток кампании приходит в ShardStatus, ответы на вызов считает этот сервер.
        if (lastStatus is not { Campaign: not 0 } status)
        {
            Plugin.Log("coordinator: join a shard with a campaign first — the node takes the campaign fingerprint and its proofs from that server (KO41)");
            return null;
        }
        // Этап 2: роль задаётся при запуске узла. Хост шарда — тот, кто владеет сервером (listen-server) и получил его состояние.
        bool host = IsShardHost;
        var self = new HelloBody(
            GameVersion: GameMain.Version.ToString(),
            ModVersion: Plugin.ModVersion,
            PluginHash: PluginHash(),
            ContentHashes: ContentPackageManager.EnabledPackages.All
                .Where(p => p.HasMultiplayerSyncedContent)
                .Select(p => p.Hash.StringRepresentation)
                .ToArray(),
            Role: host ? NodeRole.ShardHost : NodeRole.Player,
            ShardId: host ? lastStatus!.Value.ShardId : (ushort)0);

        var steam = new SteamChannel();
        transport = new MultiTransport(steam.LocalId, [steam], () => clock.Elapsed, Plugin.Log);
        if (host) { AddDirectChannel(transport, steam.LocalId); }
        ulong epoch = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Tm.Sink is { } sink) { sink.Node = "p" + transport.LocalId; sink.Shard = host ? "s" + lastStatus!.Value.ShardId : "-"; }
        proof = new ServerCampaignProof(status.Campaign);
        node = new CoordinatorNode(new NodeConfig { Proof = proof, Self = self, SeqEpoch = epoch, LinkNeighbours = host }, transport, Plugin.Log)
        {
            HeartbeatSource = () => lastStatus?.ToHeartbeat(pingMs: 0, uploadBytesPerSec: 0),
            // Хост: тело Transfer* от другого шарда — своей серверной части (туннель ★A).
            TransferSink = host
                ? (fromShard, fromPeer, type, payload) => Plugin.GameNetwork.Send(NetworkHeaders.ShardFrame,
                    new ShardFrameNet { Shard = fromShard, Peer = fromPeer, Type = (byte)type, Payload = payload })
                : null,
        };
        Economy = new EconomyClient(node, epoch, isHot: () => lastStatus is { State: (byte)ShardState.Hot });
        if (host) { node.PeerReady += OnPeerReady; }
        Plugin.Log($"coordinator node started: steamid={transport.LocalId} role={self.Role} shard={self.ShardId} campaign {CampaignKey.Hex(status.Campaign)} channels {string.Join(", ", transport.LocalAddresses)}");
        return node;
    }

    private static string PluginHash()
    {
        string path = typeof(Plugin).Assembly.Location;
        return string.IsNullOrEmpty(path) ? "" : Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path)));
    }

    public void Dispose() => transport?.Dispose();
}

/// <summary>
/// Ключ кампании у клиента (KO41): секрета нет — ответ на вызов считает сервер шарда, где сейв, по просьбе CampaignProof;
/// сервер отвечает, только если этот клиент сам доказывает или проверяет. Отпечаток — тот, с которым узел запущен.
/// </summary>
internal sealed class ServerCampaignProof(ulong fingerprint) : ICampaignProof
{
    /// <summary>Сервер не ответил (вышел, старый мод) — отказ через столько (KO53, Q73).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly PendingProofs pending = new(Timeout, Plugin.Log);

    public ulong Fingerprint => fingerprint;

    public void Mac(byte[] nonce, ulong prover, ulong verifier, Action<byte[]?> done)
    {
        if (GameMain.Client is null) { done(null); return; }
        uint id = pending.Add(done);
        Plugin.GameNetwork.Send(NetworkHeaders.CampaignProof, new CampaignProofNet { Id = id, Prover = prover, Verifier = verifier, Nonce = nonce, Mac = [] });
    }

    public void OnReply(CampaignProofNet reply) => pending.Complete(reply.Id, reply.Mac);

    public void Tick(TimeSpan now) => pending.Tick(now);
}
