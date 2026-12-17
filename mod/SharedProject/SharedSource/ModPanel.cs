// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Общая часть окна мода и команд F3 (PL12, J60): разбор ввода и строки состояния, банка, хостов, целей переноса.
// Без типов игры — компилируется и в тесты; окно (ModWindow) и команды (PluginClient) зовут одно и то же.
using System.Globalization;
using CampaignShards.Coordinator;

namespace CampaignShards;

/// <summary>Живой хост кампании из Steam-лобби (KO43): имя сервера, SteamID владельца (как строка лобби), игроки.</summary>
public sealed record FoundHost(string ServerName, string HostId, string Players, string MaxPlayers)
{
    /// <summary>SteamID64 для shards_connect; null — владелец лобби не разобрался как SteamID.</summary>
    public ulong? SteamId => ModPanel.TryParseSteamId(HostId, out ulong id) ? id : null;

    public string Line => $"  '{ServerName}' host {HostId}, players {Players}/{MaxPlayers} -> shards_connect {HostId}";
}

/// <summary>Шард, куда можно переносить: известен по рукопожатию с его хостом (Hello) и последнему Heartbeat.</summary>
public sealed record TransferTarget(ushort Shard, string Line);

public static class ModPanel
{
    /// <summary>Сколько последних строк лога мода помнит окно.</summary>
    public const int RecentCapacity = 12;

    private static readonly Queue<string> recent = new();

    /// <summary>Строка лога мода (Plugin.Log) — в память окна; старые вытесняются.</summary>
    public static void Remember(string line)
    {
        lock (recent)
        {
            recent.Enqueue(line);
            while (recent.Count > RecentCapacity) { recent.Dequeue(); }
        }
    }

    public static List<string> Recent()
    {
        lock (recent) { return recent.ToList(); }
    }

    /// <summary>Ванильная причина отказа клиентской команде без права (gh:Barotrauma/BarotraumaShared/SharedSource/DebugConsole.cs:2840).</summary>
    public static string NotPermitted(string command) => $"You're not permitted to use the command \"{command}\"!";

    public static bool TryParseSteamId(string? text, out ulong id) =>
        ulong.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    public static bool TryParseShard(string? text, out ushort shard) =>
        ushort.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out shard);

    /// <summary>Отпечаток для shards_find: аргумент — 16 hex, иначе отпечаток текущей кампании; 0 — искать нечего.</summary>
    public static ulong FindFingerprint(string[] args, ulong current) =>
        args.Length == 1 && ulong.TryParse(args[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong given) ? given : current;

    /// <summary>Кампания этого клиента: отпечаток, номер шарда, роль (KO39–KO43). shard 0 — не в шарде кампании.</summary>
    public static string Campaign(ulong fingerprint, ushort shard, bool host)
    {
        if (fingerprint == 0 || shard == 0) { return "not in a shard of a campaign (join a server with the mod and a campaign)"; }
        return $"campaign {CampaignKey.Hex(fingerprint)}, shard {shard}, role {(host ? "host" : "player")}";
    }

    /// <summary>shards_status: узел, его пиры, рукопожатия и последние Heartbeat.</summary>
    public static List<string> Status(CoordinatorNode? node)
    {
        if (node is null) { return ["coordinator not started (use shards_connect)"]; }
        var lines = new List<string>
        {
            $"node {node.Id} role={node.Config.Self.Role} shard={node.Config.Self.ShardId} campaign {CampaignKey.Hex(node.Config.Campaign)} clock={node.Clock}",
        };
        foreach (var p in node.Peers.Values)
        {
            lines.Add($"  peer {p.Id}: {p.Status}{(p.RejectReason is null ? "" : " (" + p.RejectReason + ")")} heartbeats={p.HeartbeatsReceived} last={p.LastHeartbeat?.ToString() ?? "-"}");
        }
        return lines;
    }

    /// <summary>
    /// shards_bank: журнал (догнан ли, сверщик), общий банк с квотами шардов, репутация, последние сверки.
    /// hostReady — у хоста шарда: сервер ответил на Hello (EconomyHost); у игрока — null.
    /// </summary>
    public static IEnumerable<string> Journal(LedgerService ledger, bool? hostReady)
    {
        var s = ledger.State;
        string ready = hostReady is { } r ? $", ready={r}" : "";
        yield return $"journal{(hostReady is null ? " (player)" : "")}: caught up={ledger.CaughtUp}{ready}, delivered={ledger.Ledger.Delivered}, tail {ledger.Ledger.Tail.Count}, checkpoint {ledger.Ledger.CheckpointClock}, reconciler {ledger.Reconciler()?.ToString() ?? "-"}";
        yield return $"  common bank {s.Total}: " + string.Join(", ", s.Quotas.Select(kv => $"{LedgerOp.Party(kv.Key)}={kv.Value}"));
        foreach (var (f, pn) in s.Rep) { yield return FormattableString.Invariant($"  reputation {f}: {(pn.P - pn.N) / 1000.0:+0.###;-0.###} (P {pn.P}, N {pn.N})"); }
        foreach (string c in ledger.Corrections.TakeLast(5)) { yield return $"  reconcile: {c}"; }
    }

    /// <summary>Шарды, куда переносить: хосты-пиры узла с готовым рукопожатием, кроме своего шарда; по номеру шарда.</summary>
    public static List<TransferTarget> TransferTargets(CoordinatorNode? node, ushort ownShard)
    {
        if (node is null) { return []; }
        return node.Peers.Values
            .Where(p => p.Status == PeerStatus.Ready && p.Hello is { Role: NodeRole.ShardHost } h && h.ShardId != 0 && h.ShardId != ownShard)
            .GroupBy(p => p.Hello!.ShardId)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var hb = g.Select(p => p.LastHeartbeat).FirstOrDefault(b => b is not null);
                string about = hb is null ? "no heartbeat yet" : $"{hb.State}, players {hb.Players}, {hb.Location}";
                return new TransferTarget(g.Key, $"shard {g.Key}: {about}");
            })
            .ToList();
    }
}
