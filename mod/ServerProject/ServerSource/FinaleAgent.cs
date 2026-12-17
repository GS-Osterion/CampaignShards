// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Финал кампании (CLAUDE.md SH51–SH52; ИЗМЕНЕНИЯ J86): «Сброс компании для всех, поскольку у нас 1 компания» (Lenin40k).
// Шард, где одолели финал, — ванильный EndCampaign (EN192); его хук (PluginCampaignEndDelegate) — операция журнала
// «конец кампании» с номером петли. Шард, у которого петля по журналу больше своей (ванильный campaign.endings), на ближайшей
// границе раунда — окно перехода (KO50) или лобби, холодный — при подъёме — зовёт тот же ванильный EndCampaign, пишет
// ванильный сейв и LoadCampaign: все на первом аванпосте, персонажи, кошелёк и подлодки — как у ванильной петли. Без Harmony.
// Репутация общая (журнал): сброс шарда финала уходит в журнал обычными Rep (EconomyAgent.Observe), остальным — RepDelta;
// у них EndCampaign репутацию не трогает (вернуть как было), иначе сброс лёг бы дважды. Мир прежней петли журнал бросает (J86).
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class FinaleAgent(WorldAgent world)
{
    private static readonly Identifier EndingsKey = "campaign.endings".ToIdentifier();
    private const int MaxLoopsAtOnce = 16;

    private CampaignMode? campaign;
    private bool applying;
    private uint target;

    /// <summary>Разделение или слияние в работе — финал ждёт их (они тоже правят сейв и делают LoadCampaign).</summary>
    public Func<bool> Hold { get; set; } = () => false;

    /// <summary>Кадр узлу хоста, у которого журнал (EconomyAgent.SendToHost).</summary>
    public Action<EconomyFrame> ToHost { get; set; } = _ => { };

    public string? LastResult { get; private set; }

    public int Applied { get; private set; }

    /// <summary>Петля по журналу (последняя от хоста).</summary>
    public uint JournalLoop => target;

    public static int Endings(CampaignMode c) => c.CampaignMetadata?.GetInt(EndingsKey, 0) ?? 0;

    private bool Loaded => campaign is not null && GameMain.GameSession?.Campaign == campaign;

    /// <summary>Петля журнала впереди своей — WorldAgent не применяет мир в этом окне (после финала карта другая).</summary>
    public bool Pending => Loaded && target > Endings(campaign!);

    public void OnCampaignLoad(CampaignMode mode)
    {
        campaign = mode;
        // Хост пришлёт петлю после Loaded (EconomyHost: ready -> CampaignLoop); старая — от прошлой загрузки.
        target = 0;
    }

    /// <summary>Ванильный хук EndCampaign: зовётся ДО того, как ваниль прибавит campaign.endings (CampaignMode.cs:1206, :1251).</summary>
    public void OnCampaignEnd(CampaignMode mode)
    {
        if (applying) { return; }
        uint loop = (uint)Endings(mode) + 1;
        // Сброс репутации — не награда шага мира (иначе компенсация брошенной ветки, J66, вернула бы его журналу).
        foreach (var f in mode.Factions)
        {
            long milli = (long)Math.Round((f.Prefab.InitialReputation - f.Reputation.Value) * 1000);
            if (milli != 0) { world.OnRepShift(f.Prefab.Identifier.Value, milli); }
        }
        Plugin.Log($"finale: the campaign ended on this shard — loop {loop} to the journal, other shards reset at their round boundary");
        Tm.Info("finale", "end", ("loop", loop));
        ToHost(new EconomyFrame(EconomyKind.CampaignEnd, loop));
    }

    public void OnHostFrame(EconomyFrame f)
    {
        if (f.Kind != EconomyKind.CampaignLoop) { return; }
        target = (uint)Math.Max(0, f.Amount);
        if (Loaded && target > Endings(campaign!))
        {
            Plugin.Log($"finale: the campaign ended on another shard (loop {target}, this shard {Endings(campaign!)}) — reset at the nearest round boundary");
            Tm.Info("finale", "pending", ("loop", target), ("own", Endings(campaign!)));
        }
    }

    public void Update()
    {
        if (!Pending || Hold() || !world.Settled || !(world.InTransitionWindow || world.InLobby)) { return; }
        Apply();
    }

    private void Apply()
    {
        var c = campaign!;
        var session = GameMain.GameSession!;
        bool window = world.InTransitionWindow;
        int before = Endings(c);
        var rep = c.Factions.Select(f => (f, f.Reputation.Value)).ToList();
        try
        {
            // Как KO50: ванильный хвост перехода (его сейв уже записан) остановлен; раунд начнёт LoadCampaign из сейва после финала.
            if (window) { CoroutineManager.StopCoroutines(WorldAgent.TransitionCoroutine); }
            applying = true;
            for (int i = 0; i < MaxLoopsAtOnce && Endings(c) < target; i++) { c.EndCampaign(); }
            foreach (var (f, value) in rep) { f.Reputation.SetReputation(value); }
        }
        finally { applying = false; }
        SaveUtil.SaveGame(session.DataPath);
        Applied++;
        LastResult = $"campaign reset: loop {before} -> {Endings(c)} (journal {target}) {(window ? "in the transition window" : "in the lobby")}";
        Plugin.Log("finale: " + LastResult);
        Tm.Info("finale", "applied", ("from", before), ("to", Endings(c)), ("window", window));
        MultiPlayerCampaign.LoadCampaign(session.DataPath, client: null);
    }
}
