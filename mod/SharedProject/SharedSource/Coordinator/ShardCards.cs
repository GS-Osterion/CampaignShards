// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Шарды кампании для окна мода игрока (ИЗМЕНЕНИЯ J109, CLAUDE.md PE48): игроку не нужен свой узел координатора и ванильный
// публичный список серверов — хост шарда отдаёт своему серверу то, что знает по Heartbeat других хостов (имя сервера, игроки,
// локация), сервер — каждому своему игроку вместе с «можно ли туда переподключить именно его» (точки входа PE38).
// Так виден и шард без публикации в списке серверов (приватный, с паролем, не в мастер-списке).
namespace CampaignShards.Coordinator;

/// <summary>Другой шард кампании, как его видит игрок: номер, состояние, игроки, локация, имя сервера; Reachable — есть куда переподключить.</summary>
public sealed record ShardCard(ushort Shard, ShardState State, ushort Players, string Location, string Name, string PlayerNames, bool Reachable = true)
{
    /// <summary>Шардов в кампании единицы; 64 — с запасом (как TeamSighting.Max).</summary>
    public const int Max = 64;

    /// <summary>Что знает узел хоста: хосты шардов с рукопожатием и Heartbeat, кроме своего шарда; по номеру шарда.</summary>
    public static List<ShardCard> FromPeers(IEnumerable<PeerInfo> peers, ushort ownShard) =>
        peers
            .Where(p => p.Status == PeerStatus.Ready && p.Hello is { Role: NodeRole.ShardHost } && p.LastHeartbeat is { ShardId: not 0 } hb && hb.ShardId != ownShard)
            .Select(p => p.LastHeartbeat!)
            .GroupBy(hb => hb.ShardId)
            .Select(g => g.Last())
            .OrderBy(hb => hb.ShardId)
            .Take(Max)
            .Select(hb => new ShardCard(hb.ShardId, hb.State, hb.Players, hb.Location, hb.Name, string.Join(", ", hb.PlayerNames), hb.Joins.Count > 0))
            .ToList();

    /// <summary>Тело кадра «шарды кампании» клиент-хост -> свой сервер.</summary>
    public static byte[] Encode(IReadOnlyCollection<ShardCard> list)
    {
        var w = new WireWriter();
        w.U16((ushort)Math.Min(list.Count, Max));
        foreach (var c in list.Take(Max))
        {
            w.U16(c.Shard);
            w.U8((byte)c.State);
            w.U16(c.Players);
            w.Str(c.Location);
            w.Str(c.Name);
            w.Str(c.PlayerNames);
            w.U8(c.Reachable ? (byte)1 : (byte)0);
        }
        return w.ToArray();
    }

    public static List<ShardCard> Decode(byte[] b)
    {
        var r = new WireReader(b);
        int n = r.U16();
        if (n > Max) { throw new MalformedFrameException($"{n} shard cards > {Max}"); }
        var list = new List<ShardCard>(n);
        for (int i = 0; i < n; i++) { list.Add(new ShardCard(r.U16(), (ShardState)r.U8(), r.U16(), r.Str(), r.Str(), r.Str(), r.U8() != 0)); }
        r.ExpectEnd();
        return list;
    }

    /// <summary>Строкой — в ванильную структуру TransferStatusNet серверу -> игроку: поля через таб, карточки через перевод строки.</summary>
    public static string Pack(IEnumerable<ShardCard> list) =>
        string.Join("\n", list.Take(Max).Select(c => string.Join("\t",
            c.Shard.ToString(System.Globalization.CultureInfo.InvariantCulture), ((byte)c.State).ToString(System.Globalization.CultureInfo.InvariantCulture),
            c.Players.ToString(System.Globalization.CultureInfo.InvariantCulture), Clean(c.Location), Clean(c.Name), Clean(c.PlayerNames), c.Reachable ? "1" : "0")));

    public static List<ShardCard> Unpack(string? text)
    {
        var list = new List<ShardCard>();
        foreach (string line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] p = line.Split('\t');
            if (p.Length != 7 || !ushort.TryParse(p[0], out ushort shard) || shard == 0 || !byte.TryParse(p[1], out byte state) || !ushort.TryParse(p[2], out ushort players)) { continue; }
            list.Add(new ShardCard(shard, (ShardState)state, players, p[3], p[4], p[5], p[6] == "1"));
        }
        return list;
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
}

/// <summary>Что игрок может сделать с переходом в шард (окно мода, J109): решает сервер, окно лишь не предлагает невозможного.</summary>
[Flags]
public enum MoveActions
{
    None = 0,
    /// <summary>Между раундами — уйти сразу (сейв свежий, PE28), с переподключением.</summary>
    Now = 1,
    /// <summary>Посреди раунда — уйти перед сейвом конца раунда (PE29).</summary>
    AtRoundEnd = 2,
    /// <summary>Посреди раунда на дружественном аванпосте — «Уйти сейчас» (PE30): подобранное за раунд выпадает.</summary>
    LeaveNow = 4,
    /// <summary>Уже просил уйти в этот шард в конце раунда — отменить.</summary>
    Cancel = 8,
}

public static class MoveChoice
{
    /// <summary>
    /// Кнопки строки шарда: нет связи до него у этого игрока — ничего; уже ждёт ухода в него — только отмена; в другой шард —
    /// заново (сервер заменит просьбу); раунд идёт — «в конце раунда», на аванпосте ещё «уйти сейчас»; между раундами — сразу.
    /// </summary>
    public static MoveActions For(ShardCard card, bool roundRunning, bool canLeaveNow, ushort pending)
    {
        if (pending == card.Shard) { return MoveActions.Cancel; }
        if (!card.Reachable) { return MoveActions.None; }
        if (!roundRunning) { return MoveActions.Now; }
        return canLeaveNow ? MoveActions.AtRoundEnd | MoveActions.LeaveNow : MoveActions.AtRoundEnd;
    }
}
