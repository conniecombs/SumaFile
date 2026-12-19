import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

// The queue of the Transfers window starts tasks by the drives they touch. The rule (how many tasks a drive
// takes, which task goes next) is the app's and has unit tests; the drives are the file service's and have
// theirs. These checks hold the two together: the request, what it answers, and the place the window asks.
const root = fileURLToPath(new URL('../..', import.meta.url));
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the file service answers the drives of a transfer off the session loop', () => {
  const commands = JSON.parse(read('ipc/schema/v1/commands.json')).methods;
  assert.deepEqual(commands.transfer_drives.params, { sources: 'string[]', destination: 'string' });
  assert.equal(commands.transfer_drives.result, 'TransferDrive[]');
  const drive = JSON.parse(read('ipc/schema/v1/types.json')).types.TransferDrive;
  assert.deepEqual(drive.fields, ['id', 'kind', 'name']);

  const handlers = read('crates/simplefile-service/src/dispatch/handlers.rs');
  // A request for the drive list can wait for a drive that is slow to answer: never on the loop that reads
  // the pipe, and never in the lane the transfers run in.
  assert.match(
    handlers,
    /METHOD_TRANSFER_DRIVES => match parse_params::<TransferDrivesParams>\(request\) \{\s+Ok\(params\) => reply_blocking\(request, BlockingLane::General,/u,
  );
});

test('the kinds the service tells are the kinds the queue counts by', () => {
  const service = read('crates/simplefile-service/src/progress/adaptive.rs');
  const told = [...service.matchAll(/DriveKind::\w+ => "(\w+)",/gu)].map(match => match[1]);
  assert.deepEqual(told, ['ssd', 'hdd', 'removable', 'optical', 'network', 'unknown']);

  const queue = read('src-winui/SimpleFile.Core/TransferManagerViewModel.cs');
  const one = queue.match(/drive\.Kind is ((?:"\w+"(?: or )?)+) \? 1 : 2/u);
  assert.ok(one, 'the kinds that take one task at a time');
  const single = [...one[1].matchAll(/"(\w+)"/gu)].map(match => match[1]);
  assert.deepEqual(single, ['hdd', 'removable', 'optical']);
  for (const kind of single) {
    assert.ok(told.includes(kind), `${kind} is a kind the service tells`);
  }
});

test('the window asks the service, and stops asking when it lets go of the queue', () => {
  const window = read('src-winui/SimpleFile.App/MainWindow.xaml.cs');
  assert.match(window, /_transfer\.DriveResolver = \(sources, destination, cancellationToken\) =>/u);
  assert.match(window, /fileOps\.TransferDrivesAsync\(sources, destination, cancellationToken\)/u);
  assert.match(window, /_transfer\.DriveResolver = null;/u);
});

test('the guide says how many tasks a drive takes', () => {
  const guide = read('docs/TRANSFER_TUNING.md');
  const limits = guide.split(/^## Limits$/mu)[1]?.split(/^## /mu)[0];
  assert.ok(limits, 'the reference has a limits section');
  assert.match(limits, /(?:four|4)\s+local tasks/iu);
  assert.match(limits, /hard disks[^.]*removable[^.]*optical[^.]*\b(?:one|1)\b/iu);
  assert.match(limits, /other volumes[^.]*\b(?:two|2)\b/iu);
});
