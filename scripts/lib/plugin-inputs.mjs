// Read-only consumers (audits, transfer tests and source backups) don't need .NET.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

export const root = resolve(import.meta.dirname, '../..');
export const readJson = file => JSON.parse(readFileSync(file, 'utf8'));
export const pin = readJson(join(root, 'plugins.lock.json'));

export function buildEnvironment(env = process.env) {
  const clean = { ...env };
  for (const key of Object.keys(clean)) {
    if (/^(SIMPLEFILE_SIGNING_.*|GH_TOKEN|GITHUB_(TOKEN|ENV|PATH|OUTPUT|STATE|STEP_SUMMARY)|ACTIONS_.*|NODE_AUTH_TOKEN|NPM_TOKEN|GIT_DIR|GIT_WORK_TREE|GIT_INDEX_FILE)$/i.test(key)) {
      delete clean[key];
    }
  }
  return clean;
}

function git(cwd, ...args) {
  return execFileSync('git', args, { cwd, encoding: 'utf8', env: buildEnvironment() }).trim();
}

function verifyCheckout(dir, commit) {
  assert(lstatSync(dir).isDirectory() && lstatSync(join(dir, '.git')).isDirectory(), 'Expected a private checkout');
  assert.equal(git(dir, 'rev-parse', 'HEAD'), commit, 'Unpinned checkout at ' + dir);
  assert.equal(git(dir, 'status', '--porcelain', '--untracked-files=all'), '', 'Modified checkout at ' + dir);
}

// A local mirror is only an object store. Never load its scripts, SDK, build output or working files.
function checkout(dir, repository, commit) {
  assert.match(commit, /^[a-f0-9]{40}$/);
  if (!existsSync(dir)) {
    const parent = dirname(dir);
    mkdirSync(parent, { recursive: true });
    const fresh = mkdtempSync(join(parent, 'fetch-'));
    try {
      git(fresh, 'init', '--quiet');
      git(fresh, 'fetch', '--no-tags', '--depth=1', '--', repository, commit);
      git(fresh, 'checkout', '--quiet', '--detach', commit);
      verifyCheckout(fresh, commit);
      renameSync(fresh, dir);
    } finally {
      rmSync(fresh, { force: true, recursive: true, maxRetries: 3 });
    }
  }
  verifyCheckout(dir, commit);
}

export function checkoutPlugins(source, sdkSource) {
  assert.equal(pin.repository, 'https://github.com/conniecombs/sumafile-plugins.git');
  assert.match(pin.commit, /^[a-f0-9]{40}$/);
  assert.match(pin.sdkCommit, /^[a-f0-9]{40}$/);
  const dir = join(root, 'target', 'plugin-source', pin.commit.slice(0, 12));
  checkout(dir, source ? resolve(source) : pin.repository, pin.commit);
  const sdk = readJson(join(dir, 'sdk.lock.json'));
  assert.equal(sdk.repository, 'https://github.com/conniecombs/SumaFile.git');
  assert.equal(sdk.commit, pin.sdkCommit, 'Unexpected SDK in plugin repository');
  let host = sdk.repository;
  if (sdkSource) host = resolve(sdkSource);
  else if (existsSync(join(root, '.git')) && git(root, 'rev-parse', '--disambiguate=' + sdk.commit) === sdk.commit) {
    host = root;
  }
  checkout(join(dir, '.sdk', 'SumaFile'), host, sdk.commit);
  return dir;
}

export function checkPin(index, expected = pin) {
  assert.equal(index.sourceCommit, expected.commit, 'Unpinned plugin revision');
  assert.equal(index.sdkCommit, expected.sdkCommit, 'Unpinned host SDK');
  assert.deepEqual(Object.fromEntries(index.plugins.map(p => [p.id, p.version])),
    expected.versions, 'Unexpected plugin versions');
}

// Release builds get a new tree, including a new SDK. Ignored Debug files are never inputs.
export function releaseCheckout(cache, work) {
  const dir = join(work, 'source');
  checkout(dir, cache, pin.commit);
  checkout(join(dir, '.sdk', 'SumaFile'), join(cache, '.sdk', 'SumaFile'), pin.sdkCommit);
  return dir;
}
