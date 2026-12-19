import { identityInputs } from './lib/identity-inputs.mjs';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { readReleaseVersion } from './lib/release-version.mjs';
import { checkReleaseDocuments } from './lib/release-documents.mjs';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const repoRoot = path.resolve(__dirname, '..');

const staleNeedles = [
  'github.com/conniecombs/SimpleFile-Windows',
  'conniecombs/SimpleFile-Windows',
  'SimpleFile-Windows',
];

const allowedHistoricalPaths = [
  /^build_notes\//u,
  /^docs\/CHANGELOG\.md$/u,
  /^scripts\/check-sumafile-identity\.mjs$/u,
];

function fail(message) {
  console.error(`SumaFile identity check failed: ${message}`);
  process.exitCode = 1;
}

function requireSnippet(source, file, snippet) {
  if (!source.includes(snippet)) {
    fail(`${file} must include ${snippet}.`);
  }
}

function readText(relativePath) {
  return fs.readFileSync(path.join(repoRoot, relativePath), 'utf8');
}

function extractStringConst(source, file, name) {
  const pattern = new RegExp(`(?:pub\\s+)?const\\s+${name}\\s*:\\s*&str\\s*=\\s*"([^"]+)"`, 'u');
  const match = pattern.exec(source);
  if (!match) {
    fail(`${file} must define ${name}.`);
    return '';
  }

  return match[1];
}

function isHistorical(relativePath) {
  return allowedHistoricalPaths.some((pattern) => pattern.test(relativePath));
}

for (const relativePath of identityInputs(repoRoot)) {
  if (isHistorical(relativePath)) {
    continue;
  }

  const absolutePath = path.join(repoRoot, relativePath);
  let text;
  try {
    text = fs.readFileSync(absolutePath, 'utf8');
  } catch {
    continue;
  }

  for (const needle of staleNeedles) {
    if (text.includes(needle)) {
      fail(`${relativePath} contains stale live repository identity: ${needle}`);
    }
  }
}

const scripts = JSON.parse(readText('package.json')).scripts;
checkReleaseDocuments(repoRoot, readReleaseVersion(repoRoot));
const upgradeFromRef = readText('scripts/smoke-winui-upgrade-from-ref.ps1');
const ipcLib = readText('crates/simplefile-ipc/src/lib.rs');
const coreLib = readText('crates/simplefile-core/src/lib.rs');
const settingsStore = readText('crates/simplefile-core/src/settings_store.rs');
const updater = readText('crates/simplefile-core/src/updater.rs');

if (!scripts['smoke:winui-upgrade-from-ref']?.includes('scripts/smoke-winui-upgrade-from-ref.ps1')) {
  fail('The source upgrade command must invoke the Windows upgrade check.');
}
const runbook = readText('.github/RELEASE.md');
for (const target of ['smoke:winui-upgrade-from-ref', 'smoke:winui-upgrade:required',
  '../docs/development/UPDATER_RELEASE.md#testing', 'com.simplefile.desktop']) {
  requireSnippet(runbook, '.github/RELEASE.md', target);
}

for (const snippet of [
  'SUMAFILE_PREVIOUS_REF',
  'git @("-c", "core.longpaths=true", "worktree", "add", "--detach"',
  'build-winui-release.ps1',
  'smoke-winui-upgrade.ps1',
  'git @("-c", "core.longpaths=true", "worktree", "remove", "--force"',
]) {
  requireSnippet(upgradeFromRef, 'scripts/smoke-winui-upgrade-from-ref.ps1', snippet);
}

// One identifier under two roofs: the protocol crate is published and cannot depend on the core
// crate, so each defines it. Inside the core crate there is one definition, which the settings
// store and the updater use.
const appIdentifier = extractStringConst(ipcLib, 'crates/simplefile-ipc/src/lib.rs', 'APP_IDENTIFIER');
const coreIdentifier = extractStringConst(coreLib, 'crates/simplefile-core/src/lib.rs', 'APP_IDENTIFIER');
if (appIdentifier !== 'com.simplefile.desktop') {
  fail('The shared profile identifier changed. Existing installations must still find their settings.');
}
if (coreIdentifier !== appIdentifier) {
  fail(`crates/simplefile-core/src/lib.rs APP_IDENTIFIER "${coreIdentifier}" must match simplefile-ipc "${appIdentifier}".`);
}
for (const [file, source] of [
  ['crates/simplefile-core/src/settings_store.rs', settingsStore],
  ['crates/simplefile-core/src/updater.rs', updater],
]) {
  if (/const\s+APP_IDENTIFIER\b/u.test(source)) {
    fail(`${file} must use the crate's APP_IDENTIFIER, not define its own.`);
  }
  requireSnippet(source, file, 'use crate::APP_IDENTIFIER;');
}

if (!process.exitCode) {
  console.log('SumaFile live repository identity is wired.');
}
