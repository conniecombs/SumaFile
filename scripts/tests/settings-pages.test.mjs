// The Settings pages for transfers, the settings file and diagnostics, and the choices for file lists: the page,
// the code that fills and saves it, the smoke that shows it and the documents that describe it name the same things.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = relative => readFileSync(join(root, relative), 'utf8');
const app = 'src-winui/SimpleFile.App';
const core = 'src-winui/SimpleFile.Core';
const xaml = read(`${app}/SettingsWindow.xaml`);
const pages = read(`${app}/SettingsWindow.Pages.cs`);
const state = read(`${app}/SettingsWindow.SettingsState.cs`);
const window = read(`${app}/SettingsWindow.xaml.cs`);
const all = (text, pattern) => [...text.matchAll(pattern)].map(match => match[1]);

test('every page of Settings is in the menu, can be shown, hidden and searched', () => {
  const tags = all(xaml, /<NavigationViewItem (?:x:Name="\w+" )?Content="[^"]+" Tag="([^"]+)" \/>/gu)
    .map(tag => tag.replaceAll('&amp;', '&'));
  assert.deepEqual(tags, [
    'Appearance', 'Navigation', 'Behavior', 'Transfers', 'Storage & Cache', 'Shortcuts', 'Toolbar', 'Context menus', 'Tools',
    'Plugins', 'Backup', 'Diagnostics', 'Updates', 'About',
  ]);
  const shown = all(window, /case "([^"]+)":\s+(?:\w+Panel\.Visibility = Visibility\.Visible|StoragePanel|PluginsPanel)/gu);
  const searched = all(window, /yield return \("([^"]+)", \w+Panel\);/gu);
  const hidden = all(window.slice(window.indexOf('private void HideCategoryPanels()')), /(\w+Panel)\.Visibility = Visibility\.Collapsed;/gu);
  assert.deepEqual([...shown].sort(), [...tags].sort(), 'ShowCategory has a case for each page');
  assert.deepEqual([...searched].sort(), [...tags].sort(), 'the search looks through each page');
  assert.equal(hidden.length, tags.length, 'each page is hidden before another is shown');
  for (const panel of hidden) assert.ok(xaml.includes(`x:Name="${panel}"`), panel);
});

test('the Transfers page shows the form of the Transfer defaults dialog and saves with Save', () => {
  const dialog = read(`${app}/TransferOptionsDialog.cs`);
  assert.match(dialog, /internal sealed class TransferOptionsForm/u);
  assert.match(dialog, /form = new TransferOptionsForm\(policy, backend, forOneTask: operation is not null, copyTask: operation\?\.Move == false\);/u);
  assert.match(pages, /_transferForm = new TransferOptionsForm\(policy, _fileOps, forOneTask: false\);/u);
  assert.match(pages, /TransferOptionsHost\.Children\.Add\(_transferForm\.Content\);/u);
  // What Save writes is what differs from the saved defaults, not from what the form was last filled with: a
  // page that was reset is a change. Only those fields are written, over the defaults as they are stored then;
  // a page that was reset is written whole.
  assert.match(pages, /form\.Read\(\) is var now && now != loaded/u);
  assert.match(pages, /await TransferPolicyStore\.SaveChangesAsync\(backend, loaded, policy, cancellationToken\)/u);
  assert.match(pages, /await TransferPolicyStore\.SaveAsync\(backend, reset\.Read\(\), cancellationToken\)/u);
  assert.match(state, /\|\| HasUnsavedOwnSettings;/u, 'a change on the page asks before the window closes');
  const service = read(`${app}/FileOperationDialogService.cs`);
  assert.match(service, /await settingsWindow\.SaveOwnSettingsAsync\(ops, CancellationToken\.None\);/u);
  assert.doesNotMatch(xaml, /Open transfer options/u);
  assert.doesNotMatch(dialog, /ShowDefaultsAsync/u);
});

test('the choices for file lists are on their pages, saved, read back and put back by Reset this page', () => {
  const settings = read(`${core}/UiSettings.cs`);
  const store = read(`${core}/WorkspaceSettingsStore.cs`);
  const controls = {
    SingleClickOpenSwitch: ['SingleClickOpen', 'Behavior'],
    NaturalSortSwitch: ['NaturalSort', 'Behavior'],
    SizeFormatComboBox: ['SizeFormat', 'Appearance'],
    DateFormatComboBox: ['DateFormat', 'Appearance'],
  };
  for (const [control, [property, page]] of Object.entries(controls)) {
    const panel = xaml.slice(xaml.indexOf(`x:Name="${page}Panel"`));
    const end = panel.indexOf('<StackPanel x:Name="', 20) > 0 ? panel.search(/\n {16}<StackPanel x:Name="\w+Panel"/u) : panel.length;
    assert.ok(panel.slice(0, end).includes(`x:Name="${control}"`), `${control} is on the ${page} page`);
    assert.match(state, new RegExp(`settings\\.${property} = `, 'u'), `ApplyTo writes ${property}`);
    const applied = state.slice(state.indexOf(`case "${page}":`), state.indexOf('break;', state.indexOf(`case "${page}":`)));
    assert.ok(applied.includes(control), `the ${page} page fills ${control}`);
    const reset = settings.slice(settings.indexOf(`case "${page}":`), settings.indexOf('return true;', settings.indexOf(`case "${page}":`)));
    assert.ok(reset.includes(`settings.${property} = defaults.${property};`), `resetting ${page} puts ${property} back`);
    assert.match(store, new RegExp(`UiSettings\\.${property}Key, settings\\.${property}`, 'u'), `${property} is saved`);
    assert.match(store, new RegExp(`settings\\.${property} = `, 'u'), `${property} is loaded`);
  }
  // The choices of the two pickers are the ones the settings know.
  for (const [box, options] of [['SizeFormatComboBox', 'SizeFormatOptions'], ['DateFormatComboBox', 'DateFormatOptions']]) {
    const picker = xaml.slice(xaml.indexOf(`x:Name="${box}"`), xaml.indexOf('</ComboBox>', xaml.indexOf(`x:Name="${box}"`)));
    const known = settings.slice(settings.indexOf(`${options} =`), settings.indexOf('];', settings.indexOf(`${options} =`)));
    assert.deepEqual(all(picker, /Tag="([^"]+)"/gu), all(known, /\("([^"]+)", "/gu), box);
    assert.deepEqual(all(picker, /Content="([^"]+)"/gu), all(known, /\("[^"]+", "([^"]+)"\)/gu), `${box} reads as the settings name its choices`);
  }
});

test('numbers in names are ordered by value in the app and in the file service alike', () => {
  const presentation = read(`${core}/EntryPresentation.cs`);
  assert.match(presentation, /CompareOptions\.IgnoreCase \| CompareOptions\.NumericOrdering/u);
  assert.match(read(`${core}/WorkspaceControllers/ListingViewController.cs`), /NumericNames = workspace\.Settings\.NaturalSort,/u);
  assert.match(read(`${core}/ExplorerPane.cs`), /NumericNames = naturalSort,/u);
  assert.match(read('src-winui/SimpleFile.Ipc/NamedPipeJsonClient.cs'), /NumericNames = request\.NumericNames \? true : null,/u);
  assert.match(read('ipc/schema/v1/commands.json'), /"numericNames": "boolean optional"/u);
  assert.match(read('crates/simplefile-service/src/dispatch/params.rs'), /rename = "numericNames", default/u);
  const collation = read('crates/simplefile-core/src/collation.rs');
  assert.match(collation, /UCOL_NUMERIC_COLLATION: i32 = 7;/u);
  assert.match(collation, /UCOL_ON: i32 = 17;/u);
  assert.match(collation, /fn numeric_fold_key\(/u, 'and where ICU cannot, the fallback orders the digits');
});

test('one click opens only where the rule says so, in every view', () => {
  const details = read(`${app}/DetailsFileListView.cs`);
  const events = read(`${app}/MainWindow.FileListEvents.cs`);
  for (const [name, source] of [['the Details view', details], ['the other views', events]]) {
    assert.match(source, /ItemActivation\.OpensOnTap\(/u, name);
  }
  // A row handles its own tap to select itself, so the lists listen for handled taps too.
  assert.match(details, /_list\.AddHandler\(TappedEvent, new TappedEventHandler\(OnListTapped\), handledEventsToo: true\);/u);
  assert.match(read(`${app}/PaneView.xaml.cs`), /PartFileList\.AddHandler\(\s+TappedEvent,[\s\S]{0,160}handledEventsToo: true\);/u);
  // The second click of a double click opens nothing more.
  assert.match(details, /if \(row is null \|\| SingleClickOpen\)\s+\{\s+return;/u);
  assert.equal(all(events, /(_workspace\?\.Settings\.SingleClickOpen != true && DoubleTapHitsRow)/gu).length, 2);
});

test('sizes and dates are written the chosen way before the rows of a sync are made', () => {
  const choices = read(`${app}/MainWindow.FileListChoices.cs`);
  assert.match(choices, /EntryPresentation\.Configure\(settings\.SizeFormat, settings\.DateFormat\);/u);
  assert.match(read(`${app}/MainWindow.xaml.cs`), /PresentFileListChoices\(_workspace\.Settings\);\s+SyncFromWorkspaceCore\(\);/u);
  // The workspace does not set them: a test of the workspace must not change how every other test's sizes read.
  for (const file of ['WorkspaceControllers/FolderViewController.cs', 'ExplorerWorkspace.Profiles.cs', 'WorkspaceSettingsStore.cs']) {
    assert.doesNotMatch(read(`${core}/${file}`), /EntryPresentation\.Configure\(/u, file);
  }
  assert.match(choices, /if \(!listAgain\)\s+\{\s+return;\s+\}[\s\S]{0,120}await workspace\.RefreshAsync\(PaneId\.Primary\);/u, 'the panes are listed again when the choice changed');
});

test('a settings file is exported, imported and undone through the workspace, and the app follows', () => {
  const service = read(`${app}/FileOperationDialogService.cs`);
  assert.match(service, /current\.ExportSettingsAsync\(/u);
  assert.match(service, /\.ReviewSettingsImportAsync\(json\)/u);
  assert.match(service, /current\.ApplyReviewedSettingsAsync\(review, selectedKeys, /u);
  assert.match(pages, /await reviewFile\(json\)[\s\S]*await DialogHost\.ShowAsync\(dialog\) != ContentDialogResult\.Primary[\s\S]*await import\(review, dialog\.SelectedKeys\)/u);
  assert.match(service, /\.ReviewSettingsUndoAsync\(\)/u);
  assert.match(service, /current\.RestoreSettingsAsync\(review, selected\)/u);
  assert.match(pages, /await reviewUndo\(\)[\s\S]*new SettingsImportDialog\(Content.XamlRoot, review\)[\s\S]*await undo\(review, selected\)/u);
  const applied = service.slice(service.indexOf('private void ApplyChangedSettings('));
  for (const call of ['_applyTheme(current.Settings.Theme);', '_applyKeyboardShortcuts();', '_applyCommandSurfaceLayout();', 'ApplyFileListChoices?.Invoke(']) {
    assert.ok(applied.slice(0, applied.indexOf('\n    }')).includes(call), call);
  }
  // Whether the folders on screen are listed again is decided from the settings before and after the change, in
  // each of the three places a change comes from: what the window synced meanwhile says nothing about it.
  assert.equal(all(service, /(var listedWith = current\.Settings\.FileListKey;)/gu).length, 3);
  assert.equal(all(service, /(ApplyChangedSettings\(current, listedWith\);)/gu).length, 3);
  assert.match(service, /var listedWith = current\.Settings\.FileListKey;\s+settingsWindow\.ApplyTo\(current\.Settings\);/u);
  // The file is looked at before it is read, and what it changed is shown on the pages again.
  assert.match(pages, /properties\.Size > \(ulong\)SettingsArchive\.MaxLength \* 4/u);
  assert.match(pages, /if \(result\.Applied > 0\)\s+\{\s+await ShowSettingsAgainAsync\(\);/u);
  // Unsaved changes are not exported as if they were saved.
  assert.match(pages, /if \(HasUnsavedChanges\)\s+\{\s+ShowSettingsFileStatus\("Save or discard the changes/u);
  const profiles = read(`${core}/ExplorerWorkspace.Profiles.cs`);
  assert.match(profiles, /await SaveUiSettingsAsync\(cancellationToken\);\s+SettingsImportResult result;\s+try\s+\{\s+result = await SettingsArchive\.ImportAsync\(/u);
  // An import that fails part-way puts back what it can; the app then reads the store again all the same.
  assert.match(profiles, /catch\s+\{[\s\S]{0,420}await _folderViews\.ReloadUiSettingsAsync\(this, _places, CancellationToken\.None\);[\s\S]{0,260}throw;/u);
  assert.match(profiles, /await _folderViews\.ReloadUiSettingsAsync\(this, _places, cancellationToken\);/u);
});

test('the log detail is one setting that the file service acts on when it is written', () => {
  const picker = xaml.slice(xaml.indexOf('x:Name="LogLevelComboBox"'), xaml.indexOf('</ComboBox>', xaml.indexOf('x:Name="LogLevelComboBox"')));
  const diagnostics = read(`${core}/DiagnosticSettings.cs`);
  assert.deepEqual(all(picker, /Tag="([^"]+)"/gu), all(diagnostics, /\("(\w+)", "/gu));
  assert.deepEqual(all(picker, /Content="([^"]+)"/gu), all(diagnostics, /\("\w+", "([^"]+)"\)/gu));
  const key = /LogLevelKey = "([^"]+)"/u.exec(diagnostics)[1];
  const logging = read('crates/simplefile-service/src/logging.rs');
  assert.ok(logging.includes(`pub const LEVEL_SETTING_KEY: &str = "${key}";`), 'the app and the file service name the same key');
  for (const level of all(diagnostics, /\("(\w+)", "/gu).filter(level => level !== 'warn')) {
    assert.ok(logging.includes(`Some("${level}") => LevelFilter::`), `the file service knows ${level}`);
  }
  assert.match(read('crates/simplefile-service/src/dispatch/handlers.rs'), /p\.key == crate::logging::LEVEL_SETTING_KEY/u);
  assert.match(read('crates/simplefile-service/src/main.rs'), /logging::apply_setting\(setting\.as_deref\(\)\)/u);
});

test('a start without plugins scans no folder, and says so', () => {
  assert.match(read(`${app}/PluginIntegrationController.cs`), /var roots = PluginDiscovery\.RootsFor\(Environment\.GetCommandLineArgs\(\)\);/u);
  const choices = read(`${app}/MainWindow.FileListChoices.cs`);
  assert.match(choices, /new ProcessStartInfo\(path, PluginDiscovery\.NoPluginsArgument\)/u);
  assert.match(choices, /Close\(\);/u, 'the window closes as the user would close it');
  assert.match(read(`${app}/MainWindow.xaml.cs`), /Title = StartedWithoutPlugins \? "SumaFile \(started without plugins\)" : "SumaFile";/u);
  assert.match(read('src-winui/SimpleFile.PluginHost/Discovery/PluginDiscovery.cs'), /NoPluginsArgument = "--no-plugins";/u);
  assert.match(xaml, /--no-plugins/u, 'the page names the command line option');
});

test('the smoke shows every new page, holds it to cutting nothing off, and leaves the settings as found', () => {
  const smoke = read(`${app}/UiSmoke/UiSmokeDriver.cs`);
  const scenario = read(`${app}/UiSmoke/UiSmokeDriver.SettingsPages.cs`);
  assert.match(smoke, /await CheckpointAsync\("settings-pages"\);\s+await SmokeSettingsPagesAsync\(root, results\);/u);
  assert.match(scenario, /scenario = "settings-pages"/u);
  assert.match(scenario, /new\[\] \{ "Transfers", "Behavior", "Appearance", "Backup", "Diagnostics" \}/u);
  assert.match(scenario, /SmokeAssert\(cutOff\.Count == 0, \$"Settings > \{tag\} cuts off: "/u);
  assert.match(scenario, /SmokeAssertNames\(Names\(\), byValue,/u);
  assert.match(scenario, /SmokeAssertNames\(Names\(\), byCharacter,/u);
  assert.match(scenario, /await workspace\.ImportSettingsAsync\(found, version\);/u, 'as found, in a finally');
  assert.match(scenario, /await fileOps\.SetSettingAsync\(DiagnosticSettings\.LogLevelKey, levelBefore\);/u);
  const verification = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(verification, /`settings-pages`/u);
  for (const picture of all(scenario, /\$"(settings-)\{tag\.ToLowerInvariant\(\)\}-polish\.png"/gu)) assert.equal(picture, 'settings-');
  for (const tag of ['transfers', 'behavior', 'appearance', 'backup', 'diagnostics']) {
    assert.ok(verification.includes(`\`settings-${tag}-polish.png\``), `the document names settings-${tag}-polish.png`);
  }
  // Mode is on the advanced page, which starts hidden: the scenario presses Advanced options… and holds that page,
  // and its Engine tuning, to the same rules. A check that found Mode among hidden controls proved nothing.
  assert.match(scenario, /Equals\(button\.Content, "Advanced options…"\)/u);
  assert.match(scenario, /SmokeShown\(Mode\(\), host\)/u);
  assert.match(scenario, /Settings > Transfers > Advanced options cuts off: /u);
  assert.match(scenario, /Settings > Transfers > Engine tuning cuts off: /u);
  assert.doesNotMatch(scenario, /SmokeDescendants<ComboBox>\(settings\.SmokeTransferOptionsHost\)\.Any\(box => Equals\(box\.Header, "Mode"\)\)/u);
  assert.match(smoke, /private static bool SmokeShown\(FrameworkElement element, DependencyObject root\)/u);
  assert.ok(verification.includes('`settings-transfers-advanced-polish.png`'), 'the document names the advanced page picture');
});

test('the documents say where the settings are and what a settings file leaves out', () => {
  const changelog = read('docs/CHANGELOG.md');
  for (const phrase of ['Backup & reset', 'Reset this page', 'Undo last import', '`--no-plugins`', 'Save diagnostic report', '`file2`']) {
    assert.ok(changelog.includes(phrase), `the changelog names ${phrase}`);
  }
  assert.match(read('docs/TRANSFER_GUIDE.md'), /shows them on its \*\*Transfers\*\* page/u);
  assert.match(read('docs/TRANSFER_TUNING.md'), /the \*\*Transfers\*\* page of Settings/u);
  assert.match(read('docs/INTEGRITY_RULES.md'), /^## 15\. A settings file changes only SumaFile's own settings, and can be undone$/mu);
});
