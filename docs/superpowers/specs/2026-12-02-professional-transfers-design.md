# Professional-grade transfers: design

Date: 2026-12-02. Branch: `WorkingBranch`.

## What is wanted, and why

The user asked how the transfer engine can reach professional grade, with
"maximum performance, maximum safety, and maximum usability", was given a list
of gaps in those three areas with a recommended order, and answered:
"Implement all recommendations into Working Branch."

The engine's crash safety is already strong (records, recovery at start,
crash-point sweeps, FAT and exFAT runs). What separates it from the tools
people trust with large jobs is: no proof of speed on real drives, no check
before a transfer starts, verification that can pass without reading the
drive, no Pause, no waiting for a drive that dropped out, an interrupted
transfer that is cleaned up but never continued, a fixed two-tasks rule
whatever the drives, and conflicts that know only Replace, Skip and Keep both.

## How it works today

* The Rust file service runs a transfer as a task: it plans, walks the
  sources while it copies, and copies files on up to 32 worker threads
  through one of three routines, all through the Windows cache. A task is
  cancelled through one flag that every loop checks.
* Checksum mode hashes what it reads (SHA-256), flushes, and reads the copy
  back through the cache.
* Replace moves the existing file aside, puts the new one in place and
  deletes the old one. A record makes each step recoverable.
* A failed file is retried (10 tries, 3 rounds, about 80 seconds in all) and
  then reported. A full disk fails every remaining file one by one.
* The app keeps the queue: two tasks at a time, plus "Waiting" for a task
  whose destination overlaps a running one. The service has a matching limit
  of two.
* An existing destination file is always a conflict: the app asks Replace,
  Skip or Keep both, once per name, with "do this for all".
* After a crash, the next start cleans up what the transfer left and says so.

## Goals

1. Numbers from real drives can be had in one step (project A).
2. A transfer that cannot work says so before its first byte, and a full
   drive stops the task instead of failing every file (B).
3. A replaced file can be got back (B).
4. Verification reads the drive, not the cache (B).
5. A running transfer can be paused and resumed; a drive that drops out is
   waited for; an interrupted transfer can be continued (C).
6. Conflicts can be answered with a rule: replace if newer, replace if
   different (E).
7. Tasks queue by drive; verification costs less; the cache can be bypassed
   for large files once measurements say it helps (D).
8. The options dialog shows fewer settings at once (E).

## Non-goals

* A sync or mirror mode that deletes what the source no longer has.
* Shadow copies (VSS) for files in use, and copying permissions (ACLs).
* Resuming one half-written large file after a crash or power loss. Recovery
  removes a copy's partial file at the next start; that rule is what makes
  the clean-up trustworthy, and keeping partial files for an offer the user
  may never take needs a design of its own. A continued transfer copies such
  a file again from its first byte. (That design now exists and is built:
  `2026-12-03-resumable-large-files-design.md`. Files of 64 MiB or more are
  kept and continued from checkpoints.)
* Replacing Explorer's copy dialog system-wide.

## Anti-goals

* Any feature that can lose or silently change a file to gain speed.
* A speed feature switched on by default that nothing here can measure.
* A dialog before every transfer. The pre-start check is silent unless it
  found a problem.
* Recovery that deletes more than it does today.

## Approaches

**One engine, extended** (chosen). Every feature is added to the engine that
exists, behind the seams it already has: the task's control flag, the policy,
the per-file routines, the records. The crash tests keep covering it.

**Hand large files to Windows' copy function** (`CopyFile2`). It brings block
cloning, server-side copy and cache bypass for free, with pause and cancel
through its callback. It was not chosen: a file copied that way does not pass
through the partial-file-and-record path that recovery depends on, its
verification would be a second pass, and its behaviour differs by Windows
version. It stays an option for single features if measurements ask for it.

**A second, "fast" engine beside the safe one.** Not chosen: two engines mean
two sets of bugs, and "fast" would be the one nobody tests with a crash.

## The design

### A. Measure

`scripts/measure-transfers.ps1 -Source D:\ -Destination E:\` runs the
transfer benchmark between two folders, copies trees of the same shape with
robocopy (also with `/J`, without the Windows cache, for the large file) and
with `Copy-Item`, and writes a Markdown report with the drives and the times.
It runs in Windows PowerShell 5.1. A PC without the Rust toolchain gets the
benchmark as a program from a manually started workflow, "Transfer benchmark
kit". (Built: commit `db286c1`.)

### B. Safety

**B1. The check before a transfer starts.** New service method
`preflight_transfer { sources, destination, operation }`. Within a time
budget of two seconds it walks the sources (not following links) and answers:
files and bytes found, whether it finished, the destination's file system
and free space, the bytes the destination must take (none for a move within
one volume), and findings:

| Finding | When |
| --- | --- |
| `no_space` | the bytes needed exceed the free space |
| `too_large` | files larger than the destination's file system can hold (the FAT family: 4 GiB less one byte) |
| `not_writable` | a probe file cannot be created in the destination |

The app calls it at the start of each task. With no findings the transfer
starts and nothing is shown. With findings a dialog lists them in plain
words, with **Cancel** as the default button and **Continue anyway**. A scan
that did not finish in time reports what it saw; the transfer starts.

**B2. The engine itself.** A file larger than the destination's file system
can hold is refused before it is copied, with that reason, instead of
failing after 4 GiB were written. When a write fails because the destination
is full, the task stops handing out files; the files not yet started are
reported as pending, so that the retry prompt can continue after space was
made.

**B3. Replaced files go to the Recycle Bin.** New policy field
`recycleReplaced`, on by default, shown in the dialog's main part. When it is
on and the destination's volume has a Recycle Bin, a Replace sends the
existing file to the bin under its own name and then gives the new file the
name:

1. the new file is complete under its partial name (and flushed, by the
   flush setting);
2. the record of the file says, durably, that the original is being
   recycled;
3. the original goes to the Recycle Bin;
4. the new file gets the name. If that fails, the original is restored from
   the bin; if that fails too, the error says where it is.

The same-drive move does the same with its own record. A stop between steps
3 and 4 leaves the name empty and the original in the bin: recovery finishes
a move whose file is complete, removes a copy's partial file as today, and
reports the file as "in the Recycle Bin" in the message at start. Where the
volume has no bin (a share, some removable drives) or the setting is off,
Replace works as before. The bin is reached through a small interface the
service supplies, so the engine's tests use a folder in its place.

**B4. Verification reads the drive.** In Checksum mode the copy is read back
through a handle that bypasses the Windows cache (`FILE_FLAG_NO_BUFFERING`,
sector-aligned buffer). Where such a handle cannot be opened or read, the
read-back falls back to the cached one and `service.log` says so.

### C. Control

**C1. Pause and resume.** New service methods `pause_operation` and
`resume_operation { operationId }`. A task has a pause gate beside its cancel
flag; the copy loops wait at it between buffers, and the scheduler hands out
no new file while it is closed. Files in flight keep their handles open.
Paused time is kept out of the speed measurements. The task reports the
status `paused`. In the app a row gets a **Pause** button that becomes
**Resume**; a paused task shows "Paused", no speed and no time left, and does
not count against the queue's limits, so pausing a large task lets a waiting
one start. A resumed task runs at once.

**C2. A drive that drops out is waited for.** When a file fails and the root
of its source or destination cannot be reached, the task waits instead of
using up its tries: it reports the status `waiting` with the drive, looks
every two seconds, and goes on when the drive is back, starting the files
that were in flight again. It waits until the drive returns or the user
cancels. A drive that comes back as another volume (another stick under the
same letter) ends the wait with an error; nothing is written to it.

**C3. Continue an interrupted transfer.** Recovery at start already cleans
up. Its answer now also names the transfers that can be continued: those
whose list holds what was selected (up to 200 items) and whose sources are
still there. The message at start gets a **Continue** button, which starts
each as a retry: folders merge, a file that is already complete at the
destination is recognised (and, for a move, its source removed after the
contents were compared), and the rest is copied. Conflicts are asked as in
any transfer.

### D. Performance

**D1. A faster checksum.** Checksum mode uses BLAKE3 in place of SHA-256.
No hash is stored or sent anywhere, so nothing depends on the algorithm.

**D2. A queue per drive.** The app asks the service which drives a task
touches (new method `transfer_drives { sources, destination }`: for each, an
identity of the physical drive or volume and its kind). A task may start
when every drive it touches has room: one task at a time on a hard disk, a
removable drive or an optical disc; two on an SSD, a share or a drive that
could not be identified; four tasks in all. A waiting row says which drive it
waits for. The service's own limit rises from two to eight so that it is
only a backstop.

**D3. Bypass the cache for large files, off by default.** New policy field
`directIo` ("Bypass the Windows cache for large files", under Advanced). When
on, a file of at least 64 MiB that is copied whole is read and written
through unbuffered handles with sector-aligned buffers. It stays off until
measurements (project A reports robocopy with and without `/J` for exactly
this) show on which drives it helps.

**D4. Block cloning** on volumes that support it (ReFS, Dev Drive): a copy
within one such volume shares the file's blocks instead of copying them, and
falls back to an ordinary copy on any refusal. Built last, and only as far
as it can be tested on a ReFS disk in CI.

**D5. Copies inside a file server, done by the server.** (Added after the
first build, at the user's request; it was a non-goal for want of a share to
test on. CI makes one: a folder of the runner shared with itself.) When the
source and the destination of a file are on the same file server, the
service asks the server to copy the file's bytes (`FSCTL_SRV_COPYCHUNK`, as
Windows' own copy does) instead of reading them to this PC and writing them
back. A server that refuses gets the ordinary copy, for the file and for the
rest of the task. Checksum mode does not use it: that mode promises that
this PC saw the bytes. On by default, with a switch under Engine tuning.
The destination is not given its full length first, as Windows' own copy
gives it: the engine goes by the length of a partial file, here and in
recovery. The price is that this PC may not know, for some seconds, the
length the server gave the file. So a file is copied by its server or
written by this PC, never both through one handle: a server that stops in
the middle of a file fails the attempt, and the next one writes the file
from its first byte. A complete copy is checked by its length: on the
share CI makes, Windows knew the length of the file as soon as the server
had written it, so a file of any other length is a copy that was not made.

### E. Usability

**E1. Conflict rules.** Two new conflict actions in the service:
`replace-older` (replace when the incoming file is newer by more than two
seconds, else skip) and `replace-different` (skip when the two count as the
same by the check mode, else replace). The conflict prompt gets them as two
more choices, "Replace if the copied file is newer" and "Replace if the
files are different"; with "Do this for all remaining conflicts" they answer
a whole merge.

**E2. Fewer settings.** The options dialog keeps its main part (mode,
bandwidth, verify, and the new Recycle Bin switch). Advanced keeps what
changes behaviour (most files at once, order, how two files count as the
same, write directly, pre-allocate, flush, tries, cache bypass). The six
engine-tuning numbers (scanners, queue length, buffer size, buffer budget,
multi-stream cutoff and streams, retry rounds and wait) move into a closed
section "Engine tuning" inside it. "Always copy" is renamed to say what it
does.

## Calls I made (for the user to correct)

* The pre-start check allows "Continue anyway" for every finding, also for
  "not enough space": the user may be freeing space meanwhile.
* Replaced files go to the Recycle Bin by default. Recycling costs a few
  milliseconds per replaced file, so replacing tens of thousands of files
  takes minutes longer; the switch is in the main part of the dialog.
* A paused task frees its place in the queue, and a resumed one never waits.
* A lost drive is waited for without a time limit.
* SSDs take two tasks at once, hard disks and removable drives one, and four
  run in all.
* Cache bypass ships off; block cloning ships only if a ReFS disk in CI can
  test it.
* Not built here: resuming one large file after a crash (see Non-goals); it
  was built afterwards from its own design.
* BLAKE3 is a new Rust dependency (`blake3`, pure-Rust build).

## Left to the builder

Names of private functions, the exact wording of dialogs within the style of
the existing texts, test fixtures, and the order of tasks inside a project.

## Verification

* Every engine change has a Rust test that failed first. The crash sweeps
  get scenarios for the recycling Replace.
* C# logic (queue, texts, policy) is unit-tested on Linux; dialogs and
  buttons are covered by source-shape tests and by UI smoke scenarios that
  run in CI.
* Windows-only code (unbuffered I/O, the Recycle Bin, drive identity) is
  type-checked locally for the Windows target and first run in CI.
* Not verifiable here or in CI: behaviour on a real hard disk, USB stick or
  NAS, a real unplugged drive, and the gain of anything in D. Project A's
  script is how those numbers are obtained.
