<#
.SYNOPSIS
    Runs the tests (Release, x64) and fails when too few of them were found.

.DESCRIPTION
    "dotnet test" is content with whatever tests it finds. A test framework
    update or a build setting that hides most of them would still be green.
    The CI and release workflows run the tests through this script.

    -MinimumCount is a little below the number of tests at the time of writing.
    Raise it now and then. Lower it only when tests were removed on purpose.

.EXAMPLE
    .\utils\run-tests.ps1
#>
[CmdletBinding()]
param(
    [int]$MinimumCount = 1300
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$project = Join-Path -Path $repoRoot -ChildPath 'Thrum.Tests\Thrum.Tests.csproj'
$results = Join-Path -Path ([System.IO.Path]::GetTempPath()) -ChildPath "thrum-tests-$([guid]::NewGuid().ToString('N'))"

try {
    & dotnet test $project -c Release -p:Platform=x64 --verbosity normal --logger 'trx;LogFileName=tests.trx' --results-directory $results
    if ($LASTEXITCODE -ne 0) {
        throw "The tests failed (exit code $LASTEXITCODE)."
    }

    $report = Join-Path -Path $results -ChildPath 'tests.trx'
    if (-not (Test-Path -LiteralPath $report)) {
        throw 'The test run left no report, so no tests were found.'
    }

    $total = [int]([xml](Get-Content -LiteralPath $report -Raw)).TestRun.ResultSummary.Counters.total
    if ($total -lt $MinimumCount) {
        throw "Only $total tests were found, expected at least $MinimumCount (see utils\run-tests.ps1)."
    }

    Write-Output "$total tests were found, at least $MinimumCount are expected."
} finally {
    if (Test-Path -LiteralPath $results) {
        Remove-Item -LiteralPath $results -Recurse -Force
    }
}
