// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Общие хранилища аванпоста игроков H&H на сервере шарда (CLAUDE.md SH62, EN200–EN205; ИЗМЕНЕНИЯ J91, J95).
//   какое хранилище — по коду игры, без списков идентификаторов (PL21): предмет аванпоста игроков (StartOutpost с TeamID
//   Team1/Team2, OutpostBuilder.cs:437), не в инвентаре, с видимым ItemContainer, не подбирается, без Powered (станки, зарядки,
//   фабрикатор, разборщик) и без компонентов не из сборки игры (рабочие места и генераторы DLC — индивидуальны, J91);
//   положил / взял — опросом публичного состояния раз в ScanPeriod (событий у Inventory нет, EN203), как терминал (J48);
//   вещь в слоте = единица синхронизации; правка внутри неё (сумка, ящик с патронами) = взял старую + положил новую;
//   появилась у нас по чужой операции — ваниль: Item.Load + TryPutItem + SpawnEntity, как Character.SpawnInventoryItemsRecursive
//   (Character.cs:5994); пропала — EntitySpawner.AddItemToRemoveQueue (вместе с содержимым, EntitySpawner.cs:399).
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class StorageAgent : IStorageWorld
{
    private static readonly TimeSpan ScanPeriod = TimeSpan.FromSeconds(0.25);
    private static readonly TimeSpan ContainerPeriod = TimeSpan.FromSeconds(5);
    /// <summary>Сколько мс после начала сеанса смена вложенного не считается правкой (ваниль досыпает содержимое).</summary>
    private const long SettleMs = 5000;

    private sealed record Box(string Key, Item Owner, ItemContainer Container);
    private sealed class Tracked(string id, Box box, Item item, string print)
    {
        public string Id = id;
        public Box Box = box;
        public Item Item = item;
        public string Print = print;
    }

    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly StorageBook book;
    private readonly ushort shard;
    private readonly Dictionary<string, Tracked> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<Item, Tracked> byItem = new();
    /// <summary>Взятое своими недавно: номер -> вещь (для отмены, если чужое взятие было раньше).</summary>
    private readonly Dictionary<string, Item> takenItems = new(StringComparer.Ordinal);
    /// <summary>Убираемые по чужому взятию: до обработки очереди удаления ещё лежат в слоте — не принять за «положили».</summary>
    private readonly HashSet<Item> removing = new();
    private List<Box> boxes = new();
    private TimeSpan nextScan, nextBoxes;
    private object? roundKey;
    private int counter;

    public StorageAgent(ushort shard)
    {
        this.shard = shard;
        book = new StorageBook(shard, this, s => Plugin.Log(s));
    }

    /// <summary>Куда идут операции — к хосту журнала (EconomyAgent.SendToHost).</summary>
    public Action<EconomyFrame> ToHost { get; set; } = _ => { };

    public StorageBook Book => book;
    public int Boxes => boxes.Count;
    public int Items => byId.Count;
    /// <summary>Вещь появилась по чужой операции или пропала — для самотеста (номер, true = появилась).</summary>
    public event Action<string, bool>? Changed;

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Кадр StorageIn от хоста журнала: операция другого шарда.</summary>
    public void OnHostFrame(EconomyFrame f)
    {
        if (f.Kind != EconomyKind.StorageIn) { return; }
        StorageOp op;
        try { op = StorageOp.FromFrame(f.Xml); }
        catch (Exception ex) when (ex is MalformedFrameException or FormatException) { Plugin.Log($"storage: bad frame dropped: {ex.Message}"); return; }
        if (GameMain.GameSession?.IsRunning != true || !book.Active) { return; }
        try
        {
            if (book.OnForeign(op, Now, Contents) is { } answer) { Send(answer); }
        }
        catch (Exception ex)
        {
            Plugin.Log($"storage: {op} failed: {ex.Message}");
        }
    }

    public void Update()
    {
        if (GameMain.GameSession?.IsRunning != true || Level.Loaded is not { } level)
        {
            if (book.Active) { Plugin.Log("storage: round over — session closed"); }
            Reset();
            return;
        }
        if (!ReferenceEquals(roundKey, level))
        {
            Reset();
            roundKey = level;
        }
        if (!book.Active && clock.Elapsed >= nextBoxes && Outpost(level) is not null && Location(level) is int loc and >= 0)
        {
            RescanBoxes(level);
            if (boxes.Count > 0)
            {
                var enter = book.Enter(loc, Now);
                foreach (var b in boxes)
                {
                    foreach (var item in TopItems(b)) { Track(NewId(), b, item); }
                }
                Plugin.Log($"storage: player outpost at location {loc}: {boxes.Count} shared storage(s), {byId.Count} item(s)");
                Tm.Info("storage", "enter", ("location", loc), ("boxes", boxes.Count), ("items", byId.Count));
                Send(enter);
            }
        }
        if (!book.Active) { return; }
        TimeSpan now = clock.Elapsed;
        if (now < nextScan) { return; }
        nextScan = now + ScanPeriod;
        book.Tick(Now);
        if (now >= nextBoxes) { RescanBoxes(level); }
        Poll();
    }

    private void Reset()
    {
        book.Leave();
        byId.Clear();
        byItem.Clear();
        takenItems.Clear();
        removing.Clear();
        boxes.Clear();
        roundKey = null;
        nextBoxes = TimeSpan.Zero;
    }

    private string NewId() => $"{shard}.{book.SessionStart}.{++counter}";

    private void Send(StorageOp op)
    {
        if (!book.Needed(op)) { return; }
        ToHost(new EconomyFrame(EconomyKind.StorageOut, Xml: op.ToFrame()));
        Tm.Info("storage", op.Act.ToString().ToLowerInvariant(), ("id", op.Id), ("bytes", op.Blob.Length));
    }

    /// <summary>Самотест (StorageSelfTest): подлодка песочницы вместо аванпоста игроков и выдуманный номер локации; null — игра.</summary>
    internal Func<(Submarine Outpost, int Location)?>? TestOutpost { get; set; }

    private Submarine? Outpost(Level level) => TestOutpost is { } t ? t()?.Outpost : PlayerOutpost(level);

    private int Location(Level level) => TestOutpost is { } t ? t()?.Location ?? -1 : LocationIndex(level);

    /// <summary>Самотест: номер вещи хранилища и вещь по номеру; общие контейнеры; опрос сейчас, не ждать периода.</summary>
    internal Item? ItemOf(string id) => byId.TryGetValue(id, out var t) ? t.Item : null;
    internal string? IdOf(Item item) => byItem.TryGetValue(item, out var t) ? t.Id : null;
    internal IReadOnlyList<ItemContainer> Containers => boxes.Select(b => b.Container).ToList();
    internal void PollNow() { if (book.Active) { Poll(); } }

    /// <summary>Аванпост игроков H&H загружен как уровень этого раунда (EN201) — или null.</summary>
    public static Submarine? PlayerOutpost(Level level) =>
        level.Type == LevelData.LevelType.Outpost && level.StartOutpost is { } o && o.TeamID is CharacterTeamType.Team1 or CharacterTeamType.Team2 ? o : null;

    private static int LocationIndex(Level level) =>
        GameMain.GameSession?.Map is { } map && level.StartLocation is { } l ? map.Locations.IndexOf(l) : -1;

    /// <summary>Хранилище, а не станок (EN205): правило по коду игры, без списков идентификаторов.</summary>
    public static bool IsStorage(Item item, Submarine outpost)
    {
        if (item.Removed) { return false; }
        var vanilla = typeof(Item).Assembly;
        return new StorageTraits(
            InPlayerOutpost: item.Submarine == outpost,
            InInventory: item.ParentInventory is not null,
            Interactable: !item.NonInteractable,
            VisibleContainer: item.GetComponents<ItemContainer>().Any(c => c.DrawInventory),
            Pickable: item.GetComponents<Pickable>().Any(p => p is not Door && p.CanBePicked),
            Powered: item.Components.Any(c => c is Powered),
            ForeignComponent: item.Components.Any(c => c.GetType().Assembly != vanilla)).IsStorage;
    }

    private void RescanBoxes(Level level)
    {
        nextBoxes = clock.Elapsed + ContainerPeriod;
        if (Outpost(level) is not { } outpost) { boxes = new(); return; }
        var found = new List<Box>();
        foreach (var item in Item.ItemList.Where(i => IsStorage(i, outpost)))
        {
            var containers = item.GetComponents<ItemContainer>().ToList();
            for (int n = 0; n < containers.Count; n++)
            {
                if (!containers[n].DrawInventory) { continue; }
                // Ключ одинаков в любом экземпляре того же аванпоста: ID предметов у шардов разные (EN202); позиция — от начала
                // своей подлодки, как ваниль считает стыковку (Position - HiddenSubPosition, Submarine.cs:1582): HiddenSubPosition
                // зависит от размера уровня (Submarine.cs:1789) — у шардов разный (самотест J95).
                var at = item.Position - (item.Submarine?.HiddenSubPosition ?? Vector2.Zero);
                found.Add(new Box($"{item.Prefab.Identifier}@{(int)MathF.Round(at.X)},{(int)MathF.Round(at.Y)}#{n}", item, containers[n]));
            }
        }
        boxes = found;
    }

    private static IEnumerable<Item> TopItems(Box b) => b.Container.Inventory.AllItems.Distinct().ToList();

    private static string Print(Item item) =>
        string.Join(",", AllInside(item).Select(i => i.ID).Order());

    private static IEnumerable<Item> AllInside(Item item) => item.ContainedItems.SelectMany(i => AllInside(i).Prepend(i));

    private Tracked Track(string id, Box box, Item item)
    {
        var t = new Tracked(id, box, item, Print(item));
        byId[id] = t;
        byItem[item] = t;
        return t;
    }

    private void Untrack(Tracked t)
    {
        byId.Remove(t.Id);
        byItem.Remove(t.Item);
    }

    /// <summary>Сравнить хранилища с учётом: новая вещь — Put, ушедшая или изменённая внутри — Take (и Put нового вида).</summary>
    private void Poll()
    {
        long now = Now;
        foreach (var t in byItem.Values.ToList())
        {
            bool gone = t.Item.Removed || t.Box.Owner.Removed || t.Item.ParentInventory != t.Box.Container.Inventory;
            if (gone)
            {
                Untrack(t);
                if (!t.Item.Removed) { takenItems[t.Id] = t.Item; }
                Send(book.LocalTake(t.Id, now));
                continue;
            }
            string print = Print(t.Item);
            if (print != t.Print && now - book.SessionStart < SettleMs)
            {
                // Первые секунды сеанса ваниль ещё досыпает вложенное (магазины, батареи) — это не правка игрока (самотест J95).
                t.Print = print;
            }
            else if (print != t.Print)
            {
                // Правка внутри вещи хранилища: у других — старая уходит, новая приходит целиком.
                Untrack(t);
                Send(book.LocalTake(t.Id, now));
                Put(t.Box, t.Item, now);
            }
        }
        foreach (var b in boxes)
        {
            if (b.Owner.Removed) { continue; }
            foreach (var item in TopItems(b).Where(i => !byItem.ContainsKey(i) && !removing.Contains(i))) { Put(b, item, now); }
        }
        removing.RemoveWhere(i => i.Removed);
        foreach (var id in takenItems.Where(kv => kv.Value.Removed).Select(kv => kv.Key).ToList()) { takenItems.Remove(id); }
    }

    private void Put(Box b, Item item, long now)
    {
        string id = NewId();
        Track(id, b, item);
        Send(book.LocalPut(id, b.Key, SaveItem(b.Container.Inventory, item), now));
    }

    /// <summary>Вещь — ванильным XML, как Character.SaveInventory (Character.cs:5841): Item.Save, слот «i», вложенные «inventory».</summary>
    private static XElement SaveItem(Inventory inventory, Item item)
    {
        var holder = new XElement("x");
        var el = item.Save(holder);
        el.SetAttributeValue("i", string.Join(",", inventory.FindIndices(item)));
        foreach (var container in item.GetComponents<ItemContainer>())
        {
            var child = new XElement("inventory");
            el.Add(child);
            Character.SaveInventory(container.Inventory, child);
        }
        el.Remove();
        return el;
    }

    private IEnumerable<StorageItem> Contents() =>
        byId.Values.Where(t => !t.Item.Removed).Select(t => new StorageItem(t.Id, t.Box.Key, SaveItem(t.Box.Container.Inventory, t.Item))).ToList();

    // ---- IStorageWorld: что решил StorageBook ----

    public bool Has(string id) => byId.ContainsKey(id);

    public IReadOnlyCollection<string> Ids => byId.Keys.ToList();

    public void Spawn(string id, string key, XElement xml)
    {
        if (boxes.FirstOrDefault(b => b.Key == key && !b.Owner.Removed) is not { } box)
        {
            Plugin.Log($"storage: no container {key} here for {id} — not spawned (outpost layout differs?)");
            Tm.Info("storage", "spawn.nobox", ("id", id), ("key", key));
            return;
        }
        var item = SpawnInto(box.Container.Inventory, xml);
        if (item is null)
        {
            Plugin.Log($"storage: {id} did not fit into {key} — not spawned");
            Tm.Info("storage", "spawn.full", ("id", id), ("key", key));
            return;
        }
        Track(id, box, item);
        Changed?.Invoke(id, true);
    }

    public void Remove(string id)
    {
        if (!byId.TryGetValue(id, out var t)) { return; }
        Untrack(t);
        if (!t.Item.Removed)
        {
            // Слот освободить сразу: очередь удаления дойдёт кадром позже, а снимок спавнит своё в те же слоты (самотест J95).
            // Item.Remove делает то же самое (Inventory.RemoveItem), только позже.
            t.Item.ParentInventory?.RemoveItem(t.Item);
            removing.Add(t.Item);
            Entity.Spawner?.AddItemToRemoveQueue(t.Item);
        }
        Changed?.Invoke(id, false);
    }

    public void Revoke(string id)
    {
        if (!takenItems.Remove(id, out var item) || item.Removed) { return; }
        var holder = item.GetRootInventoryOwner() as Character;
        // Положили обратно (уже под новым номером) — опрос сам увидит удаление и разошлёт взятие нового номера.
        Entity.Spawner?.AddItemToRemoveQueue(item);
        Plugin.Log($"storage: {item.Name} ({id}) was taken first by another crew — removed from {(holder?.Name ?? "the world")}");
        Tm.Info("storage", "revoked", ("id", id), ("holder", holder?.Name ?? ""));
        if (holder is not null && GameMain.Server?.ConnectedClients.FirstOrDefault(c => c.Character == holder) is { } client)
        {
            Plugin.GameNetwork.SendToClient(client, NetworkHeaders.StorageLost, new StorageLostNet(item.Name));
        }
        Changed?.Invoke(id, false);
    }

    /// <summary>Вещь из XML — в инвентарь, как Character.SpawnInventoryItemsRecursive (Character.cs:5994); вложенное — рекурсивно.</summary>
    private static Item? SpawnInto(Inventory inventory, XElement element)
    {
        var item = Item.Load(element.FromPackage(null), inventory.Owner.Submarine, IdRemap.DiscardId, deferPropertyEvents: true);
        if (item is null) { return null; }
        item.ParentInventory = inventory;
        Entity.Spawner?.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
        if (!MathUtils.NearlyEqual(item.Condition, item.MaxCondition)) { item.CreateStatusEvent(loadingRound: true); }
        item.FlushPendingLoadedPropertyEvents(createNetworkEvent: true);
        int[] slots = element.Attribute("i")?.Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out int v) ? v : -1).Where(v => v >= 0).ToArray() ?? [];
        bool put = slots.Length > 0 && slots[0] < inventory.Capacity && inventory.CanBePutInSlot(item, slots[0], ignoreCondition: true)
            && inventory.TryPutItem(item, slots[0], allowSwapping: false, allowCombine: false, user: null, createNetworkEvent: true);
        // Слот занят (положили почти одновременно) — в любой свободный, как ваниль кладёт без слота.
        put = put || inventory.TryPutItem(item, user: null, createNetworkEvent: true);
        if (!put)
        {
            Entity.Spawner?.AddItemToRemoveQueue(item);
            return null;
        }
        var containers = item.GetComponents<ItemContainer>().ToList();
        int n = 0;
        foreach (var child in element.Elements().Where(e => e.Name.LocalName.Equals("inventory", StringComparison.OrdinalIgnoreCase)))
        {
            if (n >= containers.Count) { break; }
            foreach (var sub in child.Elements()) { SpawnInto(containers[n].Inventory, sub); }
            n++;
        }
        return item;
    }
}
