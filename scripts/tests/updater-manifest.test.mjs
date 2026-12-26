import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';

const writer = resolve(import.meta.dirname, '../write-latest-winui.mjs');
const version = '3.0.0';
const setup = 'SumaFile_3.0.0_x64-winui-setup.exe';
const bytes = Buffer.from('disposable updater test fixture');
const sha256 = createHash('sha256').update(bytes).digest('hex');
const { privateKey, publicKey } = generateKeyPairSync('ed25519');
const key = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url').toString('base64');
const signature = sign(null, bytes, privateKey).toString('base64');
const signed = { signature, sha256, size: bytes.length, 'require-installable': true };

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
  return { ...result, manifest: existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : null };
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
    const result = write(t, { ...signed, version: label, setup: name }, key, bytes, name);
    const beta = label === '0.8.5';
    const path = beta ? 'latest/download' : `download/v${label}`;
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.manifest.install_ready, true);
    assert.equal(result.manifest.channel, beta ? 'beta' : 'prerelease');
    assert.equal(result.manifest.notes.includes('Public Beta'), beta);
    assert.equal(result.manifest.platforms['windows-x86_64'].url,
      `https://github.com/conniecombs/SumaFile/releases/${path}/${name}`);
  }
});

test('only a setup verified against the updater public key is marked installable', t => {
  const result = write(t, signed);
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.manifest.install_ready, true);
  assert.equal(result.manifest.channel, 'stable');
  assert.deepEqual(result.manifest.platforms['windows-x86_64'], {
    signature, sha256, size: bytes.length,
    url: 'https://github.com/conniecombs/SumaFile/releases/latest/download/' + setup,
  });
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
