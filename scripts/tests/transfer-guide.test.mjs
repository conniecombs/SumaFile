import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// docs/TRANSFER_GUIDE.md is the guide and tutorial for transfers. It is held to the app: every setting of the
// transfer options dialog, every button of the Transfers window and every answer of the prompts is named in it as
// the app names it, and every picture in it is one the UI smoke takes of the running app.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');
const guideFile = 'docs/TRANSFER_GUIDE.md';
const picturesFolder = 'docs/assets/screenshots/transfer-guide';
const app = 'src-winui/SimpleFile.App';
const guide = () => read(guideFile);

// Bold in the guide: **Label**. Whatever the app shows is written so, once at least.
const bold = label => `**${label}**`;
const assertNamed = (labels, what) => {
  const text = guide();
  const missing = labels.filter(label => !text.includes(bold(label)));
  assert.deepEqual(missing, [], `the guide does not name ${what} as the app does (in bold)`);
};

const all = (text, pattern) => [...text.matchAll(pattern)].map(match => match[1]);
const unique = list => [...new Set(list)];

test('every setting of the transfer options dialog is described', () => {
  const dialog = read(`${app}/TransferOptionsDialog.cs`);
  const numbers = all(dialog, /Number\("([^"]+)"/gu);
  const headers = all(dialog, /Header = "([^"]+)"/gu);
  const contents = all(dialog, /Content = "([^"]+)"/gu).filter(label => !label.endsWith('.'));
  // The replacement setting and the error that names it share one label.
  if (dialog.includes('Content = TransferFailureText.RecycleReplacedSetting')) {
    const source = read('src-winui/SimpleFile.Core/TransferFailureText.cs');
    contents.push(...all(source, /const string RecycleReplacedSetting = "([^"]+)"/gu));
  }
  // The choices of the three pickers.
  const choices = all(dialog, /ItemsSource = new\[\]\s*\{([^}]+)\}/gu)
    .flatMap(list => all(list.replace(/\/\/.*$/gmu, ''), /"([^"]+)"/gu));
  const buttons = all(dialog, /(?:PrimaryButtonText|SecondaryButtonText) = (?:[^";]*\? "" : )?"([^"]+)"/gu);
  const titles = all(dialog, /Title = operation is null \? "([^"]+)" : "[^"]+"/gu)
    .concat(all(dialog, /Title = operation is null \? "[^"]+" : "([^"]+)"/gu));

  assert.equal(numbers.length, 13, `the dialog has ${numbers.length} number boxes: ${numbers.join(' | ')}`);
  assert.deepEqual(headers.sort(), [
    'Decide a file is already up to date by', 'Engine tuning', 'Mode', 'Mounted cloud folders', 'Transfer order', 'Transfer speed',
    'Wait before retrying (seconds)',
  ]);
  assert.equal(contents.length, 10, `seven check boxes and three buttons: ${contents.join(' | ')}`);
  assert.equal(choices.length, 13, `two speed choices, four modes, four orders, three comparisons: ${choices.join(' | ')}`);
  assert.deepEqual(buttons.sort(), ['Apply', 'Use defaults']);
  assert.deepEqual(titles.sort(), ['Task transfer options', 'Transfer defaults']);

  assertNamed(unique([...numbers, ...headers, ...contents, ...choices, ...buttons, ...titles]), 'a setting');
});

test('numeric settings match the dialog ranges and the saved policy defaults', () => {
  const dialog = read(`${app}/TransferOptionsDialog.cs`);
  const policy = read('src-winui/SimpleFile.Core/TransferPolicy.cs');
  const number = text => Number(text.replaceAll('_', ''));
  // An integer property without an initializer defaults to zero. A zero bandwidth cap means unlimited.
  const defaults = new Map([...policy.matchAll(/public int (\w+) \{ get; init; \}(?: = ([\d_]+);)?$/gmu)]
    .map(([, name, value]) => [name, number(value ?? '0')]));
  const rows = text => new Map(text.split(/\r?\n/u).filter(line => line.startsWith('| '))
    .map(line => {
      const [, label, initial, range] = line.split('|').map(cell => cell.trim().replaceAll('**', ''));
      return [label, [initial, range]];
    }));
  const chapter = guide().split(/^## Every setting$/mu)[1]?.split(/^## /mu)[0];
  assert.ok(chapter, 'the transfer reference links to #every-setting');
  const settings = rows(chapter);
  const reference = rows(read('docs/TRANSFER_TUNING.md'));
  const format = value => value.toLocaleString('en-US');
  const check = (label, initial, minimum, maximum) => {
    const expected = [format(initial), `${format(minimum)}–${format(maximum)}`];
    assert.deepEqual(settings.get(label), expected, `guide entry for ${label}`);
    if (reference.has(label)) assert.deepEqual(reference.get(label), expected, `reference entry for ${label}`);
  };
  const boxes = [...dialog.matchAll(/Number\("([^"]+)", (?:Math\.Max\(\d+, )?policy\.(\w+)\)?, ([\d_]+), ([\d_]+)\)/gu)];
  assert.equal(boxes.length, 13);
  for (const [, label, field, min, max] of boxes) {
    assert.ok(defaults.has(field), `missing default for ${field}`);
    const value = defaults.get(field);
    check(label, field === 'BandwidthMib' && value === 0 ? 'Unlimited' : value, number(min), number(max));
  }
  // This control takes fractional seconds. Its stored value is in milliseconds.
  const wait = /Header = "([^"]+)",\s+Value = policy\.RetrySleepMs \/ 1000\.0,\s+Minimum = ([\d.]+),\s+Maximum = ([\d.]+)/u.exec(dialog);
  assert.ok(wait, 'locate the retry delay control');
  check(wait[1], defaults.get('RetrySleepMs') / 1000, number(wait[2]), number(wait[3]));
  for (const label of ['Bandwidth limit (MiB/s)', 'Files at once', 'Most files at once in automatic modes',
    'Folder scanners', 'Stream buffer size (KiB)', 'Copy buffer budget (MiB)']) {
    assert.ok(reference.has(label), `document ${label} in the tuning reference`);
  }
});

test('the guide names no Checksum mode, which the dialog no longer offers', () => {
  assert.doesNotMatch(guide(), /\bChecksum\b/u);
});

test('every button of the Transfers window is described', () => {
  const window = read(`${app}/TransferProgressWindow.xaml`);
  const rows = read('src-winui/SimpleFile.Core/TransferManagerViewModel.cs');
  // The list is the test's own, so that a button taken out of the window is noticed here.
  assert.ok(window.includes('<TextBlock Text="{Binding RetryText}" />'));
  for (const label of ['Retry', 'Retry failed files']) assert.ok(rows.includes(`"${label}"`), label);
  for (const label of ['Cancel', 'Clear completed', 'Close']) assert.ok(window.includes(`<TextBlock Text="${label}" />`), label);
  for (const label of ['Transfer defaults', 'Options']) assert.ok(window.includes(`Content="${label}"`), label);
  assert.ok(window.includes('Header="Details"'));
  for (const label of ['Pause', 'Resume']) assert.ok(rows.includes(`"${label}"`), label);
  assertNamed(
    ['Pause', 'Resume', 'Cancel', 'Retry', 'Remove', 'Details', 'Options', 'Transfer defaults', 'Clear completed', 'Close'],
    'a button of the Transfers window');
});

test('every answer of the prompts a transfer shows is described', () => {
  const conflict = read(`${app}/ConflictDialog.xaml`);
  const answers = all(conflict, /<TextBlock (?:x:Name="\w+" )?Text="(Replace[^"]*|Skip this file|Keep both)"/gu);
  assert.deepEqual(answers, [
    'Replace the existing file', 'Skip this file', 'Keep both', 'Replace if the copied file is newer',
    'Replace if the files are different',
  ]);
  const conflictButtons = [
    ...all(conflict, /PrimaryButtonText="([^"]+)"/gu), ...all(conflict, /CloseButtonText="([^"]+)"/gu),
    ...all(conflict, /<CheckBox x:Name="ApplyToAll" Content="([^"]+)"/gu),
  ];
  assert.deepEqual(conflictButtons, ['Continue', 'Stop transfer', 'Do this for all remaining conflicts']);
  assertNamed([...answers, ...conflictButtons], 'an answer of the conflict prompt');

  // The check before a transfer, the question about a saved scan, and the question about failed files.
  const prompts = read(`${app}/WinUiTransferPrompts.cs`);
  for (const label of ['Continue anyway', 'Retry', 'Skip', 'Cancel']) assert.ok(prompts.includes(`"${label}"`), label);
  const saved = read('src-winui/SimpleFile.Core/SavedScanText.cs');
  const savedLabels = all(saved, /public const string \w+ = "([^"]+)";/gu);
  assert.deepEqual(savedLabels, ['Part of this is already finished', 'Read everything', 'Skip finished folders', 'Cancel']);
  const comparison = read('src-winui/SimpleFile.Core/TransferComparisonText.cs');
  for (const label of ['Copy missing files', 'Copy missing and different files']) assert.ok(comparison.includes(`"${label}"`), label);
  assertNamed(
    [...savedLabels, 'Continue anyway', 'Retry', 'Skip', 'Cancel', 'Copy missing files', 'Copy missing and different files',
      'Before copying', 'Before moving', 'Continue', 'Delete kept files'],
    'an answer of a prompt');
});

test('the commands that start a transfer are named with their shortcuts', () => {
  const catalog = read('src-winui/SimpleFile.Core/AppCommandCatalog.cs');
  const commands = [
    ['copy', 'Copy', 'Ctrl+C'], ['cut', 'Cut', 'Ctrl+X'], ['paste', 'Paste', 'Ctrl+V'],
    ['copy-to-pane', 'Copy to other pane', 'Ctrl+Alt+C'], ['move-to-pane', 'Move to other pane', 'Ctrl+Alt+M'],
    ['compare-to-pane', 'Compare with other pane…', null], ['transfers', 'Show transfers', null],
    ['undo', 'Undo', 'Ctrl+Z'], ['redo', 'Redo', 'Ctrl+Y'],
  ];
  const text = guide();
  for (const [id, label, shortcut] of commands) {
    const entry = catalog.match(new RegExp(`new\\("${id}", "${label}", "\\w+"(?:, "([^"]+)")?\\)`, 'u'));
    assert.ok(entry, `the command ${id} is "${label}"`);
    assert.equal(entry[1] ?? null, shortcut, `the shortcut of ${label}`);
    assert.ok(text.includes(bold(label)), `the guide names the command ${label}`);
    if (shortcut) assert.ok(text.includes(`\`${shortcut}\``), `the guide gives ${shortcut} for ${label}`);
  }
  assert.ok(read('src-winui/SimpleFile.Core/ContextMenuBuilder.cs').includes('Label = "Send to"'));
  assert.ok(text.includes(bold('Send to')), 'the menu the three pane commands are in');
});

// The pictures. A picture in the guide is ![what it shows](assets/screenshots/transfer-guide/<name>.png), and the
// smoke takes it with SmokeGuideShotAsync("<name>", ...), which writes guide-<name>.png into the run's folder.
const guidePictures = () => [...guide().matchAll(/!\[([^\]]*)\]\(([^)]+)\)/gu)].map(([, alt, target]) => ({ alt, target }));
const smokeSources = () => readdirSync(path.join(root, app, 'UiSmoke'))
  .filter(name => /^UiSmokeDriver(?:\..+)?\.cs$/u.test(name))
  .map(name => read(`${app}/UiSmoke/${name}`));
const smokeShots = () => smokeSources().flatMap(source => all(source, /SmokeGuideShotAsync\(\s*"([^"]+)"/gu));

test('every picture in the guide is taken by the UI smoke, and every picture the smoke takes is in the guide', () => {
  const pictures = guidePictures();
  assert.ok(pictures.length >= 12, `the guide shows ${pictures.length} pictures`);
  for (const { alt, target } of pictures) {
    assert.match(target, /^assets\/screenshots\/transfer-guide\/[a-z][a-z0-9-]*\.png$/u, `a picture of the guide is in its folder: ${target}`);
    assert.ok(alt.trim().length >= 20, `the picture ${target} says what it shows, for a reader who cannot see it`);
  }
  const shown = pictures.map(picture => path.basename(picture.target, '.png'));
  assert.deepEqual(shown, unique(shown), 'no picture is shown twice');

  const taken = smokeShots();
  assert.deepEqual(taken, unique(taken), 'the smoke takes no picture twice');
  assert.deepEqual([...shown].sort(), [...taken].sort(), 'the pictures of the guide are the pictures of the smoke');
});

test('a picture of the guide is rendered whole, opaque, and checked not to be empty', () => {
  const helper = read(`${app}/UiSmoke/UiSmokeDriver.TransferGuide.cs`);
  assert.match(helper, /\$"guide-\{name\}\.png"/u, 'guide-<name>.png, in the run folder');
  assert.match(helper, /PixelRegion\.Crop\(/u, 'a part of what was rendered');
  assert.match(helper, /PixelRegion\.Flatten\(/u, 'over an opaque colour: a clear picture is unreadable on a dark page');
  assert.match(helper, /PixelRegion\.Colours\(/u, 'something was drawn in it, also in its lower part');
  // A section longer than its dialog shows at once is not drawn where it is far out of view: it is scrolled
  // through and rendered a screenful at a time.
  assert.match(helper, /scroller\.ChangeView\(/u, 'scrolled through');
  assert.match(helper, /PixelRegion\.Stack\(/u, 'and its screenfuls put together');
  for (const name of ['defaults-advanced', 'defaults-engine-tuning']) {
    assert.match(helper, new RegExp(`SmokeGuideShotAsync\\("${name}"[^;]*scroller: scroll\\)`, 'u'), `${name} is taken that way`);
  }
  assert.match(helper, /scenario = "transfer-guide"/u);
  const smoke = read(`${app}/UiSmoke/UiSmokeDriver.cs`);
  assert.match(smoke, /CheckpointAsync\("transfer-guide"\)/u);
  assert.match(smoke, /SmokeTransferGuideAsync\(/u);
  // The dialogs are the app's own, opened as the app opens them.
  for (const call of [
    'TransferOptionsDialog.ShowAsync(', 'AskAboutSavedScanAsync(', 'PromptRetryFailedTransfersAsync(',
    '_files.FileOperationDialogs.ShowSettingsAsync("Transfers")',
  ]) {
    assert.ok(helper.includes(call), `the scenario opens ${call}`);
  }
});

test('the pictures show what the tutorial describes', () => {
  const helper = read(`${app}/UiSmoke/UiSmokeDriver.TransferGuide.cs`);
  // The tutorial copies from the left pane to the right: the left pane is the active one, so the toolbar reads
  // "Copy to right pane", and no message of an earlier scenario lies above the panes.
  const mainWindow = helper.slice(0, helper.indexOf('SmokeGuideShotAsync("main-window"'));
  assert.match(mainWindow, /workspace\.ActivatePane\(PaneId\.Primary\)/u);
  assert.match(mainWindow, /MessageBar\.IsOpen = false/u);
  assert.match(mainWindow, /Copy to right pane/u, 'and the smoke checks what the toolbar reads');
  // A running task is pictured once bytes have moved, so that its row has a speed.
  const transfers = read(`${app}/UiSmoke/UiSmokeDriver.Transfers.cs`);
  const running = transfers.slice(0, transfers.indexOf('SmokeGuideShotAsync("transfers-running"'));
  assert.match(running.slice(-900), /operation\.ProgressPercent >= 15/u);
  const guideText = guide();
  assert.match(guideText, /"Copy to right pane"/u, 'the toolbar button as it reads with two panes');
});

test('the scenario leaves the settings as it found them', () => {
  const helper = read(`${app}/UiSmoke/UiSmokeDriver.TransferGuide.cs`);
  // The options dialog is closed with Cancel each time: nothing is saved, and the smoke checks it.
  assert.match(helper, /TransferPolicyStore\.LoadAsync\(/u);
  assert.match(helper, /The pictures of the transfer options changed the saved defaults/u);
  assert.doesNotMatch(helper, /TransferPolicyStore\.SaveAsync\(/u);
});

test('the scenario is in the list of what the smoke runs, and described', () => {
  const verification = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(verification, /`transfer-guide`/u, 'in the list of common scenarios');
  assert.match(verification, /^## Refresh the transfer guide's pictures$/mu);
  const refresh = verification.slice(verification.indexOf("## Refresh the transfer guide's pictures"));
  const section = refresh.slice(0, refresh.indexOf('\n## ', 4));
  assert.match(section, /scripts\/update-transfer-guide-screenshots\.ps1/u);
  assert.match(section, /guide-\*\.png/u);
  assert.match(section, /last-passed/u);
});

test('the README, transfer guide and reference lead to each other and to the capture instructions', () => {
  assert.match(read('README.md'), /\(docs\/TRANSFER_GUIDE\.md\)/u);
  assert.match(read('docs/TRANSFER_TUNING.md'), /\(TRANSFER_GUIDE\.md\)/u);
  const text = guide();
  assert.match(text, /\(TRANSFER_TUNING\.md[#)]/u, 'the guide points to the reference for what it leaves out');
  assert.match(text, /development\/WINUI_RUNTIME_VERIFICATION\.md#refresh-the-transfer-guides-pictures/u);
  assert.match(read('docs/TRANSFER_TUNING.md'), /\(TRANSFER_GUIDE\.md#every-setting\)/u);
});

test('local links between transfer guides, engine notes and benchmarks resolve to existing headings', () => {
  const headings = new Map();
  for (const file of [guideFile, 'docs/TRANSFER_TUNING.md', 'docs/development/TRANSFER_BENCHMARKS.md',
    'docs/development/TRANSFER_ENGINE.md']) {
    for (const [, target, anchor] of read(file).matchAll(/\]\(([\w./-]*\.md)?(?:#([^)]+))?\)/gu)) {
      const destination = target ? path.posix.join(path.posix.dirname(file), target) : file;
      assert.ok(destination.startsWith('docs/') && existsSync(path.join(root, destination)), `${file} links to ${destination}`);
      if (!anchor) continue;
      if (!headings.has(destination)) {
        const slugs = all(read(destination), /^#{1,6} (.+)$/gmu).map(heading =>
          heading.trim().toLowerCase().replace(/[^\p{L}\p{N} _-]/gu, '').replaceAll(' ', '-'));
        headings.set(destination, new Set(slugs));
      }
      assert.ok(headings.get(destination).has(anchor), `${file} links to ${destination}#${anchor}`);
    }
  }
});

test('the pictures in the repository are the guide\'s: all of them or none yet', () => {
  const folder = path.join(root, picturesFolder);
  const there = existsSync(folder) ? readdirSync(folder).filter(name => name.endsWith('.png')).sort() : [];
  const wanted = guidePictures().map(picture => path.basename(picture.target)).sort();
  if (there.length === 0) return;
  assert.deepEqual(there, wanted, `${picturesFolder} holds the pictures the guide shows, no more and no fewer`);
  for (const name of there) {
    const bytes = readFileSync(path.join(folder, name));
    assert.equal(bytes.subarray(1, 4).toString('latin1'), 'PNG', `${name} is a PNG`);
    assert.ok(bytes.length > 2000, `${name} is a picture of something (${bytes.length} bytes)`);
  }
});

const pwsh = ['pwsh', 'powershell'].find(name => spawnSync(name, ['-NoProfile', '-Command', 'exit 0']).status === 0);
// What the script says, as text. PowerShell 7 shows an error coloured and wrapped at the console's width, with a
// "| " at the start of each line it continues; how wide that is depends on where it runs (the CI runner's console
// broke "nothing was changed" over two lines). Colours, the gutter and line breaks are taken out, and so, for a name
// that may be broken anywhere, is every space.
const plain = result => (result.stdout + result.stderr)
  .replace(/\x1B\[[0-9;]*m/gu, '')
  .replace(/\s*\n\s*\|\s*/gu, ' ')
  .replace(/\s+/gu, ' ');
const compact = result => plain(result).replace(/\s+/gu, '');
const update = (...args) => spawnSync(
  pwsh,
  ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(root, 'scripts', 'update-transfer-guide-screenshots.ps1'), ...args],
  { encoding: 'utf8' });

test('the pictures are brought from a smoke run into the guide\'s folder by one script', { skip: !pwsh && 'PowerShell is not installed' }, () => {
  const dir = mkdtempSync(path.join(tmpdir(), 'sumafile-transfer-guide-'));
  try {
    const from = path.join(dir, 'last-passed');
    const into = path.join(dir, 'docs', 'assets', 'screenshots', 'transfer-guide');
    const guideCopy = path.join(dir, 'docs', 'GUIDE.md');
    mkdirSync(from, { recursive: true });
    mkdirSync(into, { recursive: true });
    writeFileSync(guideCopy, [
      '# Guide', '![the dialog as it opens](assets/screenshots/transfer-guide/defaults.png)',
      'Text. ![a paused row in the window](assets/screenshots/transfer-guide/transfers-paused.png)',
      '![another picture, not the guide\'s own](assets/screenshots/v1.0.4-workspace.png)',
    ].join('\n'));
    writeFileSync(path.join(from, 'guide-defaults.png'), 'defaults');
    writeFileSync(path.join(from, 'guide-transfers-paused.png'), 'paused');
    writeFileSync(path.join(from, 'guide-not-in-the-guide.png'), 'extra');
    writeFileSync(path.join(from, 'workspace-polish.png'), 'not a picture of the guide');
    writeFileSync(path.join(into, 'defaults.png'), 'old');
    writeFileSync(path.join(into, 'gone-from-the-guide.png'), 'stale');

    const done = update('-From', from, '-Guide', guideCopy, '-Into', into);
    assert.equal(done.status, 0, done.stdout + done.stderr);
    assert.equal(readFileSync(path.join(into, 'defaults.png'), 'utf8'), 'defaults', 'a picture that was there is replaced');
    assert.equal(readFileSync(path.join(into, 'transfers-paused.png'), 'utf8'), 'paused');
    assert.deepEqual(readdirSync(into).sort(), ['defaults.png', 'transfers-paused.png'], 'what the guide no longer shows is removed, and nothing else is brought');
    assert.match(done.stdout, /2 pictures/u);
    assert.match(done.stdout, /guide-not-in-the-guide\.png/u, 'a picture the smoke took and the guide does not show is named');

    // One picture short: nothing is changed, and the script says which.
    rmSync(path.join(from, 'guide-transfers-paused.png'));
    writeFileSync(path.join(from, 'guide-defaults.png'), 'newer');
    const short = update('-From', from, '-Guide', guideCopy, '-Into', into);
    assert.notEqual(short.status, 0);
    assert.match(compact(short), /guide-transfers-paused\.png/u);
    assert.equal(readFileSync(path.join(into, 'defaults.png'), 'utf8'), 'defaults', 'nothing is copied when a picture is missing');

    const nowhere = update('-From', path.join(dir, 'missing'), '-Guide', guideCopy, '-Into', into);
    assert.notEqual(nowhere.status, 0);
    assert.match(plain(nowhere), /smoke/iu, 'says how to make the pictures');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('one command takes the pictures and brings them in: -Smoke runs the UI smoke first', { skip: !pwsh && 'PowerShell is not installed' }, () => {
  const dir = mkdtempSync(path.join(tmpdir(), 'sumafile-transfer-guide-'));
  try {
    const from = path.join(dir, 'last-passed');
    const into = path.join(dir, 'docs', 'assets', 'screenshots', 'transfer-guide');
    const guideCopy = path.join(dir, 'docs', 'GUIDE.md');
    const ran = path.join(dir, 'smoke-ran.txt');
    mkdirSync(from, { recursive: true });
    mkdirSync(into, { recursive: true });
    writeFileSync(guideCopy, '# Guide\n![the dialog as it opens](assets/screenshots/transfer-guide/defaults.png)\n');
    writeFileSync(path.join(from, 'guide-defaults.png'), 'from an earlier run');
    writeFileSync(path.join(into, 'defaults.png'), 'old');

    // In place of the smoke: it notes how it was started and takes the picture, as a passing smoke does.
    const smoke = path.join(dir, 'smoke.ps1');
    const quoted = value => `'${value.replaceAll("'", "''")}'`;
    writeFileSync(smoke, [
      'param([int[]]$Counts, [switch]$NoPlugins, [switch]$SkipBuild)',
      `Set-Content -LiteralPath ${quoted(ran)} -Value "counts=$($Counts -join ',') noPlugins=$NoPlugins skipBuild=$SkipBuild"`,
      `Set-Content -LiteralPath ${quoted(path.join(from, 'guide-defaults.png'))} -Value 'from this run' -NoNewline`,
    ].join('\n'));

    const done = update('-Smoke', '-SmokeScript', smoke, '-From', from, '-Guide', guideCopy, '-Into', into);
    assert.equal(done.status, 0, done.stdout + done.stderr);
    assert.equal(readFileSync(ran, 'utf8').trim(), 'counts=10000 noPlugins=True skipBuild=False', 'the smoke is run the way the guide says');
    assert.equal(readFileSync(path.join(into, 'defaults.png'), 'utf8'), 'from this run', 'the pictures are this run\'s');

    // -SkipBuild is handed on, for a build that is already there.
    const skipped = update('-Smoke', '-SkipBuild', '-SmokeScript', smoke, '-From', from, '-Guide', guideCopy, '-Into', into);
    assert.equal(skipped.status, 0, skipped.stdout + skipped.stderr);
    assert.equal(readFileSync(ran, 'utf8').trim(), 'counts=10000 noPlugins=True skipBuild=True');

    // Without -Smoke nothing is run.
    rmSync(ran);
    assert.equal(update('-SmokeScript', smoke, '-From', from, '-Guide', guideCopy, '-Into', into).status, 0);
    assert.ok(!existsSync(ran), 'the smoke runs only when it is asked for');

    // A smoke that fails: the pictures of an earlier run are still in its folder, and none of them is brought.
    writeFileSync(path.join(into, 'defaults.png'), 'kept');
    writeFileSync(smoke, "param([int[]]$Counts, [switch]$NoPlugins, [switch]$SkipBuild)\nthrow 'UI smoke failed: a dialog cuts a control off'\n");
    const failed = update('-Smoke', '-SmokeScript', smoke, '-From', from, '-Guide', guideCopy, '-Into', into);
    assert.notEqual(failed.status, 0);
    assert.match(plain(failed), /nothing was changed/iu);
    assert.equal(readFileSync(path.join(into, 'defaults.png'), 'utf8'), 'kept');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the one command is in package.json and in both places that say how the pictures are made', () => {
  const scripts = JSON.parse(read('package.json')).scripts;
  assert.match(scripts['guide:screenshots'], /scripts\/update-transfer-guide-screenshots\.ps1 -Smoke$/u);
  const script = read('scripts/update-transfer-guide-screenshots.ps1');
  assert.match(script, /smoke-winui-ui\.ps1/u, 'the smoke it runs is the UI smoke');
  assert.match(script, /-Counts 10000 -NoPlugins/u);
  for (const file of ['docs/development/WINUI_RUNTIME_VERIFICATION.md', 'docs/TRANSFER_GUIDE.md']) {
    assert.match(read(file), /update-transfer-guide-screenshots\.ps1 -Smoke/u, `${file} gives the one command`);
  }
});

test('without paths the script finds the guide, its folder and the last smoke, on Windows and elsewhere', { skip: !pwsh && 'PowerShell is not installed' }, () => {
  // CI's pictures job runs it on Linux, where a backslash is part of a name and not a separator. The script is
  // copied into a tree of its own, so that its defaults are that tree's and not the repository's.
  const dir = mkdtempSync(path.join(tmpdir(), 'sumafile-transfer-guide-'));
  try {
    mkdirSync(path.join(dir, 'scripts'));
    mkdirSync(path.join(dir, 'docs'));
    mkdirSync(path.join(dir, 'test-results', 'ui-smoke', 'last-passed'), { recursive: true });
    writeFileSync(path.join(dir, 'scripts', 'update.ps1'), read('scripts/update-transfer-guide-screenshots.ps1'));
    writeFileSync(path.join(dir, 'docs', 'TRANSFER_GUIDE.md'), '# Guide\n![the dialog as it opens](assets/screenshots/transfer-guide/defaults.png)\n');
    writeFileSync(path.join(dir, 'test-results', 'ui-smoke', 'last-passed', 'guide-defaults.png'), 'defaults');
    const run = (...args) => spawnSync(pwsh, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(dir, 'scripts', 'update.ps1'), ...args], { encoding: 'utf8' });

    const done = run();
    assert.equal(done.status, 0, done.stdout + done.stderr);
    assert.equal(readFileSync(path.join(dir, 'docs', 'assets', 'screenshots', 'transfer-guide', 'defaults.png'), 'utf8'), 'defaults');
    assert.deepEqual(readdirSync(dir).sort(), ['docs', 'scripts', 'test-results'], 'nothing is made beside the three folders');

    // As the pictures job runs it: the pictures from somewhere else, the guide and its folder by default.
    const elsewhere = path.join(dir, 'test-results', 'artifact', 'last-passed');
    mkdirSync(elsewhere, { recursive: true });
    writeFileSync(path.join(elsewhere, 'guide-defaults.png'), 'from the artifact');
    const from = run('-From', elsewhere);
    assert.equal(from.status, 0, from.stdout + from.stderr);
    assert.equal(readFileSync(path.join(dir, 'docs', 'assets', 'screenshots', 'transfer-guide', 'defaults.png'), 'utf8'), 'from the artifact');
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('the script defaults to the last passed smoke and to the guide', () => {
  const script = read('scripts/update-transfer-guide-screenshots.ps1');
  assert.match(script, /test-results\\ui-smoke\\last-passed/u);
  assert.match(script, /docs\\TRANSFER_GUIDE\.md/u);
  assert.match(script, /docs\\assets\\screenshots\\transfer-guide/u);
  // Only its own files are deleted, one by one, and never through a link.
  assert.doesNotMatch(script, /-Recurse/u);
  assert.match(script, /ReparsePoint/u);
});

test('Write directly is described where the dialog offers it', () => {
  // Offered in a copy task's own options only; the file service never applies it from the defaults.
  assert.match(read(`${app}/TransferOptionsDialog.cs`), /if \(forOneTask && copyTask\)\s*\{\s*advanced\.Children\.Add\(inplace\);/u);
  assert.match(read('crates/simplefile-service/src/progress/tuning.rs'), /policy\.inplace = false;/u);
  const tuning = read('docs/TRANSFER_TUNING.md');
  assert.doesNotMatch(tuning, /refuses? renaming/u);
  const direct = tuning.split(/^### Write directly to the destination$/mu)[1]?.split(/^## /mu)[0];
  assert.ok(direct?.includes('**Task transfer options**'));
  assert.match(direct, /\bonly\b[^.]*\bcopy tasks?\b/iu);
  assert.match(direct, /(?:cannot|can't)\s+resume[^.]*checkpoint/iu);
  const label = 'Write directly to the destination instead of a temporary file';
  assert.ok(direct.includes(bold(label)));
  const row = guide().split(/\r?\n/u).find(line => line.includes(bold(label)));
  assert.equal(row?.split('|')[2].trim(), 'Off');
  assert.match(row, /\bcopy task only\b/iu);
});

test('the Public Beta changelog describes the transfer safeguards', () => {
  const changelog = read('docs/CHANGELOG.md');
  const release = changelog.indexOf('## [0.8.0]');
  const safeguards = changelog.indexOf('### Transfer safeguards');
  const legacy = changelog.indexOf('## Legacy');
  assert.ok(release >= 0 && safeguards > release && safeguards < legacy, '0.8.0 explains transfer safeguards');
  const section = changelog.slice(safeguards, legacy);
  for (const lead of ['**Transfer options on two pages.**', '**Verifying copies is its own setting.**',
    '**Write directly to the destination is chosen per task.**', '**A Recycle Bin that refuses a file stops the replace.**',
    '**Moves keep their source until the copy is proven.**', '**Extended attributes are copied.**',
    '**Encrypted files stay encrypted.**']) {
    assert.ok(section.includes(lead), lead);
  }
  for (const phrase of ['Send files that are replaced to the Recycle Bin', '$KERNEL', 'service.log', 'Verify copied contents before finishing']) {
    assert.ok(section.includes(phrase), phrase);
  }
  assert.ok(!changelog.slice(release).includes('the bin does not take is replaced as before'), 'the old bin sentence is gone');
});
