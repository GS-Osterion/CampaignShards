// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Серверная часть переноса персонажа (CLAUDE.md PE10–PE14): игровая сторона IShardCharacters.
// Только ванильные вызовы, порядок — как у ванили:
//   снять    = new CharacterCampaignData(client).Save()        gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/CharacterCampaignData.cs:30, :185
//   убрать   = каждый предмет инвентаря и персонаж — в очередь удаления EntitySpawner (без выпадения из рук: Character.Remove
//              роняет HeldItems в мир, Despawn кладёт вещи в мешок — оба дали бы дюп; EN72)
//   создать  = последовательность старта раунда GameServer.cs:3118–3160 (Create, TeamID, client.Character, ApplyHealthData,
//              SpawnInventoryItems, ApplyOrderData, ApplyWalletData, GiveIdCardTags, LoadTalents, SetOwnerClient)
//              в хуке «клиент вошёл в раунд»; RespawnManager не нужен (PE5, EN75).
// Журнал переносов на диске (Q29, J76, PE23–PE26): campaignshards_transfers_s<шард>.xml рядом с serversettings.xml;
// после перезапуска процесса — Recover: «здесь» = ванильная версия из сейва, а нет её там — из пакета; «не здесь» = убрать
// то, что вернул сейв. Игрок — когда войдёт в раунд и только в той же кампании (отпечаток KO40); бот самотеста — сразу.
// J90 (PE28–PE33): перенос на сейве источника. Просьба посреди раунда ждёт сейва: ваниль перед сейвом конца раунда зовёт
// BeforeLevelLoading (CampaignMode.cs:653) или OnSaveAndQuit («сохранить и выйти», :1153) — взводим «сейв впереди»; уход — в
// хуке RoundEnded (конец EndRound, до SavePlayers и SaveGame: MultiPlayerCampaign.cs:386–440, GameServer.cs:3427–3431), так что
// сейв выходит уже без персонажа. Между раундами — уход сразу. «Уйти сейчас» на аванпосте — заморозка (как прежде), вещи,
// которых не было на последнем сейве, падают в мир источника. Боты идут за уходящим (BotFollows, SH54) и в резерв (PE33).
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

internal sealed class TransferAgent : IShardCharacters
{
    /// <summary>Ключ персонажа-бота самотеста (у бота нет клиента и AccountId).</summary>
    public const string BotPrefix = "bot:";

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly FileBusLink? bus;
    private readonly Dictionary<string, (Character Character, bool GodMode)> frozen = new();
    private readonly Dictionary<string, TransferRecord> arrivals = new();
    private readonly Dictionary<string, Character> bots = new();
    private readonly Dictionary<ushort, string> endpoints = new();
    /// <summary>Что сделать с персонажем после перезапуска (Recover), пока он не появился: запись и «здесь/не здесь».</summary>
    private readonly Dictionary<string, (TransferRecord T, bool Here)> recoveries = new();
    private bool campaignSaved;

    // ---- J90: перенос на сейве (PE28–PE30), боты за уходящим (PE32) и в резерв (PE33) ----
    /// <summary>Просьбы посреди раунда: аккаунт игрока -> шард; уйдёт перед сейвом конца раунда.</summary>
    private readonly Dictionary<string, ushort> pending = new();
    /// <summary>PE33: бот (CharacterInfo.ID) -> шард, в резерв экипажа которого он уйдёт на сейве.</summary>
    private readonly Dictionary<ushort, ushort> reserve = new();
    /// <summary>Ключи ботов, чей снимок сейчас идёт в резерв цели (IsOnReserveBench в пакете).</summary>
    private readonly HashSet<string> toReserve = new();
    /// <summary>PE30: что было при персонаже, когда он появился в раунде (из сейва или пакета), — это и уходит с «Уйти сейчас».</summary>
    private readonly Dictionary<Character, HashSet<Item>> savedItems = new();
    private readonly Dictionary<Client, TransferStatusNet> sentStatus = new();
    // J109: отказ на последнюю просьбу игрока (TransferRequest, LeaveNow) — ему в окно мода; ключ — аккаунт.
    private readonly Dictionary<string, string> answers = new();
    // J105 (PE39–PE41): вход игрока из списка серверов — где его персонаж.
    private readonly CharacterSeek seek;
    private readonly HashSet<string> ambiguousLogged = new();
    /// <summary>Шард входа: персонажа аккаунта вытягиваем сюда из шарда (значение); прибытие заменит свежего ванильного.</summary>
    private readonly Dictionary<string, ushort> pulls = new();
    /// <summary>Держатель: персонажа вытянул шард (значение), игрока здесь нет — уйдёт на сейве конца раунда (PE28).</summary>
    private readonly Dictionary<string, ushort> absent = new();
    /// <summary>Уход без переподключения игрока: вытянутый персонаж и половина обмена (игрок уже там, где нужно).</summary>
    private readonly HashSet<string> noReconnect = new();
    /// <summary>Держатель: Pull пришёл, пока аккаунт ещё в переносе (обмен: Pull обогнал Commit приходящего) — выполнить после.</summary>
    private readonly Dictionary<string, ushort> waitPull = new();
    private TimeSpan nextSeek;
    private CampaignMode? hooked;
    private bool hookedLevel, hookedQuit, saveAhead;
    private TimeSpan nextStatus;

    public TransferAgent(ushort shardId)
    {
        ShardId = shardId;
        seek = new CharacterSeek(shardId);
        ITransferLink link;
        string busDir = Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_BUS") ?? "";
        if (busDir.Length > 0)
        {
            bus = new FileBusLink(busDir, shardId, Plugin.Log);
            link = bus;
        }
        else
        {
            link = new OwnerTunnelLink();
        }
        // Рядом с ванильным serversettings.xml (каталог процесса, как заметка SettingsRestore; EN52); номер шарда в имени —
        // несколько шардов из одной папки игры не делят файл.
        Link = link;
        Store = new TransferFileStore(Path.GetFullPath($"campaignshards_transfers_s{shardId}.xml"), Plugin.Log);
        Manager = new TransferManager(shardId, this, link, Plugin.Log, store: Store);
        // Куда переподключать клиента, если шард не за Steam P2P (демо на одной машине): "1=127.0.0.1:27015;2=127.0.0.1:27016".
        foreach (string pair in (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_ENDPOINTS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            if (kv.Length == 2 && ushort.TryParse(kv[0], out ushort s)) { endpoints[s] = kv[1].Trim(); }
        }
        Plugin.Log($"transfer agent: shard={shardId}, link={(bus is null ? "owner client tunnel (Steam relay)" : "file bus " + busDir)}");
    }

    public ushort ShardId { get; }
    public TransferManager Manager { get; }
    public TimeSpan Now => clock.Elapsed;
    public string LinkName => bus is null ? "tunnel" : "bus";
    public TransferFileStore Store { get; }

    /// <summary>Канал к другим шардам (туннель хоста или шина самотеста) — им же ходит ShardMerge (SH50, J86).</summary>
    public ITransferLink Link { get; }

    /// <summary>Тело ShardMerge от шарда (обратное слияние, J86); прочие кадры — менеджеру переноса.</summary>
    public Action<ushort, byte[]>? MergeFrames { get; set; }

    private void Deliver(ushort fromShard, ulong fromPeer, MsgType type, byte[] payload)
    {
        if (type == MsgType.ShardMerge)
        {
            if (MergeFrames is { } merge) { merge(fromShard, payload); }
            else { Plugin.Log($"drop ShardMerge from shard {fromShard}: no merge agent"); }
            return;
        }
        if (type == MsgType.CharacterSeek) { OnSeek(fromShard, payload); return; }
        Manager.OnMessage(fromShard, fromPeer, type, payload, Now);
    }

    /// <summary>Отпечаток загруженной кампании (KO40); 0 — кампании нет.</summary>
    public Func<ulong> Campaign
    {
        get => Manager.Campaign;
        set => Manager.Campaign = value;
    }

    /// <summary>Персонаж создан в цели (для самотеста и замера).</summary>
    public event Action<TransferRecord, Character>? Spawned;

    public void Update()
    {
        bus?.Poll(Deliver);
        Manager.Tick(Now);
        if (campaignSaved)
        {
            // Хук сейва зовётся после записи данных персонажей (MultiPlayerCampaign.cs:1729–1742), такт спустя сейв на диске.
            campaignSaved = false;
            Manager.OnCampaignSaved(Now);
        }
        if (GameMain.GameSession?.IsRunning == true)
        {
            foreach (var (account, r) in recoveries.Where(kv => kv.Key.StartsWith(BotPrefix, StringComparison.Ordinal)).ToList())
            {
                recoveries.Remove(account);
                RecoverBot(r.T, r.Here);
            }
        }
        HookCampaign();
        TrackSavedItems();
        AskConnected();
        SendStatus();
    }

    /// <summary>
    /// Хук ванильного сейва кампании (PluginCampaignSaveDelegate): ушедшие перед ним (J90) — в журнал «сейв уже без них» сразу,
    /// решения по ним — такт спустя, когда файл сейва записан.
    /// </summary>
    public void OnCampaignSave()
    {
        Manager.OnCampaignSaving(Now);
        campaignSaved = true;
    }

    /// <summary>
    /// Хук загрузки кампании: ушедший перед сейвом, которого не было (ваниль кончила раунд без сейва и загрузила старый), —
    /// Abort, персонаж из загруженного сейва (J90). Просьбы прошлого раунда сгорели вместе с ним.
    /// </summary>
    public void OnCampaignLoaded()
    {
        saveAhead = false;
        hooked = null;
        savedItems.Clear();
        if (pending.Count + reserve.Count > 0) { Plugin.Log($"campaign loaded: {pending.Count} transfer requests and {reserve.Count} bot reserve requests dropped"); }
        pending.Clear();
        reserve.Clear();
        absent.Clear();
        waitPull.Clear();
        Manager.OnCampaignLoaded(Now);
    }

    // ---- J90: просьбы, сейв впереди, уход ---------------------------------------------------------------------------

    /// <summary>
    /// Просьба игрока (TransferRequest). 0 — отменить; посреди раунда — уйдёт перед сейвом конца раунда (PE29); между
    /// раундами — сразу (сейв свежий). Ответ — строка в лог.
    /// </summary>
    public string Request(Client client, ushort to)
    {
        string account = KeyOf(client);
        nextStatus = TimeSpan.Zero;
        if (to == 0)
        {
            seek.CancelSwap(account);
            seek.Arrived(account);
            answers.Remove(account);
            return pending.Remove(account, out ushort was) ? $"cancelled the transfer to shard {was}" : "no transfer to cancel";
        }
        // J109: переход — штатное действие игрока, не команда админа: права консоли не нужны, решает сервер — шард на связи?
        // J111 (Q121): и есть ли куда переподключить игрока — иначе отказ сразу, перенос не начинается.
        if (Refusal(client, to) is { } refused) { return refused; }
        answers.Remove(account);
        if (GameMain.GameSession?.IsRunning == true)
        {
            pending[account] = to;
            return $"will move to shard {to} right before the save at the end of the round";
        }
        var start = Manager.Begin(account, to, Now, TransferMode.Withdraw);
        return start.Ok ? $"moving now (between rounds): {start.Transfer}" : Answer(account, MoveRefusal.Failed, to, "refused: " + start.Error);
    }

    /// <summary>Проверка цели до переноса (MoveRefusal.Check): отказ — уже записан игроку в окно, строка — в лог; null — можно.</summary>
    private string? Refusal(Client client, ushort to)
    {
        string? code = MoveRefusal.Check(to, ShardId, ReadyShards().Contains(to), ServerJoins.Reachable(to, client, endpoints.ContainsKey));
        return code switch
        {
            null => null,
            MoveRefusal.Self => Answer(KeyOf(client), code, to, $"refused: bad target shard {to}"),
            MoveRefusal.Offline => Answer(KeyOf(client), code, to, $"refused: shard {to} is not connected to this shard"),
            _ => Answer(KeyOf(client), code, to, $"refused: shard {to} has no address for this player's kind of connection (Steam or direct IP)"),
        };
    }

    /// <summary>
    /// Отказ просьбе игрока: ему в окно мода (TransferStatusNet.Answer) — код отказа и шард (MoveRefusal), текст на языке
    /// игрока делает клиент (J110); в лог — английская строка, как прежде.
    /// </summary>
    private string Answer(string account, string code, ushort shard, string text)
    {
        answers[account] = MoveRefusal.Pack(code, shard);
        nextStatus = TimeSpan.Zero;
        return text;
    }

    /// <summary>PE33: бот — в резерв экипажа шарда to на сейве источника; право — как у ванильного резерва (ManageHires).</summary>
    public string ReserveBot(Client client, ushort botId, ushort to)
    {
        // Ваниль: CrewManager.ReadToggleReserveBenchMessage (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/CrewManager.cs:76).
        if (!CampaignMode.AllowedToManageCampaign(client, ClientPermissions.ManageHires))
        {
            return "refused: needs the ManageHires permission, as the vanilla reserve bench";
        }
        nextStatus = TimeSpan.Zero;
        if (to == 0) { return reserve.Remove(botId) ? $"bot {botId}: reserve transfer cancelled" : $"bot {botId}: nothing to cancel"; }
        if (to == ShardId) { return $"refused: this is shard {to}"; }
        if (GameMain.GameSession?.IsRunning != true) { return "refused: the round is not running (a bot leaves at the save at the end of the round)"; }
        if (LiveBot(botId) is not { } bot) { return $"refused: no living bot {botId} in the crew"; }
        reserve[botId] = to;
        return $"bot {bot.Name} will move to the reserve of shard {to} at the save at the end of the round";
    }

    /// <summary>Можно ли «Уйти сейчас» (PE30): раунд идёт, дружественный аванпост, живой свой персонаж. null — можно.</summary>
    public static string? CanLeaveNow(Client client) =>
        GameMain.GameSession?.IsRunning != true ? "the round is not running"
        : !Level.IsLoadedFriendlyOutpost ? "not at a friendly outpost"
        : client.Character is not { IsDead: false, Removed: false } ch || ch.Info != client.CharacterInfo ? "no living character of your own"
        : null;

    /// <summary>
    /// «Уйти сейчас» (PE30, J81): подобранное за раунд падает в мир источника, остальное уходит заморозкой, как прежде (PE17);
    /// раны и опыт — живые. Падение источника после ухода — копию из его сейва уберёт восстановление (PE24).
    /// </summary>
    public string LeaveNow(Client client, ushort to)
    {
        string account = KeyOf(client);
        if (CanLeaveNow(client) is { } why) { return Answer(account, MoveRefusal.LeaveNow, to, "refused: " + why); }
        if (Refusal(client, to) is { } refused) { return refused; }
        if (Manager.Transfers.Values.Any(t => t.Account == account && t.State is TransferState.Prepared or TransferState.Staged)) { return Answer(account, MoveRefusal.Busy, to, "refused: already in transfer"); }
        answers.Remove(account);
        Character ch = client.Character!;
        int dropped = DropUnsaved(ch);
        pending.Remove(account);
        nextStatus = TimeSpan.Zero;
        var start = Leave(account, ch, to, TransferMode.Freeze);
        return start.Ok ? $"{start.Transfer}: leaving now, {dropped} items picked up this round dropped here" : Answer(account, MoveRefusal.Failed, to, "refused: " + start.Error);
    }

    /// <summary>
    /// Хук RoundEnded (конец EndRound). Сейв впереди -> уходят все, кто просил (PE28): снимок и уход сейчас, сейв выйдет
    /// уже без них; Commit — после сейва (TransferManager.OnCampaignSaved). Сначала боты в резерв (PE33), потом игроки с ботами.
    /// </summary>
    public void OnRoundEnded()
    {
        if (!saveAhead) { return; }
        saveAhead = false;
        foreach (var (botId, to) in reserve.ToList())
        {
            reserve.Remove(botId);
            if (LiveBot(botId) is not { } bot) { Plugin.Log($"bot {botId}: reserve transfer to shard {to} dropped — no living bot at the end of the round"); continue; }
            string key = BotPrefix + bot.Name;
            RegisterBot(bot.Name, bot);
            toReserve.Add(key);
            var s = Manager.Begin(key, to, Now, TransferMode.AtSave);
            toReserve.Remove(key);
            Plugin.Log(s.Ok ? $"{bot.Name}: to the reserve of shard {to} at this save: {s.Transfer}" : $"{bot.Name}: reserve transfer refused: {s.Error}");
        }
        foreach (var (account, to) in pending.ToList())
        {
            pending.Remove(account);
            if (FindClient(account) is not { Character: { IsDead: false, Removed: false } ch })
            {
                Plugin.Log($"{account}: transfer to shard {to} at the save dropped — no living character at the end of the round");
                Tm.Warn("transfer", "atsave.dropped", ("to", to));
                SwapFailed(account, to);
                continue;
            }
            // J111 (Q121): за раунд цель могла пропасть или не сообщить адреса — отказ в окно, персонаж остаётся здесь.
            if (Refusal(FindClient(account)!, to) is { } refused)
            {
                Plugin.Log($"{account}: transfer to shard {to} at the save dropped — {refused}");
                Tm.Warn("transfer", "atsave.refused", ("to", to));
                SwapFailed(account, to);
                continue;
            }
            if (!Leave(account, ch, to, TransferMode.AtSave).Ok) { SwapFailed(account, to); }
        }
        // J105 (PE40): вытянутые другим шардом — тем же сейвом; вернувшийся сюда игрок уходит со своим живым персонажем.
        foreach (var (account, to) in absent.ToList())
        {
            absent.Remove(account);
            if (PlayerHere(account)) { RefusePull(account, to, SeekRefusal.Gone, "the player came back here before the end of the round"); continue; }
            if (HeldName(account) is null) { RefusePull(account, to, SeekRefusal.Gone, "no character of the player here at the end of the round"); continue; }
            noReconnect.Add(account);
            var s = Manager.Begin(account, to, Now, TransferMode.AtSave);
            if (s.Ok) { Plugin.Log($"{account}: pulled by shard {to} at this save: {s.Transfer}"); }
            else { noReconnect.Remove(account); RefusePull(account, to, SeekRefusal.Failed, s.Error ?? "transfer refused"); }
        }
        nextStatus = TimeSpan.Zero;
    }

    /// <summary>Игрок уходит (mode), с ним — живые боты, чей главный приказ отдал он (PE32; тот же SplitSave.BotFollows, что SH54).</summary>
    private TransferStart Leave(string account, Character ch, ushort to, TransferMode mode)
    {
        int[] givers = [ch.Info.GetIdentifier()];
        var followers = Character.CharacterList
            .Where(c => c != ch && c.IsBot && c is { IsDead: false, Removed: false } && c.TeamID == ch.TeamID && c.Info is not null && Follows(c.Info, givers))
            .ToList();
        var start = Manager.Begin(account, to, Now, mode);
        Plugin.Log(start.Ok ? $"{ch.Name}: leaves for shard {to} ({mode}): {start.Transfer}" : $"{ch.Name}: transfer to shard {to} refused: {start.Error}");
        if (!start.Ok) { return start; }
        foreach (Character bot in followers)
        {
            int dropped = mode == TransferMode.Freeze ? DropUnsaved(bot) : 0;
            RegisterBot(bot.Name, bot);
            var b = Manager.Begin(BotPrefix + bot.Name, to, Now, mode);
            Plugin.Log(b.Ok ? $"{bot.Name}: follows {ch.Name} ({dropped} items dropped): {b.Transfer}" : $"{bot.Name}: cannot follow {ch.Name}: {b.Error}");
        }
        return start;
    }

    private static bool Follows(CharacterInfo info, IReadOnlyCollection<int> givers)
    {
        var orders = new XElement("orders");
        CharacterInfo.SaveOrderData(info, orders); // как в сейве: главный приказ первым (CharacterInfo.cs:1958)
        return SplitSave.BotFollows(new XElement("Character", orders), givers);
    }

    private static IEnumerable<Character> LiveBots() =>
        Character.CharacterList.Where(c => c.IsBot && c is { IsDead: false, Removed: false } && c.TeamID == CharacterTeamType.Team1 && c.Info is not null);

    private static Character? LiveBot(ushort id) => LiveBots().FirstOrDefault(c => c.Info.ID == id);

    /// <summary>
    /// Ваниль обнуляет оба события после каждого вызова (CampaignMode.cs:653, :1154; EN187) — подписка заново, как SplitAgent.
    /// </summary>
    private void HookCampaign()
    {
        if (GameMain.GameSession?.Campaign is not { } c) { return; }
        if (c != hooked) { hooked = c; hookedLevel = hookedQuit = false; }
        if (!hookedLevel) { c.BeforeLevelLoading += OnBeforeLevelLoading; hookedLevel = true; }
        if (!hookedQuit) { c.OnSaveAndQuit += OnSaveAndQuit; hookedQuit = true; }
    }

    /// <summary>Переход уровня: ваниль сохранит, только если в раунде есть живой игрок (MultiPlayerCampaign.cs:395), иначе загрузит старый сейв.</summary>
    private void OnBeforeLevelLoading()
    {
        hookedLevel = false;
        saveAhead = GameMain.GameSession?.IsRunning == true
            && GameMain.Server?.ConnectedClients.Any(c => c.InGame && c.Character is { IsDead: false }) == true;
    }

    /// <summary>«Сохранить и выйти» (ручной сейв МП, PE31): сейв будет всегда (GameServer.cs:3414–3432).</summary>
    private void OnSaveAndQuit()
    {
        hookedQuit = false;
        saveAhead = GameMain.GameSession?.IsRunning == true;
    }

    /// <summary>Запомнить, что при персонаже экипажа, когда он появился в раунде (PE30): это вещи с последнего сейва (или пакета).</summary>
    private void TrackSavedItems()
    {
        if (GameMain.GameSession?.IsRunning != true)
        {
            if (savedItems.Count > 0) { savedItems.Clear(); }
            return;
        }
        foreach (Character c in Character.CharacterList)
        {
            if (c.Removed || c.Inventory is null || c.Info is null || c.TeamID != CharacterTeamType.Team1 || savedItems.ContainsKey(c)) { continue; }
            savedItems[c] = c.Inventory.FindAllItems(recursive: true).ToHashSet();
        }
    }

    /// <summary>
    /// PE30: всё, чего не было при персонаже на последнем сейве, падает в мир источника (Item.Drop); сохранённое внутри нового
    /// (патроны из сейва в подобранном ружье) — сперва в свободный слот, не влезло — падает тоже. Число упавших предметов.
    /// </summary>
    internal int DropUnsaved(Character ch)
    {
        if (ch.Inventory is not { } inv) { return 0; }
        HashSet<Item> saved = savedItems.TryGetValue(ch, out var s) ? s : [];
        foreach (Item item in inv.FindAllItems(saved.Contains, recursive: true))
        {
            bool insideNew = false;
            for (Item? box = item.Container; box is not null; box = box.Container) { if (!saved.Contains(box)) { insideNew = true; break; } }
            if (insideNew) { ch.TryPutItemInAnySlot(item); }
        }
        int dropped = 0;
        foreach (Item item in inv.FindAllItems(i => !saved.Contains(i), recursive: true))
        {
            if (item.Removed || item.ParentInventory is null) { continue; }
            if (item.Container is { } box && !saved.Contains(box)) { continue; } // уйдёт со своим контейнером
            dropped += 1 + item.ContainedItems.Count();
            item.Drop(ch, ignoreStuckInHand: true);
        }
        return dropped;
    }

    /// <summary>Состояние переноса игрокам (TransferStatus) — раз в секунду, только изменившееся.</summary>
    private void SendStatus()
    {
        if (Now < nextStatus || GameMain.Server is not { } server) { return; }
        nextStatus = Now + TimeSpan.FromSeconds(1);
        bool running = GameMain.GameSession?.IsRunning == true;
        var bots = running ? LiveBots().ToList() : [];
        string reserveLines = string.Join("\n", reserve.Select(kv => $"{kv.Key}\t{bots.FirstOrDefault(b => b.Info.ID == kv.Key)?.Name ?? "?"}\t{kv.Value}"));
        string botLines = string.Join("\n", bots.Select(b => $"{b.Info.ID}\t{b.Name}"));
        bool linked = HostLinked;
        var ready = linked ? ReadyShards().ToList() : [];
        foreach (Client c in server.ConnectedClients)
        {
            string key = KeyOf(c);
            // J109 (PE48): другие шарды кампании этому игроку — по карточкам хоста, доступность — его видом связи.
            string shards = ShardCard.Pack(ServerJoins.CardsFor(c, linked, ready, endpoints.ContainsKey).Where(x => x.Shard != ShardId));
            var status = new TransferStatusNet(pending.GetValueOrDefault(key), CanLeaveNow(c) is null, reserveLines, botLines, shards, answers.GetValueOrDefault(key) ?? "");
            if (sentStatus.TryGetValue(c, out var old) && old == status) { continue; }
            sentStatus[c] = status;
            Plugin.GameNetwork.SendToClient(c, NetworkHeaders.TransferStatus, status);
        }
        foreach (Client gone in sentStatus.Keys.Where(c => !server.ConnectedClients.Contains(c)).ToList()) { sentStatus.Remove(gone); }
    }

    /// <summary>Кадр Transfer* от клиента-хоста (туннель ★A). Чужому клиенту говорить за шард нельзя.</summary>
    public void OnFrame(ShardFrameNet frame, Client sender)
    {
        if (GameMain.Server?.OwnerConnection is not { } owner || sender.Connection != owner)
        {
            Plugin.Log($"drop transfer frame from {sender.Name}: not the shard host");
            return;
        }
        Deliver(frame.Shard, frame.Peer, (MsgType)frame.Type, frame.Payload ?? []);
    }

    public void OnClientJoinedRound(Client client)
    {
        string account = KeyOf(client);
        if (UniqueClient(account) != client)
        {
            // J106 (PE43): с этого адреса без аккаунта подключены несколько — чей персонаж, не угадываем; ждёт, пока останется один.
            if (arrivals.ContainsKey(account) || recoveries.ContainsKey(account)) { Plugin.Log($"{account}: several players from one address — the character waits"); }
            return;
        }
        if (recoveries.TryGetValue(account, out var r))
        {
            if (r.T.Campaign != Campaign())
            {
                Plugin.Log($"{r.T.Name}: recovery waits — transfer of campaign {r.T.Campaign:x16}, loaded {Campaign():x16}");
            }
            else
            {
                recoveries.Remove(account);
                RecoverPlayer(r.T, r.Here, client);
            }
        }
        if (absent.TryGetValue(account, out ushort pulledTo) && arrivals.ContainsKey(account))
        {
            // J105: обмен, а игрок вернулся сюда раньше конца раунда — ваниль вернёт ему здешнего персонажа, он уйдёт на сейве
            // в шард pulledTo; пришедший обменом появится, когда здешнего уже не будет (следующий вход в раунд).
            Plugin.Log($"{account}: arrival waits — the character here is pulled by shard {pulledTo} at the end of the round");
            return;
        }
        if (arrivals.Remove(account, out var t))
        {
            Spawn(t, client);
        }
    }

    // ---- J105: вход из списка серверов — где персонаж игрока (PE39–PE41) ---------------------------------------------

    /// <summary>Шарды на связи: шина самотеста — из CAMPAIGNSHARDS_ENDPOINTS; туннель — хост подключён и шард прислал Heartbeat с точками входа.</summary>
    private IEnumerable<ushort> ReadyShards()
    {
        if (bus is not null) { return endpoints.Keys; }
        return HostLinked ? ServerJoins.Shards.Concat(ServerJoins.Cards.Select(c => c.Shard)).Distinct() : [];
    }

    /// <summary>Связь с другими шардами есть: шина самотеста или клиент-хост (владелец сервера, туннель ★A) подключён.</summary>
    private bool HostLinked =>
        bus is not null || (GameMain.Server?.OwnerConnection is { } owner && GameMain.Server.ConnectedClients.Any(c => c.Connection == owner));

    /// <summary>
    /// J105, J106: каждый подключённый (не прибывающий переносом) — вопрос каждому шарду на связи, по разу; шард, вышедший на связь
    /// позже, спрашивается тогда же. Окна — когда пора (CharacterSeek.Due): сразу или между раундами (Дополнение 4).
    /// </summary>
    private void AskConnected()
    {
        if (Now < nextSeek || GameMain.Server is not { } server) { return; }
        nextSeek = Now + TimeSpan.FromSeconds(1);
        foreach (var (account, to) in waitPull.ToList())
        {
            if (InTransfer(account)) { continue; }
            waitPull.Remove(account);
            OnPull(account, to);
        }
        if (Campaign() == 0 || GameMain.GameSession?.GameMode is not MultiPlayerCampaign) { return; }
        var keys = server.ConnectedClients.Select(KeyOf).ToList();
        foreach (var (to, ask) in seek.Tick(keys, k => !arrivals.ContainsKey(k) && !InTransfer(k), ReadyShards(), Now))
        {
            Link.Send(to, MsgType.CharacterSeek, ask.Encode());
            Tm.Info("seek", "ask", ("to", to), ("byaddress", CharacterSeek.ByAddress(ask.Account)));
        }
        foreach (string k in seek.Ambiguous.Except(ambiguousLogged).ToList())
        {
            Plugin.Log($"{k}: several players connected from one address without an account — not asked, their characters are not guessed (J106)");
        }
        ambiguousLogged.Clear();
        ambiguousLogged.UnionWith(seek.Ambiguous);
        bool betweenRounds = GameMain.GameSession?.IsRunning != true;
        foreach (var offer in seek.Due(Now, k => UniqueClient(k) is { } c && LocalName(c) is not null, betweenRounds)) { SendOffer(offer); }
    }

    private void SendOffer(SeekOffer o)
    {
        if (UniqueClient(o.Account) is not { } client) { return; }
        // J108: имя здешнего шлётся и в окне «Перенести» — там это временный (ванильный новый), кнопка честно зовётся «Остаться: <имя>».
        string local = LocalName(client) ?? "";
        var (shards, names) = o.Pack();
        Plugin.GameNetwork.SendToClient(client, NetworkHeaders.ArrivalChoice,
            new ArrivalChoiceNet(shards, names, local, o.Error, o.ErrorShard, CharacterSeek.ByAddress(o.Account), o.Kind == ArrivalOffer.LocalOrSwap));
        Plugin.Log($"{client.Name}: offered {o.Kind}: {string.Join(", ", o.Candidates.Select(c => $"{c.Name} in shard {c.Shard}"))}{(o.Error.Length > 0 ? $" (again after '{o.Error}' from shard {o.ErrorShard})" : "")}");
        Tm.Info("seek", "offer", ("count", o.Candidates.Count), ("offer", o.Kind), ("error", o.Error));
    }

    /// <summary>J106: выбор игрока не удался — то же окно снова, с причиной (Дополнение 3 п.2).</summary>
    private void Reoffer(string account, ushort shard, string code)
    {
        bool hasLocal = UniqueClient(account) is { } c && LocalName(c) is not null;
        if (seek.Reoffer(account, shard, code, hasLocal) is { } o) { SendOffer(o); }
        else { Plugin.Log($"{account}: choice of shard {shard} failed ('{code}'), the player is not here or chose otherwise — no window"); }
    }

    /// <summary>Уход здешнего в шард to не состоялся: если это была половина обмена — окно снова (здешний остался).</summary>
    private void SwapFailed(string account, ushort to)
    {
        bool swap = seek.IsSwap(account, to);
        seek.CancelSwap(account);
        if (swap) { Reoffer(account, to, SeekRefusal.Left); }
    }

    /// <summary>Держатель не отдаёт персонажа: вытягивающему — код причины, в лог — полная.</summary>
    private void RefusePull(string account, ushort to, string code, string why)
    {
        Plugin.Log($"{account}: pull by shard {to} refused ({code}): {why}");
        Tm.Warn("seek", "pull.refused", ("to", to), ("code", code));
        Link.Send(to, MsgType.CharacterSeek, CharacterSeek.Refuse(account, ShardId, code).Encode());
    }

    private void OnSeek(ushort from, byte[] payload)
    {
        CharacterSeekBody body;
        try { body = CharacterSeekBody.Decode(payload); }
        catch (MalformedFrameException e) { Plugin.Log($"drop CharacterSeek from shard {from}: {e.Message}"); return; }
        if (body.Shard != from) { Plugin.Log($"drop CharacterSeek {body.Kind} from shard {from}: claims shard {body.Shard}"); return; }
        switch (body.Kind)
        {
            case SeekKind.Ask:
            {
                bool playerHere = PlayerHere(body.Account);
                bool busy = absent.ContainsKey(body.Account) || waitPull.ContainsKey(body.Account)
                    || Manager.Transfers.Values.Any(t => t.Account == body.Account && t.Role == TransferRole.Source && t.State is TransferState.Prepared or TransferState.Staged);
                if (CharacterSeek.Answer(body, ShardId, playerHere ? null : HeldName(body.Account), playerHere, busy) is { } here)
                {
                    Link.Send(from, MsgType.CharacterSeek, here.Encode());
                    Plugin.Log($"{here.Name}: held here, the player joined shard {from} — told it");
                }
                break;
            }
            case SeekKind.Here:
                if (seek.OnHere(body, Now)) { Plugin.Log($"{body.Account}: {body.Name} is in shard {from}"); }
                break;
            case SeekKind.Pull:
                OnPull(body.Account, body.Shard);
                break;
            case SeekKind.Refuse:
                if (pulls.TryGetValue(body.Account, out ushort p) && p == from) { pulls.Remove(body.Account); }
                Plugin.Log($"{body.Account}: shard {from} refused to hand the character over ('{body.Name}', the reason is in its log)");
                Reoffer(body.Account, from, body.Name);
                break;
        }
    }

    /// <summary>
    /// Шард to вытягивает персонажа отсюда (PE40): посреди раунда — на сейве его конца (PE28), между раундами — сразу. Не выйдет —
    /// отказ с причиной (J106, PE44).
    /// </summary>
    private void OnPull(string account, ushort to)
    {
        if (PlayerHere(account)) { RefusePull(account, to, SeekRefusal.Gone, "the player is connected here"); return; }
        if (absent.TryGetValue(account, out ushort other) && other != to || waitPull.TryGetValue(account, out other) && other != to)
        {
            RefusePull(account, to, SeekRefusal.Busy, $"shard {other} already pulls this character");
            return;
        }
        if (InTransfer(account))
        {
            waitPull[account] = to;
            Plugin.Log($"{account}: shard {to} pulls the character — waits for the transfer of this account in progress");
            return;
        }
        if (HeldName(account) is null) { RefusePull(account, to, SeekRefusal.Gone, "no character of the player here"); return; }
        if (GameMain.GameSession?.IsRunning == true)
        {
            absent[account] = to;
            Plugin.Log($"{account}: shard {to} pulls the character — it leaves at the save at the end of this round");
            Tm.Info("seek", "pull.atsave", ("to", to));
            return;
        }
        noReconnect.Add(account);
        var s = Manager.Begin(account, to, Now, TransferMode.Withdraw);
        if (s.Ok) { Plugin.Log($"{account}: pulled by shard {to} now (between rounds): {s.Transfer}"); }
        else { noReconnect.Remove(account); RefusePull(account, to, SeekRefusal.Failed, s.Error ?? "transfer refused"); }
    }

    /// <summary>Ответ игрока на окно ArrivalChoice.</summary>
    public void OnArrivalAnswer(ArrivalAnswerNet answer, Client sender)
    {
        string account = KeyOf(sender);
        if (UniqueClient(account) != sender) { Plugin.Log($"{sender.Name}: arrival answer ignored — several players from one address (J106)"); return; }
        switch (seek.OnAnswer(account, answer.Shard, answer.Take))
        {
            case SeekAction.Pull:
                pulls[account] = answer.Shard;
                Link.Send(answer.Shard, MsgType.CharacterSeek, seek.PullBody(account).Encode());
                Plugin.Log($"{sender.Name}: brings the character from shard {answer.Shard}");
                Tm.Info("seek", "pull", ("from", answer.Shard));
                break;
            case SeekAction.LeaveThenPull:
                string r = Request(sender, answer.Shard);
                Plugin.Log($"{sender.Name}: swap with shard {answer.Shard} — the character here leaves first: {r}");
                Tm.Info("seek", "swap", ("with", answer.Shard));
                if (r.StartsWith("refused", StringComparison.Ordinal)) { Reoffer(account, answer.Shard, SeekRefusal.Left); }
                break;
            default:
                Plugin.Log($"{sender.Name}: arrival choice: vanilla join{(answer.Take ? $" (shard {answer.Shard} was not offered, ignored)" : "")}");
                break;
        }
    }

    private bool InTransfer(string account) =>
        Manager.Transfers.Values.Any(t => t.Account == account && t.State is TransferState.Prepared or TransferState.Staged);

    private static string? LocalName(Client client) =>
        client.Character is { IsDead: false, Removed: false } ch && ch.Info == client.CharacterInfo ? ch.Name
        : GameMain.GameSession?.GameMode is MultiPlayerCampaign mp && mp.GetClientCharacterData(client) is { CharacterInfo: { } info } ? info.Name
        : null;

    /// <summary>Имя персонажа игрока здесь: данные кампании (тело отключённого) или пришедший переносом, ждущий входа (J106, бывший Q119).</summary>
    private string? HeldName(string account) =>
        WithStandIn(account, s => s is null ? null : Held(account, s, out _)?.CharacterInfo?.Name)
        ?? (arrivals.TryGetValue(account, out var waiting) ? waiting.Name : null);

    /// <summary>
    /// Данные кампании отключённого игрока здесь и его тело — как ванильный SavePlayers для ушедших
    /// (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:313–325): тело по CharacterInfo, не хаск;
    /// погибший по-настоящему в этом раунде (не от отключения) — не персонаж для переноса. Найденное ванилью (MatchesClient) — только
    /// если оно этого ключа (CharacterSeek.Owns, J106): адрес без аккаунта не получает персонажа игрока со Steam.
    /// </summary>
    private static CharacterCampaignData? Held(string key, Client stand, out Character? body)
    {
        body = null;
        if (GameMain.GameSession?.GameMode is not MultiPlayerCampaign mp || mp.GetClientCharacterData(stand) is not { CharacterInfo: { } info } data) { return null; }
        string? dataAccount = data.AccountId.TryUnwrap(out var id) ? id.StringRepresentation : null;
        if (!CharacterSeek.Owns(key, dataAccount, data.ClientAddress?.StringRepresentation)) { return null; }
        body = Character.CharacterList.Find(c => c.Info == info && !c.IsHusk);
        if (body is { IsDead: true } && body.CauseOfDeath?.Type != CauseOfDeathType.Disconnected) { body = null; return null; }
        return data;
    }

    /// <summary>
    /// Подставной клиент — только для ванильного сопоставления (CharacterCampaignData.MatchesClient, CharacterCampaignData.cs:112):
    /// с аккаунтом — AccountInfo и адрес, не равный никакому (UnknownAddress сравнивается по ссылке); «addr:» — без аккаунта, с
    /// адресом ключа (как ваниль сверяет игрока без аккаунта). Соединение — своё, без сети (StandInConnection): ванильные
    /// соединения internal. Голосовую очередь, которую клиент регистрирует (server Client.cs:151), снимает Dispose (:163).
    /// Ванильных списков клиентов он не касается. null — ключ не разобрать.
    /// </summary>
    private static T WithStandIn<T>(string key, Func<Client?, T> use)
    {
        if (GameMain.Server is null) { return use(null); }
        Client stand;
        if (CharacterSeek.ByAddress(key))
        {
            if (!Address.Parse(key[CharacterSeek.AddressPrefix.Length..]).TryUnwrap(out var address)) { return use(null); }
            stand = new Client(key, 0) { Connection = new StandInConnection(address) };
        }
        else
        {
            if (!AccountId.Parse(key).TryUnwrap(out var id)) { return use(null); }
            stand = new Client(key, 0) { AccountInfo = new AccountInfo(id), Connection = new StandInConnection(new UnknownAddress()) };
        }
        try { return use(stand); }
        finally { stand.Dispose(); }
    }

    /// <summary>
    /// J105 (PE40): уход персонажа отключённого игрока (его вытянул другой шард): снимок — как ванильный SavePlayers ушедшего
    /// (Refresh по живому телу, затем Save), тело и всё на нём — в очередь удаления, данные кампании о нём сброшены (RemoveHere).
    /// J106: пришедший переносом и ждущий входа игрока — уходит своим пакетом (запись прихода закрыта как применённая).
    /// </summary>
    private XElement? WithdrawAbsent(string account, out string name, out string reason)
    {
        string n = account, why = "";
        XElement? data = WithStandIn(account, stand =>
        {
            if (stand is null || Held(account, stand, out Character? body) is not { } held) { return null; }
            if (body is { Removed: false }) { held.Refresh(body, refreshHealthData: body.CauseOfDeath?.Type != CauseOfDeathType.Disconnected); }
            n = held.CharacterInfo.Name;
            XElement x = held.Save();
            int items = RemoveHere(account, body, stand);
            if (body is not null) { Entity.Spawner?.ProcessAll(); }
            Plugin.Log($"{n}: withdrawn here (the player is not connected) with {items} items, campaign data released");
            Tm.Info("transfer", "withdrawn", ("name", n), ("items", items), ("absent", true));
            return x;
        });
        if (data is null && arrivals.Remove(account, out var waiting) && waiting.Data is not null)
        {
            n = waiting.Name;
            data = new XElement(waiting.Data);
            Manager.MarkApplied(waiting);
            Plugin.Log($"{n}: was waiting here for the player — leaves with its transfer package");
            Tm.Info("transfer", "withdrawn", ("name", n), ("waiting", true));
        }
        if (data is null) { why = "no character of " + account + " here"; }
        name = n;
        reason = why;
        return data;
    }

    /// <summary>Игрок с этим ключом подключён здесь; для «addr:» — любой клиент с этого адреса (и со Steam: ваниль сверила бы адрес).</summary>
    private static bool PlayerHere(string key) =>
        GameMain.Server?.ConnectedClients.Any(c => KeyOf(c) == key || CharacterSeek.ByAddress(key) && AddressKey(c) == key) == true;

    private static string AddressKey(Client c) => CharacterSeek.AddressPrefix + c.Connection.Endpoint.Address.StringRepresentation;

    /// <summary>Единственный подключённый с этим ключом (J106): с одного адреса без аккаунта может быть несколько — тогда null.</summary>
    public static Client? UniqueClient(string key)
    {
        Client? found = null;
        foreach (Client c in GameMain.Server?.ConnectedClients ?? [])
        {
            if (KeyOf(c) != key) { continue; }
            if (found is not null) { return null; }
            found = c;
        }
        return found;
    }

    public static string KeyOf(Client client) =>
        client.AccountId.TryUnwrap(out var id) ? id.StringRepresentation : "addr:" + client.Connection.Endpoint.Address.StringRepresentation;

    public static Client? FindClient(string account) =>
        GameMain.Server?.ConnectedClients.FirstOrDefault(c => KeyOf(c) == account);

    public void RegisterBot(string name, Character character) => bots[BotPrefix + name] = character;

    // ---- IShardCharacters -------------------------------------------------------------------------------------------

    public XElement? SnapshotAndFreeze(string account, out string name, out string reason)
    {
        name = account;
        reason = "";
        if (GameMain.GameSession?.IsRunning != true) { reason = "round is not running"; return null; }

        Client? client = FindClient(account);
        Character? character = client?.Character ?? (bots.TryGetValue(account, out var bot) ? bot : null);
        if (character is null || character.Removed || character.IsDead) { reason = "no living character for " + account; return null; }
        if (client is not null && character.Info != client.CharacterInfo) { reason = "client controls a character that is not their own"; return null; }
        name = character.Name;

        // Ванильный снимок: игрок — CharacterCampaignData(client), как кампания между раундами; бот — то же поэлементно.
        XElement data = client is not null ? new CharacterCampaignData(client).Save() : SnapshotBot(character, account);
        if (client is null) { PrepareBot(data, account); }

        frozen[account] = (character, character.GodMode);
        // Character.cs:1479. GodMode останавливает всякую потерю здоровья (Q33 снят, EN186): цикл аффликций — тиканье, Duration,
        // кровотечение — только при !GodMode (CharacterHealth.cs:912), новые аффликции и урон не ложатся (:450, :625), смерти
        // нет (Character.cs:5540), кислород не меняется (CharacterHealth.cs:206), оглушение снято (Character.cs:5261).
        // Идёт только заживление вида — UpdateDamageReductions вне защиты (CharacterHealth.cs:983; у человека ожог −0,075/с):
        // прибавка, не потеря; у цели всё равно снимок этой минуты.
        character.GodMode = true;
        if (character.Inventory is { } inv) { inv.Locked = true; } // Inventory.cs:249 — инвентарь закрыт (CanAccessInventory)
        if (client is not null) { GameMain.Server.SetClientCharacter(client, null); } // GameServer.cs:4423 — управление снято
        return data;
    }

    /// <summary>
    /// J90: снимок и уход сразу. Живой персонаж (уход перед сейвом, в хуке RoundEnded) — тот же ванильный снимок, что заморозка,
    /// затем убрать его и всё на нём сейчас же (ванильный ProcessAll, как в начале EndRound): SavePlayers после хука его уже не
    /// увидит, а его «удалить все вещи из инвентарей» (MultiPlayerCampaign.cs:368) не удалит их второй раз. Между раундами —
    /// данные кампании игрока (сейв свежий).
    /// </summary>
    public XElement? SnapshotAndWithdraw(string account, out string name, out string reason)
    {
        name = account;
        reason = "";
        Client? client = FindClient(account);
        if (client is null && !account.StartsWith(BotPrefix, StringComparison.Ordinal)) { return WithdrawAbsent(account, out name, out reason); }
        Character? character = client?.Character ?? (bots.TryGetValue(account, out var bot) ? bot : null);
        XElement data;
        if (character is { Removed: false, IsDead: false })
        {
            if (client is not null && character.Info != client.CharacterInfo) { reason = "client controls a character that is not their own"; return null; }
            name = character.Name;
            data = client is not null ? new CharacterCampaignData(client).Save() : SnapshotBot(character, account);
        }
        else if (client is not null && GameMain.GameSession?.IsRunning != true
            && GameMain.GameSession?.GameMode is MultiPlayerCampaign mp && mp.GetClientCharacterData(client) is { } saved)
        {
            character = null;
            name = saved.Name;
            data = saved.Save();
        }
        else
        {
            reason = "no living character for " + account;
            return null;
        }
        if (client is null) { PrepareBot(data, account); }

        if (client is not null && character is not null) { GameMain.Server.SetClientCharacter(client, null); }
        if (client is null && character is not null) { GameMain.GameSession?.CrewManager?.RemoveCharacter(character, removeInfo: true); } // бот не в <bots> сейва
        int items = RemoveHere(account, character, client);
        if (character is not null) { Entity.Spawner?.ProcessAll(); }
        Plugin.Log($"{name}: withdrawn here with {items} items before the save, campaign data released");
        Tm.Info("transfer", "withdrawn", ("name", name), ("items", items), ("bot", client is null));
        return data;
    }

    /// <summary>Бот уходит без приказов (PE32); в резерв (PE33) — с ванильной отметкой IsOnReserveBench в своём &lt;Character&gt;.</summary>
    private void PrepareBot(XElement data, string account)
    {
        data.Element("orders")?.RemoveNodes();
        if (toReserve.Contains(account)) { data.Element("Character")?.SetAttributeValue(nameof(CharacterInfo.IsOnReserveBench), true); }
    }

    private static bool IsReserve(TransferRecord t) => (bool?)t.Data?.Element("Character")?.Attribute(nameof(CharacterInfo.IsOnReserveBench)) == true;

    public void Unfreeze(TransferRecord t)
    {
        if (!UnfreezeAccount(t.Account)) { return; }
        Plugin.Log($"{t.Name}: unfrozen, control returned");
        Tm.Info("transfer", "unfrozen", ("id", t.Id), ("name", t.Name));
    }

    /// <summary>Снять заморозку SnapshotAndFreeze (и для пробы самотеста Q33). false — замороженного нет.</summary>
    public bool UnfreezeAccount(string account)
    {
        if (!frozen.Remove(account, out var f) || f.Character.Removed) { return false; }
        f.Character.GodMode = f.GodMode;
        if (f.Character.Inventory is { } inv) { inv.Locked = false; }
        if (FindClient(account) is { } client && client.Character is null)
        {
            GameMain.Server.SetClientCharacter(client, f.Character);
        }
        return true;
    }

    public void Release(TransferRecord t)
    {
        frozen.Remove(t.Account, out var f);
        Client? client = FindClient(t.Account);
        if (t.Withdrawn)
        {
            // J90: убран ещё при уходе. Если игрок, ожидая решения, вошёл в новый раунд источника, ваниль дала ему нового
            // персонажа с вещами профессии — убрать и его (иначе лишний персонаж и вещи).
            int fresh = client is null ? 0 : RemoveHere(t.Account, client.Character, client);
            Plugin.Log($"{t.Name}: released (withdrawn before{(fresh > 0 ? $", a fresh vanilla character with {fresh} items removed" : "")})");
        }
        else
        {
            int items = RemoveHere(t.Account, f.Character, client);
            Plugin.Log($"{t.Name}: removed here with {items} items (no drop), campaign data released");
            Tm.Info("transfer", "removed", ("id", t.Id), ("name", t.Name), ("to", t.To), ("items", items));
        }

        bool swapHalf = seek.IsSwap(t.Account, t.To);
        if (noReconnect.Remove(t.Account) || swapHalf)
        {
            Plugin.Log($"{t.Name}: the player stays connected here (pulled or swapped, J105)");
            if (swapHalf && seek.OnLocalLeft(t.Account, t.To) is { } pull)
            {
                // Вторая половина обмена: здешний ушёл — теперь цель не откажет приходящему (CanReceive), просим его сюда.
                pulls[t.Account] = t.To;
                Link.Send(t.To, MsgType.CharacterSeek, pull.Encode());
                Plugin.Log($"{t.Account}: swap — pull the character from shard {t.To}");
                Tm.Info("seek", "swap.pull", ("to", t.To));
            }
            return;
        }
        if (client is not null)
        {
            // J104 (PE38): тем же видом связи, каким игрок подключён здесь — по точкам входа цели из её Heartbeat; переменная
            // среды (самотесты) — поверх; не знаем точек — SteamID хоста цели, как до J104.
            string? endpoint = endpoints.TryGetValue(t.To, out string? e) ? e : ServerJoins.For(t.To, client) ?? SteamEndpoint(t.TargetPeer);
            if (endpoint is null)
            {
                Plugin.Log($"{t.Name}: no endpoint for shard {t.To} — the player must join it manually");
                Tm.Warn("transfer", "reconnect.no_endpoint", ("id", t.Id), ("name", t.Name), ("to", t.To));
                return;
            }
            Plugin.GameNetwork.SendToClient(client, NetworkHeaders.Reconnect, new ReconnectNet(endpoint, ServerJoins.Cards.FirstOrDefault(c => c.Shard == t.To)?.Name ?? "", t.To));
            Plugin.Log($"{t.Name}: reconnect -> {endpoint}");
            Tm.Info("transfer", "reconnect", ("id", t.Id), ("name", t.Name), ("to", t.To), ("endpoint", endpoint));
        }
    }

    public string? CanReceive(string account)
    {
        // J90 (PE28): цель поднимает персонажа когда угодно — и между раундами (ждёт входа игрока в раунд).
        // J105: игрок сам вытянул персонажа сюда — свежий ванильный, созданный до прихода, будет заменён (Spawn).
        if (pulls.ContainsKey(account)) { return null; }
        if (FindClient(account)?.Character is { IsDead: false, Removed: false }) { return "character already lives here"; }
        if (bots.TryGetValue(account, out var b) && !b.Removed) { return "character already lives here"; }
        return null;
    }

    public void Stage(TransferRecord t) { } // пакет держит запись менеджера; живым персонаж станет только по Commit

    public void Activate(TransferRecord t)
    {
        if (t.Account.StartsWith(BotPrefix, StringComparison.Ordinal))
        {
            if (IsReserve(t) && ToReserve(t)) { return; }
            // Commit мог прийти к перезапущенной цели до начала раунда: тогда создать, когда раунд пойдёт.
            if (GameMain.GameSession?.IsRunning == true) { Spawn(t, null); } else { recoveries[t.Account] = (t, true); }
            return;
        }
        // Игрок ещё переподключается: создать, когда ваниль скажет «клиент вошёл в раунд» (HookDelegates.cs:306).
        if (UniqueClient(t.Account) is { InGame: true } client && (client.Character is null || pulls.ContainsKey(t.Account) && GameMain.GameSession?.IsRunning == true))
        {
            Spawn(t, client);
        }
        else
        {
            arrivals[t.Account] = t;
            Plugin.Log($"{t.Name}: waiting for the player to join the round");
            Tm.Info("transfer", "arrival.waiting", ("id", t.Id), ("name", t.Name), ("from", t.From));
        }
    }

    public void Drop(TransferRecord t) => arrivals.Remove(t.Account);

    public void Recover(TransferRecord t, bool mustBeHere)
    {
        arrivals.Remove(t.Account);
        if (t.Role == TransferRole.Source)
        {
            // J106: уход здешнего (половина обмена) сорвался, персонаж остаётся — окно снова с причиной.
            if (mustBeHere) { SwapFailed(t.Account, t.To); } else { seek.CancelSwap(t.Account); }
            noReconnect.Remove(t.Account);
        }
        else if (!mustBeHere && pulls.TryGetValue(t.Account, out ushort pulledFrom) && pulledFrom == t.From)
        {
            // J106: вытягивали сюда, перенос сорвался — персонаж остался у держателя; игроку — то же окно с причиной.
            pulls.Remove(t.Account);
            Reoffer(t.Account, t.From, SeekRefusal.Lost);
        }
        bool isBot = t.Account.StartsWith(BotPrefix, StringComparison.Ordinal);
        // J90: Abort ушедшего игрока, который уже в идущем раунде (ждал решения) — сразу.
        if (!isBot && GameMain.GameSession?.IsRunning == true && FindClient(t.Account) is { InGame: true } c && t.Campaign == Campaign())
        {
            RecoverPlayer(t, mustBeHere, c);
            return;
        }
        recoveries[t.Account] = (t, mustBeHere);
        Plugin.Log($"{t.Name}: must {(mustBeHere ? "" : "not ")}be here{(t.RestoreFromPackage ? " (from the package)" : "")} — {(isBot ? "when the round runs" : "when the player joins the round")}");
        Tm.Info("transfer", "recover.pending", ("id", t.Id), ("name", t.Name), ("here", mustBeHere), ("package", t.RestoreFromPackage));
    }

    /// <summary>
    /// PE33 у цели: бот — в ванильный резерв экипажа (CrewManager.LoadCharacterElements читает IsOnReserveBench, как из сейва:
    /// gh:Barotrauma/BarotraumaShared/SharedSource/GameSession/CrewManager.cs:178), с вещами и ранами, без приказов; в сейв его
    /// пишет ваниль (SaveMultiplayer пишет резерв и без персонажа, сервер CrewManager.cs:35). false — кампании нет, позже.
    /// Кошелька у бота в сейве нет (CharacterInfo.Save его не пишет) — он не переносится.
    /// </summary>
    private bool ToReserve(TransferRecord t)
    {
        if (GameMain.GameSession is not { GameMode: MultiPlayerCampaign mp, CrewManager: { } crew }) { return false; }
        if (crew.GetReserveBenchInfos().Any(i => i.Name == t.Name))
        {
            Plugin.Log($"{t.Name}: already in the reserve here");
        }
        else
        {
            var character = new XElement(t.Data!.Element("Character")!);
            foreach (string part in new[] { "inventory", "health" })
            {
                if (t.Data.Element(part) is { } p) { character.Add(new XElement(p)); }
            }
            character.Add(new XElement("orders"));
            crew.LoadCharacterElements(new XElement("bots", character));
            crew.HasBots = true;
            mp.SendCrewState();
            Plugin.Log($"{t.Name}: arrived to the reserve bench from shard {t.From}");
            Tm.Info("transfer", "reserve.arrived", ("id", t.Id), ("name", t.Name), ("from", t.From));
        }
        Manager.MarkApplied(t);
        return true;
    }

    /// <summary>
    /// Персонаж и всё на нём — в очередь удаления, данные кампании о нём сброшены без кошелька. Число убранных предметов.
    /// </summary>
    private int RemoveHere(string account, Character? character, Client? client)
    {
        int items = 0;
        if (character is { Removed: false })
        {
            if (character.Inventory is { } inv)
            {
                foreach (Item item in inv.AllItems.ToList())
                {
                    // EntitySpawner.cs:399 — предмет и всё, что в нём, уходят в очередь удаления, ничего не падает в мир.
                    Entity.Spawner.AddItemToRemoveQueue(item);
                    items += 1 + item.ContainedItems.Count();
                }
            }
            Entity.Spawner.AddEntityToRemoveQueue(character); // EntitySpawner.cs:376
        }
        bots.Remove(account);

        if (client is not null && GameMain.GameSession?.GameMode is MultiPlayerCampaign campaign)
        {
            // Данные кампании о персонаже уходят вместе с ним. Ванильный «сбросить персонажа» (MultiPlayerCampaign.cs:506)
            // в конце раунда отдал бы кошелёк в банк (MoveDiscardedCharacterBalancesToBank, :371) — кошелёк уехал с
            // персонажем, поэтому сначала обнуляем его в данных: иначе деньги задвоятся (EN74).
            if (campaign.GetClientCharacterData(client) is { } data) { data.WalletData = null; }
            campaign.DiscardClientCharacterData(client);
        }
        return items;
    }

    /// <summary>Бот самотеста после перезапуска: «здесь» — из пакета, если его нет; «не здесь» — убрать, если есть.</summary>
    private void RecoverBot(TransferRecord t, bool here)
    {
        if (here && t.Role == TransferRole.Target && IsReserve(t) && ToReserve(t)) { return; }
        // Бот из сейва (не через этот агент) — найти в мире по имени (J90: мир источника откатился к сейву с ним).
        Character? bot = bots.TryGetValue(t.Account, out var b) && b is { Removed: false, IsDead: false } ? b
            : Character.CharacterList.FirstOrDefault(c => c.IsBot && c.Name == t.Name && c is { Removed: false, IsDead: false });
        bool alive = bot is not null;
        if (here && !alive)
        {
            Spawn(t, null);
            return;
        }
        if (!here && alive)
        {
            GameMain.GameSession?.CrewManager?.RemoveCharacter(bot!, removeInfo: true);
            RemoveHere(t.Account, bot, null);
        }
        Plugin.Log($"{t.Name}: recovered ({(here ? "already here" : alive ? "removed" : "not here")})");
        Manager.MarkApplied(t);
    }

    /// <summary>
    /// Игрок вошёл в раунд после перезапуска шарда. «Здесь»: ванильная версия из сейва (данные кампании или уже созданный
    /// персонаж) согласована с откатившимся миром — её и оставить; нет её — из пакета (иначе потеря). «Не здесь»: сейв вернул
    /// персонажа, который ушёл в другой шард, — убрать (иначе дюп).
    /// </summary>
    private void RecoverPlayer(TransferRecord t, bool here, Client client)
    {
        bool alive = client.Character is { Removed: false, IsDead: false };
        bool inSave = GameMain.GameSession?.GameMode is MultiPlayerCampaign mp && mp.GetClientCharacterData(client) is not null;
        string what;
        if (here)
        {
            // J90: убранный уходом и не возвращённый сейвом (RestoreFromPackage) — только пакет: то, что есть, ваниль дала
            // взамен (новый персонаж с вещами профессии), Spawn его заменит.
            if (t.RestoreFromPackage || (!alive && !inSave))
            {
                Spawn(t, client);
                Plugin.Log($"{t.Name}: recovered from the transfer package ({(t.RestoreFromPackage ? "withdrawn, the save has no such character" : "not in the vanilla save")})");
                Tm.Info("transfer", "recovered", ("id", t.Id), ("name", t.Name), ("from", "package"));
                return;
            }
            what = "kept the vanilla save version";
        }
        else
        {
            int items = alive || inSave ? RemoveHere(t.Account, alive ? client.Character : null, client) : 0;
            what = alive || inSave ? $"the save brought it back — removed with {items} items, campaign data released" : "not here";
        }
        Plugin.Log($"{t.Name}: recovered: {what}");
        Tm.Info("transfer", "recovered", ("id", t.Id), ("name", t.Name), ("here", here), ("what", what));
        Manager.MarkApplied(t);
    }

    // ---- игра ------------------------------------------------------------------------------------------------------

    private void Spawn(TransferRecord t, Client? client)
    {
        var data = new CharacterCampaignData(t.Data!);
        CharacterInfo info = data.CharacterInfo;
        Submarine? sub = Submarine.MainSub;
        WayPoint? spawnPoint = sub is null ? null : WayPoint.SelectCrewSpawnPoints([info], sub).FirstOrDefault();
        Vector2 position = spawnPoint?.WorldPosition ?? WayPoint.GetRandom(SpawnType.Human, null, sub)?.WorldPosition ?? Vector2.Zero;

        // J106 (Дополнение 4 п.3): игрок сам вытянул прежнего персонажа — временный (ванильный новый, которым он играл до того)
        // удаляется (ваниль держит одного на аккаунт, EN212), его вещи переходят прежнему: важны опыт и навыки, вещи вторичны.
        bool pulled = client is not null && pulls.ContainsKey(t.Account);
        var carried = new List<Item>();
        if (client?.Character is { Removed: false } old)
        {
            // J90: у игрока уже есть персонаж, которого дала ваниль (новый, с вещами профессии: данных кампании о нём не было) —
            // заменить пакетом: старый и всё на нём — в очередь удаления, данные кампании перепишет SetClientCharacterData ниже.
            GameMain.Server.SetClientCharacter(client, null);
            foreach (Item item in old.Inventory?.AllItems.ToList() ?? [])
            {
                if (pulled && !old.IsDead && item.GetComponent<Barotrauma.Items.Components.IdCard>() is null) { carried.Add(item); } // своя ID-карта — не его
                else { Entity.Spawner.AddItemToRemoveQueue(item); }
            }
            Entity.Spawner.AddEntityToRemoveQueue(old);
            Plugin.Log($"{t.Name}: the vanilla character of the player ({old.Name}) replaced by the transfer package{(carried.Count > 0 ? $", its {carried.Count} items go to {t.Name}" : "")}");
        }
        if (client is not null) { client.CharacterInfo = info; }
        Character character = Character.Create(info, position, info.Name, isRemotePlayer: client is not null, hasAi: client is null);
        character.TeamID = CharacterTeamType.Team1;
        if (client is null && info.IsOnReserveBench) { info.BotStatus = BotStatus.ActiveService; } // PE33 отменён: бот снова в строю
        if (client is not null) { client.Character = character; }
        data.ApplyHealthData(character);
        if (data.HasItemData) { data.SpawnInventoryItems(character, character.Inventory); }
        foreach (Item item in carried)
        {
            // Места нет — к ногам (вещи вторичны); вложенное едет со своим контейнером.
            if (!character.Inventory.TryPutItem(item, character, CharacterInventory.AnySlot)) { item.Drop(null); item.SetTransform(character.SimPosition, 0.0f); }
        }
        data.ApplyOrderData(character);
        data.ApplyWalletData(character);
        character.GiveIdCardTags(spawnPoint);
        character.LoadTalents();
        if (info.LastRewardDistribution.TryUnwrap(out int salary)) { character.Wallet.SetRewardDistribution(salary); }
        if (client is not null)
        {
            pulls.Remove(t.Account);
            seek.Arrived(t.Account);
            character.SetOwnerClient(client);
            if (GameMain.GameSession?.GameMode is MultiPlayerCampaign campaign)
            {
                campaign.SetClientCharacterData(client).HasSpawned = true;
            }
        }
        else
        {
            bots[t.Account] = character;
            if (GameMain.GameSession?.GameMode is MultiPlayerCampaign { CrewManager: { } crew })
            {
                // J90 (PE32): бот экипажа — в ванильный CrewManager, иначе сейв шарда его не запишет (<bots>, EN195).
                crew.AddCharacter(character);
                crew.HasBots = true;
            }
        }
        Plugin.Log(FormattableString.Invariant($"{t.Name}: spawned here at {position.X:0},{position.Y:0}, {(t.DecidedAt is { } d ? (Now - d).TotalMilliseconds : 0):0} ms after commit"));
        double afterCommit = t.DecidedAt is { } dc ? (Now - dc).TotalMilliseconds : 0;
        Tm.Info("transfer", "spawned", ("id", t.Id), ("name", t.Name), ("from", t.From), ("bot", client is null), ("after_commit_ms", afterCommit));
        Tm.Observe("transfer.spawn_ms", afterCommit);
        Manager.MarkApplied(t);
        Spawned?.Invoke(t, character);
    }

    /// <summary>
    /// То же, что CharacterCampaignData(client).Save(), для персонажа без клиента: те же элементы теми же ванильными
    /// методами (CharacterInfo.Save, Character.SaveInventory, CharacterHealth.Save, CharacterInfo.SaveOrderData, Wallet.Save).
    /// </summary>
    public static XElement SnapshotBot(Character character, string account)
    {
        var element = new XElement("CharacterCampaignData",
            new XAttribute("name", character.Name),
            new XAttribute("address", ""),
            new XAttribute("accountid", account),
            new XAttribute("waitingforshuttle", false));
        character.Info.Save(element);
        var inventory = new XElement("inventory");
        Character.SaveInventory(character.Inventory, inventory, dropItemsStolenFromOutpost: true);
        element.Add(inventory);
        var health = new XElement("health");
        character.CharacterHealth.Save(health);
        element.Add(health);
        var orders = new XElement("orders");
        CharacterInfo.SaveOrderData(character.Info, orders);
        element.Add(orders);
        element.Add(character.Wallet.Save());
        return element;
    }

    /// <summary>SteamID64 хоста цели -> ванильная строка P2P-адреса "STEAM_1:Y:Z" (Endpoint.Parse её понимает).</summary>
    public static string? SteamEndpoint(ulong steamId)
    {
        const ulong individualBase = 76561197960265728UL;
        if (steamId <= individualBase) { return null; }
        return $"STEAM_1:{steamId & 1}:{(steamId - individualBase) >> 1}";
    }
}

/// <summary>Туннель ★A: тело Transfer* уходит клиенту-хосту, тот — по Steam relay другому шарду (PluginClient).</summary>
internal sealed class OwnerTunnelLink : ITransferLink
{
    public void Send(ushort toShard, MsgType type, byte[] payload)
    {
        var owner = GameMain.Server?.OwnerConnection;
        Client? host = owner is null ? null : GameMain.Server!.ConnectedClients.FirstOrDefault(c => c.Connection == owner);
        if (host is null)
        {
            Plugin.Log($"{type} -> shard {toShard}: no host client connected, not sent (will retry)");
            return;
        }
        Plugin.GameNetwork.SendToClient(host, NetworkHeaders.ShardFrame, new ShardFrameNet { Shard = toShard, Peer = 0, Type = (byte)type, Payload = payload });
    }
}

/// <summary>
/// Подмена Steam relay для шардов на одной машине (самотест без клиента, демо на одной машине): каталог-почта.
/// <bus>/<шард>/ — входящие шарда; кадр = файл: от кого (u16), тип (u8), тело. Не для настоящей кампании.
/// </summary>
internal sealed class FileBusLink : ITransferLink
{
    /// <summary>Мнимый SteamID хоста шарда N на шине: 0x0110000100000000 + N.</summary>
    public static ulong PeerOf(ushort shard) => 0x0110000100000000UL + shard;

    private readonly string root;
    private readonly ushort self;
    private readonly Action<string> log;
    private long seq;

    public FileBusLink(string root, ushort self, Action<string> log)
    {
        this.root = root;
        this.self = self;
        this.log = log;
        Directory.CreateDirectory(Path.Combine(root, self.ToString()));
    }

    public void Send(ushort toShard, MsgType type, byte[] payload)
    {
        var targets = Directory.GetDirectories(root)
            .Select(d => ushort.TryParse(Path.GetFileName(d), out ushort s) ? s : (ushort)0)
            .Where(s => s != 0 && s != self && (toShard == 0 || s == toShard))
            .ToList();
        if (targets.Count == 0) { log($"{type} -> shard {toShard}: no such shard on the bus"); }
        foreach (ushort s in targets)
        {
            var w = new WireWriter();
            w.U16(self);
            w.U8((byte)type);
            w.Bytes(payload);
            string name = $"{DateTime.UtcNow.Ticks:D20}_{self}_{Interlocked.Increment(ref seq)}";
            string tmp = Path.Combine(root, s.ToString(), name + ".tmp");
            byte[] bytes = w.ToArray();
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, Path.ChangeExtension(tmp, ".frm"));
            Tm.Count("transfer.tx_msgs_s");
            Tm.Count("transfer.tx_bytes_s", bytes.Length);
        }
    }

    public void Poll(Action<ushort, ulong, MsgType, byte[]> deliver)
    {
        foreach (string file in Directory.GetFiles(Path.Combine(root, self.ToString()), "*.frm").OrderBy(f => f, StringComparer.Ordinal))
        {
            byte[] frame;
            try { frame = File.ReadAllBytes(file); File.Delete(file); }
            catch (IOException) { continue; }
            try
            {
                var r = new WireReader(frame);
                ushort from = r.U16();
                var type = (MsgType)r.U8();
                byte[] payload = r.Bytes();
                if (BusLatency.SentAt(file) is { } sent) { Tm.Observe($"transfer.bus_lat_ms{{s{from}}}", (DateTime.UtcNow - sent).TotalMilliseconds); }
                Tm.Count("transfer.rx_msgs_s");
                Tm.Count("transfer.rx_bytes_s", frame.Length);
                deliver(from, PeerOf(from), type, payload);
            }
            catch (MalformedFrameException e)
            {
                log($"bus: drop malformed frame {Path.GetFileName(file)}: {e.Message}");
                Tm.Error("bus", "frame.malformed", ("file", Path.GetFileName(file)), ("error", e.Message));
            }
        }
    }
}

/// <summary>
/// Соединение подставного клиента (J106, EN214–EN215): без сети, только адрес для ванильного MatchesClient. Ванильные соединения
/// и точки (LidgrenConnection, LidgrenEndpoint) internal — плагину доступны только публичные абстрактные NetworkConnection и Endpoint.
/// </summary>
internal sealed class StandInConnection(Address address) : NetworkConnection(new StandInEndpoint(address))
{
    public override bool AddressMatches(NetworkConnection other) => false;
}

internal sealed class StandInEndpoint(Address address) : Endpoint(address)
{
    public override string StringRepresentation => "stand-in:" + Address.StringRepresentation;
    public override LocalizedString ServerTypeString => "";
    public override bool Equals(object? obj) => ReferenceEquals(this, obj);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
}
