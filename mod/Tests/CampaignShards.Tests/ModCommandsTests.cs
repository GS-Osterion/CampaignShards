// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Команды F3 мода (J52, CLAUDE.md EN145–EN147): у каждой клиентской команды есть серверная того же имени — иначе права
// на неё не выдать ни хосту, ни игроку; клиентская выполняется у себя (DoNotRelayToServer). Исходники плагина
// читаются как текст: сборки игры тестам не нужны.
using System.Text.RegularExpressions;
using CampaignShards;
using Xunit;

public class ModCommandsTests
{
    private static readonly Regex Register = new(@"RegisterCommand\(\s*""(?<name>\w+)""[^;]*?CommandFlags\.(?<flags>\w+)", RegexOptions.Singleline);

    private static string ModDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "CampaignShards.slnx"))) { return d.FullName; }
        }
        throw new DirectoryNotFoundException("mod/CampaignShards.slnx not found above " + AppContext.BaseDirectory);
    }

    private static string Source(string rel) => File.ReadAllText(Path.Combine(ModDir(), rel));

    private static List<(string Name, string Flags)> Registered(string rel) =>
        Register.Matches(Source(rel)).Select(m => (m.Groups["name"].Value, m.Groups["flags"].Value)).ToList();

    private static HashSet<string> ServerNames()
    {
        var names = Registered(Path.Combine("ServerProject", "ServerSource", "PluginServer.cs")).Select(c => c.Name).ToHashSet();
        Assert.Contains("foreach (string name in ModCommands.ClientOnly)", Source(Path.Combine("ServerProject", "ServerSource", "PluginServer.cs")));
        names.UnionWith(ModCommands.ClientOnly);
        return names;
    }

    private static List<(string Name, string Flags)> ClientCommands() =>
        Registered(Path.Combine("ClientProject", "ClientSource", "PluginClient.cs"));

    [Fact]
    public void EveryClientCommandHasServerTwin()
    {
        var client = ClientCommands();
        Assert.True(client.Count >= 6, $"parsed {client.Count} client commands");
        var server = ServerNames();
        Assert.All(client, c => Assert.Contains(c.Name, server));
    }

    [Fact]
    public void EveryClientCommandRunsLocally()
    {
        // При RelayToServer=true клиент с правом шлёт команду серверу, а не выполняет (gh:Barotrauma/BarotraumaShared/SharedSource/DebugConsole.cs:2817).
        Assert.All(ClientCommands(), c => Assert.Equal("DoNotRelayToServer", c.Flags));
    }

    [Fact]
    public void TwinListMatchesClientOnlyCommands()
    {
        var server = Registered(Path.Combine("ServerProject", "ServerSource", "PluginServer.cs")).Select(c => c.Name).ToHashSet();
        var clientOnly = ClientCommands().Select(c => c.Name).Where(n => !server.Contains(n)).Order().ToArray();
        Assert.Equal(clientOnly, ModCommands.ClientOnly.Order().ToArray());
    }

    [Fact]
    public void DemoPermissionsNameServerCommandsOrVanilla()
    {
        var server = ServerNames();
        Assert.All(DemoPermissions.Commands.Where(c => c.StartsWith("shards_")), c => Assert.Contains(c, server));
    }
}
