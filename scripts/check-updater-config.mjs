import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { setupReaders, setupSchema } from './lib/updater-artifacts.mjs';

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

// The signer describes the actual profile formats shipped by the desktop.
// A format bump must update both the declaration and the service reader.
const profile = readText('crates/simplefile-core/src/updater/profile.rs');
const transfers = readText('src-winui/SimpleFile.Core/TransferStorage.cs');
const generation = readText('crates/simplefile-core/src/updater/generation.rs');
const inventory = readText('crates/simplefile-core/src/updater/transfers.rs');
const gate = readText('packaging/winui/UpdateHandoff.nsh');
const checkpoint = readText('packaging/winui/UpdateCheckpoint.nsh');
const admission = readText('packaging/winui/UpdateAdmission.nsh');
const serviceReader = readText('crates/simplefile-service/src/setup_reader.rs');
const readiness = readText('scripts/lib/setup-readiness.ps1');
const setup = readText('packaging/winui/sumafile-winui.nsi');
const commandLine = readText('crates/simplefile-core/src/writer_child/windows.rs');
const retention = readText('crates/simplefile-service/src/local_copy/retention.rs');
const engineLimit = retention.match(/const MAX_IDENTITIES: i64 = ([\d_]+);/u)?.[1];
const desktopLimit = transfers.match(/const int MaxIdentities = ([\d_]+);/u)?.[1];
const inventoryLimit = inventory.match(/const JOBS: usize = ([\d_]+);/u)?.[1];
if (!engineLimit || [desktopLimit, inventoryLimit].some(limit => limit?.replaceAll('_', '') !== engineLimit.replaceAll('_', ''))) {
  fail('The updater must support the full transfer identity limit, including compacted receipts.');
}
const serviceSchema = Number(generation.match(/const SETUP_SCHEMA: u16 = (\d+);/u)?.[1]);
const handoff = '/SumaFileUpdateV' + setupSchema + '=';
if (serviceSchema !== setupSchema || ![gate, commandLine].every(file => file.includes(handoff)) ||
    !setup.includes('!insertmacro VerifyUpdateCheckpoint ') || !setup.includes('!insertmacro VerifyUpdateSource') ||
    !/Section -Register\s+!insertmacro VerifyUpdateTarget/u.test(setup) ||
    !/!insertmacro ReleaseInstallationGate\s+\$\{If\} \$UpdateCheckpoint != ""\s+!insertmacro ActivateCheckedSetup\s+Return/u.test(setup) ||
    ![serviceReader, checkpoint].every(file => file.includes('--activate-setup')) ||
    !['checkpoint', 'source', 'trial', 'target'].every(role =>
      [serviceReader, checkpoint].every(file => file.includes('--verify-setup-' + role))) ||
    !['registration', 'repair'].every(role =>
      [serviceReader, admission].every(file => file.includes('--verify-setup-' + role))) ||
    ![admission, readText('crates/simplefile-core/src/updater/inventory.rs'),
      readText('crates/simplefile-service/src/writer_mode.rs'), readText('src-winui/SimpleFile.Core/WriterModeGate.cs')]
      .every(file => file.includes('SumaFile.Setup.pending')) ||
    ![serviceReader, readiness].every(file => file.includes('--verify-setup-inventory')) ||
    !readiness.includes('--verify-setup-trial') || !packages.includes('Test-SetupInventory')) {
  fail('The signed Setup generation must match the launch switch, source and target checks and packaged reader.');
}
const formats = ['WorkspaceLayout', 'WorkspaceProfile', 'SavedWorkspaceLayout', 'KeyboardShortcutMap', 'CommandSurfaceLayout'];
const desktopReaders = formats.map(name => {
  const source = readText(`src-winui/SimpleFile.Core/${name}.cs`);
  const key = source.match(/public const string SettingsKey = "([^"]+)";/u)?.[1];
  const version = Number(source.match(/public const int CurrentVersion = (\d+);/u)?.[1]);
  return [key, name === 'KeyboardShortcutMap' ? 0 : 1, version];
});
desktopReaders.push(['lastPath', 0, 0]);
for (const [, name, first, last] of transfers.matchAll(/Format \w+ = new\("([^"]+)", (\d+), (\d+)\);/gu)) {
  desktopReaders.push([name, Number(first), Number(last)]);
}
const serviceReaders = Array.from((profile + '\n' + generation).matchAll(/^\s*\("([^"]+)", (\d+), (\d+)\),$/gmu),
  ([, key, first, last]) => [key, Number(first), Number(last)]);
for (const readers of [desktopReaders, serviceReaders]) {
  if (JSON.stringify(readers) !== JSON.stringify(setupReaders)) {
    fail('The signed Setup reader declaration must match both the desktop and the updater.');
  }
}

const expectedEndpoint =
  'https://github.com/conniecombs/SumaFile/releases/latest/download/';

if (!writer.includes('latest-winui.json')) {
  fail('scripts/write-latest-winui.mjs must write latest-winui.json.');
}
if (!artifacts.includes(expectedEndpoint) || !writer.includes('updaterTarget(release)')) {
  fail(`The updater target must publish under ${expectedEndpoint}.`);
}
if (![writer, verifier].every(source => source.includes('verifySetup(') && source.includes('verifyGeneration(')) ||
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
  'generationBytes(release, target)',
  "asymmetricKeyType !== 'ed25519'",
]) {
  if (!signer.includes(snippet)) {
    fail(`scripts/sign-update-payload.mjs must include ${snippet}.`);
  }
}
for (const snippet of [
  'RequireUpdaterSignature',
  'scripts/setup-inventory.mjs',
  '/DSETUP_INVENTORY=',
  'sign-update-payload.mjs',
  '--setup-version=$version',
  '--generation-signature=$generationSignature',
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
  'verify_generation(',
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
