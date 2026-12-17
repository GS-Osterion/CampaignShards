// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Имя сервера шарда в браузере серверов (J58, CLAUDE.md SH44, EN150–EN152): в кампании — «<подлодка> <номер шарда>»
// (ShardServerName), вне кампании — имя хоста как было. Ставится ванильным путём: GameServer.ServerName (как команда
// servername) + флаг Properties настроек — иначе хост-клиент listen-сервера не получит новое имя и не обновит Steam-лобби.
// Ваниль пишет ServerName в serversettings.xml (окно «Создать сервер» берёт имя оттуда) -> при выходе процесса
// возвращаем в файл имя хоста, если там осталось наше.
// J59 (KO40): отпечаток кампании — последней строкой ванильного сообщения сервера «[CampaignShards <16 hex>]» (CampaignTag):
// из свободных полей ваниль публикует в браузер только имя и сообщение (EN153). Ставится тем же путём, что команда
// servermsg (EN154); вне кампании метка снимается; при выходе процесса — снимается и в serversettings.xml.
// J75 (SH45; Q69, Q72): процесс мог упасть, не дойдя до ProcessExit -> пока имя или метка наши, рядом лежит заметка мода
// (SettingsRestore); при старте заметка упавшего процесса чинит файл, и сервер берёт имя хоста из неё, а не шарда.
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class ServerNameAgent
{
    private const float Period = 1f;
    private readonly ushort shard;
    private readonly Func<ulong> campaign;
    private bool tagged;        // мод ставил метку в сообщение сервера
    private float since = Period;
    private string? lastWant;   // последнее желаемое имя (null — кампании нет)
    private string? original;   // имя хоста до мода
    private string? applied;    // имя, которое поставил мод (null — не ставил)
    private bool recovered;     // заметка прошлого процесса разобрана (J75)
    private SettingsMarker? saved; // что записано в заметку этим процессом

    public ServerNameAgent(ushort shard, Func<ulong> campaign)
    {
        this.shard = shard;
        this.campaign = campaign;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreSettingsFile();
    }

    /// <summary>Подлодка кампании этого шарда или null вне кампании. Смена подлодки — на конце раунда (EN94).</summary>
    private static string? CampaignSubmarine()
    {
        if (GameMain.GameSession is not { GameMode: MultiPlayerCampaign } session) { return null; }
        if (session.SubmarineInfo is not { } info) { return null; }
        string display = info.DisplayName?.Value ?? "";
        return display.Trim().Length > 0 ? display : info.Name;
    }

    public void Update(float deltaTime)
    {
        since += deltaTime;
        if (since < Period) { return; }
        since = 0;
        if (GameMain.Server is not { } server) { return; }
        if (!recovered) { Recover(server); }
        UpdateMessage(server);

        string? sub = CampaignSubmarine();
        string? want = ShardServerName.Format(sub, shard, NetConfig.ServerNameMaxLength);
        if (want == lastWant) { return; } // ставим только при смене кампании/подлодки; ручной servername не перебиваем
        lastWant = want;

        string current = server.ServerName;
        if (applied is null || current != applied) { original = current; } // имя хоста (или поменянное вручную)
        string? target = want ?? (applied is null ? null : original);
        if (target is null) { return; } // вне кампании и мод имя не менял — не трогаем

        if (current != target)
        {
            server.ServerName = target;
            server.ServerSettings.UpdateFlag(ServerSettings.NetFlags.Properties);
        }
        applied = want is null ? null : server.ServerName;
        Plugin.Log(want is null
            ? $"server name -> \"{server.ServerName}\" (no campaign: host's own name back)"
            : $"server name -> \"{server.ServerName}\" (campaign submarine \"{sub}\", shard {shard}; host's own name \"{original}\")");
        SaveMarker();
    }

    /// <summary>
    /// Первый шаг процесса: прошлый упал с нашим именем/меткой -> файл починен (SettingsRestore), а имя, с которым хост-клиент
    /// запустил сервер из того файла (-name, EN152), — это имя шарда: вернуть имя хоста и сервера (J75, Q69).
    /// </summary>
    private void Recover(GameServer server)
    {
        recovered = true;
        var m = SettingsRestore.RecoverAfterCrash(ServerSettings.SettingsFile, SettingsRestore.MarkerFile, SettingsRestore.IsAlive, Plugin.Log);
        if (m is { Original: { } host, Applied: { } shardName } && server.ServerName == shardName)
        {
            server.ServerName = host;
            server.ServerSettings.UpdateFlag(ServerSettings.NetFlags.Properties);
            Plugin.Log($"server name -> \"{host}\" (host's own name after a crash; \"{shardName}\" was left by the mod)");
        }
    }

    /// <summary>Заметка мода: что поменяно и кем; пишется при смене, пока имя или метка наши (J75).</summary>
    private void SaveMarker()
    {
        if (applied is null && !tagged) { return; }
        try
        {
            var m = SettingsMarker.ForThisProcess(original, applied, tagged);
            if (m == saved) { return; }
            SettingsRestore.Save(SettingsRestore.MarkerFile, m);
            saved = m;
        }
        catch (Exception e) { Plugin.Log($"server settings: could not write {SettingsRestore.MarkerFile}: {e.Message}"); }
    }

    /// <summary>Метка отпечатка в сообщении сервера: есть кампания — последней строкой, нет — снята; текст хоста не трогаем.</summary>
    private void UpdateMessage(GameServer server)
    {
        ulong fp = campaign();
        string current = server.ServerSettings.ServerMessageText ?? "";
        string want = fp == 0 ? CampaignTag.Strip(current) : CampaignTag.Apply(current, fp, NetConfig.ServerMessageMaxLength);
        if (want == current) { return; }
        server.ServerSettings.ServerMessageText = want;   // как ванильная команда servermsg (EN154)
        server.ServerSettings.UpdateFlag(ServerSettings.NetFlags.Properties);
        tagged |= fp != 0;
        Plugin.Log(fp == 0 ? "server message: campaign tag removed (no campaign)" : $"server message: campaign tag {CampaignTag.Format(fp)} (browser, KO40)");
        SaveMarker();
    }

    /// <summary>При выходе: ваниль сохранила настройки с нашим именем и меткой -> вернуть в файл имя хоста и его сообщение; заметку убрать.</summary>
    private void RestoreSettingsFile()
    {
        if ((applied is null || original is null) && !tagged) { return; }
        try
        {
            if (SettingsRestore.RestoreFile(ServerSettings.SettingsFile, original, applied, tagged))
            {
                Plugin.Log($"server name and message: {ServerSettings.SettingsFile} -> host's own back");
            }
            if (saved is not null) { File.Delete(SettingsRestore.MarkerFile); }
        }
        catch (Exception e)
        {
            Plugin.Log($"server name: could not restore {ServerSettings.SettingsFile}: {e.Message}");
        }
    }
}
