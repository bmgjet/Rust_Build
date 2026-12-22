# Builds Rust Build on Windows 10 / 11. Called by build.bat (see there and README.md for the targets).
#
# What is missing is downloaded from its official source into .tools\ (git-ignored), checked, and reused next time:
#   Godot 4.8 .NET + export templates   github.com/godotengine/godot-builds (tools\godot_setup.ps1)
#   .NET SDK 10                         Microsoft's dotnet-install script; an installed SDK 10 or newer is used instead
#   JDK 21, Android SDK packages        only for the android target
# Optional environment variables: GODOT (path of a Godot 4.8 .NET exe), JAVA_HOME, ANDROID_HOME, and for your own Android
# key GODOT_ANDROID_KEYSTORE_RELEASE_PATH / _USER / _PASSWORD.
param(
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Targets,
    [switch]$AcceptAndroidLicense
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Root = Split-Path -Parent $PSScriptRoot
$Tools = Join-Path $Root '.tools'
$Cache = Join-Path $Tools 'downloads'
$GodotVersion = '4.8-stable'
$Presets = [ordered]@{
    'windows'       = @{ Preset = 'Windows Desktop';       Out = 'build\windows\RustBuildEditor.exe';       Template = 'windows_release_x86_64.exe' }
    'windows-arm64' = @{ Preset = 'Windows Desktop ARM64'; Out = 'build\windows-arm64\RustBuildEditor.exe'; Template = 'windows_release_arm64.exe' }
    'linux'         = @{ Preset = 'Linux';                 Out = 'build\linux\RustBuild.x86_64';            Template = 'linux_release.x86_64' }
    'linux-arm64'   = @{ Preset = 'Linux ARM64';           Out = 'build\linux-arm64\RustBuild.arm64';       Template = 'linux_release.arm64' }
    'android'       = @{ Preset = 'Android';               Out = 'build\android\RustBuild-arm64.apk';       Template = 'android_release.apk' }
}
# pinned downloads for Android builds
$Jdk = @{
    Url    = 'https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jdk_x64_windows_hotspot_21.0.13.1_2.zip'
    Sha256 = 'bbebea1469996b276683c9299c227b294f85c847039c82633218186a4ad4fbf2'
}
$AndroidPackages = @(
    @{ Dir = 'platform-tools';      Zip = 'platform-tools_r37.0.3-win.zip';   Sha1 = '7fea85bc18d0480bc81d3603952d666f49496e5a' },
    @{ Dir = 'build-tools\35.0.1';  Zip = 'build-tools_r35.0.1_windows.zip';  Sha1 = '1cbfa5564b62504a1111352edda35914cf723a20' },
    @{ Dir = 'platforms\android-35'; Zip = 'platform-35_r02.zip';             Sha1 = '0bb560a90a7a2cbd0dd8348224d518b638fe7949' }
)

function Say([string]$text) { Write-Host "[build] $text" }

# runs a program, shows its output, returns its exit code (does not wait for helper processes it leaves behind)
function Invoke-Tool([string]$exe, [string]$arguments) {
    $p = Start-Process -FilePath $exe -ArgumentList $arguments -NoNewWindow -PassThru -WorkingDirectory $Root
    $null = $p.Handle   # keeps ExitCode readable
    $p.WaitForExit()
    return $p.ExitCode
}

function Get-Download([string]$url, [string]$algorithm, [string]$hash) {
    New-Item -ItemType Directory -Force -Path $Cache | Out-Null
    $file = Join-Path $Cache ([Uri]::UnescapeDataString(($url -split '/')[-1]))
    if (-not (Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file -Algorithm $algorithm).Hash -ne $hash) {
        Say "downloading $url"
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $file
        if ((Get-FileHash -LiteralPath $file -Algorithm $algorithm).Hash -ne $hash) {
            Remove-Item -LiteralPath $file
            throw "$url does not match its expected checksum (deleted). Run the build again."
        }
    }
    return $file
}

# unpacks a zip that holds one folder, as $dest
function Expand-Folder([string]$zip, [string]$dest) {
    $tmp = Join-Path $Tools ('_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $tmp)
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
    Move-Item -LiteralPath (Get-ChildItem -LiteralPath $tmp -Directory | Select-Object -First 1).FullName -Destination $dest
    Remove-Item -LiteralPath $tmp -Recurse -Force
    Remove-Item -LiteralPath $zip
}

function Test-DotNet {
    $dn = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $dn) { return $false }
    foreach ($line in (& $dn.Source --list-sdks)) { if ([int]($line -split '\.')[0] -ge 10) { return $true } }
    return $false
}

function Initialize-DotNet {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $Tools 'nuget' }   # C# packages stay in this folder too
    $local = Join-Path $Tools 'dotnet'
    if (Test-Path -LiteralPath (Join-Path $local 'dotnet.exe')) { $env:DOTNET_ROOT = $local; $env:PATH = "$local;$env:PATH" }
    if (Test-DotNet) { return }
    Say '.NET SDK 10 not found: downloading it from Microsoft (about 300 MB)'
    New-Item -ItemType Directory -Force -Path $Cache | Out-Null
    $script = Join-Path $Cache 'dotnet-install.ps1'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script
    $sig = Get-AuthenticodeSignature -LiteralPath $script
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { throw 'dotnet-install.ps1 is not signed by Microsoft' }
    & $script -Channel 10.0 -InstallDir $local -NoPath
    $env:DOTNET_ROOT = $local
    $env:PATH = "$local;$env:PATH"
    if (-not (Test-DotNet)) { throw 'the .NET SDK could not be installed. Install .NET SDK 10 from https://dotnet.microsoft.com/download and run the build again.' }
}

# sets $script:Godot (exe) and $script:GodotData (its editor settings and export templates)
function Initialize-Godot {
    $exe = $env:GODOT
    if ($exe) {
        if (-not (Test-Path -LiteralPath $exe)) { throw "GODOT points at a missing file: $exe" }
        # the _console.exe wrapper can hang after an export: use the exe next to it
        $exe = $exe -replace '_console\.exe$', '.exe'
        if ((Split-Path -Leaf $exe) -notmatch '4\.8.*mono') { Say "WARNING: $exe does not look like Godot $GodotVersion .NET (mono), which this project needs" }
    } else {
        $dir = Join-Path $Tools 'godot'
        $find = { Get-ChildItem -Path (Join-Path $dir "Godot_v$($GodotVersion)_mono_*\Godot_v$($GodotVersion)_mono_*.exe") -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*_console.exe' } | Select-Object -First 1 }
        $found = & $find
        if (-not $found) {
            & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'godot_setup.ps1') -Godot -Dest $dir | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'Godot could not be downloaded' }
            $found = & $find
        }
        $exe = $found.FullName
        # self-contained: settings and templates stay in this folder instead of %APPDATA%
        $sc = Join-Path $found.DirectoryName '._sc_'
        if (-not (Test-Path -LiteralPath $sc)) { New-Item -ItemType File -Path $sc | Out-Null }
    }
    $script:Godot = $exe
    $here = Split-Path -Parent $exe
    $script:GodotData = if ((Test-Path -LiteralPath (Join-Path $here '._sc_')) -or (Test-Path -LiteralPath (Join-Path $here '_sc_'))) { Join-Path $here 'editor_data' } else { Join-Path $env:APPDATA 'Godot' }
}

function Initialize-Templates([string]$file) {
    $dir = Join-Path $GodotData 'export_templates\4.8.stable.mono'
    if (Test-Path -LiteralPath (Join-Path $dir $file)) { return }
    Say 'Godot export templates missing: downloading them (about 1.2 GB, once)'
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'godot_setup.ps1') -Templates -Dest $dir | Out-Host
    if (-not (Test-Path -LiteralPath (Join-Path $dir $file))) { throw "the export template $file could not be installed" }
}

function Initialize-Android {
    # JDK
    $java = $env:JAVA_HOME
    if (-not $java -or -not (Test-Path -LiteralPath (Join-Path $java 'bin\keytool.exe'))) {
        $java = Join-Path $Tools 'jdk'
        if (-not (Test-Path -LiteralPath (Join-Path $java 'bin\keytool.exe'))) { Expand-Folder (Get-Download $Jdk.Url 'SHA256' $Jdk.Sha256) $java }
    }
    # Android SDK
    $sdk = $env:ANDROID_HOME
    if (-not $sdk -or -not (Test-Path -LiteralPath (Join-Path $sdk 'platform-tools\adb.exe'))) {
        $sdk = Join-Path $Tools 'android-sdk'
        $missing = @($AndroidPackages | Where-Object { -not (Test-Path -LiteralPath (Join-Path $sdk $_.Dir)) })
        if ($missing.Count -gt 0) {
            if (-not $AcceptAndroidLicense) {
                Say 'The Android build needs parts of the Android SDK (about 130 MB) from Google.'
                Say 'Their licence: https://developer.android.com/studio/terms'
                if ((Read-Host '[build] Do you accept the Android SDK licence? (y/n)') -notmatch '^(y|yes)$') { throw 'Android SDK licence not accepted' }
            }
            foreach ($p in $missing) { Expand-Folder (Get-Download "https://dl.google.com/android/repository/$($p.Zip)" 'SHA1' $p.Sha1) (Join-Path $sdk $p.Dir) }
        }
    }
    # Godot reads both paths from its editor settings
    $settings = Join-Path $GodotData 'editor_settings-4.8.tres'
    if (-not (Test-Path -LiteralPath $settings)) { Invoke-Tool $Godot '--headless --editor --quit --path .' | Out-Null }
    if (-not (Test-Path -LiteralPath $settings)) { throw "Godot did not create $settings" }
    $text = [IO.File]::ReadAllText($settings)
    foreach ($kv in @(@('android_sdk_path', $sdk), @('java_sdk_path', $java))) {
        $line = 'export/android/' + $kv[0] + ' = "' + ($kv[1] -replace '\\', '/') + '"'
        $rx = '(?m)^export/android/' + $kv[0] + ' = [^\r\n]*'
        if ($text -match $rx) { $text = [regex]::Replace($text, $rx, $line.Replace('$', '$$')) } else { $text = $text.TrimEnd() + "`n" + $line + "`n" }
    }
    [IO.File]::WriteAllText($settings, $text)
    # signing key: your own, or one made here once. Keep android_key\ : updates of an app must be signed with the same key
    if (-not $env:GODOT_ANDROID_KEYSTORE_RELEASE_PATH) {
        $dir = Join-Path $Root 'android_key'
        $store = Join-Path $dir 'release.keystore'
        $passFile = Join-Path $dir 'password.txt'
        if (-not (Test-Path -LiteralPath $store)) {
            Say 'creating a signing key in android_key\ (git-ignored; keep it to be able to publish updates)'
            New-Item -ItemType Directory -Force -Path $dir | Out-Null
            $pass = [Guid]::NewGuid().ToString('N')
            [IO.File]::WriteAllText($passFile, $pass)
            $code = Invoke-Tool (Join-Path $java 'bin\keytool.exe') "-genkeypair -keystore `"$store`" -alias rustbuild -keyalg RSA -keysize 2048 -validity 10000 -storepass $pass -keypass $pass -dname CN=RustBuild"
            if ($code -ne 0) { throw 'keytool could not create the signing key' }
        }
        $env:GODOT_ANDROID_KEYSTORE_RELEASE_PATH = $store
        $env:GODOT_ANDROID_KEYSTORE_RELEASE_USER = 'rustbuild'
        $env:GODOT_ANDROID_KEYSTORE_RELEASE_PASSWORD = [IO.File]::ReadAllText($passFile).Trim()
    }
}

function Build-Target([string]$name) {
    $t = $Presets[$name]
    Say "=== $name ==="
    Initialize-Templates $t.Template
    if ($name -eq 'android') { Initialize-Android }
    $out = Join-Path $Root $t.Out
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $out) | Out-Null
    New-Item -ItemType File -Force -Path (Join-Path $Root 'build\.gdignore') | Out-Null
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out }
    if (-not (Test-Path -LiteralPath (Join-Path $Root '.godot\imported'))) {
        Say 'first build: importing the project'
        # Godot loads the project's C# while importing, so it has to be compiled first
        $code = Invoke-Tool 'dotnet' 'build RustBuild.csproj -c Debug -v q -clp:ErrorsOnly'
        if ($code -ne 0) { throw 'the C# code did not compile, see the messages above' }
        Invoke-Tool $Godot '--headless --path . --import' | Out-Null
    }
    $code = Invoke-Tool $Godot "--headless --path . --export-release `"$($t.Preset)`" `"$out`""
    if ($code -ne 0 -or -not (Test-Path -LiteralPath $out)) { throw "the $name export failed (exit code $code), see the messages above" }
    if ($name -like 'windows*') { Copy-Item -LiteralPath (Join-Path $Root 'THIRD_PARTY_NOTICES.txt') -Destination (Split-Path -Parent $out) }
    Say ('done: {0} ({1:N0} MB)' -f $t.Out, ((Get-Item -LiteralPath $out).Length / 1MB))
}

try {
    $want = @($Targets | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() })
    if ($want.Count -eq 0) { $want = @('windows') }
    if ($want -contains 'all') { $want = @($Presets.Keys) }
    foreach ($w in $want) { if (-not $Presets.Contains($w) -and $w -notin 'setup', 'editor', 'clean') { throw "unknown target '$w'. Targets: $($Presets.Keys -join ', '), all, setup, editor, clean" } }

    if ($want -contains 'clean') {
        $del = @('.godot', 'build') | ForEach-Object { Join-Path $Root $_ }
        $del += Get-ChildItem -LiteralPath (Join-Path $Root 'libs') -Directory | ForEach-Object { Join-Path $_.FullName 'bin'; Join-Path $_.FullName 'obj' }
        foreach ($d in $del) { if (Test-Path -LiteralPath $d) { Say "deleting $($d.Substring($Root.Length + 1))"; Remove-Item -LiteralPath $d -Recurse -Force } }
        $want = @($want | Where-Object { $_ -ne 'clean' })
        if ($want.Count -eq 0) { exit 0 }
    }

    New-Item -ItemType Directory -Force -Path $Tools | Out-Null
    New-Item -ItemType File -Force -Path (Join-Path $Tools '.gdignore') | Out-Null
    Initialize-DotNet
    Initialize-Godot
    if ($want -contains 'setup') { Initialize-Templates 'windows_release_x86_64.exe'; Say 'the build tools are ready' }
    foreach ($w in $want) { if ($Presets.Contains($w)) { Build-Target $w } }
    if ($want -contains 'editor') { Say 'opening the Godot editor'; Start-Process -FilePath $Godot -ArgumentList '--editor --path .' -WorkingDirectory $Root }
    exit 0
} catch {
    Write-Host "[build] ERROR: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
