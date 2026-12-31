<#
.SYNOPSIS
  Uninstalls redundant .NET SDKs (6.0.428, 10.0.103, 10.0.107) + their MSI components (Toolsets, Templates,
  Targeting Packs, AppHost Packs) and JDK 25 cleanly via Windows Installer (requires Administrator).
  By default keeps .NET 10.0.16 Runtimes & SDK 10.0.116 so PhoneBoxAgent.exe keeps working until you switch
  to the self-contained GitHub Release zip. Pass -AllSdks to remove SDK 10.0.116 (Toolset/Packs/Templates) too.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File "D:\apps\phonebox\tools\uninstall-build-sdks.ps1"
  powershell -ExecutionPolicy Bypass -File "D:\apps\phonebox\tools\uninstall-build-sdks.ps1" -AllSdks
#>
param(
    [switch]$AllSdks
)

$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "Please run PowerShell as Administrator and re-run this script." -ForegroundColor Yellow
    exit 1
}

$beforeC = (Get-PSDrive C).Free

$roots = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
)
$all = Get-ItemProperty $roots -ErrorAction SilentlyContinue

# 1) Individual MSI components for old SDKs (works even if ProgramData\Package Cache bundle .exe was purged).
$msiPattern = 'Microsoft (\.NET|ASP\.NET Core|Windows Desktop).*(Toolset|Templates|Targeting Pack|AppHost Pack).*(6\.0\.428|6\.0\.36|10\.0\.103|10\.0\.107|10\.0\.3|10\.0\.7)'
$msiAllPattern = 'Microsoft (\.NET|ASP\.NET Core|Windows Desktop).*(Toolset|Templates|Targeting Pack|AppHost Pack).*(10\.0\.116|10\.0\.16|2\.1\.0)'

$msiEntries = $all | Where-Object {
    $_.UninstallString -match 'MsiExec\.exe' -and (
        $_.DisplayName -match $msiPattern -or
        ($AllSdks -and $_.DisplayName -match $msiAllPattern) -or
        $_.DisplayName -match 'Java\(TM\) SE Development Kit 25'
    )
}

foreach ($e in $msiEntries) {
    if ($e.UninstallString -match '(\{[0-9A-Fa-f\-]+\})') {
        $guid = $Matches[1]
        Write-Host "==> Removing MSI: $($e.DisplayName)..." -ForegroundColor Cyan
        $p = Start-Process -FilePath 'msiexec.exe' -ArgumentList "/x $guid /qn /norestart" -Wait -PassThru
        if ($p.ExitCode -notin 0, 1605, 3010) {
            Write-Warning "    msiexec exited with code $($p.ExitCode) for $($e.DisplayName)"
        }
    }
}

# 2) Bundle entries: run cached bundle uninstaller if present; if Package Cache .exe is missing, clean stale registry key.
$bundleEntries = $all | Where-Object {
    $_.DisplayName -match 'Microsoft \.NET SDK (6\.0\.428|10\.0\.103|10\.0\.107)' -or
    ($AllSdks -and $_.DisplayName -match 'Microsoft \.NET SDK 10\.0\.116')
}

foreach ($e in $bundleEntries) {
    $cmd = $e.UninstallString
    if ($cmd -match '^"([^"]+)"\s*(.*)$') {
        $exe = $Matches[1]
        $arg = $Matches[2]
        if (Test-Path -LiteralPath $exe) {
            Write-Host "==> Uninstalling bundle: $($e.DisplayName)..." -ForegroundColor Cyan
            Start-Process -FilePath $exe -ArgumentList "$arg /quiet /norestart" -Wait
        } else {
            Write-Host "==> Removing orphaned bundle entry (cache .exe already missing): $($e.DisplayName)" -ForegroundColor DarkYellow
            Remove-Item -LiteralPath $e.PSPath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

# 3) Clean leftover empty SDK folders if any remain after MSI removal.
$sdkDirs = @('6.0.428', '10.0.103', '10.0.107')
if ($AllSdks) { $sdkDirs += '10.0.116' }
foreach ($v in $sdkDirs) {
    $p = Join-Path 'C:\Program Files\dotnet\sdk' $v
    if (Test-Path -LiteralPath $p) {
        Write-Host "==> Cleaning leftover SDK folder: $p" -ForegroundColor DarkYellow
        Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$afterC = (Get-PSDrive C).Free
Write-Host ("Done! Freed {0:N2} GB on C: (Free now: {1:N2} GB)" -f (($afterC - $beforeC) / 1GB), ($afterC / 1GB)) -ForegroundColor Green
