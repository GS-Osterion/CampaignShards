// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Запуск телеметрии процесса (J50): папка, имя файлов, подробный режим, период выборки — из переменных среды; метрики
// процесса (память, сборщик мусора, ЦП); сводка для консольных команд shards_metrics / shards_log.
//   CAMPAIGNSHARDS_LOGDIR       — папка; по умолчанию ServerLogs/CampaignShards рядом с ванильными ServerLogs (папка игры);
//   CAMPAIGNSHARDS_VERBOSE=1    — подробный уровень (DBG) с запуска;
//   CAMPAIGNSHARDS_METRICS_SEC  — период выборки метрик, с (по умолчанию 1).
using System.Diagnostics;
using System.Globalization;

namespace CampaignShards.Telemetry;

public static class TelemetrySetup
{
    /// <summary>Ванильная папка логов сервера (gh:Barotrauma/BarotraumaShared/SharedSource/Networking/ServerLog.cs:87) — наша рядом.</summary>
    public const string DefaultDir = "ServerLogs/CampaignShards";

    public static TelemetrySink? Start(string name, string modVersion)
    {
        try
        {
            string dir = Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_LOGDIR") is { Length: > 0 } d ? d : DefaultDir;
            var sink = new TelemetrySink(Path.GetFullPath(dir), name)
            {
                Verbose = Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_VERBOSE") == "1",
            };
            if (double.TryParse(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_METRICS_SEC"), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec >= 0.1)
            {
                sink.Interval = TimeSpan.FromSeconds(sec);
            }
            Tm.Sink = sink;
            RegisterProcessGauges(sink.Interval);
            Tm.Info("tm", "start", ("name", name), ("mod", modVersion), ("pid", Environment.ProcessId), ("verbose", sink.Verbose),
                ("interval_s", sink.Interval.TotalSeconds), ("events", sink.EventsPath), ("metrics", sink.MetricsPath));
            return sink;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Нет права писать в папку игры — мод работает и без телеметрии.
            Tm.Sink = null;
            return null;
        }
    }

    public static void Stop()
    {
        Tm.Info("tm", "stop");
        processTimer?.Dispose();
        processTimer = null;
        Tm.Sink?.Dispose();
        Tm.Sink = null;
    }

    private static Timer? processTimer;
    private static double workingMb = double.NaN, privateMb = double.NaN, cpuPct = double.NaN;

    /// <summary>
    /// Память и ЦП процесса: рабочий набор, частная память, куча .NET, сборки поколения 2, загрузка ЦП процесса (% от всех ядер).
    /// Process.Refresh и TotalProcessorTime стоят миллисекунды — опрос в фоновом таймере, датчики читают готовое (OP-цена такта).
    /// </summary>
    private static void RegisterProcessGauges(TimeSpan interval)
    {
        var process = Process.GetCurrentProcess();
        TimeSpan lastCpu = process.TotalProcessorTime;
        DateTime lastWall = DateTime.UtcNow;
        processTimer?.Dispose();
        processTimer = new Timer(_ =>
        {
            try
            {
                process.Refresh();
                workingMb = process.WorkingSet64 / 1048576.0;
                privateMb = process.PrivateMemorySize64 / 1048576.0;
                TimeSpan cpu = process.TotalProcessorTime;
                DateTime now = DateTime.UtcNow;
                double wall = (now - lastWall).TotalSeconds * Environment.ProcessorCount;
                if (wall > 0) { cpuPct = (cpu - lastCpu).TotalSeconds / wall * 100; }
                lastCpu = cpu;
                lastWall = now;
            }
            catch (Exception) { }
        }, null, TimeSpan.Zero, interval);
        Tm.Gauge("mem.working_mb", () => workingMb);
        Tm.Gauge("mem.private_mb", () => privateMb);
        Tm.Gauge("mem.gc_heap_mb", () => GC.GetTotalMemory(false) / 1048576.0);
        Tm.Gauge("gc.gen2", () => GC.CollectionCount(2));
        Tm.Gauge("cpu.pct", () => cpuPct);
    }

    /// <summary>Ответ консольной команды shards_log [on|off].</summary>
    public static string LogCommand(string[] args)
    {
        if (Tm.Sink is not { } s) { return "telemetry is off (no write access to the log folder?)"; }
        if (args.Length > 0)
        {
            bool? on = args[0].ToLowerInvariant() switch { "on" or "1" or "verbose" => true, "off" or "0" => false, _ => null };
            if (on is null) { return "usage: shards_log [on|off]"; }
            s.Verbose = on.Value;
            Tm.Info("tm", "verbose", ("on", s.Verbose));
        }
        return $"verbose log {(s.Verbose ? "ON" : "off")}; events: {s.EventsPath}; metrics every {s.Interval.TotalSeconds:0.##}s: {s.MetricsPath}";
    }

    /// <summary>Ответ консольной команды shards_metrics: последняя выборка, по 4 метрики в строке.</summary>
    public static List<string> Summary()
    {
        if (Tm.Sink is not { } s) { return ["telemetry is off"]; }
        var lines = new List<string> { $"metrics of {s.Name} at {(s.LastAt is { } t ? EventLine.Time(t) : "-")} (shard {s.Shard}, node {s.Node}):" };
        var rows = s.Last.Select(r => $"{r.Metric}={r.Value.ToString("0.##", CultureInfo.InvariantCulture)}").ToList();
        for (int i = 0; i < rows.Count; i += 4) { lines.Add("  " + string.Join("   ", rows.Skip(i).Take(4))); }
        return lines;
    }
}
