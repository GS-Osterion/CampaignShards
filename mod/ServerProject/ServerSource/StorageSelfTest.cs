// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Живой самотест общих хранилищ без клиента и без окон (SH62; ИЗМЕНЕНИЯ J95). Включается CAMPAIGNSHARDS_STORAGE=1
// (tools/ShardLauncher --storage). Узел и журнал — в сервере, связь — файловая шина, как самотест терминала (J48).
// Аванпоста игроков H&H в песочнице нет: вместо него — основная подлодка песочницы (у обоих шардов одна и та же) и номер
// локации 100; остальное настоящее — ванильные Item.Save/Item.Load, инвентари, очередь удаления.
//   шард 1 входит первым, один -> своё содержимое; шард 2 входит позже -> снимок шарда 1 вместо своего (число вещей равно);
//   шард 1 кладёт лом (crowbar) -> у шарда 2 он появляется; шард 2 его берёт -> у шарда 1 он пропадает;
//   гонка: оба берут одну вещь в одну секунду (время назначает шард 1 строкой журнала) -> у одного «kept», у другого «revoked».
//   «storage selftest PASS» у каждого шарда — успех.
using System.Diagnostics;
using System.Globalization;
using Barotrauma;
using CampaignShards.Coordinator;

namespace CampaignShards;

internal sealed class StorageSelfTest
{
    private const int Location = 100;
    private const ushort Channel = 4242;
    private const string Tag = "storage-selftest ";

    private readonly StorageAgent storage;
    private readonly ushort shard;
    private readonly CoordinatorNode node;
    private readonly SelfTestNet net;
    private readonly LedgerService ledger;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<string> heard = new();
    private readonly List<(string Id, bool Appeared)> changes = new();
    private TimeSpan nextStartTry = TimeSpan.FromSeconds(3);
    private TimeSpan? roundSeenAt, stepAt, heardAt, countAt;
    private bool countSaid;
    private bool entered, done, saidRemoved;
    private int step;
    private string? crowbarId, raceId, myResult;
    private long raceAt;
    private bool holding;
    private readonly List<EconomyFrame> held = new();
    private readonly Action release;

    public StorageSelfTest(EconomyAgent economy, StorageAgent storage, ushort shard, string bus)
    {
        this.storage = storage;
        this.shard = shard;
        ulong epoch = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hello = new HelloBody(GameMain.Version.ToString(), Plugin.ModVersion, "selftest", [], NodeRole.ShardHost, shard);
        if (Tm.Sink is { } sink) { sink.Node = "p" + FileBusLink.PeerOf(shard); }
        node = new CoordinatorNode(new NodeConfig { Proof = (net = new SelfTestNet(bus, shard, clock)).Proof, Self = hello, SeqEpoch = epoch }, net.Transport, Plugin.Log)
        {
            HeartbeatSource = () => new HeartbeatBody(shard, ShardState.Hot, 1, "selftest", 0, 0, 0, Location, false),
        };
        ledger = new LedgerService(node, epoch, Plugin.Log) { IsHot = () => true };
        // Гонка: до своего взятия чужие операции хранилища придерживаются — как сеть с задержкой больше кадра; иначе на одной
        // машине взятие соседа (файловая шина, миллисекунды) успевает раньше своего и гонки нет (самотест J95).
        var host = new EconomyHost(ledger, f =>
        {
            if (holding && f.Kind == EconomyKind.StorageIn) { held.Add(f); }
            else { economy.OnHostFrame(f); }
        }, Plugin.Log);
        release = () =>
        {
            holding = false;
            foreach (var f in held) { economy.OnHostFrame(f); }
            held.Clear();
        };
        economy.ToHost = host.OnFrame;
        // Строки-команды самотеста идут текстом журнала (как терминал), отдельной частотой.
        ledger.TextReceived += op =>
        {
            if (op.To == Channel && TerminalText.Unpack(op.Text).Text is { } t && t.StartsWith(Tag, StringComparison.Ordinal)) { heard.Add(t[Tag.Length..]); }
        };
        storage.Changed += (id, appeared) => changes.Add((id, appeared));
        // Вход — только когда самотест разрешит (шард 2 — позже шарда 1).
        storage.TestOutpost = () => entered && Submarine.MainSub is { } sub ? (sub, Location) : null;
        if (shard != 1) { net.Connect(node, 1); }
        Plugin.Log($"storage selftest: shard {shard}, node {node.Id} {net.Describe}");
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void Say(string text)
    {
        ledger.SendText(Channel, "selftest", Tag + text);
        Plugin.Log($"storage selftest: said \"{text}\"");
    }

    private string? Heard(string prefix) => heard.FirstOrDefault(h => h.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    public void Update()
    {
        node.Tick(clock.Elapsed);
        ledger.Tick(clock.Elapsed);
        if (done || GameMain.Server is null) { return; }
        TimeSpan now = clock.Elapsed;
        if (now > TimeSpan.FromSeconds(240)) { Fail($"timeout at step {step}"); return; }
        if (GameMain.GameSession?.IsRunning != true)
        {
            // Ваниль кончает раунд без живых игроков через 120 с (GameServer.cs:572) — самотест обязан успеть раньше.
            if (roundSeenAt is not null) { Fail($"the round ended at step {step} (vanilla: no living players for 120 s)"); return; }
            if (now >= nextStartTry)
            {
                nextStartTry = now + TimeSpan.FromSeconds(5);
                GameMain.NetLobbyScreen.SelectedModeIdentifier = GameModePreset.Sandbox.Identifier;
                Plugin.Log($"storage selftest: start round -> {GameMain.Server.TryStartGame()}");
            }
            return;
        }
        roundSeenAt ??= now;
        if (now - roundSeenAt < TimeSpan.FromSeconds(3) || !ledger.CaughtUp || node.Peers.Values.All(p => p.Status != PeerStatus.Ready)) { return; }
        try
        {
            if (shard == 1) { Shard1(now); } else { Shard2(now); }
        }
        catch (Exception e)
        {
            Fail(e.ToString());
        }
    }

    private void Next(TimeSpan now)
    {
        step++;
        stepAt = now;
    }

    private void Shard1(TimeSpan now)
    {
        switch (step)
        {
            case 0:
                entered = true;
                Say("entered");
                Next(now);
                return;
            case 1:
                // Шард 2 вошёл и получил наш снимок (его вход отмечен присутствием).
                if (!storage.Book.Active || storage.Book.Pending || !storage.Book.Present.Contains((ushort)2)) { return; }
                if (!countSaid) { Say($"count {storage.Items}"); countSaid = true; }
                // Класть — после того как шард 2 сверил счёт, иначе Put обгонит сверку (самотест J95).
                if (Heard("adopted") is null) { return; }
                var into = storage.Containers.FirstOrDefault(c => c.Inventory.EmptySlotCount > 0) ?? throw new InvalidOperationException("no free slot in the shared storages");
                // PL21 (J98): с --items кладётся предмет другого мода (последний в списке), без — ванильный лом.
                var prefab = SelfTest.ExtraItems().LastOrDefault() ?? ItemPrefab.Find(null, "crowbar".ToIdentifier()) ?? throw new InvalidOperationException("no crowbar prefab");
                var crowbar = new Item(prefab, into.Item.WorldPosition, into.Item.Submarine);
                if (!into.Inventory.TryPutItem(crowbar, user: null)) { throw new InvalidOperationException($"{prefab.Identifier} did not fit"); }
                storage.PollNow();
                crowbarId = TrackedId(crowbar);
                Say($"item {prefab.Identifier} {crowbarId}");
                Plugin.Log($"storage selftest: put {prefab.Identifier} ({prefab.ContentPackage?.Name}) {crowbar.ID} as {crowbarId} into {into.Item.Name}");
                Next(now);
                return;
            case 2:
                // Шард 2 взял лом: у нас он пропал.
                if (!changes.Contains((crowbarId!, false))) { return; }
                Plugin.Log("storage selftest: the put item taken by shard 2 — gone here");
                raceId = storage.Book.Active ? FirstTracked() : null;
                if (raceId is null) { throw new InvalidOperationException("nothing left for the race"); }
                raceAt = (Now / 1000 + 6) * 1000;
                Say($"race {raceId} {raceAt.ToString(CultureInfo.InvariantCulture)}");
                Next(now);
                return;
            default:
                Race(now);
                return;
        }
    }

    private void Shard2(TimeSpan now)
    {
        switch (step)
        {
            case 0:
                // Входим, когда шард 1 уже один и устоялся (его ожидание — StorageBook.PendingTimeoutMs).
                if (Heard("entered") is null) { return; }
                heardAt ??= now;
                if (now - heardAt.Value < TimeSpan.FromMilliseconds(StorageBook.PendingTimeoutMs + 3000)) { return; }
                entered = true;
                Next(now);
                return;
            case 1:
                if (!storage.Book.Active || storage.Book.Pending || Heard("count ") is not { } count) { return; }
                if (storage.Items.ToString(CultureInfo.InvariantCulture) != count)
                {
                    // Спавн снимка идёт очередью EntitySpawner — дать ему до 10 с.
                    countAt ??= now;
                    if (now - countAt.Value > TimeSpan.FromSeconds(10)) { Fail($"after the snapshot {storage.Items} item(s), shard 1 has {count}"); }
                    return;
                }
                Plugin.Log($"storage selftest: contents adopted from shard 1 — {count} item(s), as there");
                Say("adopted");
                Next(now);
                return;
            case 2:
                // Лом шарда 1 появился — берём (выкладываем из хранилища в мир, как игрок взял в руки и бросил).
                if (Heard("item ") is not { } heardItem) { return; }
                // Номер, а не префаб: такой же предмет мог прийти снимком (самотест J95).
                string put = heardItem.Split(' ')[0], appeared = heardItem.Split(' ')[^1];
                if (storage.ItemOf(appeared) is not { } item) { return; }
                if (item.Prefab.Identifier != put) { Fail($"{appeared} arrived as {item.Prefab.Identifier}, shard 1 put {put}"); return; }
                Plugin.Log($"storage selftest: {put} {appeared} appeared here as {item.ID} ({item.Prefab.ContentPackage?.Name}) — taking it");
                item.Drop(null);
                storage.PollNow();
                Next(now);
                return;
            case 3:
                if (Heard("race ") is not { } race) { return; }
                var parts = race.Split(' ');
                raceId = parts[0];
                raceAt = long.Parse(parts[1], CultureInfo.InvariantCulture);
                Next(now);
                return;
            default:
                Race(now);
                return;
        }
    }

    /// <summary>Оба шарда берут одну вещь в назначенную миллисекунду; затем сравнивают исход строками журнала.</summary>
    private void Race(TimeSpan now)
    {
        if (myResult is null)
        {
            holding = true;
            if (Now < raceAt) { return; }
            if (storage.ItemOf(raceId!) is not { } item) { myResult = "removed"; release(); }
            else
            {
                item.Drop(null);
                storage.PollNow();
                release();
                myResult = "pending";
                stepAt = now;
                Plugin.Log($"storage selftest: took {raceId} at {Now - raceAt} ms after the agreed moment");
            }
            return;
        }
        if (myResult == "pending")
        {
            if (now - stepAt!.Value < TimeSpan.FromSeconds(5)) { return; }
            myResult = changes.Contains((raceId!, false)) ? "revoked" : "kept";
            Say($"result{shard} {myResult}");
            return;
        }
        if (myResult == "removed" && !saidRemoved) { Say($"result{shard} removed"); saidRemoved = true; }
        if (Heard($"result{(shard == 1 ? 2 : 1)} ") is not { } other) { return; }
        if (new[] { myResult, other }.Order().SequenceEqual(["kept", "revoked"])) { Pass($"race on {raceId}: here {myResult}, there {other}"); }
        else { Fail($"race on {raceId}: here {myResult}, there {other} (expected one kept and one revoked)"); }
    }

    private string FirstTracked() =>
        storage.Containers.SelectMany(c => c.Inventory.AllItems).Select(i => IdOf(i)).OfType<string>().FirstOrDefault()
        ?? throw new InvalidOperationException("no tracked item");

    private string? IdOf(Item item) => storage.Book.Active ? storage.IdOf(item) : null;

    private string TrackedId(Item item) => IdOf(item) ?? throw new InvalidOperationException($"{item.ID} is not tracked after the poll");

    private void Pass(string summary)
    {
        Plugin.Log($"storage selftest PASS: shard {shard}: {summary}");
        done = true;
    }

    private void Fail(string why)
    {
        Plugin.Log($"storage selftest FAIL: shard {shard}: {why}");
        done = true;
    }
}
