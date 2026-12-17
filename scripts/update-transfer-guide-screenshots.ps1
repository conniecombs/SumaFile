#requires -Version 5.1
<#
.SYNOPSIS
Brings the pictures of docs\TRANSFER_GUIDE.md from a UI smoke run into the guide's folder.

.DESCRIPTION
The UI smoke (scripts\smoke-winui-ui.ps1) takes a picture of every transfer screen the guide shows and leaves them
as guide-<name>.png in test-results\ui-smoke\last-passed. This script copies each picture the guide shows to
docs\assets\screenshots\transfer-guide\<name>.png, and removes from that folder the pictures the guide no longer
shows. When a picture the guide shows is missing, nothing is changed.

.PARAMETER From
The folder that holds guide-*.png: the last passed smoke's by default, or the last-passed folder of an unpacked
sumafile-winui-runtime artifact of a CI run.

.PARAMETER Smoke
Runs the UI smoke first (scripts\smoke-winui-ui.ps1 -Counts 10000 -NoPlugins), so that one command takes the
pictures and brings them in. It needs Windows and takes several minutes. When the smoke fails, nothing is changed.

.PARAMETER SkipBuild
With -Smoke: the smoke uses the build that is there instead of building.

.PARAMETER SmokeScript
With -Smoke: the script to run in place of scripts\smoke-winui-ui.ps1. The tests of this script use it.

.EXAMPLE
pwsh scripts/update-transfer-guide-screenshots.ps1 -Smoke

.EXAMPLE
pwsh scripts/smoke-winui-ui.ps1 -Counts 10000 -NoPlugins
pwsh scripts/update-transfer-guide-screenshots.ps1
#>
[CmdletBinding()]
param(
    [string]$From,
    [string]$Guide,
    [string]$Into,
    [switch]$Smoke,
    [switch]$SkipBuild,
    [string]$SmokeScript
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $From) { $From = Join-Path $root 'test-results\ui-smoke\last-passed' }
if (-not $Guide) { $Guide = Join-Path $root 'docs\TRANSFER_GUIDE.md' }
if (-not $Into) { $Into = Join-Path $root 'docs\assets\screenshots\transfer-guide' }

if (-not (Test-Path -LiteralPath $Guide -PathType Leaf)) { throw "The guide is not at $Guide." }

if ($Smoke) {
    # The smoke takes the pictures. It runs in a process of its own, so that whatever it does to end (an exit, a
    # throw, a strict-mode error) comes back here as an exit code and nothing more.
    if (-not $SmokeScript) { $SmokeScript = Join-Path $PSScriptRoot 'smoke-winui-ui.ps1' }
    if (-not (Test-Path -LiteralPath $SmokeScript -PathType Leaf)) { throw "The UI smoke is not at $SmokeScript." }
    # The PowerShell this script runs in, found by its name: the process itself can be a host that runs it.
    $shellName = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
    $found = Get-Command -Name $shellName -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $shell = if ($found) { $found.Source } else { Join-Path $PSHOME $shellName }
    $smokeArguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $SmokeScript, '-Counts', '10000', '-NoPlugins')
    if ($SkipBuild) { $smokeArguments += '-SkipBuild' }
    Write-Host "Taking the pictures: the UI smoke with -Counts 10000 -NoPlugins$(if ($SkipBuild) { ' -SkipBuild' }). This takes several minutes."
    & $shell @smokeArguments
    if ($LASTEXITCODE -ne 0) {
        throw "The UI smoke failed (exit code $LASTEXITCODE), so there are no new pictures; nothing was changed. What it says above is why."
    }
}
if (-not (Test-Path -LiteralPath $From -PathType Container)) {
    throw "There are no pictures at $From. Run the UI smoke first (pwsh scripts/smoke-winui-ui.ps1 -Counts 10000 -NoPlugins), or pass -From with the last-passed folder of a CI run's sumafile-winui-runtime artifact."
}

# The pictures the guide shows: ![what it shows](assets/screenshots/transfer-guide/<name>.png).
$text = [System.IO.File]::ReadAllText($Guide)
$shown = @([regex]::Matches($text, '\]\(assets/screenshots/transfer-guide/([a-z][a-z0-9-]*)\.png\)') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
if ($shown.Count -eq 0) { throw "$Guide shows no picture from assets/screenshots/transfer-guide." }

$missing = @($shown | Where-Object { -not (Test-Path -LiteralPath (Join-Path $From "guide-$_.png") -PathType Leaf) })
if ($missing.Count -gt 0) {
    $names = ($missing | ForEach-Object { "guide-$_.png" }) -join ', '
    throw "$From does not hold every picture the guide shows; nothing was changed. Missing: $names. The UI smoke takes them in its transfer-guide scenario."
}

New-Item -ItemType Directory -Path $Into -Force | Out-Null
foreach ($name in $shown) {
    Copy-Item -LiteralPath (Join-Path $From "guide-$name.png") -Destination (Join-Path $Into "$name.png") -Force
}

# What the guide no longer shows is taken out of its folder: files of this folder only, and none through a link.
$removed = @()
foreach ($file in @(Get-ChildItem -LiteralPath $Into -Filter '*.png' -File)) {
    if ($shown -contains $file.BaseName) { continue }
    if (($file.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
    [System.IO.File]::Delete($file.FullName)
    $removed += $file.Name
}

$unused = @(Get-ChildItem -LiteralPath $From -Filter 'guide-*.png' -File |
        Where-Object { $shown -notcontains ($_.BaseName -replace '^guide-', '') } | ForEach-Object { $_.Name })

Write-Host "$($shown.Count) pictures brought from $From into $Into."
if ($removed.Count -gt 0) { Write-Host "Removed, no longer in the guide: $($removed -join ', ')" }
if ($unused.Count -gt 0) { Write-Host "Taken by the smoke and not shown in the guide: $($unused -join ', ')" }
