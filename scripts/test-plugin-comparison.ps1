#requires -Version 5.1
# Compare the host's existing Windows installer and portable inputs with both imported sets.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Root,
    [Parameter(Mandatory = $true)][ValidateSet('Debug', 'Release')][string]$Configuration
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'lib\plugin-staging.ps1')

$original = Join-Path $Root 'original\plugins'
$roundtrip = Join-Path $Root 'roundtrip\plugins'
Assert-BundledPluginsFresh -Root $roundtrip -Configuration $Configuration
foreach ($id in $script:BundledPluginIds) {
    foreach ($name in (Get-BundledPluginSources -Id $id -Configuration $Configuration).Keys) {
        if ((Get-PluginStagingSha256 "$original\$id\$name") -cne (Get-PluginStagingSha256 "$roundtrip\$id\$name")) {
            throw "Changed during export/import: $id/$name"
        }
    }
}

foreach ($stage in 'roundtrip', 'staged') {
    $path = Join-Path $Root $stage
    Assert-BundledPlugins -Root "$path\plugins"
    Assert-MarketplacePackages -Root "$path\marketplace"
    New-SetupPluginStage -Marketplace "$path\marketplace" -Destination "$Root\$stage-setup"
}
foreach ($suffix in '\plugins\bundled.json', '-setup\bundled.json') {
    $left = Join-Path $Root "roundtrip$suffix"
    $right = Join-Path $Root "staged$suffix"
    if ((Get-PluginStagingSha256 $left) -cne (Get-PluginStagingSha256 $right)) {
        throw "Installer selection or manifest hashes differ in $suffix"
    }
}
