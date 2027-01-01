#requires -Version 7.2
# Check a pinned, compiled release MSI without extraction or registration.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$Sha256,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version
)
Set-StrictMode -Version 3
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/lib/wix-msi.ps1"
. "$PSScriptRoot/lib/historical-common.ps1"
. "$PSScriptRoot/lib/historical-host.ps1"
. "$PSScriptRoot/lib/plugin-staging.ps1"
. "$PSScriptRoot/lib/msi-feature-state.ps1"
. "$PSScriptRoot/lib/msi-feature-tables.ps1"
. "$PSScriptRoot/lib/msi-feature-map.ps1"

if ([IO.Path]::GetExtension($MsiPath) -ine '.msi') { throw 'Expected an MSI file.' }
$package = Get-HistoricalPackage $MsiPath $Sha256 'Release'
if ($package.Version -cne $Version) { throw "Expected MSI version $Version." }
$map = Get-MsiFeatureMap (Read-MsiFeatureTables $MsiPath) $Version
Assert-HistoricalDigest $MsiPath $Sha256
[pscustomobject]@{
    Version = $Version; Sha256 = $package.Sha256
    ProductCode = $package.ProductCode; UpgradeCode = $script:HistoricalUpgradeCode
    DefaultFeatures = $map.DefaultFeatures; FileCounts = $map.FileCounts; Files = $map.Files
}
