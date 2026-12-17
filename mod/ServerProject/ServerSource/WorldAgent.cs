// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Мир кампании на сервере шарда (этап 7, CLAUDE.md KO44; ИЗМЕНЕНИЯ J65, J66, J68). Без Harmony, только ванильные хуки:
//   RoundEnded (конец GameSession.EndRound, до ProgressWorld — EN167) — снимок публичными членами: тип и фракции локаций,
//     магазины (Location.SaveStores), ключи миссий; Bank и репутация — точка отсчёта наград шага;
//   CampaignSave — <map> нового сейва: разница с прошлым сейвом и снимком = игровое -> хосту журнала черновиком WorldDelta
//     вместе с картой и наградами шага (Bank и репутация «снимок -> сейв» минус сдвиги от журнала);
//   применение слитого мира — в лобби: свой сейв с подменённой <map> (своё у шарда — из своей карты) и ванильный
//     LoadCampaign этого сейва (вариант 1 J65 §4, EN173); хосту — «применил» с отпечатком;
//   или в окне перехода (CLAUDE.md KO50, EN181; ИЗМЕНЕНИЯ J69): после EndGame перехода ванильная корутина LevelTransition ждёт 2,5 с до
//     TryStartGame — она останавливается (CoroutineManager.StopCoroutines, public), дальше то же применение: LoadCampaign
//     сейва перехода с подменённой <map> начинает раунд сам (LoadInitialLevel), как ваниль после рестарта сервера.
// Персонажи и их данные (<сейв>_CharacterData.xml) не трогаются: подменяется только <map> (J66).
using System.Xml.Linq;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class WorldAgent
{
    private CampaignMode? campaign;
    private XElement? prevMap;         // <map> последнего сейва или загрузки
    private XElement? roundSnap;       // снимок на RoundEnded; null — раунда после сейва не было
    private long bankAtRound;
    private readonly Dictionary<string, float> repAtRound = new();
    private long shiftedMoney;
    private readonly Dictionary<string, long> shiftedRep = new();
    private string? stamp;             // слитый мир от хоста
    private XElement? mergedMap;
    private bool needApply;
    private string? applying;
    private string? lastApplied;
    private (string Stamp, uint Round)? markPending;
    private uint? sentRound;           // раунд последнего черновика WorldRound после загрузки
    private uint coveredRound;         // до какого раунда этого шарда журнал вошёл в слитый мир (кадр WorldState)

    /// <summary>Имя ванильной корутины перехода (gh:Barotrauma/BarotraumaShared/SharedSource/GameSession/GameModes/CampaignMode.cs:716).</summary>
    public const string TransitionCoroutine = "LevelTransition";

    /// <summary>Применять слитый мир сам, когда шард в лобби. Самотест выключает — применяет командой.</summary>
    public bool AutoApply { get; set; } = true;

    /// <summary>Не применять сейчас: разделение на станции держит окно перехода (SplitAgent, J86).</summary>
    public Func<bool> Hold { get; set; } = () => false;

    /// <summary>Раунд экономики для отметки (EconomyAgent.CurrentRound до своего сейва).</summary>
    public Func<uint> CurrentRound { get; set; } = () => 0;

    public Action<EconomyFrame> ToHost { get; set; } = _ => { };

    /// <summary>Экономика ещё не отдала хосту Loaded после загрузки (EconomyAgent.LoadPending).</summary>
    public Func<bool> EconomyLoading { get; set; } = () => false;

    /// <summary>Самотест: дописать в новую карту то, что в лобби не случается (убитые, вынесенное), до разницы.</summary>
    public Action<XElement>? BeforeDiff { get; set; }

    public string? Stamp => stamp;

    /// <summary>&lt;map&gt; последнего сейва или загрузки.</summary>
    public XElement? LastMap => prevMap;
    public bool NeedApply => needApply && stamp != lastApplied && Fresh;

    /// <summary>
    /// Слитый мир учёл последний раунд этого шарда. Хост журнала — клиент по сети: кадр, посланный до прихода черновика,
    /// может прийти после него — применение такого мира откатило бы только что сыгранный раунд (и W, EN179). J69.
    /// </summary>
    public bool Fresh => sentRound is not { } r || coveredRound >= r;
    public string? LastApplied => lastApplied;

    // ---------------- Ванильные хуки ----------------

    public void OnCampaignLoad(CampaignMode mode, Option<XElement> loadElement, CampaignSettings settings)
    {
        campaign = mode;
        prevMap = loadElement.TryUnwrap(out var el) && el.Element("map") is { } m ? new XElement(m) : null;
        roundSnap = null;
        applying = null;
        sentRound = null;   // своё состояние = сейв; черновики до загрузки журнал уже взял или они потеряны с раундом
        if (markPending is not null) { Plugin.Log("world: campaign loaded, the mark of the applied world goes after the economy is loaded"); }
    }

    /// <summary>RoundEnded — до шага мира (EN167): граница «игровое | шаговое».</summary>
    public void OnRoundEnded(GameSession session)
    {
        if (session.Campaign is { } c && c == campaign) { Capture(); }
    }

    /// <summary>Снимок конца раунда публичными членами (Map.Save в этот миг не годится — EN170).</summary>
    public void Capture()
    {
        if (campaign?.Map is not { } map) { return; }
        var snap = new XElement("map");
        for (int i = 0; i < map.Locations.Count; i++)
        {
            var loc = map.Locations[i];
            var le = new XElement("location", new XAttribute("i", i), new XAttribute("type", loc.Type.Identifier));
            if (loc.Faction is { } f) { le.SetAttributeValue("Faction", f.Prefab.Identifier); }
            if (loc.SecondaryFaction is { } sf) { le.SetAttributeValue("SecondaryFaction", sf.Prefab.Identifier); }
            loc.SaveStores(le);
            var missions = new XElement("missions");
            foreach (var mission in loc.AvailableMissions)
            {
                // Ключ как в Location.Save (gh:Barotrauma/BarotraumaShared/SharedSource/Map/Map/Location.cs:2779).
                var dest = mission.Locations.All(l => l == loc) ? loc : mission.Locations.FirstOrDefault(l => l != loc);
                missions.Add(new XElement("mission",
                    new XAttribute("prefabid", mission.Prefab.Identifier),
                    new XAttribute("destinationindex", map.Locations.IndexOf(dest)),
                    new XAttribute("origin", map.Locations.IndexOf(mission.OriginLocation))));
            }
            le.Add(missions);
            snap.Add(le);
        }
        roundSnap = snap;
        bankAtRound = campaign.Bank.Balance;
        repAtRound.Clear();
        foreach (var fa in campaign.Factions) { repAtRound[fa.Prefab.Identifier.Value] = fa.Reputation.Value; }
        shiftedMoney = 0;
        shiftedRep.Clear();
        Plugin.Log($"world: round end captured, W {map.WorldStepCount}, bank {bankAtRound}");
    }

    /// <summary>Сдвиг Bank от журнала (EconomyAgent.ShiftBank) — не награда шага.</summary>
    public void OnBankShift(long applied)
    {
        if (roundSnap is not null) { shiftedMoney += applied; }
    }

    /// <summary>Сдвиг репутации от журнала — не награда шага.</summary>
    public void OnRepShift(string faction, long milli)
    {
        if (roundSnap is not null) { shiftedRep[faction] = (shiftedRep.TryGetValue(faction, out long v) ? v : 0) + milli; }
    }

    /// <summary>CampaignSave: применить слитый мир или отдать разницу раунда. Вызывать ДО EconomyAgent (раунд до прибавки).</summary>
    public void OnCampaignSave(CampaignMode mode, XElement modeElement)
    {
        if (mode != campaign || modeElement.Element("map") is not { } map) { return; }
        if (applying is { } st && mergedMap is not null)
        {
            var mine = WorldMap.ForShard(mergedMap, map);
            map.ReplaceWith(mine);
            applying = null;
            lastApplied = st;
            roundSnap = null;
            prevMap = new XElement(mine);
            Plugin.Log($"world: merged world {st} written into the save, hash {WorldMap.Hash(mine)}");
            Tm.Info("world", "applied", ("stamp", st), ("w", mine.Attribute("worldstepcount")?.Value));
            // Отметка — после загрузки и после Loaded экономики: компенсация (J66) сдвинет Bank и репутацию уже загруженной
            // кампании; сдвиг посреди сейва записал бы журнал с ней, а игру — без неё (EconomyHost.OnLoaded сверяет по журналу сейва).
            markPending = (st, CurrentRound());
            return;
        }
        if (roundSnap is not null && prevMap is not null)
        {
            BeforeDiff?.Invoke(map);
            BeforeDiff = null;
            var game = WorldMap.Diff(prevMap, roundSnap, map);
            long money = campaign!.Bank.Balance - bankAtRound - shiftedMoney;
            var rep = new List<(string, long)>();
            foreach (var fa in campaign.Factions)
            {
                string id = fa.Prefab.Identifier.Value;
                long d = (long)Math.Round((fa.Reputation.Value - (repAtRound.TryGetValue(id, out float was) ? was : fa.Reputation.Value)) * 1000)
                    - (shiftedRep.TryGetValue(id, out long sh) ? sh : 0);
                if (d != 0) { rep.Add((id, d)); }
            }
            uint wBefore = uint.TryParse(prevMap.Attribute("worldstepcount")?.Value, out uint wb) ? wb : 0;
            uint wAfter = uint.TryParse(map.Attribute("worldstepcount")?.Value, out uint wa) ? wa : 0;
            var blob = new WorldBlob(wBefore, new Dictionary<ushort, uint>(), [], money, rep, WorldBlob.Pack(game), WorldBlob.Pack(map));
            uint round = CurrentRound();
            Plugin.Log($"world: round {round} W {wBefore}->{wAfter}, game changes {game.Elements().Count()}, step rewards money {money}, rep [{string.Join(" ", rep.Select(r => $"{r.Item1}{r.Item2:+0;-0}"))}]");
            Tm.Info("world", "round", ("round", round), ("w_before", wBefore), ("w_after", wAfter), ("changes", game.Elements().Count()), ("step_money", money));
            ToHost(new EconomyFrame(EconomyKind.WorldRound, wAfter, round, Text: FinaleAgent.Endings(mode).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Xml: Convert.ToBase64String(blob.Encode())));
            sentRound = round;
        }
        roundSnap = null;
        prevMap = new XElement(map);
    }

    // ---------------- Хост журнала ----------------

    public void OnHostFrame(EconomyFrame f)
    {
        if (f.Kind != EconomyKind.WorldState) { return; }
        if (f.Xml.Length == 0)
        {
            // Мира в журнале нет: финал сбросил его (J86) — прежний слитый не применять.
            if (stamp is not null) { Plugin.Log($"world: the journal has no merged world now (campaign end) — {stamp} dropped"); }
            stamp = null;
            mergedMap = null;
            needApply = false;
            return;
        }
        stamp = f.Text;
        mergedMap = XElement.Parse(f.Xml);
        needApply = f.IsNew;
        coveredRound = f.Manifest?.Where(l => l.Store == EconomyFrame.WorldIncluded).Select(l => (uint)l.Quantity).FirstOrDefault() ?? 0;
        Plugin.Log($"world: merged {stamp} from the journal, leader shard {f.Amount}, W {f.Round}, this shard's rounds up to {coveredRound}"
            + (NeedApply ? " — this shard should load it" : needApply && !Fresh ? $" — older than this shard's round {sentRound}, waiting for the next" : ""));
    }

    // ---------------- Применение ----------------

    private bool Loaded => campaign is not null && GameMain.GameSession?.Campaign == campaign && !GameMain.GameSession.IsRunning;

    /// <summary>В лобби: кампания загружена, раунд не идёт, перехода нет.</summary>
    public bool InLobby => Loaded && !CoroutineManager.IsCoroutineRunning(TransitionCoroutine);

    /// <summary>
    /// Окно перехода (EN181): корутина LevelTransition после EndGame (GameStarted снят) ждёт EndTransitionDuration/2 до
    /// TryStartGame; сейв перехода уже записан. Без финала кампании: EndCampaign ставит IsFirstRound, а следующий раунд
    /// ваниль тогда не начинает (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:427 ; :477).
    /// </summary>
    public bool InTransitionWindow => Loaded && CoroutineManager.IsCoroutineRunning(TransitionCoroutine)
        && GameMain.Server is { GameStarted: false } && !campaign!.IsFirstRound;

    public void Update()
    {
        // Отметке лобби не нужно: LoadCampaign сам начинает раунд (EN180); нужна загруженная кампания и Loaded экономики.
        if (markPending is { } mark && campaign is not null && GameMain.GameSession?.Campaign == campaign && !EconomyLoading())
        {
            markPending = null;
            ToHost(new EconomyFrame(EconomyKind.WorldApplied, FinaleAgent.Endings(campaign), mark.Round, Text: mark.Stamp));
            Plugin.Log($"world: applied {mark.Stamp} — mark to the journal (round {mark.Round})");
            return;
        }
        if (AutoApply && NeedApply && applying is null && markPending is null && !Hold())
        {
            if (InTransitionWindow) { ApplyInTransition(); }
            else if (InLobby) { Apply(); }
        }
    }

    /// <summary>Загружен ли слитый мир и отправлена ли отметка.</summary>
    public bool Settled => markPending is null && applying is null;

    /// <summary>
    /// CLAUDE.md KO50; ИЗМЕНЕНИЯ J69: в окне перехода — остановить ванильную корутину до её TryStartGame (всё, что она делает до ожидания,
    /// сделано: переход, шаг мира, сейв, EndGame, NextLevel) и применить; LoadCampaign начнёт раунд сам (LoadInitialLevel ->
    /// TryStartGame), иначе LoadNewLevel отказал бы «Level transition already running», а хвост перехода начал бы раунд новой
    /// кампании без NextLevel (EN181). Не вышло — раунд начинает TryStartGame, как хвост перехода.
    /// </summary>
    public bool ApplyInTransition()
    {
        if (!InTransitionWindow || mergedMap is null || stamp is null) { return false; }
        Plugin.Log($"world: transition window — vanilla {TransitionCoroutine} stopped before its TryStartGame, the merged world loads and starts the round");
        CoroutineManager.StopCoroutines(TransitionCoroutine);
        if (Apply()) { return true; }
        if (GameMain.Server is { GameStarted: false } server)
        {
            Plugin.Log($"world: apply in the transition window failed — vanilla TryStartGame as the transition would: {server.TryStartGame()}");
        }
        return false;
    }

    /// <summary>Сейв с подменённой картой и ванильная загрузка этого сейва (EN173). false — нечего или не в лобби.</summary>
    public bool Apply()
    {
        if (mergedMap is null || stamp is null || !InLobby)
        {
            Plugin.Log($"world: cannot apply — {(stamp is null ? "no merged world" : !InLobby ? "not in the lobby (round running or campaign not loaded)" : "no map")}");
            return false;
        }
        var path = GameMain.GameSession!.DataPath;
        Plugin.Log($"world: applying {stamp}: save with the merged map, then load it");
        applying = stamp;
        SaveUtil.SaveGame(path);
        if (applying is not null)
        {
            applying = null;
            Plugin.Log("world: apply failed — the save hook did not run");
            return false;
        }
        MultiPlayerCampaign.LoadCampaign(GameMain.GameSession.DataPath, client: null);
        if (GameMain.GameSession?.Campaign != campaign) { markPending = null; Plugin.Log("world: load after apply failed — no mark"); return false; }
        return true;
    }
}
