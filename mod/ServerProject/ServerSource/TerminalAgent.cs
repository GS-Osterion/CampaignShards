// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Терминал дальней связи на сервере шарда (этап 5; CLAUDE.md SV2, SV8, SV9, EN125–EN129; ИЗМЕНЕНИЯ J48).
//   набрали строку на терминале — ваниль сама показала её и выдала на signal_out (Terminal.cs, сервер :36); мы видим это по
//   Connection.LastSentSignal (публичное, Connection.cs:66) — без Harmony, опросом раз в тик, как экономика (ID2, J45);
//   внутри шарда — ванильный WifiComponent: TransmitSignal для ванильных приёмников и CanTransmit (канал, команда, радиус,
//   глушение) для других терминалов дальней связи (SV8);
//   между шардами — кадр TerminalOut хосту журнала -> операция Text -> другие шарды; оттуда TerminalIn -> ящик -> экран
//   всех терминалов той же частоты; клиентам — кадр TerminalLine (ванильный Terminal не шлёт им строки signal_in).
// J72 (SV16, SV17): выключенный (входы toggle/set_state -> ванильный CustomInterface.IsEnabled) не шлёт, не показывает и не
//   даёт видимости; строки другого шарда ждут в ящике, пока терминал частоты не включат (почта SV7). Строка экрана — и в
//   ванильные гарнитуры экипажа: WifiComponent.TransmitSignal с LinkToChat (WifiComponent.cs:283) — ваниль сама шлёт чат «Радио».
// Q56: что уже показано — номерами операций в сейве кампании (TerminalShown) рядом с экраном терминала; после загрузки
//   хост журнала пересылает последние строки, здесь отсеивается показанное по сейву и уже ждущее — ни повтора, ни потери.
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class TerminalAgent
{
    private static readonly TimeSpan ScanPeriod = TimeSpan.FromSeconds(1);

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<Item, string?> lastOut = new();
    private readonly Dictionary<Item, bool> lastEnabled = new();
    private List<Item> terminals = new();
    private TimeSpan nextScan;

    /// <summary>Строки от других шардов, ещё не показанные (почта SV7, задержка SV6 — TerminalInbox.Delay).</summary>
    public TerminalInbox Inbox { get; } = new();

    /// <summary>Строки других шардов, уже показанные в этом шарде, — по сейву кампании (Q56).</summary>
    public TerminalShown ShownLines { get; private set; } = new();

    /// <summary>CampaignLoad: показанное — из сейва; ждавшее в памяти — сбросить, хост журнала пришлёт заново (Q56).</summary>
    public void OnCampaignLoad(XElement? modeElement)
    {
        ShownLines = TerminalShown.FromSave(modeElement);
        Inbox.Clear();
        Plugin.Log($"terminal: {ShownLines.Count} line(s) of other shards already shown by the save{(modeElement?.Element(TerminalShown.XmlName) is null && modeElement is not null ? " (save before Q56: lines of its journal)" : "")}");
    }

    /// <summary>CampaignSave: показанное — в сейв вместе с экранами терминалов (Q56).</summary>
    public void OnCampaignSave(XElement modeElement)
    {
        modeElement.Element(TerminalShown.XmlName)?.Remove();
        modeElement.Add(ShownLines.ToXml());
    }

    /// <summary>Куда идут кадры к хосту журнала — тот же путь, что у экономики (EconomyAgent.SendToHost).</summary>
    public Action<EconomyFrame> ToHost { get; set; } = _ => { };

    /// <summary>Строка показана на терминале (предмет, строка) — для лога и самотеста.</summary>
    public event Action<Item, string>? Shown;

    public IReadOnlyList<Item> Terminals => terminals;

    /// <summary>Строка ушла в эфир ванильным WifiComponent (гарнитуры, ванильные приёмники): предмет, строка — для самотеста.</summary>
    public event Action<Item, string>? Radioed;

    /// <summary>
    /// У команды шарда есть исправный включённый терминал дальней связи (LongRangeTerminal.Working) — для видимости на карте (SV17).
    /// Между раундами предметов нет — держится значение конца раунда.
    /// </summary>
    public bool HasWorking { get; private set; }

    /// <summary>Кадр от хоста журнала: строка другого шарда.</summary>
    public void OnHostFrame(EconomyFrame f)
    {
        if (f.Kind != EconomyKind.TerminalIn) { return; }
        ushort channel = TerminalText.ClampChannel((int)f.Amount);
        string id = f.Xml ?? "";
        if (!Inbox.Offer((ushort)f.Round, channel, f.Text, clock.Elapsed, id, ShownLines))
        {
            // Хост пересылает последние строки после загрузки (Q56): эта уже на экране по сейву или уже ждёт.
            Tm.Dbg("terminal", "line.known", ("from", f.Round), ("channel", channel), ("op", id));
            return;
        }
        Plugin.Log($"terminal: line from shard {f.Round} on channel {channel} queued ({Inbox.Count} waiting)");
        // Нет терминала этой частоты в шарде (или раунд не идёт) — строка ждёт как почта (SV7).
        bool mail = GameMain.GameSession?.IsRunning != true || !terminals.Any(t => Listening(t, channel));
        Tm.Info("terminal", mail ? "mail.queued" : "queued", ("from", f.Round), ("channel", channel), ("chars", f.Text.Length), ("inbox", Inbox.Count));
    }

    public void Update()
    {
        if (GameMain.GameSession?.IsRunning != true)
        {
            // Между раундами предметов нет — строки ждут в ящике.
            terminals.Clear();
            lastOut.Clear();
            lastEnabled.Clear();
            return;
        }
        TimeSpan now = clock.Elapsed;
        if (now >= nextScan)
        {
            nextScan = now + ScanPeriod;
            Rescan();
        }
        foreach (var item in terminals)
        {
            if (item.Removed || LongRangeTerminal.Conn(item, "signal_out") is not { } output) { continue; }
            var signal = output.LastSentSignal;
            // Каждая набранная строка — новая строка-объект (ReadString): сравнение по ссылке ловит и повтор того же текста.
            if (signal.value is null || ReferenceEquals(signal.value, lastOut.GetValueOrDefault(item))) { continue; }
            lastOut[item] = signal.value;
            // Сигнал набран на этом терминале (source = он сам); принятое его WifiComponent от других — source чужой.
            if (signal.source == item) { OnTyped(item, signal.value); }
        }
        if (Inbox.Count > 0)
        {
            foreach (var line in Inbox.TakeDue(now, ch => terminals.Any(t => Listening(t, ch))))
            {
                var pieces = line.Display(ServerJoins.Cards.FirstOrDefault(c => c.Shard == line.FromShard)?.Name);
                int n = 0;
                var on = terminals.Where(t => Listening(t, line.Channel)).ToList();
                foreach (var t in on) { Show(t, pieces); n++; }
                // В гарнитуры — от одного терминала частоты: иначе гарнитура получила бы строку столько раз, сколько терминалов.
                Radio(on[0], pieces, sender: null);
                ShownLines.Add(line.Channel, line.Id);
                Plugin.Log($"terminal: line from shard {line.FromShard} shown on {n} terminal(s), channel {line.Channel}");
                double waitMs = (now - line.Due).TotalMilliseconds;
                Tm.Info("terminal", "delivered", ("from", line.FromShard), ("channel", line.Channel), ("terminals", n), ("wait_ms", waitMs), ("inbox", Inbox.Count));
                Tm.Observe("term.wait_ms", waitMs);
            }
        }
    }

    private void Rescan()
    {
        var found = Item.ItemList.Where(LongRangeTerminal.Is).ToList();
        foreach (var item in found.Where(i => !lastOut.ContainsKey(i)))
        {
            // Новый на глазах терминал: его прошлый signal_out (из загрузки, до нас) не пересылать.
            lastOut[item] = LongRangeTerminal.Conn(item, "signal_out")?.LastSentSignal.value;
        }
        foreach (var gone in lastOut.Keys.Where(i => i.Removed).ToList()) { lastOut.Remove(gone); lastEnabled.Remove(gone); }
        terminals = found;
        foreach (var item in found)
        {
            bool enabled = LongRangeTerminal.Enabled(item);
            if (lastEnabled.TryGetValue(item, out bool was) && was != enabled)
            {
                Show(item, [enabled ? TerminalOn : TerminalOff]);
                Plugin.Log($"terminal: {item.ID} switched {(enabled ? "on" : "off")} (channel {LongRangeTerminal.Channel(item)})");
                Tm.Info("terminal", enabled ? "on" : "off", ("terminal", item.ID), ("channel", LongRangeTerminal.Channel(item)));
            }
            lastEnabled[item] = enabled;
        }
        bool working = found.Any(LongRangeTerminal.Working);
        if (working != HasWorking)
        {
            Plugin.Log($"terminal: crew {(working ? "has" : "has no")} working long-range terminal (map visibility {(working ? "on" : "off")})");
            HasWorking = working;
        }
    }

    /// <summary>Терминал показывает строки частоты: есть, этой частоты, включён (J72).</summary>
    private static bool Listening(Item t, int channel) => !t.Removed && LongRangeTerminal.Channel(t) == channel && LongRangeTerminal.Enabled(t);

    private void OnTyped(Item item, string text)
    {
        var wifi = item.GetComponent<WifiComponent>();
        if (wifi is null) { return; }
        // Кто набрал: ванильный сервер знает клиента, но наружу не отдаёт — берём того, кто стоит у этого терминала.
        Character? who = Character.CharacterList.FirstOrDefault(c => !c.Removed && (c.SelectedItem == item || c.SelectedSecondaryItem == item));
        string name = TerminalText.ClampName(who?.Name ?? "?");
        text = TerminalText.ClampText(text);
        if (text.Length == 0) { return; }
        if (!LongRangeTerminal.Enabled(item))
        {
            // Выключен (J72): ваниль уже показала набранное на его экране, дальше строка не идёт.
            Show(item, [TerminalNotSent]);
            Plugin.Log($"terminal: {item.ID} is off, line of {text.Length} chars not sent");
            Tm.Info("terminal", "off.dropped", ("terminal", item.ID), ("chars", text.Length));
            return;
        }

        // Внутри шарда — ванильный WifiComponent (SV8, SV12): ванильные приёмники канала и гарнитуры (LinkToChat) получают
        // строку экрана «Имя: текст» (J72: прежде — голый текст; в чате гарнитуры без имени не понять, кто пишет).
        var local = TerminalText.Format(0, name, text);
        Radio(item, local, who);
        int n = 0;
        foreach (var other in terminals)
        {
            if (other == item || !LongRangeTerminal.Enabled(other) || other.GetComponent<WifiComponent>() is not { } ow || !ow.CanTransmit(wifi)) { continue; }
            Show(other, local);
            n++;
        }
        // Между шардами — операция журнала (SV9).
        ToHost(new EconomyFrame(EconomyKind.TerminalOut, wifi.Channel, Text: TerminalText.Pack(name, text)));
        Plugin.Log($"terminal: {name} on channel {wifi.Channel}: {text.Length} chars -> {n} local terminal(s) and the other shards");
        Tm.Info("terminal", "sent", ("channel", wifi.Channel), ("chars", text.Length), ("local", n), ("terminal", item.ID));
        Tm.Count("term.sent_s");

    }

    /// <summary>Строки — в эфир ванильным WifiComponent предмета: ванильные приёмники канала и чат гарнитур (LinkToChat).</summary>
    private void Radio(Item item, IReadOnlyList<string> pieces, Character? sender)
    {
        if (item.GetComponent<WifiComponent>() is not { } wifi) { return; }
        foreach (string piece in pieces)
        {
            wifi.TransmitSignal(LongRangeTerminal.MakeSignal(piece, item, sender), sentFromChat: false);
            Radioed?.Invoke(item, piece);
        }
    }

    // J110: служебные строки терминала — ключи текстов мода: ванильный клиент показывает строку терминала через
    // TextManager.Get(строка).Fallback(строка) (gh:Barotrauma/BarotraumaClient/ClientSource/Items/Components/Signal/Terminal.cs:124),
    // так каждый игрок видит их на своём языке; у клиента без текстов мода — сам ключ.
    public const string TerminalOn = "campaignshards.terminal.on";
    public const string TerminalOff = "campaignshards.terminal.off";
    public const string TerminalNotSent = "campaignshards.terminal.notsent";

    private void Show(Item item, IReadOnlyList<string> pieces)
    {
        foreach (string piece in pieces)
        {
            if (!LongRangeTerminal.Show(item, piece)) { continue; }
            Plugin.GameNetwork.Broadcast(NetworkHeaders.TerminalLine, new TerminalLineNet(item.ID, piece));
            Shown?.Invoke(item, piece);
        }
    }
}
