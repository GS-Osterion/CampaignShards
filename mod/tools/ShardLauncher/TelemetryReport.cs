// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// После прогона (J50, docs/испытания.md): сводка телеметрии шардов — такт, время мода, цена телеметрии, события WRN/ERR —
// и <logs>\curves.html: просмотрщик кривых (tools/curves.html) с уже встроенными метриками и событиями всех шардов.
using System.Globalization;
using System.Text;

static class TelemetryReport
{
    public static void Print(string tmDir, string logsDir)
    {
        if (!Directory.Exists(tmDir) || Directory.GetFiles(tmDir).Length == 0)
        {
            Console.WriteLine($"telemetry: no files in {tmDir}");
            return;
        }
        Console.WriteLine();
        Console.WriteLine($"telemetry: {tmDir}");
        var inv = CultureInfo.InvariantCulture;
        foreach (string file in Directory.GetFiles(tmDir, "*.metrics.tsv").Where(f => !IsRotated(f)).Order())
        {
            var rows = ReadShared(file).Skip(1).Select(l => l.Split('\t')).Where(a => a.Length == 3)
                .Select(a => (Metric: a[1], Value: double.TryParse(a[2], NumberStyles.Float, inv, out double v) ? v : double.NaN))
                .Where(r => double.IsFinite(r.Value)).ToList();
            double Avg(string m) => rows.Where(r => r.Metric == m).Select(r => r.Value).DefaultIfEmpty(double.NaN).Average();
            double Max(string m) => rows.Where(r => r.Metric == m).Select(r => r.Value).DefaultIfEmpty(double.NaN).Max();
            // Медиана — установившийся режим: первая секунда несёт JIT и открытие файлов (десятки мс), среднее она искажает.
            double Med(string m)
            {
                var v = rows.Where(r => r.Metric == m).Select(r => r.Value).Order().ToList();
                return v.Count == 0 ? double.NaN : v[v.Count / 2];
            }
            int samples = rows.Count(r => r.Metric == "tm.cost_us_s");
            string name = Path.GetFileName(file).Replace(".metrics.tsv", "");
            // mod.ms_s — миллисекунды мода за секунду: /10 = процент времени процесса; tm.cost_us_s /1e4 = процент.
            Console.WriteLine(string.Format(inv,
                "  {0}: {1} samples; steps/s {2:0.0}; step avg {3:0.###} ms, max {4:0.##} ms; gap max {5:0.#} ms; mod median {6:0.###} ms/s ({7:0.###}% of time), max {8:0.##} ms/s; telemetry median {9:0.#} us/s ({10:0.####}%), max {11:0} us/s; mem {12:0} MB",
                name, samples, Avg("tick.rate"), Avg("tick.step_ms.avg"), Max("tick.step_ms.max"), Max("tick.gap_ms.max"),
                Med("mod.ms_s"), Med("mod.ms_s") / 10, Max("mod.ms_s"), Med("tm.cost_us_s"), Med("tm.cost_us_s") / 1e4, Max("tm.cost_us_s"), Max("mem.working_mb")));
        }
        foreach (string file in Directory.GetFiles(tmDir, "*.events.log").Where(f => !IsRotated(f)).Order())
        {
            var lines = ReadShared(file).ToList();
            var levels = lines.Select(l => l.Split('\t')).Where(a => a.Length > 5).GroupBy(a => a[1]).ToDictionary(g => g.Key, g => g.Count());
            Console.WriteLine($"  {Path.GetFileName(file)}: {lines.Count} lines ({string.Join(", ", levels.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))})");
            foreach (string l in lines.Where(l => l.Contains("\tWRN\t") || l.Contains("\tERR\t")).Take(8)) { Console.WriteLine("    " + l.Replace('\t', ' ')); }
        }
        string? viewer = Write(tmDir, Path.Combine(logsDir, "curves.html"));
        Console.WriteLine(viewer is null ? "curves: tools/curves.html not found next to the launcher" : $"curves: {viewer}");
    }

    /// <summary>Копия просмотрщика с данными внутри: открывается двойным щелчком, без выбора файлов.</summary>
    public static string? Write(string tmDir, string target)
    {
        string template = Path.Combine(AppContext.BaseDirectory, "curves.html");
        if (!File.Exists(template)) { return null; }
        var sb = new StringBuilder();
        foreach (string file in Directory.GetFiles(tmDir).Where(f => f.EndsWith(".tsv") || f.EndsWith(".log")).Order())
        {
            string text = string.Join("\n", ReadShared(file)).Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
            sb.Append($"<script type=\"text/plain\" class=\"embedded\" data-name=\"{Path.GetFileName(file)}\">").Append(text).Append("</script>\n");
        }
        File.WriteAllText(target, File.ReadAllText(template).Replace("<!--EMBED-->", sb.ToString()), new UTF8Encoding(false));
        return target;
    }

    private static bool IsRotated(string f) => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(f), @"\.\d+\.(tsv|log)$");

    private static IEnumerable<string> ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }
}
