import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { checkFolderRun, summarizeFolderRun } from '../lib/folder-performance.mjs';
import { folderReport } from '../lib/folder-performance-html.mjs';

function example() {
  const opens = [700, 8, 6, 4, 2, 9, 1].map((first, run) => ({
    scenario: 'measured-open', run, first, ready: first + 2, total: 100000,
    allocated: run === 0 ? 999 : 120, foreground: run === 2,
  }));
  const warm = { scenario: 'warm-median', first: 5, ready: 7, visits: 6, view: 'list',
    populatedPeer: true, p95: 9, p99: 9, maximum: 9 };
  const stress = { scenario: 'stress-switch', view: 'list', visits: 101, created: 1, checkedRows: 1818,
    samples: [0, 100, 101].map(visit => ({ visit, privateBytes: 102400, handles: 33, created: visit ? 1 : 0 })) };
  return { passed: true, failure: null, results: [...opens, warm, stress] };
}

test('first visit is excluded and default theme does not need a theme checkpoint', () => {
  const run = summarizeFolderRun(example());
  assert.deepEqual(run.times, [8, 6, 4, 2, 9, 1]);
  assert.deepEqual([run.initial, run.first, run.ready, run.allocated, run.foreground], [700, 5, 7, 120, 1]);
  assert.equal(run.theme, 'system');
  assert.equal(run.stress.samples.at(-1).visit, 101);
});

test('nearest rank percentiles use all returns, even if timings arrived out of order', () => {
  const r = example();
  r.results.at(-2).visits = 100;
  Object.assign(r.results.at(-2), { first: 50.5, ready: 52.5, p95: 95, p99: 99, maximum: 100 });
  const visits = Array.from({ length: 100 }, (_, i) =>
    ({ ...r.results[1], run: i + 1, first: 100 - i, ready: 102 - i }));
  r.results.splice(1, 6, ...visits);
  assert.equal(summarizeFolderRun(r).p95, 95);
  r.results.at(-2).p95 = 94;
  assert.throws(() => summarizeFolderRun(r), /disagrees/);
});

test('failed, truncated, repeated or malformed samples cannot produce a passing report', () => {
  for (const damage of [
    r => { r.passed = false; }, r => { r.failure = 'aborted'; }, r => r.results.shift(),
    r => { r.results[1].run = 0; }, r => { r.results[1].total = 100; },
    r => { r.results[3].ready = 0; }, r => { r.results[1].first = '8'; },
    r => { r.results[1].allocated = -1; }, r => r.results.push(r.results.at(-2)),
    r => { r.results.at(-2).view = '<img>'; }, r => { r.results.at(-2).ready = 9; },
    r => { r.results.at(-1).checkedRows = 0; }, r => { r.results.at(-1).samples.pop(); },
    r => { r.results.at(-1).samples[1].visit = 99; }, r => { r.results.at(-1).created = 99; },
    r => { r.results.at(-2).populatedPeer = false; }, r => r.results.push({ scenario: 'window-theme', theme: '<script>' }),
  ]) {
    const r = example();
    damage(r);
    assert.throws(() => summarizeFolderRun(r), Error, String(damage));
  }
});

test('budget edges pass exactly and no switch test cannot imply zero allocations', () => {
  const r = example();
  const run = summarizeFolderRun(r);
  assert.deepEqual(checkFolderRun(run, { minVisits: 6, minSwitches: 101, maxControls: 1, maxP95Ms: 9 }), []);
  assert.equal(checkFolderRun(run, { minVisits: 7, minSwitches: 102, maxControls: 0, maxP95Ms: 8.99 }).length, 4);
  r.results.pop();
  r.results.at(-1).populatedPeer = false;
  const short = summarizeFolderRun(r);
  assert.deepEqual(checkFolderRun(short, {}), []);
  assert.equal(checkFolderRun(short, { maxControls: 0 }).length, 1);
  assert.equal(checkFolderRun(short, { minSwitches: 1 }).length, 1);
});

test('HTML contains a common scale, raw observations and no input paths or scripts', () => {
  const r = example();
  r.results.push({ scenario: 'window-theme', theme: 'dark', path: 'private-data' });
  r.results[2].stages = ['<script>'];
  const run = { ...summarizeFolderRun(r), number: 1, errors: [] };
  const html = folderReport([run, { ...run, number: 2, stress: null }], { maxControls: 1 });
  assert.match(html, /All checks passed/);
  assert.match(html, /1,818 rows checked/);
  assert.match(html, /No switch test/);
  assert.equal(html.match(/0–10 ms/gu).length, 2);
  assert.equal(html.match(/<rect /gu).length, 12);
  assert.doesNotMatch(html, /private-data|<script|undefined|NaN|https?:/iu);
});

test('command accepts run roots or JSON, reports a missed budget and never overwrites files', t => {
  const folder = mkdtempSync(join(tmpdir(), 'folder report '));
  t.after(() => rmSync(folder, { recursive: true, force: true }));
  const path = join(folder, 'reports', 'Performance', 'report.json');
  const output = join(folder, 'test.html');
  mkdirSync(join(folder, 'reports', 'Performance'), { recursive: true });
  writeFileSync(path, '\uFEFF' + JSON.stringify(example()));
  const script = fileURLToPath(new URL('../report-folder-performance.mjs', import.meta.url));
  const invoke = (...args) => spawnSync(process.execPath, [script, ...args], { encoding: 'utf8', windowsHide: true });
  const ok = invoke(folder, '--max-p95-ms', '9');
  assert.equal(ok.status, 0, ok.stderr);
  const bad = invoke(path, '--html', output, '--max-controls', '0');
  assert.equal(bad.status, 1, bad.stderr);
  assert.match(bad.stderr, /more than 0/);
  assert.match(readFileSync(output, 'utf8'), /1 failed/);
  const again = invoke(folder, '--html', output);
  assert.equal(again.status, 2);
  assert.match(readFileSync(output, 'utf8'), /1 failed/);
  assert.equal(invoke(folder, '--min-visits', '3.1').status, 2);
  assert.equal(invoke(folder, '--max-p95-ms', 'NaN').status, 2);
  assert.equal(invoke(folder, '--html', path).status, 2);
});
