// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Поднимает N шардов на одной машине — скрытые DedicatedServer.exe с плагином CampaignShards — и собирает их логи.
//
// Как ваниль поднимает listen-server (CLAUDE.md EN16): клиент запускает DedicatedServer с -ownerkey, -endpoint и
// -pipes, CreateNoWindow, и говорит с ним анонимными пайпами (gh:Barotrauma/BarotraumaClient/ClientSource/Networking/
// ChildServerRelay.cs:17, gh:Barotrauma/BarotraumaClient/ClientSource/Screens/MainMenuScreen/MainMenuScreen.cs:1150).
// Здесь запускатель — это «клиент без окна»: держит пайпы и шлёт ванильный heartbeat пайпа
// (gh:Barotrauma/BarotraumaShared/SharedSource/Networking/ChildServerRelay.cs:22, :314). Сервер с -ownerkey Steam не
// включает (EN18), сокетов не открывает (P2PServerPeer) -> ни окон, ни брандмауэра, ни сети.
//
// Изоляция: игра копируется в --work (своя config_player.xml, свои LocalMods и Data у каждого шарда);
// в папку игры владельца ничего не пишется. Процесс сервера chdir-ится в папку exe (Program.cs:79), поэтому
// у каждого шарда своя папка: файлы верхнего уровня копией, Content — junction на общую копию в --work.
//
// --selftest (этап 3, CLAUDE.md PE14): шарды связаны файловой шиной <work>\bus, каждый стартует раунд, шард 1 переносит
// бота в шард 2. Успех — «selftest PASS» у шарда 2, «removed ok» и «q33 PASS» у шарда 1; запуск кончается сразу после них.
// --crash (J76, CLAUDE.md PE24, Q29): как --selftest, но шард 1 убивает свой процесс сразу после Begin; запускатель поднимает его
// снова (лог shard1.restart.log). Успех — CRASH SELFTEST PASS: бот восстановлен у источника из журнала переносов, цель
// бросила склад, нигде не раздвоен. J90: перенос — на сейве (AtSave): --selftest ещё требует у шарда 1 «waits for the save»
// (Commit только после хука сейва), --crash падает до сейва.
// --now (J90, CLAUDE.md PE30): как --selftest, но «Уйти сейчас»: бот подбирает фонарь, фонарь выпадает у источника («dropped ok»).
// --economy (этап 4, CLAUDE.md KO24–KO31): та же шина, узел координатора и журнал — в самих серверах; шард 1 создаёт
// кампанию и общий банк, шард 2 входит, тратит, сохраняется и загружается. Успех — «economy selftest PASS» у всех шардов.
// --terminal (этап 5, CLAUDE.md SV9, J48): та же шина и узел в сервере; оба шарда в песочнице ставят терминалы дальней связи,
// в шарде 1 набирают строки на частоте 1234. Успех — «terminal selftest PASS» у всех шардов.
// --storage (SH62, J95): та же шина; подлодка песочницы вместо аванпоста игроков — вход со снимком, положил/взял, гонка
// взятия. Успех — «storage selftest PASS» у всех шардов.
// --cold (J56, CLAUDE.md SH6, KO30): та же шина и узел в сервере; два шарда кампании, затем дважды цикл «один уходит в холод
// (сейв и процесс остановлен) — другой меняет банк, репутацию, пишет в терминал и тоже уходит — первый поднимается из своего
// сейва один — второй поднимается, догон»; во втором цикле роли наоборот. Шаги в шарде — командами (ColdScenario.cs).
// --world (J68, CLAUDE.md KO44): как --cold, но сценарий слияния мира двух веток (WorldScenario.cs); итог — WORLD SELFTEST PASS.
// --split (J86, CLAUDE.md SH46–SH53): как --cold, но шард 1 один, разделение на станции рождает шард 2 из пакета сейва, финал
// на шарде 1 сбрасывает шард 2, шард 2 сливается обратно (SplitScenario.cs); итог — SPLIT SELFTEST PASS.
// --foreign (J59, CLAUDE.md KO41): --economy на трёх шардах, но шард 2 — с чужим сейвом (другой секрет, другой отпечаток),
// шард 3 — самозванец (отпечаток кампании шарда 1 из «браузера», секрета нет). Успех — шард 1 не принял ни того, ни другого:
// «refuse … campaign … != …» и «NOT ADMITTED: campaign proof failed» в его логе.
// Ключ кампании (J59): всем шардам прогона — общий секрет CAMPAIGNSHARDS_TEST_SECRET, как копия одного сейва.
// --lan (демо этапа 3 с клиентом): обычные выделенные серверы на 127.0.0.1:27015, 27016 (UDP), та же шина; игрок
// заходит прямым подключением и командой shards_transfer 2 переходит во второй шард (docs/демо_этап3.md п.3).
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

var opt = Options.Parse(args);
Directory.CreateDirectory(opt.Work);
string logs = Path.Combine(opt.Work, "logs");
Directory.CreateDirectory(logs);
// Телеметрия мода (J50): лог событий и метрики каждого шарда — в <work>\logs\tm, заново на каждый прогон; шарды получают
// папку переменной среды (наследуют её от запускателя). --verbose — подробный уровень (каждый heartbeat и кадр шины).
string tm = Path.Combine(logs, "tm");
if (Directory.Exists(tm)) { Directory.Delete(tm, recursive: true); }
Directory.CreateDirectory(tm);
Environment.SetEnvironmentVariable("CAMPAIGNSHARDS_LOGDIR", tm);
if (opt.Verbose) { Environment.SetEnvironmentVariable("CAMPAIGNSHARDS_VERBOSE", "1"); }
// PL21 (J98): --items — предметы других модов, которые самотест даёт боту переноса и кладёт в общий склад.
if (opt.Items.Length > 0) { Environment.SetEnvironmentVariable("CAMPAIGNSHARDS_EXTRA_ITEMS", string.Join(",", opt.Items)); }
string NewSecret() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
// --bus <путь> и --secret <hex> (J101): шина на другой машине (общая папка ЛВС) и общий с её шардами секрет — здесь
// поднимаются шарды 1..--shards, остальные шарды того же прогона запускаются там с тем же секретом; шина не стирается.
string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
string campaignSecret = Arg("--secret") ?? NewSecret();
Environment.SetEnvironmentVariable("CAMPAIGNSHARDS_TEST_SECRET", campaignSecret);
// --net <каналы> и --peer N=ip:порт (J104, CLAUDE.md KO65): связь узлов самотестов — ванильный Lidgren по ЛВС вместо шины
// («lidgren»; «lidgren,bus» — с переходом на шину при отказе); адреса шардов на других машинах — их --peer (порт узла шарда N
// по умолчанию 27571 + N − 1). Шины для обмена кадрами тогда не нужно — лишь своя папка для ключа прогона.
if (Arg("--net") is { } netKinds) { Environment.SetEnvironmentVariable("CAMPAIGNSHARDS_NET", netKinds); }
var peerArgs = args.Select((a, i) => (a, i)).Where(x => x.a == "--peer" && x.i + 1 < args.Length).Select(x => args[x.i + 1]).ToList();
if (peerArgs.Count > 0) { Environment.SetEnvironmentVariable("CAMPAIGNSHARDS_PEERS", string.Join(";", peerArgs)); }
int Finish(int code)
{
    TelemetryReport.Print(tm, logs);
    return code;
}

Console.WriteLine($"game: {opt.Game}\nwork: {opt.Work}\nmod:  {opt.Mod}{(opt.Mods.Length > 0 ? $"\nworkshop mods: {string.Join(", ", opt.Mods)}; items: {string.Join(", ", opt.Items)}" : "")}\nshards: {opt.Shards}, run {opt.Seconds}s{(opt.Verbose ? ", verbose telemetry" : "")}{(opt.SelfTest ? ", transfer selftest" : opt.Economy ? ", economy selftest" : opt.Storage ? ", storage selftest" : opt.Terminal ? ", terminal selftest" : opt.World ? ", world merge selftest" : opt.Split ? ", split selftest" : opt.Cold ? ", cold shard selftest" : "")}");
string bus = Arg("--bus") ?? Path.Combine(opt.Work, "bus");
if (Arg("--bus") is null && Directory.Exists(bus)) { Directory.Delete(bus, recursive: true); }

string sharedContent = Path.Combine(opt.Work, "base", "Content");
if (!Directory.Exists(sharedContent))
{
    Console.WriteLine("copying Content once (~1 GB)...");
    Run("robocopy", $"\"{Path.Combine(opt.Game, "Content")}\" \"{sharedContent}\" /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1", okExitCodes: 7);
}

if (opt.Cold)
{
    var roots = Enumerable.Range(1, 2).Select(i => Path.Combine(opt.Work, $"shard{i}")).ToArray();
    foreach (string r in roots) { PrepareRoot(opt, r, sharedContent); }
    return Finish(opt.World ? ColdScenario.RunWorld(roots, logs, bus) : opt.Split ? ColdScenario.RunSplit(roots, logs, bus) : ColdScenario.Run(roots, logs, bus));
}

var shards = new List<Shard>();
for (int i = 1; i <= opt.Shards; i++)
{
    string root = Path.Combine(opt.Work, $"shard{i}");
    PrepareRoot(opt, root, sharedContent);
    var env = new Dictionary<string, string>();
    if (opt.Foreign && i == 2) { env["CAMPAIGNSHARDS_TEST_SECRET"] = NewSecret(); }
    if (opt.Foreign && i == 3) { env["CAMPAIGNSHARDS_TEST_SECRET"] = NewSecret(); env["CAMPAIGNSHARDS_TEST_IMPOSTOR_OF"] = campaignSecret; }
    shards.Add(Shard.Start(i, root, Path.Combine(logs, $"shard{i}.log"), opt.SelfTest || opt.Lan || opt.Economy || opt.Terminal ? bus : null, opt.Lan ? opt.Shards : 0,
        opt.Economy ? "CAMPAIGNSHARDS_ECONOMY" : opt.Storage ? "CAMPAIGNSHARDS_STORAGE" : opt.Terminal ? "CAMPAIGNSHARDS_TERMINAL" : "CAMPAIGNSHARDS_SELFTEST", opt.Crash ? "crash" : opt.Now ? "now" : "1", extraEnv: env));
}
if (opt.Lan)
{
    Console.WriteLine();
    for (int i = 1; i <= opt.Shards; i++) { Console.WriteLine($"shard {i}: Barotrauma -> Server browser -> Direct join (Add server) -> 127.0.0.1:{Shard.LanPort(i)}"); }
    Console.WriteLine($"Running {opt.Seconds}s; press Enter to stop earlier.");
}

var until = DateTime.UtcNow.AddSeconds(opt.Seconds);
Shard? crashed = null; // --crash: убитый шард 1 (его лог — до падения)
while (DateTime.UtcNow < until && shards.Any(s => !s.Process.HasExited))
{
    foreach (var s in shards) { s.PipeHeartbeat(); }
    Thread.Sleep(1000);
    if (opt.Crash && crashed is null && shards[0].Process.HasExited && ReadLog(shards, 1).Any(l => l.Contains("kills itself")))
    {
        crashed = shards[0];
        Console.WriteLine($"shard 1 died after begin (exit {crashed.ExitCode}) — starting it again from the same folder");
        shards[0] = Shard.Start(1, Path.Combine(opt.Work, "shard1"), Path.Combine(logs, "shard1.restart.log"), bus, 0, "CAMPAIGNSHARDS_SELFTEST", "recover");
    }
    if (opt.Crash) { if (CrashFinished(shards, crashed)) { Console.WriteLine("crash selftest finished"); break; } }
    else if (opt.SelfTest && SelfTestFinished(shards)) { Console.WriteLine("selftest finished"); break; }
    if (opt.Terminal && shards.All(s => ReadLog(shards, s.Id).Any(l => l.Contains($"{TestName(opt)} selftest PASS") || l.Contains($"{TestName(opt)} selftest FAIL")))) { Console.WriteLine($"{TestName(opt)} selftest finished"); break; }
    if (opt.Foreign && ForeignRefused(shards)) { Console.WriteLine("foreign selftest finished"); break; }
    if (opt.Economy && !opt.Foreign && shards.All(s => ReadLog(shards, s.Id).Any(l => l.Contains("economy selftest PASS") || l.Contains("economy selftest FAIL")))) { Console.WriteLine("economy selftest finished"); break; }
    if (opt.Lan && !Console.IsInputRedirected && Console.KeyAvailable && Console.ReadKey(intercept: true).Key == ConsoleKey.Enter) { break; }
}

Console.WriteLine("stopping shards...");
foreach (var s in shards) { s.Stop(); }
crashed?.Stop();

Console.WriteLine();
foreach (var s in shards)
{
    var lines = File.ReadAllLines(s.LogPath).Where(l => l.Contains("[CampaignShards]")).ToArray();
    Console.WriteLine($"=== shard {s.Id}: exit={s.ExitCode}, [CampaignShards] lines: {lines.Length}, log: {s.LogPath}");
    foreach (var l in lines.Take(3).Concat(lines.Length > 3 ? ["  ..."] : []).Concat(lines.Skip(Math.Max(3, lines.Length - 2))))
    {
        Console.WriteLine("  " + l.Trim());
    }
}
if (opt.Foreign)
{
    Console.WriteLine();
    foreach (var s in shards)
    {
        foreach (var l in File.ReadAllLines(s.LogPath).Where(l => l.Contains("campaign key") || l.Contains("selftest node") || l.Contains("refuse") || l.Contains("NOT ADMITTED") || l.Contains("handshake ok")))
        {
            Console.WriteLine($"  [{s.Id}] {l.Trim()}");
        }
    }
    bool pass = ForeignRefused(shards) && !ReadLog(shards, 1).Any(l => l.Contains("handshake ok"));
    Console.WriteLine(pass ? "FOREIGN SELFTEST PASS" : "FOREIGN SELFTEST FAIL");
    return Finish(pass ? 0 : 1);
}
if (opt.Economy)
{
    Console.WriteLine();
    foreach (var s in shards)
    {
        foreach (var l in File.ReadAllLines(s.LogPath).Where(l => l.Contains("economy") || l.Contains("journal") || l.Contains("genesis") || l.Contains("reconcile")))
        {
            Console.WriteLine($"  [{s.Id}] {l.Trim()}");
        }
    }
    bool pass = shards.All(s => s.ExitCode == 0 && ReadLog(shards, s.Id).Any(l => l.Contains("economy selftest PASS")));
    Console.WriteLine(pass ? "ECONOMY SELFTEST PASS" : "ECONOMY SELFTEST FAIL");
    return Finish(pass ? 0 : 1);
}
if (opt.Terminal)
{
    Console.WriteLine();
    foreach (var s in shards)
    {
        foreach (var l in File.ReadAllLines(s.LogPath).Where(l => l.Contains(TestName(opt))))
        {
            Console.WriteLine($"  [{s.Id}] {l.Trim()}");
        }
    }
    bool pass = shards.All(s => s.ExitCode == 0 && ReadLog(shards, s.Id).Any(l => l.Contains($"{TestName(opt)} selftest PASS")));
    Console.WriteLine($"{TestName(opt).ToUpperInvariant()} SELFTEST {(pass ? "PASS" : "FAIL")}");
    return Finish(pass ? 0 : 1);
}
if (opt.Crash)
{
    Console.WriteLine();
    var logsShown = new List<(string Tag, string Path)> { ("1", crashed?.LogPath ?? shards[0].LogPath) };
    if (crashed is not null) { logsShown.Add(("1'", shards[0].LogPath)); }
    logsShown.Add(("2", shards[1].LogPath));
    foreach (var (tag, path) in logsShown)
    {
        var lines = ReadPath(path);
        foreach (var l in lines.Where(l => (l.Contains("selftest") || l.Contains("transfer") || l.Contains("recover") || l.Contains("  diff ")) && !l.Contains("resend accept")))
        {
            Console.WriteLine($"  [{tag}] {l.Trim()}");
        }
        int resends = lines.Count(l => l.Contains("resend accept"));
        if (resends > 0) { Console.WriteLine($"  [{tag}] (+{resends} lines 'no decision yet, resend accept')"); }
    }
    bool pass = crashed is not null && CrashPassed(shards, crashed) && shards.All(s => s.ExitCode == 0);
    Console.WriteLine(pass ? "CRASH SELFTEST PASS" : "CRASH SELFTEST FAIL");
    return Finish(pass ? 0 : 1);
}
if (opt.SelfTest)
{
    Console.WriteLine();
    foreach (var s in shards)
    {
        foreach (var l in File.ReadAllLines(s.LogPath).Where(l => l.Contains("selftest") || l.Contains("transfer") || l.Contains("  diff ")))
        {
            Console.WriteLine($"  [{s.Id}] {l.Trim()}");
        }
    }
    bool pass = shards.All(s => s.ExitCode == 0) && ReadLog(shards, 2).Any(l => l.Contains("selftest PASS")) && ReadLog(shards, 1).Any(l => l.Contains("removed ok"))
                && ReadLog(shards, 1).Any(l => l.Contains("selftest q33 PASS"))
                && ReadLog(shards, 1).Any(l => l.Contains(opt.Now ? "dropped ok" : "waits for the save"));
    Console.WriteLine(pass ? "SELFTEST PASS" : "SELFTEST FAIL");
    return Finish(pass ? 0 : 1);
}
// Успех: каждый шард отдал состояние не меньше двух раз и вышел сам с кодом 0.
return Finish(shards.All(s => s.ExitCode == 0 && File.ReadAllLines(s.LogPath).Count(l => l.Contains("shard status")) >= 2) ? 0 : 1);

// Шард 1 отказал и чужому сейву (отпечаток не тот), и самозванцу (отпечаток тот, ответа на вызов нет).
static bool ForeignRefused(List<Shard> shards)
{
    var log = ReadLog(shards, 1);
    return log.Any(l => l.Contains("refuse ") && l.Contains(": campaign ") && l.Contains(" != "))
        && log.Any(l => l.Contains("NOT ADMITTED: campaign proof failed"));
}

static string TestName(Options o) => o.Storage ? "storage" : "terminal";

static string[] ReadLog(List<Shard> shards, int id) => ReadPath(shards[id - 1].LogPath);

static string[] ReadPath(string path)
{
    using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    return new StreamReader(f).ReadToEnd().Split('\n');
}

static bool SelfTestFinished(List<Shard> shards)
{
    string[] source = ReadLog(shards, 1), target = ReadLog(shards, 2);
    if (source.Any(l => l.Contains("selftest FAIL"))) { return true; }
    return target.Any(l => l.Contains("selftest PASS") || l.Contains("selftest FAIL")) && source.Any(l => l.Contains("removed ok"));
}

// --crash: до падения — проба Q33 и Begin; после — источник восстановил бота из пакета, цель бросила склад и бота у неё нет.
static bool CrashPassed(List<Shard> shards, Shard crashed)
{
    string[] before = ReadPath(crashed.LogPath), after = ReadLog(shards, 1), target = ReadLog(shards, 2);
    return before.Any(l => l.Contains("selftest q33 PASS"))
           && after.Any(l => l.Contains("selftest PASS") && l.Contains("restored at source"))
           && target.Any(l => l.Contains("selftest target: staged package dropped"))
           && !target.Any(l => l.Contains("spawned here"))
           && !before.Concat(after).Concat(target).Any(l => l.Contains("selftest FAIL"));
}

static bool CrashFinished(List<Shard> shards, Shard? crashed)
{
    string[] first = ReadPath((crashed ?? shards[0]).LogPath), target = ReadLog(shards, 2);
    if (first.Concat(target).Any(l => l.Contains("selftest FAIL"))) { return true; }
    if (crashed is null) { return false; }
    string[] after = ReadLog(shards, 1);
    return after.Any(l => l.Contains("selftest PASS") || l.Contains("selftest FAIL"))
           && target.Any(l => l.Contains("selftest target:") || l.Contains("selftest FAIL"));
}

static void PrepareRoot(Options opt, string root, string sharedContent)
{
    Directory.CreateDirectory(root);
    // Журнал переносов прошлого прогона (J76) не должен восстанавливаться в этом: каждый прогон — с чистого шарда.
    foreach (string f in Directory.GetFiles(root, "campaignshards_transfers_s*")) { File.Delete(f); }
    Directory.CreateDirectory(Path.Combine(root, "Data")); // ваниль пишет туда banlist, karma при остановке
    // Настройки ванили из Data (campaignsettings.xml — без него падает старт кампании, karmasettings.xml и др.);
    // папки (Saves, обложки DLC) и списки серверов/банов игрока не берём (ИЗМЕНЕНИЯ J45).
    foreach (string f in Directory.GetFiles(Path.Combine(opt.Game, "Data")))
    {
        string name = Path.GetFileName(f);
        if (name is "bannedplayers.xml" or "recentservers.xml" or "serverblacklist.xml") { continue; }
        string dst = Path.Combine(root, "Data", name);
        if (!File.Exists(dst)) { File.Copy(f, dst); }
    }
    foreach (string f in Directory.GetFiles(opt.Game))
    {
        string dst = Path.Combine(root, Path.GetFileName(f));
        if (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(f).Length) { File.Copy(f, dst, overwrite: true); }
    }
    string x64 = Path.Combine(opt.Game, "x64");
    if (Directory.Exists(x64)) { Run("robocopy", $"\"{x64}\" \"{Path.Combine(root, "x64")}\" /E /NFL /NDL /NJH /NJS /NP", okExitCodes: 7); }

    string content = Path.Combine(root, "Content");
    if (!Directory.Exists(content)) { Run("cmd", $"/c mklink /J \"{content}\" \"{sharedContent}\""); }

    // Свой пакет мода и свой конфиг: включены ваниль, CampaignShards и (--mods, PL21/J98) копии установленных модов Workshop
    // из <SteamLibrary>\steamapps\workshop\content\602960\<id> — ничего не скачивается.
    string modDst = Path.Combine(root, "LocalMods", "CampaignShards");
    if (Directory.Exists(modDst)) { Directory.Delete(modDst, recursive: true); }
    Run("robocopy", $"\"{opt.Mod}\" \"{modDst}\" /E /NFL /NDL /NJH /NJS /NP", okExitCodes: 7);
    var extra = new StringBuilder();
    foreach (string id in opt.Mods)
    {
        string src = Path.GetFullPath(Path.Combine(opt.Game, "..", "..", "workshop", "content", "602960", id));
        if (!File.Exists(Path.Combine(src, "filelist.xml"))) { throw new ArgumentException($"--mods: no installed Workshop item {id} at {src}"); }
        string dst = Path.Combine(root, "LocalMods", "ws" + id);
        if (Directory.Exists(dst)) { Directory.Delete(dst, recursive: true); }
        Run("robocopy", $"\"{src}\" \"{dst}\" /E /NFL /NDL /NJH /NJS /NP", okExitCodes: 7);
        extra.Append($"\n      <package path=\"LocalMods/ws{id}/filelist.xml\" />");
    }
    // --cold: своя папка сейвов шарда — ванильная настройка SavePath (gh:Barotrauma/BarotraumaShared/SharedSource/Utils/SaveUtil.cs:362);
    // иначе temp_server сейва — в AppData владельца, а из песочницы ИИ туда не пишется и сейв молча не создаётся (J56).
    string savePath = opt.Cold ? $" SavePath=\"{System.Security.SecurityElement.Escape(Path.Combine(root, "Saves"))}\"" : "";
    File.WriteAllText(Path.Combine(root, "config_player.xml"),
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <config{savePath}>
          <contentpackages>
            <corepackage path="Content/ContentPackages/Vanilla.xml" />
            <regularpackages>
              <package path="LocalMods/CampaignShards/filelist.xml" />{extra}
            </regularpackages>
          </contentpackages>
        </config>
        """);
    // --lan: игрок с 127.0.0.1 получает ванильно право на команды демо (J51); вне демо права даёт хост.
    if (opt.Lan)
    {
        DemoPermissions.Write(root);
        Console.WriteLine($"{Path.GetFileName(root)}: Data/clientpermissions.xml -> 127.0.0.1: ConsoleCommands {string.Join(", ", DemoPermissions.Commands)}");
    }
}

static void Run(string exe, string arguments, int okExitCodes = 0)
{
    using var p = Process.Start(new ProcessStartInfo(exe, arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
    p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode > okExitCodes) { throw new Exception($"{exe} {arguments} -> exit {p.ExitCode}"); }
}

sealed class Shard
{
    public int Id { get; private init; }
    public string LogPath { get; private init; } = "";
    public Process Process { get; private init; } = null!;
    public int? ExitCode => Process.HasExited ? Process.ExitCode : null;

    private AnonymousPipeServerStream toServer = null!;
    private AnonymousPipeServerStream fromServer = null!;
    private StreamWriter log = null!;
    private bool lan;

    /// <summary>Порт шарда в режиме --lan: 27015, 27016, …</summary>
    public static int LanPort(int id) => 27014 + id;

    /// <param name="lanShards">0 — как ваниль listen-server (пайпы, без сети); N — обычный выделенный сервер на 127.0.0.1 для демо с клиентом.</param>
    /// <param name="selftestVar">переменная среды, которая включает самотест в сервере (без --lan): перенос, экономика или терминал.</param>
    public static Shard Start(int id, string root, string logPath, string? bus, int lanShards = 0, string selftestVar = "CAMPAIGNSHARDS_SELFTEST", string selftestValue = "1", Dictionary<string, string>? extraEnv = null)
    {
        var toServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var fromServer = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var psi = new ProcessStartInfo(Path.Combine(root, "DedicatedServer.exe"))
        {
            WorkingDirectory = root,
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        string[] network = lanShards > 0
            ? ["-port", LanPort(id).ToString(), "-queryport", (LanPort(id) + 100).ToString(), "-public", "false"]
            : ["-endpoint", $"STEAM_1:0:{id}", "-ownerkey", Random.Shared.Next(1, int.MaxValue).ToString(),
               // как в ванили: первым — хэндл, из которого сервер читает, вторым — в который пишет
               "-pipes", toServer.GetClientHandleAsString(), fromServer.GetClientHandleAsString()];
        foreach (string a in new[] { "-name", $"CampaignShards shard {id}", "-nopassword", "-maxplayers", "4" }.Concat(network))
        {
            psi.ArgumentList.Add(a);
        }
        psi.Environment["CAMPAIGNSHARDS_SHARD_ID"] = id.ToString();
        foreach (var (k, v) in extraEnv ?? []) { psi.Environment[k] = v; }
        if (bus is not null)
        {
            psi.Environment["CAMPAIGNSHARDS_BUS"] = bus;
            if (lanShards > 0)
            {
                // Демо: игрок переподключается на 127.0.0.1:<порт цели>; шард 1 стартует раунд, когда зашёл игрок, остальные — сразу.
                psi.Environment["CAMPAIGNSHARDS_ENDPOINTS"] = string.Join(";", Enumerable.Range(1, lanShards).Select(i => $"{i}=127.0.0.1:{LanPort(i)}"));
                psi.Environment["CAMPAIGNSHARDS_AUTOSTART"] = id == 1 ? "client" : "1";
            }
            else
            {
                psi.Environment[selftestVar] = selftestValue;
            }
        }

        var log = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };
        var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (log) { log.WriteLine(e.Data); } } };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (log) { log.WriteLine("ERR " + e.Data); } } };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        toServer.DisposeLocalCopyOfClientHandle();
        fromServer.DisposeLocalCopyOfClientHandle();

        var shard = new Shard { Id = id, LogPath = logPath, Process = p, toServer = toServer, fromServer = fromServer, log = log, lan = lanShards > 0 };
        // Читать всё, что сервер пишет в пайп, иначе он упрётся в полный буфер.
        new Thread(() => { var buf = new byte[65536]; try { while (fromServer.Read(buf) > 0) { } } catch { } }) { IsBackground = true }.Start();
        Console.WriteLine($"shard {id}: pid {p.Id}, hidden{(lanShards > 0 ? $", udp 127.0.0.1:{LanPort(id)}" : "")}, log {logPath}");
        return shard;
    }

    private void Frame(byte status)
    {
        try { toServer.Write([0, 0, 0, 0, status]); } catch (IOException) { }
    }

    /// <summary>Ванильный heartbeat пайпа (WriteStatus.Heartbeat = 0x01): без него сервер через ~22 с считает родителя мёртвым.</summary>
    public void PipeHeartbeat() => Frame(0x01);

    public void Stop()
    {
        Frame(0xCC); // WriteStatus.RequestShutdown
        // --lan: пайпа нет, а консоль скрытого сервера не читается — остаётся остановить процесс (сейва в демо нет).
        if (!Process.WaitForExit(lan ? 0 : 20000))
        {
            Console.WriteLine($"shard {Id}: no exit after shutdown request, killing");
            Process.Kill(entireProcessTree: true);
            Process.WaitForExit();
        }
        Process.WaitForExit(); // дочитать stdout
        toServer.Dispose();
        fromServer.Dispose();
        lock (log) { log.Dispose(); }
    }
}

sealed record Options(string Game, string Work, string Mod, int Shards, int Seconds, bool SelfTest, bool Lan, bool Economy, bool Terminal, bool Verbose, bool Cold, bool Foreign, bool World, bool Crash = false, bool Split = false, bool Now = false, bool Storage = false, string[]? ModList = null, string[]? ItemList = null)
{
    public string[] Mods => ModList ?? [];
    public string[] Items => ItemList ?? [];

    public static Options Parse(string[] args)
    {
        string? Get(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        string game = Get("--game") ?? Environment.GetEnvironmentVariable("BAROTRAUMA_DIR")
                      ?? throw new ArgumentException("--game <папка игры> или BAROTRAUMA_DIR");
        string here = AppContext.BaseDirectory;
        return new Options(
            Path.GetFullPath(game),
            Path.GetFullPath(Get("--work") ?? Path.Combine(Environment.GetEnvironmentVariable("CAMPAIGNSHARDS_WORK")
                                                ?? Path.Combine(here, "..", "..", "..", "..", "..", "work"), "shards")),
            Path.GetFullPath(Get("--mod") ?? Path.Combine(here, "..", "..", "..", "..", "..", "bin", "LocalMods", "CampaignShards")),
            args.Contains("--foreign") ? 3 : int.Parse(Get("--shards") ?? "2"),
            int.Parse(Get("--seconds") ?? (args.Contains("--selftest") || args.Contains("--crash") || args.Contains("--now") || args.Contains("--economy") || args.Contains("--terminal") || args.Contains("--storage") || args.Contains("--foreign") ? "180" : args.Contains("--lan") ? "1800" : "40")),
            args.Contains("--selftest") || args.Contains("--crash") || args.Contains("--now"),
            args.Contains("--lan"),
            args.Contains("--economy") || args.Contains("--foreign"),
            args.Contains("--terminal") || args.Contains("--storage"),
            args.Contains("--verbose"),
            args.Contains("--cold") || args.Contains("--world") || args.Contains("--split"),
            args.Contains("--foreign"),
            args.Contains("--world"),
            args.Contains("--crash"),
            args.Contains("--split"),
            args.Contains("--now"),
            args.Contains("--storage"),
            (Get("--mods") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            (Get("--items") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
