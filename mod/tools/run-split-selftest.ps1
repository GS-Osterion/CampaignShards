# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Разделение на станции, финал и обратное слияние (J86; CLAUDE.md SH46–SH53, KO14, KO38): скрытые шарды КАМПАНИИ
# (DedicatedServer.exe), журнал в самих серверах, файловая шина. Шард 1 один -> вторая подлодка -> разделение рождает шард 2
# из пакета сейва -> финал на шарде 1, сброс у шарда 2 -> шард 2 сливается обратно. Итог — проверки и SPLIT SELFTEST PASS; ~5–8 минут.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-split-selftest.ps1
# Логи:    <Work>\logs\shard<N>.run<K>.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards_split'),
    [int]$Seconds = 1200
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --split
exit $LASTEXITCODE
