# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Слияние мира (этап 7, J68; CLAUDE.md KO44): два скрытых шарда КАМПАНИИ (DedicatedServer.exe), журнал в самих серверах,
# файловая шина. Общая точка -> две ветки (2 и 1 шаг мира, награды шага 200 и 150, убитый и вынесенное «a» и «b») ->
# шард 2 уходит в холод, шард 1 применяет слитый мир, шард 2 поднимается и применяет. Итог — проверки и WORLD SELFTEST PASS; ~5–7 минут.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-world-selftest.ps1
# Логи:    <Work>\logs\shard<N>.run<K>.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_world'),
    [int]$Seconds = 1200
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --world
exit $LASTEXITCODE
