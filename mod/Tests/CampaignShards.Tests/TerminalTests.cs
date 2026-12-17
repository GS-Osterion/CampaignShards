// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Этап 5 без окна: текст терминала дальней связи между шардами (CLAUDE.md SV6–SV9, ИЗМЕНЕНИЯ J48). Узлы координатора с
// LedgerService в одном процессе через транспорт-заглушку; игра заменена ящиком TerminalInbox и списком частот терминалов шарда.
// Сценарии: маршрут по частоте, нет эха себе, спящий шард и догон пропущенного, загрузка сейва без повторного показа,
// большой текст и пределы. Лог: `dotnet test --logger "console;verbosity=detailed"`.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class TerminalTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;

    private readonly InMemoryNetwork net = new();
    private readonly List<Shard> all = new();
    private TimeSpan now = TimeSpan.Zero;
    private ulong epoch = 1_800_000_000;

    /// <summary>Шард: узел, журнал и то, что сделал бы TerminalAgent — ящик и частоты стоящих терминалов.</summary>
    private sealed class Shard
    {
        public required CoordinatorNode Node;
        public required LedgerService Svc;
        public required ushort Id;
        public bool Hot = true;
        public bool Alive = true;
        public readonly TerminalInbox Inbox = new();
        public readonly HashSet<ushort> Channels = new();
        public readonly List<string> Screen = new();
        public int Received;
    }

    private Shard Make(ulong id, ushort shard, params ushort[] channels) => Make(id, shard, null, channels);

    private Shard Make(ulong id, ushort shard, LedgerOptions? options, params ushort[] channels)
    {
        string label = $"shard {shard}";
        var hello = new HelloBody("1.15.34.1", "0.5.0", "A1B2C3", ["hash-vanilla", "hash-campaignshards"], NodeRole.ShardHost, shard);
        void Log(string msg) => output.WriteLine(FormattableString.Invariant($"[t={now.TotalSeconds,6:0.0}s] [{label}] {msg}"));
        ulong e = epoch++;
        var node = new CoordinatorNode(new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = hello, SeqEpoch = e }, net.Join(id), Log);
        var svc = new LedgerService(node, e, Log, options ?? new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2) });
        var s = new Shard { Node = node, Svc = svc, Id = shard };
        foreach (ushort ch in channels) { s.Channels.Add(ch); }
        node.HeartbeatSource = () => new HeartbeatBody(shard, s.Hot ? ShardState.Hot : ShardState.Cold, (ushort)(s.Hot ? 1 : 0), $"location-{shard}", 10, 0, 0);
        svc.IsHot = () => s.Hot;
        // Как EconomyHost -> TerminalAgent.OnHostFrame: строка другого шарда — в ящик.
        svc.TextReceived += op => { s.Received++; s.Inbox.Add(op, now); };
        all.Add(s);
        return s;
    }

    private void Run(double seconds)
    {
        TimeSpan end = now + TimeSpan.FromSeconds(seconds);
        while (now < end)
        {
            foreach (var s in all.Where(s => s.Alive).ToList())
            {
                s.Node.Tick(now);
                s.Svc.Tick(now);
                // Как TerminalAgent.Update: идёт раунд (Hot) — показать то, для чего есть терминал этой частоты.
                if (s.Hot)
                {
                    foreach (var line in s.Inbox.TakeDue(now, s.Channels.Contains)) { s.Screen.AddRange(line.Display()); }
                }
            }
            now += TimeSpan.FromSeconds(0.5);
        }
    }

    private (Shard a, Shard b, Shard c) ThreeShards()
    {
        var a = Make(A, 1, 1234);
        Assert.True(a.Svc.Genesis(10000));
        var b = Make(B, 2, 1234);
        var c = Make(C, 3, 4321);
        b.Node.Connect(A);
        c.Node.Connect(A);
        c.Node.Connect(B);
        Run(30);
        return (a, b, c);
    }

    // ---------------- 1. Маршрут по частоте, нет эха ----------------

    [Fact]
    public void Text_GoesToSameChannelOnly_NoEchoToSender()
    {
        var (a, b, c) = ThreeShards();
        Assert.True(a.Svc.SendText(1234, "Hans", "reactor is down, need fuel rods"));
        Run(3);

        Assert.Equal(["[#1] Hans: reactor is down, need fuel rods"], b.Screen);
        Assert.Empty(c.Screen);                    // у шарда 3 только терминал 4321
        Assert.Equal(1, c.Inbox.Count);            // строка ждёт в ящике, как почта (SV7)
        Assert.Equal(0, a.Received);               // своя строка себе не возвращается
        Assert.Empty(a.Screen);

        // Шард 3 поставил терминал на 1234 — ждавшая строка показывается.
        c.Channels.Add(1234);
        Run(1);
        Assert.Equal(["[#1] Hans: reactor is down, need fuel rods"], c.Screen);
        Assert.Equal(0, c.Inbox.Count);
    }

    [Fact]
    public void Reply_GoesBack_AndEveryShardStoresTheSameJournal()
    {
        var (a, b, _) = ThreeShards();
        Assert.True(a.Svc.SendText(1234, "Hans", "ping"));
        Run(2);
        Assert.True(b.Svc.SendText(1234, "Mia", "pong"));
        Run(2);
        Assert.Equal(["[#2] Mia: pong"], a.Screen);
        Assert.Equal(["[#1] Hans: ping"], b.Screen);
        // Строки — операции журнала, а не состояние: баланс тот же у всех.
        Assert.Equal(a.Svc.State.Hash(), b.Svc.State.Hash());
        Assert.Equal(2, a.Svc.Ledger.Tail.Count(o => o.Kind == LedgerOpKind.Text));
        Assert.Equal(2, b.Svc.Ledger.Tail.Count(o => o.Kind == LedgerOpKind.Text));
    }

    // ---------------- 2. Спящий шард и догон ----------------

    [Fact]
    public void SleepingShard_GetsLinesWhenItWakes()
    {
        var (a, b, _) = ThreeShards();
        b.Hot = false;                              // шард 2 между раундами: строки приходят, но экрана нет
        Assert.True(a.Svc.SendText(1234, "Hans", "first"));
        Assert.True(a.Svc.SendText(1234, "Hans", "second"));
        Run(3);
        Assert.Empty(b.Screen);
        Assert.Equal(2, b.Inbox.Count);
        b.Hot = true;
        Run(1);
        Assert.Equal(["[#1] Hans: first", "[#1] Hans: second"], b.Screen);
    }

    [Fact]
    public void DownShard_CatchesUpMissedLines_AndSaveIsNotShownAgain()
    {
        var (a, b, _) = ThreeShards();
        Assert.True(a.Svc.SendText(1234, "Hans", "before the crash"));
        Run(2);
        Assert.Equal(["[#1] Hans: before the crash"], b.Screen);
        XElement saved = b.Svc.Ledger.ToXml(Campaign.Fingerprint, 0);   // журнал в сейве шарда 2 — строка в нём есть

        output.WriteLine("--- shard 2 server goes down; shard 1 keeps talking");
        b.Alive = false;
        net.Cut(B);
        Assert.True(a.Svc.SendText(1234, "Hans", "while you were away"));
        Assert.True(a.Svc.SendText(4321, "Hans", "other channel"));
        Run(5);
        all.Remove(b);

        var b2 = Make(B, 2, 1234);
        net.Heal(B);
        b2.Svc.Ledger.Merge(saved);                // загрузка сейва: строки оттуда уже были на экране — не повторять
        b2.Svc.OnCampaignLoaded(Ledger.RoundOf(saved));
        Assert.Equal(0, b2.Received);
        b2.Node.Connect(A);
        Run(10);
        Assert.Equal(["[#1] Hans: while you were away"], b2.Screen);   // пропущенное — догоном журнала
        Assert.Equal(2, b2.Received);              // и строка 4321 пришла: ждёт терминала этой частоты
        Assert.Equal(1, b2.Inbox.Count);
    }

    // ---------------- 3. Большой текст и пределы ----------------

    [Fact]
    public void BigText_ClampedTo200_AndSplitForTheScreen()
    {
        var (a, b, _) = ThreeShards();
        string big = string.Join(' ', Enumerable.Range(1, 100).Select(i => $"w{i:000}"));   // 499 символов
        Assert.True(a.Svc.SendText(1234, new string('N', 50), big));
        Run(2);

        var op = Assert.Single(b.Svc.Ledger.Tail, o => o.Kind == LedgerOpKind.Text);
        var (name, text) = TerminalText.Unpack(op.Text);
        Assert.Equal(TerminalText.MaxName, name.Length);
        Assert.Equal(big[..TerminalText.MaxText].TrimEnd(), text);   // срез пришёлся на пробел — он отброшен
        Assert.Equal(TerminalText.MaxText - 1, text.Length);
        Assert.True(b.Screen.Count >= 2);
        Assert.All(b.Screen, l => Assert.True(l.Length <= TerminalText.MaxText, l));
        Assert.Equal(text, string.Join(' ', b.Screen)[(b.Screen[0].IndexOf(": ", StringComparison.Ordinal) + 2)..]);
    }

    [Fact]
    public void EmptyText_IsNotSent_ChannelIsClamped()
    {
        var (a, b, _) = ThreeShards();
        Assert.False(a.Svc.SendText(1234, "Hans", "   "));
        b.Channels.Add(10000);
        b.Channels.Add(0);
        Assert.True(a.Svc.SendText(20000, "Hans", "high"));
        Assert.True(a.Svc.SendText(-5, "Hans", "low"));
        Run(2);
        Assert.Equal(["[#1] Hans: high", "[#1] Hans: low"], b.Screen);
    }

    [Fact]
    public void Format_SplitsByWords_AndCutsALongWord()
    {
        Assert.Equal(["Hans: hi"], TerminalText.Format(0, "Hans", "hi"));
        var word = TerminalText.Format(2, "Hans", new string('x', 200));
        Assert.Equal(2, word.Count);
        Assert.Equal(TerminalText.MaxText, word[0].Length);
        Assert.Equal("[#2] Hans: " + new string('x', 200), string.Concat(word));
        Assert.Equal(("Hans", "a\u001Fb"[..1] + "b"), TerminalText.Unpack(TerminalText.Pack("Ha\u001Fns", "a\u001Fb")));
        Assert.Equal(("?", "raw"), TerminalText.Unpack("raw"));
    }

    /// <summary>J110: метка строки другого шарда — имя его сервера; имени нет — «#N», без слов (одинаково на всех языках).</summary>
    [Fact]
    public void Format_LabelIsServerName_OrNumber()
    {
        Assert.Equal(["[Humpback 0002] Hans: hi"], TerminalText.Format(2, "Hans", "hi", "Humpback 0002"));
        Assert.Equal(["[#2] Hans: hi"], TerminalText.Format(2, "Hans", "hi", " "));
        Assert.Equal(["[Hump back] Hans: hi"], TerminalText.Format(2, "Hans", "hi", "Hump\nback"));
        Assert.Equal(["Hans: hi"], TerminalText.Format(0, "Hans", "hi", "Humpback 0001"));
    }

    [Fact]
    public void Inbox_KeepsNewest60PerChannel_AndHonoursDelay()
    {
        var inbox = new TerminalInbox { Delay = shard => TimeSpan.FromSeconds(shard * 10) };   // место под SV6
        for (int i = 0; i < 70; i++) { inbox.Add(1, 1234, TerminalText.Pack("Hans", $"m{i}"), TimeSpan.Zero); }
        inbox.Add(3, 4321, TerminalText.Pack("Mia", "far"), TimeSpan.Zero);
        Assert.Equal(61, inbox.Count);
        Assert.Empty(inbox.TakeDue(TimeSpan.FromSeconds(5), _ => true));
        var near = inbox.TakeDue(TimeSpan.FromSeconds(10), _ => true);
        Assert.Equal(60, near.Count);
        Assert.Equal("m10", near[0].Text);
        Assert.Empty(inbox.TakeDue(TimeSpan.FromSeconds(29), _ => true));
        Assert.Equal("far", Assert.Single(inbox.TakeDue(TimeSpan.FromSeconds(30), _ => true)).Text);
    }

    // ---------------- 4. Отставший за свёртку (Q54) ----------------

    [Fact]
    public void ShardBehindTheFold_GetsLinesFromTheCheckpointArchive_SaveDoesNotRepeatThem()
    {
        var opts = new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2), FoldLagOps = 3, FoldMinTail = 1 };
        var a = Make(A, 1, opts, 1234);
        Assert.True(a.Svc.Genesis(10000));
        var b = Make(B, 2, opts, 1234);
        b.Node.Connect(A);
        Run(30);
        XElement saved = b.Svc.Ledger.ToXml(Campaign.Fingerprint, 0);

        output.WriteLine("--- shard 2 goes down; shard 1 talks more than FoldLagOps and folds");
        b.Alive = false;
        net.Cut(B);
        for (int i = 1; i <= 8; i++) { Assert.True(a.Svc.SendText(1234, "Hans", $"line {i}")); }
        Assert.True(a.Svc.SendText(4321, "Hans", "other channel"));
        Run(3);
        a.Svc.TryFold(force: true);
        Assert.DoesNotContain(a.Svc.Ledger.Tail, op => op.Kind == LedgerOpKind.Text);   // все строки свёрнуты в чекпойнт
        Assert.Equal(9, a.Svc.Ledger.TextArchive.Count);
        all.Remove(b);

        var b2 = Make(B, 2, opts, 1234);
        net.Heal(B);
        b2.Svc.Ledger.Merge(saved);
        b2.Svc.OnCampaignLoaded(0);
        b2.Node.Connect(A);
        Run(10);
        // До Q54 чекпойнт приносил суммы, а строки терялись; теперь — архивом в той же пачке.
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"[#1] Hans: line {i}"), b2.Screen);
        Assert.Equal(9, b2.Received);
        Assert.Equal(1, b2.Inbox.Count);                       // 4321 — ждёт терминала этой частоты
        Assert.Equal(a.Svc.State.Hash(), b2.Svc.State.Hash());

        // Архив — в сейве журнала; загрузка его не показывает снова (Replaying), а последние строки отдаёт серверу (Q56).
        var xml = b2.Svc.Ledger.ToXml(Campaign.Fingerprint, 0);
        Assert.Equal(9, xml.Elements("text").Count());
        all.Remove(b2);
        var b3 = Make(B, 2, opts, 1234);
        b3.Svc.Ledger.Merge(xml);
        Assert.Equal(0, b3.Received);
        Assert.Equal(9, b3.Svc.RecentTexts().Count);
        Assert.Empty(a.Svc.RecentTexts());                     // свои строки серверу не нужны (нет эха)
    }

    [Fact]
    public void Archive_KeepsNewest60PerChannel()
    {
        var opts = new LedgerOptions { StartupSyncWait = TimeSpan.FromSeconds(2), FoldMinTail = 1 };
        var a = Make(A, 1, opts, 1234);
        Assert.True(a.Svc.Genesis(10000));
        Run(3);
        for (int i = 0; i < 70; i++) { Assert.True(a.Svc.SendText(1234, "Hans", $"m{i}")); }
        Assert.True(a.Svc.SendText(7, "Hans", "x"));
        a.Svc.TryFold(force: true);
        Assert.Equal(61, a.Svc.Ledger.TextArchive.Count);
        Assert.Equal("m10", TerminalText.Unpack(a.Svc.Ledger.TextArchive[0].Text).Text);
        Assert.Equal(61, a.Svc.Ledger.RecentTexts().Count);
    }

    // ---------------- 5. Падение сервера шарда до сейва (Q56) ----------------

    /// <summary>Как TerminalAgent: показать ждущее на терминалах частот, запомнить показанное.</summary>
    private static void ShowDue(TerminalInbox inbox, TerminalShown shown, HashSet<ushort> channels, List<string> screen, TimeSpan now)
    {
        foreach (var line in inbox.TakeDue(now, channels.Contains))
        {
            screen.AddRange(line.Display());
            shown.Add(line.Channel, line.Id);
        }
    }

    [Fact]
    public void ServerCrashBeforeSave_NoRepeatNoLoss()
    {
        var (a, b, _) = ThreeShards();
        var channels = new HashSet<ushort> { 1234 };
        // Сервер шарда 2: ящик, экран, показанное. Хост журнала (b.Svc) живёт дальше — падает только сервер.
        var inbox = new TerminalInbox();
        var shown = new TerminalShown();
        var screen = new List<string>();
        b.Svc.TextReceived += op => inbox.Offer(op.Shard, op.To, op.Text, now, op.Id.ToString(), shown);

        Assert.True(a.Svc.SendText(1234, "Hans", "one"));
        Run(2);
        ShowDue(inbox, shown, channels, screen, now);
        // Сейв: экран терминала (ваниль, EN125) и показанное (мод) — в один сейв.
        var save = new XElement("MultiPlayerCampaign", b.Svc.Ledger.ToXml(Campaign.Fingerprint, 1), shown.ToXml());
        var screenAtSave = screen.ToList();

        Assert.True(a.Svc.SendText(1234, "Hans", "two"));     // показана после сейва
        Run(2);
        ShowDue(inbox, shown, channels, screen, now);
        Assert.True(a.Svc.SendText(4321, "Hans", "three"));   // ждёт: терминала 4321 нет
        Run(2);
        ShowDue(inbox, shown, channels, screen, now);
        Assert.Equal(["[#1] Hans: one", "[#1] Hans: two"], screen);
        Assert.Equal(1, inbox.Count);

        output.WriteLine("--- shard 2 server crashes before the save; world and screen roll back to the save");
        var shown2 = TerminalShown.FromSave(save);
        var inbox2 = new TerminalInbox();
        var screen2 = screenAtSave.ToList();
        // Хост после загрузки пересылает последние строки (EconomyHost.OnLoaded); сервер отсеивает показанное по сейву.
        int offered = b.Svc.RecentTexts().Count(op => inbox2.Offer(op.Shard, op.To, op.Text, now, op.Id.ToString(), shown2));
        Assert.Equal(2, offered);                                // «one» — на экране по сейву, не повторяется
        ShowDue(inbox2, shown2, channels, screen2, now);
        Assert.Equal(["[#1] Hans: one", "[#1] Hans: two"], screen2);   // «two» — на откатившийся экран ровно раз
        Assert.Equal(1, inbox2.Count);                           // «three» — не потеряна
        // Повторная пересылка (хост перезапустился) — ничего нового.
        Assert.Equal(0, b.Svc.RecentTexts().Count(op => inbox2.Offer(op.Shard, op.To, op.Text, now, op.Id.ToString(), shown2)));

        // Сейв до Q56 (без элемента показанного): показанным считается журнал того сейва — как раньше (J48).
        var legacy = TerminalShown.FromSave(new XElement("MultiPlayerCampaign", b.Svc.Ledger.ToXml(Campaign.Fingerprint, 1)));
        Assert.Equal(3, legacy.Count);
        // Показанное держится ограниченно: 120 номеров на частоту.
        var many = new TerminalShown();
        for (int i = 0; i < 200; i++) { many.Add(1, $"x#{i}"); }
        Assert.Equal(TerminalShown.KeepPerChannel, many.Count);
        Assert.False(many.Contains("x#0"));
        Assert.True(TerminalShown.FromSave(new XElement("m", many.ToXml())).Contains("x#199"));
    }
}
