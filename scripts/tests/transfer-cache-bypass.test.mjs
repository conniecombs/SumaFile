import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// "Bypass the Windows cache for large files" is one stored field, read by the file service and written by the
// options dialog. The engine and the dialog have their own tests; these hold the name, the default and the size
// together across the two languages and the guide.
const root = fileURLToPath(new URL('../..', import.meta.url));
// Windows checks text files out with CRLF line endings; the patterns below are written with \n.
const read = relative => readFileSync(path.join(root, relative), 'utf8').replace(/\r\n/gu, '\n');

test('the field has one name and is off on both sides', () => {
  const policy = read('crates/sumafile-transfer/src/policy.rs');
  assert.match(policy, /#\[serde\(default, rename_all = "camelCase"\)\]\npub struct Policy \{/u);
  assert.match(policy, /pub direct_io: bool,/u);
  assert.match(policy, /direct_io: false,/u);
  const app = read('src-winui/SimpleFile.Core/TransferPolicy.cs');
  assert.match(app, /\[JsonPropertyName\("directIo"\)\]\s+public bool DirectIo \{ get; init; \}\n/u, 'no initial value: off');
});

test('the size the dialog and the guide name is the size the engine copies from', () => {
  const engine = read('crates/simplefile-service/src/progress/execute.rs');
  assert.match(engine, /const PAST_THE_CACHE_FROM: u64 = 64 \* 1024 \* 1024;/u);
  assert.match(read('src-winui/SimpleFile.App/TransferOptionsDialog.cs'), /A file of 64 MiB or more is read and written without the Windows cache/u);
  const guide = read('docs/TRANSFER_TUNING.md');
  assert.match(guide, /\| Bypass the Windows cache for large files \| Off \| \| A file of 64 MiB or more/u);
  assert.match(guide, /### Large files past the Windows cache/u);
  assert.match(guide, /`flushOnClose`, `directIo`,/u, 'in the list of stored fields');
});

test('a drive that refuses is copied to the ordinary way, and the guide says so', () => {
  const engine = read('crates/simplefile-service/src/progress/execute.rs');
  // The copy past the cache answers "not taken" instead of failing the file.
  assert.match(engine, /fn copy_file_past_the_cache\([\s\S]*?\) -> Result<Option<u64>, Failure>/u);
  assert.match(engine, /let copied = if let Some\(copied\) = past_the_cache \{\s+copied\s+\} else if multistream_eligible \{/u);
  assert.match(read('docs/TRANSFER_TUNING.md'), /gets the ordinary copy/u);
});
