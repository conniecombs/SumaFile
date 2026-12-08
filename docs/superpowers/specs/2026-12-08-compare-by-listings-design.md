# Comparing by listings: a faster scan for copies into folders that exist

Date: 2026-12-08. Branch: `WorkingBranch`. Status: written for the owner's approval; nothing is
built. Three parts were chosen from six options on 2026-12-08: comparing from two listings (1),
scan limits of their own for each side, tuned by the automatic modes (2), and a comparison that
copies nothing (6). The other three are under [Not in this design](#not-in-this-design).

## What is wanted, and why

The owner is copying 300 folders that hold over two million images. The source is a WebDAV server
mounted as a drive by Air Live Drive; the destination is a NAS; the copy runs on the PC between
them. Part of it was copied before. The question was what SumaFile could do to make scanning and
comparing as fast as possible.

Why it matters: in such a copy most of the work is finding out what is left. Every request to a
mounted cloud drive or a share is a round trip, and today SumaFile makes several for each file,
also for the files that are already there.

## How it works today

Read from `crates/simplefile-service/src/progress/parallel.rs` and `execute.rs` on 2026-12-08.

* **Scanners** (the setting "Folder scanners", 8 by default, 32 at most in the engine) take
  folders from a shared queue. A scanner creates the folder at the destination when it is not
  there, lists the source folder once, puts each subfolder back on the queue and sends each file
  to the file workers as a task with the size the listing gave. It does not look at the files of
  the destination folder.
* **A file worker** then asks about each file by its path:
  1. With a rule ("Replace if the files are different", "Replace if the copied file is newer"):
     one look at the destination file and one at the source file (`ConflictAction::for_file`).
  2. One look at the destination, to know whether the name is taken (`path_exists_no_follow`).
     Not asked in a folder this pass created.
  3. When the name is taken and nothing was decided, in a copy: a second look at the destination
     file and one at the source file, to see whether the two are the same by the check mode. The
     same file is done ("a folder copied again", `copied_again.rs`); another is a conflict,
     reported after the pass.
* A look by path is an open, a query and a close (`sumafile_transfer::ops`). So a file that is
  already there costs two looks at the destination and one at the source, nine calls, one third of
  them through the mounted cloud drive. A file that is missing costs one look before its copy.
* **Every file passes through the workers' queue.** Scanning pauses while "Maximum queued items"
  (10,000) are queued or in progress, so a scan of files that are already there runs at the pace
  of the workers.
* **The automatic modes** tune one number, the files copied at once, from the slower drive of
  the route, and remember it for the route. "Folder scanners" is the same fixed number in every
  mode and for both sides.
* The check before a transfer walks the selection for two seconds at most; it is not a scan.

For two million files of which half are there, that is about four million looks, a million of
them at the source.

## Goals

1. A file that is already at the destination, in a folder that was there before the pass, costs
   no request of its own: both folders are listed once and the two lists are compared.
2. A file that is missing costs no look before its copy.
3. Files that are already there never enter the workers' queue.
4. The source and the destination each have their own number of listings at once. In the
   automatic modes the engine chooses and adjusts both; in Custom the user can set both.
5. A comparison that copies nothing says, per selected item and in total, what a copy would
   find: missing, different, the same, and what only the destination has.
6. What a pass does to files and what it reports is the same as today in every case the present
   tests cover.

## Not in this design

* **Reading WebDAV directly** (option 5). Decided on 2026-12-08: not now. It would live in the
  FTP/SFTP plugin, which has its own transfer code, and is to be decided with the numbers the
  comparison of this design gives.
* **A saved scan** (option 3) and **folder fingerprints** (option 4). Not chosen.
* **Comparing contents.** A comparison reads no file. The check modes Checksum and "Contents,
  read in full" keep deciding in the worker, as today.
* **Making the destination equal to the source**: nothing is deleted at the destination, and
  what only the destination has is counted, not touched.
* **Moves** in the comparison that copies nothing.

## What must not happen

* A file is skipped that is not the same by the rule in force.
* A file at the destination is replaced that today would be asked about.
* A pass reports other items, counts or sizes than today for the same folders.
* The normal case needs a new setting to be fast.
* Anything runs before startup is ready, or blocks the service's session loop.

## Constraints

* The contracts of [ARCHITECTURE.md](../../ARCHITECTURE.md): schema first for anything on the
  pipe; `sumafile-transfer` stays independent of the core and the service; a handler that can
  block stays off the session loop.
* The crash-point check (`crates/sumafile-transfer/tests/crash_point_coverage.rs`): this design
  adds reads only. No new call changes the file system.
* Work test-first. The engine's operation counter (`sumafile_transfer::ops`) is how the tests
  prove which requests were made.
* The 50 ms startup budget and the other startup limits are not touched.

## Approaches

**Part 1, where the comparison happens.**

* **A. In the scanner, from the two listings.** Chosen. The scanner already holds the source
  folder's list; one more listing gives the destination's. The files that are the same end
  there. It removes the requests and the trip through the queue.
* B. Keep the looks by path, and make them in a pool of their own instead of in the workers.
  Smaller change, but still one request or more for each file.
* C. Let the first worker that meets a folder list the destination and share the list with the
  others. No request for each file, but every file still passes through the queue, and the
  scan stays tied to the workers.

**Part 2, how the two numbers are chosen.**

* **A. A limit for each side, each with a controller of the kind the small-file lane has.**
  Chosen. The rules that find the number of files at once (measure in windows, try more, keep
  what pays, halve on trouble) are pure logic in `sumafile_transfer::tuning` and already count
  items instead of bytes for the small-file lane.
* B. A fixed number for each kind of drive, without measuring. Simple, and wrong for every
  server that differs from the table.
* C. One controller for both sides. It cannot tell which side is the slow one.

**Part 3, what the comparison is.**

* **A. A task of its own that runs the scanners and stops before the workers.** Chosen. It is
  the same code as the scan of a copy, so it is as fast and says what the copy would do.
* B. A longer check before the transfer. That check has two seconds and a different job.
* C. A "do not copy" switch on the copy itself. It would thread one more condition through
  every place that writes.

## Part 1: comparing from two listings

### The destination's list

After a scanner has listed a source folder, it lists the destination folder of the same place,
once, when that folder **was there before this pass**. A folder the pass created is empty and is
not listed, as today nothing is asked in it. A top-level folder counts as created by the pass
exactly when the pass created it.

From the destination's list the scanner makes a table for the time it handles that folder: for
each entry the key the engine already uses to tell names apart (`path_collision_key`), whether it
is a file, a folder or a link, its size and its modification time. The table is dropped when the
folder's files are handed on.

### What the scanner decides

For a source entry that is a plain file, and whose key no other entry of the same source folder
has:

| The table says | The scanner |
| --- | --- |
| No entry of that name | Sends the file to the workers marked **absent** (below). |
| A plain file, the same as the incoming one | Decides it there, when the pass is a copy and one of the rows of the next table applies. Otherwise sends it to the workers unmarked. |
| Anything else (another file, a folder, a link) | Sends it to the workers unmarked: they do what they do today. |

"The same" is by the check mode, from the two lists alone: for "Size and modification time" the
same size and times no more than two seconds apart (the engine's `SAME_TIME_WITHIN`); for "Size
only" the same size. With Checksum or "Contents, read in full" the scanner decides nothing about
a file that is there.

| The pass's answer for existing files | A plain file is there | The scanner's outcome |
| --- | --- | --- |
| Nothing decided (the default) | and is the same | Done, as "a folder copied again" is today |
| Rule: replace if the files are different | and is the same | Skipped |
| Rule: replace if the copied file is newer | and the incoming file is not newer by more than two seconds | Skipped |
| Skip | whatever it holds | Skipped |
| Replace, Keep both | | Not decided here: to the workers |

In a move the scanner decides nothing about a file that is there, as a move asks about each such
file today; it only marks absent files.

A source entry that is a link, or whose key another entry of its folder shares (names that
differ only by case, from a source that tells them apart), goes to the workers unmarked.

### What "decided in the scanner" must equal

The outcome of a file the scanner decides is the outcome the worker gives the same file today
(`FileOutcome::Skipped` and what follows from it): the same counts and sizes in the progress
readout "from the moment the pass reaches them", the same result of the pass, the same receipt
in the app, nothing in the Undo entry. The tests of `copied_again.rs` pass unchanged; that is
the gate, together with the new ones below.

Such a file is not counted in anything the scheduler of the automatic modes measures: it enters
no lane, no window and no files-per-second value.

### The absent mark

A file marked absent is treated as a file in a folder this pass created is treated today
(`in_new_folder`): the worker does not ask whether its name is taken, and a rule is settled
without a look (with nothing there, a rule copies). The rename that gives the file its name
refuses a name that appeared since the listing, as it does today in a new folder. With "Write
directly to the destination" the worker asks all the same, as it does today, because that way
has no such rename.

One case changes, and is accepted: with **Replace** for all, a file that somebody else put at
the destination between the listing and the rename is reported as a conflict instead of being
replaced.

### When the destination cannot be listed

A destination folder that is there and cannot be listed (no permission, an error of the share)
leaves its files to the workers unmarked. They then fail or ask exactly as today.

### Cost

Two listings for a folder that was there, one for a folder the pass creates, and no request for
a file that is the same or absent. A table holds a name and about three numbers for each entry of
one destination folder; a scanner holds one table at a time.

Whether the listing itself should ask Windows for larger batches than `fs::read_dir` does is
left to the builder, to be decided by measuring on a share (see
[What is left to the builder](#what-is-left-to-the-builder)).

## Part 2: a limit for each side, tuned

### Two limits

A listing of a source folder holds one of the source's permits. Creating a destination folder
and listing it are one visit of the destination and hold one of the destination's permits. The
number of permits of each side is what is set or tuned. There are as many scanner threads as
both limits together, 32 at most.

### In the automatic modes

Each side has a controller built from the existing rules of `sumafile_transfer::tuning`, of the
kind that counts items:

* **What it measures.** Entries listed per second on its side, in the same windows as the files'
  controllers. A window counts when the side's permits were all in use for 85% of it.
* **Where it starts.** At the number the engine uses today: the value of "Folder scanners" (8).
  Conservative starts at 2. A remembered number for the drive wins, and is checked again, as a
  remembered route is.
* **How far it goes.** While "Folder scanners" is still its default of 8, a side may rise to 32.
  A value the user changed is the ceiling for both sides. Conservative never exceeds 4.
* **When it steps back.** A listing that fails with an error the engine counts as transient, or
  that is tried again, halves that side's number, with the same pause before the next try
  upward as files have.
* **Each side by itself.** A slow or failing source lowers the source's number only.

### In Custom

"Folder scanners" stays, and is the fixed number for both sides. Two more fields are shown in
Custom only: **Folder scanners at the source** and **Folder scanners at the destination**, each
0 by default, which means "as Folder scanners". They are stored in the policy as
`checkersSource` and `checkersDestination`, and can be set for one task under its Options like
the rest of the policy.

### What is remembered

When a task ends without a cancel, each side saves the number that measured best, under a key of
its own made from the role (source or destination) and the identity of the volume, as the route
record makes it (a share's server and share name, a mapped drive's remote path, a local volume's
letter, label and serial number). It is kept for 30 days and for 64 volumes at most; nothing is
saved from a Custom task, and a number that only errors forced is not saved. "Forget learned
settings" empties these with the rest. The record holds the hash, the number and a time.

### What the user sees

While a pass scans, the row's Details say how many folders are being read at each side
("Reading folders: 4 at the source, 12 at the destination"), where the tuning line is today.

## Part 3: a comparison that copies nothing

### Where it starts

A command **Compare with other pane…** beside "Copy to other pane" and "Move to other pane": in
the same menus, in the command palette, enabled when those are. It compares the selected items
of the active pane with the folder of the other pane, through their subfolders.

### What it does

A task of its own in the Transfers window ("Comparing *n* items with *folder*"), with Cancel
and Pause. The file service runs the scanners, the permits and the tuning of Part 2 and the
comparison of Part 1, and stops there: no worker starts, nothing is created at the destination,
nothing is written at either side. A destination folder that is not there is not created; what
the source holds below it counts as missing, and the source is still listed to count it.

The method is new on the pipe (`compare_with_progress`, beside `copy_with_progress`), with the
progress events transfers have. While it runs the row shows the folders and files read so far;
the total is not known in advance.

### What it reports

For each selected item and in total, as files and bytes:

| Class | Meaning |
| --- | --- |
| Missing | No entry of the name at the destination |
| Different size | A file of the name, of another size |
| Same size, other time | The same size, and times more than two seconds apart |
| The same | The same size, and times within two seconds |
| Only at the destination | Files the source does not have; folders the source does not have are counted and not looked into |
| In the way | A folder where the source has a file, or a file where it has a folder |
| Could not be read | Folders, at either side, whose listing failed, with the reason of the first |

The classes are by size and time whatever the check mode is, since nothing is read. SumaFile's
own leftovers at the destination (partial files, backups, records) are not counted as "only at
the destination". Up to 100 example paths are kept for each class.

### The result

A dialog with the totals, a row for each selected item, and the examples of a class on request.
It names the rule a copy would use ("Files count as the same by size and time"). When "Same
size, other time" is most of what differs, it says so and names the way out: compare by size
only, in Transfer defaults.

Three buttons: **Copy missing files** starts the copy with Skip for every file that is there;
**Copy missing and different files** starts it with the rule "Replace if the files are
different"; **Close**, the default, does nothing. The copy that follows scans again: nothing of
the comparison is kept.

## Tests

* **The comparison itself** is a function without I/O (two lists, the pass's answer, the check
  mode, copy or move, in; a decision for each source entry, out), tested for every row of the
  two tables above, for times at 1, 2 and 3 seconds apart, and for names that differ by case.
* **Requests made.** With the operation counter: a folder copied again with eight files that are
  the same, one changed and one missing makes two listings, no look at any of the eight, and no
  look at the missing one before its copy. The same with each rule, with Skip, and with "Size
  only". A move looks at every file that is there, as today.
* **Sameness of outcome.** `copied_again.rs` unchanged. Result, counts, sizes, receipt and Undo
  entry of a pass are compared before and after for: a copy into an empty folder, into a folder
  that holds everything, into one that holds a part; with each answer for existing files.
* **Edges.** A destination folder that cannot be listed; a file that appears at the destination
  after the listing (refused by the rename, reported); "Write directly" on; a link at either
  side; a folder where a file is expected; a source folder with two names of one key.
* **The queue.** A scan of 20,000 files that are all there, with "Maximum queued items" at its
  lowest, never waits for a worker.
* **Tuning**, as pure logic: a side rises while its rate rises and stops when it does not; an
  error halves that side and leaves the other; Conservative stays within 4; a changed "Folder
  scanners" is the ceiling; Custom measures nothing; what is remembered, for how long, and what
  is not saved.
* **The comparison that copies nothing.** Each class counted on a made tree; nothing created or
  changed at either side (the operation counter sees listings only); Cancel and Pause; SumaFile's
  own leftovers left out.
* **The app.** The policy's two new fields round-trip and show in Custom only; the command is
  there, in the parity gate; the result's texts; a UI smoke scenario that compares two small
  trees and reads the totals.
* **Measured.** The transfer benchmark gets a case "copied again": a tree of small files that
  are all there, on the runner's own share. Requests and time are recorded before and after in
  the plan of this work.

## Documents

`docs/TRANSFER_TUNING.md` changes with the code: "When the destination exists", "Folders", the
settings table, "How the scheduler decides" and "Learned settings". Its section "Check modes"
still says that a first pass never compares, which has not been true since copies stopped asking
about files that are up to date; it is corrected in this work. The changelog and the README's
transfer features get their lines.

## Risks

* **Times a mounted cloud drive reports.** A compare by size and time needs the mount to report
  the same time for a file on every run. Where it does not, every file reads "same size, other
  time". The comparison of Part 3 shows this before anything is copied; "Size only" is the way
  out. This is so today as well; it only becomes visible.
* **A list that is out of date.** Air Live Drive keeps a folder's list for a time of its own (90
  seconds by default). A file added at the server meanwhile is seen at the next run. This too is
  so today.
* **Very large single folders.** A destination folder of a million entries makes a table of
  about 100 MB for the time it is compared. Measured in this work; a limit is added only if the
  measurement asks for one.
* **A scan that outruns the copy.** With the files that are there out of the queue, scanners
  reach the end of a tree long before the copy does. The queue's limit still stops them at
  10,000 files waiting to be copied.

## What is left to the builder

* Where the pure comparison lives (`sumafile-transfer` is the natural place) and how the scanner
  loop is cut to hold the permits.
* Whether listings ask Windows for larger batches than `fs::read_dir`, decided by measuring a
  folder of 100,000 entries on a share, before and after.
* The layout of the result dialog and the exact wording of its rows, in the manner of the
  dialogs the app has.
* The number of example paths, if 100 for each class proves too many or too few on screen.
