# Resolve handles before closing the host. Other windows, even another instance
# in the same folder, own independent file services and plugin backends.
function Get-SumaFileSmokeChildren {
    param([System.Diagnostics.Process]$Parent, [string]$Root)
    if (-not $Parent -or $Parent.HasExited -or -not $Root) { return }
    $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $children = Get-CimInstance -ClassName Win32_Process -Filter "ParentProcessId = $($Parent.Id)"
    foreach ($child in $children) {
        if ($child.Name -notmatch '^(simplefile-service|sumafile-[a-z]+-backend)\.exe$') { continue }
        $candidate = Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
        if (-not $candidate -or $candidate.HasExited) { continue }
        if ($candidate.StartTime -lt $Parent.StartTime -or -not $candidate.Path -or
            $candidate.Path -ne $child.ExecutablePath -or
            -not $candidate.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
        try {
            [void]$candidate.Handle
            $candidate
        } catch { if (-not $candidate.HasExited) { throw } }
    }
}

function Stop-SumaFileSmokeChildren {
    param([System.Diagnostics.Process[]]$Children)
    foreach ($child in $Children) {
        try {
            if (-not $child.WaitForExit(3000)) {
                $child.Kill()
                if (-not $child.WaitForExit(5000)) { throw "Smoke helper $($child.Id) is still running." }
            }
        } catch { if (-not $child.HasExited) { throw } }
        finally { $child.Dispose() }
    }
}

# The package verifier removes its scratch profile even when launch fails.
# Report only process state and timing markers. Exception text, paths and
# plugin output in that profile do not belong in a release log.
function Get-SumaFileLaunchStatus {
    param([System.Diagnostics.Process]$Application, [string]$DataDirectory)
    $state = 'process not observed'
    if ($Application) {
        $state = 'process running'
        if ($Application.HasExited) {
            $state = 'process exited'
            try { $state += " with code $($Application.ExitCode)" } catch { } # May predate our handle.
        }
    }
    $stage = 'no timing marker'
    try {
        $log = Get-Item -LiteralPath (Join-Path $DataDirectory 'startup-timing.log') -ErrorAction Stop
        if (!$log.PSIsContainer -and !($log.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $log.Length -le 2MB) {
            foreach ($line in Get-Content -LiteralPath $log.FullName -Tail 64 -ErrorAction Stop) {
                if ($line -cmatch '^\[[0-9T:.+-]+\] ((?:MainWindow|BackendSession)\.[A-Za-z0-9.-]{1,96}) total_ms=[0-9]') {
                    $stage = $Matches[1]
                }
            }
        }
    } catch { } # An unavailable log must not hide the original failure.
    return "$state, $stage"
}
