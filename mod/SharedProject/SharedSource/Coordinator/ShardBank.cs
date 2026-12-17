// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Банк шарда без игры (этап 4; CLAUDE.md KO26–KO28, ИЗМЕНЕНИЯ J45). Ванильный Bank шарда = его квота + доход раунда,
// ещё не опубликованный (KO23). Игра меняет Bank сама (покупка, награда, продажа в банк) — здесь это видно как разница
// с прошлым значением: убыль = трата, сразу в журнал с манифестом покупки; прибыль = доход, копится до сейва.
// Перехват без Harmony: опрос Bank.Balance и PurchasedItems каждый тик (EN117, EN121).
namespace CampaignShards.Coordinator;

public sealed class ShardBank
{
    private long last;
    private Dictionary<(string Store, string Item), int> lastCart = new();

    /// <summary>Доход раунда, ещё не в общем банке (KO23): уйдёт в журнал на сейве.</summary>
    public long PendingIncome { get; private set; }

    /// <summary>Какое значение Bank сейчас ожидается.</summary>
    public long Expected => last;

    /// <summary>Загрузка/старт: банк из сейва; вернуть, на сколько сдвинуть Bank, чтобы он стал квотой по журналу.</summary>
    public long Reset(long bankNow, long quota, IReadOnlyDictionary<(string Store, string Item), int> cart)
    {
        PendingIncome = 0;
        Owed = Math.Max(0, -quota);
        last = Math.Max(0, quota);
        lastCart = new(cart);
        return last - bankNow;
    }

    /// <summary>
    /// Тик: Bank и корзина PurchasedItems сейчас. Убыль — трата: (цена, что куплено за этот тик), в журнал сразу целиком,
    /// даже если платит доход, ещё не опубликованный (квота шарда может уйти в минус до сейва). Так покупка в потерянном
    /// раунде всегда в журнале с манифестом и вещи вернутся (KO23, EN100). Прибыль — копится до сейва.
    /// </summary>
    /// <remarks>
    /// <paramref name="personalPaid"/> — на сколько за тот же тик убыли личные кошельки: смешанная оплата (EN118) — личный
    /// кошелёк, остаток банком. Тогда в манифест — строка <see cref="PersonalShare"/>: в потерянном раунде личная доля
    /// откатится с миром, а вещи вернутся все — её доплатит банк шарда (<see cref="OweIncome"/>; Q49).
    /// </remarks>
    public (long Spent, List<ManifestLine> Manifest)? Observe(long bankNow, IReadOnlyDictionary<(string Store, string Item), int> cart, long personalPaid = 0)
    {
        long delta = bankNow - last;
        last = bankNow;
        var bought = Diff(lastCart, cart);
        lastCart = new(cart);
        if (delta > 0) { PendingIncome += delta; }
        if (delta < 0 && bought.Count > 0 && personalPaid > 0)
        {
            bought.Add(new ManifestLine(PersonalShare, "", (int)Math.Min(personalPaid, int.MaxValue)));
        }
        return delta < 0 ? (-delta, bought) : null;
    }

    /// <summary>Строка манифеста траты: не вещь, а личная доля смешанной оплаты (Quantity — сумма; Q49). Старый узел её пропустит: префаба нет.</summary>
    public const string PersonalShare = "personal.share";

    /// <summary>Личная доля оплаты по манифесту траты (0 — платил только банк).</summary>
    public static long PersonalShareOf(IEnumerable<ManifestLine> manifest) => manifest.Where(l => l.Store == PersonalShare).Sum(l => (long)l.Quantity);

    /// <summary>
    /// Вещи потерянного раунда вернулись, а личная доля их оплаты откатилась с миром (Q49): доплатить из банка шарда.
    /// Не отдельной операцией журнала, а вычетом из дохода раунда: он уходит в журнал на сейве операцией с номером из
    /// (шард, раунд) (J70) — новое падение до сейва откатит и вычет, и вещи, а загрузка повторит оба ровно раз.
    /// Bank игры сдвинуть на столько же — ApplyQuotaDelta(-amount).
    /// </summary>
    public void OweIncome(long amount) => PendingIncome -= amount;

    /// <summary>Сколько квота ниже нуля: ванильный Bank не бывает меньше 0 (Wallet.ClampBalance), долг гасится следующим приходом.</summary>
    public long Owed { get; private set; }

    /// <summary>Журнал сдвинул квоту не от этой игры (перевод, чужая операция, сверка) — на сколько сдвинуть Bank.</summary>
    public long ApplyQuotaDelta(long delta)
    {
        long target = last - Owed + delta;
        long before = last;
        last = Math.Max(0, target);
        Owed = Math.Max(0, -target);
        return last - before;
    }

    /// <summary>Корзина изменилась не от покупки (вещи потерянного раунда вернули) — не считать это тратой.</summary>
    public void SetCart(IReadOnlyDictionary<(string Store, string Item), int> cart) => lastCart = new(cart);

    /// <summary>Сейв (граница раунда): доход раунда — в журнал, здесь обнуляется. Bank не меняется: квота выросла на столько же.</summary>
    public long TakeIncome()
    {
        long v = PendingIncome;
        PendingIncome = 0;
        return v;
    }

    /// <summary>Что прибавилось в корзине (покупка за тик). Убыль — доставка или отмена, не покупка.</summary>
    public static List<ManifestLine> Diff(IReadOnlyDictionary<(string Store, string Item), int> before, IReadOnlyDictionary<(string Store, string Item), int> after)
    {
        var lines = new List<ManifestLine>();
        foreach (var ((store, item), q) in after.OrderBy(kv => kv.Key.Store, StringComparer.Ordinal).ThenBy(kv => kv.Key.Item, StringComparer.Ordinal))
        {
            int was = before.TryGetValue((store, item), out int b) ? b : 0;
            if (q > was) { lines.Add(new ManifestLine(store, item, q - was)); }
        }
        return lines;
    }
}
