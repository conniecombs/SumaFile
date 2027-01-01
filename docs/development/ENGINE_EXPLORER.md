# Test the engine from the regular Explorer window

This page covers the isolated test build. For ordinary user-selected
folders in a matching desktop build, see [Background transfers](BACKGROUND_TRANSFERS.md).
That desktop route also supports reviewed creation of missing branches,
interrupted copy decisions and two selected local NTFS volumes. The fixed
input and output fixture here keeps the narrower compatibility checks.

This opt-in route connects WinUI copy and move commands and the transfer queue
to an already running local copy engine. Use a disposable Windows stage on
a fixed NTFS volume. Ordinary launches keep their existing transfer path.

## Open both windows

Build a fresh [engine desktop stage](ENGINE_PILOT.md#try-the-desktop) with
`-Desktop` or `-DesktopSmoke`. Use the printed stage directory below. Run in
an unelevated PowerShell session.

Close ordinary SumaFile windows and wait for their tasks to finish first.
This build separates ordinary writers and engine participants across Windows
sessions for the same account. Keep older builds and external programs away
from the disposable stage.

```powershell
$env:SUMAFILE_ENGINE_TEST_ROOT = 'R:\path\to\stage-...'
Set-Location -LiteralPath $env:SUMAFILE_ENGINE_TEST_ROOT
Start-Process -FilePath .\SumaFile.PilotSupervisor.exe -ArgumentList '--desktop'
```

Wait for the copy window to load. Leave that window open. Prepare fresh
disposable folders and a small sample. In the same PowerShell session run
the following commands.

```powershell
New-Item -ItemType Directory -Path .\workspace\input\source, .\workspace\output\target
Set-Content -LiteralPath .\workspace\input\source\example.txt -Value 'Example'
.\desktop\SumaFile.exe --engine-explorer --no-plugins
```

The second window opens the normal Explorer with input and output panes.
It uses a new `explorer-<id>` profile in the stage and the matching general
service in the stage root. It refuses an incomplete launch context, missing
engine, unsafe recovery window or mismatched build. It never launches a
replacement engine or reopens admission.

## Verify a copy

1. Open the source folder on the left and the target folder on the right.
   Select the sample on the left and use **Copy to other pane**. You can
   also use **Copy**, switch panes and choose **Paste**. These commands
   share an in-window selection and leave the Windows clipboard alone.
   Open **Transfers** to see progress. Use the original copy window for
   Pause, Resume and Cancel after acceptance.
2. Refresh the copy window. Verify one completed entry and compare the
   source and output hashes. Undo and Redo there. No second Undo is added
   to the Explorer stack.
3. Attempt the same copy again while output exists. Its bytes must stay
   intact. The copy command refuses move, outside-folder and retry requests.
   No alternate writer takes over.
4. For a long copy, close the Explorer window after acceptance. Recheck
   the original operation in the copy window. Reopen Explorer while the
   operation is still active. Open **Transfers** to follow its original
   ID. If the outcome is unclear,
   inspect the existing entry before starting anything else. Closing the
   observer never sends a cancel or shutdown request to the engine.

## Copy a selection

Put several new files in the same input folder. Refresh the left pane and
select the files. Use either copy command above. Each selected file gets
its own transfer row, operation ID, receipt and Undo entry after acceptance
and successful publication. The window accepts up to 32 outstanding files.
The copy window continues to offer single-file controls.

Try including a file whose output name already exists. Check the listed
paths. **Cancel** is the default and leaves the whole selection unqueued.
Repeat and choose **Skip and copy others**, or **Skip existing** if every
name was occupied. Verify the existing bytes stay unchanged and only new
copies offer Undo. The same choice applies to folder contents.

To copy without disturbing an occupied name, choose **Keep both**. Check
each pair first. For example, an existing `report.tar.gz` can stay beside
`report.tar (2).gz`. Explorer tries suffixes 2 through 100, reserving names
for the whole selection. If any conflict lacks a suitable name, Keep both
is unavailable. A changed original or a new occupant at the
reviewed path blocks that copy. The engine never chooses another name on
its own. Undo and Redo apply only to the new copy.

During review the window holds no selected file handle or engine reservation.
For a stale-choice test, edit one of the listed files before confirming.
Explorer must refuse the selection. A changed folder, new conflict or
missing file during the second scan also requires a fresh review.
Without a review handler, an occupied target blocks the selection.

Once queued, each request
rechecks its source and folders when it starts. A later error or cancellation
affects that file independently. Earlier successful copies stay in place.
Closing Explorer drops any requests still waiting locally. Only accepted
operations survive the window. Check the original copy window when a
submission was interrupted.

## Review a replacement

Use an unmanaged workspace or a [version 3 or later managed installation](MANAGED_UPDATE_PILOT.md).
Put different text in `input\notes.txt`
and `output\notes.txt`. Select just the input file and copy it to the
output folder. Choose **Review replacement…** and check both full paths.
Try cancelling first. Both dialogs default to Cancel. Neither file should
change and no request should be queued.

Repeat and choose **Replace file**. Verify the input still exists and
the output now contains its text. In the copy window, refresh and use
**Undo** to restore the original output. **Redo** returns the new copy.
Changing the source, the output or the retained file blocks the next
history action. Replacement is unavailable for moves, folder contents,
multi-file selections and older managed profiles.

An interruption can leave the output name vacant. Preserve the entire
workspace and [check both versions](ENGINE_PILOT.md#reviewed-replacements)
before doing anything else. Do not resubmit the operation.

## Create a matching folder

Use a shared fixed NTFS workspace, either unmanaged or enrolled with a
[version 5 folder reader](MANAGED_UPDATE_PILOT.md). Select one ordinary
input folder, navigate the right pane to its intended parent and choose
**Create matching folder**. Check both paths. Try **Cancel** first and
verify that nothing appears on the right. Repeat and choose **Create
folder**. Refresh the copy window to see **Folder created**.

This command creates one empty directory with inherited permissions.
It accepts empty source folders and leaves the full source tree intact.
The review compares the names directly inside the source folder before
and after confirmation, even when the folder timestamps are unchanged.
If the listing changes, review the selection again.
It does not copy children or folder settings. To prepare a deeper tree,
open the matching folders on both sides and repeat for each missing child
within the 32-level limit. Then copy or move the files separately.

The service records acceptance before creating the leaf exclusively
under its original parent. An existing name, junction, changed selection
or missing parent cannot authorize a merge. Folder receipts have no Undo
because new files may already be inside. After a lost reply, check the
original operation in the copy window. Keep the entire tree intact if
review is required.

## Copy folder contents

This command copies files into an existing folder tree. It includes hidden
and system files, leaves the source in place and never replaces a file.
Use a new sample under the same workspace.

```powershell
New-Item -ItemType Directory -Path .\workspace\input\books\chapter, .\workspace\output\books\chapter
Set-Content -LiteralPath .\workspace\input\books\page.txt -Value 'Introduction'
Set-Content -LiteralPath .\workspace\input\books\chapter\page.txt -Value 'Chapter'
```

Return the two panes to the input and output roots and refresh them.
Select **books** on the left. Choose **Copy folder contents**, review
the paths and click **Copy files**. Check both output files, then undo
one copy in the original control window. The other file and both output
folders must remain in place.

The initial scan requires every corresponding output folder to exist.
It rejects missing folders, empty source branches, inaccessible or linked
entries, non-file conflicts and selections above 32 files or 64 folders
including the selected root. Both paths must fit the 32-level depth limit.
Matching filenames in different branches are allowed. The queue waits for
conflicting rows, including ones restored after restart. New files added to
the input after scanning are outside this selection. Each file is rechecked
when it starts. This command does not create folders or copy directory
permissions, timestamps or other directory metadata.

## Move selected files

Use fresh disposable files in the left input pane and an existing output
folder on the right. Select up to 32 ordinary files from one folder and
choose **Move to other pane**. Review each source and destination. Moving
removes the input name. An occupied target blocks the selection before
queueing. There is no replacement, merge or automatic skip for moves.

1. Choose **Cancel** first. Check that both panes and the queue are unchanged.
2. Repeat and confirm. Every file moves independently. Check that each
   successful entry appears only under output and reads **Moved** in the
   original control window. A later error can leave a partial selection.
3. Choose **Undo move** there. The same file should return to input.
   **Redo move** sends it back to output. A new occupant at either return
   path must block the action without changing that occupant.
4. If a move was interrupted, inspect **both** folders and the original
   operation ID. An uncertain rename requires review. A lost reply never
   authorizes repeating the move. Keep the input, output and profile together.

Only explicit move commands can submit this operation. The engine
requires a single-link file, the original revision and both original
parent folders on the same fixed NTFS volume. The rename uses the verified
handle and cannot replace a file. Each rename is a single step with no
in-progress pause or cancellation control in Explorer. Cut, moving the
directories themselves and cross-volume moves remain outside this route.

## Move folder contents

Use the [folder example](#copy-folder-contents) with fresh, empty matching
output folders. Select **books** and choose **Move folder contents**.
Check both file paths in the review. Hidden and system files are included.
Cancel first, then repeat and confirm. Both input folders must remain in
place, along with any unrelated files in the output folders. Undo one file
and verify that only that file returns to its original input folder.

The same file, depth and folder limits apply as for folder copies. One
occupied name or a missing output folder blocks the entire selection
before queueing. Each accepted file moves independently. If the window
closes midway, review the individual receipts before continuing.

## Boundaries

The branch in `MainWindow.TransferWithConflictAsync` runs before the regular
ticket is created. Explorer writes the proposal. The engine owns acceptance
and the result.
The client verifies the selected generation, engine identity, profile,
admission and source, submits once, then projects and acknowledges the
receipt. A missing reply leaves the row unconfirmed with its operation ID.

Explorer reports **Skipped** only for a confirmed choice bound to both
file revisions. The original copy window records the existing
`destinationExists` outcome with no Undo. A later collision on a new copy
is still a failure. Never retry a missing skip reply as a copy.

The two roots can contain existing plain subfolders up to 32 levels deep.
Only **Keep both** selects a different output name. Every rename requires
a vacant target, including each step of a replacement. The service rejects junctions, alternate streams, case-sensitive
folders and unverified identities. Nested tickets store the source revision
and both parent identities. The engine checks these again at admission and
before publishing. Undo and Redo also check the original parents. A pending
review can block the same leaf name in another folder after a rename.
The control window lists only the two roots and shows the relative paths
of nested copies in history.

Before publishing a copy, the service verifies creation and write times,
logical length, user extended attributes and the read-only, hidden, system, not-content-indexed,
compressed and sparse flags on the staging file. On compression-capable
NTFS, the worker sets or clears compression on its own empty staging handle
when the destination folder has a different default. The sparse path reads and verifies the logical
contents, leaving whole zero blocks unwritten and extending the file to
its full length. Physical extents and compressed size may differ.
The service rechecks the original source revision and refuses
publication when the metadata differs.

The isolated worker makes one attempt with the verified staging handle.
It cannot reopen a failed writer with weaker sharing rules or retry
publication by path. An encrypted source requires an already encrypted
staging file. Check the original receipt before retrying any uncertain
result, even if a competing destination has since disappeared.

The staged executable needs an explicit launch mode. The restricted window
does not start the ordinary queue, workflow scheduler, plugins, preview,
drop targets, shell commands, sync or report exports. Its browser service
uses a separate process role, a pinned disposable database and the same
method list as the host. Both sides refuse other commands on every
connection. Raw transfer frames are disabled. Only entry-fact cache writes
are permitted through this role.

The [folder session](../../src-winui/SimpleFile.Core/ExplorerFolderSession.cs)
pins both roots before opening either pane. It binds each review to the
current browser connection and both panes' navigation and content versions.
It drops stale answers after a disconnect, navigation or refresh. If the
listing process dies, [recovery](../../src-winui/SimpleFile.Core/ExplorerBrowserRecovery.cs)
rebinds the restricted client and reloads just those folders. No ordinary
drive discovery, file watcher or transfer retry runs during recovery.

Closing the window releases its participant lease after outstanding
requests finish. Maintenance requires exclusive access and fresh consent.
On reopen, Explorer reads the current list of accepted operations at the
history watermark, falling back to a fixed scan for older services. It
observes outstanding acceptances on one connection. This read-only path
never accepts, settles or acknowledges a job. A new engine epoch requires a
new window. The original copy window handles recovery and receipt projection.

See the [writer coordination rules](PILOT_ROUTES.md#independent-windows-and-services)
for the scope of process exclusion. Creating directory trees, cross-volume
and network copies, other filesystems,
installed launcher integration and general profile migration remain outside
the qualified route.

`LocalCopyExplorerTests.cs` exercises the queue adapter with a real
supervisor and engine, a second authenticated client, a simulated
registered window, admission freeze, occupied output and receipt replay.
The `-DesktopSmoke` suite also starts an offscreen WinUI process with
a separate general service. It calls the real MainWindow transfer command,
then checks both process exit codes, the receipt and ACK, input and output
hashes, an unrelated sentinel, and the absence of a regular queue ticket.
It also lists the folders before and after trying to create a directory
through both the typed and raw ordinary service APIs.
Separate smoke coverage kills and restarts an observer during an accepted
copy, verifies the same running ID in both windows and checks that only
the submitting client projects and acknowledges the result.
