// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Терминал дальней связи, текст (этап 5; CLAUDE.md SV1–SV3, SV6–SV9; ИЗМЕНЕНИЯ J48). Ядро без игры — собирается и в тестах.
//   строка между шардами = операция журнала Text (Ledger.cs): частота, кто, текст; журнал доставляет и догоняет, как почту;
//   у получателя — ящик TerminalInbox: строка ждёт, пока в шарде идёт раунд и есть терминал этой частоты (SV7);
//   задержка по расстоянию (SV6) — место оставлено: TerminalInbox.Delay, сейчас ноль.
namespace CampaignShards.Coordinator;

public static class TerminalText
{
    /// <summary>Предел текста = ванильный предел чата и терминала (ChatMessage.MaxLength, Terminal.MaxMessageLength = 200).</summary>
    public const int MaxText = 200;

    /// <summary>Предел имени отправителя — как у имени локации и игрока в ванили (Location.MaxNameLength = 32).</summary>
    public const int MaxName = 32;

    /// <summary>Ванильный диапазон канала WifiComponent (MinChannel 0, MaxChannel 10000; SV3, SV5).</summary>
    public const int MaxChannel = 10000;

    /// <summary>Разделитель имени и текста в поле Text операции: управляющий символ, в именах и тексте его нет (вырезается).</summary>
    private const char Sep = '\u001F';

    public static string ClampText(string text)
    {
        text = (text ?? "").Replace(Sep.ToString(), "").Trim();
        return text.Length > MaxText ? text[..MaxText] : text;
    }

    public static string ClampName(string name)
    {
        name = (name ?? "").Replace(Sep.ToString(), "").Replace('\n', ' ').Trim();
        if (name.Length == 0) { name = "?"; }
        return name.Length > MaxName ? name[..MaxName] : name;
    }

    public static ushort ClampChannel(int channel) => (ushort)Math.Clamp(channel, 0, MaxChannel);

    public static string Pack(string name, string text) => ClampName(name) + Sep + ClampText(text);

    public static (string Name, string Text) Unpack(string packed)
    {
        int i = packed.IndexOf(Sep);
        return i < 0 ? ("?", packed) : (packed[..i], packed[(i + 1)..]);
    }

    /// <summary>
    /// Строки на экран терминала: «[Имя сервера] Имя: текст». Ванильный Terminal режет вход до 200 символов (Terminal.cs:139) —
    /// длиннее режем сами по словам на куски ≤ 200, чтобы не потерять хвост. shard = 0 — свой шард (ванильная связь, без метки).
    /// J110: метка — имя сервера шарда (как в списке серверов и окне мода), не знаем — «#N»: без слов, одинаково на всех языках.
    /// </summary>
    public static IReadOnlyList<string> Format(ushort shard, string name, string text, string? serverName = null)
    {
        string head = shard == 0 ? $"{name}: " : $"[{Label(shard, serverName)}] {name}: ";
        string line = head + text;
        var parts = new List<string>();
        while (line.Length > MaxText)
        {
            int cut = line.LastIndexOf(' ', MaxText);          // кусок line[..cut] ≤ 200 символов
            if (cut < MaxText / 2) { cut = MaxText; }           // длинное слово без пробелов — режем по пределу
            parts.Add(line[..cut].TrimEnd());
            line = line[cut..].TrimStart();
        }
        if (line.Length > 0) { parts.Add(line); }
        return parts;
    }

    /// <summary>Метка шарда в строке терминала: имя его сервера без перевода строк, иначе «#N».</summary>
    public static string Label(ushort shard, string? serverName) =>
        string.IsNullOrWhiteSpace(serverName) ? $"#{shard}" : serverName.Replace('\n', ' ').Replace(Sep.ToString(), "").Trim();
}

/// <summary>Строка от другого шарда: откуда, частота, кто, текст; Due — когда её можно показать (задержка SV6); Id — номер операции журнала (Q56).</summary>
public sealed record TerminalLine(ushort FromShard, ushort Channel, string Name, string Text, TimeSpan Due, string Id = "")
{
    public IReadOnlyList<string> Display(string? serverName = null) => TerminalText.Format(FromShard, Name, Text, serverName);
}

/// <summary>
/// Ящик входящих строк шарда. Строка ждёт, пока: наступил её срок (Due), в шарде идёт раунд и есть терминал её частоты.
/// Нет такого терминала — ждёт дальше, как почта (SV7); на частоту держим не больше, чем помнит ванильный терминал (60).
/// </summary>
public sealed class TerminalInbox
{
    /// <summary>Ванильный Terminal.MaxMessages: больше экран всё равно не помнит.</summary>
    public const int PerChannel = 60;

    private readonly List<TerminalLine> pending = new();

    /// <summary>Задержка доставки от шарда-отправителя к своему: место под SV6 (расстояние на карте, квантовый модуль SV7). Сейчас ноль.</summary>
    public Func<ushort, TimeSpan> Delay { get; set; } = _ => TimeSpan.Zero;

    public int Count => pending.Count;

    public void Add(LedgerOp op, TimeSpan now) => Add(op.Shard, op.To, op.Text, now, op.Id.ToString());

    /// <summary>Строка с этим номером операции уже ждёт (Q56).</summary>
    public bool Contains(string id) => id.Length > 0 && pending.Any(l => l.Id == id);

    /// <summary>
    /// Строка от хоста журнала, если она новая: не показана по сейву (<paramref name="shown"/>) и ещё не ждёт. Хост после
    /// загрузки пересылает последние строки (Q56) — повторы отсеиваются здесь по номеру операции.
    /// </summary>
    public bool Offer(ushort fromShard, ushort channel, string packed, TimeSpan now, string id, TerminalShown shown)
    {
        if (shown.Contains(id) || Contains(id)) { return false; }
        Add(fromShard, channel, packed, now, id);
        return true;
    }

    /// <summary>Новая кампания или загрузка сейва: ждавшее пришлёт хост журнала заново (Q56).</summary>
    public void Clear() => pending.Clear();

    /// <summary>Строка шарда <paramref name="fromShard"/> на частоте <paramref name="channel"/>; packed = TerminalText.Pack(кто, текст).</summary>
    public void Add(ushort fromShard, ushort channel, string packed, TimeSpan now, string id = "")
    {
        var (name, text) = TerminalText.Unpack(packed);
        var line = new TerminalLine(fromShard, channel, name, text, now + Delay(fromShard), id);
        pending.Add(line);
        var same = pending.Where(l => l.Channel == line.Channel).ToList();
        for (int i = 0; i < same.Count - PerChannel; i++) { pending.Remove(same[i]); }
    }

    /// <summary>Строки, которые пора показать: срок наступил и в шарде есть терминал их частоты. Остальные остаются.</summary>
    public List<TerminalLine> TakeDue(TimeSpan now, Func<ushort, bool> hasTerminal)
    {
        var due = pending.Where(l => l.Due <= now && hasTerminal(l.Channel)).ToList();
        foreach (var l in due) { pending.Remove(l); }
        return due;
    }
}
