// Standalone G7 and G13 drills. Never loads real release keys or a live feed.
// Pass an explicit path to an already installed tuf-js package. No install step.
import assert from 'node:assert/strict';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, resolve } from 'node:path';
import { Readable } from 'node:stream';
import { test } from 'node:test';

const client = process.env.SUMAFILE_TUF_CLIENT;
if (!client || !isAbsolute(client)) {
  throw new Error('Set SUMAFILE_TUF_CLIENT to the local tuf-js 4.1.0 package directory.');
}
const require = createRequire(join(client, 'package.json'));
const pkg = require('./package.json');
assert.equal(pkg.name, 'tuf-js');
assert.equal(pkg.version, '4.1.0');
const { Updater, BaseFetcher } = require(client);
const { canonicalize } = require('@tufjs/canonical-json');

const bytes = (value) => Buffer.from(canonicalize(value));
const sha256 = (data) => createHash('sha256').update(data).digest('hex');
const describe = (data) => ({ length: data.length, hashes: { sha256: sha256(data) } });
const valid = new Date(Date.now() + 3600_000).toISOString();
const expired = new Date(Date.now() - 3600_000).toISOString();
const artifact = 'win-x64/trial.json';
const payload = bytes({ install: 'fixture', generation: 2 });
const origin = 'https://fixture.invalid';

function roleKey() {
  const { publicKey, privateKey } = generateKeyPairSync('ed25519');
  const publicHex = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url').toString('hex');
  const key = { keytype: 'ed25519', scheme: 'ed25519', keyval: { public: publicHex } };
  return { key, privateKey, keyid: sha256(bytes(key)) };
}

function envelope(type, version, data, signers, expires = valid) {
  const signed = { _type: type, spec_version: '1.0.31', version, expires, ...data };
  const signatures = signers.map(({ keyid, privateKey }) => ({
    keyid, sig: sign(null, bytes(signed), privateKey).toString('hex'),
  }));
  return bytes({ signed, signatures });
}

function root(version, roles, signers, expires = valid) {
  return envelope('root', version, {
    consistent_snapshot: false,
    keys: Object.fromEntries(Object.values(roles).map(({ keyid, key }) => [keyid, key])),
    roles: Object.fromEntries(Object.entries(roles).map(([role, { keyid }]) =>
      [role, { keyids: [keyid], threshold: 1 }])),
  }, signers, expires);
}

// The transport only returns these in-memory buffers. Use the library's
// streaming length checks, metadata verification, cache and target verifier.
class Offline extends BaseFetcher {
  files = new Map();
  async fetch(url) {
    const request = new URL(url);
    assert.equal(request.origin, origin);
    const content = this.files.get(request.pathname);
    assert.ok(content, 'Unexpected request ' + request.pathname);
    return Readable.from([content]);
  }
}

function repository(t) {
  const parent = resolve(tmpdir());
  const dir = mkdtempSync(join(parent, 'sumafile-tuf-'));
  assert.equal(dirname(dir), parent);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const old = roleKey();
  const keys = { root: roleKey(), timestamp: roleKey(), snapshot: roleKey(), targets: roleKey() };
  const rootFile = join(dir, 'root.json');
  const destination = join(dir, 'staged.json');
  const fetcher = new Offline();
  const files = fetcher.files;
  writeFileSync(rootFile, root(1, { ...keys, root: old }, [old]));
  files.set('/meta/2.root.json', root(2, keys, [old, keys.root]));
  function publish({
    version = 2, expiry = {}, targetsSigner = keys.targets, delegate = false,
    withdrawn = false, content = payload,
  } = {}) {
    files.set('/files/' + artifact, content);
    const meta = {};
    const listing = { targets: withdrawn ? {} : { [artifact]: describe(content) } };
    if (delegate) {
      const platform = roleKey();
      const delegatedTargets = listing.targets;
      listing.targets = {};
      listing.delegations = {
        keys: { [platform.keyid]: platform.key },
        roles: [{ name: 'windows', keyids: [platform.keyid], threshold: 1,
          terminating: true, paths: ['win-x64/*'] }],
      };
      // A platform signer can list another path, but the parent must grant it.
      const delegated = envelope('targets', version, { targets: {
        ...delegatedTargets, 'other/trial.json': describe(content),
      } }, [platform], expiry.windows);
      meta['windows.json'] = { version, ...describe(delegated) };
      files.set('/meta/windows.json', delegated);
    }
    const targets = envelope('targets', version, listing, [targetsSigner], expiry.targets);
    meta['targets.json'] = { version, ...describe(targets) };
    const snapshot = envelope('snapshot', version, { meta }, [keys.snapshot], expiry.snapshot);
    const timestamp = envelope('timestamp', version,
      { meta: { 'snapshot.json': { version, ...describe(snapshot) } } }, [keys.timestamp], expiry.timestamp);
    files.set('/meta/targets.json', targets);
    files.set('/meta/snapshot.json', snapshot);
    files.set('/meta/timestamp.json', timestamp);
  }
  publish();
  function open() {
    const current = JSON.parse(readFileSync(rootFile)).signed.version;
    return new Updater({
      metadataDir: dir, targetDir: dir, fetcher,
      metadataBaseUrl: origin + '/meta/', targetBaseUrl: origin + '/files/',
      config: {
        maxRootRotations: files.has('/meta/' + (current + 1) + '.root.json') ? 1 : 0, maxDelegations: 2,
        rootMaxLength: 8192, timestampMaxLength: 2048,
        snapshotMaxLength: 4096, targetsMaxLength: 4096,
      },
    });
  }
  return { dir, destination, rootFile, keys, old, files, publish, open };
}

test('rotate root with both roles, verify the exact target and reopen from disk', async (t) => {
  const repo = repository(t);
  const updater = repo.open();
  await updater.refresh();
  assert.equal(JSON.parse(readFileSync(repo.rootFile)).signed.version, 2);
  assert.equal(await updater.getTargetInfo('win-arm64/trial.json'), undefined);
  const target = await updater.getTargetInfo(artifact);
  await updater.downloadTarget(target, repo.destination);
  assert.deepEqual(readFileSync(repo.destination), payload);
  const reopened = repo.open();
  await reopened.refresh();
  assert.equal((await reopened.getTargetInfo(artifact)).hashes.sha256, sha256(payload));
});

for (const signer of ['old', 'new']) {
  test('reject a replacement root signed only by the ' + signer + ' key', async (t) => {
    const repo = repository(t);
    repo.files.set('/meta/2.root.json', root(2, repo.keys, [signer === 'old' ? repo.old : repo.keys.root]));
    await assert.rejects(repo.open().refresh(), /root was signed by 0\/1 keys/);
    assert.equal(JSON.parse(readFileSync(repo.rootFile)).signed.version, 1);
  });
}

test('reject a timestamp signer acting as targets', async (t) => {
  const repo = repository(t);
  repo.publish({ targetsSigner: repo.keys.timestamp });
  await assert.rejects(repo.open().refresh(), /targets was signed by 0\/1 keys/);
});

test('accept a delegated target only within the signed platform scope', async (t) => {
  const repo = repository(t);
  repo.publish({ delegate: true });
  const updater = repo.open();
  const target = await updater.getTargetInfo(artifact);
  assert.equal(target.hashes.sha256, sha256(payload));
  assert.equal(await updater.getTargetInfo('other/trial.json'), undefined);
});

test('require a valid successor to an expired root before accepting any target', async (t) => {
  const repo = repository(t);
  repo.files.set('/meta/2.root.json', root(2, repo.keys, [repo.old, repo.keys.root], expired));
  await assert.rejects(repo.open().getTargetInfo(artifact), /root\.json is expired/);
  assert.equal(existsSync(join(repo.dir, 'timestamp.json')), false);
  const successor = roleKey();
  repo.files.set('/meta/3.root.json', root(3, { ...repo.keys, root: successor }, [repo.keys.root, successor]));
  assert.equal((await repo.open().getTargetInfo(artifact)).hashes.sha256, sha256(payload));
  assert.equal(JSON.parse(readFileSync(repo.rootFile)).signed.version, 3);
});

for (const role of ['timestamp', 'snapshot', 'targets', 'windows']) {
  test('reject expired ' + role + ' on restart and recover with fresh metadata', async (t) => {
    const repo = repository(t);
    const delegate = role === 'windows';
    repo.publish({ delegate });
    const updater = repo.open();
    await updater.downloadTarget(await updater.getTargetInfo(artifact), repo.destination);
    const next = bytes({ install: 'fixture', generation: 3 });
    repo.publish({ version: 3, expiry: { [role]: expired }, delegate, content: next });
    await assert.rejects(repo.open().getTargetInfo(artifact), new RegExp(role + '\\.json is expired'));
    assert.deepEqual(readFileSync(repo.destination), payload);
    repo.publish({ version: 4, delegate, content: next });
    const fresh = repo.open();
    const target = await fresh.getTargetInfo(artifact);
    assert.equal(target.hashes.sha256, sha256(next));
    assert.equal(await fresh.findCachedTarget(target, repo.destination), undefined);
  });
}

test('a rotated root retires the old targets signer even after a failed refresh', async (t) => {
  const repo = repository(t);
  await repo.open().refresh();
  const next = { ...repo.keys, root: roleKey(), targets: roleKey() };
  repo.files.set('/meta/3.root.json', root(3, next, [repo.keys.root, next.root]));
  repo.publish({ version: 3 });
  await assert.rejects(repo.open().refresh(), /targets was signed by 0\/1 keys/);
  assert.equal(JSON.parse(readFileSync(repo.rootFile)).signed.version, 3);
  await assert.rejects(repo.open().refresh(), /targets was signed by 0\/1 keys/);
  repo.publish({ version: 4, targetsSigner: next.targets });
  await repo.open().refresh();
  assert.equal(JSON.parse(readFileSync(join(repo.dir, 'targets.json'))).signed.version, 4);
});

test('a signed withdrawal supersedes a cached download until a newer offer', async (t) => {
  const repo = repository(t);
  const updater = repo.open();
  const offered = await updater.getTargetInfo(artifact);
  await updater.downloadTarget(offered, repo.destination);
  // A hold here removes the target from the signed listing. The bytes are
  // still available. A fresh lookup must precede use of a downloaded file.
  repo.publish({ version: 3, withdrawn: true });
  const held = repo.open();
  assert.equal(await held.getTargetInfo(artifact), undefined);
  assert.equal(await held.findCachedTarget(offered, repo.destination), repo.destination);
  repo.publish({ version: 2 });
  await assert.rejects(repo.open().refresh(), /timestamp version 2 is less than current version 3/);
  repo.publish({ version: 4 });
  const resumed = repo.open();
  assert.equal(await resumed.findCachedTarget(await resumed.getTargetInfo(artifact), repo.destination), repo.destination);
});

test('an interrupted promotion keeps the prior target and resumes from the new timestamp floor', async (t) => {
  const repo = repository(t);
  const updater = repo.open();
  await updater.downloadTarget(await updater.getTargetInfo(artifact), repo.destination);
  const prior = readFileSync(join(repo.dir, 'targets.json'));
  const next = bytes({ install: 'fixture', generation: 3 });
  repo.publish({ version: 3, content: next });
  const promoted = new Map(repo.files);
  repo.files.delete('/meta/targets.json');
  await assert.rejects(repo.open().refresh(), /Unexpected request \/meta\/targets\.json/);
  assert.deepEqual(readFileSync(join(repo.dir, 'targets.json')), prior);
  assert.deepEqual(readFileSync(repo.destination), payload);
  repo.publish({ version: 2 });
  await assert.rejects(repo.open().refresh(), /timestamp version 2 is less than current version 3/);
  for (const [path, data] of promoted) repo.files.set(path, data);
  const resumed = repo.open();
  const candidate = join(repo.dir, 'candidate.json');
  await resumed.downloadTarget(await resumed.getTargetInfo(artifact), candidate);
  assert.deepEqual(readFileSync(candidate), next);
  assert.deepEqual(readFileSync(repo.destination), payload);
});

test('reject a timestamp rollback after restart', async (t) => {
  const repo = repository(t);
  await repo.open().refresh();
  repo.publish({ version: 1 });
  await assert.rejects(repo.open().refresh(), /timestamp version 1 is less than current version 2/);
  assert.equal(JSON.parse(readFileSync(join(repo.dir, 'timestamp.json'))).signed.version, 2);
});

test('bound timestamp input before parsing', async (t) => {
  const repo = repository(t);
  repo.files.set('/meta/timestamp.json', Buffer.alloc(2049));
  await assert.rejects(repo.open().refresh(), /Max length reached/);
});

for (const [fault, data, reason] of [
  ['changed', Buffer.alloc(payload.length), /hash/i],
  ['truncated', payload.subarray(1), /length/i],
  ['oversize', Buffer.alloc(payload.length + 1), /Max length reached/],
]) {
  test('leave no staged target for ' + fault + ' content', async (t) => {
    const repo = repository(t);
    const updater = repo.open();
    const target = await updater.getTargetInfo(artifact);
    repo.files.set('/files/' + artifact, data);
    await assert.rejects(updater.downloadTarget(target, repo.destination), reason);
    assert.equal(existsSync(repo.destination), false);
  });
}
