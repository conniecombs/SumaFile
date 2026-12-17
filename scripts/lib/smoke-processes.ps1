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
