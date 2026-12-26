# Architecture

SumaFile is a Windows file manager made of a WinUI 3 app in C#, a Rust file service the app starts
as a child process, and plugin backends that run as further child processes. This document says
which process does what, where each kind of change goes, and which contracts a change must keep.
See [Contributing](../CONTRIBUTING.md) for tools and checks and the [README](../../README.md) for a product overview.

## Overview

```text
   SumaFile.exe  (C#, WinUI 3): the window, the workspace, the IPC client, the plugin host
   and the plugins' UI assemblies
        | client                                 | client, one pipe per plugin
        | \\.\pipe\SumaFile.{session}.{pid}      | \\.\pipe\SumaFile.Plugin.{session}.{pid}.{id}
        v server                                 v server
   simplefile-service.exe  ---- client ---->  plugin backend processes
   session, dispatch, listing views,          sumafile-git-backend.exe
   transfers, search, watcher                 sumafile-remote-backend.exe
   (links simplefile-core)                    sumafile-sevenzip-backend.exe
```

Every connection carries length-prefixed JSON-RPC 2.0 over a Windows named pipe. The app is a
client of the service and of each plugin backend; the service is also a client of a backend that
serves an archive format.

The Rust side owns everything that reads or changes files and everything that is stored: folder
enumeration, sorting and filtering, file operations, transfers, archives, search, the folder
watcher, thumbnails, metadata, tags, the settings database and the updater. The C# side owns what
is on screen and the state behind it: panes, tabs, selection, commands, menus, dialogs, preview
rendering and the plugin host; its settings go through the service. The app keeps a few jobs that
need the UI process or WinRT: shell icons (`ShellIconLoader`), the Windows Search index
(`WindowsSearchService`), Open With discovery, the Windows clipboard and the folder picker.

A dedicated service isolates file operations from the window. Each named pipe accepts
local connections from the current user. Request IDs let the client match concurrent
calls with their responses. The length prefix lets each reader reject an oversized
frame before allocating memory for it.

## Processes and lifetime

### Starting the file service

`BackendSession.StartAsync` (`SimpleFile.Core`) runs when the main window is first activated.

1. `ServiceLocator.FindServiceExecutable` returns `SIMPLEFILE_SERVICE_PATH` when it names a file.
   Otherwise it looks in the app's folder and each parent, then the current directory and each
   parent, for `target\debug\simplefile-service.exe`, `target\release\simplefile-service.exe` or
   `simplefile-service.exe`.
2. It creates a job object (`JobObject.Create`), starts the service with
   `--pipe-name SumaFile.{sessionId}.{pid} --parent-pid {pid}` and assigns it to the job. A service
   that cannot be put in the job is killed and the start fails.
3. It writes a new random 32-byte token, as hex, to the service's standard input and closes it.
   The service refuses to listen without a token and rejects `--auth-token` on the command line.
4. `NamedPipeJsonClient.ConnectAsync` waits for the pipe for `Protocol.ConnectTimeout` (2 s in
   Release, 5 s in Debug). The session then calls `ipc.handshake`, `ipc.health`, `get_app_version`,
   `get_home_dir` and `list_drives` with `mode: "light"`, and keeps the answers for the workspace.

The pipe name carries the Windows session id and the app's process id, so each app process has its
own service; a service process serves one connection and exits when it ends.
`crates/simplefile-service/src/main.rs` creates the pipe with `FILE_FLAG_FIRST_PIPE_INSTANCE`, one
instance and `PIPE_REJECT_REMOTE_CLIENTS`, then sets its access control list to
`D:P(A;;GA;;;{sid})`, which grants access to the current user only. A client must still present
the token in `ipc.handshake`. The service compares it in constant time, accepts at most 64 KiB per
frame until the handshake succeeds (`PRE_HANDSHAKE_FRAME_LIMIT`) and closes the session after five
wrong tokens (`MAX_HANDSHAKE_FAILURES`).

### When either side stops

- **The app exits or crashes.** The job object has `KILL_ON_JOB_CLOSE`, so the service dies with
  the app's handle to the job. The service also holds a handle to the process named by
  `--parent-pid` and exits when it ends. The job allows silent breakaway, so programs the service
  starts (an opened document, the update installer) are not in the job and keep running.
- **The service stops.** The client fails every pending request with a transport `IpcException`
  and raises `Disconnected`. [WorkspaceConnection](../../src-winui/SimpleFile.Core/WorkspaceConnection.cs)
  calls `MainWindow.OnServiceDisconnected` to report the loss, cancel utility work and reset
  affected transfers, search and watch state. The session starts the replacement service on
  `SumaFile.{sessionId}.{pid}.{generation}` with a new token. The connection binds the new client
  to `FileOperationService`. The window restores the folder watch and starts registering plugin
  archive engines again while the workspace refreshes drives, listing views and visible panes.
  A Settings window already on screen can still save through the current workspace.
- **The window closes.** `MainWindow` saves the layout and settings, stops the plugins, then
  disposes the session: `ipc.shutdown` (1 s), a 1.5 s wait for the process, then a kill.

## The C# solution

`src-winui/SimpleFile.sln` holds six application projects and the Hello test fixture.
The [plugin workspace](https://github.com/conniecombs/sumafile-plugins) builds its own
`SumaFile.Plugins.sln`, including the starter and plugin implementation tests.

| Project | Owns | References |
| --- | --- | --- |
| `SimpleFile.Ipc` | `NamedPipeJsonClient`, `ISimpleFileIpc`, `FrameCodec`, `BinaryFrameCodec`, `Protocol`, the wire models (`Models.cs`), `IpcException` | none |
| `SimpleFile.Core` | `BackendSession`, `ServiceLocator`, `JobObject`, `ExplorerWorkspace` and its controllers, `FileOperationService`, the search, transfer and toolbar view models, command, menu and shortcut tables, settings and layout stores, startup tracing | `Ipc` |
| `SimpleFile.PluginSdk` | The contracts a plugin's UI assembly implements and receives (`IPlugin`, `IPluginHost`, ...). Versioned by `PluginSdk.Version`, not by the app; packed as `SumaFile.PluginSdk` | none |
| `SimpleFile.PluginHost` | `PluginManager`; `Discovery`, `Manifest`, `Trust`, `Install`, `Loading`, `Backend`, `Contributions` | `PluginSdk`, `Ipc`, `Core` |
| `SimpleFile.App` | The window (`MainWindow.*.cs` partial classes and XAML views), dialogs, `SettingsWindow`, the preview presenter, the WinUI side of each plugin service, the Debug-only UI smoke. Builds `SumaFile.exe` | `Core`, `PluginHost`, `PluginSdk` |
| `SimpleFile.Tests` | xUnit tests, including real plugin integration | `Ipc`, `Core`, `PluginSdk`, `PluginHost`, staged Git and Remote model DLLs |

Only `SimpleFile.App` references the Windows App SDK. The tests exercise Core directly with
fake prompts, services and UI contexts. `WinUiSourceShapeTests` still checks wiring such as
XAML bindings and event registrations. The Debug smoke driver exercises the actual controls.

### Window responsibilities and verification

`MainWindow` owns the native window, connects its controls to the current workspace and
creates the per-window presenters. Keep WinUI types, dispatch and dialog lifetimes in App.

| Area | Responsibility |
| --- | --- |
| Refresh | `WorkspaceRefreshScheduler` coalesces notifications. App supplies the dispatcher and a per-window `WorkspaceRefreshTimer`. `PaneRowUpdate` coordinates selection and renames through `WindowPaneRows`. |
| Reconnect | `WorkspaceConnection` subscribes to the current service client. App restores watch paths, drives, archives and pane contents. A superseded callback cannot take over the current connection. |
| Search and navigation | `SearchProvider` owns index probing and fallback. `SearchResultStream` batches one attempt. `SearchViewModel` checks the current intent and pane. `WorkspaceNavigationController` publishes only the current listing. |
| Breadcrumbs | `BreadcrumbPresenter` reuses buttons per pane, fits labels, and owns the single open parent or child picker. MainWindow supplies the current visit, navigation, and drop wiring. A picker loses authority on a different visit, tab, active pane or closed window. |
| Settings | `SettingsWindowHost` loads, activates and retires one modeless editor per window. A failed launch releases the editor and its utility operation. Save resolves the current workspace after a reconnect. |
| Sync review | Core's `SyncReviewPager` owns supersession and reader lifetime. A fresh page can replace a cancelled read. `SyncDialog` owns user work, control state and errors. `SyncPlan.DecideReviewedAsync` checks the displayed row and summary before applying a decision. |
| UI actions | `UiActionRunner` observes asynchronous handlers and reports unexpected failures. Handle expected cancellation and recovery where the action has the required context. |
| Transfers | Core's `TransferCoordinator` runs each pass. `TransferRunReceipt` records outcomes and eligible undo work across retries. App implements `ITransferPrompts` and `ITransferPresentation` and owns the visible queue. |
| Commands and shortcuts | `CommandDispatcher` and `ShortcutController` select actions. App binds accelerators, focus and the command palette. |
| Profiles, inspection, history and layout | App presenters and the layout controller own dialogs, selection lifetimes and gestures. Core validates which reviewed entry can be undone. |
| File list and Open with | `FileListPresentation` applies the view settings. `OpenWithChooser` owns app selection. The window supplies the current selection and runs the chosen action. |
| Transfer dialogs | `FolderTransferDialogs` and `TransferComparisonDialog` collect folder choices and present comparisons. `EngineConflictDialog` collects explicit decisions. Core rechecks the selection after review. Only the service accepts a ticket or changes files. |
| Plugins | `PluginIntegrationController`, `PluginPanelHost` and `PluginSidebarPresenter` manage per-window integration. Pending callbacks must check that their session is still current. |
| Debug smoke | `UiSmokeDriver` uses scoped probes through `IWindowProbe`. Keep the harness and probe implementations under `UiSmoke` and behind `#if DEBUG`. |

Run `npm run check:window-dependencies` for project boundaries and
`npm run check:window-architecture` for the Roslyn checks. The latter counts handwritten
Release lines in every `MainWindow` declaration regardless of filename. It reports smoke code
separately and rejects smoke declarations that reach Release. The current count and ceiling are
**14,882** lines in 67 declarations. The 20 remaining event exceptions are outside Sync.
Lower the limit in `tools/WindowArchitecture/limits.json` after extracting code.

The checks also flag methods over 150 lines, reject methods over 250 lines without a reviewed
exception, and prevent new unguarded `async void` handlers. The guard examines each method's
own awaits. Cover Core behavior with executable tests and reduce the allowance for source
checks as those tests replace them. Inspect the `--report` output before changing a limit.

The Rust service keeps the copy sequence in
[`execute.rs`](../../crates/simplefile-service/src/progress/execute.rs).
`PartialState` selects reusable evidence. A `CopyStage` holds the lease and
staging identity while the attempt opens, validates, writes and verifies the file.
`FileCopy` coordinates destination choice, bounded retries, publication
and final checks. A `PromotionReceipt` distinguishes ownership from a
content match. See the [ownership review](QUALIFICATION_0.8.4.md#file-ownership)
for failure and recovery paths.

### The workspace and its controllers

`ExplorerWorkspace` (the `ExplorerWorkspace.*.cs` partial class) is the state the window shows: two
`ExplorerPane`s with their tabs, history and selection, the settings, clipboard and undo stack. It
is a facade. Its methods forward to controllers in `SimpleFile.Core/WorkspaceControllers/`, which
receive the workspace as an argument and change its state under one lock, `ExplorerWorkspace.Gate`.

| Area | Controllers |
| --- | --- |
| Navigation and places | `WorkspaceNavigationController`, `DriveController`, `FolderTreeController`, `PlacesController` |
| Panes, tabs, selection | `DualPaneTabController`, `ClosedTabController`, `WorkspaceSelectionController` |
| Rows and columns | `ListingViewController`, `LazyColumnController`, `PaneEnrichmentController`, `FolderViewController` |
| Operations | `WorkspaceFileOpsController`, `OperationLogController`, `WorkspaceTagController` |
| Persistence | `WorkspaceLayoutController` |

The workspace raises `Changed`; `MainWindow` queues a sync and copies the state into its controls.
The workspace reaches the service through two seams. `IExplorerBackend` (drives, home, listings,
and optionally `IListingViewBackend` and `IEntryFactsBackend`) is implemented by `BackendSession`.
`FileOperationService` wraps `ISimpleFileIpc` for everything else, records operations in
`operations.jsonl` and implements `ISettingsBackend`.

Both seams have test-only stand-ins in `SimpleFile.Tests`: `FakeExplorerBackend`,
`FakeListingViewBackend` and `FakeEntryFactsBackend`; `NullIpc` and `ConfigurableIpc` for
`ISimpleFileIpc`; `FakeIpcServer`, a pipe server for `NamedPipeJsonClient`; and fakes of
`IPluginProcessLauncher`. A backend without listing views or entry facts returns `null` for those
properties; the workspace then uses `list_directory` and leaves lazy columns empty. Other tests
start the real service and the staged plugins, which must be built first.

## The Rust workspace

| Crate | Owns | Depends on |
| --- | --- | --- |
| `crates/simplefile-ipc` | Protocol constants (`PROTOCOL_VERSION`, `MAX_FRAME_BYTES`, error codes, prefixes), `frame`, the `rpc` types, generated method and event names | none |
| `crates/sumafile-transfer` | Transfer primitives: `staging`, `journal`, `reliability`, `policy`, `resources`, `tuning`, `ids`, `paths`, `path_conflict`. A leaf crate: it never depends on `simplefile-core` or `simplefile-service` | none |
| `crates/sumafile-imaging` | The thumbnail pipeline (`thumbnail`: decode, fit, scale, encode as JPEG) and the generated list of formats the media process decodes (`formats`). A leaf crate | none |
| `crates/sumafile-media-client` | The file service's side of the media process: the wire format (`protocol`), and the client that starts the process, gates and times its requests and isolates files that crash it. Standard library and `serde` only | none |
| `crates/sumafile-media` | The media process, `sumafile-media.exe`: the decoders (`decoders/`), the render functions and the request loop. It ships beside the service | `sumafile-imaging`, `sumafile-media-client` |
| `crates/sumafile-video` | The video process, `sumafile-video.exe`: video thumbnails through Windows' Media Foundation (`mf.rs`), and the rules that need no Windows (`rules`, `pixels`, `attempt`). It ships beside the service | `sumafile-imaging`, `sumafile-media-client`, `sumafile-media` |
| `crates/simplefile-core` | The domain, with no transport: `dir_list`, `listing_view`, `collation`, `file_ops`, `archive`, `preview`, thumbnails, `metadata`, `entry_facts`, `fact_cache`, `drives`, `recycle_bin`, `tags`, `smart_folders`, `settings_store`, `cleanup`, `checksum`, `compare`, `open_with`, `terminal`, `updater`, and the wire types in `models.rs` | `sumafile-transfer` |
| `crates/simplefile-service` | The process: the pipe (`main.rs`), the session loop (`session/`), `dispatch/`, `scheduler.rs`, `binary.rs`, `listing_views.rs`, `session_cache.rs`, the transfer engine (`progress.rs`, `progress/`), `search.rs`, `watcher.rs`, `shell.rs`, `plugin_archive/` | `simplefile-core`, `simplefile-ipc`, `sumafile-transfer` |
| `crates/sumafile-plugin` | The helper crate for backends: the pipe server, `plugin.handshake`, request routing, cancel flags, `HostClient` | `simplefile-ipc` |
| `crates/hello-plugin-backend` | The backend of the Hello fixture plugin the tests use | `sumafile-plugin` |

The separate `sumafile-plugins` Cargo workspace builds the 7-Zip, Git and Remote
backends, the example backend and the loopback SFTP test server. Its backends
use `sumafile-plugin` from the pinned SDK checkout. Remote also uses `sumafile-transfer`.
The host workspace retains the SDK crates and Hello backend.

## The IPC contract

### Schema first

`ipc/schema/v1` is the contract: `protocol.json` (framing, errors, handshake), `commands.json`
(every method with its parameters and result), `events.json` and `types.json` (wire types and
field names), with samples in `goldens/`. Top-level parameters are camelCase; nested objects and
results are snake_case. `scripts/generate-ipc-bindings.mjs` writes `Protocol.Generated.cs` and
`NamedPipeJsonClient.Generated.cs` in `SimpleFile.Ipc` and `protocol_generated.rs` in
`simplefile-ipc`: method and event names, binary frame tags and the C# client wrappers.

Three checks hold both sides to the schema. `npm run check:ipc-generated` fails when a generated
file differs from what the schema produces. `npm run check:ipc-schema` compares the schema with
the match arms in `crates/simplefile-service/src/dispatch/`, the generated constants and the fields
of the Rust structs. `cargo test -p simplefile-ipc` loads the same JSON.

### Framing, handshake and binary frames

A frame is a little-endian `uint32` length followed by that many bytes: one UTF-8 JSON-RPC 2.0
object, or a binary frame. Batch arrays are not used and `params` is always an object. The limit is
80 MiB in both directions (`MAX_FRAME_BYTES`, `Protocol.MaxFrameBytes`). The service ends the
session on a larger inbound frame. A result that would exceed the limit is replaced by an error
whose message starts with `RESULT_TOO_LARGE:`, and the pipe stays open.

`ipc.handshake` must be the first request. Its parameters are `protocolVersion`, `clientName`,
`authToken` and `binaryHotFrames`; the result carries `protocolVersion`, `appVersion`, `identifier`,
`methodCount`, `binaryHotFrames`, `binaryFrameVersion` and the optional `transferRequestFrames` capability. It settles the protocol version (the
service speaks 1 and answers any other with an application error), the token, and whether the
service may send binary frames. `ipc.health` and `ipc.shutdown` are the other control methods.

The largest payloads skip JSON when the client asked for binary frames, as `HandshakeParams` does
by default. A binary frame is `SFB1`, a version byte (4), a tag byte and a payload. The tags, 1 to
9 in `protocol.json`, cover `list_directory` chunks and results, search batches and results,
`operation-progress`, `file-change`, thumbnail results and listing view pages.
`crates/simplefile-service/src/binary.rs` encodes and `BinaryFrameCodec.cs` decodes, so a change to
an encoded type changes both; the client rejects a version other than
`Protocol.BinaryFrameVersion`. Each message keeps its JSON form for a client that did not ask.

When negotiated, an oversized copy or move request travels in adjacent `SFT1` frames
under the client write lock. Each carries the total JSON byte count and the offset as
little-endian 32-bit integers, then up to 8 MiB of data. The service accepts up to
40 parts, 320 MiB and 60 seconds per request. An invalid or interrupted upload ends
the session before dispatch. A complete upload runs as a single transfer.

Large partial outcomes use ordered `transfer-results` events for committed, skipped,
failed, pending and kept files. Each page identifies the operation, collection and
starting offset. The terminal error carries `stream_counts`. The client rejects gaps,
overlaps and missing tails before offering Undo or Retry. Large change lists within
a committed folder also travel in chunks.

The [receipt sequences](../../ipc/schema/v1/goldens/transfer-receipts.sequences.json)
are shared by the service and the WinUI client. The Rust tests send actual
framed replies with smaller chunk thresholds and compare each message with
the fixture. The C# tests replay them through a named pipe with fresh request
and operation IDs. When changing a receipt, check both the frame order and
the client's decisions about Retry and Undo.

### How the service runs a request

The session loop (`session/mod.rs`) reads a frame and calls `dispatch`, which returns a `Dispatch`
value: an immediate reply, or work to run off the loop so the loop keeps reading frames, cancels
included. All outbound frames pass through one writer task (`session/io.rs`). `BlockingScheduler`
(`scheduler.rs`) runs the work on lanes. The general lane has one permit per core, at least two.
Background work (folder sizes, thumbnails, facts, scans) has one permit fewer and waits, for a
bounded time, while foreground work such as a listing or a search runs. Transfers and archive jobs
share a separate lane with eight permits by default. The app normally starts four transfers.
A paused transfer releases its active slot in the app but retains its service permit.
Settings reads and writes use the serial `InOrder` lane. Ordinary creates and renames
use `General`. Both keep blocking work off the session loop.

### Errors

| Code | Meaning |
| --- | --- |
| `-32700` | The frame is not valid JSON; the session continues |
| `-32600` | Invalid request: not JSON-RPC 2.0, a method before the handshake, a wrong token, a second handshake |
| `-32601` | Unknown method |
| `-32602` | Parameters do not match the method |
| `-32000` | Application error: the `Err(String)` of the domain function, message unchanged |
| `-32001` | Host-owned: the app must do this itself (`select_directory`) |

Application errors are told apart by message prefix: `CONFLICT:`, `TRASH_UNAVAILABLE:`,
`RESULT_TOO_LARGE:` and `HOST_OWNED:`. In C# an error is an `IpcException` with `Code`, `Kind` and
`IsConflict`, `IsTrashUnavailable`, `IsResultTooLarge`, `IsHostOwned`; a broken pipe has kind
`Transport`.

### Events and requests in the other direction

Events are notifications, sent with `EventSink` (`session/jobs.rs`) and received with
`ISimpleFileIpc.On<T>(Protocol.<Name>Event, handler)`: `list_directory.chunk`,
`listing-view-changed`, `entry-facts`, `file-change`, `operation-progress`, `transfer-tuning`,
`transfer-changes`, `search-results-batch`, `search-complete` and `update-chunk`. Several pieces of work can be in
flight, so an event says whose it is: `list_directory.chunk` carries the JSON-RPC id of its
request, a view delta the view id, and progress, tuning, search and fact events the operation,
search or request id of their work. The file service never sends a request to the app;
`NamedPipeJsonClient.OnRequest` exists for plugin backends, which call the host's `host.*` methods
over their own pipe (`PluginHostMethods`).

### Live search ordering

When the app requests batches for a named search, it also sends `stream_order: true`
beside `options`. For up to 50,000 hits, the terminal reply then carries only
`{ "order": [ … ] }`. Each number is the zero-based position of a hit in the
concatenated batches. The service sorts by directory and name with arrival order
as the tie breaker. The app checks the completion count and requires every position
exactly once. A missing batch or invalid permutation fails the search. With no
opt-in the reply still contains the sorted rows. The app accepts that original
response in JSON and in binary form.

### Cancellation

There is no JSON-RPC cancel. Cancelling the `CancellationToken` of a client call only stops the
caller waiting; the service keeps working. Work is stopped with a named command.
`cancel_operation` (transfers and archive jobs, by `operationId`), `cancel_search` (`searchId`) and
`cancel_entry_facts` (`requestId`) name the work they stop. `cancel_disk_cleanup` and
`cancel_duplicate_check` take an optional `operationId` and stop every such scan without one.
`cancel_folder_size`, `cancel_folder_item_count` and `cancel_folder_metrics` take an optional
`path`: with it they stop the requests for that folder, without it every running request of the
kind. The
service registers an id before it starts the work, so a cancel sent straight after the request
finds it. When the connection ends, it cancels the session's transfers, searches, scans and folder size
and count requests.

### Adding a method

1. Declare it in `ipc/schema/v1/commands.json` and raise `domainMethodCount`. Add new wire types to
   `types.json` and new events to `events.json`.
2. In `scripts/generate-ipc-bindings.mjs`, add its C# wrapper to `wrappers`, or name it in
   `manualClientMethods` and write the wrapper in `NamedPipeJsonClient.cs`. The generator refuses
   a method it has no entry for.
3. Run `npm run generate:ipc-bindings`. Never edit a generated file.
4. Add the method to `ISimpleFileIpc` and to `NullIpc` in the tests, and the models to `Models.cs`
   and `crates/simplefile-core/src/models.rs`.
5. Implement it: the logic in `simplefile-core`, the parameter struct in `dispatch/params.rs`, and
   a `METHOD_<NAME> =>` arm in `dispatch/handlers.rs`. Use `reply_blocking` for anything that can
   block: a folder walk, a network path, another process.
6. Name the method in [the parity checklist](PARITY_GATE.md). Both the schema and parity
   checks read the expected count from `commands.json`. Keep each type and event's `source`
   pointed at the current Rust file or files. The schema check reports all declared events
   separately from the subset it requires even if an event disappears from the schema.
7. Run `npm run check`, `npm run check:rust` and `npm run check:winui`.

Within protocol version 1 a method keeps its name and a change only adds methods or optional
fields; a rename needs a new protocol version (`protocol.json`, `compatibility`).

## Listing

A pane does not receive a folder and sort it. The service holds a **listing view** per pane
(`crates/simplefile-core/src/listing_view.rs`, `crates/simplefile-service/src/listing_views.rs`,
`session/listing_jobs.rs`): the folder's entries in the order and with the filter the pane named.

- `open_listing_view` enumerates the folder and returns the first page, or only re-sorts when the
  view already shows that folder. While a slow folder is being enumerated, its first two chunks
  arrive as `list_directory.chunk` previews. A later open of a view id supersedes an earlier one.
- `get_listing_view_range` returns rows by offset, at most 8,192 per request (`MAX_PAGE_ROWS`).
  `ListingViewController` requests 256 rows first. At 16,384 entries,
  or 2,048 matches with an active folder filter, `ListingWindow` keeps
  256-row pages when the service can sort the view and no label filter
  is active. The ordinary working set is eight pages. It can
  grow for a pinned selection. Smaller folders and client-side sorts can still
  fill in batches of 4,096. Select All can explicitly materialize a folder.
- A change arrives as a `ListingViewDelta`: inserts, removals and updates by row index, with the
  view's revision, which comes from one counter per session. A refresh that changes more than 256
  rows (`MAX_DELTA_CHANGES`) reports `reset`, and the pane reads its pages again.
  A metadata-only delta can replace individual loaded pages without resetting
  the viewport. Rows in a new folder or sort get a new view identity even if
  the total number of files stays the same.
- The service sorts by name, size, dates, attributes, extension and type, in the app's locale
  (`collation.rs`). The pane sorts by any other column itself (`PaneListing.IsServiceSortColumn`).

Changing only the filter reuses the ordered row indices in `listing_view.rs`.
The service matches the final listing and the progressive preview using
`listing_filter.rs`. The client uses `FolderFilter` for in-memory views.
Both test suites read [the same examples](../../ipc/fixtures/folder-filters.json).

`VirtualFileRows` gives List and Details the service's full row count. A
placeholder can be scrolled to but cannot be selected as a file. Selection
follows paths, including after sorting. An ordinary `FileRow` formats dates,
file sizes, types and parent folders when needed, holding the original
formatting choices and pending metadata state for comparison. Search uses
`VirtualSearchRows` above 512 hits. Its 128-row sample is for layout.
The searchable result set still includes all published hits.

[WinUI container recycling](https://learn.microsoft.com/en-us/windows/apps/develop/performance/optimize-gridview-and-listview)
lets the file controls reuse their templates. `FileContainerCache` keeps a
separate bounded pool per list. An outgoing row that is still loaded waits
for `Unloaded`. The list prepares the new binding and selection. Changing
memory budgets, clearing session caches and low-memory signals release spare
controls. The [desktop tests](WINUI_RUNTIME_VERIFICATION.md#desktop-scenarios)
check visible text, container bindings, selection and metadata across changes.

`SessionCache` (`session_cache.rs`) keeps listings, entry information, metadata, folder metrics and
thumbnails in memory for the session, each stamped with the size and modified time of its path.
Network paths are never cached. A cached listing older than 10 s (`DIRECTORY_LISTING_MAX_AGE`) is
shown at once and enumerated again behind the view. Watcher events and mutating commands
invalidate the affected paths.

`SessionCachePolicy` sets byte limits across the service, thumbnail and
shell icon caches and recent local filename queries. `SessionMemory` reads
the saved choice and checks for pressure every ten seconds. The configured
limit excludes visible controls, active work and disk storage.

The watcher (`watcher.rs`, `watcher/engine.rs`, `watcher/coalesce.rs`) follows the folders of the
visible panes, without subfolders. The app names them with `watch_directory` (`paths`) each time
they change and skips network paths, archives and the Recycle Bin. One thread per session reads
every watched folder from one I/O completion port; it starts with the first request and ends with
the session. A request names the whole set: folders already watched stay watched without a gap, new
ones are opened on that thread and the others are let go, and the session awaits the answer
instead of waiting on a disk. A folder that cannot be watched fails the request and leaves the set
as it was.

- Each folder has one `ReadDirectoryChangesExW` request outstanding, with a 64 KB buffer. Its
  extended records carry each entry's size, dates and attributes, so a changed row is built from
  the record (`file_entry_from_watched_facts`) and the entry is not opened. A reparse point (a
  link, a cloud placeholder) is still read, as the record does not say what it points to. A file
  system without the extended records is asked in the plain form, and then every changed entry is
  read.
- Changes are gathered for 150 ms after the last one, 500 ms after the first at the latest. The
  last state of each path updates the open views of its folder. Files ending in
  `.tmp`, `.part` or `.crdownload` and the shell files `desktop.ini`, `Thumbs.db` and
  `.DS_Store` skip the separate `file-change` event. A download can finish without
  leaving its old row in the list or starting a workflow on a partial file.
- The two records of a rename become one change. The views get one delta for it, whose arriving
  row carries `renamed_from` (the name it had); the app moves its selection from the old path to
  the new one. For ordinary names, `file-change` reports both paths, the new one first.
- More than 512 pending paths in one folder, or a buffer the system reports as run over, become
  one `modify` of that folder itself. The service then enumerates the folder again for its views
  and sends what differs. Only that folder is read again.
- On a change, the window invalidates the affected thumbnails and icons even during
  search. The selected file's preview checks its size and timestamp after a quiet period.
  A listing that needs a separate refresh collects changes for 350 ms after the last
  event, up to 1.4 seconds from the first. If a refresh is running, new changes wait for
  the next batch. Closing the window cancels both the wait and any outstanding refresh.
- A watched folder that is deleted, renamed or moved, or whose volume leaves, is told as `gone`
  with its own path, and is no longer watched. A deleted folder fails its pending read at once. A
  renamed or moved one keeps its handle and reports nothing about itself, so each folder is asked
  every two seconds whether it is still at the path it was opened at. The app then shows the
  nearest folder above that still exists (`ExplorerWorkspace.LeaveGoneFolderAsync`), or the same
  folder again when it was removed and made again. The views of a gone folder keep their rows,
  but the next open of each enumerates (`ListingViews::mark_folder_gone`): the rows are not
  shown again as they are, and are not handed to the cache.

A folder that is not watched changes on screen only when the app refreshes it, as it does after
its own operations.
`list_directory`, which streams a whole folder in chunks, remains for backends without views.

## Search everywhere

`FileNameCatalog` keeps a private SQLite database for opted-in locations.
`FileNameMonitor` watches a location during its initial scan and reconciles
changes that arrive before the scan commits. Replacing a watched directory
requires a new watch on the replacement. Scans skip the app's private
directory and the catalog itself. Cancelling preserves the last complete
index. The dialog combines indexed local names with Windows results.
Folder content searches and fallback scans use the live search path.

## On-demand column values

Columns that cost a read per entry are **entry facts**: `folder_size`, `item_count`, `dimensions`,
`duration`, `date_taken`, `camera`, `pages`.

- **Request.** `LazyColumnController` asks for the rows on screen plus a look-ahead of 24 rows, at
  most 64 paths per request, when `MainWindow` reports the viewport (120 ms after the last scroll).
  It can read one cell or wait for a complete listing revision before calculating a whole column.
  Whole-folder sorts request batches of up to 64 and wait for Windows fallbacks before fetching the next
  batch. Progress updates are coalesced to avoid re-sorting the list on every response. Navigating away,
  choosing another column or stopping cancels that pane's read. A network location requires a click or
  an explicit calculation. `get_entry_facts` takes a request id, paths and kinds. Values come back as
  `entry-facts` notifications in batches of 16 or after 50 ms. A new request with the same id, or
  `cancel_entry_facts`, stops the earlier one.
- **Readers.** Folder facts come from one folder-metrics walk per folder. File facts are read by
  `crates/simplefile-core/src/entry_facts.rs`: image dimensions, audio and video duration, Exif
  date and camera, PDF page count. A fact's state is `ready`, `none`, `unsupported` or `failed`.
  Per request the service takes at most 256 paths and runs two folder walks and four file reads at
  a time, on the background lane (`session/fact_jobs.rs`).
- **Cache.** `fact_cache.rs` stores file facts, failed and unsupported ones included, in the
  `entry_facts` table of `metadata.db`, valid while the file's size and modified time match.
  Folder facts use the session cache only.
- **Windows fallback.** For a duration the service reports as `unsupported`, the app asks the
  Windows property system (`MainWindow.LazyColumns.cs`), two reads at a time, and stores a result
  with `put_entry_facts`.

## The media process

SumaFile decodes some picture formats itself, for thumbnails and for the preview pane, so that
they show whatever codecs Windows has. Six common formats (JPEG, PNG, GIF, WebP, BMP) are decoded
inside the file service, by `sumafile-imaging`. The rest are decoded by a second program,
`sumafile-media.exe`, which the file service starts and owns. A file that crashes a decoder,
hangs it or exhausts memory then costs the service nothing.

**Formats.** `ipc/schema/v1/media-formats.json` lists them: Photoshop (PSD, PSB), OpenEXR,
Radiance HDR, JPEG XL, TIFF, SVG, DDS, Targa, QOI, the portable anymap family, Krita, OpenRaster
and camera RAW. `npm run generate:media-formats` writes the Rust list
(`sumafile_imaging::formats`) and the C# one (`MediaFormats`); `npm run check` fails when either is
stale. A test in `sumafile-media` fails when a listed extension has no decoder. HEIC, AVIF and
JPEG 2000 are not here: they are left to Windows' own codecs.

**Decoders** (`crates/sumafile-media/src/decoders`), one per format, picked by the file's
extension. EXR, TIFF and SVG are ported from [Oculante](https://github.com/woelper/oculante) (MIT;
its licence text ships as `LICENSE-oculante.txt`). Photoshop documents and camera RAW files are
read by SumaFile's own readers:

- A Photoshop document gives the JPEG thumbnail Photoshop saved when that is large enough, else
  its flattened image. The layers are skipped, never loaded.
- A camera RAW file gives the largest JPEG preview the camera embedded, turned the way the camera
  was held. Sensor data is not developed. The reader walks a TIFF file's directories and reads
  Fujifilm's RAF header and Canon's CR3 boxes; it does not read maker notes. A thumbnail takes a
  preview of at least half its size; the preview pane needs at least 1,000 pixels.

No decoder is a C or C++ library, and none is LGPL or GPL.

**The pixel budget.** A decoded picture may take at most 1 GiB (`limits::PIXEL_BUDGET_BYTES`):
its width times its height times its channels times the bytes of a sample. A decoder works this
out from the file's header and answers `too_large` before it reads or allocates the pixels. What
is counted, format by format:

- Targa, QOI, the anymap family, Radiance HDR, and the PNG inside a Krita or OpenRaster file: the
  picture as the `image` library returns it. The library's own allocation limit is set to the
  same 1 GiB. The PNG may be at most 512 MiB long.
- TIFF: the picture with its samples at 8, 16 or 32 bits. The `tiff` library's limits on its two
  buffers are set to 1 GiB each.
- JPEG XL: the picture as the decoder returns it. The decoder works in buffers several times that
  size. It counts them itself, against a second 1 GiB; by its own account the count is not strict.
- OpenEXR: every layer, as four float channels. A file with no colour channels is shown by its
  first channel, and the library loads every channel to get it. Before that, every layer is
  counted with all of its channels.
- DDS: the first picture at full size, as RGBA. The headers are read alone first. Then at most 16
  bytes a pixel are read from the file, and never more than 1 GiB. The other faces of a cube map,
  the other layers of an array, the other slices of a volume and the smaller mipmaps are not read.
- Photoshop: the flattened image at 8 bits a channel.
- SVG: the size the drawing is drawn at. A file longer than 16 MiB is refused unread. A
  gzip-compressed SVG is refused too: `usvg` is built without its `svgz` feature.
- Camera RAW: an embedded JPEG, by the size in the JPEG's own header. A preview over the budget,
  or longer than 64 MiB, is passed over for the next one.

The budget counts the decoded picture and nothing more. It does not count the bytes of the file a
decoder holds while it works. It does not count a library's working buffers, except where said
above: OpenEXR, for one, unpacks every channel of a block at once. It does not count the parsed
form of an SVG (`usvg` stops at one million elements) or the pictures embedded in one. It does
not count the copies made to convert, scale and encode a picture: scaling a preview that has
transparency copies the picture once. The job object's limit, below, is the guard for all of
these.

**The process.** The service finds `sumafile-media.exe` beside its own executable
(`SUMAFILE_MEDIA_HELPER` names another, for tests and development). `media_provider::install`
registers a provider with the core at service start and starts nothing; the process starts with
the first thumbnail or preview that needs it. Requests and replies cross its standard input and
output:

```text
u32 LE header length | header (UTF-8 JSON) | u32 LE body length | body
```

`{ id, method: "thumbnail", path, size }` and `{ id, method: "preview", path, maxDimension }` are
answered with `{ id, ok: true, format, width, height }` and the encoded picture as the body, or
with `{ id, ok: false, kind, error }` where `kind` is `unsupported`, `too_large`, `decode` or
`io`. A picture whose encoded bytes are over the wire's 256 MiB is answered with `too_large`.
Each request runs on its own thread, and a decoder that panics fails only its own request. The
process leaves when its input closes.

Before it reads its first request, the process sends one message with the id 0 and no body: it is
running. No request has that id.

**The client** (`sumafile-media-client`) keeps one bad file from costing more than itself:

- At most four thumbnail requests and two preview requests are with the process at a time. A
  request's timeout (20 s for a thumbnail, 60 s for a preview) therefore measures its decode.
- A request that outlasts its timeout ends the process, and its file is recorded as bad.
- When the process stops with one request in flight, that file is recorded as bad. With several,
  each is sent again with nothing else in flight, and a file that fails alone is recorded as bad.
- A bad file answers at once, without starting the process, until its size or modified time
  changes. At most 1,024 are remembered, for the life of the service.
- A process that ends, or stays silent for 15 s, before it says it is running never started. No
  request was sent to it, so no file is recorded as bad, and starting is tried again after 30 s.
  Until then these formats fall back to Windows, as they do when the process is not installed.
- The client ends the process after 120 s with nothing to do. On Windows the process runs at
  below-normal priority in a job object that limits it to 3 GiB and ends it with the service. If
  Windows refuses the job object, the process runs without the limit and the service logs it.

**In the service.** `simplefile_core::media` holds the provider registry, shaped like the archive
engine registry. `preview::generate_thumbnail` asks the provider for a media-process format and
keeps the disk thumbnail cache for both kinds. Such a thumbnail waits on another process, not on a
core, so it runs on the scheduler's media lane (`run_media`: four thumbnail permits, two preview
permits) and never holds a background permit. `render_image_preview` answers the preview pane on
the preview permits.

**In the app.** `ThumbnailRouting` (`SimpleFile.Core`) says which extensions the service makes
thumbnails for. Media-process formats load through their own gate in `FileListThumbnailHost`, two
at a time. Windows' thumbnail stays the fallback for every format. The preview pane asks the
service first for these formats, except SVG, which WinUI draws as vectors.

To add a format: add it to `media-formats.json`, run the generator, write the decoder with its
tests in `crates/sumafile-media/src/decoders`, and add its extension to the dispatch in
`decoders/mod.rs`.

## The video process

Video thumbnails are made by a second helper, `sumafile-video.exe` (`crates/sumafile-video`). It
speaks the media process's wire format, runs its request loop, and is owned by a second
`MediaClient` in the service's provider. The client's rules are the same: timeouts, bad files, a
failed start, the idle exit, the job object.

**Why a program of its own.** A video that hangs a decoder or crashes a graphics driver ends only
this process, and picture thumbnails carry on. And it needs Media Foundation, which some Windows
editions (the "N" editions) ship without. A program that needs it does not start there. Were the
picture decoders in the same program, those PCs would lose the picture formats too. So
`sumafile-media` must never depend on the `windows` crate or on `sumafile-video`; a maintenance test
(`scripts/tests/video-program.test.mjs`) holds it to that. On such a PC the video process fails to
start, the client treats that as a failed start, and video thumbnails fall back to Windows' own.
The service turns Windows' error boxes off for itself and the programs it starts
(`media_provider::quiet_error_boxes`), or each attempt there would put up a "DLL was not found" box.

**The request.** `{ id, method: "video_thumbnail", path, size, positionPercent, hardware }` is
answered with `{ id, ok: true, format: "jpeg", width, height, decoder, reason }` and the JPEG.
`decoder` is `hardware` or `software`. `reason`, present with `software`, is `turned_off`,
`no_device`, `no_hardware_decoder` or `hardware_failed`. A device that fails on three videos in a
row is rested for the next 16 requests, and for longer when it fails again, so a folder of videos
it cannot decode does not pay for two attempts a thumbnail. Which attempts are made and what
counts against the device is `attempt::run`, which is tested on every platform; `mf.rs` only
supplies the two attempts.

**One thumbnail** (`mf.rs`, Windows only). The file is opened with Media Foundation's source
reader. The reader is asked for frames in the decoder's own pixel format, with its converters off,
so a frame that is only stepped over is never converted. It seeks to the position
(`rules::position_for`: the percent of the duration, at most 250 ms before the end), and steps
forward to the first frame at or past it (`rules::choose_frame`; after three seconds the frame
reached is used). That one frame is converted to 32-bit RGB and scaled by Windows' video processor,
copied out, turned upright (`pixels::upright_rgb`) and encoded by the thumbnail pipeline. A decoder
pads a frame to its block size (1080 rows are decoded into 1088) and states which part is the
picture; only that part is taken, and the thumbnail has its shape (`rules::visible_area`).

**What "hardware" means.** A thumbnail is tried with a Direct3D 11 device first, when the request
allows it and Windows has one on a graphics card, and without it second (`attempt`). Windows'
own adapters (vendor 0x1414: its software renderer, the Basic Display Adapter, a virtual
machine's or a remote session's) are refused, flagged as software or not: on a virtual machine
without a graphics card, and on a PC whose display driver is off, the software renderer is the
main adapter and has no software flag (`attempt::decodes_video`). Windows decodes on the processor without any error when it has no hardware decoder
for a file, so the attempt alone says nothing. A frame the graphics card decoded arrives as a
Direct3D texture; one the processor decoded arrives in ordinary memory. Only the first is reported
as `hardware`. A frame the processor decoded is also converted on the processor: nothing is gained
by sending it to the graphics card and back.

**In the service.** A video extension (the `video` list of `media-formats.json`) takes the video
route in `preview::generate_thumbnail_at`. The position is part of the disk cache's key for a
video; a picture's key is unchanged. A video inside an archive is refused before its path is
resolved, so it is never unpacked for a thumbnail. `videoThumbnailsUseGpu` (on unless it holds
`false`) is read for every request and sent as `hardware`. Video thumbnails wait in their own lane
(`MediaLane::Video`, four permits: two local list thumbnails, one from a network drive, one for the
preview pane), and do not wait for foreground work.

**The counts.** The provider counts each decode by who made it and keeps the last reason for a
processor decode (`media_status.rs`). `get_media_status` answers from those counts without asking
the video process. A thumbnail that comes from the cache was not decoded and is not counted. The
log gets a line the first time each kind of decode happens: the graphics card, and the processor
for each reason. It is written as a note (`logging::note`): the service's logger keeps only
warnings and errors.

**In the app.** `FileListThumbnailHost` asks the service for a video's thumbnail with the position
of its frame, then Windows' own thumbnail. Local videos load two at a time; videos on a network
drive (`NetworkPaths`) one at a time, through a slot of their own. A video thumbnail that reaches
the front of its queue with nobody waiting (`WantedRequests`) is dropped. The preview pane's frame
picker makes the same request at 144 pixels, outside those queues: after the selection has rested
150 ms, and never more than one at a time (`LatestRequest`), so it takes one of the lane's four
permits at most. Settings shows the counts under
"Use the graphics card for video thumbnails" (`MediaStatusText`).

**What only a real PC can prove.** The test machines have no graphics card, and the test video is
uncompressed, so every automated run takes the processor path. The hardware path, a phone video's
turn, and non-square pixels are checked by hand: see
[`WINUI_RUNTIME_VERIFICATION.md`](WINUI_RUNTIME_VERIFICATION.md#video-thumbnails-on-a-real-pc).

## Plugins

[plugins.lock.json](../../plugins.lock.json) pins the plugin and SDK revisions,
six plugin versions and separate Debug and Release archive URLs. Each archive
and its metadata have SHA-256 pins. The [build](README.md#build-the-plugins) verifies the
plugin set and assembles `target/plugin-stage/<configuration>/plugins` and
`marketplace`. SumaFile builds the approval list for 7-Zip, Remote and Git.
Text Inspector, File Mix and Intelligent Auto-Tagger ship as optional offline packages.
The starter and SFTP test server stay outside the installable set.

A plugin is a folder with a `plugin.json` and up to two halves. `SimpleFile.PluginHost` runs in the
app process: `PluginDiscovery` scans `plugins\` beside the executable, `PluginManifestReader`
validates each manifest, and `PluginManager` holds every plugin's state. Contributions (commands,
context menu and toolbar items, sidebar sections, panels, row decorations, a settings page, archive
formats) are rendered from the manifest. The UI half is a .NET assembly written against
`SimpleFile.PluginSdk` and loaded into the app in its own `PluginLoadContext`. Nothing is
sandboxed, so a plugin runs only after the user consents (`PluginConsentDialog`); the decision is
stored in `plugin-approvals.json` against the manifest's hash. Plugins listed in
`plugins\bundled.json` with a matching hash are enabled without a prompt.

A plugin can supply a file pane through `IPluginFilePanes`. The bundled
remote plugin owns the FTP, FTPS and SFTP protocols. `ProviderPaneView`
presents the listing and delegates server operations to that plugin.
`PluginMarketplace` inspects local `.sfplugin` files. Package installation
and consent to run code are separate decisions. The offline catalog ships
with the app and can be replaced in the dialog by a folder chosen by the user.

The backend is a separate process. `PluginBackendHost` starts it with
`--pipe-name SumaFile.Plugin.{session}.{pid}.{pluginId} --data-dir {folder}` in its own job object
(`JobObject.CreateKillOnCloseOnly`: no breakaway, so the backend's children die with it). It
writes a new random 32-byte token, as hex, to the backend's standard input and sets
`SUMAFILE_PLUGIN_AUTH_STDIN=1`; a backend that reads it answers only a handshake that carries it.
The backend creates the pipe. The host connects with `PipeOptions.CurrentUserOnly`, checks that the
pipe's server is the process it started, and sends `plugin.handshake` with the token, allowing 5 s
to connect and 5 s for the reply. The token goes to the file service with the pipe name when the
backend's archive formats are registered.

Archive formats take a second route. The host registers a backend's formats with the service
(`register_archive_engine`). The service then connects to that backend's pipe itself, with up to
eight connections per plugin (`plugin_archive/`), and `crates/simplefile-core/src/archive/engine.rs`
consults registered engines only after every built-in format has declined a path. The 7-Zip plugin
serves `.7z` this way; without it, operations on a `.7z` fail with a note that names the plugin.

[The plugin guide](../PLUGINS.md) covers everything else: manifests, the SDK, the backend protocol,
limits, trust, signing and packaging. The wire reference is
[`ipc/schema/plugin/README.md`](../../ipc/schema/plugin/README.md).

## Transfers

Copies and moves run in the service. `copy_with_progress` and `move_with_progress` register their
operation id in an `OperationRegistry` and run on the transfer lane. `progress.rs` and
`progress/plan.rs`, `execute.rs` and `parallel.rs` plan destinations, copy files and coordinate the
workers: one coordinator owns ordering, aggregate progress and the active-file list, and a failed
or conflicting file is recorded while the rest of the selection continues. Progress is reported as
`operation-progress`, scheduler decisions as `transfer-tuning`.

Core's [admission rule](../../src-winui/SimpleFile.Core/TransferAdmission.cs)
returns eligibility and the reason to wait. The manager recalculates available slots in
`PumpQueue`, starts the first eligible job and refreshes the waiting rows after state changes.
The [shared limits fixture](../../ipc/fixtures/transfer-limits.json) distinguishes the default
four active transfers from the eight service permits. A paused running job releases active
and drive capacity while keeping its paths and service permit.

The service separates four decisions from I/O and event delivery.

- [Stopped batches](../../crates/simplefile-service/src/progress/stopped.rs) determine
  which requested sources remain pending after cancellation or drive loss.
- [Traversal](../../crates/simplefile-service/src/progress/parallel/traversal.rs) decides
  whether a directory can merge and whether to use a saved subtree.
- [Retries](../../crates/simplefile-service/src/progress/parallel/retries.rs) classify
  failures and decide when to start a deferred round.
- [Progress snapshots](../../crates/simplefile-service/src/progress/parallel/snapshots.rs)
  count bytes across retries. The coordinator samples demand before processing worker
  messages and measures throughput after processing them.

The Windows client requests individual conflict decisions for matching files.
Matching folders merge recursively. The service records newly published files and
created directories relative to each existing destination root, plus source
directories removed by a move. These changes travel with the committed result
on success, partial failure or cancellation. Large change lists arrive in ordered
`transfer-changes` notifications before the result. Undo and Redo use the recorded
paths and remove directories only while empty.

The parts that do not depend on the service live in `sumafile-transfer`, so the FTP/SFTP plugin's
backend uses the same code. Unless the policy asks for in-place writes, a file is written to
`.{name}.{hash}.sumafile-partial` beside its destination and moved into place when complete.
`journal.rs` keeps a locked ownership record next to each staged file (`.state`), and
`recover_directory` cleans up what an interrupted transfer left, touching only files whose recorded
identity matches and never a source. On FAT and exFAT, where a rename gives a file a new ID, the
record of a Replace also notes what its two files look like (`ReplaceLook`).

A running task keeps a list of the folders it writes into (`open_list.rs`:
`transfers\<task ID>.open` in the application data folder), which is deleted when the task ends
and has left nothing behind. `interrupted.rs` reads the lists that are still there:
`recover_interrupted` recovers the folders of each task that did not end, removes what no record
names when it is provably that task's and not an only copy, and reports what it did. The app asks
for this once, after its first folder is shown: the request `recover_interrupted_transfers` is
answered on the transfer lane (`interrupted_transfers.rs`), the service does the work once in its
life, and `MainWindow.ReportInterruptedTransfersAsync` puts the report in the message bar
(`InterruptedTransfersText`).

A file of 64 MiB or more keeps a record of its own with checkpoints (`resume.rs`: record version 3,
whose first line names the source's length and modified time and whose later lines say how many
bytes of the partial file were flushed, with a BLAKE3 fingerprint of each block in Checksum mode and
each stream's range for a file copied in several streams). `progress/checkpoint.rs` takes them, and
flushes the file between two of them whenever a step of bytes was written (`resume.rs`: `FlushPacer`,
whose step follows how long the flushes take); only a checkpoint writes a line. While a worker is
inside a flush it sets a flag that the coordinator reads each time it sends the files in progress
(`ActiveFile.saving` of the tuning update; in the app `ActiveFile.Saving`), which is what the readout's
"Saving to disk" goes by (`TransferProgressRateTracker`). A
file that stops is kept, not deleted (`journal/kept.rs`): the next pass that copies the same source
to the same destination takes the file over by its record and goes on, recovery leaves it alone for
seven days, and the outcome of a pass and the answer at start name what was kept. Only a cancel by
the user deletes it: the end of a client session tells each transfer that it is stopped before it
sets its cancel flag (`OperationRegistry::stop_all`). The app's side is `TransferKeptFiles`, the
row's Retry, and the request `discard_kept_files`.

Every call in these modules that changes the file system has a crash point before it
(`ops::crash_point`, compiled for tests only; `tests/crash_point_coverage.rs` fails when one is
missing). `progress/crash.rs` runs each kind of transfer in a child process, stops it at each crash
point in turn, runs recovery and checks what is left: no file lost, no half-written file under a
final name, nothing left behind, and a second run that finishes the job.
[CI maintenance](CI_MAINTENANCE.md#ci) says how CI runs them, and [INTEGRITY_RULES.md](../INTEGRITY_RULES.md)
lists what must hold for a user's files with the tests that hold each rule. The adaptive scheduler is split the same way:
`sumafile_transfer::tuning` holds the decisions as pure functions (the starting concurrency, how
throughput and write latency are read, when to try more or fewer simultaneous files), and
`progress/adaptive.rs` and `progress/tuning.rs` supply the drive kinds, the clock, the stored
policy (re-read every 5 s) and the remembered routes. See the
[transfer settings](../TRANSFER_TUNING.md) for the available modes and
[engine reference](TRANSFER_ENGINE.md#route-limits) for route limits.

### Saved transfers and history

`TransferQueueStore` saves local copy and move requests, including the
source paths and options, outside the rolling operation log. The task list
can hold a transfer before its first file. After restart, recovery asks the
user to review a saved request and checks conflicts again. New queue files
store an optional checksum on the immutable request and each source and
target pair. A row includes the job identifier and its position, so a
single page can be checked without reading the rest. The checks use the
first 64 bits of SHA-256 to detect damage. They do not authenticate a
database. State and policy can change during a job. The original schema
remains readable when neither checksum column is present. A journal summary
is not sufficient to reconstruct a transfer. `OperationHistory` reads the
journal for search, and `TransferActivity` samples in-session throughput.

## Folder sync

`SyncPlan` stages inventories and decisions in a database for the pair.
`SyncReview.cs` queries that plan by group, name and page. A first comparison
can assume two same-sized files match even when timestamps differ. Each
side retains its own timestamp when the baseline is recorded.
`SyncRun.cs` drives explicit, user-started work. `SyncCopy.cs` and `SyncDelete.cs`
recheck the paths and reviewed versions. `SyncVersions` records the location
of a retained version before changing the original. See the
[user guide](../USER_GUIDE.md#compare-a-project-with-its-backup) for comparison
methods, conflict resolution, review and recovery.

## Storage and logs

**Application data** is the first of these folders that exists: the one `SIMPLEFILE_APP_DATA_DIR`
names, then `com.simplefile.desktop`, `SumaFile` and `SimpleFile` under `%APPDATA%`, then
`SumaFile`, `com.simplefile.desktop` and `SimpleFile` under `%LOCALAPPDATA%`
(`settings_store::app_data_dir`). When none exists, the first candidate is used, which without the
override is `%APPDATA%\com.simplefile.desktop`. That identifier predates the product's rename to
SumaFile and is kept so that existing installations keep their data. The
service owns settings in this folder. The WinUI app also keeps its own
working state under `SumaFilePaths.DataDirectory`, normally
`%LOCALAPPDATA%\SumaFile`. The project launcher sets an absolute
`SIMPLEFILE_APP_DATA_DIR` and `SIMPLEFILE_METADATA_DB` to keep both
locations inside `.sumafile-local\profile`. The FTP/SFTP plugin's backend reads `metadata.db`
once, read-only, to import what earlier versions stored there
([legacy.rs](https://github.com/conniecombs/sumafile-plugins/blob/main/plugins/remote/backend/src/legacy.rs)).

| Item | Location | Notes |
| --- | --- | --- |
| `metadata.db` | The file `SIMPLEFILE_METADATA_DB` names; else the first candidate folder that already holds one; else the first candidate | SQLite, opened on first use (`settings_store.rs`). Tables: `settings` (key and value), `tags`, `file_tags`, `entry_facts` |
| `search\names.db` | WinUI data directory | Indexed names, locations and metadata |
| `sync\<pair ID>\plan.db` | WinUI data directory | Comparison history, decisions and version receipts |
| `transfer-queue\` | WinUI data directory | Unfinished local copies and moves |
| `smart_folders.json` | The application data folder | `smart_folders.rs` |
| Thumbnail cache | `%LOCALAPPDATA%\SumaFile\thumbnail-cache`, or the `thumbnailCachePath` setting | JPEG files keyed by path, modified time, size and thumbnail size; 500 MB unless `thumbnailCacheMaxMb` says otherwise, 0 disables it |
| Plugin files | `plugins\`, `plugins-data\`, `plugin-approvals.json` beside the executable | See [the plugin guide](../PLUGINS.md) |

Each app setting occupies a row of the `settings` table. At startup
`WorkspaceSettingsStore` reads a snapshot using `get_db_settings`.
Single writes can use `set_db_setting`. A multi-row save uses
`update_db_settings` in an immediate SQLite transaction. That method
compares expected values where supplied. A null update removes a row.

Settings import checks the reviewed values and stores the selected
changes and their prior values in one transaction. An import also records
a digest of each applied value for detecting later edits. A selective
restore commits the selected values and keeps the rest of the undo copy.
The binding check covers both workflows and shortcuts. An older backup
without digests requires explicit choices in the restore dialog.

Larger settings use one JSON row each. These include the last session
(`workspace-layout`), named profiles (`workspace-profiles`), per-folder view
rules (`folder-view-settings`), shortcut overrides (`shortcutOverrides`), the toolbar layout
(`commandSurface.layout`) and the transfer policy (`transfer.policy`). A plugin's settings are
rows named `plugin.<plugin id>.<key>`.

| Log | Location | Written by |
| --- | --- | --- |
| `startup.log` | `%LOCALAPPDATA%\SumaFile` | `App.LogCrash`: launch stages and unhandled exceptions |
| `startup-timing.log` | `%LOCALAPPDATA%\SumaFile` | `StartupTrace`: one line per startup stage |
| `service.log` | `%LOCALAPPDATA%\SumaFile` | `BackendSession`: each line the service writes to standard error |
| `operations.jsonl` | `%LOCALAPPDATA%\SumaFile` | `OperationJournal`: started, completed, cancelled and failed operations |
| `plugins.log` | Beside the executable | The app: plugin load errors, plugin log lines, each backend's standard error |

The same folder holds `window.json`: where the main window was when it was last closed. The app
reads it before the window is shown, which is before the file service and its settings are
there, and writes it when the window closes.

All of the logs rotate to `<name>.1`: `operations.jsonl` at 4 MiB, the others at 1 MB. The service
sends the warnings and errors of the `log` crate to its error stream (`logging.rs`), so they reach
`service.log` beside its `eprintln!` output.

Environment overrides not named above: `SIMPLEFILE_SERVICE_PATH` (the service executable),
`SIMPLEFILE_UPDATE_MANIFEST_JSON` and `SIMPLEFILE_UPDATE_MANIFEST_PATH` (the updater's manifest),
the `SUMAFILE_PLUGIN_*` variables (plugin files) and, in Debug builds, `SIMPLEFILE_UI_SMOKE_ROOT`
(runs the UI smoke).

## Startup budget

`StartupTimer` writes a line to `startup-timing.log` at each stage with the time since its scope
began. `scripts/check-winui-startup-budget.mjs` reads the latest session that reached ready and
fails when a limit is exceeded or a stage is missing:

| Stage | Limit |
| --- | --- |
| `BackendSession.Start.ready` (service started, handshake and first calls done) | 1,500 ms |
| `MainWindow.Connect.workspace-initialized` | 6,000 ms |
| `MainWindow.Connect.first-sync` | 7,000 ms |
| `MainWindow.Connect.ready` | 8,000 ms |
| Plugin discovery: the `MainWindow.Connect.plugins-*` stages together | 50 ms |

Before the workspace finishes initializing, it must report one drive inventory.
The check accepts `ExplorerWorkspace.Initialize.drives-cached` for a cached list
or `ExplorerWorkspace.Initialize.drives-light` when there is no cache. This keeps
the startup check tied to the code that populates the sidebar.

CI runs the check after the UI smoke with a plugin loaded (`.github/workflows/ci.yml`). The same
limits are in `StartupTimingBudget.cs` for the unit tests. To stay inside them, startup scans
plugins on the thread pool while the service starts, starts plugin backends only after the
discovery stages are marked, loads settings in one batch and navigates after `ready`.

## Versioning and updates

The app's version is in `src-winui/Directory.Build.props` (`Version` and `InformationalVersion`)
and is repeated in the `Cargo.toml` of `simplefile-core`, `simplefile-ipc` and
`simplefile-service`, `Cargo.lock`, `APP_DISPLAY_VERSION` in `crates/simplefile-core/src/lib.rs`,
`app.manifest`, the NSIS script, the NuGet lock files and the README.
`npm run release:prepare -- X.Y.Z --write` (`scripts/release-version.mjs`) rewrites all of them,
and `npm run check` fails when they disagree. The plugin SDK, `sumafile-plugin`,
`sumafile-transfer` and the plugins have their own versions.

`crates/simplefile-core/src/updater.rs` reads `latest-winui.json` from the latest
GitHub release. Both checks and installation restrict 0.x builds to newer
versions in the 0.x series. The app directs MSI and portable users to the
download page. Only a copy installed by Setup can run the installer in place.

The service requires a matching installer name under the repository’s
release URL. It verifies the size, SHA-256, Ed25519 signature and the version
in the installer’s Windows resources before launching it silently in the
current installation folder. The verification key comes from
`SIMPLEFILE_UPDATER_PUBLIC_KEY` at build time.
The [updater guide](UPDATER_RELEASE.md) covers keys and the manifest.
The [release runbook](../../.github/RELEASE.md) describes publication.

## Contracts a change must keep

The sections above state most of them: the schema, bindings, handlers and models agree; `Core`,
`Ipc`, `PluginSdk` and `PluginHost` stay free of WinUI types; `sumafile-transfer` and the plugin
backends stay independent of the core and the service; a handler that can block stays off the
session loop; the data folder keeps its identifier; the startup limits hold. Three more:

- A folder opens inside SumaFile. `ExplorerWorkspace.OpenPathAsync` carries whether the target is a
  folder, and only a path known to be a file is passed to `open_file`.
- Mapped network drives are ordinary drives and stay in the drive list, named by their volume
  label and carrying their share as the remote path (`crates/simplefile-core/src/drives.rs`). The
  light drive list at startup does not probe them.
- A path inside an archive is routed to the archive code before the ordinary file-system code
  (`file_ops.rs`, `dispatch/handlers.rs`).

## Where to change what

| Change | Files | Check |
| --- | --- | --- |
| An IPC method, event or wire type | [Adding a method](#adding-a-method) | `npm run check`, `npm run check:rust`, `npm run check:winui` |
| File-system behaviour: listing, file operations, archives, previews, metadata | `crates/simplefile-core/src` | `npm run check:rust` |
| Video thumbnails | [The video process](#the-video-process): `crates/sumafile-video`, `ipc/schema/v1/media-formats.json` (`video`) | `npm run check`, `npm run check:rust`, `npm run check:winui`, then the real-PC check |
| A picture format SumaFile decodes itself | [The media process](#the-media-process): `ipc/schema/v1/media-formats.json`, `crates/sumafile-media/src/decoders` | `npm run check`, `npm run check:rust`, `npm run check:winui` |
| How a request is scheduled, streamed or cancelled | `crates/simplefile-service/src/session`, `dispatch`, `scheduler.rs` | `npm run check:rust` |
| Transfers | `crates/simplefile-service/src/progress*`, `crates/sumafile-transfer`; in the app `TransferManagerViewModel` (the queue), `TransferPolicy` (options) and `TransferConflictSession` (conflicts). [Engine reference](TRANSFER_ENGINE.md) | `npm run check:rust`, `npm run check:winui` |
| Navigation, tabs, selection, sorting | `SimpleFile.Core/WorkspaceControllers`, `ExplorerWorkspace.*.cs` | `npm run check:winui` |
| Anything on screen | `SimpleFile.App` | `npm run check:winui`, `npm run smoke:winui-ui` |
| A command, shortcut or context menu item | `AppCommandCatalog.cs`, `CommandIds.cs`, `KeyboardShortcutMap.cs`, `ContextMenuBuilder.cs`. List new IDs in [the parity checklist](PARITY_GATE.md) | `npm run check`, `npm run check:winui` |
| A setting | `UiSettings.cs`, `WorkspaceSettingsStore.cs`, `SettingsWindow.*.cs` | `npm run check:winui` |
| The plugin contract | `SimpleFile.PluginSdk`, `SimpleFile.PluginHost`, `ipc/schema/plugin/v1`, `crates/sumafile-plugin`, [PLUGINS.md](../PLUGINS.md) | `npm run check`, `npm run test:maintenance`, `npm run check:winui` |
| A first-party plugin | `plugins/<name>` in `sumafile-plugins`, then update the host pin | `npm run build:plugins -- -Test`, `npm run check:rust`, `npm run check:winui` |
| The startup path | `MainWindow.ConnectAsync`, `BackendSession`, `WorkspaceSettingsStore` | `npm run smoke:winui-ui`, then `npm run check:winui-startup-budget` |
| The version | `npm run release:prepare -- X.Y.Z --write` | `npm run check` |
| Installers and the payload | `packaging/winui`, `scripts/build-winui-release.ps1` | `npm run check:winui-packaging`, the `smoke:winui-*` scripts |
