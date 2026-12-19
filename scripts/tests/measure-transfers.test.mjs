import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { parseWorkflow } from '../lib/workflow-policy.mjs';

// How fast SumaFile copies on real drives (a hard disk, a USB stick, a NAS) can only be measured on a PC that has
// them: CI has one virtual SSD. `scripts/measure-transfers.ps1` runs the transfer benchmark between two folders, then
// robocopy and Windows' own copy on trees of the same shape, and writes a report. A PC without a Rust toolchain gets
// the benchmark as a program from the "Transfer benchmark kit" workflow. Neither script can run here (no PowerShell,
// no Windows), so these tests read them.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');
const script = () => read('scripts/measure-transfers.ps1');
const benchmarks = () => read('docs/development/TRANSFER_BENCHMARKS.md');

test('the script runs on the PowerShell every Windows has', () => {
  const text = script();
  assert.match(text, /^#Requires -Version 5\.1$/mu);
  // PowerShell 7 only: a ternary, null-coalescing, and pipeline chains.
  assert.doesNotMatch(text, /\?\?|\s\?\s[^\n]*\s:\s|&&|\|\|/u, 'no PowerShell 7 syntax');
});

test('it measures SumaFile with the benchmark, given as a program or built with cargo', () => {
  const text = script();
  assert.match(text, /\[string\]\$Benchmark/u, 'a benchmark program can be named');
  assert.match(text, /--ignored['", ]+--nocapture['", ]+transfer_benchmark/u, 'the program is asked for the benchmark');
  assert.match(text, /cargo test --locked -p simplefile-service --release -- --ignored --nocapture transfer_benchmark/u);
  for (const variable of ['SUMAFILE_BENCH_ROOT', 'SUMAFILE_BENCH_DST_ROOT', 'SUMAFILE_BENCH_RUNS',
    'SUMAFILE_BENCH_SMALL_FILES', 'SUMAFILE_BENCH_LARGE_MIB']) {
    assert.match(text, new RegExp(`\\$env:${variable}\\b`, 'u'), variable);
  }
});

test('it reads the lines the benchmark prints', () => {
  // The pattern in the script, tried on a line as bench.rs prints it.
  const pattern = /\$benchmarkLine = '([^']+)'/u.exec(script())?.[1];
  assert.ok(pattern, 'the pattern is one single-quoted string');
  const line = 'small-300-folders        flush on    3000 files      11.7 MiB  median    1.402 s (of 1.402, 1.377, 1.510)'
    + '      2139 files/s      8.4 MiB/s  per file: Open 2.00, Query 5.00 = 15.0 Windows calls';
  const found = new RegExp(pattern, 'u').exec(line);
  assert.ok(found, 'a line of the benchmark matches');
  assert.deepEqual(found.slice(1, 9), ['small-300-folders', 'on', '3000', '11.7', '1.402', '1.402, 1.377, 1.510', '2139', '8.4']);
  // The format is the benchmark's: a change there has to change the script.
  assert.match(read('crates/simplefile-service/src/progress/bench.rs'),
    /"\{:<24\} flush \{:<3\} \{:>6\} files \{:>9\.1\} MiB {2}median \{:>8\.3\} s \(of \{\}\) {2}\{:>8\.0\} files\/s \{:>8\.1\} MiB\/s/u);
});

test('it compares with robocopy and with Windows\' own copy on trees of the same shape', () => {
  const text = script();
  assert.match(text, /robocopy[^\n]*\/E[^\n]*\/MT:8/u);
  assert.match(text, /'\/J'/u, 'and robocopy without the Windows cache, for the large file');
  assert.match(text, /Copy-Item -LiteralPath[^\n]*-Recurse/u);
  assert.match(text, /\$LASTEXITCODE -ge 8/u, 'robocopy reports success with codes below 8');
  for (const tree of ['small-one-folder', 'small-300-folders', 'medium-files', 'one-large-file']) {
    assert.match(text, new RegExp(`'${tree}'`, 'u'), tree);
  }
});

test('the large file with checkpoints is a row beside the large file without', () => {
  // A large file that stops is continued from a checkpoint. What the checkpoints cost is one more case of the
  // benchmark: the same file with a checkpoint for every 64 MiB, beside the plain case, which takes none.
  const benchmark = read('crates/simplefile-service/src/progress/bench.rs');
  assert.match(benchmark, /name: "one-large-file-checkpoints",[\s\S]{0,260}checkpoints: true,/u);
  assert.match(benchmark, /\(u64::MAX, u64::MAX\)/u, 'the other cases take no checkpoint');
  const text = script();
  assert.match(text, /\$checkpoints = '-checkpoints'/u);
  assert.match(text, /\$tool \+= ', a checkpoint every 64 MiB'/u);
  assert.match(benchmarks(), /\| `one-large-file-checkpoints` \|/u);
});

test('SumaFile without the Windows cache is a row beside robocopy /J', () => {
  // The benchmark copies the large file once more with "Bypass the Windows cache for large files" on, as a case
  // of its own; the script puts those rows into the large file's table.
  const benchmark = read('crates/simplefile-service/src/progress/bench.rs');
  assert.match(benchmark, /name: "one-large-file-no-cache",[\s\S]{0,200}past_the_cache: true,/u);
  assert.match(benchmark, /direct_io: past_the_cache,/u);
  const text = script();
  assert.match(text, /\$noCache = '-no-cache'/u);
  assert.match(text, /\$case\.EndsWith\(\$noCache\)/u);
  assert.match(text, /\$tool \+= ', no Windows cache'/u);
  assert.match(text, /Case = \$case; Tool = \$tool/u);
  assert.match(text, /Bypass the Windows cache for large files/u, 'the report says which setting the rows are');
  // The source of the large file was just written and is in memory for the ordinary copy only: the report says
  // which rows can be compared.
  assert.match(text, /compare "SumaFile, no Windows cache" with "robocopy \/J"/u);
  // The benchmark is built like a test; it asks for the drives as they are, as the app sees them.
  assert.match(benchmark, /schedule_by_the_drives_of_this_machine\(\);/u);
});

test('it says what the drives are, checks the space first, and takes away what it made', () => {
  const text = script();
  assert.match(text, /Get-PhysicalDisk/u, 'hard disk or SSD');
  assert.match(text, /FileSystem/u);
  assert.match(text, /not enough free space/iu);
  // The space it asks for follows the sizes it was asked to copy.
  assert.match(text, /\$treesMiB = \[long\]\$LargeMiB \+ \[long\]\$MediumFiles \* 3 \+ 124/u);
  assert.match(text, /\$needSource = \$treesMiB \* 1MB/u);
  assert.match(text, /finally \{[\s\S]*Remove-Item -LiteralPath \$work[\s\S]*Remove-Item -LiteralPath \$target/u);
  assert.match(text, /Set-Content -LiteralPath \$Report/u, 'the report is a file');
});

test('a workflow builds the benchmark as a program, with the script beside it', () => {
  const workflow = parseWorkflow(read('.github/workflows/transfer-benchmark.yml'));
  // Started by hand, or called by a run of CI that was started by hand with "Build the transfer benchmark kit";
  // never by a push.
  assert.deepEqual(Object.keys(workflow.on), ['workflow_call', 'workflow_dispatch']);
  assert.deepEqual(workflow.permissions, { contents: 'read' });
  const steps = workflow.jobs.kit.steps;
  assert.ok(steps.some(step => /scripts\/build-transfer-benchmark-kit\.ps1/u.test(step.run ?? '')));
  const upload = steps.find(step => step.uses?.startsWith('actions/upload-artifact@'));
  assert.equal(upload?.with?.['if-no-files-found'], 'error');

  const kit = read('scripts/build-transfer-benchmark-kit.ps1');
  assert.match(kit, /cargo test --locked -p simplefile-service --release --no-run --message-format=json/u);
  assert.match(kit, /sumafile-transfer-benchmark\.exe/u);
  assert.match(kit, /measure-transfers\.ps1/u);
  assert.match(script(), /sumafile-transfer-benchmark\.exe/u, 'the script finds the program beside itself');
});

test('the transfer reference leads to a Windows kit with a runnable quick comparison', () => {
  assert.match(read('docs/TRANSFER_TUNING.md'), /\(development\/TRANSFER_BENCHMARKS\.md[#)]/u);
  const guide = benchmarks();
  assert.match(guide, /Transfer benchmark kit/iu);
  assert.match(guide, /\(\.\.\/\.\.\/scripts\/measure-transfers\.ps1\)/u);
  assert.match(guide, /^\.\\measure-transfers\.ps1 -Source \S+ -Destination \S+/mu);
  assert.ok(guide.includes('sumafile-transfer-report.md') && script().includes('sumafile-transfer-report.md'));
});
