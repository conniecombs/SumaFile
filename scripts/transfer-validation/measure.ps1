#Requires -Version 7
# Capture process lifetime counters while the process handle is still open.
param([Parameter(Mandatory)][string]$Program)
$ErrorActionPreference = 'Stop'
$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $Program
$start.UseShellExecute = $false
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.Arguments = '--ignored --nocapture --exact progress::bench::paired_hardware_copy'
$p = [Diagnostics.Process]::Start($start)
try {
    $stdout = $p.StandardOutput.ReadToEndAsync()
    $stderr = $p.StandardError.ReadToEndAsync()
    $cpu = 0.0
    $peak = 0L
    $threads = 0
    $handles = 0
    $deadline = [DateTime]::UtcNow.AddMinutes(25)
    while (-not $p.WaitForExit(25)) {
        if ([DateTime]::UtcNow -gt $deadline) { $p.Kill($true); throw 'Benchmark timed out' }
        try {
            $p.Refresh()
            $cpu = $p.TotalProcessorTime.TotalSeconds
            $peak = [Math]::Max($peak,$p.PeakWorkingSet64)
            $threads = [Math]::Max($threads,$p.Threads.Count)
            $handles = [Math]::Max($handles,$p.HandleCount)
        } catch { if (-not $p.HasExited) { throw } }
    }
    $text = $stdout.GetAwaiter().GetResult()
    $errors = $stderr.GetAwaiter().GetResult()
    if ($p.ExitCode -ne 0 -or $text -notmatch '1 passed; 0 failed') { throw "Benchmark failed $text $errors" }
    $total = $p.TotalProcessorTime.TotalSeconds
    if ($null -ne $total) { $cpu = $total }
    [ordered]@{
        text=$text; cpuSeconds=$cpu
        peakWorkingSetBytes=$peak; peakThreads=$threads; peakHandles=$handles
    } | ConvertTo-Json -Compress
} finally { $p.Dispose() }
