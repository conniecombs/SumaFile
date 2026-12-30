import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { missing, pwsh } from './powershell-fixture.mjs';
import { transferFixture } from './transfer-fixture.mjs';
import { summarizeTransferLoad } from '../summarize-transfer-load.mjs';

const completeRun = String.raw`
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3
    . ./scripts/lib/background-evidence.ps1
    $modes = @{ desktopSmoke=$true; installationGate=$true; transferLoad=$true; secondDrive=$true }
    $names = @(Get-BackgroundScenarioNames)
    $seen = @(Get-BackgroundObservations $modes)
    if ($names.Count -ne 33 -or $seen.Count -ne 17 -or
        $seen -cnotcontains 'QueuedMoveNeedsFreshConsentAndSurvivesRestartWithOneUndoableReceipt/desktop move checkpoint' -or
        $seen -cnotcontains 'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit/post-exit checkpoint') {
        throw 'Incorrect coverage matrix'
    }
    $rows = foreach ($name in $names) {
        $lines = foreach ($item in $seen) {
            $owner, $tag = $item.Split('/')
            if ($owner -ceq $name) { "SumaFile checked $tag" }
        }
        '<UnitTestResult outcome="Passed" testName="SimpleFile.Tests.BackgroundEngineTests.{0}"><Output><StdOut>{1}</StdOut></Output></UnitTestResult>' -f $name, ($lines -join '&#10;')
    }
    $summary = '<ResultSummary outcome="Completed"><Counters total="{0}" passed="{0}" executed="{0}" failed="0" notExecuted="0"/></ResultSummary>' -f $names.Count
    $report = '<TestRun><Results>' + ($rows -join '') + '</Results>' + $summary + '</TestRun>'
    $ok = Read-BackgroundResults ([xml]$report) $modes
`;

test('headless runs can skip only the desktop and installation probes', { skip: missing }, () => {
  const run = pwsh(['-Command', `
${completeRun}
    $modes = @{ desktopSmoke=$false; installationGate=$false; transferLoad=$false; secondDrive=$false }
    $trx = [xml]$report
    $counts = $trx.TestRun.ResultSummary.Counters
    $counts.passed = $counts.executed = [string]($names.Count - 3)
    $counts.notExecuted = '3'
    $cases = $trx.TestRun.Results.UnitTestResult
    foreach ($row in $cases) {
        $row.RemoveChild($row.Output) | Out-Null
        if ($row.testName.Split('.')[-1] -cin @(
            'InstallationExcludesMaintenanceAndWaitsForVoluntaryExit',
            'UnpausedCopyKeepsWritingAfterTheSubmittingDesktopDies',
            'DesktopCloseLeavesWorkRunningOrWaitsForTheConfirmedPause'
        )) {
            $row.outcome = 'NotExecuted'
        }
    }
    $headless = Read-BackgroundResults $trx $modes
    if ($headless.skipped -ne 3 -or $headless.observations.Count) { throw 'Wrong optional coverage' }
    ($cases | Where-Object testName -like '*.UnpausedCopy*').outcome = 'Passed'
    ($cases | Where-Object testName -like '*.WriterPopulations*').outcome = 'NotExecuted'
    try { $null = Read-BackgroundResults $trx $modes } catch { exit 0 }
    throw 'Accepted a different skipped case with matching totals'
  `]);
  assert.equal(run.status, 0, run.stderr);
});

test('background evidence binds optional checks to distinct passing tests', { skip: missing }, () => {
  const run = pwsh(['-Command', `
${completeRun}
    if ($ok.passed -ne $names.Count -or $ok.skipped -ne 0 -or $ok.observations.Count -ne $seen.Count) { throw 'Incomplete result' }
    foreach ($bad in @(
        $report.Replace($rows[0], '')
        $report.Replace($rows[0], $rows[1])
        $report.Replace('outcome="Passed"', 'outcome="NotExecuted"')
        $report.Replace(('passed="{0}"' -f $names.Count), 'passed="1"')
        $report.Replace(('executed="{0}"' -f $names.Count), 'executed="1"')
        $report.Replace('failed="0"', 'failed="1"')
        $report.Replace('Completed', 'Aborted')
        $report.Replace('desktop adoption', 'desktop saved move')
        $report.Replace('SumaFile checked desktop live copy', '')
        $report.Replace('SumaFile checked desktop live browser', '')
        $report.Replace('SumaFile checked desktop close choices', '')
        $report.Replace('SumaFile checked desktop active close', '')
        $report.Replace('SumaFile checked two volumes', '')
        $report.Replace('writer held', 'writer released')
        $report.Replace('transfer load', 'transfer load&#10;SumaFile checked transfer load')
    )) {
        try { $null = Read-BackgroundResults ([xml]$bad) $modes } catch { continue }
        throw 'Accepted missing, duplicated or mismatched coverage'
    }
    $modes.secondDrive = $false
    try { $null = Read-BackgroundResults ([xml]$report) $modes } catch { exit 0 }
    throw 'Accepted an unexpected optional test'
  `]);
  assert.equal(run.status, 0, run.stderr);
});

test('staged runtime identity requires the same files even when length stays constant', { skip: missing }, t => {
  const dir = mkdtempSync(join(tmpdir(), 'background-proof-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const run = pwsh(['-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    . ./scripts/lib/background-evidence.ps1
    $file = Join-Path $env:TEST_ROOT 'app.bin'
    $src = Join-Path $env:TEST_ROOT 'source.bin'
    [IO.File]::WriteAllText($src, 'one')
    Copy-Item -LiteralPath $src -Destination $file
    $sources = [ordered]@{ 'app.bin'=$src }
    $before = Get-BackgroundBinaries $env:TEST_ROOT $sources
    [IO.File]::WriteAllText($file, 'two')
    try {
        $null = Get-BackgroundBinaries $env:TEST_ROOT $sources
        throw 'Accepted a changed build'
    } catch {
        if ($_.Exception.Message -notlike 'Staged runtime mismatch*') { throw }
    }
    [IO.File]::WriteAllText($src, 'two')
    $after = Get-BackgroundBinaries $env:TEST_ROOT $sources
    if ($before['app.bin'] -ceq $after['app.bin']) { throw 'Lost changed hash' }
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(run.status, 0, run.stderr);
});

test('package verification replays measurements and rejects stale or partial evidence', { skip: missing }, t => {
  const dir = mkdtempSync(join(tmpdir(), 'background-recheck-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const samples = transferFixture();
  writeFileSync(join(dir, 'transfer-load.json'), JSON.stringify(samples));
  writeFileSync(join(dir, 'transfer-summary.json'), JSON.stringify(summarizeTransferLoad(samples)));
  const run = pwsh(['-Command', `${completeRun}
    . ./scripts/lib/transfer-runtime.ps1
    . ./scripts/lib/candidate-evidence.ps1
    function Read-CandidatePilot { @{tests=@{passed=1}; sha256='d'*64} }
    $dir = $env:TEST_ROOT
    $trx = Join-Path $dir 'background.trx'
    $proof = Join-Path $dir 'background-evidence.json'
    [IO.File]::WriteAllText($trx, $report)
    $binaries = @{}
    $payload = @{}
    foreach ($name in Get-TransferRuntimeFiles) {
        $value = switch ($name) {
            'sumafile-engine.exe' { 'A' }
            'simplefile-service.exe' { 'B' }
            default { 'C' }
        }
        $binaries[$name] = $value * 64
        $payload[$name] = $binaries[$name].ToLowerInvariant()
    }
    $hashes = @{}
    foreach ($name in 'background.trx','transfer-load.json','transfer-summary.json') {
        $hashes[$name] = Get-QualificationHash (Join-Path $dir $name)
    }
    $source = [pscustomobject]@{ head='a'*40; files=10; sha256='c'*64 }
    $record = @{
        schema=1; releaseQualified=$false; scope='Local production process tests'
        modes=$modes; tests=$ok; binaries=$binaries; reports=$hashes; source=$source
    }
    function Assert-Report([string]$expected) {
        [IO.File]::WriteAllText($proof, ($record | ConvertTo-Json -Depth 8))
        try {
            Assert-BackgroundPackageResults $dir $payload
        } catch {
            if (!$expected -or $_.Exception.Message -notlike "$expected*") { throw }
            return
        }
        if ($expected) { throw "Expected rejection for $expected" }
    }
    Assert-Report
    $runs = Read-CandidateRuns $dir $dir $source $payload
    if ($runs.production.sha256 -cne (Get-QualificationHash $proof)) { throw 'Missing background proof' }
    $warnings = $runs.production.warnings
    if ($warnings.Count -ne 4 -or @($warnings | Where-Object { !$_.severe -or $_.pair -cne 'stalledVsBackground' }).Count) {
        throw 'Missing production slowdown observations'
    }
    # Optional checks extend the record between the two reads.
    $runs.delivery = @{selections=64}
    $runs.transfer = @{passed=1}
    Assert-CandidateRunsUnchanged $dir $dir $source $payload $runs
    foreach ($file in 'background-evidence.json','background.trx','transfer-load.json','transfer-summary.json') {
        $path = Join-Path $dir $file
        $original = [IO.File]::ReadAllBytes($path)
        # Valid JSON/XML with the same results still belongs to a different run.
        [IO.File]::AppendAllText($path, ' ')
        $reason = if ($path -eq $proof) { 'The production evidence changed*' } else { 'Changed transfer evidence*' }
        try {
            Assert-CandidateRunsUnchanged $dir $dir $source $payload $runs
            throw "Accepted late change to $file"
        } catch {
            if ($_.Exception.Message -notlike $reason) { throw }
        } finally {
            [IO.File]::WriteAllBytes($path, $original)
        }
    }
    $source.files++
    try {
        $null = Read-CandidateRuns $dir $dir $source $payload
        throw 'Accepted mixed source trees'
    } catch {
        if ($_.Exception.Message -notlike 'The test sources differ*') { throw }
    }
    $source.files--
    $payload.'resources.pri' = 'd' * 64
    Assert-Report 'The transfer tests ran against a different'
    $payload.'resources.pri' = 'c' * 64
    $modes.desktopSmoke = $false
    Assert-Report 'Missing or incomplete'
    $modes.desktopSmoke = $true
    $ok.passed--
    Assert-Report 'The saved transfer results disagree'
    $ok.passed++
    $binaries.'App.xbf' = @()
    Assert-Report 'The transfer tests ran against a different'
    $binaries.'App.xbf' = 'C' * 64
    $hashes.'background.trx' = @()
    Assert-Report 'Changed transfer evidence'
    [IO.File]::WriteAllText($trx, $report.Replace('desktop adoption', 'desktop saved move'))
    $hashes.'background.trx' = Get-QualificationHash $trx
    Assert-Report 'The completed production transfer checks'
    [IO.File]::WriteAllText($trx, $report)
    $hashes.'background.trx' = Get-QualificationHash $trx
    $summaryPath = Join-Path $dir 'transfer-summary.json'
    [IO.File]::WriteAllText($summaryPath, '{}')
    Assert-Report 'Changed transfer evidence'
    $hashes.'transfer-summary.json' = Get-QualificationHash $summaryPath
    Assert-Report 'The saved transfer measurements disagree'
  `], { env: { ...process.env, TEST_ROOT: dir } });
  assert.equal(run.status, 0, run.stderr);
});
