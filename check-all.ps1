$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$failed = $false
$results = @()
$started = Get-Date

function Run-Step($name, $action) {
    Write-Host "`n========== $name ==========" -ForegroundColor Cyan
    try {
        & $action
        if ($LASTEXITCODE -ne 0) { throw "Exit code: $LASTEXITCODE" }
        $script:results += [PSCustomObject]@{ Check=$name; Result="OK" }
    } catch {
        Write-Host "FAILED: $_" -ForegroundColor Red
        $script:results += [PSCustomObject]@{ Check=$name; Result="FAILED" }
        $script:failed = $true
        throw
    }
}

try {
    Write-Host "CSL-VPN FULL CHECK" -ForegroundColor Green
    Write-Host "Repository: $PWD"
    Write-Host "Branch: $(git branch --show-current)"

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw ".NET SDK not found" }

    $projects = @(
        ".\tests\CSL.Vpn.Shared.Tests\CSL.Vpn.Shared.Tests.csproj",
        ".\tests\CSL.Vpn.ControlPlane.Tests\CSL.Vpn.ControlPlane.Tests.csproj",
        ".\tests\CSL.Vpn.WindowsService.Tests\CSL.Vpn.WindowsService.Tests.csproj"
    )

    foreach ($project in $projects) {
        Run-Step "TEST $project" {
            dotnet test $project --verbosity minimal
        }
    }

    $secure = Read-Host "Пароль PostgreSQL для cslvpn_test" -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
        $env:CSLVPN_TEST_DB = "Host=10.254.100.252;Port=5432;Database=cslvpn_test;Username=cslvpn_test;Password=$password;Timeout=5;Command Timeout=15;SSL Mode=Prefer"

        Run-Step "INTEGRATION TESTS" {
            dotnet test ".\tests\CSL.Vpn.IntegrationTests\CSL.Vpn.IntegrationTests.csproj" --verbosity minimal
        }
    } finally {
        Remove-Item Env:CSLVPN_TEST_DB -ErrorAction SilentlyContinue
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
        $password = $null
        $secure = $null
    }

    Run-Step "GIT DIFF CHECK" { git diff --check }
    Run-Step "RELEASE WIN-X64" {
        dotnet publish ".\src\CSL.Vpn.WindowsService\CSL.Vpn.WindowsService.csproj" -c Release -r win-x64 --self-contained false
    }

    Run-Step "PUBLISH DIRECTORY" {
        $path = ".\src\CSL.Vpn.WindowsService\bin\Release\net10.0-windows\win-x64\publish"
        if (-not (Test-Path $path)) { throw "Publish directory missing" }
        Get-ChildItem $path | Select-Object Name,Length
    }

    Write-Host "`n========== GIT STATUS ==========" -ForegroundColor Cyan
    git status --short

} catch {
    Write-Host "`nCHECK STOPPED: $_" -ForegroundColor Red
} finally {
    Remove-Item Env:CSLVPN_TEST_DB -ErrorAction SilentlyContinue
    Write-Host "`n========== SUMMARY ==========" -ForegroundColor Cyan
    $results | Format-Table -AutoSize
    Write-Host "Duration: $((Get-Date)-$started)"
    if ($failed) { Write-Host "RESULT: FAILED" -ForegroundColor Red }
}
