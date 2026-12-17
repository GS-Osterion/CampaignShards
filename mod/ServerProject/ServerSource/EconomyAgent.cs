// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Экономика шарда на сервере (этап 4; CLAUDE.md KO26–KO29, EN117–EN124, ИЗМЕНЕНИЯ J45). Журнал ведёт клиент-хост
// (узел координатора, ★A); здесь только то, что видит игра:
//   Bank шарда = квота + доход раунда (ShardBank); убыль — трата сразу клиенту с манифестом покупки, прибыль — до сейва;
//   репутация фракций — дельты клиенту; дельты от журнала — обратно в Bank (Give/Deduct синхронизируются ванилью) и
//   SetReputation;
//   сейв: журнал (зеркало от клиента) — элементом в сейв кампании через ванильный хук CampaignSave (EN6), доход раунда — клиенту;
//   загрузка: журнал из сейва — клиенту; покупки потерянного раунда — обратно в PurchasedItems недоставленными (EN100).
// Ключ кампании (KO39, J59): секрет — элементом в сейве рядом с журналом; новая кампания или сейв до J59 — создаётся;
// клиентам шарда — только отпечаток (ShardStatus) и ответы на вызов по их просьбе (KO41), сам секрет из сервера не выходит.
// Без Harmony: опрос Bank.Balance, PurchasedItems и Reputation.Value раз в тик (ID2).
using System.Globalization;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class EconomyAgent
{
    private readonly ShardBank bank = new();
    private readonly Dictionary<Identifier, float> rep = new();
    private readonly Dictionary<Character, int> personal = new();
    private CampaignMode? campaign;
    private EconomyFrame? loaded;
    private bool loadPending;
    private bool isNew;
    private XElement? journalFromSave;
    private XElement? mirror;
    private uint currentRound = 1;
    private CampaignKey? key;

    public CampaignMode? Campaign => campaign;

    /// <summary>Раунд, который запишет следующий сейв (мир берёт его для своей операции до прибавки; J68).</summary>
    public uint CurrentRound => currentRound;

    /// <summary>Кампания загружена, а Loaded хосту ещё не ушёл (Bank читается на следующем тике).</summary>
    public bool LoadPending => loadPending;

    /// <summary>Сдвиги от журнала — миру: это не награды шага (WorldAgent, J68).</summary>
    public event Action<long>? BankShifted;
    public event Action<string, long>? RepShifted;

    /// <summary>Слитый мир от хоста журнала — агенту мира (J68).</summary>
    public Action<EconomyFrame>? WorldSink { get; set; }

    /// <summary>Петля кампании по журналу — агенту финала (SH52, J86).</summary>
    public Action<EconomyFrame>? FinaleSink { get; set; }

    /// <summary>Ключ текущей кампании; null — кампании нет.</summary>
    public CampaignKey? Key => campaign is not null && GameMain.GameSession?.Campaign == campaign ? key : null;

    /// <summary>
    /// Самотесты на шине (ShardLauncher): общий секрет всех шардов прогона — как копия одного сейва; только для новой
    /// кампании и только при CAMPAIGNSHARDS_BUS.
    /// </summary>
    public static CampaignKey? BusTestKey() =>
        Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_BUS") is { Length: > 0 }
            ? CampaignKey.FromHex(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_TEST_SECRET"))
            : null;

    public EconomyAgent()
    {
        // Метрики экономики шарда (J50): ванильный Bank и сумма личных кошельков игроков (продажа идёт туда, J47).
        Tm.Gauge("bank.balance", () => campaign is not null && GameMain.GameSession?.Campaign == campaign ? campaign.Bank.Balance : null);
        Tm.Gauge("wallet.personal", () => campaign is null ? null
            : GameMain.Server?.ConnectedClients.Sum(c => (double)(c.Character is { Removed: false } ch ? ch.Wallet.Balance : 0)));
        Tm.Gauge("bank.income_pending", () => campaign is null ? null : bank.PendingIncome);
    }

    // ---------------- Ванильные хуки ----------------

    /// <summary>CampaignLoad (gh:Barotrauma/BarotraumaShared/SharedSource/GameSession/GameModes/MultiPlayerCampaign.cs:148, :276).</summary>
    public void OnCampaignLoad(CampaignMode mode, Option<XElement> loadElement, CampaignSettings settings)
    {
        campaign = mode;
        isNew = !loadElement.TryUnwrap(out var el);
        journalFromSave = el?.Element(Ledger.XmlName);
        key = CampaignKey.FromSave(el, out bool keyCreated, BusTestKey());
        Plugin.Log(isNew ? $"campaign key: created for the new campaign, fingerprint {CampaignKey.Hex(key.Fingerprint)}"
            : keyCreated ? $"campaign key: none in the save (saved before J59) — created, fingerprint {CampaignKey.Hex(key.Fingerprint)}; it goes into the save with the next save"
            : $"campaign key: from the save, fingerprint {CampaignKey.Hex(key.Fingerprint)}");
        Tm.Info("economy", "campaign.key", ("fingerprint", CampaignKey.Hex(key.Fingerprint)), ("created", keyCreated));
        mirror = journalFromSave is null ? null : new XElement(journalFromSave);
        currentRound = (journalFromSave is null ? 0 : Ledger.RoundOf(journalFromSave)) + 1;
        // Bank новой кампании ставится после конструктора — читать на следующем тике.
        loadPending = true;
        Plugin.Log($"economy: campaign {(isNew ? "started" : "loaded")}, journal in save: {(journalFromSave is null ? "none" : $"round {currentRound - 1}, {journalFromSave.Elements("op").Count()} ops")}");
        Tm.Info("economy", isNew ? "campaign.started" : "campaign.loaded", ("saved_round", currentRound - 1), ("journal_ops", journalFromSave?.Elements("op").Count() ?? 0));
    }

    /// <summary>
    /// CampaignSave — конец MultiPlayerCampaign.Save (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:1740).
    /// Ваниль при загрузке незнакомый элемент пропускает — сейв открывается и без мода (ID2).
    /// </summary>
    public void OnCampaignSave(CampaignMode mode, XElement modeElement)
    {
        if (mode != campaign) { return; }
        key?.WriteTo(modeElement);   // и при пересохранении на загрузке: старый сейв получает ключ сразу
        if (loadPending)
        {
            // Ваниль пересохраняет кампанию сразу при загрузке (gh:Barotrauma/BarotraumaShared/SharedSource/GameSession/GameSession.cs:270,
            // isSavingOnLoading) и при старте новой (MultiPlayerCampaign.cs:137) — это не граница раунда: журнал сейва
            // остаётся как был, раунд не растёт, дохода нет (иначе покупки потерянного раунда считались бы сохранёнными; J45).
            modeElement.Element(Ledger.XmlName)?.Remove();
            if (journalFromSave is not null) { modeElement.Add(new XElement(journalFromSave)); }
            Plugin.Log($"economy: save on loading — journal of the save kept, round {currentRound - 1}");
            return;
        }
        if (mirror is null && loaded is null) { return; }
        Observe();
        long income = bank.TakeIncome();
        var el = mirror is null ? new XElement(Ledger.XmlName) : new XElement(mirror);
        el.SetAttributeValue("round", currentRound);
        el.SetAttributeValue("income", income);
        modeElement.Element(Ledger.XmlName)?.Remove();
        modeElement.Add(el);
        Plugin.Log($"economy: round {currentRound} saved, income {income} -> common bank, journal {el.Elements("op").Count()} ops in the save");
        Tm.Info("economy", "saved", ("round", currentRound), ("income", income), ("journal_ops", el.Elements("op").Count()));
        Send(new EconomyFrame(EconomyKind.Saved, income, currentRound));
        currentRound++;
    }

    // ---------------- Тик ----------------

    public void Update()
    {
        if (campaign is null || GameMain.GameSession?.Campaign != campaign) { return; }
        if (loadPending)
        {
            loadPending = false;
            long b = campaign.Bank.Balance;
            bank.Reset(b, b, Cart());
            PersonalPaid();   // точка отсчёта личных кошельков
            foreach (var f in campaign.Factions) { rep[f.Prefab.Identifier] = f.Reputation.Value; }
            loaded = new EconomyFrame(EconomyKind.Loaded, b, currentRound - 1, isNew,
                Text: (journalFromSave?.Attribute("income")?.Value ?? "0"), Xml: journalFromSave?.ToString(SaveOptions.DisableFormatting) ?? "");
            Send(loaded);
            return;
        }
        Observe();
    }

    private void Observe()
    {
        if (campaign is null) { return; }
        long incomeBefore = bank.PendingIncome;
        var observed = bank.Observe(campaign.Bank.Balance, Cart(), PersonalPaid());
        if (bank.PendingIncome > incomeBefore)
        {
            Tm.Info("economy", "income", ("amount", bank.PendingIncome - incomeBefore), ("pending", bank.PendingIncome), ("bank", campaign.Bank.Balance));
        }
        if (observed is { } spend)
        {
            Plugin.Log($"economy: bank -{spend.Spent}{(spend.Manifest.Count > 0 ? ", bought " + string.Join(", ", spend.Manifest.Select(l => $"{l.Quantity}x {l.Item}")) : "")}");
            Tm.Info("economy", "spend", ("amount", spend.Spent), ("lines", spend.Manifest.Count), ("bank", campaign.Bank.Balance),
                ("items", string.Join(",", spend.Manifest.Select(l => $"{l.Quantity}x{l.Item}"))));
            Send(new EconomyFrame(EconomyKind.Spend, spend.Spent, currentRound, Manifest: spend.Manifest));
        }
        foreach (var f in campaign.Factions)
        {
            var id = f.Prefab.Identifier;
            float now = f.Reputation.Value;
            float was = rep.TryGetValue(id, out float v) ? v : now;
            long milli = (long)Math.Round((now - was) * 1000);
            if (milli != 0)
            {
                rep[id] = now;
                Send(new EconomyFrame(EconomyKind.Rep, milli, Text: id.Value));
                Tm.Info("economy", "rep", ("faction", id.Value), ("milli", milli), ("value", now));
            }
        }
    }

    /// <summary>
    /// На сколько убыли личные кошельки с прошлого опроса (смешанная оплата покупки, EN118; Q49). Кошелёк — у персонажа
    /// (gh:Barotrauma/BarotraumaServer/ServerSource/GameSession/GameModes/MultiPlayerCampaign.cs:36); новый персонаж — точка отсчёта.
    /// </summary>
    private long PersonalPaid()
    {
        long paid = 0;
        var seen = new HashSet<Character>();
        foreach (var c in Character.CharacterList)
        {
            if (c.Removed || c.Wallet is not { } w) { continue; }
            seen.Add(c);
            if (personal.TryGetValue(c, out int was) && w.Balance < was) { paid += was - w.Balance; }
            personal[c] = w.Balance;
        }
        foreach (var gone in personal.Keys.Where(c => !seen.Contains(c)).ToList()) { personal.Remove(gone); }
        return paid;
    }

    /// <summary>Корзина: магазин -> вещь -> штук, по PurchasedItems (gh:Barotrauma/BarotraumaShared/SharedSource/GameSession/CargoManager.cs:152).</summary>
    private Dictionary<(string Store, string Item), int> Cart()
    {
        var cart = new Dictionary<(string, string), int>();
        if (campaign?.CargoManager is not { } cm) { return cart; }
        foreach (var (store, items) in cm.PurchasedItems)
        {
            foreach (var pi in items)
            {
                var key = (store.Value, pi.ItemPrefabIdentifier.Value);
                cart[key] = (cart.TryGetValue(key, out int q) ? q : 0) + pi.Quantity;
            }
        }
        return cart;
    }

    // ---------------- Ключ кампании: ответ на вызов за своего клиента (KO41) ----------------

    /// <summary>
    /// Клиент шарда просит ответ на вызов рукопожатия: сервер считает HMAC своим секретом, только если клиент сам —
    /// доказывающий или проверяющий (CampaignKey.MacFor). Пустой Mac — отказ.
    /// </summary>
    public void OnProofRequest(CampaignProofNet req, Client sender)
    {
        ulong requester = sender.AccountId.TryUnwrap(out var acc) && acc is SteamId sid ? sid.Value : 0;
        byte[]? mac = Key?.MacFor(requester, req.Nonce ?? [], req.Prover, req.Verifier);
        if (mac is null)
        {
            Plugin.Log($"campaign proof for {sender.Name}: refused ({(Key is null ? "no campaign" : requester == 0 ? "no Steam account" : "not their own handshake")})");
            Tm.Warn("economy", "proof.refused", ("client", sender.Name), ("has_key", Key is not null));
        }
        Plugin.GameNetwork.SendToClient(sender, NetworkHeaders.CampaignProof, new CampaignProofNet { Id = req.Id, Prover = req.Prover, Verifier = req.Verifier, Nonce = [], Mac = mac ?? [] });
    }

    // ---------------- Клиент-хост ----------------

    public void OnFrame(EconomyFrameNet frame, Client sender)
    {
        if (GameMain.Server?.OwnerConnection is not { } owner || sender.Connection != owner)
        {
            Plugin.Log($"drop economy frame from {sender.Name}: not the shard host");
            return;
        }
        OnHostFrame(EconomyFrame.Decode(frame.Payload ?? []));
    }

    /// <summary>Кадр от хоста журнала: клиента-хоста или (самотест) EconomyHost в этом же процессе.</summary>
    public void OnHostFrame(EconomyFrame f)
    {
        switch (f.Kind)
        {
            case EconomyKind.Hello:
                if (loaded is not null)
                {
                    // Узел запущен после загрузки: Bank сейчас — точка отсчёта; журнал — какой есть в зеркале.
                    Observe();
                    Send(loaded with { Amount = bank.Expected, Xml = mirror?.ToString(SaveOptions.DisableFormatting) ?? loaded.Xml });
                }
                break;
            case EconomyKind.QuotaDelta:
                ShiftBank(f.Amount, f.Text);
                break;
            case EconomyKind.RepDelta:
                ShiftRep(f.Text, f.Amount);
                break;
            case EconomyKind.Mirror:
                mirror = string.IsNullOrEmpty(f.Xml) ? mirror : XElement.Parse(f.Xml);
                break;
            case EconomyKind.Redeliver:
                Redeliver(f.Manifest ?? []);
                break;
            case EconomyKind.TerminalIn:
                TerminalSink?.Invoke(f);
                break;
            case EconomyKind.WorldState:
                WorldSink?.Invoke(f);
                break;
            case EconomyKind.CampaignLoop:
                FinaleSink?.Invoke(f);
                break;
            case EconomyKind.StorageIn:
                StorageSink?.Invoke(f);
                break;
            case EconomyKind.ClaimIn:
                ClaimSink?.Invoke(f);
                break;
        }
    }

    private void ShiftBank(long delta, string why)
    {
        if (campaign is null) { return; }
        Observe();   // сначала забрать свои изменения игры, чтобы дельта не смешалась с ними
        long applied = bank.ApplyQuotaDelta(delta);
        int amount = (int)Math.Clamp(Math.Abs(applied), 0, int.MaxValue);
        if (applied > 0) { campaign.Bank.Give(amount); }
        else if (applied < 0) { campaign.Bank.Deduct(amount); }
        BankShifted?.Invoke(applied);
        Plugin.Log($"economy: bank {(applied >= 0 ? "+" : "")}{applied} from the journal ({why}), now {campaign.Bank.Balance}");
        Tm.Info("economy", "bank.shift", ("delta", delta), ("applied", applied), ("bank", campaign.Bank.Balance), ("why", why));

        // Ваниль режет Bank в 0…MaxMoney: что не легло — увидит следующий Observe как изменение игры.
    }

    private void ShiftRep(string faction, long milli)
    {
        var f = campaign?.Factions.FirstOrDefault(x => x.Prefab.Identifier == faction);
        if (f is null) { Plugin.Log($"economy: reputation of unknown faction '{faction}' ignored"); return; }
        float target = f.Reputation.Value + milli / 1000f;
        float before = f.Reputation.Value;
        f.Reputation.SetReputation(target);
        rep[f.Prefab.Identifier] = f.Reputation.Value;
        RepShifted?.Invoke(faction, (long)Math.Round((f.Reputation.Value - before) * 1000));
        Plugin.Log(FormattableString.Invariant($"economy: reputation {faction} {milli / 1000f:+0.###;-0.###} from the journal, now {f.Reputation.Value:0.###}"));
    }

    /// <summary>Покупки потерянного раунда: обратно в PurchasedItems, недоставленными — ваниль создаст их в начале раунда (EN100).</summary>
    private void Redeliver(IReadOnlyList<ManifestLine> lines)
    {
        if (campaign?.CargoManager is not { } cm) { return; }
        Observe();   // сначала свои изменения игры: корзина ниже вырастет не от покупки
        foreach (var l in lines.Where(l => l.Store != ShardBank.PersonalShare))
        {
            if (!ItemPrefab.Prefabs.TryGet(l.Item.ToIdentifier(), out var prefab))
            {
                Plugin.Log($"economy: lost-round item '{l.Item}' has no prefab, skipped");
                continue;
            }
            var list = cm.GetPurchasedItems(l.Store.ToIdentifier(), create: true);
            var existing = list.Find(p => p.ItemPrefabIdentifier == prefab.Identifier && !p.DeliverImmediately && !p.Delivered);
            if (existing is not null) { existing.Quantity += l.Quantity; }
            else { list.Add(new PurchasedItem(prefab, l.Quantity, buyerCharacterInfoId: 0) { DeliverImmediately = false }); }
            Plugin.Log(string.Create(CultureInfo.InvariantCulture, $"economy: lost round — {l.Quantity}x {l.Item} back as undelivered purchase ({l.Store})"));
        }
        // Корзина выросла не от покупки — не считать её следующей тратой.
        bank.SetCart(Cart());
        // Личная доля смешанной оплаты откатилась с миром, а вещи вернулись все — доплачивает банк шарда вычетом из дохода
        // раунда (ShardBank.OweIncome; Q49): иначе она возвращалась бы даром.
        long share = ShardBank.PersonalShareOf(lines);
        if (share > 0)
        {
            bank.OweIncome(share);
            ShiftBank(-share, "lost round: personal share of the purchase, paid by the bank");
            Tm.Info("economy", "lost_round.personal_share", ("amount", share), ("income_pending", bank.PendingIncome));
        }
    }

    /// <summary>Куда идут кадры к хосту журнала: по умолчанию клиенту-хосту шарда; самотест подменяет на свой EconomyHost.</summary>
    public Action<EconomyFrame> ToHost { get; set; } = SendToHostClient;

    private void Send(EconomyFrame f) => ToHost(f);

    /// <summary>Тем же путём к хосту журнала идут строки терминала дальней связи (TerminalAgent, J48).</summary>
    public void SendToHost(EconomyFrame f) => ToHost(f);

    /// <summary>Строки терминала от хоста журнала — агенту терминала (J48).</summary>
    public Action<EconomyFrame>? TerminalSink { get; set; }

    /// <summary>Кадры StorageIn — общим хранилищам аванпоста игроков (StorageAgent, J95).</summary>
    public Action<EconomyFrame>? StorageSink { get; set; }

    /// <summary>Кадры ClaimIn — заявки неповторяемых событий других шардов (EventClaimAgent, J96).</summary>
    public Action<EconomyFrame>? ClaimSink { get; set; }

    private static void SendToHostClient(EconomyFrame f)
    {
        var owner = GameMain.Server?.OwnerConnection;
        Client? host = owner is null ? null : GameMain.Server!.ConnectedClients.FirstOrDefault(c => c.Connection == owner);
        if (host is null)
        {
            Plugin.Log($"economy {f.Kind}: no host client connected, not sent");
            return;
        }
        Plugin.GameNetwork.SendToClient(host, NetworkHeaders.Economy, new EconomyFrameNet { Payload = f.Encode() });
    }
}
