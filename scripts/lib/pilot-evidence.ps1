# Used only by the offline test runner. These records cannot authorize a release.
function Get-PilotInputs {
    $head = git rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the local source revision.' }
    $paths = @(git -c core.quotepath=false diff --name-only --no-ext-diff HEAD --)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify changed sources.' }
    $paths += @(git -c core.quotepath=false ls-files --others --exclude-standard)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify new sources.' }
    $changes = @(foreach ($path in ($paths | Sort-Object -CaseSensitive -Unique)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            [ordered]@{ path=$path; sha256=$null }
            continue
        }
        $item = Get-Item -LiteralPath $path -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked source input.' }
        [ordered]@{ path=$path; sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    })
    [ordered]@{ head=$head; changes=$changes }
}

function Get-PilotBinaries([string] $Stage) {
    foreach ($file in Get-ChildItem -LiteralPath $Stage -Recurse -File -Force | Sort-Object FullName) {
        $name = [IO.Path]::GetRelativePath($Stage, $file.FullName)
        # Only the disposable desktop transfer profile lives under the build.
        if ($name -match '^smoke-[0-9a-f]{32}\\') { continue }
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked build input $name" }
        [ordered]@{ path=$name; bytes=$file.Length; sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    }
}

function Write-PilotEvidence([string] $Stage, [string] $Results, $Inputs, $Binaries, $Modes) {
    $current = Get-PilotInputs
    if (($current | ConvertTo-Json -Depth 6 -Compress) -cne ($Inputs | ConvertTo-Json -Depth 6 -Compress)) {
        throw 'Source inputs changed during qualification. Keep the logs and rebuild before comparing results.'
    }
    # Keep reports with the test log and compare every other staged file.
    $names = @('delta-measurements.json','delta-apphost.json')
    if ($Modes.desktopSmoke) {
        $menu = @(Get-ChildItem -LiteralPath $Stage -File | Where-Object Name -Match '^menu-[0-9a-f]{32}\.json$')
        if ($menu.Count -ne 1) { throw 'Expected one classic menu report.' }
        $names += $menu[0].Name
    }
    foreach ($name in $names) {
        $item = Get-Item -LiteralPath (Join-Path $Stage $name)
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked test output $name" }
        [IO.File]::Move($item.FullName, (Join-Path $Results $name))
    }
    $after = @(Get-PilotBinaries $Stage)
    if (($after | ConvertTo-Json -Compress) -cne ($Binaries | ConvertTo-Json -Compress)) {
        throw 'The tested build changed during qualification.'
    }
    [xml]$trx = Get-Content -LiteralPath (Join-Path $Results 'pilot.trx') -Raw
    $counts = $trx.TestRun.ResultSummary.Counters
    if ([int]$counts.passed -le 0 -or [int]$counts.failed -gt 0) { throw 'Missing or unsuccessful pilot tests.' }
    $reports = @(foreach ($name in 'delta-measurements.json','delta-apphost.json') {
        $report = Get-Content -LiteralPath (Join-Path $Results $name) -Raw | ConvertFrom-Json
        $observed = @($report.samples | ForEach-Object { "$($_.copying)-$($_.delivery.Kind)" } | Sort-Object)
        if (($observed -join ',') -ne 'False-delta,False-full,False-whole,True-delta,True-full,True-whole') {
            throw "Incomplete comparison $name"
        }
        $report
    })
    $record = [ordered]@{
        schema=1; scope='Local test fixtures only'; releaseQualified=$false
        utc=[DateTime]::UtcNow.ToString('o'); source=$Inputs; modes=$Modes; files=$Binaries
        windows=[Environment]::OSVersion.VersionString; architecture=[Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        storage=[IO.DriveInfo]::new([IO.Path]::GetPathRoot($Stage)).DriveFormat
        sdk=(dotnet --version); rust=(rustc --version)
        pilotTests=[ordered]@{total=[int]$counts.total; passed=[int]$counts.passed; failed=[int]$counts.failed; skipped=[int]$counts.notExecuted}
        comparisons=$reports
    }
    $path = Join-Path $Results 'pilot-evidence.json'
    $record | ConvertTo-Json -Depth 12 | Out-File -LiteralPath $path -Encoding utf8 -NoClobber
    Write-Host "Local fixture evidence saved in $path"
}
