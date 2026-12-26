import { createHash, createPublicKey, verify } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseVersion, releaseLabel } from './lib/release-version.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..');

// Match the Windows client's independent limits in updater/transport.rs.
const maxInstallerBytes = 512 * 1024 * 1024;
const maxManifestBytes = 256 * 1024;

function fail(message) {
  console.error(`latest-winui.json failed: ${message}`);
  process.exit(1);
}

const args = process.argv.slice(2);
const named = Object.fromEntries(
  args
    .filter((arg) => arg.startsWith('--') && arg.includes('='))
    .map((arg) => {
      const trimmed = arg.slice(2);
      const split = trimmed.indexOf('=');
      return [trimmed.slice(0, split), trimmed.slice(split + 1)];
    }),
);

let release;
try {
  release = parseVersion(named.version?.trim() ?? '');
} catch (error) {
  fail(error.message);
}
const { display: version, prerelease, tag } = release;
const setupName = named.setup?.trim();
const outDir = named.out ? path.resolve(named.out) : path.join(repoRoot, 'dist', 'winui');
const signature = (named.signature ?? '').trim();
const sha256 = (named.sha256 ?? '').trim().toLowerCase();
const size = Number(named.size ?? '0');
const defaultChannel = prerelease ? 'prerelease' : version.startsWith('0.') ? 'beta' : 'stable';
const channel = (named.channel ?? defaultChannel).trim();
const requireInstallable = named['require-installable'] === 'true';
const notes = named.notes ?? (defaultChannel === 'stable'
  ? `${releaseLabel(release)} for Windows.`
  : `${releaseLabel(release)}. Back up important files before testing.`);

if (setupName !== `SumaFile_${version}_x64-winui-setup.exe`) {
  fail('--setup must name the SumaFile x64 WinUI setup for the given version.');
}
if (sha256 && !/^[a-f0-9]{64}$/iu.test(sha256)) {
  fail('--sha256 must be a 64-character hex string.');
}
if (!/^\d+$/u.test(named.size ?? '0') || !Number.isSafeInteger(size)) {
  fail('--size must be a non-negative integer byte count.');
}
if (size > maxInstallerBytes) {
  fail('--size exceeds the automatic updater limit of 512 MiB.');
}
if (!['true', 'false'].includes(named['require-installable'] ?? 'false')) {
  fail('--require-installable must be true or false.');
}
if (requireInstallable && !signature) {
  fail('Installable updater metadata requires --signature, --sha256, and --size.');
}

// An unsigned local build can omit the installer entirely. When an installer
// is present, never publish metadata from a previous build of the same version.
let installReady = false;
if (signature || sha256 || size) {
  if (!sha256 || size <= 0) fail('An installer requires both --sha256 and --size.');
  const setup = path.join(outDir, setupName);
  if (!fs.existsSync(setup) || fs.statSync(setup).size !== size) {
    fail('The setup is missing or its byte count differs from --size.');
  }
  const bytes = fs.readFileSync(setup);
  if (createHash('sha256').update(bytes).digest('hex') !== sha256) {
    fail('The setup does not match --sha256.');
  }
  if (signature) {
    const sig = decodeBase64(signature, 64, '--signature');
    const key = process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY?.trim();
    if (key) {
      const x = decodeBase64(key, 32, 'SIMPLEFILE_UPDATER_PUBLIC_KEY').toString('base64url');
      const publicKey = createPublicKey({ key: { kty: 'OKP', crv: 'Ed25519', x }, format: 'jwk' });
      if (!verify(null, bytes, publicKey, sig)) fail('The setup signature did not verify.');
      installReady = true;
    } else if (requireInstallable) {
      fail('SIMPLEFILE_UPDATER_PUBLIC_KEY is required to verify the setup signature.');
    }
  }
}

function decodeBase64(value, length, label) {
  const decoded = Buffer.from(value, 'base64');
  if (decoded.length !== length || decoded.toString('base64') !== value) {
    fail(`${label} must be ${length} bytes encoded as base64.`);
  }
  return decoded;
}

const payload = {
  version,
  notes,
  pub_date: new Date().toISOString(),
  channel,
  install_ready: installReady,
  platforms: {
    'windows-x86_64': {
      signature,
      sha256,
      size,
      // Version-suffixed builds never become Latest in the release workflow.
      url: prerelease
        ? `https://github.com/conniecombs/SumaFile/releases/download/${tag}/${setupName}`
        : `https://github.com/conniecombs/SumaFile/releases/latest/download/${setupName}`,
    },
  },
};

const json = `${JSON.stringify(payload, null, 2)}\n`;
if (Buffer.byteLength(json) > maxManifestBytes) fail('Manifest exceeds the automatic updater limit of 256 KiB.');
fs.mkdirSync(outDir, { recursive: true });
const outPath = path.join(outDir, 'latest-winui.json');
fs.writeFileSync(outPath, json, 'utf8');
console.log(`Wrote ${outPath}`);
