# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Этап 5, живая проверка терминала дальней связи без окон и без клиента: собрать мод, поднять два скрытых шарда
# (DedicatedServer.exe) в песочнице; узел журнала — в самих серверах, связь шардов — файловая шина (CLAUDE.md SV9, J48;
# docs/демо_этап5.md п.2). Шард 1 ставит два терминала на частоте 1234 и набирает строки; шард 2 — терминалы 1234 и 4321.
# Итог — строка TERMINAL SELFTEST PASS и код выхода 0; до 180 с, обычно меньше.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-terminal-selftest.ps1
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_terminal'),
    [int]$Seconds = 180
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --terminal
exit $LASTEXITCODE
