// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Разделение на станции (CLAUDE.md SH46–SH53; ИЗМЕНЕНИЯ J86). Отметки «Остаться на станции» и выбор подлодки — из окна мода;
// в миг отплытия (ванильное событие BeforeLevelLoading, EN187) — план по SplitRule; в окне перехода (KO50, EN181) — ванильный
// сейв отплытия распакован (EN190), стороны правятся SplitSave: своя — поверх сейва и LoadCampaign (раунд на станции или в
// пути), другая — пакетом новому хосту (KO14) и копией в папку сейвов этой машины. Без Harmony; формат сейва — ванильный.
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class SplitAgent(ushort ownShard)
{
    public static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StatusPeriod = TimeSpan.FromSeconds(2);

    private sealed class Handoff(uint id, SplitPlan plan, SplitPackage package, TimeSpan deadline)
    {
        public uint Id { get; } = id;
        public SplitPlan Plan { get; } = plan;
        public SplitPackage Package { get; } = package;
        public TimeSpan Deadline { get; } = deadline;
        public bool Acked { get; set; }
    }

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly SplitMarks marks = new();
    private CampaignMode? campaign;
    private bool armed;
    private SplitPlan? plan;
    private IReadOnlyCollection<int> stayGivers = [];
    private ushort newShard;
    private TimeSpan plannedAt;
    private Handoff? handoff;
    private TimeSpan nextStatus;
    private uint nextId = (uint)Environment.TickCount;

    /// <summary>Номера шардов, известные этому серверу (Heartbeat-ы через клиента-хоста, TeamsAgent) — для номера нового.</summary>
    public Func<IEnumerable<ushort>> KnownShards { get; set; } = () => [];

    /// <summary>Самотест: пакет другой стороны — сюда, а не по сети; подтверждение — сразу.</summary>
    public Action<SplitPackage, SplitPlan>? Sink { get; set; }

    /// <summary>Разделение идёт (план на отплытие или передача) — WorldAgent не применяет мир в этом окне.</summary>
    public bool Pending => plan is not null || handoff is not null;

    /// <summary>Итог последнего разделения одной строкой (самотест и окно мода).</summary>
    public string? LastResult { get; private set; }

    public int Splits { get; private set; }

    public void OnCampaignLoad(CampaignMode mode)
    {
        campaign = mode;
        armed = false;
        marks.Clear();
    }

    // ---------------- Игроки: отметка и выбор подлодки ----------------

    public void OnMark(SplitMarkNet mark, Client client)
    {
        // J115: отметка — только у станции и при подлодке для оставшихся; отказ — статус сразу покажет игроку «не отмечен».
        bool ok = Loaded && marks.Mark(TransferAgent.KeyOf(client), mark.Stay, mark.Sub, AtStation, Candidates());
        string what = !ok ? "cannot stay (not at a station or no sub for those who stay) — mark refused"
            : mark.Stay ? "stays at the station" : "leaves with the sub";
        Plugin.Log($"split: {client.Name} {what}{(mark.Sub.Length > 0 ? $", sub for those who stay: {marks.StaySub ?? "-"}" : "")}");
        Tm.Info("split", "mark", ("stay", mark.Stay), ("ok", ok), ("sub", marks.StaySub));
        nextStatus = TimeSpan.Zero;
    }

    public void OnAck(SplitAckNet ack, Client client)
    {
        if (handoff is not { } h || h.Id != ack.Id || h.Plan.NewHost?.Key != TransferAgent.KeyOf(client)) { return; }
        h.Acked = ack.Ok;
        Plugin.Log($"split: new host {client.Name} {(ack.Ok ? "has the save of shard " + h.Package.Shard : "failed to take the save")}: {ack.Text}");
        Tm.Info("split", "ack", ("ok", ack.Ok), ("shard", h.Package.Shard));
    }

    private bool Loaded => campaign is not null && GameMain.GameSession?.Campaign == campaign;

    /// <summary>Подлодки кампании, кроме основной (SH48): оставшимся — одна из них; купить новую — ванильно на станции.</summary>
    private List<string> Candidates()
    {
        if (!Loaded || GameMain.GameSession is not { } s) { return []; }
        string main = s.SubmarineInfo?.Name ?? "";
        return s.OwnedSubmarines.Select(x => x.Name).Where(n => n != main).Distinct().ToList();
    }

    private static bool AtStation => Level.Loaded is { Type: LevelData.LevelType.Outpost };

    // ---------------- Тик ----------------

    public void Update()
    {
        if (Loaded && !armed)
        {
            // Ваниль обнуляет событие после каждого вызова (EN187) — подписка заново.
            campaign!.BeforeLevelLoading += OnBeforeLevelLoading;
            armed = true;
        }
        if (handoff is { } h)
        {
            if (h.Acked || clock.Elapsed >= h.Deadline) { Finish(h); }
            return;
        }
        if (plan is not null)
        {
            if (WorldAgentWindow()) { Execute(); }
            else if (!CoroutineManager.IsCoroutineRunning(WorldAgent.TransitionCoroutine) && clock.Elapsed - plannedAt > TimeSpan.FromSeconds(30))
            {
                // Ванильная ветка неудачи (живого игрока нет, EN180) перезагрузила кампанию без сейва — разделения нет.
                Plugin.Log("split: the departure did not reach the transition window — no split");
                Tm.Warn("split", "no_window");
                plan = null;
            }
        }
        if (clock.Elapsed >= nextStatus)
        {
            nextStatus = clock.Elapsed + StatusPeriod;
            SendStatus();
        }
    }

    private bool WorldAgentWindow() => Loaded && CoroutineManager.IsCoroutineRunning(WorldAgent.TransitionCoroutine)
        && GameMain.Server is { GameStarted: false } && !campaign!.IsFirstRound;

    private void SendStatus()
    {
        if (GameMain.Server is not { } server || !Loaded) { return; }
        var cands = Candidates();
        marks.Prune(cands);
        string sub = marks.StaySub ?? (cands.Count == 1 ? cands[0] : "");
        string stayers = string.Join("\n", server.ConnectedClients.Where(c => marks.Stays(TransferAgent.KeyOf(c))).Select(c => c.Name));
        foreach (var c in server.ConnectedClients)
        {
            Plugin.GameNetwork.SendToClient(c, NetworkHeaders.SplitStatus,
                new SplitStatusNet(AtStation, marks.Stays(TransferAgent.KeyOf(c)), sub, string.Join("\n", cands), stayers));
        }
    }

    // ---------------- Отплытие: план ----------------

    private void OnBeforeLevelLoading()
    {
        armed = false;
        // J115: отметка — на одно ближайшее отплытие: любая смена уровня её снимает (раньше «не отплытие со станции» её хранило).
        // Снятие — после плана: план читает отметки.
        try { PlanDeparture(); }
        finally
        {
            if (marks.Any) { nextStatus = TimeSpan.Zero; }
            marks.Clear();
        }
    }

    private void PlanDeparture()
    {
        if (campaign is not { } c || handoff is not null || plan is not null) { return; }
        if (!marks.Any) { return; }
        var transition = c.GetAvailableTransition();
        if (!AtStation || transition != CampaignMode.TransitionType.LeaveLocation)
        {
            Plugin.Log($"split: level change {transition} is not a departure from a station — no split, marks cleared");
            Tm.Info("split", "skipped", ("why", "not a departure from a station"));
            return;
        }
        var server = GameMain.Server!;
        var members = server.ConnectedClients.Select((cl, i) => new SplitMember(
            TransferAgent.KeyOf(cl), cl.Name, marks.Stays(TransferAgent.KeyOf(cl)),
            cl.Character is { IsDead: false, Removed: false },
            cl.Character?.Submarine?.Info?.Type == SubmarineType.Player,
            cl.Connection == server.OwnerConnection, cl.Ping, i)).ToList();
        var owned = GameMain.GameSession!.OwnedSubmarines.Select(s => s.Name).ToList();
        string main = GameMain.GameSession.SubmarineInfo?.Name ?? "";
        var cands = Candidates();
        string? sub = marks.StaySub ?? (cands.Count == 1 ? cands[0] : null);
        var p = SplitRule.Decide(members, sub, owned, main, out string why);
        if (p is null)
        {
            Plugin.Log($"split: departure without split — {why}; marks cleared");
            Tm.Info("split", "skipped", ("why", why));
            return;
        }
        // SH54: персонажи оставшихся — кто из них отдал боту приказ (ordergiver в сейве = CharacterInfo.GetIdentifier, EN195).
        var givers = p.Stayers.Select(m => TransferAgent.FindClient(m.Key)?.Character?.Info?.GetIdentifier())
            .OfType<int>().ToHashSet();
        Plan(p, givers);
    }

    /// <summary>План на ближайшее окно перехода (самотест задаёт его сам: игроков у него нет). givers — SH54, см. SplitSave.BotFollows.</summary>
    public void Plan(SplitPlan p, IReadOnlyCollection<int>? givers = null)
    {
        plan = p;
        stayGivers = givers ?? [];
        plannedAt = clock.Elapsed;
        newShard = SplitRule.NextShard(ownShard, KnownShards());
        Plugin.Log($"split: planned — {p}; new shard {newShard}");
        Tm.Info("split", "planned", ("stay", p.Stayers.Count), ("leave", p.Departing.Count), ("host_stays", p.HostStays), ("new_shard", newShard));
    }

    // ---------------- Окно перехода: разделить сейв ----------------

    private void Execute()
    {
        var p = plan!;
        plan = null;
        var session = GameMain.GameSession!;
        string savePath = session.DataPath.SavePath;
        string charPath = MultiPlayerCampaign.GetCharacterDataSavePath(savePath);
        string work = Path.Combine(Path.GetTempPath(), "CampaignShards_split", $"s{ownShard}_{Environment.ProcessId}");
        bool stopped = false;
        try
        {
            if (Directory.Exists(work)) { Directory.Delete(work, recursive: true); }
            string src = Path.Combine(work, "src"), mine = Path.Combine(work, "mine"), other = Path.Combine(work, "other");
            Directory.CreateDirectory(src);
            SaveUtil.DecompressToDirectory(savePath, src);
            var gs = XDocument.Load(Path.Combine(src, SplitSave.GameSessionFile));
            string main = SplitSave.MainSub(gs);
            if (main == p.StaySub || !SplitSave.OwnedSubs(gs).Contains(p.StaySub))
            {
                Plugin.Log($"split: cancelled — the departure save has main sub {main}, sub of those who stay {p.StaySub} is not available; vanilla goes on");
                Tm.Warn("split", "cancelled", ("main", main), ("stay_sub", p.StaySub));
                return;
            }
            if (main != p.DepartedSub)
            {
                Plugin.Log($"split: vanilla switched the sub on departure (PendingSubmarineSwitch): {p.DepartedSub} -> {main}");
                p = p with { DepartedSub = main };
            }
            int botsMine = SplitSave.PrepareSide(src, mine, stayers: p.HostStays, p.StaySub, p.DepartedSub, newShard: false, stayGivers);
            int botsOther = SplitSave.PrepareSide(src, other, stayers: !p.HostStays, p.StaySub, p.DepartedSub, newShard: true, stayGivers);
            string otherSave = Path.Combine(work, "other.save");
            SaveUtil.CompressDirectory(other, otherSave);

            // Персонаж живёт в одном шарде: оставшиеся — у станции, прочие (и кто не в сети) — с подлодкой, как в ванили (EN188).
            var stayKeys = p.Stayers.Select(m => m.Key).ToList();
            bool Stays(string acc, string addr) => stayKeys.Any(k => SplitSave.Matches(k, acc, addr));
            bool Leaves(string acc, string addr) => !Stays(acc, addr);
            XDocument? chars = File.Exists(charPath) ? XDocument.Load(charPath) : null;
            XDocument? mineChars = chars is null ? null : new XDocument(chars), otherChars = chars is null ? null : new XDocument(chars);
            int dropMine = mineChars is null ? 0 : SplitSave.KeepCharacters(mineChars, p.HostStays ? Stays : Leaves);
            int dropOther = otherChars is null ? 0 : SplitSave.KeepCharacters(otherChars, p.HostStays ? Leaves : Stays);

            string saveName = SplitPackage.NameFor(Path.GetFileNameWithoutExtension(savePath), newShard);
            var package = new SplitPackage(newShard, saveName, File.ReadAllBytes(otherSave), Bytes(otherChars));

            // Своя сторона — поверх сейва отплытия (резервную копию ваниль сделала в SaveGame); ванильный хвост перехода
            // остановлен: раунд начнёт LoadCampaign после передачи (как KO50).
            CoroutineManager.StopCoroutines(WorldAgent.TransitionCoroutine);
            stopped = true;
            SaveUtil.CompressDirectory(mine, savePath);
            mineChars?.Save(charPath);
            string local = KeepLocalCopy(package);
            Plugin.Log($"split: save divided — this shard {ownShard} keeps {(p.HostStays ? p.StaySub + " at the station" : p.DepartedSub + " departing")} "
                + $"({dropMine} character(s) moved out, {botsMine} bot(s)), new shard {newShard} gets {(p.HostStays ? p.DepartedSub : p.StaySub)} ({dropOther} character(s) not its own, {botsOther} bot(s)), "
                + $"package {package.Save.Length / 1024} KB, local copy {local}");
            handoff = new Handoff(nextId++, p, package, clock.Elapsed + AckTimeout);
            Send(handoff);
        }
        catch (Exception e)
        {
            Plugin.Log($"split: FAILED: {e.Message}");
            Tm.Error("split", "failed", ("error", e.Message));
            LastResult = "failed: " + e.Message;
            if (stopped)
            {
                // Хвост перехода уже остановлен — поднять сессию тем, что лежит в сейве, иначе сервер стоит в лобби.
                MultiPlayerCampaign.LoadCampaign(session.DataPath, client: null);
            }
        }
    }

    private static byte[] Bytes(XDocument? doc)
    {
        if (doc is null) { return []; }
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Копия сейва нового шарда в папку сейвов этой машины: не потерять, если новый хост не взял (KO38 — тот же путь холодного
    /// шарда); его можно поднять ванильной «Загрузить» отсюда же или отдать файлом. Папка — ванильная GetSaveFolder: с настройкой
    /// SavePath игрока, её же читает список «Загрузить» (gh:Barotrauma/BarotraumaShared/SharedSource/Utils/SaveUtil.cs:358, :408).
    /// </summary>
    private static string KeepLocalCopy(SplitPackage p)
    {
        string dir = SaveUtil.GetSaveFolder(SaveUtil.SaveType.Multiplayer);
        Directory.CreateDirectory(dir);
        string save = Path.Combine(dir, p.SaveName + ".save");
        File.WriteAllBytes(save, p.Save);
        if (p.CharacterData.Length > 0) { File.WriteAllBytes(MultiPlayerCampaign.GetCharacterDataSavePath(save), p.CharacterData); }
        return save;
    }

    private void Send(Handoff h)
    {
        if (Sink is { } sink)
        {
            sink(h.Package, h.Plan);
            h.Acked = true;
            return;
        }
        var hostClient = h.Plan.NewHost is { } nh ? TransferAgent.FindClient(nh.Key) : null;
        if (hostClient is null)
        {
            Plugin.Log($"split: new host {h.Plan.NewHost?.Name ?? "-"} is not connected — the save stays in the local copy only");
            h.Acked = true;
            return;
        }
        var chunks = SplitPackage.Chunks(h.Package.Encode());
        for (int i = 0; i < chunks.Count; i++)
        {
            Plugin.GameNetwork.SendToClient(hostClient, NetworkHeaders.SplitSave, new SplitSaveNet { Id = h.Id, Index = (ushort)i, Count = (ushort)chunks.Count, Bytes = chunks[i] });
        }
        string endpoint = ServerJoins.SplitHost(hostClient);   // J104: Steam P2P или прямой IP — как ванильно поднимет новый хост
        foreach (var m in h.Plan.Other)
        {
            if (m.Key == h.Plan.NewHost?.Key || TransferAgent.FindClient(m.Key) is not { } c) { continue; }
            Plugin.GameNetwork.SendToClient(c, NetworkHeaders.SplitLeave, new SplitLeaveNet(endpoint, hostClient.Name, h.Package.Shard, h.Package.SaveName));
        }
        Plugin.Log($"split: save of shard {h.Package.Shard} -> {hostClient.Name} in {chunks.Count} chunk(s); {h.Plan.Other.Count - 1} other player(s) told to follow");
    }

    /// <summary>Новый хост подтвердил (или вышло время): другой стороне здесь больше не место; своя сторона — раунд из своего сейва.</summary>
    private void Finish(Handoff h)
    {
        handoff = null;
        if (GameMain.Server is { } server)
        {
            foreach (var m in h.Plan.Other)
            {
                if (TransferAgent.FindClient(m.Key) is { } c && c.Connection != server.OwnerConnection)
                {
                    server.KickClient(c, $"Your crew is now shard {h.Package.Shard} hosted by {h.Plan.NewHost?.Name ?? "-"} (save \"{h.Package.SaveName}\").");
                }
            }
        }
        Splits++;
        LastResult = $"split {Splits}: shard {ownShard} {(h.Plan.HostStays ? "stays at the station" : "departs")}, new shard {h.Package.Shard} "
            + $"\"{h.Package.SaveName}\" {(h.Acked ? "taken" : "NOT confirmed in " + AckTimeout.TotalSeconds + " s")}";
        Plugin.Log("split: " + LastResult);
        Tm.Info("split", "done", ("new_shard", h.Package.Shard), ("acked", h.Acked), ("host_stays", h.Plan.HostStays));
        MultiPlayerCampaign.LoadCampaign(GameMain.GameSession!.DataPath, client: null);
    }
}
