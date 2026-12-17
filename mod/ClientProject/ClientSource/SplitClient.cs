// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Разделение на станции у игрока (CLAUDE.md SH47–SH53; ИЗМЕНЕНИЯ J86): отметка «Остаться на станции» и выбор подлодки — из
// окна мода серверу; новый хост получает сейв нового шарда кусками, кладёт его в ванильную папку сейвов и ставит номер шарда
// в окружение своего процесса (дочерний сервер его унаследует, EN193); остальные игроки другой стороны — в главное меню с
// кнопкой «подключиться к новому хосту». Поднять сервер за игрока мод не может (StartServer — private): ванильное
// «Создать сервер -> Кампания -> Загрузить».
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

internal sealed class SplitClient(ClientCoordinator coordinator)
{
    private const string T = "campaignshards.split.";
    private readonly SplitAssembler assembler = new();
    private Action? pending;

    /// <summary>Последнее состояние разделения от сервера; null — сервер без мода или не в кампании.</summary>
    public SplitStatusNet? Status { get; private set; }

    public void OnStatus(SplitStatusNet s) => Status = s;

    /// <summary>Окно мода: отметка «остаюсь» (SH47) и подлодка оставшихся (SH48).</summary>
    public void Mark(bool stay, string sub = "")
    {
        if (GameMain.Client is null) { return; }
        Plugin.GameNetwork.Send(NetworkHeaders.SplitMark, new SplitMarkNet(stay, sub));
        if (Status is { } s) { Status = s with { Stay = stay, Sub = sub.Length > 0 ? sub : s.Sub }; }
    }

    /// <summary>
    /// ID9 (J85): отметка «остаюсь» — окном подтверждения: что будет при отплытии — подлодка оставшихся, боты с их приказами,
    /// новый шард. J114: окно мода к нему уже закрыто (ModConfirm); снятие отметки — тоже через подтверждение.
    /// </summary>
    public void ConfirmStay(SplitStatusNet s, bool stay)
    {
        if (stay)
        {
            ModConfirm.Show(Tx("stay.title"), Tx("stay.text", ("[sub]", s.Sub.Length > 0 ? s.Sub : "-")), (TextManager.Get("Yes"), StayNow));
        }
        else
        {
            ModConfirm.Show(Tx("unstay.title"), Tx("unstay.text"), (TextManager.Get("Yes"), () => Mark(false)));
        }
    }

    /// <summary>
    /// J115: «Да» отметки — по ТЕКУЩЕМУ статусу сервера, а не тому, при котором окно открыли: окно подтверждения переживает
    /// отплытие, и запоздалое «Да» не должно ставить отметку на следующую станцию. Не у станции или нет второй подлодки — отказ
    /// окном (сервер такую отметку тоже не примет).
    /// </summary>
    private void StayNow()
    {
        if (Status is { AtStation: true } cur && cur.Candidates.Length > 0) { Mark(true); }
        else { ModConfirm.Notice(Tx("stay.refused.title"), Tx("stay.refused.text")); }
    }

    /// <summary>J114: подлодка оставшихся (SH48) — окном подтверждения.</summary>
    public void ConfirmSub(SplitStatusNet s, string sub) =>
        ModConfirm.Show(Tx("sub.title", ("[sub]", sub)), Tx("sub.text", ("[sub]", sub)), (TextManager.Get("Yes"), () => Mark(Status?.Stay ?? s.Stay, sub)));

    public void OnSave(SplitSaveNet chunk)
    {
        SplitPackage? p;
        try { p = assembler.Add(chunk.Id, chunk.Index, chunk.Count, chunk.Bytes ?? []); }
        catch (Exception e)
        {
            Plugin.Log($"split: bad save package: {e.Message}");
            Plugin.GameNetwork.Send(NetworkHeaders.SplitAck, new SplitAckNet(chunk.Id, false, e.Message));
            return;
        }
        if (p is null) { return; }
        try
        {
            // Ванильная папка сейвов МП с настройкой SavePath игрока — её читает «Загрузить» (SaveUtil.GetSaveFolder, как KeepLocalCopy сервера).
            string dir = SaveUtil.GetSaveFolder(SaveUtil.SaveType.Multiplayer);
            Directory.CreateDirectory(dir);
            string save = Path.Combine(dir, p.SaveName + ".save");
            File.WriteAllBytes(save, p.Save);
            if (p.CharacterData.Length > 0) { File.WriteAllBytes(MultiPlayerCampaign.GetCharacterDataSavePath(save), p.CharacterData); }
            // Номер шарда — в окружение процесса: «Создать сервер» запускает DedicatedServer с UseShellExecute=false (EN193).
            Environment.SetEnvironmentVariable(ShardAgentEnv, p.Shard.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Plugin.Log($"split: you host the new shard {p.Shard}: save {save} written ({p.Save.Length / 1024} KB)");
            Tm.Info("split", "save.taken", ("shard", p.Shard), ("kb", p.Save.Length / 1024));
            Plugin.GameNetwork.Send(NetworkHeaders.SplitAck, new SplitAckNet(chunk.Id, true, save));
            pending = () => HostBox(p);
        }
        catch (Exception e)
        {
            Plugin.Log($"split: cannot write the save of the new shard: {e.Message}");
            Plugin.GameNetwork.Send(NetworkHeaders.SplitAck, new SplitAckNet(chunk.Id, false, e.Message));
        }
    }

    public void OnLeave(SplitLeaveNet leave)
    {
        Plugin.Log($"split: your crew is now shard {leave.Shard} hosted by {leave.HostName} (save \"{leave.SaveName}\")");
        pending = () => FollowBox(leave);
    }

    /// <summary>Сменить экран — вне обработчика сообщения, на следующем кадре (как переподключение переноса).</summary>
    public void Update()
    {
        if (pending is not { } a) { return; }
        pending = null;
        Status = null;
        GameMain.Client?.Quit();
        GameMain.Client = null;
        GameMain.MainMenuScreen.Select();
        a();
    }

    public const string ShardAgentEnv = "CAMPAIGNSHARDS_SHARD_ID";

    private static LocalizedString Tx(string tag, params (string, string)[] vars) => TextManager.GetWithVariables(T + tag, vars);

    private static void HostBox(SplitPackage p)
    {
        // J110: шаги — ванильными подписями кнопок на языке игрока («Создать сервер», «Кампания», «Загр. кампанию»).
        var box = new GUIMessageBox(Tx("host.title"), Tx("host.text", ("[save]", p.SaveName),
                ("[hostserver]", TextManager.Get("hostserverbutton").Value), ("[campaign]", TextManager.Get("campaignlabel").Value),
                ("[loadcampaign]", TextManager.Get("loadcampaign").Value)),
            [TextManager.Get("OK")], relativeSize: new Vector2(0.35f, 0.3f));
        box.Buttons[0].OnClicked = box.Close;
    }

    private void FollowBox(SplitLeaveNet leave)
    {
        var box = new GUIMessageBox(Tx("follow.title"), Tx("follow.text", ("[host]", leave.HostName), ("[save]", leave.SaveName)),
            [Tx("follow.connect"), TextManager.Get("Close")], relativeSize: new Vector2(0.35f, 0.3f));
        box.Buttons[0].Enabled = leave.Endpoint.Length > 0;
        box.Buttons[0].OnClicked = (b, o) =>
        {
            coordinator.OnReconnect(new ReconnectNet(leave.Endpoint, leave.HostName, leave.Shard));
            return box.Close(b, o);
        };
        box.Buttons[1].OnClicked = box.Close;
    }
}
