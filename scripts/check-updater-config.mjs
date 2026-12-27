import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const repoRoot = path.resolve(__dirname, '..');

function fail(message) {
  console.error(`Updater config check failed: ${message}`);
  process.exitCode = 1;
}

function readText(relativePath) {
  return fs.readFileSync(path.join(repoRoot, relativePath), 'utf8');
}

const writer = readText('scripts/write-latest-winui.mjs');
const artifacts = readText('scripts/lib/updater-artifacts.mjs');
const verifier = readText('scripts/check-winui-updater.mjs');
const packages = readText('scripts/verify-winui-packages.ps1');
const signer = readText('scripts/sign-update-payload.mjs');
const releaseScript = readText('scripts/build-winui-release.ps1');
const releaseWorkflow = readText('.github/workflows/release.yml');
const readme = readText('README.md');
const props = readText('src-winui/Directory.Build.props');
const coreCargo = readText('crates/simplefile-core/Cargo.toml');
const ipcCargo = readText('crates/simplefile-ipc/Cargo.toml');
const serviceCargo = readText('crates/simplefile-service/Cargo.toml');
const coreLib = readText('crates/simplefile-core/src/lib.rs');
const updater = readText('crates/simplefile-core/src/updater.rs');

const expectedEndpoint =
  'https://github.com/conniecombs/SumaFile/releases/latest/download/';

if (!writer.includes('latest-winui.json')) {
  fail('scripts/write-latest-winui.mjs must write latest-winui.json.');
}
if (!artifacts.includes(expectedEndpoint) || !writer.includes('updaterTarget(release)')) {
  fail(`The updater target must publish under ${expectedEndpoint}.`);
}
if (!writer.includes('verifySetup(') || !verifier.includes('verifySetup(') ||
    !verifier.includes('readReleaseVersion(root)') || !packages.includes('check-winui-updater.mjs')) {
  fail('Build and package checks must verify the same versioned Setup payload.');
}
if (!writer.includes('windows-x86_64')) {
  fail('scripts/write-latest-winui.mjs must include the windows-x86_64 platform.');
}
for (const snippet of ['signature', 'sha256', 'size', 'channel', 'install_ready']) {
  if (!writer.includes(snippet)) {
    fail(`scripts/write-latest-winui.mjs must include updater metadata field ${snippet}.`);
  }
}
for (const snippet of [
  'SIMPLEFILE_SIGNING_PRIVATE_KEY',
  'SIMPLEFILE_UPDATER_PUBLIC_KEY',
  'crypto.sign(null, payload, privateKey)',
  "asymmetricKeyType !== 'ed25519'",
]) {
  if (!signer.includes(snippet)) {
    fail(`scripts/sign-update-payload.mjs must include ${snippet}.`);
  }
}
for (const snippet of [
  'RequireUpdaterSignature',
  'sign-update-payload.mjs',
  '"scripts/check-winui-updater.mjs", "--require-signature"',
  'Get-Sha256Hash',
  'SIMPLEFILE_UPDATER_PUBLIC_KEY',
  'Remove-PathWithRetry',
  'Get-LikelyWinUILockHolder',
]) {
  if (!releaseScript.includes(snippet)) {
    fail(`scripts/build-winui-release.ps1 must include ${snippet}.`);
  }
}
for (const snippet of [
  'ed25519_dalek',
  'verify_payload_signature',
  'validate_update_url',
  'TRUSTED_ASSET_PREFIX',
  'SIMPLEFILE_UPDATER_PUBLIC_KEY',
]) {
  if (!updater.includes(snippet)) {
    fail(`crates/simplefile-core/src/updater.rs must include ${snippet}.`);
  }
}

const propsMatch = props.match(/<Version>([^<]+)<\/Version>/);
const displayMatch = props.match(/<InformationalVersion>([^<]+)<\/InformationalVersion>/);
const cargoMatches = new Map([
  ['crates/simplefile-core/Cargo.toml', coreCargo.match(/^version\s*=\s*"([^"]+)"/m)],
  ['crates/simplefile-ipc/Cargo.toml', ipcCargo.match(/^version\s*=\s*"([^"]+)"/m)],
  ['crates/simplefile-service/Cargo.toml', serviceCargo.match(/^version\s*=\s*"([^"]+)"/m)],
]);
const displayConstMatch = coreLib.match(
  /pub const APP_DISPLAY_VERSION:\s*&str\s*=\s*"([^"]+)"/,
);
// The badge text up to the colour. shields.io writes a dash in the text as "--" and an underscore as "__".
const readmeBadgeRaw = readme.match(/img\.shields\.io\/badge\/version-(.+?)-2563eb\)/);
const readmeBadgeMatch = readmeBadgeRaw && [readmeBadgeRaw[0], readmeBadgeRaw[1].replaceAll('--', '-').replaceAll('__', '_')];
if (!propsMatch) {
  fail('Could not read Version from Directory.Build.props.');
} else {
  for (const [file, match] of cargoMatches) {
    if (!match) {
      fail(`Could not read package version from ${file}.`);
    } else if (propsMatch[1] !== match[1]) {
      fail(`Version mismatch: Directory.Build.props=${propsMatch[1]} ${file}=${match[1]}`);
    }
  }
}
if (!displayMatch || !displayConstMatch) {
  fail('Could not read InformationalVersion and APP_DISPLAY_VERSION.');
} else if (displayMatch[1] !== displayConstMatch[1]) {
  fail(
    `Display version mismatch: InformationalVersion=${displayMatch[1]} APP_DISPLAY_VERSION=${displayConstMatch[1]}`,
  );
}
if (!displayMatch || !readmeBadgeMatch) {
  fail('Could not read InformationalVersion and README version badge.');
} else if (decodeURIComponent(readmeBadgeMatch[1]) === 'Beta') {
  // The Beta branch shows no version number: its badge says "Beta" until the merge into main sets the real version
  // (scripts/release-version.mjs then writes the number into the badge).
} else if (displayMatch[1] !== decodeURIComponent(readmeBadgeMatch[1])) {
  fail(
    `Display version mismatch: InformationalVersion=${displayMatch[1]} README badge=${decodeURIComponent(readmeBadgeMatch[1])}`,
  );
}

const requiredWorkflowSnippets = [
  'latest-winui.json',
  'x64-winui-setup.exe',
  'build-winui-release.ps1',
  'scripts/release-version.mjs --resolve',
  'SIMPLEFILE_UPDATER_PUBLIC_KEY',
  'RequireUpdaterSignature',
  'updater::tests::signed_setup_passes_the_installed_updater -- --exact --ignored',
  'x64-winui-setup.exe.sig',
  'smoke:winui-upgrade:required',
];

for (const snippet of requiredWorkflowSnippets) {
  if (!releaseWorkflow.includes(snippet)) {
    fail(`.github/workflows/release.yml must include ${snippet}.`);
  }
}

if (releaseWorkflow.includes('tauri.conf.json')) {
  fail('.github/workflows/release.yml should not still validate tauri.conf.json.');
}

if (!process.exitCode) {
  console.log(`Updater release configuration is enabled (WinUI ${displayMatch[1]}, numeric ${propsMatch[1]}).`);
}
