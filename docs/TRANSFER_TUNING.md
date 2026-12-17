# Transfers

This is the reference for how SumaFile copies and moves files between folders
that Windows reaches by path (internal and removable drives, mapped drives and
UNC shares, mounted cloud drives) and for the settings that tune it. This work
runs in SumaFile's file service. FTP, FTPS and SFTP transfers run in the
FTP/SFTP plugin with settings of their own; see
[FTP, FTPS and SFTP](#ftp-ftps-and-sftp). Archive creation and extraction use
separate engines and are not covered here. [Architecture](development/ARCHITECTURE.md)
says where the code is; the [changelog](CHANGELOG.md) says what changed in
each release. To learn how to use transfers, start with the
[transfer guide](TRANSFER_GUIDE.md): a tutorial, and a picture and a
description of every screen and setting. What a transfer must never do to a
file, whatever stops it, is in the [integrity rules](INTEGRITY_RULES.md),
with the tests that hold each rule.

Words used below: a *task* is one row of the Transfers window. A *pass* is one
run of the engine over a task's items; answering the retry prompt or a
conflict starts a further pass. Within a pass a failing file gets several
*tries* per *round*, and may get several rounds.

## Where the settings are

The defaults for all transfers are in two places, with the same settings in
both:

* the **Transfer defaults** dialog, opened with the button of that name at the
  bottom of the Transfers window, where Apply saves them;
* the **Transfers** page of Settings, where they are saved with Save and
  **Reset this page** puts them back to their defaults.

The opening page shows **Transfer speed** and Recycle Bin recovery. Selecting **Limit bandwidth** reveals the rate. **Advanced options…** opens a second page for verification, comparison, concurrency, retries and I/O settings. **Engine tuning** expands within that page. **Back** returns to the opening page with your edits intact.

One task can have settings of its own. Each row of the Transfers window has a
**Details** section, collapsed by default, which holds the tuning line (mode,
current file limit and the scheduler's latest reason), the list of files being
copied and an **Options** button. Options opens the same dialog as **Task
transfer options**; its **Use defaults** button removes the task's own
settings. Within a few seconds the task's next files use the defaults, and a
task that had a number of files of its own starts its automatic tuning as a new
task would. Options is available while a task is queued or running. Rows
reported by a plugin or an archive job (FTP/SFTP transfers, 7-Zip jobs) have
no Options; their settings are under Settings > Plugins.

**When another dialog is open.** SumaFile shows one dialog at a time,
across all its windows. When **Transfer defaults** or a task's **Options** is
chosen while a dialog is open, or waits to open, in another window (a conflict
question in the main window, say, or a dialog that shows work in progress),
the options do not open and do not wait unseen behind it. The Transfers
window says so in a notice above its buttons, with the title of that dialog:
"A dialog is open in another SumaFile window: "*title*". SumaFile shows one
dialog at a time: answer it, or wait until it closes, then choose Transfer
defaults again." For a task the sentence ends "then choose Options again." A
dialog without a title is not named. The
window with the dialog is restored if it was minimized and brought to the
front. The options do not open by themselves afterwards; choose the button
again. The notice goes away when the Transfers window is next activated while
no dialog is open or waiting, at the next choice of either button, or when it
is dismissed. The same holds the other way round: while Transfer defaults or
Task transfer options is open, a question of another window waits until it is
closed.

The Transfers window takes one request for the options at a time: choosing
Transfer defaults or Options again while the first choice is still being
answered does nothing. What goes wrong is said in the same notice, never in a
second dialog, and each as what it is: "The transfer settings could not be
read, so the options were not opened: *reason*", "The transfer options could
not be shown: *reason*", "The transfer settings could not be saved:
*reason*". The window waits 15 seconds for the file service to read or to
save the settings. After that the reason is "SumaFile's file service did not
answer within 15 seconds.", and for a save "The change is saved if it answers
later.": the request is not withdrawn. A notice of a failure stays until it
is dismissed or a button is chosen again.

The Transfers window opens from the Status Center button in the status bar
(**Transfers**) or the **Show transfers** command, and comes to the front on
its own when a transfer is still running after three seconds.

## Saving a transfer report

Open **Transfers** and choose **Save report** on a finished local copy or
move. Choose an output folder. SumaFile creates a new JSON file with the
job status, selected sources, destination and available results for each
attempt. A failed attempt and its successful retry remain separate. A large
report can contain counts only for some attempts. The interface and JSON
flag that case. The report can include full paths and error details, so
review it before sharing. Save it before clearing the row or closing the app.

## Settings

Transfer speed, its optional bandwidth limit, and recovery are on the opening page. Advanced options contains the other settings. **Write directly to the destination instead of a temporary file** is offered only in **Task transfer options** of a copy task. Transfer defaults and the Transfers page of Settings do not have it, and the file service does not apply a default saved as on by an earlier version.

| Setting | Default | Range | What it does |
| --- | --- | --- | --- |
| Transfer speed | Automatic | Automatic, Limit bandwidth | Choose a rate limit or let the engine use the available bandwidth. |
| Mounted cloud folders | Empty | 0–32 absolute drive or UNC folder paths | One path per line. See [Mounted cloud folders](#mounted-cloud-folders). |
| Mode | Automatic | Automatic, Conservative, Maximum throughput, Custom | How the number of files copied at once is chosen. See [Modes](#modes). |
| Files at once | 4 | 1–32 | Shown only in Custom mode: the fixed number of files copied at once, within the caps listed below the table. |
| Bandwidth limit (MiB/s) | Unlimited | 1–1,048,576 | Shown when Transfer speed is Limit bandwidth. Byte-rate limit for one task, shared with the other tasks running at the same time (see [Limits](#limits)). The unit is mebibytes: 1 means 1,048,576 bytes per second. Transfer speed Automatic means no limit, in every mode (stored as 0). |
| Verify copied contents before finishing | Off | | Read back and compare newly copied file data and named streams. The comparison setting for existing files is independent. See [Check modes](#check-modes). |
| Send files that are replaced to the Recycle Bin | On | | A file that Replace replaces goes to the Recycle Bin instead of being deleted, where its drive has one. See [When the destination exists](#when-the-destination-exists). |
| Most files at once in automatic modes | 16 | 1–32 | Ceiling for Automatic and Maximum throughput. Conservative never exceeds 4. It also caps Custom. |
| Folder scanners | 8 | 1–64; a side reads at most 32 folders at once | How many folders are read at once at the source, and how many are made ready and listed at once at the destination, while files are copied. In the automatic modes it is where each side starts: while it is 8, a side may rise to 32, and any other value is the most either side reads. In Custom it is the number for both sides. See [The folders read at once](#the-folders-read-at-once). |
| Folder scanners at the source (0 = as Folder scanners) | 0 | 0–64; at most 32 are used | Shown only in Custom mode: the folders listed at once at the source, when it should differ from Folder scanners. |
| Folder scanners at the destination (0 = as Folder scanners) | 0 | 0–64; at most 32 are used | Shown only in Custom mode: the folders made ready and listed at once at the destination. |
| Maximum queued items | 10,000 | 128–100,000 | How many discovered files may be queued, in progress or waiting for another round before folder scanning pauses. |
| Transfer order | As found | As found, Smallest first, Largest first, Alphabetical | Order in which queued files start. Any choice other than As found puts all files in one queue instead of two lanes. Sorting covers the files found so far, not the whole tree in advance. |
| Stream buffer size (KiB) | 4096 | 64–65,536 | Size of one copy buffer. While it is 4096, a file with a network or cloud drive at either end uses 512 KiB. A buffer is never more than a third of the copy buffer budget. |
| Copy buffer budget (MiB) | 256 | 16–512 | Memory one task may reserve for copy buffers. |
| Multi-thread cutoff (MiB) | 64 | 1–16,384 | Smallest file that may be copied in several streams. |
| Streams per large file | 0 | 0–16 | Byte ranges of one large file copied in parallel. 0 or 1 turns this off. See [Large files in several streams](#large-files-in-several-streams). |
| Decide a file is already up to date by | Size and modification time | Size and modification time, Size only, Contents, read in full | See [Check modes](#check-modes). |
| Write directly to the destination instead of a temporary file | Off | | Only in Task transfer options of a copy. See [Write directly to the destination](#write-directly-to-the-destination). |
| Pre-allocate disk space | On | | Reserves a file's size at the destination before writing it. See [Pre-allocation](#pre-allocation). |
| Flush to disk before finishing each file | Off | | Off, a copy gives each file its final name as soon as Windows has taken its data and does not wait for the drive, as Windows Explorer does. That is faster, but after a power loss straight after a copy a file can be under its name and not be complete. On, Windows is asked to write the file's data to the disk before the file gets its final name, so a copy waits for the drive at the end of every file. A move always does this, whatever the setting, because it deletes the source afterwards. Verification also requires a flush before read-back. A copy keeps a [saved scan](#going-on-with-a-copy) only with it on, or with verification on. It used to be on by default; [Where settings and learned values are stored](#where-settings-and-learned-values-are-stored) says how settings saved then are read. |
| Bypass the Windows cache for large files | Off | | A file of 64 MiB or more is read and written without the Windows cache. See [Large files past the Windows cache](#large-files-past-the-windows-cache). |
| Retry a failing file up to | 10 | 1–50 | Tries one file gets in one round, the first included. |
| Retry rounds for the whole task | 3 | 1–20 | Rounds one failing file gets, the first included. The count is kept per file, not per task. |
| Let a file server copy between its own folders | On | | When both ends of a file are on one file server, the server copies the bytes itself. See [Copies inside a file server](#copies-inside-a-file-server). |
| Wait before retrying (seconds) | 1 | 0.01–60 | Wait after the first failed try. Later waits are longer; see [Failures and retries](#failures-and-retries). |

**Custom is capped.** "Files at once" cannot exceed "Most files at once in
automatic modes": Files at once 32 with that setting left at 16 runs 16 files.
It cannot exceed what the copy buffer budget holds, which is the budget
divided by three buffers plus 128 KiB: 21 files with a 256 MiB budget and
4 MiB buffers, 15 with 192 MiB. The service-wide [limits](#limits) apply as
well.

**What Apply writes.** Only what you changed. In Transfer defaults, Apply
with nothing changed writes nothing. After a change, the stored defaults are
read again, the fields you changed are put over them, and the result is
written if it differs from what is stored. A field you did not touch keeps
the value that is stored now, so a change saved meanwhile on the Transfers
page of Settings, or in another window, stays. A field you changed is written
over whatever is stored. Save on the Transfers page of Settings follows the
same rule, with one exception. **Reset this page**, and **Restore defaults**
for all pages, fill the form with the built-in defaults, and Save then writes
the page as it stands, every field of it, with whatever you changed in the
form after the reset: a field that the Transfer defaults dialog saved while
Settings was open goes back to its default with the others. On a page
whose defaults could not be read, Reset this page does nothing, and the page
goes on saying that they could not be read. Saves of the defaults are made
one at a time. With nothing saved, the stored defaults are the service's
own, so what the first change saves beside it is what the service was using
already.

In Task transfer options, Apply with nothing changed, on a task that has no
settings of its own, stores nothing: the task goes on following the defaults.
After a change, Apply stores the displayed values, every field, as that
task's settings. A task that already has settings of its own keeps them on
Apply, changed or not. **Use defaults** removes them.

**When a change takes effect.** A running task reads its settings again every
five seconds, and at once when a file is retried after an I/O error. Mode, the
two file limits, the bandwidth limit and the buffer budget then apply to the
running task. The check mode, write-directly, pre-allocation, flushing, the
Recycle Bin setting, buffer size, the stream settings, and the tries and wait
are taken by each file when it starts; a file already being copied finishes with the settings it started
with. Folder scanners and its two Custom fields apply to the running task as
well, up to the number of scanner threads the pass started with (both
sides' ceilings together, 32 at most). Maximum queued items, Transfer order
and the number of rounds are fixed when a pass starts copying. A task with settings of its own
ignores the defaults for as long as it is queued or running, however long ago
its settings were saved.

The Transfer defaults dialog and the Transfers page of Settings say so under
the form, in short: "Running transfers follow a change of Mode, of the
numbers of files at once and of the bandwidth limit within a few seconds.
Most other settings apply to files that start after the change: a file that
is already being copied keeps the settings it started with. A few are fixed
when a transfer starts copying." The paragraph above is the full list. The
dialog adds how many tasks in the Transfers window are not finished (queued,
paused or running) and have settings of their own, when there are any: "2
transfers that are not finished have options of their own and do not follow
these defaults." With one it reads "1 transfer that is not finished has
options of its own and does not follow these defaults." The number is
counted when the dialog opens.

## Mounted cloud folders

Set **Advanced options… → Recovery and compatibility → Mounted cloud folders**
for rclone or a similar filesystem mounted on a drive or inside an SMB share.
SumaFile matches folder boundaries without regard to case and checks current
mapped-drive aliases at the start of the transfer. The selection includes
subfolders and a parent tree that could traverse a listed mount. For a
mixed selection, the whole task uses one file and one scanner per side.
The list stays fixed for that run. A separate job outside the mount keeps
its usual settings.

SumaFile disables SMB server-side copying, direct I/O, preallocation,
parallel streams and in-place writes. It stages, flushes and verifies each
file, rechecks resumed data against the source and bypasses saved folder
results. Moves across the mount boundary use a verified copy before source
removal, even within one drive letter. The bandwidth limit still applies.

For regular files, the default copy decision and Replace if different
compare contents using SHA-256. Replace if newer still uses modification
times. A replacement must pass a destination revision check at publication.

For a new regular file copied onto a mount, the writer closes before an
exclusive rename. On an ambiguous reply, SumaFile briefly rechecks the
names. It requires an absent staging file, stable reads of the original
and final file, matching SHA-256 digests and agreement with the original
write fingerprint. A match confirms the copy without granting Undo
permission to delete that file. A move or replacement cannot use this
exception. An unresolved publication requires review. Provider upload
completion is separate from verification through a mount.

## Modes

| Mode | Behavior |
| --- | --- |
| Automatic | Starts from the kind of drives involved (see [How the scheduler decides](#how-the-scheduler-decides)), or from a remembered setting that it measures again, then compares sustained throughput at different numbers of files. On drives it cannot identify it starts with four files, or twelve for a batch of small files. |
| Conservative | Starts with two files (one when a hard disk, removable drive or optical disc is involved) and never exceeds four, or your ceiling if that is lower. Reads two folders at once at each side to begin with, and never more than four. |
| Maximum throughput | Starts higher (eight files, or sixteen for a batch of small files, on drives it cannot identify) and explores up to your ceiling. |
| Custom | Uses "Files at once" as one fixed limit and measures nothing. An I/O retry delays only the file that failed. Each side reads "Folder scanners" folders at once, or the number set for that side. |

Zero bandwidth means unlimited in every mode; no mode adds a rate limit of its
own. A slow drive, a slow cloud read or a long flush is not an error and never
caps the speed.

## The check before a transfer starts

When a task starts, the file service looks at the selection and at the
destination before anything is copied. It asks the destination's volume for
its file system and free space, checks the selection without following links
and requests permission to add a file through a Windows directory handle.
This creates no temporary file and triggers no recycle operation. The walk
has a two-second budget, checked between selected items, before opening
folders and while listing them. A Windows call already in progress can take
longer. If time runs out or an entry cannot be inspected, the check reports
partial counts and keeps any findings so far. When nothing is in the way,
nothing is shown and the
transfer starts. Otherwise a dialog titled **Before copying** (or **Before
moving**) says what was found:

| Found | When |
| --- | --- |
| "SumaFile cannot write to *folder*" with the reason | Windows refused access to the folder or denied permission to add files. The actual transfer checks each create separately. |
| "There is not enough free space on *drive*: *x* is needed and *y* is free." | The bytes of the selection exceed the free space. A move within one volume needs none. For a partial count the figure is "at least *x*". |
| "*n* files are larger than 4 GB, the most a FAT32 drive can hold, and will not be copied", with the first three names | The destination's file system is FAT, FAT12, FAT16 or FAT32, where a file holds at most 4 GiB less one byte. exFAT and NTFS have no such limit. |

**Cancel** is the default button. **Continue anyway** starts the transfer.
The initial check waits up to five seconds for the service.

When the volume reports its allocation unit, SumaFile rounds each file
separately. For example, 1,000 one-byte files on a volume with 4 KiB units
can occupy about 4 MiB. It warns when either the logical data or this
estimate exceeds the space available to your account. This estimate can
vary with compression, sparse files, resident data, metadata and concurrent
writes. It reserves no space.

Skipped names need no room. After a conflict decision, the check adds the
incoming sizes for Replace, Keep both and conditional replacements. It
allows for both versions existing during staging, including originals
retained in the Recycle Bin. Up to 4,096 conflicting source groups are
costed individually. A mixed choice beyond that limit uses the groups
that were counted.

Before a retry or a continued pass, the service checks free space again
unless you already accepted a space warning in this job. It samples up
to 4,096 remaining files with a 900 ms counting budget and a two-second
UI timeout. Only an exact source and destination pair receives credit for
a saved prefix. The engine separately verifies whether it can continue
that prefix. Partly finished folders are excluded to avoid charging for
completed work twice. You can still run out of space during the pass.

The transfer reports **Preparing transfer...** before asking the drives for
their identities. Cancelling during planning stops the next item or name
probe. An operating system call or recovery action already underway can
finish first. Inputs that have yet to start stay pending.

The engine holds on its own to what the check found, whatever was answered:

* **A file too large for the destination's file system** is refused before
  its first byte is written, with "The file is too large for the
  destination", instead of failing when 4 GiB have been written. It is a
  permanent failure of that file; the others are copied.
* **A full destination stops the task.** When a write fails because the
  drive is full (Windows errors 39 and 112, or 1295 for a quota), the task
  hands out no further file. The files being copied at that moment end, and
  the task ends as failed with that error and with the items that were not
  finished. The retry prompt then says how many selected items were not
  started; **Retry**, after room was made, goes on with them and with the
  file that failed, and **Skip** leaves them uncopied and says so in the
  message bar. Before this, every remaining file failed one by one with
  the same error.

## Comparing before copying

**Compare with other pane…** is beside "Copy to other pane" and "Move to
other pane": in the Send to menu and in the command palette, and enabled
when they are. It compares the selected items with the other pane's folder,
through their subfolders, and copies nothing. Use it to see how far an
earlier copy got, or what a copy would do, before starting one.

The result estimates space for missing files and for a copy including
differences. The two totals use the reported allocation unit and available
space when the comparison began. Inspect each selected source from the
drop-down list. Expand a class to see up to 100 paths. If the estimate
exceeds free space, choosing a copy asks for confirmation before it starts.

The comparison is a task in the Transfers window ("Comparing 3 items with
photos"), with Cancel and Pause. Its row says how many files have been read
and their size (how much there is in all is not known in advance), names the
folder being read, and under Details how many folders are read at once at
each side. The file service runs the scan of a copy and stops there: the
same [limits for each side](#the-folders-read-at-once), the same tuning, the
same listings tried again, and no file is opened. Nothing is created,
written, renamed or deleted at either side:

* A destination folder that is not there is not created, and not asked for.
  What the source holds below it counts as missing, and the source is still
  read to count it.
* The search for what an interrupted transfer left is not made, because it
  cleans up what it finds. A file such a transfer left under its partial
  name counts as missing here, and the copy that follows deals with it.
* The folder of the other pane is listed once, to see which of the selected
  items are there at all.

Every entry of the source is put in one class, by size and modification
time whatever the check mode is, since nothing is read:

| Class | Meaning |
| --- | --- |
| Missing at the destination | No entry of the name there |
| Different size | A file of the name, of another size |
| Same size, other time | The same size, and times more than two seconds apart, or a time that is not known |
| The same | The same size, and times within two seconds |
| In the way | A folder where the source has a file, a file where it has a folder, or a link at either side. A folder that is in the way is counted once and not looked into |
| Only at the destination | Files the source does not have; folders it does not have are counted and not looked into. What SumaFile leaves in a destination folder itself (partial files, records, backups) is not counted |
| Could not be read | Folders, at either side, whose listing failed for good, with the first of them and its reason. The files of a source folder whose destination folder could not be read are in no class |

A name that differs from the source's only in case counts as that name: the
comparison says what a copy to a drive that folds names would meet.

When the comparison has run to its end, a dialog shows what was read, a row
for each class with its files and size, and under **Show which** up to a
hundred paths of a class and how many more there are. With more than one
selected item, each has its own rows in a closed section. The dialog names
the rule the classes go by. When "Same size, other time" is most of what
differs, it says so: such files are usually the same, at a destination that
does not keep a file's time, and "Decide a file is already up to date by"
set to **Size only** makes a copy leave them.

* **Copy missing files** starts the copy of the same items into the same
  folder with **Skip** for every file that is there.
* **Copy missing and different files** starts it with the rule **Replace if
  the files are different**, which goes by the check mode in force: with
  **Contents, read in full**, files that are there are read in full.
* **Close**, the default, does nothing.

A button is there only when it has something to copy. The copy asks nothing
at its start, since its answer came with the button, and the
[check before a transfer](#the-check-before-a-transfer-starts) is left out:
it counts every selected byte as needed, and the comparison has just shown
how much of the selection is there. A full destination still stops the
task. A comparison is not written to the operation journal: it changes
nothing.

## Going on with a copy

A copy of many folders that is run again reads every folder again, to find
that most of them need nothing. So that it need not, the file service keeps
for each selected folder of a copy a **saved scan**: a small file that says
which folders below it are **finished**, and which are **whole**. A copy
saves one only when it flushes its files: with **Flush to disk before
finishing each file** on, which it is not by default, or with **Verify
copied contents before finishing** on. A comparison saves one whatever the
settings are.

* A folder is finished when the pass read it to its end and every file
  directly in it has its outcome and is at the destination now: it was the
  same, it was skipped by the answer in force, or it was copied and has its
  name. A folder with a file that failed, that was left as a conflict, or
  that the pass did not reach is not finished. Neither is a folder that
  could not be read.
* A folder is whole when it is finished and every folder below it is whole.

The comparison of [Comparing before copying](#comparing-before-copying)
saves one too: a folder in which every file was the same is finished. A
comparison sees every file of a folder at both ends, so it notes a second
thing a copy cannot: the folders in which **no file is missing**, though
some are of another size or time. Such a folder is not finished. It counts
as finished for one kind of copy only, the one that leaves every file that
is there (**Skip**, which is what **Copy missing files** starts): that copy
would bring nothing into it. A folder with something in the way, or with a
name the destination has in another spelling, is not noted.

**When a copy goes by it.** A copy that goes by a saved scan does nothing in
a whole folder and does not go below it. Of a finished folder it lists the
source only, to find its subfolders: its files are not compared, and its
destination folder is not visited. Every other folder is read as always. A
scan is gone by when it is of the same source folder and destination folder,
none of its marks is older than seven days, and the copy would do nothing in
a folder the scan calls finished:

| The scan was made | A copy goes by it under |
| --- | --- |
| With nothing decided, by **Replace**, by "Replace if the files are different", or by a comparison | Each of those three answers, with the check mode the scan was made by (a comparison's is "Size and modification time") or with "Size only". Made by size and time, also "Replace if the copied file is newer" with either of those two check modes |
| By **Skip**, or by "Replace if the copied file is newer" | The same answer and check mode |
| In any way | **Skip**, with any check mode: every file of a finished folder is there |
| By a comparison, for the folders in which nothing was missing | **Skip** only, with any check mode. To every other copy such a folder is one to read |

The first row's scans say that the files of a finished folder are the same
at both ends. What Skip called finished may hold a file a rule would
replace, so a copy under a rule does not go by it. A copy that
goes by an earlier scan carries that scan's marks into its own without
looking at their folders, and with them their age: the seven days are counted
from when a folder was last looked at, however often the copy is run in
between.

What a scan says is of the folders that were there. A selected folder that
is no longer at the destination is read and copied as any other, whatever a
scan says of it, and so is a folder that the listing of the folder above it
does not show. Below a folder that is not listed (a finished one, a whole
one), a folder that was removed at the destination is not noticed: that is
what the question before a copy warns of.

* **The same job going on** goes by it without a question: Retry after a
  pass stopped or failed, Continue after SumaFile or the PC went down, and
  the copy started from a comparison's result. So **Copy missing files**
  reads again only the folders in which the comparison found a file
  missing, and **Copy missing and different files** those in which it
  found a file missing or different.
* **A copy you start** is asked first, each time: "212 of the 300 selected
  folders were found finished on 7 December. Folders that were finished are
  not looked at: files added to them at the source since, or removed at the
  destination, are not noticed." **Read everything**, the default, reads
  every folder and saves a new scan. **Skip finished folders** goes by the
  saved one. **Cancel** starts nothing. The question comes after the one
  about names that are taken, and counts only the scans a copy under that
  answer goes by: with nothing saved that holds for it there is no
  question. The check before a transfer reads the saved scans for a second
  at most; with more of them than that, the question counts fewer folders
  than the copy will skip.

Folders that are not read are not counted: the task's totals are of what
this pass looks at. The tuning line under Details says how many folders an
earlier copy finished and are not read.

**What it never does.** A saved scan only makes a pass not look. It never
makes one write, replace or delete, and it is no record of what was copied:
Undo, the operation journal and the receipts know nothing of it. Deleting
the `scans` folder loses nothing but time.

**Where it is, and when none is kept.** `scans`, beside `transfers` in
SumaFile's application data folder: one file for a pair of folders, named by
a hash of the two. Its first line says which two folders, the answer, the
check mode and when; each further line names a folder that became finished
or whole. A copy holds such a line back for a minute before it writes it: a
file's name given a moment ago may not be on the drive yet, and a power loss
or a drive pulled out could take it back. A copy that is cancelled, stopped
or cut short does not write what it still held, and what is held when a
drive drops out is forgotten. A comparison names no file and writes its
lines at once. Two tasks over the same two folders at the same time (a copy
and a comparison) do not write one file: the second keeps none. A file cut short by a crash
is read up to its last whole line. A file larger than 64 MiB, or written by
a later version, is not used, and one older than seven days is deleted when
it is met. A move keeps none: what it finished is gone from its source. A
copy with **Flush to disk before finishing each file** off keeps none either,
and off is the default: a folder must not be called finished before its
files are safe on the drive. That goes for a verified copy with the setting
off as well, though it flushes every file. Such a copy still goes by a scan
that a comparison, or an earlier copy with the setting on, saved: Retry and
Continue have none of their own to go by, **Copy missing files** has the
comparison's, and the question before a copy you start counts only scans
that are there.

## How a file is copied

Unless [Write directly to the destination](#write-directly-to-the-destination)
is on, every file is copied in these steps:

1. In the destination folder the service creates a partial file named
   `.<name>.<16 hex digits>.sumafile-partial`. The hex digits are a hash of
   the destination path and the ID of the pass, which keeps the partial files
   of different tasks apart. When that name would be longer than a name can
   be (255 characters), `<name>` is cut at its end and ends with `~`.
2. It adds a line for the file to the folder's ownership record, a text file
   named `.sumafile-transfer.<16 hex digits>.<number>.sumafile-partial.state`.
   A pass has one record in each destination folder, shared by all the files
   it copies into that folder. The line names the source, the destination, the
   partial file and the partial file's identity on its volume. The service
   keeps the record open and locked for as long as the pass may write into the
   folder.
3. The source is opened once; its size and times are read through that
   handle, and its bytes are written to the partial file, which carries the
   Windows Hidden attribute while it is written.
4. After the last byte the service checks that the source still has the size
   and times it had when it was opened; if not, the file fails ("Source
   changed during transfer"). It flushes the partial file to disk when "Flush
   to disk before finishing each file" is on, and always in a move and in
   verified copies. With the setting off, which is the default, a copy that
   is not verified is not flushed here: Windows has taken its data and writes
   it to the drive in its own time, after the file has its name. With verification enabled, it then reads the partial file back and
   compares it with what was read from the source. Before the flush, or
   where there is none before the next step, it
   copies the source's extended attributes and alternate data streams to the partial file; a stream is flushed when the file is. Last, it
   gives the file the source's created, accessed and modified times and its
   read-only, hidden, system and not-indexed attributes, which clears the
   Hidden attribute of the partial file unless the source is hidden.
5. The partial file is renamed to the final name. This rename never
   overwrites: unless Replace was chosen, a file found under that name is a
   conflict. On Windows it is made through the handle the partial file was
   written through, so the file is not opened again; if the destination
   refuses that, for a reason other than a file under the name or a file in
   use, the service renames by path.
6. In a move, the file is flushed once more under its final name, through the
   handle it was renamed through, and then the source is deleted. The flush
   of step 4 puts the file's data on disk; this one puts the rename there
   too. Without it a power loss could keep the delete and lose the rename:
   the complete file back under its hidden partial name, and its source
   gone. A file that was renamed by path (every Replace, and wherever the
   destination refuses the rename through the handle) is opened again for
   this flush, with five tries in about 0.4 seconds while another program
   holds it. A read-only file, which Windows lets nobody open to write, has
   that attribute taken off for the open and put back at once through the
   handle, which can still flush it. If the file cannot be opened, or a
   provider refuses the flush, the source stays in place. The file is reported
   with "Copied, but the copy could not be forced to disk; the source was
   kept".
   A file that is moved by one rename on the same drive is not copied and has
   none of these steps.

With staged publication, the final name appears only after the file is complete. The explicit per-job direct-write option exposes newly created files while they are being written.

Complete means that every byte was written. Whether it had also reached the
drive is what "Flush to disk before finishing each file" decides for a copy.
With the setting off, which is the default, a copy that is not verified gets
its name while Windows may still hold some of its data. If SumaFile crashes
or is ended then, nothing is lost: Windows has the data and writes it. If the
PC loses power or Windows stops, or the drive is pulled out before Windows
wrote the data, a file can be found under its final name that is shorter
than its source or lacks bytes that never reached the drive; run the copy
again with "Decide a file is already up to date by" set to "Contents, read in
full" to find such a file, since its size and time can match. With the
setting on, in a verified copy and in every move, the data is on the drive
before the file has its name. Rule 1 of the
[integrity rules](INTEGRITY_RULES.md) says which tests hold this.

Before a task creates anything in a destination folder, it writes the folder
into its list: a small file, `transfers\<task ID>.open`, in SumaFile's
application data folder (see [Where settings and learned values are
stored](#where-settings-and-learned-values-are-stored)), not in the
destination. Its first line says whether the task copies or moves, where to,
and what was selected (up to a 16 MiB origin budget), and is on disk before the task
creates anything. Then comes one line for each folder. In a copy a line is
forced to disk at most once a second, by the next file the task begins after
that second. A move forces the lines that wait to disk before it deletes a
source, and a same-drive Replace before it moves the original aside: the
folder of a file that may be the only copy is always in the list on disk. The
list is deleted when the task ends and has left nothing behind. A list that is still there when SumaFile next starts names the folders
[recovery](#recovery) looks into. A list that cannot be written is a warning in
`service.log` and never fails a transfer.

Before it starts, the service looks for a file under the final name, to apply
the conflict answer. It does not look in a folder the pass created itself when
no Replace, Skip or Keep both answer applies: that folder was empty, and a
file that has appeared in it since is still found by the rename, which never
overwrites, and reported as a conflict. So is a name the same pass takes there
first: from a source that tells names apart by case (`\\wsl$`, a Samba share,
an NTFS folder with case sensitivity on), a file `x` and a folder `X` meet
under one name at the destination, and the file is found in the folder's way
only once it has been copied. A copy reads no file identity from the
source; a move does, for the check made before the source is deleted. A full
disk is found by the write that hits it; free space is not checked beforehand.

A file's line in the record needs no ending: once the file has its final name
it is no longer under its partial name, which is all that
[recovery](#recovery) looks for. A file's line is not forced to disk before
the file's bytes are written. The line that says where a file being replaced
is moved aside to is forced to disk before the file is moved.

A record holds the lines of several hundred files (256 KiB). When it is full
the pass starts a fresh one in the folder, with the next number, and the full
one is deleted when the last file recorded in it is done. A pass keeps open
the records of the 64 folders it wrote to last, closes and deletes the others
as it goes, and deletes them all when it ends. A record is kept only when a
file it names was left for recovery. A record being created holds up only the
files of its own folder, and while one file's line is forced to disk the other
files of the folder go on writing theirs.

Until this was changed, every file had a record of its own, which was created,
written to disk and deleted for each file. A link, a file written
[directly to the destination](#write-directly-to-the-destination) and a file
downloaded over FTP or SFTP still have one.

A copy takes from its source:

* the content and the alternate data streams, among them the mark Windows
  puts on a downloaded file, which makes Windows ask before the file is run;
* its extended attributes, except Windows' own (`$KERNEL.…`), which only the
  system sets;
* the created, accessed and modified times;
* the read-only, hidden, system and not-indexed attributes.

It does not take the access-control list: as in Explorer, the copy gets the
permissions of the folder it lands in. Windows applies the destination's compression policy. An EFS-encrypted file is copied encrypted: in a folder that is not
encrypted, its partial file is encrypted on its own while it is still empty.
Where the destination cannot encrypt it (FAT32, exFAT, a share), that file
fails, with "The destination would store an encrypted file as plaintext", and
a move keeps its source; the rest of the transfer goes on. On FAT32 and
exFAT, Windows encrypts a file that is already there by writing it anew,
with a new identity the copy's record could not follow, so such a file fails
there too. A file made in a folder that Windows encrypted there (the folder
of a moved encrypted folder) is encrypted from its first byte, and arrives
encrypted. When another
program (an antivirus) holds the new, empty copy while it is to be
encrypted, the file is busy and is tried again, like any busy file: the next
try finds that copy still empty and encrypts it. A partial copy that already
holds bytes is never encrypted after them. When the destination refuses the times (FAT holds no
date before 1980), the attributes are set without them. When it refuses one of
the attributes (System or not-indexed, say), the copy is still made visible,
and read-only when its source is; `service.log` says what it lacks. A file
whose attributes are refused altogether keeps the Hidden attribute of its
partial file.

If a destination cannot store alternate data streams or extended attributes,
SumaFile asks before omitting them on a copy or move. These can include the
Windows download warning and data used by other applications. Review both
paths, filter by either name, and select the pairs to allow. **Select all
matches** includes the other pages. Clear the filter to see all selected
paths before choosing **Copy selected** or **Move selected**. The default
**Skip these items** leaves them at the source.

Permission covers only those source and destination pairs in the current
job. Moving without the metadata permanently discards it. A failure such as
a locked stream or a full disk still requires attention. Check the
completion warning in Transfers for paths with omitted metadata.

A file that a move renames (see [Moves](#moves)) is the same object and keeps
everything.

### Folders

Folders are not staged. A folder that does not exist at the destination is
created under its final name when the scan reaches it, and its files are then
copied into it one by one as above. A folder that already exists is merged
into, and is [compared from its listing](#compared-from-two-listings) first.
When all files are done, each folder the task created gets its source
folder's created, modified and accessed times and its read-only, hidden,
system and not-indexed attributes, in one call; folders that existed before
keep their basic metadata. Cancelling skips this last step.

A new folder also receives its own streams and extended attributes.
Unsupported storage requires the same path review as a file. During a
merge, a copy keeps the existing folder's metadata. A move checks the
destination folder's metadata again before retiring the source folder.
If the metadata conflicts or cannot be safely read, the source folder
stays in place.

A link is made again as the kind of link it is, through the same partial
name and rename: a symbolic link as a symbolic link, a junction as a junction
pointing where the first one points. What a link points to is not copied. A
junction is not made on a network share, where the server would read its
target on its own drives: that item fails with "A junction cannot be made on a
network share." and the rest is copied. A drive mounted into a folder is not
copied ("A mounted drive is not copied.").

### When the destination exists

Copying or moving a folder into a same-name destination folder merges their
contents automatically at each level. An empty destination folder fills immediately.
Files with different names coexist. For example, if both folders contain
`2025/family.jpg` and the two differ, that file prompts for **Replace**, **Skip**,
**Keep both** or one of two rules.
A file and a folder occupying the same path also require a decision.

A copy asks nothing about a file that is up to date: the same as the incoming
one by **Decide a file is already up to date by** (by default its size, and
its time within two seconds). So a folder copied again into the folder it went
to before asks only about the files that changed. The ones already there are
left as they are, not read or written, and count as done in the task's
progress and size from the moment the pass reaches them. With "Size and
modification time" or "Size only" none of them is even asked about: the two
folders' listings say it, as described [below](#compared-from-two-listings). A move still asks
about each such file, since it would delete the file's source.

#### Compared from two listings

A destination folder that was there before the pass is listed once, when the
scan reaches it. Each entry of the source folder is then looked up in that
list by its name, and what the two lists say settles most files without a
request for any of them:

| The source's entry | In the destination's list | What happens |
| --- | --- | --- |
| Anything | Nothing of its name | Copied without a look at the destination |
| A file | A file, and the answer is **Skip** | Left, and counted as skipped. No worker sees it |
| A file | A file that is the same, and nothing is decided or the rule is "Replace if the files are different" | Left, and counted as done. No worker sees it |
| A file | A file, and the rule is "Replace if the copied file is newer" | Left when the incoming file is not newer by more than two seconds |
| Anything else | | Looked at by the worker that copies it, as before |

"The same" is read from the two lists alone: with "Size and modification
time" the same size and times no more than two seconds apart, with "Size
only" the same size. "Anything else" is a file that differs, a folder where
a file is or a file where a folder is, a symbolic link, a name the list holds
in another spelling (`PHOTO.JPG` beside `photo.jpg`), any file that is there
under Replace or Keep both, and, with "Contents, read in full",
every file that is there unless the answer is Skip or "Replace if the copied
file is newer": two files cannot be told to hold the same bytes from a list.
In a move the list only marks the files that are missing. A file that is
there is asked about by its worker, since a move would delete its source.

A folder the transfer creates is not listed: nothing can have a name in it.

So a folder that was there costs one listing at each side, whatever number
of files it holds. Before 1.2.0, each file that was there
cost up to four requests of its own (three at the destination, one at the
source), and a missing file under a rule up to three. Across a slow link,
such as a cloud drive mounted as a letter or a NAS, those requests were most
of the time a second run took.

The same listing answers two more questions that used to cost a request
each for every folder:

* **Whether an interrupted transfer left anything.** The search for
  [what an interrupted transfer left](#recovery) looks for ownership records
  in the folder. A listing that shows none says that the search would find
  nothing, and it is not made. A listing that shows one is followed by the
  search, as always before anything is compared or written, and then by the
  listing once more, since the search may have put files back.
* **Which of the folder's own folders are there.** A folder the listing shows
  is not asked for before it is listed in its turn, and one the listing does
  not show is created without a look, as is every folder below one the
  transfer has just created. Only the selected folders themselves, which
  nothing has listed, are asked for. When the listing was out of date (the
  folder went, or came, between the two listings), the drive's own answer
  says so: a folder that cannot be listed is asked for and made again, and a
  folder that cannot be created because it is there is merged into.

**A move within one volume with nothing decided** does not list the
destination folder: it renames each file, the rename refuses a name that is
taken, and nothing is asked about a file before it, so a list would save
nothing. Under Skip or a rule each missing file would be asked about first,
and the list answers for all of them at once.

The list is taken once. A file that somebody puts into the folder after it
was listed is still found: the rename that gives a copied file its name
refuses a name that is taken, and the file is then handled by the answer in
force, as if it had been there from the start. What that copy wrote goes
when the answer leaves the file that took the name. A
[file of 64 MiB or more](#large-files-are-continued) that then fails, because
nothing is decided, is kept and told as a kept file, so that the answer you
give next finishes it with a rename. With **Write directly to the
destination** there is no such rename, and every file is asked about before
it is written, as before.

A file that somebody removes from the folder after it was listed is not
missed by the list: it counts as there, as it would have a moment after any
look at it. The list is used while its folder is read at the source. Before
that it can wait for the source's turn, which is short while folders are
being read and long while the copy does not keep up; a list that waited more
than thirty seconds is read again first.

A destination folder that cannot be listed (no permission, an error from the
server) is not compared. Its files are asked about one by one, and
`service.log` says which folder it was.

#### Conflicts and their answers

SumaFile can ask about top-level conflicts before copying. Conflicts found
inside a folder or created during a transfer are reported after the pass.
An answer applies to that path. **Do this for all remaining conflicts**
reuses the answer for subsequent conflicts in the same transfer.

* **Replace.** The new file is written to its partial file first. What then
  happens to the existing file depends on **Send files that are replaced to
  the Recycle Bin**:
  * *On, and the drive has a Recycle Bin that keeps files* (a fixed local
    drive whose bin is not turned off). The file's record first says, on
    disk, that the existing file is being recycled, and the task's list of
    folders is flushed. The existing file goes to the Recycle Bin under its
    own name, the service sees that the bin holds it, and the partial file
    is renamed into place. If that rename fails, the existing file is taken
    back out of the bin (that very file, told by when it was recycled and by
    its length, and no older file of the same name the bin may hold) and the
    file is reported as failed. If
    another program put a file under the name in between, that file is left
    alone, and the error says that the earlier file is in the Recycle Bin. A
    file the bin refuses (one larger than the bin may hold, for example) is
    not replaced: the existing file stays, the new one is not given its name,
    and the failure says how to go on: turn off **Send files that are replaced
    to the Recycle Bin** for the task (its **Options** in the Transfers
    window) or in **Settings > Transfers**, and retry. Recycling takes a few
    milliseconds for each replaced file, so replacing tens of thousands of
    files takes minutes longer than with the setting off.
  * *Off, or a drive without a Recycle Bin that keeps files* (a network
    share, a memory stick or card, a drive whose bin is turned off, a letter
    that stands for a folder of another drive). The existing file is renamed
    to
    `.<name>.<process id>.<number>.sumafile-replace-backup`, the partial file
    is renamed into place, and the backup is deleted. The backup's name is
    written to the ownership record before the first rename. If the second
    rename fails, the backup is renamed back and the file is reported as
    failed.

  Whether a drive's bin keeps files is found out once for a drive while the
  file service runs, the first time a file is replaced there: a small file
  named `.sumafile-recycle-check-…tmp` is made in the destination folder,
  sent to the bin and taken out of it again. On a drive where it does not
  arrive in the bin, `service.log` says that the bin keeps no files.

  With the setting on, a Replace frees no space on the drive until the bin
  is emptied: a nearly full drive is full sooner than with the setting off.
  The bin has a size of its own, and when replaced files fill it, Windows
  makes room by removing the files that have been in it longest.

  Replace never puts a file in place of a folder or a folder in place of a
  file: such an item is reported as a conflict, and nothing is deleted or
  recycled to make room.
* **Skip.** The existing file stays and the item is reported as skipped.
* **Keep both.** The new file is written as `name (1).ext`, or with the first
  free number.
* **Replace if the copied file is newer.** A rule, settled for each file when
  it is copied: an existing file is replaced when the incoming file was
  changed later than it by more than two seconds, and skipped otherwise. Two
  seconds either way count as the same time, because FAT keeps a file's time
  in steps of two seconds. An incoming file that has no file of its name at
  the destination is copied.

  FAT also keeps a file's time as the PC's local time. After the clocks
  change (daylight saving) the files on a FAT stick read an hour off, so for
  an hour's worth of changes this rule can take an older file for the newer
  one. For the first sync to a FAT stick after a clock change, use "Replace
  if the files are different" with **Contents, read in full**, or Replace.
* **Replace if the files are different.** A rule as well: an existing file is
  skipped when the two count as the same by the
  [check mode](#check-modes) (the same size and modification time by default,
  the same bytes with **Contents, read in full**), and replaced otherwise, whichever of the two
  is newer. By size and time, two seconds either way count as the same time
  here as well: a copy on a stick keeps its time more coarsely than the
  source, and would otherwise be "different" on every run. With content comparison,
  comparing two large files takes as long as reading both; Pause and Cancel
  reach the comparison.

  A file at the destination that cannot be looked at (its folder cannot be
  read, for example) fails under either rule with the reason, and is not
  replaced: a rule that cannot see a file cannot say that it is the older or
  a different one.

  With **Do this for all remaining conflicts**, either rule answers a whole
  merge: SumaFile then asks nothing more and takes from each pair what the
  rule says. A file the rule replaces is replaced as by Replace, to the
  Recycle Bin where that is on. A file the rule skips is reported as skipped;
  in a move it stays at its source, also when the two files are the same. A
  folder in the place of a file is still a conflict under a rule, and no rule
  is undone by Undo.
* **Undo and Redo.** A merge records the files it added and the folders it
  created. Undo recycles copied files or moves files back to their source
  paths. It removes a newly created directory only while it is empty. Redo
  replays the recorded additions. Undo does not bring a replaced file back;
  with the Recycle Bin setting on, it is in the Recycle Bin.
  Skipping all files in a copy into an existing folder creates no Undo entry
  unless the copy also created a directory. The files go to the service 500 at a
  time. A file that is no longer where the transfer put it counts as undone,
  so an Undo that failed part-way goes on with what is left when it is run
  again. An Undo that fails is shown with **Remove from undo history**, which
  takes that step out so that the earlier ones can be undone.

### Moves

* On the same drive or share, a selected folder whose name is free at the
  destination is moved by one rename, and so is a selected file. Paths that
  begin with different drive letters are on the same drive when the letters
  stand for one volume: a letter given to a folder with `subst` and that
  folder's drive, a mapped drive and its share's path, two letters of one
  volume. What a letter stands for is looked up once a minute. The clean rename lists no descendants and writes no payload. A folder
  whose name is taken is merged (next point), and on the same drive that
  needs no free space. If Windows reports a volume boundary (a drive mounted
  in a folder), the folder is copied, and the free space is checked first. A selected mounted-drive
  reparse point is reported and kept in place. One refusal is not answered by a copy: a file that another
  program holds open (a sharing or lock violation) could not be deleted after
  a copy either, so it is reported as busy, gets its further rounds like any
  busy file, and is not copied.
* In every other case (another drive, or a folder merged into an existing
  one) each file is copied, or on the same drive renamed, on its own, and its
  source is deleted right after that file has its final name. Before deleting,
  the service checks that the source is still the file it copied: same size,
  same times, same file identity, and, with verification enabled, the same content. A
  source that changed is kept, and the file is reported as "Copied but failed
  to delete source".
* When all files are done, the source folders are removed, deepest first. A
  folder that still holds a failed or skipped file stays; a folder that holds
  anything else, such as a file added during the move, stays and is reported.
  Resolving a conflict in a later pass moves the selected file. Its source
  parent can remain empty because that pass processes only the file.
* A same-drive move with Replace, with the Recycle Bin setting on and a bin
  on the drive, writes its own record to disk, sends the existing file to the
  Recycle Bin and renames the source into place. When that rename fails, the
  existing file is taken back out of the bin, as in a copy. Otherwise the
  move renames the existing file to a
  `.sumafile-replace-backup` name, renames the source into place and deletes
  the backup. Before the first rename it writes the destination's own
  ownership record to disk, which costs one flush for each replaced file.
  After a stop between the two renames, recovery puts the existing file back
  under its name and the source stays where it was; after a stop one step
  later, recovery deletes the backup. When the record cannot be written, for
  example on a full drive, no backup name is used at all: the source is
  renamed over the existing file in one step, which Windows does without a
  moment in which the name is empty. Nothing is left for recovery to find
  then. A read-only file is replaced that way too, as the swap replaces it:
  it loses the attribute first, and gets it back when the rename fails.
* A move is not all-or-nothing. After a failure or a cancel, some files are at
  the destination only and the rest are at the source only.

**Protecting the published file.** On Windows a single-writer move to a new
name keeps other writers out through publication, the final flush and deletion
of the source when its original handle can be used on a stable-ID volume.
When a regular file must be reopened, including a Replace, the service locks
the destination and compares its data with the source before deleting the
source. This can add a full read of each file. If a competing writer changed
the published file, the source stays.

### Large files in several streams

A file is copied as several byte ranges at once when all of these hold:

* "Streams per large file" is 2 or more;
* the file is at least "Multi-thread cutoff" in size and at least two buffers
  long;
* source and destination are both on local fixed disks that are not cloud or
  other virtual file systems;
* verification of newly copied content is off;
* its partial file is still empty, or was written in several streams and its
  record says how far each stream got (a try that continues a file written
  in one stream uses one stream).

Each stream has its own buffer, and the number of streams is reduced to what
the copy buffer budget holds. A file of 64 MiB or more notes each stream's
position with its checkpoints, and a try that stops goes on from there; see
[Large files are continued](#large-files-are-continued). A smaller file, and
one that fails before its first checkpoint with bytes in doubt, is emptied,
and the next try starts at the first byte.

### Pre-allocation

With "Pre-allocate disk space" on, a file's size is reserved at the
destination before writing only when the file is larger than one copy buffer
(512 KiB with a network or cloud drive at either end, 4 MiB otherwise, or your
buffer size) and at least 64 KiB. A smaller file is written by a single write,
so reserving its size first would be one extra request per file. A file copied
in several streams is always reserved. The reservation is not a free-space
check: its result is ignored.

### Large files past the Windows cache

"Bypass the Windows cache for large files" is off by default. With it on, a
file of 64 MiB or more that is copied from its first byte is read through
one handle that does not go through the Windows cache and written through
another. Smaller files, and a file whose earlier try is continued, are
copied as ever.

What it is for: a large file that goes through the cache fills memory with
pages nobody reads again, and Windows makes room for them by dropping what
other programs kept there. Past the cache, a copy of 100 GiB leaves memory as
it was. What it is not: a general speed-up. Between two fast drives it can be
faster, and to a slow drive it is often slower, because the cache is what
lets a write return before the drive has taken it. `robocopy /J` is the same
trade. Measure before you leave it on: the benchmark's
`one-large-file-no-cache` case and the "no Windows cache" rows of
`scripts/measure-transfers.ps1` are for this (see
[Measuring a transfer](#measuring-a-transfer)). The benchmark has just
written the file it copies, so the ordinary copy reads it from memory and
the copy past the cache reads it from the drive: compare the "no Windows
cache" row with `robocopy /J`, which reads the same way.

* Such handles take whole sectors only. The file is written in whole
  sectors through the one handle, and what is left of its last sector
  through the ordinary one, so the file is at no time longer than what was
  copied of it.
* A drive that gives no such handle, or refuses the first read or write
  through it (some network and virtual drives), gets the ordinary copy.
  Nothing is reported: the file arrives either way. A drive that takes
  writes and then refuses one (its sectors are larger than 4,096 bytes) has
  the file written again from its first byte, the ordinary way. A read that
  a share cuts short between two sectors ends the try, and the next try goes
  on from what was written, the ordinary way.
* The file is read through a second handle, opened a moment after the one
  whose length and times the copy is checked against. If the file was
  replaced in that moment (an editor saving), it is copied the ordinary way,
  through the first handle.
* With this on, a large file is not copied in several streams, whatever
  "Streams per large file" says: it goes past the cache in one.
* Content verification, the flush before a file gets its name, pre-allocation,
  pause, cancel and the bandwidth limit work as they do for any other file.
* The FTP/SFTP plugin does not use the setting.

### Copies inside a file server

A copy between two folders of a NAS normally brings every byte to this PC
and sends it back: twice across the network, at the speed of the slower leg.
When the source and the destination of a file are on the same file server,
SumaFile asks the server to copy the file's bytes itself (SMB's server-side
copy, which is what Windows' own copy and `robocopy` ask for too). The bytes
then do not leave the server, and a copy over Wi-Fi is as fast as the
server's disks.

* **When.** Both paths are on one server: two folders of one share, two
  shares of one server, or letters mapped to them. The server is told from
  the names (`\\nas\media` and `\\NAS\backup` are one server; a server
  reached once by name and once by its address counts as two, and is copied
  through this PC). A file of less than 64 KiB is copied the ordinary way:
  asking takes as long as copying it.
* **How.** The server is asked for sixteen megabytes at a time, so the
  readout moves, and Pause and Cancel take effect between two requests. The
  bandwidth limit counts those bytes although they do not pass through this
  PC: a limit is a limit on what the task moves.
* **Offload refused.** When the server refuses a try's first request (not supported, access denied, a request it does not know, beyond its limits), this PC copies the file itself from where it stood, through the same partial file: a refusal ends the request, so nothing the server does for it comes later, and what an earlier try kept stays. The refusal is remembered for the source and destination share pair for five minutes; when the pair is asked again, it is with the usual request, as what made it refuse may have had nothing to do with the request's size. A server that rejects multiple ranges is retried with a single range.
* **Unconfirmed writes.** A short reply, a failed connection, or a wrong final length after an offload request invalidates the staging object: the server may still write to it. The client starts again from byte zero in a freshly owned staging file. This fallback does not consume a configured file retry; a partial file that cannot be deleted at once is tried again like any other failure.
* **A server's word is checked by the file's length.** After a server
  reported a complete copy, a file that has not the length of its source is
  written again through this PC, and the task asks no server again. For a
  check of every byte, enable content verification, which does not ask the server at
  all.
* **With verification enabled**, SumaFile hashes the bytes this PC read and the
  bytes the destination holds afterwards. The file is
  copied through this PC as ever.
* **Everything after the bytes is the same.** The file is written under its
  partial name, its times and attributes are set, it is flushed where the
  flush setting says so, and it is renamed into place; conflicts, Undo,
  recovery and the Recycle Bin work as for any other copy. A move between
  two shares of one server copies this way and then removes the source.
* **Turning it off.** "Let a file server copy between its own folders",
  under Engine tuning. It is there in case a server copies wrongly. The
  FTP/SFTP plugin does not use it.

### Write directly to the destination

The option is chosen for one copy task at a time, in its Task transfer
options; a move never writes directly.

With "Write directly to the destination instead of a temporary file" on, a
**new** file is created and written under its final name, and is not hidden.
There is no partial file and no rename. Such a file has an ownership record of
its own beside it, `.<name>.<16 hex digits>.sumafile-partial.state`, which is
forced to disk before the file is written and deleted when the file is
complete. Deleting the record is what marks the file as complete, so
finishing a file needs no free space.

* A new file is visible under its final name while it is being copied.
* The option does not apply to a file that replaces an existing one. With
  Replace the new file is copied under a temporary name and renamed into
  place like any other, so the existing file is there until the new one is
  complete, and a failed or cancelled copy leaves it as it was. The same goes
  for FTP/SFTP downloads with the plugin's own setting.
* An existing destination for which no answer was given is reported as a
  conflict before anything is written. Skip and Keep both work as they do
  without this option.
* If the copy of a new file fails or is cancelled, the service deletes the
  file it was writing. The source is not touched.
* If the service stops while such a file is being written, the half-written
  file stays under its final name with its record, and the next transfer into
  that folder deletes it (see [Recovery](#recovery)).
Folders are created under their final names with or without this option.

## Large files are continued

A retry within a pass checks the reopened source against the identity,
change time, length and modification time of the first handle, where
available. If the source version changed, that attempt stops. When identity
is weak the service compares the retained prefix with the source before
using it.

A file of 64 MiB or more that stops part-way is not copied again from its
first byte. It stays in the destination folder under its temporary name, with
a record of how much of it is on the drive, and the next transfer of the same
file to the same place goes on from there. A file that is whole and only
lacks its name (another program had it open when it was to be renamed) is
kept too, and the next try gives it its name without copying anything.

### Checkpoints

While such a file is copied, SumaFile takes a checkpoint whenever 15 seconds
have passed and 64 MiB were written since the last one. It flushes the file
to the drive and then adds a line to the file's record
(`.<name>.<16 hex digits>.sumafile-partial.state`, beside the partial file)
that says how many bytes are there. The line is written directly after a
flush of every byte it names, and after no other flush, so
what a checkpoint says holds after a power loss as well.

**Flushed little and often.** Windows takes writes into its cache faster than
most drives take them, and a flush waits for everything of the file that the
cache still holds. A file flushed only at its checkpoints would stand still
at each of them while the drive caught up with 15 seconds of writing. So
between two checkpoints the file is flushed whenever a *step* of bytes was
written since its last flush. Only bytes count, never time: a fast source
hands Windows gigabytes within a second. These flushes write no line, and in
a verified copy they leave the fingerprint of the block alone, which runs on
to the next checkpoint. The step follows the drive:

* It begins at 16 MiB, anew for each try of a file.
* A flush of a whole step that took 125 ms or less doubles the step.
* A flush that took more than 250 ms sets the step to what the drive took in
  250 ms by that flush (the bytes flushed × 250 ms ÷ the time taken). It
  never raises the step.
* A flush that took between 125 and 250 ms leaves the step as it is.
* The step is never less than 4 MiB, one copy buffer, and never more than
  256 MiB. On a drive that needs longer than 250 ms for 4 MiB, the step stays
  at 4 MiB and each flush takes longer than that.
* A flush of fewer bytes than a step, such as one a checkpoint asked for,
  does not raise the step; a slow one lowers it all the same.

By this rule a drive that takes 2 GiB a second has a file of 8 GiB flushed 35
times before its end (at 16, 48, 112 and 240 MiB, as the step doubles from 16
to 256 MiB, then every 256 MiB), and a
drive that takes 10 MiB a second has it flushed after the first 16 MiB, which
takes 1.6 seconds, and then every 4 MiB, 0.4 seconds each. A file
[written in several streams](#large-files-in-several-streams) is flushed by
the same steps, counted over what its streams have written together, and no
line is written for those flushes either. A file whose checkpoint line could
not be written is copied on without checkpoints and without these flushes.

Checkpoints and the flushes between them are made whatever "Flush to disk
before finishing each file" says. That setting decides the flush at the end
of a file. With it on, in a move and in a verified copy, the file is flushed
at its end and has its last checkpoint there. With it off, which is the
default, a copy that is not verified is not flushed at its end and has no
checkpoint there: its last checkpoint is the one before. A complete file
that cannot get its name is flushed and kept with the setting off as well,
also when it was copied too fast to have a checkpoint in its middle. A file
written in several streams is flushed and noted as whole at its end whatever
the setting says: it has its full length from its first write, and only its
record knows where it had holes. The benchmark has a case
that measures what checkpoints and the flushes between them cost
(`one-large-file-checkpoints`; see
[Measuring a transfer](#measuring-a-transfer)).

**How long a flush took.** `service.log` can say how long each flush of a
file's data took and how many bytes had been written since the flush before
it. The line names the partial file, or for a moved file its final name:

```
simplefile-service info: Flush of a partial file took 812 ms for 16777216 bytes since the last flush [E:\Backup\.film.mkv.0123456789abcdef.sumafile-partial]
```

| The line begins with | The flush |
| --- | --- |
| Flush of a partial file | A step, a checkpoint, or what a failed try had written before it was given up |
| Flush at the end of a file | The flush of step 4 of [How a file is copied](#how-a-file-is-copied) |
| Flush of a moved file under its name | The flush of step 6. It is of the name, so it always says 0 bytes |
| Flush of a whole file that is kept | A complete file that could not get its name |

A flush that took 250 ms or longer is an `info` line, a shorter one a `debug`
line. The log holds warnings and errors only unless Settings > Diagnostics,
"What the file service writes to its log", says otherwise: "Problems and what
was done" adds the flushes of 250 ms or longer, and "Everything, one line or
more per file" adds every flush. Flushes of alternate data streams and of
records are not logged. This is where to look when a transfer stands still
at intervals: a flush that took seconds says so, and for how many bytes.

### When a file is kept, and when it is deleted

| What happened | The file |
| --- | --- |
| A read failed, or the rename was refused | Kept. What was written is flushed and noted first, so the file goes on at the byte it stopped at |
| A write or a flush failed (a full destination is a failed write), or the checksum did not match | Kept as its last checkpoint has it: what came after that may be wrong and is written again, also what a flush between two checkpoints put on the drive |
| SumaFile was closed, you signed out, Windows restarted | Kept as its last checkpoint has it. Closing does not wait for a flush |
| SumaFile or the PC stopped without warning (a crash, a kill, a power loss) | Kept as its last checkpoint has it |
| A drive dropped out and came back | Goes on from its last checkpoint |
| You pressed **Cancel** | Deleted, as every partial file of a cancelled task is. One that cannot be deleted at that moment, because another program has it open, is no longer a kept file: it is deleted the next time SumaFile comes to its folder |
| A Replace stopped after it had moved the old file aside | Not kept. The old file is put back under its name the next time SumaFile comes to the folder, as after any interrupted Replace, and the new file is copied again |
| The source has another length or modified time than when the file was begun | Deleted, and copied again from its first byte |
| The file is under 64 MiB, or stopped before its first checkpoint | Deleted, as before |

A kept file that nobody continues or deletes is cleaned up 7 days after its
last checkpoint, by the clean-up at the next start or by the next transfer
into its folder. The one exception is the rule that comes before every other:
a partial file that may be the only copy of a moved file is never deleted,
whatever its age.

### How a kept file is found and continued

A kept file is found by its record, not by its name: the record names the
source, its length and modified time, and the destination. A transfer that
copies that source to that destination takes the file over, whichever task
it is:

* the further tries and [rounds](#tries-and-rounds) of the task that kept it;
* **Retry** in the question about failed files, and **Retry** on the task's
  row in the Transfers window;
* **Continue** in the message at the next start;
* the same copy or move started again by hand.

On a resumed move, the service checks the source identity and change stamp recorded by current journals where the filesystem supplies them. It proves reused prefix or range bytes against the current source, or restarts the affected work. Verification can use recorded fingerprints and ends with a whole-content check against the current source before retirement. An ordinary fresh move avoids this extra read on filesystems with stable file identity. Other cases that require reads include the following.

* **"Verify copied contents before finishing" is on.** With every checkpoint the record
  also keeps a fingerprint (BLAKE3) of the bytes copied since the checkpoint
  before, taken from what was read from the source. A file that is continued
  has its kept part read back from the destination and compared with those
  fingerprints; the source is not read again for it. A block that does not
  match is written again, with everything after it. The end check of such a
  file compares each block with its fingerprint in the same way. A move is
  not checked by blocks at its end: the fingerprints are of the source as it
  was when each block was copied, so the whole destination is compared with
  the source as it is now before the source is deleted.
* **The partial file is no longer the recorded one.** A share that
  reconnected, or a sync program that put a copy in the file's place, gives
  the file another identity on its volume. The file is then the transfer's
  by its name alone, and is continued only after its kept part was compared
  with the source, byte for byte. If it differs it is written again.
* **A record from a transfer without checksums is continued with them on.**
  There are no fingerprints to compare with, so the kept part is compared
  with the source.

For a copy that keeps a trusted prefix, the source remains available. A resumed move must prove the retained content before removing its source, including when an edit preserved the size and last-write time.

A file that was copied [in several streams](#large-files-in-several-streams)
has bytes at several places at once. Its checkpoints note how far each stream
got, and a pass that copies in streams again has each stream go on where it
stopped. A pass that does not (the setting is off now, checksums are on, the
partial file changed its identity) goes on in one stream from the file's
first gap and writes again what lay after it.

### In the Transfers window

Each row remembers the record ID and generation of every kept file. Remove,
Cancel and “Delete kept files” compare both under the record lock. Continuing
a file gives its new owner a fresh generation before any write. Removing an
older row cannot discard the newer transfer's progress. The service reports
how many files it deleted, how many had already gone or changed owners,
how many were in use and how many could not be removed.

* A row whose task ended says what it kept, beside how it ended: "Transfer
  failed · 2 files can be continued (3 GB kept)".
* **Retry** on a row is on when the task failed or was stopped, and when it
  finished while files of it are kept. It starts what is left as a new task
  through the queue: the kept files, the files that failed, and the selected
  items that were never started. A task that knows of nothing that is left
  starts over its selection, where files that are at the destination already
  are recognized. A cancelled row has no Retry.
* **Remove** on such a row deletes what its task kept; the button's name says
  so. "Clear completed" leaves rows with kept files in the list.
* The question about failed files marks the files that can be continued, and
  says what each answer does with them: **Retry** goes on where they stopped,
  **Skip** leaves them out of this task and keeps them, **Cancel** ends the
  task and deletes them.
* Closing SumaFile stops its transfers; it does not cancel them. Files with
  checkpoints are kept, and the message at the next start offers each
  transfer that was running to be continued, with everything that was
  selected for it.
* The message at the next start names what transfers kept ("The copy into
  E:\Backup left 2 files that can be continued (3 GB kept). Kept files are
  deleted after 7 days.") and has two buttons: **Continue** and **Delete
  kept files**. See [Continuing an interrupted
  transfer](#continuing-an-interrupted-transfer).

### What is not continued

* Files under 64 MiB. They are copied again, which costs less than keeping
  records for them.
* A file written with ["Write directly to the
  destination"](#write-directly-to-the-destination) on. It has no partial
  file to keep.
* FTP, FTPS and SFTP transfers, which have their own code for the remote
  side, and files that [their file server copies
  itself](#copies-inside-a-file-server).

## What a transfer can leave in a destination folder

| Name | What it is | Normal lifetime |
| --- | --- | --- |
| `.<name>.<16 hex digits>.sumafile-partial` | A file being copied | From the start of the file's copy until it is renamed; deleted when the file fails or the task is cancelled. A file of 64 MiB or more that stops is [kept to be continued](#large-files-are-continued), for 7 days at most |
| `.sumafile-transfer.<16 hex digits>.<number>.sumafile-partial.state` | The ownership record of the files a pass copies into the folder | From the pass's first file in the folder until the pass is done with the folder |
| `.<name>.<16 hex digits>.sumafile-partial.state` | The ownership record of one file: a link, a file written directly to the destination, a file replaced by a same-drive move, an FTP/SFTP download, or a file of 64 MiB or more, whose record also holds its checkpoints | While that file is written or replaced; for a large file that stopped, for as long as it is kept |
| `.<name>.<process id>.<number>.sumafile-replace-backup` | The existing file, moved aside by Replace | Between the two renames of a Replace |

All three names begin with a dot, so SumaFile lists them only when hidden
files are shown. Only the partial file has the Windows Hidden attribute, and
only until it has been written in full. To other programs the record, the
backup and a fully written partial file waiting for its rename are ordinary
visible files.

They outlive their transfer in three cases: the service stopped in the middle
of a file (a crash, a power loss, a killed process); the clean-up after a
failure or a cancel could not delete a partial file because another program
held it open (the service tries five times in about 0.4 seconds); or a file
was published but its own record could not be deleted at that moment. In the
last two the transfer's list of folders stays too, so that the next start
looks there, as after a stop.

After a power loss, a partial file may be left that no record names: its line
had not reached the disk. That can be one file for each file that was being
copied at that moment. A kill between the two steps leaves the same, for one
file. [Recovery](#recovery) at the next start deals with these too.

Outside the destination, a task that did not end leaves its list of folders,
`transfers\<task ID>.open`, in SumaFile's application data folder.

### Recovery

Recovery is the clean-up of what an interrupted transfer left. It runs:

* **when SumaFile starts**, in the folders of every transfer that did not end
  ([Recovery at start](#recovery-at-start));
* at the start of every copy or move, in the destination folder, and then in
  each existing subfolder the transfer is about to write into. A subfolder
  whose [listing](#compared-from-two-listings) shows no record is not
  searched again: the listing has said that there is nothing to recover. A
  Retry runs it in the folder of each retried item, and an FTP/SFTP download
  runs it in its local destination folder.

It does not run when a folder is only opened.

Recovery reads every `.sumafile-partial.state` record in the folder. It acts
only on the files a record names, and only when the file it finds is the very
file that was recorded (same volume and file ID), so a different file under
the same name is never touched. Records written by 1.1.5 and earlier are
recognised as well. It never deletes or changes a source. A
folder's record names a file on each line, and steps 2 and 3 are done for each
of them; a file that has its final name by now needs nothing. For each record
it does the following.

1. It leaves the record and its files alone when the record is locked by a
   running transfer, is larger than 4 MiB, cannot be read, or names files
   outside this folder. A folder's record is also left alone when any of its
   lines is a line of another kind of record, or names anything but a partial
   file. A line that cannot be read at all, which a failed write leaves, is
   skipped, and the other lines are acted on. A record without one complete
   line names nothing; it is deleted once it is a day old, and a new transfer
   of the same file takes it over at once. (Until that was changed, such a
   record made every later transfer of its file fail with "File exists" for a
   day.)
2. If the record names a backup and the backup is still the recorded file: it
   renames the backup back to the original name when that name is free, which
   restores the original; it deletes the backup when that name holds the
   recorded new file, because the Replace had completed. If the name holds any
   other file, it keeps everything. [On FAT and exFAT](#fat-and-exfat) the
   two files are told another way.
3. It deletes the partial file when that is the recorded file. For a
   write-directly record this is the half-written file under its final name,
   unless the record says the file was completed. A folder found under a
   recorded name is never removed.
4. It deletes the record, once every file it names has been dealt with.

**The file of a move is treated differently.** A move deletes its source once
the file has its final name. If the power fails, or the drive is pulled out,
before that rename has reached the disk, the complete file is back under its
partial name and its source is gone: it is the only copy. A move's line in the
record therefore says that it is a move and how long the complete file is.
When recovery finds such a file and the source no longer exists, it never
deletes it. If the file has its full length and is no longer hidden (a partial
file stays hidden until its last byte is written), and its final name is
free, recovery gives it that name and removes the file a Replace had moved
aside. Otherwise it keeps the file and the record. The copy of a hidden file
stays hidden, so a partial file of one is always kept under its partial name.
A file a move wrote directly under its final name is complete at its full
length, whatever its attributes: such a file is written from its first byte
to its last, never in several streams. The same holds for a file
that a move wrote directly under its final name: complete, it is left as it
is. Recovery checks the source against the recorded length and any saved
version information. Before discarding a full-length staged file it compares
the bytes with the source under open handles. If the original cannot be
confirmed, the staged data is preserved even if a new file has the same name,
size and modification time. The same safeguard applies to explicit removal
and expired checkpoints.

**A Replace through the Recycle Bin.** A stop after the existing file went
to the bin, and before the new file had the name, leaves the name empty.
Recovery does with the new file what it does after any stop: it removes a
copy's partial file; it removes a move's partial file too while the source is
still there, and gives a complete file its name when the source is gone; and
it leaves the source of a same-drive move where it is. When the name is still
empty afterwards, it reports the file as being in the Recycle Bin, where it
can be restored under its name. Recovery takes nothing out of the bin itself,
and does not look into it: the report says where the file went, also when
the bin was emptied since.

When a recorded file has been replaced by a different file, recovery keeps
that file and the record, deals with the other files the record names, and
goes on to the next record; what it kept stays until someone removes it. The
file service writes a warning to `service.log` when this happens.

A partial file that no record names is not deleted by the recovery a transfer
runs: its name alone does not prove which transfer owns it.
[Recovery at start](#recovery-at-start) knows which task it is cleaning up
after, and deals with these. A later try of a file that finds the partial file
of its own earlier try (left by a clean-up that failed) takes it over: within
a pass from what the pass remembers, and in a later pass of the same task by
recovering the folder first.

A build of SumaFile from before folder records skips them and leaves what they
name in place; a current build cleans up the next time it writes into the
folder. The records of single files that an earlier build left are recovered
as before.

#### Recovery at start

Once its first folder is shown, SumaFile asks the file service to clean up
after transfers that did not end. The service does it once for as long as it
runs, off the path of everything else: start-up does not wait for it.

A task's list (`transfers\<task ID>.open`) that is still there, and that no
running task holds, belongs to a transfer that did not end: SumaFile crashed
or was killed, the PC lost power, or the task ended and could not remove
something it had made. For each such list the service recovers the task's
destination folder and every folder the list names, as described above, and
then looks there for what no record names:

* A partial file whose name this task made. The name holds a hash of the
  final path and the task's ID, so making the name again proves whose the
  file is; a partial file under another spelling of the folder, or one whose
  name was cut to fit, is nobody's and stays. When the task was a copy the
  file is deleted: a copy never deletes a source. When the task was a move
  it is deleted only when the file it was copied from is still there and
  begins with exactly its bytes. That goes for an empty partial file too:
  the copy of an empty file is complete with nothing in it. Otherwise it may
  be the only copy: it is kept and reported. The source is known from what
  was selected. When the selection exceeds the service's origin budget
  and the source is unknown, recovery keeps a move's partial file.
* An empty record: a folder's record of this task at once; and any file's
  own record in the folder that is empty, at least ten seconds old and held
  by nobody, together with the empty file it stood for. "Write directly"
  makes a file's record before the file, so that file is never created
  before its record: an empty file created before the record beside it was
  there before (beside the record of a same-drive Replace, say) and stays.
  Where the file system keeps no creation times, it stays too.

A list is deleted when all its folders have been dealt with. A folder that
was deleted since counts as dealt with. A folder that cannot be reached now (a
drive that is not plugged in, a share that is offline) keeps the list for the
next start, and the folders below it are not asked about: an offline share
answers each question only after a time-out. So does a folder that is there
and could not be cleaned up. A list older than 30 days is deleted without
looking, and so is one whose first line is not a list's. A line that cannot
be read, as a line a power loss cut short, is passed over and the rest of the
list is read; a list larger than 64 MB is read to its last whole line within
them. A list of a kind of transfer this version does not know is recovered as
a move, the more careful of the two, and a list a later version of SumaFile
wrote is left for that version.

When something was done, or could not be, the message bar says so once: how
many moved files were finished, leftovers removed and originals put back;
the transfers that can be [continued](#continuing-an-interrupted-transfer),
with a Continue button;
the folders that could not be cleaned up (as a warning; `service.log` says
why); the transfers whose folders cannot be reached, by where they went; the
replaced files that are in the Recycle Bin with nothing under their names
(as a warning); and which files were kept because they may be the only copy
(the first three, then a count). A transfer that cannot be finished is named at one start
only: recovery adds a line to its list that says it was, looks again at
every start, and says nothing more until it can do something. The message
is shown in the window that asked even when it shows another folder by then.
`service.log` has the same with every kept file and every unreachable
transfer named. Nothing is shown when there was nothing to say.

#### Continuing an interrupted transfer

A transfer that was cut short (SumaFile was closed while it ran, crashed or
was killed, or the PC lost power) can be continued. When recovery at start
has cleaned up after such a transfer, the message says so ("The copy into
E:\Backup was cut short and can be continued") and has a **Continue** button.

Continue starts the transfer again through the queue, as a new task, for the
selected items whose sources are still there:

* It runs like a [retry](#how-a-retried-item-recognizes-what-is-already-there):
  folders are walked from their top and merged, a file that is already at the
  destination and matches its source by the check mode counts as copied, and a
  missing file is copied. A move removes the source of a file that is already
  there only after it compared the two in full.
* A file that is at the destination and does not match is a conflict, and you
  are asked, as in any transfer. That is also how a file the interrupted
  transfer had replaced, skipped or kept under another name shows up again:
  the answers of the interrupted transfer are not remembered.
* The file that was being copied when the transfer stopped is copied again
  from its first byte, and recovery has removed its partial file. A file of
  64 MiB or more that had a checkpoint is the exception: recovery leaves it,
  and the continued transfer goes on where it stopped.
* The check before a transfer starts is not made: most of what it would
  count is at the destination already.

A transfer that kept large files is named with them: "The copy into E:\Backup
was cut short and can be continued: 1 file goes on where it stopped (1 GB
kept). Kept files are deleted after 7 days." The message then has a second
button, **Delete kept files**. It deletes the kept files and nothing else: a
transfer that was cut short is still offered after it, in a message that
keeps Continue ("The copy into E:\Backup was cut short and can be
continued"), and the file that had been kept is then copied from its first
byte. When only kept files were offered, the message closes.

So is a transfer that ran to its end and kept files (it failed, or you
skipped its failed files, and SumaFile was closed before you pressed Retry):
"The copy into E:\Backup left 2 files that can be continued (3 GB kept)".
Continue starts such a transfer for its kept files only; nothing else of it
is walked or read again.

A transfer is offered once as cut short, at the start at which its folders
were cleaned up. While files of it are kept it is offered again at every
start, for those files, until they were continued, deleted, or 7 days have
passed. A kept file is offered by one transfer only, the last that worked on
it. The button stays with its message: another message that takes the
message bar takes the button with it, and the offer comes back when that
message is closed. It ends when Continue is pressed, or when the offer's own
message is closed. It is not offered when the transfer
ran to its end (it failed, was cancelled, or finished and left something
behind), when it was still waiting in the queue or had not begun its first
file when SumaFile was closed, when the selection exceeded the service's
origin budget, when the action requires fresh review, when none
of its sources is there any more, or while one of its folders cannot be
reached. In each of these cases, starting the same copy
or move again by hand does the same work, with a question for every file
that is there already.

After a power loss, folders a copy reached in its last second can be missing
from its list, and more when the copy then spent long on a single file. The
destination folder is always looked into; what is left in such a subfolder is
recovered by the next transfer into it. Nothing in it is deleted or lost
meanwhile. A move's folders are in the list on disk before a source in them is
deleted.

#### FAT and exFAT

Recovery tells the files a record names by their file IDs. NTFS keeps a file's
ID for the file's life. FAT, FAT32 and exFAT (most USB sticks and memory
cards) give a file a new ID when it is renamed, and a Replace renames two
files: the original to its backup name, and the new file to the final name.
Until this was changed, recovery there knew neither after an interruption: the
original stayed hidden under its backup name, and the final name stayed empty.
Nothing was deleted, and nothing put the file back.

On such a volume the record of a Replace also notes what the two files look
like just before they are renamed:

* The original: its length and its modification time. A file of that length
  and time under the backup name, which is SumaFile's own and is in the
  record, is the original. Two seconds either way count as the same time,
  because FAT keeps times in steps of two seconds.
* The new file: its length. Once the name it came from (its partial name, or
  the source of a same-drive move) is free, a file of that length under the
  final name is the new file, and only then is the original deleted. The
  new file's ID is not looked at there: on these file systems an ID is the
  place of an entry in its folder, which another file can be given later.

A FAT32 volume keeps local time. If the clock's offset changes between the
interruption and the next start (daylight saving time begins or ends, the
time zone is changed), the original is not recognised and stays under its
backup name; recovery at start reports it as kept. On NTFS and every other
file system a record notes nothing more and goes by the ID alone.

### Deleting leftovers by hand

Let recovery try first: start SumaFile again, or copy any file into the folder
with SumaFile and wait for the task to finish. What is still there afterwards
was not claimed by recovery. Then, with hidden files shown and with no
transfer into that folder running or queued (FTP/SFTP downloads included):

* **`.sumafile-partial` files.** One left by a copy is an incomplete copy,
  and deleting it loses nothing, because a copy never changes its source. One
  left by a **move** can be the only copy of the file: the source is deleted
  as soon as the file has its final name, and a power loss or a drive pulled
  out just after that can undo the rename. Before deleting a partial file,
  check that its source still exists. If it does not, and the partial file
  has the size you expect, rename it: remove the leading dot and the
  `.<16 hex digits>.sumafile-partial` ending.
* **`.sumafile-partial.state` records.** Delete a file's own record together
  with its partial file, and a folder's record (its name starts with
  `.sumafile-transfer.`) together with the partial files left in the folder.
  A record whose partial files are gone is harmless; recovery deletes it the
  next time.
* **`.sumafile-replace-backup` files** are original files that a Replace was
  moving aside. Look before deleting. If the file's own name is missing from
  the folder, the backup is the only copy of the original: rename it back by
  removing the leading dot and the
  `.<process id>.<number>.sumafile-replace-backup` ending. If the name is
  present, the backup is the old version and can be deleted once the new file
  has been checked. Run a transfer into the folder first: recovery restores
  or deletes every backup that still has its record.
* **`transfers\<task ID>.open` files** in SumaFile's application data folder
  are the lists of transfers that did not end. Deleting one loses nothing in
  any destination; SumaFile then no longer looks into that task's folders at
  its start.

The [changelog](CHANGELOG.md) entry for 1.1.4 describes copies that failed in
earlier versions with "The parameter is incorrect" and left their partial
files behind. Treat those the same way: run a transfer into the folder, then
delete by hand what is still there.

## Pause and resume

Each row of the Transfers window has a **Pause** button beside Cancel. It is
enabled for a copy or a move of the file service once the task has reported
its first progress; rows of a plugin or an archive job cannot be paused, and
neither can a task that is still queued.

**Pause** stops the task where it is:

* No further file is started, and no further folder of the selection is read.
* A file in the middle of being copied stops before its next buffer (at most
  one buffer of each file in flight is still written, and three more may have
  been read ahead). Its partial file and its record stay, open, exactly as
  they are; nothing is flushed, renamed or deleted because of the pause.
* A file whose copy is being verified stops before its next read
  (1 MiB).
* A file that was waiting for a retry stays waiting.

The row then says **Paused**, shows no speed and no time remaining, and its
button reads **Resume**. A paused task keeps its row and its place in the
list, but not its place among the tasks that run: the next queued task
starts. A task that waits because its destination overlaps the paused task's
goes on waiting.

**Resume** lets the task go on from the same byte. It never waits for a free
place, so for a while one more task can run than the queue starts on its own;
the queue starts the next one only when it is back under its number. The time
a task was paused is left out of its speed, of its time remaining, and of the
measurements the automatic modes tune by.

**Cancel** works on a paused task as on a running one, without resuming it
first. Closing SumaFile releases the live operation and its handles.
**Unfinished transfers** retains the local queue, including paused tasks
and jobs that had yet to start. Review the original paths and choose
**Resume selected** to schedule a fresh pass. No entry runs automatically.
Only [large files with a checkpoint](#large-files-are-continued) can resume
partway through a file. Existing destinations are checked again.

The app stores each job under `transfer-queue` in its local data directory.
A window holds an exclusive lease while it owns a job. **Forget** removes
the saved entry and leaves files on both sides alone. A distinct service
record supports [continuing an interrupted transfer](#continuing-an-interrupted-transfer).
Sync, workflow and Undo actions require a fresh review after a restart.

A pause is seen between buffers. A read or write that is blocked inside a
driver (a cloud mount fetching a file, a stalled share) is not interrupted;
the task stops when that call returns. Files stay open while a task is
paused: another program cannot delete or rename a source file that is in the
middle of being copied, and a drive cannot be removed safely, until the task
is resumed or cancelled.

## When the final file is uncertain

A write or rename can finish on the server just as a connection breaks.
If SumaFile cannot confirm what happened, or loses the service reply during
a copy or move, the transfer stops with **Needs review**. Keep the original
files, partial files and recovery records. **Retry**, **Remove**, **Forget**
and clearing completed tasks cannot resolve this hold.

After an uncertain publication, the service allows up to five seconds
for outstanding writes to settle before warning the app. Windows can
take longer to finish an operation already in progress. The service
retains its locks during that time. Wait for those operations to finish
before reviewing the destination. A late success cannot clear the hold.

1. Check that the correct drive or share is available and stable. Choose
   **Review** on the transfer, or open **Unfinished transfers**, select the
   job and choose **Review hold**. Inspect both paths, especially for moves.
2. Optionally choose **Compare file contents**. Only this button starts a
   read-only check. It compares the requested names one pair at a time by
   size and SHA-256, reading the file contents when the sizes agree. This
   can read a large amount of data over the network. **Stop checking** takes
   effect after the current read returns. Repeated read errors stop the check.
3. Review the counts and examples. A missing folder counts once. Links,
   offline placeholders and sources that have already moved need manual
   review. Check extra files, renamed copies such as **Keep both**, metadata
   and alternate streams separately. Even a complete match never triggers
   a write, deletion or restart.
4. **Keep on hold** leaves the job for later. **I checked both folders**
   allows new writes once the service confirms the hold has not changed.
   This leaves the files in place. To run the saved selection again,
   choose **Resume selected** separately. For a move, remember that a
   successful transfer can remove its source.

Sync checks both sides for holds before starting. An uncertain copy stops
the plan before it publishes staged replacements or starts another batch.
The saved **Sync** entry lists the affected batch for review only. Releasing
it removes that entry. Compare the pair again to make a new plan. If the
service still reports a hold but there is no saved list, the Sync row offers
manual review of the affected destination.

The Remote plugin stops an uncertain FTP, FTPS or SFTP batch and disables
retry. Check both ends. A download can leave a hold on its local destination
without a saved job. Open **Transfers → Unfinished… → Review destination…**
and choose the exact original folder. Use the same drive letter or share
path. This also works when a local job lost its queue entry. If a saved
job is available there, review its row instead. Uploads require checking
the server separately. Start a new transfer for any missing files.

## A drive that drops out

Drive waiting applies when it is safe to retry. An uncertain final file
requires the review above even after the drive comes back.

When a file fails, the service looks at the two drives the file is on: the
root of its source and of its destination (`E:\`, `\\nas\media\`). If one of
them no longer answers (a stick or an external disk pulled out, a share that
went offline, a card reader emptied), the file is not failed and no try is
used up. The task waits for the drive:

* The row says **Waiting for drive**, and names it: "Waiting for E:\ to come
  back". It shows no speed and no time remaining, and the wait is left out of
  both afterwards, and out of what the automatic modes measure.
* No further file is started. The task keeps its place among the running
  tasks; it can be paused, and Cancel ends it at once. On a network share
  that is offline, "at once" is the time Windows takes to say that the share
  does not answer, which can be many seconds.
* The service looks at the drive every two seconds, for as long as it takes.
  There is no time limit.
* When the drive answers again, each file that was being copied is copied
  again from its first byte: its partial file is removed first, because what
  the drive held of it when it dropped out cannot be trusted. A file of
  64 MiB or more goes on from its last checkpoint, which was flushed to the
  drive before it dropped out. Files that already had their final names are
  not copied again.

**Another drive under the same name.** When the task starts, the service
notes the volume serial number of each drive it uses. If a drive comes back
with another serial number (a different stick in the same socket, a different
disk under the same letter), nothing more is written to it. The task stops as
a full destination stops it: each file it was at fails with "The drive at E:\
was replaced by another drive; nothing more is written to it", the items
that were not finished are left for **Retry**, and Retry starts a new pass
that takes the drive that is there as it is. A drive that gives no serial
number is taken for the one that left.

The serial number is compared whenever a file fails, before the file is tried
again, and every two seconds while the task runs. So a stick that is swapped
while files are being written gets none of them. A swap that fails no file
at all (between two files, with nothing open on the stick) is noticed within
two seconds; files that were begun in between are on the other stick.

What the first drive held of the interrupted files stays on it: partial files
and their records, which [recovery](#recovery) removes the next time SumaFile
starts with that drive attached, or when something is copied into those
folders.

**Limits.** Only the copy of a file waits. A folder of the selection that
cannot be read because its drive is gone fails as before, with its files, and
Retry offers them. A file that had its final name when the drive dropped out
(a move whose source was still to be deleted) fails with the error the system
gave. A link, and a file written directly to its destination, fail as before.
A share that reconnects by itself within the time Windows waits for it is not
noticed at all: the copy just goes on.

## Cancel

Cancel on a queued task ends it at once; nothing has been written. Cancel on
a running task shows **Cancelling** until the service has stopped every worker
and finished its clean-up, and only then **Cancelled**.

* Files in the middle of being copied are abandoned. Their partial files and
  records are deleted; with write-directly on, the half-written files
  themselves are deleted. So are the large files the task had [kept to be
  continued](#large-files-are-continued): after a cancel nothing of the task
  is left under a temporary name.
* Files that already have their final names stay at the destination. So do
  the folders created so far, which can be empty or incomplete.
* A cancelled copy does not touch its sources. In a move, every file that got
  its final name before the cancel has already lost its source (or was
  renamed), so it exists at the destination only. Source folders are not
  removed.
* Files that had not started are left alone.

Cancel is seen between reads and writes and during every retry wait. A read or
write that is blocked inside a driver (a cloud mount fetching a file, a
stalled share) is not interrupted; the cancel takes effect when that call
returns.

## Failures and retries

A file that fails does not stop the task. The other files continue, and each
failure is collected with its exact source and destination. A folder that
cannot be read while the task scans the selection stops the pass; the files
already found and not yet copied, or waiting for another round, are reported
as failed with that error, so that Retry offers them.

### Which errors are retried

| Kind | Errors | What happens |
| --- | --- | --- |
| Transient | Timeouts; interrupted and would-block calls; connection reset or aborted; not connected; broken pipe; Windows errors 21 (device not ready), 54 (network busy), 64 (network name no longer available), 121 (semaphore timeout), 170 (resource in use), 995 (I/O aborted), 1117 (I/O device error), 1231 (network unreachable), 1450 and 1453 (insufficient system resources or quota); a checksum mismatch while copied contents are verified | Tried again, up to "Retry a failing file up to" |
| Busy | Windows errors 32 (sharing violation) and 33 (lock violation): another program holds the file | 3 tries while copying; the full number of tries for the rename that gives the file its final name |
| Conflict | The destination exists, or exists as a different type | Not tried again; you are asked |
| Permanent | Everything else, including access denied, file not found, invalid data, a file too large for the destination's file system, and a source that changed or shrank during the copy | Not tried again |
| Full destination | Windows errors 39 and 112 (the disk is full) and 1295 (a quota is used up) on a write | Not tried again, and the task stops; see [The check before a transfer starts](#the-check-before-a-transfer-starts) |

### Tries and rounds

There are two levels, with separate limits.

**Tries within a round.** After a transient or busy error the file waits and
is tried again. The waits are the "Wait before retrying" value times 1, 2, 4,
8 and then 16 for every later wait, each at most 60 seconds. With the defaults
(10 tries, 1 second) one round waits at most 95 seconds in total. What a new
try does with the partial file depends on what failed. After an error on the
source's side, such as a failed read, it continues the partial file from its
current length; bytes already written are not copied again. After a failed
write or flush, or a checksum mismatch, the bytes in the partial file may be
wrong, so the new try empties the file and copies it again from its first
byte. A file of 64 MiB or more goes back to its last checkpoint instead:
what that checkpoint names is kept. Before each new try the source is
checked, and if its size
or modified time has changed the file fails for good ("Source changed before
retry"). While a file waits, the Details line shows "Retrying failed I/O" with
the failing step, the path and the error, and the other files keep running. A
transient error (not a busy file) also makes the automatic modes halve the
number of files; see [How the scheduler decides](#how-the-scheduler-decides).

The rename that gives a fully written file its final name counts its tries
separately, and for it a busy file gets the full number of tries, so that a
file held open by a virus scanner or an indexer is waited out instead of the
finished copy being thrown away.

**Rounds.** When a file has used up its tries and the last error was
transient or busy, the partial file is deleted and the file is set aside. It
is queued again when every other file has finished or failed, and is then
copied again from its first byte; only the progress readout carries over. A
file of 64 MiB or more is kept instead, and its next round goes on where it
stopped. For a complete file whose rename was refused, a round is then a
rename, not a copy.
"Retry rounds for the whole task" is the number of rounds each file gets, the
first included: with the defaults a file is tried up to 3 × 10 times before it
is reported. A permanent error or a conflict ends the file at once, in any
round.

An error that follows earlier ones is reported with the first: "*first
error*; after *n* attempts, last failure: *last error*".

### The retry prompt

When a pass ends with failures that are not conflicts, a dialog titled "*n*
items could not be copied" (or "moved") lists up to six of them with a plain
reason; the raw error is in each row's tooltip. It offers:

* **Retry.** Exactly the failed items go through a new pass, each to its
  original destination.
* **Skip.** The failed items are left as they are and counted as skipped.
* **Cancel.** The task ends as cancelled. What was copied stays.

A failed file that was [kept to be continued](#large-files-are-continued) is
marked "(can be continued)", and a line says how many there are and how much
of them is on the drive. Retry goes on where they stopped. Skip leaves them
out of this task and keeps them: the task's row then offers Retry for them.
Cancel deletes them.

After a task that a full destination stopped, the dialog also says how many
selected items were not copied. Retry goes on with those and with the failed
file. Skip ends the task as failed with that message: the items that were not
reached are not copied without the file that did not fit.

Conflicts are asked one file at a time, as described under
[When the destination exists](#when-the-destination-exists), and the answered
files go through the same new pass.

Each item of the new pass stands alone. One that cannot be started, for
example because its source is gone by now, fails by itself and the others are
transferred.

Two items of one pass can have the same destination: two files of one name
taken from different folders. Only the first of them can be answered with
Replace. A second Replace would replace what the first had just put there,
and in a move that file would be gone from both places; the service refuses
it as a conflict ("multiple sources would replace the same destination"),
which can be answered with Keep both or Skip. Two such items answered with
Keep both each get a name of their own.

### How a retried item recognizes what is already there

A retried item is a file or a whole folder. A folder is walked again from its
top. When you choose **Retry** after an error, the engine first looks at the destination: when a file is
already there and matches the source by the [check mode](#check-modes), it
counts as copied and is not copied again. A missing file is copied. A file
that is there but does not match is a conflict, and you are asked.

A retried move deletes the source of a file that counts as copied, so there
the two files must be identical, read in full, whatever the check mode is.

### Where failures are recorded

`%LOCALAPPDATA%\SumaFile\operations.jsonl` gets one line when a pass starts
and one when it completes, is cancelled or fails. The line that ends a pass
has its duration (`duration_ms`), the bytes and files done and in all as the
last progress report had them (`bytes`, `total_bytes`, `files`,
`total_files`), and the number of selected items transferred and skipped
(`items`, `skipped`). The line of a failed pass also has the message of the
first failure (`error`), the number of items that failed (`failure_count`)
and the first 200 of them with source, destination, kind and message
(`failures`). When the file reaches 4 MiB it is renamed to
`operations.jsonl.1`, replacing the one kept before, and a new one is begun.

`%LOCALAPPDATA%\SumaFile\service.log` gets the warnings and errors of the
file service, each with its time: every retried try with its reason, a
record that recovery kept and why, a file whose times or attributes could
not be set, and a clean-up that failed. It is kept to 1 MiB in the same way.
Set to write more than problems (Settings > Diagnostics), it also says how
long the flushes of a file took; see [Checkpoints](#checkpoints).
When the rename that gives a file its final name fails and the partial file
cannot be removed either, the file's failure says both.

## Check modes

The comparison for an existing destination and verification of a newly written file are independent.

| Comparison | Stored as | An existing destination qualifies when |
| --- | --- | --- |
| Size and modification time | `size_and_mod_time` | size and modification time match within the supported tolerance |
| Size only | `size_only` | the sizes match |
| Contents, read in full | `ignore_times` | the primary contents match after reading both files |

In legacy settings, `checksum` enabled both content comparison and verification. Legacy `ignore_times` selected content comparison alone. Version 2 records the verification choice separately.

**What the choice decides.**

* When you retry a failed item, a destination file that
  counts as already copied is left as it is and reported as done. With "Size
  only", a different file of the same size counts. "Contents, read in full"
  compares the two files. A move compares
  content in every mode, because it deletes the source afterwards. An explicit
  Replace or Keep both choice always performs the requested action, even for
  two matching files.
* With **Verify copied contents before finishing** enabled, a BLAKE3 hash of
  the bytes read from the source is computed. (Before 1.2.0 the hash was
  SHA-256, which takes about twice the processor time for each byte, and more
  on a processor without SHA instructions. No hash is stored, so files
  verified by an older version need nothing.) After the last write the partial
  file is flushed to disk, whatever the flush setting says, then read back and
  hashed. The read-back asks the drive, not the Windows cache: the file is
  opened without buffering, so that what is hashed is what the drive returns.
  On a network share that means what the server returns: a NAS has a cache of
  its own, which this PC cannot bypass.
  Where a file cannot be opened or read that way (some network and virtual
  drives), it is read through the cache as before, and `service.log` says so
  once for the task's first such file. A difference fails the try as a
  transient error, and the next try
  copies the file again from its first byte. In a move, the source is read
  once more and must still have that hash before it is deleted. Verification turns
  copying in several streams off. The extra reads and the flush cost time,
  most of all on slow or cloud storage. The hash itself is not to hold a copy
  up: a piece of 128 KiB or more is hashed on several cores, at most four,
  and one core is always left to everything else. On one core the hash is
  slower than a fast SSD reads; on several it is not. The benchmark's
  `one-large-file-checksum` case measures a verified copy between two drives
  (see [Measuring a transfer](#measuring-a-transfer)).

**In a first pass.** A copy leaves a file that counts as already copied as it
is and asks nothing about it, so a folder copied again copies what is new and
asks about what changed (see
[When the destination exists](#when-the-destination-exists)). With "Size and
modification time" and "Size only" that is read from the
[two folders' listings](#compared-from-two-listings), without a request for
any file. With "Contents, read in full" both files are read in
full, each time. A file that differs is a conflict, answered with Replace,
Skip, Keep both or a rule; the rule **Replace if the files are different**
uses this setting to tell two files apart. A move asks about every file that
is there, whatever the setting.

## Progress readout

A row shows bytes done of total bytes, a percentage, the speed, the time
remaining and the name of a file in progress. While several files are copied
at once the line names one of them and counts the rest: "Movie A.mkv and 7
more files".

Details lists every file being copied (up to 32) under the folder it comes
from, with its own bytes ("120 MB / 400 MB"), or "Saving to disk" while the
file waits for a flush (see below). Folders and names are in alphabetical order, and the
destination is not repeated there; it is in the row's heading. Every line is
one row high. A folder path too long for its line keeps its root and its last
folders (`D:\…\Season 2\Extras\`), and a name too long keeps its start and
its end with the extension (`IMG_2025011…6789.jpg`). Hover over a
line for the whole path. Right-click it or focus it and press **Enter** to
open **Copy path**. **Ctrl+C** copies the full path of the focused line directly.

* **Total** is the size of the selected files plus every file found so far
  inside the selected folders. It grows while folders are still being scanned,
  so the percentage can fall while bytes done rises.
* **Bytes done** is the full size of every finished file, plus the bytes
  written so far for files in progress, plus the bytes that had been written
  for files that then failed for good. A file that fails after its last byte
  stays counted, so the last update of a failed pass counts what was written.
* A file renamed by a same-drive move, a skipped file and a file recognized as
  already copied count with their full size; a folder moved by one rename adds
  no bytes. These bytes count toward the percentage, not toward the speed.
* The line of one file never goes down. A file set aside for another round
  keeps the bytes it had reached, in its line and in the task's bytes done;
  the new round copies it from the first byte, and its line moves again once
  the new copy passes that point. A file's line moves at least every half
  second while its bytes are written.
* While the task's last file is in its last steps (flush, verification,
  rename), and while the times of the folders it created are set afterwards,
  the row reads "Finishing" in place of the percentage and the speed, until
  the task ends or another file starts. A file finishing while others are
  still being copied, or waiting for another round, does not change what the
  row shows.
* The speed is the bytes written in the last 8 seconds over that time, and
  while a measurement is younger than that, the bytes since it began over
  the time since then. A file copied again in a later round counts again, a
  skipped or renamed file not at all. The speed is worked out each time the
  count of bytes written changes and kept until the next change, so bytes
  that come in steps seconds apart read as one steady speed. It is rounded
  to a whole byte a second. A measurement gives a speed once it has one
  second of bytes; until then the row reads "Calculating speed" and, in place
  of the time remaining, "Estimating time".
* A pause in the writing that is shorter than a stall is part of the time
  measured. The speed stays as it is while nothing moves, and the next bytes
  are averaged over the 8 seconds with the pause in them: 100 MB/s with a
  pause of 2 seconds reads 75 MB/s right after the pause and 100 MB/s again
  8 seconds later.
* A stall: when nothing has been written for three seconds, or for two and a
  half of the usual gaps between writes when they come further apart (a slow
  share writes a buffer every few seconds), the row reads "Calculating speed"
  and "Estimating time", and the first bytes after that start a new
  measurement. Time in which a file in progress waits for a flush does not
  count toward the three seconds, which run in full once no file waits for
  one. Three seconds or more in which the Transfers window got no update at
  all are a stall as well, and a count of bytes that goes down, or a clock
  that was set back, also starts a new measurement.
* The file service says of every file in progress whether it is waiting for
  a flush to the drive at this moment: a step or a checkpoint of a
  [large file](#checkpoints), the flush at the end of a file, a move's flush
  under the final name. Bytes that wait for the drive are no stall. When
  every file in progress waits for a flush and no byte has been written for
  one second (or for two and a half of the usual gaps between writes, when
  that is longer), the row reads "Saving to disk" in place of the speed: "50
  MB of 1000 MB · Saving to disk · 1m 35s remaining". The time remaining
  stays as it was last shown, or reads "Estimating time" when no pace was
  measured yet. When only some of the files wait for a flush and nothing is
  written, the row keeps its last speed and time remaining for as long as
  that lasts.
* In Details, a file's line reads "Saving to disk" in place of its bytes
  once the file has waited for a flush, its bytes unchanged, for one second.
  The bytes return as soon as they move or the flush ends. A file with no
  bytes still reads "Finishing", and a new line "Starting".
* The second before "Saving to disk" is there because a large file is flushed
  a step at a time while it is written. On a drive slower than its source it
  waits for a flush at most updates while its bytes still move several times
  a second, and without the second the row and the line would say little
  else. So a flush shorter than about a second is never named; the speed is
  held through it. On a drive so slow that every step takes seconds, the row
  shows one steady speed, as for any file whose bytes come in steps, and the
  file's line alternates between its bytes and "Saving to disk".
* Not said to be saving: a file written in several streams, whose streams
  write on while it is flushed, the flushes of alternate data streams, and
  the flush of a retried move that found its copy already complete. What the
  window shows follows the file service by up to about 0.4 seconds.
* The time remaining is the bytes left over the pace at which the bytes done
  grow, skipped and renamed files included: in a merge that skips most files
  it is not the bytes left over the speed.
* The row names the file just done between two files, also one skipped or
  renamed, and Details keeps its line until the next one starts. When no file
  has been in flight for half a second (a slow folder scan), Details is
  emptied.
* After Retry or a conflict answer, the readout carries the earlier passes'
  bytes and files over: the percentage goes on from where it was, and the
  speed from the bytes written so far.

## How the scheduler decides

### Storage and connection limits

SumaFile checks both ends of a transfer, including every selected source
and the destinations in a targeted retry. On Windows it looks for mount
points, volume identities, shared physical disks, bus and media types,
cloud placeholders, mapped drives, network interfaces and connection cost.
Automatic tuning uses information already available on the PC. It never
writes a speed test to a destination.

Two shares can use the same server. Two volumes can use the same disk.
A confirmed network share tells SumaFile little about the disks inside a
NAS. If Windows cannot identify an endpoint within the time budget,
SumaFile starts cautiously. These hints govern scheduling only. A move
still requires file identity and completion checks before removing its source.

For a mixed selection, SumaFile groups files by their selected source.
It lets active writes finish before switching groups, starts the new group
with its own limits and keeps the shared scanners at the cautious setting.

The following limits apply across the small and large file lanes together.
The first applicable row wins. Lower policy, buffer and route limits still
apply. The scanner column is the maximum number of folders read at once
on **each** side.

| Route | Initial files at most | Maximum files | Scanners |
| --- | ---: | ---: | ---: |
| Same rotating disk or optical drive | 1 | 1 | 1 |
| Metered or cellular connection | 1 | 2 | 1 |
| Same server, including different shares | 1 | 2 | 1 |
| Cloud files or rotating storage | 1 | 2 | 1 |
| Confirmed local virtual storage paired with virtual or solid-state storage | 6 | 8 | 6 |
| Unidentified media | 1 | 2 | 1 |
| Wi-Fi or tunnel | 1 | 4 | 2 |
| Other network with uncertain capacity | 1 | 3 | 1 |
| Recognized unmetered wired network | 2 | 8 | 3 |
| Other constrained storage, including USB and virtual drives | 1 | 4 | 2 |
| Same local storage | 2 | 8 | 3 |
| Independent solid-state storage | 8 | 32 | 32 |

For example, a copy between two folders on the same NAS begins with
**one active file**. After two stable measurement windows, the service
can try a second worker. Small-file transfers are judged by completed
files per second and bulk transfers by bytes per second. A trial must
improve throughput by more than 3% without a sharp increase in latency.
The service also tracks 95th-percentile read, write, creation, rename,
flush and cleanup times. A retry, high latency or low system memory
reduces the amount of work admitted. Details shows the reason.

The service periodically checks the route again. A lost storage identity
reduces concurrency. A different confirmed volume stops the transfer.
A changed connection starts cautiously under the new limits. See
[When the final file is uncertain](#when-the-final-file-is-uncertain)
before restarting a transfer that lost its connection during publication.

### Concurrent jobs and overrides

The file service and the Remote plugin on this PC coordinate through
per-user file locks. A job reserves all the storage and network resources
it needs together. A busy server normally admits one job. Other resources
can admit up to two. SumaFile releases the locks on exit, including after
a crash. Buffer allocations and configured bandwidth limits also share a
budget across participating processes. Other PCs and other applications
are outside this budget.

Custom mode uses the chosen concurrency instead of the automatic table.
Resource reservations, explicit route caps, system memory protection and
file safety checks still apply. See [Inspecting and calibrating transfer
routes](development/TRANSFER_CALIBRATION.md) for passive inspection, optional tests
in empty scratch folders and the format of `transfer-routes.json`.

### Lane tuning within the route limits

The controller for Automatic, Conservative and Maximum throughput proposes
a starting point using the slower drive, the mode and the size of the
files. A small batch has at least 16 files averaging 256 KiB or less.
The values below are proposals before the storage and connection limits
above are applied.

| Slower end of the route | Conservative | Automatic | Maximum throughput |
| --- | --- | --- | --- |
| Hard disk (reports a seek penalty) | 1 | 1 large, 2 small | 2 |
| Optical disc | 1 | 1 | 1 |
| Removable drive (USB stick, card) | 1 | 2 | 4 |
| Network share or mapped drive | 2 | 3 large, 8 small | 6 large, 12 small |
| Solid-state drive on both ends | 2 | 6 large, 16 small | 8 large, 24 small |
| Not identified (cloud mount, RAM disk, a disk whose driver does not say) | 2 | 4 large, 12 small | 8 large, 16 small |

With two lanes (below), the "small" numbers for network and unidentified
routes apply only when lanes are off; the small-file lane has its own starting
point on those routes. The batch is judged from the files found when copying
starts, 64 at most.

A hard disk on either end sets the pace, because parallel files make its head
seek. Windows is asked whether each fixed disk has a seek
penalty. A disk that does not answer counts as not identified. A remembered
setting for the route still wins over this table, and your file ceiling and
buffer budget still cap it.

**It reads speed in short windows.** A measuring window closes after at least
one second once enough data has moved (eight buffers, and at least 16 MiB for
ordinary files), or after two seconds. Three windows that agree make a
reading, so a steady transfer reaches its first decision after three to six
seconds, and a test of more files takes one window longer. The noisier the
windows, the more of them a reading needs (up to twelve); a transfer too
erratic to average is left alone, and a test that cannot be read within 24
windows is undone. On a link too slow to fill a window, the window stretches
to five seconds. A window counts only when the lane was full for at least 85%
of it, and a window in which no bytes moved is ignored: an empty queue or a
long wait is not evidence for fewer files.

**It tests more files, then fewer.** A step up adds half the current number,
at least one. It is kept when throughput rises by at least 8%, or by more when
the readings are noisy. After a step up that did not pay, the setting is held
for four readings, and each further failed step doubles that hold (8, 16, 32,
up to 64 readings). The scheduler then tests half the number once and keeps
the lower number when it reaches at least 95% of the best speed.

**Small and large files get a lane each.** Files under 1 MiB and files of
1 MiB or more are queued separately and run side by side, each lane with its
own number of simultaneous files that adapts on its own. Together they never
exceed your file ceiling; the buffer budget and the bandwidth limit are
shared. When only one file can run, the oldest eligible item goes first.
With room for both lanes, each can run at least one file. An idle lane
gives its share to the other. Only one lane tests a new setting at a time. With both
lanes active the Details line shows, for example, "4 large + 12 small". Lanes
are off, and all files share one queue, when the mode is Custom or when you
choose a transfer order (by size or by name).

**The small-file lane counts files, not bytes.** For files under 1 MiB the
time goes into opening, creating and renaming each file (and, on a cloud
drive, fetching it), not into its bytes, and bytes per second swings with the
file sizes. So this lane is judged on completed files per second. Its window
closes after at least one second once 32 files have finished, or after two
seconds (stretching to five when files finish slowly). The large-file lane
and single-queue transfers read bytes per second.

Where a network share or an unidentified drive (a cloud mount, for example) is
at either end and no hard disk, removable drive or optical disc is involved,
that per-file wait happens off your machine, so the small-file lane leans
towards more files at once:

* It starts with 16 files in Automatic and 24 in Maximum throughput (2 in
  Conservative), instead of the table's 8 and 12 for a network share or 12 and
  16 for an unidentified drive. Each file in this lane holds one small buffer.
* It tries more files first. It tests fewer only after a step up measurably
  lowered files per second (by 5% or more), not merely because the step did
  not help, and write latency does not overrule files per second here.
* While "Most files at once in automatic modes" is still the default of 16,
  this lane alone may grow to 32, within the buffer budget; the two lanes
  together then stay within 32 and large files within 16. Any other value
  is treated as your choice and is the ceiling for both lanes together;
  Conservative keeps its limit of four and Custom its file limit. SumaFile
  cannot tell an untouched 16 from a deliberately chosen 16: to hold small
  files to fewer than 32 on such a route, set the ceiling to another number
  (15, for instance).

On every other route (solid-state drives on both ends, or a hard disk,
removable drive or optical disc at either end) the small-file lane keeps the
starting points in the table above and tests fewer files after any
unsuccessful step up.

**An I/O retry halves the lane at once.** A file's first retry is what counts:
its later retries are about that file. The first file to retry halves the lane,
and the lane halves again each time the number of files that have retried in
the same bout doubles (2, 4, 8...). One file retried again and again halves it
once; a provider that starts throttling many files brings it down fast. A bout
ends when no retry has come for longer than a file waits between two tries
(16 times "Wait before retrying", and a window more), or when its hold has run
out. The setting is held for four readings; each later bout in the same
transfer doubles that hold (8, 16, up to 64 readings), so a throttling provider
is not pushed again straight away. This applies to both lanes. A busy file (a sharing
or lock violation) is not counted as a retry here.

**It watches write latency as an early warning.** Each write of 64 KiB or more
is timed. When the typical (median) write in a lane takes at least twice as
long as that lane's own baseline for three windows in a row, a running test of
more files is ended and the previous setting kept ("Write latency rose;
keeping the previous setting"). At a settled setting the scheduler holds
("Write latency rose; holding") and next checks whether fewer files are as
fast. Latency alone never reduces the number of files, and one slow write
(an antivirus scan, a cloud file being downloaded) does not move the median.

The limits protect resources; they do not promise the best possible speed. A
short task can finish before there is enough evidence to change anything.

On a mounted cloud drive SumaFile reads and writes through the mount. A file
is done for SumaFile when the mount has accepted it. The cloud client's cache
and its uploads are its own; SumaFile neither sees nor controls them, and the
speed it measures is the speed of the mount.

### The folders read at once

Reading folders is work of its own, with a limit of its own at each end of
the transfer. A listing of a source folder takes one of the source's turns.
Making a destination folder ready (creating it, or
[listing it](#compared-from-two-listings) and, when the listing shows a
record, searching it for what an interrupted transfer left) is one visit,
and takes one of the destination's turns. A scanner thread reads one folder at one side at a
time, so a pass has as many scanner threads as both sides may read together,
32 at most. The selected folders are made ready by the scanners like every
other folder, several at a time. (Before 1.2.0 one number of threads did
both ends in turn, and the selected folders were made ready one after
another before the scan began: 300 selected folders on a share were 300
visits in a row.)

In Custom, both sides read **Folder scanners** folders at once, or the
number set under **Folder scanners at the source** and **at the
destination**. Nothing is measured.

In the automatic modes each side is tuned by itself, by the rules the small
files are tuned by:

* **What is measured.** The entries a side lists in a second, in the same
  windows as the files. A window counts when every folder the side may read
  at once was being read for 85% of it. A source listing that waits for the
  copy to take the files it found reads nothing, and is not counted as
  reading: the source is then not what holds the transfer.
* **Where a side starts.** At **Folder scanners** (8), Conservative at 2. A
  number remembered for the side's drive wins, and is measured again.
* **How far it goes.** While Folder scanners is 8, a side steps up (8, 12,
  18, 27, 32) for as long as each step lists more, and keeps the last that
  did. A value you chose is the most either side reads. Conservative stays
  within four.
* **When it steps back.** A listing that had to be tried again halves its
  side at once, with the same pause before the next step up as files have.
* **Each side by itself.** A slow or failing source lowers the number at the
  source only.

While a pass reads folders, the tuning line in the row's Details ends with
how many are read at once at each side: "Reading folders: 4 at the source,
12 at the destination". With no file being copied the line is still kept
up to date, so a second run over folders that are already there shows what
it is doing.

**A listing that fails for a moment is tried again.** A source folder's
listing and a destination folder's listing that fail with a transient or
busy error ([Which errors are retried](#which-errors-are-retried)) are tried
again by the tries and waits a file's read is tried again by, in every mode,
and the row says "Retrying failed I/O" with the folder while it waits. Other
errors, and one that outlasts its tries, fail the source folder with what is
below it, as before; a destination folder that cannot be listed has its
files asked about one by one. A drive that dropped out is not waited for by
a listing. Cancel ends the wait. A source listing that breaks off part-way
is listed again from its start and leaves out, by name, what it had already
handed to the copy; to do that it keeps the names of the folder it is
reading, about 80 bytes for each entry, until the folder is done.

## Learned settings

A successful transfer can save the best measured file count for each
lane. A cancelled, failed or uncertain transfer cannot teach a later job
to repeat that setting. A retry or a reduction caused by pressure also
disqualifies the run. Offloaded bytes do not train the streaming controller.

The route key includes the operation, direction, storage identities, file
systems, connection class, network adapters, cost, verification and file
size class. A mapped drive can share history with its UNC path when both
resolve to the same share. Small-file throughput and bulk throughput have
separate records. A changed route must earn its own settings.

* Nothing is saved from a Custom task or from a task with a bandwidth limit.
* A record is used for 30 days after it was last saved, and at most 64 routes
  are kept; the oldest goes first.
* A remembered number is a starting point. It is measured again ("Rechecking
  remembered setting") and stays within the current ceiling.
* The record holds the hash, the number and a time. It holds no paths, names,
  credentials or file contents.

The folders read at once are remembered as well, for each side by itself:
when a task ends without a cancel, a side saves the number that measured
best under a hash of its role (source or destination) and the identity of
its drive, made as above. The same share is so remembered once as a source
and once as a destination. It is kept for 30 days and for at most 64 sides,
is not saved from a Custom task, and is not saved when it is below the number
the side had before a listing was first tried again.

**Forget learned settings** in Transfer defaults empties the record, routes
and sides. A task that is running keeps what it has measured and can save
again when it ends.

## Measuring a transfer

Three tests in `crates/simplefile-service/src/progress/bench.rs` measure what a
transfer costs. Both count file-system operations: each place in the service
and in `sumafile-transfer` that opens, asks, reads, writes, flushes, sets,
renames, deletes, locks, creates or lists names the kind of operation and the
path. The counting exists only in test builds (the `test-support` feature of
`sumafile-transfer`); the app's build has no counter and no cost for it.

**What one file costs.** The test
`a_small_file_copied_into_a_new_folder_costs_these_operations` copies a folder
of one file and a folder of eleven into a new folder, with the default
settings and again with "Flush to disk before finishing each file" on, and
checks what the ten extra files cost:

| Operation | Per file | What it is |
| --- | --- | --- |
| Open | 2 | the source, and the partial file created |
| Query | 6 | the partial file's ID for its record; the source's size and times when it is opened and after the last read; the source's extended attributes and alternate streams; the copy's attributes before they are set |
| Read | 1 | the source, in one read |
| Write | 2 | the file's line in the folder's record, and the data |
| Flush | 0 | with "Flush to disk before finishing each file" on, 1: the data, before the file gets its name |
| Set | 1 | the copy's times and attributes |
| Rename | 1 | the partial file to its final name, through its own handle |

On Windows this accounts for 15 operations per file, counting the two closes, and 16 with the flush on. The two Windows metadata queries cover extended attributes and alternate data streams. Each stream
a source has costs two opens, two reads (the second finds its end), an
emptying and a write more, and a flush when the file is flushed. Elsewhere
there are no streams to look for, and the rename goes by path after one more
check of the partial file. A change that adds an operation to every file fails
this test and has to change the table on purpose.

A file that a move copies to another drive is flushed twice whatever the
setting says, before its rename and after it (steps 4 and 6 above), and costs
the delete of its source. Two flushes for a moved file, one for a copied file
with the setting on and none with the default settings are pinned by the test
`a_moved_file_is_flushed_twice_and_a_copied_file_once`. What the second flush
costs in time was not measured: on an SSD a flush of a file whose data is
already on disk is short, and on a hard disk or a USB drive it can be a seek
or more for each file. To measure it on your own drives, run the benchmark's
`merge-move-300-folders` case with `SUMAFILE_BENCH_DST_ROOT` on another drive
than `SUMAFILE_BENCH_ROOT`, once at commit `b244903` (before the flush) and
once at the current one.

**What every case may cost.** The test
`every_benchmark_case_stays_within_its_budget` runs each case of the benchmark
below at a small size (200 small files in one folder, 300 in 300 folders,
200 one to a folder, 6 medium ones, a large file of 160 MiB), with the default
settings but four files at a time and each in one stream, and holds it to a
budget:

* the reads, writes, flushes, renames, deletes, folders created and listings,
  exactly;
* the other calls (looking a file up, asking a handle, opening, setting times
  and attributes, locking a record) together, exactly. Windows also queries the source for extended attributes and alternate streams.
  Windows makes two more queries per copied file and one look-up fewer (its
  rename goes through the file's handle), so its budget allows one more call
  per copied file, except where the numbers were measured on Windows: a move that merges into folders that are there
  removes each emptied source folder through a handle there, two opens, two
  queries and a delete per folder;
* the most memory the task's buffers held at once: for each of the four files,
  one buffer of its own size for a file under the 4 MiB buffer and three for
  a larger one, and 128 KiB besides.

The folder with the most files holds 200: a folder's record starts afresh
after 256 KiB of lines, and with a long temporary folder Windows' paths make
600 lines longer than that. The test is part of every CI run. A change that makes a transfer do more (a
flush or a lookup more for every file, the source read twice, a listing more
for every folder, a larger buffer) fails it, and has to change the budget on
purpose. The budgets are of the default settings, so a copied file is not
flushed before it gets its name; with the setting on each copied file costs
one flush more, which the test of one small file checks. The large file with
checkpoints is flushed for every 16 MiB written: the test holds the step
between two flushes at the 16 MiB it begins with, where the app lets it
follow the drive. Unlike a timing, the counts are the same on every run and every
machine, so a regression shows on the commit that made it. How fast a
transfer is, and how much of the processor it takes, depend on the drives and
the machine, and are what the benchmark itself measures on real drives.

**The benchmark.** `transfer_benchmark` times whole transfers. It is not run
with the other tests. On the drive to measure:

```powershell
$env:SUMAFILE_BENCH_ROOT = "D:\bench"
cargo test -p simplefile-service --release -- --ignored --nocapture transfer_benchmark
```

| Case | What is copied |
| --- | --- |
| `small-one-folder` | 3000 files of 4 KiB in one folder |
| `small-300-folders` | the same files in 300 folders |
| `one-file-folders` | the same files, one in each of 3000 folders |
| `medium-files` | 300 files of 3 MiB |
| `one-large-file` | one file of 1 GiB |
| `one-large-file-no-cache` | the same file with "Bypass the Windows cache for large files" on (the file must be at least 64 MiB) |
| `one-large-file-checkpoints` | the same file with a checkpoint for every 64 MiB, which is the most [continuing large files](#large-files-are-continued) can cost: the app takes one only when 15 seconds have passed as well. The file is also flushed between two checkpoints, as often as the app flushes it on these drives. The other cases take no checkpoint and make none of those flushes |
| `one-large-file-checksum` | the same file with "Verify copied contents before finishing" on: beside `one-large-file` it says what hashing every byte twice and reading the copy back cost between these two drives |
| `skip-all-300-folders` | the 300 folders again into a copy of them, with Skip |
| `copied-again-300-folders` | the same with nothing decided: every file is there and the same, so nothing is copied and nothing asked |
| `merge-move-300-folders` | a move of the 300 folders into a destination that already holds them empty, so the move merges file by file |

| Variable | Meaning |
| --- | --- |
| `SUMAFILE_BENCH_ROOT` | Where the source is built and copied to. The system temporary folder when not set. |
| `SUMAFILE_BENCH_DST_ROOT` | Where to copy to instead, to measure between two drives or to a share. |
| `SUMAFILE_BENCH_CASES` | The cases to run, separated by commas. All when not set. |
| `SUMAFILE_BENCH_RUNS` | Runs of each case with each flush setting; the median is shown. 3 when not set. |
| `SUMAFILE_BENCH_SMALL_FILES`, `SUMAFILE_BENCH_MEDIUM_FILES`, `SUMAFILE_BENCH_LARGE_MIB` | The number of small files (3000), the number of medium files (300) and the size of the large one (1024). |
| `SUMAFILE_BENCH_MODE` | `automatic`, the default, or a number: a Custom limit of that many files at once. |

Each case runs with "Flush to disk before finishing each file" on and off;
off is the default. A
line shows the files and MiB, the median time and every run's time, files and
MiB per second, the operations per file and what they cost in Windows calls,
and the most memory the transfer's buffers held at once.
The benchmark forgets learned settings before every run, so each run starts
from the defaults, and keeps them in a database of its own (in
`SUMAFILE_BENCH_ROOT`, unless `SIMPLEFILE_APP_DATA_DIR` or
`SIMPLEFILE_METADATA_DB` is set), never the app's. It deletes what it built
when it ends.

To compare two commits that both have the benchmark, run the same cases on
the same drive with each checked out.

**On your own drives, beside robocopy and Windows.** What a copy costs depends
on the drives, and CI has one virtual SSD. `scripts/measure-transfers.ps1`
measures on the PC it runs on:

```powershell
./scripts/measure-transfers.ps1 -Source D:\ -Destination E:\
```

It runs the benchmark between the two folders (within one drive when
`-Destination` is left out), then copies trees of the same shape with
`robocopy /E /MT:8` and with `Copy-Item`, which uses the copy function of
Windows, and writes `sumafile-transfer-report.md`: the drives (file system,
hard disk or SSD, how they are attached) and, for each case, the median
seconds, files per second and MiB per second of each. The large file is also
copied with `robocopy /J`, which bypasses the Windows cache. Robocopy and
`Copy-Item` do not force each file to disk, so compare them with the
flush-off line ("SumaFile, flush off" in the report), which is SumaFile with
its default settings. "SumaFile, flush on" is the setting turned on. Everything the script creates is in one folder beside each
path and is deleted when it ends; each drive needs a few GiB free.

Run it with PowerShell 7 (`pwsh`), which is what it is tested with, on
Windows, by a test that runs the whole script on stand-ins for robocopy and
the benchmark. It is written to run in the Windows PowerShell every PC has
as well, which no test covers. `-Runs`, `-SmallFiles`, `-MediumFiles` and
`-LargeMiB` change how often and how much is copied. It gets the
benchmark from `cargo` when it runs inside the repository on a PC with the
Rust toolchain. A PC without one uses the **Transfer benchmark kit**: on
GitHub, start a run of CI that builds it (Actions, **CI**, **Run workflow**,
choose the branch, tick "Build the transfer benchmark kit"), download the
run's `sumafile-transfer-benchmark` artifact, and run the
`measure-transfers.ps1` in it; the benchmark program lies beside the script.
`scripts/build-transfer-benchmark-kit.ps1` builds the same folder locally.

## Limits

* **Tasks at a time, by drive.** At most four tasks run at once, and fewer on
  one drive. A hard disk, a removable drive (a USB stick, a memory card) and
  an optical disc take one task at a time: two tasks make a disk's head
  travel between them, and both get slower. Any other drive (an SSD, a
  network share, a drive Windows does not describe) takes two. A task counts
  on every drive it touches, the ones it reads from and the one it writes to;
  the file service says which those are when the task is queued. Further
  tasks are **Queued**. One that waits for a drive says which ("Waiting for
  another transfer on E:\ to finish"), and a task on other drives starts
  ahead of it.
* **Overlapping work.** A queued transfer waits if another local job
  writes into its source or destination tree. A move also waits for readers
  of its source. Pausing a job releases its drive slot while keeping its
  paths protected. Two copies can read the same source when the destinations
  are independent and the drives have capacity. The queue compares path
  components. The file service checks file identity during the transfer.
* **What does not count.** Plugin and archive rows take no place in the
  queue, and neither does a [paused](#pause-and-resume) task: its drives are
  free for the next one. When the file service cannot say which drives a task
  touches, the task counts on one unknown drive, which takes two tasks. The
  file service itself holds at most eight tasks at once, paused ones
  included. With eight running or paused, the queue starts no further task:
  its row says "Waiting for a running or paused transfer to end" until one
  of the eight ends or is cancelled.
* **What a drive is.** A drive here is a volume: two partitions of one hard
  disk count as two drives, and each takes a task. Whether a fixed disk is a
  hard disk is what its driver answers when asked for a seek penalty; a disk
  behind a USB or RAID bridge that does not answer counts as unknown and
  takes two tasks.
* **File workers.** All tasks together run at most 32 files at once.
* **Copy buffers.** One task reserves at most its copy buffer budget (16–512
  MiB). All tasks together hold at most 512 MiB, buffers in use and cached
  buffers counted together; the cache holds at most 64 MiB and 32 buffers, and
  a buffer is reused only for a request of exactly its size. A buffer cut to
  the length of one small file is not cached, and a full cache drops its
  oldest buffers to keep the newest.
* **Per file.** A file reserves one buffer when it fits in one and three when
  it is larger. A file copied in several streams reserves one per stream, and
  never fewer than three. Each file adds 128 KiB. A file that does not fit waits,
  and can appear in the Details list while it waits.
* **Bandwidth.** The limit counts the bytes actually copied. Tasks running
  at the same time share it: together, the tasks that have a limit use at
  most the highest of their limits, and each stays within its own. They take
  turns, a task at a time, however many files each copies at once. A task
  without a limit is not held back. It is not a limit for the whole machine:
  other programs and FTP/SFTP transfers are not counted. The files being
  copied take turns at it, and one turn is at most a sixteenth of a second of
  the limit (never less than 64 KiB), so a large file and the small files
  beside it all keep moving however low the limit is.
* **Folder depth.** A folder 1,024 levels or more below a selected folder is
  not entered; it is reported and the rest continues.
* **Memory outside the buffers.** The limits above cover copy buffers only.
  Bookkeeping grows with the number of folders in the tree and with the number
  of selected items; a finished file inside a folder is dropped from the
  queue.

## Where settings and learned values are stored

All of it is in the `settings` table of `metadata.db` in SumaFile's
application data folder (`%APPDATA%\com.simplefile.desktop` on a new
installation; [Architecture](development/ARCHITECTURE.md) has the full rule).

| Key | Holds | Written |
| --- | --- | --- |
| `transfer.policy` | The defaults, as one JSON object | By Apply in Transfer defaults and by Save on the Transfers page of Settings, after a change |
| `transfer.overrides.v1` | The settings of single tasks, by pass ID, each with the time it was saved; at most 32 | When a task with its own settings starts a pass and by Apply in Task transfer options; an entry is removed when its pass ends and by Use defaults. An entry whose task is not queued or running in this session of the app, and that was saved more than 24 hours ago, is dropped the next time an entry is written: that is the clean-up for tasks that ended without their own. A queued or running task keeps its entry whatever its age |
| `transfer.learning.v1` | Learned numbers of files per route (`routes`), and of folders read at once per side and drive (`scans`) | By the service when a task ends without a cancel; emptied by Forget learned settings |

The fields of `transfer.policy`, in the order of the settings table: `mode`
(`automatic`, `conservative`, `maximum`, or `manual` for Custom),
`manualConcurrency`, `bandwidthMib`, `checkMode`, `recycleReplaced`,
`maxConcurrency`, `checkers`, `checkersSource`, `checkersDestination`,
`maxBacklog`, `orderBy` (`default`, `size_asc`, `size_desc`,
`name`), `bufferSizeKib`, `memoryBudgetMb`, `multiThreadCutoffMib`,
`multiThreadStreams`, `inplace`, `preallocate`, `flushOnClose`, `directIo`,
`serverSideCopy`, `lowLevelRetries`, `highLevelRetries` and `retrySleepMs`
(milliseconds). The
service gives a missing field its default, reads an unknown mode, order or
check mode as the default, and brings a number outside its range to the
nearest limit.

The object also carries `policyVersion`, which is 3 in every record written
now. It decides how `flushOnClose` is read, by the file service and by the
app alike, in the defaults and in a task's own settings:

* **A record below version 3 is read with `flushOnClose` off, whatever it
  holds.** Until version 3 every save wrote the whole record, and "Flush to
  disk before finishing each file" was on by default, so such a record holds
  `true` for everyone who never touched the setting. It cannot say that the
  flush was asked for. Its other fields are read as they are. Read once, the
  record counts as version 3, and it is written as that the next time the
  defaults are saved; when a task's settings are saved, the entries of the
  other tasks are written back the same way.
* **A record that names no version is older still, and is read the same
  way.** `policyVersion` was first written with version 2. The releases
  before that (1.0.2 to 1.1.5) saved the whole record without it, with
  `flushOnClose` `true`, so a record without a version is what most
  installations that ever saved transfer settings hold.
* **A record of version 3, or of a later one, keeps the `flushOnClose` it
  holds.** To have the flush after an update from an earlier version, turn
  "Flush to disk before finishing each file" on once and save.

The file service reads these two keys and never writes them; the app does.
No journal and no record in a destination folder holds a policy.

## Path handling

* **Repeated separators.** Before it plans a transfer, the service rewrites
  every source and destination path so that a run of `\` or `/` after the root
  becomes one separator: `V:\\sync\Movies` becomes `V:\sync\Movies`. The
  leading `\\` of a UNC path and a `\\?\` or `\\.\` prefix are kept. Files can
  be created and written under a doubled path, but the rename that gives a
  file its final name can be refused there ("The parameter is incorrect").
* **Long names.** A name can be 255 characters long, and on a share a NAS
  serves from a Linux file system, 255 bytes. A partial file's name is 35
  characters longer than the file's own name, the name of a file's own
  record, where it has one, 41 characters longer, and a Replace backup's
  about 40. A temporary name that would pass 255 characters, or 255 bytes,
  cuts the file's name at its end and marks the cut with `~`; the hash and the suffix that
  make it unique are kept, so a file whose name is as long as a name can be
  is copied, replaced and written directly like any other.
* **Long paths.** A destination path close to 260 characters passes that
  length during the copy, under the longer temporary name. The rename
  converts any path of 248 characters or more to the extended form (`\\?\`,
  or `\\?\UNC\` for a share), as the service's other file calls do for long
  paths.
* **A folder into itself.** Copying or moving a folder into itself or one of
  its subfolders is refused.

## FTP, FTPS and SFTP

The bundled FTP/SFTP plugin has its own bandwidth limit, integrity check,
direct-write option, pre-allocation, flush, Recycle Bin and retry settings.
Change these under **Settings > Plugins > FTP/SFTP connections** or in
**Transfer options** in the manager. Each session transfers one file at a
time. Concurrent sessions share the plugin's bandwidth limit.

**Downloads.** A new file can use direct writes. A replacement always uses a
temporary file. Before publishing it, SumaFile checks that the original
still has the same identity, length and timestamps. If someone changed,
removed or swapped it during the download, the transfer reports a conflict.
Separate server names that would overwrite the same Windows name under
**Replace** require review.

**Send replaced local files to the Recycle Bin when available** starts on.
A fixed local drive must have a working bin. If that bin refuses the file,
replacement stops. With this option off, or on a share or drive without a
usable bin, the old version is removed when replacement succeeds. Use
**Keep both** when you need both versions.

**Uploads.** The plugin checks the destination again after streaming the
file to a unique temporary name. A change in type, length, or the server's
reported modification time stops replacement. Servers can have coarse
timestamps and different rename semantics. A second writer can still change
a name between the check and the rename. Use separate output names when
several people publish into the same folder.

When a rename reply is lost, SumaFile reconnects, inspects the names and
checks the content of an apparently completed upload before removing its
backup. An unresolved conflict reports the backup path when present. Review
that path before retrying. A retry restarts an incomplete file at byte zero.
Checksum mode reads the remote file again.

A download of at least 16 selected entries in one directory can reuse a
single initial listing when timestamps have the required precision. Each
file is still checked after reading. A missing entry falls back to its own
query. See [Plugins](PLUGINS.md).

## Paired Windows and Synology measurements

The transfer benchmark kit includes `measure-paired-transfers.ps1`. It runs SumaFile, the Windows Shell IFileOperation API, and robocopy against the same generated contents. The default is seven randomized rounds per workload. It checks relative paths, empty directories, file counts, lengths and SHA-256 outside the timer. The copy input remains intact, and each move input is regenerated before the next run. Use distinct reports for local drives, upload, download, same-share copies, and cross-share moves. SumaFile's settings for the runs are kept in a database of their own in this PC's temporary folder, never on the drive or share being measured and never in the app's own database. With the default `-Learning cold` every SumaFile run gets a new, empty one; with `-Learning retained` the runs of one report share one. The folder is deleted when the script ends.

```powershell
.\measure-paired-transfers.ps1 -Source D:\Bench -Destination '\\NAS\Share\Bench' -Report upload.json -NasDescription 'Model, DSM, filesystem, link rate, snapshot and backup state'
.\measure-paired-transfers.ps1 -Source '\\NAS\Share\Bench' -Destination D:\Bench -Report download.json
.\measure-paired-transfers.ps1 -Source D:\Bench -Destination E:\Bench -Operation move -Report cross-drive-move.json
```

Use `-Learning retained` for a second series that keeps SumaFile scheduling history. A cold run creates its empty database inside its own time, as a first transfer after installing does. Each report records individual command times, median, p95, process CPU, peak working set, logical bytes, and system-wide adapter traffic where available. SumaFile also reports its first completed-file event when one is emitted. Shell and robocopy can use processes outside the measured client. Filesystem-specific stress and crash tests run separately from throughput measurements.

Pass `-NativeTrials` on a copy to include the staged CopyFile2 comparator, a handle-based clone attempt on the large file, and a sparse-file corpus. Use a local NTFS or ReFS source for sparse creation. Clone and sparse experiments operate on the empty staging handle and take the normal metadata, flush and publication path. The JSON records a native success or its fallback. The path-based CopyFile2 comparator uses an exclusively created directory and a new file name. These experiments are available in the benchmark executable. Promotion to automatic application settings depends on paired local and Synology measurements and equivalent recovery results.

For a local or Synology concurrency sweep, add `-FilesAtOnce 1,4,8,16 -BufferKiB 256,1024,4096`. Each selected configuration is paired against the same controls. The large and sparse cases report allocated bytes after publication. The WinUI smoke report's `adaptive-bulk-copy` row times the normal transfer command, including preflight and completion handling. It records the first observed rename to an expected final file when Windows delivers that notification.

The writers do not do the same work in every respect, and the report's `comparison` list says so for the cases it ran:

* **The source is warm.** Every writer reads a source that was just written, flushed and hashed, so these are warm-cache timings at the source.
* **No run writes back what the one before it left.** Each source tree is flushed before the timer starts, and each output tree after it stops, outside the timer.
* **Flushing.** The **SumaFile** row of a copy is measured with "Flush to disk before finishing each file" on, so it flushes every file before the file gets its name; robocopy and Explorer do not. In a copy, compare robocopy and Explorer with **SumaFile flush off**, which is SumaFile with its default settings. A SumaFile move flushes every file before it deletes the source, whatever the setting, and no move row leaves the flush out.
* **Merges.** Explorer replaces every file that is there, SumaFile replaces only files whose size or time differ, and robocopy copies only files whose size or times differ. A merge move replaces every file in all three.
* **What SumaFile is here.** SumaFile and Explorer run inside the benchmark program, the file service's test program built with `--release`: a SumaFile run includes the check before a transfer starts, and every run includes starting its program.
* **Thresholds.** The 5% and 10% figures below are for comparing SumaFile with SumaFile on the same drives: a setting against the default, or one commit against another.

### Rebuild route validation

| Route | Default behavior | Evidence to collect on the target machine |
| --- | --- | --- |
| Same-volume tree move with a free name | Rename the root. A rename refused because the folder is on another drive than its path shows (a drive mounted in a folder) checks free space before the folder is copied; any other refusal (a file in it in use) moves each file by renaming it, which needs no room. | Run `-Operation move -Cases small-one-folder -SmallFiles 100000` on a single volume, then repeat across volumes. |
| Fresh cross-volume move | Stage, preserve metadata, flush, publish, recheck the source and delete. Full read-back is optional. | Cross-volume move and crash recovery, including named streams, read-only files and unsupported metadata. |
| Directory junction | Copy the original Windows junction record, including a dangling target. A mounted drive remains at its source. | Check the reparse type and target on the destination filesystem. |
| FAT32 or exFAT move | Take the identity from the renamed handle. FAT-family directory entries can reuse the same ID for another file, so compare contents under a locked destination before source removal. The source is read once more before it is deleted only when it has no change time or is itself on FAT or exFAT; otherwise its ID and change time prove it unchanged, as on any other move. | Hosted crash recovery runs on each filesystem. |
| Retried or resumed move | Bind reusable output to a stable object and prove retained bytes before removing the source. | Replace a source while preserving length and last-write time, then retry. |
| SMB copy offload | Negotiate per share pair and retry a refused route after five minutes. Fall back to a fresh staging identity after an ambiguous write. | Compare upload, download, same-share and cross-share results separately. Include negotiated signing and encryption. |
| Explicit size order | Use a bounded heap with stable ties. Automatic arrival order and alphabetical ordering retain their existing algorithms. | The kit includes a reproducible queue comparison. This measures scheduling CPU, not disk throughput. No change in transfer speed was measured. |
| Sparse ranges, ReFS cloning and staged CopyFile2 | Available as benchmark trials. A clone needs compatible local storage. | Compare full hashes, allocation, client traffic and interrupted recovery on eligible media. Record fallback explicitly. |
| Replacement through the Windows Recycle Bin | Journal the intent. A refusal stops replacement. A successful recycle can temporarily free the original name. | Check a full bin, a competing name, and Undo. The native ReplaceFileW fixture also checks merging of pre-existing streams. |

`commandSeconds`, the wall time of the writer's program from start to end, is what the medians and p95 use. `engineSeconds` is the time of SumaFile's transfer inside that program. `measuredPhaseNanoseconds` add up, over all threads, the time in a few instrumented calls: reading and writing a file larger than one buffer copied in one stream, the flush before a file gets its name, the read-back of a verified copy, the rename that publishes a file, and the delete of a moved source. Reads and writes overlap on different threads, so the phases can add up to more than the wall time. A file of one buffer or less, a file in several streams, a file past the Windows cache and a file a server copies record no read or write time. `checkpointPrefixBytes` counts a retried file's kept prefix once for every try. Run seven or more paired samples; investigate a repeatable 5% median regression on either priority route before promoting a change, and look for a repeatable 10% gain or a material reduction in latency, CPU or network traffic. A speed improvement cannot compensate for a failed safety case.

Version 2 of the paired report records the time to dispatch the first file to a worker in `firstDispatchSeconds`. The first progress update that counts a completed file is `firstCompletedProgressSeconds` (formerly `firstReportedCommitSeconds`). This includes skips and unchanged files. `firstFilePublicationSeconds` measures the first successful file promotion, replacement, direct completion or individual file rename. It stays null for an unchanged merge, an operation that renames a whole directory, and reference writers with no publication hook. The three times are measured from the start of the engine timer. Rebuild the kit before using the version 2 script.

Compare `-Cases small-one-folder,small-selected-files -SmallFiles 10000` on the same drives to see how selecting individual files affects preparation. Both cases use the same file sizes and contents. The second case runs SumaFile only and collects the selection before starting the engine timer. `planningSourceProbes` counts top-level no-follow source metadata reads during planning, excluding preflight and the worker's later identity checks. Expect one probe for the folder and one per selected file. Continue to compare destination hashes and move-source retirement for both cases.

The paired kit accepts additional cases via `-Cases empty-files,deep-tree,mixed-files,named-streams`. The named-stream case compares the list and SHA-256 of every file stream independently. The report includes confirmed SMB offload bytes, reused contiguous prefix bytes, and the Windows Shell's per-item result count. A failed Shell item fails that run, and so does a destination that does not hold named streams, since the stream list then differs.

Use `-Cases merge-unchanged,merge-changed,competing-jobs` to measure a second pass and contention. The merge cases seed the destination with matching files and timestamps. In the changed case, every tenth destination file is shorter and older. SumaFile copies use **Replace if the files are different** to measure the incremental pass. Moves use **Replace** to retire every source. The merge trials disable Recycle Bin recovery for their disposable files. Robocopy merge moves add `/IS /IT /IM`, so that robocopy also moves the files it finds the same, tweaked, or different only in their change time: the seeded copies were written after their sources, and without `/IM` robocopy leaves them, and with `/MOVE` their sources, where they are. If a reference writer leaves its source folder or any entries, the report records the remaining manifest and excludes its time from completed-move statistics. Until a run on Windows shows `retainedSourceRuns` 0 for robocopy, its merge-move medians may be empty. SumaFile must remove the entire move source in these fixtures. The competing case compares one SumaFile request with two operations running inside the same SumaFile service process. Each operation handles its own half of the tree. The report includes local volume capacity, Windows disk type and Defender real-time protection when the host exposes them.

### Checks run on GitHub-hosted Windows during the rebuild

These ran on the EngineRebuild branch while it was being built. The workflow step that ran them was removed when the branch was merged; the kit is now built by hand (see [Measuring a transfer](#measuring-a-transfer)). They show that the writers produce the same files and streams. They do not measure speed, and none of them ran on a NAS, a second physical drive or a hard disk.

| What | What was run | What it does not show |
| --- | --- | --- |
| NTFS copies and moves | The paired kit at the rebuild's last commit, da07386 ([legacy run 48647156412](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48647156412)), checked 41 copies and 34 moves for matching files, streams and SHA-256. Every SumaFile move removed its whole source; two robocopy merge moves left files behind and were left out. Source and destination were both the runner's temporary folder on one NTFS volume, with 4 small files, 1 medium file and a 5 MiB file, one pair per case. An earlier run at d80daac ([legacy run 48620347330](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48620347330)) checked 31 copies and 24 moves; CI failed its FAT32 and exFAT crash tests at that commit. | Every move was a rename of the folder on one volume, so the kit did not run the move to another drive (stage, flush, publish, check the source, delete). The Windows test suite runs that path on one volume that a test declares to be another (`declare_other_volume`), not on a second drive. |
| Size-sorted dispatch | `benchmark_size_order_queue`, a CPU test of the queue alone that also checks that the heap gives the same order as the sorted list. At 10,000 queued entries, filling and emptying the queue took 11.3 ms with the sorted list and 1.0 ms with the heap at 775082e ([legacy run 48619897906](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48619897906)), and 13.0 and 1.1 ms at da07386; at 100,000, 361 and 17 ms, and 439 and 18 ms. | That is about 1 µs a queued file at the default of 10,000 queued items, small beside the cost of copying a file. No change in transfer speed was measured. |
| Windows permissions and EFS | The Windows fidelity run at fd10273 ([legacy run 48627176255](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48627176255); CI failed the WinUI smoke at that commit) moved an EFS-encrypted file through the copy-and-delete path. It also checked destination ACL inheritance on copy, explicit ACLs kept on rename, and refusal of writes and deletion while a move protects its destination. Since the merge, the EFS tests run in every Windows CI run (`SUMAFILE_EFS=required`), copying into an unencrypted NTFS folder too. | The EFS move used one NTFS volume declared to be another, not a second drive. |
| SMB | The hosted tests exercise a Windows-hosted share and scripted partial or refused replies. | Not measured on the target NAS: Synology upload, download, same-share and cross-share offload still need measurements there. |
| Physical SSD, HDD, removable media and ReFS | Device throughput, hardware disconnect and power-loss behavior, and successful ReFS block cloning remain hardware qualification items. The default policy keeps the existing staged writer. | Not run on physical hardware. |
