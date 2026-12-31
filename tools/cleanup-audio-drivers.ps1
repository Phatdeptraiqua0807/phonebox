# Cleanup unused virtual audio drivers (AudioRelay leftovers + Steam Streaming + unused VB-Cable 16ch)
# Keeps Realtek Audio, Display Audio, and VB-Audio Virtual Cable (CABLE Input / CABLE Output) for PhoneBox Mic.
#Requires -RunAsAdministrator

$ErrorActionPreference = "Continue"

Write-Host "=== 1. Removing unused virtual audio drivers (AudioRelay & Steam Streaming) ===" -ForegroundColor Cyan
$patterns = @(
    "audiorelay.virtual-mic.inf",
    "audiorelay.virtual-speaker.inf",
    "steamstreamingmicrophone.inf",
    "steamstreamingspeakers.inf"
)

$enumText = (pnputil /enum-drivers) -join "`n"
$blocks = $enumText -split "(?m)^\s*$"
foreach ($b in $blocks) {
    foreach ($p in $patterns) {
        if ($b -match [regex]::Escape($p)) {
            if ($b -match "Published Name\s*:\s*(oem\d+\.inf)") {
                $oem = $Matches[1]
                Write-Host "Uninstalling $p ($oem)..." -ForegroundColor Yellow
                pnputil /delete-driver $oem /uninstall /force
            }
        }
    }
}

Write-Host "`n=== 2. Disabling unused VB-Cable 16ch endpoint (keeping CABLE Input & CABLE Output) ===" -ForegroundColor Cyan
$c16 = Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
    Where-Object { $_.FriendlyName -like "CABLE In 16ch*" }
foreach ($dev in $c16) {
    Write-Host "Disabling: $($dev.FriendlyName)" -ForegroundColor Yellow
    Disable-PnpDevice -InstanceId $dev.InstanceId -Confirm:$false
}

Write-Host "`n=== 3. Remaining Active Audio Endpoints ===" -ForegroundColor Green
Get-PnpDevice -Class AudioEndpoint -Status OK |
    Select-Object FriendlyName |
    Sort-Object FriendlyName |
    Format-Table -AutoSize

Write-Host "Done! Press any key to close..." -ForegroundColor Green
$null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
