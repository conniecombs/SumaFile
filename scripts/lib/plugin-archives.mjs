// Build-time inputs only. The application never fetches or extracts these archives.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import {
  copyFileSync, createReadStream, existsSync, lstatSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, renameSync, rmSync,
} from 'node:fs';
import { open } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, parse, resolve } from 'node:path';
import { buildEnvironment, checkPin, pin, readJson, root } from './plugin-inputs.mjs';
import { archiveEntries, importSet, verifyPayload, verifySet } from './plugin-set.mjs';

const maximum = 512 * 1024 * 1024;
const sha256 = text => createHash('sha256').update(text).digest('hex');
const repository = 'https://github.com/conniecombs/sumafile-plugins';

export function archiveUrl(version, configuration) {
  assert.match(version, /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/);
  assert(['Debug', 'Release'].includes(configuration));
  return repository + '/releases/download/plugin-set-v' + version
    + '/sumafile-plugins-' + version + '-win-x64-' + configuration + '.zip';
}

export function archivePin(configuration, lock = pin) {
  assert.equal(lock.repository, repository + '.git');
  const entry = lock.archives[configuration];
  assert.equal(entry.url, archiveUrl(lock.archives.version, configuration), 'Unexpected plugin asset URL');
  assert.match(entry.sha256, /^[a-f0-9]{64}$/);
  assert.match(entry.metadataSha256, /^[a-f0-9]{64}$/);
  return entry;
}

async function hashFile(file) {
  const stat = lstatSync(file);
  assert(stat.isFile() && stat.size > 0 && stat.size <= maximum, 'Invalid plugin archive file');
  const hash = createHash('sha256');
  for await (const bytes of createReadStream(file)) hash.update(bytes);
  return hash.digest('hex');
}

// Offline qualification has no fetch or cache-population path. Check ancestors
// from the root first so no descendant of a junction is probed.
export function localDirectory(path) {
  assert(path?.trim(), 'Expected a local plugin directory');
  const full = resolve(path);
  if (process.platform === 'win32') {
    assert(/^[a-z]:\\/i.test(full) && !/[:*?"<>|]|[. ](?:\\|$)/.test(full.slice(2)),
      'Expected a local drive path');
    execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command',
      '$ErrorActionPreference = "Stop"; if ([IO.DriveInfo]::new($env:SF_PLUGIN_DRIVE).DriveType -notin "Fixed","Removable","Ram") { exit 1 }'], {
      env: { ...buildEnvironment(), SF_PLUGIN_DRIVE: parse(full).root },
    });
  }
  const parents = [];
  for (let dir = full; dir !== dirname(dir); dir = dirname(dir)) parents.push(dir);
  for (const dir of parents.reverse()) {
    const stat = lstatSync(dir, { throwIfNoEntry: false });
    if (!stat) break;
    assert(stat.isDirectory(), 'Unsafe plugin directory: ' + dir);
  }
  return full;
}

export class MissingPluginInput extends Error {}

export async function offlineArchive(configuration, directory = join(root, 'target', 'plugin-archives'), lock = pin) {
  const { url, sha256 } = archivePin(configuration, lock);
  const folder = localDirectory(directory);
  const names = [sha256 + '.zip', url.split('/').at(-1)];
  // If both names exist, never silently accept one while ignoring corrupt bytes.
  let file;
  for (const name of names) {
    const source = join(folder, name);
    if (!lstatSync(source, { throwIfNoEntry: false })) continue;
    assert.equal(await hashFile(source), sha256, 'Offline plugin SHA-256 mismatch: ' + source);
    file ??= source;
  }
  if (!file) {
    throw new MissingPluginInput('Missing pinned ' + configuration + ' archive in ' + folder + ': ' + names.join(' or '));
  }
  return { file, sha256 };
}

// Only the temporary reference can be written. Neither a local receipt nor
// the contents of a previously staged directory can stand in for a ZIP.
export async function verifyOfflineArchive(configuration, { archiveDir, stageRoot, payload }) {
  const archive = await offlineArchive(configuration, archiveDir);
  const work = mkdtempSync(join(localDirectory(tmpdir()), 'verify-plugins-'));
  try {
    const build = expandArchive(work, configuration, archive);
    verifyMetadata(build, configuration);
    const reference = join(work, 'expected');
    const index = importSet(build.source, reference, configuration, build.digest, build);
    // Missing evidence must not mask a mismatch in another available input.
    const missing = [];
    function available(path) {
      const dir = localDirectory(path);
      if (existsSync(dir)) return dir;
      missing.push(dir);
    }
    const stage = stageRoot === undefined ? undefined : available(join(stageRoot, configuration));
    if (stage) await compareStage(reference, stage);
    const published = payload === undefined ? undefined : available(payload);
    if (published) verifyPayload(published, configuration, index);
    if (missing.length) throw new MissingPluginInput('Missing plugin directories: ' + missing.join(', '));
    return {
      archiveSha256: archive.sha256, metadataSha256: metadataHash(build),
      ...(stage && { receiptSha256: await hashFile(join(reference, 'receipt.json')) }),
      sourceCommit: index.sourceCommit, sdkCommit: index.sdkCommit, plugins: index.plugins.length,
      stageVerified: stageRoot !== undefined, payloadVerified: payload !== undefined,
    };
  } finally {
    rmSync(work, { recursive: true, force: true, maxRetries: 3 });
  }
}

// Compare against a fresh import from the reviewed ZIP, including the receipt,
// generated approvals and nonshipping Debug tools omitted by verifyPayload.
export async function compareStage(expected, actual) {
  assert(lstatSync(actual).isDirectory(), 'Unsafe plugin stage: ' + actual);
  const names = readdirSync(expected).sort();
  assert.deepEqual(readdirSync(actual).sort(), names, 'Unexpected or missing stage entries at ' + actual);
  for (const name of names) {
    const source = join(expected, name);
    const path = join(actual, name);
    if (lstatSync(source).isDirectory()) {
      await compareStage(source, path);
    } else {
      const stat = lstatSync(path);
      assert(stat.isFile() && stat.nlink === 1 && stat.size === lstatSync(source).size,
        'Unexpected staged file: ' + path);
      assert.equal(await hashFile(path), await hashFile(source), 'Staged bytes differ: ' + path);
    }
  }
}

async function download(url, path, request) {
  const signal = AbortSignal.timeout(180_000);
  // GitHub serves release assets through a signed, temporary redirect. Never send credentials.
  let response = await request(url, { signal, redirect: 'manual' });
  if ([301, 302, 303, 307, 308].includes(response.status)) {
    const location = new URL(response.headers.get('location'));
    assert(location.origin === 'https://release-assets.githubusercontent.com'
      || location.origin === 'https://objects.githubusercontent.com', 'Unexpected plugin download redirect');
    await response.body?.cancel();
    response = await request(location, { signal, redirect: 'error' });
  }
  assert.equal(response.status, 200, 'Failed to download ' + url + ' (HTTP ' + response.status + ')');
  assert(Number(response.headers.get('content-length')) <= maximum, 'Oversized plugin archive');
  const file = await open(path, 'wx');
  try {
    let size = 0;
    for await (const bytes of response.body) {
      size += bytes.length;
      assert(size <= maximum, 'Oversized plugin archive');
      await file.writeFile(bytes);
    }
  } finally {
    await file.close();
  }
}

// The review command deliberately measures new bytes. Builds only use already pinned inputs.
export async function acquireArchive(work, url, expected, {
  cache = join(root, 'target', 'plugin-archives'), directory, request = fetch,
} = {}) {
  if (expected !== undefined) assert.match(expected, /^[a-f0-9]{64}$/);
  mkdirSync(cache, { recursive: true });
  assert(lstatSync(cache).isDirectory(), 'Unsafe plugin cache');
  const cached = digest => join(cache, digest + '.zip');
  if (expected && existsSync(cached(expected))) {
    assert.equal(await hashFile(cached(expected)), expected, 'Corrupt plugin archive cache: ' + cached(expected));
    return { file: cached(expected), sha256: expected };
  }
  const fresh = join(work, 'download.zip');
  if (directory) {
    assert(!expected, 'Only a review may import local archives');
    copyFileSync(join(directory, url.split('/').at(-1)), fresh);
  } else {
    await download(url, fresh, request);
  }
  const actual = await hashFile(fresh);
  if (expected) assert.equal(actual, expected, 'Plugin download SHA-256 mismatch');
  const file = cached(actual);
  if (!existsSync(file)) renameSync(fresh, file);
  else assert.equal(await hashFile(file), actual, 'Corrupt plugin archive cache: ' + file);
  return { file, sha256: actual };
}

// Bind the receipt to the reviewed manifest and dependency inventory even after
// extraction has been cleaned up. The inventory itself pins the full notices text.
export function metadataHash({ index, inventory }) {
  return sha256(JSON.stringify({ index, inventory }));
}

export function verifyMetadata(record, configuration, lock = pin) {
  checkPin(record.index, lock);
  assert(record.inventory.schema === 1 && record.inventory.packages.length
    && sha256(record.notices) === record.inventory.noticesSha256, 'Missing or corrupt plugin inventory');
  if (record.archiveSha256 !== undefined || configuration === 'Release') {
    const entry = archivePin(configuration, lock);
    assert.equal(record.archiveSha256, entry.sha256, 'Unpinned plugin archive');
    assert.equal(metadataHash(record), entry.metadataSha256, 'Unpinned plugin metadata');
  }
}

export function readBuild(output, dir, configuration, archiveSha256) {
  const source = join(output, 'set');
  const digest = readFileSync(join(output, 'set.sha256'), 'utf8').trim();
  const index = verifySet(source, configuration, digest);
  const inventory = readJson(join(output, 'THIRD-PARTY.json'));
  const notices = readFileSync(join(output, 'THIRD-PARTY-NOTICES.txt'), 'utf8');
  return { source, digest, index, inventory, notices, dir, archiveSha256 };
}

export function expandArchive(work, configuration, archive) {
  const output = join(work, 'extracted');
  execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
    '-File', join(root, 'scripts', 'expand-plugin-archive.ps1'), '-Archive', archive.file,
    '-Destination', output, '-Sha256', archive.sha256], {
    stdio: 'inherit',
    env: { ...buildEnvironment(), SF_ARCHIVE_PATHS: JSON.stringify(archiveEntries(configuration)) },
  });
  return readBuild(output, output, configuration, archive.sha256);
}
