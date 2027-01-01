import { createHash } from 'node:crypto';
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import {
  activeServiceCommands,
  readDispatchSource,
  rustMethodConstants,
} from './lib/service-dispatch.mjs';
import { pluginSentErrorCodes } from './lib/plugin-errors.mjs';
import { checkIpcSources } from './lib/ipc-sources.mjs';

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const schemaDir = join(repoRoot, 'ipc', 'schema', 'v1');

function fail(message) {
  console.error(`IPC schema check failed: ${message}`);
  process.exitCode = 1;
}

function readJson(relativePath) {
  const path = join(schemaDir, relativePath);
  if (!existsSync(path)) {
    fail(`missing ${relativePath}`);
    return null;
  }
  return JSON.parse(readFileSync(path, 'utf8'));
}

function readRepo(relativePath) {
  return readFileSync(join(repoRoot, relativePath), 'utf8');
}

function repoFiles(relativeRoot, extension) {
  const root = join(repoRoot, relativeRoot);
  if (!existsSync(root)) {
    return [];
  }

  const results = [];
  const visit = (directory) => {
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
      const absolutePath = join(directory, entry.name);
      if (entry.isDirectory()) {
        visit(absolutePath);
      } else if (entry.isFile() && entry.name.endsWith(extension)) {
        results.push(absolutePath);
      }
    }
  };
  visit(root);
  return results;
}

function setDifference(left, right) {
  return [...left].filter((value) => !right.has(value)).sort();
}

function rustStructFields(source, structName) {
  const start = source.search(new RegExp(`pub(?:\\(crate\\))? struct ${structName}\\b`, 'u'));
  if (start === -1) return null;
  const brace = source.indexOf('{', start);
  const end = source.indexOf('\n}', brace);
  if (brace === -1 || end === -1) return null;
  return [...source.slice(brace, end).matchAll(/pub\s+([a-zA-Z0-9_]+)\s*:/g)].map((match) => match[1]);
}

const protocol = readJson('protocol.json');
const types = readJson('types.json');
const commands = readJson('commands.json');
const events = readJson('events.json');
if (!protocol || !types || !commands || !events) {
  process.exit(1);
}

// One binary frame version, stated in four places: an app and a service that disagree drop the connection
// on the first binary frame.
{
  const declared = protocol.transport?.binaryFrames?.version;
  const rust = readRepo('crates/simplefile-ipc/src/lib.rs').match(/pub const BINARY_FRAME_VERSION: u8 = (\d+);/);
  const csharp = readRepo('src-winui/SimpleFile.Ipc/Protocol.cs').match(/public const byte BinaryFrameVersion = (\d+);/);
  const handshake = readJson('goldens/ipc.handshake.result.json')?.result?.binaryFrameVersion;
  if (!rust || !csharp) {
    fail('cannot find BINARY_FRAME_VERSION in simplefile-ipc or BinaryFrameVersion in Protocol.cs');
  } else if (![Number(rust[1]), Number(csharp[1]), handshake].every((version) => version === declared)) {
    fail(
      `binary frame version differs: protocol.json ${declared}, Rust ${rust[1]}, C# ${csharp[1]}, handshake golden ${handshake}`,
    );
  }
}

const serviceDispatch = readDispatchSource(repoRoot);
const protocolCs = readRepo('src-winui/SimpleFile.Ipc/Protocol.Generated.cs');
const protocolGeneratedRs = readRepo('crates/simplefile-ipc/src/protocol_generated.rs');
const models = readRepo('crates/simplefile-core/src/models.rs');

const rustConstants = rustMethodConstants(protocolGeneratedRs);
const handlers = new Set(activeServiceCommands(serviceDispatch, rustConstants));
const schemaMethods = new Set(
  Object.keys(commands.methods || {}).filter((name) => !name.startsWith('ipc.')),
);
const pilotMethods = new Set(Object.keys(commands.pilotMethods));
const allMethods = new Set([...schemaMethods, ...pilotMethods]);

// Both dispatch tables share one source file. Only ordinary methods count in
// a normal handshake, including when the pilot feature is compiled in.
if (commands.domainMethodCount !== schemaMethods.size) {
  fail(`commands.json domainMethodCount is ${commands.domainMethodCount}, but it lists ${schemaMethods.size} domain methods`);
}
for (const name of pilotMethods) {
  if (name.startsWith('ipc.') || Object.hasOwn(commands.methods, name)) {
    fail(`pilot method overlaps the ordinary service contract: ${name}`);
  }
}
if (protocol.protocolVersion !== 1 || commands.protocolVersion !== 1) {
  fail('schema protocolVersion must be 1');
}

for (const name of setDifference(handlers, allMethods)) {
  fail(`schema missing domain handler: ${name}`);
}
for (const name of setDifference(allMethods, handlers)) {
  fail(`schema has extra domain method: ${name}`);
}
const csharpMethods = new Set(
  [...protocolCs.matchAll(/=\s*"([a-z0-9_.]+)"/g)]
    .map((match) => match[1])
    .filter((name) => allMethods.has(name)),
);
for (const name of setDifference(allMethods, csharpMethods)) {
  fail(`schema method missing from SimpleFile.Ipc Protocol.Generated.cs: ${name}`);
}
const rustGeneratedMethods = new Set(rustConstants.values());
for (const name of setDifference(allMethods, rustGeneratedMethods)) {
  fail(`schema method missing from simplefile-ipc protocol_generated.rs: ${name}`);
}
for (const name of setDifference(rustGeneratedMethods, allMethods)) {
  fail(`simplefile-ipc generated method not present in schema: ${name}`);
}
for (const [rust, csharp, count] of [
  ['DOMAIN_METHOD_COUNT', 'DomainMethodCount', commands.domainMethodCount],
  ['PILOT_DOMAIN_METHOD_COUNT', 'PilotDomainMethodCount', pilotMethods.size],
]) {
  if (!protocolGeneratedRs.includes(`pub const ${rust}: usize = ${count};`)
    || !protocolCs.includes(`public const int ${csharp} = ${count};`)) {
    fail(`generated IPC method counts are stale for ${rust}`);
  }
}
if (!serviceDispatch.includes('is_domain_method(&request.method)')) {
  fail('service dispatcher must use generated domain method metadata for unknown-method routing');
}

if (!commands.methods['ipc.handshake']) {
  fail('commands.json must include ipc.handshake');
}
if (protocol.handshake.method !== 'ipc.handshake') {
  fail('protocol handshake method must be ipc.handshake');
}



let eventCounts;
try {
  eventCounts = checkIpcSources(repoRoot, events.emitted, types.types);
} catch (error) {
  fail(error.message);
  process.exit(1); // Don't read a missing model source below.
}
// Only what the service emits: the retired app's event names are gone, and nothing sends app.restart-required.
for (const key of Object.keys(events)) {
  if (!['protocolVersion', 'emitted'].includes(key)) {
    fail(`events.json lists ${key}; it holds only the events the service emits`);
  }
}

const compatOnlyMethods = {
  copy_entry: { replacement: 'copy_with_progress', legacy: true, caller: 'CopyEntryAsync' },
  move_entry: { replacement: 'move_with_progress', legacy: true, caller: 'MoveEntryAsync' },
  cancel_count_items: { replacement: 'cancel_folder_item_count', caller: 'CancelCountItemsAsync' },
  show_main_window: { replacement: 'WinUI AppWindow.Show/Activate', hostOwned: true, caller: 'ShowMainWindowAsync' },
};
for (const [methodName, expected] of Object.entries(compatOnlyMethods)) {
  const method = commands.methods?.[methodName];
  if (!method) {
    fail(`commands.json missing compatibility method ${methodName}`);
    continue;
  }
  if (method.compatOnly !== true) {
    fail(`commands.json ${methodName} must be marked compatOnly`);
  }
  if (expected.legacy && method.legacy !== true) {
    fail(`commands.json ${methodName} must be marked legacy`);
  }
  if (expected.hostOwned && method.hostOwned !== true) {
    fail(`commands.json ${methodName} must be marked hostOwned`);
  }
  if (method.replacement !== expected.replacement) {
    fail(`commands.json ${methodName} replacement must be ${expected.replacement}`);
  }
}

const liveCallerFiles = [
  ...repoFiles('src-winui/SimpleFile.App', '.cs'),
  ...repoFiles('src-winui/SimpleFile.Core', '.cs').filter(
    (file) => !file.endsWith('FileOperationService.cs'),
  ),
];
for (const file of liveCallerFiles) {
  const relativePath = file.slice(repoRoot.length + 1).replace(/\\/g, '/');
  const source = readFileSync(file, 'utf8');
  for (const { caller } of Object.values(compatOnlyMethods)) {
    if (
      caller === 'ShowMainWindowAsync'
      && relativePath === 'src-winui/SimpleFile.Core/BackendSession.cs'
    ) {
      continue;
    }

    if (new RegExp(`\\b${caller}\\s*\\(`, 'u').test(source)) {
      fail(`${relativePath} must not call compat-only IPC wrapper ${caller}`);
    }
  }
}


const rustCheckedTypes = [
  'FileEntry',
  'DirectoryListing',
  'DirectoryListingChunk',
  'ListingViewPage',
  'ListingViewChange',
  'ListingViewDelta',
  'ProgressUpdate',
  'TuningUpdate',
  'ActiveFile',
  'TreeNode',
  'FolderMetrics',
  'EntryFact',
  'EntryFactsBatch',
  'EntryFactsResult',
  'SearchOptions',
  'SearchRules',
  'SearchResult',
  'ContentHit',
  'RetryFile',
  'SmartFolder',
  'Tag',
  'ArchiveInfo',
  'ArchiveFormatCapability',
  'ArchiveCapabilities',
  'AppAboutInfo',
  'UpdateInfo',
  'PathOutcome',
  'TransferComparison',
  'ComparedItem',
  'LinkInfo',
  'CreatedLink',
];
for (const typeName of rustCheckedTypes) {
  const schemaFields = types.types?.[typeName]?.fields;
  const sources = [types.types?.[typeName]?.source ?? []].flat();
  const rustFields = rustStructFields(sources.map(readRepo).join('\n'), typeName);
  if (!schemaFields || !rustFields) {
    fail(`could not compare fields for ${typeName}`);
    continue;
  }
  if (JSON.stringify(schemaFields) !== JSON.stringify(rustFields)) {
    fail(`${typeName} fields mismatch ${sources.join(', ')}: schema [${schemaFields}] rust [${rustFields}]`);
  }
}



const requiredGoldens = [
  'ipc.handshake.request.json',
  'ipc.handshake.result.json',
  'search_files.request.json',
  'batch_rename.request.json',
  'save_smart_folder.request.json',
  'conflict.error.json',
  'trash_unavailable.error.json',
  'host_owned.error.json',
  'needs_elevation.error.json',
  'operation-progress.event.json',
  'transfer-receipts.sequences.json',
  'local-copy-receipt.json',
  'local-move.json',
  'local-folder.json',
  'local-replace.json',
  'local-copy-snapshot.json',
  'local-copy-page.json',
  'local-copy-admission.json',
  'local-copy-progress.json',
  'local-copy-pause.json',
  'local-copy-history.json',
  'local-copy-conflict.json',
  'list_directory.chunk.event.json',
  'update-chunk.event.json',
  'file-entry.result.json',
  'move_to_trash_each.result.json',
];
for (const file of requiredGoldens) {
  if (!existsSync(join(schemaDir, 'goldens', file))) {
    fail(`missing golden ${file}`);
  }
}

const searchRequest = readJson('goldens/search_files.request.json');
const searchOptions = searchRequest?.params?.options || {};
for (const key of ['search_path', 'case_sensitive', 'include_hidden', 'search_id', 'content_search']) {
  if (!(key in searchOptions)) {
    fail(`search_files golden missing nested snake_case key ${key}`);
  }
}
if ('searchPath' in searchOptions) {
  fail('search_files golden must not camelCase nested SearchOptions');
}

const batchRequest = readJson('goldens/batch_rename.request.json');
const rename = batchRequest?.params?.entries?.[0] || {};
if (!('new_name' in rename) || 'newName' in rename) {
  fail('batch_rename golden must use nested new_name, not newName');
}

const fileEntry = readJson('goldens/file-entry.result.json');
if (fileEntry && 'itemCount' in fileEntry) {
  fail('file-entry golden must not include frontend-only itemCount');
}

const conflict = readJson('goldens/conflict.error.json');
if (conflict?.error?.code !== -32000 || !String(conflict?.error?.message || '').startsWith('CONFLICT:')) {
  fail('conflict golden must be JSON-RPC -32000 with CONFLICT: message');
}

const progress = readJson('goldens/operation-progress.event.json');
if (!progress || 'id' in progress || progress.method !== 'operation-progress') {
  fail('operation-progress golden must be a notification (no id)');
}
if (!progress?.params?.operation_id) {
  fail('operation-progress golden must include operation_id');
}

const copy = readJson('goldens/local-copy-receipt.json');
const folder = readJson('goldens/local-folder.json');
const directory = folder.submit.params;
const created = folder.completed.result;
const folderProposal = createHash('sha256').update([
  'folder-proposal-v1', directory.operationId, directory.source, directory.destination,
  folder.proposal.sourceParent, folder.proposal.destinationParent, directory.sourceRevision,
].join('\0')).digest('hex');
const folderDigest = createHash('sha256').update([
  'local-folder-v1:create-only', folder.proposal.profile, folderProposal, directory.sourceRevision,
].join('\0')).digest('hex');
if (!pilotMethods.has(folder.submit.method) || folder.submit.method !== 'submit_local_folder' ||
    !directory.epoch || !/^[a-f0-9]{32}$/.test(directory.operationId) || created.operationId !== directory.operationId ||
    created.source !== directory.source || created.destination !== directory.destination ||
    created.sourceRevision !== directory.sourceRevision || created.intentDigest !== folderDigest ||
    created.status !== 'completed' || created.reason !== 'folderCreated' || created.sequence !== 2 ||
    created.undoEligible !== false || created.revision.split('.')[2] !== '0' ||
    created.revision.split('.')[0] !== created.sourceRevision.split('.')[0] ||
    created.revision.split('.')[1] === created.sourceRevision.split('.')[1]) {
  fail('local-folder golden must bind a single new directory to the reviewed source and parents without file Undo');
}
const move = readJson('goldens/local-move.json');
const chosen = move.submit.params;
const moved = move.completed.result;
const moveProposal = createHash('sha256').update([
  'move-proposal-v1', chosen.operationId, chosen.source, chosen.destination,
  move.proposal.sourceParent, move.proposal.destinationParent, chosen.sourceRevision,
].join('\0')).digest('hex');
const moveDigest = createHash('sha256').update([
  'local-move-v1:create-only:rename', move.proposal.profile, moveProposal, chosen.sourceRevision,
].join('\0')).digest('hex');
if (!pilotMethods.has(move.submit.method) || move.submit.method !== 'submit_local_move' ||
    !chosen.epoch || !/^[a-f0-9]{32}$/.test(chosen.operationId) || moved.operationId !== chosen.operationId ||
    moved.source !== chosen.source || moved.destination !== chosen.destination ||
    moved.sourceRevision !== chosen.sourceRevision || moved.intentDigest !== moveDigest ||
    moved.status !== 'completed' || moved.reason !== 'moved' || moved.sequence !== 2 || !moved.undoEligible ||
    !isDeepStrictEqual(moved.sourceRevision.split('.').slice(0, 5), moved.revision.split('.').slice(0, 5))) {
  fail('local-move golden must preserve file identity and bind the reviewed input, folders and operation');
}
function checkReplacementGolden(replace) {
  const reviewed = replace.submit.params;
  const published = replace.completed.result;
  const replaceProposal = createHash('sha256').update([
    'replace-proposal-v1', reviewed.operationId, reviewed.source, reviewed.destination,
    replace.proposal.sourceParent, replace.proposal.destinationParent, reviewed.sourceRevision, reviewed.existingRevision,
  ].join('\0')).digest('hex');
  const replaceDigest = createHash('sha256').update([
    'local-replace-v1:retain:staged:flush', replace.proposal.profile, replaceProposal, reviewed.sourceRevision,
  ].join('\0')).digest('hex');
  if (!pilotMethods.has(replace.submit.method) || replace.submit.method !== 'submit_local_replace' ||
      !reviewed.epoch || !reviewed.sourceRevision || !reviewed.existingRevision ||
      !/^[a-f0-9]{32}$/.test(reviewed.operationId) || published.operationId !== reviewed.operationId ||
      reviewed.source.split('\\').at(-1) !== reviewed.destination.split('\\').at(-1) ||
      published.source !== reviewed.source || published.destination !== reviewed.destination ||
      published.sourceRevision !== reviewed.sourceRevision || published.intentDigest !== replaceDigest ||
      published.status !== 'completed' || published.reason !== 'published' || published.sequence !== 2 || !published.undoEligible ||
      new Set([reviewed.sourceRevision, reviewed.existingRevision, published.revision]
        .map(revision => revision.split('.').slice(0, 2).join('.'))).size !== 3) {
    fail('local-replace golden must bind both reviewed revisions and folders and publish a new file identity');
  }
}
checkReplacementGolden(readJson('goldens/local-replace.json'));
const snapshot = readJson('goldens/local-copy-snapshot.json');
const pages = readJson('goldens/local-copy-page.json');
const admission = readJson('goldens/local-copy-admission.json');
const counters = readJson('goldens/local-copy-progress.json');
const pauses = readJson('goldens/local-copy-pause.json');
const history = readJson('goldens/local-copy-history.json');
const preflight = readJson('goldens/local-copy-conflict.json');
const operation = copy?.submit?.params?.operationId;
const ack = copy?.acknowledge?.params;
const jobRequests = [
  copy?.submit, copy?.lookup, copy?.acknowledge, snapshot?.request,
  counters?.request, counters?.cancel, preflight?.request, preflight?.resolve,
  pauses?.pause, pauses?.get, pauses?.resume,
  history?.get, history?.undo, history?.redo, history?.review,
];
for (const request of [...jobRequests, pages?.request, pages?.wait, admission?.get, admission?.set]) {
  if (!pilotMethods.has(request?.method)) {
    fail(`local copy method must be pilot-only: ${request?.method}`);
  }
}
for (const request of jobRequests) {
  if (request?.params?.operationId !== operation || !/^[a-f0-9]{32}$/.test(operation)) {
    fail('local copy requests must use the same lowercase queue ID');
  }
}
for (const example of ['completed', 'failed', 'needsReview', 'cancelledBeforeStart']) {
  const status = example === 'cancelledBeforeStart' ? 'failed' : example;
  const receipt = copy?.[example]?.result;
  if (receipt?.status !== status || receipt.operationId !== operation
    || !receipt.sourceRevision || !receipt.reason
    || (example === 'cancelledBeforeStart' && receipt.reason !== example)
    || receipt.source !== copy.submit.params.source || receipt.destination !== copy.submit.params.destination
    || receipt.attemptId !== `${operation}-1` || receipt.receiptId !== `${operation}-1-terminal`
    || !/^[a-f0-9]{64}$/.test(receipt.intentDigest) || receipt.intentDigest !== ack?.intentDigest
    || receipt.receiptId !== ack?.receiptId || receipt.sequence !== 2 || receipt.sequence !== ack?.sequence
    || receipt.undoEligible !== (status === 'completed')
    || (status === 'completed' ? !receipt.revision : receipt.revision != null)) {
    fail(`local-copy-receipt golden has an inconsistent ${example} result`);
  }
}

for (const [highWater, key] of ['proposed', 'accepted', 'terminal', 'projected'].entries()) {
  const page = snapshot[key]?.result;
  const receipt = highWater < 2 ? null : copy.completed.result;
  if (page?.operationId !== operation || !page.epoch || page.epoch !== snapshot.proposed.result.epoch
    || page.highWater !== highWater || page.acknowledged !== (highWater === 3)
    || page.state !== (receipt?.status ?? key) || page.receiptCount !== (receipt ? 1 : 0)
    || !isDeepStrictEqual(page.receipt, receipt)) {
    fail(`local-copy-snapshot golden has an inconsistent ${key} result`);
  }
}

const start = pages?.request?.params;
if (!isDeepStrictEqual(start, { epoch: '', afterSequence: 0, throughSequence: 0, limit: 2 })) {
  fail('local-copy-page golden must start with an empty cursor and a two-entry limit');
}
const changes = [
  { sequence: 1, operationId: operation, state: 'accepted', receipt: null },
  { sequence: 2, operationId: operation, state: 'completed', receipt: copy.completed.result },
  { sequence: 3, operationId: operation, state: 'acknowledged', receipt: null },
];
if (!isDeepStrictEqual(pages?.active?.result, {
  epoch: pages?.first?.result?.epoch, highWater: 1, nextSequence: 1, hasMore: false,
  entries: [changes[0]], activeOperations: [operation],
})) fail('local-copy-page golden must expose an active operation at its initial watermark');
let after = 0;
for (const key of ['first', 'last', 'empty']) {
  const page = pages?.[key]?.result;
  const entries = changes.slice(after, after + 2);
  after += entries.length;
  if (!page?.epoch || page.epoch !== pages?.first?.result?.epoch || page.highWater !== changes.length
    || page.nextSequence !== after || page.hasMore !== (after < changes.length)
    || !isDeepStrictEqual(page.activeOperations, key === 'first' ? [] : undefined)
    || !isDeepStrictEqual(page.entries, entries)) {
    fail(`local-copy-page golden has an inconsistent ${key} result`);
  }
}

const wait = pages?.wait;
if (wait?.params?.epoch !== pages?.empty?.result?.epoch || wait?.params?.afterSequence !== after
  || pages?.idle?.result !== after || !Number.isSafeInteger(pages?.changed?.result) || pages.changed.result <= after
  || pages.idle.id !== wait.id || pages.changed.id !== wait.id) {
  fail('local-copy-page wait must return the applied cursor on timeout and a higher sequence on change');
}

const poll = counters?.request?.params;
const cancel = counters?.cancel?.params;
if (!poll?.epoch || cancel?.epoch !== poll.epoch || !/^[a-f0-9]{32}$/.test(cancel.commandId)
  || cancel.expectedVersion !== 1 || counters.accepted?.result !== true || counters.replayed?.result !== true) {
  fail('local-copy-progress golden must cancel the same active job and confirm a duplicate request');
}
for (const key of ['active', 'inactive']) {
  const sample = counters?.[key]?.result;
  const active = key === 'active';
  if (sample?.active !== active || sample.operationId !== operation || sample.epoch !== poll?.epoch
    || ![sample.sample, sample.bytesTransferred, sample.totalBytes].every(Number.isSafeInteger)
    || sample.bytesTransferred < 0 || sample.bytesTransferred > sample.totalBytes
    || (active ? sample.sample <= 0
      : sample.sample !== 0 || sample.bytesTransferred !== 0 || sample.totalBytes !== 0)) {
    fail(`local-copy-progress golden has an inconsistent ${key} sample`);
  }
}

for (const [key, version, paused] of [['pause', 0, true], ['resume', 1, false]]) {
  const change = pauses?.[key]?.params;
  if (change?.epoch !== poll?.epoch || change?.expectedVersion !== version || change?.paused !== paused
    || !/^[a-f0-9]{32}$/.test(change?.commandId)
    || pauses.pause.params.commandId === pauses.resume.params.commandId) {
    fail('local-copy-pause golden must use distinct versioned commands');
  }
}
for (const [key, version, active, requested, paused] of [
  ['requested', 1, true, true, false], ['parked', 1, true, true, true],
  ['resumed', 2, true, false, false], ['inactive', 2, false, false, false],
]) {
  if (pauses?.get?.params?.epoch !== poll?.epoch || !isDeepStrictEqual(pauses?.[key]?.result, {
    epoch: poll?.epoch, operationId: operation, version, active, requested, paused,
  })) {
    fail('local-copy-pause golden must distinguish pending, parked, resumed and inactive workers');
  }
}

const historyQuery = { epoch: poll?.epoch, operationId: operation };
for (const [name, id] of [['get', 1], ['review', 3]]) {
  if (!isDeepStrictEqual(history?.[name], { jsonrpc: '2.0', id, method: 'get_local_copy_history', params: historyQuery })) {
    fail('local-copy-history golden must query one copy in the current epoch');
  }
}
const undo = history?.undo?.params?.commandId;
const redo = history?.redo?.params?.commandId;
for (const [action, commandId, expectedVersion] of [['undo', undo, 0], ['redo', redo, 1]]) {
  if (!/^[a-f0-9]{32}$/.test(commandId) || undo === redo || !isDeepStrictEqual(history?.[action], {
    jsonrpc: '2.0', id: expectedVersion + 2, method: 'apply_local_copy_history',
    params: { ...historyQuery, commandId, expectedVersion, action, receiptId: ack?.receiptId, intentDigest: ack?.intentDigest },
  })) {
    fail('local-copy-history golden must bind distinct actions to the receipt, intent and history version');
  }
}
for (const [state, commandId, version] of [
  ['copied', null, 0], ['undone', undo, 1], ['restored', redo, 2], ['needsReview', redo, 2],
]) {
  const revision = history?.[state]?.result?.revision;
  if ((state === 'needsReview' ? revision !== null : typeof revision !== 'string' || !revision)
    || (state === 'copied' && revision !== copy?.completed?.result?.revision)
    || !isDeepStrictEqual(history?.[state], {
      jsonrpc: '2.0', id: version + 1, result: { ...historyQuery, version, state, commandId, revision },
    })) {
    fail('local-copy-history golden must distinguish copied, undone, restored and review outcomes');
  }
}

const reviewed = preflight?.conflict?.result;
const decision = preflight?.resolve?.params;
const conflictVersion = createHash('sha256').update([
  'create-only-conflict-v1', operation, reviewed?.sourceRevision, reviewed?.destinationRevision,
].join('\0')).digest('hex');
if (!reviewed?.epoch || reviewed.epoch !== preflight.request?.params?.epoch || reviewed.operationId !== operation
  || reviewed.sourceRevision !== copy.failed.result.sourceRevision || !reviewed.destinationRevision
  || reviewed.conflictId !== `${operation}-destination` || reviewed.version !== conflictVersion
  || decision?.epoch !== reviewed.epoch || decision.conflictId !== reviewed.conflictId
  || decision.version !== reviewed.version || !/^[a-f0-9]{32}$/.test(decision.commandId)
  || decision.decision !== 'skip' || copy.failed.result.reason !== 'destinationExists') {
  fail('local-copy-conflict golden must bind skip to the reviewed revisions and the same copy job');
}

const freeze = admission?.set?.params;
if (admission?.get?.params !== null || !freeze?.epoch || !/^[a-f0-9]{32}$/.test(freeze.commandId)
  || freeze.expectedVersion !== 0 || freeze.frozen !== true) {
  fail('local-copy-admission golden must read and then freeze the open profile');
}
const admissionFields = ['epoch', 'version', 'frozen', 'drained', 'capacityBlock'];
if (JSON.stringify(types.types?.LocalCopyAdmission?.fields) !== JSON.stringify(admissionFields)) {
  fail('LocalCopyAdmission must declare the optional capacityBlock field after drained');
}
for (const key of ['open', 'freezing', 'drained', 'catalogFull', 'pendingFull']) {
  const state = admission?.[key]?.result;
  const frozen = key === 'freezing' || key === 'drained';
  const capacityBlock = key === 'catalogFull' || key === 'pendingFull' ? key : undefined;
  if (!state?.epoch || state.epoch !== freeze?.epoch || state.version !== (frozen ? 1 : 0)
    || state.frozen !== frozen || state.drained !== (key === 'drained') || state.capacityBlock !== capacityBlock) {
    fail(`local-copy-admission golden has an inconsistent ${key} result`);
  }
}

const updateChunk = readJson('goldens/update-chunk.event.json');
if (!Array.isArray(updateChunk?.params) || updateChunk.params.length !== 2) {
  fail('update-chunk golden params must be a two-element array');
}

// protocol.json's cancel list is the methods commands.json marks as cancellations.
const cancelCommands = new Set(protocol.cancellation?.commands || []);
const schemaCancels = new Set([...schemaMethods].filter((name) => commands.methods[name]?.cancellation === true));
for (const name of setDifference(schemaCancels, cancelCommands)) {
  fail(`protocol.json cancellation.commands is missing ${name}`);
}
for (const name of setDifference(cancelCommands, schemaCancels)) {
  fail(`protocol.json cancellation.commands lists ${name}, which commands.json does not mark as a cancellation`);
}

if (protocol.transport?.maxFrameBytes !== 80 * 1024 * 1024) {
  fail('maxFrameBytes must be 80 MiB');
}

const goldenFiles = existsSync(join(schemaDir, 'goldens'))
  ? readdirSync(join(schemaDir, 'goldens')).filter((name) => name.endsWith('.json'))
  : [];
if (goldenFiles.length < requiredGoldens.length) {
  fail('golden directory is incomplete');
}

if (!process.exitCode) {
  console.log(
    `Checked IPC v1 schema: ${schemaMethods.size} domain methods, ${pilotMethods.size} pilot methods, ${eventCounts.declared} declared events (${eventCounts.required} required), ${requiredGoldens.length} required goldens.`,
  );
}

// Plugin protocol (ipc/schema/plugin/v1): the host methods and SDK version must match both sides.
const pluginProtocolPath = join(repoRoot, 'ipc', 'schema', 'plugin', 'v1', 'protocol.json');
const pluginProtocol = existsSync(pluginProtocolPath)
  ? JSON.parse(readFileSync(pluginProtocolPath, 'utf8'))
  : null;
if (!pluginProtocol) {
  fail('missing ipc/schema/plugin/v1/protocol.json');
} else {
  const hostMethods = Array.isArray(pluginProtocol.hostMethods) ? pluginProtocol.hostMethods : [];
  if (hostMethods.length === 0) {
    fail('plugin protocol hostMethods must be a non-empty array');
  }
  const hostMethodSources = [
    'src-winui/SimpleFile.PluginHost/Backend/PluginHostMethods.cs',
    'crates/sumafile-plugin/src/host.rs',
  ];
  for (const sourcePath of hostMethodSources) {
    const source = readRepo(sourcePath);
    for (const method of hostMethods) {
      // The exact quoted name: "host.progress_begin returned ..." does not count.
      if (!source.includes(`"${method}"`)) {
        fail(`plugin host method ${method} is not a string literal in ${sourcePath}`);
      }
    }
  }
  const sdkVersion = readRepo('src-winui/SimpleFile.PluginSdk/PluginSdk.cs').match(
    /public const string Version\s*=\s*"([^"]+)"/,
  )?.[1];
  if (!sdkVersion) {
    fail('could not find PluginSdk.Version in src-winui/SimpleFile.PluginSdk/PluginSdk.cs');
  } else if (pluginProtocol.sdkVersion !== sdkVersion) {
    fail(`plugin protocol sdkVersion ${pluginProtocol.sdkVersion} does not match PluginSdk.Version ${sdkVersion}`);
  }
  if (pluginProtocol.handshake?.method !== 'plugin.handshake') {
    fail('plugin protocol handshake.method must be plugin.handshake');
  }
  if (pluginProtocol.cancel?.method !== 'cancel') {
    fail('plugin protocol cancel.method must be cancel');
  }

  // The errors table lists exactly the codes the plugin crate sends, read from the simplefile-ipc constants it uses.
  const sentCodes = pluginSentErrorCodes(repoRoot);
  const listedCodes = new Set(Object.keys(pluginProtocol.errors ?? {}));
  for (const code of setDifference(sentCodes, listedCodes)) {
    fail(`plugin protocol errors is missing ${code}, which crates/sumafile-plugin sends`);
  }
  for (const code of setDifference(listedCodes, sentCodes)) {
    fail(`plugin protocol errors lists ${code}, which crates/sumafile-plugin never sends`);
  }

  // Archive engine methods: an object keyed by method name. The service sends every one and
  // the Hello fixture backend serves every one.
  const engineMethodTable = pluginProtocol.archiveEngineMethods;
  const engineMethods =
    engineMethodTable && typeof engineMethodTable === 'object' && !Array.isArray(engineMethodTable)
      ? Object.keys(engineMethodTable)
      : [];
  if (engineMethods.length === 0) {
    fail('plugin protocol archiveEngineMethods must be a non-empty object keyed by method name');
  }
  const deadlines = pluginProtocol.deadlines ?? {};
  for (const method of engineMethods) {
    const entry = engineMethodTable[method];
    if (!entry?.params || typeof entry.params !== 'object') {
      fail(`plugin archive engine method ${method} needs a params object`);
    }
    if (!('result' in (entry ?? {}))) {
      fail(`plugin archive engine method ${method} needs a result`);
    }
    if (!entry?.deadline || !(entry.deadline in deadlines)) {
      fail(`plugin archive engine method ${method} names an unknown deadline ${entry?.deadline}`);
    }
  }
  const engineMethodSources = [
    'crates/simplefile-service/src/plugin_archive/mod.rs',
    'crates/hello-plugin-backend/src/main.rs',
  ];
  for (const sourcePath of engineMethodSources) {
    const source = readRepo(sourcePath);
    for (const method of engineMethods) {
      if (!source.includes(`"${method}"`)) {
        fail(`plugin archive engine method ${method} is not a string literal in ${sourcePath}`);
      }
    }
  }

  // Notifications: archive.progress is produced by the helper crate and consumed by the service.
  const progressNotification = 'archive.progress';
  if (!pluginProtocol.notifications?.[progressNotification]) {
    fail(`plugin protocol notifications must document ${progressNotification}`);
  }
  for (const sourcePath of [
    'crates/sumafile-plugin/src/host.rs',
    'crates/simplefile-service/src/plugin_archive/connection.rs',
  ]) {
    if (!readRepo(sourcePath).includes(`"${progressNotification}"`)) {
      fail(`plugin notification ${progressNotification} is not a string literal in ${sourcePath}`);
    }
  }

  // The cancelled message is matched by exact text on every side.
  const cancelledMessage = pluginProtocol.cancel?.cancelledMessage;
  if (typeof cancelledMessage !== 'string' || cancelledMessage.length === 0) {
    fail('plugin protocol cancel.cancelledMessage must be a non-empty string');
  } else {
    const cancelledMessageSources = [
      'crates/simplefile-core/src/archive/engine.rs',
      'crates/sumafile-plugin/src/lib.rs',
      'src-winui/SimpleFile.Core/FileOperationService.cs',
    ];
    for (const sourcePath of cancelledMessageSources) {
      if (!readRepo(sourcePath).includes(`"${cancelledMessage}"`)) {
        fail(`plugin cancel.cancelledMessage "${cancelledMessage}" is not a string literal in ${sourcePath}`);
      }
    }
  }

  // SDK version constants on both Rust sides.
  const rustSdkVersions = [
    ['crates/sumafile-plugin/src/lib.rs', /pub const SDK_VERSION: &str = "([^"]+)"/, 'SDK_VERSION'],
    [
      'crates/simplefile-service/src/plugin_archive/mod.rs',
      /pub const PLUGIN_SDK_VERSION: &str = "([^"]+)"/,
      'PLUGIN_SDK_VERSION',
    ],
  ];
  for (const [sourcePath, pattern, name] of rustSdkVersions) {
    const version = readRepo(sourcePath).match(pattern)?.[1];
    if (!version) {
      fail(`could not find ${name} in ${sourcePath}`);
    } else if (version !== pluginProtocol.sdkVersion) {
      fail(`${name} ${version} in ${sourcePath} does not match plugin protocol sdkVersion ${pluginProtocol.sdkVersion}`);
    }
  }

  if (!process.exitCode) {
    console.log(
      `Checked plugin protocol v1: ${hostMethods.length} host methods, ${engineMethods.length} archive engine methods, SDK ${pluginProtocol.sdkVersion}.`,
    );
  }
}
