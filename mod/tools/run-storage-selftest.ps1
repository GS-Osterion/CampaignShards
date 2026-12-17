# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Общие хранилища аванпоста игроков без окон и без клиента (SH62, ИЗМЕНЕНИЯ J95): два скрытых шарда (DedicatedServer.exe) в
# песочнице, узел журнала — в серверах, связь — файловая шина. Аванпоста игроков H&H в песочнице нет — его место занимает
# основная подлодка песочницы (StorageSelfTest.cs): вход со снимком, положил/взял, гонка взятия одной вещи.
# Итог — STORAGE SELFTEST PASS и код выхода 0; до 180 с.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-storage-selftest.ps1
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_storage'),
    [int]$Seconds = 240
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --storage
exit $LASTEXITCODE
