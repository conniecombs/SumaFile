#Requires -Version 7
<#
.SYNOPSIS
Runs the transfer engine's recovery and crash tests on a disk of another file system.

.DESCRIPTION
Recovery tells the files a transfer left by their file IDs. NTFS keeps a file's ID for its life; FAT and exFAT may
give a file another ID when it is renamed. This makes a small virtual disk, formats it, runs the tests with their
folders on it (SUMAFILE_TEST_ROOT), and takes the disk away again.

Needs an administrator, as the CI runners are. With -ReportOnly a disk that cannot be made, or tests that fail, are
written to the log and the run summary and do not fail the step: for the first runs, while nobody knows whether the
runner can make the disk or what a file's ID does there.

.EXAMPLE
./scripts/test-on-filesystem.ps1 -FileSystem exfat
#>
param(
    [Parameter(Mandatory)][ValidateSet('exfat', 'fat32')][string]$FileSystem,
    [ValidatePattern('^[A-Z]$')][string]$Letter = 'T',
    [switch]$ReportOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vhd = Join-Path ([IO.Path]::GetTempPath()) "sumafile-test-$FileSystem.vhdx"

function Invoke-DiskPart([string[]]$Lines) {
    $script = New-TemporaryFile
    try {
        Set-Content -LiteralPath $script -Value $Lines -Encoding ascii
        $output = & diskpart /s $script 2>&1
        if ($LASTEXITCODE -ne 0) { throw "diskpart failed ($LASTEXITCODE):`n$($output -join "`n")" }
    } finally {
        Remove-Item -LiteralPath $script -Force -ErrorAction SilentlyContinue
    }
}

# Says what happened, in the log and in the run summary.
function Write-Outcome([string]$Text) {
    Write-Host $Text
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "$Text`n" }
}

$failure = $null
$attached = $false
try {
    if (Test-Path -LiteralPath $vhd) { Remove-Item -LiteralPath $vhd -Force }
    try {
        Invoke-DiskPart @(
            "create vdisk file=`"$vhd`" maximum=512 type=expandable",
            "select vdisk file=`"$vhd`"",
            'attach vdisk',
            'create partition primary',
            "format fs=$FileSystem quick label=SUMATEST",
            "assign letter=$Letter"
        )
        $attached = $true
    } catch {
        $attached = Test-Path -LiteralPath "${Letter}:\"
        $failure = "A $FileSystem test disk could not be made on this machine: $_"
    }

    if (-not $failure) {
        $env:SUMAFILE_TEST_ROOT = "${Letter}:\"
        Push-Location -LiteralPath $root
        try {
            & cargo test --locked --all-features --no-fail-fast -p sumafile-transfer -p simplefile-service -- journal crash
            $code = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($code -eq 0) {
            Write-Outcome "The recovery and crash tests pass on $FileSystem."
        } else {
            $failure = "The recovery and crash tests fail on $FileSystem (exit code $code). The step's log names the tests."
        }
    }
} finally {
    Remove-Item Env:SUMAFILE_TEST_ROOT -ErrorAction SilentlyContinue
    if ($attached) {
        try {
            Invoke-DiskPart @("select vdisk file=`"$vhd`"", 'detach vdisk')
        } catch {
            Write-Host "The test disk could not be detached: $_"
        }
    }
    Remove-Item -LiteralPath $vhd -Force -ErrorAction SilentlyContinue
}

if ($failure) {
    Write-Outcome $failure
    if (-not $ReportOnly) { throw $failure }
    Write-Host "::warning title=Recovery tests on $FileSystem::$failure"
}
