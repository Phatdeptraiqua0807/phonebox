param(
    [string]$Serial = "192.168.1.115:32975",
    [switch]$Restore
)

$ErrorActionPreference = "Continue"
$adb = (Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Google.PlatformTools*\platform-tools\adb.exe" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
if (-not $adb) { $adb = "adb" }

# Safe, reversible list of non-essential background/bloat packages for a dedicated PhoneBox desk panel.
# NEVER disables: WebView (com.google.android.webview), PhoneBox, APatch, SystemUI, Settings, Play Services, Launcher.
$packages = @(
    # Heavy 3rd-party social / media / news apps (data preserved; re-enabled cleanly with -Restore)
    "com.facebook.katana",
    "com.facebook.services",
    "com.facebook.system",
    "com.facebook.appmanager",
    "com.ss.android.ugc.trill",
    "com.zing.zalo",
    "com.zing.mp3",
    "com.epi",
    "com.microsoft.skydrive",
    "com.netflix.partner.activation",
    # Heavy Google background apps (WebView is com.google.android.webview, not Chrome)
    "com.google.android.googlequicksearchbox",
    "com.google.android.projection.gearhead",
    "com.google.android.apps.turbo",
    "com.google.android.apps.maps",
    "com.google.android.youtube",
    "com.google.android.gm",
    "com.google.android.apps.tachyon",
    "com.android.chrome",
    # Samsung background trackers, push, cloud, game & beacon daemons
    "com.samsung.android.beaconmanager",
    "com.samsung.android.game.gos",
    "com.samsung.android.game.gamehome",
    "com.samsung.android.game.gametools",
    "com.samsung.android.rubin.app",
    "com.samsung.android.dqagent",
    "com.samsung.android.forest",
    "com.samsung.storyservice",
    "com.samsung.cmh",
    "com.samsung.android.fmm",
    "com.samsung.android.scloud",
    "com.samsung.android.mobileservice",
    "com.sec.spp.push",
    "com.sec.android.app.samsungapps",
    "com.samsung.android.smartswitchassistant",
    "com.samsung.android.mapsagent",
    "com.samsung.android.app.settings.bixby",
    "com.aura.oobe.samsung.gl",
    "com.samsung.android.calendar",
    "com.samsung.android.messaging"
)

function Adb-Shell([string]$cmd) {
    & $adb -s $Serial shell $cmd 2>&1
}

if ($Restore) {
    Write-Output "==> Restoring apps & radios on $Serial..."
    $restored = 0
    foreach ($pkg in $packages) {
        $res = Adb-Shell "pm enable $pkg"
        if ($res -match "new state: enabled") { $restored++ }
    }
    Adb-Shell "svc bluetooth enable" | Out-Null
    Adb-Shell "svc data enable" | Out-Null
    Adb-Shell "settings put secure location_mode 3" | Out-Null
    Adb-Shell "settings put global wifi_scan_always_enabled 1" | Out-Null
    Adb-Shell "settings put global ble_scan_always_enabled 1" | Out-Null
    Adb-Shell "settings put global window_animation_scale 1.0" | Out-Null
    Adb-Shell "settings put global transition_animation_scale 1.0" | Out-Null
    Write-Output "OK: Restored $restored packages and default radio settings."
    exit 0
}

$memBefore = (Adb-Shell "grep -E 'MemAvailable' /proc/meminfo") -join ""
$procBefore = ((Adb-Shell "dumpsys activity processes") | Select-String 'Proc #[0-9]+:' | Measure-Object).Count

Write-Output "==> Whitelisting PhoneBox from Doze / battery throttling..."
Adb-Shell "dumpsys deviceidle whitelist +net.oxog.phonebox.deskpanel" | Out-Null

Write-Output "==> Disabling & stopping non-essential background apps..."
$disabled = 0
$skipped = 0
foreach ($pkg in $packages) {
    $res = (Adb-Shell "pm disable-user --user 0 $pkg") -join " "
    if ($res -match "disabled-user") {
        $disabled++
        Adb-Shell "am force-stop $pkg" | Out-Null
    } else {
        $skipped++
    }
}

Write-Output "==> Turning off unused radios & background scans (keeping Wi-Fi + Wireless ADB active)..."
Adb-Shell "svc bluetooth disable" | Out-Null
Adb-Shell "svc data disable" | Out-Null
Adb-Shell "settings put global mobile_data 0" | Out-Null
Adb-Shell "settings put secure location_mode 0" | Out-Null
Adb-Shell "settings put global wifi_scan_always_enabled 0" | Out-Null
Adb-Shell "settings put global ble_scan_always_enabled 0" | Out-Null
Adb-Shell "settings put global low_power 1" | Out-Null
Adb-Shell "settings put global window_animation_scale 0.0" | Out-Null
Adb-Shell "settings put global transition_animation_scale 0.0" | Out-Null
# Trim cached background processes without touching PhoneBox, then bring PhoneBox cleanly to front
Adb-Shell "am kill-all" | Out-Null
Adb-Shell "am start -n net.oxog.phonebox.deskpanel/.MainActivity" | Out-Null

Start-Sleep -Seconds 2
$memAfter = (Adb-Shell "grep -E 'MemAvailable' /proc/meminfo") -join ""
$procAfter = ((Adb-Shell "dumpsys activity processes") | Select-String 'Proc #[0-9]+:' | Measure-Object).Count
$radios = (Adb-Shell 'echo "bt=$(settings get global bluetooth_on) loc=$(settings get secure location_mode) wifi_scan=$(settings get global wifi_scan_always_enabled) ble_scan=$(settings get global ble_scan_always_enabled) mobile=$(settings get global mobile_data) low_power=$(settings get global low_power)"') -join ""

Write-Output "Disabled packages: $disabled (skipped/missing: $skipped)"
Write-Output "Processes: $procBefore -> $procAfter"
Write-Output "RAM Before: $memBefore"
Write-Output "RAM After:  $memAfter"
Write-Output "Radios:     $radios"
