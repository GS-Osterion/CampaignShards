// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Сверка локалей мода (J110): English.xml и Russian.xml — один набор ключей, ни одного пустого, одинаковые переменные [..];
// каждый ключ из кода есть в текстах и каждый ключ текстов нужен коду; в видимых текстах нет внутренних меток (J…, PE…)
// и слов разработчика (шард, хост, узел, сейв; shard, node, handshake), в английском нет кириллицы. Исходники и тексты
// читаются как текст: сборки игры тестам не нужны.
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;

public class TextsTests
{
    private const string Prefix = "campaignshards.";

    private static string ModDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "CampaignShards.slnx"))) { return d.FullName; }
        }
        throw new DirectoryNotFoundException("mod/CampaignShards.slnx not found above " + AppContext.BaseDirectory);
    }

    private static Dictionary<string, string> Texts(string language)
    {
        var doc = XDocument.Load(Path.Combine(ModDir(), "ContentPackageBuilder", "Texts", language + ".xml"));
        Assert.Equal(language, doc.Root!.Attribute("language")?.Value);
        var all = doc.Root.Elements().ToList();
        var map = all.ToDictionary(e => e.Name.LocalName, e => e.Value);
        Assert.Equal(all.Count, map.Count);   // ключ не повторяется
        return map;
    }

    private static readonly Regex Variable = new(@"\[[a-z]+\]");

    private static string[] Variables(string text) => Variable.Matches(text).Select(m => m.Value).Distinct().Order().ToArray();

    [Fact]
    public void SameKeys_NoEmpty_SameVariables()
    {
        var en = Texts("English");
        var ru = Texts("Russian");
        Assert.Empty(en.Keys.Except(ru.Keys));
        Assert.Empty(ru.Keys.Except(en.Keys));
        foreach (var (key, text) in en)
        {
            Assert.False(string.IsNullOrWhiteSpace(text), $"English {key} is empty");
            Assert.False(string.IsNullOrWhiteSpace(ru[key]), $"Russian {key} is empty");
            Assert.True(Variables(text).SequenceEqual(Variables(ru[key])), $"{key}: variables {string.Join(",", Variables(text))} != {string.Join(",", Variables(ru[key]))}");
            Assert.StartsWith(Prefix, key);
        }
    }

    [Fact]
    public void NoInternalLabelsOrDeveloperWords()
    {
        var label = new Regex(@"\b(J|PE|KO|SH|SV|EN|OP|PL|LI|ID|Q)\d+\b");
        var en = Texts("English");
        var ru = Texts("Russian");
        foreach (var (key, text) in en)
        {
            Assert.False(label.IsMatch(text), $"English {key}: internal label in \"{text}\"");
            Assert.False(Regex.IsMatch(text, @"\p{IsCyrillic}"), $"English {key}: Cyrillic in \"{text}\"");
            Assert.False(Regex.IsMatch(Variable.Replace(text, ""), @"\b(shard|shards|node|handshake)\b", RegexOptions.IgnoreCase), $"English {key}: developer word in \"{text}\"");
        }
        // В русском латиница — только имена, которые игрок видит так же в игре и Windows.
        var allowedLatin = new HashSet<string> { "Steam", "SteamID64", "IP", "ip", "Windows", "CampaignShards" };
        foreach (var (key, text) in ru)
        {
            Assert.False(label.IsMatch(text), $"Russian {key}: internal label in \"{text}\"");
            Assert.False(Regex.IsMatch(text, @"(шард|хост|узел|узла|сейв|рукопожат)", RegexOptions.IgnoreCase), $"Russian {key}: developer word in \"{text}\"");
            string bare = Variable.Replace(text, "");
            foreach (Match w in Regex.Matches(bare, @"[A-Za-z][A-Za-z0-9]*"))
            {
                Assert.True(allowedLatin.Contains(w.Value), $"Russian {key}: Latin word \"{w.Value}\" in \"{text}\"");
            }
        }
    }

    /// <summary>Ключи, которые код берёт у TextManager: Tx("x") с префиксом файла (const string T) и полные "campaignshards.…".</summary>
    private static HashSet<string> KeysInCode(out HashSet<string> dynamicPrefixes)
    {
        var keys = new HashSet<string>();
        dynamicPrefixes = [];
        var prefixConst = new Regex(@"const string T = ""(?<p>campaignshards\.[a-z.]*)""");
        var literal = new Regex(@"""(?<k>[a-z][a-z0-9.]*)""");
        var full = new Regex(@"(TextManager\.Get\w*\(\s*(?<t>T \+ )?|const string Terminal\w+ = )""(?<k>[a-z][a-z0-9.]*)""");
        var call = new Regex(@"\b(Tx|Heading)\(");
        foreach (string file in new[] { "ClientProject", "ServerProject", "SharedProject" }
                     .SelectMany(p => Directory.EnumerateFiles(Path.Combine(ModDir(), p), "*.cs", SearchOption.AllDirectories))
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            string src = File.ReadAllText(file);
            string? prefix = prefixConst.Match(src) is { Success: true } m ? m.Groups["p"].Value : null;
            foreach (string line in src.Split('\n'))
            {
                foreach (Match f in full.Matches(line))
                {
                    string k = f.Groups["k"].Value;
                    if (f.Groups["t"].Success && prefix is not null) { keys.Add(prefix + k); }
                    else if (k.StartsWith(Prefix, StringComparison.Ordinal)) { keys.Add(k); }   // иначе — ванильный ключ игры
                }
                if (prefix is null || call.Match(line) is not { Success: true } c) { continue; }
                foreach (Match l in literal.Matches(line[c.Index..]))
                {
                    string k = l.Groups["k"].Value;
                    if (k.EndsWith('.')) { dynamicPrefixes.Add(prefix + k); continue; }   // Tx("answer." + code) — проверяется по кодам
                    keys.Add(prefix + k);
                }
            }
        }
        return keys;
    }

    [Fact]
    public void EveryKeyInCodeExists_EveryTextIsUsed()
    {
        var texts = Texts("English");
        var inCode = KeysInCode(out var dynamicPrefixes);
        Assert.NotEmpty(inCode);
        // Ключи по коду с сервера: отказы перехода (MoveRefusal) и выбора персонажа (SeekRefusal).
        foreach (string code in MoveRefusal.All) { inCode.Add("campaignshards.window.answer." + code); }
        foreach (string code in new[] { SeekRefusal.Busy, SeekRefusal.Gone, SeekRefusal.Failed, SeekRefusal.Left, SeekRefusal.Lost })
        {
            Assert.True(SeekRefusal.Known(code));
            inCode.Add("campaignshards.arrival.error." + code);
        }
        Assert.Equal(["campaignshards.arrival.error.", "campaignshards.window.answer."], dynamicPrefixes.Order().ToArray());
        Assert.Empty(inCode.Where(k => !texts.ContainsKey(k)).Order());
        Assert.Empty(texts.Keys.Where(k => !inCode.Contains(k)).Order());
    }
}
