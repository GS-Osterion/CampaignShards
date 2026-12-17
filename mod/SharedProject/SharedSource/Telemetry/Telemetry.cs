// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Наблюдаемость мода (J50, CLAUDE.md OP5–OP9): лог событий и метрики — файл на процесс (шард или клиент), без игры.
//   события  <имя>.events.log   — строка: время UTC \t уровень \t шард \t узел \t подсистема \t событие \t поля k=v;
//   метрики  <имя>.metrics.tsv  — длинная таблица: время UTC \t метрика \t значение, выборка раз в Interval.
// Подробный уровень (DBG: каждый heartbeat, кадры шины) выключен по умолчанию; выключенный стоит одну проверку флага.
// Время и папка задаются снаружи — тесты детерминированы (Tests/TelemetryTests.cs).
global using CampaignShards.Telemetry;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CampaignShards.Telemetry;

public enum TmLevel { Debug, Info, Warn, Error }

/// <summary>Разобранная строка лога событий (просмотрщик и тесты).</summary>
public sealed record EventRecord(DateTime Time, TmLevel Level, string Shard, string Node, string Sub, string Event, IReadOnlyList<KeyValuePair<string, string>> Fields)
{
    public string? this[string key] => Fields.FirstOrDefault(f => f.Key == key).Value;
}

/// <summary>Формат строки лога событий. Меняется только вместе с просмотрщиком tools/curves.html и docs/испытания.md.</summary>
public static class EventLine
{
    public const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    private static readonly string[] Levels = ["DBG", "INF", "WRN", "ERR"];

    public static string LevelName(TmLevel level) => Levels[(int)level];

    public static string Time(DateTime utc) => utc.ToString(TimeFormat, CultureInfo.InvariantCulture);

    public static string Format(DateTime utc, TmLevel level, string shard, string node, string sub, string ev, ReadOnlySpan<(string Key, object? Value)> fields)
    {
        var sb = new StringBuilder(128);
        sb.Append(Time(utc)).Append('\t').Append(Levels[(int)level]).Append('\t')
          .Append(Token(shard)).Append('\t').Append(Token(node)).Append('\t')
          .Append(Token(sub)).Append('\t').Append(Token(ev)).Append('\t');
        for (int i = 0; i < fields.Length; i++)
        {
            if (i > 0) { sb.Append(' '); }
            sb.Append(Token(fields[i].Key)).Append('=');
            AppendValue(sb, Value(fields[i].Value));
        }
        return sb.ToString();
    }

    /// <summary>Значение поля: числа — инвариантной культурой (точка), дробные — до тысячных; bool — 1/0.</summary>
    public static string Value(object? v) => v switch
    {
        null => "",
        string s => s,
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        float f => f.ToString("0.###", CultureInfo.InvariantCulture),
        bool b => b ? "1" : "0",
        TimeSpan t => t.TotalMilliseconds.ToString("0.#", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>Шард, узел, подсистема, событие, ключ — одно слово: пробелы и табы -> «_», пусто -> «-».</summary>
    public static string Token(string s)
    {
        if (string.IsNullOrEmpty(s)) { return "-"; }
        if (s.IndexOfAny([' ', '\t', '\n', '\r', '=', '"']) < 0) { return s; }
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) { sb.Append(c is ' ' or '\t' or '\n' or '\r' or '=' or '"' ? '_' : c); }
        return sb.ToString();
    }

    private static void AppendValue(StringBuilder sb, string v)
    {
        bool quote = v.Length == 0 || v.AsSpan().IndexOfAny(" \t\n\r\"=\\") >= 0;
        if (!quote) { sb.Append(v); return; }
        sb.Append('"');
        foreach (char c in v)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
    }

    public static bool TryParse(string line, out EventRecord? rec)
    {
        rec = null;
        string[] p = line.Split('\t', 7);
        if (p.Length < 6) { return false; }
        if (!DateTime.TryParseExact(p[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)) { return false; }
        int lv = Array.IndexOf(Levels, p[1]);
        if (lv < 0) { return false; }
        var fields = new List<KeyValuePair<string, string>>();
        string f = p.Length > 6 ? p[6] : "";
        int i = 0;
        while (i < f.Length)
        {
            while (i < f.Length && f[i] == ' ') { i++; }
            int eq = f.IndexOf('=', i);
            if (eq < 0) { break; }
            string key = f[i..eq];
            i = eq + 1;
            var v = new StringBuilder();
            if (i < f.Length && f[i] == '"')
            {
                i++;
                while (i < f.Length && f[i] != '"')
                {
                    if (f[i] == '\\' && i + 1 < f.Length)
                    {
                        i++;
                        v.Append(f[i] switch { 't' => '\t', 'n' => '\n', 'r' => '\r', _ => f[i] });
                    }
                    else { v.Append(f[i]); }
                    i++;
                }
                i++;
            }
            else
            {
                int end = f.IndexOf(' ', i);
                if (end < 0) { end = f.Length; }
                v.Append(f, i, end - i);
                i = end;
            }
            fields.Add(new(key, v.ToString()));
        }
        rec = new EventRecord(t, (TmLevel)lv, p[2], p[3], p[4], p[5], fields);
        return true;
    }
}

/// <summary>
/// Файл, который сам ротируется по размеру: name.ext -> name.1.ext -> … -> name.<keep>.ext (старший удаляется).
/// Пишет строку сразу (падение процесса не теряет хвост); читать его можно на ходу (FileShare.ReadWrite).
/// </summary>
public sealed class RotatingFile : IDisposable
{
    private readonly long maxBytes;
    private readonly int keep;
    private readonly string? header;
    private FileStream? stream;
    private long length;

    public RotatingFile(string path, long maxBytes, int keep, string? header = null)
    {
        FilePath = path;
        this.maxBytes = maxBytes;
        this.keep = Math.Max(1, keep);
        this.header = header;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    public string FilePath { get; }

    /// <summary>Имя N-го старого файла: shard1.events.log -> shard1.events.1.log.</summary>
    public static string Rotated(string path, int n) =>
        Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Path.GetFileNameWithoutExtension(path)}.{n}{Path.GetExtension(path)}");

    public void WriteLine(string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        Open();
        if (length > 0 && length + bytes.Length > maxBytes)
        {
            Rotate();
            Open();
        }
        stream!.Write(bytes);
        stream.Flush();
        length += bytes.Length;
    }

    private void Open()
    {
        if (stream is not null) { return; }
        stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1);
        length = stream.Length;
        if (length == 0 && header is not null)
        {
            byte[] h = Encoding.UTF8.GetBytes(header + "\n");
            stream.Write(h);
            length = h.Length;
        }
    }

    private void Rotate()
    {
        stream!.Dispose();
        stream = null;
        File.Delete(Rotated(FilePath, keep));
        for (int n = keep - 1; n >= 1; n--)
        {
            if (File.Exists(Rotated(FilePath, n))) { File.Move(Rotated(FilePath, n), Rotated(FilePath, n + 1)); }
        }
        File.Move(FilePath, Rotated(FilePath, 1));
    }

    public void Dispose()
    {
        stream?.Dispose();
        stream = null;
    }
}

/// <summary>
/// Лог событий и метрики одного процесса. Метрики трёх видов:
///   Count   — счётчик; в выборку идёт скорость за секунду (имя с суффиксом _s задаёт сам вызывающий);
///   Observe — наблюдения за интервал; в выборку — name.avg и name.max (если были);
///   Gauge   — значение «сейчас», читается в момент выборки; GaugeSet — то же с метками ({s2}, {p…}).
/// Все вызовы под замком: лог зовут и из чужих потоков (консоль игры).
/// </summary>
public sealed class TelemetrySink : IDisposable
{
    public const string MetricsHeader = "time\tmetric\tvalue";

    private readonly object gate = new();
    private readonly Func<DateTime> clock;
    private readonly RotatingFile events;
    private readonly RotatingFile metrics;
    private readonly Dictionary<string, double> counters = new();
    private readonly Dictionary<string, (double Sum, double Max, int N)> observed = new();
    private readonly Dictionary<string, Func<double?>> gauges = new();
    private readonly Dictionary<string, Func<IEnumerable<(string Label, double Value)>>> gaugeSets = new();
    private DateTime? lastSample;
    private long costTicks;

    public TelemetrySink(string dir, string name, Func<DateTime>? clock = null, long maxBytes = 8 << 20, int keep = 4)
    {
        this.clock = clock ?? (() => DateTime.UtcNow);
        Name = name;
        events = new RotatingFile(Path.Combine(dir, name + ".events.log"), maxBytes, keep);
        metrics = new RotatingFile(Path.Combine(dir, name + ".metrics.tsv"), maxBytes, keep, MetricsHeader);
    }

    public string Name { get; }
    public string EventsPath => events.FilePath;
    public string MetricsPath => metrics.FilePath;
    public string Shard { get; set; } = "-";
    public string Node { get; set; } = "-";
    public bool Verbose { get; set; }
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Последняя выборка — для консольной сводки.</summary>
    public IReadOnlyList<(string Metric, double Value)> Last { get; private set; } = [];
    public DateTime? LastAt => lastSample;

    /// <summary>Строка ушла в лог событий (и в консоль игры, если задано снаружи) — для зеркала WRN/ERR.</summary>
    public Action<TmLevel, string>? Mirror { get; set; }

    public bool Enabled(TmLevel level) => level != TmLevel.Debug || Verbose;

    public void Write(TmLevel level, string sub, string ev, ReadOnlySpan<(string Key, object? Value)> fields)
    {
        if (!Enabled(level)) { return; }
        long t0 = Stopwatch.GetTimestamp();
        string line;
        lock (gate)
        {
            line = EventLine.Format(clock(), level, Shard, Node, sub, ev, fields);
            try { events.WriteLine(line); }
            catch (IOException) { }
            costTicks += Stopwatch.GetTimestamp() - t0;
        }
        Mirror?.Invoke(level, line);
    }

    /// <summary>Суффикс встаёт перед меткой: hb.gap_s{s2} -> hb.gap_s.avg{s2}.</summary>
    public static string Suffixed(string metric, string suffix)
    {
        int brace = metric.IndexOf('{');
        return brace < 0 ? metric + suffix : metric[..brace] + suffix + metric[brace..];
    }

    public void Count(string metric, double delta)
    {
        lock (gate) { counters[metric] = counters.GetValueOrDefault(metric) + delta; }
    }

    public void Observe(string metric, double value)
    {
        lock (gate)
        {
            var o = observed.GetValueOrDefault(metric);
            observed[metric] = (o.Sum + value, o.N == 0 ? value : Math.Max(o.Max, value), o.N + 1);
        }
    }

    public void Gauge(string metric, Func<double?> read)
    {
        lock (gate) { gauges[metric] = read; }
    }

    public void GaugeSet(string metric, Func<IEnumerable<(string Label, double Value)>> read)
    {
        lock (gate) { gaugeSets[metric] = read; }
    }

    /// <summary>Выборка, если подошёл срок. Счётчики — в скорость за секунду фактического интервала.</summary>
    public bool Tick()
    {
        DateTime now = clock();
        lock (gate)
        {
            if (lastSample is { } last && now - last < Interval) { return false; }
            long t0 = Stopwatch.GetTimestamp();
            bool first = lastSample is null;
            double seconds = lastSample is { } l ? Math.Max((now - l).TotalSeconds, 1e-3) : Interval.TotalSeconds;
            lastSample = now;
            var rows = new List<(string, double)>();
            // Первая выборка только задаёт начало отсчёта: интервала у счётчиков ещё нет, скорость была бы ложной.
            if (!first) { foreach (var (k, v) in counters.OrderBy(kv => kv.Key, StringComparer.Ordinal)) { rows.Add((k, v / seconds)); } }
            foreach (var k in counters.Keys.ToList()) { counters[k] = 0; }
            foreach (var (k, o) in observed.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (o.N == 0) { continue; }
                rows.Add((Suffixed(k, ".avg"), o.Sum / o.N));
                rows.Add((Suffixed(k, ".max"), o.Max));
            }
            observed.Clear();
            foreach (var (k, read) in gauges.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                double? v;
                try { v = read(); } catch (Exception) { v = null; }
                if (v is { } x && double.IsFinite(x)) { rows.Add((k, x)); }
            }
            foreach (var (k, read) in gaugeSets.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                try
                {
                    foreach (var (label, x) in read()) { if (double.IsFinite(x)) { rows.Add(($"{k}{{{label}}}", x)); } }
                }
                catch (Exception) { }
            }
            // Цена самой телеметрии: микросекунды в секунду (OP7) — за прошлый интервал, включая эту выборку.
            costTicks += Stopwatch.GetTimestamp() - t0;
            rows.Add(("tm.cost_us_s", costTicks * 1e6 / Stopwatch.Frequency / seconds));
            costTicks = 0;

            string time = EventLine.Time(now);
            var sb = new StringBuilder(rows.Count * 40);
            foreach (var (k, v) in rows)
            {
                sb.Append(time).Append('\t').Append(k).Append('\t').Append(v.ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
            }
            try { metrics.WriteLine(sb.ToString(0, sb.Length - 1)); }
            catch (IOException) { }
            Last = rows;
            return true;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            events.Dispose();
            metrics.Dispose();
        }
    }
}

/// <summary>
/// Точка входа для кода мода: Tm.Info("coord", "peer.unavailable", ("peer", id)). Без приёмника (тесты ядра) — ничего
/// не делает. Приёмник ставит Plugin.Init (папка ServerLogs/CampaignShards рядом с логами игры, docs/испытания.md).
/// </summary>
public static class Tm
{
    public static TelemetrySink? Sink { get; set; }

    public static bool Verbose => Sink is { Verbose: true };

    public static void Dbg(string sub, string ev, params (string Key, object? Value)[] fields) => Sink?.Write(TmLevel.Debug, sub, ev, fields);
    public static void Info(string sub, string ev, params (string Key, object? Value)[] fields) => Sink?.Write(TmLevel.Info, sub, ev, fields);
    public static void Warn(string sub, string ev, params (string Key, object? Value)[] fields) => Sink?.Write(TmLevel.Warn, sub, ev, fields);
    public static void Error(string sub, string ev, params (string Key, object? Value)[] fields) => Sink?.Write(TmLevel.Error, sub, ev, fields);

    public static void Count(string metric, double delta = 1) => Sink?.Count(metric, delta);
    public static void Observe(string metric, double value) => Sink?.Observe(metric, value);
    public static void Gauge(string metric, Func<double?> read) => Sink?.Gauge(metric, read);
    public static void GaugeSet(string metric, Func<IEnumerable<(string Label, double Value)>> read) => Sink?.GaugeSet(metric, read);

    /// <summary>Метка узла в именах метрик: хост шарда — s<номер>, игрок — p<SteamID>.</summary>
    public static string PeerLabel(ushort? shard, ulong id) => shard is { } s && s > 0 ? "s" + s : "p" + id;
}

/// <summary>
/// Такт сервера по ванильному циклу (gh:Barotrauma/BarotraumaServer/ServerSource/GameMain.cs:311–352): хуки PreUpdate и
/// PostUpdate стоят вокруг одного фиксированного шага. Ванильный счётчик «updates/s» там приватный (prevUpdateRates),
/// у сервера PerformanceCounter нет — считаем то же сами: шаги в секунду, длительность шага, наибольший разрыв между шагами,
/// время хуков мода. Значения — метрики tick.* и mod.* (CLAUDE.md OP6).
/// </summary>
public sealed class TickMeter
{
    private long stepStart, lastStart;
    private long modTicks;

    public void Pre()
    {
        long now = Stopwatch.GetTimestamp();
        if (lastStart != 0) { Tm.Observe("tick.gap_ms", (now - lastStart) * 1000.0 / Stopwatch.Frequency); }
        lastStart = stepStart = now;
        Tm.Count("tick.rate");
    }

    public void Post()
    {
        if (stepStart == 0) { return; }
        Tm.Observe("tick.step_ms", (Stopwatch.GetTimestamp() - stepStart) * 1000.0 / Stopwatch.Frequency);
        Tm.Count("mod.ms_s", modTicks * 1000.0 / Stopwatch.Frequency);
        modTicks = 0;
    }

    /// <summary>Обёртка хука мода: его время копится в mod.ms_s (миллисекунды мода за секунду).</summary>
    public Action<float> Timed(Action<float> hook) => dt =>
    {
        long t0 = Stopwatch.GetTimestamp();
        try { hook(dt); }
        finally { modTicks += Stopwatch.GetTimestamp() - t0; }
    };
}

/// <summary>Файловая шина самопроверок: имя кадра начинается временем отправки (UtcTicks, 20 цифр) — задержка без поля в протоколе.</summary>
public static class BusLatency
{
    public static DateTime? SentAt(string file)
    {
        string name = Path.GetFileName(file);
        int us = name.IndexOf('_');
        return us > 0 && long.TryParse(name.AsSpan(0, us), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long ticks)
            && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
            ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }
}
