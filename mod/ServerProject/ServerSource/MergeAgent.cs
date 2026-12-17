// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Обратное слияние (CLAUDE.md SH50; ИЗМЕНЕНИЯ J86): шард, пришедший к станции, где стоит другой шард кампании, предлагает
// слияние (ShardMerge.Offer); стоящий дольше закрывается: пакет своего сейва — прибывшему (тот же путь, что сейв нового
// шарда при разделении, KO14), игроки — переносом (PE), квота — в пул (KO14). Прибывший в ближайшем окне перехода (KO50)
// или в лобби вносит в свой сейв подлодки закрывшегося, которых у него нет, и данные персонажей тех, кого у него нет, —
// и LoadCampaign. Без Harmony; сейв — ванильный.
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class MergeAgent(ushort ownShard, TransferAgent transfer, WorldAgent world)
{
    private static readonly TimeSpan OfferPeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OwnerLast = TimeSpan.FromSeconds(60);

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly SplitAssembler assembler = new();
    private readonly Dictionary<ushort, TimeSpan> offered = new();
    private CampaignMode? campaign;
    private TimeSpan? stationSince;
    private SplitPackage? absorb;
    private (ushort Into, TimeSpan Since, bool OwnerSent)? closing;
    private uint nextId = (uint)Environment.TickCount ^ 0x5A5A5A5A;

    /// <summary>Другие шарды кампании и их локации (TeamsAgent.Known — Heartbeat-ы через клиента-хоста).</summary>
    public Func<IEnumerable<TeamSighting>> Known { get; set; } = () => [];

    /// <summary>Квоту закрывшегося шарда — в пул (KO14): кадр Leave узлу хоста, у которого журнал.</summary>
    public Action Leave { get; set; } = () => { };

    /// <summary>Слияние ждёт окна: WorldAgent не применяет мир в этом окне.</summary>
    public bool Pending => absorb is not null;

    /// <summary>Шард закрылся слиянием — больше не предлагает и не принимает.</summary>
    public bool Closed => closing is not null;

    public string? LastResult { get; private set; }

    public int Absorbed { get; private set; }

    public void OnCampaignLoad(CampaignMode mode)
    {
        campaign = mode;
        stationSince = null;
        offered.Clear();
    }

    private bool Loaded => campaign is not null && GameMain.GameSession?.Campaign == campaign;

    private bool AtStationRound => Loaded && GameMain.GameSession!.IsRunning && Level.Loaded is { Type: LevelData.LevelType.Outpost };

    private int OwnLocation => Loaded ? campaign!.Map?.CurrentLocationIndex ?? -1 : -1;

    public void Update()
    {
        var now = clock.Elapsed;
        if (absorb is not null && (world.InTransitionWindow || world.InLobby)) { Absorb(); }
        if (closing is { } c) { CloseTick(c, now); return; }
        if (!AtStationRound) { stationSince = null; return; }
        stationSince ??= now;
        int here = OwnLocation;
        if (here < 0) { return; }
        foreach (var s in Known().Where(k => k.Shard != ownShard && k.LocationIndex == here))
        {
            if (offered.TryGetValue(s.Shard, out var last) && now - last < OfferPeriod) { continue; }
            offered[s.Shard] = now;
            uint secs = (uint)(now - stationSince.Value).TotalSeconds;
            transfer.Link.Send(s.Shard, MsgType.ShardMerge, new MergeBody(MergeKind.Offer, here, secs).Encode());
            Plugin.Log($"merge: shard {s.Shard} is at this station too ({s.Location}) — offered to merge into this shard ({secs} s here)");
            Tm.Info("merge", "offer", ("to", s.Shard), ("secs", secs));
        }
    }

    // ---------------- Кадры ----------------

    public void OnFrame(ushort from, byte[] payload)
    {
        MergeBody body;
        try { body = MergeBody.Decode(payload); }
        catch (MalformedFrameException e)
        {
            Plugin.Log($"merge: drop malformed frame from shard {from}: {e.Message}");
            Tm.Error("merge", "malformed", ("from", from), ("error", e.Message));
            return;
        }
        if (body.Kind == MergeKind.Offer) { OnOffer(from, body); }
        else { OnChunk(from, body); }
    }

    private void OnOffer(ushort from, MergeBody offer)
    {
        if (closing is not null || absorb is not null || from == ownShard) { return; }
        if (!AtStationRound || OwnLocation != offer.Location || stationSince is not { } since)
        {
            Plugin.Log($"merge: offer from shard {from} for location {offer.Location} — this shard is not in a round at that station, ignored");
            return;
        }
        uint mine = (uint)(clock.Elapsed - since).TotalSeconds;
        // Принимает тот, кто пришёл позже (стоит меньше); поровну — шард с меньшим номером.
        if (offer.Id > mine || (offer.Id == mine && from > ownShard))
        {
            Plugin.Log($"merge: shard {from} has been at this station longer ({offer.Id} s vs {mine} s) — it merges into this one");
            return;
        }
        Close(from, offer.Location);
    }

    /// <summary>
    /// Закрыть шард в шард <paramref name="into"/>: пакет своего сейва (последний ванильный сейв — граница раунда),
    /// перенос игроков (владелец — последним: его клиент — туннель к другим шардам), квота в пул.
    /// </summary>
    public void Close(ushort into, int location)
    {
        if (!Loaded || GameMain.GameSession is not { } session) { Plugin.Log("merge: no campaign loaded — nothing to close"); return; }
        string savePath = session.DataPath.SavePath;
        string charPath = MultiPlayerCampaign.GetCharacterDataSavePath(savePath);
        var package = new SplitPackage(ownShard, Path.GetFileNameWithoutExtension(savePath), File.ReadAllBytes(savePath),
            File.Exists(charPath) ? File.ReadAllBytes(charPath) : []);
        var chunks = SplitPackage.Chunks(package.Encode());
        uint id = nextId++;
        for (int i = 0; i < chunks.Count; i++)
        {
            transfer.Link.Send(into, MsgType.ShardMerge, new MergeBody(MergeKind.Chunk, location, id, (ushort)i, (ushort)chunks.Count, chunks[i]).Encode());
        }
        closing = (into, clock.Elapsed, false);
        Leave();
        int moving = 0;
        if (GameMain.Server is { } server)
        {
            foreach (var c in server.ConnectedClients.Where(c => c.Connection != server.OwnerConnection))
            {
                var start = transfer.Manager.Begin(TransferAgent.KeyOf(c), into, transfer.Now);
                Plugin.Log($"merge: {c.Name} -> shard {into}: {(start.Ok ? start.Transfer?.ToString() : "refused: " + start.Error)}");
                if (start.Ok) { moving++; }
            }
        }
        LastResult = $"closed into shard {into}: save package {package.Save.Length / 1024} KB in {chunks.Count} chunk(s), {moving} player(s) moving";
        Plugin.Log("merge: " + LastResult);
        Tm.Info("merge", "closed", ("into", into), ("kb", package.Save.Length / 1024), ("moving", moving));
    }

    private void CloseTick((ushort Into, TimeSpan Since, bool OwnerSent) c, TimeSpan now)
    {
        if (c.OwnerSent || GameMain.Server is not { } server) { return; }
        bool othersGone = server.ConnectedClients.All(x => x.Connection == server.OwnerConnection);
        if (!othersGone && now - c.Since < OwnerLast) { return; }
        closing = c with { OwnerSent = true };
        if (server.ConnectedClients.FirstOrDefault(x => x.Connection == server.OwnerConnection) is not { } owner) { return; }
        var start = transfer.Manager.Begin(TransferAgent.KeyOf(owner), c.Into, transfer.Now);
        Plugin.Log($"merge: host {owner.Name} -> shard {c.Into} last: {(start.Ok ? start.Transfer?.ToString() : "refused: " + start.Error)}");
    }

    private void OnChunk(ushort from, MergeBody chunk)
    {
        if (!offered.ContainsKey(from))
        {
            Plugin.Log($"merge: save chunk from shard {from} without an offer from this shard — dropped");
            Tm.Warn("merge", "unasked", ("from", from));
            return;
        }
        SplitPackage? p;
        try { p = assembler.Add(chunk.Id, chunk.Index, chunk.Count, chunk.Bytes ?? []); }
        catch (MalformedFrameException e)
        {
            Plugin.Log($"merge: bad save package from shard {from}: {e.Message}");
            return;
        }
        if (p is null) { return; }
        if (p.Shard != from) { Plugin.Log($"merge: package of shard {p.Shard} came from shard {from} — dropped"); return; }
        absorb = p;
        Plugin.Log($"merge: shard {from} closed into this one — its save ({p.Save.Length / 1024} KB) waits for the round boundary");
        Tm.Info("merge", "package", ("from", from), ("kb", p.Save.Length / 1024));
    }

    /// <summary>Самотест: принять пакет без предложения (шины нет между самотестами с разными каталогами).</summary>
    public void Expect(ushort from) => offered[from] = clock.Elapsed;

    // ---------------- Внести закрывшийся шард в свой сейв ----------------

    private void Absorb()
    {
        var p = absorb!;
        absorb = null;
        var session = GameMain.GameSession!;
        string savePath = session.DataPath.SavePath;
        string charPath = MultiPlayerCampaign.GetCharacterDataSavePath(savePath);
        string work = Path.Combine(Path.GetTempPath(), "CampaignShards_merge", $"s{ownShard}_{Environment.ProcessId}");
        bool window = world.InTransitionWindow;
        bool stopped = false;
        try
        {
            if (Directory.Exists(work)) { Directory.Delete(work, recursive: true); }
            string mineDir = Path.Combine(work, "mine"), otherDir = Path.Combine(work, "other");
            string otherSave = Path.Combine(work, "other.save");
            Directory.CreateDirectory(mineDir);
            Directory.CreateDirectory(otherDir);
            File.WriteAllBytes(otherSave, p.Save);
            SaveUtil.DecompressToDirectory(savePath, mineDir);
            SaveUtil.DecompressToDirectory(otherSave, otherDir);
            string gsPath = Path.Combine(mineDir, SplitSave.GameSessionFile);
            var mine = XDocument.Load(gsPath);
            var other = XDocument.Load(Path.Combine(otherDir, SplitSave.GameSessionFile));
            var subs = SplitSave.AbsorbSubs(mine, mineDir, other, otherDir);
            int bots = SplitSave.AbsorbBots(mine, other);
            var chars = File.Exists(charPath) ? XDocument.Load(charPath) : new XDocument(new XElement("CharacterData"));
            int people = p.CharacterData.Length == 0 ? 0 : SplitSave.AbsorbCharacters(chars, XDocument.Load(new MemoryStream(p.CharacterData)));
            if (subs.Count == 0 && people == 0 && bots == 0)
            {
                LastResult = $"absorbed shard {p.Shard}: nothing new (subs and characters already here)";
                Plugin.Log("merge: " + LastResult);
                Absorbed++;
                return;
            }
            mine.Save(gsPath);
            if (window)
            {
                // Как KO50: ванильный хвост перехода остановлен, раунд начнёт LoadCampaign из правленого сейва.
                CoroutineManager.StopCoroutines(WorldAgent.TransitionCoroutine);
                stopped = true;
            }
            SaveUtil.CompressDirectory(mineDir, savePath);
            chars.Save(charPath);
            Absorbed++;
            LastResult = $"absorbed shard {p.Shard}: sub(s) back in the list: {(subs.Count == 0 ? "-" : string.Join(", ", subs))}; {people} character(s) of its players; {bots} bot(s)";
            Plugin.Log("merge: " + LastResult + (window ? " (transition window)" : " (lobby)"));
            Tm.Info("merge", "absorbed", ("from", p.Shard), ("subs", subs.Count), ("characters", people), ("bots", bots));
            MultiPlayerCampaign.LoadCampaign(session.DataPath, client: null);
        }
        catch (Exception e)
        {
            LastResult = "absorb failed: " + e.Message;
            Plugin.Log("merge: " + LastResult);
            Tm.Error("merge", "absorb_failed", ("error", e.Message));
            if (stopped) { MultiPlayerCampaign.LoadCampaign(session.DataPath, client: null); }
        }
    }
}
