# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# J90 (CLAUDE.md PE30), живая проверка «Уйти сейчас» без окон: два скрытых шарда, шард 1 создаёт бота, бот подбирает фонарь
# после появления, «Уйти сейчас» роняет фонарь у источника и переносит бота заморозкой в шард 2. Итог — SELFTEST PASS и код 0:
# у шарда 1 «dropped ok» и «removed ok», у шарда 2 «selftest PASS» (пакет без фонаря == свежий ванильный снимок).
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-transfer-now-selftest.ps1
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards'),
    [int]$Seconds = 180
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --now
exit $LASTEXITCODE
