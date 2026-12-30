param(
    [string]$SourceDir = "D:\apps\phonebox\agent\PhoneBox.VirtualCam\bin\Release\net10.0-windows10.0.19041.0\win-x64",
    [switch]$InstallVbCable,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"

# Ensure Administrator elevation
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argsList = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"", "-SourceDir", "`"$SourceDir`"")
    if ($InstallVbCable) { $argsList += "-InstallVbCable" }
    if ($Uninstall) { $argsList += "-Uninstall" }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList -Wait
    exit $LASTEXITCODE
}

$targetDir = Join-Path $env:ProgramData "PhoneBox\vcam"
$comHost = Join-Path $targetDir "PhoneBox.VirtualCam.comhost.dll"

if ($Uninstall) {
    if (Test-Path $comHost) {
        & regsvr32.exe /u /s $comHost
        Write-Host "Unregistered PhoneBox.VirtualCam COM host."
    }
    exit 0
}

Write-Host "Deploying PhoneBox Windows 11 Native Virtual Camera to $targetDir ..."
New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

$files = @(
    "PhoneBox.VirtualCam.comhost.dll",
    "PhoneBox.VirtualCam.dll",
    "PhoneBox.VirtualCam.deps.json",
    "PhoneBox.VirtualCam.runtimeconfig.json"
)
foreach ($f in $files) {
    $src = Join-Path $SourceDir $f
    if (-not (Test-Path $src)) {
        throw "Missing build output: $src. Run 'dotnet build -c Release' on PhoneBox.VirtualCam first."
    }
    Copy-Item -Force $src (Join-Path $targetDir $f)
}

# Grant Windows Camera FrameServer (NT AUTHORITY\LOCAL SERVICE) + Authenticated Users access.
$acl = Get-Acl $targetDir
$ruleLs = New-Object System.Security.AccessControl.FileSystemAccessRule(
    "NT AUTHORITY\LOCAL SERVICE", "Modify", "ContainerInherit,ObjectInherit", "None", "Allow")
$ruleUsers = New-Object System.Security.AccessControl.FileSystemAccessRule(
    "NT AUTHORITY\Authenticated Users", "Modify", "ContainerInherit,ObjectInherit", "None", "Allow")
$acl.SetAccessRule($ruleLs)
$acl.SetAccessRule($ruleUsers)
Set-Acl -Path $targetDir -AclObject $acl

Write-Host "Registering COM Media Source via regsvr32..."
$regProc = Start-Process -FilePath "regsvr32.exe" -ArgumentList "/s", "`"$comHost`"" -Wait -PassThru
if ($regProc.ExitCode -ne 0) {
    throw "regsvr32 failed with exit code $($regProc.ExitCode)"
}
Write-Host "Registered PhoneBox Camera COM server successfully!"

if ($InstallVbCable) {
    $hasCable = Get-PnpDevice -Class AudioEndpoint -Status OK -EA SilentlyContinue |
        Where-Object { $_.FriendlyName -like "*CABLE Input*" }
    if ($hasCable) {
        Write-Host "VB-CABLE is already installed and active."
    } else {
        Write-Host "Downloading official VB-CABLE driver pack..."
        $tmpDir = Join-Path $env:TEMP "phonebox-vbcable"
        New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
        $zipPath = Join-Path $tmpDir "VBCABLE_Driver_Pack.zip"
        $urls = @(
            "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip",
            "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack43.zip"
        )
        $downloaded = $false
        foreach ($u in $urls) {
            try {
                Invoke-WebRequest -Uri $u -OutFile $zipPath -UseBasicParsing -TimeoutSec 30
                if ((Get-Item $zipPath).Length -gt 100000) { $downloaded = $true; break }
            } catch {}
        }
        if (-not $downloaded) {
            Write-Warning "Could not auto-download VB-CABLE; please download manually from https://vb-audio.com/Cable/"
        } else {
            Expand-Archive -Path $zipPath -DestinationPath $tmpDir -Force
            $setup = Get-ChildItem $tmpDir -Filter "VBCABLE_Setup_x64.exe" -Recurse | Select-Object -First 1
            if ($setup) {
                Write-Host "Installing VB-CABLE ($($setup.FullName))..."
                Start-Process -FilePath $setup.FullName -ArgumentList "-i", "-h" -Wait
                Write-Host "VB-CABLE installation invoked! Restarting AudioSrv if needed..."
            }
        }
    }
}
