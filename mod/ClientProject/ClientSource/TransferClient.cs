// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Перенос у игрока (CLAUDE.md PE28–PE33, PE48; ИЗМЕНЕНИЯ J90, J109): переход в другой шард, его отмена, «Уйти сейчас» на аванпосте
// и бот в резерв другой команды — из окна мода; каждое действие с последствиями — ванильным окном (ID9). Решает сервер; состояние
// и список шардов приходят TransferStatus. J109: права консоли не нужны — переход штатное действие игрока. J114: окно
// подтверждения — ModConfirm (окно мода к нему закрыто; «Назад» — снова окно мода), отказ сервера — его же окном с причиной.
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

internal sealed class TransferClient
{
    private const string T = "campaignshards.transfer.";

    /// <summary>Последнее состояние переноса от сервера; null — сервер без мода.</summary>
    public TransferStatusNet? Status { get; private set; }

    /// <summary>Последние карточки шардов — имена серверов для окон без своего статуса (выбор персонажа, карта; J110).</summary>
    private static List<ShardCard> lastCards = [];

    /// <summary>
    /// J110: переход между раундами попрошен — до переподключения или отказа окно мода показывает «идёт переход»
    /// (сервер готовит персонажа несколько секунд); через 30 с без того и другого строка уходит сама.
    /// </summary>
    public (ushort Shard, long Until)? Moving { get; private set; }

    public void OnStatus(TransferStatusNet s)
    {
        Status = s;
        lastCards = ShardCard.Unpack(s.Shards);
        if (s.Answer is { Length: > 0 }) { Moving = null; }
        // J114: окна мода после подтверждения уже нет — отказ на просьбу игрока показывается своим окном (ModConfirm.Notice).
        if (asked is not { } a || GameMain.Client != a.On || Environment.TickCount64 > a.Until) { asked = null; return; }
        if (MoveRefusal.Unpack(s.Answer) is { } refusal)
        {
            asked = null;
            ModConfirm.Notice(TextManager.Get("campaignshards.transfer.refused.title"),
                ModWindow.RefusalText(refusal.Code, refusal.Shard));
        }
        else if (s.Pending == a.Shard) { asked = null; }   // просьба «в конце раунда» принята
    }

    // J114: просьба отправлена, ответ ещё не пришёл: отказ в этом окне — окном с причиной. Ждём 30 с, на этом же сервере.
    private (ushort Shard, GameClient? On, long Until)? asked;

    /// <summary>Идёт переход между раундами (см. <see cref="Moving"/>); null — нет.</summary>
    public ushort? MovingTo => Moving is { } m && Environment.TickCount64 < m.Until && GameMain.Client == movingOn ? m.Shard : null;

    // Переход — про этот сервер: после переподключения (новый GameClient) строки «идёт переход» нет.
    private GameClient? movingOn;

    /// <summary>Другие шарды кампании для этого игрока (J109, PE48) — от его сервера, без своего узла координатора.</summary>
    public List<ShardCard> Shards() => ShardCard.Unpack(Status?.Shards);

    /// <summary>Боты экипажа из статуса: (CharacterInfo.ID, имя).</summary>
    public IEnumerable<(ushort Id, string Name)> Bots() => Lines(Status?.Bots).Select(p => (ushort.Parse(p[0]), p[1]));

    /// <summary>Боты в резерв других команд: (id, имя, шард).</summary>
    public IEnumerable<(ushort Id, string Name, ushort Shard)> Reserve() => Lines(Status?.Reserve).Select(p => (ushort.Parse(p[0]), p[1], ushort.Parse(p[2])));

    private static IEnumerable<string[]> Lines(string? text) =>
        (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).Where(p => p.Length >= 2 && ushort.TryParse(p[0], out _));

    /// <summary>Раунд идёт у этого клиента (ванильный флаг сервера, по нему лобби показывает «Присоединиться»).</summary>
    public static bool RoundRunning => GameMain.Client?.GameStarted == true;

    /// <summary>Имя шарда в окнах: имя его сервера (как в списке серверов) или «Сервер кампании N».</summary>
    public static string Title(ShardCard c) => c.Name.Length > 0 ? c.Name : Numbered(c.Shard);

    /// <summary>Имя шарда по номеру — по последним карточкам от сервера (J110); не знаем — «Сервер кампании N».</summary>
    public static string Title(ushort shard) => lastCards.FirstOrDefault(c => c.Shard == shard) is { Name.Length: > 0 } c ? c.Name : Numbered(shard);

    private static string Numbered(ushort shard) =>
        TextManager.GetWithVariables("campaignshards.window.shard.n", ("[shard]", shard.ToString())).Value;

    public MoveActions Actions(ShardCard c) => MoveChoice.For(c, RoundRunning, Status?.CanLeaveNow == true, Status?.Pending ?? 0);

    /// <summary>
    /// Кнопка «Перейти» строки шарда: одно окно с тем, что будет, и вариантами по обстановке (MoveChoice): между раундами —
    /// «Перейти» (сразу, с переподключением); посреди раунда — «В конце раунда», на аванпосте ещё «Уйти сейчас» с последствиями (PE30).
    /// </summary>
    public void ConfirmMove(ShardCard c)
    {
        var a = Actions(c);
        if (a.HasFlag(MoveActions.Cancel)) { ConfirmCancel(c.Shard); return; }
        if (a == MoveActions.None) { return; }
        string title = Title(c);
        var shard = ("[shard]", title);
        if (a.HasFlag(MoveActions.Now))
        {
            ModConfirm.Show(Tx("move.title", shard), Tx("move.now.text", shard), (Tx("move.go"), () => { Request(c.Shard); StartMoving(c.Shard); }));
            return;
        }
        LocalizedString text = Tx("move.round.text", shard);
        if (a.HasFlag(MoveActions.LeaveNow))
        {
            // «главное полностью описать последствия, что вещи что вы подобрали за раунд с вас выпадут, а те, с коими сохранялись,
            // останутся при вас» (Lenin40k, 09.12, PE30).
            ModConfirm.Show(Tx("move.title", shard), text + "\n\n" + Tx("leavenow.text", shard),
                (Tx("move.atend"), () => Request(c.Shard)), (Tx("move.leavenow"), () => LeaveNow(c.Shard)));
            return;
        }
        ModConfirm.Show(Tx("move.title", shard), text, (Tx("move.atend"), () => Request(c.Shard)));
    }

    /// <summary>J110: переход между раундами попрошен — прежний отказ снят (сервер его тоже снимает), «идёт переход» до ответа.</summary>
    private void StartMoving(ushort shard)
    {
        if (Status is { } s) { Status = s with { Answer = "" }; }
        Moving = (shard, Environment.TickCount64 + 30_000);
        movingOn = GameMain.Client;
    }

    private void Request(ushort shard)
    {
        if (GameMain.Client is null) { return; }
        Plugin.GameNetwork.Send(NetworkHeaders.TransferRequest, new TransferRequestNet(shard));
        Plugin.Log($"asked the server to move your character to shard {shard}");
        Asked(shard);
    }

    private void LeaveNow(ushort shard)
    {
        if (GameMain.Client is null) { return; }
        Plugin.GameNetwork.Send(NetworkHeaders.TransferLeaveNow, new TransferRequestNet(shard));
        Plugin.Log($"asked the server to leave for shard {shard} now");
        Asked(shard);
    }

    /// <summary>Прежний отказ снят и у себя (сервер снимает его на новой просьбе): новый ответ — уже на эту просьбу.</summary>
    private void Asked(ushort shard)
    {
        if (Status is { } s) { Status = s with { Answer = "" }; }
        asked = (shard, GameMain.Client, Environment.TickCount64 + 30_000);
    }

    /// <summary>J114: «Отменить» переход — тоже окном подтверждения.</summary>
    public void ConfirmCancel(ushort shard) =>
        ModConfirm.Show(Tx("cancel.title", ("[shard]", Title(shard))), Tx("cancel.text", ("[shard]", Title(shard))), (Tx("cancel.go"), Cancel));

    private void Cancel()
    {
        if (GameMain.Client is null) { return; }
        Plugin.GameNetwork.Send(NetworkHeaders.TransferRequest, new TransferRequestNet(0));
        Plugin.Log("asked the server to cancel your transfer");
        if (Status is { } s) { Status = s with { Pending = 0 }; }
    }

    /// <summary>PE33: бот — в резерв экипажа выбранного шарда на сохранении в конце раунда; шард — кнопкой этого же окна.</summary>
    public void ConfirmReserve(ushort botId, string bot, IReadOnlyList<ShardCard> shards)
    {
        if (shards.Count == 0) { return; }
        ModConfirm.Show(Tx("reserve.title"), Tx("reserve.text", ("[bot]", bot)),
            shards.Select(c => ((LocalizedString)Title(c), (Action)(() => SendReserve(botId, c.Shard)))).ToArray());
    }

    /// <summary>J114: отмена резерва бота — тоже окном подтверждения.</summary>
    public void ConfirmCancelReserve(ushort botId, string bot, ushort shard) =>
        ModConfirm.Show(Tx("unreserve.title", ("[bot]", bot)), Tx("unreserve.text", ("[bot]", bot), ("[shard]", Title(shard))),
            (Tx("unreserve.go"), () => SendReserve(botId, 0)));

    private static void SendReserve(ushort botId, ushort shard)
    {
        if (GameMain.Client is null) { return; }
        Plugin.GameNetwork.Send(NetworkHeaders.TransferBotReserve, new TransferBotNet(botId, shard));
        Plugin.Log(shard == 0 ? $"asked the server to cancel the reserve transfer of bot {botId}" : $"asked the server to move bot {botId} to the reserve of shard {shard}");
    }

    private static LocalizedString Tx(string tag, params (string, string)[] vars) => TextManager.GetWithVariables(T + tag, vars);
}
