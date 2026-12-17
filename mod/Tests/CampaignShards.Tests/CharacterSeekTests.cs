// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Вход в другой шард из списка серверов (ИЗМЕНЕНИЯ J105, J106, CLAUDE.md PE39–PE44): кадр CharacterSeek, окно со списком
// найденных «перенести / новый» и «играть здешним / поменять», отказ держателя -> то же окно с причиной, игрок без аккаунта по
// адресу (персонажей разных игроков не путать), ответа нет — окна нет, поздний шард — окно между раундами; обмен двумя переносами
// по очереди через настоящие узлы и менеджеры переноса.
using System.Xml.Linq;
using CampaignShards.Coordinator;
using Xunit;
using Xunit.Abstractions;

namespace CampaignShards.Tests;

public sealed class CharacterSeekTests(ITestOutputHelper output)
{
    private const ulong A = 76561198000000001, B = 76561198000000002, C = 76561198000000003;
    private const string Player = "STEAM_1:1:508792388";
    private const string Lan = CharacterSeek.AddressPrefix + "192.0.2.20";
    private static readonly CampaignKey Campaign = CampaignKey.FromHex("6b0c8f6e2f4a4a519d1e3c8a7e5b9f10")!;
    private static readonly TimeSpan T0 = TimeSpan.FromSeconds(100);

    private static TimeSpan At(double s) => T0 + TimeSpan.FromSeconds(s);

    [Fact]
    public void Body_RoundTrip_AndMalformed()
    {
        foreach (var body in new[]
                 {
                     new CharacterSeekBody(SeekKind.Ask, Player, 1),
                     new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев Ковалёв"),
                     new CharacterSeekBody(SeekKind.Pull, Lan, 3),
                     CharacterSeek.Refuse(Player, 2, SeekRefusal.Busy),
                 })
        {
            Assert.Equal(body, CharacterSeekBody.Decode(body.Encode()));
        }
        byte[] ok = new CharacterSeekBody(SeekKind.Ask, Player, 1).Encode();
        Assert.Throws<MalformedFrameException>(() => CharacterSeekBody.Decode([.. ok, 0]));
        Assert.Throws<MalformedFrameException>(() => CharacterSeekBody.Decode(ok[..^1]));
        byte[] badKind = (byte[])ok.Clone();
        badKind[0] = 9;
        Assert.Throws<MalformedFrameException>(() => CharacterSeekBody.Decode(badKind));
        Assert.Throws<MalformedFrameException>(() => CharacterSeekBody.Decode(new CharacterSeekBody(SeekKind.Ask, "", 1).Encode()));
        // Отказ с неизвестным кодом — битый кадр: игроку показывается только текст по известному коду.
        Assert.Throws<MalformedFrameException>(() => CharacterSeekBody.Decode(new CharacterSeekBody(SeekKind.Refuse, Player, 2, "whatever").Encode()));
    }

    [Fact]
    public void Holder_AnswersOnlyWhenItHoldsAndPlayerIsAway()
    {
        var ask = new CharacterSeekBody(SeekKind.Ask, Player, 1);
        Assert.Equal(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), CharacterSeek.Answer(ask, 2, "Лев", playerHere: false, busy: false));
        Assert.Null(CharacterSeek.Answer(ask, 2, null, false, false));      // персонажа нигде нет -> все молчат -> ванильное создание
        Assert.Null(CharacterSeek.Answer(ask, 2, "Лев", true, false));      // игрок играет тут
        Assert.Null(CharacterSeek.Answer(ask, 2, "Лев", false, true));      // аккаунт уже в переносе
        Assert.Null(CharacterSeek.Answer(ask, 1, "Лев", false, false));     // свой же вопрос
        Assert.Null(CharacterSeek.Answer(ask with { Kind = SeekKind.Pull }, 2, "Лев", false, false));
    }

    /// <summary>Инвариант J106 (PE43): персонажей разных игроков не путать — ни адрес с чужим аккаунтом, ни аккаунт с чужим адресом.</summary>
    [Fact]
    public void Owns_NeverMixesPlayers()
    {
        Assert.True(CharacterSeek.Owns(Player, Player, "192.0.2.20"));
        Assert.False(CharacterSeek.Owns(Player, "STEAM_1:0:1", "192.0.2.20"));     // другой аккаунт с того же адреса
        Assert.False(CharacterSeek.Owns(Player, null, "192.0.2.20"));              // данные без аккаунта — не игроку со Steam
        Assert.True(CharacterSeek.Owns(Lan, null, "192.0.2.20"));
        Assert.True(CharacterSeek.Owns(Lan, "", "192.0.2.20"));
        Assert.False(CharacterSeek.Owns(Lan, Player, "192.0.2.20"));               // ваниль отдала бы (MatchesClient сверяет адрес) — мы нет
        Assert.False(CharacterSeek.Owns(Lan, null, "192.0.2.21"));
        Assert.False(CharacterSeek.Owns(Lan, null, null));
        Assert.True(CharacterSeek.ByAddress(Lan));
        Assert.False(CharacterSeek.ByAddress(Player));
    }

    [Fact]
    public void Offer_PackUnpack()
    {
        var o = new SeekOffer(Player, [new SeekCandidate(2, "Лев"), new SeekCandidate(3, "Анна\nвторая строка")], ArrivalOffer.BringOrNew);
        var (shards, names) = o.Pack();
        Assert.Equal(new[] { new SeekCandidate(2, "Лев"), new SeekCandidate(3, "Анна вторая строка") }, SeekOffer.Unpack(shards, names));
        Assert.Empty(SeekOffer.Unpack("", ""));
        Assert.Equal(new[] { new SeekCandidate(4, "Б") }, SeekOffer.Unpack("0\nx\n4", "А\nЯ\nБ")); // шард 0 и мусор — мимо
        string many = string.Join("\n", Enumerable.Range(1, 20));
        Assert.Equal(CharacterSeek.MaxCandidates, SeekOffer.Unpack(many, many).Count);
    }

    [Fact]
    public void Tick_AsksEachReadyShardOnce_LateShardToo()
    {
        var seek = new CharacterSeek(1);
        Assert.Equal(((ushort)2, new CharacterSeekBody(SeekKind.Ask, Player, 1)), Assert.Single(seek.Tick([Player], _ => true, [2, 1, 0], At(0))));
        Assert.Empty(seek.Tick([Player], _ => true, [2], At(1)));                     // один вопрос шарду на подключение
        Assert.Equal(((ushort)3, new CharacterSeekBody(SeekKind.Ask, Player, 1)), Assert.Single(seek.Tick([Player], _ => true, [2, 3], At(30)))); // шард 3 вышел на связь позже
        Assert.Empty(seek.Tick(["other"], _ => false, [2, 3], At(31)));                // не годится (прибывает переносом) — не спрашивать
        Assert.Empty(seek.Tick([], _ => true, [2, 3], At(32)));                        // ушёл — забыт
        Assert.Single(seek.Tick([Player], _ => true, [2], At(33)));                    // перезашёл — спрашивается снова
    }

    [Fact]
    public void Tick_SameAddressTwice_NotAsked_UntilOneLeft()
    {
        var seek = new CharacterSeek(1);
        Assert.Equal(Player, Assert.Single(seek.Tick([Lan, Lan, Player], _ => true, [2], At(0))).Ask.Account); // двое с адреса — не спрошены
        Assert.Equal(new[] { Lan }, seek.Ambiguous);
        Assert.Single(seek.Tick([Lan], _ => true, [2], At(1)));
        Assert.Empty(seek.Ambiguous);
        // Второй с того же адреса подключился — начатое забыто: окно не уйдёт никому из двоих.
        seek.OnHere(new CharacterSeekBody(SeekKind.Here, Lan, 2, "Лев"), At(1.5));
        seek.Tick([Lan, Lan], _ => true, [2], At(2));
        Assert.Empty(seek.Due(At(10), _ => false, betweenRounds: true));
    }

    [Fact]
    public void Window_CollectsAllFound_SortedByShard()
    {
        var seek = new CharacterSeek(1);
        seek.Tick([Player], _ => true, [2, 3, 4], At(0));
        Assert.False(seek.OnHere(new CharacterSeekBody(SeekKind.Here, "other", 3, "Чужой"), At(0.5))); // не спрашивали
        Assert.True(seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 3, "Анна"), At(1)));
        Assert.True(seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), At(1.5)));
        Assert.Empty(seek.Due(At(2), _ => false, false));                              // ещё собираем
        var due = Assert.Single(seek.Due(At(3), _ => false, false));
        Assert.Equal(ArrivalOffer.BringOrNew, due.Kind);
        Assert.Equal(new[] { new SeekCandidate(2, "Лев"), new SeekCandidate(3, "Анна") }, due.Candidates);
        Assert.Empty(seek.Due(At(4), _ => false, true));                               // окно открыто — второго нет
        Assert.False(seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), At(4))); // уже в окне

        Assert.Equal(SeekAction.None, seek.OnAnswer(Player, 4, take: true));          // шарда 4 в окне нет — окно ждёт
        Assert.Equal(SeekAction.Pull, seek.OnAnswer(Player, 3, take: true));
        Assert.Equal(SeekAction.None, seek.OnAnswer(Player, 2, take: true));          // окно уже отвечено
        Assert.Equal(new CharacterSeekBody(SeekKind.Pull, Player, 1), seek.PullBody(Player));
    }

    /// <summary>Дополнение 4 п.1–2: ответа нет — окна нет; ответ позже InitialFor — окно только между раундами.</summary>
    [Fact]
    public void LateAnswer_WindowOnlyBetweenRounds()
    {
        var seek = new CharacterSeek(1);
        seek.Tick([Player], _ => true, [], At(0));
        Assert.Empty(seek.Due(At(0), _ => false, betweenRounds: false));              // при входе здесь персонажа нет
        Assert.Empty(seek.Due(At(60), _ => true, betweenRounds: true));               // никто не ответил — ванильный новый (временный), окна нет

        seek.Tick([Player], _ => true, [2], At(60));                                  // шард 2 вышел на связь посреди раунда
        seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), At(61));
        Assert.Empty(seek.Due(At(70), _ => true, betweenRounds: false));
        var due = Assert.Single(seek.Due(At(300), _ => true, betweenRounds: true));   // конец раунда: лобби
        Assert.Equal(ArrivalOffer.BringOrNew, due.Kind);                              // здешний — временный: «сменить на прежнего», не обмен
        Assert.Equal(SeekAction.Pull, seek.OnAnswer(Player, 2, take: true));          // не обмен: Pull, временный заменяется
        Assert.Equal(ArrivalOffer.BringOrNew, seek.Reoffer(Player, 2, SeekRefusal.Busy, hasLocal: true)!.Kind); // и после отказа
    }

    /// <summary>Дополнение 3 п.2: отказ — то же окно снова с причиной; старый отказ (не тот шард) — без окна.</summary>
    [Fact]
    public void Refusal_ReopensSameWindowWithError()
    {
        var seek = new CharacterSeek(1);
        seek.Tick([Player], _ => true, [2, 3], At(0));
        seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), At(1));
        seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 3, "Анна"), At(1));
        var first = Assert.Single(seek.Due(At(4), _ => false, false));
        Assert.Equal(SeekAction.Pull, seek.OnAnswer(Player, 2, true));
        Assert.Null(seek.Reoffer(Player, 3, SeekRefusal.Busy, false));               // выбирал не шард 3
        var again = seek.Reoffer(Player, 2, SeekRefusal.Busy, false);
        Assert.NotNull(again);
        Assert.Equal(first.Candidates, again.Candidates);
        Assert.Equal((SeekRefusal.Busy, (ushort)2), (again.Error, again.ErrorShard));
        Assert.Null(seek.Reoffer(Player, 2, SeekRefusal.Busy, false));               // окно уже открыто
        Assert.Equal(SeekAction.Pull, seek.OnAnswer(Player, 3, true));                // выбрал другого
        seek.Arrived(Player);
        Assert.Null(seek.Reoffer(Player, 3, SeekRefusal.Lost, false));               // выбор сбылся — старый отказ без окна
    }

    [Fact]
    public void Swap_PullOnlyAfterLocalLeft()
    {
        var seek = new CharacterSeek(1);
        seek.Tick([Player], _ => true, [2], At(0));
        seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), At(1));
        Assert.Equal(ArrivalOffer.LocalOrSwap, Assert.Single(seek.Due(At(4), _ => true, false)).Kind);
        Assert.Equal(SeekAction.LeaveThenPull, seek.OnAnswer(Player, 2, take: true));
        Assert.True(seek.IsSwap(Player, 2));
        Assert.False(seek.IsSwap(Player, 3));
        Assert.Null(seek.OnLocalLeft(Player, 3)); // уход в другой шард — не половина обмена
        seek.Tick([], _ => true, [2], At(5));
        Assert.True(seek.IsSwap(Player, 2)); // обмен начат — отключение его не рвёт
        Assert.Equal(new CharacterSeekBody(SeekKind.Pull, Player, 1), seek.OnLocalLeft(Player, 2));
        Assert.False(seek.IsSwap(Player, 2));
        Assert.Null(seek.OnLocalLeft(Player, 2)); // второй Pull не уходит

        seek.Tick([Player], _ => true, [2], At(10));
        seek.OnHere(new CharacterSeekBody(SeekKind.Here, Player, 2, "Лев"), At(11));
        seek.Due(At(14), _ => true, false);
        seek.OnAnswer(Player, 2, take: true);
        var again = seek.Reoffer(Player, 2, SeekRefusal.Left, hasLocal: true); // уход здешнего отказан
        Assert.Equal(ArrivalOffer.LocalOrSwap, again!.Kind);
        Assert.False(seek.IsSwap(Player, 2));
        Assert.Null(seek.OnLocalLeft(Player, 2));
    }

    // ---- шарды: настоящие узлы и менеджеры переноса, игровая сторона — как TransferAgent в J106 -------------------

    private readonly InMemoryNetwork net = new();
    private TimeSpan now = TimeSpan.Zero;
    private readonly List<SeekShard> shards = new();
    private readonly List<string> tracked = new();

    /// <summary>Персонаж игрока key в шарде; с этого момента он под проверкой «ровно в одном месте».</summary>
    private void Place(SeekShard s, string name, string key = Player)
    {
        s.Here[key] = Character(name, key);
        tracked.Add(name);
    }

    /// <summary>
    /// Игровая сторона шарда по образцу TransferAgent (J106): Here — персонаж ключа в данных кампании и мире (в т. ч. тело
    /// отключённого игрока), Waiting — пришедший переносом ждёт входа игрока, Connected — ключи подключённых (с повторами: один
    /// адрес без аккаунта), Ready — шарды на связи. Offers — окна, ушедшие игрокам.
    /// </summary>
    private sealed class SeekShard : IShardCharacters
    {
        public required ushort Id;
        public required CoordinatorNode Node;
        public TransferManager Manager = null!;
        public CharacterSeek Seek = null!;
        public Func<TimeSpan> Now = null!;
        public readonly Dictionary<string, XElement> Here = new();
        public readonly Dictionary<string, XElement> Waiting = new();
        public readonly List<string> Connected = new();
        public readonly HashSet<ushort> Ready = new();
        public bool BetweenRounds;
        public readonly Dictionary<string, ushort> Pulls = new();
        public readonly HashSet<string> NoReconnect = new();
        public readonly List<string> Reconnects = new();
        public readonly List<SeekOffer> Offers = new();
        /// <summary>Держатель отказывает в Pull с этим кодом (как TransferAgent.RefusePull).</summary>
        public string? RefuseWith;

        public SeekOffer? Offer => Offers.Count > 0 ? Offers[^1] : null;

        public void Send(ushort to, CharacterSeekBody b) => Node.SendToShard(to, MsgType.CharacterSeek, b.Encode());

        private bool Unique(string key) => Connected.Count(k => k == key) == 1;

        public void Tick()
        {
            foreach (var (to, ask) in Seek.Tick(Connected, k => !Waiting.ContainsKey(k) && !InTransfer(k), Ready, Now())) { Send(to, ask); }
            Offers.AddRange(Seek.Due(Now(), k => Unique(k) && Here.ContainsKey(k), BetweenRounds));
            RetryPulls();
        }

        private bool InTransfer(string account) =>
            Manager.Transfers.Values.Any(t => t.Account == account && t.State is TransferState.Prepared or TransferState.Staged);

        public void OnSeek(ushort from, byte[] payload)
        {
            var body = CharacterSeekBody.Decode(payload);
            Assert.Equal(from, body.Shard);
            switch (body.Kind)
            {
                case SeekKind.Ask:
                    bool playerHere = Connected.Contains(body.Account);
                    string? name = Here.TryGetValue(body.Account, out var x) ? x.Attribute("name")!.Value
                        : Waiting.TryGetValue(body.Account, out x) ? x.Attribute("name")!.Value : null;
                    if (CharacterSeek.Answer(body, Id, name, playerHere, busy: WaitPull.ContainsKey(body.Account)) is { } here) { Send(from, here); }
                    break;
                case SeekKind.Here:
                    Seek.OnHere(body, Now());
                    break;
                case SeekKind.Pull:
                    if (RefuseWith is { } code) { Send(from, CharacterSeek.Refuse(body.Account, Id, code)); break; }
                    if (Connected.Contains(body.Account) || !Here.ContainsKey(body.Account)) { Send(from, CharacterSeek.Refuse(body.Account, Id, SeekRefusal.Gone)); break; }
                    WaitPull[body.Account] = body.Shard; // как TransferAgent.OnPull: аккаунт в переносе — после него
                    RetryPulls();
                    break;
                case SeekKind.Refuse:
                    Pulls.Remove(body.Account);
                    Reoffer(body.Account, from, body.Name);
                    break;
            }
        }

        private void Reoffer(string account, ushort shard, string code)
        {
            if (Seek.Reoffer(account, shard, code, Unique(account) && Here.ContainsKey(account)) is { } o) { Offers.Add(o); }
        }

        public readonly Dictionary<string, ushort> WaitPull = new();

        public void RetryPulls()
        {
            foreach (var (account, to) in WaitPull.ToList())
            {
                if (InTransfer(account)) { continue; }
                WaitPull.Remove(account);
                NoReconnect.Add(account);
                Assert.True(Manager.Begin(account, to, Now(), TransferMode.Withdraw).Ok);
            }
        }

        public void Answer(string account, ushort shard, bool take)
        {
            switch (Seek.OnAnswer(account, shard, take))
            {
                case SeekAction.Pull:
                    Pulls[account] = shard;
                    Send(shard, Seek.PullBody(account));
                    break;
                case SeekAction.LeaveThenPull:
                    Assert.True(Manager.Begin(account, shard, Now(), TransferMode.Withdraw).Ok);
                    break;
            }
        }

        public XElement? SnapshotAndFreeze(string account, out string name, out string reason) => throw new NotSupportedException();

        public XElement? SnapshotAndWithdraw(string account, out string name, out string reason)
        {
            reason = "";
            name = account;
            if (!Here.Remove(account, out var x)) { reason = "no character here"; return null; }
            name = x.Attribute("name")!.Value;
            return x;
        }

        public void Unfreeze(TransferRecord t) { }

        public void Release(TransferRecord t)
        {
            bool swapHalf = Seek.IsSwap(t.Account, t.To);
            if (NoReconnect.Remove(t.Account) || swapHalf)
            {
                if (swapHalf && Seek.OnLocalLeft(t.Account, t.To) is { } pull)
                {
                    Pulls[t.Account] = t.To;
                    Send(t.To, pull);
                }
                return;
            }
            if (Connected.Contains(t.Account)) { Reconnects.Add(t.Account); }
        }

        public string? CanReceive(string account) =>
            Pulls.ContainsKey(account) ? null : Connected.Contains(account) && Here.ContainsKey(account) ? "character already lives here" : null;

        public void Stage(TransferRecord t) { }

        public void Activate(TransferRecord t)
        {
            if (Unique(t.Account))
            {
                Pulls.Remove(t.Account);
                Here[t.Account] = new XElement(t.Data!); // временный ванильный (если был) заменён, как Spawn
                Seek.Arrived(t.Account);
            }
            else
            {
                Waiting[t.Account] = new XElement(t.Data!);
            }
            Manager.MarkApplied(t);
        }

        public void Drop(TransferRecord t) { }

        public void Recover(TransferRecord t, bool mustBeHere)
        {
            if (t.Role == TransferRole.Source)
            {
                bool swap = Seek.IsSwap(t.Account, t.To);
                Seek.CancelSwap(t.Account);
                if (mustBeHere && swap) { Reoffer(t.Account, t.To, SeekRefusal.Left); }
            }
            else if (!mustBeHere && Pulls.Remove(t.Account)) { Reoffer(t.Account, t.From, SeekRefusal.Lost); }
        }
    }

    private static XElement Character(string name, string key = Player) => new("CharacterCampaignData", new XAttribute("name", name), new XAttribute("accountid", key),
        new XElement("Character", new XAttribute("name", name)), new XElement("wallet", new XAttribute("balance", name.Length * 100)));

    private SeekShard NewShard(ulong steamId, ushort id)
    {
        void Log(string m) => output.WriteLine(FormattableString.Invariant($"[t={now.TotalSeconds,5:0.0}s] [shard {id}] {m}"));
        var node = new CoordinatorNode(
            new NodeConfig { Proof = new LocalCampaignProof(Campaign), Self = new HelloBody("1.15.38.1", "0.7.0", "A1B2C3", ["hash-vanilla"], NodeRole.ShardHost, id) },
            net.Join(steamId), Log);
        node.HeartbeatSource = () => new HeartbeatBody(id, ShardState.Hot, 1, $"location-{id}", 5, 0, 0);
        var s = new SeekShard { Id = id, Node = node, Now = () => now };
        s.Seek = new CharacterSeek(id);
        s.Manager = new TransferManager(id, s, new NodeTransferLink(node), Log);
        // Узел отдаёт CharacterSeek тому же приёмнику, что Transfer* (CoordinatorNode: ToTransferSink, J105).
        node.TransferSink = (from, peer, type, payload) =>
        {
            if (type == MsgType.CharacterSeek) { s.OnSeek(from, payload); }
            else { s.Manager.OnMessage(from, peer, type, payload, now); }
        };
        shards.Add(s);
        return s;
    }

    /// <summary>Шарды на связи друг с другом: после рукопожатия каждый считает остальных готовыми (как ServerJoins.Shards — по Heartbeat).</summary>
    private void Link(params SeekShard[] all)
    {
        Run(1);
        foreach (var a in all) { foreach (var b in all) { if (a != b) { a.Ready.Add(b.Id); } } }
    }

    private (SeekShard t, SeekShard h) TwoShards()
    {
        var t = NewShard(A, 1);
        var h = NewShard(B, 2);
        t.Node.Connect(B);
        Link(t, h);
        return (t, h);
    }

    private void Run(double seconds)
    {
        TimeSpan end = now + TimeSpan.FromSeconds(seconds);
        while (now < end)
        {
            foreach (var s in shards) { s.Node.Tick(now); s.Manager.Tick(now); s.Tick(); }
            tracked.ForEach(AssertEachOnce);
            now += TimeSpan.FromSeconds(0.5);
        }
    }

    /// <summary>Не дюп и не потеря: персонаж с этим именем ровно в одном месте — в мире шарда, в ожидании входа или в пакете в пути.</summary>
    private void AssertEachOnce(string name)
    {
        int placed = shards.Sum(s => s.Here.Values.Concat(s.Waiting.Values).Count(x => x.Attribute("name")!.Value == name));
        // В пути: источник ждёт Accept или цель держит пакет до Commit (одна запись — один Id на обеих сторонах).
        int inFlight = shards.SelectMany(s => s.Manager.Transfers.Values)
            .Where(r => r.Name == name && (r.Role == TransferRole.Source && r.State == TransferState.Prepared || r.Role == TransferRole.Target && r.State == TransferState.Staged))
            .Select(r => r.Id).Distinct().Count();
        Assert.True(placed + inFlight == 1, $"{name}: {placed} placed + {inFlight} in flight at t={now}");
    }

    /// <summary>Игрок подключился; вопросы, ответы и сбор окна (CollectFor) — за несколько секунд.</summary>
    private void Join(SeekShard s, string key = Player)
    {
        s.Connected.Add(key);
        Run(4);
    }

    private static string NameOf(XElement x) => x.Attribute("name")!.Value;

    [Fact]
    public void NoCharacterAnywhere_NoWindow()
    {
        var (t, h) = TwoShards();
        h.Here["other"] = Character("Чужой", "other");
        Join(t);
        Assert.Null(t.Offer);
    }

    [Fact]
    public void CharacterOnlyHere_NoWindow()
    {
        var (t, h) = TwoShards();
        Place(t, "Лев");
        Join(t);
        Assert.Null(t.Offer);
    }

    [Fact]
    public void Bring_TemporaryCharacterReplaced_NoDupe()
    {
        var (t, h) = TwoShards();
        Place(h, "Лев");
        Join(t);
        Assert.Equal(new[] { new SeekCandidate(2, "Лев") }, t.Offer!.Candidates);
        Assert.Equal((ArrivalOffer.BringOrNew, ""), (t.Offer.Kind, t.Offer.Error));

        t.Answer(Player, 2, take: true);
        t.Here[Player] = Character("Новичок"); // ваниль дала нового, пока ответ шёл
        Run(3);

        Assert.Equal("Лев", NameOf(t.Here[Player]));
        Assert.Empty(h.Here);
        Assert.Empty(h.Waiting);
        Assert.Empty(t.Pulls);
        Assert.Empty(h.Reconnects); // игрок уже в шарде 1 — не переподключать
        Assert.Single(t.Offers);
    }

    [Fact]
    public void NewCharacter_NothingMoves()
    {
        var (t, h) = TwoShards();
        Place(h, "Лев");
        Join(t);
        t.Answer(Player, 0, take: false);
        Run(3);
        Assert.Equal("Лев", NameOf(h.Here[Player]));
        Assert.Empty(t.Here);
    }

    /// <summary>Персонажи в двух шардах — одно окно с обоими; выбран один, второй остаётся на месте.</summary>
    [Fact]
    public void TwoHolders_OneWindow_ChosenOneComes()
    {
        var t = NewShard(A, 1);
        var h2 = NewShard(B, 2);
        var h3 = NewShard(C, 3);
        t.Node.Connect(B);
        t.Node.Connect(C);
        Link(t, h2, h3);
        Place(h2, "Лев");
        Place(h3, "Анна");
        Join(t);
        Assert.Equal(new[] { new SeekCandidate(2, "Лев"), new SeekCandidate(3, "Анна") }, Assert.Single(t.Offers).Candidates);

        t.Answer(Player, 3, take: true);
        Run(3);
        Assert.Equal("Анна", NameOf(t.Here[Player]));
        Assert.Equal("Лев", NameOf(h2.Here[Player]));
        Assert.Empty(h3.Here);
    }

    /// <summary>Дополнение 3 п.2: держатель отказал — то же окно снова с причиной; второй выбор проходит.</summary>
    [Fact]
    public void Refused_SameWindowAgainWithError_ThenNewCharacter()
    {
        var (t, h) = TwoShards();
        Place(h, "Лев");
        h.RefuseWith = SeekRefusal.Busy;
        Join(t);
        t.Answer(Player, 2, take: true);
        Run(2);

        Assert.Equal(2, t.Offers.Count);
        Assert.Equal(t.Offers[0].Candidates, t.Offers[1].Candidates);
        Assert.Equal((SeekRefusal.Busy, (ushort)2), (t.Offers[1].Error, t.Offers[1].ErrorShard));
        Assert.Empty(t.Pulls);
        Assert.Equal("Лев", NameOf(h.Here[Player]));

        h.RefuseWith = null;
        t.Answer(Player, 2, take: true); // второй раз — держатель отдаёт
        Run(3);
        Assert.Equal("Лев", NameOf(t.Here[Player]));
        Assert.Empty(h.Here);
    }

    /// <summary>Персонажа у держателя уже нет (игрок вошёл туда сам) — отказ «gone», окно с причиной.</summary>
    [Fact]
    public void HolderLostCharacter_RefusedGone()
    {
        var (t, h) = TwoShards();
        Place(h, "Лев");
        Join(t);
        h.Connected.Add(Player); // тот же игрок вошёл и в шард 2 (вторым клиентом)
        t.Answer(Player, 2, take: true);
        Run(2);
        Assert.Equal(SeekRefusal.Gone, t.Offer!.Error);
        Assert.Equal("Лев", NameOf(h.Here[Player]));
    }

    /// <summary>
    /// Дополнение 3 п.1 (PE43): двое с одного адреса без аккаунта — ни один не спрашивается и не получает окна; персонаж с этого
    /// адреса и персонаж игрока со Steam не путаются.
    /// </summary>
    [Fact]
    public void SameAddressTwoPlayers_NoWindow_NoMix()
    {
        var (t, h) = TwoShards();
        Place(h, "Лев", Lan);
        Place(h, "Анна"); // персонаж игрока со Steam
        t.Connected.Add(Lan);
        Join(t, Lan);
        Assert.Null(t.Offer);
        Assert.Equal(new[] { Lan }, t.Seek.Ambiguous);

        t.Connected.Remove(Lan); // один ушёл — второй теперь однозначен
        Run(4);
        var o = Assert.Single(t.Offers);
        Assert.Equal(Lan, o.Account);
        Assert.Equal(new[] { new SeekCandidate(2, "Лев") }, o.Candidates); // только его персонаж, не «Анна»
        t.Answer(Lan, 2, take: true);
        Run(3);
        Assert.Equal("Лев", NameOf(t.Here[Lan]));
        Assert.Equal("Анна", NameOf(h.Here[Player]));
    }

    /// <summary>Дополнение 4: держатель вышел на связь посреди раунда — окна нет до конца раунда (лобби), затем — «сменить на прежнего».</summary>
    [Fact]
    public void LateHolder_WindowAtRoundEnd()
    {
        var t = NewShard(A, 1);
        var h = NewShard(B, 2);
        Place(h, "Лев");
        Join(t);                    // никто не на связи — ванильный новый, без окна и без ожидания
        Assert.Null(t.Offer);
        t.Here[Player] = Character("Новичок"); // временный персонаж игрока
        Run(20);

        t.Node.Connect(B);
        Link(t, h);
        Run(5);
        Assert.Null(t.Offer);       // посреди раунда — нет
        t.BetweenRounds = true;
        Run(1);
        var o = Assert.Single(t.Offers);
        Assert.Equal(ArrivalOffer.BringOrNew, o.Kind); // здешний — временный: прежний сменит его (Дополнение 4 п.3), не обмен

        t.Answer(Player, 2, take: true);
        Run(5);
        Assert.Equal("Лев", NameOf(t.Here[Player])); // временный заменён (в игре — удалён, его вещи у прежнего)
        Assert.Empty(h.Here);
        Assert.Empty(h.Waiting);
    }

    [Fact]
    public void Swap_TwoTransfersInTurn_EachCharacterOnce()
    {
        var (t, h) = TwoShards();
        Place(t, "Анна");
        Place(h, "Лев"); // тело отключённого игрока в шарде 2
        Join(t);
        Assert.Equal(ArrivalOffer.LocalOrSwap, t.Offer!.Kind);

        t.Answer(Player, 2, take: true);
        Run(5);

        Assert.Equal("Лев", NameOf(t.Here[Player]));
        Assert.Equal("Анна", NameOf(h.Waiting[Player])); // появится, когда игрок войдёт в шард 2
        Assert.Empty(h.Here);
        Assert.Empty(t.Reconnects); // обмен не переподключает игрока
        Assert.False(t.Seek.IsSwap(Player, 2));
        Assert.Equal(2, t.Manager.Transfers.Values.Count(r => r.State == TransferState.Committed));
    }

    [Fact]
    public void PlayLocal_NothingMoves()
    {
        var (t, h) = TwoShards();
        Place(t, "Анна");
        Place(h, "Лев");
        Join(t);
        t.Answer(Player, 0, take: false);
        Run(3);
        Assert.Equal("Анна", NameOf(t.Here[Player]));
        Assert.Equal("Лев", NameOf(h.Here[Player]));
        Assert.Empty(t.Manager.Transfers);
    }
}
