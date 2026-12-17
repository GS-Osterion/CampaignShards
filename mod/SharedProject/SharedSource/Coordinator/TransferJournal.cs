// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Журнал переносов шарда на диске (CLAUDE.md PE23–PE26; ИЗМЕНЕНИЯ J76; Q29): состояние переноса переживает падение процесса.
// Почему не журнал координатора KO24: тот уходит на диск только с ванильным сейвом (конец раунда), а перенос идёт посреди
// раунда — падение между сейвами стёрло бы его. Здесь — свой файл шарда рядом с serversettings.xml, переписывается целиком
// (tmp + flush + замена) ДО действия, которое запись описывает (write-ahead). Ванильный сейв не тронут.
using System.Globalization;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

/// <summary>Где хранить записи переносов шарда. Save — целиком и атомарно: после возврата запись на диске.</summary>
public interface ITransferStore
{
    IReadOnlyList<TransferRecord> Load();
    void Save(IEnumerable<TransferRecord> records);
}

public static class TransferJournal
{
    public const int Version = 1;

    /// <summary>Решённых и осевших записей держать не больше: ими источник отвечает на поздний Accept («что решено?»).</summary>
    public const int KeepSettled = 256;

    public static XElement ToXml(IEnumerable<TransferRecord> records) =>
        new("campaignshardstransfers", new XAttribute("version", Version),
            records.OrderBy(t => t.Order).Select(t => new XElement("transfer",
                new XAttribute("origin", t.Id.Origin), new XAttribute("seq", t.Id.Seq),
                new XAttribute("account", t.Account), new XAttribute("name", t.Name),
                new XAttribute("from", t.From), new XAttribute("to", t.To),
                new XAttribute("role", t.Role), new XAttribute("state", t.State),
                new XAttribute("campaign", t.Campaign.ToString("x16", CultureInfo.InvariantCulture)),
                new XAttribute("applied", t.Applied), new XAttribute("settled", t.Settled),
                new XAttribute("order", t.Order), new XAttribute("peer", t.TargetPeer),
                t.Reason is null ? null : new XAttribute("reason", t.Reason),
                // J90: способ ухода и «сейв источника уже без персонажа»; у заморозки (до J90) атрибутов нет — старый журнал читается.
                t.Mode == TransferMode.Freeze ? null : new XAttribute("mode", t.Mode),
                t.SavedOut ? new XAttribute("savedout", true) : null,
                t.Package.Length == 0 ? null : new XElement("package", Convert.ToBase64String(t.Package)))));

    /// <summary>Обратно; пакет распаковывается сразу (битый пакет — исключение MalformedFrameException).</summary>
    public static List<TransferRecord> FromXml(XElement root)
    {
        if ((int?)root.Attribute("version") != Version) { throw new MalformedFrameException($"transfer journal version {(string?)root.Attribute("version")}, expected {Version}"); }
        var list = new List<TransferRecord>();
        foreach (var e in root.Elements("transfer"))
        {
            byte[] package = e.Element("package") is { } p ? Convert.FromBase64String(p.Value) : [];
            var t = new TransferRecord
            {
                Id = new OpId(ulong.Parse(Req(e, "origin"), CultureInfo.InvariantCulture), ulong.Parse(Req(e, "seq"), CultureInfo.InvariantCulture)),
                Account = Req(e, "account"), Name = Req(e, "name"),
                From = ushort.Parse(Req(e, "from"), CultureInfo.InvariantCulture), To = ushort.Parse(Req(e, "to"), CultureInfo.InvariantCulture),
                Role = Enum.Parse<TransferRole>(Req(e, "role")), Package = package,
                Mode = e.Attribute("mode") is { } mode ? Enum.Parse<TransferMode>(mode.Value) : TransferMode.Freeze,
            };
            t.SavedOut = (bool?)e.Attribute("savedout") ?? false;
            t.State = Enum.Parse<TransferState>(Req(e, "state"));
            t.Campaign = ulong.Parse(Req(e, "campaign"), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            t.Applied = bool.Parse(Req(e, "applied"));
            t.Settled = bool.Parse(Req(e, "settled"));
            t.Order = long.Parse(Req(e, "order"), CultureInfo.InvariantCulture);
            t.TargetPeer = ulong.Parse(Req(e, "peer"), CultureInfo.InvariantCulture);
            t.Reason = (string?)e.Attribute("reason");
            if (package.Length > 0) { t.Data = TransferPackage.Unpack(package); }
            list.Add(t);
        }
        return list;

        static string Req(XElement e, string name) => (string?)e.Attribute(name) ?? throw new MalformedFrameException($"transfer journal: no @{name}");
    }
}

/// <summary>Файл журнала: переписывается целиком через tmp с flush на диск и атомарной заменой (File.Move overwrite).</summary>
public sealed class TransferFileStore(string path, Action<string> log) : ITransferStore
{
    public string Path { get; } = path;

    public IReadOnlyList<TransferRecord> Load()
    {
        if (!File.Exists(Path)) { return []; }
        try
        {
            return TransferJournal.FromXml(XDocument.Load(Path).Root ?? throw new MalformedFrameException("empty file"));
        }
        catch (Exception e) when (e is MalformedFrameException or System.Xml.XmlException or FormatException or ArgumentException or OverflowException)
        {
            // Битый журнал не должен валить сервер; копия остаётся для разбора, работа — с пустого.
            string bad = Path + ".bad";
            File.Copy(Path, bad, overwrite: true);
            log($"transfer journal {Path} unreadable ({e.Message}): copied to {bad}, starting empty");
            Tm.Error("transfer", "journal.bad", ("path", Path), ("error", e.Message));
            return [];
        }
    }

    public void Save(IEnumerable<TransferRecord> records)
    {
        string tmp = Path + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            new XDocument(TransferJournal.ToXml(records)).Save(f);
            f.Flush(flushToDisk: true);
        }
        File.Move(tmp, Path, overwrite: true);
    }
}
