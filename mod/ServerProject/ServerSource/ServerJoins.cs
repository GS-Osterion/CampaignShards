// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Точки входа игроков (ИЗМЕНЕНИЯ J104, CLAUDE.md PE38) и ключ канала прямого IP клиенту-хосту (KO63) — серверная часть.
// Сервер шарда бывает ванильно одного вида (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/GameServer.cs:212–220):
// P2P (хост-игрок со Steam: игроки входят через Steam relay по SteamID хоста) или Lidgren (выделенный сервер или хост без
// Steam: игроки входят по «ip:порт»). Свои точки входа — в ShardStatus (-> Heartbeat хоста); чужие — от клиента-хоста.
using System.Net;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal static class ServerJoins
{
    private static Dictionary<ushort, IReadOnlyList<string>> others = new();

    /// <summary>Точки входа этого шарда: SteamID хоста P2P; иначе IPv4 сетевых карт с портом игры (CAMPAIGNSHARDS_JOIN_ANNOUNCE — свои).</summary>
    public static List<string> Own()
    {
        if (GameMain.Server is not { } server) { return []; }
        if (server.OwnerConnection is P2PConnection owner) { return [owner.Endpoint.StringRepresentation]; }
        if (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_JOIN_ANNOUNCE") is { Length: > 0 } announce)
        {
            return announce.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }
        if (DateTime.UtcNow >= lanUntil) { lan = LidgrenChannel.LanAddresses(); lanUntil = DateTime.UtcNow.AddMinutes(1); }
        return JoinPoints.DirectJoins(lan, server.Port);
    }

    private static List<IPAddress> lan = [];
    private static DateTime lanUntil;

    /// <summary>
    /// Точка входа нового шарда при разделении (SH53): новый хост со Steam ванильно поднимет P2P-сервер — его SteamID;
    /// без Steam — Lidgren-сервер на порту по умолчанию (NetConfig.DefaultPort, gh:Barotrauma/BarotraumaShared/SharedSource/
    /// Networking/NetConfig.cs:8) по его адресу здесь. Пусто — не знаем (игрок войдёт сам).
    /// </summary>
    public static string SplitHost(Client host)
    {
        if (host.AccountId.TryUnwrap(out var acc) && acc is SteamId sid) { return TransferAgent.SteamEndpoint(sid.Value) ?? ""; }
        return AddressOf(host) is { } ip && !IPAddress.IsLoopback(ip) ? new IPEndPoint(ip, NetConfig.DefaultPort).ToString() : "";
    }

    /// <summary>Шарды на связи: узел хоста видит их Heartbeat с точками входа (J106: им — вопросы CharacterSeek).</summary>
    public static IReadOnlyCollection<ushort> Shards => others.Keys;

    /// <summary>Клиент-хост прислал точки входа других шардов (только владелец сервера: J104).</summary>
    public static void OnFrame(JoinsNet frame, Client sender)
    {
        if (GameMain.Server?.OwnerConnection is not { } owner || sender.Connection != owner)
        {
            Plugin.Log($"drop joins frame from {sender.Name}: not the shard host");
            return;
        }
        try
        {
            var map = JoinPoints.Decode(frame.Payload ?? []);
            if (!map.Keys.Order().SequenceEqual(others.Keys.Order()) || map.Any(kv => !others.TryGetValue(kv.Key, out var o) || !o.SequenceEqual(kv.Value)))
            {
                Plugin.Log($"join points of other shards: {(map.Count == 0 ? "none" : string.Join("; ", map.Select(kv => $"{kv.Key}={string.Join(",", kv.Value)}")))}");
            }
            others = map;
        }
        catch (MalformedFrameException e)
        {
            Plugin.Log($"drop joins frame: {e.Message}");
        }
    }

    /// <summary>Другие шарды кампании от клиента-хоста (J109, PE48): имя, игроки, локация; что из них доступно игроку — <see cref="CardsFor"/>.</summary>
    public static IReadOnlyList<ShardCard> Cards { get; private set; } = [];

    /// <summary>Клиент-хост прислал карточки других шардов (только владелец сервера, как точки входа).</summary>
    public static void OnCards(JoinsNet frame, Client sender)
    {
        if (GameMain.Server?.OwnerConnection is not { } owner || sender.Connection != owner)
        {
            Plugin.Log($"drop shard cards frame from {sender.Name}: not the shard host");
            return;
        }
        try { Cards = ShardCard.Decode(frame.Payload ?? []); }
        catch (MalformedFrameException e) { Plugin.Log($"drop shard cards frame: {e.Message}"); }
    }

    /// <summary>
    /// Шарды для окна мода этого игрока (J109, PE48): карточки от хоста; шард на связи без карточки (шина самотеста, карточка ещё
    /// не пришла) — строкой с номером. linked=false (хост не подключён) — пусто: связи с другими шардами нет. Reachable — есть
    /// куда переподключить именно его (точка входа его вида связи или адрес самотеста).
    /// </summary>
    public static List<ShardCard> CardsFor(Client client, bool linked, IEnumerable<ushort> ready, Func<ushort, bool> knownEndpoint)
    {
        if (!linked) { return []; }
        bool Reach(ushort s) => Reachable(s, client, knownEndpoint);
        var list = Cards.Select(c => c with { Reachable = Reach(c.Shard) }).ToList();
        foreach (ushort s in ready.Distinct().Where(s => list.All(c => c.Shard != s)))
        {
            list.Add(new ShardCard(s, ShardState.Hot, 0, "", "", "", Reach(s)));
        }
        return list.OrderBy(c => c.Shard).ToList();
    }

    /// <summary>Есть куда переподключить клиента (серая строка окна и отказ MoveRefusal.NoRoute — одним условием, J111).</summary>
    public static bool Reachable(ushort shard, Client client, Func<ushort, bool> knownEndpoint) => knownEndpoint(shard) || For(shard, client) is not null;

    /// <summary>Куда переподключить этого клиента в шард <paramref name="shard"/> — тем же видом связи (null — неизвестно).</summary>
    public static string? For(ushort shard, Client client)
    {
        if (!others.TryGetValue(shard, out var joins)) { return null; }
        return JoinPoints.Pick(joins, ViaSteam(client), AddressOf(client));
    }

    public static bool ViaSteam(Client client) => client.Connection is P2PConnection;

    public static IPAddress? AddressOf(Client client) =>
        client.Connection is P2PConnection ? null
            : IPEndPoint.TryParse(client.Connection.Endpoint.StringRepresentation, out var ep) ? ep.Address : null;

    /// <summary>Ключ канала — только владельцу сервера (клиенту-хосту, у него и так сейв, KO63); иначе пустой ответ.</summary>
    public static void OnChannelKey(ChannelKeyNet _, Client sender, Func<CampaignKey?> key)
    {
        bool owner = GameMain.Server?.OwnerConnection is { } o && sender.Connection == o;
        byte[]? k = owner ? key()?.ChannelKey() : null;
        if (k is null) { Plugin.Log($"channel key for {sender.Name}: refused ({(owner ? "no campaign" : "not the shard host")})"); }
        Plugin.GameNetwork.SendToClient(sender, NetworkHeaders.ChannelKey, new ChannelKeyNet { Key = k ?? [] });
    }
}
