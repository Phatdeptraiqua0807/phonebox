<#
.SYNOPSIS
  1-click PhoneBox UI repacker & deployer: updates assets/www inside PhoneBox APK,
  zipaligns & signs with a persistent local keystore, and installs on your Android phone via adb.

.EXAMPLE
  .\scripts\update-phone-ui.ps1
  .\scripts\update-phone-ui.ps1 -NoInstall
  .\scripts\update-phone-ui.ps1 -FreshInstall
  .\scripts\update-phone-ui.ps1 -RebuildAgent
#>
param(
    [switch]$NoInstall,
    [switch]$FreshInstall,
    [switch]$RebuildAgent,
    [string]$Serial
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Root = Split-Path -Parent $PSScriptRoot
$ToolDir = Join-Path $Root 'tools\apk-repack'
$DistDir = Join-Path $Root 'dist'
$WwwDir = Join-Path $Root 'android\app\src\main\assets\www'
$BaseApk = Join-Path $ToolDir 'PhoneBox-0.13.5-base.apk'
$SignerJar = Join-Path $ToolDir 'uber-apk-signer.jar'
$Keystore = Join-Path $ToolDir 'phonebox-fluent.keystore'
$KeyAlias = 'phonebox-fluent'
$KeyPass = 'phonebox-local-fluent-key'
$Package = 'net.oxog.phonebox.deskpanel'
$OutApk = Join-Path $DistDir 'PhoneBox-fluent.apk'

New-Item -ItemType Directory -Force $ToolDir, $DistDir | Out-Null

function Find-Adb {
    $cmd = Get-Command adb.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    $winget = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path $winget) {
        $found = Get-ChildItem $winget -Directory -Filter 'Google.PlatformTools*' -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName 'platform-tools\adb.exe' } |
            Where-Object { Test-Path $_ } | Select-Object -First 1
        if ($found) { return $found }
    }
    $sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe'
    if (Test-Path $sdk) { return $sdk }
    return $null
}

if (-not (Test-Path $BaseApk)) {
    Write-Host '==> Downloading base PhoneBox-0.13.5.apk...' -ForegroundColor Cyan
    Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/ersinkoc/phonebox/releases/download/v0.13.5/PhoneBox-0.13.5.apk' -OutFile $BaseApk -Headers @{ 'User-Agent' = 'phonebox-repack' }
}
if (-not (Test-Path $SignerJar)) {
    Write-Host '==> Downloading uber-apk-signer...' -ForegroundColor Cyan
    $rel = Invoke-RestMethod -UseBasicParsing -Uri 'https://api.github.com/repos/patrickfav/uber-apk-signer/releases/latest' -Headers @{ 'User-Agent' = 'phonebox-repack' }
    $asset = $rel.assets | Where-Object { $_.name -like 'uber-apk-signer-*.jar' } | Select-Object -First 1
    Invoke-WebRequest -UseBasicParsing -Uri $asset.browser_download_url -OutFile $SignerJar -Headers @{ 'User-Agent' = 'phonebox-repack' }
}

function Find-Keytool {
    $cmd = Get-Command keytool.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    if ($env:JAVA_HOME) {
        $jh = Join-Path $env:JAVA_HOME 'bin\keytool.exe'
        if (Test-Path $jh) { return $jh }
    }
    $props = (& cmd /c "java -XshowSettings:properties -version 2>&1") -join "`n"
    if ($props -match 'java\.home\s*=\s*(.+)') {
        $kt = Join-Path ($Matches[1].Trim()) 'bin\keytool.exe'
        if (Test-Path $kt) { return $kt }
    }
    $found = Get-ChildItem 'C:\Program Files\Java' -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName 'bin\keytool.exe' } |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    return $found
}

function Invoke-Native([string]$File, [string[]]$Arguments, [switch]$Quiet) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $File @Arguments 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $old }
    if (-not $Quiet -and $out) { $out | ForEach-Object { Write-Host $_ } }
    return [pscustomobject]@{ Code = $code; Output = @($out) }
}

if (-not (Test-Path $Keystore)) {
    Write-Host '==> Creating persistent local signing keystore...' -ForegroundColor Cyan
    $keytool = Find-Keytool
    if (-not $keytool) { throw 'keytool.exe not found. Ensure a JDK is installed.' }
    $ktRes = Invoke-Native $keytool @(
        '-genkeypair',
        '-keystore', $Keystore, '-storetype', 'PKCS12',
        '-storepass', $KeyPass, '-keypass', $KeyPass,
        '-alias', $KeyAlias,
        '-keyalg', 'RSA', '-keysize', '2048', '-validity', '10000',
        '-dname', 'CN=PhoneBox Local, OU=FluentUI, O=Local, L=Local, ST=Local, C=VN'
    ) -Quiet
    if ($ktRes.Code -ne 0) { throw "keytool failed (exit $($ktRes.Code)):`n$($ktRes.Output -join "`n")" }
}

$WorkDir = Join-Path $ToolDir 'work'
Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$UnsignedApk = Join-Path $WorkDir 'PhoneBox-fluent-unsigned.apk'

Write-Host '==> Repacking assets/www into APK...' -ForegroundColor Cyan
$py = if (Get-Command py -ErrorAction SilentlyContinue) { 'py' } else { 'python' }
$rp = Invoke-Native $py @((Join-Path $PSScriptRoot 'repack-apk.py'), '--base', $BaseApk, '--www', $WwwDir, '--out', $UnsignedApk)
if ($rp.Code -ne 0) { throw "repack-apk.py failed with exit code $($rp.Code)" }

Write-Host '==> Zipaligning and signing APK (v1/v2/v3)...' -ForegroundColor Cyan
$sg = Invoke-Native 'java' @(
    '-jar', $SignerJar,
    '--apks', $UnsignedApk,
    '--out', $WorkDir,
    '--ks', $Keystore,
    '--ksAlias', $KeyAlias,
    '--ksPass', $KeyPass,
    '--ksKeyPass', $KeyPass
)
if ($sg.Code -ne 0) { throw "uber-apk-signer failed with exit code $($sg.Code)" }

$SignedApk = Get-ChildItem $WorkDir -Filter '*-aligned-signed.apk' | Select-Object -First 1
if (-not $SignedApk) { throw 'Signed APK output not found.' }

Copy-Item -LiteralPath $SignedApk.FullName -Destination $OutApk -Force
Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host '==> Verifying APK signature...' -ForegroundColor Cyan
$vr = Invoke-Native 'java' @('-jar', $SignerJar, '--onlyVerify', '--apks', $OutApk)
if ($vr.Code -ne 0) { throw "APK signature verification failed (exit $($vr.Code))" }

Write-Host "    OK  Built signed APK: $OutApk ($([Math]::Round((Get-Item $OutApk).Length / 1MB, 2)) MB)" -ForegroundColor Green

if ($RebuildAgent) {
    Write-Host '==> Rebuilding Windows Release PhoneBoxAgent.exe...' -ForegroundColor Cyan
    & dotnet build (Join-Path $Root 'agent\PhoneBox.Agent\PhoneBox.Agent.csproj') -c Release -f net10.0-windows10.0.19041.0 --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
}

if ($NoInstall) {
    Write-Host '==> Done (-NoInstall specified).' -ForegroundColor Green
    exit 0
}

$adb = Find-Adb
if (-not $adb) {
    Write-Warning 'adb not found; skipping phone install. APK is ready at dist\PhoneBox-fluent.apk.'
    exit 0
}

Write-Host '==> Installing APK on connected Android phone...' -ForegroundColor Cyan
& $adb start-server | Out-Null
$adbArgs = @()
if ($Serial) { $adbArgs += @('-s', $Serial) }

$devLines = & $adb devices
$ready = @($devLines | Where-Object { $_ -match "^(\S+)`tdevice\s*$" } | ForEach-Object { ($_.Split("`t"))[0] })
if ($Serial -and ($ready -notcontains $Serial)) {
    throw "Device $Serial is not ready in 'adb devices'."
}
if (-not $Serial -and $ready.Count -eq 0) {
    Write-Warning "No authorized Android device connected over adb. Connect your phone and run this script again, or install $OutApk manually."
    exit 0
}
if (-not $Serial -and $ready.Count -gt 1) {
    throw "Multiple devices connected ($($ready -join ', ')). Pass -Serial <id>."
}

if ($FreshInstall) {
    Write-Host "    Removing previous $Package (signature switch)..." -ForegroundColor Yellow
    [void](Invoke-Native $adb ($adbArgs + @('uninstall', $Package)) -Quiet)
}

$inst = Invoke-Native $adb ($adbArgs + @('install', '-r', $OutApk))
$installOut = $inst.Output -join "`n"
if ($inst.Code -ne 0 -or $installOut -notmatch 'Success') {
    if ($installOut -match 'INSTALL_FAILED_UPDATE_INCOMPATIBLE') {
        Write-Host '    Signature differs from official release APK. Run once with -FreshInstall to switch to your local key.' -ForegroundColor Yellow
    }
    throw "adb install failed:`n$installOut"
}

Write-Host '    OK  Installed PhoneBox-fluent.apk on phone!' -ForegroundColor Green
[void](Invoke-Native $adb ($adbArgs + @('shell', 'am', 'start', '-n', "$Package/.MainActivity")) -Quiet)
Write-Host '    OK  Launched PhoneBox on phone!' -ForegroundColor Green
