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
  assert.ok(remove.indexOf('var paths = await stillAsScanned();') < remove.indexOf('workspace.DeleteEachAsync(paths, token)'));
  assert.ok(remove.indexOf('workspace.DeleteEachAsync(paths, token)') > 0, 'F71: deleted with one refresh');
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

test('F07: Undo says why it has nothing for a transfer that could replace files, and the guide says it too', () => {
  const transfer = read(`${app}/MainWindow.Transfer.cs`);
  assert.match(transfer, /"Nothing to undo: a transfer that was allowed to replace files is not recorded for Undo"/u);
  assert.doesNotMatch(transfer, /replaced files can't be restored/u, 'nothing need have been replaced');
  const guide = read('docs/TRANSFER_GUIDE.md');
  assert.match(guide, /A transfer that was allowed to replace files records nothing for Undo, also\s+not the files it only added/u);
});

test('F57, F64: an import and its undo ask before unsaved changes go, and the Undo button comes back after a failure', () => {
  const pages = read(`${app}/SettingsWindow.Pages.cs`);
  const importing = method(pages, 'private async void OnImportSettingsClicked(');
  assert.ok(importing.indexOf('MayReplaceUnsavedChangesAsync("Import settings"') < importing.indexOf('new FileOpenPicker'), 'asked before a file is picked');
  const undoing = method(pages, 'private async void OnUndoImportClicked(');
  assert.ok(undoing.indexOf('MayReplaceUnsavedChangesAsync("Undo last import"') < undoing.indexOf('await undo()'), 'asked before anything is undone');
  assert.match(undoing, /if \(undone\)\s+\{[^}]*await ShowSettingsAgainAsync\(\);/u, 'the pages are filled again only when something was undone');
  assert.match(undoing, /finally\s+\{[\s\S]*await RefreshUndoImportAsync\(fileOps\);/u, 'the button is set again whatever happened');
  const asking = method(pages, 'private async Task<bool> MayReplaceUnsavedChangesAsync(');
  assert.match(asking, /if \(!HasUnsavedChanges\)\s+\{\s+return true;/u);
  assert.match(asking, /DefaultButton = ContentDialogButton\.Close/u);
  assert.match(read(`${app}/SettingsWindow.xaml`), /you are asked first/u);
});

test('F44: Paste settles its destination before it waits for the clipboard', () => {
  const paste = method(read(`${app}/MainWindow.FileOperations.cs`), 'private async Task PasteFromClipboard(');
  const destination = paste.indexOf('var destination = destinationOverride ?? _workspace.Active.Path;');
  assert.ok(destination >= 0, 'the destination is read');
  assert.ok(destination < paste.indexOf('await '), 'before the first await');
});

test('F58: a change of the previewed file loads the preview again, once the file is left alone', () => {
  const window = read(`${app}/MainWindow.xaml.cs`);
  assert.match(
    window,
    /string\.Equals\(change\.Path, _previewPresenter\.CurrentPath, StringComparison\.OrdinalIgnoreCase\)\)\s+\{\s+_previewPresenter\.ReloadIfChanged\(\);\s+return;/u,
  );
  const presenter = read(`${app}/PreviewPresenter.cs`);
  const reload = method(presenter, 'private async Task ReloadWhenQuietAsync(');
  assert.match(reload, /await Task\.Delay\(PreviewReload\.QuietFor, cancellationToken\);/u);
  assert.match(reload, /PreviewReload\.Needed\(_previewStamp, now\)/u, 'only a file that is another one by size or time');
  assert.ok(reload.indexOf('PreviewReload.Needed(') < reload.indexOf('Queue(row);'), 'decided before it is queued');
  // The stamp is of the file as it was loaded, read off the UI thread.
  assert.match(method(presenter, 'public void Queue(FileRow row)'), /_ = RememberStampAsync\(row\.Path\);/u);
});

test('F36: an open takes its place among the opens of its view before its task is spawned', () => {
  const jobs = read('crates/simplefile-service/src/session/listing_jobs.rs');
  const spawn = method(jobs, 'pub(super) fn spawn_open_listing_view(');
  const ticket = spawn.indexOf('context.views.begin_open(&params.view_id)');
  assert.ok(ticket >= 0, 'the ticket is taken in the function the session loop calls');
  assert.ok(ticket < spawn.indexOf('tokio::spawn('), 'before the task is spawned');
  assert.doesNotMatch(method(jobs, 'async fn open_listing_view('), /begin_open\(/u, 'and not inside the task');
});

test('F70: a streamed batch of search results adds rows for the new results only', () => {
  const apply = method(read(`${app}/MainWindow.Search.cs`), 'private void ApplySearchRows(');
  // The rows shown are the results' first rows: told by the first row in full and the rest by their paths.
  assert.match(apply, /SameFileRow\(rows\[0\], SearchRowFrom\(results\[0\], pane\)\)/u);
  assert.match(apply, /string\.Equals\(rows\[index\]\.Path, results\[index\]\.Path, StringComparison\.Ordinal\)/u);
  assert.match(apply, /for \(var index = rows\.Count; index < results\.Count; index\+\+\)\s+\{\s+rows\.Add\(SearchRowFrom\(results\[index\], pane\)\);/u);
  // Anything else (another order, another search, fewer results) is built whole, as before.
  assert.match(apply, /ReplaceIfChanged\(\s+rows,\s+results\.Select\(result => SearchRowFrom\(result, pane\)\)\.ToList\(\),\s+SameFileRow\);/u);
});

test('F79: no shortcut reaches the window behind the open command palette, and Tab stays in it', () => {
  const shortcuts = read(`${app}/MainWindow.Shortcuts.cs`);
  const guard = method(shortcuts, 'private bool CanRunShortcutNow(');
  assert.match(guard, /if \(DialogHost\.IsDialogOpen \|\| _commandPaletteOpen\)\s+\{\s+return false;/u);
  // Ctrl+1..9 have a handler of their own.
  assert.match(shortcuts, /Tabs do not change behind an open dialog[^\n]*\n(?:\s*\/\/[^\n]*\n)*\s+if \(DialogHost\.IsDialogOpen \|\| _commandPaletteOpen\)\s+\{\s+return;/u);
  const xaml = read(`${app}/MainWindow.xaml`);
  const overlay = xaml.slice(xaml.indexOf('x:Name="CommandPaletteOverlay"'), xaml.indexOf('x:Name="CommandPaletteInput"'));
  assert.match(overlay, /TabFocusNavigation="Cycle"/u);
});

test('F82: with the preview shown as a rail, the toolbar button says what a click does', () => {
  const apply = method(read(`${app}/MainWindow.Commands.cs`), 'private void ApplyPreviewVisibility(');
  assert.match(
    apply,
    /SetToggleChromeState\(\s*PreviewToggleButton,\s*visible && !collapsed,\s*"Hide preview pane",\s*visible && collapsed \? "Hide preview rail" : "Show preview pane"\);/u,
  );
});

test('F83: a sidebar section button is named for what a click does now', () => {
  const chrome = read(`${app}/MainWindow.Chrome.cs`);
  const glyph = method(chrome, 'private static void SetExpandGlyph(');
  assert.match(glyph, /AutomationProperties\.SetName\(button, \(collapsed \? "Expand " : "Collapse "\) \+ section\);/u);
  const sources = [read(`${app}/MainWindow.FileListEvents.cs`), read(`${app}/MainWindow.xaml.cs`)].join('\n');
  for (const [button, section] of [['QuickAccessCollapseButton', 'Quick access'], ['MyPcCollapseButton', 'This PC'], ['TagsCollapseButton', 'Labels']]) {
    const calls = sources.match(new RegExp(`SetExpandGlyph\\(${button}, _\\w+, "${section}"\\);`, 'gu')) ?? [];
    assert.equal(calls.length, 2, `${button} is named on toggle and on load`);
  }
});

test('F81: the Settings window cannot be made smaller than its content', () => {
  const chrome = read(`${app}/SecondaryWindowChrome.cs`);
  const minimum = method(chrome, 'public static void ApplyMinimum(');
  assert.match(minimum, /WindowMinimum\.Fit\(/u);
  assert.match(minimum, /presenter\.PreferredMinimumWidth = fitted\.WindowWidth;/u);
  assert.match(minimum, /presenter\.PreferredMinimumHeight = fitted\.WindowHeight;/u);
  // On a display smaller than the content's minimum the content is told what it has.
  assert.match(minimum, /root\.MinWidth = fitted\.ContentWidth;\s+root\.MinHeight = fitted\.ContentHeight;/u);
  const settings = read(`${app}/SettingsWindow.xaml.cs`);
  assert.match(settings, /SecondaryWindowChrome\.Apply\(this, "Settings", 1120, 760\);\s+(?:\/\/[^\n]*\n\s+)*SecondaryWindowChrome\.ApplyMinimum\(this, 920, 640\);/u);
  // The same numbers as the root's minimum in the markup.
  assert.match(read(`${app}/SettingsWindow.xaml`), /<Grid\s+MinWidth="920"\s+MinHeight="640"/u);
});

test('F84: the Advanced Rename divider moves and resets from the keyboard', () => {
  const dialog = read(`${app}/AdvancedRenameDialog.xaml.cs`);
  for (const key of ['VirtualKey.Left', 'VirtualKey.Right', 'VirtualKey.Number0']) {
    assert.match(
      dialog,
      new RegExp(`SecondaryWindowChrome\\.AddAccelerator\\(\\s*this,\\s*${key.replace('.', '\\.')},\\s*VirtualKeyModifiers\\.Control \\| VirtualKeyModifiers\\.Menu,`, 'u'),
      key,
    );
  }
  // Through the same clamped setter the pointer uses, and said where a screen reader finds it.
  assert.match(method(dialog, 'private void MoveOptionsPaneBy('), /SetOptionsPaneWidth\(/u);
  assert.match(dialog, /AutomationProperties\.SetHelpText\(\s*RenamePaneDivider,/u);
});
