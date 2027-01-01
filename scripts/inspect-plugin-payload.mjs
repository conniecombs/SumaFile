// Read-only compatibility evidence for a clean copy of the shipping folders.
// This command never imports, executes or approves plugins.
import assert from 'node:assert/strict';
import { localDirectory } from './lib/plugin-archives.mjs';
import { pin } from './lib/plugin-inputs.mjs';
import { inventoryPayload } from './lib/plugin-set.mjs';

const [payload, ...extra] = process.argv.slice(2);
assert(payload && !extra.length, 'Expected a local directory containing plugins and marketplace');
console.log(JSON.stringify(inventoryPayload(localDirectory(payload), pin.versions), null, 2));
