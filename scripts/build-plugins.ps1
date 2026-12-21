#requires -Version 5.1
# The pinned producer builds all six plugins. The host verifies and imports one complete set.
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$Source,
    [string]$SdkSource,
    [switch]$Test
)
$ErrorActionPreference = 'Stop'
$arguments = @((Join-Path $PSScriptRoot 'prepare-plugins.mjs'), '--configuration', $Configuration)
if ($Source) { $arguments += @('--source', $Source) }
if ($SdkSource) { $arguments += @('--sdk-source', $SdkSource) }
if ($Test) { $arguments += '--test' }
& node @arguments
if ($LASTEXITCODE) { throw "Plugin import failed ($LASTEXITCODE)." }
