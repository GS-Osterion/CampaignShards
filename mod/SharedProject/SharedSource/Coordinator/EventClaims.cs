// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Заявки неповторяемых событий (Q38 решён; CLAUDE.md EN206, SH63; ИЗМЕНЕНИЯ J96). Ядро без игры — собирается и в тестах.
//   событие из набора OncePerLevel или Exhaustible завершилось у шарда первым -> заявка «event:<префаб>» / «set:<набор>» на
//   уровень (локация или переход) — операция журнала всем; у остальных сервер вносит её в ванильный LevelData
//   (NonRepeatableEvents, ExhaustEventSet) — выбор событий ванили её читает и это событие больше не выбирает (EN206).
//   «event:» держится и в сейве (элемент мода; без мода пропускается) — после слияния мира (KO48) вносится заново;
//   «set:» — только вживую: ваниль сама снимает исчерпание шагом мира (LevelData.cs:336), мод его не продлевает.
using System.Globalization;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public sealed class EventClaims
{
    public const string XmlName = "CampaignShardsEventClaims";
    public const string EventPrefix = "event:";
    public const string SetPrefix = "set:";
    /// <summary>Предел хранимых заявок «event:» (старые уходят): уровней × неповторяемых событий в кампании меньше.</summary>
    public const int MaxKept = 2000;
    private const ushort ConnectionBit = 0x8000;

    private readonly HashSet<(ushort Level, string Claim)> known = new();
    private readonly List<(ushort Level, string Claim)> kept = new();

    public int Count => known.Count;
    public IReadOnlyList<(ushort Level, string Claim)> Kept => kept;

    /// <summary>Уровень заявки: номер локации карты или 0x8000 | номер перехода (Map.Connections).</summary>
    public static ushort LocationLevel(int index) => checked((ushort)index) < ConnectionBit ? (ushort)index : throw new ArgumentOutOfRangeException(nameof(index));
    public static ushort ConnectionLevel(int index) => index < ConnectionBit ? (ushort)(ConnectionBit | index) : throw new ArgumentOutOfRangeException(nameof(index));
    public static (bool Connection, int Index) Decode(ushort level) => ((level & ConnectionBit) != 0, level & ~ConnectionBit);

    public static string ForEvent(string prefab) => EventPrefix + prefab;
    public static string ForSet(string set) => SetPrefix + set;
    public static bool Valid(string claim) =>
        claim.Length is > 0 and <= 200 && (claim.StartsWith(EventPrefix, StringComparison.Ordinal) && claim.Length > EventPrefix.Length
                                            || claim.StartsWith(SetPrefix, StringComparison.Ordinal) && claim.Length > SetPrefix.Length);

    /// <summary>Новая заявка? Повтор (своя или пришедшая ещё раз) — false; «event:» запоминается для сейва.</summary>
    public bool Add(ushort level, string claim)
    {
        if (!Valid(claim) || !known.Add((level, claim))) { return false; }
        if (claim.StartsWith(EventPrefix, StringComparison.Ordinal))
        {
            kept.Add((level, claim));
            if (kept.Count > MaxKept) { kept.RemoveAt(0); }
        }
        return true;
    }

    public bool Has(ushort level, string claim) => known.Contains((level, claim));

    public void Clear()
    {
        known.Clear();
        kept.Clear();
    }

    public XElement ToXml() =>
        new(XmlName, kept.Select(k => new XElement("c", new XAttribute("l", k.Level.ToString(CultureInfo.InvariantCulture)), new XAttribute("id", k.Claim))));

    /// <summary>Из элемента режима кампании сейва; нет элемента (сейв без мода или до J96) — пусто.</summary>
    public static EventClaims FromSave(XElement? modeElement)
    {
        var claims = new EventClaims();
        foreach (var c in modeElement?.Element(XmlName)?.Elements("c") ?? [])
        {
            if (ushort.TryParse(c.Attribute("l")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort level) && c.Attribute("id")?.Value is { } id)
            {
                claims.Add(level, id);
            }
        }
        return claims;
    }
}
