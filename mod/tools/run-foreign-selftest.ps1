# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# J59 (KO41), живая проверка «чужого не пускаем» без окон и без клиента: собрать мод, поднять три скрытых шарда
# (DedicatedServer.exe) на файловой шине: шард 2 — с чужим сейвом (другой секрет), шард 3 — самозванец (отпечаток шарда 1 без секрета).
# Итог — строка FOREIGN SELFTEST PASS (шард 1 не принял ни одного) и код выхода 0; до 180 с, обычно меньше.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-foreign-selftest.ps1
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_foreign'),
    [int]$Seconds = 180
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --seconds $Seconds --foreign
exit $LASTEXITCODE
