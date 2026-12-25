import assert from 'node:assert/strict';
import { link, mkdir, mkdtemp, rm, symlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { measureInventories } from '../measure-updater-inventories.mjs';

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
