<#
.SYNOPSIS
    Runs the checks for a change and prints a summary to paste into the pull request.
.DESCRIPTION
    Builds with warnings as errors, runs all the tests, checks how much of the code they cover, and checks that
    Directory.Build.props and CHANGELOG.md have the same version. Works in Windows PowerShell 5.1 and PowerShell 7.
.EXAMPLE
    ./scripts/check.ps1
#>
$ErrorActionPreference = 'Stop'
$minimumCoverage = 95
$root = Split-Path $PSScriptRoot
$results = [ordered]@{}

function Add-Result([string]$name, [bool]$passed, [string]$detail) {
    $results[$name] = [pscustomobject]@{ Passed = $passed; Detail = $detail }
}

$coverageFolder = Join-Path ([IO.Path]::GetTempPath()) "solaredge-coverage-$([Guid]::NewGuid())"
# The summary is read from dotnet's output, which is otherwise in this computer's language.
$language = $env:DOTNET_CLI_UI_LANGUAGE
$env:DOTNET_CLI_UI_LANGUAGE = 'en'
Push-Location $root
try {
    $output = @(dotnet build -c Release --nologo)
    $built = $LASTEXITCODE -eq 0
    $output | Out-Host
    Add-Result 'Build' $built $(if ($built) { 'no warnings (they count as errors)' } else { 'failed, see above' })

    if ($built) {
        $output = @(dotnet test -c Release --no-build --nologo --collect 'XPlat Code Coverage' --results-directory $coverageFolder)
        $tested = $LASTEXITCODE -eq 0
        $output | Out-Host
        $total = $output | Select-String 'Failed:\s*(\d+), Passed:\s*(\d+), Skipped:\s*(\d+)' | Select-Object -Last 1
        if ($total) {
            $failed, $passed, $skipped = $total.Matches[0].Groups[1..3].Value
            Add-Result 'Tests' $tested "$passed passed, $failed failed, $skipped skipped"
        }
        else {
            Add-Result 'Tests' $false 'no tests ran'
        }

        $report = Get-ChildItem $coverageFolder -Recurse -Filter 'coverage.cobertura.xml' -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($report) {
            # The report always uses a decimal point, whatever this computer's language is.
            $rate = [double]::Parse(([xml](Get-Content $report.FullName -Raw)).coverage.'line-rate', [Globalization.CultureInfo]::InvariantCulture)
            Add-Result 'Coverage' (100 * $rate -ge $minimumCoverage) ('{0:0.00}% of the lines in SolarEdgeUploader.Core (minimum {1}%)' -f (100 * $rate), $minimumCoverage)
        }
        else {
            Add-Result 'Coverage' $false 'no coverage report'
        }
    }

    $version = ([xml](Get-Content 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version
    $newest = Select-String -Path 'CHANGELOG.md' -Pattern '^## (?!Unreleased\b)(\S+)' | Select-Object -First 1
    $changelog = if ($newest) { $newest.Matches[0].Groups[1].Value } else { 'none' }
    if ($version -eq $changelog) { Add-Result 'Versions' $true "$version in Directory.Build.props and CHANGELOG.md" }
    else { Add-Result 'Versions' $false "Directory.Build.props: $version, CHANGELOG.md: $changelog" }
}
finally {
    $env:DOTNET_CLI_UI_LANGUAGE = $language
    Pop-Location
    if (Test-Path $coverageFolder) { Remove-Item $coverageFolder -Recurse -Force -ErrorAction Continue }
}

''
"--- Paste into the pull request's Testing section ---"
foreach ($name in $results.Keys) {
    $word = if ($results[$name].Passed) { 'PASS' } else { 'FAIL' }
    "$word  ${name}: $($results[$name].Detail)"
}
if (@($results.Values | Where-Object { -not $_.Passed }).Count) { exit 1 }
