# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# PL21 (ИЗМЕНЕНИЯ J98): совместимость с модами Workshop без окон — те же самотесты переноса (--selftest) и общих хранилищ
# (--storage) с тремя установленными модами без кода: Trolleys (тележка-контейнер), Junk and Stuff (psball — стопка),
# Trashcan Armor (одежда). Бот переноса несёт psball и броню (тележку толкают, в инвентарь она не влезает — лог «did not
# fit», это не провал: её префаб и контент мода загружены); общий склад кладёт броню. Моды берутся
# копией из <SteamLibrary>\steamapps\workshop\content\602960 — ничего не скачивается. Итог — два PASS и код выхода 0.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-mods-selftest.ps1
# Логи:    <Work>\logs\transfer-shard1.log, transfer-shard2.log (перенос); shard1.log, shard2.log (хранилища)
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_mods'),
    [string]$Mods = '2981256960,2774407239,3423422056',
    [string]$Items = 'pushabletrolley,psball,otfx_trashcanarmor'
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
$launch = @('run', '--project', "$mod\tools\ShardLauncher\ShardLauncher.csproj", '-c', 'Release', '--no-build', '--',
    '--game', $Game, '--work', $Work, '--mod', "$mod\bin\LocalMods\CampaignShards", '--shards', '2', '--mods', $Mods, '--items', $Items)
dotnet @launch --seconds 150 --selftest
$transfer = $LASTEXITCODE
# Прогон хранилищ пишет в те же логи — логи переноса отложить.
foreach ($n in 1, 2) { Copy-Item "$Work\logs\shard$n.log" "$Work\logs\transfer-shard$n.log" -Force -ErrorAction SilentlyContinue }
dotnet @launch --seconds 240 --storage
$storage = $LASTEXITCODE
Write-Host "mods selftest: transfer exit $transfer, storage exit $storage"
if ($transfer -ne 0 -or $storage -ne 0) { exit 1 }
exit 0
