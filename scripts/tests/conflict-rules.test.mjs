import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// A conflict can be answered with a rule: replace when the copied file is newer, or when the files differ. The
// file service settles a rule file by file; the prompt offers both; the UI smoke shows the prompt and sends a rule
// through the real service.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the service, the schema and the app name the rules alike', () => {
  const actions = JSON.parse(read('ipc/schema/v1/types.json')).enums.ConflictAction;
  for (const name of ['replace-older', 'replace-different']) {
    assert.ok(actions.includes(name), name);
  }
  const service = read('crates/simplefile-service/src/progress/parallel.rs');
  assert.match(service, /"replace-older" \| "replace_older" => Self::ReplaceOlder/u);
  assert.match(service, /"replace-different" \| "replace_different" => Self::ReplaceDifferent/u);
  const app = read('src-winui/SimpleFile.Core/TransferConflictActions.cs');
  assert.match(app, /ReplaceOlder = "replace-older"/u);
  assert.match(app, /ReplaceDifferent = "replace-different"/u);
});

test('a rule that reaches a file unsettled replaces nothing', () => {
  // The rule is settled into Replace or Skip before a file is copied. Should one not be, it is never read as
  // Replace: the arm it shares is Skip's.
  const execute = read('crates/simplefile-service/src/progress/execute.rs');
  assert.match(
    execute,
    /ConflictAction::Skip \| ConflictAction::ReplaceOlder \| ConflictAction::ReplaceDifferent => \{\s+if path_exists_no_follow\(dst\) \{\s+Ok\(None\)/u,
  );
});

test('the UI smoke shows the two choices and sends a rule through the service', () => {
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Polish.cs');
  assert.match(smoke, /"ReplaceIfNewerChoice", "ReplaceIfDifferentChoice"/u);
  assert.match(smoke, /ConflictResolution\.ReplaceIfNewer/u);
  assert.match(smoke, /CopyAsync\(\[newerIncoming, olderIncoming\], existingFolder, TransferConflictActions\.ReplaceOlder\)/u);
});

test('the guide says what each rule does', () => {
  const guide = read('docs/TRANSFER_TUNING.md');
  assert.match(guide, /\*\*Replace if the copied file is newer\.\*\*/u);
  assert.match(guide, /\*\*Replace if the files are different\.\*\*/u);
  assert.match(guide, /two seconds/u);
});
