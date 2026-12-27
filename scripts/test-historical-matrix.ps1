#requires -Version 7.2
# Read all four pinned pairs as one qualification record. No installer,
# guest script or Sandbox launcher runs in this process.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Matrix,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{64}$')][string]$MatrixSha256,
    [switch]$VerifyInputsOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. "$PSScriptRoot\lib\historical-common.ps1"
. "$PSScriptRoot\lib\historical-host.ps1"
. "$PSScriptRoot\lib\msi-feature-state.ps1"

if ($Matrix -notmatch '^[a-z]:\\[^:]+\.json$') { throw 'Expected a local matrix JSON path.' }
Assert-HistoricalDirectory ([IO.Path]::GetDirectoryName($Matrix))
Assert-HistoricalDigest $Matrix $MatrixSha256
$pairs = Get-Content -LiteralPath $Matrix -Raw | ConvertFrom-Json -NoEnumerate
if ($pairs -isnot [array] -or $pairs.Count -ne 4) { throw 'Expected four installer pairs.' }

$seen = @{}
$candidates = @{}
$source = $null
# Never return a partial pass if the last pair is missing, stale or inconsistent.
$rows = @(foreach ($pair in $pairs) {
    Assert-HistoricalTextFields $pair @('CheckRun','PlanSha256')
    $run = $pair.CheckRun
    $plan = Read-HistoricalRunPlan $run $pair.PlanSha256
    if ($plan.HostName -ine [Environment]::MachineName) { throw 'Matrix prepared for a different host.' }
    if ($source -and $source -cne $plan.Source) { throw 'Mixed historical sources.' }
    $source = $plan.Source

    # The allowed versions and kinds come from the plan validator. Four
    # distinct pairs cover each predecessor once per installer format.
    $kind = $plan.Kind
    $key = "$kind-$($plan.Previous.Version)"
    if ($seen.ContainsKey($key)) { throw "Duplicate historical pair $key." }
    $seen[$key] = $true
    if ($candidates[$kind] -and $candidates[$kind] -ine $plan.Candidate.Sha256) {
        throw "Different candidate packages for $kind."
    }
    $candidates[$kind] = $plan.Candidate.Sha256
    foreach ($name in Get-HistoricalHelpers $kind) {
        Assert-HistoricalDigest "$PSScriptRoot\lib\$name" $plan.Helpers.$name
    }

    foreach ($case in Get-HistoricalCases $kind) {
        if (!$VerifyInputsOnly) {
            Read-HistoricalResult "$run\results\$case" $plan $case $pair.PlanSha256
            continue
        }
        if (Get-ChildItem -LiteralPath "$run\results\$case" -Force) {
            throw "Expected empty output for $key $case. Prepare a fresh run."
        }
        [pscustomobject]@{
            Status = 'Prepared'; Source = $source; Kind = $kind; From = $plan.Previous.Version
            To = $plan.Candidate.Version; Case = $case; Configuration = "$run\$case.wsb"
        }
    }
})
if ($rows.Count -ne 12) { throw 'Incomplete historical upgrade matrix.' }
$rows
