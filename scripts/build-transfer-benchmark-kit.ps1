#Requires -Version 7
<#
.SYNOPSIS
Builds the transfer benchmark as a program and puts it in a folder with the script that runs it.

.DESCRIPTION
The transfer benchmark is a test of the file service (`transfer_benchmark`), which a PC without the Rust toolchain
cannot build. This builds the test program in release mode and copies it, as sumafile-transfer-benchmark.exe, beside
scripts/measure-transfers.ps1 and a note on how to run them. The "Transfer benchmark kit" workflow uploads the
folder.

.EXAMPLE
./scripts/build-transfer-benchmark-kit.ps1 -Output dist/transfer-benchmark
#>
param(
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

Push-Location -LiteralPath $root
try {
    # Cargo says where it put each program it built, one JSON message a line.
    $messages = & cargo test --locked -p simplefile-service --release --no-run --message-format=json
    if ($LASTEXITCODE -ne 0) { throw "cargo could not build the benchmark (exit code $LASTEXITCODE)" }
} finally {
    Pop-Location
}

$program = $messages |
    Where-Object { $_ -like '{*' } |
    ForEach-Object { $_ | ConvertFrom-Json } |
    Where-Object {
        $_.reason -eq 'compiler-artifact' -and $_.executable -and $_.profile.test -and
        $_.target.name -eq 'simplefile_service' -and $_.target.kind -contains 'lib'
    } |
    Select-Object -Last 1 -ExpandProperty executable
if (-not $program) { throw 'cargo did not name the test program of simplefile-service' }

New-Item -ItemType Directory -Path $Output -Force | Out-Null
Copy-Item -LiteralPath $program -Destination (Join-Path $Output 'sumafile-transfer-benchmark.exe') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'measure-transfers.ps1') -Destination $Output -Force
foreach ($script in 'transfer-benchmark-corpus.ps1', 'measure-paired-transfers.ps1') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination $Output -Force
}
$commit = (& git -C $root rev-parse --short HEAD)
Set-Content -LiteralPath (Join-Path $Output 'README.txt') -Encoding utf8 -Value @"
SumaFile transfer benchmark kit (commit $commit)

Measures how fast SumaFile copies between two folders on this PC, beside robocopy and Windows' own copy.

1. Put this folder on the PC with the drives to measure.
2. Open PowerShell 7 in this folder and run, with a folder on each drive:

       pwsh -NoProfile -ExecutionPolicy Bypass -File .\measure-transfers.ps1 -Source D:\ -Destination E:\

   Leave -Destination out to measure copies within one drive.
3. The report is sumafile-transfer-report.md in this folder. It takes ten minutes or so on a fast drive, and
   longer on a hard disk or a USB stick. Each of the two drives needs a few GiB free; everything is deleted again.

For a randomized seven-pair comparison with Explorer, robocopy, independent SHA-256 checks and per-run metrics:
  .\measure-paired-transfers.ps1 -Source D:\Bench -Destination E:\Bench
Run again with the paths reversed for the other direction. Add -Operation move for move measurements.

Run it on an idle PC: other programs that use the same drives change the numbers.
"@
Write-Host "The kit is in $Output"
