import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { link, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { measureDirectInventories, measureInstallerSelections, measureInventories } from '../measure-updater-inventories.mjs';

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
  await assert.rejects(measureDirectInventories(sources, target), { message: 'Empty inventory: ' + sources[2] });
  const failed = run('--direct', ...sources, target);
  assert.notEqual(failed.status, 0);
  assert.match(failed.stderr, /Error: Empty inventory/);
  assert.equal(failed.stdout, '');
});

const bundled = ['sevenzip', 'remote', 'git'];
const optional = ['textinspector', 'filemix', 'intelligentautotagger'];

async function installer(t) {
  const { sources, target } = await releases(t);
  for (const dir of [...sources, target]) {
    const plugins = path.join(dir, 'plugins');
    const setup = path.join(plugins, '.sumafile-setup');
    await mkdir(setup, { recursive: true });
    await writeFile(path.join(dir, 'SumaFile.exe'), 'host');
    await writeFile(path.join(dir, 'optional-package.sfplugin'), 'always shipped');
    for (const folder of [plugins, setup]) {
      const entries = [];
      for (const name of folder === plugins ? bundled : optional) {
        if (name === 'intelligentautotagger' && dir !== target) continue;
        const plugin = path.join(folder, 'com.sumafile.' + name);
        await mkdir(plugin);
        await writeFile(path.join(plugin, 'plugin.json'), name);
        entries.push({ id: 'com.sumafile.' + name, manifestSha256: createHash('sha256').update(name).digest('hex') });
        await writeFile(path.join(plugin, 'ui.dll'), name === 'git' && dir === target ? 'new' : 'old');
      }
      await writeFile(path.join(folder, 'bundled.json'), JSON.stringify({ plugins: entries }));
    }
  }
  return { sources, target };
}

test('each selection matches the same files scanned separately, including a newly available plugin', async t => {
  const { sources, target } = await installer(t);
  const report = await measureInstallerSelections(sources, target);
  assert.equal(report.format, 3);
  assert.equal(report.selections.length, 64);
  assert.equal(new Set(report.selections.map(row => row.candidateSha256)).size, 64);
  for (const row of report.selections) {
    assert.equal(row.direct.length, 3);
    for (const update of row.direct) {
      assert.equal(update.identical + update.wholeFile, row.full);
      assert.equal(update.addedFiles + update.reusedFiles + update.changedFiles, row.files);
      assert.deepEqual(update.selected, row.selected.filter(id => id !== 'com.sumafile.intelligentautotagger'));
    }
  }
  // Remove optional directories on disk. Both bundled.json files and the
  // marketplace package still belong to the default selection.
  for (const dir of [...sources, target]) {
    for (const id of optional) {
      await rm(path.join(dir, 'plugins', '.sumafile-setup', 'com.sumafile.' + id), { recursive: true, force: true });
    }
  }
  const plain = await measureDirectInventories(sources, target);
  const defaults = report.selections.find(row => row.selected.length === 3 &&
    bundled.every(id => row.selected.includes('com.sumafile.' + id)));
  assert.equal(defaults.candidateSha256, plain.candidate.sha256);
  assert.equal(defaults.full, plain.full);
  assert.deepEqual(defaults.direct.map(row => row.wholeFile), plain.direct.map(row => row.wholeFile));
});

test('selection reports reject unknown, duplicate or incomplete plugin inputs', async t => {
  const { sources, target } = await installer(t);
  const plugins = path.join(target, 'plugins');
  const misplaced = path.join(plugins, '.sumafile-setup', 'com.sumafile.git');
  const run = () => measureInstallerSelections(sources, target);
  await writeFile(path.join(plugins, 'unexpected.txt'), 'unowned');
  await assert.rejects(run(), /Unknown installer component/);
  await rm(path.join(plugins, 'unexpected.txt'));
  await mkdir(misplaced);
  await writeFile(path.join(misplaced, 'plugin.json'), 'duplicate');
  await assert.rejects(run(), /Unknown installer component/);
  await rm(misplaced, { recursive: true });
  await rm(path.join(plugins, 'com.sumafile.git', 'plugin.json'));
  await assert.rejects(run(), /Missing plugin manifest/);
  await rm(path.join(plugins, 'com.sumafile.git'), { recursive: true });
  const index = path.join(plugins, 'bundled.json');
  const list = JSON.parse(await readFile(index, 'utf8'));
  list.plugins = list.plugins.filter(entry => entry.id !== 'com.sumafile.git');
  await writeFile(index, JSON.stringify(list));
  await assert.rejects(run(), /Missing candidate plugin/);
  await rm(index);
  await assert.rejects(run(), /Missing installer file/);
});

test('a baseline may omit a feature only if its own component list agrees', async t => {
  const { sources, target } = await installer(t);
  const dir = path.join(sources[0], 'plugins', '.sumafile-setup');
  const listPath = path.join(dir, 'bundled.json');
  const list = JSON.parse(await readFile(listPath, 'utf8'));
  const run = () => measureInstallerSelections(sources, target);
  await writeFile(listPath, JSON.stringify({ plugins: [...list.plugins, list.plugins[0]] }));
  await assert.rejects(run(), /Duplicate plugin/);
  await writeFile(listPath, JSON.stringify(list));
  const folder = path.join(dir, list.plugins[0].id);
  await writeFile(path.join(folder, 'plugin.json'), 'altered');
  await assert.rejects(run(), /Plugin manifest mismatch/);
  await rm(folder, { recursive: true });
  await assert.rejects(run(), /Missing plugin manifest/);
});
