// Reconcile the G8 predecessor evidence with the exact signed Setup target.
// No path from a saved report is opened and no measured byte authorizes reuse.
import { createHash } from 'node:crypto';
import { pathToFileURL } from 'node:url';
import { readVerifiedReconstruction } from './check-updater-reconstruction.mjs';
import { replayBridgeEvidence } from './inspect-bridge-package.mjs';
import { pin } from './lib/plugin-inputs.mjs';
import { installerComponents } from './lib/updater-components.mjs';
import { setupSelectionCosts } from './lib/setup-delivery-pricing.mjs';
import { inventoryOf, projectSelections } from './measure-updater-inventories.mjs';
import { setupContent, verifyInventory } from './setup-inventory.mjs';

// A tree scan walks directories, while Setup sorts the complete relative
// paths. Compare exact members rather than requiring identical scan order.
function requireContents(scan, files, label) {
  const expected = new Map(files.map(file => [file.path, file]));
  for (const row of scan.files) {
    const file = expected.get(row.path);
    if (!file || file.bytes !== row.bytes || file.sha256 !== row.sha256)
      throw new Error('Reconstruction differs from ' + label + ': ' + row.path);
    expected.delete(row.path);
  }
  if (expected.size) throw new Error('Reconstruction omits files from ' + label);
}

export async function compareSetupDelivery(version, payload, optional, folder, key, sources, reconstruction) {
  const verified = reconstruction === undefined ? null : await readVerifiedReconstruction(reconstruction);
  const target = await setupContent(version, payload, optional);
  await verifyInventory(folder, target.bytes, key);
  const ids = Object.keys(pin.versions).sort();
  const baselines = sources.map(({ files, lists }) => installerComponents(files, lists, ids));
  const predecessors = sources.map(({ version, setupSha256, files }) => ({
    version, setupSha256, inventorySha256: inventoryOf(files).sha256,
  }));
  if (predecessors.length !== 3 || new Set(predecessors.map(row => row.inventorySha256)).size !== 3)
    throw new Error('Expected three distinct predecessor payloads');
  const result = {
    format: verified ? 2 : 1, unit: 'uncompressed signed payload bytes', version,
    inventorySha256: createHash('sha256').update(target.bytes).digest('hex'),
    predecessors,
  };
  if (verified) {
    const { scan, measurements, report } = verified;
    requireContents(scan.candidate, target.components.filesFor(ids), 'signed Setup inventory');
    sources.forEach((source, i) =>
      requireContents(scan.direct[i].baseline, source.files, 'Setup predecessor ' + source.version));
    result.releaseQualified = false;
    result.costUnit = 'modeled file and entry bytes, excluding delivery overhead';
    result.requestUnit = 'rehearsal metadata once plus encoded bodies, excluding transport overhead';
    result.reconstruction = {
      scope: report.scope, index: report.index, key: report.key, candidate: report.candidate,
      measurementFormat: measurements.format, generation: measurements.generation,
      metadataBytes: report.metadata,
    };
  }
  result.selections = projectSelections(ids, target.components, baselines,
    verified ? setupSelectionCosts(verified) : undefined);
  return result;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [version, payload, optional, folder, results, ...extra] = process.argv.slice(2);
  if (!results || (extra.length && (extra.length !== 2 || extra[0] !== '--reconstruction' || !extra[1])))
    throw new Error('Supply version, portable payload, Setup plugins, inventory folder, bridge results and optionally --reconstruction DIRECTORY');
  const sources = await replayBridgeEvidence(results);
  const comparison = await compareSetupDelivery(version, payload, optional, folder,
    process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY, sources, extra[1]);
  console.log(JSON.stringify(comparison));
}
