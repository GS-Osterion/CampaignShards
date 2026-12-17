# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Этап 3, демо переноса с клиентом на одной машине (docs/демо_этап3.md п.3): два скрытых выделенных сервера на
# 127.0.0.1:27015 и 127.0.0.1:27016, связанных файловой шиной. Окон серверов нет; окно — только игра владельца.
# Запуск:  powershell -ExecutionPolicy Bypass -File mod\tools\run-transfer-demo.ps1
# Стоп:    Enter в этом окне (или сами через 30 минут).
# Логи:    <Work>\logs\shard1.log, shard2.log — строки с [CampaignShards].
param(
    [string]$Game = $env:BAROTRAUMA_DIR,
    [string]$Work = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'work' }) 'shards'),
    [int]$Seconds = 1800
)
$ErrorActionPreference = 'Stop'
if (-not $Game) { throw 'нужна папка игры: -Game <путь> или переменная BAROTRAUMA_DIR' }
$mod = Split-Path -Parent $PSScriptRoot
dotnet build "$mod\CampaignShards.slnx" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
dotnet run --project "$mod\tools\ShardLauncher\ShardLauncher.csproj" -c Release --no-build -- `
    --game $Game --work $Work --mod "$mod\bin\LocalMods\CampaignShards" --shards 2 --seconds $Seconds --lan
exit $LASTEXITCODE
