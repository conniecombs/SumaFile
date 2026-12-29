import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { inspectBridgePackage, replayBridgeSelection } from '../inspect-bridge-package.mjs';

const sha = data => createHash('sha256').update(data).digest('hex');
const setup = sha('local setup');

async function extracted(t) {
  const parent = path.resolve(tmpdir());
  const dir = await mkdtemp(path.join(parent, 'sf-bridge-'));
  t.after(async () => {
    assert.equal(path.dirname(dir), parent);
    assert.ok(path.basename(dir).startsWith('sf-bridge-'));
    await rm(dir, { recursive: true, force: true });
  });
  const write = async (name, bytes) => {
    const file = path.join(dir, name);
    await mkdir(path.dirname(file), { recursive: true });
    await writeFile(file, bytes);
  };
  for (const name of ['SumaFile.exe', 'uninstall.exe', 'SumaFile.dll', 'simplefile-service.exe',
    'SimpleFile.Core.dll', 'SimpleFile.Ipc.dll', '$PLUGINSDIR/System.dll']) await write(name, name);
  const ids = ['sevenzip', 'remote', 'git', 'textinspector', 'filemix'].map(id => 'com.sumafile.' + id);
  for (const [root, entries] of [['plugins', ids.slice(0, 3)], ['plugins/.sumafile-setup', ids.slice(3)]]) {
    for (const id of entries) await write(root + '/' + id + '/plugin.json', id);
    await write(root + '/bundled.json', JSON.stringify({ plugins: entries.map(id => ({ id, manifestSha256: sha(id) })) }));
  }
  const read = result => inspectBridgePackage(dir, '0.8.5', setup, result);
  const catalog = await read();
  const Selections = Array.from({ length: 32 }, (_, Mask) => {
    const files = catalog.Files.filter(row => {
      const i = ids.findIndex(id => row.Path.includes('/' + id + '/'));
      return i === -1 || (Mask >>> i & 1);
    });
    const data = files.map(row => [row.Path, row.Bytes, row.Sha256].join('\0') + '\n').join('');
    return { Mask, Files: files.length, Bytes: files.reduce((n, f) => n + f.Bytes, 0), Sha256: sha(data) };
  });
  return { dir, write, read, result: { Version: '0.8.5', Applied: 31, SetupSha256: setup, Selections } };
}

test('archived bridge choices remain tied to the staged catalog and plugin lists', async t => {
  const { dir, read, result } = await extracted(t);
  const catalog = await read();
  const index = JSON.stringify(catalog) + '\r\n';
  const staged = catalog.Files.map(row => ({
    path: 'bridge-sources\\0.8.5\\' + row.Path.replaceAll('/', '\\'),
    bytes: row.Bytes, sha256: row.Sha256.toUpperCase(),
  }));
  staged.push({ path: 'bridge-sources\\0.8.5.json', bytes: Buffer.byteLength(index), sha256: sha(index).toUpperCase() });
  const bundles = {};
  for (const name of ['plugins/bundled.json', 'plugins/.sumafile-setup/bundled.json'])
    bundles[name] = await readFile(path.join(dir, name), 'utf8');
  const saved = { version: '0.8.5', setupSha256: setup, files: catalog.Files.length, selections: 32,
    applied: { ...result.Selections[31] }, bundles };
  const verify = () => replayBridgeSelection('0.8.5', saved, staged, result);
  const source = verify();
  assert.equal(source.version, '0.8.5');
  assert.equal(source.setupSha256, setup);
  assert.equal(source.files.length, catalog.Files.length - 1);
  assert.ok(source.files.every(row => row.path !== 'uninstall.exe' && !row.path.startsWith('$')));
  assert.equal(source.lists.size, 2);
  staged.push({ ...staged[0], path: staged[0].path.toUpperCase().replace('BRIDGE-SOURCES', 'bridge-sources') });
  assert.throws(verify, /Ambiguous bridge inventory/u);
  staged.pop();
  saved.applied.Files++;
  assert.throws(verify, /Mismatched archived predecessor/u);
  saved.applied.Files--;
  staged.at(-1).sha256 = sha('another catalog').toUpperCase();
  assert.throws(verify, /Mismatched archived predecessor/u);
  staged.at(-1).sha256 = sha(index).toUpperCase();
  result.Selections[15].Bytes++;
  assert.throws(verify, /Mismatched bridge selection 15/u);
  result.Selections[15].Bytes--;
  bundles['plugins/bundled.json'] += ' ';
  assert.throws(verify, /changed archived list/u);
});

test('the bridge checks every historical choice, including selections with equal file counts', async t => {
  const { read, result } = await extracted(t);
  assert.equal((await read(result)).Files.length, 13);
  const rows = result.Selections;
  assert.equal(rows[8].Files, rows[4].Files);
  rows[8].Sha256 = rows[4].Sha256;
  await assert.rejects(read(result), /Mismatched bridge selection 8/);
});

test('a bridge report cannot substitute a different installer, feature set or setup helper', async t => {
  const { read, result, write } = await extracted(t);
  for (const change of [{ SetupSha256: sha('other') }, { Applied: 7 }, { Selections: result.Selections.slice(1) }])
    await assert.rejects(read({ ...result, ...change }), /Incomplete bridge selection/);
  await write('$PLUGINSDIR/foreign.dll', 'extra');
  await assert.rejects(read(), /Unexpected legacy installation/);
});

test('a changed bundled plugin blocks creation of a historical catalog', async t => {
  const { read, write } = await extracted(t);
  await write('plugins/com.sumafile.git/plugin.json', 'changed');
  await assert.rejects(read(), /manifest mismatch/);
});
