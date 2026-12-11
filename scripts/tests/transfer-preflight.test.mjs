import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// The check before a transfer starts ends in a dialog, which is WinUI code. The UI smoke is where it runs for real:
// the real file service is asked about a small tree, and the dialog for what a full FAT32 stick would answer is
// opened, cancelled and continued.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the UI smoke asks the real file service and drives the real dialog', () => {
  const smoke = read('src-winui/SimpleFile.App/MainWindow.UiSmoke.cs');
  assert.match(smoke, /CheckpointAsync\("transfer-preflight"\)/u);
  assert.match(smoke, /SmokeTransferPreflightAsync\(/u);

  const scenario = read('src-winui/SimpleFile.App/MainWindow.UiSmoke.TransferPreflight.cs');
  assert.match(scenario, /scenario = "transfer-preflight"/u);
  assert.match(scenario, /PreflightTransferAsync\(/u, 'the service call a transfer makes');
  assert.match(scenario, /AskAboutPreflightAsync\(/u, "the window's own dialog");
  assert.match(scenario, /DefaultButton == ContentDialogButton\.Close/u, 'Cancel is the default');
  assert.match(scenario, /"CloseButton"/u);
  assert.match(scenario, /"PrimaryButton"/u);
  assert.match(scenario, /SmokeCaptureAsync\(/u, 'a picture of the dialog for the report');
});

test('a transfer asks before its first pass, and the answer can end it', () => {
  const transfer = read('src-winui/SimpleFile.App/MainWindow.Transfer.cs');
  const asked = transfer.indexOf('await ConfirmPreflightAsync(');
  const conflicts = transfer.indexOf('await ChooseConflictActionAsync(');
  assert.ok(asked > 0 && conflicts > asked, 'the check comes before the question about conflicts');
  assert.match(
    transfer.slice(asked, conflicts),
    /return TransferOperationStatus\.Cancelled;/u,
    'Cancel in the dialog ends the task as cancelled',
  );
  assert.match(transfer, /PrimaryButtonText = "Continue anyway"/u);
});

test('the scenario is in the list of what the smoke runs, and described', () => {
  const guide = read('docs/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(guide, /`transfer-preflight`,/u, 'in the list of common scenarios');
  assert.match(guide, /\(the\s+`transfer-preflight` scenario\)/u, 'and under Assertions');
});

test('the transfer guide says what the check finds and what the engine does on its own', () => {
  const guide = read('docs/TRANSFER_TUNING.md');
  assert.match(guide, /^## The check before a transfer starts$/mu);
  assert.match(guide, /\*\*Continue anyway\*\*/u);
  assert.match(guide, /A full destination stops the task/u);
});
