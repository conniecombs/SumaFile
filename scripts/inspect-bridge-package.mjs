// Read only a fresh extraction of an independently pinned legacy NSIS package.
// No entry is executed. The pilot signs a copy of this record with its test key.
import { pathToFileURL } from 'node:url';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { isDeepStrictEqual } from 'node:util';
import { readTrees } from './measure-updater-inventories.mjs';
import { installerComponents, installerLists } from './lib/updater-components.mjs';

const legacy = ['sevenzip', 'remote', 'git', 'textinspector', 'filemix'].map(id => 'com.sumafile.' + id);

const masks = new Map([['0.8.0', 0], ['0.8.2', 7], ['0.8.5', 31]]);
export async function inspectBridgePackage(source, version, setupSha256, result = null) {
  checkIdentity(version, setupSha256);
  const lists = installerLists();
  const [tree] = await readTrees([source], [lists]);
  return inspectInventory(tree.files, lists, version, setupSha256, result);
}

function checkIdentity(version, setupSha256) {
  if (!masks.has(version) || typeof setupSha256 !== 'string' || !/^[a-f0-9]{64}$/u.test(setupSha256))
    throw new Error('Expected a supported predecessor and a verified SHA-256');
}

function inspectInventory(inventory, lists, version, setupSha256, result) {
  // NSIS expands this helper only in its own temporary directory.
  const files = inventory.filter(row => row.path !== '$PLUGINSDIR/System.dll');
  const names = new Set(files.map(row => row.path));
  if (files.some(row => row.path.startsWith('$')) ||
      !['uninstall.exe', 'SumaFile.dll', 'simplefile-service.exe', 'SimpleFile.Core.dll', 'SimpleFile.Ipc.dll']
        .every(name => names.has(name))) throw new Error('Unexpected legacy installation contents');
  const components = installerComponents(files, lists, legacy, { requireAll: true });
  if (result) checkSelections(result, version, setupSha256, components);
  return {
    Scope: 'sumafile/test-nsis-files/v1', Version: version, SetupSha256: setupSha256,
    Files: files.map(row => ({ Path: row.path, Bytes: row.bytes, Sha256: row.sha256 }))
      .sort((a, b) => a.Path < b.Path ? -1 : a.Path > b.Path ? 1 : 0),
  };
}

// Independently derive membership from bundled.json and compare it to the
// .NET selector, including the measurements for choices not activated.
function checkSelections(result, version, setupSha256, components) {
  if (result.Version !== version || result.SetupSha256 !== setupSha256 ||
      result.Applied !== masks.get(version) || !Array.isArray(result.Selections) || result.Selections.length !== 32)
    throw new Error('Incomplete bridge selection evidence');
  for (let mask = 0; mask < 32; mask++) {
    const selected = components.filesFor(legacy.filter((_, i) => mask & (1 << i)))
      .sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
    const digest = createHash('sha256');
    for (const f of selected) digest.update(f.path + '\0' + f.bytes + '\0' + f.sha256 + '\n');
    const row = result.Selections[mask];
    if (row?.Mask !== mask || row.Files !== selected.length || row.Bytes !== selected.reduce((n, f) => n + f.bytes, 0)
        || row.Sha256 !== digest.digest('hex')) throw new Error('Mismatched bridge selection ' + mask);
  }
}

export async function checkBridgeEvidence(stage, results) {
  const verified = [];
  for (const version of masks.keys()) {
    const catalog = JSON.parse(await readFile(join(stage, version + '.json'), 'utf8'));
    const report = JSON.parse(await readFile(join(results, 'bridge-' + version + '.json'), 'utf8'));
    const observed = await inspectBridgePackage(join(stage, version), version, catalog.SetupSha256, report);
    if (!isDeepStrictEqual(catalog, observed)) throw new Error('Legacy inventory changed');
    // Keep just the two component lists. The large extracted trees can be
    // removed after the run without losing the ability to replay selection.
    const bundles = {};
    for (const name of installerLists().keys()) {
      bundles[name] = await readFile(join(stage, version, name), 'utf8');
      const row = observed.Files.find(file => file.Path === name);
      if (!matches(bundles[name], row.Bytes, row.Sha256)) throw new Error('Changed installer list: ' + name);
    }
    verified.push(summary(observed, report, bundles));
  }
  return verified;
}

function summary(catalog, report, bundles) {
  return { version: catalog.Version, setupSha256: catalog.SetupSha256, files: catalog.Files.length,
    selections: report.Selections.length, applied: report.Selections[report.Applied], bundles };
}

function matches(data, bytes, sha256) {
  return typeof data === 'string' && bytes === Buffer.byteLength(data)
    && sha256 === createHash('sha256').update(data).digest('hex');
}

// All paths here are inventory keys. Only open fixed output names, never a
// file chosen by the archived evidence. Recreate the original NSIS catalog
// and compare every mask again, including the 93 that were never installed.
export function replayBridgeSelection(version, saved, staged, report) {
  checkIdentity(version, saved.setupSha256);
  const inventory = [];
  const names = new Set();
  const prefix = 'bridge-sources/' + version;
  let index;
  for (const entry of staged) {
    const key = entry.path.replaceAll('\\', '/');
    if (key !== prefix + '.json' && !key.startsWith(prefix + '/')) continue;
    if (names.has(key.toUpperCase()) || !Number.isSafeInteger(entry.bytes) || entry.bytes < 0 ||
        typeof entry.sha256 !== 'string' || !/^[A-F0-9]{64}$/u.test(entry.sha256))
      throw new Error('Ambiguous bridge inventory');
    names.add(key.toUpperCase());
    const sha256 = entry.sha256.toLowerCase();
    if (key === prefix + '.json') index = { bytes: entry.bytes, sha256 };
    else inventory.push({ path: key.slice(prefix.length + 1), bytes: entry.bytes, sha256 });
  }
  const lists = installerLists();
  for (const name of lists.keys()) {
    const row = inventory.find(file => file.path === name);
    const data = saved.bundles?.[name];
    if (!row || row.bytes > 1024 * 1024 || !matches(data, row.bytes, row.sha256))
      throw new Error('Missing or changed archived list: ' + name);
    lists.set(name, JSON.parse(data));
  }
  const catalog = inspectInventory(inventory, lists, version, saved.setupSha256, report);
  // Import-PilotBridgePackages writes one compact UTF-8 line on Windows.
  if (!index || !matches(JSON.stringify(catalog) + '\r\n', index.bytes, index.sha256) ||
      !isDeepStrictEqual(saved, summary(catalog, report, saved.bundles)))
    throw new Error('Mismatched archived predecessor ' + version);
  // The generated uninstaller and the extractor's helpers have no source
  // counterpart in the publisher's signed file list.
  const files = catalog.Files.filter(row => row.Path !== 'uninstall.exe')
    .map(({ Path: path, Bytes: bytes, Sha256: sha256 }) => ({ path, bytes, sha256 }));
  return { version, setupSha256: catalog.SetupSha256, files, lists };
}

export async function replayBridgeEvidence(results) {
  const proof = JSON.parse(await readFile(join(results, 'pilot-evidence.json'), 'utf8'));
  if (!Array.isArray(proof.bridgeSources) || proof.bridgeSources.length !== masks.size)
    throw new Error('Expected three archived predecessors');
  const sources = [];
  for (const [index, version] of [...masks.keys()].entries()) {
    const report = JSON.parse(await readFile(join(results, 'bridge-' + version + '.json'), 'utf8'));
    sources.push(replayBridgeSelection(version, proof.bridgeSources[index], proof.files, report));
  }
  if (new Set(sources.map(row => row.setupSha256)).size !== sources.length)
    throw new Error('Repeated predecessor installer');
  return sources;
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const args = process.argv.slice(2);
  const output = args[0] === '--recheck' ? (await replayBridgeEvidence(args[1])).length === masks.size :
    args[0] === '--verify' ? await checkBridgeEvidence(args[1], args[2]) : await inspectBridgePackage(...args);
  console.log(JSON.stringify(output));
}
