// Links in the app: source pins for SimpleFile.App code, which is not compiled on Linux.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const app = 'src-winui/SimpleFile.App';
const read = (path) => readFileSync(path, 'utf8');
const method = (source, declaration) => {
  const at = source.indexOf(declaration);
  assert.ok(at >= 0, `missing ${declaration}`);
  const indent = source.slice(source.lastIndexOf('\n', at) + 1, at).match(/^\s*/u)[0];
  const end = source.indexOf(`\n${indent}}`, at);
  assert.ok(end > at, `no end of ${declaration}`);
  return source.slice(at, end);
};

test('a row whose link changes is drawn again', () => {
  const chrome = read(`${app}/MainWindow.Chrome.cs`);
  const same = chrome.slice(chrome.indexOf('private static bool SameFileRow('), chrome.indexOf('private static bool SameDriveRow('));
  for (const property of ['LinkKind', 'LinkState', 'LinkText', 'LinkBadge']) {
    assert.match(same, new RegExp(`left\\.${property} == right\\.${property}`, 'u'), `SameFileRow compares ${property}`);
  }
});

test('a row carries its link and shows it in the Link column', () => {
  const rows = read(`${app}/ExplorerRows.cs`);
  const from = method(rows, 'public static FileRow From(');
  assert.match(from, /LinkKind = entry\.LinkKind/u);
  assert.match(from, /LinkState = entry\.LinkState/u);
  assert.match(from, /LinkText = LinkPresentation\.ColumnText\(entry\)/u);
  assert.match(from, /LinkBadge = LinkPresentation\.BadgeGlyph\(entry\)/u);
  assert.match(rows, /"symlink" => LinkText/u);
});

test('every layout puts the link badge over its icon', () => {
  const view = read(`${app}/FileRowView.xaml.cs`);
  // Each layout registers the icon's actual parent and column. The badge
  // is created only when a linked row first occupies that container.
  const layouts = view.split('_iconImage = CreateIcon(iconSize);').slice(1);
  assert.ok(layouts.length >= 5, String(layouts.length) + ' icon layouts');
  for (const layout of layouts) {
    const column = /Grid\.SetColumn\(_iconImage, (\d+)\)/u.exec(layout)?.[1] ?? '0';
    const host = /(\w+)\.Children\.Add\(_iconImage\)/u.exec(layout)?.[1];
    assert.ok(host, 'the icon was added to its host');
    assert.ok(layout.includes('SetIconHost(' + host + ', ' + column + ');'), 'badge must use the same host and column');
  }
  const apply = method(view, 'private void ApplyLinkBadge(');
  assert.match(apply, /if \(_linkBadge is null\)[^]*Grid\.SetColumn\(_linkBadge, _iconColumn\);\s+_iconHost\.Children\.Add\(_linkBadge\);/u);
  assert.match(apply, /_linkBadge\.Visibility = Visibility\.Collapsed;/u);
  assert.match(apply, /_linkBadge\.Visibility = Visibility\.Visible;/u);
  assert.match(method(view, 'private void ApplyRow('), /ApplyLinkBadge\(Row\)/u);
});

test('Paste as items are routed with their destination, and through the palette', () => {
  const commands = read(`${app}/MainWindow.Commands.cs`);
  const run = method(commands, 'private async Task RunContextCommandAsync(');
  assert.match(run, /PasteAsKind\(id\) is \{ \} linkKind && !string\.IsNullOrWhiteSpace\(commandParameter\)/u);
  assert.match(run, /PasteAsLinksFromClipboard\(linkKind, commandParameter\)/u);
  for (const id of ['ctx-paste-as-hard-link', 'ctx-paste-as-symbolic-link', 'ctx-paste-as-junction']) {
    assert.match(method(commands, 'private static string? PasteAsKind('), new RegExp(`"${id}" =>`, 'u'));
  }
  const routing = read(`${app}/MainWindow.CommandRouting.cs`);
  for (const [id, kind] of [['paste-as-hard-link', 'hard'], ['paste-as-symbolic-link', 'symbolic'], ['paste-as-junction', 'junction']]) {
    assert.match(routing, new RegExp(`\\["${id}"\\] = \\(\\) => PasteAsLinksFromClipboard\\("${kind}"\\)`, 'u'));
  }
});

test('a menu item with a reason is dimmed, keeps its tooltip, and says why when clicked', () => {
  const create = method(read(`${app}/MainWindow.Commands.cs`), 'private MenuFlyoutItemBase CreateMenuEntry(');
  assert.match(create, /entry\.UnavailableReason is \{ \} reason/u);
  assert.match(create, /item\.Opacity = 0\.45;/u);
  assert.match(create, /ToolTipService\.SetToolTip\(item, reason\);/u);
  assert.match(create, /item\.Click \+= \(_, _\) => SetStatusText\(reason\);/u);
});

test('Paste as leaves the clipboard, asks about a taken name without Replace, and Paste still checks its stamp', () => {
  const ops = read(`${app}/MainWindow.FileOperations.cs`);
  const pasteAs = method(ops, 'private async Task PasteAsLinksFromClipboard(');
  assert.doesNotMatch(pasteAs, /clipboard\.Clear\(\)/u);
  assert.match(pasteAs, /allowReplace: false/u);
  assert.match(pasteAs, /links: true/u);
  // A failed probe is distinct from a free name. A mounted drive can also block.
  assert.match(pasteAs, /await PathProbe\.Shared\.RunAsync\(destination, token =>/u);
  assert.match(pasteAs, /TransferConflictComparisonLoader\.AvailableName\(name, candidate =>/u);
  assert.match(pasteAs, /taken\.Contains\(proposed\) \? PathExistence\.Exists : NativePath\.Existence\(proposed\)/u);
  assert.match(pasteAs, /if \(other\.Length == 0\)\s+\{\s*notMade\.Add\(.+\);\s*continue;/u);
  assert.match(pasteAs, /_workspace\.CreateLinksAsync\(/u);
  assert.match(method(ops, 'private async Task PasteFromClipboard('), /clipboard\.Stamp == stamp/u);
  const copy = method(ops, 'private async Task CopyToClipboard(');
  assert.equal(copy.match(/\bActiveSelectedRows\b/gu)?.length, 1, 'capture the same selection for paths and folder flags');
  assert.match(copy, /var rows = ActiveSelectedRows;/u);
  assert.match(copy, /var folders = rows\.Select\(row => row\.IsDir\)\.ToArray\(\);/u);
  assert.match(copy, /SetCopy\(rows\.Select\(row => row\.Path\)\.ToArray\(\), folders: folders\)/u);
  assert.match(copy, /ExportClipboardAsync\(workspace, folders,/u);
  assert.match(method(read(`${app}/ConflictDialog.xaml.cs`), 'public void SetConflict(TransferConflictPromptContext context)'), /CloseButtonText = context\.Links \? "Stop" : "Stop transfer";/u);
});

test('the Create link dialog is a ContentDialog shown through DialogHost, and New > Link opens it', () => {
  const dialogs = read(`${app}/FileOperationDialogService.cs`);
  const prompt = method(dialogs, 'public async Task PromptAndCreateLinkAsync(');
  assert.match(prompt, /Title = "Create link",/u);
  assert.match(prompt, /CloseButtonText = "Cancel",/u);
  assert.match(prompt, /await DialogHost\.ShowAsync\(dialog\)/u);
  assert.match(prompt, /LinkDialogRules\.Check\(/u);
  assert.match(prompt, /dialog\.IsPrimaryButtonEnabled = check\.CanCreate;/u);
  assert.match(prompt, /workspace\.CreateLinksAsync\(/u);
  const run = method(read(`${app}/MainWindow.Commands.cs`), 'private async Task RunContextCommandAsync(');
  assert.ok(run.indexOf('id == "new:link"') >= 0 && run.indexOf('id == "new:link"') < run.indexOf('id.StartsWith("new:"'), 'new:link is routed before the new-item templates');
  assert.match(read(`${app}/MainWindow.CommandRouting.cs`), /\["create-link"\] = PromptAndCreateLink,/u);
});

test('the links smoke scenario runs, and the verification document describes it', () => {
  const smoke = read(`${app}/UiSmoke/UiSmokeDriver.cs`);
  assert.match(smoke, /await CheckpointAsync\("links"\);\s*await SmokeLinksAsync\(workspace, root, results\);/u);
  const scenario = read(`${app}/UiSmoke/UiSmokeDriver.Links.cs`);
  assert.match(scenario, /^#if DEBUG/u);
  assert.match(scenario, /scenario = "links"/u);
  assert.match(scenario, /SmokeOpenDialogAsync\(_window\.Content\.XamlRoot!, "Create link"\)/u);
  assert.match(scenario, /SmokeOpenDialogAsync\(_window\.Content\.XamlRoot!, "1 link was not made"\)/u);
  assert.match(scenario, /PasteAsLinksFromClipboard\("hard", into\)/u);
  assert.match(scenario, /PasteAsLinksFromClipboard\("junction", into\)/u);
  assert.match(scenario, /workspace\.GoToLinkTargetAsync\(/u);
  assert.match(scenario, /Undo\.UndoAsync\(/u);
  assert.match(scenario, /SmokeCaptureAsync\(_layout\.RootGrid, Path\.Combine\(root, "links-polish\.png"\)\)/u);
  assert.match(scenario, /finally[\s\S]*Directory\.Delete\(junction\)/u, 'no junction is left in the run folder');
  const doc = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(doc, /`compare-to-pane`, `links`, `unpack-folders`/u);
  assert.match(doc, /\(the `links` scenario\)/u);
});

test('the Create link dialog follows the target with the name until the name is edited, whatever the order of events', () => {
  const prompt = method(read(`${app}/FileOperationDialogService.cs`), 'public async Task PromptAndCreateLinkAsync(');
  // TextChanged is raised after the text changed, so a flag set around the assignment is already cleared by then.
  assert.match(prompt, /autoName = nameBox\.Text == suggestedName;/u);
  assert.match(prompt, /relativeChosen \|= relativeBox\.SelectedIndex != suggestedRelative;/u);
  assert.doesNotMatch(prompt, /if \(!updating\)/u);
});

test('Paste as refuses a link inside the folder it points to, as Paste refuses to paste a folder into itself', () => {
  const pasteAs = method(read(`${app}/MainWindow.FileOperations.cs`), 'private async Task PasteAsLinksFromClipboard(');
  assert.match(pasteAs, /LinkPaste\.Plan\(/u);
  assert.match(pasteAs, /link\.Refusal is not null/u);
});
