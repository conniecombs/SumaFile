# Comparing by listings: a faster scan for copies into folders that exist

Date: 2026-12-08. Branch: `WorkingBranch`. Status: approved by the owner on 2026-12-08
("Implement the changes, but include option 3 as well") and built on `WorkingBranch` in four
stages the same day. The plan is `docs/superpowers/plans/2026-12-08-compare-by-listings.md`;
what the build decided differently from this text is in
[What the build decided](#what-the-build-decided) at the end.

Four parts were chosen from six options: comparing from two listings (1), scan limits of their
own for each side, tuned by the automatic modes (2), a comparison that copies nothing (6), and,
added with the approval, a saved scan (3, Part 4 below). The other two are under
[Not in this design](#not-in-this-design).

A second reader went through this document as the one who would have to build it. The answers
to their questions are worked in, and what the author decided alone is listed under
[Calls made in this design](#calls-made-in-this-design).

## What is wanted, and why

The owner is copying 300 folders that hold over two million images. The source is a WebDAV server
mounted as a drive by Air Live Drive; the destination is a NAS; the copy runs on the PC between
them. Part of it was copied before. The question was what SumaFile could do to make scanning and
comparing as fast as possible.

Why it matters: in such a copy most of the work is finding out what is left. Every request to a
mounted cloud drive or a share is a round trip, and today SumaFile makes several for each file,
also for the files that are already there.

## How it works today

Read from `crates/simplefile-service/src/progress/parallel.rs`, `execute.rs` and
`crates/sumafile-transfer/src/journal.rs` on 2026-12-08.

* **The selected folders** are made ready at the destination one after another, before any
  scanner starts: each is created, or, when it is there, searched for what an interrupted
  transfer left (`prepare_directory`).
* **Scanners** (the setting "Folder scanners", 8 by default, 32 at most in the engine) then take
  folders from a shared queue. A scanner makes the folder ready at the destination in the same
  way, lists the source folder once, puts each subfolder back on the queue and sends each file to
  the file workers as a task with the size the listing gave. The search of an existing
  destination folder asks only for the names of SumaFile's own records and partial files; the
  scanner does not see the folder's other files.
* **A listing that fails** fails its folder and everything below it. It is not tried again.
* **A file worker** then asks about each file by its path:
  1. With a rule ("Replace if the files are different", "Replace if the copied file is newer"):
     one look at the destination file and one at the source file (`ConflictAction::for_file`),
     and one more at the destination when the answer is settled (`resolve_file_conflict`), also
     in a folder the pass created.
  2. With nothing decided: one look at the destination to know whether the name is taken, not
     asked in a folder this pass created; when it is taken, a second to see that no folder has
     the name, and in a copy a third at the destination and one at the source to see whether the
     two files are the same by the check mode. The same file is done ("a folder copied again",
     `copied_again.rs`); another is a conflict, reported after the pass.
  3. With Skip, Replace or Keep both: one to three looks at the destination.
* A look by path is an open, a query and a close (`sumafile_transfer::ops`). So with nothing
  decided a file that is already there costs three looks at the destination and one at the
  source, twelve calls, a quarter of them through the mounted cloud drive; under a rule, two and
  one. A file that is missing costs one look before its copy, and up to three under a rule.
* **Every file passes through the workers' queue.** Scanning pauses while "Maximum queued items"
  (10,000) are queued or in progress, and what two channels inside the engine hold besides, so a
  scan of files that are already there runs at the pace of the workers.
* **The automatic modes** tune one number, the files copied at once, from the slower drive of
  the route, and remember it for the route. "Folder scanners" is the same fixed number in every
  mode and for both sides.
* The check before a transfer walks the selection for two seconds at most; it is not a scan.

For two million files of which half are there, that is about five million looks, a million of
them at the source.

## Goals

1. A file that is already at the destination, in a folder that was there before the pass, costs
   no request of its own: both folders are listed once and the two lists are compared.
2. A file that is missing costs no look before its copy, whatever the answer for existing files
   is, also in a folder the pass creates.
3. Files that are already there never enter the workers' queue.
4. The source and the destination each have their own number of listings at once. In the
   automatic modes the engine chooses and adjusts both; in Custom the user can set both. The
   selected folders are made ready under the same limit, several at once.
5. A listing that fails for a passing reason is tried again instead of failing its folder.
6. A comparison that copies nothing says, per selected item and in total, what a copy would
   find: missing, different, the same, and what only the destination has.
7. A copy that is stopped and goes on, or is started again, does not read the folders an
   earlier run finished: at once when the same job goes on, and after a question when the user
   starts it again.
8. What a pass does to files and what it reports is the same as today in every case the present
   tests cover. The intended differences are goal 5 (a folder that failed on a passing error can
   now succeed) and goal 7 (folders that are not read are not counted).

## Not in this design

* **Reading WebDAV directly** (option 5). Decided on 2026-12-08: not now. It would live in the
  FTP/SFTP plugin, which has its own transfer code, and is to be decided with the numbers the
  comparison of this design gives.
* **Folder fingerprints** (option 4): recognising an unchanged source folder by its listing and
  skipping its destination unseen. Not chosen. The saved scan of Part 4 does not look at a
  finished folder at all, and says so.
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
once and in full, when that folder **was there before this pass**. A folder the pass created is
empty and is not listed. The search for what an interrupted transfer left stays as it is: it
asks for a few names by their pattern, and is a request of its own.

From the destination's list the scanner makes a table for the time it handles that folder: for
each entry the key the engine already uses to tell names apart (`path_collision_key`), whether it
is a file, a folder or a link, its size and its modification time. The table is dropped when the
folder's files are handed on.

### What the scanner decides

The scanner decides about a source entry only when it is a plain file whose key no other entry
of the same source folder has. A link, and names that differ only by case (from a source that
tells them apart), go to the workers as today.

| At the destination | The pass's answer for existing files | The scanner |
| --- | --- | --- |
| No entry of that name | any | Sends the file to the workers marked **absent** (below) |
| Any entry of that name | Skip | Skipped |
| A plain file | Nothing decided, in a copy | Done, as "a folder copied again" is today, when the two are the same |
| A plain file | Rule: replace if the files are different | Skipped, when the two are the same |
| A plain file | Rule: replace if the copied file is newer | Skipped, when the incoming file is not newer by more than two seconds |
| Anything else | | To the workers, unmarked: they do what they do today |

"The same" is from the two lists alone: with "Size and modification time", the same size and
times no more than two seconds apart (the engine's `SAME_TIME_WITHIN`); with "Size only", the
same size. With Checksum or "Contents, read in full", whether two files are the same is not
decided here, and such a file goes to the workers. The rows for Skip and for "replace if newer"
need no such comparison and hold in every check mode.

In a move the scanner decides nothing about a file that is there, as a move asks about each such
file today; it only marks absent files.

### What "decided in the scanner" must equal

The outcome of a file the scanner decides is the outcome the worker gives the same file today
(`FileOutcome::Skipped` and what follows from it): the same counts and sizes in the progress
readout "from the moment the pass reaches them", the same result of the pass, the same receipt
in the app, nothing in the Undo entry. The tests of `copied_again.rs` pass unchanged; that is
the gate, together with the new ones below.

Such a file is not counted in anything the scheduler of the automatic modes measures: it enters
no lane, no window and no files-per-second value.

### The absent mark

A file is **absent** when its folder's listing showed no entry of its name, or when the pass
created its folder. For an absent file the worker asks nothing before the copy, whatever the
answer for existing files is: the file is written under its partial name and given its name by
the rename that refuses a name that is taken, as a file in a new folder is today when nothing
was decided. Today a rule, Skip, Replace and Keep both look at the destination first even in a
folder the pass has just created; those looks go.

The mark is a hint, not a promise. When the rename finds the name taken after all (somebody put
a file there since the listing), the file is handled once more without the mark, which is
today's way: look, and replace, skip, compare or report by the answer in force. So the outcome
of that file is what it would be today; the price is that it was written once for nothing.

With "Write directly to the destination" there is no such rename, and the worker asks first, as
today.

### When the destination cannot be listed

A destination folder that is there and cannot be listed (no permission, an error that does not
pass) leaves its files to the workers unmarked. They then fail or ask exactly as today.

### Cost

For a folder that was there: one listing at each side, besides the search for an interrupted
transfer's leftovers that is made today. For a folder the pass creates: the source's listing.
No request for a file that is the same or absent. A table holds a name and about three numbers
for each entry of one destination folder; a scanner holds one table at a time.

Whether the listing itself should ask Windows for larger batches than `fs::read_dir` does is
left to the builder, to be decided by measuring on a share (see
[What is left to the builder](#what-is-left-to-the-builder)).

## Part 2: a limit for each side, tuned

### Two limits

A listing of a source folder holds one of the source's permits. Making a destination folder
ready (creating it, or searching it for leftovers) and listing it are one visit of the
destination and hold one of the destination's permits. The number of permits of each side is
what is set or tuned. There are as many scanner threads as both limits together, 32 at most.

The selected folders are made ready by the scanners as well, under the destination's permits,
and no longer one after another before the scanners start. What a pass reports for a selected
folder that cannot be made ready is the same as today.

### A listing that fails

A listing, at either side, that fails with an error the engine counts as passing for a file's
read (the list in "Which errors are retried") is tried again by the rules a file's read is tried
again by: the same number of tries and the same waits. This holds in every mode. While it
waits, the row says so as it does for a file, naming the folder. An error that does not pass,
and one that outlasts its tries, fails the folder as today.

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
* **When it steps back.** A listing that has to be tried again halves that side's number, with
  the same pause before the next try upward as files have.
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
the source holds below it counts as missing, and the source is still listed to count it. The
search for an interrupted transfer's leftovers is not made, because it cleans up what it finds:
a file such a transfer left under its partial name counts as missing here, and the copy that
follows deals with it as today.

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
different"; **Close**, the default, does nothing. The comparison leaves a saved scan (Part 4):
the copy started from this dialog does not read again the folders in which everything was the
same.

## Part 4: a saved scan

### What is saved

For each selected folder of a copy, the file service keeps a small file in its data folder
(`scans`, beside the lists of running transfers): which folders below it are **finished**. A
folder is finished when the pass has an outcome for every file directly in it and each of them
is there now: it was the same, it was skipped by the answer in force, or it was copied and has
its name. A folder with a file that failed, that was left as a conflict, or that the pass did
not reach is not finished. A folder that is finished and whose subfolders are all whole is
**whole**; a selected folder that is whole needs nothing more.

The file's first line says what it belongs to: the source folder, the destination folder, the
answer for existing files and the check mode the marks were made under, and when. A line is
added as a folder becomes finished or whole, and written to the disk at most once a second. A
torn last line is ignored when the file is read. Moves keep no saved scan: what a move finished
is gone from its source.

The comparison of Part 3 writes one too: a folder in which every file was the same is finished.
Such marks hold under every answer, since a copy would do nothing there.

### When it is used

A saved scan is used by a later pass over the same source folder and destination folder when it
was made under the same answer and check mode (or by a comparison, with a check mode of size and
time or size only), was last written no more than seven days ago, and the pass asks for it:

* **The same job going on** asks for it without a question: Retry after a pass stopped or
  failed, Continue after SumaFile or the PC went down, and the copy started from the
  comparison's dialog.
* **A copy the user starts** is asked about first (decided by the owner on 2026-12-08: ask each
  time). The check before a transfer says how much an earlier run finished, and the app asks:
  "212 of the 300 selected folders were finished on 7 December. Folders that were finished are
  not looked at: files added to them at the source since, or removed at the destination, are not
  noticed." **Read everything**, the default, starts the pass without the saved scan and makes
  a new one. **Skip finished folders** starts it with the saved scan. **Cancel** starts
  nothing.

### What a pass does with it

A scanner that takes a folder the saved scan calls whole does nothing there and does not go
below it. One it calls finished, but not whole, is listed at the source for its subfolders
only: its files are not compared, and its destination folder is not listed. Every other folder
is scanned as in Part 1.

Folders that are not read are not counted: the task's totals are of what this pass looks at.
The row's Details say how many folders an earlier run finished and are not read.

### What it never does

A saved scan only makes a pass not look. It never makes one write, replace or delete, and
deleting the `scans` folder loses nothing but time. A file larger than 64 MiB, of a later
version, or older than seven days is not used; the last is deleted when it is met.

## Tests

* **The comparison itself** is a function without I/O (two lists, the pass's answer, the check
  mode, copy or move, in; a decision for each source entry, out), tested for every row of the
  two tables above, for times at 1, 2 and 3 seconds apart, and for names that differ by case.
* **Requests made.** With the operation counter: a folder copied again with eight files that are
  the same, one changed and one missing makes one full listing at each side besides the search
  for leftovers, no look at any of the eight, and no look at the missing one before its copy.
  The same with each rule, with Skip, with Replace and Keep both for the missing one, and with
  "Size only". A copy with a rule into a folder the pass creates looks at no file. A move looks
  at every file that is there, as today.
* **Sameness of outcome.** `copied_again.rs` unchanged. Result, counts, sizes, receipt and Undo
  entry of a pass are compared before and after for: a copy into an empty folder, into a folder
  that holds everything, into one that holds a part; with each answer for existing files.
* **Edges.** A destination folder that cannot be listed; a file that appears at the destination
  after the listing, under each answer (the rename refuses it, and the file ends as it would
  today); "Write directly" on; a link at either side; a folder where a file is expected; a
  source folder with two names of one key.
* **Listings tried again.** A source listing and a destination listing that fail twice with a
  passing error and then succeed: the folder is copied, the side's number was halved, the other
  side's was not. An error that does not pass fails the folder as today.
* **Selected folders.** A selection of many folders that are all there is made ready several at
  once, and a selected folder that cannot be made ready is reported as today.
* **The queue.** A scan of 20,000 files that are all there, with "Maximum queued items" at its
  lowest, never waits for a worker.
* **Tuning**, as pure logic: a side rises while its rate rises and stops when it does not; an
  error halves that side and leaves the other; Conservative stays within 4; a changed "Folder
  scanners" is the ceiling; Custom measures nothing; what is remembered, for how long, and what
  is not saved.
* **The comparison that copies nothing.** Each class counted on a made tree; nothing created or
  changed at either side (the operation counter sees listings only); Cancel and Pause; SumaFile's
  own leftovers left out.
* **The saved scan**, as pure logic and on made trees: a folder becomes finished only when
  every file in it has ended well, and whole only when everything below has; a pass that is
  cancelled half-way leaves a scan with which the next pass lists no finished folder at the
  destination and no whole folder at all; a failed file keeps its folder unfinished; another
  answer or check mode, an older file and a torn last line are handled as described; a
  comparison's scan is used by the copy that follows; nothing is saved for a move. The check
  before a transfer reports what a saved scan holds, and the pass uses it only when asked.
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
* **A saved scan that is believed too long.** A finished folder is not looked at, so what
  changed in it since is not seen. That is why a copy the user starts asks first, why the
  question says it in so many words, and why a scan is not used after seven days.
* **A scan that outruns the copy.** With the files that are there out of the queue, scanners
  reach the end of a tree long before the copy does. The queue's limit still stops them when
  about that many files wait to be copied.

## Calls made in this design

Decided by the author without the owner, each for the reason given. Any of them can be changed
before the plan is written.

1. **"Compare with other pane…" is where the comparison starts**, beside "Copy to other pane".
   It is where the same two folders are already named, and it needs no new place in the window.
2. **While "Folder scanners" is still 8, the automatic modes may raise a side to 32.** A ceiling
   of 8 would leave nothing to tune. A changed value is respected as the ceiling.
3. **A failing listing is tried again.** A tuner that tries more listings at once will meet the
   errors a busy server answers with; without a second try each one would drop a folder and
   everything below it from the pass.
4. **An absent file is copied without a look under every answer, and in new folders too**, with
   today's way as the fallback when the name turns out to be taken. Goal 2 would otherwise hold
   only when nothing was decided, and the two buttons of the comparison start passes with Skip
   and with a rule.
5. **The selected folders are made ready by the scanners.** With 300 selected folders, one after
   another is 300 visits of the NAS before anything else starts.
6. **The comparison reports by size and time whatever the check mode is**, and never reads a
   file.
7. **A saved scan is kept for seven days**, as files kept to be continued are, and marks are
   used only under the answer and check mode they were made under.
8. **"Read everything" is the default button** of the question about a saved scan: nothing is
   skipped by pressing Enter.

## What is left to the builder

* Where the pure comparison lives (`sumafile-transfer` is the natural place) and how the scanner
  loop is cut to hold the permits.
* Whether listings ask Windows for larger batches than `fs::read_dir`, decided by measuring a
  folder of 100,000 entries on a share, before and after.
* The layout of the result dialog and the exact wording of its rows, in the manner of the
  dialogs the app has.
* The number of example paths, if 100 for each class proves too many or too few on screen.

## What the build decided

Calls made while building, where this text was silent or the code said otherwise:

* **Names of one source folder that differ only by case** are not tracked by the scanner. A pair
  such as `A.txt` and `a.txt` ends as before: the listing leaves another spelling to the worker,
  and the rename that gives a copy its name refuses a name that was taken.
* **A listing that breaks off part-way** is tried again from its start and leaves out, by name,
  what it had handed on. The scanner keeps the names of the folder it is reading for that.
* **Only the two listings are tried again**, not the creation of a destination folder or the
  search for an interrupted transfer's leftovers.
* **"All permits in use for 85% of a window"** is sampled every fifty milliseconds, as the
  files' lanes are, and a source listing that waits for the copy to take its files is not
  counted as reading.
* **The two Custom fields apply in Custom only.** In the automatic modes they are not shown and
  not used.
* **The comparison has its own folder reader** (`progress/comparing.rs`) on the same permits,
  tuning and retried listings, instead of a mode of the copy's. It lists the destination folder
  itself once, to see which selected items are there at all. A folder that is in the way is
  counted once and not looked into; the files of a source folder whose destination folder could
  not be read are in no class.
* **A copy started from the comparison's result** skips the check before a transfer, as a
  continued transfer does.
* **A saved scan is asked for with the request** (`savedScan: "use"` on `copy_with_progress`),
  and the check before a transfer says what is saved (`savedScan` in its answer). The question
  comes before the one about conflicts, so a scan made under another answer than the one then
  chosen is simply not gone by.
* **No saved scan is written with "Flush to disk before finishing each file" off**, so that a folder is not called
  finished before its files are on the drive.
* **A selected folder that is whole** is told as merged into with nothing added, so that Undo
  has nothing of it to take away.
* **A folder with an entry the user answered for separately** (an item of a Retry) is not
  marked finished by that pass.

### After the review of the whole change

A second reader went through everything that was built. What changed after it:

* **A saved scan is of the folders that were there.** A selected folder that is gone from the
  destination is read and copied whatever a scan says, and so is a folder that the listing above
  it does not show; the check before a copy does not offer the scan of a folder that is gone.
* **The seven days are counted from the oldest mark**, which a copy that goes by an earlier scan
  carries into its own (`since` in the first line), and the question names that day.
* **A copy holds a mark back for a minute** before it writes it, writes what it still holds only
  when it ended as it should, and forgets it when a drive drops out: a name given a moment ago
  may not be on the drive yet.
* **A pass in which no file reaches a worker** still says how far it is and tunes its sides.
* One pass writes a scan's file at a time; a scan's first line is compared with the two folders
  asked for; a folder with a name the destination has under another spelling is not saved as
  finished by a comparison.

### After a second round

The three things the review left, and what the build had noted as costs, were taken up on
2026-12-08:

* **A large file whose name was taken after the listing** no longer leaves its partial file
  untold. Skipped, the file deletes what its refused copy kept. Failed (nothing is decided), its
  failure says what is kept, as the refused copy would have: the answer the user gives next
  finishes it with a rename.
* **A destination list that waited more than thirty seconds for the source's turn is read
  again.** The wait is short while folders are read and long while the copy does not keep up.
  Taking the source's turn first was not done: a scanner would then hold the source while it
  waits for and lists the destination, which ties the two limits of Part 2 together. A list is
  still as old as its folder's listing at the source is long; a file removed at the destination
  meanwhile counts as there, as it would have a moment after any look at it.
* **A saved scan holds for every pass that would do nothing in its finished folders**, not only
  under the answer and check mode it was made under: for Skip always; for nothing decided,
  Replace and Replace different when it was made by one of those or by a comparison, under the
  same check or size alone; for Replace older when such a scan was made by size and time. The
  check before a transfer says what is saved for each answer a copy can begin under, by the
  check mode of the stored settings, and the app asks after the question about names that are
  taken. Before this, a copy begun with nothing decided and run again with Skip was offered
  "Skip finished folders" and read everything. The scans are read for a second at most.
* **The destination's listing answers for the search for leftovers and for the folders below
  it.** The search is made only when the listing shows an ownership record; a folder the
  listing shows is not asked for, and one it does not show is created without a look. For 300
  folders copied again: 603 listings and 1 look, where it was 904 and 301.
* **A move within one volume with nothing decided lists no destination folder.** Measured: under
  that answer the list saved no request and cost one for each folder; under Skip or a rule it
  saves a look for each missing file and is kept.

### After its first use

On 2026-12-09 the first use of **Copy missing files** on a large tree showed that the copy read
again what the comparison had just read. A comparison marked a folder finished only when every
file in it was the same; a folder whose files were all there in another size or time was not
marked, and the copy listed it at both ends to copy nothing. Where the destination does not keep
a file's time that was every folder.

Decided with the user (option 1 of two): a comparison also notes the folders in which no file is
missing (`Mark::Present`, `Mark::PresentWhole`; lines `p` and `pw` in the scan's file, which an
older SumaFile reads as no mark), and only a pass under Skip counts them as finished
(`SavedScan::under`). A folder with something in the way, or with a name in another spelling, is
not noted. The comparison keeps a second ledger for it beside the first, with the same folders.

Not chosen (option 2): keeping the list of missing files and copying exactly those, without a
listing. It would not copy a file added at the source after the comparison, and it saves only
the listings of folders that are about to be copied into.

Not done: listings that ask Windows for larger batches than `fs::read_dir` (to be decided by
measuring a folder of 100,000 entries on a share, which this work had no share for), and
listing the destination folder once for the selected folders themselves, which are still asked
for one by one.
