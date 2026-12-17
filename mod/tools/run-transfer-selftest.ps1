# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Этап 3, живая проверка переноса без окон: собрать мод, поднять два скрытых шарда (DedicatedServer.exe), шард 1
# переносит бота в шард 2 (CLAUDE.md PE14). Итог — строка SELFTEST PASS и код выхода 0; до 120 с, обычно меньше.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-transfer-selftest.ps1
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards'),
    [int]$Seconds = 120
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --selftest
exit $LASTEXITCODE
