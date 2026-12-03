[CmdletBinding(DefaultParameterSetName = 'Auto')]
param(
    # Explicit target version, e.g. 1.0.5. Mutually exclusive with -Bump.
    [Parameter(ParameterSetName = 'Explicit', Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    # Automatic bump of the version found in Directory.Build.props.
    [Parameter(ParameterSetName = 'Auto', Mandatory = $true)]
    [ValidateSet('none', 'patch', 'minor', 'major')]
    [string]$Bump,

    # Git tag to create (e.g. v1.0.5). Prepends "v" when missing.
    [string]$Tag,

    # Print the resolved version without touching any file.
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path $PSScriptRoot -Parent
$propsPath = Join-Path $repo 'Directory.Build.props'
if (-not (Test-Path $propsPath)) { throw "Directory.Build.props not found at $propsPath" }

# Deliberately unanchored: Windows runners check the file out with CRLF, and a
# `$` anchor would then reject every line.
$pattern = '(?m)^(\s*<(?:Version|AssemblyVersion|FileVersion|InformationalVersion)>)(\d+\.\d+\.\d+)(\.0)?(</(?:Version|AssemblyVersion|FileVersion|InformationalVersion)>)'
$matchesInFile = [regex]::Matches([IO.File]::ReadAllText($propsPath), $pattern)
if ($matchesInFile.Count -eq 0) {
    throw "No version properties found in $propsPath. Expected <Version>, <AssemblyVersion>, <FileVersion> and <InformationalVersion> entries."
}
$current = $matchesInFile[0].Groups[2].Value

# Every property must agree before we rewrite them; a partially bumped file is
# worse than a loud failure.
foreach ($m in $matchesInFile) {
    if ($m.Groups[2].Value -ne $current) {
        throw "Inconsistent versions in Directory.Build.props: $current vs $($m.Groups[2].Value). Align them first."
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Explicit') {
    $target = $Version
} else {
    $target = $current
    if ($Bump -ne 'none') {
        $parts = $current.Split('.') | ForEach-Object { [int]$_ }
        switch ($Bump) {
            'major' { $target = "$($parts[0] + 1).0.0" }
            'minor' { $target = "$($parts[0]).$($parts[1] + 1).0" }
            'patch' { $target = "$($parts[0]).$($parts[1]).$($parts[2] + 1)" }
        }
    }
}

if ($target -eq $current) {
    Write-Host "Version already $current; nothing to change."
} elseif ($DryRun) {
    Write-Host "Would set version $current -> $target"
} else {
    $text = [IO.File]::ReadAllText($propsPath)
    Write-Host "Setting version $current -> $target"
    $text = [regex]::Replace($text, $pattern, {
            param($m)
            "$($m.Groups[1].Value)$target$($m.Groups[3].Value)$($m.Groups[4].Value)"
        })
    # Keep a byte-order mark out of the file: MSBuild reads UTF-8 either way, but
    # a BOM shows up as a spurious diff line for reviewers.
    [IO.File]::WriteAllText($propsPath, $text, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Version set to $target in Directory.Build.props"
}

$readmePath = Join-Path $repo 'README.md'
if (-not $DryRun -and (Test-Path $readmePath)) {
    $readme = [IO.File]::ReadAllText($readmePath)
    $updated = [regex]::Replace($readme, '(Build-Bundle\.ps1 -Version )\d+\.\d+\.\d+', "`${1}$target")
    $updated = [regex]::Replace($updated, '(актуальная версия — `)\d+\.\d+\.\d+`', "`${1}$target`")
    if ($updated -ne $readme) {
        [IO.File]::WriteAllText($readmePath, $updated, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "Updated version examples in README.md"
    }
}

if ($Tag) {
    $tagName = if ($Tag -match '^v') { $Tag } else { "v$Tag" }
    if ($tagName -ne "v$target") {
        throw "Tag $tagName does not match resolved version $target."
    }
    if ($DryRun) {
        Write-Host "Would create tag $tagName"
    } else {
        Write-Host "tag=$tagName"
    }
}

if ($DryRun) {
    # Written to the success stream so callers can capture it: Write-Host would
    # land on the information stream and be invisible to a pipeline.
    Write-Output "resolved=$target"
} else {
    # Machine-readable output for the workflow.
    if ($env:GITHUB_OUTPUT) {
        "version=$target" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    }
    Write-Host "previous=$current target=$target changed=$($target -ne $current)"
}
