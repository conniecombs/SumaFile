import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { parseWorkflow } from '../lib/workflow-policy.mjs';

// The crash tests of the transfer engine (crates/simplefile-service/src/progress/crash.rs) stop a transfer before
// each change it makes to the disk and check what recovery makes of the result. Where the engine uses a second
// thread a sweep is a sample of the orders, so CI repeats it. And recovery tells its files by their IDs, which FAT
// and exFAT may not keep across a rename: CI runs the recovery and crash tests on a disk of each.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');
const quality = () => parseWorkflow(read('.github/workflows/ci.yml')).jobs.quality;

test('CI repeats the crash sweeps three times', () => {
  const step = quality().steps.find(step => /^cargo test\b.*--no-fail-fast/u.test(step.run ?? ''));
  assert.ok(step, 'the Rust test step');
  assert.equal(String(step.env?.SUMAFILE_CRASH_SWEEPS), '3');
});

test('CI runs the recovery and crash tests on an exFAT disk and on a FAT32 disk', () => {
  const runs = quality().steps.map(step => step.run ?? '');
  for (const fileSystem of ['exfat', 'fat32']) {
    assert.ok(
      runs.some(run => new RegExp(`scripts/test-on-filesystem\\.ps1 -FileSystem ${fileSystem}\\b`, 'u').test(run)),
      `a step runs the tests on ${fileSystem}`,
    );
  }
});

test('the script makes the disk, points the tests at it, and takes it away again', () => {
  const script = read('scripts/test-on-filesystem.ps1');
  assert.match(script, /create vdisk file=/u);
  assert.match(script, /format fs=\$FileSystem quick/u);
  assert.match(script, /assign letter=\$Letter/u);
  assert.match(script, /\$env:SUMAFILE_TEST_ROOT = /u, 'the tests are told where the disk is');
  assert.match(script, /cargo test --locked --all-features --no-fail-fast -p sumafile-transfer -p simplefile-service -- journal crash/u);
  assert.match(script, /detach vdisk/u, 'the disk is detached whatever the tests did');
  // Until the first result is known the step reports and does not fail the run: nobody knows yet whether the
  // runner can make the disk, or what a file's ID does there. -ReportOnly goes once that is known.
  assert.match(script, /\[switch\]\$ReportOnly/u);
  assert.match(script, /GITHUB_STEP_SUMMARY/u, 'what happened is in the run summary');
});

test('the recovery and crash tests take their folders from SUMAFILE_TEST_ROOT when it is set', () => {
  assert.match(read('crates/simplefile-service/src/progress/crash.rs'), /SUMAFILE_TEST_ROOT/u);
  assert.match(read('crates/sumafile-transfer/src/journal.rs'), /SUMAFILE_TEST_ROOT/u);
});
