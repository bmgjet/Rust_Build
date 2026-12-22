# Packs finished builds into release files and writes update\<os>.json, which Help > Check for Updates reads from the main branch.
#   build.bat all
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1
# Output: build\release\ (release files + notes.md). Then create the GitHub release v<version> with those files and push update\.
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
$Out = Join-Path $Root 'build\release'
$Repo = 'https://github.com/bmgjet/Rust_Build'
$Version = [regex]::Match([IO.File]::ReadAllText("$Root\project.godot"), 'config/version="([^"]+)"').Groups[1].Value
if (-not $Version) { throw 'no config/version in project.godot' }
New-Item -ItemType Directory -Force $Out, "$Root\update" | Out-Null
$utf8 = New-Object Text.UTF8Encoding($false)

# what's new: the first version's list in CHANGELOG.md
$log = [IO.File]::ReadAllText("$Root\CHANGELOG.md", $utf8)
$section = [regex]::Match($log, '(?ms)^## (.+?)\r?\n(.*?)(?=^## |\z)')
if (($section.Groups[1].Value.Trim() -replace ' ', '-') -ne $Version) { throw "the first version in CHANGELOG.md is not $Version" }
$notes = @([regex]::Matches($section.Groups[2].Value, '(?m)^- (.+?)\r?$') | ForEach-Object {
    [Net.WebUtility]::HtmlDecode((($_.Groups[1].Value -replace '<[^>]+>', '') -replace '\[([^\]]+)\]\([^)]*\)', '$1')) })

$targets = @(
    @('win64', 'Windows', 'windows\RustBuildEditor.exe', "RustBuildEditor-$Version-win64.zip"),
    @('winarm64', 'Windows on ARM', 'windows-arm64\RustBuildEditor.exe', "RustBuildEditor-$Version-winarm64.zip"),
    @('linux', 'Linux x86_64', 'linux\RustBuild.x86_64', 'RustBuild-linux-x86_64.tar.gz'),
    @('linuxarm64', 'Linux ARM64', 'linux-arm64\RustBuild.arm64', 'RustBuild-linux-arm64.tar.gz'),
    @('android', 'Android arm64', 'android\RustBuild-arm64.apk', 'RustBuild-arm64.apk')
)
$table = "| File | For | Size | SHA-256 |`n| --- | --- | --- | --- |`n"
foreach ($t in $targets) {
    $os, $label, $src, $name = $t
    $src = Join-Path "$Root\build" $src
    if (-not (Test-Path $src)) { throw "missing $src (run build.bat all first)" }
    $dst = Join-Path $Out $name
    if (Test-Path $dst) { Remove-Item $dst }
    if ($name -like '*.zip') { Compress-Archive -Path $src, "$Root\THIRD_PARTY_NOTICES.txt" -DestinationPath $dst }
    elseif ($name -like '*.tar.gz') {   # from an mtree list, so the program keeps its executable bit
        $list = "#mtree`n$(Split-Path -Leaf $src) type=file mode=0755 uid=0 gid=0 contents=$((Split-Path -Leaf $src))`nTHIRD_PARTY_NOTICES.txt type=file mode=0644 uid=0 gid=0 contents=THIRD_PARTY_NOTICES.txt`n"
        $dir = Split-Path -Parent $src
        Copy-Item "$Root\THIRD_PARTY_NOTICES.txt" $dir -Force
        [IO.File]::WriteAllText("$dir\pack.mtree", $list, $utf8)
        Push-Location $dir
        try { & "$env:SystemRoot\System32\tar.exe" -czf $dst '@pack.mtree'; if ($LASTEXITCODE) { throw "tar failed for $name" } }
        finally { Pop-Location; Remove-Item "$dir\pack.mtree" }
    }
    else { Copy-Item $src $dst }
    $size = (Get-Item $dst).Length
    $sha = (Get-FileHash $dst -Algorithm SHA256).Hash.ToLowerInvariant()
    $info = [ordered]@{ ok = $true; version = $Version; os = $os; file = $name; url = "$Repo/releases/download/v$Version/$name"
        page = "$Repo/releases/tag/v$Version"; bytes = $size; sha256 = $sha; date = (Get-Date -Format 'yyyy-MM-dd'); notes = $notes }
    [IO.File]::WriteAllText("$Root\update\$os.json", (($info | ConvertTo-Json) -replace "`r`n", "`n") + "`n", $utf8)
    $table += "| $name | $label | $([math]::Round($size / 1MB)) MB | ``$sha`` |`n"
    Write-Host "$name  $([math]::Round($size / 1MB)) MB"
}
$text = $section.Groups[2].Value.Trim() -replace '(?ms)\r?\n\r?\nThe versions below.*', '' -replace '\]\(README\.md\)', "]($Repo)"
[IO.File]::WriteAllText("$Out\notes.md", "$text`n`n$table`nInstall: [Download and install]($Repo/blob/main/docs/getting-started.md#download). All versions: [change log]($Repo/blob/main/CHANGELOG.md).`n", $utf8)
