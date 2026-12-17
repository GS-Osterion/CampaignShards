// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Права демо (J51): файл, который ShardLauncher --lan пишет в Data шарда, читается ванилью как сохранённые права игрока
// (разбор — gh:Barotrauma/BarotraumaServer/ServerSource/Networking/ServerSettings.cs:479-580).
using System.Xml.Linq;
using Xunit;

public class DemoPermissionsTests
{
    [Fact]
    public void XmlHasVanillaShapeForLoopbackPlayer()
    {
        var root = DemoPermissions.Xml().Root!;
        var client = Assert.Single(root.Elements());
        Assert.Equal("Client", client.Name.LocalName);
        Assert.False(string.IsNullOrWhiteSpace((string?)client.Attribute("name")));   // ваниль: «all clients must have a name»
        Assert.Equal("127.0.0.1", (string?)client.Attribute("address"));
        Assert.Null(client.Attribute("preset"));                                       // иначе ваниль берёт пресет, а не permissions
        Assert.Equal("ConsoleCommands", (string?)client.Attribute("permissions"));     // Enum.TryParse(ClientPermissions)
        Assert.Equal(DemoPermissions.Commands,
            client.Elements("command").Select(c => (string?)c.Attribute("name")).ToArray());
    }

    [Fact]
    public void WriteGoesToShardData()
    {
        string root = Path.Combine(Path.GetTempPath(), "cs_perm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Data"));
        File.WriteAllText(Path.Combine(root, "Data", "clientpermissions.xml"), "<ClientPermissions><Client name=\"x\" address=\"1.2.3.4\" permissions=\"All\" /></ClientPermissions>");
        try
        {
            string path = DemoPermissions.Write(root);
            Assert.Equal(Path.Combine(root, "Data", "clientpermissions.xml"), path);
            var doc = XDocument.Load(path);
            Assert.DoesNotContain(doc.Descendants("Client"), c => (string?)c.Attribute("address") == "1.2.3.4");
            Assert.Equal(DemoPermissions.Commands.Length, doc.Descendants("command").Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CheatCommandComesWithEnableCheats()
    {
        // J53: spawnitem — IsCheat (gh:Barotrauma/BarotraumaShared/SharedSource/DebugConsole.cs:354–369, isCheat: true),
        // без права на enablecheats игрок демо получает ванильное «You need to enable cheats…».
        Assert.Contains("spawnitem", DemoPermissions.Commands);
        Assert.Contains("enablecheats", DemoPermissions.Commands);
    }
}
