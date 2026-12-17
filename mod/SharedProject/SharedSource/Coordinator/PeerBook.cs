// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Запомненные хосты кампании (ИЗМЕНЕНИЯ J109, CLAUDE.md KO69): хост шарда, раз связавшись с другим хостом (ЛВС, Steam, ручной
// «ip:порт»), пишет его адреса в файл своей кампании и при следующем запуске сервера набирает их сам — без поиска в публичном
// списке серверов (приватный шард там не виден) и без ручного ввода. Файл — строки «<узел> <адрес>», свежие сверху.
namespace CampaignShards.Coordinator;

public static class PeerBook
{
    /// <summary>Сколько адресов помнить на кампанию: шардов единицы, адресов у хоста — по одному на канал и сетевую карту.</summary>
    public const int Max = 32;

    public static string FileName(ulong campaign) => $"peers_{CampaignKey.Hex(campaign)}.txt";

    /// <summary>Адреса из файла; файла нет или строка битая — пропуск (файл — подсказка, не истина).</summary>
    public static List<(ulong Peer, NodeAddress Address)> Load(string path)
    {
        var list = new List<(ulong, NodeAddress)>();
        string[] lines;
        try { lines = File.Exists(path) ? File.ReadAllLines(path) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return list; }
        foreach (string line in lines)
        {
            string[] p = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (p.Length == 2 && ulong.TryParse(p[0], out ulong peer) && peer != 0 && NodeAddress.TryParse(p[1], out var a) && a.Kind != ChannelKind.Bus)
            {
                list.Add((peer, a));
            }
        }
        return list.Distinct().Take(Max).ToList();
    }

    /// <summary>Запомнить адреса пира (свежие сверху, без повторов, не больше Max); true — файл изменился.</summary>
    public static bool Remember(string path, ulong peer, IEnumerable<NodeAddress> addresses)
    {
        var old = Load(path);
        var fresh = addresses.Where(a => a.Kind != ChannelKind.Bus).Select(a => (peer, a)).Distinct().ToList();
        var merged = fresh.Concat(old.Where(o => !fresh.Contains(o))).Take(Max).ToList();
        if (merged.SequenceEqual(old)) { return false; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllLines(path, merged.Select(m => $"{m.Item1} {m.Item2}"));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
