// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Каналы связи узлов координатора (ИЗМЕНЕНИЯ J104, CLAUDE.md KO61–KO66): ванильные способы связи игры — прямой IP (Lidgren UDP,
// как LidgrenServerPeer) и Steam P2P (relay-сокеты, как SteamListenSocket); Epic (EOS) из ванили 1.15.38.1 вырезан
// (gh:Barotrauma/BarotraumaClient/ClientSource/Networking/Primitives/P2PSocket/DualStackP2PSocket.cs:7), его нет. Сообщения
// поверх — свои (конверт docs/протокол.md). Узел объявляет свои адреса по каналам в Hello; для КАЖДОГО соседа MultiTransport
// выбирает свой работающий канал, отказ — переход на следующий (порядок каналов — предпочтение).
using System.Net;

namespace CampaignShards.Coordinator;

/// <summary>Вид канала. Номера — в протоколе (хвост Hello), не менять; Epic не занят номером: в ванили его нет.</summary>
public enum ChannelKind : byte { Steam = 1, Lidgren = 2, Bus = 3 }

/// <summary>Адрес узла в одном канале: Steam — SteamID64, Lidgren — «ip:порт», Bus — номер шарда файловой шины самотестов.</summary>
public readonly record struct NodeAddress(ChannelKind Kind, string Value)
{
    public static string Name(ChannelKind kind) => kind switch
    {
        ChannelKind.Steam => "steam",
        ChannelKind.Lidgren => "lidgren",
        ChannelKind.Bus => "bus",
        _ => "ch" + (byte)kind,
    };

    public override string ToString() => Name(Kind) + ":" + Value;

    public static NodeAddress Steam(ulong steamId) => new(ChannelKind.Steam, steamId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static NodeAddress Lidgren(IPEndPoint ep) => new(ChannelKind.Lidgren, ep.ToString());

    /// <summary>
    /// «steam:76561198…», «lidgren:192.0.2.8:27571», «bus:2»; без вида — SteamID64 (только цифры) или «ip:порт».
    /// Lidgren — только адрес IP с портом (имя узла не разрешается: блокирующий DNS в кадре игры).
    /// </summary>
    public static bool TryParse(string? s, out NodeAddress address)
    {
        address = default;
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) { return false; }
        int colon = s.IndexOf(':');
        string head = colon > 0 ? s[..colon].ToLowerInvariant() : "";
        string tail = colon > 0 ? s[(colon + 1)..] : s;
        switch (head)
        {
            case "steam":
                return TrySteam(tail, out address);
            case "lidgren":
                return TryIp(tail, out address);
            case "bus":
                if (ushort.TryParse(tail, out ushort shard) && shard > 0) { address = new(ChannelKind.Bus, shard.ToString(System.Globalization.CultureInfo.InvariantCulture)); return true; }
                return false;
            default:
                return TrySteam(s, out address) || TryIp(s, out address);
        }
    }

    private static bool TrySteam(string s, out NodeAddress address)
    {
        address = default;
        if (s.Length < 15 || !s.All(char.IsAsciiDigit) || !ulong.TryParse(s, out ulong id) || id == 0) { return false; }
        address = Steam(id);
        return true;
    }

    private static bool TryIp(string s, out NodeAddress address)
    {
        address = default;
        if (!IPEndPoint.TryParse(s, out IPEndPoint? ep) || ep.Port == 0) { return false; }
        address = Lidgren(ep);
        return true;
    }

    public void Write(WireWriter w)
    {
        w.U8((byte)Kind);
        w.Str(Value);
    }

    public static NodeAddress Read(WireReader r) => new((ChannelKind)r.U8(), r.Str());

    /// <summary>Конечная точка Lidgren-адреса; null — не Lidgren или строка не разбирается.</summary>
    public IPEndPoint? IpEndPoint => Kind == ChannelKind.Lidgren && IPEndPoint.TryParse(Value, out IPEndPoint? ep) ? ep : null;
}

/// <summary>Состояние связи с пиром по одному адресу: не пробовали, соединяемся, есть, отказ.</summary>
public enum LinkState : byte { Idle, Connecting, Up, Down }

/// <summary>
/// Один ванильный способ связи. Личность пира (<c>from</c>) проверяет канал: Steam — SteamID соединения, Lidgren — личность
/// из запечатанного ключом кампании приветствия соединения (J104), шина — имя папки.
/// </summary>
public interface IChannel : IDisposable
{
    ChannelKind Kind { get; }

    /// <summary>Свои адреса в этом канале — их узел объявляет пирам в Hello.</summary>
    IReadOnlyList<NodeAddress> LocalAddresses { get; }

    /// <summary>Отправить кадр пиру по адресу <paramref name="to"/>; соединения нет — канал открывает его и держит кадр до связи.</summary>
    void Send(ulong peer, NodeAddress to, byte[] frame);

    /// <summary>Принятый кадр: личность пира и адрес, с которого он пришёл (по нему же можно ответить).</summary>
    bool TryReceive(out ulong from, out NodeAddress via, out byte[] frame);

    /// <summary>Связь с пиром по адресу.</summary>
    LinkState State(ulong peer, NodeAddress to);

    /// <summary>Соединиться с адресом, чья личность ещё не известна (ручной ввод «ip:порт»); узнанная — в TryTakeDiscovered.</summary>
    void Dial(NodeAddress to);

    /// <summary>Набранный нами адрес ответил: личность пира.</summary>
    bool TryTakeDiscovered(out ulong peer, out NodeAddress at);

    /// <summary>Кадры, так и не ушедшие по адресу, связь с которым отказала (их перешлют другим каналом).</summary>
    List<byte[]> TakeUnsent(ulong peer, NodeAddress to);

    int? RttMs(ulong peer);
}

/// <summary>Маршрутизация узла по каналам (MultiTransport): что объявить пирам, что узнано о них, чем идём к каждому.</summary>
public interface IRoutes
{
    IReadOnlyList<NodeAddress> LocalAddresses { get; }

    /// <summary>Адреса пира из его Hello (после проверки кампании).</summary>
    void Learn(ulong peer, IEnumerable<NodeAddress> addresses);

    /// <summary>Соединиться с адресом; личность ответившего — в TryTakeDiscovered (Steam: SteamID и есть личность).</summary>
    void Dial(NodeAddress address);

    bool TryTakeDiscovered(out ulong peer);

    /// <summary>Каким адресом сейчас идём к пиру; null — ещё никаким.</summary>
    NodeAddress? RouteOf(ulong peer);
}

/// <summary>
/// Транспорт узла поверх нескольких каналов (J104). Для каждого пира — свой текущий адрес: первый в порядке каналов (предпочтение),
/// чья связь не в отказе; отказ текущего — переход на следующий, неотправленные кадры уходят им же. Пришедший кадр сам задаёт
/// маршрут ответа, если маршрута ещё нет. Возврат на предпочтительный канал — только через отказ текущего: иначе кадры
/// двух каналов перемешались бы, а узел отбрасывает номер операции не больше уже виденного (KO30).
/// </summary>
public sealed class MultiTransport : ITransport, ITransportStats, IRoutes, IDisposable
{
    private sealed class Route(ulong peer)
    {
        public readonly ulong Peer = peer;
        public readonly List<NodeAddress> Known = new();
        public readonly List<NodeAddress> Heard = new();   // все объявленные, и тех видов, канала которых у нас (пока) нет
        public NodeAddress? Current;
        public readonly Dictionary<NodeAddress, TimeSpan> DownAt = new();
        public bool WarnedNoRoute;
    }

    private readonly ulong localId;
    private readonly List<IChannel> channels;
    private readonly Func<TimeSpan> now;
    private readonly Action<string> log;
    private readonly Dictionary<ulong, Route> routes = new();
    private readonly Queue<ulong> discovered = new();
    private int nextChannel;

    public MultiTransport(ulong localId, IReadOnlyList<IChannel> channels, Func<TimeSpan> now, Action<string> log)
    {
        this.localId = localId;
        this.channels = channels.ToList();
        this.now = now;
        this.log = log;
        log($"channels: {(channels.Count == 0 ? "none" : string.Join(", ", channels.Select(c => $"{NodeAddress.Name(c.Kind)} [{string.Join(" ", c.LocalAddresses)}]")))}");
    }

    /// <summary>Через сколько адрес в отказе пробуется снова (пир мог подняться).</summary>
    public TimeSpan RetryDown { get; init; } = TimeSpan.FromSeconds(30);

    public ulong LocalId => localId;

    public IReadOnlyList<IChannel> Channels => channels;

    public IReadOnlyList<NodeAddress> LocalAddresses => channels.SelectMany(c => c.LocalAddresses).ToList();

    public NodeAddress? RouteOf(ulong peer) => routes.TryGetValue(peer, out Route? r) ? r.Current : null;

    public IReadOnlyList<NodeAddress> KnownOf(ulong peer) => routes.TryGetValue(peer, out Route? r) ? r.Known : [];

    public void Learn(ulong peer, IEnumerable<NodeAddress> addresses)
    {
        var route = RouteFor(peer);
        foreach (var a in addresses)
        {
            if (!route.Heard.Contains(a)) { route.Heard.Add(a); }
            if (Channel(a.Kind) is null || route.Known.Contains(a)) { continue; }
            // Steam проверяет личность сам: адрес steam:X годится только пиру X (иначе Hello направил бы наши кадры чужому).
            if (a.Kind == ChannelKind.Steam && a.Value != peer.ToString(System.Globalization.CultureInfo.InvariantCulture)) { continue; }
            route.Known.Add(a);
        }
        // Порядок перебора: каналы в порядке предпочтения, внутри канала — как объявил пир.
        var ordered = route.Known.OrderBy(a => Rank(a.Kind)).ToList();
        route.Known.Clear();
        route.Known.AddRange(ordered);
    }

    /// <summary>
    /// Канал появился позже (у клиента-хоста ключ канала приходит от своего сервера, J104): на место <paramref name="position"/>
    /// в порядке предпочтения; уже объявленные пирами адреса этого вида становятся известными. Текущие маршруты не меняются.
    /// </summary>
    public void AddChannel(IChannel channel, int position = 0)
    {
        if (Channel(channel.Kind) is not null) { channel.Dispose(); return; }
        channels.Insert(Math.Clamp(position, 0, channels.Count), channel);
        log($"channel added: {NodeAddress.Name(channel.Kind)} [{string.Join(" ", channel.LocalAddresses)}]");
        foreach (var r in routes.Values.ToList()) { Learn(r.Peer, r.Heard.ToList()); }
    }

    public void Dial(NodeAddress address)
    {
        if (Channel(address.Kind) is not { } ch)
        {
            log($"channel: cannot dial {address}: no {NodeAddress.Name(address.Kind)} channel on this node");
            Tm.Warn("channel", "dial.nochannel", ("address", address.ToString()));
            return;
        }
        if (address.Kind == ChannelKind.Steam && ulong.TryParse(address.Value, out ulong steamId))
        {
            Learn(steamId, [address]);
            discovered.Enqueue(steamId);
            return;
        }
        log($"channel: dialing {address}");
        ch.Dial(address);
    }

    public bool TryTakeDiscovered(out ulong peer)
    {
        foreach (var ch in channels)
        {
            while (ch.TryTakeDiscovered(out ulong id, out NodeAddress at))
            {
                Learn(id, [at]);
                var route = RouteFor(id);
                route.Current ??= at;
                route.DownAt.Remove(at);
                log($"channel: {at} is node {id}");
                discovered.Enqueue(id);
            }
        }
        return discovered.TryDequeue(out peer);
    }

    public void Send(ulong peer, byte[] frame)
    {
        var route = RouteFor(peer);
        if (Pick(route) is not { } to)
        {
            if (!route.WarnedNoRoute)
            {
                route.WarnedNoRoute = true;
                log($"channel: no working channel to {peer} (known: {(route.Known.Count == 0 ? "none" : string.Join(" ", route.Known))}), frames lost until one comes up");
                Tm.Warn("channel", "send.noroute", ("peer", peer), ("known", route.Known.Count));
            }
            Tm.Count("channel.lost_frames_s");
            return;
        }
        route.WarnedNoRoute = false;
        Channel(to.Kind)!.Send(peer, to, frame);
    }

    public bool TryReceive(out ulong from, out byte[] frame)
    {
        for (int i = 0; i < channels.Count; i++)
        {
            var ch = channels[(nextChannel + i) % channels.Count];
            if (!ch.TryReceive(out from, out NodeAddress via, out frame)) { continue; }
            nextChannel = (nextChannel + i + 1) % channels.Count;
            var route = RouteFor(from);
            if (!route.Known.Contains(via)) { Learn(from, [via]); }
            route.DownAt.Remove(via);
            // Маршрута нет или он в отказе — отвечаем тем, чем пир дошёл до нас.
            if (route.Current is not { } cur || route.DownAt.ContainsKey(cur) || Channel(cur.Kind)!.State(from, cur) == LinkState.Down)
            {
                var old = route.Current;
                route.Current = via;
                if (old is { } o && o != via)
                {
                    Switched(route, o, via, "peer reached us here");
                    foreach (var f in Channel(o.Kind)!.TakeUnsent(from, o)) { Channel(via.Kind)!.Send(from, via, f); }
                }
            }
            return true;
        }
        from = 0;
        frame = [];
        return false;
    }

    public int? RttMs(ulong peer) => RouteOf(peer) is { } r ? Channel(r.Kind)?.RttMs(peer) : null;

    public void Dispose()
    {
        foreach (var ch in channels) { ch.Dispose(); }
    }

    private Route RouteFor(ulong peer)
    {
        if (!routes.TryGetValue(peer, out Route? r)) { routes[peer] = r = new Route(peer); }
        return r;
    }

    private IChannel? Channel(ChannelKind kind) => channels.FirstOrDefault(c => c.Kind == kind);

    private int Rank(ChannelKind kind)
    {
        for (int i = 0; i < channels.Count; i++) { if (channels[i].Kind == kind) { return i; } }
        return int.MaxValue;
    }

    /// <summary>Текущий адрес, пока он не в отказе; иначе — первый годный по предпочтению (адрес в отказе — после RetryDown).</summary>
    private NodeAddress? Pick(Route route)
    {
        TimeSpan t = now();
        if (route.Current is { } cur && !route.DownAt.ContainsKey(cur))
        {
            if (Channel(cur.Kind)!.State(route.Peer, cur) != LinkState.Down) { return cur; }
            route.DownAt[cur] = t;
        }
        foreach (var a in route.Known)
        {
            // Срок повтора адреса в отказе держит MultiTransport: канал мог уже «забыть» отказ. Срок вышел — пробуем снова
            // (канал соединяется заново); откажет — следующий срок.
            if (route.DownAt.TryGetValue(a, out TimeSpan since))
            {
                if (t - since < RetryDown) { continue; }
                route.DownAt.Remove(a);
            }
            else if (Channel(a.Kind)!.State(route.Peer, a) == LinkState.Down)
            {
                route.DownAt[a] = t;
                continue;
            }
            if (route.Current is { } old && old != a)
            {
                Switched(route, old, a, "down");
                foreach (var f in Channel(old.Kind)!.TakeUnsent(route.Peer, old)) { Channel(a.Kind)!.Send(route.Peer, a, f); }
            }
            else if (route.Current is null)
            {
                Tm.Info("channel", "route", ("peer", route.Peer), ("via", a.ToString()));
            }
            route.Current = a;
            return a;
        }
        return null;
    }

    private void Switched(Route route, NodeAddress from, NodeAddress to, string why)
    {
        log($"channel: node {route.Peer}: {from} -> {to} ({why})");
        Tm.Warn("channel", "switch", ("peer", route.Peer), ("from", from.ToString()), ("to", to.ToString()), ("why", why));
    }
}
