import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseVersion, releaseLabel } from './lib/release-version.mjs';
import {
  maxInstallerBytes, maxManifestBytes, setupReaders, setupSchema, updaterTarget, verifyGeneration, verifySetup,
} from './lib/updater-artifacts.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..');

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
const { display: version } = release;
const target = updaterTarget(release);
const setupName = named.setup?.trim();
const outDir = named.out ? path.resolve(named.out) : path.join(repoRoot, 'dist', 'winui');
const signature = (named.signature ?? '').trim();
const generationSignature = (named['generation-signature'] ?? '').trim();
const sha256 = (named.sha256 ?? '').trim().toLowerCase();
const size = Number(named.size ?? '0');
const defaultChannel = target.channel;
const channel = (named.channel ?? defaultChannel).trim();
const requireInstallable = named['require-installable'] === 'true';
const notes = named.notes ?? (defaultChannel === 'stable'
  ? `${releaseLabel(release)} for Windows.`
  : `${releaseLabel(release)}. Back up important files before testing.`);

if (setupName !== target.setup) {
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
  try {
    installReady = verifySetup(path.join(outDir, setupName), { size, sha256, signature },
      process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY?.trim());
  } catch (error) {
    fail(error.message);
  }
  if (requireInstallable && !installReady) {
    fail('SIMPLEFILE_UPDATER_PUBLIC_KEY is required to verify the setup signature.');
  }
}

let generation;
if (installReady) {
  if (!generationSignature) fail('An installable release requires --generation-signature.');
  generation = { schema: setupSchema, readers: setupReaders, signature: generationSignature };
  try {
    verifyGeneration(release, { size, sha256 }, generation, process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY.trim());
  } catch (error) {
    fail(error.message);
  }
} else if (generationSignature && !signature) {
  fail('A Setup generation requires a signed installer.');
}

const payload = {
  version,
  notes,
  pub_date: new Date().toISOString(),
  channel,
  install_ready: installReady,
  generation,
  platforms: {
    'windows-x86_64': {
      signature,
      sha256,
      size,
      url: target.url,
    },
  },
};

const json = `${JSON.stringify(payload, null, 2)}\n`;
if (Buffer.byteLength(json) > maxManifestBytes) fail('Manifest exceeds the automatic updater limit of 256 KiB.');
fs.mkdirSync(outDir, { recursive: true });
const outPath = path.join(outDir, 'latest-winui.json');
fs.writeFileSync(outPath, json, 'utf8');
console.log(`Wrote ${outPath}`);
