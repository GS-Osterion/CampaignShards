// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Тела сообщений этапа 2 — поля таблицы docs/протокол.md п.3.
namespace CampaignShards.Coordinator;

public enum NodeRole : byte { Player = 0, ShardHost = 1 }

/// <summary>Состояние шарда (CLAUDE.md SH6, J4): горячий — есть игроки, тёплый — процесс есть, игроков нет, холодный — процесса нет.</summary>
public enum ShardState : byte { Hot = 0, Warm = 1, Cold = 2 }

/// <summary>
/// Hello и HelloOk: версия игры, ModVersion пакета, MD5 сборки плагина, хеши пакетов контента, роль.
/// HelloOk несёт то же тело отвечающего — проверка версий идёт в обе стороны.
/// Вектор часов отправителя едет в конверте (поле clock), здесь не дублируется.
/// Вызов-ответ (KO39, J59): Nonce — вызов отправителя (16 байт), Proof — его ответ на вызов пира (в Hello пусто, в HelloOk — HMAC).
/// </summary>
public sealed record HelloBody(string GameVersion, string ModVersion, string PluginHash, IReadOnlyList<string> ContentHashes, NodeRole Role, ushort ShardId)
{
    public byte[] Nonce { get; init; } = [];
    public byte[] Proof { get; init; } = [];

    /// <summary>Адреса узла по каналам (протокол 6, J104): по ним пир выбирает свой работающий канал к нам (KO61).</summary>
    public IReadOnlyList<NodeAddress> Addresses { get; init; } = [];

    public byte[] Encode()
    {
        var w = new WireWriter();
        w.Str(GameVersion);
        w.Str(ModVersion);
        w.Str(PluginHash);
        w.U16((ushort)ContentHashes.Count);
        foreach (string h in ContentHashes) { w.Str(h); }
        w.U8((byte)Role);
        w.U16(ShardId);
        w.Bytes(Nonce);
        w.Bytes(Proof);
        w.U16((ushort)Math.Min(Addresses.Count, MaxAddresses));
        foreach (var a in Addresses.Take(MaxAddresses)) { a.Write(w); }
        return w.ToArray();
    }

    /// <summary>Больше адресов не объявляется (сетевые карты, проброс): защита от раздутого Hello.</summary>
    public const int MaxAddresses = 32;

    public static HelloBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        string game = r.Str(), mod = r.Str(), hash = r.Str();
        int n = r.U16();
        var hashes = new string[n];
        for (int i = 0; i < n; i++) { hashes[i] = r.Str(); }
        var role = (NodeRole)r.U8();
        ushort shard = r.U16();
        byte[] nonce = r.Bytes(), proof = r.Bytes();
        // Хвост протокола 6: без него (старый формат) — адресов нет, пир достижим лишь тем каналом, каким пришёл.
        var addresses = new List<NodeAddress>();
        if (!r.AtEnd)
        {
            int count = r.U16();
            if (count > MaxAddresses) { throw new MalformedFrameException($"hello: {count} addresses > {MaxAddresses}"); }
            for (int i = 0; i < count; i++) { addresses.Add(NodeAddress.Read(r)); }
        }
        r.ExpectEnd();
        var hello = new HelloBody(game, mod, hash, hashes, role, shard) { Nonce = nonce, Proof = proof };
        return addresses.Count > 0 ? hello with { Addresses = addresses } : hello;
    }

    /// <summary>Строгое равенство (docs/протокол.md п.4 ★A): любое расхождение — отказ с причиной; null — совпало.</summary>
    public string? MismatchWith(HelloBody other)
    {
        if (GameVersion != other.GameVersion) { return $"game version {other.GameVersion} != {GameVersion}"; }
        if (ModVersion != other.ModVersion) { return $"mod version {other.ModVersion} != {ModVersion}"; }
        if (!string.Equals(PluginHash, other.PluginHash, StringComparison.OrdinalIgnoreCase)) { return "plugin assembly hash differs"; }
        if (!ContentHashes.SequenceEqual(other.ContentHashes)) { return "content package hashes differ"; }
        return null;
    }
}

/// <summary>
/// Heartbeat хоста шарда раз в ~5 с; сводка часов — в конверте. J72 (SV17): хвост — номер локации шарда на карте кампании
/// (Map.Locations, -1 — нет кампании) и «у команды есть исправный включённый терминал дальней связи»; кадр без хвоста
/// (протокол 3) читается как «нет локации, нет терминала».
/// </summary>
public sealed record HeartbeatBody(ushort ShardId, ShardState State, ushort Players, string Location, byte CpuPercent, ushort PingMs, uint UploadBytesPerSec,
    int LocationIndex = -1, bool Terminal = false)
{
    /// <summary>
    /// Точки входа игроков в этот шард (протокол 6, J104, PE38): ванильные адреса подключения — «STEAM_1:…» хоста P2P или
    /// «ip:порт» Lidgren-сервера; по ним источник переносит игрока тем же видом связи, каким он был подключён.
    /// </summary>
    public IReadOnlyList<string> Joins { get; init; } = [];

    public const int MaxJoins = 16;

    /// <summary>Имя сервера шарда, как в ванильном списке серверов (протокол 9, J109): строка окна мода у игроков других шардов.</summary>
    public string Name { get; init; } = "";

    /// <summary>Имена игроков шарда (протокол 9, J109): «кто там» в окне мода; не больше <see cref="MaxPlayerNames"/>.</summary>
    public IReadOnlyList<string> PlayerNames { get; init; } = [];

    public const int MaxPlayerNames = 32;

    /// <summary>
    /// Другие хосты кампании, с которыми этот на связи (протокол 10, J111, KO71): id узла и адреса из их Hello — по ним
    /// соседи соединяются напрямую. Так хост, не опубликованный в списке Steam и не в одной ЛВС, виден всем через третьего.
    /// </summary>
    public IReadOnlyList<Neighbour> Neighbours { get; init; } = [];

    public const int MaxNeighbours = 32;

    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U16(ShardId);
        w.U8((byte)State);
        w.U16(Players);
        w.Str(Location);
        w.U8(CpuPercent);
        w.U16(PingMs);
        w.U32(UploadBytesPerSec);
        w.U32(unchecked((uint)LocationIndex));
        w.U8(Terminal ? (byte)1 : (byte)0);
        w.U8((byte)Math.Min(Joins.Count, MaxJoins));
        foreach (string j in Joins.Take(MaxJoins)) { w.Str(j); }
        w.Str(Name);
        w.U8((byte)Math.Min(PlayerNames.Count, MaxPlayerNames));
        foreach (string n in PlayerNames.Take(MaxPlayerNames)) { w.Str(n); }
        w.U8((byte)Math.Min(Neighbours.Count, MaxNeighbours));
        foreach (var nb in Neighbours.Take(MaxNeighbours)) { nb.Write(w); }
        return w.ToArray();
    }

    public static HeartbeatBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        var body = new HeartbeatBody(r.U16(), (ShardState)r.U8(), r.U16(), r.Str(), r.U8(), r.U16(), r.U32());
        if (!r.AtEnd) { body = body with { LocationIndex = unchecked((int)r.U32()), Terminal = r.U8() != 0 }; }
        if (!r.AtEnd)
        {
            int n = r.U8();
            if (n > MaxJoins) { throw new MalformedFrameException($"heartbeat: {n} joins > {MaxJoins}"); }
            var joins = new string[n];
            for (int i = 0; i < n; i++) { joins[i] = r.Str(); }
            if (n > 0) { body = body with { Joins = joins }; }   // пусто — общий пустой список: равенство записей (тесты)
        }
        if (!r.AtEnd)
        {
            body = body with { Name = r.Str() };
            int n = r.U8();
            if (n > MaxPlayerNames) { throw new MalformedFrameException($"heartbeat: {n} player names > {MaxPlayerNames}"); }
            var names = new string[n];
            for (int i = 0; i < n; i++) { names[i] = r.Str(); }
            if (n > 0) { body = body with { PlayerNames = names }; }
        }
        if (!r.AtEnd)
        {
            int n = r.U8();
            if (n > MaxNeighbours) { throw new MalformedFrameException($"heartbeat: {n} neighbours > {MaxNeighbours}"); }
            var list = new Neighbour[n];
            for (int i = 0; i < n; i++) { list[i] = Neighbour.Read(r); }
            if (n > 0) { body = body with { Neighbours = list }; }
        }
        r.ExpectEnd();
        return body;
    }

    public override string ToString() =>
        $"shard={ShardId} state={State.ToString().ToLowerInvariant()} players={Players} location={(Location.Length == 0 ? "-" : Location)} cpu={CpuPercent}% ping={PingMs}ms up={UploadBytesPerSec}B/s map={LocationIndex} terminal={(Terminal ? "on" : "off")}{(Joins.Count == 0 ? "" : " joins=" + string.Join(",", Joins))}{(Name.Length == 0 ? "" : $" name='{Name}'")}{(PlayerNames.Count == 0 ? "" : " names=" + string.Join(",", PlayerNames))}{(Neighbours.Count == 0 ? "" : " neighbours=" + string.Join(",", Neighbours.Select(x => x.Id)))}";
}

/// <summary>Сосед в хвосте Heartbeat (протокол 10, J111): id узла хоста (SteamID) и его адреса по каналам из его Hello.</summary>
public sealed record Neighbour(ulong Id, IReadOnlyList<NodeAddress> Addresses)
{
    public const int MaxAddresses = 8;

    public void Write(WireWriter w)
    {
        w.U64(Id);
        w.U8((byte)Math.Min(Addresses.Count, MaxAddresses));
        foreach (var a in Addresses.Take(MaxAddresses)) { a.Write(w); }
    }

    public static Neighbour Read(WireReader r)
    {
        ulong id = r.U64();
        int n = r.U8();
        if (n > MaxAddresses) { throw new MalformedFrameException($"heartbeat: neighbour {id}: {n} addresses > {MaxAddresses}"); }
        var list = new NodeAddress[n];
        for (int i = 0; i < n; i++) { list[i] = NodeAddress.Read(r); }
        return new Neighbour(id, list);
    }

    public bool Equals(Neighbour? other) => other is not null && Id == other.Id && Addresses.SequenceEqual(other.Addresses);

    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>Ack/Nack: на какую операцию и причина.</summary>
public sealed record AckBody(OpId Ref, string Reason)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        Ref.Write(w);
        w.Str(Reason);
        return w.ToArray();
    }

    public static AckBody Decode(byte[] b)
    {
        var r = new WireReader(b);
        var body = new AckBody(OpId.Read(r), r.Str());
        r.ExpectEnd();
        return body;
    }
}
