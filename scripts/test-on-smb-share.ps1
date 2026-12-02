#Requires -Version 7
<#
.SYNOPSIS
Runs the tests of the copy a file server makes itself, on a share of this machine.

.DESCRIPTION
Between two folders of one file server, SumaFile asks the server to copy a file's bytes instead of bringing them
to the PC and sending them back. What a server does when asked can only be seen on a server. This shares a folder of
this machine with itself, runs the tests that copy on it (they find it through SUMAFILE_SMB_SHARE), and takes the
share away again.

Needs an administrator, as the CI runners are, and the Windows file server (the "Server" service), which Windows
has running unless it was turned off. A share that cannot be made, or a test that fails, fails the script; what
happened is in the log and in the run summary.

The tests are run as CI's test step runs them, with the names of the tests added, so that cargo builds nothing a
second time. What they print is shown (--nocapture): one of them says what length Windows knows of for a file its
server has just written, which the engine goes by.

.EXAMPLE
./scripts/test-on-smb-share.ps1
#>
param(
    [ValidatePattern('^[A-Za-z0-9-]{1,40}$')][string]$Name = "sumafile-test-$PID"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$folder = Join-Path ([IO.Path]::GetTempPath()) $Name

# Says what happened, in the log and in the run summary.
function Write-Outcome([string]$Text) {
    Write-Host $Text
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "$Text`n" }
}

$failure = $null
$shared = $false
try {
    try {
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        New-SmbShare -Name $Name -Path $folder -FullAccess "$env:USERDOMAIN\$env:USERNAME" | Out-Null
        $shared = $true
        $share = "\\localhost\$Name"
        if (-not (Test-Path -LiteralPath $share)) { throw "$share does not answer" }
    } catch {
        $failure = "A share for the tests could not be made on this machine: $_"
    }

    if (-not $failure) {
        $env:SUMAFILE_SMB_SHARE = $share
        Push-Location -LiteralPath $root
        try {
            & cargo test --locked --all-features --no-fail-fast -- --nocapture on_a_real_share a_real_server
            $code = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($code -eq 0) {
            Write-Outcome "The file server of this machine copies between its own folders when SumaFile asks it to ($share)."
        } else {
            $failure = "The tests of the copy a file server makes fail on $share (exit code $code). The step's log names the tests."
        }
    }
} finally {
    Remove-Item Env:SUMAFILE_SMB_SHARE -ErrorAction SilentlyContinue
    if ($shared) {
        try { Remove-SmbShare -Name $Name -Force } catch { Write-Host "The share could not be taken away: $_" }
    }
    Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failure) {
    Write-Outcome $failure
    throw $failure
}
