# Used only by the offline test runner. These records cannot authorize a release.
. (Join-Path $PSScriptRoot 'pilot-scenarios.ps1')
. (Join-Path $PSScriptRoot 'qualification-source.ps1')

# Cargo and MSBuild both use modification times. A shared work root must
# not supply a newer build from a different checkout to this test host.
function Get-PilotBuildRoot([string] $WorkRoot, [string] $Checkout) {
    $path = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Checkout))
    $bytes = [Text.Encoding]::UTF8.GetBytes($path)
    $key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).Substring(0,16).ToLowerInvariant()
    Join-Path $WorkRoot "build-$key"
}

function Get-PilotInputs {
    $tree = Get-QualificationSource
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
    [ordered]@{ head=$tree.head; files=$tree.files; sha256=$tree.sha256; changes=$changes }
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

# The test host loads its own copies of these two libraries. In particular,
# recovery after a coordinator crash runs in a different process from the
# tests. Compare that launcher with the test host before opening any profile.
function Get-PilotTestHost([string] $Stage, [string] $TestDirectory) {
    $hashes = [ordered]@{}
    foreach ($name in 'SimpleFile.Tests.dll','SimpleFile.Core.dll','SimpleFile.Ipc.dll') {
        $hashes[$name] = Get-QualificationHash (Join-Path $TestDirectory $name)
        if ($name -ne 'SimpleFile.Tests.dll' -and
            (Get-QualificationHash (Join-Path $Stage $name)) -cne $hashes[$name]) {
            throw "Pilot launcher and test host differ for $name. Rebuild both from the same checkout."
        }
    }
    return $hashes
}

function Test-PilotDigest($Value) {
    return $Value -is [string] -and $Value -cmatch '\A[0-9a-f]{64}\z'
}

function Test-PilotCount($Value, [long] $Minimum = 0) {
    return ($Value -is [long] -or $Value -is [int]) -and $Value -ge $Minimum
}

function Test-PilotDuration($Value) {
    return (Test-PilotCount $Value) -or ($Value -is [double] -and [double]::IsFinite($Value) -and $Value -ge 0)
}

function Test-PilotWorkerUsage($Worker) {
    # The process may exit before Windows can supply its peak working set.
    return (Test-PilotDuration $Worker.CpuMs) -and
        $Worker.PSObject.Properties.Name -ccontains 'PeakWorkingSetBytes' -and
        ($null -eq $Worker.PeakWorkingSetBytes -or (Test-PilotCount $Worker.PeakWorkingSetBytes 1))
}

function Read-PilotFeedComparison([string] $Results) {
    $report = Get-Content -LiteralPath (Join-Path $Results 'feed-measurements.json') -Raw | ConvertFrom-Json
    $cases = @($report.samples | ForEach-Object { "$($_.baseline)-$($_.includeData)" } | Sort-Object)
    if ($report.version -ne 1 -or $report.unit -cne 'fixture response body bytes' -or
        ($cases -join ',') -cne '1-False,1-True,2-False,2-True,3-False,3-True') {
        throw 'Incomplete direct feed comparison.'
    }
    foreach ($sample in $report.samples) {
        if (!(Test-PilotDigest $sample.target) -or $sample.includeData -isnot [bool] -or
            !(Test-PilotCount $sample.baseline 1) -or !(Test-PilotCount $sample.selected 1) -or
            !(Test-PilotCount $sample.metadata 1) -or !(Test-PilotCount $sample.reused 1) -or
            !(Test-PilotCount $sample.fullBytes 1) -or !(Test-PilotCount $sample.directBytes 1) -or
            !(Test-PilotDuration $sample.directMs) -or !(Test-PilotDuration $sample.fullMs) -or
            $sample.reused -gt $sample.selected -or
            $sample.fullBytes -ne ($sample.selected + $sample.metadata) -or
            $sample.directBytes -ne ($sample.fullBytes - $sample.reused)) {
            throw 'Inconsistent direct feed measurements.'
        }
    }
    return $report
}

function Read-PilotBundleFeed([string] $Results) {
    foreach ($baseline in 1..4) {
        $path = Join-Path $Results "bundle-feed-$baseline.json"
        $row = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        $kind = if ($baseline -eq 1) { 'full' } else { 'delta' }
        if ($row.version -ne 1 -or !(Test-PilotCount $row.baseline 1) -or $row.baseline -ne $baseline -or
            $row.kind -cne $kind -or !(Test-PilotDigest $row.basis) -or !(Test-PilotDigest $row.target) -or
            $row.target -ceq $row.basis -or !(Test-PilotCount $row.reused) -or
            !(Test-PilotCount $row.cache 1) -or !(Test-PilotCount $row.metadata 1) -or
            $row.metadata -le 2 * $row.cache -or !(Test-PilotCount $row.body 1) -or
            !(Test-PilotCount $row.total 1) -or $row.total -ne ($row.body + $row.metadata) -or
            !(Test-PilotCount $row.full 1) -or !(Test-PilotCount $row.direct 1) -or
            $row.full -ne ($row.direct + $row.reused) -or ($baseline -eq 1) -ne ($row.reused -eq 0) -or
            ($kind -eq 'delta' -and $row.total * 100 -gt $row.direct * 95)) {
            throw "Inconsistent bundle feed comparison for baseline $baseline"
        }
        $row
    }
}

function Assert-PilotDeltaMetrics($Sample, [string] $Name) {
    $copyBytes = if ($Sample.copying) { 16MB } else { 0 }
    $workerCount = if ($Sample.delivery.Kind -ceq 'delta') { 1 } else { 0 }
    if ($Sample.copying -isnot [bool] -or !(Test-PilotCount $Sample.concurrentCopyBytes) -or
        $Sample.concurrentCopyBytes -ne $copyBytes -or !(Test-PilotCount $Sample.delivery.PacedChunks) -or
        (!$Sample.copying -and ($Sample.copyAndStageMs -ne 0 -or $Sample.delivery.PacedChunks -ne 0)) -or
        !(Test-PilotDuration $Sample.stageMs) -or !(Test-PilotDuration $Sample.copyAndStageMs) -or
        !(Test-PilotDuration $Sample.testHostCpuMs) -or !(Test-PilotCount $Sample.testHostLifetimePeakRssBytes 1) -or
        $Sample.workers -isnot [array] -or $Sample.workers.Count -ne $workerCount -or
        ($workerCount -and !(Test-PilotWorkerUsage $Sample.workers[0]))) {
        throw "Inconsistent copy or worker measurements in $Name"
    }
}

function Read-PilotDeltaComparison([string] $Results, [string] $Name, [string] $Corpus) {
    $report = Get-Content -LiteralPath (Join-Path $Results $Name) -Raw | ConvertFrom-Json
    $observed = @($report.samples | ForEach-Object { "$($_.copying)-$($_.delivery.Kind)" } | Sort-Object)
    if ($report.version -ne 1 -or $report.corpus -cne $Corpus -or
        !(Test-PilotDigest $report.basis) -or !(Test-PilotDigest $report.target) -or
        $report.basis -ceq $report.target -or !(Test-PilotDuration $report.creationMs) -or
        $report.Plans.Count -ne 3 -or (($report.Plans.Kind | Sort-Object) -join ',') -cne 'delta,full,whole' -or
        ($observed -join ',') -cne 'False-delta,False-full,False-whole,True-delta,True-full,True-whole') {
        throw "Incomplete comparison $Name"
    }
    foreach ($plan in $report.Plans) {
        $base = if ($plan.Kind -cne 'full') { $report.basis }
        if ($plan.Base -cne $base -or !(Test-PilotDigest $plan.Sha256) -or !(Test-PilotCount $plan.Length 1)) {
            throw "Inconsistent delivery plan in $Name"
        }
        $cost = $null
        foreach ($sample in $report.samples) {
            $delivery = $sample.delivery
            if ($delivery.Kind -cne $plan.Kind) { continue }
            Assert-PilotDeltaMetrics $sample $Name
            if (!(Test-PilotCount $sample.stagedBytes 1) -or $sample.stagedBytes -ne $report.samples[0].stagedBytes -or
                !(Test-PilotCount $sample.ReusedBytes) -or $sample.ReusedBytes -gt $sample.stagedBytes -or
                ($plan.Kind -eq 'full' -and $sample.ReusedBytes -ne 0) -or
                $delivery.Attempts -ne 1 -or !(Test-PilotCount $delivery.EstimatedBytes 1) -or
                !(Test-PilotCount $delivery.MetadataBytes 1) -or !(Test-PilotCount $sample.PayloadBytes 1) -or
                $sample.PayloadBytes -ne $plan.Length -or !(Test-PilotCount $delivery.RequestedBytes 1) -or
                $delivery.RequestedBytes -ne ($delivery.MetadataBytes + $sample.PayloadBytes) -or
                $delivery.RequestedBytes -ne $delivery.EstimatedBytes -or
                ($null -ne $cost -and $cost -ne $delivery.RequestedBytes)) {
                throw "Inconsistent $($plan.Kind) measurement in $Name"
            }
            $cost = $delivery.RequestedBytes
        }
    }
    return $report
}

function Read-PilotCombinedLoad([string] $Results, $Apphost, [int] $ExpectedRounds = 20) {
    $load = Get-Content -LiteralPath (Join-Path $Results 'combined-load.json') -Raw | ConvertFrom-Json
    if (!(Test-PilotDigest $load.target) -or $load.target -cne $Apphost.target -or
        $ExpectedRounds -lt 20 -or $ExpectedRounds -gt 120 -or $ExpectedRounds % 4 -or
        !(Test-PilotCount $load.rounds) -or $load.rounds -ne $ExpectedRounds -or
        $load.samples.Count -ne 4 * $ExpectedRounds -or $load.copyBytes -ne 8MB -or $load.summary.Count -ne 4) {
        throw 'Incomplete combined load comparison.'
    }
    $modes = @('copy','full','whole','delta')
    for ($i = 0; $i -lt $load.samples.Count; $i++) {
        $round = [int][math]::Floor($i / 4)
        if ($load.samples[$i].Round -ne $round -or $load.samples[$i].Mode -cne $modes[($round + $i) % 4]) {
            throw 'Inconsistent load rotation order.'
        }
    }
    $percentile = [int][math]::Ceiling($ExpectedRounds * 0.95) - 1
    $cost = @{copy=0}
    foreach ($sample in $Apphost.samples) { $cost[$sample.delivery.Kind] = $sample.delivery.RequestedBytes }
    foreach ($mode in $modes) {
        $series = @($load.samples | Where-Object Mode -CEQ $mode)
        $summary = @($load.summary | Where-Object mode -CEQ $mode)
        $overlap = @($series | Where-Object PacedChunks -GT 0).Count
        if ($summary.Count -ne 1 -or $summary[0].count -ne $ExpectedRounds -or $summary[0].overlap -ne $overlap -or
            ($mode -eq 'copy') -ne ($overlap -eq 0)) {
            throw "Missing or uncontended load series $mode"
        }
        foreach ($sample in $series) {
            if (!(Test-PilotCount $sample.Round) -or !(Test-PilotCount $sample.PacedChunks) -or
                !(Test-PilotCount $sample.RequestedBytes) -or $sample.RequestedBytes -ne $cost[$mode] -or
                !(Test-PilotDuration $sample.AdmissionMs) -or !(Test-PilotDuration $sample.CopyMs) -or
                !(Test-PilotDuration $sample.StageMs) -or !(Test-PilotDuration $sample.HostCpuMs) -or
                !(Test-PilotCount $sample.WorkingSet 1) -or !(Test-PilotCount $sample.Handles 1) -or
                ($mode -eq 'copy' -and $sample.StageMs -ne 0) -or
                ($mode -eq 'delta') -ne ($null -ne $sample.Worker) -or
                ($mode -eq 'delta' -and !(Test-PilotWorkerUsage $sample.Worker))) {
                throw "Inconsistent load sample for $mode"
            }
        }
        if ($summary[0].admissionP95Ms -ne ($series.AdmissionMs | Sort-Object)[$percentile] -or
            $summary[0].copyP95Ms -ne ($series.CopyMs | Sort-Object)[$percentile] -or
            $summary[0].stageP95Ms -ne ($series.StageMs | Sort-Object)[$percentile] -or
            $summary[0].maxWorkingSet -ne ($series.WorkingSet | Measure-Object -Maximum).Maximum -or
            $summary[0].maxHandles -ne ($series.Handles | Measure-Object -Maximum).Maximum) {
            throw "Inconsistent load summary for $mode"
        }
    }
    return $load
}

function Get-PilotReportNames([string] $Directory, $Modes) {
    # Keep reports with the test log and compare every other staged file.
    $names = @('delta-measurements.json','delta-apphost.json','feed-measurements.json')
    $names += 1..4 | ForEach-Object { "bundle-feed-$_.json" }
    if ($Modes.bridgePackages) { $names += 'bridge-0.8.0.json','bridge-0.8.2.json','bridge-0.8.5.json' }
    if ($Modes.soak) { $names += 'combined-load.json' }
    if ($Modes.desktopSmoke) {
        $menu = @(Get-ChildItem -LiteralPath $Directory -File | Where-Object Name -CMatch '^menu-[0-9a-f]{32}\.json$')
        if ($menu.Count -ne 1) { throw 'Expected one classic menu report.' }
        $names += $menu[0].Name
    }
    $names
}

function Get-PilotReportHashes([string] $Results, $Names) {
    $hashes = [ordered]@{}
    foreach ($name in @('pilot.trx') + $Names) {
        $hashes[$name] = Get-QualificationHash (Join-Path $Results $name)
    }
    $hashes
}

function Read-PilotMeasurements([string] $Results, $Modes, $Names) {
    $edited = Read-PilotDeltaComparison $Results 'delta-measurements.json' 'compiled-probes-and-edited-data'
    $apphost = Read-PilotDeltaComparison $Results 'delta-apphost.json' 'recompiled-apphost'
    if ($edited.target -ceq $apphost.target) { throw 'Expected two distinct test targets.' }
    $feed = Read-PilotFeedComparison $Results
    $bundles = @(Read-PilotBundleFeed $Results)
    $load = if ($Modes.soak) { Read-PilotCombinedLoad $Results $apphost ($Modes.soakRounds ?? 20) }
    $impact = if ($Modes.soak) {
        # Pass the same validated samples to the shared transfer regression
        # policy. A second disk read could describe a different experiment.
        $raw = $load | ConvertTo-Json -Depth 8 -Compress | node "$PSScriptRoot/../summarize-update-load.mjs"
        if ($LASTEXITCODE) { throw 'Invalid paired update load measurements.' }
        $raw | ConvertFrom-Json
    }
    $menuLoad = $null
    if ($Modes.menuManifests -and !($Modes.desktopSmoke -and $Modes.menuLoad)) {
        throw 'Menu manifest checks require desktop load evidence.'
    }
    if ($Modes.desktopSmoke) {
        $menu = $Names | Where-Object { $_ -clike 'menu-*.json' }
        $classic = Get-Content -LiteralPath (Join-Path $Results $menu) -Raw | ConvertFrom-Json
        if ($classic.passed -isnot [bool] -or !$classic.passed -or $classic.openMilliseconds.Count -ne 16 -or
            $classic.layouts.Count -ne 16) {
            throw 'Incomplete classic menu report.'
        }
        if ($Modes.menuLoad) {
            $rawMenu = node "$PSScriptRoot/../summarize-menu-load.mjs" (Join-Path $Results $menu)
            if ($LASTEXITCODE) { throw 'Invalid classic menu load evidence.' }
            $menuLoad = $rawMenu | ConvertFrom-Json
            if ([bool]$menuLoad.manifests -ne [bool]$Modes.menuManifests) {
                throw 'Menu manifest evidence does not match the requested mode.'
            }
        }
    }
    [ordered]@{ comparisons=@($edited,$apphost); combinedLoad=$load; loadImpact=$impact
        menuLoad=$menuLoad; directFeed=$feed; bundleFeed=$bundles }
}

function Write-PilotEvidence([string] $Stage, [string] $Results, $Inputs, $Binaries, $Modes, $TestHost) {
    $current = Get-PilotInputs
    if (($current | ConvertTo-Json -Depth 6 -Compress) -cne ($Inputs | ConvertTo-Json -Depth 6 -Compress)) {
        throw 'Source inputs changed during qualification. Keep the logs and rebuild before comparing results.'
    }
    $names = @(Get-PilotReportNames $Stage $Modes)
    foreach ($name in $names) {
        $item = Get-Item -LiteralPath (Join-Path $Stage $name)
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked test output $name" }
        [IO.File]::Move($item.FullName, (Join-Path $Results $name))
    }
    $after = @(Get-PilotBinaries $Stage)
    if (($after | ConvertTo-Json -Compress) -cne ($Binaries | ConvertTo-Json -Compress)) {
        throw 'The tested build changed during qualification.'
    }
    $reports = Get-PilotReportHashes $Results $names
    [xml]$trx = Get-Content -LiteralPath (Join-Path $Results 'pilot.trx') -Raw
    $tests = Get-PilotTestSummary $trx $Modes
    $bridge = if ($Modes.bridgePackages) {
        if (!$Modes.bridge) { throw 'Bridge packages require the NSIS pilot.' }
        $verified = node "$PSScriptRoot/../inspect-bridge-package.mjs" --verify "$Stage\bridge-sources" $Results
        if ($LASTEXITCODE) { throw 'Invalid installer selection evidence.' }
        $verified | ConvertFrom-Json
    }
    $measurements = Read-PilotMeasurements $Results $Modes $names
    if ($Modes.menuManifests) {
        . (Join-Path $PSScriptRoot 'pilot-menu-manifests.ps1')
        Assert-PilotMenuManifests $Stage $measurements.menuLoad.manifests
    }
    if (((Get-PilotReportHashes $Results $names) | ConvertTo-Json -Compress) -cne
        ($reports | ConvertTo-Json -Compress)) { throw 'The pilot reports changed during verification.' }
    $record = [ordered]@{
        schema=1; scope='Local test fixtures only'; releaseQualified=$false
        utc=[DateTime]::UtcNow.ToString('o'); source=$Inputs; modes=$Modes; files=$Binaries; testHost=$TestHost
        windows=[Environment]::OSVersion.VersionString; architecture=[Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        storage=[IO.DriveInfo]::new([IO.Path]::GetPathRoot($Stage)).DriveFormat
        sdk=(dotnet --version); rust=(rustc --version)
        pilotTests=$tests.counts; scenarios=$tests.scenarios; reports=$reports
        bridgeSources=$bridge
    }
    foreach ($key in $measurements.Keys) { $record[$key] = $measurements[$key] }
    $path = Join-Path $Results 'pilot-evidence.json'
    $record | ConvertTo-Json -Depth 12 | Out-File -LiteralPath $path -Encoding utf8 -NoClobber
    Write-Host "Local fixture evidence saved in $path"
}
