// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Неповторяемые события в нескольких экземплярах одного уровня (Q38 решён; CLAUDE.md EN206, SH63; ИЗМЕНЕНИЯ J96).
//   свои: раз в секунду публичный EventManager.FinishedEvents (EventManager.cs:126); завершилось событие набора OncePerLevel
//   (сам набор или предок) или Exhaustible -> заявка хосту журнала (EventClaims), один раз на уровень и событие;
//   чужие: заявка -> ванильный LevelData уровня на карте этого шарда: NonRepeatableEvents (IsLevelSuitable, EventManager.cs:790)
//   или ExhaustEventSet (CreateEvents, EventManager.cs:581) — ваниль сама больше не выберет событие; Harmony не нужен.
//   «event:» — и в сейв мода (элемент режима кампании), после загрузки (в том числе слитого мира, KO48) вносится заново.
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class EventClaimAgent
{
    private static readonly TimeSpan ScanPeriod = TimeSpan.FromSeconds(1);

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly HashSet<Event> seen = new();
    private EventClaims claims = new();
    private TimeSpan nextScan;
    private bool dirty;

    /// <summary>Куда идут заявки — к хосту журнала (EconomyAgent.SendToHost).</summary>
    public Action<EconomyFrame> ToHost { get; set; } = _ => { };

    public int Count => claims.Count;

    /// <summary>CampaignLoad: заявки из сейва мода; внести в карту, как только она есть (Update).</summary>
    public void OnCampaignLoad(XElement? modeElement)
    {
        claims = EventClaims.FromSave(modeElement);
        seen.Clear();
        dirty = true;
        if (claims.Count > 0) { Plugin.Log($"events: {claims.Count} claim(s) of non-repeatable events from the save"); }
    }

    public void OnCampaignSave(XElement modeElement)
    {
        modeElement.Element(EventClaims.XmlName)?.Remove();
        if (claims.Kept.Count > 0) { modeElement.Add(claims.ToXml()); }
    }

    /// <summary>Кадр ClaimIn от хоста журнала: заявка другого шарда.</summary>
    public void OnHostFrame(EconomyFrame f)
    {
        if (f.Kind != EconomyKind.ClaimIn) { return; }
        ushort level = (ushort)f.Amount;
        if (!claims.Add(level, f.Text)) { return; }
        Plugin.Log($"events: shard {f.Round} claimed {f.Text} on level {level}: {Apply(level, f.Text)}");
        Tm.Info("events", "claim.in", ("from", f.Round), ("level", level), ("claim", f.Text));
    }

    public void Update()
    {
        if (GameMain.GameSession?.Campaign is not { Map: { } map }) { return; }
        if (dirty)
        {
            dirty = false;
            int n = claims.Kept.Count(k => Apply(k.Level, k.Claim) == "applied");
            if (n > 0) { Plugin.Log($"events: {n} claim(s) from the save put into the map"); }
        }
        if (GameMain.GameSession.IsRunning != true || GameMain.GameSession.EventManager is not { } events || Level.Loaded?.LevelData is not { } data) { return; }
        TimeSpan now = clock.Elapsed;
        if (now < nextScan) { return; }
        nextScan = now + ScanPeriod;
        if (LevelOf(map, data) is not { } level) { return; }
        foreach (var e in events.FinishedEvents)
        {
            if (!seen.Add(e) || e.ParentSet is not { } set) { continue; }
            foreach (string claim in ClaimsOf(e, set))
            {
                if (!claims.Add(level, claim)) { continue; }
                ToHost(new EconomyFrame(EconomyKind.ClaimOut, level, Text: claim));
                Plugin.Log($"events: {e.Prefab?.Identifier} finished here first — claimed {claim} on level {level}");
                Tm.Info("events", "claim.out", ("level", level), ("claim", claim));
            }
        }
    }

    /// <summary>Заявки завершённого события: как ваниль на конце раунда (StoreEventDataAtRoundEnd, EventManager.cs:525).</summary>
    private static IEnumerable<string> ClaimsOf(Event e, EventSet set)
    {
        for (var s = set; s is not null; s = s.ParentSet)
        {
            if (s.OncePerLevel && e.Prefab is { } p && !p.Identifier.IsEmpty)
            {
                yield return EventClaims.ForEvent(p.Identifier.Value);
                break;
            }
        }
        if (set.Exhaustible && !set.Identifier.IsEmpty) { yield return EventClaims.ForSet(set.Identifier.Value); }
    }

    private static ushort? LevelOf(Map map, LevelData data)
    {
        int i = map.Locations.FindIndex(l => l.LevelData == data);
        if (i >= 0) { return EventClaims.LocationLevel(i); }
        int c = map.Connections.FindIndex(l => l.LevelData == data);
        return c >= 0 ? EventClaims.ConnectionLevel(c) : null;
    }

    /// <summary>Внести заявку в ванильный LevelData уровня на карте этого шарда.</summary>
    private static string Apply(ushort level, string claim)
    {
        if (GameMain.GameSession?.Campaign?.Map is not { } map) { return "later (no map yet)"; }
        var (connection, index) = EventClaims.Decode(level);
        LevelData? data = connection
            ? (index < map.Connections.Count ? map.Connections[index].LevelData : null)
            : (index < map.Locations.Count ? map.Locations[index].LevelData : null);
        if (data is null) { return "no such level here"; }
        if (claim.StartsWith(EventClaims.EventPrefix, StringComparison.Ordinal))
        {
            var id = claim[EventClaims.EventPrefix.Length..].ToIdentifier();
            if (data.NonRepeatableEvents.Contains(id)) { return "already non-repeatable"; }
            data.NonRepeatableEvents.Add(id);
            return "applied";
        }
        var setId = claim[EventClaims.SetPrefix.Length..].ToIdentifier();
        if (FindSet(EventSet.Prefabs, setId) is not { } set) { return "no such event set here"; }
        if (data.IsEventSetExhausted(set)) { return "already exhausted"; }
        data.ExhaustEventSet(set);
        return "applied";
    }

    private static EventSet? FindSet(IEnumerable<EventSet> sets, Identifier id)
    {
        foreach (var s in sets)
        {
            if (s.Identifier == id) { return s; }
            if (FindSet(s.ChildSets, id) is { } child) { return child; }
        }
        return null;
    }
}
