// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Сценарий --world (этап 7, CLAUDE.md KO44; ИЗМЕНЕНИЯ J66, J68): слияние мира кампании двух веток.
//   подготовка: новые кампании, репутация сепаратистов -80 (ниже порога восстановления), сейв;
//   применение — только в ванильном лобби: загруженная кампания сразу в раунде, пустой раунд кончается сам (EN180);
//   общая точка: шард 1 — раунд без шагов, шард 2 применяет его карту;
//   ветки: шард 1 — раунд, 2 шага мира, награда шага 200, убитый и вынесенное «a»; шард 2 — раунд, 1 шаг, награда 150, «b»;
//   встреча: шард 2 уходит в холод, шард 1 применяет слитое, шард 2 поднимается из своего сейва и применяет слитое;
//   окно перехода (CLAUDE.md KO50; ИЗМЕНЕНИЯ J69): шард 2 — раунд, 1 шаг, «c»; шард 1 — переход (хвост ванильного DoLevelTransition) с «d»:
//     слитое применяется между EndGame перехода и стартом следующего раунда, раунд начинает LoadCampaign, а не хвост;
//   горячая локация (CLAUDE.md KO51; ИЗМЕНЕНИЯ J73): шард 2 переходит в соседнюю локацию N (1 шаг, «e»), ведущий шард 1 — 3 шага, «f»,
//     его шаг меняет тип N и чистит её магазин; шард 2 применяет слитое — тип и магазины N у него прежние (шаговое N — от него).
// Проверки (PASS — все): отпечатки карт равны; W = W0 + max; убитые и вынесенное — обе ветки; общий банк = T0 + 200
// (награда ведомой ветки снята один раз); сепаратисты = -80 + 2 (восстановление ведомой снято, не удвоено);
// данные персонажей шарда 2 применением не тронуты; окно: применено в окне, хвост перехода не дошёл до TryStartGame, раунд
// идёт, W шарда 1 = W ведущего шарда 2, убитые = ведущего + d (EN182), вынесенное a,b,c,d, ванильных ошибок старта нет. Шаги в шарде — команды ColdSelfTest.cs.
using System.Globalization;
using System.Text.RegularExpressions;

static partial class ColdScenario
{
    /// <summary>wapply ждёт ванильное лобби: загруженная кампания сразу в раунде, пустой раунд кончается сам за ~120 с (EN180).</summary>
    private static readonly TimeSpan Lobby = TimeSpan.FromSeconds(300);

    public static int RunWorld(string[] roots, string logs, string bus)
    {
        var s = roots.Select((r, i) => new Slot(i + 1, r, logs, bus)).ToArray();
        var lines = new List<(string Tag, int Shard, string Line)>();
        var checks = new List<(string What, bool Ok, string Detail)>();
        string hotAt = "?";
        bool spareSeen = false;
        try
        {
            s[0].Start(load: false);
            s[1].Start(load: false);
            WaitAll(s, [s[0], s[1]], "cold selftest: idle");
            s[0].Command("setrep separatists -80");
            WaitAll(s, [s[0]], "cold selftest: rep set");
            foreach (var x in s) { x.Command("save"); }
            WaitAll(s, [s[0], s[1]], "cold selftest: saved,");

            Console.WriteLine("[world] === common point: shard 1 round without steps, shard 2 takes its map ===");
            s[0].Command("round 0 0 -");
            WaitAll(s, [s[0]], "cold selftest: round - in the journal");
            s[1].Command("wapply");
            WaitAll(s, [s[1]], "cold selftest: wapplied", Lobby);
            Observe(s, lines, "base", s[0], s[1]);

            Console.WriteLine("[world] === branches: shard 1 — 2 steps, reward 200, a; shard 2 — 1 step, reward 150, b ===");
            s[0].Command("round 2 200 a");
            s[1].Command("round 1 150 b");
            WaitAll(s, [s[0]], "cold selftest: round a in the journal");
            WaitAll(s, [s[1]], "cold selftest: round b in the journal");
            Observe(s, lines, "mid", s[0], s[1]);

            Console.WriteLine("[world] === meeting: shard 2 goes cold, shard 1 applies, shard 2 comes back and applies ===");
            // Шард 2 уходит в холод сразу после сейва раунда b: отметка его дохода ушла пирам после сейва и в сейв не попала —
            // при подъёме доход публикуется заново тем же номером (шард, раунд) и везде отбрасывается как дубль (J70; лишний
            // ванильный сейв J69 больше не нужен).
            s[1].Stop();
            s[0].Command("wapply");
            lines.Add(("apply1", 1, WaitAll(s, [s[0]], "cold selftest: wapplied", Lobby)[0]));
            s[1].Start(load: true);
            WaitAll(s, [s[1]], "cold selftest: idle");
            s[1].Command("wobserve pre peer");
            lines.Add(("pre", 2, WaitAll(s, [s[1]], "cold selftest observe pre:")[0]));
            s[1].Command("wapply");
            lines.Add(("apply2", 2, WaitAll(s, [s[1]], "cold selftest: wapplied", Lobby)[0]));
            Observe(s, lines, "fin", s[0], s[1]);

            Console.WriteLine("[world] === transition window: shard 2 — 1 step, c; shard 1 — level transition with d, applies between rounds ===");
            s[1].Command("round 1 0 c");
            WaitAll(s, [s[1]], "cold selftest: round c in the journal");
            Observe(s, lines, "prewin", s[0], s[1]);
            s[0].Command("wtransition 0 d");
            lines.Add(("win", 1, WaitAll(s, [s[0]], "cold selftest: wtransition d done", Lobby)[0]));

            Console.WriteLine("[world] === hot location (Q36): shard 2 moves to a neighbour (1 step, e); leader shard 1 — 3 steps, f, its step changes the type there and clears the stores; shard 2 applies ===");
            s[1].Command("round 1 0 e move");
            hotAt = Regex.Match(WaitAll(s, [s[1]], "cold selftest: round e: moved to location")[0], @"moved to location (\d+)").Groups[1].Value;
            WaitAll(s, [s[1]], "cold selftest: round e in the journal");
            s[0].Command($"round 3 0 f hit {hotAt}");
            lines.Add(("hit", 1, WaitAll(s, [s[0]], "cold selftest: round f: hit location")[0]));
            WaitAll(s, [s[0]], "cold selftest: round f in the journal");
            Observe(s, lines, "prehot", s[0], s[1]);
            // «wapplied» уже был в этом запуске шарда 2 (fin) — ждать новую строку.
            int appliedBefore = s[1].Log().Count(l => l.Contains("cold selftest: wapplied"));
            s[1].Command("wapply");
            for (var until = DateTime.UtcNow + Lobby; ; Thread.Sleep(1000))
            {
                foreach (var x in s) { x.Live?.PipeHeartbeat(); }
                var got = s[1].Log().Where(l => l.Contains("cold selftest: wapplied")).ToList();
                if (got.Count > appliedBefore) { lines.Add(("hot", 2, got[^1].Trim())); break; }
                if (s[1].Log().FirstOrDefault(l => l.Contains("cold selftest FAIL")) is { } fail) { throw new ColdFail($"shard 2: {fail.Trim()}"); }
                if (DateTime.UtcNow > until) { throw new ColdFail("shard 2: no second wapplied (hot location)"); }
            }
            spareSeen = s[1].Log().Any(l => l.Contains("step of locations [") && Regex.IsMatch(l, $@"[\[ ]{hotAt}<-s2[\] ]"));
        }
        catch (ColdFail e)
        {
            Console.WriteLine($"[world] FAIL: {e.Message}");
            StopAll(s);
            WorldReport(s, lines, checks);
            Console.WriteLine("WORLD SELFTEST FAIL");
            return 1;
        }
        StopAll(s);

        string L(string tag, int shard) => lines.FirstOrDefault(l => l.Tag == tag && l.Shard == shard).Line ?? "";
        string G(string line, string re) => Regex.Match(line, re) is { Success: true } m ? m.Groups[1].Value : "?";
        long N(string line, string re) => long.TryParse(G(line, re), out long v) ? v : long.MinValue;
        double D(string line, string re) => double.TryParse(G(line, re), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
        const string W = @"world W (\d+)", Hash = @"maphash ([0-9a-f]+)", Bank = @"common bank (-?\d+)", Killed = @"killed \[([^\]]*)\]", Taken = @"taken \[([^\]]*)\]";
        const string SepGame = @"separatists game (-?[\d.]+)", SepJournal = @"separatists game -?[\d.]+ journal (-?[\d.]+)";

        long w0 = N(L("base", 1), W), t0 = N(L("base", 1), Bank);
        double sep0 = D(L("base", 1), SepJournal);
        string f1 = L("fin", 1), f2 = L("fin", 2);
        checks.Add(("base: both shards on one map", G(L("base", 1), Hash) == G(L("base", 2), Hash), $"{G(L("base", 1), Hash)} / {G(L("base", 2), Hash)}"));
        checks.Add(("map hashes equal after meeting", G(f1, Hash) == G(f2, Hash) && G(f1, Hash) != "?", $"{G(f1, Hash)} / {G(f2, Hash)}"));
        checks.Add(("W = W0 + max(2, 1)", N(f1, W) == w0 + 2 && N(f2, W) == w0 + 2, $"W0 {w0}, shard 1 {N(f1, W)}, shard 2 {N(f2, W)}"));
        checks.Add(("killed: both branches", G(f1, Killed) == "a,b" && G(f2, Killed) == "a,b", $"[{G(f1, Killed)}] / [{G(f2, Killed)}]"));
        checks.Add(("taken: both branches", G(f1, Taken) == "a,b" && G(f2, Taken) == "a,b", $"[{G(f1, Taken)}] / [{G(f2, Taken)}]"));
        checks.Add(("common bank = T0 + 200 (shard 2 step reward 150 taken back once)", N(f1, Bank) == t0 + 200 && N(f2, Bank) == t0 + 200,
            $"T0 {t0}, mid {N(L("mid", 1), Bank)}, fin {N(f1, Bank)} / {N(f2, Bank)}"));
        checks.Add(("separatists journal = -80 + 2 (not +3)", Math.Abs(D(f1, SepJournal) - (sep0 + 2)) < 0.01 && Math.Abs(D(f2, SepJournal) - (sep0 + 2)) < 0.01,
            FormattableString.Invariant($"base {sep0}, mid {D(L("mid", 1), SepJournal)}, fin {D(f1, SepJournal)} / {D(f2, SepJournal)}")));
        checks.Add(("separatists in game = journal", Math.Abs(D(f1, SepGame) - D(f1, SepJournal)) < 0.01 && Math.Abs(D(f2, SepGame) - D(f2, SepJournal)) < 0.01,
            FormattableString.Invariant($"{D(f1, SepGame)} / {D(f2, SepGame)}")));
        checks.Add(("shard 2 character data untouched by apply", L("apply2", 2).Contains("UNCHANGED"), G(L("apply2", 2), @"character data (\S+ -> \S+)")));
        string win = L("win", 1);
        checks.Add(("window: applied between EndGame and the next round, vanilla tail stopped",
            win.Contains("applied in the window yes") && win.Contains("vanilla tail ran no"), G(win, @"(window seen \w+, applied in the window \w+, vanilla tail ran \w+)")));
        checks.Add(("window: next round running (started by LoadCampaign)", win.Contains("round running yes"), G(win, @"(round running \w+)")));
        checks.Add(("window: shard 1 W = leader shard 2 W", N(win, W) == N(L("prewin", 2), W) && N(win, W) > 0, $"shard 1 {N(win, W)}, shard 2 {N(L("prewin", 2), W)}"));
        // Убитые a,b ведущий шард 2 мог уже снять сам: ванильный OutpostGenerator при генерации аванпоста убирает убитых, которых
        // не создал бы (gh:Barotrauma/BarotraumaShared/SharedSource/Map/Outposts/OutpostGenerator.cs:2997; CLAUDE.md EN182),
        // а id самотеста выдуманные. Ожидание — убитые ведущего перед окном и своё «d»; вынесенное ваниль не чистит — a,b,c,d.
        string killedWant = string.Join(",", G(L("prewin", 2), Killed).Split(',', StringSplitOptions.RemoveEmptyEntries).Append("d").Distinct().Order());
        checks.Add(("window: killed in shard 1 = leader's before the window + d", G(win, Killed) == killedWant, $"[{G(win, Killed)}], want [{killedWant}]"));
        checks.Add(("window: taken a,b,c,d in shard 1", G(win, Taken) == "a,b,c,d", $"[{G(win, Taken)}]"));
        checks.Add(("window: shard 1 character data untouched", win.Contains("UNCHANGED"), G(win, @"character data (\S+ -> \S+)")));
        var startErrors = s[0].AllLogs.SelectMany(File.ReadAllLines)
            .Count(l => l.Contains("next level not set") || l.Contains("Level transition already running"));
        checks.Add(("window: no vanilla round-start errors in shard 1", startErrors == 0, $"{startErrors} lines"));
        // Q36 (CLAUDE.md KO51; ИЗМЕНЕНИЯ J73): шаг ведущего не трогает локацию, где стоит другой шард.
        const string Here = @"here (\d+ \S+ stores \S+)";
        string hit = L("hit", 1), hot = L("hot", 2);
        checks.Add(("hot: leader's step changed the type and cleared the stores where shard 2 stands",
            hit.Contains($"hit location {hotAt}:") && hit.Contains("changed yes") && G(L("prehot", 2), @"here (\d+) ") == hotAt,
            $"{G(hit, @"(hit location .*)$")}; shard 2 here {G(L("prehot", 2), Here)}"));
        checks.Add(("hot: shard 2 applied the leader's merge", hot.Contains("stamp L1") && !hot.Contains("nothing to apply"), G(hot, @"stamp (\S+)")));
        checks.Add(("hot: merged world took that location's step from shard 2", spareSeen, $"location {hotAt}"));
        checks.Add(("hot: shard 2's location kept its type and stores after the merge",
            G(hot, Here) == G(L("prehot", 2), Here) && G(hot, Here) != "?" && !G(hot, Here).EndsWith("stores none"),
            $"before {G(L("prehot", 2), Here)} / after {G(hot, Here)}"));
        bool ok = WorldReport(s, lines, checks);
        Console.WriteLine(ok ? "WORLD SELFTEST PASS" : "WORLD SELFTEST FAIL");
        return ok ? 0 : 1;
    }

    private static void Observe(Slot[] s, List<(string, int, string)> lines, string tag, Slot a, Slot b, string verb = "wobserve")
    {
        a.Command($"{verb} {tag} peer");
        b.Command($"{verb} {tag} peer");
        var found = WaitAll(s, [a, b], $"cold selftest observe {tag}:");
        lines.Add((tag, a.Id, found[0]));
        lines.Add((tag, b.Id, found[1]));
    }

    private static bool WorldReport(Slot[] s, List<(string Tag, int Shard, string Line)> lines, List<(string What, bool Ok, string Detail)> checks)
    {
        Console.WriteLine();
        Console.WriteLine("logs: " + string.Join(", ", s.SelectMany(x => x.AllLogs)));
        foreach (var x in s)
        {
            foreach (string log in x.AllLogs)
            {
                foreach (string l in File.ReadAllLines(log).Where(l => l.Contains("cold selftest") || l.Contains("world:") || l.Contains("economy ready")))
                {
                    Console.WriteLine($"  [{x.Id}:{Path.GetFileNameWithoutExtension(log).Split('.')[1]}] {Cut(l)}");
                }
            }
        }
        Console.WriteLine();
        Console.WriteLine("=== what each shard sees ===");
        foreach (var (tag, shard, line) in lines) { Console.WriteLine($"  {tag} shard {shard}: {Cut(line)}"); }
        Console.WriteLine();
        Console.WriteLine("=== checks ===");
        foreach (var (what, ok, detail) in checks) { Console.WriteLine($"  {(ok ? "OK  " : "FAIL")} {what}: {detail}"); }
        return checks.Count > 0 && checks.All(c => c.Ok);
    }

    private static string Cut(string l)
    {
        int i = l.IndexOf("[CampaignShards]", StringComparison.Ordinal);
        return (i >= 0 ? l[(i + 16)..] : l).Trim();
    }
}
