# Background transfers on Windows

This opt-in route uses the desktop's own supervisor, Rust engine and browsing
service. The [fixture](ENGINE_PILOT.md) still has a separate executable,
queue binding and failure injection build. The product build contains no
pilot cut points, worker hold or test root option.

## Start and stop

1. Finish ordinary work and close other SumaFile processes. In the desktop
   choose **Transfer → Background transfers…** and confirm the switch.
   SumaFile saves the main workspace and checks for pending transfers,
   archive work, queue writes and other utilities again before closing.
   A direct launch of **SumaFile.exe --background-transfers** also works.
2. Choose two distinct, non-overlapping local NTFS folders. Fixed and
   removable data drives are supported in this limited route. The state
   directory must be on fixed NTFS. Keep both drives connected. Use
   **Open Explorer** to choose files. The restricted Explorer and the
   ordinary desktop have different command sets.
3. The monitor shows active operations, recent history, progress when
   available, controls for the selected operation and outstanding reviews.
   A paused job stays visible even after 64 newer jobs finish. Pause, resume,
   cancel and Undo availability depend on the actual receipt and phase.
   Each file is accepted independently. Only accepted work survives a
   closed submitting window. A pending UI selection can be lost.
4. Closing the monitor leaves the engine running. A plain launch reattaches.
   To return to ordinary commands, close transfer Explorer windows, review
   interruptions and choose **Stop background mode**. Close remaining
   participants. An interrupted stop can leave admission frozen. After
   checking the session, use **Resume accepting transfers** or finish the
   stop. Never remove a lock or edit a queue database to bypass this.

## Scope and recovery

- Explorer accepts up to 32 files and 64 folders per selection. **Copy
  folder contents** lists the source files, including hidden files, and
  every directory to create. Both copies and moves can create missing
  branches on the same or a second supported volume. An empty tree can
  be copied. Moving contents requires at least one file and a second
  confirmation for the moves. The separate **Create matching folder**
  action creates only the selected folder. Source directories stay in place.
- A directory inherits its new parent's permissions. Creation has no Undo.
  The engine issues a separate receipt per folder, parents first. If a
  competing entry appears or a parent changes, inspect the result before
  starting over. Created folders remain even if a later step fails or
  Explorer closes. Files wait for the directory receipts. Layout 11 binds
  a same-volume creation. Layout 12 binds the source and destination
  volumes and the new directory identity for a cross-volume creation.
  The managed trial reader remains restricted to its supported layouts.
- If a window exits during a conflict decision, use **Interrupted copy…**
  in the monitor. **Recheck** verifies the original selection, both parents,
  all expected names and available alternatives before asking again.
  **Later** leaves the reminder. **Dismiss** retires it without submitting
  the copy. **Set aside** preserves a damaged reminder for inspection.
  A reminder stores no answer and reserves no files. Unrelated accepted
  transfers continue while the decision is open.
- Copies can skip reviewed conflicts or keep both. Replacement requires
  the exact single pair and a separate confirmation. A move never replaces.
  Same-volume moves use a no-replace rename. A cross-volume move publishes
  a verified copy before retiring the selected original. A second copy
  can consume space on both drives. Undo and Redo operate on checked
  identities and vacant names. Changed files disable the action.
- Do not rename or erase files beginning with .sumafile- or the profile.
  The engine uses .ready for staged replacement, .undo for parked outputs
  and .original for retained originals outside the profile volume. On
  the profile volume retained files use the existing *.kept convention.
  These are recovery data. A transfer receipt can outlive the original
  storage. Receipt compaction does not purge retained file contents.
- Jobs in **Saved copies…** are explicit imports from the ordinary queue.
  Only checksum-valid, unstarted, single-file copies without a stored policy
  qualify. The selection must still identify a plain file, its two parents,
  any saved folder binding and a vacant destination. The dialog rechecks
  these after confirmation. A live lease, side journal, changed header or
  occupied target blocks the handoff. Unrelated jobs stay in place.
- Both ticket leases stay held across handoff. A rename archives the exact
  old SQLite database as legacy-{GUID}.saved before a version 5 proposal
  can appear in the engine queue with the same ID. A partially written
  draft has no runnable name. Reopen **Saved copies…** to explicitly
  continue a handoff interrupted before acceptance. Alternatively select
  **Return to queue…** to restore the original job, even with either data
  folder offline. This withdraws the unaccepted proposal before restoring
  the original database. If interrupted, check **Saved copies…** again.
  Stop background mode before using the ordinary queue. An accepted
  operation can only be recovered through the receipt ledger.
- After a lost reply use **Refresh**. Read the receipt and inspect both
  locations. Acknowledging a receipt records presentation. **Review…**
  records a separate decision to preserve existing files and release an
  unresolved reservation. It never deletes files, recreates a missing file,
  retries the operation or changes a failure into success. An interrupted
  Undo remains interrupted. Check retained names before taking action.
- A witnessed abnormal UI exit permits a bounded relaunch. The second
  failure opens a read-only safe monitor and the third stops automatic
  relaunch. Only sustained observed readiness clears the failure budget.
  Closing the window disarms automatic UI relaunch. The protected
  checkpoint and its previous verified backup contain folder selections.
  Recovery prompts before opening them. No external command is replayed.
  A dead engine reopens its catalog and reconciles abandoned work. This
  does not guarantee continuous progress through an engine crash.

## Ownership and persistence

The ordinary UI and service join the account-wide event. The fixture
joins a semaphore. The product engine, supervisor, monitor and isolated
listing service join a mutex of the same name. Windows rejects incompatible
types. A second per-account object prevents two production engines.
Every helper must pass its own role, generation, profile and peer checks.
The [route inventory](PILOT_ROUTES.md) describes the remaining writers.
External programs, older installations and other accounts do not honor
this protocol. Keep them away from the selected data during a transfer.

The background profile lives under **background-v1/profile** in the
current SumaFile data directory. Use the same profile for every launch.
The listing service gets a separate pinned database and a restricted
handshake. Its death cannot grant it engine ownership. Never copy
engine-session.bin or an active profile between installations.

Explorer can restart just the listing service twice in five minutes.
While it reconnects the two folders, use **Transfers** to inspect
accepted work. A service change invalidates outstanding selections.
If the folders cannot be restored, close and reopen Explorer. The monitor
and engine have separate lifetimes. Neither is restarted by this action.

The first page of history includes active operation IDs from the same
database snapshot. An explicit historical page omits that list. A reader
of an older service rebuilds the list from the complete frozen sequence.
Replay projects receipts before sending acknowledgements and checks for
acknowledgements already present anywhere in that snapshot. A lost reply
leaves the saved cursor behind the unresolved receipt. A later scan can
repair the projection without submitting the file operation again.

A clean stop freezes admission, fences Explorer, verifies positive
drainage and waits for verified engine and supervisor retirement.
Only then can the desktop publish ordinary-release.sha256. A new protected
registration invalidates the previous release before delivering the startup
secret. The desktop and standalone service check this barrier even after
every process exits. A missing release in an existing workspace requires
recovery. There is no automatic repair of damaged ownership metadata.

After a new Windows login or a change of build, SumaFile refuses live
owners from a different session or generation. It can retire a protected
registration if both recorded processes exited or Windows assigned their
IDs to newer processes. An unverifiable identity blocks recovery.

Each launcher also holds a shared event keyed by the Windows volume
serial and file index of its installation folder. Direct writer children
keep their own references through exit. Setup, uninstall and the local
bridge require an exclusive mutex with that name. A concurrent launch
fails before opening the workspace. Stop background mode before maintenance.
See [Setup ownership and handoff](MANAGED_BRIDGE_PREFLIGHT.md).

The same ticket database, copy-index.db and receipt projection used by
the fixture protocol carry the production transfer identity. Scope checks
bind the selected directories. Catalog formats 1–4 carry the original,
history and compaction layouts. Recording the first preservation decision
adds 4 to the current format. Formats 5–8 require the review ledger.
Before accepting a conflicting job or certifying a drain, the engine checks
the command, matching acknowledged receipt and any pending history chain
inside the catalog transaction. Older engines must refuse these formats.

## Local qualification

Build the desktop, supervisor, regular service, production engine and tests
with **npm run build:winui**. Use an unelevated PowerShell session with a
fresh local NTFS working directory. Close other SumaFile modes first.

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test-background-transfers.ps1 -WorkRoot $env:TEMP -DesktopSmoke -InstallationGate
~~~

The default uses the x64 solution output and checks that the tests and
desktop use the same Core and IPC binaries. Use **-Desktop** with an
absolute path to a verified Release payload to exercise the packaged
desktop and workers using the same tests. Run from the same source revision.

The runner copies the build to a unique test directory, verifies the
runtime files, isolates app state and checks the TRX for skipped or missing
tests. The desktop option invokes controls on the exact staged process and
interrupts test processes inside its cleanup job. Leave the resulting
stage in place for diagnosis. The test covers adoption, replay, engine loss,
UI and browsing-service loss, damaged checkpoints, interrupted queue
handoff, stale login recovery and shutdown. The service-only interruption
keeps a separate collision open, resumes a paused copy, compares hashes
and verifies that both panes reconnect on the original engine and UI.
**-InstallationGate** needs
NSIS and compiles a handle-only probe with no installer or registry actions.
It exercises exclusion in both directions and voluntary shutdown with a live
service. A separate process test kills a launcher after it hands the
writer handles to a child. Both the engine and Setup stay blocked while
that child completes a write. Run the full fixture and release matrices
separately.

The optional **-SecondDrive** parameter requires a single, explicitly
approved different local NTFS drive letter. **-ExpectedVolumeSerial**
accepts its eight hexadecimal Windows volume serial digits. The test
rechecks that value just before creating one fresh top-level
SumaFile-Test-{GUID} directory. It checks copies, replacements, moves,
history, interrupted reviews and nested folder creation both ways.
Cleanup verifies file contents and the identities of created directories
and refuses unexpected entries. No drive is selected by default. Never
disconnect or reformat media during this run.

Other filesystems, SMB, provider and archive transfers, plugin operations,
power interruption and installed historical upgrades require their own
evidence. Keep unsupported operations in ordinary mode. These tests confer
no permission to deploy a managed update or publish a build.
