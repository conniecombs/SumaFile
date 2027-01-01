#requires -Version 7.2
# Invoke in a fresh PowerShell process with verified, extracted application
# directories and a trusted local -Delta pilot stage. No package is installed.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][string]$WorkRoot,
    [Parameter(Mandatory)][ValidateCount(3,3)][string[]]$Baselines,
    [Parameter(Mandatory)][string]$Candidate,
    [switch]$Segmented,
    [switch]$Reconstruct,
    [string]$OfflinePackages = (Join-Path $HOME '.nuget\packages')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
& "$PSScriptRoot/lib/assert-pilot-token.ps1"
. "$PSScriptRoot/lib/historical-host.ps1"

function Read-DistributionTrees([string]$Name) {
    $path = Join-Path $run $Name
    node "$PSScriptRoot/measure-updater-inventories.mjs" --direct @trees | Out-File -LiteralPath $path -Encoding utf8 -NoClobber
    if ($LASTEXITCODE) { throw 'Distribution scan failed.' }
    $scan = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($scan.format -ne 2 -or $scan.direct.Count -ne 3) { throw 'Incomplete distribution scan.' }
    @($scan.direct.baseline.sha256) + $scan.candidate.sha256
}

$trees = $Baselines + $Candidate
foreach ($dir in $trees + @($Stage, $WorkRoot, $OfflinePackages)) { Assert-HistoricalDirectory $dir }
$pilot = $Stage.TrimEnd('\') + '\'
foreach ($tree in $trees) {
    $prefix = $tree.TrimEnd('\') + '\'
    if ($pilot.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
        $prefix.StartsWith($pilot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Keep the trusted pilot stage separate from all distributions.'
    }
}
foreach ($dir in $trees + $Stage) {
    $prefix = $dir.TrimEnd('\') + '\'
    if (($WorkRoot.TrimEnd('\') + '\').StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Keep measurement output outside the pilot and distribution trees.'
    }
}
$run = Join-Path $WorkRoot ('measure-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$before = Read-DistributionTrees 'inventories.json'
$variables = @{
    SUMAFILE_DELTA_INPUT_HASH = (Get-FileHash -LiteralPath "$run\inventories.json").Hash.ToLowerInvariant()
    SUMAFILE_DELTA_TREES = ConvertTo-Json -InputObject $trees -Compress
    SUMAFILE_DELTA_RUN = $run
    SUMAFILE_DELTA_SEGMENTED = $(if ($Segmented) { '1' } else { '0' })
    SUMAFILE_DELTA_RECONSTRUCT = $(if ($Reconstruct) { '1' } else { '0' })
    SUMAFILE_ENGINE_TEST_ROOT = $Stage
}
$project = "$PSScriptRoot/../tools/SumaFile.PilotTests/SumaFile.PilotTests.csproj"
$case = 'SimpleFile.Tests.ReleaseDeltaMeasurements.CompareThreeDistributionTrees'
$testArgs = @(
    'test', $project, '--nologo', '--disable-build-servers', '-p:SumaFileDeltaMeasurements=true', '-p:NuGetAudit=false', '-m:1'
    "-p:RestoreSources=$OfflinePackages", "-p:RestoreFallbackFolders=$OfflinePackages", '--artifacts-path', "$run\build"
    '--results-directory', $run, '--logger', 'trx;LogFileName=measure.trx', '--filter', "FullyQualifiedName=$case"
    '--', 'RunConfiguration.TreatNoTestsAsError=true', 'xUnit.FailSkips=true'
)
$previous = @{}
try {
    foreach ($name in $variables.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $variables[$name])
    }
    & dotnet @testArgs
    if ($LASTEXITCODE) { throw "Measurement failed in $run." }
} finally {
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
}
[xml]$trx = Get-Content -LiteralPath "$run\measure.trx" -Raw
$rows = @($trx.TestRun.Results.UnitTestResult)
if ($rows.Count -ne 1 -or $rows[0].testName -cne $case -or $rows[0].outcome -cne 'Passed') {
    throw 'Expected exactly one successful distribution comparison.'
}
$after = Read-DistributionTrees 'rescan.json'
if (($before -join ',') -cne ($after -join ',')) { throw 'Distribution changed during measurement.' }
if ($Reconstruct) {
    node "$PSScriptRoot/check-updater-reconstruction.mjs" $run --pending |
        Out-File -LiteralPath "$run\verified-reconstruction.json" -Encoding utf8 -NoClobber
    if ($LASTEXITCODE) { throw "Reconstruction check failed in $run." }
}
[IO.File]::Move("$run\measurements.pending", "$run\measurements.json")
Write-Host "File costs and round-trip checks saved in $run\measurements.json"
