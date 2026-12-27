import { createHash, createPublicKey, verify } from 'node:crypto';
import { readFileSync, statSync } from 'node:fs';

// Keep aligned with the independent client limits in updater/transport.rs.
export const maxInstallerBytes = 512 * 1024 * 1024;
export const maxManifestBytes = 256 * 1024;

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
  const x = decodeBase64(key, 32, 'SIMPLEFILE_UPDATER_PUBLIC_KEY').toString('base64url');
  const publicKey = createPublicKey({ key: { kty: 'OKP', crv: 'Ed25519', x }, format: 'jwk' });
  if (!verify(null, bytes, publicKey, sig)) throw new Error('The setup signature did not verify.');
  return true;
}
