import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// "Compare with other pane…" ends in a dialog, which is WinUI code. The UI smoke is where it runs for real: the real
// file service compares a small album with a folder that holds part of it, and the window's own result dialog is
// closed, and then used to copy what is missing.
const root = fileURLToPath(new URL('../..', import.meta.url));
// Windows checks text files out with CRLF line endings; the patterns below are written with \n.
const read = relative => readFileSync(path.join(root, relative), 'utf8').replace(/\r\n/gu, '\n');

test('the UI smoke compares with the real file service and drives the real dialog', () => {
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs');
  assert.match(smoke, /CheckpointAsync\("compare-to-pane"\)/u);
  assert.match(smoke, /SmokeCompareToPaneAsync\(/u);

  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.CompareToPane.cs');
  assert.match(scenario, /scenario = "compare-to-pane"/u);
  assert.match(scenario, /fileOps\.CompareAsync\(/u, 'the service call the command makes');
  assert.match(scenario, /The comparison changed/u, 'nothing is written by a comparison');
  assert.match(scenario, /ShowComparisonAsync\(/u, "the window's own dialog");
  assert.match(scenario, /DefaultButton == ContentDialogButton\.Close/u, 'Close is the default');
  assert.match(scenario, /"CloseButton"/u);
  assert.match(scenario, /"PrimaryButton"/u, 'Copy missing files');
  assert.match(scenario, /decidedAction: /u, 'the copy starts with the answer the button gave');
  assert.match(scenario, /SmokeCaptureAsync\(/u, 'a picture of the dialog for the report');
  // "Copy missing and different files" was cut off in a third of a dialog of the usual width: every button's text
  // is measured against the room its button has.
  assert.match(scenario, /probe\.Measure\(/u);
  assert.match(scenario, /has \{room:0\} units for a text of/u);
  const window = read('src-winui/SimpleFile.App/MainWindow.TransferComparison.cs');
  assert.match(window, /new TransferComparisonDialog\(RootGrid, pickFolder \?\? PickFolderAsync\)/u);
  const dialog = read('src-winui/SimpleFile.App/TransferComparisonDialog.cs');
  assert.match(dialog, /TransferComparisonText\.ContentWidth\(/u, 'the dialog is as wide as three buttons need');
});

test('the command is where Copy to other pane is, and has a handler', () => {
  const menu = read('src-winui/SimpleFile.Core/ContextMenuBuilder.cs');
  const copy = menu.indexOf('Item("ctx-copy-to-pane"');
  const compare = menu.indexOf('Item("ctx-compare-to-pane"');
  assert.ok(copy > 0 && compare > copy, 'in the Send to menu, after Copy and Move');
  assert.match(read('src-winui/SimpleFile.Core/AppCommandCatalog.cs'), /new\("compare-to-pane", "Compare with other pane…", "View"\)/u);
  assert.match(read('src-winui/SimpleFile.App/MainWindow.CommandRouting.cs'), /\["compare-to-pane"\] = CompareWithOtherPaneAsync,/u);
});

test('the method is on the pipe, and it only reads', () => {
  const commands = JSON.parse(read('ipc/schema/v1/commands.json'));
  const method = commands.methods.compare_with_progress;
  assert.equal(method.result, 'TransferComparison');
  assert.equal(method.progressEvent, 'operation-progress');
  assert.match(method.notes, /Nothing is created, written, renamed or deleted at either side/u);
  const engine = read('crates/simplefile-service/src/progress/comparing.rs');
  assert.match(engine, /fn nothing_is_created_or_written_at_either_side\(\)/u, 'a test counts the operations');
  assert.doesNotMatch(
    engine.slice(0, engine.indexOf('#[cfg(test)]\nmod tests')),
    /fs::(write|create_dir|create_dir_all|remove_file|remove_dir|remove_dir_all|rename|copy)\(/u,
    'the comparison calls nothing that changes a file system',
  );
});

test('the scenario is in the list of what the smoke runs, and described', () => {
  const guide = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(guide, /`compare-to-pane`,/u, 'in the list of common scenarios');
  assert.match(guide, /\(the\s+`compare-to-pane` scenario\)/u, 'and under Assertions');
});

test('the transfer guide says what a comparison does and what its buttons start', () => {
  const guide = read('docs/TRANSFER_TUNING.md');
  assert.match(guide, /^## Comparing before copying$/mu);
  assert.match(guide, /\*\*Copy missing files\*\*/u);
  assert.match(guide, /\*\*Copy missing and different files\*\*/u);
  assert.match(guide, /Same size, other time/u);
});
