import { statSync } from 'node:fs';
import { join } from 'node:path';

// Keep this independent of events.json so deleting a required event is detectable.
const requiredEvents = [
  'file-change',
  'operation-progress',
  'transfer-tuning',
  'search-results-batch',
  'search-complete',
  'update-chunk',
  'list_directory.chunk',
];

export function checkIpcSources(root, emitted, types) {
  for (const name of requiredEvents) {
    if (!Object.hasOwn(emitted, name)) throw new Error(`events.json missing emitted event: ${name}`);
  }
  for (const [file, entries] of [['events.json', emitted], ['types.json', types]]) {
    for (const [name, entry] of Object.entries(entries)) {
      const paths = Array.isArray(entry?.source) ? entry.source : [entry?.source];
      if (!paths.length) throw new Error(`${file} ${name} has no sources`);
      for (const path of paths) {
        // Paths in the shared schema are relative to the repository on every platform.
        if (typeof path !== 'string' || !/^(?:[\w-]+\/)+[\w-]+\.rs$/u.test(path)
            || !statSync(join(root, path), { throwIfNoEntry: false })?.isFile()) {
          throw new Error(`${file} ${name} has a missing or invalid Rust source: ${path}`);
        }
      }
    }
  }
  return { declared: Object.keys(emitted).length, required: requiredEvents.length };
}
