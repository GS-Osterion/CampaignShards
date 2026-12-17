// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Точка входа плагина по шаблону BaseBaroPlugin (SharedSource/Plugin.cs): общая часть сервера и клиента.
using Barotrauma;
using Barotrauma.Plugins;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

/// <summary>Заголовки сообщений плагина внутри шарда (ванильный IGameNetwork, CLAUDE.md EN7).</summary>
public enum NetworkHeaders
{
    /// <summary>Серверная часть -> клиенты шарда: состояние шарда для Heartbeat хоста.</summary>
    ShardStatus,

    /// <summary>Тело Transfer* между серверной частью и клиентом-хостом (туннель ★A, CLAUDE.md PE11); оба направления.</summary>
    ShardFrame,

    /// <summary>Сервер-источник -> игрок: перенос состоялся, переподключиться к шарду-цели (PE3, PE13).</summary>
    Reconnect,

    /// <summary>Игрок -> сервер: «перенеси моего персонажа в шард N». То, что позже сделает дверь PE7 (PE15).</summary>
    TransferRequest,

    /// <summary>Экономика (этап 4, KO29): сервер (Bank, репутация, сейв) <-> клиент-хост (журнал); оба направления.</summary>
    Economy,

    /// <summary>Сервер -> клиенты шарда: строка на экран терминала дальней связи (этап 5, SV9, J48).</summary>
    TerminalLine,

    /// <summary>Клиент -> сервер: «посчитай ответ на вызов рукопожатия»; сервер -> клиент: ответ (KO41, J59). Секрет — только у сервера.</summary>
    CampaignProof,

    /// <summary>Команды других шардов на карте (J72): клиент-хост -> сервер — все известные; сервер -> клиенты — видимые.</summary>
    Teams,

    /// <summary>Разделение (J86, SH47–SH48): игрок -> сервер — отметка «Остаться на станции» и выбор подлодки оставшихся.</summary>
    SplitMark,

    /// <summary>Сервер -> игрок: состояние разделения для окна мода (стоим ли на станции, кандидаты-подлодки, кто остаётся).</summary>
    SplitStatus,

    /// <summary>Сервер -> новый хост: кусок пакета сейва нового шарда (SH49, KO14).</summary>
    SplitSave,

    /// <summary>Новый хост -> сервер: пакет собран и записан (или нет).</summary>
    SplitAck,

    /// <summary>Сервер -> игрок другой стороны: твоя команда теперь в новом шарде у такого-то хоста (SH53).</summary>
    SplitLeave,

    /// <summary>Игрок -> сервер: «Уйти сейчас» в шард N (J90, PE30): на аванпосте посреди раунда, подобранное за раунд выпадает.</summary>
    TransferLeaveNow,

    /// <summary>Сервер -> игрок: его просьба переноса (уйдёт в конце раунда), можно ли «Уйти сейчас», боты в резерв (J90).</summary>
    TransferStatus,

    /// <summary>Игрок с правом ManageHires -> сервер: бот уйдёт в резерв экипажа шарда N на сейве источника (J90, PE33); 0 — отменить.</summary>
    TransferBotReserve,

    /// <summary>Сервер -> игрок: вещь общего хранилища раньше взял другой экипаж — у вас она пропала (SH62, J95).</summary>
    StorageLost,

    /// <summary>
    /// Клиент-хост -> свой сервер: «дай ключ канала прямого IP»; сервер -> только владельцу сервера: ключ (J104, KO63).
    /// Ключ выводится из секрета кампании (HKDF), секрет по сети не ходит.
    /// </summary>
    ChannelKey,

    /// <summary>Клиент-хост -> свой сервер: точки входа игроков других шардов из их Heartbeat (J104, PE38) — куда переносить.</summary>
    Joins,

    /// <summary>Сервер -> вошедший игрок: ваш персонаж в другом шарде — окно выбора (J105, PE39–PE41; ID9 — ванильное окно).</summary>
    ArrivalChoice,

    /// <summary>Игрок -> сервер: ответ на окно ArrivalChoice.</summary>
    ArrivalAnswer,

    /// <summary>
    /// Клиент-хост -> свой сервер: другие шарды кампании по Heartbeat их хостов — имя, игроки, локация (J109, PE48); сервер отдаёт
    /// их игрокам в TransferStatusNet.Shards. Так игрок видит и шард без публикации в списке серверов.
    /// </summary>
    ShardCards,
}

/// <summary>Отметка игрока (J86): Stay — «Остаться на станции»; Sub — подлодка оставшихся (пусто — не менять выбор).</summary>
[NetworkSerialize]
public readonly record struct SplitMarkNet(bool Stay, string Sub) : INetSerializableStruct;

/// <summary>
/// Состояние разделения игроку (J86): AtStation — шард на станции, откуда можно отплыть; Stay — его отметка; Sub — выбранная
/// подлодка оставшихся; Candidates и Stayers — строки через «\n» (подлодки кампании, кроме основной; отметившиеся).
/// </summary>
[NetworkSerialize]
public readonly record struct SplitStatusNet(bool AtStation, bool Stay, string Sub, string Candidates, string Stayers) : INetSerializableStruct;

/// <summary>Кусок пакета сейва нового шарда (SplitPackage.Encode, по SplitPackage.ChunkSize).</summary>
public readonly struct SplitSaveNet : INetSerializableStruct
{
    [NetworkSerialize]
    public uint Id { get; init; }

    [NetworkSerialize]
    public ushort Index { get; init; }

    [NetworkSerialize]
    public ushort Count { get; init; }

    [NetworkSerialize(ArrayMaxSize = SplitPackage.ChunkSize)]
    public byte[] Bytes { get; init; }
}

/// <summary>Новый хост получил пакет Id: Ok — сейв записан, Text — что не так или куда записан.</summary>
[NetworkSerialize]
public readonly record struct SplitAckNet(uint Id, bool Ok, string Text) : INetSerializableStruct;

/// <summary>Игроку другой стороны: новый шард Shard у хоста HostName; Endpoint — ванильная строка адреса (Endpoint.Parse), пусто — искать вручную.</summary>
[NetworkSerialize]
public readonly record struct SplitLeaveNet(string Endpoint, string HostName, ushort Shard, string SaveName) : INetSerializableStruct;

/// <summary>
/// Просьба об ответе на вызов и сам ответ (KO41): Id — номер просьбы у клиента, Nonce — вызов (в ответе пусто),
/// Mac — HMAC (в просьбе пусто; в ответе пусто — отказ).
/// </summary>
public readonly struct CampaignProofNet : INetSerializableStruct
{
    [NetworkSerialize]
    public uint Id { get; init; }

    [NetworkSerialize]
    public ulong Prover { get; init; }

    [NetworkSerialize]
    public ulong Verifier { get; init; }

    [NetworkSerialize(ArrayMaxSize = 64)]
    public byte[] Nonce { get; init; }

    [NetworkSerialize(ArrayMaxSize = 64)]
    public byte[] Mac { get; init; }
}

/// <summary>Вещь общего хранилища у вас пропала: её раньше взял другой экипаж (SH62, J95) — ванильное окно у игрока (ID9).</summary>
[NetworkSerialize]
public readonly record struct StorageLostNet(string ItemName) : INetSerializableStruct;

/// <summary>
/// Строка на экран терминала: ID предмета и текст ≤ 200. Ваниль не шлёт клиентам то, что терминал получил по signal_in
/// (клиенты считают провода сами, Terminal.cs:132), а строки от плагина есть только у сервера — их шлём сами (J48).
/// </summary>
[NetworkSerialize]
public readonly record struct TerminalLineNet(ushort ItemId, string Line) : INetSerializableStruct;

/// <summary>Кадр экономики: тело EconomyFrame (Coordinator/EconomyFrame.cs). Журнал в Loaded/Mirror — до мегабайт.</summary>
public readonly struct EconomyFrameNet : INetSerializableStruct
{
    [NetworkSerialize(ArrayMaxSize = 1 << 24)]
    public byte[] Payload { get; init; }
}

/// <summary>
/// Кадр Transfer* внутри шарда. Shard — от кого (к серверу) или кому, 0 = всем (к клиенту-хосту); Peer — SteamID хоста
/// шарда-отправителя. Порядок полей — по строкам атрибутов (ванильный OrderKey, INetSerializableStruct.cs:55).
/// </summary>
public readonly struct ShardFrameNet : INetSerializableStruct
{
    [NetworkSerialize]
    public ushort Shard { get; init; }

    [NetworkSerialize]
    public ulong Peer { get; init; }

    [NetworkSerialize]
    public byte Type { get; init; }

    /// <summary>Пакет ~1–3 КБ (тест: 1 КБ на образце); предел 1 МБ — с запасом на набитые контейнеры.</summary>
    [NetworkSerialize(ArrayMaxSize = 1 << 20)]
    public byte[] Payload { get; init; }
}

/// <summary>
/// Просьба игрока о переносе своего персонажа; чужого персонажа так не перенести — сервер берёт отправителя.
/// J90: посреди раунда — уйдёт перед сейвом конца раунда; между раундами — сразу; ToShard 0 — отменить просьбу.
/// </summary>
[NetworkSerialize]
public readonly record struct TransferRequestNet(ushort ToShard) : INetSerializableStruct;

/// <summary>
/// Состояние переноса игроку (J90): Pending — шард, куда он уйдёт в конце раунда (0 — просьбы нет); CanLeaveNow — можно
/// «Уйти сейчас» (аванпост, раунд идёт, живой персонаж); Reserve — боты в резерв других команд, строки «id\tимя\tшард»
/// через «\n»; Bots — боты экипажа, строки «id\tимя». J109 (PE48): Shards — другие шарды кампании для этого игрока
/// (ShardCard.Pack: Reachable — есть точка входа его вида связи); Answer — отказ сервера на последнюю просьбу игрока (пусто — нет).
/// </summary>
[NetworkSerialize]
public readonly record struct TransferStatusNet(ushort Pending, bool CanLeaveNow, string Reserve, string Bots, string Shards, string Answer) : INetSerializableStruct;

/// <summary>Бот (ванильный CharacterInfo.ID) — в резерв экипажа шарда ToShard на сейве источника (J90, PE33); ToShard 0 — отменить.</summary>
[NetworkSerialize]
public readonly record struct TransferBotNet(ushort BotId, ushort ToShard) : INetSerializableStruct;

/// <summary>Куда переподключиться: ванильная строка адреса (Endpoint.Parse) и имя сервера, как у ConnectCommand (EN48).</summary>
[NetworkSerialize]
public readonly record struct ReconnectNet(string Endpoint, string ServerName, ushort ToShard) : INetSerializableStruct;

/// <summary>
/// Состояние шарда, которое серверная часть отдаёт своему клиенту-хосту (docs/протокол.md п.1 ★A: Steam у сервера
/// в listen-режиме нет, EN18). Ванильная структура INetSerializableStruct — IGameNetwork сериализует её сам.
/// Campaign — отпечаток кампании шарда (KO39), 0 — кампании нет; секрета здесь нет.
/// J72 (SV17): LocationIndex — номер текущей локации в Map.Locations (-1 — нет кампании), Terminal — есть исправный
/// включённый терминал дальней связи (видимость команд на карте).
/// </summary>
[NetworkSerialize]
public readonly record struct ShardStatusNet(ushort ShardId, byte State, ushort Players, string Location, byte CpuPercent, ulong Campaign,
    int LocationIndex, bool Terminal, string Joins, string Name, string PlayerNames) : INetSerializableStruct
{
    /// <summary>Разделитель точек входа в <see cref="Joins"/> (J104): «STEAM_1:0:1;192.0.2.5:27015».</summary>
    public const char JoinSeparator = ';';

    public HeartbeatBody ToHeartbeat(ushort pingMs, uint uploadBytesPerSec) =>
        new(ShardId, (ShardState)State, Players, Location, CpuPercent, pingMs, uploadBytesPerSec, LocationIndex, Terminal)
        {
            Joins = (Joins ?? "").Split(JoinSeparator, StringSplitOptions.RemoveEmptyEntries),
            // J109 (PE48): имя сервера и игроки — строкой окна мода у игроков других шардов; имена — через перевод строки.
            Name = Name ?? "",
            PlayerNames = (PlayerNames ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(HeartbeatBody.MaxPlayerNames).ToArray(),
        };
}

/// <summary>Ключ канала прямого IP (J104): запрос — пустой, ответ — 32 байта; пустой ответ — отказ (не владелец, нет кампании).</summary>
public readonly struct ChannelKeyNet : INetSerializableStruct
{
    [NetworkSerialize(ArrayMaxSize = 64)]
    public byte[] Key { get; init; }
}

/// <summary>
/// Окно выбора при входе (J105, J106): найденные персонажи — Shards и Names (строки через перевод строки, SeekOffer.Pack). Local — имя
/// здешнего (пусто — здесь его нет: «Перенести / Новый»; иначе «Играть здешним / Поменять местами»). Error — код отказа
/// SeekRefusal прошлого выбора (пусто — первое окно), ErrorShard — чей. ByAddress — игрок без аккаунта, найдены по адресу.
/// J108: Swap — окно обмена; при Swap=false и непустом Local здесь уже есть временный (ванильный новый) персонаж — кнопка
/// «Остаться: <имя>» вместо «Новый персонаж» (Lenin40k, 15.12: «надо быть честным до конца»).
/// </summary>
[NetworkSerialize]
public readonly record struct ArrivalChoiceNet(string Shards, string Names, string Local, string Error, ushort ErrorShard, bool ByAddress, bool Swap) : INetSerializableStruct;

/// <summary>Ответ игрока (J105): Take — «Перенести» или «Поменять местами» персонажа из шарда Shard; иначе ванильный вход.</summary>
[NetworkSerialize]
public readonly record struct ArrivalAnswerNet(ushort Shard, bool Take) : INetSerializableStruct;

/// <summary>Точки входа других шардов (J104): тело JoinPoints.Encode.</summary>
public readonly struct JoinsNet : INetSerializableStruct
{
    [NetworkSerialize(ArrayMaxSize = 1 << 14)]
    public byte[] Payload { get; init; }
}

/// <summary>
/// Команды других шардов на карте кампании (J72, SV17): тело TeamSighting.Encode. Клиент-хост -> сервер: все известные
/// по Heartbeat; сервер -> клиенты шарда: только видимые (у обеих команд терминал).
/// </summary>
public readonly struct TeamsNet : INetSerializableStruct
{
    [NetworkSerialize(ArrayMaxSize = 1 << 16)]
    public byte[] Payload { get; init; }
}

public partial class Plugin : IBarotraumaPlugin
{
    public static readonly IDebugConsole DebugConsole = PluginServiceProvider.GetService<IDebugConsole>();
    public static readonly IGameNetwork GameNetwork = PluginServiceProvider.GetService<IGameNetwork>();
    public static readonly ISimpleHookService HookService = PluginServiceProvider.GetService<ISimpleHookService>();

    /// <summary>Метка строк лога — по ней их ищут в логе (docs/демо_этап2.md). Ваниль сама ставит её перед сообщением плагина: имя пакета.</summary>
    public const string LogTag = "[CampaignShards]";

    public static string ModVersion => typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Строка в консоль игры, та же строка в лог событий мода (подсистема log, J50) и в окно мода (J60).</summary>
    public static void Log(string message)
    {
        DebugConsole.NewMessage(message, Color.LightSkyBlue);
        Tm.Info("log", "text", ("msg", message));
        ModPanel.Remember(message);
    }

    public void Init()
    {
#if SERVER
        const string side = "server";
#else
        const string side = "client";
#endif
        // Телеметрия — первой: агенты регистрируют свои метрики при создании (J50, docs/испытания.md).
#if SERVER
        string telemetryName = "shard" + (ushort.TryParse(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_SHARD_ID"), out ushort sid) ? sid : 1);
#else
        const string telemetryName = "client";
#endif
        if (TelemetrySetup.Start(telemetryName, ModVersion) is { } sink)
        {
            // Предупреждения и ошибки событий — ещё и в консоль игры, чтобы их было видно без файла.
            sink.Mirror = (level, line) =>
            {
                if (level >= TmLevel.Warn) { DebugConsole.NewMessage("[tm] " + line[(line.IndexOf('\t') + 1)..].Replace('\t', ' '), level == TmLevel.Error ? Color.Red : Color.Orange); }
            };
        }
        Log($"plugin loaded ({side}), mod {ModVersion}, protocol {CoordinatorNode.ProtocolVersion}");
        GameNetwork.RegisterNetworkHeaders<NetworkHeaders>();
        InitProjectSpecific();
    }

    public partial void InitProjectSpecific();

    public partial void DisposeProjectSpecific();

    public void OnContentLoaded() { }

    public void Dispose()
    {
        DisposeProjectSpecific();
        Log("plugin unloaded");
        TelemetrySetup.Stop();
    }
}
