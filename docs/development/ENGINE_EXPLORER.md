# Test the engine from the regular Explorer window

This opt-in route connects the regular WinUI copy command and transfer queue
to an already running local copy engine. Use a disposable Windows stage on
a fixed NTFS volume. Ordinary launches keep their existing transfer path.

## Open both windows

Build a fresh [engine desktop stage](ENGINE_PILOT.md#try-the-desktop) with
`-Desktop` or `-DesktopSmoke`. Use the printed stage directory below. Run in
an unelevated PowerShell session.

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
   intact. Move, multi-file, outside-folder and retry requests through this
   command are refused. No alternate writer takes over.
4. For a long copy, close the Explorer window after acceptance. Recheck
   the original operation in the copy window. Reopen Explorer while the
   operation is still active. Open **Transfers** to follow its original
   ID. If the outcome is unclear,
   inspect the existing entry before starting anything else. Closing the
   observer never sends a cancel or shutdown request to the engine.

## Boundaries

The branch in `MainWindow.TransferWithConflictAsync` runs before the regular
ticket is created. The engine owns the sole proposal, acceptance and result.
The client verifies the selected generation, engine identity, profile,
admission and source, submits once, then projects and acknowledges the
receipt. A missing reply leaves the row unconfirmed with its operation ID.

The two roots can contain existing plain subfolders up to 32 levels deep.
Each action copies one ordinary file with its original name to an absent
target. The service rejects junctions, alternate streams, case-sensitive
folders and unverified identities. Nested tickets store the source revision
and both parent identities. The engine checks these again at admission and
before publishing. Undo and Redo also check the original parents. A pending
review can block the same leaf name in another folder after a rename.
The control window lists only the two roots and shows the relative paths
of nested copies in history.

The staged executable needs an explicit launch mode. The restricted window
does not start the ordinary queue, workflow scheduler, plugins, preview,
drop targets, shell commands, sync or report exports. Its browser service
uses a separate process role, a pinned disposable database and the same
method list as the host. Both sides refuse other commands on every
connection. Raw transfer frames are disabled. Only entry-fact cache writes
are permitted through this role.

Closing the window releases its participant lease after outstanding
requests finish. Maintenance requires exclusive access and fresh consent.
On reopen, Explorer scans a bounded, fixed prefix of engine changes and
observes outstanding acceptances on one connection. This read-only path
never accepts, settles or acknowledges a job. A new engine epoch requires a
new window. The original copy window handles recovery and receipt projection.

Keep ordinary app instances, other programs and external tools away from
the disposable stage. Independent writers do not share this admission
protocol. Directory trees, cross-volume and network copies, other filesystems,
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
