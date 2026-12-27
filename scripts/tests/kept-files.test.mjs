import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// A large file that stops is kept to be continued (crates/sumafile-transfer/src/resume.rs). The app learns of kept
// files in two places, the outcome of a pass and the answer at start, and deletes them with one request. These are
// the places that have to agree on the names: the schema, the service and the generated client.
const root = fileURLToPath(new URL('../..', import.meta.url));
// Windows checks text files out with CRLF line endings; the patterns below are written with \n.
const read = relative => readFileSync(path.join(root, relative), 'utf8').replace(/\r\n/gu, '\n');
const json = relative => JSON.parse(read(relative));

test('the schema has the request that deletes kept files, and what it answers', () => {
  const { methods } = json('ipc/schema/v1/commands.json');
  assert.deepEqual(methods.discard_kept_files.params, { checkpoints: 'TransferKept[]' });
  assert.equal(methods.discard_kept_files.result, 'KeptFilesDiscarded');
  const { types } = json('ipc/schema/v1/types.json');
  assert.deepEqual(types.KeptFilesDiscarded.fields, ['files', 'bytes', 'stale', 'busy', 'failed']);
});

test('the outcome of a pass and the answer at start name kept files', () => {
  const { types } = json('ipc/schema/v1/types.json');
  assert.ok(types.TransferBatchOutcome.fields.includes('kept_files'));
  assert.deepEqual(types.TransferKept.fields, ['source', 'destination', 'bytes', 'recordId', 'generation']);
  assert.deepEqual(types.ResumableTransfer.fields, [
    'operation',
    'destination',
    'items',
    'keptFiles',
    'keptBytes',
    'ended',
  ]);
});

test('the service handles the request and the client can send it', () => {
  const handlers = read('crates/simplefile-service/src/dispatch/handlers.rs');
  assert.match(handlers, /METHOD_DISCARD_KEPT_FILES =>/u);
  // Deleted through the transfer crate, which leaves alone what a running pass holds and what may be the only copy.
  assert.match(read('crates/simplefile-service/src/interrupted_transfers.rs'), /journal::discard_checkpoint\(/u);
  const client = read('src-winui/SimpleFile.Ipc/NamedPipeJsonClient.Generated.cs');
  assert.match(
    client,
    /Task<KeptFilesDiscarded> DiscardKeptFilesAsync\(IReadOnlyList<TransferKept> checkpoints, CancellationToken ct = default\)/u,
  );
  assert.match(read('src-winui/SimpleFile.Ipc/ISimpleFileIpc.cs'), /Task<KeptFilesDiscarded> DiscardKeptFilesAsync\(/u);
});

test('a row of the Transfers window has Retry, and the main window answers it', () => {
  const xaml = read('src-winui/SimpleFile.App/TransferProgressWindow.xaml');
  assert.match(xaml, /Click="OnRetryOperationClicked"/u);
  assert.match(xaml, /IsEnabled="\{Binding CanRetry\}"/u);
  assert.match(xaml, /AutomationProperties\.Name="\{Binding RetryLabel\}"/u);
  const window = read('src-winui/SimpleFile.App/MainWindow.FileOperations.cs');
  assert.match(window, /window\.RetryRequested \+= OnTransferRetryRequested;/u);
  // Removing a row deletes what its task kept; Retry hands it to the new row instead.
  assert.match(window, /_transfer\?\.Remove\(operation, out var kept\) == true/u);
});

test('starting Setup preserves user cancellation and prevents a duplicate launch', () => {
  const main = read('src-winui/SimpleFile.App/MainWindow.xaml.cs');
  const settings = read('src-winui/SimpleFile.App/SettingsWindow.Tools.cs');
  const host = read('src-winui/SimpleFile.App/SettingsWindowHost.cs');
  assert.doesNotMatch(main.slice(0, main.indexOf('private async void OnClosed(')) + settings + host, /StopTransfersOnClose/u);
  assert.match(settings, /await fileOps\.InstallUpdateAsync\([\s\S]*?installerStarted = true;[\s\S]*?if \(!installerStarted\) EndUpdateAction\(\);/u);
});

test('closing stops transfers, and only a cancel by the user deletes what a task kept', () => {
  const main = read('src-winui/SimpleFile.App/MainWindow.xaml.cs');
  const closed = main.slice(main.indexOf('private async void OnClosed('));
  assert.ok(closed.indexOf('StopTransfersOnClose();') > 0);
  assert.ok(closed.indexOf('StopTransfersOnClose();') < closed.indexOf('_transfer?.Reset();'));
  const transfer = read('src-winui/SimpleFile.App/MainWindow.Transfer.cs');
  assert.match(transfer, /status == TransferOperationStatus\.Cancelled && !operation\.EndedByReset/u);
  // The service's side of the same rule: the end of a session stops its transfers before it sets their flags.
  assert.match(read('crates/simplefile-service/src/session/mod.rs'), /operations\.stop_all\(\)\.await;/u);
});

test('the message at start offers to continue and to delete kept files', () => {
  const transfer = read('src-winui/SimpleFile.App/MainWindow.Transfer.cs');
  assert.match(transfer, /new Button \{ Content = "Continue" \}/u);
  assert.match(transfer, /new Button \{ Content = "Delete kept files" \}/u);
  const text = read('src-winui/SimpleFile.Core/InterruptedTransfersText.cs');
  assert.match(text, /Kept files are deleted after \{TransferKeptFiles\.DaysKept\} days\./u);
  // The number of days is the engine's.
  assert.match(read('src-winui/SimpleFile.Core/TransferKeptFiles.cs'), /public const int DaysKept = 7;/u);
  assert.match(read('crates/sumafile-transfer/src/resume.rs'), /KEEP_FOR: Duration = Duration::from_secs\(7 \* 24 \* 60 \* 60\)/u);
});

test('the UI smoke shows a row with kept files', () => {
  const transfers = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Transfers.cs');
  assert.match(transfers, /await checkpoint\("transfer-kept-files"\);/u);
  assert.match(transfers, /await SmokeTransferKeptFilesAsync\(root, view, results\);/u);
  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.KeptFiles.cs');
  assert.match(scenario, /scenario = "transfer-kept-files"/u);
  assert.match(scenario, /1 file can be continued \(3 GB kept\)/u);
  assert.match(scenario, /RowButton\(operation\.RetryLabel\) is \{ IsEnabled: true \}/u);
  assert.match(read('docs/development/WINUI_RUNTIME_VERIFICATION.md'), /`transfer-kept-files`/u);
});

test('the guide says what is kept, how it is continued and what it costs', () => {
  const guide = read('docs/TRANSFER_TUNING.md');
  assert.match(guide, /^## Large files are continued$/mu);
  for (const heading of [
    'Checkpoints',
    'When a file is kept, and when it is deleted',
    'How a kept file is found and continued',
    'In the Transfers window',
    'What is not continued',
  ]) {
    assert.ok(guide.includes(`\n### ${heading}\n`), heading);
  }
  // Verify both thresholds together, independently of the wording or line breaks.
  const resume = read('crates/sumafile-transfer/src/resume.rs');
  assert.match(resume, /RESUMABLE_FROM: u64 = 64 \* 1024 \* 1024/u);
  assert.match(resume, /CHECKPOINT_AFTER: Duration = Duration::from_secs\(15\)/u);
  assert.match(resume, /CHECKPOINT_BYTES: u64 = 64 \* 1024 \* 1024/u);
  assert.match(resume, /KEEP_FOR: Duration = Duration::from_secs\(7 \* 24 \* 60 \* 60\)/u);
  const section = guide.split('## Large files are continued\n')[1].split('\n## ')[0].replaceAll('**', '');
  assert.match(section.split('\n### ')[0], /(?:at least 64 MiB|64 MiB or (?:more|larger))/iu);
  const checkpoints = section.split('### Checkpoints\n')[1].split('\n### ')[0];
  assert.match(checkpoints, /\b15 seconds\b[^.]*\band\b[^.]*\b64 MiB\b/iu);
  assert.match(section, /\b7 days\b[^.]*\blast checkpoint\b/iu);
  assert.match(section, /last copy[^.]*\b(?:protected|preserved|kept)\b/iu);
  // What the app says is quoted as the app says it.
  const text = read('src-winui/SimpleFile.Core/TransferKeptFiles.cs');
  assert.match(text, /files can be continued \(\{TransferProgressFormatter\.FormatBytes\(bytes\)\} kept\)/u);
  assert.match(guide, /2 files can be continued \(3 GB kept\)/u);
  assert.match(guide, /\*\*Delete\s+kept files\*\*/u);
  assert.match(read('docs/CHANGELOG.md'), /\*\*Large files are continued instead of copied again\.\*\*/u);
  assert.match(read('docs/RELEASE_0.8.0.md'), /\*\*Large files are continued\.\*\*/u);
});

test('the crash sweep stops a large file at every step, and the share holds one', () => {
  const crash = read('crates/simplefile-service/src/progress/crash.rs');
  assert.match(crash, /name: "a_large_file_with_checkpoints",/u);
  assert.match(crash, /fn zero_unflushed\(/u, 'a drive that keeps the length and loses the data');
  assert.match(crash, /the checkpoints of \{\} say \{noted\} bytes are on the drive/u);
  const kept = read('crates/simplefile-service/src/progress/kept.rs');
  assert.match(kept, /fn on_a_real_share_a_held_file_is_kept_and_named_later\(\)/u);
});
