import { createHash, createPublicKey, verify } from 'node:crypto';
import { readFileSync, statSync } from 'node:fs';

// Keep aligned with the independent client limits in updater/transport.rs.
export const maxInstallerBytes = 512 * 1024 * 1024;
export const maxManifestBytes = 256 * 1024;
// The service only hands off to an installer with the post-exit checkpoint.
export const setupSchema = 2;

// Ordered [format, oldest readable version, newest readable version].
// Zero denotes the original unversioned format. The installed service
// independently checks this table, including the order, before downloading.
export const setupReaders = [
  ['workspace-layout', 1, 2], ['workspace-profiles', 1, 1], ['workspace-layouts', 1, 1],
  ['shortcutOverrides', 0, 1], ['commandSurface.layout', 1, 2], ['lastPath', 0, 0],
  ['saved-transfer', 1, 3], ['transfer-catalog', 1, 8],
  ['copy-proposal', 4, 5], ['reviewed-transfer', 7, 12],
];

// Fixed-order JSON arrays avoid depending on object property order. The
// generation signature is separate from the legacy signature on Setup.
export function generationBytes(release, { size, sha256 }) {
  const { channel, url } = updaterTarget(release);
  return Buffer.from(JSON.stringify(['SumaFile.Setup', setupSchema, 'windows-x86_64', release.display,
    channel, url, size, sha256, setupReaders]));
}

export function updaterTarget({ display, prerelease, tag }) {
  const setup = `SumaFile_${display}_x64-winui-setup.exe`;
  const channel = prerelease ? 'prerelease' : display.startsWith('0.') ? 'beta' : 'stable';
  const base = prerelease
    ? `https://github.com/conniecombs/SumaFile/releases/download/${tag}/`
    : 'https://github.com/conniecombs/SumaFile/releases/latest/download/';
  return { setup, channel, url: base + setup };
}

function decodeBase64(value, length, label) {
  const decoded = Buffer.from(value, 'base64');
  if (decoded.length !== length || decoded.toString('base64') !== value) {
    throw new Error(`${label} must be ${length} bytes encoded as base64.`);
  }
  return decoded;
}

// Both the writer and the final package check read the actual Setup bytes.
// Only a signature checked with an independently supplied key can authorize an update.
export function verifySetup(path, { size, sha256, signature }, key) {
  if (!Number.isSafeInteger(size) || size <= 0 || size > maxInstallerBytes ||
      statSync(path, { throwIfNoEntry: false })?.size !== size) {
    throw new Error('The setup is missing or its byte count differs from --size.');
  }
  const bytes = readFileSync(path);
  if (bytes.length !== size || createHash('sha256').update(bytes).digest('hex') !== sha256) {
    throw new Error('The setup does not match --sha256.');
  }
  if (signature === '') return false;
  const sig = decodeBase64(signature, 64, '--signature');
  if (!key) return false;
  if (!verify(null, bytes, publicKey(key), sig)) throw new Error('The setup signature did not verify.');
  return true;
}

function publicKey(key) {
  const x = decodeBase64(key, 32, 'SIMPLEFILE_UPDATER_PUBLIC_KEY').toString('base64url');
  return createPublicKey({ key: { kty: 'OKP', crv: 'Ed25519', x }, format: 'jwk' });
}

export function verifyGeneration(release, platform, generation, key) {
  if (generation?.schema !== setupSchema || Object.keys(generation).length !== 3 ||
      JSON.stringify(generation.readers) !== JSON.stringify(setupReaders) ||
      typeof generation.signature !== 'string') {
    throw new Error('Missing or incompatible signed Setup generation.');
  }
  const bytes = generationBytes(release, platform);
  const signature = decodeBase64(generation.signature, 64, '--generation-signature');
  if (!verify(null, bytes, publicKey(key), signature)) throw new Error('Setup generation signature did not verify.');
  return createHash('sha256').update(bytes).digest('hex');
}
