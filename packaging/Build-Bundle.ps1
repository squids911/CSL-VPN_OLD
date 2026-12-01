[CmdletBinding()]
param([string]$Version = '1.0.0')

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
$resourceData = Get-ChildItem -Path $extract -Directory -Recurse |
    Where-Object { $_.Name -ieq 'DATAFILE' } | Select-Object -First 1
if (-not $resourceData) {
    throw 'The SoftEther setup resources do not contain a DATAFILE directory.'
}

# The official vpnsetup.exe stores the actual program files as PE resources.
# 7-Zip exposes those files under .rsrc\0\DATAFILE; do not package the PE
# resource tree itself.
Copy-Item -Path (Join-Path $resourceData.FullName '*') -Destination $softEtherStage -Recurse -Force

$rawHamcore = Join-Path $softEtherStage 'RAW_HAMCORE.SE2'
if (Test-Path $rawHamcore) {
    Move-Item -Path $rawHamcore -Destination (Join-Path $softEtherStage 'hamcore.se2') -Force
}

foreach ($required in 'vpnclient_x64.exe', 'hamcore.se2', 'vpncmd_x64.exe') {
    if (-not (Test-Path (Join-Path $softEtherStage $required))) {
        throw "The extracted SoftEther DATAFILE payload is missing $required."
    }
}

Copy-Item (Join-Path $PSScriptRoot 'Install-CslVpn.ps1') $stage
Copy-Item (Join-Path $PSScriptRoot 'Uninstall-CslVpn.ps1') $stage
Copy-Item (Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt') $stage
Copy-Item (Join-Path $PSScriptRoot 'THIRD-PARTY-LICENSE-SoftEther-Apache-2.0.txt') $stage

foreach ($helperName in 'Install-CslVpn.ps1', 'Uninstall-CslVpn.ps1') {
    $helperPath = Join-Path $PSScriptRoot $helperName
    $tokens = $null
    $parseErrors = $null
    [System.Management.Automation.Language.Parser]::ParseFile($helperPath, [ref]$tokens, [ref]$parseErrors) | Out-Null
    if ($parseErrors.Count -gt 0) {
        $details = ($parseErrors | ForEach-Object { $_.Message }) -join '; '
        throw "PowerShell syntax validation failed for $($helperName): $details"
    }
}

@"
CSL VPN $Version

Single x64 installer containing the CSL VPN Service, Tray, and SoftEther VPN Client 4.44 Build 9807 RTM.
Run as Administrator. At first Windows logon, enter the network password in the CSL VPN tray menu to register this device automatically.
The service runs before logon and keeps the tunnel active after enrollment.
Device identity is preserved by default when uninstalling.
"@ | Set-Content -Path (Join-Path $stage 'README.txt') -Encoding utf8

$isccCommand = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
$iscc = if ($isccCommand) { $isccCommand.Source } else { Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6\ISCC.exe' }
if (-not (Test-Path $iscc)) { throw 'Inno Setup 6 compiler was not found.' }

$packageVersion = $Version -replace '^[vV]', ''
$numericVersion = $packageVersion -replace '-.*$', ''
if ($numericVersion -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw "Invalid release version: $Version" }
if (($numericVersion.Split('.')).Count -eq 3) { $numericVersion += '.0' }

& $iscc "/DAppVersion=$packageVersion" "/DFileVersion=$numericVersion" "/DStageDir=$stage" "/DOutputDir=$out" (Join-Path $PSScriptRoot 'CSL-VPN.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed: $LASTEXITCODE" }

$setupExe = Join-Path $out "CSL-VPN-Setup-$packageVersion.exe"
if (-not (Test-Path $setupExe)) { throw "Installer output missing: $setupExe" }
$setupHash = (Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLowerInvariant()
$softEtherHash = $downloadHash
@"
$setupHash  $(Split-Path $setupExe -Leaf)
$softEtherHash  $softEtherFile
SoftEther signer: $($signature.SignerCertificate.Subject)
"@ | Set-Content -Path (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Installer ready: $setupExe"
) { throw "Invalid release version: $Version" }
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
, ''
if ($numericVersion -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw "Invalid release version: $Version" }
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
) { throw "Invalid release version: $Version" }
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
