// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Отказ сервера в переходе (J110): игроку в окно мода идёт не английский текст лога, а код и номер сервера кампании —
// текст на языке игрока делает клиент (ключ campaignshards.window.answer.<код>). Поле TransferStatusNet.Answer — та же
// строка, что и прежде; протокол шардов не меняется.
namespace CampaignShards.Coordinator;

public static class MoveRefusal
{
    /// <summary>Цель — этот же сервер.</summary>
    public const string Self = "self";
    /// <summary>Цель сейчас не на связи с этим сервером.</summary>
    public const string Offline = "offline";
    /// <summary>Цель на связи, но не сообщила адреса для вида связи этого игрока (Steam или прямой IP) — переподключить некуда (J111, Q121).</summary>
    public const string NoRoute = "noroute";
    /// <summary>«Уйти сейчас» нельзя: не раунд, не дружественный аванпост или нет живого своего персонажа.</summary>
    public const string LeaveNow = "leavenow";
    /// <summary>Переход этого игрока уже идёт.</summary>
    public const string Busy = "busy";
    /// <summary>Переход не начался по другой причине (она — в логе сервера).</summary>
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Self, Offline, NoRoute, LeaveNow, Busy, Failed];

    /// <summary>
    /// Проверка цели до начала переноса (J111): тот же сервер — Self; не на связи — Offline; на связи, но игроку некуда
    /// переподключиться (серая строка окна «недоступен для вашего подключения», ShardCard.Reachable) — NoRoute: перенос не
    /// начинается, персонаж не замораживается. null — можно.
    /// </summary>
    public static string? Check(ushort to, ushort self, bool connected, bool route) =>
        to == 0 || to == self ? Self : !connected ? Offline : !route ? NoRoute : null;

    public static string Pack(string code, ushort shard) => $"{code}\t{shard}";

    /// <summary>Код и шард; незнакомое (старый сервер, пустое) — Failed, шард 0; пустая строка — нет отказа (null).</summary>
    public static (string Code, ushort Shard)? Unpack(string? answer)
    {
        if (string.IsNullOrEmpty(answer)) { return null; }
        string[] p = answer.Split('\t');
        string code = All.Contains(p[0]) ? p[0] : Failed;
        ushort shard = p.Length > 1 && ushort.TryParse(p[1], out ushort s) ? s : (ushort)0;
        return (code, shard);
    }
}
