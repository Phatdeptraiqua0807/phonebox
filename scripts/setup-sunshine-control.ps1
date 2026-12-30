param(
    [switch]$ResetCreds,
    [string]$Username = "",
    [string]$Password = ""
)

# One-time Admin setup:
# 1. Optionally resets Sunshine Web UI credentials via official `sunshine.exe --creds <user> <pass>`.
# 2. Grants Interactive User (IU) Start/Stop permission on SunshineService (so PhoneBox needs 0 UAC prompts).
# 3. Sets SunshineService StartType = Manual (starts only when you tap Screen Cast on PhoneBox).

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = @("-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"")
    if ($ResetCreds) { $argList += "-ResetCreds" }
    if ($Username) { $argList += @("-Username", "`"$Username`"") }
    if ($Password) { $argList += @("-Password", "`"$Password`"") }
    Write-Output "Requesting Administrator permission to configure SunshineService..."
    Start-Process powershell -Verb RunAs -ArgumentList $argList -Wait
    exit 0
}

$svc = "SunshineService"
$sunshineExe = "C:\Program Files\Sunshine\sunshine.exe"

if ($ResetCreds -or ($Username -and $Password)) {
    if (-not $Username) { $Username = Read-Host "Nhap username moi cho Sunshine Web UI (vi du: admin)" }
    if (-not $Password) {
        $sec = Read-Host "Nhap mat khau moi cho Sunshine Web UI" -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
        try { $Password = [Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }
    if ($Username -and $Password -and (Test-Path $sunshineExe)) {
        Write-Output "Resetting Sunshine Web UI credentials for user '$Username'..."
        Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 600
        & $sunshineExe --creds $Username $Password
        Write-Output "OK: Updated Sunshine credentials."
    }
}

$current = (sc.exe sdshow $svc | Where-Object { $_ -match '^D:' } | Select-Object -First 1).Trim()
if (-not $current) {
    Write-Error "Could not read security descriptor for $svc."
    exit 1
}

Write-Output "Current SDDL: $current"
# Grant Interactive User (IU) RP (Start) and WP (Stop) while preserving all existing ACEs
$updated = $current
if ($updated -match '\(A;;([^;]*);;;IU\)') {
    $rights = $Matches[1]
    if ($rights -notmatch 'RP') { $rights += 'RP' }
    if ($rights -notmatch 'WP') { $rights += 'WP' }
    $updated = $updated -replace '\(A;;[^;]*;;;IU\)', "(A;;$rights;;;IU)"
} else {
    $updated = $updated + "(A;;CCLCSWRPWPLOCRRC;;;IU)"
}

Write-Output "Updated SDDL: $updated"
sc.exe sdset $svc $updated
sc.exe config $svc start= demand

if ($ResetCreds -or ($Username -and $Password)) {
    # Leave Sunshine running right after credential reset so you can open https://localhost:47990/pin to pair Moonlight
    Start-Service -Name $svc -ErrorAction SilentlyContinue
    Write-Output ""
    Write-Output "OK! Sunshine credentials updated & SunshineService is running so you can pair Moonlight at https://localhost:47990/pin."
} else {
    Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
    Write-Output ""
    Write-Output "OK! SunshineService is now Manual and controllable by PhoneBox without UAC prompts."
}
Write-Output "You can close this window."
Start-Sleep -Seconds 3
