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
$alternation = $names -join '|'
# Deliberately unanchored at the end: Windows runners check the file out with
# CRLF, and a `$` anchor would then reject every line.
# Groups: 1 = leading whitespace, "name" = element name, 2 = version,
# 3 = optional ".0" build suffix, 4 = closing tag, which is matched back to the
# captured element name.
$pattern = '(?m)^(\s*)<(?<name>' + $alternation + ')(\d+\.\d+\.\d+)(\.0)?(</\k<name>)'
$text = [IO.File]::ReadAllText($propsPath)
$found = [regex]::Matches($text, $pattern)
if ($found.Count -eq 0) {
    throw "No version properties found in $propsPath. Expected <Version>, <AssemblyVersion>, <FileVersion> and <InformationalVersion> entries."
}

$current = $found[0].Groups[2].Value
# Every property must agree before we rewrite them; a partially bumped file is
# worse than a loud failure.
foreach ($match in $found) {
    if ($match.Groups[2].Value -ne $current) {
        throw "Inconsistent versions in Directory.Build.props: $current vs $($match.Groups[2].Value). Align them first."
    }
}
$seen = @($found | ForEach-Object { $_.Groups['name'].Value.TrimEnd('>') } | Sort-Object -Unique)
if ($seen.Count -ne $names.Count) {
    throw "Expected all of $($names -join ', ') in Directory.Build.props; found $($seen -join ', ')."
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
    # Rebuild the file piecewise so the new version never goes through a regex
    # replacement string (backtick/dollar escaping there is easy to get wrong).
    $builder = New-Object System.Text.StringBuilder
    $cursor = 0
    foreach ($match in $found) {
        [void]$builder.Append($text.Substring($cursor, $match.Index - $cursor))
        [void]$builder.Append($match.Groups[1].Value)
        [void]$builder.Append('<')
        [void]$builder.Append($match.Groups['name'].Value)
        [void]$builder.Append($target)
        [void]$builder.Append($match.Groups[3].Value)
        [void]$builder.Append($match.Groups[4].Value)
        $cursor = $match.Index + $match.Length
    }
    [void]$builder.Append($text.Substring($cursor))
    # UTF-8 without BOM: MSBuild reads either, but a BOM shows up as a spurious
    # diff line for reviewers.
    [IO.File]::WriteAllText($propsPath, $builder.ToString(), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Version set to $target in Directory.Build.props"
}

$readmePath = Join-Path $repo 'README.md'
if (-not $DryRun -and (Test-Path $readmePath)) {
    $readme = [IO.File]::ReadAllText($readmePath)
    $buildExample = '(Build-Bundle\.ps1 -Version )\d+\.\d+\.\d+'
    $updated = [regex]::Replace($readme, $buildExample, ('$1' + $target))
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
