// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Видимость команд на карте кампании на сервере шарда (PL18, SV17, ИЗМЕНЕНИЯ J72).
//   клиент-хост шарда знает другие шарды по Heartbeat координатора (номер локации, есть ли у них терминал) и шлёт список
//   сюда кадром Teams; сервер отбирает видимых — только если и у его команды есть исправный включённый терминал
//   (TerminalAgent.HasWorking; «У обеих команд.», J69) — и рассылает своим клиентам тем же кадром. Клиент рисует их
//   на карте кампании официальным хуком PluginCampaignMapDrawLocation и пишет в окне мода.
using System.Diagnostics;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class TeamsAgent(ushort ownShard, Func<bool> ownTerminal)
{
    /// <summary>Как часто слать клиентам: новый игрок получает список не позже периода.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(2);

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TimeSpan nextSend;
    private string lastKey = "";

    /// <summary>Что знает хост шарда о других шардах (по Heartbeat).</summary>
    public List<TeamSighting> Known { get; private set; } = [];

    /// <summary>Кого видят клиенты этого шарда сейчас.</summary>
    public List<TeamSighting> Visible { get; private set; } = [];

    /// <summary>Кадр от клиента: принимается только от владельца сервера — клиента-хоста шарда.</summary>
    public void OnFrame(TeamsNet frame, Client sender)
    {
        if (GameMain.Server?.OwnerConnection is not { } owner || sender.Connection != owner)
        {
            Plugin.Log($"drop teams frame from {sender.Name}: not the shard host");
            return;
        }
        try
        {
            SetKnown(TeamSighting.Decode(frame.Payload ?? []));
        }
        catch (MalformedFrameException e)
        {
            Plugin.Log($"drop teams frame: {e.Message}");
        }
    }

    /// <summary>Список от хоста шарда (или от узла самотеста в этом же процессе).</summary>
    public void SetKnown(List<TeamSighting> known) => Known = known;

    public void Update()
    {
        Visible = TeamSighting.Visible(ownTerminal(), Known, ownShard);
        string key = string.Join(";", Visible.Select(s => $"{s.Shard}@{s.LocationIndex}"));
        if (key != lastKey)
        {
            lastKey = key;
            Plugin.Log($"teams on the map: {(Visible.Count == 0 ? "none" : string.Join(", ", Visible.Select(s => s.Line)))} (own terminal {(ownTerminal() ? "on" : "off")}, known {Known.Count})");
            Tm.Info("teams", "visible", ("count", Visible.Count), ("known", Known.Count), ("terminal", ownTerminal()));
            nextSend = TimeSpan.Zero;
        }
        TimeSpan now = clock.Elapsed;
        if (now < nextSend || GameMain.Server is null || GameMain.Server.ConnectedClients.Count == 0) { return; }
        nextSend = now + Period;
        Plugin.GameNetwork.Broadcast(NetworkHeaders.Teams, new TeamsNet { Payload = TeamSighting.Encode(Visible) });
    }
}
