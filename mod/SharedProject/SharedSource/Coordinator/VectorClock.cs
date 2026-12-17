// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Векторные часы {SteamID: u64} — причинный порядок операций (CLAUDE.md KO2, docs/протокол.md п.3).
namespace CampaignShards.Coordinator;

public enum ClockOrder { Equal, Before, After, Concurrent }

public sealed class VectorClock
{
    private readonly SortedDictionary<ulong, ulong> counters = new();

    public IReadOnlyDictionary<ulong, ulong> Counters => counters;

    public ulong this[ulong node] => counters.TryGetValue(node, out ulong v) ? v : 0;

    /// <summary>Своё событие-операция: свой счётчик +1.</summary>
    public void Tick(ulong self) => counters[self] = this[self] + 1;

    /// <summary>Поставить счётчик узла (журнал: последняя доставленная операция автора; номера с разрывами, J45).</summary>
    public void Set(ulong node, ulong value) => counters[node] = value;

    /// <summary>Поэлементный минимум (стабильный вектор свёртки).</summary>
    public static VectorClock Min(IEnumerable<VectorClock> clocks)
    {
        var list = clocks.ToList();
        var m = new VectorClock();
        if (list.Count == 0) { return m; }
        foreach (ulong node in list.SelectMany(c => c.counters.Keys).Distinct())
        {
            m.counters[node] = list.Min(c => c[node]);
        }
        return m;
    }

    /// <summary>Не меньше ни в одном элементе (догнал, CLAUDE.md KO17).</summary>
    public bool Covers(VectorClock other) => other.counters.All(kv => this[kv.Key] >= kv.Value);

    /// <summary>Слияние: поэлементный максимум.</summary>
    public void Merge(VectorClock other)
    {
        foreach (var (node, v) in other.counters)
        {
            if (v > this[node]) { counters[node] = v; }
        }
    }

    public VectorClock Copy()
    {
        var c = new VectorClock();
        foreach (var (node, v) in counters) { c.counters[node] = v; }
        return c;
    }

    /// <summary>Как this относится к other: раньше, позже, равно или параллельно.</summary>
    public ClockOrder Compare(VectorClock other)
    {
        bool less = false, greater = false;
        foreach (ulong node in counters.Keys.Union(other.counters.Keys))
        {
            ulong a = this[node], b = other[node];
            if (a < b) { less = true; }
            if (a > b) { greater = true; }
        }
        return (less, greater) switch
        {
            (false, false) => ClockOrder.Equal,
            (true, false) => ClockOrder.Before,
            (false, true) => ClockOrder.After,
            _ => ClockOrder.Concurrent
        };
    }

    public void Write(WireWriter w)
    {
        if (counters.Count > ushort.MaxValue) { throw new InvalidOperationException("clock too large"); }
        w.U16((ushort)counters.Count);
        foreach (var (node, v) in counters)
        {
            w.U64(node);
            w.U64(v);
        }
    }

    public static VectorClock Read(WireReader r)
    {
        var c = new VectorClock();
        int n = r.U16();
        for (int i = 0; i < n; i++)
        {
            ulong node = r.U64();
            ulong v = r.U64();
            if (!c.counters.TryAdd(node, v)) { throw new MalformedFrameException("duplicate clock entry"); }
        }
        return c;
    }

    public override string ToString() => "{" + string.Join(",", counters.Select(kv => $"{kv.Key}:{kv.Value}")) + "}";
}
