# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Холодный шард (J56): два скрытых шарда КАМПАНИИ (DedicatedServer.exe), журнал в самих серверах, файловая шина.
# Дважды: один сохраняется и останавливается (холод) -> другой тратит, двигает репутацию, пишет в терминал, сохраняется,
# останавливается -> первый поднимается из своего сейва один -> второй поднимается, догон (CLAUDE.md SH6, KO30;
# docs/демо_этап4.md п.4). Итог — что видит каждый шард и строка COLD SELFTEST PASS; ~4–6 минут.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-cold-selftest.ps1
# Логи:    <Work>\logs\shard<N>.run<K>.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_cold'),
    [int]$Seconds = 900
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --cold
exit $LASTEXITCODE
