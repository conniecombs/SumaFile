import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { identityInputs } from './lib/identity-inputs.mjs';
import { parityRows } from './lib/winui-parity.mjs';
import {
  activeServiceCommands,
  readDispatchSource,
  rustMethodConstants,
} from './lib/service-dispatch.mjs';

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const gatePath = 'docs/development/PARITY_GATE.md';

function fail(message) {
  console.error(`WinUI parity gate check failed: ${message}`);
  process.exitCode = 1;
}

function readRepo(relativePath) {
  const fullPath = join(repoRoot, relativePath);
  if (!existsSync(fullPath)) {
    fail(`missing ${relativePath}`);
    return '';
  }
  return readFileSync(fullPath, 'utf8');
}

function extractQuotedIds(source, pattern) {
  return [...source.matchAll(pattern)].map((match) => match[1]);
}

const gate = readRepo(gatePath);
const serviceDispatch = readDispatchSource(repoRoot);
const protocolGeneratedRs = readRepo('crates/simplefile-ipc/src/protocol_generated.rs');
const contextMenu = readRepo('src-winui/SimpleFile.Core/ContextMenuBuilder.cs');
const palette = readRepo('src-winui/SimpleFile.Core/AppCommandCatalog.cs');
const events = readRepo('ipc/schema/v1/events.json');
const ipcClient = readRepo('src-winui/SimpleFile.Ipc/ISimpleFileIpc.cs');
const pkg = JSON.parse(readRepo('package.json'));
const rows = parityRows(gate);

for (const file of identityInputs(repoRoot)) {
  if (/^(?:frontend|src-tauri)\//iu.test(file)) fail(`retired frontend file: ${file}`);
}
for (const name of Object.keys({ ...pkg.dependencies, ...pkg.devDependencies })) {
  if (/^(?:@tauri-apps\/|@sveltejs\/|svelte$)/u.test(name)) fail(`retired frontend dependency: ${name}`);
}
for (const crate of ['simplefile-core', 'simplefile-ipc', 'simplefile-service']) {
  readRepo(`crates/${crate}/Cargo.toml`);
}

let commands = [];
try {
  commands = activeServiceCommands(serviceDispatch, rustMethodConstants(protocolGeneratedRs));
} catch (error) {
  fail(error.message);
}
const { domainMethodCount, pilotMethods } = JSON.parse(readRepo('ipc/schema/v1/commands.json'));
const pilotCount = Object.keys(pilotMethods).length;
if (commands.length !== domainMethodCount + pilotCount) {
  fail(`expected ${domainMethodCount} domain and ${pilotCount} pilot commands (commands.json), found ${commands.length}.`);
}

for (const command of commands) {
  if (!rows.has(command)) {
    fail(`${gatePath} must mention ${command}.`);
  }
}

const ctxIds = [...new Set([...contextMenu.matchAll(/ctx-[a-z0-9-]+/g)].map((match) => match[0]))];
for (const id of ctxIds) {
  if (!rows.has(id)) {
    fail(`${gatePath} must list context menu id ${id}.`);
  }
}

const paletteIds = [
  ...new Set([
    ...extractQuotedIds(palette, /id:\s*'([^']+)'/g),
    ...extractQuotedIds(palette, /new\("([^"]+)"/g),
  ]),
];
for (const id of paletteIds) {
  if (!rows.has(id)) {
    fail(`${gatePath} must list command palette id ${id}.`);
  }
}

const emitted = JSON.parse(events).emitted ?? {};
for (const eventName of Object.keys(emitted)) {
  if (!rows.has(eventName)) {
    fail(`${gatePath} must list emitted event ${eventName}.`);
  }
}

for (const feature of ['list.marquee', 'list_subdirectories', 'save_smart_folder']) {
  if (!rows.has(feature)) fail(`Missing required feature ${feature}.`);
}
for (const command of ['check:winui-parity-gate', 'check:winui', 'smoke:winui']) {
  if (!pkg.scripts[command]) fail(`package.json must expose ${command}.`);
}

if (!ipcClient.includes('ListDirectoryAsync') || !ipcClient.includes('SearchFilesAsync')) {
  fail('SimpleFile.Ipc must still expose list_directory and search_files clients.');
}

if (!process.exitCode) {
  console.log(
    `WinUI parity gate lists ${domainMethodCount} domain commands, ${pilotCount} pilot commands, ${ctxIds.length} context ids, ${paletteIds.length} palette ids.`,
  );
}
