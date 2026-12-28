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
  if (!masks.has(version) || typeof setupSha256 !== 'string' || !/^[a-f0-9]{64}$/u.test(setupSha256))
    throw new Error('Expected a supported predecessor and a verified SHA-256');
  const lists = installerLists();
  const [tree] = await readTrees([source], [lists]);
  // NSIS expands this helper only in its own temporary directory.
  const files = tree.files.filter(row => row.path !== '$PLUGINSDIR/System.dll');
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
    verified.push({ version, setupSha256: catalog.SetupSha256, files: observed.Files.length,
      selections: report.Selections.length, applied: report.Selections[report.Applied] });
  }
  return verified;
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const args = process.argv.slice(2);
  const output = args[0] === '--verify' ? await checkBridgeEvidence(args[1], args[2]) :
    await inspectBridgePackage(...args);
  console.log(JSON.stringify(output));
}
