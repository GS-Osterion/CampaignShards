// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Сценарий --cold (ИЗМЕНЕНИЯ J56): шард уходит в холод (сейв, процесс остановлен, SH6), другой меняет общее, первый
// поднимается из СВОЕГО сейва один, затем второй — догон KO30. Дважды, во втором цикле роли наоборот (Lenin40k, 08.12).
// Процессы останавливает и поднимает запускатель; шаги внутри шарда — командами <bus>\cold\<шард>.cmd (ColdSelfTest.cs).
// Метки observe в шарде латиницей (g = «г», d = «д»): stdout сервера кириллицу бьёт.
// Остановленный шард = нет его входящей папки шины: кадры к нему теряются, как к ушедшему из сети пиру (Steam relay).
// PASS = все шаги отработали и записи «observe» есть; что они показывают — факт, не сверка с ожиданием (задание holod).
using System.Text.RegularExpressions;

static partial class ColdScenario
{
    private const int Income = 100;   // доход банка перед уходом в холод — проверка окна «сейв -> отметка раунда» (KO29)
    private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(120);

    private sealed class Slot(int id, string root, string logs, string bus)
    {
        public int Id => id;
        public Shard? Live;
        public int Runs;
        public string LogPath = "";
        public readonly List<string> AllLogs = [];
        /// <summary>Переменные среды каждого запуска шарда (сценарий --split: CAMPAIGNSHARDS_SPLIT, CAMPAIGNSHARDS_SPLIT_FROM).</summary>
        public readonly Dictionary<string, string> Env = [];

        public void Start(bool load)
        {
            Runs++;
            LogPath = Path.Combine(logs, $"shard{id}.run{Runs}.log");
            AllLogs.Add(LogPath);
            Console.WriteLine($"[cold] shard {id}: start #{Runs} ({(load ? "load its save" : "new campaign")})");
            Live = Shard.Start(id, root, LogPath, bus, 0, "CAMPAIGNSHARDS_COLD", load ? "load" : "new", extraEnv: Env);
        }

        public void Stop()
        {
            Console.WriteLine($"[cold] shard {id}: stop (goes cold)");
            Live!.Stop();
            int code = Live.ExitCode ?? -1;
            Live = null;
            // Ушёл из сети: входящая папка шины исчезает, кадры к нему больше не копятся (как потеря у Steam relay).
            string inbox = Path.Combine(bus, "ledger", id.ToString());
            if (Directory.Exists(inbox)) { Directory.Delete(inbox, recursive: true); }
            if (code != 0) { throw new ColdFail($"shard {id} exit code {code}"); }
        }

        public void Command(string line)
        {
            Directory.CreateDirectory(Path.Combine(bus, "cold"));
            string file = Path.Combine(bus, "cold", $"{id}.cmd");
            File.WriteAllText(file + ".tmp", line);
            File.Move(file + ".tmp", file, overwrite: true);
            Console.WriteLine($"[cold] shard {id} <- {line}");
        }

        public string[] Log()
        {
            if (!File.Exists(LogPath)) { return []; }
            using var f = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(f).ReadToEnd().Split('\n');
        }
    }

    private sealed class ColdFail(string why) : Exception(why);

    public static int Run(string[] roots, string logs, string bus)
    {
        var s = roots.Select((r, i) => new Slot(i + 1, r, logs, bus)).ToArray();
        var observed = new List<(string Tag, int Shard, string Line)>();
        try
        {
            // а: шард 1 — genesis, шард 2 входит в общий банк; оба выровнены и сохранены.
            s[0].Start(load: false);
            s[1].Start(load: false);
            WaitAll(s, [s[0], s[1]], "cold selftest: idle");
            foreach (var x in s) { x.Command("save"); }
            WaitAll(s, [s[0], s[1]], "cold selftest: saved,");

            Cycle(s, observed, cycle: 1, cold: s[0], changer: s[1], spend: 500, rep: 5);
            Cycle(s, observed, cycle: 2, cold: s[1], changer: s[0], spend: 300, rep: 3);
        }
        catch (ColdFail e)
        {
            Console.WriteLine($"[cold] FAIL: {e.Message}");
            StopAll(s);
            Report(s, observed);
            Console.WriteLine("COLD SELFTEST FAIL");
            return 1;
        }
        StopAll(s);
        bool ok = Report(s, observed);
        Console.WriteLine(ok ? "COLD SELFTEST PASS" : "COLD SELFTEST FAIL");
        return ok ? 0 : 1;
    }

    /// <summary>б–д одного цикла: cold уходит, changer меняет и уходит, cold поднимается один, changer поднимается.</summary>
    private static void Cycle(Slot[] s, List<(string, int, string)> observed, int cycle, Slot cold, Slot changer, int spend, float rep)
    {
        Console.WriteLine($"[cold] === cycle {cycle}: shard {cold.Id} goes cold, shard {changer.Id} changes ===");
        cold.Command($"cold {Income}");
        WaitAll(s, [cold], "cold selftest: saved before going cold");
        cold.Stop();

        changer.Command(FormattableString.Invariant($"change {cycle} {spend} {rep}"));
        WaitAll(s, [changer], "cold selftest: changed and saved");
        changer.Stop();

        cold.Start(load: true);
        WaitAll(s, [cold], "cold selftest: idle");
        cold.Command($"observe g{cycle}");
        observed.Add(($"г{cycle}", cold.Id, WaitAll(s, [cold], $"cold selftest observe g{cycle}:")[0]));

        changer.Start(load: true);
        WaitAll(s, [changer], "cold selftest: idle");
        cold.Command($"observe d{cycle} peer");
        changer.Command($"observe d{cycle} peer");
        var lines = WaitAll(s, [cold, changer], $"cold selftest observe d{cycle}:");
        observed.Add(($"д{cycle}", cold.Id, lines[0]));
        observed.Add(($"д{cycle}", changer.Id, lines[1]));
    }

    /// <summary>Ждать строку в логе текущего запуска каждого из <paramref name="who"/>, держа heartbeat пайпа всем живым.</summary>
    private static string[] WaitAll(Slot[] all, Slot[] who, string marker, TimeSpan? limit = null)
    {
        var until = DateTime.UtcNow + (limit ?? StepLimit);
        while (true)
        {
            foreach (var x in all) { x.Live?.PipeHeartbeat(); }
            var found = who.Select(x => x.Log().LastOrDefault(l => l.Contains(marker))).ToArray();
            if (found.All(f => f is not null)) { return found.Select(f => f!.Trim()).ToArray(); }
            foreach (var x in who)
            {
                if (x.Log().FirstOrDefault(l => l.Contains("cold selftest FAIL")) is { } fail) { throw new ColdFail($"shard {x.Id}: {fail.Trim()}"); }
                if (x.Live is null || x.Live.Process.HasExited) { throw new ColdFail($"shard {x.Id} is not running while waiting for '{marker}'"); }
            }
            if (DateTime.UtcNow > until) { throw new ColdFail($"timeout {(limit ?? StepLimit).TotalSeconds:0}s waiting for '{marker}' from shard(s) {string.Join(",", who.Select(x => x.Id))}"); }
            Thread.Sleep(1000);
        }
    }

    private static void StopAll(Slot[] s)
    {
        foreach (var x in s.Where(x => x.Live is not null))
        {
            try { x.Stop(); } catch (ColdFail e) { Console.WriteLine($"[cold] {e.Message}"); }
        }
    }

    /// <summary>Записи observe по шагам; после догона — сравнить хеши обоих шардов цикла.</summary>
    private static bool Report(Slot[] s, List<(string Tag, int Shard, string Line)> observed)
    {
        Console.WriteLine();
        Console.WriteLine("logs: " + string.Join(", ", s.SelectMany(x => x.AllLogs)));
        foreach (var x in s)
        {
            foreach (string log in x.AllLogs)
            {
                foreach (string l in File.ReadAllLines(log).Where(l => l.Contains("cold selftest") || l.Contains("goes cold") || l.Contains("is not in the journal")
                             || l.Contains("terminal: line") || l.Contains("economy ready") || l.Contains("ledger caught up") || l.Contains("UNAVAILABLE")))
                {
                    Console.WriteLine($"  [{x.Id}:{Path.GetFileNameWithoutExtension(log).Split('.')[1]}] {Strip(l)}");
                }
            }
        }
        Console.WriteLine();
        Console.WriteLine("=== what each shard sees (г — came back alone, д — after the other came back) ===");
        foreach (var (tag, shard, line) in observed) { Console.WriteLine($"  {tag} shard {shard}: {Strip(line)[(Strip(line).IndexOf(':') + 1)..].Trim()}"); }
        foreach (string tag in observed.Where(o => o.Tag.StartsWith('д')).Select(o => o.Tag).Distinct())
        {
            var hashes = observed.Where(o => o.Tag == tag).Select(o => Regex.Match(o.Line, "hash ([0-9a-f]{16})").Groups[1].Value).ToArray();
            Console.WriteLine($"  {tag}: hashes {string.Join(" / ", hashes)} -> {(hashes.Distinct().Count() == 1 ? "EQUAL" : "DIFFERENT")}");
        }
        return observed.Count == 6;
    }

    private static string Strip(string l)
    {
        int i = l.IndexOf("cold selftest", StringComparison.Ordinal);
        return (i >= 0 ? l[i..] : l).Trim();
    }
}
