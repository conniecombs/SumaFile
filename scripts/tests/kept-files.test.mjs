import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// A large file that stops is kept to be continued (crates/sumafile-transfer/src/resume.rs). The app learns of kept
// files in two places, the outcome of a pass and the answer at start, and deletes them with one request. These are
// the places that have to agree on the names: the schema, the service and the generated client.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');
const json = relative => JSON.parse(read(relative));

test('the schema has the request that deletes kept files, and what it answers', () => {
  const { methods } = json('ipc/schema/v1/commands.json');
  assert.deepEqual(methods.discard_kept_files.params, { destinations: 'string[]' });
  assert.equal(methods.discard_kept_files.result, 'KeptFilesDiscarded');
  const { types } = json('ipc/schema/v1/types.json');
  assert.deepEqual(types.KeptFilesDiscarded.fields, ['files', 'bytes']);
});

test('the outcome of a pass and the answer at start name kept files', () => {
  const { types } = json('ipc/schema/v1/types.json');
  assert.ok(types.TransferBatchOutcome.fields.includes('kept_files'));
  assert.deepEqual(types.TransferKept.fields, ['source', 'destination', 'bytes']);
  assert.deepEqual(types.ResumableTransfer.fields, [
    'operation',
    'destination',
    'items',
    'keptFiles',
    'keptBytes',
    'ended',
  ]);
});

test('the service handles the request and the client can send it', () => {
  const handlers = read('crates/simplefile-service/src/dispatch/handlers.rs');
  assert.match(handlers, /METHOD_DISCARD_KEPT_FILES =>/u);
  // Deleted through the transfer crate, which leaves alone what a running pass holds and what may be the only copy.
  assert.match(read('crates/simplefile-service/src/interrupted_transfers.rs'), /journal::discard_kept\(/u);
  const client = read('src-winui/SimpleFile.Ipc/NamedPipeJsonClient.Generated.cs');
  assert.match(
    client,
    /Task<KeptFilesDiscarded> DiscardKeptFilesAsync\(IReadOnlyList<string> destinations, CancellationToken ct = default\)/u,
  );
  assert.match(read('src-winui/SimpleFile.Ipc/ISimpleFileIpc.cs'), /Task<KeptFilesDiscarded> DiscardKeptFilesAsync\(/u);
});
