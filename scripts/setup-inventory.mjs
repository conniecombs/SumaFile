// Setup alone owns these files. The source updater rechecks the selected
// subset under the publisher key before trusting a registered installation.
import { createHash } from 'node:crypto';
import { readFile, stat, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { readTrees } from './measure-updater-inventories.mjs';
import { installerComponents, installerLists } from './lib/updater-components.mjs';
import { pin } from './lib/plugin-inputs.mjs';
import { parseVersion } from './lib/release-version.mjs';
import { verifySetup } from './lib/updater-artifacts.mjs';

export const inventoryName = 'SumaFile.Setup.inventory.json';
const signatureName = inventoryName + '.sig';
const required = ['SumaFile.exe', 'simplefile-service.exe', 'sumafile-engine.exe', 'SumaFile.Supervisor.exe'];
const reserved = new Set([inventoryName, signatureName, 'uninstall.exe', 'SumaFile.Setup.pending'].map(name => name.toLowerCase()));
const byPath = (a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0;

export async function setupInventory(version, payload, optional) {
  return (await setupContent(version, payload, optional)).bytes;
}

export async function setupContent(version, payload, optional) {
  const lists = installerLists();
  const prefix = 'plugins/.sumafile-setup/';
  const extra = new Map([['bundled.json', null]]);
  const [host, plugins] = await readTrees([payload, optional], [lists, extra]);
  if (lists.get(prefix + 'bundled.json') || host.files.some(file => reserved.has(file.path.split('/')[0].toLowerCase()))) {
    throw new Error('Shared payload contains a reserved Setup file.');
  }
  lists.set(prefix + 'bundled.json', extra.get('bundled.json'));
  const files = [...host.files, ...plugins.files.map(row => ({ ...row, path: prefix + row.path }))].sort(byPath);
  const components = installerComponents(files, lists, Object.keys(pin.versions), { requireAll: true });
  const names = new Set(files.map(file => file.path.toLowerCase()));
  if (names.size !== files.length || files.length > 4096 || required.some(name => !files.some(file => file.path === name))
      || files.some(row => !/^[ -~]+$/u.test(row.path) || row.path.length > 512)
      || host.bytes + plugins.bytes > 1024 * 1024 * 1024) {
    throw new Error('Incomplete or unsupported Setup inventory.');
  }
  const bytes = Buffer.from(JSON.stringify(['SumaFile.Setup.Inventory', 1, 'windows-x86_64', parseVersion(version).display,
    files.map(row => [row.path, row.bytes, row.sha256])]));
  if (bytes.length > 1024 * 1024) throw new Error('Oversized Setup inventory.');
  return { bytes, components };
}

export async function verifyInventory(folder, expected, publicKey) {
  const file = join(folder, inventoryName);
  const sig = join(folder, signatureName);
  if ((await stat(sig)).size > 90) throw new Error('Oversized Setup inventory signature.');
  const signature = (await readFile(sig, 'utf8')).replace(/\r?\n$/u, '');
  const sha256 = createHash('sha256').update(expected).digest('hex');
  if (!verifySetup(file, { size: expected.length, sha256, signature }, publicKey))
    throw new Error('The Setup inventory requires a publisher signature.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [action, version, payload, optional, folder] = process.argv.slice(2);
  const bytes = await setupInventory(version, payload, optional);
  if (action === 'write') await writeFile(join(folder, inventoryName), bytes, { flag: 'wx' });
  else if (action === 'verify') await verifyInventory(folder, bytes, process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY);
  else throw new Error('Expected write or verify.');
}
