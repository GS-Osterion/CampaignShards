// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Живой самотест переноса без клиента и без окон (CLAUDE.md PE14; docs/демо_этап3.md п.2). Включается переменной
// CAMPAIGNSHARDS_SELFTEST=1 (ставит tools/ShardLauncher --selftest). Шарды связаны файловой шиной (FileBusLink).
//   шард 1: стартует раунд, создаёт бота-механика со снаряжением профессии, геном в слоте HealthInterface (генный
//           сплайсер с генетическим материалом), ранами, талантом и личными деньгами; переносит его в шард 2;
//           после Commit проверяет, что персонаж и все его предметы исчезли здесь.
//   шард 2: стартует раунд; по Commit создаёт персонажа из пакета ванильными вызовами и сравнивает новый ванильный
//           снимок с пакетом поэлементно (кроме ID сущностей и номера отсека). Строка «selftest PASS» — успех.
// Q33 (J76): до переноса шард 1 замораживает бота тем же вызовом, что перенос (GodMode), на 5 с — с кровотечением и ядом
//           здоровье не меняется («selftest q33 PASS»); контроль — 2 с без заморозки, здоровье меняется.
// Q29 (J76), CAMPAIGNSHARDS_SELFTEST=crash (ShardLauncher --crash): шард 1 сразу после Begin убивает свой процесс; запускатель
//           поднимает его снова с =recover. Журнал переносов на диске -> Abort, бот восстановлен у источника из пакета
//           («selftest PASS … restored at source»), цель бросает склад («selftest target: staged package dropped»).
// J90 (PE28–PE30): режим «1» — перенос на сейве: бот уходит сразу (TransferMode.AtSave), цель принимает, но Commit ждёт сейва
//           («selftest source: … waits for the save»); затем тот же хук сейва, что зовёт ваниль (TransferAgent.OnCampaignSave),
//           -> Commit. «crash» — уход AtSave и падение до сейва: переноса не было, бот восстановлен у источника.
//           «now» (ShardLauncher --now) — «Уйти сейчас»: бот подбирает фонарь после появления; фонарь падает в мир источника
//           («selftest source: dropped ok»), остальное уходит заморозкой.
using System.Diagnostics;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using CampaignShards.Coordinator;
using Microsoft.Xna.Framework;

namespace CampaignShards;

/// <summary>Демо на одной машине (ShardLauncher --lan): песочница стартует сама — сразу или когда зашёл первый игрок.</summary>
internal sealed class RoundStarter(bool waitForClient)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TimeSpan next = TimeSpan.FromSeconds(3);

    public void Update()
    {
        if (GameMain.Server is null || GameMain.GameSession?.IsRunning == true || clock.Elapsed < next) { return; }
        next = clock.Elapsed + TimeSpan.FromSeconds(5);
        if (waitForClient && GameMain.Server.ConnectedClients.Count == 0) { return; }
        GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.Sandbox.Identifier;
        Plugin.Log($"autostart: start round -> {GameMain.Server.TryStartGame()}");
    }
}

internal sealed class SelfTest
{
    public const string BotName = "Selftest Mechanic";
    public static readonly TimeSpan FreezeProbe = TimeSpan.FromSeconds(5), ControlProbe = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Атрибуты, которые ваниль назначает заново при каждом спавне: ID сущности, ID вложенных предметов (contained),
    /// отсек и прямоугольник в мире (hull, rect — где стоит персонаж, не что на нём).
    /// </summary>
    public static readonly HashSet<string> Volatile = ["ID", "contained", "hull", "rect"];

    /// <summary>
    /// Списки-множества — ваниль держит их в HashSet/ImmutableHashSet и пишет в порядке хеша: Item.Tags (Item.cs:103),
    /// Character@tags (HeadPreset.TagSet, CharacterParams.cs:509), IdCard@OwnerTags (IdCard.cs:35), requireditem@items
    /// (RelatedItem.Identifiers, RelatedItem.cs:164). Сравниваются как множества.
    /// </summary>
    public static readonly HashSet<string> Sets = ["Tags", "tags", "OwnerTags", "items"];

    private readonly TransferAgent agent;
    private readonly string mode; // "1" — на сейве, "now" — «Уйти сейчас», "crash" — источник падает после Begin, "recover" — после падения
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TransferRecord? started;
    private TimeSpan? saveAt;
    private Item? picked;
    private int dropped;
    private TimeSpan nextStartTry = TimeSpan.FromSeconds(3);
    private TimeSpan? roundSeenAt;
    private Character? bot;
    private List<Item> botItems = [];
    private TimeSpan? beginAt;
    private TimeSpan? checkRemovalAt;
    private TimeSpan? probeAt, controlAt;
    private XElement? healthFrozen, healthThawed;
    private bool done;

    public SelfTest(TransferAgent agent, string mode)
    {
        this.agent = agent;
        this.mode = mode;
        agent.Manager.Committed += t =>
        {
            Plugin.Log(FormattableString.Invariant($"selftest source: commit {(agent.Now - t.BegunAt).TotalMilliseconds:0} ms after begin, package {t.Package.Length} B"));
            checkRemovalAt = clock.Elapsed + TimeSpan.FromSeconds(1);
        };
        agent.Manager.Aborted += t =>
        {
            if (mode == "recover" && t.Role == TransferRole.Source && t.Recovered)
            {
                Plugin.Log($"selftest recover: transfer {t.Id} aborted after the source restart ({t.Reason}), restoring the character here");
            }
            else if (mode == "crash" && t.Role == TransferRole.Target)
            {
                bool alive = Character.CharacterList.Any(c => c.Name == BotName && !c.Removed);
                Plugin.Log(alive
                    ? "selftest FAIL: target has the character although the transfer was aborted"
                    : $"selftest target: staged package dropped after the source restart ({t.Reason}); character not here");
                done = true;
            }
            else
            {
                Plugin.Log($"selftest FAIL: transfer aborted ({t.Reason})");
                done = true;
            }
        };
        agent.Spawned += Compare;
        Plugin.Log($"selftest on ({mode}): shard {agent.ShardId} is {(agent.ShardId == 1 ? "source" : "target")}");
    }

    public void Update()
    {
        if (done || GameMain.Server is null) { return; }
        TimeSpan now = clock.Elapsed;

        if (GameMain.GameSession?.IsRunning != true)
        {
            if (now >= nextStartTry)
            {
                nextStartTry = now + TimeSpan.FromSeconds(5);
                // Самотесту нужен любой раунд без сейва кампании: песочница (TryStartGame кампанию не стартует, GameServer.cs:2612).
                GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.Sandbox.Identifier;
                Plugin.Log($"selftest: start round -> {GameMain.Server.TryStartGame()}");
            }
            return;
        }
        roundSeenAt ??= now;

        if (mode == "recover") { return; } // ждём Spawned: бот восстанавливается из журнала переносов

        const string account = TransferAgent.BotPrefix + BotName;
        if (agent.ShardId == 1 && bot is null && now - roundSeenAt >= TimeSpan.FromSeconds(3))
        {
            bot = SpawnBot();
            botItems = bot.Inventory.FindAllItems(recursive: true).ToList();
            Plugin.Log($"selftest source: bot '{bot.Name}' spawned with {botItems.Count} items: {string.Join(", ", botItems.Select(i => i.Prefab.Identifier))}");
        }
        else if (agent.ShardId == 1 && bot is not null && probeAt is null && now - roundSeenAt >= TimeSpan.FromSeconds(5))
        {
            // Q33: та же заморозка, что у переноса (SnapshotAndFreeze), снимок пакета не нужен.
            if (agent.SnapshotAndFreeze(account, out _, out string why) is null) { Plugin.Log($"selftest FAIL: freeze refused: {why}"); done = true; return; }
            healthFrozen = Health(bot);
            probeAt = now;
            Plugin.Log($"selftest q33: frozen, {Afflictions(bot)}; waiting {FreezeProbe.TotalSeconds:0} s");
        }
        else if (probeAt is { } p && controlAt is null && now - p >= FreezeProbe)
        {
            healthThawed = Health(bot!);
            var (lost, healed) = FrozenDiff(bot!, healthFrozen!, healthThawed);
            Plugin.Log(lost.Count == 0
                ? $"selftest q33 PASS: frozen {FreezeProbe.TotalSeconds:0} s, nothing ticked or grew; " +
                  $"vanilla species regeneration only (CharacterHealth.UpdateDamageReductions): {(healed.Count == 0 ? "none" : string.Join("; ", healed))}; now {Afflictions(bot!)}"
                : $"selftest FAIL: q33: health changed while frozen: {string.Join("; ", lost)}");
            if (lost.Count != 0) { done = true; return; }
            agent.UnfreezeAccount(account);
            controlAt = now;
        }
        else if (controlAt is { } c && beginAt is null && now - c >= ControlProbe)
        {
            var (diff, _) = FrozenDiff(bot!, healthThawed!, Health(bot!));
            if (diff.Count == 0) { Plugin.Log("selftest FAIL: q33 control: health did not change without freeze — the probe proves nothing"); done = true; return; }
            Plugin.Log($"selftest q33 control: unfrozen {ControlProbe.TotalSeconds:0} s, health changed ({diff.Count} differences): {Afflictions(bot!)}");

            if (mode == "now")
            {
                // PE30: подобрано после появления (после «сейва») — выпадет; остальное уйдёт заморозкой.
                picked = new Item(ItemPrefab.Find(null, "flashlight".ToIdentifier()), bot!.WorldPosition, bot.Submarine);
                bool put = bot.Inventory.TryPutItem(picked, bot, CharacterInventory.AnySlot);
                dropped = agent.DropUnsaved(bot);
                Plugin.Log($"selftest source: picked up a flashlight after the spawn (in inventory={put}); leave now: {dropped} items dropped");
            }
            beginAt = now;
            var start = agent.Manager.Begin(account, 2, agent.Now, mode is "1" or "crash" ? TransferMode.AtSave : TransferMode.Freeze);
            if (!start.Ok) { Plugin.Log($"selftest FAIL: begin refused: {start.Error}"); done = true; return; }
            started = start.Transfer;
            if (mode == "1")
            {
                if (!bot!.Removed || botItems.Any(i => !i.Removed)) { Plugin.Log("selftest FAIL: AtSave: the character is still in the world after the withdrawal"); done = true; return; }
                Plugin.Log($"selftest source: withdrawn before the save ({botItems.Count} items gone), the commit must wait for the save");
                saveAt = now + TimeSpan.FromSeconds(4);
            }
            if (mode == "crash")
            {
                // Q29: журнал уже на диске (Begin пишет его до кадра), Begin — в ящике цели; решения ещё нет.
                // Plugin.Log — очередь DebugConsole, печатается циклом сервера; после Kill её не будет -> прямо в stdout.
                string last = $"[CampaignShards] selftest crash: source process kills itself between begin and decision (journal {agent.Store.Path}, {new FileInfo(agent.Store.Path).Length} B)";
                Console.WriteLine(last);
                Console.Out.Flush();
                Process.GetCurrentProcess().Kill();
            }
        }
        else if (saveAt is { } s && now >= s && checkRemovalAt is null)
        {
            // До сейва Commit не уходит, хотя цель уже приняла (J90, PE28).
            saveAt = null;
            if (started is not { State: TransferState.Prepared, Accepted: true })
            {
                Plugin.Log($"selftest FAIL: AtSave: before the save the transfer is {started?.State}, accepted={started?.Accepted}");
                done = true;
                return;
            }
            Plugin.Log($"selftest source: target accepted, no commit for {(agent.Now - started.BegunAt).TotalSeconds:0} s — waits for the save; the vanilla save hook now");
            agent.OnCampaignSave(); // тот же вызов, что из PluginCampaignSaveDelegate; решение — такт спустя
        }
        else if (checkRemovalAt is { } at && now >= at)
        {
            checkRemovalAt = null;
            int left = botItems.Count(i => !i.Removed);
            bool gone = bot!.Removed && left == 0 && !Character.CharacterList.Contains(bot);
            Plugin.Log(gone
                ? $"selftest source: removed ok (character and {botItems.Count} items gone, nothing dropped)"
                : $"selftest FAIL: source still has character={!bot.Removed} items={left}");
            if (picked is not null)
            {
                bool inWorld = !picked.Removed && picked.ParentInventory is null;
                bool notInPackage = started?.Data?.Descendants("Item").All(i => (string?)i.Attribute("identifier") != "flashlight") == true;
                Plugin.Log(inWorld && notInPackage && dropped > 0
                    ? $"selftest source: dropped ok (the flashlight picked up this round stayed here in the world, not in the package; {dropped} items dropped)"
                    : $"selftest FAIL: leave now: flashlight in world={inWorld}, absent from package={notInPackage}, dropped={dropped}");
            }
            done = true;
        }
    }

    private Character SpawnBot()
    {
        var info = new CharacterInfo(CharacterPrefab.HumanSpeciesName, BotName, jobOrJobPrefab: JobPrefab.Get("mechanic".ToIdentifier()));
        Submarine? sub = Submarine.MainSub;
        WayPoint? spawnPoint = sub is null ? null : WayPoint.SelectCrewSpawnPoints([info], sub).FirstOrDefault();
        Vector2 position = spawnPoint?.WorldPosition ?? Vector2.Zero;

        // Как бот на старте раунда (GameServer.cs:3170): Create, TeamID, GiveJobItems, GiveIdCardTags.
        Character character = Character.Create(info, position, info.Name, isRemotePlayer: false, hasAi: true);
        character.TeamID = CharacterTeamType.Team1;
        character.GiveJobItems(isPvPMode: false, spawnPoint);
        character.GiveIdCardTags(spawnPoint);
        info.StartItemsGiven = true;

        // Гены: генный сплайсер в слоте HealthInterface, внутри генетический материал (Content/Items/Genetic/genetic.xml).
        var splicer = new Item(ItemPrefab.Find(null, "genesplicer".ToIdentifier()), position, sub);
        var gene = new Item(ItemPrefab.Find(null, "geneticmaterialcrawler".ToIdentifier()), position, sub);
        bool inSlot = character.Inventory.TryPutItem(splicer, character, [InvSlotType.HealthInterface]);
        bool inSplicer = splicer.OwnInventory?.TryPutItem(gene, null) == true;
        Plugin.Log($"selftest source: gene splicer in HealthInterface={inSlot}, genetic material inside={inSplicer}");

        // Раны и аффликции: ожог на ноге, внутренние повреждения в торсе; для Q33 — тикающие: кровотечение на руке, яд.
        character.CharacterHealth.ApplyAffliction(character.AnimController.GetLimb(LimbType.LeftLeg), AfflictionPrefab.Burn.Instantiate(12f));
        character.CharacterHealth.ApplyAffliction(character.AnimController.GetLimb(LimbType.Torso), AfflictionPrefab.InternalDamage.Instantiate(7f));
        character.CharacterHealth.ApplyAffliction(character.AnimController.GetLimb(LimbType.LeftArm), AfflictionPrefab.Bleeding.Instantiate(20f));
        character.CharacterHealth.ApplyAffliction(null, AfflictionPrefab.Prefabs["morbusinepoisoning"].Instantiate(15f));

        // PL21 (J98): предметы других модов (CAMPAIGNSHARDS_EXTRA_ITEMS, ShardLauncher --items): первый с контейнером —
        // в руки, остальное — внутрь него, не влезло — в инвентарь; сравнение пакета на шарде 2 то же, ванильным снимком.
        Item? box = null;
        foreach (var prefab in ExtraItems())
        {
            var it = new Item(prefab, position, sub);
            bool put = box?.OwnInventory?.TryPutItem(it, null) == true || character.Inventory.TryPutItem(it, character, CharacterInventory.AnySlot);
            if (box is null && it.OwnInventory is not null && put) { box = it; }
            Plugin.Log($"selftest source: mod item {prefab.Identifier} ({prefab.ContentPackage?.Name}) {(put ? "given" + (it.ParentInventory?.Owner == box && box != it ? $" inside {box!.Prefab.Identifier}" : "") : "did not fit")}");
        }

        // Талант и личный кошелёк.
        character.GiveTalent("salvagecrew".ToIdentifier());
        character.Wallet.Give(1234);
        agent.RegisterBot(BotName, character);
        return character;
    }

    /// <summary>Префабы из CAMPAIGNSHARDS_EXTRA_ITEMS (PL21); неизвестный id — ошибка самотеста (мод не загрузился).</summary>
    public static IEnumerable<ItemPrefab> ExtraItems() =>
        (Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_EXTRA_ITEMS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(id => ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var p) ? p : throw new InvalidOperationException($"no item prefab '{id}' — is its mod enabled?"))
        .ToList();

    /// <summary>Ванильное сохранение здоровья (CharacterHealth.Save) — им же здоровье едет в пакете.</summary>
    private static XElement Health(Character c)
    {
        var e = new XElement("health");
        c.CharacterHealth.Save(e);
        return e;
    }

    /// <summary>
    /// Q33: что изменилось в здоровье за заморозку. GodMode останавливает тиканье и рост (CharacterHealth.cs:912, :450);
    /// вне его защиты — только UpdateDamageReductions (:983): снижение «damage», «burn», «bleeding» по параметрам вида
    /// (Human.xml BurnReduction 0.075/с). Это заживление (прибавка) — в <c>healed</c>; остальное — в <c>lost</c>.
    /// </summary>
    private static (List<string> Lost, List<string> Healed) FrozenDiff(Character c, XElement before, XElement after)
    {
        var hp = c.Params.Health;
        bool Regenerates(string id)
        {
            var type = AfflictionPrefab.Prefabs.TryGet(id.ToIdentifier(), out var pr) ? pr.AfflictionType.Value : id;
            bool Is(string k) => id == k || type == k;
            return (Is("burn") && hp.BurnReduction > 0) || (Is("bleeding") && hp.BleedingReduction > 0) || (Is("damage") && hp.ConstantHealthRegeneration > 0);
        }
        static Dictionary<string, float> Map(XElement h) => h.Descendants("Affliction").ToDictionary(
            a => $"{(a.Parent?.Name == "LimbHealth" ? "limb" + a.Parent.Attribute("i")?.Value : "body")}/{a.Attribute("identifier")?.Value}",
            a => float.Parse(a.Attribute("strength")!.Value, System.Globalization.CultureInfo.InvariantCulture));
        var b = Map(before);
        var a = Map(after);
        var lost = new List<string>();
        var healed = new List<string>();
        foreach (var key in b.Keys.Union(a.Keys))
        {
            float x = b.GetValueOrDefault(key), y = a.GetValueOrDefault(key);
            if (x == y) { continue; }
            string line = FormattableString.Invariant($"{key} {x:0.###} -> {y:0.###}");
            (y < x && Regenerates(key[(key.IndexOf('/') + 1)..]) ? healed : lost).Add(line);
        }
        if (before.Attribute("severedjoints")?.Value != after.Attribute("severedjoints")?.Value) { lost.Add("severedjoints"); }
        return (lost, healed);
    }

    private static string Afflictions(Character c) =>
        string.Join(", ", c.CharacterHealth.GetAllAfflictions().Where(a => a.Strength > 0)
            .Select(a => FormattableString.Invariant($"{a.Prefab.Identifier} {a.Strength:0.###}")));

    private void Compare(TransferRecord t, Character character)
    {
        var after = TransferAgent.SnapshotBot(character, t.Account);
        var diff = TransferPackage.Diff(t.Data!, after, Volatile, Sets, limit: 200);
        int items = character.Inventory.FindAllItems(recursive: true).Count();
        int afflictions = character.CharacterHealth.GetAllAfflictions().Count(a => a.Strength > 0);
        bool gene = character.Inventory.GetItemInLimbSlot(InvSlotType.HealthInterface)?.ContainedItems.Any(i => i.Prefab.Identifier.Value.StartsWith("geneticmaterial", StringComparison.Ordinal)) == true;
        string facts = $"items={items} afflictions={afflictions} gene-in-slot={gene} wallet={character.Wallet.Balance} talents={character.Info.UnlockedTalents.Count} skills={character.Info.Job?.GetSkills().Count() ?? 0}";
        if (mode == "crash")
        {
            Plugin.Log($"selftest FAIL: target spawned the character although the source died before a decision; {facts}");
        }
        else if (diff.Count == 0)
        {
            string where = t.Recovered && t.Role == TransferRole.Source ? "restored at source after the restart" : "arrived whole";
            Plugin.Log($"selftest PASS: '{character.Name}' {where}, package == fresh vanilla snapshot (ignoring {string.Join(",", Volatile)}; tags as sets); {facts}; {Afflictions(character)}");
        }
        else
        {
            Plugin.Log($"selftest FAIL: {diff.Count} differences; {facts}");
            foreach (string d in diff) { Plugin.Log("  diff " + d); }
        }
        done = true;
    }
}
