import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { checkUpdaterFiles } from '../check-winui-updater.mjs';
import { parseVersion } from '../lib/release-version.mjs';
import { generationBytes, setupReaders } from '../lib/updater-artifacts.mjs';

const writer = resolve(import.meta.dirname, '../write-latest-winui.mjs');
const version = '3.0.0';
const setup = 'SumaFile_3.0.0_x64-winui-setup.exe';
const bytes = Buffer.from('disposable updater test fixture');
const sha256 = createHash('sha256').update(bytes).digest('hex');
const { privateKey, publicKey } = generateKeyPairSync('ed25519');
const key = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url').toString('base64');
const signature = sign(null, bytes, privateKey).toString('base64');
const signedFor = label => ({
  signature, sha256, size: bytes.length, 'require-installable': true,
  'generation-signature': sign(null, generationBytes(parseVersion(label), { sha256, size: bytes.length }), privateKey).toString('base64'),
});
const signed = signedFor(version);

function write(t, overrides, publicKey = key, content = bytes, fixture = setup) {
  const out = mkdtempSync(join(tmpdir(), 'sumafile-manifest-'));
  t.after(() => rmSync(out, { recursive: true, force: true }));
  if (content) writeFileSync(join(out, fixture), content);
  const options = { out, version, setup, ...overrides };
  const args = Object.entries(options).map(([name, value]) => '--' + name + '=' + value);
  const env = { ...process.env, SIMPLEFILE_UPDATER_PUBLIC_KEY: publicKey };
  delete env.SIMPLEFILE_SIGNING_PRIVATE_KEY;
  delete env.SIMPLEFILE_SIGNING_PRIVATE_KEY_PASSWORD;
  const result = spawnSync(process.execPath, [writer, ...args], { env, encoding: 'utf8' });
  assert.ifError(result.error);
  const file = join(out, 'latest-winui.json');
  return { ...result, out, manifest: existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : null };
}

test('the public beta feed identifies itself and keeps the numeric package version', t => {
  const result = write(t, { version: '0.8.0', setup: 'SumaFile_0.8.0_x64-winui-setup.exe' }, '', null);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.manifest.channel, 'beta');
  assert.match(result.manifest.notes, /0\.8\.0 Public Beta/u);
  assert.equal(result.manifest.version, '0.8.0');
});

test('signed release candidates refer to their own tag and leave the Public Beta feed alone', t => {
  for (const label of ['0.8.5', '0.8.6-rc.1', '1.0.0-rc.1']) {
    const name = `SumaFile_${label}_x64-winui-setup.exe`;
    const result = write(t, { ...signedFor(label), version: label, setup: name }, key, bytes, name);
    const beta = label === '0.8.5';
    const path = beta ? 'latest/download' : `download/v${label}`;
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.manifest.install_ready, true);
    assert.equal(result.manifest.channel, beta ? 'beta' : 'prerelease');
    assert.equal(result.manifest.notes.includes('Public Beta'), beta);
    assert.equal(result.manifest.platforms['windows-x86_64'].url,
      `https://github.com/conniecombs/SumaFile/releases/${path}/${name}`);
    writeFileSync(join(result.out, name + '.sig'), signature + '\n');
    const checked = checkUpdaterFiles(result.out, parseVersion(label), { key, requireSignature: true });
    assert.equal(checked.installReady, true);
    assert.equal(checked.publicKeySha256, createHash('sha256').update(Buffer.from(key, 'base64')).digest('hex'));
  }
});

test('only a setup verified against the updater public key is marked installable', t => {
  const result = write(t, signed);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.manifest.install_ready, true);
  assert.equal(result.manifest.channel, 'stable');
  assert.equal(result.manifest.generation.schema, 2);
  assert.deepEqual(result.manifest.generation.readers, setupReaders);
  assert.deepEqual(result.manifest.platforms['windows-x86_64'], {
    signature, sha256, size: bytes.length,
    url: 'https://github.com/conniecombs/SumaFile/releases/latest/download/' + setup,
  });
});

test('the release signer binds the generation to the exact Setup version and bytes', t => {
  const dir = mkdtempSync(join(tmpdir(), 'sumafile-sign-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const file = join(dir, setup);
  const out = file + '.sig';
  writeFileSync(file, bytes);
  const run = (label) => spawnSync(process.execPath, [
    resolve(import.meta.dirname, '../sign-update-payload.mjs'), '--file=' + file, '--out=' + out,
    '--setup-version=' + label, '--require-public-key=true',
  ], { encoding: 'utf8', env: {
    ...process.env, SIMPLEFILE_UPDATER_PUBLIC_KEY: key, SIMPLEFILE_SIGNING_PRIVATE_KEY_PASSWORD: '',
    SIMPLEFILE_SIGNING_PRIVATE_KEY: privateKey.export({ format: 'pem', type: 'pkcs8' }),
  } });
  assert.notEqual(run('3.0.1').status, 0);
  assert(!existsSync(out));
  const result = run(version);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(readFileSync(out, 'utf8').trim(), signature);
  assert.equal(JSON.parse(result.stdout).generationSignature, signed['generation-signature']);
  writeFileSync(file, Buffer.alloc(bytes.length));
  assert.notEqual(JSON.parse(run(version).stdout).generationSignature, signed['generation-signature']);
});

test('local and nightly manifests stay non-installable without a verified signature', t => {
  for (const result of [
    write(t, { size: 0, signature: '', sha256: '' }, '', null),
    write(t, { version: '0.8.6-nightly.20261218.g1234567', setup: 'SumaFile_0.8.6-nightly.20261218.g1234567_x64-winui-setup.exe' }, '', null),
    write(t, { size: bytes.length, sha256 }),
    write(t, { size: bytes.length, sha256, signature }, ''),
  ]) {
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.manifest.install_ready, false);
  }
});

test('bad release metadata cannot produce a manifest', t => {
  for (const [overrides, expected] of [
    [{ version: '3.0.0.1' }, /MAJOR.MINOR.PATCH/],
    [{ version: '3.0.1' }, /--setup/],
    [{ setup: '../' + setup }, /--setup/],
    [{ size: bytes.length + '.5' }, /--size/],
    [{ size: bytes.length + 'xyz' }, /--size/],
    [{ size: 512 * 1024 * 1024 + 1 }, /512 MiB/],
    [{ size: bytes.length + 1 }, /byte count/],
    [{ sha256: 'f'.repeat(64) }, /--sha256/],
    [{ signature: '' }, /--signature/],
    [{ signature: signature + '=' }, /base64/],
    [{ signature: Buffer.alloc(64).toString('base64') }, /did not verify/],
    [{ 'generation-signature': '' }, /--generation-signature/],
    [{ 'generation-signature': signature }, /generation signature did not verify/],
    [{ 'require-installable': 'yes' }, /true or false/],
  ]) {
    const result = write(t, { ...signed, ...overrides });
    assert.equal(result.status, 1);
    assert.match(result.stderr, expected);
    assert.equal(result.manifest, null);
  }
});

test('a missing key or a changed installer fails a signed release', t => {
  for (const result of [
    write(t, signed, ''),
    write(t, signed, 'not a key'),
    write(t, signed, key, Buffer.alloc(bytes.length)),
    write(t, signed, key, null),
  ]) {
    assert.equal(result.status, 1);
    assert.equal(result.manifest, null);
  }
});

test('an unsigned local package cannot pass the signed gate or reuse a signature', t => {
  const { out } = write(t, { sha256, size: bytes.length });
  const release = parseVersion(version);
  assert.equal(checkUpdaterFiles(out, release).installReady, false);
  assert.throws(() => checkUpdaterFiles(out, release, { key, requireSignature: true }), /signed setup/);
  writeFileSync(join(out, setup + '.sig'), signature);
  assert.throws(() => checkUpdaterFiles(out, release), /stale/);
});

test('package verification binds the detached signature to the exact setup and public key', t => {
  const { out, manifest } = write(t, signed);
  const check = () => checkUpdaterFiles(out, parseVersion(version), { key, requireSignature: true });
  const sidecar = join(out, setup + '.sig');
  assert.throws(check, /detached/);
  const unrelated = sign(null, Buffer.from('older installer'), privateKey).toString('base64');
  writeFileSync(sidecar, unrelated);
  assert.throws(check, /detached/);
  writeFileSync(sidecar, signature + '\r\n');
  assert.throws(() => checkUpdaterFiles(out, parseVersion(version)), /PUBLIC_KEY/);
  assert.equal(check().sha256, sha256);
  writeFileSync(join(out, setup), Buffer.alloc(bytes.length));
  assert.throws(check, /sha256/);
  writeFileSync(join(out, setup), bytes);
  // Matching metadata and sidecar still need independent verification.
  manifest.platforms['windows-x86_64'].signature = unrelated;
  writeFileSync(join(out, 'latest-winui.json'), JSON.stringify(manifest));
  writeFileSync(sidecar, unrelated);
  assert.throws(check, /did not verify/);
});

test('the package check rejects stale release fields before extraction', t => {
  const { out, manifest } = write(t, signed);
  const check = () => checkUpdaterFiles(out, parseVersion(version), { key });
  writeFileSync(join(out, setup + '.sig'), signature);
  const path = join(out, 'latest-winui.json');
  const platform = manifest.platforms['windows-x86_64'];
  const generation = manifest.generation;
  for (const [fields, windows, reason] of [
    [{ generation: undefined }, {}, /incompatible signed Setup generation/],
    [{ generation: { ...generation, schema: 1 } }, {}, /incompatible signed Setup generation/],
    [{ generation: { ...generation, schema: 3 } }, {}, /incompatible signed Setup generation/],
    [{ generation: { ...generation, readers: setupReaders.slice(1) } }, {}, /incompatible signed Setup generation/],
    [{ generation: { ...generation, readers: setupReaders.slice(0, 6) } }, {}, /incompatible signed Setup generation/],
    [{ generation: { ...generation, signature } }, {}, /generation signature did not verify/],
    [{ version: '3.0.1' }, {}, /version/],
    [{ channel: 'prerelease' }, {}, /channel/],
    [{ install_ready: false }, {}, /install_ready/],
    [{ install_ready: undefined }, {}, /install_ready/],
    [{}, { url: platform.url + '.old' }, /URL/],
    [{}, { size: String(bytes.length) }, /byte count/],
    [{}, { signature: null }, /signature field/],
  ]) {
    writeFileSync(path, JSON.stringify({ ...manifest, ...fields,
      platforms: { 'windows-x86_64': { ...platform, ...windows } } }));
    assert.throws(check, reason);
  }
  writeFileSync(path, Buffer.alloc(256 * 1024 + 1));
  assert.throws(check, /256 KiB/);
});
