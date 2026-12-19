#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Destination,
    [ValidateSet('copy','move')][string]$Operation = 'copy',
    [ValidateSet('cold','retained')][string]$Learning = 'cold',
    [ValidateRange(1,31)][int]$Runs = 7,
    [ValidateRange(1,100000)][int]$SmallFiles = 3000,
    [ValidateRange(1,100000)][int]$MediumFiles = 300,
    [ValidateRange(1,65536)][int]$LargeMiB = 1024,
    [switch]$NativeTrials,
    [ValidateSet('small-one-folder','small-selected-files','small-300-folders','medium-files','one-large-file','sparse-file','empty-files','deep-tree','mixed-files','named-streams','merge-unchanged','merge-changed','competing-jobs')]
    [string[]]$Cases = @('small-one-folder','small-300-folders','medium-files','one-large-file'),
    [ValidateRange(1,32)][int[]]$FilesAtOnce = @(),
    [ValidateRange(64,65536)][int[]]$BufferKiB = @(4096),
    [int]$Seed = 20261210,
    [string]$NasDescription = '',
    [string]$Benchmark = (Join-Path $PSScriptRoot 'sumafile-transfer-benchmark.exe'),
    [string]$Report = "sumafile-paired-$([guid]::NewGuid()).json"
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'transfer-benchmark-corpus.ps1')
if (Test-Path -LiteralPath $Report) { throw "Choose a new report filename: $Report" }
$program = (Resolve-Path -LiteralPath $Benchmark).ProviderPath
$roots = @($Source, $Destination) | ForEach-Object {
    if (-not (Test-Path -LiteralPath $_ -PathType Container)) { throw "Missing test root: $_" }
    (Resolve-Path -LiteralPath $_).ProviderPath
}
# Compare the same corpus at every writer. Hashing and rebuilding moved inputs are outside the timer.
function Get-Manifest([string]$Root) {
    @(Get-ChildItem -LiteralPath $Root -Force -Recurse | ForEach-Object {
        $name = $_.FullName.Substring($Root.Length + 1)
        if ($_.PSIsContainer) { "D|$name" }
        else {
            $path = $_.FullName
            "F|$name|$($_.Length)|$((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)"
            if ((Split-Path -Leaf $Root) -eq 'named-streams') {
                foreach ($stream in @(Get-Item -LiteralPath $path -Stream * -ErrorAction Stop)) {
                    if ($stream.Stream -eq ':$DATA') { continue }
                    $handle = [IO.File]::OpenRead($path + ':' + $stream.Stream)
                    try { "S|$name|$($stream.Stream)|$((Get-FileHash -InputStream $handle -Algorithm SHA256).Hash)" }
                    finally { $handle.Dispose() }
                }
            }
        }
    } | Sort-Object)
}
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class SumaFileBenchmarkAllocation {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern uint GetCompressedFileSizeW(string name, out uint high);
    public static long Bytes(string name) {
        uint high;
        uint low = GetCompressedFileSizeW(name, out high);
        return low == uint.MaxValue && Marshal.GetLastWin32Error() != 0 ? -1 : (long)(((ulong)high << 32) | low);
    }
}
public static class SumaFileBenchmarkDisk {
    public static void FlushTree(string root) {
        foreach (string file in System.IO.Directory.EnumerateFiles(root, "*", System.IO.SearchOption.AllDirectories)) {
            if ((System.IO.File.GetAttributes(file) & System.IO.FileAttributes.ReadOnly) != 0) { continue; }
            using (System.IO.FileStream stream = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete)) {
                stream.Flush(true);
            }
        }
    }
}
'@
# A merge starts with the same relative names and times at each writer. One in ten
# files in the changed case has an older timestamp and different bytes and length.
function New-MergeSeed([string]$InputPath, [string]$SeedPath, [bool]$Changed) {
    New-Item -ItemType Directory -Path $SeedPath -ErrorAction Stop | Out-Null
    foreach ($file in [IO.Directory]::EnumerateFiles($InputPath)) {
        $name = [IO.Path]::GetFileName($file)
        $existing = Join-Path $SeedPath $name
        if ($Changed -and $name -match '^file-\d*0\.bin$') {
            [IO.File]::WriteAllBytes($existing, [byte[]](7,8,9))
            [IO.File]::SetLastWriteTimeUtc($existing, [datetime]::new(2010,1,1,0,0,0,[DateTimeKind]::Utc))
        } else {
            [IO.File]::Copy($file, $existing)
            [IO.File]::SetLastWriteTimeUtc($existing, [IO.File]::GetLastWriteTimeUtc($file))
        }
    }
}
function Get-NetworkBytes {
    try {
        $stats = @(Get-NetAdapterStatistics -ErrorAction Stop)
        [long]($stats | Measure-Object ReceivedBytes -Sum).Sum + [long]($stats | Measure-Object SentBytes -Sum).Sum
    } catch { $null }
}
function Invoke-Run([string]$Writer, [string]$InputPath, [string]$OutputPath, [string]$AppData, [string]$SeedPath) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    if ($Writer -eq 'Robocopy') {
        $info.FileName = 'robocopy.exe'
        $leaf = Split-Path -Leaf $InputPath
        $targetTree = Join-Path $OutputPath $leaf
        $info.Arguments = '"{0}" "{1}" /E /COPY:DAT /DCOPY:DAT /MT:8 /R:0 /W:0 /NP /NFL /NDL /NJH /NJS' -f $InputPath,$targetTree
        if ($Operation -eq 'move') {
            $info.Arguments += ' /MOVE'
            # The seeds were written after their sources: same size and modification time, a later change time.
            # Without /IM robocopy skips them as Modified, and /MOVE then leaves their sources.
            if ($SeedPath) { $info.Arguments += ' /IS /IT /IM' }
        }
        if ($SeedPath) {
            New-Item -ItemType Directory -Path $OutputPath -ErrorAction Stop | Out-Null
            [IO.Directory]::Move($SeedPath, $targetTree)
        }
    } else {
        $info.FileName = $program
        $info.Arguments = '--ignored --nocapture paired_hardware_copy'
        $info.EnvironmentVariables['SUMAFILE_PAIR_SOURCE'] = $InputPath
        $info.EnvironmentVariables['SUMAFILE_PAIR_DESTINATION'] = $OutputPath
        $info.EnvironmentVariables['SUMAFILE_PAIR_WRITER'] = $Writer
        $info.EnvironmentVariables.Remove('SUMAFILE_PAIR_FLUSH')
        if ($Writer -eq 'SumaFile flush off') {
            $info.EnvironmentVariables['SUMAFILE_PAIR_WRITER'] = 'SumaFile'
            $info.EnvironmentVariables['SUMAFILE_PAIR_FLUSH'] = 'off'
        }
        if ($SeedPath) { $info.EnvironmentVariables['SUMAFILE_PAIR_SEED'] = $SeedPath }
        else { $info.EnvironmentVariables.Remove('SUMAFILE_PAIR_SEED') }
        if ($Writer -match '^SumaFile tuning (\d+) files (\d+) KiB$') {
            $info.EnvironmentVariables['SUMAFILE_PAIR_WRITER'] = 'SumaFile'
            $info.EnvironmentVariables['SUMAFILE_PAIR_CONCURRENCY'] = $Matches[1]
            $info.EnvironmentVariables['SUMAFILE_PAIR_BUFFER_KIB'] = $Matches[2]
        }
        $info.EnvironmentVariables['SUMAFILE_PAIR_OPERATION'] = $Operation
        $info.EnvironmentVariables['SIMPLEFILE_APP_DATA_DIR'] = $AppData
        # The database is named: SumaFile otherwise takes the first folder that already holds one, which on a PC with
        # SumaFile installed is the app's own.
        $info.EnvironmentVariables['SIMPLEFILE_METADATA_DB'] = Join-Path $AppData 'metadata.db'
    }
    $netBefore = Get-NetworkBytes
    $time = [Diagnostics.Stopwatch]::StartNew()
    $child = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        $child.WaitForExit()
        $time.Stop()
        $log = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        $netAfter = Get-NetworkBytes
        if ($child.ExitCode -lt 0 -or $child.ExitCode -gt $(if ($Writer -eq 'Robocopy') { 7 } else { 0 })) { throw "$Writer failed ($($child.ExitCode)): $log" }
        $engineSeconds = $null
        $firstProgress = $null
        $firstDispatch = $null
        $firstPublication = $null
        $planningProbes = $null
        $phaseNs = [ordered]@{}
        $shellItems = $null
        $serverBytes = $null
        $resumedBytes = $null
        $route = $null
        if ($Writer -ne 'Robocopy') {
            if ($log -notmatch 'SUMAFILE_PAIR_SECONDS ([\d.]+)') { throw "Missing completed transfer measurement: $log" }
            $engineSeconds = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
            foreach ($entry in [regex]::Matches($log, '(?m)^SUMAFILE_PHASE_NS ([a-z]+) (\d+)')) {
                $phaseNs[$entry.Groups[1].Value] = [long]$entry.Groups[2].Value
            }
            if ($Writer.StartsWith('SumaFile')) {
                if ($log -match '(?m)^SUMAFILE_SERVER_BYTES (\d+)') { $serverBytes = [long]$Matches[1] }
                if ($log -match '(?m)^SUMAFILE_RESUMED_BYTES (\d+)') { $resumedBytes = [long]$Matches[1] }
            }
            if ($log -match '(?m)^SUMAFILE_SHELL_ITEMS (\d+)') { $shellItems = [long]$Matches[1] }
            if ($log -match '(?m)^SUMAFILE_NATIVE_(ROUTE|FALLBACK) ([^\r\n]+)') { $route = $Matches[1] + ' ' + $Matches[2] }
            if ($Writer.StartsWith('SumaFile')) {
                if ($log -notmatch 'SUMAFILE_PLANNING_PROBES (\d+)') { throw "Rebuild the benchmark program to use report version 2." }
                $planningProbes = [long]$Matches[1]
                if ($log -match 'SUMAFILE_FIRST_PROGRESS_SECONDS ([\d.]+)') { $firstProgress = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture) }
                if ($log -match 'SUMAFILE_FIRST_DISPATCH_SECONDS ([\d.]+)') { $firstDispatch = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture) }
                if ($log -match 'SUMAFILE_FIRST_PUBLICATION_SECONDS ([\d.]+)') { $firstPublication = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture) }
            }
        }
        [ordered]@{ writer=$Writer; shellCompletedItems=$shellItems; serverCopyBytes=$serverBytes; checkpointPrefixBytes=$resumedBytes; nativeRoute=$route; measuredPhaseNanoseconds=$phaseNs; commandSeconds=$time.Elapsed.TotalSeconds; engineSeconds=$engineSeconds
            firstCompletedProgressSeconds=$firstProgress; firstDispatchSeconds=$firstDispatch; firstFilePublicationSeconds=$firstPublication
            planningSourceProbes=$planningProbes; cpuSeconds=$child.TotalProcessorTime.TotalSeconds; peakWorkingSetBytes=$child.PeakWorkingSet64
            machineNetworkBytes=$(if ($null -ne $netBefore -and $null -ne $netAfter) { $netAfter - $netBefore }) }
    } finally { $child.Dispose() }
}
# What is not like-for-like between the writers, for the report and the console.
function Get-ComparisonNotes([string]$Operation, [string[]]$Cases, [bool]$SameDrive) {
    $notes = New-Object Collections.ArrayList
    [void]$notes.Add('SumaFile and Explorer run inside the benchmark program, the file service''s test program built with --release; a SumaFile run includes the check before a transfer starts, and every run includes starting its program.')
    [void]$notes.Add('Every writer reads a source that was just written, flushed and hashed, so these are warm-cache timings at the source.')
    [void]$notes.Add('Each source tree is flushed before the timer starts and each output tree after it stops, outside the timer.')
    if ($Operation -eq 'copy') {
        [void]$notes.Add('The "SumaFile" row has "Flush to disk before finishing each file" on and flushes every file before it gets its name; robocopy and Explorer do not. Compare them with "SumaFile flush off", which is SumaFile with its default settings.')
    } else {
        [void]$notes.Add('A SumaFile move flushes every file before deleting its source, whatever the flush setting; robocopy and Explorer do not, and no SumaFile move row leaves the flush out.')
        if ($SameDrive) { [void]$notes.Add('Source and destination share a drive root: SumaFile and Explorer move a folder by renaming it, robocopy copies and deletes every file.') }
    }
    if ($Cases -contains 'merge-unchanged' -or $Cases -contains 'merge-changed') {
        if ($Operation -eq 'copy') {
            [void]$notes.Add('Merge copies do different work: Explorer replaces every file that is there, SumaFile replaces only files whose size or time differ, robocopy copies only files whose size or times differ.')
        } else {
            [void]$notes.Add('Merge moves replace every file in all three writers (robocopy with /IS /IT /IM). A writer that leaves source files is counted in retainedSourceRuns and left out of the medians.')
        }
    }
    [void]$notes.Add('measuredPhaseNanoseconds add up the time of every thread and can exceed the run''s wall time. Read and write are timed only for a file larger than one buffer copied in one stream; checkpointPrefixBytes counts a retried file''s kept prefix on every try.')
    [void]$notes.Add('firstCompletedProgressSeconds includes skipped items. firstFilePublicationSeconds records an actual file publication. A folder rename publishes no individual file.')
    if ($Cases -contains 'small-selected-files') {
        [void]$notes.Add('small-selected-files uses a SumaFile request for individual files. The command builds the selection before the engine timer starts.')
    }
    [void]$notes.Add('The 5% and 10% thresholds in docs/development/TRANSFER_BENCHMARKS.md compare SumaFile with SumaFile on the same drives, not SumaFile with robocopy or Explorer.')
    [void]$notes.Add('A cold run creates SumaFile''s empty settings database inside its time.')
    return $notes
}
$id = [guid]::NewGuid().ToString('N')
$work = Join-Path $roots[0] "sumafile-input-$id"
$target = Join-Path $roots[1] "sumafile-output-$id"
# SumaFile's settings for these runs stay on this PC, as the app's do, and are never the app's own.
$state = Join-Path ([IO.Path]::GetTempPath()) "sumafile-paired-state-$id"
$random = New-Object Random $Seed
$block = New-Object byte[] (4MB)
(New-Object Random 20261202).NextBytes($block)
$results = New-Object Collections.ArrayList
$created = New-Object Collections.ArrayList
try {
    foreach ($folder in @($work,$target,$state)) {
        New-Item -ItemType Directory -Path $folder -ErrorAction Stop | Out-Null
        [void]$created.Add($folder)
    }
    $selected = @($Cases)
    if ($NativeTrials -and $Operation -eq 'copy' -and $selected -contains 'one-large-file' -and $selected -notcontains 'sparse-file') { $selected += 'sparse-file' }
    $sameDrive = [IO.Path]::GetPathRoot($roots[0]) -eq [IO.Path]::GetPathRoot($roots[1])
    $notes = @(Get-ComparisonNotes $Operation $selected $sameDrive)
    foreach ($case in $selected) {
        $tree = New-Tree $case $work $block; [SumaFileBenchmarkDisk]::FlushTree($tree.Path)
        $expected = @(Get-Manifest $tree.Path)
        $originalEntries = [Collections.Generic.HashSet[string]]::new([string[]]$expected, [StringComparer]::Ordinal)
        for ($pair=1; $pair -le $Runs; $pair++) {
            $writers = @('SumaFile','Explorer','Robocopy')
            if ($case -eq 'small-selected-files') { $writers = @('SumaFile') }
            if ($Operation -eq 'copy') { $writers += 'SumaFile flush off' }
            foreach ($count in $FilesAtOnce) {
                foreach ($kib in $BufferKiB) { $writers += "SumaFile tuning $count files $kib KiB" }
            }
            if ($case -eq 'competing-jobs') { $writers += 'SumaFile concurrent' }
            if ($NativeTrials -and $Operation -eq 'copy') {
                if ($case -eq 'one-large-file') { $writers += 'SumaFile clone','CopyFile2' }
                if ($case -eq 'sparse-file') { $writers += 'SumaFile sparse','CopyFile2' }
            }
            for ($i=$writers.Count-1; $i -gt 0; $i--) {
                $j=$random.Next($i+1)
                $writers[$i],$writers[$j]=$writers[$j],$writers[$i]
            }
            foreach ($writer in $writers) {
                if (-not (Test-Path -LiteralPath $tree.Path)) { $tree = New-Tree $case $work $block; [SumaFileBenchmarkDisk]::FlushTree($tree.Path) }
                $out = Join-Path $target "$case-$pair-$writer"
                $appData = Join-Path $state $(if ($Learning -eq 'retained') { 'learned' } else { "learning-$case-$pair-$writer" })
                $seedPath = ''
                if ($case -in 'merge-unchanged','merge-changed') {
                    $seedPath = Join-Path $target "seed-$pair-$writer"
                    New-MergeSeed $tree.Path $seedPath ($case -eq 'merge-changed')
                    [SumaFileBenchmarkDisk]::FlushTree($seedPath)
                }
                $row = Invoke-Run $writer $tree.Path $out $appData $seedPath
                # Outside the timer: what the writer left for Windows to write later is written now, not during the next run.
                [SumaFileBenchmarkDisk]::FlushTree($out)
                $actual = Get-Manifest (Join-Path $out $case)
                if (Compare-Object $expected $actual -CaseSensitive) { throw "$case pair $pair $writer produced different files or contents" }
                if ($Operation -eq 'copy' -and (Compare-Object $expected (Get-Manifest $tree.Path) -CaseSensitive)) { throw "$writer changed its copy source" }
                $row['sourceRetired'] = $null
                if ($Operation -eq 'move') {
                    $row['sourceRetired'] = -not (Test-Path -LiteralPath $tree.Path)
                    if (-not $row.sourceRetired) {
                        if ($writer -notin 'Explorer','Robocopy' -or -not $seedPath) {
                            throw "$case pair $pair $writer left the move source behind"
                        }
                        $remaining = @(Get-Manifest $tree.Path)
                        foreach ($entry in $remaining) {
                            if (-not $originalEntries.Contains($entry)) { throw "$case pair $pair $writer changed the retained source: $entry" }
                        }
                        $row['retainedSourceManifest'] = $remaining
                        Write-Warning "$case pair $pair $writer left its source folder with $($remaining.Count) entries. Its time is excluded from completed-move results."
                        Remove-Item -LiteralPath $tree.Path -Recurse -Force
                    }
                }
                if ($case -in 'sparse-file','one-large-file') {
                    $copiedFile = @(Get-ChildItem -LiteralPath (Join-Path $out $case) -File)[0]
                    $row['destinationAllocatedBytes'] = [SumaFileBenchmarkAllocation]::Bytes($copiedFile.FullName)
                }
                $row['case']=$case
                $row['pair']=$pair
                $row['logicalBytes']=$tree.Bytes
                [void]$results.Add([pscustomobject]$row)
                Remove-Item -LiteralPath $out -Recurse -Force
            }
        }
        if (Test-Path -LiteralPath $tree.Path) { Remove-Item -LiteralPath $tree.Path -Recurse -Force }
    }
    $summary = foreach ($group in ($results | Group-Object -Property 'case','writer')) {
        $eligible = @($group.Group | Where-Object { $_.sourceRetired -ne $false })
        $values = @($eligible | ForEach-Object commandSeconds | Sort-Object)
        [ordered]@{ case=$group.Group[0].case; writer=$group.Group[0].writer
            completedRuns=$values.Count; retainedSourceRuns=$group.Count-$values.Count
            medianSeconds=$(if ($values.Count) { ($values[[int][math]::Floor(($values.Count-1)/2)] + $values[[int][math]::Floor($values.Count/2)])/2 })
            p95Seconds=$(if ($values.Count) { $values[[int][math]::Ceiling(0.95*$values.Count)-1] }) }
    }
    $smb = try { @(Get-SmbConnection -ErrorAction Stop | Select-Object ServerName,ShareName,Dialect,Signed,Encrypted) } catch { @() }
    [ordered]@{ reportVersion=2; source=$roots[0]; destination=$roots[1]; operation=$Operation; learning=$Learning; orderSeed=$Seed
        adapters=@(Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object Status -eq 'Up' | Select-Object Name,LinkSpeed); os=[Environment]::OSVersion.Version.ToString(); nasDescription=$NasDescription; smb=$smb
        volumes=$(try { @(Get-Volume -ErrorAction Stop | Select-Object DriveLetter,FileSystem,Size,SizeRemaining) } catch { @() })
        disks=$(try { @(Get-PhysicalDisk -ErrorAction Stop | Select-Object FriendlyName,MediaType,BusType,Size) } catch { @() })
        defenderRealTimeProtection=$(try { (Get-MpComputerStatus -ErrorAction Stop).RealTimeProtectionEnabled } catch { $null })
        binarySHA256=(Get-FileHash -LiteralPath $program).Hash; comparison=$notes; summary=$summary; runs=$results } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $Report -Encoding UTF8
    $retained = @($results | Where-Object { $_.sourceRetired -eq $false }).Count
    Write-Host "Verified $($results.Count) destination manifests; $retained runs retained a move source. Report: $Report"
    foreach ($note in $notes) { Write-Host "Note: $note" }
} finally {
    foreach ($folder in $created) { Remove-Item -LiteralPath $folder -Recurse -Force }
}
