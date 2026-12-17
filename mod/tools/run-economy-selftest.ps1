# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Этап 4, живая проверка общего кошелька без окон и без клиента: собрать мод, поднять два скрытых шарда
# (DedicatedServer.exe); журнал — в самих серверах, связь — файловая шина (CLAUDE.md KO24–KO31, docs/демо_этап4.md п.2).
# Итог — строка ECONOMY SELFTEST PASS и код выхода 0; до 180 с, обычно меньше.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-economy-selftest.ps1
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_economy'),
    [int]$Seconds = 180
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --economy
exit $LASTEXITCODE
