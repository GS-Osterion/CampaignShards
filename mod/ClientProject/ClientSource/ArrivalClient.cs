// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Вход в другой шард из списка серверов (CLAUDE.md PE39–PE44; ИЗМЕНЕНИЯ J105, J106): ваши персонажи в других шардах — ванильное
// окно (ID9) со списком: «Перенести <имя> (шард N)» … / «Новый персонаж», а если персонаж есть и здесь — «Играть здешним» /
// «Поменять на <имя> (шард N)» …. Отказ прошлого выбора — то же окно с причиной сверху (J106). Кнопки ваниль кладёт столбцом.
// J109: окно одно — новое закрывает прежнее по ванильной метке (GUIMessageBox.Close(tag), gh:…/GUI/GUIMessageBox.cs).
using Barotrauma;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

internal static class ArrivalClient
{
    private const string T = "campaignshards.arrival.";
    private const string Tag = "campaignshards.arrival";

    private static LocalizedString Tx(string tag, params (string, string)[] vars) => TextManager.GetWithVariables(T + tag, vars);

    /// <summary>Окно выбора открыто — игрок ещё не ответил (автовход в раунд после переноса ждёт, J109).</summary>
    public static bool Open => GUIMessageBox.MessageBoxes.Any(m => m is GUIMessageBox { Closed: false } b && b.Tag == Tag.ToIdentifier());

    public static void OnChoice(ArrivalChoiceNet c)
    {
        var found = SeekOffer.Unpack(c.Shards, c.Names);
        if (found.Count == 0) { Plugin.Log("arrival choice without characters — ignored"); return; }
        bool swap = c.Swap;
        // J108: не обмен, но здесь уже есть временный (ванильный новый) персонаж — «Остаться: <имя>» вместо «Новый персонаж».
        bool keep = !swap && c.Local.Length > 0;
        string list = string.Join(", ", found.Select(f => Tx("item", ("[name]", f.Name), ("[shard]", TransferClient.Title(f.Shard))).Value));
        LocalizedString text = swap ? Tx("swap.text", ("[local]", c.Local), ("[list]", list))
            : keep ? Tx("keep.text", ("[local]", c.Local), ("[list]", list))
            : Tx("bring.text", ("[list]", list));
        if (c.ByAddress) { text = text + "\n\n" + Tx("byaddress"); }
        if (c.Error.Length > 0 && SeekRefusal.Known(c.Error)) { text = Tx("error." + c.Error, ("[shard]", TransferClient.Title(c.ErrorShard))) + "\n\n" + text; }

        // Первая кнопка — здешний (обмен) или переносы по списку; «Новый персонаж» — последней.
        var labels = new List<LocalizedString>();
        if (swap) { labels.Add(Tx("local", ("[local]", c.Local))); }
        labels.AddRange(found.Select(f => Tx(swap ? "swap" : "bring", ("[name]", f.Name), ("[shard]", TransferClient.Title(f.Shard)))));
        if (!swap) { labels.Add(keep ? Tx("keep", ("[local]", c.Local)) : Tx("new")); }

        GUIMessageBox.Close(Tag);
        var box = new GUIMessageBox(Tx("title"), text, labels.ToArray(), relativeSize: new Vector2(0.4f, 0.35f + 0.04f * (found.Count - 1)), tag: Tag);
        int first = swap ? 1 : 0;
        for (int i = 0; i < box.Buttons.Count; i++)
        {
            int k = i - first;
            bool take = k >= 0 && k < found.Count;
            ushort shard = take ? found[k].Shard : (ushort)0;
            box.Buttons[i].OnClicked = (b, o) => { Answer(shard, take); return box.Close(b, o); };
        }
        Plugin.Log($"arrival choice: {string.Join(", ", found.Select(f => $"{f.Name} in shard {f.Shard}"))}{(swap ? $", {c.Local} is here" : "")}{(c.Error.Length > 0 ? $" (after '{c.Error}' from shard {c.ErrorShard})" : "")}");
    }

    private static void Answer(ushort shard, bool take)
    {
        Plugin.GameNetwork.Send(NetworkHeaders.ArrivalAnswer, new ArrivalAnswerNet(shard, take));
        Plugin.Log(take ? $"arrival choice: take the character from shard {shard}" : "arrival choice: vanilla join");
    }
}
