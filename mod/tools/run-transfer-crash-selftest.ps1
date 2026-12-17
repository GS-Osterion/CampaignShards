# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Q29 (J76), живая проверка падения источника посреди переноса без окон: два скрытых шарда, шард 1 замораживает бота
# (проба Q33), начинает перенос в шард 2 и убивает свой процесс до решения; запускатель поднимает его снова. Итог — строка
# CRASH SELFTEST PASS и код 0: бот восстановлен у источника из журнала переносов, цель бросила склад (CLAUDE.md PE24).
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-transfer-crash-selftest.ps1
# Логи:    <Work>\logs\shard1.log (до падения), shard1.restart.log, shard2.log — строки с [CampaignShards].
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
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --crash
exit $LASTEXITCODE
