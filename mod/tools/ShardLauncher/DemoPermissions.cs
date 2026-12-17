// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Права игрока на команды демо (--lan, J51): ванильный файл Data\clientpermissions.xml в папке шарда.
//
// Плагин не может выдать права сам: Client.SetPermissions и Client.PermittedConsoleCommands — internal
// (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/Client.cs:267, gh:Barotrauma/BarotraumaShared/SharedSource/Networking/Client.cs:191),
// класс DebugConsole — тоже. Ваниль сама применяет сохранённые права при входе клиента по адресу или аккаунту
// (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/GameServer.cs:351), файл читает при старте сервера
// (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/ServerSettings.cs:479 LoadClientPermissions: name, address, permissions, <command name>) — уже после загрузки плагина,
// поэтому shards_transfer из плагина находится. Адрес 127.0.0.1 совпадает и с IPv6-петлёй (gh:Barotrauma/BarotraumaTest/EndpointComparisonTests.cs:13).
// J53: spawnitem — читерская команда: без enablecheats её режет и клиент (gh:Barotrauma/BarotraumaClient/ClientSource/DebugConsole.cs:39),
// и сервер (gh:Barotrauma/BarotraumaServer/ServerSource/DebugConsole.cs:37). enablecheats у клиента уходит серверу
// (DebugConsole.cs:446 AssignRelayToServer) — нужно право на её имя; сервер включает читы на весь свой процесс и
// раздаёт флаг всем клиентам, и вошедшим позже (gh:Barotrauma/BarotraumaServer/ServerSource/Networking/GameServer.cs:382).
using System.Xml.Linq;

static class DemoPermissions
{
    /// <summary>Команды, которые демо 3–5 набирают в F3 на скрытых шардах, и просмотр мода только для чтения (J52: у них
    /// серверные двойники, ModCommands). shards_connect не выдаётся: узел координатора запускает хост.
    /// enablecheats — ванильный шаг перед spawnitem (J53): включает читы на этом шарде и отключает достижения сессии.</summary>
    public static readonly string[] Commands =
        { "shards_transfer", "enablecheats", "spawnitem", "shards_status", "shards_bank", "shards_log_client", "shards_metrics_client", "shards_find" };

    /// <summary>Ванильный clientpermissions.xml: любой игрок с 127.0.0.1 получает ConsoleCommands на <see cref="Commands"/>.</summary>
    public static XDocument Xml() => new(
        new XElement("ClientPermissions",
            new XElement("Client",
                new XAttribute("name", "demo player (127.0.0.1)"),
                new XAttribute("address", "127.0.0.1"),
                new XAttribute("permissions", "ConsoleCommands"),
                Commands.Select(c => new XElement("command", new XAttribute("name", c))))));

    /// <summary>Пишет файл в Data шарда (перезаписывает копию из папки игры: чужие права в демо не нужны).</summary>
    public static string Write(string root)
    {
        string path = Path.Combine(root, "Data", "clientpermissions.xml");
        Xml().Save(path);
        return path;
    }
}
