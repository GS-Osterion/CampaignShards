// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Сценарий --split (CLAUDE.md SH46–SH53, KO14, KO38; ИЗМЕНЕНИЯ J86): разделение на станции, финал на одном шарде, обратное слияние.
//   подготовка: шард 1 один (CAMPAIGNSHARDS_SPLIT=1), сепаратисты -80, вторая подлодка во владение, сейв; уходит в холод и
//     поднимается из сейва — разделение бывает только у загруженной кампании (новая до первого перехода — IsFirstRound, EN181);
//   разделение: шард 1 уходит с основной, на станции остаётся вторая — пакет сейва нового шарда 2 файлом шины (вживую — новому
//     хосту, KO14); шард 2 поднимается из пакета (как сейв холодного, KO38) и входит в журнал;
//   финал: шард 1 — ванильный EndCampaign; шард 2 — сброс на своей границе раунда (окно перехода);
//   обратное слияние: шард 2 закрывается в шард 1 (пакет сейва, квота в пул), шард 1 вносит его подлодку на границе раунда.
// Проверки (PASS — все): подлодка у одной стороны; одна кампания (пиры, хеш журнала); общий банк разделением не меняется;
// петля 1 у обоих, сепаратисты — начальные в игре и в журнале (сброс не двойной); после слияния квота шарда 2 — 0, его подлодка
// снова в списке шарда 1, общий банк прежний. Шаги в шарде — команды ColdSelfTest.cs и ColdSelfTest.Split.cs.
using System.Globalization;
using System.Text.RegularExpressions;

static partial class ColdScenario
{
    private static readonly TimeSpan Boundary = TimeSpan.FromSeconds(360);

    public static int RunSplit(string[] roots, string logs, string bus)
    {
        var s = roots.Select((r, i) => new Slot(i + 1, r, logs, bus)).ToArray();
        var lines = new List<(string Tag, int Shard, string Line)>();
        var checks = new List<(string What, bool Ok, string Detail)>();
        string package = Path.Combine(bus, "split", "2.pkg");
        s[0].Env["CAMPAIGNSHARDS_SPLIT"] = "1";
        s[1].Env["CAMPAIGNSHARDS_SPLIT_FROM"] = package;
        try
        {
            Console.WriteLine("[split] === shard 1 alone: separatists -80, a second sub, save; cold and back from its save ===");
            s[0].Start(load: false);
            WaitAll(s, [s[0]], "cold selftest: idle");
            s[0].Command("setrep separatists -80");
            WaitAll(s, [s[0]], "cold selftest: rep set");
            s[0].Command("addsub");
            WaitAll(s, [s[0]], "cold selftest: addsub saved");
            s[0].Stop();
            s[0].Start(load: true);
            WaitAll(s, [s[0]], "cold selftest: idle");
            s[0].Command("sobserve pre");
            lines.Add(("pre", 1, WaitAll(s, [s[0]], "cold selftest observe pre:")[0]));

            Console.WriteLine("[split] === split: shard 1 departs with the main sub, the second stays at the station as new shard 2 ===");
            s[0].Command("split auto");
            lines.Add(("split", 1, WaitAll(s, [s[0]], "cold selftest: split done", Boundary)[0]));
            if (!File.Exists(package)) { throw new ColdFail($"no split package {package}"); }
            s[1].Start(load: true);
            WaitAll(s, [s[1]], "cold selftest: idle");
            Observe(s, lines, "two", s[0], s[1], "sobserve");

            Console.WriteLine("[split] === finale: shard 1 ends the campaign, shard 2 resets at its round boundary ===");
            s[0].Command("finale f");
            lines.Add(("finale", 1, WaitAll(s, [s[0]], "cold selftest: finale f done")[0]));
            s[1].Command("fapply f 1");
            lines.Add(("fapply", 2, WaitAll(s, [s[1]], "cold selftest: finale f applied", Boundary)[0]));
            Observe(s, lines, "reset", s[0], s[1], "sobserve");

            Console.WriteLine("[split] === merge back: shard 2 closes into shard 1, shard 1 takes its sub back ===");
            s[0].Command("mexpect 2");
            WaitAll(s, [s[0]], "cold selftest: mexpect 2");
            s[1].Command("merge 1");
            lines.Add(("close", 2, WaitAll(s, [s[1]], "cold selftest: merge closed")[0]));
            s[0].Command("mabsorb");
            lines.Add(("absorb", 1, WaitAll(s, [s[0]], "cold selftest: absorbed", Boundary)[0]));
            s[1].Stop();
            s[0].Command("sobserve merged");
            lines.Add(("merged", 1, WaitAll(s, [s[0]], "cold selftest observe merged:")[0]));
        }
        catch (ColdFail e)
        {
            Console.WriteLine($"[split] FAIL: {e.Message}");
            StopAll(s);
            WorldReport(s, lines, checks);
            Console.WriteLine("SPLIT SELFTEST FAIL");
            return 1;
        }
        StopAll(s);

        string L(string tag, int shard) => lines.FirstOrDefault(l => l.Tag == tag && l.Shard == shard).Line ?? "";
        string G(string line, string re) => Regex.Match(line, re) is { Success: true } m ? m.Groups[1].Value : "?";
        long N(string line, string re) => long.TryParse(G(line, re), out long v) ? v : long.MinValue;
        double D(string line, string re) => double.TryParse(G(line, re), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
        const string Main = @"main (.+?) owned", Owned = @"owned \[([^\]]*)\]", Loc = @"location (-?\d+) start", Start = @"start (-?\d+) loop";
        const string Loop = @"loop (-?\d+) journal loop", JLoop = @"journal loop (\d+)", Bank = @"common bank (-?\d+)", Hash = @"hash ([0-9a-f]{16})";
        const string Peers = @"peers ready (\d+)", Q2 = @"quotas [^,]*shard 2=(-?\d+)";
        const string SepInit = @"separatists initial (-?[\d.]+)", SepGame = @"separatists initial -?[\d.]+ game (-?[\d.]+)", SepJournal = @"separatists initial -?[\d.]+ game -?[\d.]+ journal (-?[\d.]+)";

        string pre = L("pre", 1), two1 = L("two", 1), two2 = L("two", 2), r1 = L("reset", 1), r2 = L("reset", 2), merged = L("merged", 1);
        string mainSub = G(pre, Main);
        var preOwned = G(pre, Owned).Split(',', StringSplitOptions.RemoveEmptyEntries);
        string staySub = preOwned.FirstOrDefault(x => x != mainSub) ?? "?";
        checks.Add(("before: shard 1 owns two subs", preOwned.Length == 2 && preOwned.Contains(mainSub), $"main {mainSub}, owned [{G(pre, Owned)}]"));
        checks.Add(("split: shard 1 departs with its main sub, the second is not in its list",
            G(two1, Main) == mainSub && G(two1, Owned) == mainSub, $"main {G(two1, Main)}, owned [{G(two1, Owned)}]"));
        checks.Add(("split: new shard 2 stays with the second sub, the departed one is not in its list",
            G(two2, Main) == staySub && G(two2, Owned) == staySub, $"main {G(two2, Main)}, owned [{G(two2, Owned)}], want {staySub}"));
        checks.Add(("split: shard 2 stays at the station of the departure", N(two2, Loc) == N(pre, Loc) && N(two2, Loc) >= 0, $"station {N(pre, Loc)}, shard 2 at {N(two2, Loc)}"));
        checks.Add(("split: one campaign — peers ready, journal hashes equal",
            N(two1, Peers) >= 1 && N(two2, Peers) >= 1 && G(two1, Hash) == G(two2, Hash) && G(two1, Hash) != "?", $"peers {N(two1, Peers)}/{N(two2, Peers)}, hash {G(two1, Hash)} / {G(two2, Hash)}"));
        checks.Add(("split: common bank unchanged (no money from the copied save)", N(two1, Bank) == N(pre, Bank) && N(two2, Bank) == N(pre, Bank),
            $"before {N(pre, Bank)}, after {N(two1, Bank)} / {N(two2, Bank)}"));
        checks.Add(("finale: loop 1 on both shards and in the journal",
            N(r1, Loop) == 1 && N(r2, Loop) == 1 && N(r1, JLoop) == 1 && N(r2, JLoop) == 1, $"shard 1 {N(r1, Loop)}/{N(r1, JLoop)}, shard 2 {N(r2, Loop)}/{N(r2, JLoop)}"));
        string fa = L("fapply", 2);
        checks.Add(("finale: shard 2 reset at its round boundary (transition window, vanilla tail stopped)",
            fa.Contains("in the transition window") && fa.Contains("vanilla tail ran no") && fa.Contains("round running yes"), G(fa, @"applied, (.*?), applied \d+")));
        checks.Add(("finale: both shards at the start location", N(r1, Loc) == N(r1, Start) && N(r2, Loc) == N(r2, Start) && N(r1, Loc) >= 0,
            $"shard 1 {N(r1, Loc)} (start {N(r1, Start)}), shard 2 {N(r2, Loc)} (start {N(r2, Start)})"));
        double init = D(r1, SepInit);
        checks.Add(("finale: separatists back to initial in game and journal (reset not doubled)",
            new[] { D(r1, SepGame), D(r2, SepGame), D(r1, SepJournal), D(r2, SepJournal) }.All(v => Math.Abs(v - init) < 0.01),
            FormattableString.Invariant($"initial {init}, before {D(pre, SepJournal)}, game {D(r1, SepGame)} / {D(r2, SepGame)}, journal {D(r1, SepJournal)} / {D(r2, SepJournal)}")));
        var mergedOwned = G(merged, Owned).Split(',', StringSplitOptions.RemoveEmptyEntries);
        checks.Add(("merge: shard 2's sub back in shard 1's list", mergedOwned.Contains(staySub) && mergedOwned.Contains(G(merged, Main)), $"main {G(merged, Main)}, owned [{G(merged, Owned)}]"));
        checks.Add(("merge: shard 2's quota is 0 in the journal", N(merged, Q2) is 0 or long.MinValue && G(merged, Bank) != "?", $"quotas {G(merged, @"quotas ([^,]*),")}"));
        checks.Add(("merge: common bank unchanged", N(merged, Bank) == N(r1, Bank), $"before {N(r1, Bank)}, after {N(merged, Bank)}"));
        bool ok = WorldReport(s, lines, checks);
        Console.WriteLine(ok ? "SPLIT SELFTEST PASS" : "SPLIT SELFTEST FAIL");
        return ok ? 0 : 1;
    }
}
