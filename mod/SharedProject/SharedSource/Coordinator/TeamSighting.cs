// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Видимость команд на карте кампании (PL18, SV17, ИЗМЕНЕНИЯ J72). Без типов игры — компилируется и в тесты.
//   позиция шарда — из Heartbeat координатора (номер локации в Map.Locations), НЕ из слияния карты;
//   команда А видит команду Б, только если у обеих есть исправный включённый терминал дальней связи («У обеих команд.»,
//   Lenin40k, 08.12, J69): флаг Б — в её Heartbeat, флаг А — у сервера шарда А, он и отбирает, что показать своим клиентам.

namespace CampaignShards.Coordinator;

/// <summary>Команда другого шарда: номер шарда, номер локации на карте (-1 — неизвестна), имя локации, есть ли терминал.</summary>
public sealed record TeamSighting(ushort Shard, int LocationIndex, string Location, bool Terminal)
{
    /// <summary>Предел списка в кадре: шардов в кампании единицы, 64 — с запасом.</summary>
    public const int Max = 64;

    /// <summary>Что знает узел: хосты шардов с рукопожатием (Ready) и Heartbeat, кроме своего шарда; по номеру шарда.</summary>
    public static List<TeamSighting> FromPeers(IEnumerable<PeerInfo> peers, ushort ownShard) =>
        peers
            .Where(p => p.Status == PeerStatus.Ready && p.Hello is { Role: NodeRole.ShardHost } && p.LastHeartbeat is { } hb && hb.ShardId != ownShard)
            .Select(p => p.LastHeartbeat!)
            .GroupBy(hb => hb.ShardId)
            .Select(g => g.Last())
            .OrderBy(hb => hb.ShardId)
            .Take(Max)
            .Select(hb => new TeamSighting(hb.ShardId, hb.LocationIndex, hb.Location, hb.Terminal))
            .ToList();

    /// <summary>Кого показать команде шарда: никого без своего терминала; иначе — команды с терминалом (у обеих).</summary>
    public static List<TeamSighting> Visible(bool ownTerminal, IEnumerable<TeamSighting> known, ushort ownShard) =>
        ownTerminal ? known.Where(s => s.Terminal && s.Shard != ownShard).ToList() : [];

    public static byte[] Encode(IReadOnlyCollection<TeamSighting> list)
    {
        var w = new WireWriter();
        w.U16((ushort)Math.Min(list.Count, Max));
        foreach (var s in list.Take(Max))
        {
            w.U16(s.Shard);
            w.U32(unchecked((uint)s.LocationIndex));
            w.Str(s.Location);
            w.U8(s.Terminal ? (byte)1 : (byte)0);
        }
        return w.ToArray();
    }

    public static List<TeamSighting> Decode(byte[] b)
    {
        var r = new WireReader(b);
        int n = r.U16();
        if (n > Max) { throw new MalformedFrameException($"{n} sightings > {Max}"); }
        var list = new List<TeamSighting>(n);
        for (int i = 0; i < n; i++) { list.Add(new TeamSighting(r.U16(), unchecked((int)r.U32()), r.Str(), r.U8() != 0)); }
        r.ExpectEnd();
        return list;
    }

    /// <summary>Строка окна мода: «команда — локация» (J72).</summary>
    public string Line => $"shard {Shard} — {(Location.Length == 0 ? "?" : Location)}";
}
