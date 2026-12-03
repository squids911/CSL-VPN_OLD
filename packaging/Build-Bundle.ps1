[CmdletBinding()]
param([string]$Version)

if (-not $Version) {
    # Single source of truth for the product version.
    $props = [xml](Get-Content (Join-Path (Split-Path $PSScriptRoot -Parent) 'Directory.Build.props') -Raw)
    $Version = $props.Project.PropertyGroup.Version
}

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

# Generate one consistent CSL VPN icon for the two CSL executables and setup.
Add-Type -AssemblyName System.Drawing
$iconPath = Join-Path $stage 'csl-vpn.ico'
$bitmap = [System.Drawing.Bitmap]::new(256, 256)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([System.Drawing.Color]::Transparent)
$path = [System.Drawing.Drawing2D.GraphicsPath]::new()
$path.AddArc(8, 8, 64, 64, 180, 90); $path.AddArc(184, 8, 64, 64, 270, 90); $path.AddArc(184, 184, 64, 64, 0, 90); $path.AddArc(8, 184, 64, 64, 90, 90); $path.CloseFigure()
$graphics.FillPath([System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 20, 48, 86)), $path)
$networkPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 91, 190, 255), 17)
$networkPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round; $networkPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$graphics.DrawLine($networkPen, 80, 85, 128, 174); $graphics.DrawLine($networkPen, 128, 174, 178, 78)
$nodeBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 245, 250, 255))
foreach ($point in @(@(80,85), @(178,78), @(128,174))) { $graphics.FillEllipse($nodeBrush, $point[0]-23, $point[1]-23, 46, 46) }
$graphics.FillEllipse([System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 65, 210, 145)), 174, 174, 34, 34)
$hIcon = $bitmap.GetHicon()
$icon = [System.Drawing.Icon]::FromHandle($hIcon)
$iconStream = [System.IO.File]::Create($iconPath); $icon.Save($iconStream); $iconStream.Dispose()
$icon.Dispose(); $bitmap.Dispose(); $graphics.Dispose(); $path.Dispose(); $networkPen.Dispose(); $nodeBrush.Dispose()

$agentArgs = @('publish', (Join-Path $repo 'src/CSL.Vpn.WindowsService/CSL.Vpn.WindowsService.csproj'),
    '--configuration', 'Release', '--runtime', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', "-p:ApplicationIcon=$iconPath", '--output', (Join-Path $stage 'agent'))
& dotnet @agentArgs
if ($LASTEXITCODE -ne 0) { throw 'Windows Service publish failed.' }
Set-Content -Path (Join-Path $stage 'agent/version.txt') -Value $Version -Encoding ascii

$trayArgs = @('publish', (Join-Path $repo 'src/CSL.Vpn.WindowsTray/CSL.Vpn.WindowsTray.csproj'),
    '--configuration', 'Release', '--runtime', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', "-p:ApplicationIcon=$iconPath", '--output', (Join-Path $stage 'tray'))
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

# SoftEther's setup DATAFILE entries are not plain files. Each resource is
# stored as a 4-byte little-endian uncompressed length followed by a zlib
# stream. Copying these entries verbatim produces files that Windows cannot
# execute (for example, vpnclient_x64.exe starts with length+78 9C, not MZ).
function Expand-SoftEtherDataFile([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -ge 2 -and $bytes[0] -eq 0x4D -and $bytes[1] -eq 0x5A) {
        return
    }
    if ($bytes.Length -lt 7) {
        throw "SoftEther resource is too short to be a wrapped file: $Path"
    }

    $expectedLength = [BitConverter]::ToUInt32($bytes, 0)
    $cmf = [int]$bytes[4]
    $flg = [int]$bytes[5]
    if (($cmf -band 0x0F) -ne 8 -or ((($cmf -shl 8) + $flg) % 31) -ne 0) {
        throw "SoftEther resource is neither a plain MZ executable nor a length-prefixed zlib stream: $Path"
    }
    if ($expectedLength -le 0 -or $expectedLength -gt 536870912) {
        throw "SoftEther resource declares an invalid expanded size ($expectedLength): $Path"
    }

    $inputStream = [System.IO.MemoryStream]::new($bytes, 4, $bytes.Length - 4, $false)
    $zlibStream = [System.IO.Compression.ZLibStream]::new(
        $inputStream, [System.IO.Compression.CompressionMode]::Decompress)
    $outputStream = [System.IO.MemoryStream]::new()
    try {
        $zlibStream.CopyTo($outputStream)
        $expanded = $outputStream.ToArray()
    }
    finally {
        $outputStream.Dispose()
        $zlibStream.Dispose()
        $inputStream.Dispose()
    }

    # SoftEther's own UncompressBuf() treats the 32-bit prefix as the
    # destination buffer capacity, then writes only the actual decompressed
    # length returned by zlib. It is not guaranteed to equal that capacity.
    if ($expanded.Length -le 0 -or $expanded.Length -gt $expectedLength) {
        throw "SoftEther resource expanded outside its declared capacity for $Path. Capacity $expectedLength bytes, got $($expanded.Length)."
    }
    [System.IO.File]::WriteAllBytes($Path, $expanded)
    Write-Host ("Expanded SoftEther resource: {0} ({1:N0} bytes; declared capacity {2:N0})" -f (Split-Path $Path -Leaf), $expanded.Length, $expectedLength)
}

function Assert-X64PeExecutable([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 64 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "Executable has no valid MZ header: $Path"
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

# Verify our own single-file apphosts are x64 PE executables too.
Assert-X64PeExecutable (Join-Path $stage 'agent\CSL.Vpn.WindowsService.exe')
Assert-X64PeExecutable (Join-Path $stage 'tray\CSL.Vpn.WindowsTray.exe')

# Only the two executables consumed by the Windows client are compressed
# DATAFILE payloads that must be expanded here. Other setup resources (notably
# INSTALL_SRC.DAT and RAW_HAMCORE.SE2) use different formats and must be kept
# byte-for-byte intact.
foreach ($executableName in 'vpnclient_x64.exe', 'vpncmd_x64.exe') {
    $executablePath = Join-Path $softEtherStage $executableName
    if (-not (Test-Path $executablePath)) {
        throw "The SoftEther DATAFILE payload is missing $executableName."
    }
    Expand-SoftEtherDataFile $executablePath
}

$rawHamcore = Join-Path $softEtherStage 'RAW_HAMCORE.SE2'
if (Test-Path $rawHamcore) {
    Move-Item -Path $rawHamcore -Destination (Join-Path $softEtherStage 'hamcore.se2') -Force
}

foreach ($required in 'vpnclient_x64.exe', 'hamcore.se2', 'vpncmd_x64.exe') {
    if (-not (Test-Path (Join-Path $softEtherStage $required))) {
        throw "The extracted SoftEther DATAFILE payload is missing $required."
    }
}

# The virtual network adapter is created by the Neo6 kernel driver. The driver
# lives in the SoftEther client directory but is installed by
# `vpnclient_x64.exe /install`, not copied by us: it is a driver package
# (.sys + .inf + .cat), not a plain executable. Record what shipped so a missing
# driver can be traced later instead of surfacing as a silent "no adapter".
$nicDriver = Get-ChildItem -Path $softEtherStage -Filter 'neodrvr*.sys' -File -ErrorAction SilentlyContinue |
    Select-Object -First 1
if ($nicDriver) {
    Write-Host ("SoftEther virtual adapter driver: {0} ({1:N0} bytes)" -f $nicDriver.Name, $nicDriver.Length)
} else {
    Write-Warning 'No neodrvr*.sys in the SoftEther payload; the virtual adapter will be created by the client installer only.'
}

# Fail the build here rather than shipping a broken executable inside a valid
# looking installer. Both programs must be real 64-bit Windows PE binaries.
Assert-X64PeExecutable (Join-Path $softEtherStage 'vpnclient_x64.exe')
Assert-X64PeExecutable (Join-Path $softEtherStage 'vpncmd_x64.exe')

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
The service runs before logon. If the administrator enables the tunnel, the service maintains it after enrollment.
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

# There is exactly one deliverable: the setup executable. It must carry the
# SoftEther payload inside, otherwise a clean machine cannot install the client.
if ((Get-Item $setupExe).Length -lt 50MB) {
    throw "Installer is unexpectedly small ($((Get-Item $setupExe).Length) bytes); the SoftEther payload is missing."
}

# Optional Authenticode signing. Both values come from the environment so no
# certificate material is ever stored in the repository. Clients only install
# silently when the signer matches Updater:PinnedSignerSubject.
if ($env:CSLVPN_SIGN_CERT_PATH) {
    $signtool = (Get-ChildItem (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin') -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1).FullName
    if (-not $signtool) { throw 'signtool.exe was not found in the Windows SDK.' }
    $signArguments = @('sign', '/fd', 'SHA256', '/td', 'SHA256')
    if ($env:CSLVPN_SIGN_TIMESTAMP_URL) {
        $signArguments += @('/tr', $env:CSLVPN_SIGN_TIMESTAMP_URL)
    } else {
        $signArguments += '/t'
        $signArguments += 'http://timestamp.digicert.com'
    }
    if ($env:CSLVPN_SIGN_CERT_PASSWORD) {
        $signArguments += @('/f', $env:CSLVPN_SIGN_CERT_PATH, '/p', $env:CSLVPN_SIGN_CERT_PASSWORD)
    } else {
        $signArguments += @('/f', $env:CSLVPN_SIGN_CERT_PATH)
    }
    foreach ($binary in @($setupExe,
            (Join-Path $stage 'agent\CSL.Vpn.WindowsService.exe'),
            (Join-Path $stage 'tray\CSL.Vpn.WindowsTray.exe'))) {
        & $signtool @signArguments $binary
        if ($LASTEXITCODE -ne 0) { throw "signtool failed for $binary (exit $LASTEXITCODE)." }
    }

    $signed = Get-AuthenticodeSignature -FilePath $setupExe
    if ($signed.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "The installer signature is not valid after signing: $($signed.Status)"
    }
    Write-Host "Installer signed by: $($signed.SignerCertificate.Subject)"
}

$setupHash = (Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLowerInvariant()
$softEtherHash = $downloadHash

@"
$setupHash  $(Split-Path $setupExe -Leaf)
$softEtherHash  $softEtherFile
SoftEther signer: $($signature.SignerCertificate.Subject)
"@ | Set-Content -Path (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Installer ready: $setupExe"
