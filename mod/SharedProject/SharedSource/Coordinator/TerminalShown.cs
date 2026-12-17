// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Какие строки других шардов уже на экране терминалов шарда (Q56; CLAUDE.md SV13). Экран ванильного терминала пишется в
// сейв вместе с предметом (Terminal.Save, EN125) — значит и «что показано» должно лежать в том же сейве: упал сервер до
// сейва — откатились оба, и строка покажется снова на откатившийся экран ровно раз; не показанная — придёт от хоста
// журнала (он пересылает последние строки после загрузки) и не потеряется.
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public sealed class TerminalShown
{
    /// <summary>Элемент в сейве кампании рядом с журналом; ваниль незнакомый пропускает (EN122).</summary>
    public const string XmlName = "CampaignShardsTerminal";

    /// <summary>Сколько номеров помнить на частоту: вдвое больше, чем строк держит экран и журнал (60, EN125).</summary>
    public const int KeepPerChannel = 2 * Ledger.TextKeepPerChannel;

    private readonly Dictionary<ushort, List<string>> byChannel = new();
    private readonly HashSet<string> all = new();

    public int Count => all.Count;

    public bool Contains(string id) => id.Length > 0 && all.Contains(id);

    public void Add(ushort channel, string id)
    {
        if (id.Length == 0 || !all.Add(id)) { return; }
        if (!byChannel.TryGetValue(channel, out var list)) { byChannel[channel] = list = new(); }
        list.Add(id);
        while (list.Count > KeepPerChannel) { all.Remove(list[0]); list.RemoveAt(0); }
    }

    public XElement ToXml() => new(XmlName, byChannel.OrderBy(kv => kv.Key).Select(kv =>
        new XElement("channel", new XAttribute("ch", kv.Key), string.Join(" ", kv.Value))));

    /// <summary>
    /// Из сейва кампании. Сейв до Q56 элемента не несёт — тогда показанным считается всё, что было в журнале того сейва
    /// (как до Q56: строки из сейва не повторялись, J48).
    /// </summary>
    public static TerminalShown FromSave(XElement? modeElement)
    {
        var shown = new TerminalShown();
        if (modeElement?.Element(XmlName) is { } el)
        {
            foreach (var ch in el.Elements("channel"))
            {
                ushort channel = ushort.TryParse(ch.Attribute("ch")?.Value, out ushort c) ? c : (ushort)0;
                foreach (string id in ch.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)) { shown.Add(channel, id); }
            }
        }
        else if (modeElement?.Element(Ledger.XmlName) is { } journal)
        {
            foreach (var o in journal.Elements("op").Concat(journal.Elements("text")))
            {
                var op = LedgerOp.Decode(Convert.FromBase64String(o.Value));
                if (op.Kind == LedgerOpKind.Text) { shown.Add(op.To, op.Id.ToString()); }
            }
        }
        return shown;
    }
}
