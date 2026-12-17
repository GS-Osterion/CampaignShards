// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Конверт сообщения координатора — ровно поля docs/протокол.md п.3: proto, campaign, from, op, clock, type, payload.
// Протокол 2 (J59): campaign — отпечаток кампании (8 байт, KO39), а не Guid; рукопожатие — вызов-ответ (HelloProof).
namespace CampaignShards.Coordinator;

/// <summary>
/// Типы сообщений docs/протокол.md п.3. Номера закреплены; обрабатываются Hello, HelloOk, Heartbeat, Nack (этап 2), Transfer* (этап 3), журнал этапа 4
/// (SyncRequest/SyncBatch, QuotaGrant, Spend, RepDelta, Reconcile) и TerminalText (этап 5, операция журнала вида Text, J48).
/// Остальные — места под следующие этапы, узел их пока отбрасывает с записью в лог.
/// </summary>
public enum MsgType : byte
{
    Hello = 1,
    HelloOk = 2,
    Heartbeat = 3,
    SyncRequest = 4,
    SyncBatch = 5,
    TransferBegin = 6,
    TransferAccept = 7,
    TransferCommit = 8,
    TransferAbort = 9,
    QuotaGrant = 10,
    Spend = 11,
    RepDelta = 12,
    StepLease = 13,
    StepGrant = 14,
    StepRelease = 15,
    WorldStep = 16,
    TerminalText = 17,
    Ack = 18,
    Nack = 19,
    /// <summary>Сверка состояния раз в 10 минут: хеш состояния + исправление; сверщик — изначальный хост или раньше всех вошедший (KO11, J25, J27). Место оставлено, в этапе 2 не делается (CLAUDE.md KO19, ИЗМЕНЕНИЯ J30).</summary>
    Reconcile = 20,
    /// <summary>Ответ на вызов рукопожатия (KO39, J59): HMAC секрета кампании на nonce пира; у HelloOk ответ — в теле.</summary>
    HelloProof = 21,
    /// <summary>
    /// Обратное слияние (SH50, J86): прибывший к станции шард -> шард, стоящий у неё, — предложение (MergeBody.Offer);
    /// тот -> прибывшему — пакет своего сейва кусками (MergeBody.Chunk). Узел пересылает его серверу шарда, как Transfer*.
    /// </summary>
    ShardMerge = 22,
    /// <summary>
    /// Где персонаж игрока (J105, PE39): Ask всем, Here спросившему, Pull держателю (CharacterSeekBody). Узел пересылает его
    /// серверу шарда, как Transfer*.
    /// </summary>
    CharacterSeek = 23,
}

/// <summary>Уникальный номер операции: SteamID источника + порядковый номер; повтор не применяется дважды.</summary>
public readonly record struct OpId(ulong Origin, ulong Seq)
{
    public void Write(WireWriter w) { w.U64(Origin); w.U64(Seq); }
    public static OpId Read(WireReader r) => new(r.U64(), r.U64());
    public override string ToString() => $"{Origin}#{Seq}";
}

public sealed record Envelope(ushort Proto, ulong Campaign, ulong From, OpId Op, VectorClock Clock, MsgType Type, byte[] Payload)
{
    public byte[] Encode()
    {
        var w = new WireWriter();
        w.U16(Proto);
        w.U64(Campaign);
        w.U64(From);
        Op.Write(w);
        Clock.Write(w);
        w.U8((byte)Type);
        w.Bytes(Payload);
        return w.ToArray();
    }

    public static Envelope Decode(byte[] frame)
    {
        var r = new WireReader(frame);
        ushort proto = r.U16();
        ulong campaign = r.U64();
        ulong from = r.U64();
        OpId op = OpId.Read(r);
        VectorClock clock = VectorClock.Read(r);
        var type = (MsgType)r.U8();
        byte[] payload = r.Bytes();
        r.ExpectEnd();
        return new Envelope(proto, campaign, from, op, clock, type, payload);
    }
}
