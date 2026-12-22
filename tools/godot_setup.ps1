# Downloads Godot 4.8-stable .NET (mono) and its export templates from the official Godot releases on GitHub.
# Called by tools\build.ps1; can also be run by hand:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\godot_setup.ps1 -Godot     -Dest <folder>      (e.g. .tools\godot)
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\godot_setup.ps1 -Templates -Dest <folder>      (export templates folder)
#   -Cache <folder>   where the downloads are kept while installing (default: .tools\downloads next to this tools\ folder)
# Every download is checked against the release's SHA512-SUMS.txt. Interrupted downloads resume on the next run.
# Templates: only files that are not in -Dest yet are written (an existing install is never overwritten).
# Exit 0 = installed, 1 = failed (message printed).
param([switch]$Godot, [switch]$Templates, [string]$Dest = "", [string]$Cache = "")
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Tag = '4.8-stable'
$Base = "https://github.com/godotengine/godot-builds/releases/download/$Tag"
if (-not $Cache) { $Cache = Join-Path (Split-Path -Parent $PSScriptRoot) '.tools\downloads' }
if (-not $Dest -or ($Godot -eq $Templates)) { Write-Host '[godot] usage: godot_setup.ps1 -Godot|-Templates -Dest <folder>'; exit 1 }

try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }
Add-Type -AssemblyName System.Net.Http
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Fail([string]$msg) { Write-Host "[godot] ERROR: $msg"; exit 1 }
function Mb([long]$b) { return ('{0:N1} MB' -f ($b / 1MB)) }

function Get-Http {
    $h = New-Object System.Net.Http.HttpClientHandler
    $h.AllowAutoRedirect = $true
    $c = New-Object System.Net.Http.HttpClient($h)
    $c.Timeout = [TimeSpan]::FromMinutes(30)
    $c.DefaultRequestHeaders.UserAgent.ParseAdd('RustBuild-build-setup')
    return $c
}

function Get-Text([string]$url) {
    $c = Get-Http
    try { return $c.GetStringAsync($url).GetAwaiter().GetResult() } finally { $c.Dispose() }
}

# download with a progress line and resume of an earlier partial download (<file>.part)
function Get-File([string]$url, [string]$file) {
    $part = "$file.part"
    $have = 0L
    if (Test-Path -LiteralPath $part) { $have = (Get-Item -LiteralPath $part).Length }
    $c = Get-Http
    try {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $url)
        if ($have -gt 0) { $req.Headers.Range = New-Object System.Net.Http.Headers.RangeHeaderValue($have, $null) }
        $resp = $c.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        if ($have -gt 0 -and [int]$resp.StatusCode -eq 416) { $resp.Dispose(); Remove-Item -LiteralPath $part; return Get-File $url $file }
        if (-not $resp.IsSuccessStatusCode) { throw "HTTP $([int]$resp.StatusCode) $($resp.ReasonPhrase) for $url" }
        $append = $have -gt 0 -and [int]$resp.StatusCode -eq 206
        if (-not $append) { $have = 0L }
        $len = $resp.Content.Headers.ContentLength
        $total = if ($len) { $have + [long]$len } else { 0L }
        if ($append) { Write-Host "[godot]   resuming at $(Mb $have)" }
        $in = $resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $mode = if ($append) { [IO.FileMode]::Append } else { [IO.FileMode]::Create }
        $out = New-Object IO.FileStream($part, $mode, [IO.FileAccess]::Write)
        try {
            $buf = New-Object byte[] (1MB)
            $done = $have; $sw = [Diagnostics.Stopwatch]::StartNew(); $last = -1000; $start = $have
            while (($n = $in.Read($buf, 0, $buf.Length)) -gt 0) {
                $out.Write($buf, 0, $n); $done += $n
                if ($sw.ElapsedMilliseconds - $last -ge 1000) {
                    $last = $sw.ElapsedMilliseconds
                    $speed = ($done - $start) / [Math]::Max(0.001, $sw.Elapsed.TotalSeconds)
                    $pct = if ($total -gt 0) { '{0,5:N1} %' -f (100.0 * $done / $total) } else { '' }
                    $of = if ($total -gt 0) { " of $(Mb $total)" } else { '' }
                    [Console]::Write("`r[godot]   $pct  $(Mb $done)$of  $('{0:N1}' -f ($speed / 1MB)) MB/s      ")
                }
            }
        } finally { $out.Dispose(); $in.Dispose(); $resp.Dispose() }
        [Console]::WriteLine("`r[godot]   downloaded $(Mb $done)                                   ")
        if ($total -gt 0 -and $done -ne $total) { throw "download incomplete ($done of $total bytes) - run the build again to resume" }
    } finally { $c.Dispose() }
    Move-Item -LiteralPath $part -Destination $file -Force
}

function Get-Verified([string]$name, [hashtable]$sums) {
    New-Item -ItemType Directory -Force -Path $Cache | Out-Null
    Set-Content -LiteralPath (Join-Path $Cache '.gdignore') -Value '' -ErrorAction SilentlyContinue
    $file = Join-Path $Cache $name
    $want = $sums[$name]
    if (-not $want) { Fail "$name is not listed in the release's SHA512-SUMS.txt" }
    if (Test-Path -LiteralPath $file) {
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA512).Hash -eq $want) { Write-Host "[godot] $name already downloaded"; return $file }
        Remove-Item -LiteralPath $file
    }
    Write-Host "[godot] downloading $Base/$name"
    Get-File "$Base/$name" $file
    Write-Host "[godot]   checking SHA-512..."
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA512).Hash -ne $want) {
        Remove-Item -LiteralPath $file
        Fail "$name does not match the SHA-512 in SHA512-SUMS.txt (deleted) - run the build again"
    }
    return $file
}

function Test-Free([string]$path, [long]$need, [string]$what) {
    try {
        $root = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path))
        $free = (New-Object IO.DriveInfo($root)).AvailableFreeSpace
        if ($free -lt $need) { Fail "not enough disk space on $root for $what ($(Mb $free) free, about $(Mb $need) needed)" }
    } catch { }
}

try {
    Write-Host "[godot] reading the file list of Godot $Tag (github.com/godotengine/godot-builds)..."
    $sums = @{}
    foreach ($line in ((Get-Text "$Base/SHA512-SUMS.txt") -split "`n")) {
        $p = $line.Trim() -split '\s+', 2
        if ($p.Count -eq 2) { $sums[$p[1].TrimStart('*')] = $p[0].ToUpperInvariant() }
    }
} catch {
    Fail "could not reach github.com ($($_.Exception.GetBaseException().Message)). Check the internet connection (or proxy) and run the build again, or install Godot $Tag .NET by hand and set GODOT (see README.md)."
}

try {
    if ($Godot) {
        $arm = ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') -or ($env:PROCESSOR_ARCHITEW6432 -eq 'ARM64')
        $name = if ($arm) { "Godot_v$($Tag)_mono_windows_arm64.zip" } else { "Godot_v$($Tag)_mono_win64.zip" }
        Test-Free $Cache (400MB) 'the Godot download'
        $zip = Get-Verified $name $sums
        Write-Host "[godot] extracting to $Dest ..."
        New-Item -ItemType Directory -Force -Path $Dest | Out-Null
        # inside the Godot project folder: keep Godot from importing its own install as project files
        Set-Content -LiteralPath (Join-Path $Dest '.gdignore') -Value '' -ErrorAction SilentlyContinue
        $tmp =Join-Path $Dest ('_extract_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $tmp)
        foreach ($d in (Get-ChildItem -LiteralPath $tmp)) {
            $target = Join-Path $Dest $d.Name
            if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
            Move-Item -LiteralPath $d.FullName -Destination $target
        }
        Remove-Item -LiteralPath $tmp -Recurse -Force
        $exe = Get-ChildItem -LiteralPath $Dest -Recurse -Filter "Godot_v$($Tag)_mono_*.exe" | Where-Object { $_.Name -notlike '*_console.exe' } | Select-Object -First 1
        if (-not $exe) { Fail "the Godot zip did not contain Godot_v$($Tag)_mono_*.exe" }
        Remove-Item -LiteralPath $zip
        Write-Host "[godot] Godot installed: $($exe.FullName)"
    }
    if ($Templates) {
        $name = "Godot_v$($Tag)_mono_export_templates.tpz"
        Test-Free $Cache (1300MB) 'the export templates download (1.2 GB)'
        Test-Free $Dest (1500MB) 'the export templates'
        $tpz = Get-Verified $name $sums
        Write-Host "[godot] installing export templates into $Dest (files already there are kept)..."
        New-Item -ItemType Directory -Force -Path $Dest | Out-Null
        $za = [IO.Compression.ZipFile]::OpenRead($tpz)
        try {
            $entries = @($za.Entries | Where-Object { $_.FullName -like 'templates/*' -and $_.Name })
            $i = 0; $added = 0
            foreach ($e in $entries) {
                $i++
                $rel = $e.FullName.Substring('templates/'.Length) -replace '/', '\'
                $target = Join-Path $Dest $rel
                [Console]::Write("`r[godot]   $i / $($entries.Count)  $($e.Name)                              ")
                if (Test-Path -LiteralPath $target) { continue }
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
                [IO.Compression.ZipFileExtensions]::ExtractToFile($e, $target + '.part', $true)
                Move-Item -LiteralPath ($target + '.part') -Destination $target
                $added++
            }
            [Console]::WriteLine("`r[godot]   $added of $($entries.Count) template files added                              ")
        } finally { $za.Dispose() }
        if (-not (Test-Path -LiteralPath (Join-Path $Dest 'version.txt'))) { Fail "the template package had no templates/version.txt" }
        Remove-Item -LiteralPath $tpz
        Write-Host "[godot] export templates installed: $Dest"
    }
} catch {
    $m = $_.Exception.GetBaseException().Message
    Fail "$m`n[godot] If this is a network problem, check the internet connection and run the build again (downloads resume)."
}
exit 0
