import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { parseWorkflow } from '../lib/workflow-policy.mjs';

// The crash tests of the transfer engine (crates/simplefile-service/src/progress/crash.rs) stop a transfer before
// each change it makes to the disk and check what recovery makes of the result. Where the engine uses a second
// thread a sweep is a sample of the orders, so CI repeats it. And recovery tells its files by their IDs, which FAT
// and exFAT do not keep across a rename: CI runs the recovery and crash tests on a disk of each. Their first run
// there (CI run 46290929952) failed ten tests on each, and found that an interrupted Replace left the original
// hidden under its backup name; since that was fixed, a failure on either disk fails the run.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');
const quality = () => parseWorkflow(read('.github/workflows/ci.yml')).jobs.quality;

test('CI repeats the crash sweeps three times, and ten times when a run started by hand asks', () => {
  const step = quality().steps.find(step => /^cargo test\b.*--no-fail-fast/u.test(step.run ?? ''));
  assert.ok(step, 'the Rust test step');
  // A push has no options: the number falls back to three. scripts/tests/ci-options.test.mjs has the rest.
  assert.equal(String(step.env?.SUMAFILE_CRASH_SWEEPS), "${{ inputs.crash_sweeps || '3' }}");
  assert.match(step.run, /GITHUB_STEP_SUMMARY.*DriveFormat.*\$env:SUMAFILE_CRASH_SWEEPS/u);
  assert.match(step.run, /--no-fail-fast\s+\$code = \$LASTEXITCODE[\s\S]+exit \$code\s*$/u);
  const option = parseWorkflow(read('.github/workflows/ci.yml')).on.workflow_dispatch.inputs.crash_sweeps;
  assert.deepEqual([option.default, option.options], ['3', ['3', '10']]);
});

test('CI runs the recovery and crash tests on an exFAT disk and on a FAT32 disk', () => {
  const runs = quality().steps.map(step => step.run ?? '');
  for (const fileSystem of ['exfat', 'fat32']) {
    const disk = quality().steps.find(step => step.run?.endsWith('-FileSystem ' + fileSystem));
    assert.equal(disk.env.SUMAFILE_CRASH_SWEEPS, "${{ inputs.crash_sweeps == '10' && '10' || '1' }}");
    assert.equal(disk['timeout-minutes'], "${{ inputs.crash_sweeps == '10' && 35 || 20 }}");
    assert.ok(
      runs.some(run => new RegExp(`scripts/test-on-filesystem\\.ps1 -FileSystem ${fileSystem}$`, 'u').test(run.trim())),
      `a step runs the tests on ${fileSystem}, and nothing lets it pass when they fail`,
    );
  }
});

test('the script makes the disk, points the tests at it, and takes it away again', () => {
  const script = read('scripts/lib/filesystem-suite.ps1') + read('scripts/test-on-filesystem.ps1');
  assert.match(script, /\$env:SUMAFILE_CRASH_SWEEPS = "\$sweeps"\s+Write-Outcome "Recovery, crash and metadata suite on \$FileSystem with \$sweeps/u);
  assert.match(script, /create vdisk file=/u);
  assert.match(script, /format fs=\$FileSystem quick/u);
  assert.match(script, /assign letter=\$Letter/u);
  assert.match(script, /\$env:SUMAFILE_TEST_ROOT = /u, 'the tests are told where the disk is');
  assert.match(script, /detach vdisk/u, 'the disk is detached whatever the tests did');
  // A diskpart script that stopped after "attach vdisk" left a disk with no letter: a test for the letter said
  // there was nothing to detach, and the disk stayed until the runner was gone.
  const cleanUp = script.slice(script.lastIndexOf('} finally {'));
  assert.match(cleanUp, /if \(Test-Path -LiteralPath \$vhd\) \{\s*try \{\s*Invoke-DiskPart @\("select vdisk file=`"\$vhd`"", 'detach vdisk'\)/u,
    'a detach is tried whenever the disk file is there');
  assert.doesNotMatch(script, /\$attached/u);
  assert.match(script, /GITHUB_STEP_SUMMARY/u, 'what happened is in the run summary');
  assert.match(script, /throw \$failure/u, 'a disk that cannot be made, or a failing test, fails the step');
  assert.doesNotMatch(script, /ReportOnly/u);
});

test('the tests on the disk are the build of the test step before, with the names of the tests added', () => {
  // The same packages and features: cargo builds nothing again. Naming two packages built them a second time,
  // with other features, which cost each run a minute and a half.
  const before = quality().steps.find(step => /^cargo test\b.*--no-fail-fast/u.test(step.run ?? '')).run.trim().split('\n')[0];
  const script = read('scripts/lib/filesystem-suite.ps1') + read('scripts/test-on-filesystem.ps1');
  const onDisk = /&\s+(cargo test [^\n]*)/u.exec(script)?.[1].trim();
  assert.equal(onDisk, `${before} -- @filters`);
  assert.match(script, /\$filters = @\('journal', 'crash', 'interrupted::', 'open_list::', 'on_the_test_drive::'\)/u);
  assert.match(script, /if \(\$FileSystem -in 'fat32','exfat'\) \{ \$filters \+= 'drive_without_streams_or_eas' \}/u);
});

test('CI tests EFS, and a host that cannot encrypt does not pass the tests untested', () => {
  // The EFS tests make a certificate for the user, so a developer's cargo test leaves them alone; CI asks for them.
  const testStep = quality().steps.find(step => /^cargo test\b.*--no-fail-fast/u.test(step.run ?? ''));
  assert.equal(testStep.env?.SUMAFILE_EFS, 'required');
  const script = read('scripts/lib/filesystem-suite.ps1') + read('scripts/test-on-filesystem.ps1');
  assert.match(script, /\$env:SUMAFILE_EFS = 'required'/u);
  assert.match(script, /Remove-Item Env:SUMAFILE_EFS/u, 'and takes it away again');
  const fidelity = read('crates/simplefile-service/src/progress/fidelity.rs');
  assert.doesNotMatch(fidelity, /EFS fixture unavailable on this host/u);
  assert.match(fidelity, /SUMAFILE_EFS/u);
});

test('the recovery and crash tests take their folders from SUMAFILE_TEST_ROOT when it is set', () => {
  assert.match(read('crates/simplefile-service/src/progress/crash.rs'), /SUMAFILE_TEST_ROOT/u);
  assert.match(read('crates/sumafile-transfer/src/lib.rs'), /SUMAFILE_TEST_ROOT/u);
  // Recovery at start and the lists it reads are tested there too, through the one helper.
  for (const file of ['journal.rs', 'interrupted.rs', 'open_list.rs']) {
    const source = read(`crates/sumafile-transfer/src/${file}`);
    assert.match(source, /crate::test_folder\(\)/u, `${file} makes its test folders on the disk under test`);
    assert.doesNotMatch(source.slice(source.indexOf('mod tests')), /std::env::temp_dir\(\)/u, file);
  }
});
