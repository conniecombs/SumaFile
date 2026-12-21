import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { acquireArchive, archivePin, archiveUrl, metadataHash, verifyMetadata } from '../lib/plugin-archives.mjs';
import { pin } from '../lib/plugin-inputs.mjs';
import { archiveEntries } from '../lib/plugin-set.mjs';
import { validateOptions } from '../prepare-plugins.mjs';

const url = archiveUrl('1.2.3', 'Debug');
const data = Buffer.from('Windows plugin fixture');
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const digest = hash(data);
function workspace(t) {
  const work = mkdtempSync(join(tmpdir(), 'plugin-input-'));
  t.after(() => rmSync(work, { recursive: true, force: true }));
  return { work, cache: join(work, 'cache') };
}

test('only canonical, versioned GitHub assets with two complete SHA-256 pins', () => {
  for (const configuration of ['Debug', 'Release']) {
    const lock = structuredClone(pin);
    const entry = archivePin(configuration, lock);
    for (const field of ['url', 'sha256', 'metadataSha256']) {
      const saved = entry[field];
      entry[field] = field === 'url' ? saved.replace('/download/', '/latest/download/') : 'a'.repeat(63);
      assert.throws(() => archivePin(configuration, lock));
      entry[field] = saved;
    }
    assert.equal(archiveEntries(configuration).filter(s => s.startsWith('test-tools/')).length,
      configuration === 'Debug' ? 4 : 0);
  }
  for (const version of ['latest', '../1.0.0', 'v1.0.0', '1.0.0/../', '1.00.0']) {
    assert.throws(() => archiveUrl(version, 'Debug'));
  }
  assert.throws(() => validateOptions({ configuration: 'Release', test: true }, {}), /require Debug/);
});

test('download once, follow the GitHub asset redirect and rehash every offline cache hit', async t => {
  const { work, cache } = workspace(t);
  let requests = 0;
  const location = 'https://release-assets.githubusercontent.com/assets/file';
  const request = async (address, options) => {
    requests++;
    assert.equal(options.headers, undefined);
    if (address === url) return Response.redirect(location, 302);
    assert.equal(address.href, location);
    assert.equal(options.redirect, 'error');
    return new Response(data);
  };
  const first = await acquireArchive(work, url, digest, { request, cache });
  assert.equal(first.file, join(cache, digest + '.zip'));
  assert.deepEqual(readFileSync(first.file), data);
  assert.deepEqual(await acquireArchive(work, url, digest, { request, cache }), first);
  writeFileSync(first.file, 'corrupt');
  await assert.rejects(acquireArchive(work, url, digest, { request, cache }), /Corrupt plugin archive cache/);
  assert.equal(requests, 2);
});

test('failed and substituted downloads never populate the pinned cache', async t => {
  for (const [request, error] of [
    [() => Response.redirect('https://example.com/download', 302), /Unexpected plugin download redirect/],
    [() => new Response('missing', { status: 404 }), /HTTP 404/],
    [() => new Response(data, { headers: { 'content-length': 512 * 1024 ** 2 + 1 } }), /Oversized/],
    [() => new Response('wrong bytes'), /SHA-256 mismatch/],
    [() => { throw new Error('offline'); }, /offline/],
  ]) {
    const { work, cache } = workspace(t);
    await assert.rejects(acquireArchive(work, url, digest, { cache, request }), error);
    assert(!existsSync(join(cache, digest + '.zip')));
  }
});

test('release verification binds the receipt to the archive, set and license inventory', () => {
  const lock = structuredClone(pin);
  const record = {
    index: { sourceCommit: lock.commit, sdkCommit: lock.sdkCommit,
      plugins: Object.entries(lock.versions).map(([id, version]) => ({ id, version })), files: { dll: digest } },
    inventory: { schema: 1, packages: ['example'], noticesSha256: hash('license') },
    notices: 'license', archiveSha256: lock.archives.Release.sha256,
  };
  lock.archives.Release.metadataSha256 = metadataHash(record);
  verifyMetadata(record, 'Release', lock);
  for (const change of [
    r => { delete r.archiveSha256; },
    r => { r.archiveSha256 = digest; },
    r => { r.index.sourceCommit = '0'.repeat(40); },
    r => { r.index.files.dll = '0'.repeat(64); },
    r => { r.inventory.packages = ['replacement']; },
    r => { r.notices = 'replacement'; },
  ]) {
    const copy = structuredClone(record);
    change(copy);
    assert.throws(() => verifyMetadata(copy, 'Release', lock));
  }
  assert.throws(() => verifyMetadata(record, 'Debug', lock));
  delete record.archiveSha256;
  verifyMetadata(record, 'Debug', lock);
});
