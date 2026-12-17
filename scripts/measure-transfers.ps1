#Requires -Version 5.1
<#
.SYNOPSIS
Measures how fast SumaFile copies between two folders, beside robocopy and Windows' own copy, and writes a report.

.DESCRIPTION
What a copy costs depends on the drives: a hard disk, a USB stick, an SSD and a NAS each behave differently, and
CI has only one virtual SSD. Run this on the PC and the drives you care about.

It runs SumaFile's transfer benchmark between the two folders (thousands of small files, some medium files, one
large file), then copies trees of the same shape with robocopy and with Copy-Item, which uses the copy function of
Windows, and writes the times side by side to a Markdown file. Everything it creates is in one folder beside each
of the two paths, and is deleted again when it ends.

The benchmark comes from one of:
  * -Benchmark <path>: the program from the "Transfer benchmark kit" workflow (sumafile-transfer-benchmark.exe);
  * the same program lying beside this script;
  * cargo, when this script is run inside the repository on a PC with the Rust toolchain.
Without any of them, only robocopy and Copy-Item are measured.

Run it on an idle PC. Other programs that read or write the same drives change the numbers.

.EXAMPLE
./measure-transfers.ps1 -Source D:\ -Destination E:\

Measures copies from drive D: to drive E:.

.EXAMPLE
./measure-transfers.ps1 -Source D:\Temp

Measures copies within drive D:.
#>
param(
    # A folder on the drive to copy from. Needs a few GiB free.
    [Parameter(Mandatory)][string]$Source,
    # A folder on the drive to copy to. The same drive as -Source when left out.
    [string]$Destination,
    # The benchmark program. Looked for beside this script when left out.
    [string]$Benchmark,
    # How often each case is copied. The median is reported.
    [ValidateRange(1, 9)][int]$Runs = 3,
    # Where the report goes.
    [string]$Report = (Join-Path (Get-Location) 'sumafile-transfer-report.md'),
    # How many small files (4 KiB each) and medium files (3 MiB each) are copied, and the size of the large file.
    [ValidateRange(100, 100000)][int]$SmallFiles = 3000,
    [ValidateRange(1, 100000)][int]$MediumFiles = 300,
    [ValidateRange(16, 65536)][int]$LargeMiB = 1024,
    # Include the final cleanup pass of a move that skips 80,000 files in 8,000 folders.
    [switch]$MoveCleanup
)

$ErrorActionPreference = 'Stop'
$benchmarkLine = '^(\S+)\s+flush (on|off)\s+(\d+) files\s+([\d.]+) MiB\s+median\s+([\d.]+) s \(of ([^)]*)\)\s+([\d.]+) files/s\s+([\d.]+) MiB/s'

if (-not $Destination) { $Destination = $Source }
foreach ($folder in @($Source, $Destination)) {
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) { throw "Not a folder: $folder" }
}
$Source = (Resolve-Path -LiteralPath $Source).ProviderPath
$Destination = (Resolve-Path -LiteralPath $Destination).ProviderPath
$stamp = [Guid]::NewGuid().ToString('N')
$workCreated = $false
$targetCreated = $false
$work = Join-Path $Source "sumafile-measure-$stamp"
$target = Join-Path $Destination "sumafile-measure-$stamp-out"

# What a path's drive is: its file system, whether it is a hard disk or an SSD, how it is attached, its free space.
function Get-DriveFacts([string]$Path) {
    $facts = [ordered]@{ Path = $Path; Root = [IO.Path]::GetPathRoot($Path); FileSystem = 'unknown'; Kind = 'unknown'; Bus = 'unknown'; FreeBytes = $null }
    if ($facts.Root.StartsWith('\\')) {
        $facts.Kind = 'Network share'
        return $facts
    }
    $letter = $facts.Root.Substring(0, 1)
    try {
        $volume = Get-Volume -DriveLetter $letter
        $facts.FileSystem = "$($volume.FileSystem)"
        $facts.FreeBytes = [long]$volume.SizeRemaining
        $facts.Kind = "$($volume.DriveType)"
    } catch {
        $drive = New-Object IO.DriveInfo ($facts.Root)
        $facts.FileSystem = $drive.DriveFormat
        $facts.FreeBytes = $drive.AvailableFreeSpace
        $facts.Kind = "$($drive.DriveType)"
    }
    try {
        $number = (Get-Partition -DriveLetter $letter).DiskNumber
        $disk = Get-Disk -Number $number
        $facts.Bus = "$($disk.BusType)"
        $physical = Get-PhysicalDisk | Where-Object { "$($_.DeviceId)" -eq "$number" } | Select-Object -First 1
        if ($physical) {
            $media = "$($physical.MediaType)"
            if ($media -eq 'Unspecified') { $media = 'not reported' }
            $facts.Kind = "$media, $($disk.FriendlyName)"
        }
    } catch {
        # A network or virtual drive has no partition to ask.
    }
    return $facts
}

function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    return $sorted[[int][math]::Floor(($sorted.Count - 1) / 2)]
}

# Files whose bytes do not compress or deduplicate into nothing, as the benchmark's are.
. (Join-Path $PSScriptRoot 'transfer-benchmark-corpus.ps1')

# Copies a tree $Runs times with one tool and reports the median time.
function Measure-Copy([string]$Tool, $Tree, [scriptblock]$Copy) {
    $seconds = @()
    for ($run = 0; $run -lt $Runs; $run++) {
        $out = Join-Path $target "$($Tree.Name)-$run"
        if (Test-Path -LiteralPath $out) { throw "Output already exists at $out" }
        $watch = [Diagnostics.Stopwatch]::StartNew()
        & $Copy $Tree.Path $out
        $watch.Stop()
        $seconds += $watch.Elapsed.TotalSeconds
        $copied = @(Get-ChildItem -LiteralPath $out -Recurse -File).Count
        if ($copied -ne $Tree.Files) { throw "$Tool copied $copied of $($Tree.Files) files of $($Tree.Name)" }
        Remove-Item -LiteralPath $out -Recurse -Force
    }
    $median = [math]::Max((Get-Median $seconds), 0.000001)
    return [pscustomobject]@{
        Case = $Tree.Name; Tool = $Tool; Files = $Tree.Files; MiB = $Tree.Bytes / 1MB; Seconds = $median
        Runs = ($seconds | ForEach-Object { $_.ToString('0.000') }) -join ', '
        FilesPerSecond = $Tree.Files / $median; MiBPerSecond = $Tree.Bytes / 1MB / $median
    }
}

function Invoke-Robocopy([string]$From, [string]$To, [string[]]$More) {
    & robocopy $From $To /E /MT:8 /NFL /NDL /NJH /NJS /NP /R:0 /W:0 @More | Out-Null
    # Robocopy's codes below 8 say what was copied; 8 and above are failures.
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with code $LASTEXITCODE copying $From" }
}

# Runs a program and returns everything it printed, as lines. Windows PowerShell turns a program's error output
# into errors, and with "Stop" the first such line would end the script: cargo prints its progress there.
function Invoke-Captured([scriptblock]$Command) {
    $ErrorActionPreference = 'Continue'
    return & $Command 2>&1 | ForEach-Object { "$_" }
}

# SumaFile's benchmark: the program, or cargo inside the repository. Returns its lines, or nothing.
function Invoke-Benchmark {
    $program = $Benchmark
    if (-not $program) {
        $beside = Join-Path $PSScriptRoot 'sumafile-transfer-benchmark.exe'
        if (Test-Path -LiteralPath $beside) { $program = $beside }
    }
    $saved = @{}
    foreach ($name in 'SUMAFILE_BENCH_ROOT', 'SUMAFILE_BENCH_DST_ROOT', 'SUMAFILE_BENCH_RUNS', 'SUMAFILE_BENCH_SMALL_FILES', 'SUMAFILE_BENCH_MEDIUM_FILES', 'SUMAFILE_BENCH_LARGE_MIB', 'SUMAFILE_BENCH_CLEANUP', 'SIMPLEFILE_APP_DATA_DIR', 'SIMPLEFILE_METADATA_DB') {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
    # Use the benchmark's independent database, even if the caller already uses SumaFile.
    $env:SIMPLEFILE_APP_DATA_DIR = $null
    $env:SIMPLEFILE_METADATA_DB = $null
    $env:SUMAFILE_BENCH_CLEANUP = $(if ($MoveCleanup) { '1' } else { '0' })
    $env:SUMAFILE_BENCH_DST_ROOT = $null
    $env:SUMAFILE_BENCH_ROOT = $work
    if ($Destination -ne $Source) { $env:SUMAFILE_BENCH_DST_ROOT = $target }
    $env:SUMAFILE_BENCH_RUNS = "$Runs"
    $env:SUMAFILE_BENCH_SMALL_FILES = "$SmallFiles"
    $env:SUMAFILE_BENCH_MEDIUM_FILES = "$MediumFiles"
    $env:SUMAFILE_BENCH_LARGE_MIB = "$LargeMiB"
    try {
        if ($program) {
            if (-not (Test-Path -LiteralPath $program)) { throw "The benchmark program is not there: $program" }
            Write-Host "Running SumaFile's benchmark ($program). This takes a few minutes."
            $lines = Invoke-Captured { & $program '--ignored' '--nocapture' 'transfer_benchmark' }
            if ($LASTEXITCODE -ne 0) { throw "The benchmark failed (exit code $LASTEXITCODE):`n$($lines -join "`n")" }
            return $lines
        }
        $repository = Split-Path -Parent $PSScriptRoot
        $hasCargo = [bool](Get-Command cargo -ErrorAction SilentlyContinue)
        if ($hasCargo -and (Test-Path -LiteralPath (Join-Path $repository 'Cargo.toml'))) {
            Write-Host "Building and running SumaFile's benchmark with cargo. The first build takes several minutes."
            Push-Location -LiteralPath $repository
            try {
                $lines = Invoke-Captured { & cargo test --locked -p simplefile-service --release -- --ignored --nocapture transfer_benchmark }
                if ($LASTEXITCODE -ne 0) { throw "The benchmark failed (exit code $LASTEXITCODE):`n$($lines -join "`n")" }
                return $lines
            } finally {
                Pop-Location
            }
        }
        Write-Warning ("SumaFile's own numbers are left out: no benchmark program was given or found beside this script, " +
            "and this is not the repository with cargo installed. Get sumafile-transfer-benchmark.exe from the " +
            "'Transfer benchmark kit' workflow and pass it with -Benchmark.")
        return @()
    } finally {
        foreach ($name in $saved.Keys) {
            if ($null -eq $saved[$name]) { Remove-Item -Path "Env:$name" -ErrorAction SilentlyContinue }
            else { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
        }
    }
}

$from = Get-DriveFacts $Source
$to = Get-DriveFacts $Destination
$sameDrive = $from.Root -eq $to.Root
# The largest case and a copy of it, the benchmark's own trees, and room to spare.
$treesMiB = [long]$LargeMiB + [long]$MediumFiles * 3 + 124
$needSource = $treesMiB * 1MB * $(if ($sameDrive) { 2 } else { 1 }) + 512MB
$needDestination = $treesMiB * 1MB + 512MB
if ($null -ne $from.FreeBytes -and $from.FreeBytes -lt $needSource) {
    throw ("There is not enough free space on {0}: {1:N1} GiB free, {2:N1} GiB needed. Use -LargeMiB for a smaller large file." -f $from.Root, ($from.FreeBytes / 1GB), ($needSource / 1GB))
}
if (-not $sameDrive -and $null -ne $to.FreeBytes -and $to.FreeBytes -lt $needDestination) {
    throw ("There is not enough free space on {0}: {1:N1} GiB free, {2:N1} GiB needed. Use -LargeMiB for a smaller large file." -f $to.Root, ($to.FreeBytes / 1GB), ($needDestination / 1GB))
}

$results = @()
$benchmarkOutput = @()
try {
    # The Rust process may keep its metadata database open until it exits.
    # Own its parent so that a completed run leaves no database behind.
    New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
    $workCreated = $true
    New-Item -ItemType Directory -Path $target -ErrorAction Stop | Out-Null
    $targetCreated = $true
    $benchmarkOutput = @(Invoke-Benchmark)
    foreach ($line in $benchmarkOutput) {
        $found = [regex]::Match($line, $benchmarkLine)
        if (-not $found.Success) { continue }
        $case = $found.Groups[1].Value
        $tool = "SumaFile, flush $($found.Groups[2].Value)"
        # The large file once more with "Bypass the Windows cache for large files" on: rows beside robocopy /J.
        $noCache = '-no-cache'
        if ($case.EndsWith($noCache)) {
            $case = $case.Substring(0, $case.Length - $noCache.Length)
            $tool += ', no Windows cache'
        }
        # And once more with a checkpoint for every 64 MiB, which is what lets a large file go on where it stopped.
        $checkpoints = '-checkpoints'
        if ($case.EndsWith($checkpoints)) {
            $case = $case.Substring(0, $case.Length - $checkpoints.Length)
            $tool += ', a checkpoint every 64 MiB'
        }
        $results += [pscustomobject]@{
            Case = $case; Tool = $tool
            Files = [int]$found.Groups[3].Value; MiB = [double]$found.Groups[4].Value
            Seconds = [double]$found.Groups[5].Value; Runs = $found.Groups[6].Value
            FilesPerSecond = [double]$found.Groups[7].Value; MiBPerSecond = [double]$found.Groups[8].Value
        }
    }

    $block = New-Object byte[] (4MB)
    (New-Object Random (20261202)).NextBytes($block)
    foreach ($name in 'small-one-folder', 'small-300-folders', 'medium-files', 'one-large-file') {
        Write-Host "Copying $name with robocopy and Copy-Item."
        $tree = New-Tree $name $work $block
        $results += Measure-Copy 'robocopy /MT:8' $tree { param($From, $To) Invoke-Robocopy $From $To @() }
        if ($name -eq 'one-large-file') {
            # /J copies without the Windows cache, as SumaFile can for large files.
            $results += Measure-Copy 'robocopy /MT:8 /J (no Windows cache)' $tree { param($From, $To) Invoke-Robocopy $From $To @('/J') }
        }
        $results += Measure-Copy 'Copy-Item (the copy function of Windows)' $tree {
            param($From, $To)
            Copy-Item -LiteralPath $From -Destination $To -Recurse -Force
        }
        Remove-Item -LiteralPath $tree.Path -Recurse -Force
    }
} finally {
    if ($workCreated -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
    if ($targetCreated -and (Test-Path -LiteralPath $target)) { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue }
}

$text = @()
$text += '# SumaFile transfer measurement'
$text += ''
$text += "Measured $(Get-Date -Format 'yyyy-MM-dd HH:mm') on $env:COMPUTERNAME ($((Get-CimInstance Win32_OperatingSystem).Caption), $((Get-CimInstance Win32_Processor | Select-Object -First 1).Name))."
$text += "Each case was copied $(if ($Runs -eq 1) { 'once' } else { "$Runs times" }); the median is shown."
$text += ''
$text += '| | Folder | File system | Drive | Attached by | Free |'
$text += '| --- | --- | --- | --- | --- | --- |'
foreach ($pair in @(@('From', $from), @('To', $to))) {
    $facts = $pair[1]
    $free = if ($null -eq $facts.FreeBytes) { 'unknown' } else { '{0:N1} GiB' -f ($facts.FreeBytes / 1GB) }
    $text += "| $($pair[0]) | ``$($facts.Path)`` | $($facts.FileSystem) | $($facts.Kind) | $($facts.Bus) | $free |"
}
foreach ($case in ($results | Select-Object -ExpandProperty Case -Unique)) {
    $rows = @($results | Where-Object { $_.Case -eq $case })
    $text += ''
    $text += "## $case"
    $text += ''
    $text += "$($rows[0].Files) $(if ($rows[0].Files -eq 1) { 'file' } else { 'files' }), $($rows[0].MiB.ToString('N1')) MiB."
    $text += ''
    $text += '| Copied by | Seconds | Files per second | MiB per second | Every run (s) |'
    $text += '| --- | ---: | ---: | ---: | --- |'
    foreach ($row in $rows) {
        $text += "| $($row.Tool) | $($row.Seconds.ToString('N3')) | $($row.FilesPerSecond.ToString('N0')) | $($row.MiBPerSecond.ToString('N1')) | $($row.Runs) |"
    }
}
$text += ''
$cleanup = @($benchmarkOutput | Where-Object { $_ -match '^Move cleanup ' })
if ($cleanup.Count) {
    $text += '## Skipped files in a move'
    $text += ''
    $text += $cleanup
    $text += ''
    $text += 'The first time measures the last folder pass with all files skipped. The second measures finding skipped files across 8,000 selected roots. Both exclude fixture creation.'
    $text += ''
}
$text += '## How to read this'
$text += ''
$text += '* "SumaFile, flush off" is the default. "SumaFile, flush on" is "Flush to disk before finishing each file"'
$text += '  turned on: each file is written to the disk before it gets its name. Robocopy and Copy-Item do not do that,'
$text += '  so compare them with "SumaFile, flush off".'
$text += '* The files had just been written, so reading them came mostly from memory: the numbers say more about writing'
$text += '  to the destination than about reading the source.'
$text += '* "no Windows cache" is SumaFile with "Bypass the Windows cache for large files" on, and robocopy with /J. The'
$text += '  setting is off by default. Such a copy reads the large file from the drive, while the rows above it read it'
$text += '  from memory, where it still was. So compare "SumaFile, no Windows cache" with "robocopy /J", which reads the'
$text += '  same way, and the two ordinary rows with each other. A file that was not just written is read from the drive'
$text += '  either way, and the ordinary copy is then slower than its row here.'
$text += '* "a checkpoint every 64 MiB" is the large file copied the way that lets it go on where it stopped: for every'
$text += '  64 MiB the file is flushed and a line is written beside it. SumaFile takes such a checkpoint only when 15'
$text += '  seconds have passed as well, so this row is the most they can cost; the row above it took none. Such a file'
$text += '  is also flushed between two checkpoints, a step at a time, so that no flush has much to write. SumaFile does'
$text += '  that for every file of 64 MiB or more, and the rows without a checkpoint leave those flushes out: a large file'
$text += '  copied with the default settings costs what the "flush off" row with checkpoints says, less the lines of the'
$text += '  checkpoints it did not take. Compare the two "flush on" rows, and the two "flush off" rows.'
$text += '* The cases with only SumaFile rows (a folder for every file, skipping, a move that merges) have no robocopy or'
$text += '  Copy-Item counterpart here.'
if ($benchmarkOutput.Count -gt 0) {
    $text += ''
    $text += '## What the benchmark printed'
    $text += ''
    $text += '```'
    $text += @($benchmarkOutput | Where-Object { $_ -match '^SumaFile transfer benchmark|flush (on|off)' })
    $text += '```'
}
Set-Content -LiteralPath $Report -Value $text -Encoding UTF8
Write-Host "The report is at $Report"
