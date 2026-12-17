// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Возврат имени хоста и сообщения в serversettings.xml после падения процесса (CLAUDE.md SH45, ИЗМЕНЕНИЯ J75; Q69, Q72).
using System.Xml.Linq;
using CampaignShards;
using CampaignShards.Coordinator;
using Xunit;

public sealed class SettingsRestoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "cs_settings_" + Guid.NewGuid().ToString("N"));
    private readonly List<string> logs = new();
    private string Settings => Path.Combine(dir, "serversettings.xml");
    private string Marker => Path.Combine(dir, SettingsRestore.MarkerFile);
    private static readonly string Tag = CampaignTag.Format(0x0123456789abcdef);

    public SettingsRestoreTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, recursive: true);

    /// <summary>Как ваниль сохранила настройки посреди кампании: имя шарда и метка последней строкой сообщения.</summary>
    private void WriteSettings(string name, string message) =>
        new XDocument(new XElement("serversettings", new XAttribute("ServerName", name), new XAttribute("ServerMessageText", message),
            new XAttribute("MaxPlayers", "8"))).Save(Settings);

    private XElement Root => XDocument.Load(Settings).Root!;

    [Fact]
    public void Crash_MarkerOfDeadProcess_HostNameAndMessageBack()
    {
        WriteSettings("Humpback 0001", "Welcome\n" + Tag);
        SettingsRestore.Save(Marker, new SettingsMarker(424242, 1, "Host's server", "Humpback 0001", true));

        var m = SettingsRestore.RecoverAfterCrash(Settings, Marker, _ => false, logs.Add);

        Assert.Equal("Host's server", m?.Original);
        Assert.Equal("Host's server", Root.Attribute("ServerName")!.Value);
        Assert.Equal("Welcome", Root.Attribute("ServerMessageText")!.Value);
        Assert.Equal("8", Root.Attribute("MaxPlayers")!.Value);   // прочее ванильное не тронуто
        Assert.False(File.Exists(Marker));
        Assert.Contains(logs, l => l.Contains("did not exit cleanly"));
    }

    [Fact]
    public void MarkerOfLiveProcess_NotTouched()
    {
        WriteSettings("Humpback 0001", "Welcome\n" + Tag);
        SettingsRestore.Save(Marker, SettingsMarker.ForThisProcess("Host's server", "Humpback 0001", true));

        Assert.Null(SettingsRestore.RecoverAfterCrash(Settings, Marker, SettingsRestore.IsAlive, logs.Add));

        Assert.Equal("Humpback 0001", Root.Attribute("ServerName")!.Value);
        Assert.True(File.Exists(Marker));
        Assert.Empty(logs);
    }

    [Fact]
    public void HostRenamedByHand_NameKept_TagStillRemoved()
    {
        WriteSettings("My new name", "Hi\n" + Tag);
        SettingsRestore.Save(Marker, new SettingsMarker(424242, 1, "Host's server", "Humpback 0001", true));

        SettingsRestore.RecoverAfterCrash(Settings, Marker, _ => false, logs.Add);

        Assert.Equal("My new name", Root.Attribute("ServerName")!.Value);
        Assert.Equal("Hi", Root.Attribute("ServerMessageText")!.Value);
    }

    [Fact]
    public void NoMarker_TagLeftByOldMod_Removed_NameUntouched()
    {
        WriteSettings("Humpback 0001", Tag);

        Assert.Null(SettingsRestore.RecoverAfterCrash(Settings, Marker, _ => false, logs.Add));

        Assert.Equal("Humpback 0001", Root.Attribute("ServerName")!.Value);   // без заметки имени хоста не знаем
        Assert.Equal("", Root.Attribute("ServerMessageText")!.Value);
        Assert.Contains(logs, l => l.Contains("campaign tag left"));
    }

    [Fact]
    public void CleanFile_NoMarker_NothingWrittenOrLogged()
    {
        WriteSettings("Host's server", "Welcome");
        var before = File.GetLastWriteTimeUtc(Settings);

        Assert.Null(SettingsRestore.RecoverAfterCrash(Settings, Marker, _ => false, logs.Add));

        Assert.Equal(before, File.GetLastWriteTimeUtc(Settings));
        Assert.Empty(logs);
    }

    [Fact]
    public void ThisProcess_IsAlive_DeadPid_IsNot()
    {
        Assert.True(SettingsRestore.IsAlive(SettingsMarker.ForThisProcess(null, null, false)));
        var me = SettingsMarker.ForThisProcess(null, null, false);
        Assert.False(SettingsRestore.IsAlive(me with { StartTicks = me.StartTicks - 1 }));   // PID отдан другому процессу
    }
}
