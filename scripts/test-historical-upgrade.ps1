#requires -Version 7.2
# Prepare one pair of local packages for fresh, offline Windows Sandboxes or
# check all returned results. This host script never starts either installer.
[CmdletBinding(DefaultParameterSetName='Prepare')]
param(
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$WorkRoot,
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$PreviousInstaller,
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$PreviousSha256,
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$CandidateInstaller,
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$CandidateSha256,
    [Parameter(ParameterSetName='Prepare')][ValidateSet('Rebuilt','Published')][string]$Source = 'Rebuilt',
    [Parameter(Mandatory,ParameterSetName='Check')][string]$CheckRun,
    [Parameter(Mandatory,ParameterSetName='Check')][ValidatePattern('^[a-f0-9]{64}$')][string]$PlanSha256,
    [Parameter(ParameterSetName='Check')][switch]$VerifyInputsOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. "$PSScriptRoot\lib\wix-msi.ps1"
. "$PSScriptRoot\lib\msi-feature-state.ps1"
. "$PSScriptRoot\lib\historical-common.ps1"
. "$PSScriptRoot\lib\historical-host.ps1"

if ($PSCmdlet.ParameterSetName -eq 'Check') {
    $plan = Read-HistoricalRunPlan $CheckRun $PlanSha256 -VerifyInputsOnly:$VerifyInputsOnly
    if ($VerifyInputsOnly) {
        return [pscustomobject]@{ Status = 'Prepared'; Source = $plan.Source; Kind = $plan.Kind; CheckRun = $CheckRun }
    }
    # Do not print a partial success if a later case failed.
    $rows = foreach ($case in Get-HistoricalCases $plan.Kind) {
        Read-HistoricalResult "$CheckRun\results\$case" $plan $case $PlanSha256
    }
    return $rows
}

Assert-HistoricalDirectory $WorkRoot
if ([IO.Path]::GetExtension($PreviousInstaller) -ne [IO.Path]::GetExtension($CandidateInstaller)) {
    throw 'Use two Setup installers or two MSIs.'
}
$previous = Get-HistoricalPackage $PreviousInstaller $PreviousSha256 'previous'
$candidate = Get-HistoricalPackage $CandidateInstaller $CandidateSha256 'candidate'
$kind = if ($previous.ProductCode) { 'MSI' } else { 'Setup' }
if ($kind -eq 'MSI' -and $previous.ProductCode -eq $candidate.ProductCode) { throw 'Reused MSI ProductCode.' }
$helpers = [ordered]@{}
foreach ($name in Get-HistoricalHelpers $kind) {
    $helpers[$name] = Get-HistoricalDigest "$PSScriptRoot\lib\$name"
}
$plan = [pscustomobject]@{
    Schema = 1; Id = [guid]::NewGuid().ToString('N'); HostName = [Environment]::MachineName
    Source = $Source; Kind = $kind; Previous = $previous; Candidate = $candidate
    Helpers = [pscustomobject]$helpers
}
Assert-HistoricalPlan $plan
if ($kind -eq 'MSI') {
    # A valid ProductCode alone cannot tell us which features would migrate.
    . "$PSScriptRoot\lib\plugin-staging.ps1"
    . "$PSScriptRoot\lib\msi-feature-tables.ps1"
    . "$PSScriptRoot\lib\msi-feature-map.ps1"
    $oldMap = Get-MsiFeatureMap (Read-MsiFeatureTables $PreviousInstaller) $previous.Version
    $newMap = Get-MsiFeatureMap (Read-MsiFeatureTables $CandidateInstaller) $candidate.Version
    $previous | Add-Member -NotePropertyName Payload -NotePropertyValue (Get-HistoricalMsiSelections $oldMap.Files)
    $candidate | Add-Member -NotePropertyName Payload -NotePropertyValue (Get-HistoricalMsiSelections $newMap.Files)
}
$run = Join-Path $WorkRoot "run-$($plan.Id)"
$inputs = Join-Path $run 'inputs'
New-Item -ItemType Directory -Path $run, "$inputs\lib", "$run\results" | Out-Null
& "$PSScriptRoot\lib\copy-powershell-runtime.ps1" -Destination "$inputs\pwsh"
$plan | Add-Member -NotePropertyName PowerShellSha256 -NotePropertyValue (Get-HistoricalPowerShellDigest "$inputs\pwsh")
foreach ($name in $helpers.Keys) {
    Copy-Item -LiteralPath "$PSScriptRoot\lib\$name" -Destination "$inputs\lib"
}
Copy-Item -LiteralPath $PreviousInstaller -Destination "$inputs\$($previous.File)"
Copy-Item -LiteralPath $CandidateInstaller -Destination "$inputs\$($candidate.File)"
Assert-HistoricalInputs $inputs $plan
$plan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$inputs\plan.json" -Encoding utf8NoBOM
$pin = Get-HistoricalDigest "$inputs\plan.json"
$cases = @(Get-HistoricalCases $kind)
foreach ($case in $cases) {
    New-Item -ItemType Directory -Path "$run\results\$case" | Out-Null
    New-HistoricalSandboxXml $run $case $pin | Set-Content -LiteralPath "$run\$case.wsb" -Encoding utf8NoBOM
}
[pscustomobject]@{
    Status = 'Prepared'; Source = $Source; Kind = $kind; From = $previous.Version; To = $candidate.Version
    Cases = $cases; CheckRun = $run; PlanSha256 = $pin
}
