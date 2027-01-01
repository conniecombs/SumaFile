import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// The UI smoke looks at every dialog that is open while it runs and fails when one cuts a control off. The rules
// are in SimpleFile.Core (DialogVisibility, with its tests); what is here is that the smoke applies them to every
// dialog, that a finding fails the run, and that a run in which nothing was looked at fails too. The app is not
// compiled outside Windows, so this reads its source.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');
const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs');
const looking = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.DialogVisibility.cs');

// The body of a method, from its declaration to the line that closes it at the declaration's indent.
function method(source, declaration) {
  const at = source.indexOf(declaration);
  assert.ok(at >= 0, `the smoke has ${declaration}`);
  const indent = source.slice(source.lastIndexOf('\n', at) + 1, at).match(/^\s*/u)[0];
  const end = source.indexOf(`\n${indent}}`, at);
  assert.ok(end > at, `${declaration} has an end`);
  return source.slice(at, end);
}

test('the smoke looks at the open dialogs for as long as it runs', () => {
  const run = method(smoke, 'internal async Task<bool> RunUiSmokeIfRequestedAsync()');
  assert.match(run, /dialogLooks\.Tick \+= \(_, _\) => SmokeLookAtOpenDialogs\(\);/u);
  assert.match(run, /dialogLooks\.Start\(\);\s+try/u, 'the looks begin before the first scenario');

  // Every dialog that is open, in the main window and in a window a scenario opened one in.
  const look = method(looking, 'private void SmokeLookAtOpenDialogs()');
  assert.match(look, /RootGrid\.XamlRoot/u);
  assert.match(look, /SmokeDialogRoots/u);
  assert.match(look, /VisualTreeHelper\.GetOpenPopupsForXamlRoot\(root\)/u);
  assert.match(look, /popup\.Child is ContentDialog dialog/u);
  // Once in a look: a finding counts when two looks in a row made it.
  assert.match(look, /!open\.Exists\(seen => ReferenceEquals\(seen, dialog\)\)/u);
  assert.match(method(looking, 'private static void SmokeLookAtDialog(ContentDialog dialog)'), /SmokeDialogLooks\.Look\(dialog, SmokeDialogName\(dialog\), findings, controls\)/u);
});

test('a dialog a scenario opens is looked at twice before the scenario goes on', () => {
  // Most scenarios open a dialog, check it and close it within a moment: without this they would be between two
  // ticks of the timer.
  const open = method(smoke, 'private static async Task<ContentDialog> SmokeOpenDialogAsync(XamlRoot root, string title, int timeoutSeconds = 10)');
  assert.match(open, /await SmokeHoldDialogAsync\(dialog\);\s+return dialog;/u);
  const hold = method(looking, 'private static async Task SmokeHoldDialogAsync(ContentDialog dialog)');
  assert.equal(hold.match(/SmokeLookAtDialog\(dialog\);/gu)?.length, 2);
  assert.match(hold, /SmokeLookAtDialog\(dialog\);\s+await Task\.Delay\(150\);\s+SmokeLookAtDialog\(dialog\);/u);
  assert.match(hold, /SmokeDialogRoots\.Add\(root\)/u, 'the window the dialog is in is looked at from then on');
});

test('a look holds each control to the parts of the dialog that show it, and each button to its text', () => {
  // A dialog's card, with its content presenter; a window's content, without one. One walk for both.
  const dialogFindings = method(looking, 'private static (List<string> Findings, int Controls) SmokeDialogFindings(ContentDialog dialog)');
  assert.match(dialogFindings, /return SmokeFindings\(card, SmokeDescendants<ContentPresenter>\(card\)\.FirstOrDefault\(presenter => presenter\.Name == "Content"\)\);/u);
  const findings = method(looking, 'private static (List<string> Findings, int Controls) SmokeFindings(FrameworkElement card, ContentPresenter? content)');
  assert.match(findings, /DialogVisibility\.CutOff\(/u);
  assert.match(findings, /DialogVisibility\.TextCutOff\(text\.Label, text\.TextWidth, text\.Room\)/u);
  // The card, for the buttons; the presenter of the content, which cuts off content that is larger than it.
  assert.match(findings, /Walk\(card, \[new SmokeDialogView\(card, SmokeOwnBox\(card\), true, true\)\]\);/u);
  assert.match(findings, /ReferenceEquals\(element, content\)/u, 'the content presenter, where there is one, is a view of its own');
  assert.match(findings, /if \(tooWide \|\| tooTall\) inside = \[\.\. views, new SmokeDialogView\(element, room, tooWide, tooTall\)\];/u);
  // What scrolls can be scrolled to that way, and is cut off the other way by the scroller's own edges.
  assert.match(findings, /view with \{ Across = view\.Across && !across, Down = view\.Down && !down \}/u);
  assert.match(findings, /new SmokeDialogView\(scroller, SmokeOwnBox\(scroller\), !across, !down\)/u);
  assert.match(findings, /if \(across \|\| down\) Hold\(scroller, views\);/u);
  // The controls that are held, and what is passed over.
  assert.match(findings, /element is ButtonBase or ComboBox or TextBox or PasswordBox or NumberBox or AutoSuggestBox\s+or ToggleSwitch or Slider or RichEditBox/u);
  assert.match(findings, /element\.Visibility != Visibility\.Visible \|\| element\.Opacity <= 0/u);

  // The room a button has for its text is what the comparison's own check goes by.
  const text = method(looking, 'private static (string Label, double TextWidth, double Room)? SmokeButtonText(FrameworkElement control)');
  assert.match(text, /button\.ActualWidth - button\.Padding\.Left - button\.Padding\.Right\s+- button\.BorderThickness\.Left - button\.BorderThickness\.Right/u);
  assert.match(text, /button is CheckBox or RadioButton/u, 'a check box and a choice wrap their text');
  assert.match(text, /shown\.TextWrapping != TextWrapping\.NoWrap \|\| shown\.TextTrimming != TextTrimming\.None/u);
});

test('a finding fails the run, and so does a run that looked at nothing', () => {
  const run = method(smoke, 'internal async Task<bool> RunUiSmokeIfRequestedAsync()');
  // Inside the try: what it throws is the run's failure. After every scenario: it tells of all of them.
  const tried = run.slice(run.indexOf('try'), run.indexOf('catch (Exception exception) { failure = exception.ToString(); }'));
  assert.match(tried, /await CheckpointAsync\("dialog-visibility"\);\s+dialogLooks\.Stop\(\);\s+SmokeAssertDialogsShowTheirControls\(\);\s+\}\s*$/u);
  // Dedicated short runs also assert visibility before returning. The full pass ends after reconnect.
  const reconnect = tried.indexOf('SmokeServiceReconnectAsync(results)');
  assert.ok(reconnect >= 0 && reconnect < tried.lastIndexOf('SmokeAssertDialogsShowTheirControls()'));
  // The report has what was looked at whether the run passed or not.
  const after = run.slice(run.indexOf('finally'));
  assert.match(after, /dialogLooks\.Stop\(\);\s+results\.Add\(SmokeDialogVisibilityResult\(\)\);/u);

  const fails = method(looking, 'private static void SmokeAssertDialogsShowTheirControls()');
  assert.match(fails, /SmokeAssert\(looks\.Findings\.Count == 0,/u);
  assert.match(fails, /string\.Join\("\\n  ", looks\.Findings\)/u, 'every finding is in the message');
  assert.match(fails, /SmokeAssert\(looks\.DialogsLookedAtTwice >= 5 && looks\.Controls >= 20,/u);
  const result = method(looking, 'private static object SmokeDialogVisibilityResult()');
  for (const field of ['scenario = "dialog-visibility"', 'dialogs = looks.Dialogs', 'lookedAtTwice = looks.DialogsLookedAtTwice',
    'controls = looks.Controls', 'titles = looks.TitlesLookedAtTwice', 'findings = looks.Findings', 'failedLooks = _smokeDialogLookErrors']) {
    assert.ok(result.includes(field), `the report has ${field}`);
  }
});

test('a look that cannot be finished is counted and never ends the run', () => {
  // A dialog can close between two steps of a look. An exception out of a timer's tick would end the app.
  const look = method(looking, 'private void SmokeLookAtOpenDialogs()');
  assert.equal(look.match(/catch \(Exception exception\)/gu)?.length, 4);
  assert.equal(look.match(/SmokeDialogLookFailed\(exception\);/gu)?.length, 4);
  assert.doesNotMatch(look, /SmokeAssert\(/u);
  assert.match(method(looking, 'private static async Task SmokeHoldDialogAsync(ContentDialog dialog)'), /catch \(Exception exception\)\s+\{\s+SmokeDialogLookFailed\(exception\);/u);
});

test('the conflict prompt in a short window is held to the same rules', () => {
  const polish = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Polish.cs');
  const short = method(polish, 'private async Task SmokeConflictPromptInAShortWindowAsync(string root)');
  assert.match(short, /await SmokeHoldDialogAsync\(dialog\);\s+var \(cutOff, held\) = SmokeDialogFindings\(dialog\);/u);
  assert.match(short, /SmokeAssert\(held >= fewest,/u);
  assert.match(short, /SmokeAssert\(cutOff\.Count == 0,/u);
  // Five controls at least with three choices, seven with all five, also once the prompt is reused.
  assert.match(short, /await CheckInViewAsync\("with three choices", 5\);/u);
  assert.match(short, /await CheckInViewAsync\("with all five choices", 7\);/u);
  assert.match(short, /await CheckInViewAsync\("reused, with all five choices", 7\);/u);
});

test('the script says what was looked at, and the check is described where the smoke is', () => {
  const script = read('scripts/smoke-winui-ui.ps1');
  assert.match(script, /\$_\.scenario -eq 'dialog-visibility'/u);
  assert.match(script, /Dialogs held to showing their controls:/u);
  const verification = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(verification, /`dialog-visibility`/u);
  assert.match(verification, /SimpleFile\.Core's `DialogVisibility`|`DialogVisibility`/u);
  assert.match(verification, /two looks in a row/u);
  assert.match(verification, /Running text is not held/u, 'what the check does not cover is said');
});

test('the app\'s own windows are looked at as dialogs are, the duplicate checker among them', () => {
  // The duplicate checker is a window, not a dialog: its results had to be stretched to show each group's buttons,
  // and the look at dialogs never saw it.
  const look = method(looking, 'private void SmokeLookAtOpenDialogs()');
  assert.match(look, /foreach \(var window in SecondaryWindowChrome\.OpenWindows\(\)\)\s+\{\s+try\s+\{\s+SmokeLookAtWindow\(window\);/u);
  const window = method(looking, 'private static void SmokeLookAtWindow(Window window)');
  assert.match(window, /SmokeFindings\(root, content: null\)/u);
  assert.match(window, /SmokeDialogLooks\.Look\(window, "Window: "/u);
  assert.match(read('src-winui/SimpleFile.App/SecondaryWindowChrome.cs'), /public static IReadOnlyList<Window> OpenWindows\(\)/u);

  // The duplicate checker's scenario holds its window to the rules at a small size, and fails on a finding.
  const duplicates = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Duplicates.cs');
  assert.match(duplicates, /SecondaryWindowChrome\.Resize\(dialog, 620, 520\);/u);
  assert.match(duplicates, /var \(cutOff, held\) = SmokeFindings\(page, content: null\);/u);
  assert.match(duplicates, /SmokeAssert\(cutOff\.Count == 0,/u);
  assert.match(duplicates, /scenario = "duplicate-checker"/u);
  assert.match(smoke, /await CheckpointAsync\("duplicate-checker"\);\s+await SmokeDuplicateCheckerAsync\(root, results\);/u);
  assert.match(read('docs/development/WINUI_RUNTIME_VERIFICATION.md'), /`duplicate-checker`/u);
});
