#Requires -Version 7
<#
.SYNOPSIS
Runs the transfer engine's recovery and crash tests on a disk of another file system.

.DESCRIPTION
Recovery tells the files a transfer left by their file IDs. NTFS keeps a file's ID for its life; FAT and exFAT give
a file another ID when it is renamed, and there the records of a Replace also say what its files look like. This
makes a small virtual disk, formats it, runs the tests with their folders on it (SUMAFILE_TEST_ROOT), and takes the
disk away again.

Needs an administrator, as the CI runners are. A disk that cannot be made, or a test that fails, fails the script;
what happened is in the log and in the run summary.

The tests are run as CI's test step runs them, with the names of the tests added, so that cargo builds nothing a
second time.

.EXAMPLE
./scripts/test-on-filesystem.ps1 -FileSystem exfat
#>
param(
    [Parameter(Mandatory)][ValidateSet('exfat', 'fat32')][string]$FileSystem,
    [ValidatePattern('^[A-Z]$')][string]$Letter = 'T'
)

$ErrorActionPreference = 'Stop'
$originalSweeps = $env:SUMAFILE_CRASH_SWEEPS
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
    } catch {
        $failure = "A $FileSystem test disk could not be made on this machine: $_"
    }

    if (-not $failure) {
        $env:SUMAFILE_TEST_ROOT = "${Letter}:\"
        # An encrypted file goes there encrypted, or fails alone: the EFS tests run, and fail where EFS cannot.
        $env:SUMAFILE_EFS = 'required'
        $sweeps = 0
        if (-not [int]::TryParse($env:SUMAFILE_CRASH_SWEEPS, [ref]$sweeps) -or $sweeps -lt 1) {
            $sweeps = 1
        }
        $env:SUMAFILE_CRASH_SWEEPS = "$sweeps"
        Write-Outcome "Recovery, crash and metadata suite on $FileSystem with $sweeps crash sweep(s) per scenario."
        Push-Location -LiteralPath $root
        try {
            & cargo test --locked --all-features --no-fail-fast -- journal crash interrupted:: open_list:: drive_without_streams_or_eas on_the_test_drive::
            $code = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($code -eq 0) {
            Write-Outcome "The recovery, crash and metadata tests pass on $FileSystem."
        } else {
            $failure = "The recovery, crash and metadata tests fail on $FileSystem (exit code $code). The step's log names the tests."
        }
    }
} finally {
    $env:SUMAFILE_CRASH_SWEEPS = $originalSweeps
    Remove-Item Env:SUMAFILE_TEST_ROOT -ErrorAction SilentlyContinue
    Remove-Item Env:SUMAFILE_EFS -ErrorAction SilentlyContinue
    # Whatever diskpart got as far as: a disk attached without a letter is attached all the same. A detach of a disk
    # that is not attached fails, and is passed over.
    if (Test-Path -LiteralPath $vhd) {
        try { Invoke-DiskPart @("select vdisk file=`"$vhd`"", 'detach vdisk') } catch {
            Write-Host "The test disk could not be detached, or was not attached: $_"
        }
    }
    Remove-Item -LiteralPath $vhd -Force -ErrorAction SilentlyContinue
}

if ($failure) {
    Write-Outcome $failure
    throw $failure
}
