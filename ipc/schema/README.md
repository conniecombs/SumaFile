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

The [local copy golden](v1/goldens/local-copy-receipt.json) shows three
alternative terminal outcomes for one queue ID. After a lost response,
look up that ID with `get_local_copy_receipt`. Commit the receipt and
any eligible Undo revision to history before `acknowledge_local_copy`.
Acknowledgement retains the receipt so a repeat lookup returns the same
outcome.

`get_local_copy_snapshot` reads one job without advancing it. The
[snapshot examples](v1/goldens/local-copy-snapshot.json) show the service
epoch and high-water mark across proposal, acceptance, terminal receipt
and acknowledgement. The receipt stays unchanged after acknowledgement.

The fixture uses a fresh fixed NTFS profile for one create-only file. Its
version 4 queue ticket shares the ordinary GUID and exclusive `.busy` lease.
The service binds the staged file identity to the accepted operation before
publication. Only a verified rename through the original handle can supply an
Undo revision. Recovery preserves an accepted copy with no durable outcome
as `needsReview`, even when a file exists at the expected destination.

### Run the copy tests on Windows

With the usual .NET test fixtures staged and a temporary directory on
fixed NTFS, run these commands from the repository root in PowerShell.
Use the actual build output path if you set a custom Cargo target directory.

```powershell
cargo build --locked --offline -p simplefile-service --features local-copy-pilot
cargo test --locked --offline -p simplefile-service --features local-copy-pilot --lib local_copy::
$env:SUMAFILE_COPY_TEST_SERVICE = (Resolve-Path 'target\debug\simplefile-service.exe').Path
dotnet test src-winui/SimpleFile.Tests --filter FullyQualifiedName~LocalCopyPilotTests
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
