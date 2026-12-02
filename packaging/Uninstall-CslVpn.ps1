#requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Purge)

$ErrorActionPreference = 'Stop'
$installRoot = $PSScriptRoot
$dataDir = Join-Path $env:ProgramData 'CSL VPN'
$runKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'

# Prevent the interactive tray from being relaunched while its files are replaced.
Remove-ItemProperty -Path $runKey -Name 'CSL VPN Tray' -ErrorAction SilentlyContinue
$trayProcesses = @(Get-CimInstance Win32_Process -Filter "Name='CSL.Vpn.WindowsTray.exe'" -ErrorAction SilentlyContinue)
foreach ($trayProcess in $trayProcesses) {
    $trayPath = [string]$trayProcess.ExecutablePath
    if ($trayPath -and $trayPath.StartsWith($installRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Stop-Process -Id $trayProcess.ProcessId -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $trayProcess.ProcessId -Timeout 10 -ErrorAction SilentlyContinue
    }
}
$remainingTray = @(Get-CimInstance Win32_Process -Filter "Name='CSL.Vpn.WindowsTray.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($installRoot, [StringComparison]::OrdinalIgnoreCase) })
if ($remainingTray.Count -gt 0) {
    throw 'CSL VPN Tray is still running and is locking installation files. Close it or reboot, then retry.'
}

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

# SoftEther may be shared with other VPN clients. Never stop, uninstall, or
# delete SEVPNCLIENT, its binaries, or its configuration during CSL uninstall.

if ($Purge) {
    Remove-Item -Recurse -Force $dataDir -ErrorAction SilentlyContinue
    Write-Host 'CSL VPN removed; ProgramData identity and state were purged.'
} else {
    Write-Host "CSL VPN removed. Device identity and state were preserved in '$dataDir'."
}
