#requires -Version 5.1
# Use the reviewed Windows archive by default. -Source selects local Debug development.
# -Test also builds and tests the pinned source before staging the reviewed Debug archive.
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
