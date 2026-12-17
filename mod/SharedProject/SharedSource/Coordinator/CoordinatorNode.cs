// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Узел координатора: рукопожатие Hello/HelloOk/HelloProof с вызовом-ответом на секрете кампании (KO39, KO41, J59), повтор Hello (KO37, J74), Heartbeat хоста шарда, «пропуск 3 подряд = шард недоступен» (этап 2);
// доставка тел Transfer* между шардами по номеру шарда (этап 3, CLAUDE.md PE11) — решения переноса принимает TransferManager;
// типы журнала (SyncRequest/SyncBatch, QuotaGrant, Spend, RepDelta, Reconcile, TerminalText) — в LedgerSink (этап 4, CLAUDE.md KO24; текст — этап 5, J48).
// docs/протокол.md п.3–4, CLAUDE.md KO9, KO10. Время передаётся снаружи (Tick(now)) — тесты детерминированы.
using System.Security.Cryptography;

namespace CampaignShards.Coordinator;

public enum PeerStatus { Connecting, Ready, Rejected, Unavailable }

public sealed class PeerInfo(ulong id)
{
    public ulong Id { get; } = id;
    public PeerStatus Status { get; internal set; } = PeerStatus.Connecting;
    public HelloBody? Hello { get; internal set; }
    public string? RejectReason { get; internal set; }
    public HeartbeatBody? LastHeartbeat { get; internal set; }
    public TimeSpan? LastHeartbeatAt { get; internal set; }
    public int HeartbeatsReceived { get; internal set; }
    internal ulong MaxSeqSeen;
    /// <summary>Сколько периодов heartbeat подряд пропущено сейчас (событие hb.missed, J50).</summary>
    internal int Missed;
    /// <summary>Метка в метриках и логе: s<шард> у хоста шарда, p<SteamID> у игрока.</summary>
    public string Label => Tm.PeerLabel(Hello is { Role: NodeRole.ShardHost } h ? h.ShardId : null, Id);
    /// <summary>Наши операции рукопожатия с этим пиром: Nack на любую из них — отказ (J59).</summary>
    internal readonly HashSet<OpId> HandshakeOps = new();
    /// <summary>Наш вызов этому пиру, ещё не отвеченный; одноразовый (J59).</summary>
    internal byte[]? Challenge;
    /// <summary>Рукопожатие начали мы (Connect): Hello повторяется, пока пир не готов и не отказал (Q91, KO37).</summary>
    internal bool Dialing;
    internal int HelloSent;
    internal TimeSpan? NextHelloAt;
    /// <summary>Ответ пира проверяется (ключ кампании отвечает обратным вызовом, у клиента — через сервер): вызов уже снят.</summary>
    internal bool Verifying;
    /// <summary>Вызов снят: пир готов или его ответ проверяется — лишний ответ на повторный Hello не отказ (Q91).</summary>
    internal bool Answered => Challenge is null && (Verifying || Status is PeerStatus.Ready or PeerStatus.Unavailable);
}

public sealed class NodeConfig
{
    /// <summary>Чем узел доказывает кампанию и проверяет пиров (KO39): секрет у сервера шарда, отпечаток — в конверте.</summary>
    public required ICampaignProof Proof { get; init; }
    /// <summary>Отпечаток кампании в конверте (KO39); 0 — кампании ещё нет, узел никого не принимает.</summary>
    public ulong Campaign => Proof.Fingerprint;
    public required HelloBody Self { get; init; }
    /// <summary>Период heartbeat (docs/протокол.md п.3: «раз в ~5 с» — прикидка, не замер).</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Сколько heartbeat подряд пропустить, чтобы шард стал недоступен (протокол: 3).</summary>
    public int MissedHeartbeatsLimit { get; init; } = 3;
    /// <summary>Допуск на задержку сети сверх пропущенных периодов: половина периода (CLAUDE.md KO20, ИЗМЕНЕНИЯ J30).</summary>
    public TimeSpan Deadline => HeartbeatInterval * MissedHeartbeatsLimit + HeartbeatInterval / 2;
    /// <summary>
    /// Повтор Hello без ответа (CLAUDE.md KO37; ИЗМЕНЕНИЯ J74): первый — через столько, дальше вдвое, не чаще <see cref="HelloRetryMax"/>. Пир, поднявшийся
    /// позже нашего Hello (файловая шина — ящика ещё нет; Steam relay — соединение закрылось), получит следующий.
    /// </summary>
    public TimeSpan HelloRetry { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan HelloRetryMax { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// Секунды Unix старта процесса: номера конвертов = (эпоха &lt;&lt; 32) | n. Перезапущенный узел иначе начал бы с 1,
    /// и пир отбросил бы его Hello как дубль (CLAUDE.md KO30, ИЗМЕНЕНИЯ J45). 0 — номера с 1, как на этапе 2.
    /// </summary>
    public ulong SeqEpoch { get; init; }
    /// <summary>
    /// J111 (KO71): хост шарда соединяется с хостами из хвоста Neighbours чужого Heartbeat, которых ещё не знает, — скрытый
    /// (не опубликованный в списке Steam, в чужой сети) хост виден всем через третьего. Выключено — только явные Connect.
    /// </summary>
    public bool LinkNeighbours { get; init; }
}

public sealed class CoordinatorNode
{
    /// <summary>Версия протокола; меняется вместе с ModVersion (docs/протокол.md п.4 ★A — строгое равенство).</summary>
    /// <summary>2 — J59: отпечаток кампании в конверте и вызов-ответ в рукопожатии.</summary>
    public const ushort ProtocolVersion = 10;   // 3: операция WorldDelta и раздел мира (J68); 4: хвост Heartbeat — локация на карте и терминал (J72); 5: операции Storage и EventClaim (J95, J96); 6: адреса по каналам в Hello, точки входа игроков в Heartbeat (J104); 7: кадр CharacterSeek — где персонаж игрока (J105); 8: CharacterSeek Refuse — отказ держателя с причиной (J106); 9: хвост Heartbeat — имя сервера шарда и имена игроков (J109); 10: хвост Heartbeat — соседи-хосты с адресами (J111)

    private readonly NodeConfig config;
    private readonly ITransport transport;
    private readonly Action<string> log;
    private readonly Dictionary<ulong, PeerInfo> peers = new();
    private ulong seq;
    private TimeSpan? nextHeartbeatAt;
    private TimeSpan lastNow;

    public CoordinatorNode(NodeConfig config, ITransport transport, Action<string> log)
    {
        this.config = config;
        this.transport = transport;
        this.log = log;
        seq = config.SeqEpoch << 32;
        // Метрики узла (J50): возраст последнего heartbeat от каждого пира, задержка транспорта, число готовых пиров.
        Tm.GaugeSet("hb.age_s", () => peers.Values.Where(p => p.LastHeartbeatAt is not null)
            .Select(p => (p.Label, (lastNow - p.LastHeartbeatAt!.Value).TotalSeconds)).ToList());
        Tm.Gauge("peers.ready", () => peers.Values.Count(p => p.Status == PeerStatus.Ready));
        if (transport is ITransportStats stats)
        {
            Tm.GaugeSet("hb.rtt_ms", () => peers.Values.Where(p => p.Status is PeerStatus.Ready or PeerStatus.Unavailable)
                .Select(p => (p.Label, (double)(stats.RttMs(p.Id) ?? -1))).Where(x => x.Item2 >= 0).ToList());
        }
    }

    public ulong Id => transport.LocalId;
    public NodeConfig Config => config;
    public VectorClock Clock { get; } = new();
    public IReadOnlyDictionary<ulong, PeerInfo> Peers => peers;

    /// <summary>Источник состояния своего шарда для Heartbeat (у хоста шарда — из серверной части через IGameNetwork).</summary>
    public Func<HeartbeatBody?>? HeartbeatSource { get; set; }

    /// <summary>
    /// Получатель Transfer* и Nack по переносу: (шард отправителя, SteamID его хоста, тип, тело). У хоста шарда — туннель
    /// в серверную часть плагина (IGameNetwork), в тестах — TransferManager напрямую.
    /// </summary>
    public Action<ushort, ulong, MsgType, byte[]>? TransferSink { get; set; }

    /// <summary>Получатель типов журнала этапа 4 (LedgerService): пир с рукопожатием, конверт, время.</summary>
    public Action<PeerInfo, Envelope, TimeSpan>? LedgerSink { get; set; }

    /// <summary>Рукопожатие с пиром состоялось (в обе стороны) — повод попросить у него пропущенное (KO15).</summary>
    public event Action<PeerInfo, TimeSpan>? PeerReady;

    /// <summary>Рассылка всем готовым пирам — и хостам шардов, и игрокам (KO10). Вернуть, скольким ушло.</summary>
    public int Broadcast(MsgType type, byte[] payload)
    {
        var targets = peers.Values.Where(p => p.Status is PeerStatus.Ready or PeerStatus.Unavailable).ToList();
        foreach (var p in targets) { SendTo(p.Id, type, payload); }
        return targets.Count;
    }

    /// <summary>Отправить одному пиру (ответ на SyncRequest, сверка).</summary>
    public void Send(ulong peer, MsgType type, byte[] payload) => SendTo(peer, type, payload);

    /// <summary>Отправить тело хосту шарда <paramref name="shard"/> (0 — всем хостам шардов). false — такого готового пира нет.</summary>
    public bool SendToShard(ushort shard, MsgType type, byte[] payload)
    {
        var targets = peers.Values
            .Where(p => p.Status == PeerStatus.Ready && p.Hello is { Role: NodeRole.ShardHost } h && (shard == 0 || h.ShardId == shard))
            .ToList();
        foreach (var p in targets) { SendTo(p.Id, type, payload); }
        if (targets.Count == 0)
        {
            log($"{type} -> shard {(shard == 0 ? "all" : shard.ToString())}: no ready shard host, not sent");
            Tm.Warn("bus", "send.nohost", ("type", type), ("shard", shard));
        }
        return targets.Count > 0;
    }

    /// <summary>Начать рукопожатие с пиром.</summary>
    public void Connect(ulong peer)
    {
        if (config.Campaign == 0)
        {
            log($"hello -> {peer}: not sent, no campaign on this node yet");
            return;
        }
        var info = GetOrAddPeer(peer);
        info.Status = PeerStatus.Connecting;
        info.HandshakeOps.Clear();
        info.Challenge = NewNonce();
        info.Dialing = true;
        info.HelloSent = 0;
        info.NextHelloAt = null;   // срок — от первого Tick после Connect
        SendHello(info);
    }

    private void SendHello(PeerInfo info)
    {
        // Повтор — с тем же вызовом: ответ на любой из наших Hello проходит проверку (запоздавший HelloOk не станет отказом).
        info.Challenge ??= NewNonce();
        info.HelloSent++;
        info.HandshakeOps.Add(SendTo(info.Id, MsgType.Hello, (SelfHello() with { Nonce = info.Challenge }).Encode()));
        log($"hello -> {info.Id} ({CampaignKey.Hex(config.Campaign)}){(info.HelloSent > 1 ? $", retry {info.HelloSent - 1}" : "")}");
        if (info.HelloSent > 1) { Tm.Info("coord", "hello.retry", ("peer", info.Label), ("n", info.HelloSent - 1)); }
    }

    /// <summary>Своё Hello: адреса — от каналов транспорта (MultiTransport); у простого транспорта их нет.</summary>
    private HelloBody SelfHello() => transport is IRoutes r ? config.Self with { Addresses = r.LocalAddresses } : config.Self;

    /// <summary>
    /// Рукопожатие по адресу канала, личность пира неизвестна (ручной «ip:порт», KO64): канал наберёт адрес, пир назовётся
    /// в приветствии соединения — тогда Connect (Tick). Steam-адрес — сразу личность.
    /// </summary>
    public void ConnectAddress(NodeAddress address)
    {
        if (transport is not IRoutes r)
        {
            log($"connect {address}: this transport has no channels");
            return;
        }
        r.Dial(address);
    }

    /// <summary>Узнанные каналами пиры (набор по адресу прошёл): рукопожатие, если его ещё нет.</summary>
    private void ConnectDiscovered()
    {
        if (transport is not IRoutes r) { return; }
        while (r.TryTakeDiscovered(out ulong id))
        {
            if (id == Id || (peers.TryGetValue(id, out var p) && p.Status is PeerStatus.Ready or PeerStatus.Connecting)) { continue; }
            log($"channel found node {id}: handshake");
            Connect(id);
        }
    }

    /// <summary>Повтор Hello тем, кому мы звонили и кто ещё не готов (Q91); готов или отказал — звонок окончен.</summary>
    private void RetryHellos(TimeSpan now)
    {
        foreach (var p in peers.Values.Where(p => p.Dialing))
        {
            if (p.Status != PeerStatus.Connecting) { p.Dialing = false; continue; }
            if (p.NextHelloAt is not { } due)
            {
                p.NextHelloAt = now + config.HelloRetry;
                continue;
            }
            if (now < due) { continue; }
            SendHello(p);
            // 5, 10, 20, 40, 60, 60… с: без шторма по пиру, который так и не поднимется.
            var wait = TimeSpan.FromTicks(Math.Min(config.HelloRetryMax.Ticks, config.HelloRetry.Ticks << Math.Min(p.HelloSent - 1, 16)));
            p.NextHelloAt = now + wait;
        }
    }

    public void Tick(TimeSpan now)
    {
        lastNow = now;
        while (transport.TryReceive(out ulong from, out byte[] frame))
        {
            Receive(from, frame, now);
        }
        ConnectDiscovered();
        RetryHellos(now);

        if (config.Self.Role == NodeRole.ShardHost && HeartbeatSource is not null)
        {
            nextHeartbeatAt ??= now;
            if (now >= nextHeartbeatAt)
            {
                nextHeartbeatAt = now + config.HeartbeatInterval;
                if (HeartbeatSource() is { } hb)
                {
                    // J111 (KO71): соседи — готовые хосты шардов с адресами из их Hello (Steam — сам id), кроме самого получателя.
                    var neighbours = peers.Values.Where(p => p.Status == PeerStatus.Ready && p.Hello is { Role: NodeRole.ShardHost })
                        .Select(p => new Neighbour(p.Id, p.Hello!.Addresses)).ToList();
                    byte[] plain = hb.Encode();
                    int sent = 0;
                    foreach (var p in peers.Values.Where(p => p.Status is PeerStatus.Ready or PeerStatus.Unavailable))
                    {
                        var others = neighbours.Where(n => n.Id != p.Id).Take(HeartbeatBody.MaxNeighbours).ToList();
                        SendTo(p.Id, MsgType.Heartbeat, others.Count == 0 ? plain : (hb with { Neighbours = others }).Encode());
                        sent++;
                    }
                    Tm.Dbg("coord", "hb.sent", ("peers", sent), ("state", hb.State), ("players", hb.Players));
                }
            }
        }

        foreach (var p in peers.Values)
        {
            // Пропуск: период + полпериода допуска без heartbeat — по событию на каждый пропущенный период (J50).
            if (p.Status is PeerStatus.Ready or PeerStatus.Unavailable && p.LastHeartbeatAt is { } seen
                && now - seen > config.HeartbeatInterval * (p.Missed + 1) + config.HeartbeatInterval / 2)
            {
                p.Missed++;
                Tm.Warn("coord", "hb.missed", ("peer", p.Label), ("n", p.Missed), ("age_s", (now - seen).TotalSeconds));
            }
            if (p.Status == PeerStatus.Ready && p.LastHeartbeatAt is { } last && now - last > config.Deadline)
            {
                p.Status = PeerStatus.Unavailable;
                log(FormattableString.Invariant($"shard {p.LastHeartbeat?.ShardId} (peer {p.Id}) UNAVAILABLE: missed {config.MissedHeartbeatsLimit} heartbeats, last {(now - last).TotalSeconds:0.0}s ago"));
                Tm.Warn("coord", "peer.unavailable", ("peer", p.Label), ("id", p.Id), ("age_s", (now - last).TotalSeconds));
            }
        }
    }

    private void Receive(ulong from, byte[] frame, TimeSpan now)
    {
        Tm.Count("bus.rx_bytes_s", frame.Length);
        Tm.Count("bus.rx_msgs_s");
        Envelope env;
        try
        {
            env = Envelope.Decode(frame);
        }
        catch (MalformedFrameException e)
        {
            log($"drop malformed frame from {from}: {e.Message}");
            Tm.Error("bus", "frame.malformed", ("from", from), ("bytes", frame.Length), ("error", e.Message));
            return;
        }

        if (env.From != from)
        {
            log($"drop frame: envelope from={env.From} but transport identity={from}");
            Tm.Error("bus", "frame.spoof", ("from", from), ("envelope_from", env.From), ("type", env.Type));
            return;
        }
        if (env.Proto != ProtocolVersion)
        {
            RefuseEnvelope(from, env, $"protocol {env.Proto} != {ProtocolVersion}");
            Tm.Error("bus", "envelope.protocol", ("from", from), ("proto", env.Proto));
            return;
        }
        if (env.Campaign != config.Campaign || config.Campaign == 0)
        {
            RefuseEnvelope(from, env, $"campaign {CampaignKey.Hex(env.Campaign)} != {CampaignKey.Hex(config.Campaign)}");
            Tm.Error("bus", "envelope.campaign", ("from", from), ("campaign", env.Campaign));
            return;
        }

        var peer = GetOrAddPeer(from);
        if (env.Op.Origin == from)
        {
            if (env.Op.Seq <= peer.MaxSeqSeen)
            {
                log($"drop duplicate op {env.Op}");
                Tm.Dbg("bus", "frame.dup", ("from", from), ("op", env.Op), ("type", env.Type));
                return;
            }
            peer.MaxSeqSeen = env.Op.Seq;
        }
        Clock.Merge(env.Clock);
        Tm.Dbg("bus", "rx", ("from", peer.Label), ("type", env.Type), ("bytes", frame.Length));

        switch (env.Type)
        {
            case MsgType.Hello:
            case MsgType.HelloOk:
                OnHello(peer, env, now);
                break;
            case MsgType.HelloProof:
                OnProof(peer, env, now);
                break;
            case MsgType.Heartbeat:
                OnHeartbeat(peer, env, now);
                break;
            case MsgType.Nack:
                var nack = AckBody.Decode(env.Payload);
                log($"peer {from} refused op {nack.Ref}: {nack.Reason}");
                Tm.Warn("coord", "nack", ("peer", peer.Label), ("op", nack.Ref), ("reason", nack.Reason));
                if (peer.HandshakeOps.Contains(nack.Ref))
                {
                    peer.Status = PeerStatus.Rejected;
                    peer.RejectReason = nack.Reason;
                }
                else
                {
                    ToTransferSink(peer, env);
                }
                break;
            case MsgType.TransferBegin:
            case MsgType.TransferAccept:
            case MsgType.TransferCommit:
            case MsgType.TransferAbort:
            case MsgType.ShardMerge:   // обратное слияние SH50 (ИЗМЕНЕНИЯ J86) — тем же туннелем к серверу шарда
            case MsgType.CharacterSeek: // где персонаж игрока PE39 (ИЗМЕНЕНИЯ J105)
                ToTransferSink(peer, env);
                break;
            case MsgType.SyncRequest:
            case MsgType.SyncBatch:
            case MsgType.QuotaGrant:
            case MsgType.Spend:
            case MsgType.RepDelta:
            case MsgType.Reconcile:
            case MsgType.TerminalText:
            case MsgType.WorldStep:   // WorldDelta, CLAUDE.md KO44 (ИЗМЕНЕНИЯ J68)
                if (peer.Status is not (PeerStatus.Ready or PeerStatus.Unavailable) || LedgerSink is null)
                {
                    log($"drop {env.Type} from {from}: {(LedgerSink is null ? "no ledger on this node" : "no handshake (" + peer.Status + ")")}");
                    Tm.Warn("bus", "frame.drop", ("from", peer.Label), ("type", env.Type), ("reason", LedgerSink is null ? "no ledger" : "no handshake"));
                    break;
                }
                try
                {
                    LedgerSink(peer, env, now);
                }
                catch (MalformedFrameException e)
                {
                    log($"drop malformed {env.Type} from {from}: {e.Message}");
                    Tm.Error("bus", "body.malformed", ("from", peer.Label), ("type", env.Type), ("error", e.Message));
                }
                break;
            default:
                log($"drop {env.Type} from {from}: not implemented in stage 2");
                Tm.Warn("bus", "frame.drop", ("from", peer.Label), ("type", env.Type), ("reason", "not implemented"));
                break;
        }
    }

    /// <summary>
    /// Hello: пир просит доказать кампанию — отвечаем HelloOk со своим ответом и своим вызовом. HelloOk: проверяем его ответ на
    /// наш вызов -> пир готов, отвечаем HelloProof на его вызов. Без верного ответа пир не принимается (KO41, J59).
    /// </summary>
    private void OnHello(PeerInfo peer, Envelope env, TimeSpan now)
    {
        HelloBody body;
        try
        {
            body = HelloBody.Decode(env.Payload);
        }
        catch (MalformedFrameException e)
        {
            Refuse(peer.Id, env.Op, "malformed hello: " + e.Message);
            return;
        }

        if (config.Self.MismatchWith(body) is { } reason)
        {
            Reject(peer, env.Op, reason);
            return;
        }
        if (body.Nonce.Length != CampaignKey.NonceBytes)
        {
            Reject(peer, env.Op, "campaign proof: no challenge in hello");
            return;
        }

        if (env.Type == MsgType.Hello)
        {
            // Пир (заново) входит: до ответа на наш вызов он не готов — даже если был готов (перезапуск, KO30).
            if (peer.Status != PeerStatus.Connecting) { log($"peer {peer.Id} handshakes again (was {peer.Status})"); }
            peer.Hello = body;
            peer.Status = PeerStatus.Connecting;
            peer.Challenge ??= NewNonce();
            byte[] challenge = peer.Challenge;
            Prove(peer, body.Nonce, mac => peer.HandshakeOps.Add(
                SendTo(peer.Id, MsgType.HelloOk, (SelfHello() with { Nonce = challenge, Proof = mac }).Encode())));
            return;
        }

        // Свой ответ — сразу, до проверки чужого: он привязан к паре SteamID и вызову пира и никому больше не годится, а
        // пир без секрета так увидит отказ у себя в логе, а не повиснет (KO41).
        Prove(peer, body.Nonce, mac =>
        {
            var w = new WireWriter();
            w.Bytes(mac);
            peer.HandshakeOps.Add(SendTo(peer.Id, MsgType.HelloProof, w.ToArray()));
        });
        if (peer.Answered)
        {
            // HelloOk на наш повторный Hello (Q91): пир уже доказал кампанию — проверять нечего; HelloProof выше ушёл, пир,
            // начавший рукопожатие заново от этого Hello, станет готов и у себя.
            Tm.Dbg("coord", "hellook.extra", ("peer", peer.Label));
            return;
        }
        Verify(peer, body.Proof, env.Op, () => Ready(peer, body, env.Type, now));
    }

    private void OnProof(PeerInfo peer, Envelope env, TimeSpan now)
    {
        byte[] proof;
        try
        {
            var r = new WireReader(env.Payload);
            proof = r.Bytes();
            r.ExpectEnd();
        }
        catch (MalformedFrameException e)
        {
            Refuse(peer.Id, env.Op, "malformed proof: " + e.Message);
            return;
        }
        if (peer.Answered)
        {
            // Встречное рукопожатие или ответ на повторный Hello (Q91): пир уже доказал кампанию — лишний ответ не нужен.
            Tm.Dbg("coord", "proof.extra", ("peer", peer.Label));
            return;
        }
        if (peer.Hello is not { } body)
        {
            Reject(peer, env.Op, "campaign proof without hello");
            return;
        }
        Verify(peer, proof, env.Op, () => Ready(peer, body, env.Type, now));
    }

    /// <summary>Ответ пиру на его вызов: мы доказываем, он проверяет. Ответа у ключа нет — рукопожатие стоит, строка в лог.</summary>
    private void Prove(PeerInfo peer, byte[] nonce, Action<byte[]> send) =>
        config.Proof.Mac(nonce, Id, peer.Id, mac =>
        {
            if (mac is null)
            {
                log($"campaign proof for {peer.Id}: no answer from the campaign key, handshake stopped");
                Tm.Warn("coord", "proof.unavailable", ("peer", peer.Label));
                return;
            }
            send(mac);
        });

    /// <summary>Проверка ответа пира на наш вызов; вызов одноразовый. Неверно — пир не принят, строка в лог (KO41).</summary>
    private void Verify(PeerInfo peer, byte[] received, OpId op, Action ok)
    {
        if (peer.Challenge is not { } challenge)
        {
            Reject(peer, op, "campaign proof: no challenge outstanding");
            return;
        }
        peer.Challenge = null;
        peer.Verifying = true;
        config.Proof.Mac(challenge, peer.Id, Id, expected =>
        {
            peer.Verifying = false;
            if (expected is null)
            {
                log($"campaign proof of {peer.Id}: cannot check, no answer from the campaign key");
                Tm.Warn("coord", "proof.unavailable", ("peer", peer.Label));
                peer.Status = PeerStatus.Rejected;
                peer.RejectReason = "campaign proof not checked";
                return;
            }
            if (received.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(received, expected))
            {
                Reject(peer, op, $"campaign proof failed: peer has no secret of campaign {CampaignKey.Hex(config.Campaign)}");
                return;
            }
            ok();
        });
    }

    private void Ready(PeerInfo peer, HelloBody body, MsgType kind, TimeSpan now)
    {
        peer.Hello = body;
        peer.Status = PeerStatus.Ready;
        peer.RejectReason = null;
        // Адреса пира — только от доказавшего кампанию (KO41): по ним выбирается и меняется канал к нему (KO61).
        if (transport is IRoutes routes && body.Addresses.Count > 0) { routes.Learn(peer.Id, body.Addresses); }
        log($"handshake ok with {peer.Id}: role={body.Role} shard={body.ShardId} mod={body.ModVersion}, campaign proof ok ({kind})");
        Tm.Info("coord", "handshake", ("peer", peer.Label), ("id", peer.Id), ("role", body.Role), ("mod", body.ModVersion), ("kind", kind));
        PeerReady?.Invoke(peer, now);
    }

    private void Reject(PeerInfo peer, OpId op, string reason)
    {
        peer.Status = PeerStatus.Rejected;
        peer.RejectReason = reason;
        log($"node {peer.Id} NOT ADMITTED: {reason}");
        Tm.Error("coord", "peer.rejected", ("peer", peer.Label), ("id", peer.Id), ("reason", reason));
        Refuse(peer.Id, op, reason);
    }

    private static byte[] NewNonce() => RandomNumberGenerator.GetBytes(CampaignKey.NonceBytes);

    private void OnHeartbeat(PeerInfo peer, Envelope env, TimeSpan now)
    {
        if (peer.Status is not (PeerStatus.Ready or PeerStatus.Unavailable))
        {
            log($"drop heartbeat from {peer.Id}: no handshake ({peer.Status})");
            Tm.Warn("coord", "hb.drop", ("peer", peer.Label), ("status", peer.Status));
            return;
        }
        var hb = HeartbeatBody.Decode(env.Payload);
        if (peer.Status == PeerStatus.Unavailable)
        {
            log($"shard {hb.ShardId} (peer {peer.Id}) available again");
            Tm.Info("coord", "peer.available", ("peer", peer.Label), ("id", peer.Id), ("missed", peer.Missed));
            peer.Status = PeerStatus.Ready;
        }
        double? gap = peer.LastHeartbeatAt is { } prev ? (now - prev).TotalSeconds : null;
        if (gap is { } g) { Tm.Observe($"hb.gap_s{{{peer.Label}}}", g); }
        Tm.Dbg("coord", "hb.recv", ("peer", peer.Label), ("gap_s", gap), ("state", hb.State), ("players", hb.Players), ("cpu", hb.CpuPercent));
        peer.Missed = 0;
        peer.LastHeartbeat = hb;
        peer.LastHeartbeatAt = now;
        peer.HeartbeatsReceived++;
        log($"heartbeat <- {peer.Id}: {hb} clock={env.Clock}");
        LinkNeighbours(peer, hb);
    }

    /// <summary>
    /// J111 (KO71): соседи из Heartbeat доказавшего кампанию хоста — незнакомым рукопожатие (их кампанию проверит оно же);
    /// адреса — маршрутам до него, как адреса Hello. Знакомые (готовые, звоним, недоступные, отказавшие) не трогаем.
    /// </summary>
    private void LinkNeighbours(PeerInfo from, HeartbeatBody hb)
    {
        if (!config.LinkNeighbours || config.Self.Role != NodeRole.ShardHost || from.Hello is not { Role: NodeRole.ShardHost }) { return; }
        foreach (var n in hb.Neighbours)
        {
            if (n.Id == Id || n.Id == from.Id || peers.ContainsKey(n.Id)) { continue; }
            if (transport is IRoutes routes && n.Addresses.Count > 0) { routes.Learn(n.Id, n.Addresses); }
            log($"neighbour {n.Id} of shard {hb.ShardId} (peer {from.Id}): handshake");
            Tm.Info("coord", "neighbour.link", ("via", from.Label), ("id", n.Id));
            Connect(n.Id);
        }
    }

    private void ToTransferSink(PeerInfo peer, Envelope env)
    {
        if (peer.Status is not (PeerStatus.Ready or PeerStatus.Unavailable) || peer.Hello is not { Role: NodeRole.ShardHost } hello)
        {
            log($"drop {env.Type} from {peer.Id}: not a shard host with handshake ({peer.Status})");
            return;
        }
        if (TransferSink is null)
        {
            log($"drop {env.Type} from {peer.Id}: no transfer sink on this node");
            return;
        }
        TransferSink(hello.ShardId, peer.Id, env.Type, env.Payload);
    }

    // ИЗМЕНЕНИЯ J59: на Nack с чужим конвертом не отвечаем — у соседа наш Nack тоже чужой, и они перекидывались бы Nack без конца
    // (живой самотест --foreign: шарды разных кампаний). Отказ уже дошёл до него первым Nack.
    private void RefuseEnvelope(ulong from, Envelope env, string reason)
    {
        if (env.Type == MsgType.Nack)
        {
            log($"drop nack from {from}: {reason}");
            return;
        }
        Refuse(from, env.Op, reason);
    }

    private void Refuse(ulong to, OpId op, string reason)
    {
        log($"refuse {to}: {reason}");
        Tm.Warn("coord", "refuse", ("peer", to), ("reason", reason));
        SendTo(to, MsgType.Nack, new AckBody(op, reason).Encode());
    }

    private OpId SendTo(ulong peer, MsgType type, byte[] payload)
    {
        var op = new OpId(Id, ++seq);
        var env = new Envelope(ProtocolVersion, config.Campaign, Id, op, Clock.Copy(), type, payload);
        byte[] frame = env.Encode();
        Tm.Count("bus.tx_bytes_s", frame.Length);
        Tm.Count("bus.tx_msgs_s");
        Tm.Dbg("bus", "tx", ("to", peers.TryGetValue(peer, out var p) ? p.Label : peer.ToString()), ("type", type), ("bytes", frame.Length));
        transport.Send(peer, frame);

        return op;
    }

    private PeerInfo GetOrAddPeer(ulong id)
    {
        if (!peers.TryGetValue(id, out var p))
        {
            p = new PeerInfo(id);
            peers[id] = p;
        }
        return p;
    }
}

/// <summary>Менеджер переноса прямо на узле (тесты; будущий узел, где сервер и узел в одном процессе).</summary>
public sealed class NodeTransferLink(CoordinatorNode node) : ITransferLink
{
    public void Send(ushort toShard, MsgType type, byte[] payload) => node.SendToShard(toShard, type, payload);
}
