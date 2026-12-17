// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Самотест разделения, обратного слияния и финала (сценарий --split; CLAUDE.md SH47–SH53, KO14; ИЗМЕНЕНИЯ J86) — команды
// ColdSelfTest. Игроков нет: план разделения задаёт команда (SplitAgent.Plan), пакет сейва нового шарда — файлом шины
// (<bus>/split/<шард>.pkg; новый шард поднимается из него: CAMPAIGNSHARDS_SPLIT_FROM), слияние — каналом переноса (FileBusLink).
// CAMPAIGNSHARDS_SPLIT=1 — шард 1 один (без выравнивания с шардом 2: тот появится из разделения).
//   addsub                — вторая подлодка во владение (как ванильная покупка без цены, GameSession.TryPurchaseSubmarine), сейв;
//                           «cold selftest: addsub saved <подлодка>»
//   split <подлодка|auto>  — разделение на ближайшем окне перехода: этот шард уходит с основной, новый — у станции с <подлодкой>;
//                           хвост ванильного перехода (как wtransition); «cold selftest: split done …»
//   sobserve <метка> [peer] — как observe плюс подлодки, локация, петля, сепаратисты, записи мира
//   finale <метка>        — ванильный EndCampaign, как переход End (EndRound -> EndCampaign -> сейв -> EndGame); ждать петлю в журнале
//   fapply <метка> <петля> — дождаться, пока агент финала применит петлю (окно перехода — хвост ванильного перехода; лобби — само)
//   mexpect <шард>        — принять пакет слияния от шарда без предложения (Known самотеста пуст)
//   merge <шард>          — закрыть этот шард в <шард>: пакет сейва, квота в пул; ждать квоту 0 в журнале
//   mabsorb               — дождаться, пока пакет внесён на ближайшей границе раунда (лобби — сразу; раунд — хвост перехода)
using System.Globalization;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed partial class ColdSelfTest
{
    private readonly SplitAgent? split;
    private readonly MergeAgent? merge;
    private readonly FinaleAgent? finale;
    private readonly bool solo = Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_SPLIT") == "1";
    private readonly string splitFrom = Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_SPLIT_FROM") ?? "";
    private string addedSub = "";
    private int countBefore;
    private bool tailStarted;
    private int absorbedBefore;

    private void InitSplit()
    {
        if (!solo || split is null) { return; }
        split.Sink = (package, plan) =>
        {
            string dir = Path.Combine(bus, "split");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"{package.Shard}.pkg");
            File.WriteAllBytes(file + ".tmp", package.Encode());
            File.Move(file + ".tmp", file, overwrite: true);
            Plugin.Log($"cold selftest: split package of shard {package.Shard} ({package.Save.Length / 1024} KB save, {package.CharacterData.Length} B characters) -> {file}");
        };
    }

    /// <summary>Новый шард из разделения: сейв и данные персонажей пакета — на место своего сейва (как SplitClient.OnSave у хоста).</summary>
    private void UnpackSplit()
    {
        if (splitFrom.Length == 0 || !File.Exists(splitFrom)) { return; }
        var p = SplitPackage.Decode(File.ReadAllBytes(splitFrom));
        if (p.Shard != shard) { Fail($"split package is for shard {p.Shard}, this is shard {shard}"); return; }
        File.WriteAllBytes(save, p.Save);
        string chars = MultiPlayerCampaign.GetCharacterDataSavePath(save);
        if (p.CharacterData.Length > 0) { File.WriteAllBytes(chars, p.CharacterData); }
        else if (File.Exists(chars)) { File.Delete(chars); }
        Plugin.Log($"cold selftest: new shard {shard} from the split package \"{p.SaveName}\" ({p.Save.Length / 1024} KB) -> {save}");
    }

    private bool SplitCommand(string[] c) =>
        c[0] switch
        {
            "addsub" => DoAddSub(),
            "split" => DoSplit(c[1]),
            "sobserve" => DoObserve(c[1], c.Length > 2 && c[2] == "peer", splitToo: true),
            "finale" => DoFinale(c[1]),
            "fapply" => DoFinaleApply(c[1], uint.Parse(c[2], CultureInfo.InvariantCulture)),
            "mexpect" => DoExpect(ushort.Parse(c[1], CultureInfo.InvariantCulture)),
            "merge" => DoMergeClose(ushort.Parse(c[1], CultureInfo.InvariantCulture)),
            "mabsorb" => DoAbsorb(),
            _ => throw new ArgumentException($"unknown command {c[0]}"),
        };

    private bool Running => GameMain.Server is { GameStarted: true } && GameMain.GameSession is { IsRunning: true };

    private bool InTransition => CoroutineManager.IsCoroutineRunning(WorldAgent.TransitionCoroutine);

    /// <summary>Раунд идёт — можно начинать переход; нет — начать его (как wtransition) и ждать.</summary>
    private bool EnsureRound(string what)
    {
        if (Running) { lobbyWaitLogged = false; return true; }
        if (CoroutineManager.IsCoroutineRunning("InitiateStartGame") || InTransition) { return false; }
        if (clock.Elapsed - cmdAt > TimeSpan.FromSeconds(120)) { Fail($"{what}: no running round in 120 s"); return false; }
        if (!lobbyWaitLogged) { Plugin.Log($"cold selftest: {what} starts a round first: {GameMain.Server!.TryStartGame()}"); lobbyWaitLogged = true; }
        return false;
    }

    private void StartTail(string what)
    {
        tailReached = false;
        windowSeen = false;
        CoroutineManager.StartCoroutine(VanillaTransitionTail(0, "-"), WorldAgent.TransitionCoroutine);
        Plugin.Log($"cold selftest: {what}: {WorldAgent.TransitionCoroutine} started (vanilla transition tail)");
        applyAt = clock.Elapsed;
    }

    /// <summary>Хеш журнала не меняется 3 с: кадры после разделения, финала или слияния осели.</summary>
    private bool Calm => clock.Elapsed - hashSince >= TimeSpan.FromSeconds(3);

    private bool DoAddSub()
    {
        if (cmdStep == 0)
        {
            var session = GameMain.GameSession!;
            var sub = SubmarineInfo.SavedSubmarines.Where(x => x.IsCampaignCompatible && session.OwnedSubmarines.All(o => o.Name != x.Name))
                .OrderBy(x => x.Price).ThenBy(x => x.Name, StringComparer.Ordinal).First();
            session.OwnedSubmarines.Add(sub);
            addedSub = sub.Name;
            Plugin.Log($"cold selftest: addsub {sub.Name} (as a vanilla purchase without the price)");
            cmdStep = 1;
        }
        return DoSave($"addsub saved {addedSub}");
    }

    private bool DoSplit(string staySub)
    {
        switch (cmdStep)
        {
            case 0:
                if (split is null) { Fail("split: no split agent"); return true; }
                if (!EnsureRound("split")) { return false; }
                var session = GameMain.GameSession!;
                string main = session.SubmarineInfo.Name;
                if (staySub == "auto") { staySub = session.OwnedSubmarines.Select(s => s.Name).Where(n => n != main).Order(StringComparer.Ordinal).First(); }
                countBefore = split.Splits;
                split.Plan(new SplitPlan([], [], staySub, main, HostStays: false, NewHost: null));
                StartTail("split");
                cmdStep = 1;
                return false;
            default:
                windowSeen |= world.InTransitionWindow;
                if (split!.LastResult is { } r && r.StartsWith("failed", StringComparison.Ordinal)) { Fail("split: " + r); return true; }
                if (split.Splits > countBefore && !split.Pending && !InTransition && Running && Calm)
                {
                    Plugin.Log($"cold selftest: split done, {split.LastResult}, window seen {Yes(windowSeen)}, vanilla tail ran {Yes(tailReached)}, {SplitSummary()}");
                    return true;
                }
                if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(120)) { Fail($"split: not done in 120 s (pending {Yes(split.Pending)}, tail {Yes(tailReached)}), {SplitSummary()}"); return true; }
                return false;
        }
    }

    private bool DoFinale(string tag)
    {
        var c = agent.Campaign!;
        switch (cmdStep)
        {
            case 0:
                countBefore = FinaleAgent.Endings(c);
                bool running = Running;
                // Как ванильный DoLevelTransition с End (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:409, :425):
                // EndRound (снимок мира, EN167) -> EndCampaign -> сейв -> EndGame; следующий раунд ваниль сама не начинает.
                if (running) { GameMain.GameSession!.EndRound("", CampaignMode.TransitionType.End); }
                else { world.Capture(); }
                c.EndCampaign();
                SaveUtil.SaveGame(GameMain.GameSession!.DataPath);
                if (running) { GameMain.Server!.EndGame(CampaignMode.TransitionType.End, wasSaved: true); }
                Plugin.Log($"cold selftest: finale {tag}: vanilla EndCampaign {(running ? "after EndRound" : "in the lobby")}, loop {countBefore} -> {FinaleAgent.Endings(c)}");
                applyAt = clock.Elapsed;
                cmdStep = 1;
                return false;
            default:
                if (ledger.Loop == FinaleAgent.Endings(c) && Calm)
                {
                    Plugin.Log($"cold selftest: finale {tag} done, {SplitSummary()}, {Summary()}");
                    return true;
                }
                if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(30)) { Fail($"finale {tag}: journal loop {ledger.Loop}, game {FinaleAgent.Endings(c)} in 30 s"); return true; }
                return false;
        }
    }

    private bool DoFinaleApply(string tag, uint loop)
    {
        if (finale is null) { Fail("fapply: no finale agent"); return true; }
        if (cmdStep == 0) { applyAt = clock.Elapsed; tailStarted = false; cmdStep = 1; }
        windowSeen |= world.InTransitionWindow;
        var c = agent.Campaign;
        if (c is not null && GameMain.GameSession?.Campaign == c && FinaleAgent.Endings(c) >= loop && !finale.Pending && !InTransition && Calm)
        {
            Plugin.Log($"cold selftest: finale {tag} applied, {finale.LastResult ?? "-"}, applied {finale.Applied} time(s) in this run, "
                + $"vanilla tail ran {Yes(tailReached)}, round running {Yes(Running)}, {SplitSummary()}, {Summary()}");
            return true;
        }
        // Петля пришла, а раунд идёт: граница раунда — хвост ванильного перехода (в лобби агент применит сам).
        if (finale.Pending && !tailStarted && !InTransition && Running)
        {
            StartTail($"fapply {tag}");
            tailStarted = true;
        }
        if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(300))
        {
            Fail($"fapply {tag}: loop {loop} not applied in 300 s (journal {ledger.Loop}, pending {Yes(finale.Pending)}, tail {Yes(tailStarted)}), {SplitSummary()}");
            return true;
        }
        return false;
    }

    private bool DoExpect(ushort from)
    {
        absorbedBefore = merge!.Absorbed;
        merge.Expect(from);
        Plugin.Log($"cold selftest: mexpect {from}");
        return true;
    }

    private bool DoMergeClose(ushort into)
    {
        if (merge is null) { Fail("merge: no merge agent"); return true; }
        if (cmdStep == 0)
        {
            merge.Close(into, agent.Campaign!.Map.CurrentLocationIndex);
            applyAt = clock.Elapsed;
            cmdStep = 1;
            return false;
        }
        if (merge.Closed && ledger.State.Quota(shard) == 0 && Calm)
        {
            Plugin.Log($"cold selftest: merge closed, {merge.LastResult}, {Summary()}");
            return true;
        }
        if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(30)) { Fail($"merge: quota of shard {shard} is {ledger.State.Quota(shard)} in 30 s after closing"); return true; }
        return false;
    }

    /// <summary>
    /// Пакет закрывшегося шарда вносится на границе раунда: в лобби — сразу (агент сам, возможно до этой команды), в раунде —
    /// хвост ванильного перехода и окно (как fapply). Счёт — от mexpect.
    /// </summary>
    private bool DoAbsorb()
    {
        if (merge is null) { Fail("mabsorb: no merge agent"); return true; }
        if (cmdStep == 0) { applyAt = clock.Elapsed; tailStarted = false; tailReached = false; windowSeen = false; cmdStep = 1; }
        windowSeen |= world.InTransitionWindow;
        if (merge.LastResult is { } r && r.StartsWith("absorb failed", StringComparison.Ordinal)) { Fail("mabsorb: " + r); return true; }
        if (merge.Absorbed > absorbedBefore && !merge.Pending && !InTransition && Calm)
        {
            Plugin.Log($"cold selftest: absorbed, {merge.LastResult}, window seen {Yes(windowSeen)}, vanilla tail ran {Yes(tailReached)}, round running {Yes(Running)}, {SplitSummary()}, {Summary()}");
            return true;
        }
        if (merge.Pending && !tailStarted && !InTransition && Running)
        {
            StartTail("mabsorb");
            tailStarted = true;
        }
        if (clock.Elapsed - applyAt > TimeSpan.FromSeconds(300)) { Fail($"mabsorb: not absorbed in 300 s (pending {Yes(merge.Pending)}, tail {Yes(tailStarted)}), {SplitSummary()}"); return true; }
        return false;
    }
    /// <summary>Что у шарда после разделения и финала: подлодки, локация, петля, сепаратисты (игра / журнал / ванильная начальная), записи мира.</summary>
    private string SplitSummary()
    {
        var session = GameMain.GameSession;
        var c = agent.Campaign;
        string owned = string.Join(",", (session?.OwnedSubmarines ?? []).Select(s => s.Name).Order(StringComparer.Ordinal));
        int start = c?.Map is { } m ? m.Locations.IndexOf(m.StartLocation) : -1;
        var sep = c?.Factions.FirstOrDefault(x => x.Prefab.Identifier == "separatists");
        return FormattableString.Invariant($"main {session?.SubmarineInfo?.Name ?? "-"} owned [{owned}] location {c?.Map?.CurrentLocationIndex ?? -1} start {start} ")
            + FormattableString.Invariant($"loop {(c is null ? -1 : FinaleAgent.Endings(c))} journal loop {ledger.Loop} ")
            + FormattableString.Invariant($"separatists initial {sep?.Prefab.InitialReputation ?? float.NaN:0.##} game {sep?.Reputation.Value ?? float.NaN:0.##} journal {ledger.State.RepValue("separatists") / 1000.0:0.###} ")
            + $"world entries [{string.Join(",", ledger.State.World.Latest.Keys)}]";
    }
}
