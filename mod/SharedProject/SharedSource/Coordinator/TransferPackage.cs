// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Пакет переноса персонажа (CLAUDE.md PE1, PE10; docs/протокол.md п.3–4 ★A): ванильный XML CharacterCampaignData,
// сжатый Deflate так же, как ваниль сжимает сообщения (gh:Barotrauma/BarotraumaShared/SharedSource/Networking/
// Primitives/Message/Message.cs:613 — DeflateStream, CompressionLevel.Fastest). Свой формат не вводится.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace CampaignShards.Coordinator;

public static class TransferPackage
{
    /// <summary>Предел распакованного XML: защита от «бомбы» в чужом кадре (ваниль тоже распаковывает кусками с пределом, Message.cs:691).</summary>
    public const int MaxXmlBytes = 16 * 1024 * 1024;

    /// <summary>XML без форматирования — ровно то, что ваниль пишет в CharacterData сейва, только без отступов.</summary>
    public static byte[] Utf8(XElement element) => Encoding.UTF8.GetBytes(element.ToString(SaveOptions.DisableFormatting));

    public static byte[] Pack(XElement characterCampaignData)
    {
        byte[] raw = Utf8(characterCampaignData);
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(raw);
        }
        return output.ToArray();
    }

    public static XElement Unpack(byte[] package)
    {
        using var input = new DeflateStream(new MemoryStream(package), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        int n;
        while ((n = input.Read(buffer)) > 0)
        {
            raw.Write(buffer, 0, n);
            if (raw.Length > MaxXmlBytes) { throw new MalformedFrameException($"transfer package exceeds {MaxXmlBytes} bytes"); }
        }
        try
        {
            return XElement.Parse(Encoding.UTF8.GetString(raw.GetBuffer(), 0, (int)raw.Length));
        }
        catch (System.Xml.XmlException e)
        {
            throw new MalformedFrameException("transfer package is not XML: " + e.Message);
        }
    }

    /// <summary>SHA-256 несжатого XML: цель сверяет, что распаковала ровно то, что сняла источник.</summary>
    public static byte[] Hash(XElement characterCampaignData) => SHA256.HashData(Utf8(characterCampaignData));

    /// <summary>Сравнение «без потерь»: одинаковые элементы, атрибуты и текст (порядок атрибутов не важен).</summary>
    public static bool SameXml(XElement a, XElement b) => XNode.DeepEquals(Normalize(a), Normalize(b));

    /// <summary>
    /// Первые различия двух XML путём «элемент[номер]/@атрибут» — для лога живой проверки.
    /// <paramref name="ignoreAttributes"/> — атрибуты, которые ваниль переназначает при каждом спавне (ID сущностей и т. п.);
    /// <paramref name="setAttributes"/> — списки через запятую, где порядок не важен (Tags предмета — множество).
    /// </summary>
    public static List<string> Diff(XElement a, XElement b, ISet<string>? ignoreAttributes = null, ISet<string>? setAttributes = null, int limit = 20)
    {
        var diffs = new List<string>();
        DiffRec(a, b, a.Name.LocalName, ignoreAttributes ?? new HashSet<string>(), setAttributes ?? new HashSet<string>(), diffs, limit);
        return diffs;
    }

    private static string? AsSet(string? v) =>
        v is null ? null : string.Join(",", v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

    private static void DiffRec(XElement a, XElement b, string path, ISet<string> ignore, ISet<string> sets, List<string> diffs, int limit)
    {
        if (diffs.Count >= limit) { return; }
        if (a.Name != b.Name) { diffs.Add($"{path}: <{a.Name}> != <{b.Name}>"); return; }
        foreach (var attr in a.Attributes().Concat(b.Attributes()).Select(x => x.Name).Distinct())
        {
            if (ignore.Contains(attr.LocalName)) { continue; }
            string? va = a.Attribute(attr)?.Value, vb = b.Attribute(attr)?.Value;
            if (sets.Contains(attr.LocalName)) { va = AsSet(va); vb = AsSet(vb); }
            if (va != vb) { diffs.Add($"{path}/@{attr}: '{va ?? "<none>"}' != '{vb ?? "<none>"}'"); }
            if (diffs.Count >= limit) { return; }
        }
        if (!a.HasElements && !b.HasElements && a.Value != b.Value) { diffs.Add($"{path}: text differs"); }
        var ea = a.Elements().ToList();
        var eb = b.Elements().ToList();
        if (ea.Count != eb.Count) { diffs.Add($"{path}: {ea.Count} child elements != {eb.Count}"); }
        for (int i = 0; i < Math.Min(ea.Count, eb.Count); i++)
        {
            DiffRec(ea[i], eb[i], $"{path}/{ea[i].Name.LocalName}[{i}]", ignore, sets, diffs, limit);
        }
    }

    private static XElement Normalize(XElement e) =>
        new(e.Name,
            e.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal),
            e.HasElements ? e.Elements().Select(Normalize) : (object)e.Value);
}
