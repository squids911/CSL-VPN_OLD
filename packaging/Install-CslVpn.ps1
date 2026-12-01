#requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$installRoot = $PSScriptRoot
$dataDir = Join-Path $env:ProgramData 'CSL VPN'
$agentExe = Join-Path $installRoot 'agent\CSL.Vpn.WindowsService.exe'
$trayExe = Join-Path $installRoot 'tray\CSL.Vpn.WindowsTray.exe'
$softEtherPayload = Join-Path $installRoot 'softether'
$vpnClientFile = Get-ChildItem -Path $softEtherPayload -Filter 'vpnclient_x64.exe' -File -Recurse | Select-Object -First 1
if (-not $vpnClientFile) { throw 'Bundled SoftEther vpnclient_x64.exe is missing.' }
$vpnClientExe = $vpnClientFile.FullName
$softEtherDir = $vpnClientFile.Directory.FullName
$serviceName = 'CSL VPN Agent'

foreach ($required in @($agentExe, $trayExe, $vpnClientExe, (Join-Path $softEtherDir 'hamcore.se2'))) {
    if (-not (Test-Path $required)) { throw "Installation payload is incomplete: $required" }
}
if (-not (Test-Path (Join-Path $softEtherDir 'vpncmd.exe')) -and
    -not (Test-Path (Join-Path $softEtherDir 'vpncmd_x64.exe'))) {
    throw 'SoftEther vpncmd executable is missing.'
}

function Assert-X64PeExecutable([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 64 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "SoftEther executable is corrupt or not a Windows PE file: $Path"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 64 -or $peOffset + 6 -gt $bytes.Length -or
        [System.Text.Encoding]::ASCII.GetString($bytes, $peOffset, 4) -ne "PE`0`0") {
        throw "SoftEther executable has an invalid PE header: $Path"
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($machine -ne 0x8664) {
        throw ("SoftEther executable is not AMD64 (PE machine 0x{0:X4}): {1}" -f $machine, $Path)
    }
}

# Validate every executable before stopping or replacing an existing installation.
Assert-X64PeExecutable $agentExe
Assert-X64PeExecutable $trayExe
Assert-X64PeExecutable $vpnClientExe
$vpnCmdExe = Join-Path $softEtherDir 'vpncmd_x64.exe'
if (-not (Test-Path $vpnCmdExe)) { $vpnCmdExe = Join-Path $softEtherDir 'vpncmd.exe' }
Assert-X64PeExecutable $vpnCmdExe

function Remove-ServiceRegistration([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force -ErrorAction SilentlyContinue
    }
    & sc.exe delete $Name | Out-Null
    if ($LASTEXITCODE -notin @(0, 1060)) {
        throw "Could not remove legacy service '$Name' (sc.exe exit $LASTEXITCODE)."
    }
    $deadline = (Get-Date).AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 500
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    } while ($service -and (Get-Date) -lt $deadline)
    if ($service) { throw "Service '$Name' is still marked for deletion. Reboot and rerun setup." }
}

Write-Host 'Removing legacy CSL VPN service registrations...'
$legacy = Get-CimInstance Win32_Service | Where-Object {
    $_.Name -in @('CSL VPN Client', 'CSL VPN Agent') -or $_.PathName -match '(?i)CSLVpn\.Service\.exe'
}
foreach ($service in $legacy) { Remove-ServiceRegistration $service.Name }
Remove-ServiceRegistration 'CSL VPN Client'
Remove-ServiceRegistration $serviceName

# Remove the previous standard SoftEther Client installation, if the
# existing SEVPNCLIENT service points to it. Do not delete unrelated folders.
$legacySoftEtherDir = Join-Path $env:ProgramFiles 'SoftEther VPN Client'
$legacySoftEtherExe = Join-Path $legacySoftEtherDir 'vpnclient_x64.exe'
$existingSoftEther = Get-CimInstance Win32_Service -Filter "Name='SEVPNCLIENT'" -ErrorAction SilentlyContinue
if ($existingSoftEther -and $existingSoftEther.PathName -like "*$legacySoftEtherDir*") {
    $legacyService = Get-Service -Name 'SEVPNCLIENT' -ErrorAction SilentlyContinue
    if ($legacyService -and $legacyService.Status -ne 'Stopped') {
        Stop-Service -Name 'SEVPNCLIENT' -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $legacySoftEtherExe) {
        Start-Process -FilePath $legacySoftEtherExe -ArgumentList '/uninstall' -WorkingDirectory $legacySoftEtherDir -Wait -WindowStyle Hidden
    }
    Remove-ServiceRegistration 'SEVPNCLIENT'
    Remove-Item -Recurse -Force $legacySoftEtherDir -ErrorAction SilentlyContinue
} else {
    Remove-ServiceRegistration 'SEVPNCLIENT'
}

$softEtherInstall = Start-Process -FilePath $vpnClientExe -ArgumentList '/install' -WorkingDirectory $softEtherDir -Wait -PassThru -WindowStyle Hidden
$softEtherService = Get-Service -Name 'SEVPNCLIENT' -ErrorAction SilentlyContinue
if (-not $softEtherService) {
    throw "SoftEther service installation failed (vpnclient_x64.exe exit $($softEtherInstall.ExitCode))."
}
Set-Service -Name 'SEVPNCLIENT' -StartupType Automatic
Start-Service -Name 'SEVPNCLIENT'
$deadline = (Get-Date).AddSeconds(30)
do {
    Start-Sleep -Seconds 1
    $softEtherService = Get-Service -Name 'SEVPNCLIENT' -ErrorAction SilentlyContinue
} while ($softEtherService.Status -ne 'Running' -and (Get-Date) -lt $deadline)
if (-not $softEtherService -or $softEtherService.Status -ne 'Running') {
    throw 'SoftEther VPN Client service did not reach Running state.'
}

# Tray runs as the interactive user and reads state.json. The device credential
# file is separately protected to SYSTEM and Administrators by the service.
New-Item -ItemType Directory -Force $dataDir | Out-Null
$directoryAcl = Get-Acl $dataDir
$directoryAcl.SetAccessRuleProtection($true, $false)
foreach ($rule in @($directoryAcl.Access)) { $directoryAcl.RemoveAccessRuleAll($rule) | Out-Null }
$systemSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
$adminSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
$usersSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-545')
$directoryAcl.SetAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
    $systemSid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
$directoryAcl.SetAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
    $adminSid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
$directoryAcl.SetAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
    $usersSid, 'ReadAndExecute', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
Set-Acl -Path $dataDir -AclObject $directoryAcl

$configPath = Join-Path $installRoot 'agent\appsettings.json'
if (-not (Test-Path $configPath)) { throw 'Published appsettings.json is missing from the Service payload.' }
$config = Get-Content -Raw $configPath | ConvertFrom-Json
$config.Tunnel.Enabled = $true
$config.Tunnel.SoftEtherDir = $softEtherDir
$config | ConvertTo-Json -Depth 10 | Set-Content -Path $configPath -Encoding UTF8

$markerPath = Join-Path $dataDir 'softether-managed-by-cslvpn.txt'
Set-Content -Path $markerPath -Value $installRoot -NoNewline -Encoding utf8

New-Service -Name $serviceName -DisplayName 'CSL VPN Agent' -BinaryPathName ('"{0}"' -f $agentExe) -StartupType Automatic -DependsOn 'SEVPNCLIENT' | Out-Null
& sc.exe failure $serviceName reset= 86400 actions= restart/10000/restart/30000/restart/60000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not configure CSL VPN Agent recovery actions.' }

$runKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
New-Item -Path $runKey -Force | Out-Null
Set-ItemProperty -Path $runKey -Name 'CSL VPN Tray' -Value ('"{0}"' -f $trayExe)

Start-Service -Name $serviceName
$deadline = (Get-Date).AddSeconds(30)
$agentService = Get-Service -Name $serviceName
while ($agentService.Status -ne 'Running' -and (Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 1
    $agentService = Get-Service -Name $serviceName
}
if ($agentService.Status -ne 'Running') { throw 'CSL VPN Agent did not reach Running state.' }

Write-Host 'CSL VPN installed successfully.'
Write-Host "Service: $serviceName (LocalSystem, Automatic; depends on SEVPNCLIENT)"
Write-Host "Tray: $trayExe"
Write-Host "Data: $dataDir"
Write-Host 'The tunnel is enabled by the installer. A successful heartbeat and server-side enrollment are still required for VPN connectivity.'
