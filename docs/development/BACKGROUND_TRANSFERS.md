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
   **Older** and **Newer** browse groups of 64 results. An open history
   page keeps its place while more transfers finish. **Latest** resumes
   following new results. Active jobs and outstanding reviews remain above
   the page. Safe mode can show recent jobs without opening history for writing.
   A paused job stays visible even after 64 newer jobs finish. Pause, resume,
   cancel and Undo availability depend on the actual receipt and phase.
   Each file is accepted independently. Only accepted work survives a
   closed submitting window. A pending UI selection can be lost.
4. Closing the monitor leaves the engine running. **Close monitor** leaves
   each transfer in its current state. **Keep open** dismisses the
   prompt. For one controllable job, **Pause and close** waits for the
   engine to confirm its pause. If the job changes or the pause cannot be
   confirmed, the monitor stays open. **Request cancellation** also keeps
   the monitor open. A late cancellation can leave a verified partial for
   review. Check both locations before marking it reviewed. With several
   jobs, keep the monitor open to manage each one separately.
5. A plain launch reattaches. To return to ordinary commands, close
   transfer Explorer windows, review interruptions and choose
   **Stop background mode**. Close remaining
   participants. An interrupted stop can leave admission frozen. A
   paused transfer can still be resumed or cancelled while admission
   is frozen. Starting a new job or changing history is disabled. After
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
  For new folders, the drive letters and pinned volume serials must agree
  on whether the drives differ. Two letters with identical serials are
  ambiguous. Creation stops before acceptance and prior receipts remain
  readable with either drive disconnected.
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
- After stopping the engine, Sync, the file name catalog and new-file
  workflows ignore recovery siblings. The reserved name is `.sumafile-`
  followed by exactly 32 hexadecimal digits and `.ready`, `.undo` or
  `.original`, ignoring case. A name like `photo.ready` is an ordinary file.
  Folder comparisons and file-by-file copies skip these siblings. A merge
  move reports an incomplete move if it finds one. Selecting a recovery
  file for an ordinary transfer or targeting it in a retry is refused.
  Only the active, accepted replacement can stage its own ready copy.
- Create, rename, link, delete and recycle commands protect these names.
  A batch rename checks every source and destination before moving the
  first item. Removing, renaming or moving a whole folder by rename now
  scans the names in that tree first, without following directory links.
  This costs a directory walk even for a same-volume rename. An unreadable
  folder or a recovery file stops the operation on that tree. A refused
  whole-folder rename cannot fall back to moving individual children.
  Other items selected for removal still have individual outcomes.
  A recovery refusal never offers permanent deletion as a fallback.
- Metadata edits and their Undo and Redo actions leave recovery files
  unchanged. A report, clipboard document or split or joined file cannot
  take a reserved name, even when that name is vacant. The desktop also
  checks Windows stream names and trailing dots or spaces on live paths.
  These checks leave older saved receipts readable.
- Recycle Bin restore uses the next numbered name for a reserved filename,
  even if the original path is vacant. Restore and permanent deletion leave
  a recycled folder and its restore information intact if that folder
  contains a recovery file. Removing a directory link leaves its target alone.
- Disk Cleanup and Duplicate Finder omit these files. A saved selection
  cannot use one as the copy to keep or the copy to remove or hard-link.
  Creating or adding to an archive refuses local recovery files, including
  those nested inside a selected folder. Selective export refuses a reserved
  name or replacement of a folder containing recovery data. Full extraction
  adds a leading underscore to reserved names and numbers any collisions.
  The names stored inside the source archive stay unchanged.
- These checks protect names in the selected folders at the time of the
  check. Another program can still change the files afterwards.
  Sync also rejects folders that contain or sit inside the profile's
  background transfer workspace or sync databases, including for restores.
  A whole-folder rename can still move the folder and its contents together.
  Leave the parent in place while a receipt needs its original path for
  review or Undo.
- Jobs in **Saved transfers…** are explicit imports from the ordinary queue.
  Only checksum-valid, unstarted, single-file copies and moves without a stored policy
  qualify. The selection must still identify a plain file, its two parents,
  any saved folder binding and a vacant destination. The dialog rechecks
  these after confirmation. A live lease, side journal, changed header or
  occupied target blocks the handoff. Check the operation, both paths
  and the job ID before choosing **Start copy** or **Start move**.
  A move never falls back to a copy. Unrelated jobs stay in place.
- Both ticket leases stay held across handoff. A rename archives the exact
  old SQLite database as legacy-{GUID}.saved before a proposal can
  appear in the engine queue with the same ID. Version 5 binds a copy,
  version 7 a same-volume rename and version 10 a verified cross-volume
  move. A partially written draft has no runnable name. Reopen
  **Saved transfers…** to explicitly
  continue a handoff interrupted before acceptance. Alternatively select
  **Return to queue…** to restore the original job, even with either data
  folder offline. This withdraws the unaccepted proposal before restoring
  the original database. If interrupted, check **Saved transfers…** again.
  Stop background mode before using the ordinary queue. An accepted
  operation can only be recovered through the receipt ledger.
- After a lost reply use **Refresh**. If the worker is no longer reporting
  progress and there is still no final record, the row says **Waiting for
  a receipt**. Resolve any storage problem, then choose **Check receipt…**.
  The engine returns the saved result or, if the original worker has released
  the ticket without one, records an interruption. A live worker keeps its
  exclusive claim. Polling alone cannot settle the transfer.
- Read the receipt and inspect both locations. Acknowledging a receipt
  records presentation. **Review…**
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

The monitor reads active jobs, recent changes and receipt history through
one event sequence per refresh. A later completion or acknowledgement
appears in the next scan. Live progress and control availability are
separate observations. Before settling or acknowledging a job the engine
checks the claimed proposal, ticket and catalog inside the same SQLite
write transaction. If they disagree, it leaves the outcome untouched.

While a catalog reader is open, the worker can still record the staging
file and each exchange step in its own ticket. These transactions check
both schemas and write only the ticket. The final receipt and catalog
event commit together after the reader releases its lock. If that commit
fails, the saved evidence remains available for review.

The desktop compares each terminal receipt with the proposal and saved
outcome in one ticket snapshot. It checks the exact row in the local
[history projection](../../src-winui/SimpleFile.Core/LocalCopyProjection.cs)
before committing a page and sending acknowledgements. A changed ticket,
a conflicting history row or a missing acknowledgement stops replay.
When an acknowledgement arrives on a later page, the desktop also checks
the earlier history row against the terminal ticket before advancing the
cursor. The ticket can be ahead of the page if the engine acknowledged a result
after the scan started. After correcting the storage problem, refresh to
read the same receipts without repeating the copies.

Only the worker that committed acceptance can finish a live publication.
After a pause it checks its acceptance against the ticket and catalog
before creating a folder, renaming a file or publishing a staged copy.
The exact staging path and file identity must still match the worker's
record. A verified move checks again before retiring its original.
An exchange also checks each recorded rename before the next step.
After the last rename, the worker checks the staging record and any
exchange journal again in the transaction that writes the receipt.
If this evidence changed, a valid ticket records `needsReview` with
`ownershipUncertain`. The reservation stays in place. Restarting the
engine cannot repeat the transfer or make Undo available.

Before each Undo or Redo rename the worker checks the acknowledged receipt,
the full command history and the exact pending command in one database
snapshot. It checks them again when recording the outcome. A damaged
exchange journal can leave the command pending even if both files moved.
Once you choose to preserve an interruption, that command stays on record
for review and cannot authorize another rename.
If a check fails, inspect both locations. A verified copy may already
be visible or the original may already be parked. A damaged ticket
can prevent settlement until its evidence is available again.

When a window reconnects, it checks every event and receipt covered by
its saved cursor against the engine, one page at a time. A completed copy
can have a saved receipt without a matching acknowledgement event. The
monitor checks the live ticket before retrying just the acknowledgement.
Missing projection rows can be rebuilt from the engine. A conflicting
row stops replay. Subsequent refreshes reuse the prefix verified by this
window in this engine session and recheck the first page already in hand.
No database transaction stays open during a call to the engine.

History navigation reads only IDs from the existing receipt projection,
in descending order of terminal event sequence. A late acknowledgement
does not move a result. Each page is bound to the original engine epoch
and watermark. The controller checks the live snapshot and history for
each newly visible operation. Changing pages grants no permission to
repeat a transfer. The engine still checks both versions and file identities
before applying Undo or Redo. Reconnecting starts with the latest page.

Automatic polls check active jobs, changes in review status, the selected
row and one more history row in rotation. A new arrival can reuse the
other acknowledged rows. An external file edit can leave a button visible
until the row is checked again. The action rechecks the file before sending
a command. Choose **Refresh** to check the entire visible page immediately.

Explorer can restart just the listing service twice in five minutes.
While it reconnects the two folders, use **Transfers** to inspect
accepted work. A service change invalidates outstanding selections.
If the folders cannot be restored, close and reopen Explorer. The monitor
and engine have separate lifetimes. Neither is restarted by this action.

An attached monitor watches both verified process handles. If only the
engine exits, it waits for the same supervisor to register its replacement.
A status read can reconnect once. A control issued against the old engine
cannot start a new one. An unexpected supervisor exit allows two recovery
attempts in five minutes, independent of the listing service limit.
Recovery checks the protected
profile, generation and process identity while holding the startup lock.
It adopts a surviving engine or reopens the ledger if the engine also
exited. No action or consent is replayed. A clean stop, changed owner
or unverified process requires a fresh connection. Closing the monitor
ends this watch.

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
every process exits. If the desktop disappears between retirement and
publication, a clean exit code or a release from a previous session cannot
reopen admission. Reconnect to the frozen session and explicitly resume
or finish the stop. There is no automatic repair of damaged ownership metadata.

After a new Windows login or a change of build, SumaFile refuses live
owners from a different session or generation. It can retire a protected
registration if both recorded processes exited or Windows assigned their
IDs to newer processes. An unverifiable identity blocks recovery.

When Windows reports that the session is ending, SumaFile suppresses
automatic relaunches. The engine refuses new path reservations, ticket
acceptances and admission thaws. An already accepted writer keeps its
normal publication and recovery rules. A witnessed sign-out preserves the
restart budget and leaves the handoff unconfirmed. Loss of every process
without a notification still requires normal restart reconciliation.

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
Snapshot, settlement and acknowledgement also require the original ticket,
all prior catalog events and the destination reservation to agree. A
review keeps its reservation through acknowledgement. A completed or failed
transfer must have released it. Admission also checks that each job has
an unbroken sequence of acceptance, outcome and acknowledgement up to
its latest event. A missing acceptance, an orphan acknowledgement or an
unknown outcome blocks admission even when aggregate counts balance.

For a move or replacement, the engine checks the destination, the name
being changed and its file identity in one pass over outstanding claims.
Undo and Redo can supply a second identity for an exchange. The engine
reads competing copy tickets before taking the write lock, then checks
that the set of claims is unchanged under the lock. Direct renames keep
their move guard. Staged moves and replacements keep their copy claim so
recovery can identify the original and staged files after an interruption.

## Local qualification

Build the desktop, supervisor, regular service, production engine and tests
with **npm run build:winui**. Use an unelevated PowerShell session with a
fresh local NTFS working directory. Close other SumaFile modes first.
The runner checks for 4 GiB free before staging, or 7 GiB with **-DesktopSmoke**.
Use a drive with additional room if other builds or tests are running.
The desktop and load cases remove their large generated samples after
checking the contents and file revisions. A failed check leaves the
affected files in the test directory for inspection.

~~~powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts\test-background-transfers.ps1 -WorkRoot $env:TEMP -DesktopSmoke -InstallationGate
~~~

The default uses the x64 solution output and checks that the tests and
desktop use the same Core and IPC binaries. Use **-Desktop** with an
absolute path to a verified Release payload to exercise the packaged
desktop and workers using the same tests. Run from the same source revision.

For an offline rehearsal when the plugin test tools are unavailable,
build the same `BackgroundEngineTests` sources in the pilot test project.
Choose a fresh local `$workRoot` on NTFS and set `$payload` to an existing
desktop with the production service, engine and supervisor. Use the same
checkout for both. With the required packages in your local NuGet cache,
run the following from the repository root.

~~~powershell
$tests = Join-Path $workRoot 'test-host'
$build = Join-Path $workRoot 'build'
$packages = Join-Path $HOME '.nuget\packages'
dotnet build tools/SumaFile.PilotTests -c Release -p:SumaFileBackgroundTests=true "-p:RestoreSources=$packages" -p:NuGetAudit=false --artifacts-path $build -o $tests
if ($LASTEXITCODE) { throw 'Test build failed.' }
./scripts/test-background-transfers.ps1 -Desktop $payload -Tests $tests -WorkRoot $workRoot -DesktopSmoke -InstallationGate -TransferLoad
~~~

The runner stages those tests with the specified runtime and selects only
the production process suite. Run it separately from the managed pilot
because the two modes contend for the account's writer lease. This route
leaves the plugin archive and full solution checks open.

The runner copies the build to a unique test directory and isolates app
state. Keep **results/background-evidence.json** with **background.trx**
and any transfer measurements. The report binds each option to completed
checks in the corresponding test, records the result counts and lists
SHA-256 hashes for the runtime, tests and reports. The runtime and test
files must match before and after the run. Omitting **-InstallationGate**
skips the installation probe, including stale settings and transfer
checkpoints. With **-DesktopSmoke** the saved move exercise stops the
engine after Undo and Redo. It runs the staged service and WinUI readers
against the stopped profile. Removing the acknowledged receipt must block
readiness even with a matching file digest. Omitting **-DesktopSmoke** skips
this exercise and the desktop interruption tests. Missing or repeated tests, unexpected skips or
a requested branch without evidence fail the run.
This report alone cannot qualify a release.

For a packaged candidate, include **-DesktopSmoke -InstallationGate
-TransferLoad** in the run against **dist\winui\payload**. Pass the
absolute path to that run's **results** folder as **-BackgroundResults**
to **scripts\verify-winui-packages.ps1**. The verifier compares the
[shared runtime inventory](../../src-winui/SimpleFile.Core/BackgroundRuntime.files)
with the packaged hashes, reads the individual TRX outcomes and observations,
and recomputes the load summary from the samples. Keep the four original
files together. The report checks local consistency and cannot establish
who ran the tests. A second-drive result is optional and must match the
options recorded at test time.

The NTFS test copies a sparse file with extended attributes and a source
access rule that differs from the destination's inherited permissions.
After publication, Undo and Redo it verifies the bytes, sparse allocation,
attributes, owner and access rules. It restarts the engine between actions
and checks that the original receipt remains the only one for that copy.

The Explorer test copies and moves files whose Unicode names use all
255 UTF-16 code units of an NTFS component. It checks the exact name,
contents, receipt and history in paths longer than 260 characters.
The history test adds a hard link or a named stream to the published
file or the file retained for Redo. It checks that a stale monitor
control and a direct engine command both refuse to move the changed
file and that the original history version remains intact.

The receipt test holds a SQLite read transaction across publication to
prevent the writer from committing the final result. It checks the published
bytes before releasing the reader and exercises recovery on the same engine.
With **-DesktopSmoke** it uses the monitor's confirmation dialog. Separate
Rust tests use SQLite page limits to force a full ticket or catalog. They
check rollback and replay across both databases. These tests do not emulate
physical power loss or exhaustion of the volume holding the copied file.

The live desktop test starts a 512 MiB saved copy through the monitor.
It terminates only the submitting test window while the job is active.
The observer samples the original engine's Windows I/O counters before
interruption and after desktop exit. It requires at least 4 MiB of new
writes during the absence, with no pause or resume command. After
reconnection it checks the engine epoch, job ID, both file hashes, one
acknowledged receipt, a single history entry and the enabled Undo button.

The active close test starts two copies of a 1 GiB input through the
desktop. One continues after the monitor closes. The other must already
be paused when the monitor exits and requires an explicit resume. Both
copies must match the source and leave a single receipt each.

The cancellation test requests a pause after staging begins. It verifies
that a stale control cannot cancel the job. With **-DesktopSmoke** it also
closes and reopens the monitor with the job paused, then requests a
cancellation in the reopened window. The source and verified partial
must survive unchanged, the destination must remain vacant and the
single review receipt must have no Undo action.

The desktop option invokes controls on the exact staged process and
interrupts test processes inside its cleanup job. Leave the resulting
stage in place for diagnosis. The test covers adoption, replay, engine loss,
UI and browsing-service loss, damaged checkpoints, interrupted copy and move
handoff, offline queue returns, stale login recovery and shutdown. It also
checks the supervisor restart limit, simultaneous engine loss, clean stops
and operation controls during a freeze. The service-only interruption
keeps a separate collision open and stops the listing service during
an unpaused 512 MiB copy. The original engine must write at least another
4 MiB after that process exits. The test compares hashes and verifies
that both panes reconnect on the original engine and UI. A separate
paused job covers loss of both the desktop and the listing service.
**-InstallationGate** needs
NSIS and compiles a handle-only probe with no installer or registry actions.
It exercises exclusion in both directions and voluntary shutdown with a live
service. A separate process test kills a launcher after it hands the
writer handles to a child. Both the engine and Setup stay blocked while
that child completes a write. Run the full fixture and release matrices
separately.

### Measure admission with a long history

For guarded copies the desktop records the source revision from the
handle it already checked. The service reads the ticket in one SQLite
snapshot at claim and rechecks the current data at each later boundary.
Replay can reuse prepared statements within a projection. It still
checks the preceding event and exact duplicate contents.

New tickets store the attempt and staging records directly under their
digest primary keys using `WITHOUT ROWID`. This saves two index pages
for ordinary short paths. Existing tickets keep their layout. Both
layouts use the same receipt, staging and acknowledgement protocol.
The rollback journals, full synchronization, file flush and verified
publication are unchanged.

Use a disposable fixed NTFS test directory for `TEMP` and `TMP`. Run
the following with a warm Release build on an idle machine.

```powershell
cargo test --offline --locked --release -p simplefile-service --features engine-pilot --lib measure_mixed_local_intents -- --ignored --nocapture
```

The fixture settles 3,072 copy tickets, then alternates 128 copies with
128 direct moves. It measures the time to check and commit each intent,
including the move's pending-copy checks. Paths and revisions are
synthetic. The SQLite tickets, reservations and commits are real. It
reopens the catalog and checks the final event count. Compare the sorted
microsecond samples for each route across runs, reversing the build order
between pairs. Use the transfer load test for actual file publication.

### Measure a stalled observer

The process suite connects a second reader to the verified engine and
queues 512 snapshot requests. It checks unread bytes in the Windows pipe
before allowing independent copies to run. The copies must finish with
one acknowledged receipt each before that reader drains its replies.
The reader then checks every request ID, snapshot and epoch.

The service bounds outstanding work and unread replies together at 32
per connection. One reader per connection groups snapshot requests for
the same operation that were waiting before a database read. Each request
gets its own reply. A later request must use a fresh read, including after
acknowledgement. Commands and transfers never run on this reader.

Add **-TransferLoad** to run seven paired rounds on the working volume.
Each round measures four routes on identical 4 KiB and 64 MiB inputs,
for 56 samples in all.

| Route | Policy | Comparison |
| --- | --- | --- |
| `ordinary` | Default copy settings | Cost of an ordinary copy as configured out of the box |
| `verified` | Ordinary service with readback, flush on close, no server-side copy and one attempt per retry level | Additional cost of the engine's copy policy |
| `background` | Engine with its mandatory verification policy | Cost of durable submission and publication against a verified copy |
| `stalled` | Same engine with a second reader that stops draining replies | Effect of the observer on unrelated work |

The test saves and reads back each ordinary policy in a disposable
profile. It warms each worker, alternates the order of the two services
and reverses the order within each pair. Each sample has a new job ID
and copies between nested directories. Source and output hashes must
match independently generated expectations. Only the verified output is
retired after each sample.

The results folder contains **transfer-load.json** and
**transfer-summary.json**. Run
`node scripts/summarize-transfer-load.mjs <transfer-load.json>` to
recalculate the summary. It compares the publication reply and the
longer interval including queue preparation and completion. For the
engine, completion includes fetching the receipt again, projecting it
and acknowledging it. This covers a client recovering the result.
Worker CPU, working set and handle counts exclude the observer process.
Hashes and cleanup are outside the timed intervals. Seven runs support
a median and maximum, with paired loss flags for investigation. Use
the [transfer benchmarks](TRANSFER_BENCHMARKS.md) for physical devices,
file mixes, end-to-end throughput and comparisons across builds.

### Test a second drive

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
