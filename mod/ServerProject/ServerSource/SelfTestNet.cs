// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Связь узлов самотестов (узел — прямо в DedicatedServer): каналы по CAMPAIGNSHARDS_NET (ИЗМЕНЕНИЯ J104, CLAUDE.md KO65):
//   bus            — файловая шина <bus>/ledger/<шард>/ (как до J104; две машины — общая папка ЛВС, J101);
//   lidgren        — ванильный Lidgren UDP по ЛВС (LidgrenChannel), адреса шардов — CAMPAIGNSHARDS_PEERS «1=ip:порт;2=ip:порт»;
//   lidgren,bus    — оба, порядок = предпочтение: отказ первого — переход на второй (MultiTransport).
// Порт Lidgren — CAMPAIGNSHARDS_NET_PORT, иначе 27571 + (шард − 1). Ключ канала — от общего секрета прогона (CAMPAIGNSHARDS_TEST_SECRET).
using System.Diagnostics;
using System.Net;
using CampaignShards.Coordinator;

namespace CampaignShards;

/// <summary>Канал файловой шины (как FileBusLink этапа 3): <bus>/ledger/<шард>/ — входящие кадры; личность — номер папки.</summary>
internal sealed class FileBusChannel : IChannel
{
    private readonly string root;
    private readonly ushort self;
    private readonly NodeAddress[] local;
    private long seq;

    public FileBusChannel(string bus, ushort self)
    {
        root = Path.Combine(bus, "ledger");
        this.self = self;
        Directory.CreateDirectory(Path.Combine(root, self.ToString()));
        local = [new NodeAddress(ChannelKind.Bus, self.ToString())];
    }

    public ChannelKind Kind => ChannelKind.Bus;
    public IReadOnlyList<NodeAddress> LocalAddresses => local;

    /// <summary>Шард уже поднял свою папку шины — кадр ему не потеряется.</summary>
    public bool IsUp(ushort shard) => Directory.Exists(Path.Combine(root, shard.ToString()));

    private static ushort ShardOf(ulong peer) => (ushort)(peer - FileBusLink.PeerOf(0));

    public void Send(ulong peer, NodeAddress to, byte[] frame)
    {
        string dir = Path.Combine(root, ShardOf(peer).ToString());
        if (!Directory.Exists(dir)) { return; }   // шард ещё не поднялся — как потеря кадра в сети
        string tmp = Path.Combine(dir, $"{DateTime.UtcNow.Ticks:D20}_{self}_{Interlocked.Increment(ref seq):D10}.tmp");
        var w = new WireWriter();
        w.U16(self);
        w.Bytes(frame);
        File.WriteAllBytes(tmp, w.ToArray());
        File.Move(tmp, Path.ChangeExtension(tmp, ".frm"));
    }

    public bool TryReceive(out ulong from, out NodeAddress via, out byte[] frame)
    {
        foreach (string file in Directory.GetFiles(Path.Combine(root, self.ToString()), "*.frm").OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                var r = new WireReader(File.ReadAllBytes(file));
                File.Delete(file);
                ushort sender = r.U16();
                from = FileBusLink.PeerOf(sender);
                via = new NodeAddress(ChannelKind.Bus, sender.ToString());
                // Время отправки — в имени файла: задержка шины без поля в протоколе (J50).
                if (BusLatency.SentAt(file) is { } sent) { Tm.Observe($"bus.lat_ms{{s{sender}}}", (DateTime.UtcNow - sent).TotalMilliseconds); }
                frame = r.Bytes();
                return true;
            }
            catch (IOException) { }
        }
        from = 0;
        via = default;
        frame = [];
        return false;
    }

    /// <summary>Нет папки шарда — «не пробовали» (а не отказ): шард поднимется позже, повтор Hello дойдёт без срока RetryDown.</summary>
    public LinkState State(ulong peer, NodeAddress to) => IsUp(ShardOf(peer)) ? LinkState.Up : LinkState.Idle;

    public void Dial(NodeAddress to) { }

    public bool TryTakeDiscovered(out ulong peer, out NodeAddress at)
    {
        peer = 0;
        at = default;
        return false;
    }

    public List<byte[]> TakeUnsent(ulong peer, NodeAddress to) => [];
    public int? RttMs(ulong peer) => null;
    public void Dispose() { }
}

/// <summary>Узел самотеста: ключ кампании прогона, его доказательство и транспорт по выбранным каналам.</summary>
internal sealed class SelfTestNet
{
    private readonly ushort shard;
    private readonly Dictionary<ushort, NodeAddress> peers = new();
    private readonly FileBusChannel? bus;

    public SelfTestNet(string busDir, ushort shard, Stopwatch clock)
    {
        this.shard = shard;
        var key = EconomyAgent.BusTestKey() ?? CampaignKey.Create();
        Proof = BusProof(key);
        Kinds = (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_NET") ?? "bus").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant()).ToList();
        foreach (string pair in (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_PEERS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            if (kv.Length == 2 && ushort.TryParse(kv[0], out ushort s) && NodeAddress.TryParse("lidgren:" + kv[1].Trim(), out var a)) { peers[s] = a; }
        }
        var channels = new List<IChannel>();
        foreach (string kind in Kinds)
        {
            switch (kind)
            {
                case "lidgren":
                    int port = int.TryParse(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_NET_PORT"), out int p) ? p : LidgrenChannel.DefaultPort + shard - 1;
                    var announce = IPEndPoint.TryParse(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_NET_ANNOUNCE") ?? "", out var ann) ? new[] { ann } : null;
                    channels.Add(new LidgrenChannel(FileBusLink.PeerOf(shard), key.ChannelKey(), port, Plugin.Log, announce: announce));
                    break;
                case "bus":
                    channels.Add(bus = new FileBusChannel(busDir, shard));
                    break;
                default:
                    Plugin.Log($"selftest net: unknown channel '{kind}' in CAMPAIGNSHARDS_NET, skipped");
                    break;
            }
        }
        Transport = new MultiTransport(FileBusLink.PeerOf(shard), channels, () => clock.Elapsed, Plugin.Log);
        Plugin.Log($"selftest net: shard {shard}, channels {string.Join(",", Kinds)}, peers [{string.Join(" ", peers.Select(kv => $"{kv.Key}={kv.Value}"))}]");
    }

    public ICampaignProof Proof { get; }
    public MultiTransport Transport { get; }
    public IReadOnlyList<string> Kinds { get; }

    /// <summary>Для строк лога самотестов: «on the file bus» / «on lidgren,bus».</summary>
    public string Describe => Kinds.SequenceEqual(["bus"]) ? "on the file bus" : "on " + string.Join(",", Kinds);

    /// <summary>
    /// Шард уже поднялся: на шине — есть его папка (J59: Hello в несозданную папку пропал бы); по сети — ответит на повтор Hello
    /// (KO37), ждать нечего.
    /// </summary>
    public bool IsUp(ushort other) => bus is null || Kinds[0] != "bus" || bus.IsUp(other);

    /// <summary>Рукопожатие с шардом: его адреса по каналам — известны заранее (номер шарда, CAMPAIGNSHARDS_PEERS).</summary>
    public void Connect(CoordinatorNode node, ushort other)
    {
        ulong id = FileBusLink.PeerOf(other);
        var known = new List<NodeAddress>();
        if (peers.TryGetValue(other, out var a)) { known.Add(a); }
        if (bus is not null) { known.Add(new NodeAddress(ChannelKind.Bus, other.ToString())); }
        Transport.Learn(id, known);
        node.Connect(id);
    }

    /// <summary>
    /// Ключ узла самотеста (J59): общий секрет прогона (CAMPAIGNSHARDS_TEST_SECRET — как копия одного сейва). Нет его — свой
    /// случайный (чужая кампания). CAMPAIGNSHARDS_TEST_IMPOSTOR_OF = секрет настоящей кампании — узел-самозванец: её отпечаток,
    /// но свой секрет (ShardLauncher --foreign).
    /// </summary>
    private static ICampaignProof BusProof(CampaignKey key)
    {
        if (CampaignKey.FromHex(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_TEST_IMPOSTOR_OF")) is { } real)
        {
            Plugin.Log($"selftest node: IMPOSTOR — claims campaign {CampaignKey.Hex(real.Fingerprint)} without its secret");
            return new LocalCampaignProof(key, real.Fingerprint);
        }
        Plugin.Log($"selftest node: campaign {CampaignKey.Hex(key.Fingerprint)}");
        return new LocalCampaignProof(key);
    }
}
