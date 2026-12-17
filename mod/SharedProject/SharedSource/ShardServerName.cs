// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Имя сервера шарда в браузере серверов (J58, CLAUDE.md SH44): «<подлодка кампании> <номер шарда 4 цифрами>»,
// напр. «Humpback 0001». Лимит длины — ванильный NetConfig.ServerNameMaxLength = 60
// (gh:Barotrauma/BarotraumaShared/SharedSource/Networking/NetConfig.cs:13): ваниль режет длинное имя с конца, поэтому
// режем сами имя подлодки, а номер оставляем целым. Без сборок игры — проверяется тестом ShardServerNameTests.
namespace CampaignShards;

public static class ShardServerName
{
    /// <summary>Номер шарда в имени: 4 цифры с нулями (1 -> «0001»); больше 9999 — как есть.</summary>
    public static string Suffix(ushort shard) => shard.ToString("D4");

    /// <summary>
    /// Имя сервера шарда или null, если имени подлодки нет (тогда имя сервера не трогаем).
    /// Длиннее maxLength — укорачивается имя подлодки, номер целый; суррогатную пару пополам не режем.
    /// </summary>
    public static string? Format(string? submarine, ushort shard, int maxLength)
    {
        string sub = (submarine ?? "").Trim();
        if (sub.Length == 0) { return null; }
        string suffix = " " + Suffix(shard);
        int room = maxLength - suffix.Length;
        if (room <= 0) { return Suffix(shard); }
        if (sub.Length > room)
        {
            int cut = room;
            if (char.IsHighSurrogate(sub[cut - 1])) { cut--; }
            sub = sub[..cut].TrimEnd();
            if (sub.Length == 0) { return Suffix(shard); }
        }
        return sub + suffix;
    }
}
