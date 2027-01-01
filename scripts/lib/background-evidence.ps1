. (Join-Path $PSScriptRoot 'qualification-source.ps1')

# Include staged binaries, retained interruption cases and space for test
# reports. Desktop smoke can have two 1 GiB files open at the same time
# alongside the separate browser-loss and desktop recovery exercises.
function Assert-BackgroundTestSpace {
    param([Parameter(Mandatory)][long]$AvailableBytes, [switch]$DesktopSmoke)
    $minimum = if ($DesktopSmoke) { 7GB } else { 4GB }
    if ($AvailableBytes -lt $minimum) {
        $free = [Math]::Floor(100 * $AvailableBytes / 1GB) / 100
        throw "Background transfer tests need $($minimum / 1GB) GiB free. Only $free GiB available. Choose another local NTFS -WorkRoot or free space before testing."
    }
}

# Evidence from the production processes is separate from the engine pilot.
# The default run exercises the headless routes. Optional branches must leave
# a distinct observation in the correct passing test, even on a custom build.
function Get-BackgroundScenarioNames {
    @(
        'AStalledProductionReaderDoesNotBlockIndependentPublication'
        'ClosingTheMonitorDoesNotResumeOrCancelAPausedJobWithoutConsent'
        'DesktopCloseLeavesWorkRunningOrWaitsForTheConfirmedPause'
        'UnpausedCopyKeepsWritingAfterTheSubmittingDesktopDies'
        'DriveChangesRequireVerifiedMoveEvenForMatchingSerials'
        'HistoryPagesKeepTheOriginalReceiptsWhileNewCopiesFinish'
        'PollingChecksSelectedHistoryWithoutReopeningEveryFinishedCopy'
        'InterruptedReceiptCanBeCheckedWithoutRestartingOrRepeatingPublication'
        'WriterPopulationsCannotOverlap'
        'WriterLeaseSurvivesOwnerDeathAndExcludesMaintenanceUntilChildExit'
        'ProductSelectionsBindBothParentsWithoutProbingVolumes'
        'ReturningUnacceptedTransfersSurvivesBothRenamesWithOfflineFolders'
        'QueuedMoveNeedsFreshConsentAndSurvivesRestartWithOneUndoableReceipt'
        'SavedTransfersRejectNewStreamsAndHardLinksBeforeArchiving'
        'SparseCopyKeepsBytesAttributesAndInheritedAccessAcrossRestarts'
        'ExplorerKeepsMaximumUnicodeNamesThroughCopyMoveAndHistory'
        'NewStreamsAndHardLinksBlockBothHistoryControlsAndEngineCommands'
        'NewLoginRecoversOnlyAfterBothProtectedIdentitiesAreGone'
        'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit'
        'InterruptedHandoffPreservesOriginalIdsAndCannotRunBothQueues'
        'LossOfEveryParticipantDoesNotReleaseOrdinaryWriters'
        'ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting'
        'MonitorAdoptsTheFrozenEngineWithoutReopeningAdmission'
        'MonitorWaitsForTheSameSupervisorAfterOnlyTheEngineDies'
        'MonitorRecoversBothDeathsOnceWithoutReplayingCommands'
        'MonitorLimitsSupervisorLossAndRespectsCleanStops'
        'InterruptedStopCannotThawFromTheExitCodeOrAnOlderRelease'
        'ReviewedTreeCreatesMissingBranchesBeforeFilesAndReplaysEachReceipt'
        'FolderReviewRejectsConflictsDriftAndRacingChildrenWithoutAdoption'
        'FolderReceiptChecksTheTicketVersionAndTheActualDestinationVolume'
        'TreeMoveWaitsForBothDecisionsAndKeepsTheSourceDirectories'
        'ReviewedTreesReopenPendingNamesAndVerifyEveryCreatedParent'
        'InterruptedConflictRequiresFreshConsentAndLeavesIndependentCopiesRunning'
    )
}

function Get-BackgroundObservations($Modes) {
    if ($Modes.desktopSmoke) {
        'ClosingTheMonitorDoesNotResumeOrCancelAPausedJobWithoutConsent/desktop close choices'
        'DesktopCloseLeavesWorkRunningOrWaitsForTheConfirmedPause/desktop active close'
        'UnpausedCopyKeepsWritingAfterTheSubmittingDesktopDies/desktop live copy'
        'ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting/desktop live browser'
        'ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting/desktop recovery'
        'MonitorAdoptsTheFrozenEngineWithoutReopeningAdmission/desktop adoption'
        'InterruptedConflictRequiresFreshConsentAndLeavesIndependentCopiesRunning/desktop conflict'
        'QueuedMoveNeedsFreshConsentAndSurvivesRestartWithOneUndoableReceipt/desktop saved move'
        'QueuedMoveNeedsFreshConsentAndSurvivesRestartWithOneUndoableReceipt/desktop move checkpoint'
        'HistoryPagesKeepTheOriginalReceiptsWhileNewCopiesFinish/desktop history'
        'InterruptedReceiptCanBeCheckedWithoutRestartingOrRepeatingPublication/desktop receipt'
    }
    if ($Modes.installationGate) {
        'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit/installation gate'
        'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit/post-exit checkpoint'
        'WriterLeaseSurvivesOwnerDeathAndExcludesMaintenanceUntilChildExit/writer held'
        'WriterLeaseSurvivesOwnerDeathAndExcludesMaintenanceUntilChildExit/writer released'
    }
    if ($Modes.transferLoad) { 'AStalledProductionReaderDoesNotBlockIndependentPublication/transfer load' }
    if ($Modes.secondDrive) { 'ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting/two volumes' }
}

function Read-BackgroundResults([xml] $Trx, $Modes) {
    $cases = @($Trx.TestRun.Results.UnitTestResult)
    $summary = $Trx.TestRun.ResultSummary
    $counts = $summary.Counters
    $required = @(Get-BackgroundScenarioNames)
    $optional = @(
        if (!$Modes.installationGate) { 'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit' }
        if (!$Modes.desktopSmoke) {
            'UnpausedCopyKeepsWritingAfterTheSubmittingDesktopDies'
            'DesktopCloseLeavesWorkRunningOrWaitsForTheConfirmedPause'
        }
    )
    $skips = $optional.Count
    $passes = $required.Count - $skips
    # Some VSTest versions report zero notExecuted for an optional xUnit skip.
    # Require the individual skip below and check the actual execution totals.
    if ($summary.outcome -cne 'Completed' -or $counts.failed -cne '0' -or
        $cases.Count -ne $required.Count -or $counts.total -cne [string]$cases.Count -or
        $counts.passed -cne [string]$passes -or $counts.executed -cne [string]$passes -or
        $counts.notExecuted -cnotin '0',([string]$skips)) {
        throw 'Incomplete or inconsistent production transfer results.'
    }
    $observed = @(foreach ($name in $required) {
        $rows = @($cases | Where-Object testName -ceq "SimpleFile.Tests.BackgroundEngineTests.$name")
        $skip = $name -cin $optional
        $expected = if ($skip) { 'NotExecuted' } else { 'Passed' }
        if ($rows.Count -ne 1 -or $rows[0].outcome -cne $expected) {
            throw "Expected one $expected result for $name."
        }
        $output = $rows[0].SelectSingleNode('./*[local-name()="Output"]/*[local-name()="StdOut"]')
        if ($null -ne $output) {
            foreach ($line in ($output.InnerText -split '\r?\n')) {
                if ($line.Trim() -cmatch '^SumaFile checked (.+)$') { "$name/$($Matches[1])" }
            }
        }
    })
    $requested = @(Get-BackgroundObservations $Modes)
    if ($observed.Count -ne $requested.Count -or
        @($requested | Where-Object { $observed -cnotcontains $_ }).Count) {
        throw 'The completed production transfer checks do not match the requested options.'
    }
    [ordered]@{ total=$cases.Count; passed=$passes; skipped=$skips; observations=$observed }
}

function Get-BackgroundBinaries([string] $Stage, $Sources) {
    $hashes = [ordered]@{}
    foreach ($name in $Sources.Keys) {
        $hashes[$name] = Get-QualificationHash (Join-Path $Stage $name)
        if ($Sources[$name] -and $hashes[$name] -cne (Get-QualificationHash $Sources[$name])) {
            throw "Staged runtime mismatch for $name."
        }
    }
    $hashes
}

function Read-BackgroundLoad([string] $Results, $Binaries) {
    $path = Join-Path $Results 'transfer-load.json'
    $summaryScript = Join-Path (Split-Path -Parent $PSScriptRoot) 'summarize-transfer-load.mjs'
    $raw = & node $summaryScript $path
    if ($LASTEXITCODE) { throw 'Invalid production transfer measurements.' }
    $summary = $raw | ConvertFrom-Json
    if ($summary.engine -cne $Binaries.'sumafile-engine.exe' -or
        $summary.service -cne $Binaries.'simplefile-service.exe') {
        throw 'Transfer measurements belong to different binaries.'
    }
    $raw
}

# Recheck the results directory against the package inventory, even after
# the original disposable desktop has been retired. Hashes bind observations
# to local files. They do not authenticate the author of a test report.
function Assert-BackgroundPackageResults([string] $Results, $Payload, [switch] $PassThru) {
    $path = Join-Path $Results 'background-evidence.json'
    $proof = Get-Content -LiteralPath $path -Encoding UTF8 -Raw | ConvertFrom-Json
    if ($proof -isnot [pscustomobject] -or ($proof.schema -isnot [long] -and $proof.schema -isnot [int]) -or
        $proof.schema -ne 1 -or
        $proof.scope -isnot [string] -or $proof.scope -cne 'Local production process tests' -or
        $proof.modes -isnot [pscustomobject] -or $proof.tests -isnot [pscustomobject] -or
        $proof.reports -isnot [pscustomobject] -or $proof.binaries -isnot [pscustomobject] -or
        $proof.releaseQualified -isnot [bool] -or $proof.releaseQualified) {
        throw 'Unexpected production transfer report.'
    }
    foreach ($mode in 'desktopSmoke','installationGate','transferLoad','secondDrive') {
        if ($proof.modes.$mode -isnot [bool] -or ($mode -ne 'secondDrive' -and !$proof.modes.$mode)) {
            throw "Missing or incomplete background option $mode."
        }
    }
    foreach ($name in Get-TransferRuntimeFiles) {
        if (!$Payload.ContainsKey($name) -or $Payload[$name] -isnot [string] -or
            $Payload[$name] -cnotmatch '^[a-f0-9]{64}$' -or $proof.binaries.$name -isnot [string] -or
            $proof.binaries.$name -cne $Payload[$name].ToUpperInvariant()) {
            throw "The transfer tests ran against a different $name."
        }
    }
    foreach ($name in 'background.trx','transfer-load.json','transfer-summary.json') {
        if ($proof.reports.$name -isnot [string] -or
            $proof.reports.$name -cne (Get-QualificationHash (Join-Path $Results $name))) {
            throw "Changed transfer evidence: $name"
        }
    }
    $trx = [xml](Get-Content -LiteralPath "$Results\background.trx" -Encoding UTF8 -Raw)
    $tests = Read-BackgroundResults $trx $proof.modes
    if (($tests | ConvertTo-Json -Depth 5 -Compress) -cne ($proof.tests | ConvertTo-Json -Depth 5 -Compress)) {
        throw 'The saved transfer results disagree with the test run.'
    }
    $computed = Read-BackgroundLoad $Results $proof.binaries | ConvertFrom-Json
    $saved = Get-Content -LiteralPath "$Results\transfer-summary.json" -Encoding UTF8 -Raw | ConvertFrom-Json
    if (($computed | ConvertTo-Json -Depth 10 -Compress) -cne ($saved | ConvertTo-Json -Depth 10 -Compress)) {
        throw 'The saved transfer measurements disagree with the samples.'
    }
    if ($PassThru) {
        $warnings = foreach ($workload in $computed.workloads) {
            foreach ($pair in 'verifiedVsOrdinary','backgroundVsVerified','backgroundVsOrdinary','stalledVsBackground') {
                foreach ($metric in 'publication','total') {
                    $comparison = $workload.$pair.$metric
                    if ($comparison.warn) {
                        [ordered]@{ bytes=$workload.bytes; pair=$pair; metric=$metric
                            medianLossPercent=$comparison.medianLossPercent; severe=$comparison.severe }
                    }
                }
            }
        }
        [ordered]@{ source=$proof.source; modes=$proof.modes; tests=$proof.tests; warnings=@($warnings) }
    }
}
