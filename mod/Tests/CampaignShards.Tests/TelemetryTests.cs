// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Телеметрия мода (J50): формат строки лога событий и её разбор, ротация файлов по размеру, выборка метрик
// (счётчик -> скорость, наблюдения -> avg/max, датчики), цена вызова при выключенном подробном логе.
using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

/// <summary>Tm.Sink — статический: тесты, что его ставят, идут отдельно от остальных (их узлы пишут в Tm).</summary>
[CollectionDefinition("telemetry", DisableParallelization = true)]
public sealed class TelemetryCollection;

[Collection("telemetry")]
public sealed class TelemetryTests(ITestOutputHelper output) : IDisposable
{
    // Рядом со сборкой тестов, не в %TEMP% (диск C почти полон, CLAUDE.md СР7).
    private readonly string dir = Path.Combine(AppContext.BaseDirectory, "tm-tmp", Guid.NewGuid().ToString("N"));

    /// <summary>Читать, пока файл открыт на запись (как его читает просмотрщик кривых во время испытания).</summary>
    private static string[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    public void Dispose()
    {
        Tm.Sink = null;
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private static readonly DateTime T0 = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LineRoundTripsThroughParse()
    {
        string line = EventLine.Format(T0.AddMilliseconds(123), TmLevel.Warn, "s2", "p77", "ledger", "reconcile corrected",
            [("plain", 42), ("spaced", "a b"), ("quote", "say \"hi\""), ("tab", "x\ty"), ("nl", "1\n2"), ("eq", "k=v"),
             ("bs", @"C:\x"), ("empty", ""), ("null", null), ("dbl", 1.23456), ("yes", true), ("dur", TimeSpan.FromMilliseconds(1500)),
             ("ru", "Терминал")]);
        output.WriteLine(line);

        Assert.StartsWith("2026-12-08T10:00:00.123Z\tWRN\ts2\tp77\tledger\treconcile_corrected\t", line);
        Assert.DoesNotContain('\n', line);
        Assert.Equal(6, line.Count(c => c == '\t'));   // 7 колонок: поля — одной, через пробел

        Assert.True(EventLine.TryParse(line, out var r));
        Assert.Equal(T0.AddMilliseconds(123), r!.Time);
        Assert.Equal(DateTimeKind.Utc, r.Time.Kind);
        Assert.Equal(TmLevel.Warn, r.Level);
        Assert.Equal(("s2", "p77", "ledger", "reconcile_corrected"), (r.Shard, r.Node, r.Sub, r.Event));
        Assert.Equal("42", r["plain"]);
        Assert.Equal("a b", r["spaced"]);
        Assert.Equal("say \"hi\"", r["quote"]);
        Assert.Equal("x\ty", r["tab"]);
        Assert.Equal("1\n2", r["nl"]);
        Assert.Equal("k=v", r["eq"]);
        Assert.Equal(@"C:\x", r["bs"]);
        Assert.Equal("", r["empty"]);
        Assert.Equal("", r["null"]);
        Assert.Equal("1.235", r["dbl"]);   // инвариантная культура, 3 знака
        Assert.Equal("1", r["yes"]);
        Assert.Equal("1500", r["dur"]);     // TimeSpan — в миллисекундах
        Assert.Equal("Терминал", r["ru"]);
        Assert.Equal(13, r.Fields.Count);
    }

    [Fact]
    public void LineWithoutFieldsAndBadLines()
    {
        string line = EventLine.Format(T0, TmLevel.Info, "", "-", "coord", "handshake", []);
        Assert.Equal("2026-12-08T10:00:00.000Z\tINF\t-\t-\tcoord\thandshake\t", line);
        Assert.True(EventLine.TryParse(line, out var r));
        Assert.Empty(r!.Fields);

        Assert.False(EventLine.TryParse("", out _));
        Assert.False(EventLine.TryParse("not a line", out _));
        Assert.False(EventLine.TryParse("2026-12-08T10:00:00.000Z\tXXX\ts\tn\tsub\tev\t", out _));
        Assert.Equal("a_b_c_d", EventLine.Token("a b\tc=d"));
    }

    [Fact]
    public void FilesRotateBySizeAndKeepOnlyN()
    {
        string path = Path.Combine(dir, "x.metrics.tsv");
        using (var f = new RotatingFile(path, maxBytes: 200, keep: 2, header: "time\tmetric\tvalue"))
        {
            for (int i = 0; i < 60; i++) { f.WriteLine($"line {i:D3} " + new string('#', 20)); }
        }
        string[] files = Directory.GetFiles(dir).Select(Path.GetFileName).Order().ToArray()!;
        output.WriteLine(string.Join(", ", files));
        Assert.Equal(["x.metrics.1.tsv", "x.metrics.2.tsv", "x.metrics.tsv"], files);
        foreach (string file in Directory.GetFiles(dir))
        {
            Assert.True(new FileInfo(file).Length <= 200, file);
            Assert.Equal("time\tmetric\tvalue", File.ReadLines(file).First());   // заголовок — в каждом файле
        }
        // Последняя строка — в текущем файле, предыдущие — по старшинству в .1 и .2; ничего не перемешано.
        Assert.EndsWith("line 059 " + new string('#', 20), File.ReadLines(path).Last());
        int Last(string p) => int.Parse(File.ReadLines(p).Last().Substring(5, 3));
        int First(string p) => int.Parse(File.ReadLines(p).Skip(1).First().Substring(5, 3));
        Assert.Equal(First(path) - 1, Last(RotatingFile.Rotated(path, 1)));
        Assert.Equal(First(RotatingFile.Rotated(path, 1)) - 1, Last(RotatingFile.Rotated(path, 2)));
    }

    [Fact]
    public void ReopenedFileAppendsWithoutSecondHeader()
    {
        string path = Path.Combine(dir, "y.metrics.tsv");
        using (var f = new RotatingFile(path, 1 << 20, 2, "h")) { f.WriteLine("a"); }
        using (var f = new RotatingFile(path, 1 << 20, 2, "h")) { f.WriteLine("b"); }
        Assert.Equal(["h", "a", "b"], File.ReadAllLines(path));
    }

    [Fact]
    public void SamplingTurnsCountersIntoRatesAndObservationsIntoAvgMax()
    {
        DateTime now = T0;
        using var sink = new TelemetrySink(dir, "shard2", () => now);
        double? gauge = 7;
        sink.Gauge("players", () => gauge);
        sink.Gauge("broken", () => throw new InvalidOperationException());
        sink.Gauge("nan", () => double.NaN);
        sink.GaugeSet("hb.age_s", () => [("s1", 0.5), ("s3", 2)]);

        sink.Count("bus.rx_msgs_s", 100);          // до начала отсчёта — не в скорость
        Assert.True(sink.Tick());                  // первая выборка — сразу, без счётчиков
        Assert.DoesNotContain(sink.Last, r => r.Metric == "bus.rx_msgs_s");
        sink.Count("bus.rx_msgs_s", 3);
        sink.Count("bus.rx_msgs_s", 2);
        sink.Observe("hb.gap_s{s1}", 1.0);
        sink.Observe("hb.gap_s{s1}", 3.0);
        now = T0.AddSeconds(0.5);
        Assert.False(sink.Tick());                 // период (1 с) не прошёл
        now = T0.AddSeconds(2);
        gauge = null;                              // нет значения — строки нет
        Assert.True(sink.Tick());

        var last = sink.Last.ToDictionary(r => r.Metric, r => r.Value);
        Assert.Equal(2.5, last["bus.rx_msgs_s"]);  // 5 за 2 с
        Assert.Equal(2.0, last["hb.gap_s.avg{s1}"]);
        Assert.Equal(3.0, last["hb.gap_s.max{s1}"]);
        Assert.Equal(0.5, last["hb.age_s{s1}"]);
        Assert.Equal(2.0, last["hb.age_s{s3}"]);
        Assert.False(last.ContainsKey("players"));
        Assert.False(last.ContainsKey("broken"));
        Assert.False(last.ContainsKey("nan"));
        Assert.True(last.ContainsKey("tm.cost_us_s"));

        now = T0.AddSeconds(3);
        Assert.True(sink.Tick());
        last = sink.Last.ToDictionary(r => r.Metric, r => r.Value);
        Assert.Equal(0.0, last["bus.rx_msgs_s"]);  // счётчик обнулён, но кривая не рвётся
        Assert.False(last.ContainsKey("hb.gap_s.avg{s1}"));   // наблюдений за интервал не было

        string[] rows = ReadShared(sink.MetricsPath);
        Assert.Equal(TelemetrySink.MetricsHeader, rows[0]);
        Assert.Contains("2026-12-08T10:00:02.000Z\tbus.rx_msgs_s\t2.5", rows);
        Assert.Equal("hb.gap_s.avg{s1}", TelemetrySink.Suffixed("hb.gap_s{s1}", ".avg"));
        Assert.Equal("tick.step_ms.max", TelemetrySink.Suffixed("tick.step_ms", ".max"));
    }

    [Fact]
    public void DebugLinesOnlyWhenVerboseAndMirrorSeesWarnings()
    {
        using var sink = new TelemetrySink(dir, "shard1", () => T0) { Shard = "s1", Node = "p9" };
        var mirrored = new List<TmLevel>();
        sink.Mirror = (level, _) => mirrored.Add(level);
        Tm.Sink = sink;

        Tm.Dbg("coord", "hb.sent", ("to", 2));
        Tm.Info("coord", "handshake", ("peer", "s2"));
        sink.Verbose = true;
        Tm.Dbg("coord", "hb.sent", ("to", 3));
        Tm.Warn("coord", "hb.missed", ("peer", "s2"));

        var lines = ReadShared(sink.EventsPath).Select(l => EventLine.TryParse(l, out var r) ? r! : throw new Exception(l)).ToList();
        Assert.Equal(["handshake", "hb.sent", "hb.missed"], lines.Select(l => l.Event));
        Assert.Equal("3", lines[1]["to"]);
        Assert.All(lines, l => Assert.Equal(("s1", "p9"), (l.Shard, l.Node)));
        Assert.Equal([TmLevel.Info, TmLevel.Debug, TmLevel.Warn], mirrored);
    }

    [Fact]
    public void WithoutSinkEverythingIsNoOp()
    {
        Tm.Sink = null;
        Tm.Info("x", "y", ("a", 1));
        Tm.Count("c");
        Tm.Observe("o", 1);
        Tm.Gauge("g", () => 1);
        Assert.False(Tm.Verbose);
    }

    [Fact]
    public void BusFileNameCarriesSendTime()
    {
        var t = new DateTime(2026, 12, 8, 10, 0, 1, DateTimeKind.Utc);
        Assert.Equal(t, BusLatency.SentAt($@"C:\bus\ledger\2\{t.Ticks:D20}_1_0000000007.frm"));
        Assert.Null(BusLatency.SentAt("garbage.frm"));
        Assert.Null(BusLatency.SentAt("-5_1_2.frm"));
    }

    /// <summary>
    /// OP: цена при выключенном подробном логе. На шаг сервера мод делает порядка десятка вызовов Tm (счётчики, такт);
    /// DBG-строки — по кадру шины. Требование: DBG выкл. — меньше 1 мкс на вызов, счётчик — меньше 1 мкс.
    /// При шаге 16,7 мс (60 шагов/с) это < 0,01 % шага на вызов.
    /// </summary>
    [Fact]
    public void DebugOffCostIsNegligible()
    {
        using var sink = new TelemetrySink(dir, "cost", null) { Verbose = false };
        Tm.Sink = sink;
        const int n = 200_000;
        for (int i = 0; i < 1000; i++) { Tm.Dbg("bus", "rx", ("from", i), ("bytes", 100)); Tm.Count("bus.rx_msgs_s"); }

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) { Tm.Dbg("bus", "rx", ("from", i), ("bytes", 100)); }
        double dbgNs = sw.Elapsed.TotalMilliseconds * 1e6 / n;

        sw.Restart();
        for (int i = 0; i < n; i++) { Tm.Count("bus.rx_msgs_s"); Tm.Observe("tick.step_ms", i); }
        double countNs = sw.Elapsed.TotalMilliseconds * 1e6 / n / 2;

        const int lines = 2000;
        sw.Restart();
        for (int i = 0; i < lines; i++) { Tm.Info("ledger", "op.sent", ("kind", "Spend"), ("amount", i), ("peers", 2)); }
        double infoUs = sw.Elapsed.TotalMilliseconds * 1e3 / lines;

        output.WriteLine($"DBG off: {dbgNs:0} ns/call; Count/Observe: {countNs:0} ns/call; INF line written+flushed: {infoUs:0.0} us/line");
        Assert.DoesNotContain(ReadShared(sink.EventsPath), l => l.Contains("\tDBG\t"));
        Assert.True(dbgNs < 1000, $"DBG off costs {dbgNs:0} ns per call");
        Assert.True(countNs < 1000, $"Count/Observe cost {countNs:0} ns per call");
    }
}
