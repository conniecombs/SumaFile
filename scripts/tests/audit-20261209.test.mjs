// The fixes to the audit of 2026-12-09 that are in the Windows-only app, which is not compiled or run outside
// Windows: each is pinned here by reading its source. The fixes in the shared code and in the file service have
// tests of their own, beside the code.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = relative => readFileSync(join(root, relative), 'utf8');
const app = 'src-winui/SimpleFile.App';
// The body of a method, from its declaration to the line that closes it at the declaration's indent.
const method = (source, declaration) => {
  const at = source.indexOf(declaration);
  assert.ok(at >= 0, `the source has ${declaration}`);
  const indent = source.slice(source.lastIndexOf('\n', at) + 1, at).match(/^\s*/u)[0];
  const end = source.indexOf(`\n${indent}}`, at);
  assert.ok(end > at, `${declaration} has an end`);
  return source.slice(at, end);
};

test('F11: duplicate groups are checked again after every confirmation, and only what passes is acted on', () => {
  const service = read(`${app}/FileOperationDialogService.cs`);
  const act = method(service, 'private async Task ActOnDuplicatesAsync(');
  assert.match(act, /var passed = await CheckDuplicatesAsync\(groups, fileOps, token\);/u, 'before the confirmation');
  assert.match(act, /async Task<string\[\]> StillAsScannedAsync\(\)\s+\{\s+var still = await CheckDuplicatesAsync\(passed, fileOps, token\);/u);
  // Move: after the folder was picked. Recycle: after the confirmation. Delete: handed to the dialog's method.
  assert.match(act, /await _pickFolderAsync\(null\) is \{ Length: > 0 \} destination\s+&& await StillAsScannedAsync\(\) is \{ Length: > 0 \} toMove/u);
  assert.ok(act.indexOf('ConfirmRecycleAsync(') < act.indexOf('var trash = await StillAsScannedAsync();'), 'recycle');
  const remove = method(service, 'private async Task DeleteDuplicatesPermanentlyAsync(');
  assert.ok(remove.indexOf('DialogHost.ShowAsync(confirm)') < remove.indexOf('var paths = await stillAsScanned();'), 'delete');
  assert.ok(remove.indexOf('var paths = await stillAsScanned();') < remove.indexOf('workspace.DeleteSelectedAsync(path, token)'));
  const check = method(service, 'private async Task<List<DuplicateGroupToCheck>> CheckDuplicatesAsync(');
  assert.match(check, /DuplicateResults\.Passing\(groups, checks\)/u);
});

test('F10: a hard link is asked for with the whole group, which the file service checks itself', () => {
  const service = read(`${app}/FileOperationDialogService.cs`);
  assert.match(service, /await fileOps\.DuplicateHardLinkAsync\(group, token\);/u);
  assert.doesNotMatch(service, /group\.Keep\[0\]\.Path/u, 'never the first kept copy, whatever became of it');
  assert.match(read('ipc/schema/v1/commands.json'), /"duplicate_hard_link": \{\s+"params": \{ "group": "DuplicateGroupToCheck" \}/u);
});

test('F18: files inside an archive are never said to go to the Recycle Bin', () => {
  const service = read(`${app}/FileOperationDialogService.cs`);
  const trash = method(service, 'public async Task TrashSelectedAsync()');
  const routed = trash.indexOf('await DeleteArchiveMembersAsync(workspace, paths);');
  assert.ok(routed >= 0, 'a selection inside an archive has its own question');
  assert.ok(routed < trash.indexOf('ConfirmRecycleAsync(paths)'), 'before the Recycle Bin is named');
  const members = method(service, 'private async Task DeleteArchiveMembersAsync(');
  assert.match(members, /DefaultButton = ContentDialogButton\.Close/u, 'Cancel is the default');
  assert.match(members, /do not go to the Recycle Bin/u);
  assert.match(members, /cannot be undone/u);
  assert.doesNotMatch(members, /Settings\.ConfirmDelete/u, 'asked whatever "Ask before moving to Recycle Bin" is set to');
});
