// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Точки входа игроков в шард (ИЗМЕНЕНИЯ J104, CLAUDE.md PE38): игрок входит в любой шард любым ванильным способом связи
// (Steam P2P у хоста-игрока, прямой IP у Lidgren-сервера — gh:Barotrauma/BarotraumaServer/ServerSource/Networking/GameServer.cs:212);
// при переносе и разделении его переподключают к цели тем же видом связи, каким он подключён сейчас.
using System.Net;
using System.Net.Sockets;

namespace CampaignShards.Coordinator;

public static class JoinPoints
{
    /// <summary>Ванильная строка Steam-адреса (SteamId.StringRepresentation: «STEAM_1:Y:Z»).</summary>
    public static bool IsSteam(string join) => join.StartsWith("STEAM_", StringComparison.Ordinal);

    /// <summary>
    /// «STEAM_1:Y:Z» -> SteamID64 (обратное TransferAgent.SteamEndpoint): точка входа P2P-шарда = SteamID его хоста = id узла
    /// координатора хоста (J111). null — не Steam-адрес или мусор.
    /// </summary>
    public static ulong? SteamIdOf(string join)
    {
        const ulong individualBase = 76561197960265728UL;
        string[] p = join.Split(':');
        if (p.Length != 3 || !IsSteam(p[0]) || p[1] is not ("0" or "1") || !ulong.TryParse(p[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong z) || z > (ulong.MaxValue - individualBase) / 2) { return null; }
        return individualBase + z * 2 + (p[1] == "1" ? 1UL : 0UL);
    }

    /// <summary>
    /// Куда переподключить игрока. <paramref name="playerViaSteam"/> — он подключён к источнику через Steam P2P;
    /// <paramref name="playerAddress"/> — его IP у источника (для прямого IP), по нему выбирается адрес цели в той же сети
    /// (наибольшая общая часть адреса: ЛВС к ЛВС, виртуальная сеть к виртуальной). Нужного вида у цели нет — любой её адрес
    /// (ваниль подключит и так, если путь есть); нет никаких — null.
    /// </summary>
    public static string? Pick(IReadOnlyList<string> joins, bool playerViaSteam, IPAddress? playerAddress)
    {
        if (joins.Count == 0) { return null; }
        if (playerViaSteam) { return joins.FirstOrDefault(IsSteam) ?? joins[0]; }
        var direct = joins.Select(j => (Join: j, Ep: IsSteam(j) ? null : ParseIp(j))).Where(x => x.Ep is not null).ToList();
        if (direct.Count == 0) { return joins[0]; }
        if (playerAddress is null) { return direct[0].Join; }
        if (IPAddress.IsLoopback(playerAddress))
        {
            // Игрок на машине источника: цель на той же машине — петлёй, иначе — первым адресом (основная сеть).
            return direct.FirstOrDefault(x => IPAddress.IsLoopback(x.Ep!.Address)).Join ?? direct[0].Join;
        }
        return direct.OrderByDescending(x => CommonPrefixBits(x.Ep!.Address, playerAddress)).First().Join;
    }

    private static IPEndPoint? ParseIp(string s) => IPEndPoint.TryParse(s, out var ep) && ep.Port != 0 ? ep : null;

    public static int CommonPrefixBits(IPAddress a, IPAddress b)
    {
        if (a.IsIPv4MappedToIPv6) { a = a.MapToIPv4(); }
        if (b.IsIPv4MappedToIPv6) { b = b.MapToIPv4(); }
        if (a.AddressFamily != b.AddressFamily) { return -1; }
        byte[] x = a.GetAddressBytes(), y = b.GetAddressBytes();
        int bits = 0;
        for (int i = 0; i < x.Length; i++)
        {
            int diff = x[i] ^ y[i];
            if (diff == 0) { bits += 8; continue; }
            bits += System.Numerics.BitOperations.LeadingZeroCount((uint)diff) - 24;
            break;
        }
        return bits;
    }

    /// <summary>Адреса Lidgren-сервера для игроков: IPv4 сетевых карт (как LidgrenChannel.LanAddresses) с портом игры.</summary>
    public static List<string> DirectJoins(IEnumerable<IPAddress> addresses, int port) =>
        port <= 0 ? [] : addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => new IPEndPoint(a, port).ToString()).ToList();

    /// <summary>Тело кадра «точки входа других шардов» (клиент-хост -> свой сервер, J104): шард и его адреса.</summary>
    public static byte[] Encode(IReadOnlyDictionary<ushort, IReadOnlyList<string>> joins)
    {
        var w = new WireWriter();
        w.U16((ushort)joins.Count);
        foreach (var (shard, list) in joins)
        {
            w.U16(shard);
            w.U8((byte)Math.Min(list.Count, HeartbeatBody.MaxJoins));
            foreach (string j in list.Take(HeartbeatBody.MaxJoins)) { w.Str(j); }
        }
        return w.ToArray();
    }

    public static Dictionary<ushort, IReadOnlyList<string>> Decode(byte[] b)
    {
        var r = new WireReader(b);
        int n = r.U16();
        var map = new Dictionary<ushort, IReadOnlyList<string>>();
        for (int i = 0; i < n; i++)
        {
            ushort shard = r.U16();
            int m = r.U8();
            if (m > HeartbeatBody.MaxJoins) { throw new MalformedFrameException($"joins: {m} > {HeartbeatBody.MaxJoins}"); }
            var list = new string[m];
            for (int k = 0; k < m; k++) { list[k] = r.Str(); }
            map[shard] = list;
        }
        r.ExpectEnd();
        return map;
    }

    /// <summary>Что узел знает о точках входа других шардов — из последних Heartbeat их хостов.</summary>
    public static Dictionary<ushort, IReadOnlyList<string>> FromPeers(IEnumerable<PeerInfo> peers, ushort self)
    {
        var map = new Dictionary<ushort, IReadOnlyList<string>>();
        foreach (var p in peers)
        {
            if (p.LastHeartbeat is { } hb && hb.ShardId != 0 && hb.ShardId != self && hb.Joins.Count > 0) { map[hb.ShardId] = hb.Joins; }
        }
        return map;
    }
}
