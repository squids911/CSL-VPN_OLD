[CmdletBinding()]
param([string]$Version = '0.1.0-dev')

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$out = Join-Path $PSScriptRoot 'out'
$stage = Join-Path $out 'stage'
$download = Join-Path $out 'download'
$softEtherFile = 'softether-vpnclient-v4.44-9807-rtm-2025.04.16-windows-x86_x64-intel.exe'
$softEtherUrl = 'https://github.com/SoftEtherVPN/SoftEtherVPN_Stable/releases/download/v4.44-9807-rtm/' + $softEtherFile
$softEtherMirrorUrl = 'https://jp.softether-download.com/files/softether/v4.44-9807-rtm-2025.04.16-tree/Windows/SoftEther_VPN_Client/' + $softEtherFile
$expectedSoftEtherSha256 = 'ab006331f1f646bc319585088239d55bc54ecde5c269009268e9598307da7a44'

Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage, $download | Out-Null
New-Item -ItemType Directory -Force (Join-Path $stage 'agent'), (Join-Path $stage 'tray'), (Join-Path $stage 'softether') | Out-Null

$agentArgs = @('publish', (Join-Path $repo 'src/CSL.Vpn.WindowsService/CSL.Vpn.WindowsService.csproj'),
    '--configuration', 'Release', '--runtime', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', '--output', (Join-Path $stage 'agent'))
& dotnet @agentArgs
if ($LASTEXITCODE -ne 0) { throw 'Windows Service publish failed.' }

$trayArgs = @('publish', (Join-Path $repo 'src/CSL.Vpn.WindowsTray/CSL.Vpn.WindowsTray.csproj'),
    '--configuration', 'Release', '--runtime', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', '--output', (Join-Path $stage 'tray'))
& dotnet @trayArgs
if ($LASTEXITCODE -ne 0) { throw 'Windows Tray publish failed.' }

$softEtherSetup = Join-Path $download $softEtherFile
try {
    Invoke-WebRequest -Uri $softEtherUrl -OutFile $softEtherSetup -TimeoutSec 180
} catch {
    Remove-Item $softEtherSetup -Force -ErrorAction SilentlyContinue
    Write-Warning "GitHub release download failed; trying the official SoftEther mirror. $($_.Exception.Message)"
    Invoke-WebRequest -Uri $softEtherMirrorUrl -OutFile $softEtherSetup -TimeoutSec 180
}
if ((Get-Item $softEtherSetup).Length -ne 56249368) { throw 'SoftEther package size does not match the pinned 4.44 Build 9807 release.' }
$downloadHash = (Get-FileHash $softEtherSetup -Algorithm SHA256).Hash.ToLowerInvariant()
if ($downloadHash -ne $expectedSoftEtherSha256) { throw "SoftEther SHA-256 mismatch: $downloadHash" }
$signature = Get-AuthenticodeSignature -FilePath $softEtherSetup
if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
    throw "SoftEther signature is invalid: $($signature.Status) $($signature.StatusMessage)"
}
Write-Host "Verified SoftEther signer: $($signature.SignerCertificate.Subject)"

$sevenZipCommand = Get-Command '7z.exe' -ErrorAction SilentlyContinue
$sevenZip = if ($sevenZipCommand) { $sevenZipCommand.Source } else { Join-Path $env:ProgramFiles '7-Zip\7z.exe' }
if (-not (Test-Path $sevenZip)) { throw '7-Zip was not found.' }
$extract = Join-Path $download 'softether-extracted'
New-Item -ItemType Directory -Force $extract | Out-Null
& $sevenZip x -y "-o$extract" $softEtherSetup | Out-Host
if ($LASTEXITCODE -ne 0) { throw "SoftEther extraction failed: $LASTEXITCODE" }

$softEtherStage = Join-Path $stage 'softether'
Copy-Item -Path (Join-Path $extract '*') -Destination $softEtherStage -Recurse -Force

$vpnClient = Get-ChildItem -Path $softEtherStage -Filter 'vpnclient_x64.exe' -File -Recurse | Select-Object -First 1
if (-not $vpnClient) { throw 'vpnclient_x64.exe is missing from the SoftEther payload.' }
$softEtherRoot = $vpnClient.Directory.FullName

# SoftEther's setup container may place hamcore and vpncmd in a sibling folder.
# Copy the runtime files beside vpnclient_x64.exe so the service and vpncmd can
# resolve hamcore.se2 regardless of the archive's original directory layout.
$hamcore = Get-ChildItem -Path $softEtherStage -Filter 'hamcore.se2' -File -Recurse | Select-Object -First 1
if (-not $hamcore) {
    $listing = (Get-ChildItem -Path $softEtherStage -File -Recurse | Select-Object -First 30 -ExpandProperty FullName) -join [Environment]::NewLine
    throw "hamcore.se2 is missing from the SoftEther payload. Extracted files:$([Environment]::NewLine)$listing"
}
if ($hamcore.Directory.FullName -ne $softEtherRoot) {
    Copy-Item -Path $hamcore.FullName -Destination (Join-Path $softEtherRoot 'hamcore.se2') -Force
}

$vpnCmd = Get-ChildItem -Path $softEtherStage -Filter 'vpncmd_x64.exe' -File -Recurse | Select-Object -First 1
if (-not $vpnCmd) {
    $vpnCmd = Get-ChildItem -Path $softEtherStage -Filter 'vpncmd.exe' -File -Recurse | Select-Object -First 1
}
if (-not $vpnCmd) { throw 'vpncmd.exe is missing from the SoftEther payload.' }
if ($vpnCmd.Directory.FullName -ne $softEtherRoot) {
    Copy-Item -Path $vpnCmd.FullName -Destination (Join-Path $softEtherRoot $vpnCmd.Name) -Force
}

Copy-Item (Join-Path $PSScriptRoot 'Install-CslVpn.ps1') $stage
Copy-Item (Join-Path $PSScriptRoot 'Uninstall-CslVpn.ps1') $stage
Copy-Item (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') $stage
Copy-Item (Join-Path $PSScriptRoot 'THIRD-PARTY-LICENSE-SoftEther-Apache-2.0.txt') $stage
@"
CSL VPN $Version

Single x64 installer containing the CSL VPN Service, Tray, and SoftEther VPN Client 4.44 Build 9807 RTM.
Run as Administrator. Enter the one-time enrollment code when prompted.
If skipped, the service waits for %ProgramData%\CSL VPN\enrollment-code.txt.
Device identity is preserved by default when uninstalling.
"@ | Set-Content -Path (Join-Path $stage 'README.txt') -Encoding utf8

$isccCommand = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
$iscc = if ($isccCommand) { $isccCommand.Source } else { Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6\ISCC.exe' }
if (-not (Test-Path $iscc)) { throw 'Inno Setup 6 compiler was not found.' }

$numericVersion = ($Version -replace '^[vV]', '') -replace '-.*$', ''
if ($numericVersion -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { $numericVersion = '0.1.0.0' }
if (($numericVersion.Split('.')).Count -eq 3) { $numericVersion += '.0' }

& $iscc "/DAppVersion=$Version" "/DFileVersion=$numericVersion" "/DStageDir=$stage" "/DOutputDir=$out" (Join-Path $PSScriptRoot 'CSL-VPN.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed: $LASTEXITCODE" }

$setupExe = Join-Path $out "CSL-VPN-Setup-$Version.exe"
if (-not (Test-Path $setupExe)) { throw "Installer output missing: $setupExe" }
$setupHash = (Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLowerInvariant()
$softEtherHash = $downloadHash
@"
$setupHash  $(Split-Path $setupExe -Leaf)
$softEtherHash  $softEtherFile
SoftEther signer: $($signature.SignerCertificate.Subject)
"@ | Set-Content -Path (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Installer ready: $setupExe"
