import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// `scripts/measure-paired-transfers.ps1` times SumaFile, Explorer's copy and robocopy on the same generated trees and
// checks every copy's files, streams and hashes. It runs on Windows only and no CI runs it, so these tests read it,
// with the benchmark program's side in bench.rs and the reference's paired section.
const root = fileURLToPath(new URL('../..', import.meta.url));
// Windows checks text files out with CRLF line endings; the patterns below are written with \n.
const read = relative => readFileSync(path.join(root, relative), 'utf8').replace(/\r\n/gu, '\n');
const script = () => read('scripts/measure-paired-transfers.ps1');
const bench = () => read('crates/simplefile-service/src/progress/bench.rs');
const reference = 'docs/development/TRANSFER_BENCHMARKS.md';
const benchmarks = () => read(reference);
const fn = (text, start) => {
  const at = text.indexOf(start);
  assert.ok(at >= 0, start);
  return text.slice(at, text.indexOf('\n}\n', at));
};

test('the script runs on the PowerShell every Windows has', () => {
  const text = script();
  assert.match(text, /^#Requires -Version 5\.1$/mu);
  // The C# it compiles with Add-Type is not PowerShell: it is left out of this check.
  const powershell = text.replace(/Add-Type -TypeDefinition @'[\s\S]*?\n'@/gu, '');
  assert.doesNotMatch(powershell, /\?\?|\s\?\s[^\n]*\s:\s|&&|\|\|/u, 'no PowerShell 7 syntax');
});

test('SumaFile keeps its settings in a database of the run\'s own on this PC', () => {
  const text = script();
  assert.match(text, /\$state = Join-Path \(\[IO\.Path\]::GetTempPath\(\)\) "sumafile-paired-state-\$id"/u);
  assert.match(text, /foreach \(\$folder in @\(\$work,\$target,\$state\)\)/u);
  assert.match(text, /\$appData = Join-Path \$state /u);
  assert.doesNotMatch(text, /\$appData = Join-Path \$work/u, 'not on the drive or share being measured');
  assert.match(text, /EnvironmentVariables\['SIMPLEFILE_METADATA_DB'\] = Join-Path \$AppData 'metadata\.db'/u);
  assert.match(fn(bench(), 'fn paired_hardware_copy'), /var_os\("SIMPLEFILE_METADATA_DB"\)\.is_some\(\)/u);
  assert.match(fn(bench(), 'fn transfer_benchmark'), /set_var\("SIMPLEFILE_METADATA_DB"/u, 'never the app\'s own database');
  const isolation = benchmarks().split('\n\n').find(block => block.includes('-Learning cold'));
  assert.ok(isolation?.includes('-Learning retained'), 'describe both ways to isolate learning history');
  assert.match(isolation, /temporar\w+ (?:database|folder)/iu);
  assert.match(isolation, /(?:never|not|separate from)[^.]*\bapp[’']s\b[^.]*database/iu);
});

test('robocopy and Explorer are compared with a SumaFile row that does not flush', () => {
  const text = script();
  assert.match(text, /if \(\$Operation -eq 'copy'\) \{ \$writers \+= 'SumaFile flush off' \}/u);
  assert.match(text, /SUMAFILE_PAIR_FLUSH'\] = 'off'/u);
  assert.match(text, /EnvironmentVariables\.Remove\('SUMAFILE_PAIR_FLUSH'\)/u);
  assert.match(fn(bench(), 'fn paired_hardware_copy'), /var\("SUMAFILE_PAIR_FLUSH"\)\.as_deref\(\) == Ok\("off"\)[\s\S]*policy\.flush_on_close = false/u);
});

test('no timed run writes back what an earlier step left in memory', () => {
  const text = script();
  assert.match(text, /public static class SumaFileBenchmarkDisk/u);
  assert.match(text, /Flush\(true\)/u);
  assert.ok((text.match(/New-Tree \$case \$work \$block; \[SumaFileBenchmarkDisk\]::FlushTree\(\$tree\.Path\)/gu) ?? []).length >= 2,
    'each new source tree is flushed');
  assert.match(text, /New-MergeSeed[^\n]*\n\s*\[SumaFileBenchmarkDisk\]::FlushTree\(\$seedPath\)/u);
  assert.match(text, /\$row = Invoke-Run[^\n]*\n(?:\s*#[^\n]*\n)*\s*\[SumaFileBenchmarkDisk\]::FlushTree\(\$out\)\n\s*\$actual = Get-Manifest \(Join-Path \$out \$case\)/u);
  const run = text.slice(text.indexOf('function Invoke-Run'), text.indexOf('\n}\n', text.indexOf('function Invoke-Run')));
  assert.doesNotMatch(run, /FlushTree/u, 'outside the timer');
});

test('the report says what is not like-for-like', () => {
  const text = script();
  const notes = text.slice(text.indexOf('function Get-ComparisonNotes'), text.indexOf('\n}\n', text.indexOf('function Get-ComparisonNotes')));
  for (const phrase of ['warm-cache', 'SumaFile flush off', 'Explorer replaces every file', 'test program', 'share a drive root',
    '5% and 10%', "can exceed the run''s wall time"]) {
    assert.ok(notes.includes(phrase), `the notes say: ${phrase}`);
  }
  assert.match(text, /comparison=\$notes/u);
  assert.match(text, /foreach \(\$note in \$notes\) \{ Write-Host "Note: \$note" \}/u);
  assert.ok(notes.includes(reference), 'the report points to the document containing its hardware thresholds');
  const doc = benchmarks();
  assert.match(doc, /\bwarm\b[^.]*\.?[^.]*flushed/iu);
  assert.match(doc, /SumaFile flush off/u);
  assert.match(doc, /merge moves?[^.]*replac/iu);
  assert.match(doc, /same drives[^%]*\b5%[^%]*\b10%/iu);
  assert.match(doc, /\b(?:cannot|never|does not)\b[^.]*safety/iu);
});

test('robocopy merge moves include files that differ only in change time', () => {
  const text = script();
  assert.match(text, /if \(\$SeedPath\) \{ \$info\.Arguments \+= ' \/IS \/IT \/IM' \}/u);
  assert.match(text, /left its source folder with/u, 'a robocopy run that leaves files is still left out');
  assert.match(text, /retainedSourceRuns/u);
  assert.match(benchmarks(), /`\/IS \/IT \/IM`/u);
  assert.doesNotMatch(benchmarks(), /request `\/IS \/IT` for matching/u);
});

test('the phase counters and the queue result are described as what they are', () => {
  const doc = benchmarks();
  const phase = doc.split('\n\n').find(block => block.includes('`measuredPhaseNanoseconds`'));
  assert.ok(phase, 'document cumulative service measurements');
  assert.match(phase, /threads[\s\S]*exceed\s+wall time/iu);
  assert.match(phase, /one buffer[\s\S]*(?:zero|no read)/iu);
  assert.match(doc, /`checkpointPrefixBytes`.*(?:each|every)\s+(?:try|attempt)/iu);
  const queue = doc.split('\n- ').find(block => block.includes('48619897906'));
  assert.ok(queue, 'the hosted queue test has a source');
  assert.match(queue, /(?:no|not)\b[^.]*transfer speed/iu);
  assert.doesNotMatch(doc, /The paired reports distinguish process wall time from cumulative instrumented service time/u);
});

test('the hosted checks say what they ran and what they did not', () => {
  const doc = benchmarks();
  assert.doesNotMatch(doc, /independently verified/u);
  const ntfs = doc.split('\n- ').find(block => block.includes('48647156412'));
  assert.ok(ntfs, 'identify the hosted NTFS trial');
  assert.match(ntfs, /(?:one|single) NTFS volume/u);
  assert.match(ntfs, /`declare_other_volume`/u);
  assert.match(ntfs, /\b(?:not|no)\b[^.]*\b(?:another drive|cross-drive|second (?:physical )?drive)\b/iu);
  const legacyRuns = 'https://github.com/conniecombs/SumaFile-Legacy/actions/runs';
  for (const id of ['48647156412', '48620347330', '48619897906', '48627176255']) {
    assert.ok(doc.includes(`](${legacyRuns}/${id})`), `link to legacy benchmark run ${id}`);
  }
});

test('paired report v2 separates completed progress, dispatch and publication for individual files', () => {
  const text = script();
  const timed = fn(bench(), 'fn paired_hardware_copy');
  assert.match(text, /reportVersion=2/u);
  assert.doesNotMatch(text, /firstReportedCommitSeconds/u);
  for (const marker of ['FIRST_PROGRESS_SECONDS', 'FIRST_DISPATCH_SECONDS', 'FIRST_PUBLICATION_SECONDS', 'PLANNING_PROBES']) {
    assert.ok(text.includes('SUMAFILE_' + marker));
    assert.ok(timed.includes('SUMAFILE_' + marker));
  }
  assert.match(text, /\$firstPublication = \$null/u);
  assert.match(text, /firstFilePublicationSeconds=\$firstPublication/u);
  assert.match(text, /firstCompletedProgressSeconds=\$firstProgress/u);
  assert.match(text, /small-selected-files'\) \{ \$writers = @\('SumaFile'\)/u);
  assert.match(read('scripts/transfer-benchmark-corpus.ps1'), /'small-one-folder','small-selected-files'/u);
  assert.match(timed, /src\.ends_with\("small-selected-files"\)/u);
  assert.match(timed, /run\(files, &target\)/u);
});

test('paired examples cover upload, download and a cross-drive move with separate reports', () => {
  const doc = benchmarks();
  assert.match(doc, /\(\.\.\/\.\.\/scripts\/measure-paired-transfers\.ps1\)/u);
  const examples = [...doc.matchAll(/^\.\\measure-paired-transfers\.ps1 (.+)$/gmu)].map(([, args]) => args);
  assert.ok(examples.some(args => /-Source [A-Z]:\\\S+ -Destination '\\\\/u.test(args)), 'upload');
  assert.ok(examples.some(args => /-Source '\\\\\S+' -Destination [A-Z]:\\/u.test(args)), 'download');
  assert.ok(examples.some(args => /-Source ([A-Z]):\\\S+ -Destination (?!\1:)[A-Z]:\\\S+ -Operation move/u.test(args)), 'move');
  const reports = new Set();
  const parameters = script().split('\n)')[0];
  for (const args of examples) {
    for (const [, name] of args.matchAll(/(?:^|\s)-(\w+)/gu)) {
      assert.match(parameters, new RegExp('\\$' + name + '\\b', 'u'), name);
    }
    const report = /-Report (\S+\.json)\b/u.exec(args)?.[1];
    assert.ok(report && !reports.has(report), 'each command writes a fresh JSON file');
    reports.add(report);
  }
});

test('the paired reference lists the v2 measurement fields emitted by the script', () => {
  const doc = benchmarks();
  const run = fn(script(), 'function Invoke-Run');
  for (const field of ['commandSeconds', 'engineSeconds', 'firstDispatchSeconds', 'firstCompletedProgressSeconds',
    'firstFilePublicationSeconds', 'planningSourceProbes', 'checkpointPrefixBytes', 'serverCopyBytes', 'cpuSeconds',
    'peakWorkingSetBytes', 'machineNetworkBytes', 'measuredPhaseNanoseconds']) {
    assert.ok(run.includes(field + '='), field);
    assert.ok(doc.includes('`' + field + '`'), field);
  }
});
