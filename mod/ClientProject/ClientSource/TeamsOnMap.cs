// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Чужие команды на карте кампании (PL18, SV17, ИЗМЕНЕНИЯ J72): официальный хук PluginCampaignMapDrawLocation — ваниль зовёт его
// для каждой видимой локации после её значка (gh:Barotrauma/BarotraumaClient/ClientSource/Map/Map/Map.cs:1183), без Harmony.
// Рисуем ванильным ассетом: указатель «вы здесь» (MapGenerationParams.CurrentLocationIndicator) другим цветом и подпись
// «команда шарда N». Кого рисовать — решил сервер шарда (TeamsAgent: терминал у обеих команд), позиция — номер локации из Heartbeat.
using Barotrauma;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace CampaignShards;

internal static class TeamsOnMap
{
    /// <summary>Видимые команды других шардов (ClientCoordinator.OnTeams).</summary>
    public static List<TeamSighting> Visible { get; set; } = [];

    public static void Draw(Location location, CampaignMode campaign, Map map, GUICustomComponent mapContainer, SpriteBatch spriteBatch,
        Vector2 mapIconPosition, float zoom, MapGenerationParams generationParams)
    {
        var visible = Visible;
        if (visible.Count == 0) { return; }
        int index = -1;
        int row = 0;
        foreach (var team in visible)
        {
            if (team.LocationIndex < 0) { continue; }
            if (index < 0) { index = map.Locations.IndexOf(location); }
            if (team.LocationIndex != index) { continue; }
            if (row == 0 && generationParams.CurrentLocationIndicator is { } indicator)
            {
                // Как ваниль рисует «вы здесь» (Map.cs:1153), только цветом команды и чуть крупнее — не сливается со своим.
                indicator.Draw(spriteBatch, mapIconPosition, GUIStyle.Green, indicator.Origin, 0,
                    Vector2.One * (generationParams.LocationIconSize / indicator.size.X) * 1.1f * zoom);
            }
            string label = TextManager.GetWithVariable("campaignshards.map.team", "[shard]", TransferClient.Title(team.Shard)).Value;
            Vector2 at = mapIconPosition + new Vector2(generationParams.LocationIconSize * 0.6f * zoom, -10 + row * 22);
            GUI.DrawString(spriteBatch, at, label, GUIStyle.Green, Color.Black * 0.7f, 3, GUIStyle.SmallFont);
            row++;
        }
    }
}
