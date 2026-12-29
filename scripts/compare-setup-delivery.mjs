// Reconcile the G8 predecessor evidence with the exact signed Setup target.
// No path from a saved report is opened and no measured byte authorizes reuse.
import { createHash } from 'node:crypto';
import { pathToFileURL } from 'node:url';
import { replayBridgeEvidence } from './inspect-bridge-package.mjs';
import { pin } from './lib/plugin-inputs.mjs';
import { installerComponents } from './lib/updater-components.mjs';
import { inventoryOf, projectSelections } from './measure-updater-inventories.mjs';
import { setupContent, verifyInventory } from './setup-inventory.mjs';

export async function compareSetupDelivery(version, payload, optional, folder, key, sources) {
  const target = await setupContent(version, payload, optional);
  await verifyInventory(folder, target.bytes, key);
  const ids = Object.keys(pin.versions).sort();
  const baselines = sources.map(({ files, lists }) => installerComponents(files, lists, ids));
  const predecessors = sources.map(({ version, setupSha256, files }) => ({
    version, setupSha256, inventorySha256: inventoryOf(files).sha256,
  }));
  if (predecessors.length !== 3 || new Set(predecessors.map(row => row.inventorySha256)).size !== 3)
    throw new Error('Expected three distinct predecessor payloads');
  const selections = projectSelections(ids, target.components, baselines);
  return {
    format: 1, unit: 'uncompressed signed payload bytes', version,
    inventorySha256: createHash('sha256').update(target.bytes).digest('hex'),
    predecessors, selections,
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [version, payload, optional, folder, results] = process.argv.slice(2);
  const sources = await replayBridgeEvidence(results);
  const comparison = await compareSetupDelivery(version, payload, optional, folder,
    process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY, sources);
  console.log(JSON.stringify(comparison));
}
