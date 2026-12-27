import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { link, mkdir, mkdtemp, rm, symlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { measureDirectInventories, measureInventories } from '../measure-updater-inventories.mjs';

async function pair(t) {
  const parent = path.resolve(tmpdir());
  const dir = await mkdtemp(path.join(parent, 'sf-inventory-'));
  assert.equal(path.dirname(dir), parent);
  t.after(() => rm(dir, { recursive: true, force: true }));
  const a = path.join(dir, 'first');
  const b = path.join(dir, 'next build');
  await mkdir(a);
  await mkdir(b);
  for (const root of [a, b]) await writeFile(path.join(root, 'same'), 'abc');
  return { a, b };
}

test('count only identical bytes at identical paths and report raw full fallback', async t => {
  const { a, b } = await pair(t);
  await writeFile(path.join(a, 'delete'), 'abc');
  await writeFile(path.join(a, 'main'), 'abc');
  await writeFile(path.join(b, 'main'), 'xyz');
  await mkdir(path.join(b, 'plugins'));
  await writeFile(path.join(b, 'plugins', 'optional'), 'abc');
  const report = await measureInventories(a, b);
  assert.equal(report.full, 9);
  assert.equal(report.identical, 3);
  assert.equal(report.wholeFile, 6);
  assert.deepEqual(report.reused, ['same']);
  assert.deepEqual(report.changed, ['main']);
  assert.deepEqual(report.added, ['plugins/optional']);
  assert.deepEqual(report.removed, ['delete']);
  assert.notEqual(report.baseline.sha256, report.candidate.sha256);
  assert.deepEqual(await measureInventories(a, b), report);
});

test('an unreadable or absent base never produces a reuse measurement', async t => {
  const { a, b } = await pair(t);
  await assert.rejects(measureInventories(path.join(a, 'absent'), b), { code: 'ENOENT' });
  await assert.rejects(measureInventories(a, a), /separate/);
  await assert.rejects(measureInventories(a, path.join(a, 'nested')), /separate/);
  await assert.rejects(measureInventories('//example.invalid/share', b), /local/);
});

test('exclude hard links and junctions from the measured trees', async t => {
  const { a, b } = await pair(t);
  await link(path.join(a, 'same'), path.join(b, 'alias'));
  await assert.rejects(measureInventories(a, b), /unlinked/);
  await rm(path.join(b, 'alias'));
  await symlink(a, path.join(b, 'junction'), 'junction');
  await assert.rejects(measureInventories(a, b), /unlinked/);
  await assert.rejects(measureInventories(path.join(b, 'junction'), a), /Linked/);
});

async function releases(t) {
  const { a, b: target } = await pair(t);
  const middle = path.join(path.dirname(a), 'middle');
  const newest = path.join(path.dirname(a), 'newest');
  await mkdir(middle);
  await mkdir(newest);
  await writeFile(path.join(a, 'removed'), 'old');
  await writeFile(path.join(middle, 'same'), 'bad');
  await writeFile(path.join(middle, 'main'), 'new main');
  await writeFile(path.join(newest, 'same'), 'abc');
  await writeFile(path.join(newest, 'main'), 'new main');
  await writeFile(path.join(target, 'main'), 'new main');
  await writeFile(path.join(target, 'optional'), 'data');
  return { sources: [a, middle, newest], target };
}

test('three direct updates use one final inventory without chaining or pooling prior bytes', async t => {
  const { sources, target } = await releases(t);
  const report = await measureDirectInventories(sources, target);
  assert.equal(report.format, 2);
  assert.equal(report.full, 15);
  assert.deepEqual(report.direct.map(row => row.wholeFile), [12, 7, 4]);
  for (const [i, row] of report.direct.entries()) {
    const pair = await measureInventories(sources[i], target);
    assert.deepEqual({ format: 1, unit: report.unit, candidate: report.candidate, full: report.full, ...row }, pair);
    assert.equal(row.identical + row.wholeFile, report.full);
    assert.ok(row.added.includes('optional'));
  }
  assert.deepEqual(report.direct[0].removed, ['removed']);
  assert.deepEqual(report.direct[1].changed, ['same']);
});

test('refuse incomplete, overlapping and duplicate direct baselines', async t => {
  const { sources, target } = await releases(t);
  const [first, middle, last] = sources;
  const direct = (...bases) => measureDirectInventories(bases, target);
  await assert.rejects(direct(first, middle), /three baseline/);
  await assert.rejects(direct(first, middle, first), /separate/);
  await assert.rejects(direct(first, middle, target), /separate/);
  await assert.rejects(direct(first, middle, path.join(first, 'child')), /separate/);
  await assert.rejects(direct(path.join(last, 'child'), middle, last), /separate/);
  await assert.rejects(direct(first, middle, '//example.invalid/share'), /local/);
  await rm(path.join(last, 'main'));
  await rm(path.join(first, 'removed'));
  await assert.rejects(direct(...sources), /distinct baseline/);
});

test('CLI preserves the pair report and never prints an incomplete direct comparison', async t => {
  const { sources, target } = await releases(t);
  const script = fileURLToPath(new URL('../measure-updater-inventories.mjs', import.meta.url));
  const run = (...args) => spawnSync(process.execPath, [script, ...args], { encoding: 'utf8', windowsHide: true });
  for (const args of [[sources[0], target], ['--direct', ...sources, target]]) {
    const result = run(...args);
    assert.equal(result.status, 0, result.stderr);
    const { scan, ...report } = JSON.parse(result.stdout);
    assert.ok(scan.wallMs >= 0);
    assert.deepEqual(report, args[0] === '--direct'
      ? await measureDirectInventories(sources, target) : await measureInventories(...args));
  }
  await rm(path.join(sources[2], 'same'));
  await rm(path.join(sources[2], 'main'));
  const failed = run('--direct', ...sources, target);
  assert.notEqual(failed.status, 0);
  assert.match(failed.stderr, /Empty inventory/);
  assert.equal(failed.stdout, '');
});
