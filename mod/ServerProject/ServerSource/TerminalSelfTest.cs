// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Живой самотест терминала дальней связи без клиента и без окон (этап 5; CLAUDE.md SV8, SV9; ИЗМЕНЕНИЯ J48). Включается
// CAMPAIGNSHARDS_TERMINAL=1 (ставит tools/ShardLauncher --terminal). Узел координатора и журнал — прямо в сервере, связь
// шардов — файловая шина (SelfTestNet: шина или Lidgren, как самотест экономики); игра настоящая: песочница, ванильные Terminal и WifiComponent.
//   шард 1: терминалы A и B на частоте 1234 рядом, оператор у A набирает короткую и длинную (270 символов, уйдёт 200) строки —
//           как ванильный Terminal после ввода игрока: строка на signal_out (Terminal.cs сервер :36; сам ввод клиента заменён);
//           ждёт: B показал строку ванильной связью шарда без метки шарда; на A нет эха «[имя сервера шарда 1]».
//   шард 2: терминалы C (1234) и D (4321); ждёт: C показал «[имя сервера шарда 1] оператор: …» и длинную строку кусками ≤ 200, D — ничего.
// J72 (SV16, SV17) — дальше, по шагам:
//   видимость: Heartbeat несёт флаг терминала и номер локации (песочница: 100 + шард); TeamsAgent каждого шарда видит другой.
//   гарнитура: строка ушла в эфир (Radioed) от A (своя) и от C (чужая); ванильная гарнитура канала 1234 у C — в GetReceiversInRange.
//   шард 2 выключает C входом set_state «0» и D входом toggle — ванильный сигнал в разъём, как провод: своя видимость пропала сразу.
//   шард 1 видит по Heartbeat, что у шарда 2 терминала нет: видимость пропала; набирает строку «после выкл C» (ляжет в ящик
//   шарда 2), затем выключает A и набирает «при выкл A»: на B её нет, на A — «не отправлено» (ключ TerminalAgent.TerminalNotSent); включает A.
//   шард 2: «после выкл C» ждёт в ящике, на C её нет; включает C — строка показана (почта SV7); «при выкл A» не пришла.
//   «terminal selftest PASS» у каждого шарда — успех.
using System.Diagnostics;
using Barotrauma;
using Barotrauma.Items.Components;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

internal sealed class TerminalSelfTest
{
    public const int Channel = 1234;
    public const int OtherChannel = 4321;
    public const string Operator = "Selftest Operator";
    public const string Short = "hello from shard 1";
    public const string AfterOff = "after C is off";
    public const string WhileOff = "typed while A is off";
    /// <summary>270 символов: уходит обрезанным до ванильного предела 200 (до word30), на экране — кусками ≤ 200.</summary>
    public static readonly string Long = string.Join(' ', Enumerable.Range(1, 40).Select(i => $"word{i}"));
    private static readonly string Sent = TerminalText.ClampText(Long);

    /// <summary>Номер «локации» шарда в песочнице (кампании нет): проверяет, что номер доходит Heartbeat до соседа.</summary>
    private static int FakeLocation(ushort shard) => 100 + shard;

    private readonly TerminalAgent terminal;
    private readonly TeamsAgent teams;
    private readonly ushort shard;
    private readonly CoordinatorNode node;
    private readonly SelfTestNet net;
    private readonly LedgerService ledger;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<(Item Item, string Line)> shown = new();
    private readonly List<(Item Item, string Line)> radioed = new();
    private readonly List<string> errors = new();
    private TimeSpan nextStartTry = TimeSpan.FromSeconds(3);
    private TimeSpan? roundSeenAt, typedAt, stepAt;
    private Item? a, b, c, d, headset;
    private Character? op;
    private bool done, longTyped;
    private int step;

    public TerminalSelfTest(EconomyAgent economy, TerminalAgent terminal, TeamsAgent teams, ushort shard, string bus)
    {
        this.terminal = terminal;
        this.teams = teams;
        this.shard = shard;
        ulong epoch = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hello = new HelloBody(GameMain.Version.ToString(), Plugin.ModVersion, "selftest", [], NodeRole.ShardHost, shard);
        if (Tm.Sink is { } sink) { sink.Node = "p" + FileBusLink.PeerOf(shard); }
        node = new CoordinatorNode(new NodeConfig { Proof = (net = new SelfTestNet(bus, shard, clock)).Proof, Self = hello, SeqEpoch = epoch }, net.Transport, Plugin.Log)
        {
            // Как у клиента-хоста: ShardStatus сервера -> Heartbeat (J72: номер локации и флаг терминала).
            HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, "selftest", 0, 0, 0, FakeLocation(shard), terminal.HasWorking),
        };
        ledger = new LedgerService(node, epoch, Plugin.Log) { IsHot = () => true };
        var host = new EconomyHost(ledger, economy.OnHostFrame, Plugin.Log);
        economy.ToHost = host.OnFrame;
        terminal.Shown += (item, line) => shown.Add((item, line));
        terminal.Radioed += (item, line) => radioed.Add((item, line));
        if (shard != 1) { net.Connect(node, 1); }
        Plugin.Log($"terminal selftest: shard {shard}, node {node.Id} {net.Describe}");
    }

    public void Update()
    {
        node.Tick(clock.Elapsed);
        ledger.Tick(clock.Elapsed);
        // Как клиент-хост (ClientCoordinator.SendTeams): что узел знает о других шардах — серверной части.
        teams.SetKnown(TeamSighting.FromPeers(node.Peers.Values, shard));
        if (done || GameMain.Server is null) { return; }
        TimeSpan now = clock.Elapsed;
        if (now > TimeSpan.FromSeconds(240)) { Fail($"timeout at step {step}"); return; }
        if (GameMain.GameSession?.IsRunning != true)
        {
            if (now >= nextStartTry)
            {
                nextStartTry = now + TimeSpan.FromSeconds(5);
                GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.Sandbox.Identifier;
                Plugin.Log($"terminal selftest: start round -> {GameMain.Server.TryStartGame()}");
            }
            return;
        }
        roundSeenAt ??= now;
        if (now - roundSeenAt < TimeSpan.FromSeconds(3)) { return; }
        try
        {
            if (shard == 1) { Shard1(now); } else { Shard2(now); }
        }
        catch (Exception e)
        {
            Fail(e.ToString());
        }
    }

    private void Shard1(TimeSpan now)
    {
        if (a is null)
        {
            a = Spawn(Channel);
            b = Spawn(Channel);
            op = Character.Create(new CharacterInfo(CharacterPrefab.HumanSpeciesName, Operator), a.WorldPosition, Operator, isRemotePlayer: false, hasAi: false);
            op.TeamID = CharacterTeamType.Team1;
            Plugin.Log($"terminal selftest: terminals {a.ID}, {b.ID} on channel {Channel}, operator {op.Name}");
            return;
        }
        // Ждать: агент увидел терминалы (скан раз в секунду) и журнал догнан — иначе строка ляжет в очередь KO15 (тоже дойдёт, но дольше).
        if (typedAt is null)
        {
            if (terminal.Terminals.Count < 2 || !ledger.CaughtUp || node.Peers.Values.All(p => p.Status != PeerStatus.Ready)) { return; }
            Type(a, Short);
            typedAt = now;
            return;
        }
        if (now - typedAt.Value < TimeSpan.FromSeconds(1)) { return; }
        if (!longTyped)
        {
            longTyped = true;
            Type(a!, Long);
            typedAt = now;
            return;
        }
        switch (step)
        {
            case 0:
                if (now - typedAt.Value < TimeSpan.FromSeconds(5)) { return; }
                string localShort = TerminalText.Format(0, Operator, Short).Single();
                if (!shown.Any(s => s.Item == b && s.Line == localShort)) { errors.Add($"terminal B did not show \"{localShort}\""); }
                if (LongRangeTerminal.LastLine(b!) is var lastB && lastB != TerminalText.Format(0, Operator, Sent)[^1]) { errors.Add($"terminal B last line \"{lastB}\""); }
                if (shown.Any(s => s.Line.Contains("word31"))) { errors.Add("text over 200 chars was not clamped"); }
                if (shown.Any(s => s.Item == a)) { errors.Add("echo: terminal A got its own line back"); }
                if (!radioed.Any(r => r.Item == a && r.Line == localShort)) { errors.Add("own line did not go on the air (headsets) from A"); }
                Plugin.Log($"terminal selftest: text ok so far ({errors.Count} error(s)); B shows {shown.Count(s => s.Item == b)} line(s)");
                Next(now);
                return;
            case 1:
                // Обе команды с терминалом — шард 2 виден, с его номером локации.
                if (!teams.Visible.Any(t => t.Shard == 2 && t.LocationIndex == FakeLocation(2))) { return; }
                Plugin.Log($"terminal selftest: shard 2 visible while both crews have terminals: {string.Join(", ", teams.Visible.Select(t => t.Line))}");
                Next(now);
                return;
            case 2:
                // Шард 2 выключил свои терминалы: по Heartbeat у него терминала нет — его не видно.
                if (!teams.Known.Any(t => t.Shard == 2 && !t.Terminal)) { return; }
                if (teams.Visible.Any(t => t.Shard == 2)) { return; }   // Update агента — в том же шаге игры, дождаться
                Plugin.Log("terminal selftest: shard 2 has no terminal now — not visible");
                Type(a!, AfterOff);
                Next(now);
                return;
            case 3:
                if (now - stepAt!.Value < TimeSpan.FromSeconds(1)) { return; }
                SetState(a!, "set_state", "0");
                Next(now);
                return;
            case 4:
                if (now - stepAt!.Value < TimeSpan.FromSeconds(2)) { return; }   // скан агента раз в секунду увидел «выкл»
                if (LongRangeTerminal.Enabled(a!)) { errors.Add("set_state 0 did not switch A off"); }
                Type(a!, WhileOff);
                Next(now);
                return;
            case 5:
                if (now - stepAt!.Value < TimeSpan.FromSeconds(3)) { return; }
                if (shown.Any(s => s.Item == b && s.Line.Contains(WhileOff))) { errors.Add("terminal B showed a line typed on A while A was off"); }
                if (!shown.Any(s => s.Item == a && s.Line == TerminalAgent.TerminalNotSent)) { errors.Add("A did not say the line was not sent"); }
                if (radioed.Any(r => r.Line.Contains(WhileOff))) { errors.Add("a line typed on A while off went on the air"); }
                SetState(a!, "set_state", "1");
                Finish($"B shows {shown.Count(s => s.Item == b)} line(s); A off/on ok");
                return;
        }
    }

    private void Shard2(TimeSpan now)
    {
        if (c is null)
        {
            c = Spawn(Channel);
            d = Spawn(OtherChannel);
            // Ванильная гарнитура той же частоты рядом с C — проверка, что строка C дойдёт в чат гарнитуры (LinkToChat).
            headset = Spawn(Channel, "headset");
            Plugin.Log($"terminal selftest: terminal {c.ID} on channel {Channel}, {d.ID} on channel {OtherChannel}, headset {headset.ID}");
            return;
        }
        string? from1 = ServerJoins.Cards.FirstOrDefault(x => x.Shard == 1)?.Name;   // J110: метка строки — имя сервера шарда 1
        var expectShort = TerminalText.Format(1, Operator, Short, from1);
        var expectLong = TerminalText.Format(1, Operator, Sent, from1);
        var onC = shown.Where(s => s.Item == c).Select(s => s.Line).ToList();
        switch (step)
        {
            case 0:
                if (!expectLong.All(onC.Contains)) { return; }   // ждём, пока дойдёт всё; таймаут — провал
                if (!onC.Contains(expectShort.Single())) { errors.Add($"terminal C lacks \"{expectShort.Single()}\""); }
                if (expectLong.Count < 2 || expectLong.Any(l => l.Length > TerminalText.MaxText)) { errors.Add($"long line split into {expectLong.Count} piece(s)"); }
                if (shown.Any(s => s.Item == d)) { errors.Add("terminal D (other channel) got a line"); }
                if (LongRangeTerminal.LastLine(c) != expectLong[^1]) { errors.Add($"terminal C screen ends with \"{LongRangeTerminal.LastLine(c)}\""); }
                if (!radioed.Any(r => r.Item == c && r.Line == expectShort.Single())) { errors.Add("line from shard 1 did not go on the air from C"); }
                var hw = headset!.GetComponent<WifiComponent>()!;
                if (!hw.LinkToChat || !c.GetComponent<WifiComponent>()!.GetReceiversInRange().Contains(hw)) { errors.Add("vanilla headset on the channel is not a receiver of C"); }
                Plugin.Log($"terminal selftest: C shows {onC.Count} line(s): {string.Join(" | ", onC)}; D shows {shown.Count(s => s.Item == d)}; on the air from C {radioed.Count(r => r.Item == c)}");
                Next(now);
                return;
            case 1:
                if (!teams.Visible.Any(t => t.Shard == 1 && t.LocationIndex == FakeLocation(1))) { return; }
                Plugin.Log($"terminal selftest: shard 1 visible while both crews have terminals: {string.Join(", ", teams.Visible.Select(t => t.Line))}");
                Next(now);
                return;
            case 2:
                // Дать шарду 1 увидеть нас (Heartbeat раз в 5 с) до выключения — иначе его шаг «видно» не наступит.
                if (now - stepAt!.Value < TimeSpan.FromSeconds(12)) { return; }
                SetState(c, "set_state", "0");
                SetState(d!, "toggle", "1");
                Next(now);
                return;
            case 3:
                if (now - stepAt!.Value < TimeSpan.FromSeconds(2)) { return; }
                if (LongRangeTerminal.Enabled(c) || LongRangeTerminal.Enabled(d!)) { errors.Add("set_state 0 / toggle did not switch C / D off"); }
                if (terminal.HasWorking) { errors.Add("crew still counted as having a terminal"); }
                if (teams.Visible.Count > 0) { errors.Add("shard 1 still visible with own terminals off"); }
                Plugin.Log($"terminal selftest: C and D off — own visibility {teams.Visible.Count}");
                Next(now);
                return;
            case 4:
                // «после выкл C» от шарда 1 — ждёт в ящике, на C её нет.
                if (terminal.Inbox.Count == 0) { return; }
                Next(now);
                return;
            case 5:
                if (now - stepAt!.Value < TimeSpan.FromSeconds(3)) { return; }
                if (onC.Any(l => l.Contains(AfterOff))) { errors.Add("terminal C showed a line while off"); }
                SetState(c, "set_state", "1");
                Next(now);
                return;
            case 6:
                if (!onC.Any(l => l.Contains(AfterOff))) { return; }
                Plugin.Log("terminal selftest: C on again — the line that waited is shown (mail)");
                Next(now);
                return;
            case 7:
                if (now - stepAt!.Value < TimeSpan.FromSeconds(5)) { return; }
                if (onC.Any(l => l.Contains(WhileOff))) { errors.Add("line typed on A while A was off reached shard 2"); }
                Finish($"C shows {onC.Count} line(s); D shows {shown.Count(s => s.Item == d)}; off/on ok");
                return;
        }
    }

    private void Next(TimeSpan now)
    {
        step++;
        stepAt = now;
    }

    /// <summary>Как ванильный Terminal после ввода игрока: оператор у терминала, строка на signal_out.</summary>
    private void Type(Item item, string text)
    {
        op!.SelectedItem = item;
        item.SendSignal(text, "signal_out");
        Plugin.Log($"terminal selftest: typed on {item.ID}: {(text.Length > 40 ? text.Length + " chars" : "\"" + text + "\"")}");
    }

    /// <summary>Ванильный сигнал во вход предмета — то, что сделал бы провод (Connection.SendSignalIntoConnection, Connection.cs:372).</summary>
    private static void SetState(Item item, string input, string value)
    {
        var conn = LongRangeTerminal.Conn(item, input) ?? throw new InvalidOperationException($"no input {input} on {item.ID}");
        Connection.SendSignalIntoConnection(LongRangeTerminal.MakeSignal(value, null), conn);
        Plugin.Log($"terminal selftest: {input} \"{value}\" into {item.ID} -> enabled={LongRangeTerminal.Enabled(item)}");
    }

    /// <summary>Предмет у точки появления экипажа основной подлодки, частота — ванильным свойством Channel.</summary>
    private static Item Spawn(int channel, string identifier = "longrangeterminal")
    {
        var prefab = ItemPrefab.Find(null, identifier.ToIdentifier()) ?? throw new InvalidOperationException($"no item prefab {identifier}");
        Submarine? sub = Submarine.MainSub;
        Vector2 at = sub is null ? Vector2.Zero : WayPoint.WayPointList.FirstOrDefault(w => w.Submarine == sub && w.SpawnType == SpawnType.Human)?.WorldPosition ?? sub.WorldPosition;
        var item = new Item(prefab, at, sub);
        item.GetComponent<WifiComponent>()!.Channel = channel;
        return item;
    }

    private void Finish(string summary)
    {
        if (errors.Count == 0) { Plugin.Log($"terminal selftest PASS: shard {shard}: {summary}"); done = true; }
        else { Fail(string.Join("; ", errors) + " | " + summary); }
    }

    private void Fail(string why)
    {
        Plugin.Log($"terminal selftest FAIL: shard {shard}: {why}");
        done = true;
    }
}
