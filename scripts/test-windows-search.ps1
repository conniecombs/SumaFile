#requires -Version 7.2
# Keep each report separate, including failures. Never reuse a previous successful run.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/lib/windows-search-evidence.ps1"
$root = Split-Path -Parent $PSScriptRoot
$results = Join-Path $root "test-results/windows-search/$([guid]::NewGuid().ToString('N'))"
$project = Join-Path $root 'src-winui/SimpleFile.Tests/SimpleFile.Tests.csproj'
$testArgs = @(
    'test', $project, '-c', 'Debug', '--no-restore', '--nologo',
    '--filter', 'FullyQualifiedName~.LiveWindowsSearchTests.',
    '--results-directory', $results, '--logger', 'trx;LogFileName=search.trx',
    '--', 'RunConfiguration.TreatNoTestsAsError=true', 'xUnit.FailSkips=true'
)
& dotnet @testArgs
if ($LASTEXITCODE) { exit $LASTEXITCODE }

[xml]$report = Get-Content -LiteralPath (Join-Path $results 'search.trx') -Raw
Assert-WindowsSearchEvidence $report
Write-Host "All four live Windows Search cases passed. Evidence in $results"
