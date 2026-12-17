# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
# Публичная копия для FakeFish (J116, J117): снимок HEAD одним коммитом с noreply-почтой, без путей машины владельца
# (диски E:, T:, …) и без IP-адресов в .md (журнал, карта, docs, CLAUDE.md). Код чистится в самом репозитории.
# Запуск:  pwsh -File .claude\publish-public.ps1 [-Push]   (без -Push — только собрать и проверить)
param(
    [string]$Out = (Join-Path $(if ($env:CAMPAIGNSHARDS_WORK) { $env:CAMPAIGNSHARDS_WORK } else { [IO.Path]::GetTempPath() }) 'publish\CampaignShards'),
    [string]$Remote = 'https://github.com/GS-Osterion/CampaignShards.git',
    [switch]$Push
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
# git clone, не git archive + tar: tar Windows портит кириллические имена файлов (J117).
git clone -q --depth 1 "file:///$($repo -replace '\\','/')" $Out
Remove-Item -Recurse -Force (Join-Path $Out '.git')

$ip = '\b(?:(?:192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.\d{1,3}|(?:10|26)\.\d{1,3}\.\d{1,3}\.\d{1,3})\b'
Get-ChildItem $Out -Recurse -File -Filter *.md | ForEach-Object {
    $c = [IO.File]::ReadAllText($_.FullName)
    $n = $c `
        -replace '\\\\' + $ip + '\\[^\s`''"»)\],;]*', '<share>' `
        -replace '[A-Za-z]:\\SteamLibrary\\steamapps\\common\\Barotrauma', '<game>' `
        -replace '[A-Za-z]:\\claude_scratch\\barotrauma', '<work>' `
        -replace '(?<![\w<])[A-Za-z]:\\[^\s`''"»)\],;]*', '<path>' `
        -replace $ip, '<ip>'
    if ($n -ne $c) { [IO.File]::WriteAllText($_.FullName, $n, [Text.UTF8Encoding]::new($false)) }
}

# Проверка: в копии не осталось дисков и IP (тестовые данные кода — C:\x, C:\bus — допустимы).
$left = Get-ChildItem $Out -Recurse -File | Select-String -Pattern '(?<![\w<])[D-Zd-z]:\\', $ip |
    Where-Object { $_.Path -notmatch '\\Tests\\' }
if ($left) { $left | ForEach-Object { "$($_.Path):$($_.LineNumber): $($_.Line.Trim())" }; throw 'остались пути или IP' }

git -C $Out init -q -b main
git -C $Out config user.name 'GS-Osterion'
git -C $Out config user.email '26847664+GS-Osterion@users.noreply.github.com'
git -C $Out add -A
git -C $Out commit -q -m "CampaignShards: multi-session campaigns for Barotrauma (snapshot)`n`nCode written by AI: Claude (Anthropic), designed and directed by Lenin40k.`nFree for FakeFish to use in any way, including in the commercial game.`n`nCo-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
"files: " + (git -C $Out ls-files | Measure-Object).Count
if ($Push) {
    git -C $Out remote add origin $Remote
    git -C $Out push --force -u origin main   # публичная копия — всегда один коммит (J117)
}
