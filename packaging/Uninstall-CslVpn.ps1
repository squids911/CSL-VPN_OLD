#requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Purge)

$ErrorActionPreference = 'Stop'
$installRoot = $PSScriptRoot
$dataDir = Join-Path $env:ProgramData 'CSL VPN'

function Remove-ServiceRegistration([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        Stop-Service -Name $Name -Force -ErrorAction SilentlyContinue
    }
    & sc.exe delete $Name | Out-Null
    $deadline = (Get-Date).AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 500
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    } while ($service -and (Get-Date) -lt $deadline)
}

Remove-ServiceRegistration 'CSL VPN Agent'
Remove-ServiceRegistration 'CSL VPN Client'
$runKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
Remove-ItemProperty -Path $runKey -Name 'CSL VPN Tray' -ErrorAction SilentlyContinue

$markerPath = Join-Path $dataDir 'softether-managed-by-cslvpn.txt'
$markerRoot = if (Test-Path $markerPath) { (Get-Content -Raw $markerPath).Trim() } else { '' }
if ($markerRoot -and [string]::Equals($markerRoot, $installRoot, [StringComparison]::OrdinalIgnoreCase)) {
    $softEtherExeFile = Get-ChildItem -Path (Join-Path $installRoot 'softether') -Filter 'vpnclient_x64.exe' -File -Recurse | Select-Object -First 1
    $softEtherExe = if ($softEtherExeFile) { $softEtherExeFile.FullName } else { '' }
    $softEtherService = Get-Service -Name 'SEVPNCLIENT' -ErrorAction SilentlyContinue
    if ($softEtherService -and $softEtherService.Status -ne 'Stopped') {
        Stop-Service -Name 'SEVPNCLIENT' -Force -ErrorAction SilentlyContinue
    }
    if ($softEtherExe -and (Test-Path $softEtherExe)) {
        Start-Process -FilePath $softEtherExe -ArgumentList '/uninstall' -WorkingDirectory (Split-Path $softEtherExe) -Wait -WindowStyle Hidden
    }
    Remove-ServiceRegistration 'SEVPNCLIENT'
    Remove-Item -Force $markerPath -ErrorAction SilentlyContinue
}

if ($Purge) {
    Remove-Item -Recurse -Force $dataDir -ErrorAction SilentlyContinue
    Write-Host 'CSL VPN removed; ProgramData identity and state were purged.'
} else {
    Write-Host "CSL VPN removed. Device identity and state were preserved in '$dataDir'."
}
