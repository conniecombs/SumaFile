import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// Pause and Resume are a button of the Transfers window, a request to the file service and a status the task
// reports. Each has its own tests; the UI smoke is where they run together, with the real window, the real pipe
// and a real copy.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the UI smoke pauses and resumes a real copy through the row\'s own button', () => {
  const transfers = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Transfers.cs');
  assert.match(transfers, /await checkpoint\("transfer-pause"\);/u);
  assert.match(transfers, /await SmokeTransferPauseAsync\(/u);
  // While the bandwidth limit of the scenarios before it is still set: the copy is slow enough to pause part-way.
  assert.ok(
    transfers.indexOf('checkpoint("transfer-pause")') < transfers.indexOf('SaveAsync(backend, new TransferPolicy())'),
    'before the settings are put back',
  );

  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.TransferPause.cs');
  assert.match(scenario, /scenario = "transfer-pause"/u);
  assert.match(scenario, /TransferWithConflictAsync\(/u, 'a transfer as the app starts it');
  assert.match(scenario, /PauseAutomationName/u, 'the button is found by the name a screen reader reads');
  assert.match(scenario, /SmokeInvoke\(/u, 'and pressed');
  assert.match(scenario, /operation\.IsPaused/u);
  assert.match(scenario, /StatusLabel == "Paused"/u);
  assert.match(scenario, /ProgressPercent/u, 'the readout stands still while the task is paused');
  assert.match(scenario, /TransferOperationStatus\.Completed/u, 'and the copy finishes after Resume');
  assert.match(scenario, /SequenceEqual\(/u, 'with the bytes of the source');
  assert.match(scenario, /SmokeCaptureAsync\(/u, 'a picture of the paused row for the report');
  // A 4 MB file in 4 MB buffers is one buffer: a file that was waiting for its bandwidth when Pause came is still
  // written while the row says Paused. The scenario copies in small buffers and pauses once bytes have arrived.
  assert.match(scenario, /BufferSizeKib = 64/u, 'buffers small enough to stop between');
  assert.match(scenario, /o\.CanPause && o\.ProgressPercent > 0/u, 'paused part-way, not before the first byte');
  assert.match(
    scenario,
    /finally\s*\{\s*await TransferPolicyStore\.SaveAsync\(backend, policy\);/u,
    'the settings of the scenarios around it are put back',
  );
});

test('the service and its schema know the two requests and the status', () => {
  const commands = JSON.parse(read('ipc/schema/v1/commands.json')).methods;
  for (const name of ['pause_operation', 'resume_operation']) {
    assert.deepEqual(commands[name].params, { operationId: 'string' });
    assert.equal(commands[name].result, 'bool');
  }
  const events = JSON.parse(read('ipc/schema/v1/events.json')).emitted;
  assert.ok(events['operation-progress'].statusValues.includes('paused'));
  const handlers = read('crates/simplefile-service/src/dispatch/handlers.rs');
  assert.match(handlers, /METHOD_PAUSE_OPERATION =>/u);
  assert.match(handlers, /METHOD_RESUME_OPERATION =>/u);
});

test('a task that waits for a drive says so with a status of its own', () => {
  const events = JSON.parse(read('ipc/schema/v1/events.json')).emitted;
  assert.ok(events['operation-progress'].statusValues.includes('waiting'));
  // The list of the type agrees with the list of the event.
  assert.deepEqual(
    JSON.parse(read('ipc/schema/v1/types.json')).enums.ProgressStatus,
    events['operation-progress'].statusValues,
  );
});

test('the guides describe it', () => {
  const smoke = read('docs/development/WINUI_RUNTIME_VERIFICATION.md');
  assert.match(smoke, /`transfer-pause`/u);
  const guide = read('docs/TRANSFER_TUNING.md');
  // Keep the anchor used by integrity rule 11. The Rust drive-swap tests and
  // the Transfers smoke exercise the guarantee and its visible status.
  const drive = guide.split(/^## A drive that drops out$/mu)[1]?.split(/^## /mu)[0];
  assert.ok(drive?.includes('Waiting for drive'), 'drive waits have a visible status');
  assert.match(drive, /original\W+(?:drive|device)/iu, 'reconnect the same device');
  const pause = guide.split(/^## Pause and resume$/mu)[1]?.split(/^## /mu)[0];
  assert.ok(pause?.includes('Pause') && pause.includes('Resume'));
  assert.match(pause, /files\W+(?:stay|remain)\s+open/iu, 'pause does not release open files');
});
