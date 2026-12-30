# Isolated local copy engine

Use this Windows test harness to exercise copies and moves on a fixed NTFS
drive. A transfer normally uses the same name in the fixture's `input` and
`output` trees and requires a vacant destination. Explorer offers reviewed
conflict choices for copies, including Keep both and a separately confirmed
[single-file replacement](#reviewed-replacements). Explorer can use existing
subfolders and queue up to 32 individual files. It can also
[copy folder contents](ENGINE_EXPLORER.md#copy-folder-contents) into an
existing matching tree or [move selected files](ENGINE_EXPLORER.md#move-selected-files)
with separate confirmation. Explorer can also
[create one matching folder](ENGINE_EXPLORER.md#create-a-matching-folder).
The original copy picker lists root files and
can offer [verified moves between volumes](#verified-moves-between-volumes).
Each test creates its own
sibling `profile` directory. Never point these tools at a desktop profile.

The standalone Rust executable requires the `engine-pilot` Cargo feature.
The ordinary app and installers do not launch it. The supervisor and
submitter in `tools` run against a staged build. The supervisor can also
open an isolated WinUI desktop compiled with `SumaFilePilotDesktop=true`.
It never hosts production folders, plugins or the normal startup flow.
The [Explorer integration](ENGINE_EXPLORER.md) can connect the normal
WinUI transfer command to this same engine from a second, isolated window.

## Run offline

From an unelevated PowerShell session at the repository root, use a
dedicated work directory on fixed NTFS. The pinned Rust and .NET SDKs
and all dependencies must already be cached locally.
Close ordinary SumaFile windows and finish their tasks first. The tests
exercise the same [Windows process exclusion](PILOT_ROUTES.md#independent-windows-and-services)
as the desktop. Run the pilot and ordinary desktop tests separately.

```powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot')
```

Both this runner and `test-background-transfers.ps1` set up a private
`DOTNET_CLI_HOME` with [the same helper](../../scripts/lib/set-test-dotnet-home.ps1).
Each new home triggers SDK first-run setup. Before invoking .NET the
helper sets `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false` and
`DOTNET_GENERATE_ASPNET_CERTIFICATE=false` in the test process. This
keeps temporary tools directories out of the user's PATH and avoids
creating a development certificate. Existing user settings stay intact.

The script uses the current Cargo cache and the local NuGet package
directory under the user's home. Supply `-OfflinePackages` for a different
NuGet cache. Each checkout path has its own `build-<key>` under the
work directory for Cargo and .NET intermediates. A later run in the
same checkout reuses those intermediates. The script builds the service,
engine, supervisor and submitter,
runs the Rust local copy tests, then runs the repository's local copy
xUnit tests through a small project independent of the plugin artifacts.
Expect refusal diagnostics from the negative tests. Check the test
summaries and exit code. Each run leaves a separate staged build in the
work directory. Failed fixtures remain available for inspection.

Use `-MaintenanceOnly` for the focused [maintenance and update checks](MANAGED_UPDATE_PILOT.md).
The default run includes the same cases. Add `-Bridge` to compile and test
the isolated NSIS adapter using a local NSIS installation. Add `-Delta` for
the bounded worker, direct update tests and local comparison report. The
separate desktop switches require the full suite.

### Process interruption coverage

The full pilot with `-Delta` records a **CrashRecovery** group in
`pilot-evidence.json`. Its 55 required cases cover catalog creation,
single-ticket migration, frozen handoff, copy history, replacement and
verified move history. The fixture interrupts the first handoff before
extending the owner marker, before changing its role and after binding
the new owner. The supervisor must record the exit, keep admission frozen
and recover the same receipt without injecting the fault a second time.
These are process failures. Sudden loss of power needs separate hardware
[qualification](TRANSFER_VALIDATION.md#power-loss-qualification).

The **Publication** group requires 29 cases. Thirteen change a ticket,
catalog row, verified stage or exchange journal while a transfer is waiting.
Twelve change the receipt, catalog or history during Undo or Redo, including
between the two renames of an exchange. Four more change evidence
after both renames but before the history outcome is committed. The worker
must refuse the next filesystem change or success record, preserve the files
for inspection and reject replay of an interrupted command. Check this group
separately from the 55 interruption cases.

For a new filesystem operation, run
`cargo test -p sumafile-transfer --test crash_point_coverage`. The check
scans the transfer library, shared helpers, service copy code and
`local_copy` modules. Add a tested interruption point before a new
mutation. Keep each example specific to the action and the expected file
identities after recovery. The product engine has no active test stops.

### Try the desktop

Add `-Desktop` to the command above to stage the x64 WinUI window. Use
`-DesktopSmoke` to also run the offscreen window tests. One test terminates
its own window process while a copy is paused, resumes through a separate
connection and opens a replacement window. A second test opens the native
classic menus in the main window without starting a backend. Run these
tests in an interactive Windows session.

For manual use, substitute the directory printed after a successful build.

```powershell
$env:SUMAFILE_ENGINE_TEST_ROOT = 'R:\path\to\stage-...'
Set-Location -LiteralPath $env:SUMAFILE_ENGINE_TEST_ROOT
.\SumaFile.PilotSupervisor.exe --desktop
```

1. Place disposable ordinary files in `workspace\input` beside the supervisor.
   Select **Refresh**, select a file and choose **Copy to output**. Each new
   destination must be absent. The window lists at most 256 entries per folder.
2. Choose **Close and continue** during a copy. Run the same command in the
   same stage and check Recent copies, output bytes and Undo eligibility.
   Reopening a window never resubmits a copy. An idle engine stops on close.
3. Select the completed copy and choose **Undo copy**. Check that the source
   remains intact and the output disappears. Reopen the same stage, select
   the undone copy, choose **Redo copy** and compare the output to the input.
   Redo requires a vacant output name. Neither action overwrites a file.
4. Try Pause, Resume and Cancel on a sufficiently long copy. The worker
   confirms a pause only at a safe checkpoint. A request during I/O may
   display **Pausing…** until the next checkpoint. The 64-transition budget
   applies to pause and resume. Cancel uses an independent command.
5. With the window closed, `--stop-desktop` asks a running engine to stop
   if it is idle. A refusal leaves the engine alone. Reopen the original
   stage to review outstanding work. Keep the binaries and profile together.

The UI supervisor records process identity and exit status separately from
the engine. A normal close or logout suppresses automatic relaunch. After
two failures within five minutes the UI uses read-only safe mode. A third
stops automatic retries. When engine discovery fails, the offline view lists
the two folders without opening a session, replaying history or writing a
checkpoint. Reopen the pilot to retry discovery.

### What Undo retains

For an acknowledged, eligible copy, Undo moves the verified output into
`workspace\profile\undo-<operationId>.kept`. Redo returns that file to
its original name. Both actions check the original source and the current
file revision. The engine keeps the original receipt and records each
action separately. It allows up to 32 pairs per copy. Refresh after a
lost reply or an action in another window.

The desktop checks the current ticket's acknowledgment and the exact
projected receipt before offering or applying Undo or Redo. An earlier
monitor response cannot overrule a changed ticket. Even when the saved
cursor is current, replay checks the history tables for unexpected views
or triggers before trusting the cursor.

Before Undo or Redo for Copy, Keep both or Replace, the service reads
the entire source and the published or parked copy through held handles.
If the bytes differ, even with unchanged file identities and times, it
refuses the action before writing history. The previous occupant in a
replacement has different contents by design and keeps its own revision
check. A same-volume move only renames one file.

The first admitted Undo upgrades a version 1 index to version 2, or a
compacted version 3 index to version 4. Keep the build with its profile.
The [managed update trial](MANAGED_UPDATE_PILOT.md#g6-owner-coordination)
can verify all four catalog formats within its separate snapshot limits.
Reading history alone leaves the catalog format unchanged.

If a rename was interrupted, **History needs review** blocks another
action, reuse of that destination and a successful maintenance drain.
Preserve the input, output, retained file and entire profile. Record hashes
and inspect the surviving files separately. The pilot has no automatic
repair or purge command. It never guesses whether to repeat a rename.

### Move receipts and history

The `submit_local_move` method is confined to shared test workspaces.
A version 7 ticket binds the selected revision and both
parent identities even for root files. Move proposals and accepted intents
use different checksum inputs from copies. A move cannot be submitted as
a copy, accepted by a Skip command or claimed by the old transfer queue.
Keep the matching build with the workspace. New [managed test installations](MANAGED_UPDATE_PILOT.md)
require the enrolled profile, its original installation and a selected
trial reader that supports each enrolled operation. Existing
version 2 installations still support moves and Keep both. Version 1
selections remain eligible for their original copy operations.

Each version 7 move reserves both names for writing. Its durable pending record
retains the original NTFS volume and file ID through a crash, including
before a terminal receipt exists. The engine accepts the operation before
one exclusive handle rename. A successful receipt uses `completed` and
`moved`. A lost reply can be looked up by the original ID. A crash after
acceptance without a receipt leads to review without another rename.

Before a move or a history change, the engine also checks pending version
4, 5 and 8 copies and version 10 verified moves. An external rename cannot release the source,
staged file or the original occupant of a Keep both copy. If a ticket is busy or its staging
record is still being written, wait for the copy to settle and try again.
Missing or inconsistent evidence after an interruption requires review.

Undo and Redo use the same guarded history journal as copies. They move
the original object between the two vacant return paths. They never create
an `undo-*.kept` copy or send a move through the ordinary copy Undo stack.
An interrupted action blocks conflicting work pending review.
On restart the control window restores the latest 64 distinct operations.
Each file in a selection has its own history entry.

### Verified moves between volumes

Use a disposable shared workspace, either unmanaged or enrolled with a
[version 4 selection](MANAGED_UPDATE_PILOT.md). Set
`SUMAFILE_PILOT_MOVE_DRIVE` to one uppercase drive letter before launching
the supervisor and desktop. Both drives must be fixed local NTFS. Create
the destination's `output` folder in advance at the same workspace path
on that drive. Use the workspace's own drive letter to exercise this
copy path without a second volume. Leave the variable unset to hide it.

In the copy window, select one root file, choose **Move and verify** and
check both paths before confirming. The destination must be vacant.
The window records both parent identities before showing the dialog.
If either folder changes while the dialog is open, the move stops before
creating a ticket. Check the drive, refresh and review the paths again.
This explicit version 10 ticket uses `submit_local_move`. The engine
flushes, verifies and publishes a new file, then checks both revisions
and the preserved metadata before renaming the source into
`profile\move-<operationId>.kept`. **This frees no space on the source
drive.** The receipt reason is `verifiedMove` and history starts at `moved`.

Undo parks the verified copy beside the destination as
`.sumafile-<operationId>.undo` and restores the retained source. Redo
reverses those steps. Before either command, the service hashes both
files through the handles it holds for the renames. This costs one full
read of each file, outside the history transaction. A read error or
content mismatch leaves the files and history unchanged, even if both
stored revisions still match. Preserve both files for inspection.
Each rename stays on its own volume. Keep both
trees, the profile and the same drive choice available for history.
For managed profiles with receipts on several drives, see the
[maintenance drive settings](MANAGED_UPDATE_PILOT.md) before updating.
After an interruption, look up the original ID. If it needs review, keep
all surviving files on both volumes and do not repeat the move.

#### Qualify two physical disks

Use a standard PowerShell 7 session and a matching local pilot stage from
`scripts/test-engine-pilot.ps1`. The hardware tests are excluded from the
ordinary test build. Choose two fixed NTFS drives on different physical
disks. The runner accepts directly attached NVMe, SATA, ATA and SAS disks
with at least 256 MiB free. The account must be able to create a fresh
directory at the root of each drive. No formatting or drive assignment
is involved.

From the repository, set `$stage` to the verified stage path and `$work`
to a scratch directory. Substitute the two approved letters.

```powershell
dotnet build tools/SumaFile.PilotTests -p:SumaFilePhysicalMoves=true --artifacts-path "$work\build"
if ($LASTEXITCODE) { throw 'Hardware test build failed' }
.\scripts\test-physical-moves.ps1 -FirstDrive C -SecondDrive D -Stage $stage `
    -TestAssembly "$work\build\bin\SumaFile.PilotTests\debug\SimpleFile.Tests.dll" -Results $work
```

Each case creates and removes its own `SumaFile-VolumeTest-<guid>` pair.
The runner records both disk numbers and volume IDs in `endpoints.json`
and writes a TRX report per direction. Require ten passes in each report.
Coverage includes late occupants, interrupted publication and source
retirement, verified contents and distinct volume identities, managed
update and rollback, and Undo and Redo after relaunch. These checks cover
the staged pilot on the selected disks. The ordinary transfer engine has a
separate [FAT32, exFAT and ReFS procedure](TRANSFER_VALIDATION.md#qualify-local-filesystems)
and [physical media checks](TRANSFER_VALIDATION.md#test-an-existing-physical-drive).
Those results do not expand the pilot's fixed NTFS admission rules.

#### Disconnect and remount the pilot output

Use a standard PowerShell 7 session on Windows with a matching isolated
pilot stage, including the two trial builds. Choose a short local fixed
NTFS directory for `$work`. Keep it, `$stage` and temporary paths off
the test letter. Choose an unused letter in place of T if necessary.
The hardware and remount suites have separate build flags.

```powershell
dotnet build tools/SumaFile.PilotTests -p:SumaFileFixedRemount=true `
    --artifacts-path "$work\build" -o "$work\remount-tests"
if ($LASTEXITCODE) { throw 'Remount test build failed' }
.\scripts\test-fixed-remount.ps1 -Letter T -Stage $stage -WorkRoot $work `
    -TestAssembly "$work\remount-tests\SimpleFile.Tests.dll"
```

The [controller](../../scripts/test-fixed-remount.ps1) runs the pilot and
test host without elevation. Review the UAC prompt for the [disk helper](../../scripts/lib/fixed-remount-disks.ps1)
on a trusted checkout. The helper creates two new 512 MiB expandable NTFS
images. It never accepts existing images. No physical disk unplug is needed.

1. A managed move publishes a file. A separate unmanaged move is undone,
   leaving its verified copy parked on the first image.
2. With the image absent, activation must defer and Redo must fail without
   altering the history or retained files.
3. A second image takes the same letter. Identical copies occupy the same
   names. Neither can authorize a handoff or Redo.
4. The first image returns. Activation, relaunch and history must succeed.
   The controller requires one passing test in `remount.trx` and confirmed
   image cleanup before printing `SUMAFILE_FIXED_REMOUNT_VERIFIED`.

Keep the private `run-…` evidence directory with the build record. Check
`failed` if the helper stopped. An image whose identity or detachment
cannot be verified is left in place. This test disconnects an idle output
volume between commands. See [power-loss qualification](TRANSFER_VALIDATION.md#power-loss-qualification)
for the separate active-write and hardware checks.

### Reviewed alternate names

When the user chooses Keep both, Explorer creates a version 8 ticket for
the exact alternate name. The engine reserves the source and existing
file for reading and the alternate name for writing. It verifies the
two file revisions and both parents again before publication. A late
collision never permits replacement. A completed receipt records the
alternate destination. Undo and Redo leave the existing file alone.

### Reviewed replacements

Explorer can propose a version 9 ticket in an unmanaged workspace or a
[version 3 or later managed installation](MANAGED_UPDATE_PILOT.md). The
`submit_local_replace` command must match the epoch, operation ID, paths
and both reviewed revisions. An ordinary copy, skip or move cannot become
a replacement. [Try both confirmations](ENGINE_EXPLORER.md#review-a-replacement)
before testing interruptions.

The worker verifies a private copy in the destination folder. The original
stays in place during copying. With both files open, the engine records
three steps in the ticket's `replacement_steps` table for each exchange.

| Last recorded step | Files at the time of that record during initial publication |
| --- | --- |
| `prepared` | The existing file at the destination and the verified copy at `.sumafile-<operationId>.ready` beside it |
| `parked` | The existing file in `profile\replace-<operationId>.kept` and the verified copy still beside the destination |
| `published` | The original retained in the profile and the verified copy at the destination |

These are two separate renames. Neither can displace an unexpected file.
An interruption between a rename and its record can leave the files one
step ahead. Preserve the entire workspace on a review result. The engine
will neither repeat the exchange nor roll it back automatically.

Undo parks the new file in `profile\undo-<operationId>.kept` and restores
the original. Redo parks the original again and restores the new file.
Each action checks both identities, their revisions and the completed
record chain. A pending action protects both objects even after a rename.
The pilot also stops just after the first rename, before recording
`parked`. It places an unrelated file at the vacant path and checks the
surviving files and the pending decision after two restarts.

### Reviewed skips from Explorer

An explicit skip initially uses a version 6 queue ticket. Its checksum
binds the original version 4 or 5 proposal, command ID, conflict version
and layout. Neither an ordinary submit nor a different conflict answer
can accept it, even if the destination becomes available after a restart.
The engine checks both file revisions before settling the choice.
It restores the original ticket layout and checksum in the same transaction
that records the terminal skip. History and replay use the existing
`destinationExists` receipt without an Undo entry.

If the client disappears before acceptance, preserve the profile and check
the original ID. An unconfirmed ticket cannot enter a maintenance snapshot.
Do not change the ticket version or delete the queue to force a drain.

### Copy limits

The window stops offering new copies at 64 unresolved destinations,
4,096 detailed operations or 16,384 total accepted IDs. A fresh admission
check runs before creating a proposal. The engine checks again on acceptance.
Existing copies can still settle. Clients can replay receipts.

From 1,024 accepted jobs, an established owner checks for older receipts
on open with admission active, or when reopening drained admission. It
keeps the 256 newest acknowledgements in full. Compaction requires a
settled result, its ACK and an exact match in the durable projection.
Pending cases, operations with prior history actions and unconfirmed
results stay in full. Exactly one row must match by receipt or operation
ID, and all its fields must agree, including path capitalization. The
owner skips a projection with outstanding SQLite sidecars, a view in
place of a history or replay table, or a trigger on those tables. It
leaves that database untouched. Each batch processes at most 64 entries.

The first batch upgrades index version 1 to 3, or 2 to 4, in the same
transaction. A compact record retains the original ID, intent digest,
sequence and checksum. Replay reconstructs the same receipt and verifies
that checksum. The authoritative tickets, staged evidence and Undo files
remain intact. Compaction frees detailed slots. It does not reclaim all
disk space or expire old IDs.

When pending work clears, refresh. At the detailed limit, close and reopen
the idle pilot to run the retention check. If every result is protected or
the lifetime limit is reached, preserve the workspace and use a fresh
stage. Never clear the index or tickets to regain space.

To exercise the full limit separately on a disposable fixed NTFS volume,
set `TEMP` and `TMP` to a dedicated test folder and run the following.

```powershell
cargo test --offline --locked -p simplefile-service --features engine-pilot --lib full_catalog_reopens_on_thaw_without_forgetting_any_guid -- --ignored
```

### Check the classic menus

The normal explorer now uses File, Edit, View, Transfer, Organize, Tools,
Plugins and Help above the address field. At compact widths the headings
move under Menu. View retains the pane and view controls. Plugin pins live
under Plugins, including checked panel toggles. Saved toolbar rows remain
available for a settings round trip.

In the regular app, test the keyboard with custom bindings, both panes,
an archive, an active provider and a pinned panel. Change selection while
a menu is open and verify that a stale command cannot act on the new
selection. Check text scaling, high contrast and screen reader output.
The offscreen probe covers menu construction, light and dark themes,
compact layout and command availability. It checks the styled buttons
for horizontal and vertical clipping and measures the gap before Commands
over 16 layouts. At a fixed width of 680 effective pixels it tries 100%,
125%, 150% and 200% font sizes, then restores them. It also sweeps across
the caption threshold in both directions. The probe exercises the arrow
handler on native controls, checks that disabled commands are skipped,
and verifies focus returns to Edit after resizing with an open popup.
It leaves Windows accessibility and display settings untouched. Real
keyboard events, Alt key tips and screen reader output still need an
interactive check.

For a manifest-only run, add **-MenuLoad -MenuManifests** followed by
the absolute path to a trusted, locally staged **plugins** directory
on a fixed drive. The runner copies the bundled list and three plugin
manifests. It checks their hashes and runs discovery with backend startup
disabled. It verifies Git and Remote command labels on all 28 visits each
to Plugins and the palette, then disables Git with a disposable approval
store and checks the previous command is stale. The report records the
versions, hashes and command counts. This exercises the contribution
catalog. It cannot verify the original ZIPs, activation or remote I/O.

Add **-MenuLoad** alongside **-DesktopSmoke** for the optional load test.
It stages the browsing service and creates disposable directories with
10,000 and 100,000 real entries. Each size runs idle and while copying.
The probe checks destination bytes and retires each temporary copy.
The runner records raw samples in the results directory and summarizes
menu, palette and dispatcher timing with process resource measurements
in the menuLoad section of pilot-evidence.json. Run
`node scripts/summarize-menu-load.mjs <menu-report.json>` to check
the samples again. The 100 ms menu opening p95 is a local target.

### Compare two Release builds

Use the same probe, listing service, plugin manifests and display scale
for seven pairs of runs on the same machine. Change which build goes
first on each round. Keep the raw menu reports and the build identities.
Pass the reports to `node scripts/compare-menu-load.mjs` in pair order,
baseline first and candidate second within each pair, regardless of launch
order. The command requires 14 reports. It rejects repeated timings,
different scales and mismatched plugin inputs.

For each folder size and copy state, the report lists the median of the
seven measurements for each build. The paired change is the median of
candidate minus baseline within each round. A positive value means an
increase. Handle and working set changes measure growth within the
sample. The report also counts rounds above the menu latency target.
The runner cannot verify identical machines or build options from timings
alone. Check these separately and repeat for each display scale. Live plugin
activation, keyboard navigation and accessibility need their own checks.

#### Local comparison on 28 December 2026 UTC

Seven pairs compared `a7b1756` with the menu cleanup in working tree
`6adea0df42a7` (checkout SHA-256 prefix). Both x64 Release builds used
the baseline probe, the same listing service and three inactive plugin
manifests at 100% scale. Each cell shows the baseline and candidate
medians of per-run p95 times in milliseconds.

| Entries | Copy running | Menu open | Palette open | Dispatcher |
| ---: | --- | ---: | ---: | ---: |
| 10,000 | No | 17.34 → 17.45 | 14.02 → 14.34 | 9.87 → 9.30 |
| 10,000 | Yes | 26.43 → 19.72 | 8.39 → 8.58 | 11.16 → 10.13 |
| 100,000 | No | 17.96 → 17.49 | 6.99 → 7.35 | 9.53 → 9.48 |
| 100,000 | Yes | 21.08 → 19.59 | 8.56 → 9.09 | 10.07 → 9.32 |

The highest menu opening p95 across all 56 samples was 30.27 ms.
With copying active, the median paired changes were −6.93 and −1.11 ms
for the smaller and larger folders. Palette opening medians increased
slightly in all four cases. This comparison covers the cleanup on one
machine. Both builds already used classic menus.

#### Keyboard and focus changes on 28 December 2026 UTC

Seven further pairs compared `e78195c` with working tree `1a4c0af98fa1`.
Both x64 Release builds used the probe and listing service from the
baseline, the same three inactive manifests and 100% scale. The timing
probe therefore excludes the new keyboard exercises. Separate desktop
tests exercise keyboard focus. The values are median p95 milliseconds.

| Entries | Copy running | Menu open | Palette open | Dispatcher |
| ---: | --- | ---: | ---: | ---: |
| 10,000 | No | 18.14 → 17.87 | 14.01 → 14.12 | 10.98 → 10.65 |
| 10,000 | Yes | 19.98 → 19.22 | 8.43 → 8.55 | 10.59 → 10.45 |
| 100,000 | No | 16.76 → 16.93 | 7.67 → 7.56 | 9.15 → 9.91 |
| 100,000 | Yes | 19.68 → 19.97 | 8.63 → 8.81 | 8.89 → 10.57 |

All 56 menu opening p95 values stayed below 100 ms. The highest was
22.48 ms. With copying active the median paired changes were −0.37 ms
and +0.06 ms. Dispatcher p95 increased in six of seven 100,000-entry
copy pairs, with a median paired increase of 1.10 ms. Check this again
on other displays and with active plugins.

#### Active Git extension on 28 December 2026 UTC

Seven alternating pairs compared `e78195c` with checkout `dd263acd919c`
at 100% scale on one machine. Both x64 Release builds used the same
listing service and a separate copy of the baseline probe. This local
experiment started only the Git backend, from a verified copy of the
installed plugin. The standard pilot still loads manifests only.
Each run checked the active backend on 28 menu and 28 palette visits,
then disabled Git and checked that its command disappeared.

Each cell shows the baseline and candidate medians of per-run p95
times in milliseconds.

| Entries | Copy running | Menu open | Palette open | Dispatcher |
| ---: | --- | ---: | ---: | ---: |
| 10,000 | No | 32.32 → 31.67 | 14.38 → 13.60 | 12.46 → 10.69 |
| 10,000 | Yes | 36.81 → 39.65 | 9.60 → 9.39 | 10.22 → 11.08 |
| 100,000 | No | 29.39 → 29.27 | 6.92 → 6.92 | 9.41 → 9.87 |
| 100,000 | Yes | 36.06 → 36.15 | 9.60 → 10.01 | 10.15 → 9.50 |

The highest menu opening p95 was 40.54 ms. During copying, the median
paired increases were 2.29 ms and 0.25 ms for the smaller and larger
folders. Repeat on other displays and with other active providers.

Two earlier baseline attempts failed before loading Git. The next menu
opened while View options was still closing. Both measured builds waited
for the WinUI `Closed` event, which arrived 132–215 ms after requesting
closure. The 14 measured runs exclude those attempts and the unpaired
candidate check.

## Ownership and recovery

For a checksum-backed version 1 or 2 unstarted copy, follow the
[explicit legacy handoff](ENGINE_MIGRATION.md) first. A reviewed eligible
ticket becomes an unaccepted version 4 proposal under the same ID.
Version 3 Sync reviews stay in their original queue.

1. **Upgrade a single-ticket fixture.** The service adapter accepts
   `SUMAFILE_COPY_MIGRATE_FROM` only with the original lowercase 32-digit
   operation GUID and `SUMAFILE_COPY_PILOT_ID=shared-v1`. It holds the
   owner and ticket lease, checks the proposal and builds the index
   before switching the marker. Repeating the migration preserves the
   original attempt, staging evidence, receipt, acknowledgement and
   Undo eligibility. Ordinary queue versions 1–3, foreign tickets, active
   leases and damaged records block the transition.
2. **Hand off an idle shared profile.** Freeze new admissions through
   [the existing pilot API](../../ipc/schema/README.md#shared-pilot-profiles).
   Require both frozen and drained. Close the adapter and wait for its
   process to release the profile. A supervisor then starts the engine
   with a one-use launch pipe. The engine verifies its launcher and
   profile, takes the same exclusive owner handle, checks the durable
   state and binds the profile to the measured build. This transition
   is one-way for this disposable fixture. A different generation or
   the old adapter cannot silently take it back.
3. **Reconnect.** The supervisor uses a single exclusive file handle
   per profile. Discovery uses a bounded DPAPI-protected record tied
   to the Windows user, profile and build. Clients check the engine
   process, start time, path, session and pipe server PID before the
   authenticated handshake. The local pipe rejects remote connections.
   Each connection has five seconds to complete login. Clients obtain a
   fresh epoch and replay the durable stream before relying on progress.
4. **Handle a failure.** Closing a client leaves accepted work running.
   Explicit cancellation requires a current epoch and an eligible worker.
   An independent browser can restart while the original engine continues.
   A replacement supervisor can adopt a healthy engine. A dead engine
   requires reconciliation under the original ticket lease before serving
   clients. An accepted job without a terminal receipt becomes
   `needsReview`. Its destination remains reserved and it grants no Undo.
   An acknowledged receipt alone cannot clear that reservation.
5. **Stop safely.** Authenticated shutdown requires frozen, drained
   admission. After crashes the supervisor backs off for one and two
   seconds and stops after three failures within five minutes. Exit code
   4 means the restart budget is exhausted. Reopening the supervisor does
   not reset it. After a crash, the supervisor verifies readiness every
   15 seconds and clears previous failures after two minutes of sustained
   health. The independent browser can still list directories.
   A timeout or failed handshake never authorizes killing a live owner.

The workspace checkpoint stores only the fixture panes, active tabs, view,
pin state and operation IDs. It ignores credentials, free-form titles,
navigation history and commands. A corrupt snapshot falls back to the last
validated backup or an empty layout. Restoring an ID never submits a copy.

## Pilot maintenance boundary

`PilotMaintenance.TryAcquireAsync` checks a live engine, freezes new
admission and asks the engine whether the captured work has drained.
If work remains, it undoes only a freeze it owns using the same epoch and
version. A previous freeze remains in effect. A positive result requires
authenticated shutdown, a clean exit on the original process handle, the
matching retired registration, an exclusive supervisor lock and the same
generation marker. The lock prevents a competing launch until disposal.
Missing and previously retired registrations cannot grant a new lease.
The [managed trial](MANAGED_UPDATE_PILOT.md) collects this evidence for
each enrolled profile before changing its own selection. The installed
updater and other transfer routes remain independent.

## Qualification boundary

The test harness encloses its process tree in a cleanup job. The submitter
does not own the engine's lifetime. Tests check durable outcomes and file
contents after real process loss, including combined failures. They also
exercise rollback of interrupted writes to the ticket and index.

The build digest detects mixed staged files and roots. It supplies no
publisher trust or signed update path. The fixture does not qualify ordinary
desktop transfers, arbitrary directories, general overwrites, untested volume pairs, provider or
network storage, Windows logoff, production safe mode or app updates.
Leave the feature off for regular builds.
