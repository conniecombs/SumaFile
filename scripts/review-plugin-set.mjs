// A maintainer runs this explicitly for a new release. Never edit the lock or
// obtain expected hashes from the release during a normal build.
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { pin, root } from './lib/plugin-inputs.mjs';
import {
  acquireArchive, archiveUrl, expandArchive, metadataHash, verifyMetadata,
} from './lib/plugin-archives.mjs';

const [version, commit, directory] = process.argv.slice(2);
assert(process.argv.length === 4 || process.argv.length === 5,
  'Expected <version> <plugin-commit> [release-directory]');
assert.match(commit, /^[a-f0-9]{40}$/);
const candidate = { ...pin, commit, archives: { version } };
const target = join(root, 'target');
mkdirSync(target, { recursive: true });
let manifests;
for (const configuration of ['Debug', 'Release']) {
  const work = mkdtempSync(join(target, 'review-'));
  try {
    const url = archiveUrl(version, configuration);
    const archive = await acquireArchive(work, url, undefined, { directory });
    const record = expandArchive(work, configuration, archive);
    const plugins = record.index.plugins.map(({ id, version, manifestSha256 }) => ({ id, version, manifestSha256 }));
    if (manifests) assert.deepEqual(plugins, manifests, 'Debug and Release manifests disagree');
    manifests = plugins;
    candidate.versions = Object.fromEntries(plugins.map(p => [p.id, p.version]));
    candidate.archives[configuration] = {
      url, sha256: archive.sha256, metadataSha256: metadataHash(record),
    };
    verifyMetadata(record, configuration, candidate);
  } finally {
    rmSync(work, { recursive: true, force: true, maxRetries: 3 });
  }
}
console.log(JSON.stringify(candidate, null, 2));
