// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Команды F3, которые выполняет только клиент мода (J52, CLAUDE.md EN145–EN147).
//
// Подключённый клиент пускает свою команду, только если сервер выдал право на её имя
// (gh:Barotrauma/BarotraumaShared/SharedSource/DebugConsole.cs:2805-2841, GameClient.HasConsoleCommandPermission —
// gh:Barotrauma/BarotraumaClient/ClientSource/Networking/GameClient.cs:2940). Права — только на команды СЕРВЕРА:
// хосту все (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/GameServer.cs:283, 327-332), игроку — givecommandperm
// и clientpermissions.xml ищут имя среди команд сервера. Поэтому сервер мода регистрирует двойники этих имён
// (PluginServer), а клиент — сами команды с DoNotRelayToServer: с правом выполняет у себя, серверу не шлёт.
namespace CampaignShards;

public static class ModCommands
{
    /// <summary>Имена команд только клиента; у каждой на сервере — двойник того же имени (тест ModCommandsTests).</summary>
    public static readonly string[] ClientOnly =
    [
        "shards_connect",
        "shards_status",
        "shards_bank",
        "shards_log_client",
        "shards_metrics_client",
        "shards_find",
        "shards_window",
    ];

    /// <summary>Ответ двойника, если команда всё же дошла до сервера (старый клиент или консоль сервера).</summary>
    public static string TwinReply(string name) => $"{name} runs on the client: type it in the game console (F3) of a client with the mod.";
}
