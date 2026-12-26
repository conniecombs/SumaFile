# SumaFile IPC schema (v1)

The contract between the WinUI app and the Rust file service: JSON-RPC over a
named pipe, with binary frames for the largest payloads. Both sides are
generated from these files and checked against them.

| File | Role |
| --- | --- |
| `v1/protocol.json` | Framing, size limits, binary frames, error codes, the handshake, cancellation, operation ids |
| `v1/commands.json` | The `methods` table covers control and ordinary domain commands. The isolated copy fixture has a separate `pilotMethods` table. |
| `v1/events.json` | Notifications. `emitted` lists the ones the service sends |
| `v1/types.json` | The wire types and their field names |
| `v1/goldens/` | Checked-in samples of requests, responses and events |
| `v1/open-with-policy.json` | The Open With policy both sides share |
| `plugin/` | The plugin protocol; see [its README](plugin/README.md) |

## Isolated local copy pilot

The ordinary handshake reports `domainMethodCount`. A service launched in
the isolated copy fixture reports the size of `pilotMethods` instead. Each
session accepts its own domain commands plus the shared control methods.

The optional restricted Explorer browser advertises an exact
`explorerBrowserMethods` list in its handshake, reports its length in
`methodCount` and sets `transferRequestFrames` to `false`. The host checks
the list on each connection. Neither peer permits unlisted domain methods.
This separate role exposes browsing and the isolated entry-fact cache.
Ordinary and copy-engine handshakes omit the list.

The [local move golden](v1/goldens/local-move.json) binds a shared session,
both parent identities and the selected source revision. Only
`submit_local_move` may accept a version 7 move. The completed receipt
uses `moved` and preserves the source file ID. Clients replay and acknowledge
via the same receipt and history methods as copies. The initial history
state is `moved`. Undo returns the file to its original vacant name.

The same command accepts an explicit version 10 proposal in an unmanaged
shared workspace or a version 4 managed installation.
A [verified move](../../docs/development/ENGINE_PILOT.md#verified-moves-between-volumes)
publishes a new identity and retains the original on the source volume.
The completed receipt uses `verifiedMove` and history starts at `moved`.
Version 7 never switches to this path automatically.

The [folder golden](v1/goldens/local-folder.json) uses `submit_local_folder`
with a version 11 ticket in an unmanaged shared workspace. It binds both
parents and the selected directory revision. One successful creation
returns `folderCreated` with a new directory identity and `undoEligible`
set to false. Replay never recreates the folder or removes its contents.

The [local replacement golden](v1/goldens/local-replace.json) shows the
separate `submit_local_replace` command. Shared NTFS pilots can accept
version 9 in unmanaged workspaces and version 3 or later managed installations.
The source and destination have
the same file name. The proposal binds both parent identities, the source
revision and the exact existing revision reviewed by the user. The engine
retains the original destination before publishing the staged file.
A completed receipt carries `published` and the new file revision. If the
reply is lost, look up the original operation ID before taking any action.

The [local copy golden](v1/goldens/local-copy-receipt.json) shows
alternative terminal outcomes for one queue ID. After a lost response,
look up that ID with `get_local_copy_receipt`. Commit the receipt and
any eligible Undo revision to history before `acknowledge_local_copy`.
Acknowledgement retains the receipt so a repeat lookup returns the same
outcome.

`get_local_copy_snapshot` reads one job without advancing it. The
[snapshot examples](v1/goldens/local-copy-snapshot.json) show the service
epoch and high-water mark across proposal, acceptance, terminal receipt
and acknowledgement. The receipt stays unchanged after acknowledgement.

The fixture uses a fresh, isolated profile on fixed NTFS. Each create-only
copy has an ordinary GUID and exclusive `.busy` lease. Flat selections use
version 4 tickets. Selections under existing input or output subfolders
require shared admission and version 5 tickets. Their proposal checksum
also covers source parent identity, destination parent identity and selected
source revision, in that order. The intent digest embeds this checksum.
The wire request and receipt shape are unchanged. Earlier readers reject
the new version. Never downgrade an accepted ticket.

A reviewed **Keep both** copy uses `submit_local_copy` with a version 8
ticket. Its checksum binds `keep-both-v1`, the operation, source, alternate
destination, both parent identities and the source and occupied file
revisions in that order. The occupied file is the original source name in
the destination folder. Only the alternate may receive a new file. The
wire result is a normal `published` copy with that exact destination.
Keep both is separate from `resolve_local_copy_conflict`, which accepts
only an explicit skip.

The service binds the staged file identity to the accepted operation before
publication. Only a verified rename through the original handle can supply an
Undo revision. Recovery preserves an accepted copy with no durable outcome
as `needsReview`, even when a file exists at the expected destination.

### Shared pilot profiles

The single-ticket fixture binds `local-copy.owner` to one queue GUID.
For multiple tickets, the fixture writes the `shared-v1` marker to that
file and launches the pilot with `SUMAFILE_COPY_PILOT_ID=shared-v1`.
Only this shared profile supports replay and admission control. Create it
with `LocalCopyPilot.CreateSharedProfile` in an empty fixture. Startup
refuses a live foreign lease, an incompatible queue, missing accepted
tickets and inconsistent history. It does not migrate an ordinary queue.

To upgrade a single-ticket v4 fixture, also set `SUMAFILE_COPY_MIGRATE_FROM`
to its original 32-character lowercase operation GUID. After migration,
omit that variable for normal shared starts. A frozen and drained profile
can pass to the [standalone engine pilot](../../docs/development/ENGINE_PILOT.md)
after the adapter exits. It uses the same pilot methods, durable history
and replay cursors. Use the new engine epoch after handoff. Disconnecting
an engine client leaves admitted copies running. An authenticated
`ipc.shutdown` requires frozen and drained admission.

For a proposed copy with an existing destination, the optional
[conflict preflight](v1/goldens/local-copy-conflict.json) returns both
file revisions through `get_local_copy_conflict`. To skip the copy,
send `resolve_local_copy_conflict` with the same epoch and operation ID,
a fresh command GUID, the returned conflict ID and version, and decision
`skip`. This is the only supported decision. The service leaves both files
unchanged and records a `failed` receipt with reason `destinationExists`.
The service rejects a stale review or a command ID reused for another
operation or version. An exact retry returns the recorded receipt.

Start [replay](v1/goldens/local-copy-page.json) with `get_local_copy_page`,
an empty `epoch`, zero for both sequences and a `limit` of 1 to 64.
Continue while `hasMore` is true. Reuse the first page's `epoch`, set
`throughSequence` to its `highWater`, and pass the last page's
`nextSequence` as `afterSequence`. This keeps new changes, including
acknowledgements, for the next scan. The epoch identifies one service
lifetime. After a restart, begin a fresh scan and deduplicate receipts
by ID. Profile change sequences and per-ticket receipt sequences are
independent.

After replay, call `wait_local_copy_change` with the current `epoch` and
the last applied sequence as `afterSequence`. An idle timeout returns that
sequence. A higher value signals that changes are available. Use
`get_local_copy_page` to read and apply them before advancing the cursor.
The service rejects an empty or stale epoch and a cursor beyond its
durable high-water mark.

The wait returns after at most three seconds of inactivity. The pilot
allows eight outstanding waits and 32 outstanding disk-backed requests
per connection. A stalled reader can delay subsequent replies. The worker
keeps one progress sample and can still persist its receipt.

Poll `get_local_copy_progress` for the latest byte counters. The
[progress examples](v1/goldens/local-copy-progress.json) show how
an inactive job returns zero counts. Samples can be skipped. Use the
snapshot or receipt to determine the outcome.

Only the reconnectable pilot engine can park a worker. The single-connection
adapter reports inactive controls and rejects pause and resume requests.
Use `get_local_copy_pause` to read the worker's pause version. Send
`set_local_copy_pause` with that `expectedVersion`, the current epoch,
the operation ID, a fresh command GUID and `paused` set to true or false.
Each accepted transition increments the pause version, starting at zero.
An exact retry returns the current state. Each copy allows up to 32 pairs.
At version 64, cancellation remains available until the worker seals publication.

The [pause examples](v1/goldens/local-copy-pause.json) distinguish a
durable request from an effective pause. `requested` is true while a
pause is pending or held. Wait for `paused` before treating the worker as
stopped. It checks before copying and again before publication. Work in
progress can finish staging and verification before reaching that point.
Cancellation wakes a paused worker. A restart retains command history and
reconciles the accepted job without resuming it. A pause never advances
the receipt stream or grants permission to publish.

For the shared-profile pilot, first project and acknowledge a published
copy receipt with Undo eligibility. Read `get_local_copy_history` with
the current epoch and operation ID. The [history examples](v1/goldens/local-copy-history.json)
show a copy at version 0, Undo at version 1 and Redo at version 2. History
has its own version. The terminal receipt stays unchanged.

Send `apply_local_copy_history` with `undo` or `redo`, the observed history
version as `expectedVersion`, a fresh command GUID, the epoch and operation ID,
and the original `receiptId` and `intentDigest`. Each new action requires
open admission. A copy allows up to 32 Undo and Redo pairs. After a lost
reply, reuse the original command identity for any retry. Query history
again for the latest state because an exact retry of a completed command
returns its recorded result. The `review` example queries the alternative
outcome of an interrupted Redo. Stop on `needsReview` and preserve the
evidence. During maintenance drain, clients can read history but cannot
initiate Undo or Redo.

To request cancellation before publication, send `cancel_local_copy`
with the active job's epoch and operation ID, a new command GUID and
`expectedVersion` 1. A true reply confirms that the service recorded the
request. Retry with the same command ID and arguments after a lost reply.
The service rejects stale or conflicting requests. If cancellation stops
the copy before it starts, the receipt records `failed` with reason
`cancelledBeforeStart`.

Call `get_local_copy_admission` before [freezing or reopening admission](v1/goldens/local-copy-admission.json).
For `set_local_copy_admission`, pass the current `epoch`, the returned
`version` as `expectedVersion`, a fresh command GUID and the desired
`frozen` value. An identical retry returns the current state.
A freeze blocks new copy admissions. Check `drained`
separately to see whether all active copy reservations have finished and
all durable destination claims have cleared. Acknowledging a `needsReview`
receipt preserves the claim. This status covers only the isolated shared
profile and cannot authorize application maintenance.

Each profile retains up to 4,096 detailed jobs, 16,384 total identities
and 4,096 freeze or reopen commands. The [retention policy](../../docs/development/ENGINE_PILOT.md#copy-limits)
preserves the original event stream, including old pinned watermarks.
The maximum sequence is 49,152. Compaction changes neither the wire
receipt nor the replay cursor.
At most 64 copy destinations may remain unresolved. Both admission calls
return an optional `capacityBlock` for new copy submissions. The value is
`catalogFull` at either job limit or `pendingFull` at the unresolved copy
limit. The job limit takes precedence when both apply. The field is
omitted when neither applies. Capacity can change without advancing the
freeze version. The service checks capacity again when accepting a new
copy. Existing jobs can still record their outcomes and acknowledge
receipts. There is no automatic eviction or reuse of an accepted ID.
Set `SUMAFILE_COPY_TEST_TRACE=1` only in the test harness that consumes
the service's publication markers on standard output.

### Run the copy tests on Windows

With the usual .NET test fixtures staged and a temporary directory on
fixed NTFS, run these commands from the repository root in PowerShell.
Use the actual build output path if you set a custom Cargo target directory.

```powershell
cargo build --locked --offline -p simplefile-service --features local-copy-pilot
cargo test --locked --offline -p simplefile-service --features local-copy-pilot --lib local_copy::
$env:SUMAFILE_COPY_TEST_SERVICE = (Resolve-Path 'target\debug\simplefile-service.exe').Path
dotnet test src-winui/SimpleFile.Tests --filter FullyQualifiedName~LocalCopy
```

The .NET tests start a real service with disposable files and stop it at
acceptance, publication, receipt and acknowledgement boundaries. They also
exercise competing claims, failed projection, duplicate delivery and a
destination replaced after success. Failed tests leave their temporary
directories for inspection. Without `SUMAFILE_COPY_TEST_SERVICE`, the
integration tests report a skip. The normal app has no pilot UI.

## Transfer receipts

A committed folder merge includes a `changes` object listing the relative
files added, directories created, and move-source directories removed. A
client must use those changes for Undo. For a large receipt, collect the
`transfer-changes` events for the operation before processing the terminal
reply. Each event identifies a result index and field. The `streamed_paths`
count lets the client check completeness on success, partial failure or
cancellation. The [wire types](v1/types.json) define both shapes.

For a large failure or cancellation, `transfer-results` events carry the
five outcome collections. Each event names its `operation_id`, `field` and
zero-based row `offset`. The array uses the field name, except `committed`
uses `results`. Check every offset and the totals in `error.data.stream_counts`
before using any receipts. The terminal collections are empty in this mode.
Successful transfers and earlier services may send committed `results` alone.

A retry request above 80 MiB can still travel as a single operation when
the service advertises `transferRequestFrames`. See [framing](v1/protocol.json)
for the SFT1 continuation format. Consecutive parts carry at most 8 MiB each
and the whole request is limited to 320 MiB. The service discards an
incomplete request on EOF, a malformed part or a 60-second timeout.

## Changing the contract

1. Edit the JSON in `v1/`.
2. Run `npm run generate:ipc-bindings`. It writes
   `src-winui/SimpleFile.Ipc/Protocol.Generated.cs`,
   `src-winui/SimpleFile.Ipc/NamedPipeJsonClient.Generated.cs` and
   `crates/simplefile-ipc/src/protocol_generated.rs`. Do not edit those by
   hand. `npm run generate:open-with-policy` does the same for the Open With
   policy.
3. Implement the handler in `crates/simplefile-service/src/dispatch/` and the
   models on both sides.

## Validation

- `npm run check:ipc-generated` and `npm run check:open-with-policy` fail when
  a generated file is not what the schema produces.
- `npm run check:ipc-schema` compares the schema with the generated C#
  constants, the service's dispatch modules, the Rust models in
  `crates/simplefile-core/src/models.rs`, and the plugin protocols.
- `cargo test -p simplefile-ipc` loads the same JSON and checks counts, casing
  and the golden samples.

The first two are part of `npm run check` and the third of `npm run check:rust`;
CI runs all of them.
[Architecture](../../docs/development/ARCHITECTURE.md) describes framing, the handshake and
the steps for adding a method in full.
