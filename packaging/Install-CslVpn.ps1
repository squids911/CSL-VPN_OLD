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
        throw "Executable is corrupt or not a Windows PE file: $Path"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 64 -or $peOffset + 6 -gt $bytes.Length -or
        [System.Text.Encoding]::ASCII.GetString($bytes, $peOffset, 4) -ne "PE`0`0") {
        throw "Executable has an invalid PE header: $Path"
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($machine -ne 0x8664) {
        throw ("Executable is not AMD64 (PE machine 0x{0:X4}): {1}" -f $machine, $Path)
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

# Reuse an existing SoftEther installation without modifying its service,
# startup type, binaries, or configuration. Install the bundled copy only
# when no SEVPNCLIENT service exists.
$existingSoftEther = Get-CimInstance Win32_Service -Filter "Name='SEVPNCLIENT'" -ErrorAction SilentlyContinue
if ($existingSoftEther) {
    if ($existingSoftEther.StartMode -eq 'Disabled') { throw 'SEVPNCLIENT is disabled. Enable it in Windows Services after confirming it is safe to use, then rerun setup.' }
    if (-not $existingSoftEther.PathName) { throw 'SEVPNCLIENT exists but its executable path cannot be read; refusing to replace it.' }
    $match = [regex]::Match([string]$existingSoftEther.PathName, '^\s*"(?<exe>[^"]+\.exe)"|^\s*(?<exe>.+?\.exe)(?:\s|$)', 'IgnoreCase')
    if (-not $match.Success) { throw 'Could not safely resolve the existing SEVPNCLIENT executable path.' }
    $softEtherExe = [Environment]::ExpandEnvironmentVariables($match.Groups['exe'].Value)
    if (-not (Test-Path -LiteralPath $softEtherExe)) { throw "Existing SEVPNCLIENT executable is missing: $softEtherExe" }
    Assert-X64PeExecutable $softEtherExe
    $softEtherDir = Split-Path -Parent $softEtherExe
    if (-not (Test-Path -LiteralPath (Join-Path $softEtherDir 'hamcore.se2'))) { throw "Existing SoftEther installation is incomplete: $softEtherDir" }
    $existingVpnCmd = Join-Path $softEtherDir 'vpncmd_x64.exe'
    if (-not (Test-Path -LiteralPath $existingVpnCmd)) { $existingVpnCmd = Join-Path $softEtherDir 'vpncmd.exe' }
    if (-not (Test-Path -LiteralPath $existingVpnCmd)) { throw "Existing SoftEther vpncmd is missing: $softEtherDir" }
    Assert-X64PeExecutable $existingVpnCmd
} else {
    $softEtherDir = $vpnClientFile.Directory.FullName
    $softEtherInstall = Start-Process -FilePath $vpnClientExe -ArgumentList '/install' -WorkingDirectory $softEtherDir -Wait -PassThru -WindowStyle Hidden
    $existingSoftEther = Get-CimInstance Win32_Service -Filter "Name='SEVPNCLIENT'" -ErrorAction SilentlyContinue
    if (-not $existingSoftEther) { throw "SoftEther installation failed (exit $($softEtherInstall.ExitCode)); SEVPNCLIENT was not registered." }
}
# The virtual network adapter is created by the Neo6 kernel driver shipped with
# the SoftEther VPN Client and installed by `vpnclient /install`. Report what the
# installation actually provides, because a missing driver otherwise only shows
# up later as "the adapter never appears".
$nicDriver = Get-ChildItem -Path $softEtherDir -Filter 'neodrvr*.sys' -File -ErrorAction SilentlyContinue |
    Select-Object -First 1
if ($nicDriver) {
    Write-Host "SoftEther client: $softEtherDir (adapter driver $($nicDriver.Name))"
} else {
    Write-Warning "SoftEther client: $softEtherDir has no neodrvr*.sys; the virtual adapter may fail to appear."
}

$softEtherService = Get-Service -Name 'SEVPNCLIENT' -ErrorAction Stop
if ($softEtherService.Status -ne 'Running') { Start-Service -Name 'SEVPNCLIENT' }
$deadline = (Get-Date).AddSeconds(30)
do { Start-Sleep -Seconds 1; $softEtherService = Get-Service -Name 'SEVPNCLIENT' -ErrorAction Stop } while ($softEtherService.Status -ne 'Running' -and (Get-Date) -lt $deadline)
if ($softEtherService.Status -ne 'Running') { throw 'SoftEther VPN Client service did not reach Running state.' }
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
$config.Tunnel.SoftEtherDir = $softEtherDir
# Tunnel state precedence:
#   1. C:\ProgramData\CSL VPN\tunnel-enabled.txt (administrator preference, survives upgrades)
#   2. enabled (fresh install, or upgrade from <=1.0.2 which shipped "false"
#      and never actually turned the tunnel on)
# The preference file is the supported way to keep the tunnel disabled across
# reinstalls; editing only appsettings.json is overwritten by the next upgrade.
$tunnelPreference = Join-Path $dataDir 'tunnel-enabled.txt'
$tunnelEnabled = $true
if (Test-Path $tunnelPreference) {
    $stored = (Get-Content -Raw $tunnelPreference).Trim()
    if ($stored -eq 'false') { $tunnelEnabled = $false }
}
$config.Tunnel.Enabled = $tunnelEnabled
Set-Content -Path $tunnelPreference -Value ($(if ($tunnelEnabled) { 'true' } else { 'false' })) -Encoding ascii
$config | ConvertTo-Json -Depth 10 | Set-Content -Path $configPath -Encoding UTF8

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
Write-Host "Tunnel.Enabled: $($config.Tunnel.Enabled) (preference: $tunnelPreference)"
