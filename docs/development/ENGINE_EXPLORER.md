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

Wait for the copy window to load. Leave that window open. Place an ordinary
disposable file in `workspace\input` with no matching name in
`workspace\output`. In the same PowerShell session run the following command.

```powershell
.\desktop\SumaFile.exe --engine-explorer --no-plugins
```

The second window opens the normal Explorer with input and output panes.
It uses a new `explorer-<id>` profile in the stage and the matching general
service in the stage root. It refuses an incomplete launch context, missing
engine, unsafe recovery window or mismatched build. It never launches a
replacement engine or reopens admission.

## Verify a copy

1. Copy exactly one file from input into output using Copy and Paste or
   Copy to folder. Watch the row in the regular transfer window. Once it
   starts, use the copy window for Pause, Resume and Cancel.
2. Refresh the copy window. Verify one completed entry and compare the
   source and output hashes. Undo and Redo there. No second Undo is added
   to the Explorer stack.
3. Attempt the same copy again while output exists. Its bytes must stay
   intact. Move, multi-file, other-folder and retry requests through this
   command are refused. No alternate writer takes over.
4. For a long copy, close the Explorer window after acceptance. Recheck
   the original operation in the copy window. If the outcome is unclear,
   inspect the existing entry before starting anything else. Closing the
   observer never sends a cancel or shutdown request to the engine.

## Boundaries

The branch in `MainWindow.TransferWithConflictAsync` runs before the regular
ticket is created. The engine owns the sole proposal, acceptance and result.
The client verifies the selected generation, engine identity, profile,
admission and source, submits once, then projects and acknowledges the
receipt. A missing reply leaves the row unconfirmed with its operation ID.

This check covers a single local create-only copy. On every connection,
including a service restart, the Explorer's ordinary IPC client blocks
file writes, shell launches, transfer recovery, updates and unknown methods
before sending a request. It still permits browsing and listing controls.
Only the fresh shell profile's settings and entry-fact cache can be written
through that client. The engine uses its own authenticated connection.

This guard covers IPC. Direct desktop operations such as report exports,
sync jobs, workflows and external tools still need their own coordination.
Keep those operations away from the stage and use only disposable files.
General path support, other writers,
installed launcher integration and profile migration require separate
qualification. The Explorer window must be reopened after engine restart.

`LocalCopyExplorerTests.cs` exercises the queue adapter with a real
supervisor and engine, a second authenticated client, a simulated
registered window, admission freeze, occupied output and receipt replay.
The `-DesktopSmoke` suite also starts an offscreen WinUI process with
a separate general service. It calls the real MainWindow transfer command,
then checks both process exit codes, the receipt and ACK, input and output
hashes, an unrelated sentinel, and the absence of a regular queue ticket.
It also lists the folders before and after trying to create a directory
through both the typed and raw ordinary service APIs.
The manual steps above exercise the interactive commands.
