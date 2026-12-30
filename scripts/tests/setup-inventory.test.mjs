import assert from 'node:assert/strict';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { pin } from '../lib/plugin-inputs.mjs';
import { installerLists } from '../lib/updater-components.mjs';
import { compareSetupDelivery } from '../compare-setup-delivery.mjs';
import { inventoryName, setupInventory, verifyInventory } from '../setup-inventory.mjs';
import { setupRehearsal } from './setup-reconstruction-fixture.mjs';

const sha = bytes => createHash('sha256').update(bytes).digest('hex');
const version = '1.2.3';
const host = ['SumaFile.exe', 'simplefile-service.exe', 'sumafile-engine.exe', 'SumaFile.Supervisor.exe'];
const bundled = ['com.sumafile.sevenzip', 'com.sumafile.remote', 'com.sumafile.git'];
const optional = Object.keys(pin.versions).filter(id => !bundled.includes(id));

async function fixture(t) {
  const root = await mkdtemp(join(tmpdir(), 'SumaFile setup # '));
  t.after(() => rm(root, { recursive: true, force: true }));
  const payload = join(root, 'host');
  const extra = join(root, 'setup');
  for (const [dir, ids] of [[join(payload, 'plugins'), bundled], [extra, optional]]) {
    const plugins = [];
    for (const id of ids) {
      await mkdir(join(dir, id), { recursive: true });
      await writeFile(join(dir, id, 'plugin.json'), id);
      plugins.push({ id, manifestSha256: sha(id) });
    }
    await writeFile(join(dir, 'bundled.json'), JSON.stringify({ plugins }));
  }
  for (const name of host) await writeFile(join(payload, name), name);
  return { root, payload, extra, build: () => setupInventory(version, payload, extra) };
}

test('Setup signs exact host and optional paths, bytes and version independently of the package', async t => {
  const { root, build, payload, extra } = await fixture(t);
  const bytes = await build();
  const expected = [...host, 'plugins/bundled.json', 'plugins/.sumafile-setup/bundled.json',
    ...bundled.map(id => 'plugins/' + id + '/plugin.json'),
    ...optional.map(id => 'plugins/.sumafile-setup/' + id + '/plugin.json')].sort();
  const [scope, schema, target, release, rows] = JSON.parse(bytes);
  assert.deepEqual([scope, schema, target, release], ['SumaFile.Setup.Inventory', 1, 'windows-x86_64', version]);
  assert.deepEqual(rows.map(row => row[0]), expected);
  for (const [path, size, hash] of rows) {
    const prefix = 'plugins/.sumafile-setup/';
    const input = await readFile(path.startsWith(prefix) ? join(extra, path.slice(prefix.length)) : join(payload, path));
    assert.deepEqual([size, hash], [input.length, sha(input)]);
  }
  const { publicKey, privateKey } = generateKeyPairSync('ed25519');
  const key = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url').toString('base64');
  const file = join(root, inventoryName);
  await writeFile(file, bytes);
  await writeFile(file + '.sig', sign(null, bytes, privateKey).toString('base64') + '\n');
  await verifyInventory(root, await build(), key);
  await assert.rejects(verifyInventory(root, bytes, undefined), /publisher signature/u);
  await assert.rejects(verifyInventory(root, await setupInventory('1.2.4', payload, extra), key), /sha256/u);
  await writeFile(join(payload, 'SumaFile.exe'), 'sumaFile.exe');
  await assert.rejects(verifyInventory(root, await build(), key), /sha256/u);
  await writeFile(file + '.sig', 'a'.repeat(91));
  await assert.rejects(verifyInventory(root, bytes, key), /Oversized/u);
});

test('a shared inventory, missing service, unknown files or altered plugin cannot be signed', async t => {
  const { payload, extra, build } = await fixture(t);
  for (const name of [inventoryName, 'uninstall.exe']) {
    const path = join(payload, name);
    await writeFile(path, 'stale');
    await assert.rejects(build(), /reserved/u);
    await rm(path);
  }
  const unknown = join(extra, 'extra.dll');
  await writeFile(unknown, 'unknown');
  await assert.rejects(build(), /Unknown installer component/u);
  await rm(unknown);
  const service = join(payload, 'simplefile-service.exe');
  await rm(service);
  await assert.rejects(build(), /Incomplete/u);
  await writeFile(service, 'simplefile-service.exe');
  await writeFile(join(extra, optional[0], 'plugin.json'), 'changed');
  await assert.rejects(build(), /manifest mismatch/u);
});

test('the signed target is compared directly with three independent five-plugin source catalogs', async t => {
  const { root, build, payload, extra } = await fixture(t);
  const { publicKey, privateKey } = generateKeyPairSync('ed25519');
  const key = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url').toString('base64');
  const bytes = await build();
  await writeFile(join(root, inventoryName), bytes);
  await writeFile(join(root, inventoryName + '.sig'), sign(null, bytes, privateKey).toString('base64'));
  const lists = installerLists();
  const added = 'com.sumafile.intelligentautotagger';
  const sources = ['0.8.0', '0.8.2', '0.8.5'].map(old => {
    const files = JSON.parse(bytes)[4].filter(([path]) => !path.includes('/' + added + '/'))
      .map(([path, size, hash]) => ({ path, bytes: size, sha256: path === 'SumaFile.exe' ? sha(old) : hash }));
    return { version: old, setupSha256: sha(old), files, lists };
  });
  for (const [name, dir] of [['plugins/bundled.json', join(payload, 'plugins')], ['plugins/.sumafile-setup/bundled.json', extra]]) {
    const { plugins } = JSON.parse(await readFile(join(dir, 'bundled.json')));
    lists.set(name, { plugins: plugins.filter(row => row.id !== added) });
  }
  const run = () => compareSetupDelivery(version, payload, extra, root, key, sources);
  const report = await run();
  assert.equal(report.inventorySha256, sha(bytes));
  assert.equal(report.selections.length, 64);
  for (const choice of report.selections) {
    assert.equal(choice.direct.length, 3);
    for (const direct of choice.direct) {
      assert.equal(direct.wholeFile + direct.identical, choice.full);
      assert.equal(direct.addedFiles, Number(choice.selected.includes(added)));
      assert.ok(!direct.selected.includes(added));
    }
  }
  sources[1] = sources[0];
  await assert.rejects(run, /distinct predecessor/u);
  // Keep the length identical so the check must compare file digests.
  await writeFile(join(payload, 'SumaFile.exe'), 'sumafile.exe');
  await assert.rejects(run, /sha256/u);
});

test('Setup delivery binds every reconstructed whole and delta path to the signed target and archived bases', async t => {
  const setup = await fixture(t);
  const { root, payload, extra, build } = setup;
  const app = join(payload, 'SumaFile.exe');
  await writeFile(app, Buffer.alloc(128 * 1024, 7));
  const { publicKey, privateKey } = generateKeyPairSync('ed25519');
  const key = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url').toString('base64');
  async function publish() {
    const bytes = await build();
    await writeFile(join(root, inventoryName), bytes);
    await writeFile(join(root, inventoryName + '.sig'), sign(null, bytes, privateKey).toString('base64'));
  }
  await publish();
  const { sources, dir, fullCost, index } = await setupRehearsal(setup);
  const run = () => compareSetupDelivery(version, payload, extra, root, key, sources, dir);
  const report = await run();
  assert.equal(report.format, 2);
  assert.equal(report.releaseQualified, false);
  assert.equal(report.reconstruction.index, index);
  assert.equal(report.selections.length, 64);
  assert.equal(report.selections.at(-1).fullCost, fullCost);
  assert.ok(report.selections[0].fullCost < fullCost);
  for (const choice of report.selections) {
    assert.equal(choice.direct.length, 3);
    for (const row of choice.direct) {
      assert.equal(row.attempted, 1);
      assert.equal(row.chosen, 0);
      assert.equal(row.wholeCost, row.selectedCost);
      assert.ok(row.selectedCost < choice.fullCost);
      assert.equal(row.addedFiles, Number(choice.selected.includes('com.sumafile.intelligentautotagger')));
    }
  }
  // Each alternative is coherent on its own. Neither can describe this run.
  sources.reverse();
  await assert.rejects(run(), /Setup predecessor 0.8.5/u);
  sources.reverse();
  await writeFile(app, Buffer.alloc(128 * 1024, 8));
  await publish();
  await assert.rejects(run(), /differs from signed Setup inventory/u);
  await writeFile(join(dir, 'body-6.bin'), 'bad');
  await assert.rejects(run(), /Body length differs/u);
});
