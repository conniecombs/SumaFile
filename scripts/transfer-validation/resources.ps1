#Requires -Version 7
param([Parameter(Mandatory)][int]$EngineId)
$ErrorActionPreference = 'Stop'
$p = Get-Process -Id $EngineId
try {
    [ordered]@{ workingSetBytes=$p.WorkingSet64; privateBytes=$p.PrivateMemorySize64
        handles=$p.HandleCount; threads=$p.Threads.Count; cpuSeconds=$p.TotalProcessorTime.TotalSeconds
        peakWorkingSetBytes=$p.PeakWorkingSet64 } | ConvertTo-Json -Compress
} finally { $p.Dispose() }
