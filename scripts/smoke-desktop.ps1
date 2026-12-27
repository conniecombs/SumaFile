#requires -Version 7.2
# Real WinUI windows with a fresh disposable profile per scenario.
[CmdletBinding()]
param(
    [ValidateSet('Performance','Desktop','Professional','Help','Watch','Memory','Sync','Index','Queue','Marketplace','Sftp','Ftp','Scale')]
    [string[]]$Scenario = @('Performance','Desktop','Professional','Watch','Memory','Sync','Index','Queue','Marketplace','Sftp'),
    [switch]$IncludeFtp,   # Optional Python 3 + pyftpdlib, bound to loopback only.
    [switch]$IncludeScale, # Optional 4 million empty files in two trees.
    [switch]$SkipBuild,
    [switch]$SecondaryMonitor, # Exercise detaching a tab on another display.
    [ValidateSet('system','light','dark')] [string]$Theme = 'system',
    [switch]$ProjectPlugins, # Keep Marketplace packages outside the disposable app payload.
    [string]$TaggerModel,   # Optional local SigLIP 2 pack for Marketplace.
    [string]$TaggerSamples, # Directory containing the public chelsea.png and dog.jpg fixtures.
    [switch]$PointerInput, # Only the Desktop scenario. Requires an idle desktop.
    [switch]$KeepFixtures,
    [ValidateRange(1,100)] [int]$LinkedPanePasses = 1, # Repeat linked navigation, pane swaps and layout restores in Desktop.
    [ValidateRange(5,100)] [int]$WarmVisits = 5, # Repeated 100,000-file folder visits in Performance.
    [ValidateSet('list','details')] [string]$WarmView = 'list',
    [switch]$PopulatedPeer, # Visit a second 100,000-file folder instead of the empty folder.
    [ValidateRange(0,2000)] [int]$StressSwitches = 0, # Additional alternating large-folder visits.
    [ValidateRange(30,1200)] [int]$TimeoutSeconds = 180
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The desktop checks need a Windows desktop session.' }
if ([bool]$TaggerModel -ne [bool]$TaggerSamples) { throw "Supply TaggerModel and TaggerSamples together." }
if ($StressSwitches) { $PopulatedPeer = $true }
if ($IncludeFtp) { $Scenario += 'Ftp' }
if ($IncludeScale) { $Scenario += 'Scale' }
$root = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$assets = "$PSScriptRoot\fixtures\desktop"
$run = Join-Path $root ('test-results\desktop\' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
$app = "$root\src-winui\SimpleFile.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\SumaFile.exe"
$folders = "$run\work"
$reports = "$run\reports"
$originalTarget = $env:CARGO_TARGET_DIR

function Invoke-DesktopBuild {
    $program, $params = $args
    & $program @params
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE for $program $params" }
}

function Start-DesktopProbe([string]$File, [string[]]$Arguments, [string]$Working, [hashtable]$Settings) {
    $launch = [Diagnostics.ProcessStartInfo]::new($File)
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    $launch.WindowStyle = 'Hidden'
    $launch.WorkingDirectory = $Working
    foreach ($key in @($launch.Environment.Keys)) {
        if ($key -like 'SUMAFILE_*' -or $key -like 'SIMPLEFILE_*' -or $key -like 'GIT_*') {
            [void]$launch.Environment.Remove($key)
        }
    }
    foreach ($entry in $Settings.GetEnumerator()) { $launch.Environment[$entry.Key] = $entry.Value }
    foreach ($argument in $Arguments) { $launch.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($launch)
}

function Stop-DesktopProbe($Process) {
    if ($null -eq $Process) { return }
    if (-not $Process.HasExited) {
        $Process.Kill($true)
        if (-not $Process.WaitForExit(10000)) { throw "Could not close fixture process $($Process.Id)" }
    }
    $Process.Dispose()
}

function Wait-DesktopServer($Process, [string]$File) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $File -PathType Leaf)) {
        if ($Process.HasExited -or $timer.Elapsed.TotalSeconds -gt 20) {
            throw "Local server did not start for $File. FTP requires Python 3 with pyftpdlib."
        }
        Start-Sleep -Milliseconds 75
    }
}

# Guard against stale executables, unset scenario switches and early returns.
# Performance, the watcher and pre-close job setup do not open modal dialogs.
function Assert-DesktopReport([string]$Name, $Report) {
    $required = switch ($Name) {
        'Performance' { 'measured-open','warm-median','paged-filters','idle-cadence','measured-scroll','measured-layout','offscreen-selection','sort-selection','locate','watched-row','lookup','live-search','container-reuse' }
        'Desktop' { 'paged-list-and-details','paged-rule-selection','paged-file-list-report','paged-folder-position','navigate-during-loading','thumbnail-queues','linked-panes','pinned-detachable-tabs',
            'windows-shell-menu','details-menu','transfer-path-menus','slow-conflict','duplicate-checker','duplicate-streams','duplicate-stop','cleanup-recheck','sync-history-restore','home-and-history','command-palette','disk-space-map','workflow-review-approval','undo-identity','recycled-badges','row-snapshots','visited-tab','breadcrumb-branches','breadcrumb-lifetime' }
        'Professional' { 'workflow-review-approval','workflow-script','workflow-triggers','display-rules','display-cancel','profile-import','select-by-rule','saved-selection','folder-filters',
            'archive-review','archive-creation','rename-presets','checksum-manifests','dates-attributes','recovery-review','transfer-preflight','compare-to-pane',
            'comparison-report','transfer-metadata','ratings-and-notes','file-labels','review-library','paste-as-file','file-list-report','refresh-outage',
            'slow-folder','find-files','find-large-log','whole-folder-sort','paged-labels','folder-tree','flat-view','file-collections','folder-position','tab-options','file-viewer','file-parts','transfer-destinations','help','custom-shortcut','settings-lifetime','settings-review','settings-restore','dialog-visibility' }
        'Help' { 'help','custom-shortcut','settings-lifetime','settings-review','settings-restore','dialog-visibility' }
        'Watch' { 'live-folder-changes','replacement-watch-focus-change','watch-partial-download','preview-exact-name','offline-preview','watch-search-preview','preview-cache-identity' }
        'Memory' { 'session-memory','disk-space-map' }
        'Sync' { 'sync-verified-both-ways','sync-compare-contents','sync-live-conflict','sync-keep-both-retry','sync-results','sync-queue-hold','sync-history-restore','sync-page-jump','sync-save-review','sync-pause','sync-locked-replacement' }
        'Index' { 'index-add-filter-reveal','keep-unsaved-index-edits' }
        'Start' { 'queue-before-close' }
        'Resume' { 'restart-queue','queue-path-review','transfer-results' }
        'Marketplace' { 'marketplace-install-review-run-remove','plugin-standalone','plugin-independent-disable' }
        { $_ -in 'Ftp','Sftp' } { 'connected-main-pane' }
        default { throw "No desktop checks defined for $Name" }
    }
    $results = @($Report.results)
    foreach ($item in $required) {
        if ($item -notin $results.scenario) { throw "$Name did not exercise $item" }
    }
    if ($Name -eq 'Marketplace') {
        $installed = @($results | Where-Object { $_.scenario -eq 'marketplace-install-review-run-remove' -and $_.passed })
        $cycles = @($results | Where-Object scenario -eq 'plugin-independent-disable')
        $alone = @($results | Where-Object scenario -eq 'plugin-standalone')
        $packages = 'textinspector','filemix','intelligentautotagger'
        foreach ($plugin in $packages + @('sevenzip','remote','git')) {
            $id = "com.sumafile.$plugin"
            $only = @($alone | Where-Object id -eq $id)
            if ($only.Count -ne 1 -or !$only[0].passed) { throw "Missing standalone run for $id." }
            $cycle = @($cycles | Where-Object id -eq $id)
            $reportId = if ($plugin -eq 'textinspector') { 'com.sumafile.filemix' } else { 'com.sumafile.textinspector' }
            if ($cycle.Count -ne 1 -or !$cycle[0].passed -or $cycle[0].peers -ne 5 -or $cycle[0].report -ne $reportId) {
                throw "Missing independent disable, peer report or re-enable for $id."
            }
            if ($plugin -in $packages -and $id -notin $installed.id) { throw "Missing install, approval, run or removal for $id." }
        }
        if ('tagger-unconfigured' -notin $results.scenario) { throw 'Marketplace did not run the optional Auto-Tagger.' }
        if ($TaggerModel -and ('tagger-photo-review' -notin $results.scenario -or 'tagger-folder' -notin $results.scenario)) { throw 'Missing real photo review.' }
    }
    if ($Name -eq 'Desktop' -and $PointerInput -and 'details-pointer' -notin $results.scenario) { throw 'Missing Details pointer check.' }
    if ($Name -eq 'Performance') {
        $measurements = @($results | Where-Object scenario -eq 'measured-open')
        $warm = $results | Where-Object scenario -eq 'warm-median'
        if ($measurements.Count -ne (1 + $WarmVisits) -or $warm.visits -ne $WarmVisits) {
            throw "Expected one first visit and $WarmVisits return visits."
        }
        if ($warm.view -ne $WarmView -or $warm.populatedPeer -ne [bool]$PopulatedPeer) {
            throw 'Wrong view or folder pair in the return visit measurements.'
        }
        if ($StressSwitches) {
            $stress = $results | Where-Object scenario -eq 'stress-switch'
            if (!$stress -or $stress.visits -ne $StressSwitches -or $stress.view -ne $WarmView) {
                throw 'The rapid folder switch test did not finish.'
            }
        }
        if ($warm.first -le 0 -or $warm.p95 -lt $warm.first -or $warm.p99 -lt $warm.p95 -or $warm.maximum -lt $warm.p99) {
            throw 'Invalid return visit distribution.'
        }
        foreach ($sample in 'measured-scroll','measured-layout','offscreen-selection','sort-selection','container-reuse') {
            $views = @($results | Where-Object scenario -eq $sample | Select-Object -ExpandProperty view)
            if ('details' -notin $views -or 'list' -notin $views) { throw "Both views must run $sample" }
        }
    }
    if ($Name -eq 'Desktop' -and @($results | Where-Object scenario -eq 'linked-panes').Count -ne $LinkedPanePasses) {
        throw "Expected $LinkedPanePasses full linked-pane passes."
    }
    if ($Name -in 'Ftp','Sftp') {
        $check = $results | Where-Object scenario -eq 'connected-main-pane'
        if ($check.protocol -ne $Name -or !$check.passed -or $check.bytes -lt 1) { throw "Missing $Name transfer" }
        $batch = $results | Where-Object scenario -eq 'selected-download'
        if ($batch.protocol -ne $Name -or !$batch.passed -or $batch.files -lt 48) { throw "Missing $Name selection download" }
    }
    if ($Name -eq 'Start' -and ($results | Where-Object scenario -eq 'queue-before-close').held -ne 1) {
        throw 'No pre-start hold was saved.'
    }
    if ($Name -eq 'Resume') {
        $review = $results | Where-Object scenario -eq 'queue-path-review'
        if ($review.pages -ne 6 -or $review.last -ne 16 -or !$review.fromHome -or !$review.pageJump -or !$review.fullPaths) {
            throw 'Incomplete saved-path review.'
        }
        $check = $results | Where-Object scenario -eq 'restart-queue'
        if ($check.resumed -ne 3 -or !$check.heldMove -or $check.collision -ne 'preserved') { throw 'Incomplete restart coverage.' }
    }
    $looks = $results | Where-Object scenario -eq 'dialog-visibility'
    if (!$looks -or $looks.failedLooks -or $looks.findings.Count -or ($Name -notin 'Start','Performance','Watch' -and !$looks.passed)) {
        throw "Dialog verification failed for $Name. See its report."
    }
}

function Invoke-DesktopScenario([string]$Name) {
    $fixtureName = switch ($Name) {
        'Start' { 'queue' }
        'Resume' { 'queue' }
        'Performance' { 'desktop' }
        default { $Name.ToLowerInvariant() }
    }
    $fixture = Join-Path $folders $fixtureName
    $evidence = Join-Path $reports $Name
    New-Item -ItemType Directory -Path $evidence | Out-Null
    foreach ($dir in 'empty', 'destination', 'state', 'plugins-data') {
        [IO.Directory]::CreateDirectory("$fixture\$dir") | Out-Null
    }
    [IO.File]::WriteAllText("$fixture\.sumafile-ui-smoke", 'disposable desktop test')
    $program = $app
    $settings = @{
        SIMPLEFILE_UI_SMOKE_ROOT = $fixture
        SIMPLEFILE_UI_SMOKE_BASELINE = '1'
        SUMAFILE_SMOKE_THEME = $Theme.ToLowerInvariant()
        SIMPLEFILE_SERVICE_PATH = "$root\target\debug\simplefile-service.exe"
        SIMPLEFILE_APP_DATA_DIR = "$fixture\state"
        SIMPLEFILE_METADATA_DB = "$fixture\state\metadata.db"
        SUMAFILE_PLUGIN_ROOTS = "$fixture\no-plugins"
        SUMAFILE_PLUGIN_DATA_ROOT = "$fixture\plugins-data"
        SUMAFILE_PLUGIN_APPROVALS_PATH = "$fixture\state\plugin-approvals.json"
        SUMAFILE_PLUGIN_LOG_PATH = "$fixture\plugins.log"
        GIT_CONFIG_NOSYSTEM = '1'
        GIT_CONFIG_GLOBAL = "$fixture\state\gitconfig"
        GIT_CEILING_DIRECTORIES = $fixture
    }
    $server, $ftp, $window = $null, $null, $null
    try {
        if ($Name -in 'Performance','Desktop' -and -not (Test-Path -LiteralPath "$fixture\fixtures")) {
            [SumaFileTestFolders]::Create("$fixture\fixtures\100000", $false)
        }
        if ($Name -eq 'Performance') {
            $settings.SUMAFILE_SMOKE_PERFORMANCE = '1'
            $settings.SUMAFILE_SMOKE_WARM_VISITS = [string]$WarmVisits
            $settings.SUMAFILE_SMOKE_STRESS_SWITCHES = [string]$StressSwitches
            $settings.SUMAFILE_SMOKE_WARM_VIEW = $WarmView
            $settings.SUMAFILE_SMOKE_POPULATED_PEER = if ($PopulatedPeer) { '1' } else { '0' }
            if ($PopulatedPeer) { [SumaFileTestFolders]::CreatePeer("$fixture\alternate") }
            $settings.SIMPLEFILE_SERVICE_PATH = "$root\target\release\simplefile-service.exe"
            $settings.SUMAFILE_PLUGIN_ROOTS = Join-Path (Split-Path -Parent $app) 'plugins'
        } elseif ($Name -eq 'Desktop') {
            $settings.SUMAFILE_SMOKE_DESKTOP = '1'
            $settings.SUMAFILE_SMOKE_LINK_PASSES = [string]$LinkedPanePasses
            if ($SecondaryMonitor) { $settings.SUMAFILE_SMOKE_SECONDARY = '1' }
            if ($PointerInput) { $settings.SUMAFILE_SMOKE_POINTER = '1' }
            $settings.SUMAFILE_SMOKE_WORKFLOW = '1'
        } elseif ($Name -in 'Start','Resume') {
            $settings.SUMAFILE_SMOKE_QUEUE = $Name.ToLowerInvariant()
        } elseif ($Name -in 'Sftp','Ftp') {
            $settings.SUMAFILE_SMOKE_CONNECTION = $Name.ToLowerInvariant()
            $settings.SUMAFILE_SMOKE_REMOTE = "$fixture\info.json"
            $settings.SUMAFILE_PLUGIN_ROOTS = Join-Path (Split-Path -Parent $app) 'plugins'
            New-Item -ItemType Directory -Path "$fixture\server" | Out-Null
            $serverArgs = @('--root', "$fixture\server", '--info', $settings.SUMAFILE_SMOKE_REMOTE,
                '--legacy-db', $settings.SIMPLEFILE_METADATA_DB)
            $server = Start-DesktopProbe "$root\target\plugin-stage\Debug\test-tools\sumafile-remote-test-server.exe" $serverArgs $fixture @{}
            Wait-DesktopServer $server $settings.SUMAFILE_SMOKE_REMOTE
            if ($Name -eq 'Ftp') {
                $ftp = Start-DesktopProbe (Get-Command python -CommandType Application | Select-Object -First 1).Source @('-B', "$assets\ftp.py") $fixture @{}
                Wait-DesktopServer $ftp "$fixture\ftp-ready"
            }
        } else {
            $settings['SUMAFILE_SMOKE_' + $Name.ToUpperInvariant()] = '1'
            if ($Name -eq 'Marketplace') {
                New-Item -ItemType Directory -Path "$fixture\app" | Out-Null
                Get-ChildItem -LiteralPath (Split-Path -Parent $app) -Exclude plugins-data,plugin-approvals.json,plugins.log |
                    Copy-Item -Destination "$fixture\app" -Recurse
                $program = "$fixture\app\SumaFile.exe"
                if ($TaggerModel) {
                    $settings.SUMAFILE_SMOKE_TAGGER_MODEL = (Resolve-Path -LiteralPath $TaggerModel).Path
                    New-Item -ItemType Directory -Path "$fixture\Photos" | Out-Null
                    Copy-Item -LiteralPath "$TaggerSamples\chelsea.png","$TaggerSamples\dog.jpg" -Destination "$fixture\Photos"
                    [IO.File]::WriteAllText("$fixture\Photos\unreadable.png", 'invalid image')
                }
                if ($ProjectPlugins) {
                    $settings.Remove('SUMAFILE_PLUGIN_ROOTS')
                    $settings.SUMAFILE_PLUGIN_PACKAGE_ROOT = "$fixture\profile\plugins"
                } else {
                    $settings.SUMAFILE_PLUGIN_ROOTS = "$fixture\app\plugins"
                }
            }
        }
        if (-not (Test-Path -LiteralPath $settings.SIMPLEFILE_SERVICE_PATH -PathType Leaf)) {
            throw "Build the service first at $($settings.SIMPLEFILE_SERVICE_PATH)"
        }
        $result = "$fixture\report.json"
        if (Test-Path -LiteralPath $result) { throw "Stale result at $result" }
        Write-Host "Running $Name"
        $window = Start-DesktopProbe $program @() (Split-Path -Parent $program) $settings
        if (-not $window.WaitForExit(1000 * $TimeoutSeconds)) { throw "$Name timed out. See $fixture\progress.json" }
        if ($window.ExitCode -eq 3) {
            throw "$Name could not join ordinary writer mode. Finish any engine pilot runs before retrying. See $fixture"
        }
        if (-not (Test-Path -LiteralPath $result)) {
            $code = '0x{0:X8}' -f $window.ExitCode
            throw "$Name exited with $code without a report. See $fixture\state\startup.log and $fixture\progress.json"
        }
        if (Test-Path -LiteralPath "$fixture\plugins.log") {
            Move-Item -LiteralPath "$fixture\plugins.log" -Destination "$evidence\plugins.log"
        }
        Move-Item -LiteralPath $result -Destination "$evidence\report.json"
        Copy-Item -LiteralPath "$fixture\state\startup-timing.log" -Destination "$evidence\startup.log"
        Get-ChildItem -LiteralPath $fixture -Filter '*.png' -File | Move-Item -Destination $evidence
        $report = Get-Content -LiteralPath "$evidence\report.json" -Raw | ConvertFrom-Json
        if (-not $report.passed) { throw "$Name failed during $($report.stage). $($report.failure)" }
        if ($window.ExitCode -ne 0) { throw "$Name exited with $($window.ExitCode)" }
        Assert-DesktopReport $Name $report
        Write-Host "Passed $Name ($($report.results.Count) observations)"
    } finally {
        Stop-DesktopProbe $window
        Stop-DesktopProbe $ftp
        Stop-DesktopProbe $server
    }
}

function Invoke-DesktopScale {
    $fixture = "$folders\scale"
    New-Item -ItemType Directory -Path "$reports\Scale", "$fixture\right" | Out-Null
    [IO.File]::WriteAllText("$fixture\.sumafile-test-inventory", 'disposable inventory')
    [IO.File]::WriteAllText("$fixture\right\anchor.txt", 'untouched')
    foreach ($side in 'left','mirror') {
        Write-Host "Creating two million empty image entries in $side"
        [SumaFileTestFolders]::Create("$fixture\$side", $true)
    }
    $settings = @{ SUMAFILE_SYNC_SCALE_FIXTURE=$fixture; SUMAFILE_SYNC_MIRROR_FIXTURE=$fixture; SIMPLEFILE_APP_DATA_DIR="$fixture\state" }
    $params = @('test', 'src-winui/SimpleFile.Tests/SimpleFile.Tests.csproj', '--no-build', '--nologo',
        '--filter','FullyQualifiedName~SyncScaleTests','--logger','trx','--results-directory',"$reports\Scale")
    $process = Start-DesktopProbe (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source $params $root $settings
    try {
        if (-not $process.WaitForExit(1800000) -or $process.ExitCode -ne 0) { throw "Scale checks failed in $reports\Scale" }
    } finally { Stop-DesktopProbe $process }
    foreach ($metric in 'sync','sync-mirror','catalog') {
        Copy-Item -LiteralPath "$fixture\$metric-metrics.json" -Destination "$reports\Scale"
    }
    Write-Host 'Passed Scale'
}

Push-Location -LiteralPath $root
try {
    $env:CARGO_TARGET_DIR = "$root\target"
    New-Item -ItemType Directory -Path $run | Out-Null
    New-Item -ItemType Directory -Path $reports, $folders | Out-Null
    Write-Host "Desktop results in $run"
    if (-not ('SumaFileTestFolders' -as [type])) { Add-Type -Path "$assets\Folders.cs" }
    if (-not $SkipBuild) {
        Invoke-DesktopBuild cargo build --locked -p simplefile-service
        if ($Scenario -contains 'Performance') { Invoke-DesktopBuild cargo build --release --locked -p simplefile-service }
        & "$PSScriptRoot\build-plugins.ps1"
        Invoke-DesktopBuild dotnet build src-winui/SimpleFile.sln -c Debug '-p:Optimize=true'
    }
    if ($Scenario -contains 'Desktop' -or $Scenario -contains 'Professional') {
        Invoke-DesktopBuild dotnet build "$assets\ArgProbe.csproj" -c Debug -o "$folders\arg-probe\bin\Debug\net10.0"
    }
    foreach ($name in 'Performance','Desktop','Professional','Help','Watch','Memory','Sync','Index','Queue','Marketplace','Sftp','Ftp','Scale') {
        if ($name -notin $Scenario) { continue }
        if ($name -eq 'Queue') { Invoke-DesktopScenario 'Start'; Invoke-DesktopScenario 'Resume' }
        elseif ($name -eq 'Scale') { Invoke-DesktopScale }
        else { Invoke-DesktopScenario $name }
    }
    if (-not $KeepFixtures) {
        $expected = Join-Path (Resolve-Path -LiteralPath $run).Path 'work'
        $actual = (Resolve-Path -LiteralPath $folders).Path
        if ($actual -ne $expected -or (Get-Item -LiteralPath $actual).LinkType) { throw 'Unexpected fixture directory' }
        [IO.Directory]::Delete($actual, $true)
    }
    Write-Host "Passed. Reports and screenshots in $reports"
} finally {
    $env:CARGO_TARGET_DIR = $originalTarget
    Pop-Location
}
