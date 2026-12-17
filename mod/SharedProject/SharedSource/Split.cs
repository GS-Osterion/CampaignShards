// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Разделение на станции и обратное слияние без игры (CLAUDE.md SH46–SH53, ИЗМЕНЕНИЯ J86): правило «кто остаётся, кто
// хостит», правка ВАНИЛЬНОГО сейва (EN189–EN191; своего формата нет, сейв открывается без мода — ID2), пакет сейва новому
// хосту и номер нового шарда. Игровая часть — ServerSource/SplitAgent.cs.
using System.Security.Cryptography;
using System.Xml.Linq;
using CampaignShards.Coordinator;

namespace CampaignShards;

/// <summary>
/// Игрок шарда в миг отплытия. Key — как у переноса (TransferAgent.Key: accountid или «addr:адрес»); Marked — отметка
/// «Остаться на станции» в окне мода; OnBoard — персонаж в подлодке игроков; IsOwner — хост сессии (OwnerConnection).
/// </summary>
public sealed record SplitMember(string Key, string Name, bool Marked, bool Alive, bool OnBoard, bool IsOwner, int PingMs, int JoinOrder);

/// <summary>Решение о разделении: кто где, какая подлодка остаётся, где остаётся прежний хост и кто хостит новый шард.</summary>
public sealed record SplitPlan(IReadOnlyList<SplitMember> Stayers, IReadOnlyList<SplitMember> Departing, string StaySub, string DepartedSub,
    bool HostStays, SplitMember? NewHost)
{
    /// <summary>Сторона без прежнего хоста — она уходит в новый шард (SH53).</summary>
    public IReadOnlyList<SplitMember> Other => HostStays ? Departing : Stayers;

    public override string ToString() =>
        $"stay [{string.Join(", ", Stayers.Select(m => m.Name))}] with {StaySub}, leave [{string.Join(", ", Departing.Select(m => m.Name))}] with {DepartedSub}, "
        + $"old host keeps the {(HostStays ? "station" : "sub")}, new shard host {NewHost?.Name ?? "-"}";
}

/// <summary>
/// Отметки «Остаться на станции» на сервере (CLAUDE.md SH64, SH47; ИЗМЕНЕНИЯ J115). Отметка — на ОДНО ближайшее отплытие: любая смена уровня (отплытие,
/// разделилось или нет, конец раунда, переход) и загрузка кампании её снимают. Поставить её можно только у станции и только
/// когда у кампании есть подлодка для оставшихся (SH48), иначе отказ; снять — всегда. Подлодок для оставшихся не стало
/// (продали) — отметки сняты. Ваниль сейва не касается: отметки живут только в памяти сервера.
/// </summary>
public sealed class SplitMarks
{
    private readonly HashSet<string> stay = [];

    /// <summary>Подлодка оставшихся, выбранная в окне мода; null — не выбрана.</summary>
    public string? StaySub { get; private set; }

    public bool Stays(string key) => stay.Contains(key);

    public bool Any => stay.Count > 0;

    /// <summary>Отметка игрока. false — отказ (stay без станции или без подлодки для оставшихся): отметки нет.</summary>
    public bool Mark(string key, bool stays, string sub, bool atStation, IReadOnlyCollection<string> candidates)
    {
        if (!stays)
        {
            stay.Remove(key);
            if (sub.Length > 0 && candidates.Contains(sub)) { StaySub = sub; }
            return true;
        }
        if (!atStation || candidates.Count == 0)
        {
            stay.Remove(key);
            return false;
        }
        stay.Add(key);
        if (sub.Length > 0 && candidates.Contains(sub)) { StaySub = sub; }
        return true;
    }

    /// <summary>Подлодки для оставшихся сейчас: нет ни одной — отметок нет; выбранной нет в списке — выбор сброшен.</summary>
    public void Prune(IReadOnlyCollection<string> candidates)
    {
        if (candidates.Count == 0) { stay.Clear(); }
        if (StaySub is not null && !candidates.Contains(StaySub)) { StaySub = null; }
    }

    /// <summary>Смена уровня или загрузка кампании: отметки и выбор подлодки сняты.</summary>
    public void Clear()
    {
        stay.Clear();
        StaySub = null;
    }
}

public static class SplitRule
{
    /// <summary>
    /// SH47: остаются те, у кого отметка, кто жив и вне подлодки в миг отплытия; без отметки — ваниль (уплывает со всеми).
    /// SH48: остаться можно только с подлодкой из списка кампании, не с уходящей. SH53: прежний хост — на своей стороне;
    /// нет хоста среди игроков (выделенный сервер, самотест) — он остаётся с подлодкой. Новый хост — лучший претендент другой
    /// стороны: метрик SH4 у сервера нет, правило пока простое — меньший пинг до сервера, при равенстве — кто раньше вошёл (J86).
    /// </summary>
    public static SplitPlan? Decide(IReadOnlyList<SplitMember> members, string? staySub, IReadOnlyCollection<string> owned, string mainSub, out string why)
    {
        var stayers = members.Where(m => m.Marked && m.Alive && !m.OnBoard).ToList();
        var departing = members.Where(m => !stayers.Contains(m)).ToList();
        if (stayers.Count == 0)
        {
            why = members.Any(m => m.Marked) ? "marked players are on board or dead — vanilla departure" : "nobody marked to stay";
            return null;
        }
        if (string.IsNullOrEmpty(staySub) || staySub == mainSub || !owned.Contains(staySub))
        {
            why = string.IsNullOrEmpty(staySub) ? "no sub chosen for those who stay" : $"sub '{staySub}' is not a campaign sub other than the departing {mainSub}";
            return null;
        }
        if (!departing.Any(m => m.Alive))
        {
            why = "nobody alive leaves with the sub — vanilla departure";
            return null;
        }
        bool hostStays = stayers.Any(m => m.IsOwner);
        var other = hostStays ? departing : stayers;
        var newHost = other.OrderBy(m => m.Alive ? 0 : 1).ThenBy(m => m.PingMs).ThenBy(m => m.JoinOrder).FirstOrDefault();
        why = "split";
        return new SplitPlan(stayers, departing, staySub, mainSub, hostStays, newHost);
    }

    /// <summary>Номер нового шарда: больше всех известных (свой, Heartbeat-ы, квоты журнала; Q23 — общего реестра нет).</summary>
    public static ushort NextShard(ushort own, IEnumerable<ushort> known)
    {
        int max = own;
        foreach (ushort k in known)
        {
            if (k != LedgerState.Pool && k != LedgerState.LoopKey && k > max) { max = k; }
        }
        return checked((ushort)(max + 1));
    }
}

/// <summary>Правка распакованного ванильного сейва (gamesession.xml и файлы .sub рядом; EN189) и файла данных персонажей (EN191).</summary>
public static class SplitSave
{
    public const string GameSessionFile = "gamesession.xml";

    public static string MainSub(XDocument gs) => (string?)gs.Root?.Attribute("submarine") ?? "";

    public static List<string> OwnedSubs(XDocument gs) =>
        gs.Root?.Element("ownedsubmarines")?.Elements("sub").Select(e => (string?)e.Attribute("name") ?? "").Where(n => n.Length > 0).ToList() ?? [];

    /// <summary>
    /// Сейв оставшихся: основная подлодка — их, раунд — на той же станции (без currentlocationconnection LoadInitialLevel
    /// берёт уровень текущей локации, EN189), ушедшей подлодки в списке нет (SH48).
    /// </summary>
    public static void ForStayers(XDocument gs, string staySub, string departedSub)
    {
        var root = gs.Root!;
        root.SetAttributeValue("submarine", staySub);
        root.SetAttributeValue("nextleveltype", "Outpost");
        foreach (var map in Maps(gs))
        {
            map.Attribute("currentlocationconnection")?.Remove();
            map.SetAttributeValue("selectedlocation", -1);
        }
        RemoveSub(gs, departedSub);
        AddSub(gs, staySub);
    }

    /// <summary>Сейв уплывших: всё как у ванили после отплытия, только подлодки оставшихся в их списке нет.</summary>
    public static void ForDeparting(XDocument gs, string staySub) => RemoveSub(gs, staySub);

    /// <summary>Обратное слияние (SH50): подлодка закрывшегося шарда снова в общем списке. false — уже была.</summary>
    public static bool ReturnSub(XDocument gs, string sub) => AddSub(gs, sub);

    /// <summary>
    /// Сейв нового шарда: зеркало журнала (EconomyAgent) — с раунда 0 без дохода: раунд разделения и его доход — у прежнего
    /// шарда, он их уже опубликовал (KO23); новый номер шарда — в журнале с нуля.
    /// </summary>
    public static void AsNewShard(XDocument gs)
    {
        foreach (var el in gs.Descendants(Ledger.XmlName))
        {
            el.SetAttributeValue("round", 0);
            el.SetAttributeValue("income", 0);
        }
    }

    /// <summary>Оставить в данных персонажей только тех, для кого keep(accountid, address) — персонаж живёт в одном шарде (PE).</summary>
    public static int KeepCharacters(XDocument chars, Func<string, string, bool> keep)
    {
        var drop = chars.Root?.Elements("CharacterCampaignData")
            .Where(e => !keep((string?)e.Attribute("accountid") ?? "", (string?)e.Attribute("address") ?? "")).ToList() ?? [];
        foreach (var e in drop) { e.Remove(); }
        return drop.Count;
    }

    /// <summary>Ключ игрока (как TransferAgent.Key) совпадает с записью данных персонажа (ванильный MatchesClient: аккаунт или адрес).</summary>
    public static bool Matches(string key, string accountId, string address) =>
        key.Length > 0 && ((accountId.Length > 0 && key == accountId) || (address.Length > 0 && key == "addr:" + address));

    /// <summary>
    /// Каталог распакованного сейва -> каталог одной стороны: копия, правка gamesession.xml, файл .sub ушедшей подлодки
    /// убран (иначе он лежит мёртвым грузом: ванильный сейв его не перечисляет); боты — по SplitBots. Возвращает число ботов стороны.
    /// </summary>
    public static int PrepareSide(string extractedDir, string outDir, bool stayers, string staySub, string departedSub, bool newShard,
        IReadOnlyCollection<int> stayGivers)
    {
        if (Directory.Exists(outDir)) { Directory.Delete(outDir, recursive: true); }
        Directory.CreateDirectory(outDir);
        foreach (string f in Directory.GetFiles(extractedDir, "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(outDir, Path.GetRelativePath(extractedDir, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
        }
        string gsPath = Path.Combine(outDir, GameSessionFile);
        var gs = XDocument.Load(gsPath);
        if (stayers) { ForStayers(gs, staySub, departedSub); }
        else { ForDeparting(gs, staySub); }
        if (newShard) { AsNewShard(gs); }
        int bots = SplitBots(gs, stayers, stayGivers);
        SplitDwellers(gs, stayers); // SH61
        gs.Save(gsPath);
        string gone = Path.Combine(outDir, (stayers ? departedSub : staySub) + ".sub");
        if (File.Exists(gone)) { File.Delete(gone); }
        return bots;
    }

    /// <summary>
    /// Обратное слияние (SH50): в свой распакованный сейв — подлодки закрывшегося шарда, которых у себя нет (файл .sub и
    /// строка в ownedsubmarines). Основная своя не меняется. Возвращает добавленные имена.
    /// </summary>
    public static List<string> AbsorbSubs(XDocument mine, string mineDir, XDocument other, string otherDir)
    {
        var have = OwnedSubs(mine).Append(MainSub(mine)).ToHashSet();
        var added = new List<string>();
        foreach (string sub in OwnedSubs(other).Append(MainSub(other)).Distinct())
        {
            if (sub.Length == 0 || have.Contains(sub)) { continue; }
            string from = Path.Combine(otherDir, sub + ".sub");
            if (!File.Exists(from)) { continue; }
            File.Copy(from, Path.Combine(mineDir, sub + ".sub"), overwrite: true);
            AddSub(mine, sub);
            have.Add(sub);
            added.Add(sub);
        }
        return added;
    }

    /// <summary>
    /// Данные персонажей закрывшегося шарда — тем, кого в своих данных нет (ванильное совпадение: аккаунт или адрес).
    /// Кто уже здесь (перенесён или пришёл сам) — остаётся своим. Возвращает число добавленных.
    /// </summary>
    public static int AbsorbCharacters(XDocument mine, XDocument other)
    {
        var root = mine.Root ?? throw new InvalidDataException("character data without root");
        var present = root.Elements("CharacterCampaignData")
            .Select(e => ((string?)e.Attribute("accountid") ?? "", (string?)e.Attribute("address") ?? "")).ToList();
        int added = 0;
        foreach (var e in other.Root?.Elements("CharacterCampaignData").ToList() ?? [])
        {
            string acc = (string?)e.Attribute("accountid") ?? "", addr = (string?)e.Attribute("address") ?? "";
            if (present.Any(p => (acc.Length > 0 && p.Item1 == acc) || (addr.Length > 0 && p.Item2 == addr))) { continue; }
            root.Add(new XElement(e));
            present.Add((acc, addr));
            added++;
        }
        return added;
    }

    /// <summary>Боты кампании в сейве: &lt;bots&gt;&lt;Character …/&gt; внутри элемента режима (CrewManager.SaveMultiplayer, EN195).</summary>
    public static List<XElement> Bots(XDocument gs) => gs.Root!.Elements().Elements("bots").Elements("Character").ToList();

    /// <summary>
    /// SH54 (J85, J86): владельца у бота в ванили нет — бот идёт с отделяющимися, если его главный приказ (первый сохранённый:
    /// ваниль сортирует по приоритету) отдал один из них (ordergiver = CharacterInfo.GetIdentifier отдавшего, EN195).
    /// </summary>
    public static bool BotFollows(XElement bot, IReadOnlyCollection<int> stayGivers)
    {
        string? giver = bot.Element("orders")?.Elements("order").Select(o => (string?)o.Attribute("ordergiver")).FirstOrDefault(g => g is not null);
        return giver is not null && int.TryParse(giver, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id)
            && stayGivers.Contains(id);
    }

    /// <summary>
    /// Боты одной стороны (SH54): бот живёт в одном шарде. У оставшихся — те, кто идёт с ними (BotFollows), приказы сброшены
    /// (пустой &lt;orders/&gt;: ванильный LoadOrders даёт ноль приказов); у уплывших — прочие, как в ванили. Возвращает число ботов стороны.
    /// </summary>
    public static int SplitBots(XDocument gs, bool stayers, IReadOnlyCollection<int> stayGivers)
    {
        int kept = 0;
        foreach (var bot in Bots(gs))
        {
            bool follows = BotFollows(bot, stayGivers);
            if (follows != stayers) { bot.Remove(); continue; }
            if (follows) { bot.Element("orders")?.RemoveNodes(); }
            kept++;
        }
        return kept;
    }

    /// <summary>
    /// Жители аванпоста игроков DLC H&amp;H одной стороны (SH61, J90): житель живёт в одном шарде — у того, кто стоит в его
    /// локации. Разделение — на станции (EN187: карта сейва стоит на ней, map@currentlocation), там остаются оставшиеся;
    /// у уплывших жители этой станции стёрты: &lt;OutpostDwellerInfo&gt; из &lt;OutpostDwellerManager&gt; данных локации
    /// (EN71), NPCSpawnStatus = UseSavedNPCs — ваниль не сгенерирует новых, аванпост у них пуст (EN196). Аванпосты игроков в
    /// других локациях не трогаются. Возвращает число стёртых.
    /// </summary>
    public static int SplitDwellers(XDocument gs, bool stayers)
    {
        if (stayers) { return 0; }
        int erased = 0;
        foreach (var map in Maps(gs))
        {
            int here = (int?)map.Attribute("currentlocation") ?? -1;
            var data = map.Elements("location").FirstOrDefault(l => (int?)l.Attribute("i") == here)?.Element("PersistentOutpostData");
            // Имена — как пишет ваниль (SerializeProperties: имя свойства), читает она без учёта регистра.
            bool owned = data?.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("IsPlayerOwned", StringComparison.OrdinalIgnoreCase)) is { } a
                         && bool.TryParse(a.Value, out bool b) && b;
            if (!owned || data!.Element("OutpostDwellerManager") is not { } manager) { continue; }
            var dwellers = manager.Elements().Where(e => e.Name.LocalName.Equals("OutpostDwellerInfo", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var d in dwellers) { d.Remove(); }
            manager.Attributes().Where(x => x.Name.LocalName.Equals("NPCSpawnStatus", StringComparison.OrdinalIgnoreCase)).Remove();
            manager.SetAttributeValue("NPCSpawnStatus", "UseSavedNPCs");
            erased += dwellers.Count;
        }
        return erased;
    }

    /// <summary>
    /// Обратное слияние (SH50, SH54): боты закрывшегося шарда — к себе, кого здесь нет (по name и originalname), приказы
    /// сброшены. Нет &lt;bots&gt; у себя — берётся элемент режима сейва. Возвращает число добавленных.
    /// </summary>
    public static int AbsorbBots(XDocument mine, XDocument other)
    {
        var have = Bots(mine).Select(BotKey).ToHashSet();
        var target = mine.Root!.Elements().Elements("bots").FirstOrDefault();
        int added = 0;
        foreach (var bot in Bots(other))
        {
            if (!have.Add(BotKey(bot))) { continue; }
            if (target is null)
            {
                var mode = mine.Root!.Elements().FirstOrDefault(e => e.Element("map") is not null)
                    ?? throw new InvalidDataException("save without a campaign element for bots");
                target = new XElement("bots", new XAttribute("hasbots", true));
                mode.Add(target);
            }
            var copy = new XElement(bot);
            copy.Element("orders")?.RemoveNodes();
            target.Add(copy);
            added++;
        }
        return added;
    }

    private static (string, string) BotKey(XElement bot) => ((string?)bot.Attribute("name") ?? "", (string?)bot.Attribute("originalname") ?? "");

    private static IEnumerable<XElement> Maps(XDocument gs) => gs.Root!.Elements().SelectMany(e => e.Elements("map")).ToList();

    private static void RemoveSub(XDocument gs, string sub) =>
        gs.Root?.Element("ownedsubmarines")?.Elements("sub").Where(e => (string?)e.Attribute("name") == sub).Remove();

    private static bool AddSub(XDocument gs, string sub)
    {
        var root = gs.Root!;
        var owned = root.Element("ownedsubmarines");
        if (owned is null) { owned = new XElement("ownedsubmarines"); root.Add(owned); }
        if (owned.Elements("sub").Any(e => (string?)e.Attribute("name") == sub)) { return false; }
        owned.Add(new XElement("sub", new XAttribute("name", sub)));
        return true;
    }
}

/// <summary>
/// Сейв новому хосту (SH49, KO14): ванильный .save и файл данных персонажей одним пакетом с SHA-256; по сети — кусками.
/// Shard — номер нового шарда; SaveName — имя файла сейва без расширения у нового хоста.
/// </summary>
/// <summary>Вид тела ShardMerge (SH50, J86).</summary>
public enum MergeKind : byte
{
    /// <summary>Прибывший -> стоящий у станции: «я у станции Location, сливайся в меня».</summary>
    Offer = 1,

    /// <summary>Закрывающийся -> прибывшему: кусок пакета своего сейва (SplitPackage.Encode).</summary>
    Chunk = 2,
}

/// <summary>
/// Тело ShardMerge: Location — номер локации в Map.Locations. Offer: Id — секунд, что отправитель стоит у станции (кто пришёл
/// позже, тот и принимает). Chunk: Id — номер пакета, Index и Count — кусок и их число.
/// </summary>
public sealed record MergeBody(MergeKind Kind, int Location, uint Id = 0, ushort Index = 0, ushort Count = 0, byte[]? Bytes = null)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8((byte)Kind);
        w.U32(unchecked((uint)Location));
        w.U32(Id);
        if (Kind == MergeKind.Chunk)
        {
            w.U16(Index);
            w.U16(Count);
            w.Bytes(Bytes ?? []);
        }
        return w.ToArray();
    }

    public static MergeBody Decode(byte[] data)
    {
        var r = new WireReader(data);
        var kind = (MergeKind)r.U8();
        int location = unchecked((int)r.U32());
        uint id = r.U32();
        MergeBody body = kind switch
        {
            MergeKind.Offer => new MergeBody(kind, location, id),
            MergeKind.Chunk => new MergeBody(kind, location, id, r.U16(), r.U16(), r.Bytes()),
            _ => throw new MalformedFrameException($"unknown merge kind {(byte)kind}"),
        };
        r.ExpectEnd();
        return body;
    }
}

public sealed record SplitPackage(ushort Shard, string SaveName, byte[] Save, byte[] CharacterData)
{
    public const int ChunkSize = 256 * 1024;
    private const byte Version = 1;

    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U8(Version);
        w.U16(Shard);
        w.Str(SaveName);
        w.Bytes(Save);
        w.Bytes(CharacterData);
        byte[] body = w.ToArray();
        return [.. SHA256.HashData(body), .. body];
    }

    public static SplitPackage Decode(byte[] data)
    {
        if (data.Length < 32) { throw new MalformedFrameException("split package: too short"); }
        byte[] body = data[32..];
        if (!SHA256.HashData(body).AsSpan().SequenceEqual(data.AsSpan(0, 32))) { throw new MalformedFrameException("split package: hash mismatch"); }
        var r = new WireReader(body);
        if (r.U8() != Version) { throw new MalformedFrameException("split package: unknown version"); }
        var p = new SplitPackage(r.U16(), r.Str(), r.Bytes(), r.Bytes());
        r.ExpectEnd();
        if (p.SaveName.Length == 0 || p.SaveName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.SaveName.Contains(".."))
        {
            throw new MalformedFrameException("split package: bad save name");
        }
        return p;
    }

    public static List<byte[]> Chunks(byte[] data, int size = ChunkSize)
    {
        var list = new List<byte[]>();
        for (int i = 0; i < data.Length; i += size) { list.Add(data[i..Math.Min(data.Length, i + size)]); }
        if (list.Count == 0) { list.Add([]); }
        return list;
    }

    /// <summary>Имя сейва у нового хоста: «<сейв> NNNN» — как имя сервера шарда (SH44).</summary>
    public static string NameFor(string saveName, ushort shard) => $"{saveName} {shard:D4}";
}

/// <summary>Сборка пакета из кусков: по номеру передачи; полный — проверка хеша (Decode).</summary>
public sealed class SplitAssembler
{
    private readonly Dictionary<uint, byte[]?[]> parts = new();

    public SplitPackage? Add(uint id, ushort index, ushort count, byte[] bytes)
    {
        if (count == 0 || index >= count) { throw new MalformedFrameException($"split chunk {index}/{count}"); }
        if (!parts.TryGetValue(id, out var arr) || arr.Length != count) { arr = parts[id] = new byte[]?[count]; }
        arr[index] = bytes;
        if (arr.Any(a => a is null)) { return null; }
        parts.Remove(id);
        return SplitPackage.Decode(arr.SelectMany(a => a!).ToArray());
    }

    public int Pending => parts.Count;
}
