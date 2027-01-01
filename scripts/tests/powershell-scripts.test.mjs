import assert from 'node:assert/strict';
import { summarizeUpdateLoad } from '../summarize-update-load.mjs';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { identityInputs } from '../lib/identity-inputs.mjs';
import { menuLayouts } from './menu-layout-fixture.mjs';
import { missing, pwsh, root } from './powershell-fixture.mjs';

// On Windows the repository's text files are checked out with CRLF line endings, and PowerShell writes its files
// with them too. The patterns below are written with \n.
const readText = file => readFileSync(file, 'utf8').replace(/\r\n/gu, '\n');

test('disposable test homes suppress .NET first-run changes to the user profile', { skip: missing }, () => {
  for (const runner of ['test-background-transfers.ps1', 'test-engine-pilot.ps1']) {
    const script = readText(path.join(root, 'scripts', runner));
    assert.match(script, /set-test-dotnet-home\.ps1[\s\S]*?^\s*(?:& )?dotnet /mu);
    assert.doesNotMatch(script, /\$env:DOTNET_CLI_HOME\s*=/iu);
  }
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    $before = $env:PATH
    foreach ($initial in $null, 'true') {
      $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = $initial
      $work = Join-Path $PWD ('test home ' + [guid]::NewGuid())
      & ./scripts/lib/set-test-dotnet-home.ps1 -WorkRoot $work
      if ($env:DOTNET_CLI_HOME -cne (Join-Path $work 'dotnet') -or $env:PATH -cne $before -or
          $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -cne 'false' -or $env:DOTNET_GENERATE_ASPNET_CERTIFICATE -cne 'false') {
        throw 'Unsafe .NET test environment'
      }
    }
  `]);
  assert.equal(run.status, 0, run.stderr);
});

test('the pilot shares build outputs only within the same checkout', { skip: missing }, () => {
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    $parent = Join-Path $PWD 'shared work'
    $first = Get-PilotBuildRoot $parent $PWD.ProviderPath
    $again = Get-PilotBuildRoot $parent (Join-Path $PWD '.')
    $other = Get-PilotBuildRoot $parent (Join-Path $PWD 'second checkout')
    if (!$first -or $first -ne $again -or $first -eq $other -or (Split-Path $first -Parent) -ne $parent) {
        throw 'Incorrect pilot build directory'
    }
    Write-Output 'isolated'
  `]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.stdout.trim(), 'isolated');
});

test('Debug staging keeps solution and direct project builds distinct', { skip: missing }, () => {
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/transfer-runtime.ps1
    $solution = Join-Path $PWD 'src-winui'
    Get-DebugDesktopDirectory -SolutionDirectory $solution
    Get-DebugDesktopDirectory -SolutionDirectory $solution -ProjectBuild
  `]);
  assert.equal(run.status, 0, run.stderr);
  const paths = run.stdout.trim().split(/\r?\n/u);
  const bin = path.join(root, 'src-winui', 'SimpleFile.App', 'bin');
  const suffix = ['Debug', 'net10.0-windows10.0.19041.0', 'win-x64'];
  assert.deepEqual(paths, [path.join(bin, 'x64', ...suffix), path.join(bin, ...suffix)]);
  const build = readText(path.join(root, 'scripts', 'build-winui-debug.ps1'));
  const testRunner = readText(path.join(root, 'scripts', 'test-background-transfers.ps1'));
  assert.match(build, /Get-DebugDesktopDirectory .* -ProjectBuild:\$Run/u);
  assert.match(testRunner, /Get-DebugDesktopDirectory -SolutionDirectory \$solution/u);
});

test('the background fixture checks space before staging, including the simultaneous desktop copies', { skip: missing }, () => {
  const script = readText(path.join(root, 'scripts', 'test-background-transfers.ps1'));
  assert.match(script, /Assert-BackgroundTestSpace -AvailableBytes \$workDrive\.AvailableFreeSpace -DesktopSmoke:\$DesktopSmoke[\s\S]*?^\$base = \(New-Item/mu);
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/background-evidence.ps1
    $rejected = 0
    foreach ($desktop in $false,$true) {
      $minimum = if ($desktop) { 7GB } else { 4GB }
      Assert-BackgroundTestSpace -AvailableBytes $minimum -DesktopSmoke:$desktop
      foreach ($free in 0,($minimum - 1)) {
        try { Assert-BackgroundTestSpace -AvailableBytes $free -DesktopSmoke:$desktop }
        catch {
          if ($_.Exception.Message -notlike 'Background transfer tests need *-WorkRoot*') { throw }
          $rejected++
          continue
        }
        throw "Accepted insufficient free space ($free)"
      }
    }
    Write-Output $rejected
  `]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.stdout.trim(), '4');
});

test('Release packaging uses only the selected publish output', () => {
  const release = readText(path.join(root, 'scripts', 'build-winui-release.ps1'));
  assert.match(release, /"publish", \$appProject,[\s\S]*?"--output", \$publishDir,/u);
  assert.match(release, /New-WinUIPayload -PublishDir \$publishDir/u);
  assert.doesNotMatch(release, /Find-PublishDirectory|Get-ChildItem .* -Filter publish/u);
});

test('Windows Search requires all four distinct live results even when the runner reports success', { skip: missing }, () => {
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/windows-search-evidence.ps1
    $names = @(
      'LiteralFilenameSearch_DoesNotReturnContentOnlyMatches'
      'SearchIndexAsync_FileTypeFilter_OnlyReturnsMatchingExtensions'
      'SearchIndexAsync_BatchCallback_IsInvoked'
      'SearchIndexAsync_IndexedPath_ReturnsResults_WithCorrectMatchType'
    )
    $rows = foreach ($name in $names) {
      '<UnitTestResult testName="SimpleFile.Tests.LiveWindowsSearchTests.{0}" outcome="Passed"/>' -f $name
    }
    $xml = '<TestRun><Results>' + ($rows -join '') + '</Results>' +
      '<ResultSummary outcome="Completed"><Counters total="4" executed="4" passed="4" failed="0" notExecuted="0"/></ResultSummary></TestRun>'
    Assert-WindowsSearchEvidence ([xml]$xml)
    $rejected = 0
    foreach ($bad in @(
      $xml.Replace($rows[0], '')
      $xml.Replace($rows[0], $rows[1])
      $xml.Replace($names[1], 'UnrelatedTest')
      $xml.Replace('Passed', 'NotExecuted')
      $xml.Replace('passed="4"', 'passed="3"')
      $xml.Replace('executed="4"', 'executed="3"')
      $xml.Replace('failed="0"', 'failed="1"')
      $xml.Replace('notExecuted="0"', 'notExecuted="1"')
      $xml.Replace('Completed', 'Aborted')
    )) {
      try { Assert-WindowsSearchEvidence ([xml]$bad) } catch {
        if ($_.Exception.Message -notlike 'Expected *') { throw }
        $rejected++
        continue
      }
      throw "Accepted invalid search report $bad"
    }
    Write-Output $rejected
  `]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.stdout.trim(), '9');
});

// Each process supplies only the native query result. An invalid package path
// ensures a missing preflight fails the test without starting a build.
for (const [scenario, ok, elevated, size, message] of [
  ['elevated', true, 1, 4, /cannot run as Administrator.*Win\+R/u],
  ['unreadable', false, 0, 4, /could not verify the current process token/u],
  ['short response', true, 0, 0, /could not verify the current process token/u],
]) {
  test(`pilot token preflight rejects ${scenario} before checking build inputs`, {
    skip: missing || (process.platform !== 'win32' && 'Windows token checks require Windows'),
  }, () => {
    const run = pwsh(['-Command', `
      $ErrorActionPreference = 'Stop'
      Add-Type -Namespace SumaFile -Name PilotToken -MemberDefinition @'
public static bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
    int tokenClass, out uint value, uint length, out uint returned) {
    if (token.IsInvalid || tokenClass != 20 || length != 4) throw new System.ArgumentException();
    value = ${elevated}; returned = ${size}; return ${ok};
}
'@
      try {
        & ./scripts/test-engine-pilot.ps1 -WorkRoot $env:TEMP -MaintenanceOnly -OfflinePackages 'relative'
      } catch {
        [Console]::Error.WriteLine($_.Exception.Message)
        exit 17
      }
    `]);
    assert.equal(run.status, 17, run.stderr);
    assert.match(run.stderr, message);
    assert.match(run.stderr, /No pilot tests were started/u);
  });
}

// Build a synthetic TRX with distinct theories and an unrelated optional skip.
// VSTest leaves notExecuted at zero in some runs even with skipped results.
const pilotTrx = `
  function New-TestTrx($modes, $method, $fault) {
    $passed = 0
    $rows = foreach ($suite in (Get-PilotScenarioRequirements $modes).Values) {
      foreach ($test in $suite.GetEnumerator()) {
        $prefix = if ($test.Key.Contains('.')) { 'SimpleFile.Tests.' } else { 'SimpleFile.Tests.LocalCopyPilotTests.' }
        foreach ($index in 1..$test.Value) {
          $outcome = 'Passed'
          $name = $prefix + $test.Key + "(case: $index)"
          if ($test.Key -eq $method -and $index -eq 1) {
            switch ($fault) {
              'missing' { $name = 'Other.Tests.' + $name }
              'duplicate' { $name = $prefix + $test.Key + '(case: 2)' }
              'skip' { $outcome = 'NotExecuted' }
            }
          }
          if ($outcome -eq 'Passed') { $passed++ }
          '<UnitTestResult outcome="{0}" testName="{1}"/>' -f $outcome, $name
        }
      }
    }
    $rows += '<UnitTestResult outcome="NotExecuted" testName="Hardware.OptionalDrive"/>'
    $total = $rows.Count
    if ($fault -eq 'counter') { $total++ }
    $counts = '<Counters total="{0}" executed="{1}" passed="{1}" failed="0" notExecuted="0"/>' -f $total, $passed
    [xml]('<TestRun><Results>{0}</Results><ResultSummary outcome="Completed">{1}</ResultSummary></TestRun>' -f ($rows -join ''), $counts)
  }
`;

// Pin the expected counts once for both the TRX reader and the saved report.
const expectedPilotScenarios = {
  DesktopSmoke: 21, Journey: 50, Settings: 29, Replay: 48, Preservation: 43, CrashRecovery: 55,
  Publication: 38, CheckedSetup: 44,
};

test('pilot evidence requires distinct passing rows for every requested suite', { skip: missing }, () => {
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    ${pilotTrx}
    $minimal = @{delta=$true; maintenanceOnly=$true}
    $proof = Get-PilotTestSummary (New-TestTrx $minimal) $minimal
    if (($proof.scenarios.Keys -join ',') -cne 'CheckedSetup,Publisher,Journey,Settings,Feed,Delta,Portable,Retention,Preservation' -or
        $proof.counts.skipped -ne 1) { throw 'Unexpected core suites' }
    $all = @{delta=$true; bridge=$true; desktopSmoke=$true; soak=$true; msi=$true}
    $proof = Get-PilotTestSummary (New-TestTrx $all) $all
    $expected = '${JSON.stringify(expectedPilotScenarios)}' | ConvertFrom-Json
    foreach ($suite in $expected.PSObject.Properties) {
      if ($proof.scenarios[$suite.Name] -ne $suite.Value) { throw "Missing cases in $($suite.Name)" }
    }
    foreach ($method in @(
      'UpdateInstallGuardTests.FailedSaveStopsTheUpdateBeforeLaunch'
      'UpdateSettingsCheckpointTests.MissingDatabaseAndPendingJournalNeverCreateOrRepairAProfile'
      'UpdateActivationTests.StartupRefusesStaleConsentAndPreservesTheLatestUserWrites'
      'ManagedTransactionJourneySignedPreparationSurvivesLostCopyAndConflictClient'
      'ManagedTransactionJourneyRequiresAReadableWorkspaceBeforeTrial'
      'ManagedTransactionJourneyProtectsReadableWorkspaceCopies'
      'ManagedTransactionJourneyReturnsToOldCodeWithNewData'
      'ManagedTransactionJourneyFencesSettingsAndWorkspaceBackup'
      'CheckedUpdateOfferRefusesDriftOverTheOrdinaryPipe'
      'CheckedUpdateOfferBindsTheSavedProfileOverTheOrdinaryPipe'
      'ManagedTransactionJourneyLeavesLegacyCommandsUnchanged'
      'ManagedTransactionJourneyKeepsPausedCopyBeyondRecentHistory'
      'ManagedTransactionFolderRequiresTheCandidateReaderBeforeTrial'
      'ManagedTransactionFolderPreservesIdentitiesAcrossHandoff'
      'ManagedTransactionFolderRejectsUnsettledOrProductionOnlyLayouts'
      'ManagedTransactionMoveDefersAfterSupervisedLossWithoutRetryingAcceptance'
      'ManagedTransactionPreservationRequiresCandidateAndRollbackReaders'
      'ManagedTransactionPreservationDefersWithUnclassifiedStage'
      'ManagedTransactionSnapshotDefersInconsistentHistory'
      'ManagedTransactionSnapshotChecksPartialReplay'
      'ManagedTransactionStagedInterruptionRefusesChangedEvidence'
      'CatalogInitializationRestartsWithoutLosingTheProposal'
      'EngineHandoffRecoversAFrozenQueueAfterTheFirstOwnerExits'
      'MigrationPreservesOperationReceiptAndUndoAcrossRestarts'
      'LocalReplaceInterruptedHistoryProtectsEachFileAndBlocksReexecution'
      'LocalVerifiedMoveInterruptedHistoryNeverReplaysEitherRename'
      'LocalPublicationRechecksAcceptanceBeforeRename'
      'LocalPublicationRechecksAcceptanceBeforeFolderCreation'
      'LocalPublicationRechecksTheCommittedStageAfterAWait'
      'LocalPublicationKeepsTheSourceWhenMoveEvidenceChanges'
      'LocalPublicationPreservesBothObjectsIfTheExchangeJournalChanges'
      'LocalPublicationProtectsCopyHistoryBeforeRename'
      'LocalPublicationProtectsMoveHistoryBeforeRename'
      'LocalPublicationProtectsReplacementHistoryAtBothRenames'
      'LocalPublicationProtectsVerifiedMoveHistoryBeforeRestore'
      'LocalPublicationLeavesHistoryPendingIfEvidenceChangesAfterRename'
      'LocalPublicationChecksStageAtReceiptCommit'
      'LocalPublicationChecksReplacementAtReceiptCommit'
      'LocalPublicationChecksRetiredSourceAtReceiptCommit'
      'SharedRefreshProjectsOnlyTheReceiptsAtItsOriginalWatermark'
      'SharedReplaySurvivesLostAckReplyWithoutDuplicatingHistory'
      'CopyRetentionPreservesPinnedReplayAndHistoryAcrossRestarts'
      'CopyRetentionWaitsForANewOwnerAfterExplicitThaw'
      'CopyRetentionReplaysFailureEvenWhenDestinationBecomesFree'
      'CopyRetentionPreservesUnresolvedOrUnprojectedReceipts'
      'CopyRetentionRequiresUnambiguousProjection'
      'SharedProjectionBindsColumnsByNameBeforeAcknowledging'
      'SharedProjectionDoesNotAcknowledgeAlteredHistory'
      'AcknowledgementRefusesAnInconsistentWriter'
      'SharedProjectionRefusesAnotherOutcomeForTheSameIntent'
      'SharedProjectionRechecksTheTicketAfterReadingAPage'
      'SharedProjectionRefusesAnAckMissingFromTheTicket'
      'SharedProjectionChecksBothRevisionsOnAnAckOnlyPage'
      'SharedProjectionRechecksSettledHistory'
      'SharedProjectionBindsReplayColumnsByName'
      'ManagedTransactionDeltaChecksSegmentBoundariesAndFallback'
      'ManagedTransactionDeltaLoadPairRequiresBothRevisionsAndOriginalBytes'
      'ManagedTransactionJourneyJ5RepairsBaseBeforeRecoveringActivation'
      'ManagedTransactionReadsAcrossPublicationButRefusesAHeldJournal'
      'ManagedTransactionSettingsReattachesToOnlyTheCapturedPause'
      'ManagedTransactionDoesNotReinitializeADamagedJournal'
      'ManagedTransactionEnrollmentPreservesAnOrphanedJournal'
      'ManagedTransactionRefusesToReplaceAChangedSelection'
      'ManagedTransactionRecoveryStopsIfTheRollbackSelectionIsReplaced'
      'ManagedTransactionPreservesUnexpectedSelectionStreams'
      'ManagedTransactionPublicationPreservesLateArrivals'
      'ManagedTransactionSettingsRecoversOnlyTheObservedWorker'
      'ManagedTransactionSettingsPreparesSignedBundlesBeforeRequestingApproval'
      'ManagedTransactionSettingsChecksFreshHeadAndNeverInstallsAnUnverifiedStage'
      'ManagedTransactionSettingsRejectsUnownedOrStalePreparation'
      'ManagedTransactionSettingsSurvivesWindowLossDuringSignedPreparationAndCopy'
      'ManagedTransactionSettingsWindowClosesAndReopensOnTheSameDrain'
      'ManagedTransactionFeedMeasuresEachDirectUpdateAgainstItsOwnFullDownload'
      'ManagedTransactionDeltaFeedMatchesFull'
      'ManagedTransactionPublisherRejectsInvalidTransition'
      'ManagedTransactionPublisherRequiresReattestedWorker'
      'ManagedTransactionPortableRejectsReusedPathWithoutCreatingLocks'
      'ManagedTransactionMsiPreservesEveryFeatureSelection'
      'ManagedTransactionRetentionConsumesPermissionBeforeDeletion'
      'ManagedTransactionPortableRequiresOriginalVolumeAndPathAfterInterruption'
      'ManagedTransactionRetentionCollectsOnlyVerifiedPriorSelection'
      'ManagedTransactionDeltaBridgeReplaysOnceAndAcceptsNewWork'
      'ManagedTransactionJourneyJ6BridgeRepairAndUpgradeProtectUserData'
      'ManagedTransactionMsiChecksAgainAfterTransfer'
      'ManagedTransactionWorkerRefreshChangesOnlyTheNextInvocation'
      'ClassicWindowShowsNativeMenusAtBothWidths'
    )) {
      foreach ($fault in 'skip','missing') {
        try {
          $null = Get-PilotTestSummary (New-TestTrx $all $method $fault) $all
          throw "Accepted $fault $method"
        } catch {
          if ($_.Exception.Message -notlike "Missing, duplicate or skipped *.$method scenarios.*") { throw }
        }
      }
    }
    foreach ($fault in 'duplicate','counter') {
      try {
        $null = Get-PilotTestSummary (New-TestTrx $all ManagedTransactionDeltaFeedMatchesFull $fault) $all
        throw "Accepted $fault"
      } catch {
        if ($_.Exception.Message -notlike 'Missing,*') { throw }
      }
    }
    exit 0
  `]);
  assert.equal(result.status, 0, result.stderr);
});

function deltaFixture(corpus, target) {
  const basis = 'b'.repeat(64);
  const Plans = ['full', 'whole', 'delta'].map((Kind, index) => ({
    Kind, Base: index === 0 ? null : basis, Length: 90 - index * 25, Sha256: 'a'.repeat(64),
  }));
  const samples = [false, true].flatMap(copying => Plans.map(({ Kind, Length }) => ({
    copying, delivery: {
      Kind, MetadataBytes: 10, EstimatedBytes: Length + 10, RequestedBytes: Length + 10, Attempts: 1, PacedChunks: 0,
    },
    PayloadBytes: Length, ReusedBytes: Kind === 'full' ? 0 : 20, stagedBytes: 200,
    stageMs: 3, copyAndStageMs: copying ? 4 : 0, concurrentCopyBytes: copying ? 16 * 1024 ** 2 : 0,
    testHostCpuMs: 1, testHostLifetimePeakRssBytes: 5000,
    workers: Kind === 'delta' ? [{ CpuMs: 1, PeakWorkingSetBytes: 500 }] : [],
  })));
  return { version: 1, corpus, basis, target, creationMs: 2, Plans, samples };
}

function combinedFixture(target, rounds = 20) {
  const costs = { copy: 0, full: 100, whole: 75, delta: 50 };
  const summary = Object.keys(costs).map(mode => ({
    mode, count: rounds, overlap: mode === 'copy' ? 0 : rounds,
    admissionP95Ms: Math.ceil(rounds * 0.95) - 1, copyP95Ms: 2,
    stageP95Ms: mode === 'copy' ? 0 : 3, maxWorkingSet: 5000, maxHandles: 120,
  }));
  const samples = Array.from({ length: rounds * 4 }, (_, index) => {
    const Round = Math.floor(index / 4);
    const { mode, stageP95Ms } = summary[(Round + index) % 4];
    return {
      Mode: mode, Round, AdmissionMs: Round, CopyMs: 2, StageMs: stageP95Ms, RequestedBytes: costs[mode],
      PacedChunks: mode === 'copy' ? 0 : 1, HostCpuMs: 1, WorkingSet: 5000, Handles: 120,
      Worker: mode === 'delta' ? { CpuMs: 1, PeakWorkingSetBytes: 500 } : null,
    };
  });
  return { target, copyBytes: 8 * 1024 ** 2, rounds, summary, samples };
}

test('update load pairs each copy with its own control and reports missing worker samples', () => {
  const report = combinedFixture('a'.repeat(64));
  for (const row of report.samples) {
    row.CopyMs = 1 + row.Round;
    if (row.Mode !== 'delta') continue;
    if (row.Round < 4) row.CopyMs *= 2;
    else row.PacedChunks = 0;
    row.Worker.PeakWorkingSetBytes = null;
  }
  const impact = summarizeUpdateLoad(report);
  const delta = impact.comparisons.find(row => row.mode === 'delta');
  assert.equal(impact.worker.missingPeaks, 20);
  assert.equal(impact.worker.maxObservedBytes, null);
  assert.equal(delta.overlap, 4);
  assert.equal(delta.allRounds.warn, false);
  assert.equal(delta.overlappingRounds.medianLossPercent, 50);
  assert.equal(delta.overlappingRounds.severe, true);
  for (const row of report.samples.filter(row => row.Mode === 'delta' && row.Round >= 2)) row.PacedChunks = 0;
  assert.equal(summarizeUpdateLoad(report).comparisons[2].overlappingRounds, null);
  report.samples[1].CopyMs = 0;
  assert.throws(() => summarizeUpdateLoad(report), /copy duration/u);
  report.samples[1] = report.samples[0];
  assert.throws(() => summarizeUpdateLoad(report), /Duplicate/u);
});

test('candidate evidence compares the menu probe, staged manifests and packaged plugins', { skip: missing }, () => {
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3.0
    . ./scripts/lib/candidate-evidence.ps1
    function New-Inputs {
        $manifestSet = @()
        $staged = @()
        $hashes = @{}
        foreach ($id in @('') + $script:BundledPluginIds) {
            $name = if ($id) { "$id\plugin.json" } else { 'bundled.json' }
            $hash = 'abcd'.Substring($hashes.Count,1) * 64
            $hashes["plugins\$name"] = $hash
            $staged += [pscustomobject]@{ path="menu-manifests\$name"; sha256=$hash.ToUpperInvariant() }
            if ($id) { $manifestSet += [pscustomobject]@{ Id=$id; Sha256=$hash } }
        }
        @{ Files=$staged; Report=[pscustomobject]@{ Manifests=$manifestSet }; Payload=$hashes }
    }
    $sample = New-Inputs
    $result = Get-CandidateMenuInputs @sample
    if ($result.Count -ne 4 -or $result['plugins\bundled.json'] -cne ('a' * 64)) { throw 'Missing digests.' }
    foreach ($case in 'manifest','bundle','count','payload','missing','retired','mode','duplicate','ignored') {
        $sample = New-Inputs
        switch ($case) {
            'manifest' { $sample.Report.Manifests[0].Sha256='e'*64 }
            'bundle' { $sample.Files[0].sha256='E'*64 }
            'count' { $sample.Files += $sample.Files[2] }
            'payload' { $sample.Payload['plugins\com.sumafile.git\plugin.json']='e'*64 }
            'missing' { $sample.Payload.Remove('plugins\bundled.json') }
            'retired' { $sample.Report.Manifests[1].Id='com.sumafile.git' }
            'mode' { $sample.Report=$null }
            'duplicate' { $sample.Files[1]=$sample.Files[2] }
            'ignored' { $sample.Files[1].path='menu-manifests\..\other.json' }
        }
        try { $null = Get-CandidateMenuInputs @sample } catch { continue }
        throw "Accepted inconsistent menu $case"
    }
    Write-Output 'matched'
  `]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.stdout.trim(), 'matched');
});

test('pilot evidence separates reports and detects a same-size build change', { skip: missing }, t => {
  const dir = mkdtempSync(path.join(tmpdir(), 'pilot-evidence-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const apphost = deltaFixture('recompiled-apphost', 'c'.repeat(64));
  const reports = {
    'delta-measurements.json': deltaFixture('compiled-probes-and-edited-data', 'd'.repeat(64)),
    'delta-apphost.json': apphost,
    'combined-load.json': combinedFixture(apphost.target),
    'menu-0123456789abcdef0123456789abcdef.json': { passed: true, openMilliseconds: Array(16).fill(10), layouts: menuLayouts() },
    'feed-measurements.json': {
      version: 1, unit: 'fixture response body bytes',
      samples: [1, 2, 3].flatMap(baseline => [false, true].map(includeData => ({
        baseline, includeData, target: 'a'.repeat(64), selected: 100, metadata: 20, fullBytes: 120, directBytes: 30, reused: 90,
        directMs: 2, fullMs: 3,
      }))),
    },
  };
  for (const baseline of [1, 2, 3, 4]) {
    reports[`bundle-feed-${baseline}.json`] = {
      version: 1, baseline, basis: 'a'.repeat(64), target: 'b'.repeat(64),
      kind: baseline === 1 ? 'full' : 'delta', cache: 5, metadata: 12, body: 15, total: 27,
      full: 120, direct: baseline === 1 ? 120 : 30, reused: baseline === 1 ? 0 : 90,
    };
  }
  for (const [name, report] of Object.entries(reports)) writeFileSync(path.join(dir, name), JSON.stringify(report));
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    ${pilotTrx}
    . ./scripts/lib/candidate-evidence.ps1
    function Get-PilotInputs { [pscustomobject]@{head='a'*40; files=2; sha256='b'*64} }
    function dotnet { 'fixture' }
    function rustc { 'fixture' }
    $stage = Join-Path $env:TEST_ROOT stage
    New-Item -ItemType Directory -Path $stage | Out-Null
    $binary = Join-Path $stage test.exe
    Set-Content $binary old
    $hostFolder = Join-Path $env:TEST_ROOT test-host
    New-Item -ItemType Directory -Path $hostFolder | Out-Null
    Set-Content (Join-Path $hostFolder 'SimpleFile.Tests.dll') tests
    foreach ($name in 'SimpleFile.Core.dll','SimpleFile.Ipc.dll') {
        Set-Content (Join-Path $stage $name) old
        Set-Content (Join-Path $hostFolder $name) old
    }
    $runner = Get-PilotTestHost $stage $hostFolder
    foreach ($name in 'SimpleFile.Core.dll','SimpleFile.Ipc.dll') {
        Set-Content (Join-Path $hostFolder $name) new
        try {
            $null = Get-PilotTestHost $stage $hostFolder
            throw 'Accepted a different launcher.'
        } catch {
            if ($_.Exception.Message -notlike 'Pilot launcher and test host differ*') { throw }
        }
        Set-Content (Join-Path $hostFolder $name) old
    }
    $before = @(Get-PilotBinaries $stage)
    $modes = @{delta=$true; desktopSmoke=$true; soak=$true; soakRounds=20; bridge=$true; msi=$true;
        maintenanceOnly=$false; menuLoad=$false; menuManifests=$false; bridgePackages=$false}
    foreach ($change in $true,$false) {
        $results = Join-Path $env:TEST_ROOT $(if ($change) { 'refused' } else { 'results' })
        New-Item -ItemType Directory -Path $results | Out-Null
        (New-TestTrx $modes).Save((Join-Path $results pilot.trx))
        Set-Content $binary $(if ($change) { 'new' } else { 'old' })
        Get-ChildItem -LiteralPath $env:TEST_ROOT -Filter '*.json' | Copy-Item -Destination $stage
        try {
            Write-PilotEvidence $stage $results (Get-PilotInputs) $before $modes $runner
            if ($change) { throw 'Accepted changed build' }
        } catch {
            if (!$change -or $_.Exception.Message -notlike 'The tested build changed*') { throw }
        }
    }
    $source = Get-PilotInputs
    $candidate = Read-CandidatePilot $results $source
    if ($candidate.tests.skipped -ne 1 -or !$candidate.scenarios.Preservation) { throw 'Missing pilot observations' }
    $path = Join-Path $results 'pilot-evidence.json'
    $original = Get-Content -LiteralPath $path -Raw
    if ($candidate.loadImpact.rounds -ne 20 -or $candidate.loadSummary.Count -ne 4) { throw 'Missing paired observations' }
    function Assert-BackgroundPackageResults { @{source=$source; modes=@{}; tests=@{passed=1}; warnings=@()} }
    Set-Content -LiteralPath (Join-Path $env:TEST_ROOT 'background-evidence.json') '{}'
    $runs = Read-CandidateRuns $env:TEST_ROOT $results $source @{}
    Assert-CandidateRunsUnchanged $env:TEST_ROOT $results $source @{} $runs
    [IO.File]::AppendAllText($path, ' ')
    try {
        Assert-CandidateRunsUnchanged $env:TEST_ROOT $results $source @{} $runs
        throw 'Accepted changed pilot proof'
    } catch {
        if ($_.Exception.Message -notlike 'The pilot evidence changed*') { throw }
    }
    foreach ($case in 'revision','count','bytes','missing','partial','short','altered','scope','stale','summary',
        'launcher','host','test assembly','duplicate library','impact') {
        $record = $original | ConvertFrom-Json
        switch ($case) {
            'revision' { $record.source.head = 'f'*40 }
            'count' { $record.source.files++ }
            'bytes' { $record.source.sha256 = 'f'*64 }
            'missing' { $record.reports.PSObject.Properties.Remove('pilot.trx') }
            'partial' { $record.modes.msi = $false }
            'short' { $record.modes.soakRounds = 4 }
            'altered' { $record.reports.'pilot.trx' = '0'*64 }
            'scope' { $record.releaseQualified = $true }
            'stale' { $record.scenarios.Preservation-- }
            'launcher' { ($record.files | Where-Object path -eq 'SimpleFile.Core.dll').sha256 = '0'*64 }
            'host' { $record.testHost.'SimpleFile.Ipc.dll' = '0'*64 }
            'test assembly' { $record.testHost.PSObject.Properties.Remove('SimpleFile.Tests.dll') }
            'duplicate library' { $record.files += @($record.files | Where-Object path -eq 'SimpleFile.Core.dll') }
            'summary' { $record.combinedLoad.samples[0].Round++ }
            'impact' { $record.loadImpact.comparisons[0].allRounds.warn = $true }
        }
        $record | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $path
        try { $null = Read-CandidatePilot $results $source } catch { continue }
        throw "Accepted mismatched candidate input $case."
    }
    [IO.File]::WriteAllText($path, $original)
    $file = Join-Path $results 'bundle-feed-3.json'
    $row = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    $row.total++
    $row | ConvertTo-Json | Set-Content -LiteralPath $file
    try {
        Assert-CandidateRunsUnchanged $env:TEST_ROOT $results $source @{} $runs
        throw 'Accepted changed bundle report'
    } catch {
        if ($_.Exception.Message -notlike 'Changed pilot evidence*') { throw }
    }
    try {
        Read-PilotBundleFeed $results
        throw 'Accepted mismatched bundle totals'
    } catch {
        if ($_.Exception.Message -notlike 'Inconsistent bundle feed comparison*') { throw }
    }
    exit 0
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(result.status, 0, result.stderr);
  const record = JSON.parse(readFileSync(path.join(dir, 'results', 'pilot-evidence.json'), 'utf8'));
  assert.equal(record.releaseQualified, false);
  assert.deepEqual(record.files.map(f => f.path), ['SimpleFile.Core.dll', 'SimpleFile.Ipc.dll', 'test.exe']);
  assert.match(record.testHost['SimpleFile.Tests.dll'], /^[0-9A-F]{64}$/);
  for (const entry of record.files.filter(f => f.path.endsWith('.dll'))) {
    assert.equal(record.testHost[entry.path], entry.sha256);
  }
  assert.equal(record.comparisons.length, 2);
  assert.deepEqual(record.bundleFeed.map(row => row.kind), ['full', 'delta', 'delta', 'delta']);
  assert.equal(record.combinedLoad.samples.length, 80);
  for (const [name, count] of Object.entries(expectedPilotScenarios)) {
    assert.equal(record.scenarios[name], count, name);
  }
  assert.equal(record.pilotTests.skipped, 1);
});

test('pilot evidence rejects mismatched plans, costs, targets, rounds and summaries', { skip: missing }, t => {
  const dir = mkdtempSync(path.join(tmpdir(), 'pilot-comparison-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const apphost = deltaFixture('recompiled-apphost', 'c'.repeat(64));
  writeFileSync(path.join(dir, 'delta.json'), JSON.stringify(apphost));
  writeFileSync(path.join(dir, 'load.json'), JSON.stringify(combinedFixture(apphost.target)));
  writeFileSync(path.join(dir, 'combined-load.json'), JSON.stringify(combinedFixture(apphost.target, 24)));
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    $dir = $env:TEST_ROOT
    $apphost = Read-PilotDeltaComparison $dir 'delta.json' 'recompiled-apphost'
    foreach ($fault in 'corpus','plan','target','payload','estimate','missing','duplicate','worker') {
        $report = Get-Content (Join-Path $dir 'delta.json') -Raw | ConvertFrom-Json
        switch ($fault) {
            'corpus' { $report.corpus = 'compiled-probes-and-edited-data' }
            'plan' { $report.Plans[1].Base = $report.target }
            'target' { $report.target = $report.basis }
            'payload' { $report.samples[3].PayloadBytes++ }
            'estimate' { $report.samples[4].delivery.EstimatedBytes++ }
            'missing' { $report.samples = $report.samples[0..4] }
            'duplicate' { $report.samples[0] = $report.samples[3] }
            'worker' { $report.samples[2].workers[0].CpuMs = -1 }
        }
        $report | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $dir 'modified.json')
        try {
            $null = Read-PilotDeltaComparison $dir 'modified.json' 'recompiled-apphost'
            throw "Accepted fault $fault"
        } catch {
            if ($_.Exception.Message -notmatch '^In(complete|consistent) .*modified.json') { throw }
        }
    }
    $null = Read-PilotCombinedLoad $dir $apphost 24
    try {
        $null = Read-PilotCombinedLoad $dir $apphost 40
        throw 'Accepted a shortened soak'
    } catch {
        if ($_.Exception.Message -notlike 'Incomplete combined load*') { throw }
    }
    foreach ($fault in 'target','round','order','cost','control','summary','pace') {
        $report = Get-Content (Join-Path $dir 'load.json') -Raw | ConvertFrom-Json
        switch ($fault) {
            'target' { $report.target = $apphost.basis }
            'round' { $report.samples[2].Round = 1 }
            'order' { $report.samples[0],$report.samples[1] = $report.samples[1],$report.samples[0] }
            'cost' { $report.samples[65].RequestedBytes++ }
            'control' { $report.samples[0].RequestedBytes++ }
            'summary' { $report.summary[2].admissionP95Ms++ }
            'pace' { $report.samples[1].PacedChunks = 0 }
        }
        $report | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $dir 'combined-load.json')
        try {
            $null = Read-PilotCombinedLoad $dir $apphost
            throw "Accepted load fault $fault"
        } catch {
            if ($_.Exception.Message -notmatch '^(Incomplete|Inconsistent|Missing) .*load') { throw }
        }
    }
    exit 0
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(result.status, 0, result.stderr);
});

test('pilot feed evidence requires all direct pairs and consistent totals', { skip: missing }, t => {
  const dir = mkdtempSync(path.join(tmpdir(), 'pilot-feed-evidence-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const result = pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/pilot-evidence.ps1
    $file = Join-Path $env:TEST_ROOT 'feed-measurements.json'
    $samples = foreach ($base in 1..3) {
        foreach ($component in $true,$false) {
            @{baseline=$base; includeData=$component; target=('a'*64); selected=100; metadata=20;
              fullBytes=120; directBytes=30; reused=90; directMs=2; fullMs=3}
        }
    }
    $report = @{version=1; unit='fixture response body bytes'; samples=$samples}
    $refused = 0
    foreach ($fault in 'none','bytes','missing') {
        if ($fault -eq 'bytes') { $samples[0].directBytes++ }
        if ($fault -eq 'missing') { $report.samples=$samples[1..5] }
        $report | ConvertTo-Json -Depth 4 | Set-Content $file
        try {
            $null = Read-PilotFeedComparison $env:TEST_ROOT
            if ($fault -ne 'none') { throw 'Invalid comparison accepted' }
        } catch {
            if ($fault -eq 'none' -or $_.Exception.Message -notmatch '^In(complete|consistent) direct feed') { throw }
            $refused++
        }
    }
    if ($refused -ne 2) { throw 'Missing feed comparison refusals' }
    exit 0
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(result.status, 0, result.stderr);
});

test('build and test entry points use PowerShell 7', () => {
  const scripts = JSON.parse(readText(path.join(root, 'package.json'))).scripts;
  for (const [name, command] of Object.entries(scripts)) {
    if (command.includes('.ps1')) {
      assert.match(command, /^scripts\\run-pwsh\.cmd (?:-ExecutionPolicy Bypass )?-File scripts\/\S+\.ps1(?: |$)/u, name);
    }
  }
  // Match invocations, including quoted program names and workflow shells.
  // The pinned plugin producer also uses a legacy filename as a copy destination.
  const legacy = [
    /\bpowershell(?:\.exe)?['"]?[ \t]+-[a-z]/iu,
    /(?:Invoke-Native|Start-Process|shell:)\s+['"]?powershell(?:\.exe)?\b/iu,
    /(?:spawn(?:Sync)?|execFile(?:Sync)?|ProcessStartInfo|Command::new)\(\s*['"]powershell(?:\.exe)?['"]/iu,
    /WindowsPowerShell\\v1\.0\\powershell\.exe/iu,
  ];
  const tooling = /^(?:package\.json|scripts\/.*\.(?:ps1|mjs|cmd)|\.github\/(?:workflows|actions)\/.*\.ya?ml)$/u;
  const tests = /^(?:(?:src-winui|tools)\/[^/]+Tests\/.*\.(?:cs|ps1)|crates\/simplefile-service\/.*\.rs)$/u;
  for (const file of identityInputs(root)) {
    if (!tooling.test(file) && !tests.test(file)) continue;
    if (!existsSync(path.join(root, file))) continue;
    const lines = readText(path.join(root, file)).split('\n');
    const commands = lines.filter(line => !/^\s*(?:#|\/\/|rem )/iu.test(line)).join('\n');
    for (const pattern of legacy) assert.doesNotMatch(commands, pattern, file);
  }
});

test('PowerShell scripts parse and entry points require version 7 or later', { skip: missing }, () => {
  // Git still lists a removed script until its deletion is staged.
  const files = [...identityInputs(root)].filter(file => file.toLowerCase().endsWith('.ps1') && existsSync(path.join(root, file)));
  const parsed = pwsh(['-Command', `
    $files = @([Console]::In.ReadToEnd() | ConvertFrom-Json)
    $found = @()
    foreach ($file in $files) {
      $tokens = $null; $errors = $null
      $ast = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path -LiteralPath $file).ProviderPath, [ref]$tokens, [ref]$errors)
      $version = $ast.ScriptRequirements.RequiredPSVersion
      if (($version -or $file -notlike 'scripts/lib/*') -and $version.Major -lt 7) {
        $found += "$($file) requires a PowerShell 7 version directive"
      }
      foreach ($e in $errors) { $found += "$($file):$($e.Extent.StartLineNumber): $($e.Message)" }
    }
    "files $($files.Count)"
    $found
  `], { input: JSON.stringify(files) });
  assert.equal(parsed.status, 0, parsed.stderr);
  const lines = parsed.stdout.trim().split(/\r?\n/u);
  assert.match(lines[0], /^files \d+$/u);
  assert.ok(Number(lines[0].slice(6)) >= 20, 'the scripts were found');
  assert.deepEqual(lines.slice(1), [], 'no script has a syntax error');
});

// One line of the benchmark for each of the cases the script puts beside robocopy, as the program prints them.
const benchmarkLines = [
  'SumaFile transfer benchmark: here to there, 1 runs per case, mode automatic',
  'small-one-folder         flush on     100 files       0.4 MiB  median    0.067 s (of 0.067)      1493 files/s      5.8 MiB/s  per file: Open 2.00 = 15.0 Windows calls',
  'small-one-folder         flush off    100 files       0.4 MiB  median    0.036 s (of 0.036)      2778 files/s     10.9 MiB/s  per file: Open 2.00 = 14.0 Windows calls',
  'one-large-file           flush on       1 files      16.0 MiB  median    0.188 s (of 0.188)         5 files/s     85.1 MiB/s  per file: Open 3.00 = 60.0 Windows calls',
  'one-large-file           flush off      1 files      16.0 MiB  median    0.058 s (of 0.058)        17 files/s    275.9 MiB/s  per file: Open 3.00 = 59.0 Windows calls',
  'one-large-file-no-cache  flush on       1 files      16.0 MiB  median    0.112 s (of 0.112)         9 files/s    142.9 MiB/s  per file: Open 3.00 = 60.0 Windows calls',
  'one-large-file-no-cache  flush off      1 files      16.0 MiB  median    0.028 s (of 0.028)        36 files/s    571.4 MiB/s  per file: Open 3.00 = 59.0 Windows calls',
  'one-large-file-checkpoints flush on       1 files      16.0 MiB  median    0.201 s (of 0.201)         5 files/s     79.6 MiB/s  per file: Open 4.00 = 66.0 Windows calls',
  'one-large-file-checkpoints flush off      1 files      16.0 MiB  median    0.090 s (of 0.090)        11 files/s    177.8 MiB/s  per file: Open 4.00 = 65.0 Windows calls',
];

test('the measuring script runs from its first line to its report', { skip: missing }, () => {
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-measure-test-'));
  try {
    const [source, destination] = [path.join(work, 'from'), path.join(work, 'to')];
    mkdirSync(source);
    mkdirSync(destination);
    const report = path.join(work, 'report.md');
    // The benchmark is a program; a script that prints its lines and ends with its exit code stands in for it.
    const benchmark = path.join(work, 'benchmark.ps1');
    writeFileSync(benchmark, `${benchmarkLines.map(line => `'${line}'`).join('\n')}\n$env:SUMAFILE_BENCH_MEDIUM_FILES | Set-Content -LiteralPath '${path.join(work, 'medium.txt')}'\nexit 0\n`);
    // Robocopy and the Windows inventory exist only on Windows: stand-ins of the same names, so that the script
    // runs the same lines everywhere.
    const driver = path.join(work, 'run.ps1');
    writeFileSync(driver, `
      $ErrorActionPreference = 'Stop'
      function global:robocopy { param($From, $To) Copy-Item -LiteralPath $From -Destination $To -Recurse -Force; $global:LASTEXITCODE = 1 }
      function global:Get-CimInstance { [pscustomobject]@{ Caption = 'a test system'; Name = 'a test processor' } }
      & '${path.join(root, 'scripts', 'measure-transfers.ps1')}' -Source '${source}' -Destination '${destination}' -Benchmark '${benchmark}' -Runs 1 -SmallFiles 100 -MediumFiles 2 -LargeMiB 16 -Report '${report}'
    `);
    const run = pwsh(['-File', driver]);
    assert.equal(run.status, 0, `${run.stdout}\n${run.stderr}`);

    const text = readText(report);
    const section = name => {
      const from = text.indexOf(`## ${name}\n`);
      assert.ok(from >= 0, `the report has a section for ${name}`);
      const to = text.indexOf('\n## ', from + 1);
      return text.slice(from, to < 0 ? undefined : to);
    };
    assert.match(text, /Each case was copied once; /u);
    // SumaFile with the cache bypass is a row of the large file's table, beside robocopy /J: not a case of its own.
    const large = section('one-large-file');
    assert.match(large, /\n1 file, 16\.0 MiB\.\n/u);
    for (const row of [
      'SumaFile, flush on', 'SumaFile, flush off', 'SumaFile, flush on, no Windows cache',
      'SumaFile, flush off, no Windows cache', 'robocopy /MT:8', 'robocopy /MT:8 /J (no Windows cache)',
      'Copy-Item (the copy function of Windows)',
    ]) {
      assert.ok(large.includes(`| ${row} |`), `a row for ${row}`);
    }
    assert.doesNotMatch(text, /## one-large-file-no-cache/u);
    // So are the rows with a checkpoint for every 64 MiB.
    assert.doesNotMatch(text, /## one-large-file-checkpoints/u);
    assert.match(large, /\| SumaFile, flush on, a checkpoint every 64 MiB \| 0\.201 \| 5 \| 79\.6 \| 0\.201 \|/u);
    assert.match(large, /\| SumaFile, flush off, a checkpoint every 64 MiB \| 0\.090 \| 11 \| 177\.8 \| 0\.090 \|/u);
    assert.match(large, /\| SumaFile, flush on, no Windows cache \| 0\.112 \| 9 \| 142\.9 \| 0\.112 \|/u);
    // The trees the script builds for robocopy have the sizes it was asked for, and the benchmark is told the same.
    assert.match(section('small-one-folder'), /\n100 files, 0\.4 MiB\.\n/u);
    assert.match(section('medium-files'), /\n2 files, 6\.0 MiB\.\n/u);
    assert.equal(readFileSync(path.join(work, 'medium.txt'), 'utf8').trim(), '2');
    // What it made beside the two folders is gone.
    assert.deepEqual(readdirSync(source), []);
    assert.deepEqual(readdirSync(destination), []);
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});

// The script that shares a folder of the machine with itself and runs the server-side copy tests on it. A share
// needs Windows and an administrator; here the commands that make and remove it, and cargo, are stand-ins of the
// same names, so that the script's own lines run: what it tells the tests, what it cleans up, how it fails.
function runShareScript(work, stubs) {
  const driver = path.join(work, 'run.ps1');
  writeFileSync(driver, `
    $ErrorActionPreference = 'Stop'
    $env:TEMP = '${work}'; $env:TMPDIR = '${work}'
    $global:calls = @()
    function global:Remove-SmbShare { $global:calls += 'unshare ' + ($args -join ' ') }
    function global:Test-Path {
      if ("$args" -match 'localhost') { return ${stubs.answers ? '$true' : '$false'} }
      Microsoft.PowerShell.Management\\Test-Path @args
    }
    function global:New-SmbShare { ${stubs.share ? "$global:calls += 'share ' + ($args -join ' ')" : "throw 'the Server service is not running'"} }
    function global:cargo {
      $global:calls += "cargo $($args -join ' ') with $env:SUMAFILE_SMB_SHARE"
      $global:LASTEXITCODE = ${stubs.cargo}
    }
    try {
      & '${path.join(root, 'scripts', 'test-on-smb-share.ps1')}' -Name 'sumafile-test-1'
      'ended well'
    } catch {
      "failed: $_"
    } finally {
      $global:calls
      "env after: [$env:SUMAFILE_SMB_SHARE]"
    }
  `);
  const run = pwsh(['-File', driver]);
  assert.equal(run.status, 0, `${run.stdout}\n${run.stderr}`);
  return run.stdout.replaceAll('\r', '').replaceAll('\\', '/');
}

test('the share script tells the tests where the share is and takes it away again', { skip: missing }, () => {
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-share-test-'));
  try {
    const out = runShareScript(work, { share: true, answers: true, cargo: 0 });
    assert.match(out, /^share -Name sumafile-test-1 -Path \S*sumafile-test-1 -FullAccess /mu);
    // PowerShell takes "--" away from a function's arguments; the real cargo, a program, is handed it.
    assert.match(
      out,
      /^cargo test --locked --all-features --no-fail-fast (-- )?--nocapture on_a_real_share a_real_server with \/\/localhost\/sumafile-test-1$/mu,
    );
    assert.match(readText(path.join(root, 'scripts', 'test-on-smb-share.ps1')),
      /& cargo test --locked --all-features --no-fail-fast -- --nocapture on_a_real_share a_real_server\n/u);
    assert.match(out, /^unshare -Name sumafile-test-1 -Force$/mu);
    assert.match(out, /^ended well$/mu);
    assert.match(out, /^env after: \[\]$/mu, 'the variable does not outlive the script');
    assert.deepEqual(readdirSync(work).filter(name => name.startsWith('sumafile-test-')), [], 'the shared folder is gone');
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});

test('the share script fails when no share can be made, and when a test fails', { skip: missing }, () => {
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-share-test-'));
  try {
    const none = runShareScript(work, { share: false, answers: true, cargo: 0 });
    assert.match(none, /^failed: A share for the tests could not be made on this machine: the Server service is not running$/mu);
    assert.doesNotMatch(none, /^cargo /mu, 'no test is run without a share');
    assert.doesNotMatch(none, /^unshare /mu, 'and nothing is there to take away');

    const silent = runShareScript(work, { share: true, answers: false, cargo: 0 });
    assert.match(silent, /^failed: A share for the tests could not be made on this machine: \S*localhost\S* does not answer$/mu);
    assert.match(silent, /^unshare -Name sumafile-test-1 -Force$/mu, 'a share that was made is taken away');

    const failing = runShareScript(work, { share: true, answers: true, cargo: 101 });
    assert.match(failing, /^failed: The tests of the copy a file server makes fail on \S+ \(exit code 101\)/mu);
    assert.match(failing, /^unshare -Name sumafile-test-1 -Force$/mu);
    assert.deepEqual(readdirSync(work).filter(name => name.startsWith('sumafile-test-')), []);
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});

test('CI runs the server-side copy tests on a share of the runner', () => {
  const workflow = readText(path.join(root, '.github', 'workflows', 'ci.yml'));
  assert.match(workflow, /- name: Server-side copy on a share of the runner\n\s+if: [^\n]+\n\s+timeout-minutes: 20\n\s+run: \.\/scripts\/test-on-smb-share\.ps1\n/u);
  // The two tests it names are there, and ask for the share by the variable the script sets.
  const engine = readText(path.join(root, 'crates', 'simplefile-service', 'src', 'progress', 'on_server.rs'));
  assert.match(engine, /fn on_a_real_share_the_server_copies_the_file\(\)/u);
  // The step runs every test with that in its name: also the one that has another handle hold a finished large
  // file, so that the server refuses its rename, and finds the file kept and named by the next pass.
  const kept = readText(path.join(root, 'crates', 'simplefile-service', 'src', 'progress', 'kept.rs'));
  assert.match(kept, /fn on_a_real_share_a_held_file_is_kept_and_named_later\(\)/u);
  assert.match(kept, /server_copy::seam::share\(\)/u);
  const wire = readText(path.join(root, 'crates', 'sumafile-transfer', 'src', 'server_copy.rs'));
  assert.match(wire, /fn a_real_server_copies_ranges_between_two_of_its_files\(\)/u);
  assert.match(wire, /var_os\("SUMAFILE_SMB_SHARE"\)/u);
});

test("the paired script's disk helper compiles and leaves file times alone", { skip: missing }, () => {
  // Compile and exercise the flush helper on a small tree outside the timer.
  const text = readFileSync(path.join(root, 'scripts', 'measure-paired-transfers.ps1'), 'utf8');
  const from = text.indexOf("Add-Type -TypeDefinition @'");
  const source = text.slice(text.indexOf('\n', from) + 1, text.indexOf("\n'@", from));
  assert.match(source, /public static class SumaFileBenchmarkDisk/u);
  // The allocation helper calls into kernel32, which exists only on Windows: only the disk helper is compiled here.
  const disk = source.slice(source.indexOf('public static class SumaFileBenchmarkDisk'));
  const work = mkdtempSync(path.join(tmpdir(), 'sumafile-flushtree-'));
  try {
    const folder = path.join(work, 'tree', 'inner');
    mkdirSync(folder, { recursive: true });
    writeFileSync(path.join(work, 'tree', 'a.bin'), 'first');
    writeFileSync(path.join(folder, 'b.bin'), 'second file');
    const typeFile = path.join(work, 'disk.cs');
    writeFileSync(typeFile, disk);
    const run = pwsh(['-Command', `
      $ErrorActionPreference = 'Stop'
      Add-Type -TypeDefinition (Get-Content -Raw -LiteralPath '${typeFile}')
      $when = [datetime]::new(2020, 1, 2, 3, 4, 5, [DateTimeKind]::Utc)
      $files = @('${path.join(work, 'tree', 'a.bin')}', '${path.join(folder, 'b.bin')}')
      foreach ($file in $files) { [IO.File]::SetLastWriteTimeUtc($file, $when) }
      [SumaFileBenchmarkDisk]::FlushTree('${path.join(work, 'tree')}')
      foreach ($file in $files) { "$((Get-Item -LiteralPath $file).Length) $([IO.File]::GetLastWriteTimeUtc($file).ToString('o'))" }
    `]);
    assert.equal(run.status, 0, `${run.stdout}\n${run.stderr}`);
    const lines = run.stdout.trim().split(/\r?\n/u);
    assert.deepEqual(lines, ['5 2020-01-02T03:04:05.0000000Z', '11 2020-01-02T03:04:05.0000000Z']);
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
});
