import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// After a start SumaFile asks its file service to clean up what a transfer that was cut short left, and says in the
// message bar what was done. The window is WinUI code, so the UI smoke is where that runs for real: its scenario
// plants what a stopped copy leaves, written as the service writes it, and reads the message bar.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the UI smoke plants an interrupted copy and reads what the message bar says of it', () => {
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs');
  assert.match(smoke, /CheckpointAsync\("interrupted-transfer"\)/u);
  assert.match(smoke, /SmokeInterruptedTransferAsync\(/u);

  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.InterruptedTransfer.cs');
  assert.match(scenario, /scenario = "interrupted-transfer"/u);
  // The app's own way of asking, not a call of the smoke's own.
  assert.match(scenario, /await _transfers\.ReportInterruptedTransfersAsync\(workspace\)/u);
  assert.doesNotMatch(scenario, /RecoverInterruptedTransfersAsync\(/u);
  assert.match(scenario, /MessageBar\.IsOpen/u);
  assert.match(scenario, /1 leftover removed/u);
  assert.match(scenario, /!File\.Exists\(partial\)/u, 'the partial file is gone');
});

test('the scenario presses Continue and the copy finishes what was left', () => {
  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.InterruptedTransfer.cs');
  assert.match(scenario, /was cut short and can be continued\./u);
  assert.match(scenario, /MessageBar\.ActionButton is Button \{ Content: "Continue" \}/u);
  assert.match(scenario, /SmokeInvoke\(\(Button\)_layout\.MessageBar\.ActionButton\)/u);
  assert.match(scenario, /TransferOperationStatus\.Completed/u);
  assert.match(scenario, /SequenceEqual\(contents\)/u, 'the file arrives with the bytes of its source');
  // A finished copy puts its receipt in the bar, with an Undo button. The scenario looks for the offer's own
  // button afterwards, not for any button: asking for none could never hold.
  assert.match(scenario, /MessageBar\.ActionButton is not Button \{ Content: "Continue" \}/u);
  assert.doesNotMatch(scenario, /MessageBar\.ActionButton is null/u);
  // What the button starts is a pass of exact items: the service then recognizes what was already transferred.
  const transfer = read('src-winui/SimpleFile.App/MainWindow.Transfer.cs');
  assert.match(transfer, /TransferWithConflictAsync\(transfer\.Sources, transfer\.Destination, transfer\.Move, transfer\.Items, transfer\.Kept\)/u);
  const service = read('crates/sumafile-transfer/src/interrupted.rs');
  assert.match(service, /pub struct Resumable/u);
  assert.match(read('docs/TRANSFER_TUNING.md'), /^#### Continuing an interrupted transfer$/mu);
});

test('the scenario runs before any scenario that transfers files', () => {
  // The service cleans up once in its life, and the message names one leftover: nothing else may have been left.
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs');
  const interrupted = smoke.indexOf('CheckpointAsync("interrupted-transfer")');
  assert.ok(interrupted > smoke.indexOf('if (baseline) return true;'), 'not in the baseline run');
  for (const later of ['typing-and-columns', 'live-folder-changes', 'layout']) {
    assert.ok(interrupted < smoke.indexOf(`CheckpointAsync("${later}")`), `before ${later}`);
  }
});

test('a partial file is named as the transfer engine names it', () => {
  // .<name>.<16 hex digits>.sumafile-partial, the digits being the FNV-1a hash of the final path, a 0xff byte and
  // the task: crates/sumafile-transfer/src/staging.rs. Recovery makes the name again to know the file is the task's.
  const staging = read('crates/sumafile-transfer/src/staging.rs');
  assert.match(staging, /fnv1a_64\(&\[path_str\.as_bytes\(\), &\[0xff\], salt\.as_bytes\(\)\]\)/u);
  assert.match(staging, /0xcbf2_9ce4_8422_2325/u);
  assert.match(staging, /0x0100_0000_01b3/u);
  assert.match(staging, /format!\("\.\{key:016x\}\.sumafile-partial"\)/u);

  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.InterruptedTransfer.cs');
  assert.match(scenario, /0xcbf29ce484222325/u);
  assert.match(scenario, /0x100000001b3/u);
  assert.match(scenario, /0xff/u);
  assert.match(scenario, /\.sumafile-partial/u);
});

test('the scenario is in the list of what the smoke runs', () => {
  assert.match(read('docs/development/WINUI_RUNTIME_VERIFICATION.md'), /`interrupted-transfer`/u);
});
