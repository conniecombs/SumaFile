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
- FTP/SFTP transfers. The plugin runs in a process of its own and writes one record per downloaded file, never a
  folder's record or a list. Its leftovers are recovered as today, by the next download into the folder.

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
- *A child process that aborts at crash point N (chosen).* The test starts itself again as a child with the
  number N; the process aborts when it reaches its Nth crash point. No clean-up runs, exactly as in a kill.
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

- **Crash points.** A marker of its own, `ops::crash_point(kind, path)`, before every call that changes the file
  system: create, write, flush, set (times, attributes, length), rename, delete, create folder, lock. Calls that
  only read need none: a crash before a read is the state after the change before it. It is not the operation
  counter, which today counts some operations after the call (alternate data streams), leaves some out (four
  deletes in `journal.rs`, the link in `execute.rs`), and is pinned by the benchmark's test; the counter is left
  as it is. Under `test-support`, when the environment names a folder and a number N, each crash point on a path
  under that folder appends its kind and path to a log file (for a flush, also the file's length at that moment),
  and the Nth aborts the process. Without `test-support` a crash point compiles to nothing.
- **The runner** (service crate, test code). For one scenario: build the fixture tree; then for N = 1, 2, 3, ...:
  rebuild the fixture, start the child with N, and stop at the first N the child finishes without aborting. After
  each abort the parent runs recovery and checks the invariants.
- **What "every" means.** The engine is not single-threaded even with one file at a time: a file larger than one
  buffer is read on a second thread, and folders are scanned beside the copy. So the Nth crash point is not the
  same point in every run. For a file that fits in one buffer in a flat folder the order is fixed and the sweep is
  exhaustive. Elsewhere each N is a real crash state, the sweep is a sample of the orders, and CI runs it three
  times. The engine is not changed to run in a fixed order for the tests.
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
  3. No file under a final destination name has content other than the complete source content, an empty file
     included.
  4. *Replace:* the destination name holds the complete old file or the complete new file.
  5. Nothing of SumaFile's is left (partial file, backup, record, list) except what recovery reports as kept, and
     a kept file is complete or its source is intact.
  6. *The job can be finished.* The same request is made again, answering Replace where the scenario replaced.
     Afterwards every fixture file is complete at its destination and a copy's sources are intact. An item whose
     source is already gone because it was moved may be reported as failed; nothing else fails. Scenarios where
     a second run means something else (Keep both would make a second copy) check 1 to 5 only.
- **Coverage of the crash points.** A source-shape test lists the calls that change the file system in
  `execute.rs`, `parallel.rs`, `staging.rs`, `journal.rs`, `path_conflict.rs` and the functions of
  `simplefile-core::file_ops` the engine calls, and fails for one with no crash point before it.

### A2. The power-loss model

Stated assumptions (NTFS and other journaling file systems): metadata operations (create, rename, delete,
attributes) on one volume survive in order, so a loss takes a suffix of them; a flush of any file makes the
metadata operations before it on that volume durable; a file's data survives only up to its last flush.

From one crash run and its own log the runner derives two more states and checks invariants 1 to 4 and 6:

1. *Unflushed tails are lost:* every file written since its last flush is cut to the length it had at that flush
   (to nothing if it was never flushed). This applies to data files, to records and to B's lists.
2. *The rename was lost and the source is gone* (moves between two roots): for each moved file whose partial
   file had been flushed and not yet renamed at the crash point, the parent deletes its source. On disk that is
   the state after the rename and the source's delete, with the rename lost. Recovery must give the file its name.

Invariant 5 is weaker here, and says how: after a power loss during a **copy**, a folder the task entered in its
last second may be missing from the list, and what is left in it waits for the next transfer into that folder, as
today. Nothing is lost by that. During a **move** no folder may be missing (see B).

With "Flush to disk before finishing each file" turned off, a copy promises less (TRANSFER_TUNING says so); the
power-loss states are checked with the setting on, and for moves, which always flush.

### B. Recovery at start

- **The list.** One file per running task in the app-data folder (`transfers/<task id>.open`). Its first line,
  written and flushed when the task starts: the task's ID (the ID that partial names are derived from), whether
  it is a copy or a move, and the destination root. Then one line for each destination folder, appended **before
  the first partial file is created in it**. In a copy the lines are flushed at most once a second. In a move a
  folder's line is flushed before the first source of a file in that folder is deleted: a move flushes every file
  already, so this adds one flush for a folder, and every folder that can hold an only copy is on disk in the list.
- **When the list goes.** When the task ends and left nothing behind. A task that could not remove something it
  made (a partial file another program held open, a record it could not delete, an original left under its backup
  name by a failed Replace: the places that write a warning to `service.log` today) keeps its list, and the next
  start recovers those folders.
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

### F1. Files that no record names

A file is created before its line is written, because the line names the file's identity. So a kill between the
two, not only a power loss, leaves a file that no record names, and an empty record beside it. There are two
shapes.

**A partial file** (`.<name>.<16 hex>.sumafile-partial`). The hex digits are a hash of the final path and the
task's ID (`staging_path_for`). Start-up recovery knows the IDs of the tasks that did not end. In each folder of
such a task it recomputes the name for every partial file that no record names; a match proves the task made it.

- Made by a **copy**: deleted. A copy never deletes a source.
- Made by a **move**, and empty: deleted. Data is written only after the line, so an empty partial file was
  never more than created.
- Made by a **move**, with data: kept and reported. A move's line is on disk before its data, so this can only
  be a file whose record was removed by something else, and it may be the only copy.
- No match, or a name that was shortened (the `~` form, whose final name cannot be rebuilt): left alone, as today.

**A file under its final name** ("Write directly", which never applies to an existing file). Its own record is
created first and is named after it (`.<name>.<16 hex>.sumafile-partial.state`). A record of that kind without a
line, beside an **empty** file of the name it stands for, means the file was created and never written: both are
removed. A file with content is never removed by this rule.

An empty record proven to be a dead task's is removed at once; otherwise once it is a day old, as today.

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
- If it does not, a recorded file on a file system without stable IDs is recognised without its ID: a partial
  file by its name alone, which is SumaFile's own and unique to the task (its size and time change while it is
  written); the original that a Replace moved aside by its name, size and modification time, which the record
  gains.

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
- The crash sweep is exhaustive only where the engine runs in one order; elsewhere it is a sample, run three
  times in CI. The engine is not made single-threaded for the tests.
- Crash points are their own marker; the operation counter and the benchmark's pinned counts are not touched.
- One file at a time in the crash scenarios. Several files at once multiply the crash states; a small sample
  with two files at once is left to the builder.
- FTP/SFTP downloads are left out of B and F1.
- A move flushes a folder's line in the list; a copy does not.
- An empty file that "Write directly" created and never wrote is removed with its empty record.
- Start-up recovery is asked for by the app, once per start, and reports in the message bar.
- 30 days for a list whose folders stay unreachable; one second between flushes of the list.
- F3 by a one-step replace, not by refusing.
- F2 by the modification time, not by a second line in the record (which would cost a flush for every moved file).

## Left to the builder

- The names and the wire shape of the request and its answer, and the wording of the message.
- How the child process is started from the test binary, and how long a crash run may take before it is given up.
- Which scenarios also run with two files at once.
- Whether F4's disk is made in `ci.yml`'s Rust job or in a job of its own.

## Found while planning

Reading the move path for the plan showed a gap the design did not know, and it changes four things above.

**The gap.** A move renames the partial file to its final name and deletes the source at once. Nothing forces the
rename to disk first. A power loss, or a drive pulled out, in that moment leaves the file under its hidden partial
name with its source gone. Its record line is usually not on disk either (a folder record's lines are never
flushed, except for a Replace), and the attribute and time that mark a complete file are set after the flush, so
they are lost with the rename. Recovery then keeps the file, which is right, but cannot finish the move, and
without the line does not even know it is a move's.

**The fix (plan Task 5), which needs the user's yes because it costs time.** After the partial file has its final
name, a move flushes it once more, and only then deletes the source: a source is deleted only after its copy is
durable under its final name. The cost is one more flush for every file moved between drives (two in place of
one). A move within one drive, which renames, and every copy cost what they did. What that is in seconds on a
hard disk or a USB drive cannot be measured in development; the benchmark's move case can be run on the user's PC
before and after. If it shows, the flush can be saved on NTFS by letting the next file's flush stand for it; that
is not built now.

**What it changes above.**
- *F2 is not built.* The state it handled, a complete moved file under its partial name with the source gone,
  no longer arises from this version. Leftovers of earlier versions keep today's rule.
- *B's list is not flushed for each folder of a move.* That was to make sure a folder holding an only copy is in
  the list after a power loss; with the fix there is no only copy to find. Copies and moves both flush the list
  at most once a second, and the cost named for trees of one-file folders is gone.
- *A2's second state becomes two checks of the order of operations,* read from the crash log of an uninterrupted
  run: a source is deleted only after its copy was renamed and then flushed; an existing file is moved aside by
  a Replace only after the record that says where it goes was written and flushed.
- *F1, a move's partial file with data and no line:* it is removed only when the file it came from is still at
  the source and begins with exactly the partial file's bytes. For that the list's first line also names what
  the task was asked to transfer, when that is at most 200 entries. Otherwise the file is kept and reported.

Smaller: on one volume a move is a rename, so the tests need a way to make the engine take two folders for two
volumes; `same_volume` gets a test-only seam. And the FAT and exFAT disk is tried in the first CI gate, not the
last, so one run answers both whether the crash tests pass on Windows and whether the runner can make the disk.

## What the review of this design changed

A reviewer read the first draft against the code and found it wrong in five places, corrected above: the crash
runs are not repeatable (a second thread reads large files); a file without a record line needs no power loss,
only a kill between two steps; FTP/SFTP downloads never touch the service's records; a task that ends can leave
things behind; and the operation counter is not before every operation.

## Verification

- Linux: the runner with every scenario that does not need Windows (alternate data streams, file IDs through a
  handle and the rename through a handle are Windows-only paths and run in CI).
- CI: all of it, on NTFS, and F4 on exFAT and FAT32.
- B's message and the first-folder timing: the UI smoke gets a step that plants an interrupted move, starts the
  app and reads the message.
- What stays unproven: a real power cut. The model is the nearest thing here; pulling the plug on a test PC
  during a large move is a manual check, described in the release notes.

## What was built

All of A, B and F, in thirteen tasks on `WorkingBranch` (the plan is
`docs/superpowers/plans/2026-11-29-transfer-safety-hardening.md`). Where the result differs from the text above,
this section is right.

**A1, crash at every operation.** `ops::crash_point(op, path)` stands before every call that changes the file
system in the transfer crate, in the service's copy code and in the two core helpers it uses; it is compiled for
tests only, and `tests/crash_point_coverage.rs` fails when a call has none. `progress/crash.rs` describes thirteen
kinds of transfer, runs each in a child process that ends itself at crash point N, for every N, then recovers and
checks six invariants, and runs the transfer a second time. The tests take about six seconds on Linux and about
three minutes on a CI runner with every sweep made three times.

**A2, the power-loss model.** Built as two things: a variant that cuts every file back to what its last flush
covered and then recovers, and two checks of the order of operations read from an uninterrupted run's log (a
move deletes a source only after its copy is durable under its name; an existing file is moved aside only after
its record is on disk).

**B, recovery at start.** As designed, with these differences. In a copy a folder's line is flushed by the next
file the task begins a second or more after the last flush; a move flushes what waits before it deletes a source,
and a same-drive Replace before it moves the original aside. The destination from the first line is always
recovered, and a subfolder of a copy that is missing from the list after a power loss is found by the next
transfer into it. A task's ID must be a plain name to get a list. Folders below one that cannot be reached are
not asked about. The answer of `recover_interrupted_transfers` has a count of the kept files beside the twenty
it names. The window asks when its start-up navigation ended in any way but a cancel.

**F1, files that no record names.** As designed, except that a move's empty partial file is also removed only
while its source is there: the copy of an empty file is complete with nothing in it. An empty own record is
removed once it is ten seconds old and nobody holds it, whether or not an empty file stands beside it.

**F2, a moved file that is flushed twice.** A move flushes each copied file again after the rename, through the
handle it was renamed through, before it deletes the source. A file renamed by path (every Replace) is opened
again for it. Only a read-only file, which cannot be opened to write, is moved without that flush, with a
warning; any other file that cannot be opened or flushed keeps its source.

**F3, a same-drive Replace without a record.** One rename that replaces (`MoveFileExW` with
`MOVEFILE_REPLACE_EXISTING`), so no backup name exists at any point.

**F4, FAT and exFAT.** The runner could make both disks. The first run there (CI run 46290929952) failed ten
tests on each: every one a Replace whose files recovery no longer knew after their renames, plus one test that
needs a hard link. In place, a file keeps its ID there, so partial files needed nothing. The record of a Replace
on a FAT-family volume now notes the original's length and modification time and the new file's length
(`ReplaceLook`); the original is known by its backup name, length and time, and the new file by its length once
the name it came from is free. The disk steps fail the run since.

**What the crash tests found.**

1. A stop between creating a file's own record and writing it left an empty record, and every later transfer of
   that file failed with "File exists" until the record was a day old. A new transfer now takes such a record
   over.
2. In this work itself: with the list's folder lines unflushed, recovery at start looked nowhere after a power
   loss. The destination is now always recovered.
3. The Replace on FAT and exFAT, above.
4. In this work itself: the source of a file that was selected itself (not inside a selected folder) was looked
   for under a path that ended in a separator, so it always counted as gone, and recovery at start kept a move's
   partial file of such a file for nothing. Found when the power-loss variant began to check the destination
   folder for leftovers.

**What the review of the finished work found.** One fault that made recovery at start do nothing on Windows: the
list was opened to append only, and Windows locks no file through such a handle, so no transfer kept a list
there. It could not show on Linux, and CI had not run since the list was built. Also: seven new tests read a
locked file through a second handle, which Windows refuses; a folder's line could wait for its flush for as long
as the task stayed in that folder; the last flush of a move was left out, and the source deleted, for any file
that could not be opened again; reading a list back compared every folder with every other; an offline share was
asked about once for each folder; and on FAT the ID was still trusted for the new file. All fixed, each with a
test that failed first, except the lock, whose failing tests can only run on Windows.

**What is not proven.** A real power cut; a drive that reports a flush it did not make; the second flush's cost
on a hard disk or a USB drive; the Windows judgement of a folder on a drive that is not plugged in (tested
through a seam); and, until manual case 15 of the 1.2.0 notes is run, the message at start on a real PC.
