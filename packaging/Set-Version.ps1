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
$names = @('Version', 'AssemblyVersion', 'FileVersion', 'InformationalVersion')

# Work line by line: splitting on "`n" keeps any "\r" inside the line, so the
# same code handles LF and CRLF checkouts without anchoring tricks.
$text = [IO.File]::ReadAllText($propsPath)
$lines = $text -split "`n"

function Find-VersionLine([string]$element) {
    $pattern = '<' + $element + '>(\d+\.\d+\.\d+)(\.0)?</' + $element + '>'
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $match = [regex]::Match($lines[$i], $pattern)
        if ($match.Success) { return [pscustomobject]@{ Index = $i; Match = $match; Pattern = $pattern } }
    }
    return $null
}

$versions = @{}
$located = @{}
foreach ($name in $names) {
    $hit = Find-VersionLine $name
    if (-not $hit) {
        $sample = ($lines | Select-Object -First 8) -join ' | '
        throw "Could not find <$name> in $propsPath. First lines: $sample"
    }
    $versions[$name] = $hit.Match.Groups[1].Value
    $located[$name] = $hit
}

$current = $versions['Version']
# Every property must agree before we rewrite them; a partially bumped file is
# worse than a loud failure.
foreach ($name in $names) {
    if ($versions[$name] -ne $current) {
        throw "Inconsistent versions in Directory.Build.props: Version is $current but $name is $($versions[$name]). Align them first."
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Explicit') {
    $target = $Version
} else {
    $target = $current
    if ($Bump -ne 'none') {
        $parts = $current.Split('.') | ForEach-Object { [int]$_ }
        if ($Bump -eq 'major') { $target = "$($parts[0] + 1).0.0" }
        if ($Bump -eq 'minor') { $target = "$($parts[0]).$($parts[1] + 1).0" }
        if ($Bump -eq 'patch') { $target = "$($parts[0]).$($parts[1]).$($parts[2] + 1)" }
    }
}

if ($target -eq $current) {
    Write-Host "Version already $current; nothing to change."
} elseif ($DryRun) {
    Write-Host "Would set version $current -> $target"
} else {
    Write-Host "Setting version $current -> $target"
    foreach ($name in $names) {
        $hit = $located[$name]
        $line = $lines[$hit.Index]
        $match = $hit.Match
        # Splice by index: a regex replacement string would need careful
        # backtick and dollar escaping, which is easy to get wrong.
        $lines[$hit.Index] = $line.Substring(0, $match.Index) +
            '<' + $name + '>' + $target + $match.Groups[2].Value + '</' + $name + '>' +
            $line.Substring($match.Index + $match.Length)
    }
    # UTF-8 without BOM: MSBuild reads either, but a BOM shows up as a spurious
    # diff line for reviewers.
    [IO.File]::WriteAllText($propsPath, ($lines -join "`n"), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Version set to $target in Directory.Build.props"
}

$readmePath = Join-Path $repo 'README.md'
if (-not $DryRun -and (Test-Path $readmePath)) {
    $readme = [IO.File]::ReadAllText($readmePath)
    $updated = [regex]::Replace($readme, '(Build-Bundle\.ps1 -Version )\d+\.\d+\.\d+', ('$1' + $target))
    if ($updated -ne $readme) {
        [IO.File]::WriteAllText($readmePath, $updated, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host 'Updated version examples in README.md'
    }
}

if ($Tag) {
    if ($Tag -match '^v') { $tagName = $Tag } else { $tagName = "v$Tag" }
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
    # Success stream, not Write-Host: callers capture this from a pipeline.
    Write-Output "resolved=$target"
} else {
    if ($env:GITHUB_OUTPUT) {
        "version=$target" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    }
    Write-Host "previous=$current target=$target changed=$($target -ne $current)"
}
