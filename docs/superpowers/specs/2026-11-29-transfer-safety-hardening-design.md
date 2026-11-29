# Transfer safety hardening, part 1: design

Decided with the user on 2026-11-29. Of seven options for hardening the transfer engine the user chose A, B and F
first, then D and E. This document is A, B and F; they share the recovery code. D (Replace to the Recycle Bin) and E
(a free-space check before a transfer starts) get a design of their own afterwards.

## Intent

A transfer that is cut short must never cost a file: not by a crash of SumaFile, not by a kill, not by a power loss
or a drive pulled out. The engine's rules already say so. This work proves them by interrupting the engine at every
step, finds what an interruption left without waiting for the user to copy into the same folder again, and closes
the power-loss gaps that are known.

## What holds today

- A file is written under a hidden partial name and renamed when complete, so a half-written file never has its
  final name. An existing file is untouched until its replacement is complete.
- A move flushes each file to disk before it deletes the source.
- Every file a pass writes is named in an ownership record in the destination folder
  (`.sumafile-partial.state`). Recovery (`journal::recover_directory`) reads those records and cleans up, or
  finishes a move whose rename was lost.
- Recovery runs only when a later copy or move writes into that folder.

Described in full in [TRANSFER_TUNING.md](../../TRANSFER_TUNING.md), sections "How a file is copied" and "Recovery".

## Goals

1. **A.** Tests that stop the engine before each of its file-system operations, run recovery, and check that no file
   was lost. On Windows in CI and on Linux in development.
2. **B.** After a start, SumaFile finds and recovers what an interrupted transfer left, and says what it did.
3. **F.** The four known gaps are closed, or shown by a test on a real file system to need no change:
   1. a partial file that no record names is never cleaned up;
   2. an interrupted move of a hidden file is never given its final name;
   3. a same-drive Replace goes ahead without a record when the record cannot be written;
   4. recovery on FAT and exFAT, where a file's ID may change on a rename, was never tried.

## Non-goals

- Verifying what was written by reading it back (option C).
- Recovering when a folder is merely opened in a pane.
- Making a move all-or-nothing.
- A model of FAT or exFAT after a power loss: those file systems promise no order at all. F4 tests recovery on
  them after a crash, not after a power loss.
- FTP/SFTP transfers: the plugin has its own code; its downloads use the same records and benefit from B and F1.

## Anti-goals

- Recovery that deletes a file that might be the only copy. Where it cannot tell, it keeps the file and says so.
- Any cost added to every copied file. What is added is per task or per destination folder.
- Work on the app's start-up path. Start-up recovery is asked for after the first folder is shown, and runs in the
  file service.
- Test-only code in the app's build. The crash hook exists only under the `test-support` feature, as the operation
  counter does.

## Constraints

- Development is on Linux; the engine's Windows code runs only in CI, which the user starts by hand. Each CI round
  costs the user a run, so what can be proven on Linux is proven there first.
- The service's tests build on Linux only with a local patch that is not committed; CI is their real home.
- Records written by this version must be left alone by 1.2.0 nightlies and 1.1.5, and theirs must still be
  recovered by this one.
- The start-up budget of 50 ms is not raised.

## Approaches

**A, how to interrupt.**
- *In-process panic at operation N.* Simple, but unwinding runs the engine's own clean-up (it deletes partial
  files and releases records), which a real crash does not.
- *A child process that aborts before operation N (chosen).* The test starts itself again as a child with the
  number N; the operation counter's hook (`sumafile_transfer::ops::record`, called before every file-system
  operation of the engine) aborts the process when it has counted N. No clean-up runs, exactly as in a kill.
  The parent then runs recovery and checks the result.
- *A file-system layer that records and replays every write.* It could model a power loss exactly. It is a
  project of its own, and the engine would have to do all its I/O through it.

**A, power loss.** A kill keeps everything the engine had written. A power loss also loses what was written and
not yet flushed. Chosen: a bounded model on top of the child-process runs, described below, in place of a full
replaying layer. It is an approximation and is labelled as one.

**B, how to know where to look.**
- *Search the destination tree at start.* Complete, and unbounded: a destination can be a whole drive.
- *Recover a folder when it is opened.* Cheap, but changes files while the user is only browsing.
- *Remember the folders (chosen).* The service keeps, for each task that is running, a small list of the
  destination folders it writes into, and deletes the list when the task ends. A list still there at the next
  start is a task that did not end.

## Design

### A1. Crash at every operation

- **The hook.** Under `test-support`, `ops` gains a crash point: when the environment names a folder and a number
  N, the Nth counted operation on a path under that folder first appends its kind and path to a log file (and, for
  a Flush, the file's length at that moment), then aborts the process. Operations before it are logged the same
  way. Without `test-support` nothing is compiled in.
- **The runner** (service crate, test code). For one scenario: build the fixture tree; run the scenario once
  without a crash to count its operations T; then for N = 1..T: rebuild the fixture, start the child with N, wait
  for it to abort, run recovery in the parent, check the invariants. One file at a time (`manual_concurrency: 1`),
  so a run is repeatable.
- **Recovery in the parent** is what a user's next action would run: `recover_directory` on each destination
  folder, and, once B exists, start-up recovery.
- **Scenarios** (each small: one to three files, one of them larger than a copy buffer):
  copy into an empty folder; copy with Replace; copy with Keep both; move across "drives" (two roots);
  move across drives with Replace; same-drive move by rename; same-drive move with Replace (the swap);
  copy with "Write directly"; a file in several streams; a folder tree two levels deep; a hidden source file;
  Checksum mode.
- **Invariants**, checked after recovery, and again after a second recovery (which must change nothing):
  1. *Copy:* every source file is intact.
  2. *Move:* every file exists complete in at least one place, the source or the destination.
  3. No file under a final destination name has content other than the complete source content. (Write directly:
     the half-written file is gone after recovery.)
  4. *Replace:* the destination name holds the complete old file or the complete new file.
  5. Nothing of SumaFile's is left (partial file, backup, record) except what recovery reports as kept, and a
     kept file is complete or its source is intact.
  6. The scenario, run again after recovery, succeeds and ends in the same state as an uninterrupted run.
- **Coverage of the hook.** A source-shape test lists the file-system calls in `execute.rs`, `parallel.rs`,
  `staging.rs`, `journal.rs` and `path_conflict.rs` and fails for one with no counted operation beside it, so a new
  call cannot slip past the crash points.

### A2. The power-loss model

Stated assumptions (NTFS and other journaling file systems): metadata operations (create, rename, delete,
attributes) on one volume survive in order, so a loss takes a suffix of them; a Flush of any file makes the
metadata operations before it on that volume durable; a file's data survives only up to its last Flush.

From each crash run and its log the runner derives two more states and checks the same invariants:

1. *Unflushed tails are lost:* every file written since its last Flush is cut to the length it had at that Flush
   (to nothing if it was never flushed). This applies to data files and to records.
2. *The destination volume is behind the source volume* (moves between two roots): the destination is as it was
   at an earlier crash point M, not before its last Flush, while the source deletes up to N have happened. This
   is "the rename was lost and the source is gone", for every file and every such pair.

With "Flush to disk before finishing each file" turned off, a copy promises less (TRANSFER_TUNING says so); the
power-loss states are checked with the setting on, and for moves, which always flush.

### B. Recovery at start

- **The list.** One file per running task in the app-data folder (`transfers/<task id>.open`). Its first line,
  written and flushed when the task starts: the task's ID (the pass ID that partial names are derived from),
  whether it is a copy or a move, and the destination root. Then one line for each destination folder, appended
  when the pass creates that folder's record, flushed at most once a second. The file is deleted when the task
  ends, however it ends (done, failed, cancelled): a task that ends has cleaned up after itself.
- **At start.** The app asks once, after the first folder is shown: a new request, `recover_interrupted_transfers`.
  The service answers when it is done. For each list file whose task is not running: run `recover_directory` on
  every folder listed that can be reached, then F1's orphan check there; delete the list when every folder was
  dealt with. A folder that cannot be reached (a drive not plugged in, a share offline) keeps its list for the
  next start; a list older than 30 days is deleted.
- **What it reports.** Counts, and the paths of what it kept: files whose move it finished, leftovers it removed,
  originals it put back after an interrupted Replace, and files it kept because they may be the only copy.
- **What the user sees.** Nothing when there was nothing to do. Otherwise the message bar at the top of the
  window, once: for example "An interrupted transfer was cleaned up: 3 moved files finished, 2 leftovers removed.
  1 file was kept: it may be the only copy." with the kept paths in the message (the first three, then a count).
  Not a dialog. The same goes to `service.log`.
- **Two instances.** Records are locked by the pass that owns them, so recovery by another instance skips a
  running pass's files, as today. A list file is likewise held open and locked by its task.

### F1. Partial files that no record names

After a power loss a partial file can exist whose line never reached its record. Its name is
`.<name>.<16 hex>.sumafile-partial`, where the hex digits are a hash of the final path and the task's ID
(`staging_path_for`). Start-up recovery knows the IDs of the tasks that did not end. In each folder of such a
task it recomputes the name for every partial file that no record names; a match proves the task made it.

- Made by a **copy**: deleted. A copy never deletes a source.
- Made by a **move**: kept and reported. Without its line nothing says whether the source was deleted.
- No match, or a name that was shortened (the `~` form, whose final name cannot be rebuilt): left alone, as today.

### F2. An interrupted move of a hidden file

Recovery takes a moved partial file for complete when it has its full length and is no longer Hidden. The copy of
a hidden file stays hidden, so it is never finished. New rule: a move's line also records the source's
modification time, and the partial file is complete when it has the full length **and that modification time**.
The copy gets the source's times only after its last byte is written and flushed, and a file being written has
the time of its writing. Hidden no longer decides. A line without the time (written by an earlier build) is read
by the old rule. Times are compared with the two seconds of slack FAT needs.

### F3. A same-drive Replace without a record

Today, when the record of the swap cannot be written (a full drive), the two renames are made without one, and a
stop between them leaves the original under a backup name with nothing to put it back. Refusing would be wrong: a
full drive is where Replace is wanted most. New rule: without a record, the file is replaced by **one** rename
that replaces the existing file (Windows does this in one step on NTFS), which has no state in between. If that
rename is refused, the file fails and nothing has changed. The two-step swap is used only with its record.

### F4. FAT and exFAT

CI makes a small virtual disk, formats it as exFAT and then as FAT32 (`diskpart`; the runners are
administrators), and runs the recovery tests and the crash scenarios of A1 with their roots on it, named by an
environment variable. What that shows decides the rest:

- If a file keeps its ID across a rename there, nothing changes.
- If it does not, a recorded file on a file system without stable IDs is recognised by its recorded name, size
  and modification time. The names are SumaFile's own and unique, so this is safe there; the record gains those
  two facts.

If the runner cannot make the disk, F4 stays a manual check on the user's PC, and the roadmap says so.

## Order of work

1. A1: the hook, the runner, the first scenarios. Whatever fails is a finding.
2. Fix the findings (see "Findings" below), F2 and F3.
3. B, then F1, which needs B's lists. Start-up recovery joins the runner's recovery step.
4. A2, which checks F1 and F2 from another side.
5. F4, and what it shows.
6. Docs: TRANSFER_TUNING (Recovery, what a transfer can leave), ROADMAP, changelog, release notes'
   Known Limitations.

## Findings

The crash tests are expected to find faults nobody knows about. A fault whose fix is local (a missing flush, an
order of two steps, a recovery rule) is fixed here, test first, and listed in the final report. A fault that
needs a change of design (a record format, the copy steps) is brought to the user before it is fixed.

## Calls I made

- The power-loss model is an approximation built on crash runs, not a replaying file-system layer.
- One file at a time in the crash scenarios. Several files at once multiply the crash states; a small sample
  with two files at once is left to the builder.
- Start-up recovery is asked for by the app, once per start, and reports in the message bar.
- 30 days for a list whose folders stay unreachable; one second between flushes of the list.
- F3 by a one-step replace, not by refusing.
- F2 by the modification time, not by a second line in the record (which would cost a flush for every moved file).

## Left to the builder

- The names and the wire shape of the request and its answer, and the wording of the message.
- How the child process is started from the test binary, and how long a crash run may take before it is given up.
- Which scenarios also run with two files at once.
- Whether F4's disk is made in `ci.yml`'s Rust job or in a job of its own.

## Verification

- Linux: the runner with every scenario that does not need Windows (alternate data streams, file IDs through a
  handle and the rename through a handle are Windows-only paths and run in CI).
- CI: all of it, on NTFS, and F4 on exFAT and FAT32.
- B's message and the first-folder timing: the UI smoke gets a step that plants an interrupted move, starts the
  app and reads the message.
- What stays unproven: a real power cut. The model is the nearest thing here; pulling the plug on a test PC
  during a large move is a manual check, described in the release notes.
