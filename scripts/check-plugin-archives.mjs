// Read-only qualification. Keep the two results independent so an absent
// archive cannot hide a failed integrity check for the other configuration.
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { parseArgs } from 'node:util';
import { MissingPluginInput, verifyOfflineArchive } from './lib/plugin-archives.mjs';
import { root } from './lib/plugin-inputs.mjs';
import { validateOptions } from './prepare-plugins.mjs';

const { values } = parseArgs({ options: {
  'archive-dir': { type: 'string' }, 'stage-root': { type: 'string' },
  'archives-only': { type: 'boolean' }, payload: { type: 'string' },
} });
const archiveDir = values['archive-dir'];
const archivesOnly = values['archives-only'] ?? false;
assert(!archivesOnly || (values['stage-root'] === undefined && values.payload === undefined),
  '--archives-only cannot include --stage-root or --payload');
assert(values.payload === undefined || values.payload.trim(), 'Missing path for --payload');
const stageRoot = archivesOnly ? undefined : values['stage-root'] ?? join(root, 'target', 'plugin-stage');

const results = [];
for (const configuration of ['Debug', 'Release']) {
  validateOptions({ ...values, configuration, offline: true });
  const payload = configuration === 'Release' ? values.payload : undefined;
  try {
    const evidence = await verifyOfflineArchive(configuration, { archiveDir, stageRoot, payload });
    results.push({ configuration, status: 'PASS', ...evidence });
  } catch (error) {
    results.push({
      configuration, status: error instanceof MissingPluginInput ? 'BLOCKED' : 'FAIL',
      reason: error.message.split(/\r?\n/u)[0].slice(0, 512),
    });
  }
}
const status = ['FAIL', 'BLOCKED', 'PASS'].find(state => results.some(row => row.status === state));
console.log(JSON.stringify({ status, archivesOnly, payloadRequested: values.payload !== undefined, results }, null, 2));
if (status !== 'PASS') process.exitCode = 1;
