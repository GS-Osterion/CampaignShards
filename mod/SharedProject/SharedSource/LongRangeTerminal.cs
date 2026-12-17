// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Терминал дальней связи в игре — общее для сервера и клиента (этап 5; CLAUDE.md SV1–SV9, EN125–EN129; ИЗМЕНЕНИЯ J48).
// Предмет — Content/Items/longrangeterminal.xml: ванильные Terminal + WifiComponent на ванильных ассетах. Своего компонента нет:
// ванильный Terminal недоступен плагину по типу (internal), поэтому берём его как ItemComponent и шлём ему ванильный
// signal_in через публичный ReceiveSignal — ровно то, что сделал бы провод (Terminal.cs:132).
// J72: вкл/выкл — ванильный CustomInterface (входы toggle, set_state); выключенный не шлёт, не принимает и не даёт видимости.
using Barotrauma;
using Barotrauma.Items.Components;

namespace CampaignShards;

internal static class LongRangeTerminal
{
    /// <summary>Идентификатор предмета (Content/Items/longrangeterminal.xml).</summary>
    public static readonly Identifier Id = "longrangeterminal".ToIdentifier();

    public static bool Is(Item item) => !item.Removed && item.Prefab.Identifier == Id;

    public static Connection? Conn(Item item, string name) => item.Connections?.FirstOrDefault(c => c.Name == name);

    /// <summary>Ванильный Terminal предмета; тип internal (gh:Barotrauma/BarotraumaShared/SharedSource/Items/Components/Signal/Terminal.cs:29) — по имени типа.</summary>
    public static ItemComponent? Terminal(Item item) => item.Components.FirstOrDefault(c => c.GetType().Name == "Terminal");

    /// <summary>Частота = канал ванильного WifiComponent (SV3); нет компонента — null.</summary>
    public static int? Channel(Item item) => item.GetComponent<WifiComponent>()?.Channel;

    private static readonly Identifier IsEnabledProp = "IsEnabled".ToIdentifier();

    /// <summary>
    /// Вкл/выкл (J72): ванильный CustomInterface предмета без элементов — его IsEnabled меняют ванильные входы toggle и set_state
    /// (gh:Barotrauma/BarotraumaShared/SharedSource/Items/Components/Signal/CustomInterface.cs:476) и хранит сейв.
    /// Тип internal — свойство берём ванильным SerializableProperties. Нет компонента (старый предмет) — включён.
    /// </summary>
    public static bool Enabled(Item item)
    {
        var ci = item.Components.FirstOrDefault(c => c.GetType().Name == "CustomInterface");
        return ci is null || !ci.SerializableProperties.TryGetValue(IsEnabledProp, out var p) || p.GetValue(ci) is not false;
    }

    /// <summary>
    /// Исправный включённый терминал, поставленный в мире (не в инвентаре и не в ящике): даёт команде видимость на карте (J72, SV17).
    /// </summary>
    public static bool Working(Item item) => !item.Removed && item.Condition > 0 && item.ParentInventory is null && Enabled(item);

    /// <summary>
    /// Ванильный сигнал: конструктор Signal internal (Signal.cs:15), поля публичные — собираем из default.
    /// strength 1 — как у нового сигнала в ванили.
    /// </summary>
    public static Signal MakeSignal(string value, Item? source, Character? sender = null)
    {
        var s = default(Signal);
        s.value = value;
        s.source = source;
        s.sender = sender;
        s.strength = 1f;
        return s;
    }

    /// <summary>Показать строку на экране: ванильный signal_in терминала (на сервере — в историю, она уходит в сейв и новым игрокам).</summary>
    public static bool Show(Item item, string line)
    {
        if (Terminal(item) is not { } terminal || Conn(item, "signal_in") is not { } input) { return false; }
        terminal.ReceiveSignal(MakeSignal(line, item), input);
        return true;
    }

    /// <summary>Последняя строка экрана — публичное свойство ванильного Terminal.ShowMessage (Terminal.cs:59); для самотеста.</summary>
    public static string LastLine(Item item) =>
        Terminal(item) is { } t ? t.GetType().GetProperty("ShowMessage")?.GetValue(t) as string ?? "" : "";
}
