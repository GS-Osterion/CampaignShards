// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Разделение на станции без игры (CLAUDE.md SH46–SH53, ИЗМЕНЕНИЯ J86): правило, правка ванильного сейва, пакет новому хосту.
using System.Xml.Linq;
using CampaignShards;
using CampaignShards.Coordinator;
using Xunit;

public sealed class SplitTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "cs_split_" + Guid.NewGuid().ToString("N"));

    public SplitTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private static SplitMember M(string name, bool marked = false, bool onBoard = true, bool owner = false, int ping = 50, int order = 0, bool alive = true) =>
        new(name, name, marked, alive, onBoard, owner, ping, order);

    private static readonly string[] Owned = ["Humpback", "Orca"];

    [Fact]
    public void Decide_MarkedOutsideStay_UnmarkedOutsideAndMarkedOnBoardLeave()
    {
        var plan = SplitRule.Decide([M("host", owner: true), M("a", marked: true, onBoard: false), M("b", onBoard: false), M("c", marked: true)],
            "Orca", Owned, "Humpback", out string why);

        Assert.NotNull(plan);
        Assert.Equal("split", why);
        Assert.Equal(["a"], plan!.Stayers.Select(m => m.Name));
        Assert.Equal(["host", "b", "c"], plan.Departing.Select(m => m.Name));   // без отметки — ваниль; на борту — уплывает (SH47)
        Assert.False(plan.HostStays);
        Assert.Equal("a", plan.NewHost?.Name);
        Assert.Equal("Orca", plan.StaySub);
        Assert.Equal("Humpback", plan.DepartedSub);
    }

    [Fact]
    public void Decide_HostStays_NewHostIsBestOfDeparting()
    {
        var plan = SplitRule.Decide([M("host", marked: true, onBoard: false, owner: true), M("slow", ping: 120, order: 1), M("fast", ping: 30, order: 2),
            M("fast2", ping: 30, order: 3)], "Orca", Owned, "Humpback", out _);

        Assert.True(plan!.HostStays);   // прежний хост — на своей стороне (SH53)
        Assert.Equal("fast", plan.NewHost?.Name);   // меньший пинг, при равенстве — кто раньше вошёл
        Assert.Equal(plan.Departing, plan.Other);
    }

    [Fact]
    public void Decide_DeadPlayerNeverHostsWhileAliveOneExists()
    {
        var plan = SplitRule.Decide([M("host", owner: true), M("dead", marked: true, onBoard: false, ping: 1, alive: false),
            M("x", marked: true, onBoard: false, ping: 90)], "Orca", Owned, "Humpback", out _);

        Assert.Equal(["x"], plan!.Stayers.Select(m => m.Name));   // мёртвый не остаётся
        Assert.Equal("x", plan.NewHost?.Name);
    }

    [Theory]
    [InlineData(null, "no sub chosen")]
    [InlineData("Humpback", "not a campaign sub")]
    [InlineData("Typhon", "not a campaign sub")]
    public void Decide_NoValidStaySub_NoSplit(string? sub, string reason)
    {
        Assert.Null(SplitRule.Decide([M("host", owner: true), M("a", marked: true, onBoard: false)], sub, Owned, "Humpback", out string why));
        Assert.Contains(reason, why);
    }

    [Fact]
    public void Decide_NobodyMarkedOrEveryoneStays_NoSplit()
    {
        Assert.Null(SplitRule.Decide([M("host", owner: true, onBoard: false), M("a", onBoard: false)], "Orca", Owned, "Humpback", out string why));
        Assert.Contains("nobody marked", why);
        Assert.Null(SplitRule.Decide([M("host", marked: true, onBoard: false, owner: true), M("a", marked: true, onBoard: false)], "Orca", Owned, "Humpback", out why));
        Assert.Contains("nobody alive leaves", why);
        Assert.Null(SplitRule.Decide([M("host", owner: true), M("a", marked: true)], "Orca", Owned, "Humpback", out why));
        Assert.Contains("on board", why);
    }

    [Fact]
    public void NextShard_AboveAllKnown_IgnoresPoolAndLoopKey()
    {
        Assert.Equal((ushort)2, SplitRule.NextShard(1, []));
        Assert.Equal((ushort)6, SplitRule.NextShard(1, [3, 5, LedgerState.Pool, LedgerState.LoopKey]));
    }

    /// <summary>Как ванильный сейв отплытия: основная Humpback, раунд в связи (currentlocationconnection), журнал мода раунда 4.</summary>
    private static XDocument TransitionSave() => new(new XElement("Gamesession",
        new XAttribute("submarine", "Humpback"), new XAttribute("nextleveltype", "LocationConnection"),
        new XElement("ownedsubmarines", new XElement("sub", new XAttribute("name", "Humpback")), new XElement("sub", new XAttribute("name", "Orca"))),
        new XElement("MultiPlayerCampaign",
            new XElement("map", new XAttribute("currentlocation", 3), new XAttribute("currentlocationconnection", 7), new XAttribute("selectedlocation", 4)),
            new XElement(Ledger.XmlName, new XAttribute("round", 4), new XAttribute("income", 250)))));

    [Fact]
    public void ForStayers_TheirSubMain_RoundAtTheSameStation_DepartedSubGone()
    {
        var gs = TransitionSave();
        SplitSave.ForStayers(gs, "Orca", "Humpback");

        Assert.Equal("Orca", SplitSave.MainSub(gs));
        Assert.Equal(["Orca"], SplitSave.OwnedSubs(gs));
        Assert.Equal("Outpost", gs.Root!.Attribute("nextleveltype")?.Value);
        var map = gs.Root.Element("MultiPlayerCampaign")!.Element("map")!;
        Assert.Null(map.Attribute("currentlocationconnection"));   // EN189: LoadInitialLevel берёт уровень станции
        Assert.Equal("3", map.Attribute("currentlocation")?.Value);
        Assert.Equal("-1", map.Attribute("selectedlocation")?.Value);
    }

    [Fact]
    public void ForDeparting_OnlyStaySubRemoved()
    {
        var gs = TransitionSave();
        SplitSave.ForDeparting(gs, "Orca");

        Assert.Equal("Humpback", SplitSave.MainSub(gs));
        Assert.Equal(["Humpback"], SplitSave.OwnedSubs(gs));
        Assert.Equal("7", gs.Root!.Element("MultiPlayerCampaign")!.Element("map")!.Attribute("currentlocationconnection")?.Value);
    }

    [Fact]
    public void ReturnSub_AddsOnce()
    {
        var gs = TransitionSave();
        SplitSave.ForDeparting(gs, "Orca");
        Assert.True(SplitSave.ReturnSub(gs, "Orca"));
        Assert.False(SplitSave.ReturnSub(gs, "Orca"));
        Assert.Equal(["Humpback", "Orca"], SplitSave.OwnedSubs(gs));
    }

    [Fact]
    public void PrepareSide_NewShard_JournalFromRoundZero_SubFileOfOtherSideRemoved()
    {
        string src = Path.Combine(dir, "src");
        Directory.CreateDirectory(src);
        TransitionSave().Save(Path.Combine(src, SplitSave.GameSessionFile));
        File.WriteAllText(Path.Combine(src, "Humpback.sub"), "h");
        File.WriteAllText(Path.Combine(src, "Orca.sub"), "o");

        string stay = Path.Combine(dir, "stay"), leave = Path.Combine(dir, "leave");
        SplitSave.PrepareSide(src, stay, stayers: true, "Orca", "Humpback", newShard: true, []);
        SplitSave.PrepareSide(src, leave, stayers: false, "Orca", "Humpback", newShard: false, []);

        Assert.Equal(["Orca.sub", SplitSave.GameSessionFile], Directory.GetFiles(stay).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["Humpback.sub", SplitSave.GameSessionFile], Directory.GetFiles(leave).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var journalNew = XDocument.Load(Path.Combine(stay, SplitSave.GameSessionFile)).Descendants(Ledger.XmlName).Single();
        Assert.Equal("0", journalNew.Attribute("round")?.Value);
        Assert.Equal("0", journalNew.Attribute("income")?.Value);
        var journalOld = XDocument.Load(Path.Combine(leave, SplitSave.GameSessionFile)).Descendants(Ledger.XmlName).Single();
        Assert.Equal("4", journalOld.Attribute("round")?.Value);   // прежний шард — со своим раундом
    }

    [Fact]
    public void KeepCharacters_EachCharacterInOneShard()
    {
        XDocument Chars() => new(new XElement("CharacterData",
            new XElement("CharacterCampaignData", new XAttribute("name", "A"), new XAttribute("accountid", "STEAM_1:0:1"), new XAttribute("address", "")),
            new XElement("CharacterCampaignData", new XAttribute("name", "B"), new XAttribute("accountid", ""), new XAttribute("address", "10.0.0.2")),
            new XElement("CharacterCampaignData", new XAttribute("name", "C"), new XAttribute("accountid", "STEAM_1:0:3"), new XAttribute("address", ""))));
        string[] stayKeys = ["STEAM_1:0:1", "addr:10.0.0.2"];
        bool Stays(string acc, string addr) => stayKeys.Any(k => SplitSave.Matches(k, acc, addr));

        var stay = Chars();
        var leave = Chars();
        Assert.Equal(1, SplitSave.KeepCharacters(stay, Stays));
        Assert.Equal(2, SplitSave.KeepCharacters(leave, (a, b) => !Stays(a, b)));
        Assert.Equal(["A", "B"], stay.Root!.Elements().Select(e => e.Attribute("name")!.Value));
        Assert.Equal(["C"], leave.Root!.Elements().Select(e => e.Attribute("name")!.Value));
        Assert.False(SplitSave.Matches("", "", ""));
    }

    [Fact]
    public void Package_ChunkedRoundTrip_AndTamperRejected()
    {
        var rnd = new Random(7);
        byte[] save = new byte[600_000];
        rnd.NextBytes(save);
        var p = new SplitPackage(2, SplitPackage.NameFor("Cold", 2), save, "<CharacterData/>"u8.ToArray());
        byte[] data = p.Encode();
        var chunks = SplitPackage.Chunks(data);
        Assert.Equal(3, chunks.Count);

        var asm = new SplitAssembler();
        Assert.Null(asm.Add(9, 2, 3, chunks[2]));
        Assert.Null(asm.Add(9, 0, 3, chunks[0]));
        var got = asm.Add(9, 1, 3, chunks[1]);
        Assert.NotNull(got);
        Assert.Equal("Cold 0002", got!.SaveName);
        Assert.Equal((ushort)2, got.Shard);
        Assert.Equal(save, got.Save);
        Assert.Equal(0, asm.Pending);

        data[100] ^= 1;
        Assert.Throws<MalformedFrameException>(() => SplitPackage.Decode(data));
        Assert.Throws<MalformedFrameException>(() => SplitPackage.Decode(new SplitPackage(2, "..\\evil", [], []).Encode()));
    }

    // ---------------- Обратное слияние (SH50) ----------------

    [Fact]
    public void MergeBody_RoundTrip_UnknownKindAndTailRejected()
    {
        var offer = MergeBody.Decode(new MergeBody(MergeKind.Offer, 12, 340).Encode());
        Assert.Equal((MergeKind.Offer, 12, 340u), (offer.Kind, offer.Location, offer.Id));
        var chunk = MergeBody.Decode(new MergeBody(MergeKind.Chunk, -1, 77, 1, 3, [1, 2, 3]).Encode());
        Assert.Equal((MergeKind.Chunk, -1, 77u, (ushort)1, (ushort)3), (chunk.Kind, chunk.Location, chunk.Id, chunk.Index, chunk.Count));
        Assert.Equal([1, 2, 3], chunk.Bytes);

        byte[] bad = new MergeBody(MergeKind.Offer, 1, 1).Encode();
        bad[0] = 9;
        Assert.Throws<MalformedFrameException>(() => MergeBody.Decode(bad));
        Assert.Throws<MalformedFrameException>(() => MergeBody.Decode([.. new MergeBody(MergeKind.Offer, 1, 1).Encode(), 0]));
    }

    [Fact]
    public void AbsorbSubs_SubOfClosedShardBackInTheList_OwnMainUnchanged()
    {
        // Разделение: прибывшие ушли на Humpback (Orca у них убрана), оставшиеся — на Orca (Humpback у них убрана).
        var arrived = TransitionSave();
        SplitSave.ForDeparting(arrived, "Orca");
        var closed = TransitionSave();
        SplitSave.ForStayers(closed, "Orca", "Humpback");
        string mineDir = Path.Combine(dir, "mine"), otherDir = Path.Combine(dir, "other");
        Directory.CreateDirectory(mineDir);
        Directory.CreateDirectory(otherDir);
        File.WriteAllText(Path.Combine(otherDir, "Orca.sub"), "orca");

        var added = SplitSave.AbsorbSubs(arrived, mineDir, closed, otherDir);

        Assert.Equal(["Orca"], added);
        Assert.Equal("Humpback", SplitSave.MainSub(arrived));
        Assert.Equal(["Humpback", "Orca"], SplitSave.OwnedSubs(arrived).Order());
        Assert.Equal("orca", File.ReadAllText(Path.Combine(mineDir, "Orca.sub")));
        Assert.Empty(SplitSave.AbsorbSubs(arrived, mineDir, closed, otherDir));
    }

    [Fact]
    public void AbsorbCharacters_OnlyThoseNotHere()
    {
        static XElement C(string name, string acc, string addr) =>
            new("CharacterCampaignData", new XAttribute("name", name), new XAttribute("accountid", acc), new XAttribute("address", addr));
        var mine = new XDocument(new XElement("CharacterData", C("A", "STEAM_1:0:1", "")));
        var other = new XDocument(new XElement("CharacterData", C("A-old", "STEAM_1:0:1", ""), C("B", "", "10.0.0.2"), C("C", "STEAM_1:0:3", "")));

        Assert.Equal(2, SplitSave.AbsorbCharacters(mine, other));
        Assert.Equal(["A", "B", "C"], mine.Root!.Elements().Select(e => e.Attribute("name")!.Value));
        Assert.Equal(0, SplitSave.AbsorbCharacters(mine, other));
    }
    // SH54 (J86): ботов в ванили никто не «владеет» — бот идёт с оставшимися, если его главный приказ отдал один из них.
    private static XElement Bot(string name, params int[] givers) => new("Character", new XAttribute("name", name), new XAttribute("originalname", name),
        new XElement("orders", givers.Select(g => new XElement("order", new XAttribute("id", "follow"), new XAttribute("ordergiver", g)))));

    private static XDocument SaveWithBots(params XElement[] bots)
    {
        var gs = TransitionSave();
        gs.Root!.Element("MultiPlayerCampaign")!.Add(new XElement("bots", new XAttribute("hasbots", true), bots));
        return gs;
    }

    [Fact]
    public void SplitBots_BotWithStayersOrderStays_OrdersReset_OthersDepartAsVanilla()
    {
        int[] givers = [111];
        XElement[] bots = [Bot("Follower", 111, 222), Bot("Leaver", 222, 111), Bot("Idle"), Bot("Stranger", 999)];
        var stay = SaveWithBots([.. bots.Select(b => new XElement(b))]);
        var leave = SaveWithBots([.. bots.Select(b => new XElement(b))]);

        Assert.Equal(1, SplitSave.SplitBots(stay, stayers: true, givers));
        Assert.Equal(3, SplitSave.SplitBots(leave, stayers: false, givers));

        var stayBot = Assert.Single(SplitSave.Bots(stay));
        Assert.Equal("Follower", stayBot.Attribute("name")?.Value);
        Assert.Empty(stayBot.Element("orders")!.Elements());   // тот же персонаж, приказы сброшены (J85)
        Assert.Equal(["Leaver", "Idle", "Stranger"], SplitSave.Bots(leave).Select(b => b.Attribute("name")?.Value));
        Assert.Equal(2, SplitSave.Bots(leave)[0].Element("orders")!.Elements().Count());   // у уплывших приказы как были
    }

    [Fact]
    public void SplitBots_NoGivers_AllBotsDepart()
    {
        var stay = SaveWithBots(Bot("A", 1), Bot("B"));
        Assert.Equal(0, SplitSave.SplitBots(stay, stayers: true, []));
        Assert.Equal("true", stay.Descendants("bots").Single().Attribute("hasbots")?.Value);   // ваниль не наберёт новых (GameServer, EN195)
    }

    /// <summary>Сейв отплытия со станции 3 (аванпост игроков, двое жителей) и аванпостом игроков на станции 5 (один житель).</summary>
    private static XDocument SaveWithDwellers()
    {
        static XElement Outpost(int i, bool owned, params string[] dwellers) => new("location", new XAttribute("i", i), new XAttribute("type", "outpost"),
            new XElement("PersistentOutpostData", new XAttribute("IsPlayerOwned", owned ? "True" : "False"),
                new XElement("OutpostDwellerManager", new XAttribute("NPCSpawnStatus", "UseSavedNPCs"),
                    dwellers.Select(d => new XElement("OutpostDwellerInfo", new XElement("Character", new XAttribute("name", d)))))));
        var gs = TransitionSave();
        gs.Descendants("map").Single().Add(Outpost(3, true, "Ada", "Bo"), Outpost(4, false), Outpost(5, true, "Cy"));
        return gs;
    }

    private static string[] Dwellers(XDocument gs, int location) =>
        [.. gs.Descendants("location").Single(l => (int?)l.Attribute("i") == location).Descendants("OutpostDwellerInfo").Select(d => d.Element("Character")!.Attribute("name")!.Value)];

    [Fact]
    public void SplitDwellers_StationDwellersOnlyWithStayers_OtherOutpostsUntouched()
    {
        var stay = SaveWithDwellers();
        var leave = SaveWithDwellers();

        Assert.Equal(0, SplitSave.SplitDwellers(stay, stayers: true));
        Assert.Equal(2, SplitSave.SplitDwellers(leave, stayers: false));

        Assert.Equal(["Ada", "Bo"], Dwellers(stay, 3));   // оставшиеся стоят в локации — жители их
        Assert.Empty(Dwellers(leave, 3));                  // у уплывших стёрты (SH61)
        Assert.Equal("UseSavedNPCs", leave.Descendants("OutpostDwellerManager").First().Attribute("NPCSpawnStatus")?.Value);   // ваниль не сгенерирует новых
        Assert.Equal(["Cy"], Dwellers(leave, 5));         // аванпост в другой локации не трогается
        Assert.Equal(["Cy"], Dwellers(stay, 5));
    }

    [Fact]
    public void SplitDwellers_StationNotPlayerOwned_NothingErased()
    {
        var leave = SaveWithDwellers();
        leave.Descendants("map").Single().SetAttributeValue("currentlocation", 4);
        Assert.Equal(0, SplitSave.SplitDwellers(leave, stayers: false));
        Assert.Equal(["Ada", "Bo"], Dwellers(leave, 3));
    }

    [Fact]
    public void AbsorbBots_OnlyThoseNotHere_OrdersReset_BotsElementCreatedIfMissing()
    {
        var mine = TransitionSave();
        var other = SaveWithBots(Bot("A", 5), Bot("B"));

        Assert.Equal(2, SplitSave.AbsorbBots(mine, other));
        Assert.Equal(["A", "B"], SplitSave.Bots(mine).Select(b => b.Attribute("name")?.Value));
        Assert.All(SplitSave.Bots(mine), b => Assert.Empty(b.Element("orders")!.Elements()));
        Assert.Equal("true", mine.Descendants("bots").Single().Attribute("hasbots")?.Value);
        Assert.Equal(0, SplitSave.AbsorbBots(mine, other));
    }
}
