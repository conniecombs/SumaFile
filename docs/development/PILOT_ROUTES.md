# Maintenance boundary for the local copy pilot

For the packaged product supervisor and its distinct queue binding, see
[Background transfers](BACKGROUND_TRANSFERS.md). The fixture commands and
its managed installation certificates apply only to the fixture.

The [opt-in Explorer client](ENGINE_EXPLORER.md) submits the qualified
copy over the existing engine connection. Its separate browser service
enforces a restricted handshake and an explicit method list on both ends.
The window binds only browsing and engine copy commands. An open window
or outstanding observer holds a participant lease that blocks maintenance.
Ordinary processes in this build participate in the Windows gate below.

## Independent windows and services

The ordinary desktop, shell entry points and ordinary service may address
arbitrary paths through commands, plugins, Sync, workflows or recovery.
They can run together. The fixture and the product background workspace
each have their own group for the engine, browser, control window,
Explorer, supervisor and clients. Windows blocks mixing these three
groups for the same account, even across sessions, installations
and profile overrides. A blocked launch must exit before opening settings,
starting helpers or creating work. Close the other group and wait for its
remaining tasks before retrying.

[WriterModeGate.cs](../../src-winui/SimpleFile.Core/WriterModeGate.cs)
and [writer_mode.rs](../../crates/simplefile-service/src/writer_mode.rs)
use one account-specific kernel object name. Ordinary processes create
or join an event, fixture participants a semaphore and the product
background participants a mutex. Windows resolves creation
and type compatibility atomically. Every participant holds its own handle
until exit. No heartbeat, process scan or stale file can release another
participant. The engine still checks each profile, operation, destination
claim, source and parent. The gate alone grants no file access.

[Workflow programs and plugin backends](../../src-winui/SimpleFile.Core/WriterChild.cs)
and [direct service launches](../../crates/simplefile-core/src/writer_child/windows.rs)
use Windows process creation with a handle allowlist. Each direct child
receives a synchronization-only copy of the account and installation
leases before it can run. Setup receives only the account lease so it
can take exclusive ownership of the installation. Plugin backends start
in their kill-on-close job with explicit standard streams. The launch
token still travels on a private pipe. A failed setup of either the job
or the lease list prevents the launch. The parent never has to reopen
a PID to finish registration.

Windows can finish releasing handles shortly after reporting exit.
During that interval the opposite launch still fails. A program may
pass an inherited handle on, extending the block until its last reference
closes. This protocol covers cooperating builds. It cannot certify older
versions, other accounts, shell associations, elevated relaunches,
detached descendants or work handed to an existing process.
Keep the disposable trees isolated. The gate does
not make overlapping ordinary writes safe or prove external settlement.

Only registered, disposable [engine pilot](ENGINE_PILOT.md) profiles qualify for
this maintenance exercise. One accepted copy belongs to its original engine
and profile until settlement. Reconnecting a client, changing versions or
losing a reply cannot transfer that job to the ordinary service.

[PilotRoutes.cs](../../src-winui/SimpleFile.Core/PilotRoutes.cs) records each
entry point's strongest effect and groups routes by owner, claim, aliases,
recovery and required evidence of shutdown. The review covers **112 ordinary
methods, 21 transfer methods and three transport methods**. The 77 other labels
identify alternate frames, direct calls, background work and lifecycle paths.
These labels are local review keys. Some reserve exclusions for unqualified
modes such as scheduled work and cloud placeholders.

`CoversEngineScope` checks exact, case-sensitive sets against the generated
[protocol](../../ipc/schema/v1/commands.json) before the coordinator proceeds.
An addition, omission, duplicate, rename or reassignment between ordinary
and pilot methods fails the check. A matching list alone cannot establish
peer identity, ownership or shutdown. In particular, a service adapter may
recognize pilot calls without owning the engine lease.

## Drain decisions

`AllowsDuringDrain` gives the upper bound for an attached status client.
The caller still has to authenticate the endpoint and bind the epoch,
operation, command and version where applicable. This helper does not
intercept dispatch or grant authority to write a profile.

| Route | During drain |
|---|---|
| `get_local_copy_admission`, `get_local_copy_snapshot`, `get_local_copy_page`, `wait_local_copy_change`, `get_local_copy_progress`, `get_local_copy_pause`, `get_local_copy_history` | Observe. Reconcile hints and progress against the durable catalog. |
| `set_local_copy_pause`, `cancel_local_copy`, `acknowledge_local_copy` | Existing captured operation only. A command reply cannot stand in for terminal evidence. ACK follows committed projection. |
| `get_local_copy_receipt` | Captured operation only. Recovery may settle an abandoned attempt. |
| `get_local_copy_conflict`, `resolve_local_copy_conflict`, `submit_local_copy`, `submit_local_move`, `submit_local_replace` | Defer. The prompt concerns a proposal. Even skip creates an acceptance, and submission can introduce fresh work. |
| `apply_local_copy_history` | Defer. Undo and Redo each require new admission, including when the original copy was captured for drain. |
| `get_local_copy_reviews` | Read the oldest outstanding terminal and history decisions, up to 64 at a time. |
| `preserve_local_copy_review` | Defer during drain. An explicit review releases only the bound reservation. No file or receipt changes. |
| `set_local_copy_admission`, `ipc.shutdown` | Reserved for lifecycle coordination. Verify actual engine exit separately. |
| All other names | Deny. This includes ordinary controls, direct writes and unknown methods. |

The [coordinator](../../src-winui/SimpleFile.Core/PilotInstallation.Drain.cs)
binds each registered participant to its profile, build, process identities
and epoch. It checks frozen admission and a contiguous catalog through a fixed
watermark. An active or paused copy, an unresolved review or a missing
terminal blocks readiness. The original v1 catalog with v4 tickets allows
drain without waiting for UI acknowledgement. Newer formats also require
matching projections and acknowledgement before managed activation.
[PilotMaintenance](../../src-winui/SimpleFile.Core/PilotMaintenance.cs)
checks clean process exit, retirement of the same owner, the launch lock
and generation binding. A stale peer, timeout or missing evidence defers
the change. The [trial](../../src-winui/SimpleFile.Core/PilotHealthTrial.cs)
uses an isolated shadow and verified candidate. It cannot resume ordinary
work, launch plugins or authorize running an installer.

## Routes outside the engine lease

These are the boundaries a broader deployment would need to enforce. An
unidentified participant, uncertain alias, missing claim or missing proof of
settlement keeps that deployment blocked. The inventory does not enumerate
running processes or discover new callbacks automatically.

| Entry points and source | Owner, affected scope and required evidence |
|---|---|
| [Pilot desktop](../../src-winui/SimpleFile.Core/LocalCopyPilot.cs) and [supervisor](../../src-winui/SimpleFile.Core/PilotRuntime.cs) | The desktop proposes tickets, checkpoints the workspace and projects receipts. Close these stores and fence launches, including legacy adapters. Verify the profile and generation before adoption. |
| [Ordinary dispatch](../../crates/simplefile-service/src/dispatch/handlers.rs) and [window session](../../src-winui/SimpleFile.Core/BackendSession.cs) | Stop watchers, listings and outstanding reads. Native create, rename, link, trash, restore and cleanup affect names, attributes and subtrees. Revalidate item outcomes, release handles and verify window and service exit. |
| [Transfers](../../src-winui/SimpleFile.App/MainWindow.Transfer.cs), [queue](../../src-winui/SimpleFile.Core/TransferQueueStore.cs) and [binary requests](../../crates/simplefile-service/src/session/transfer_request.rs) | Paste, drop, copy-to, direct commands and SFT1 copy/move can all reach workers. Include move sources, mapped SMB and UNC aliases, generated names, stages, destination journals and retained retries. Settle queue and journal evidence before releasing claims. |
| [History](../../src-winui/SimpleFile.Core/UndoStack.cs), [metadata edits](../../src-winui/SimpleFile.Core/FileRevision.Metadata.cs) and [workflows](../../src-winui/SimpleFile.Core/Workflows/WorkflowRun.cs) | Undo, Redo, repeat, rollback and workflow actions can initiate writes from the desktop. Require fresh revision checks, stop triggers and verify external tools separately. |
| [Sync](../../src-winui/SimpleFile.Core/Sync/SyncTransport.cs) and [comparison](../../src-winui/SimpleFile.App/MainWindow.TransferComparison.cs) | A scan confers no right to promote, delete, copy or resume. Revalidate both roots and stage identities, persist outcomes and close both transports. |
| [Archive transfers](../../src-winui/SimpleFile.App/MainWindow.ArchiveTransfers.cs) and [engine registration](../../src-winui/SimpleFile.PluginHost/PluginManager.ArchiveEngines.cs) | Reconcile the physical container, virtual members, extracted descendants and temporary files. Unregister engines and prove backend and helper exit. |
| [Provider sessions](../../src-winui/SimpleFile.PluginSdk/IPluginFilePanes.cs) and [operations](../../src-winui/SimpleFile.App/ProviderPaneView.Operations.cs) | The host tab owns an opened session. The plugin manages authentication and provider operations. Bind protocol, account, server, case rules and local endpoints. Confirm remote settlement, especially uncertain rename/delete, before retry. Cancellation or tab closure alone is insufficient. |
| [Managed contributions](../../src-winui/SimpleFile.PluginHost/Contributions/ProviderDirectory.cs), [backend processes](../../src-winui/SimpleFile.PluginHost/Backend/IPluginProcessLauncher.cs) and [packages](../../src-winui/SimpleFile.PluginHost/PluginManager.Packages.cs) | Fence action, row, label, settings and host callbacks plus install or upgrade. Verify package identity and roots, drain managed work and confirm backend job and descendant exits. Defer opaque effects. |
| [Fact jobs](../../crates/simplefile-service/src/session/fact_jobs.rs), [settings](../../crates/simplefile-core/src/settings_store.rs) and [desktop stores](../../src-winui/SimpleFile.Core/SettingsArchive.Atomic.cs) | Even `get_entry_facts` may populate a persistent cache. Resolve profile overrides and database aliases, finish transactions, preserve sidecars and close background writers. |
| [Media](../../crates/sumafile-media-client/src/process.rs) and [shell](../../crates/simplefile-service/src/shell.rs) | Include lazy decoders, video helpers and temporary materializations. Shell and elevated programs can outlive the UI. Prove handle release and writer exit or defer. |
| [Updater](../../crates/simplefile-core/src/updater.rs), [NSIS](../../packaging/winui/sumafile-winui.nsi) and [MSI](../../packaging/winui/Product.wxs) | Production staging, repair, cleanup, selection and uninstall retain separate ownership. They need their own verified installation, participant and rollback evidence. This exercise leaves their behavior unchanged. |

## Reviewing changes

Keep route literals independent of generated lists. For a new entry point,
trace aliases through the final writer and any children. Record who owns it,
what it can affect, how it recovers and how a coordinator can prove it stopped.
Update [LocalCopyRouteTests](../../src-winui/SimpleFile.Tests/LocalCopyRouteTests.cs)
alongside the inventory. Direct and background entry points require explicit
review even when the protocol stays unchanged.
