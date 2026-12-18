# SumaFile transfer guide

Start with a practice copy in SumaFile Public Beta. Then use this guide to
look up the transfer controls, choose how to handle conflicts and recover
an interrupted job.

This guide says what to do and what each control is for.
[Transfers](TRANSFER_TUNING.md) is the reference: it says exactly how the
engine does each thing, in every special case. Where this guide stops, it
links there.

It covers copies and moves between folders that Windows reaches by path:
internal and removable drives, mapped drives and network shares, mounted cloud
drives. FTP, FTPS and SFTP transfers run in a plugin with settings of their
own ([FTP, FTPS and SFTP](TRANSFER_TUNING.md#ftp-ftps-and-sftp)), and archives
are not covered here.

## Contents

- [Four words](#four-words)
- [Tutorial](#tutorial)
  1. [Copy a folder](#1-copy-a-folder)
  2. [Watch, pause and cancel](#2-watch-pause-and-cancel)
  3. [When a name is taken](#3-when-a-name-is-taken)
  4. [When something fails](#4-when-something-fails)
  5. [Run the same copy again](#5-run-the-same-copy-again)
  6. [Move instead of copy](#6-move-instead-of-copy)
  7. [After an interruption](#7-after-an-interruption)
  8. [A very large copy to a NAS](#8-a-very-large-copy-to-a-nas)
- [Commands and shortcuts](#commands-and-shortcuts)
- [The Transfers window](#the-transfers-window)
- [The prompts](#the-prompts)
- [Every setting](#every-setting)
- [Limits worth knowing](#limits-worth-knowing)
- [Questions and answers](#questions-and-answers)
- [Where the pictures come from](#where-the-pictures-come-from)

## Four words

| Word | Meaning |
| --- | --- |
| Task | One row of the Transfers window: one copy, move or comparison you started. |
| Pass | One run of the engine over a task's items. Answering a prompt starts a further pass of the same task. |
| Try | One attempt at one file. A file that fails for a passing reason is tried again. |
| Round | A set of tries. A file that used up its tries is set aside and gets another round when the other files are done. |

Ordinary copies publish each completed file from a hidden temporary name. A move
retains the source until its destination is in place and the required checks succeed.
If you explicitly choose **Write directly** for a copy, a new file is visible under
its final name while data is still arriving.

## Tutorial

### 1. Copy a folder

1. Open the folder that holds what you want to copy.
2. Choose **Second pane** in the toolbar, and in the new pane open the folder
   to copy into.
3. In the first pane, select the files and folders to copy.
4. Choose "Copy to right pane" in the toolbar, or press `Ctrl+Alt+C`. The
   same command is in the context menu: right-click the selection, choose
   **Send to**, and there "Copy to right pane: *folder*". (With one pane only,
   the toolbar button reads **Copy to other pane** and is greyed out.)

![The main window with two panes side by side: the folder to copy from on the left, which is the active pane, the folder to copy into on the right, the toolbar buttons "Copy to right pane" and "Move to right pane" above them, and the status bar below](assets/screenshots/transfer-guide/main-window.png)

There are three other ways to start the same copy:

- **Copy** (`Ctrl+C`) the selection, go to the destination folder, **Paste**
  (`Ctrl+V`). **Cut** (`Ctrl+X`) and Paste moves.
- Drag the selection onto the other pane, onto a folder, or onto a tab. A drag
  that starts in SumaFile moves; hold `Ctrl` while you drop to copy. Files
  dragged in from another program are copied.
- Type "copy to other pane" in the command palette.

Before the first file is copied, SumaFile looks at the selection and at the
destination for at most two seconds. When nothing is in the way you see
nothing of this, and the copy starts. Otherwise a dialog says what it found:

![The dialog "Before copying": not enough free space on the drive, and one file larger than 4 GB that a FAT32 drive cannot hold, with the buttons Continue anyway and Cancel](assets/screenshots/transfer-guide/before-copying.png)

| The dialog says | It means |
| --- | --- |
| "SumaFile cannot write to *folder*" | The folder is read-only, the drive is write-protected, or you have no permission. |
| "There is not enough free space on *drive*" | The selection is larger than the free space. "At least" before the figure means the two seconds ran out before everything was counted. |
| "*n* files are larger than 4 GB, the most a FAT32 drive can hold" | The destination is a FAT drive. Those files will not be copied; the others will. |

**Cancel** is the default and copies nothing. **Continue anyway** starts the
copy, for the case that you are making room meanwhile. Whatever you answer, a
file that is too large is refused before its first byte, and a drive that
fills up stops the task instead of failing every remaining file one by one.
The dialog's title is **Before copying**, or **Before moving** for a move.

### 2. Watch, pause and cancel

A transfer that is still running after three seconds brings the Transfers
window to the front. You can open it yourself at any time: click the status
button in the status bar (it reads "Idle" when nothing runs) and choose
**Transfers**, or run the command **Show transfers**.

![The Transfers window with one running task: its title and route, a progress bar, the file being copied with the bytes done, the speed and the time remaining, and under Details the tuning line and the list of files in progress](assets/screenshots/transfer-guide/transfers-running.png)

Each task is one row. The row shows what is copied and where to, how far it
is, its speed and time remaining, and the file in progress. While several
files are copied at once the row names one and counts the rest: "Movie A.mkv
and 7 more files". Open **Details** to see every file in progress under the
folder it comes from, and the tuning line, which says how many files are
copied at once and why.

The speed is the average of the last eight seconds, so a short wait for the
drive moves it little. For the first second, and after three seconds in
which nothing was written, the row reads "Calculating speed". While the files
in progress wait for Windows to write their data to the drive, the row reads
"Saving to disk" in place of the speed, and so does a file's line under
Details. Nothing is stuck then: the drive is catching up.

**Pause** stops the task where it is. Nothing is deleted or renamed because of
a pause; the files in progress stay open, exactly as they are. The row says
"Paused", and the button reads **Resume**, which lets the task go on from the
same byte.

![The Transfers window with a paused task: the row says Paused, shows no speed, and its button reads Resume](assets/screenshots/transfer-guide/transfers-paused.png)

Things to know about a pause:

- While a task is paused, the next queued task starts in its place.
- Files stay open. Another program cannot delete or rename a source file that
  is half copied, and a drive cannot be removed safely, until you resume or
  cancel.
- A pause does not survive closing SumaFile. The next start offers the task to
  be continued (see [After an interruption](#7-after-an-interruption)).

**Cancel** stops remaining work and keeps completed files. SumaFile
removes unfinished data it can safely identify as its own. If a rename or
move was unconfirmed, keep the originals, temporary files and backups and
compare both folders. A file can still exist on both sides. Closing the app
instead preserves interrupted jobs for [recovery](#7-after-an-interruption).

### 3. When a name is taken

Copying a folder into a folder of the same name merges the two. Files with
different names simply end up side by side. A file that is already there and
is the same as the incoming one (by default: the same size, and a modification
time within two seconds) is left alone and nothing is asked. So a folder you
copy a second time copies only what is new.

A file that is there and differs is a conflict, and you are asked:

![Copy conflict shows both files, with Skip selected, Replace, Keep both, and a More rules button](assets/screenshots/transfer-guide/conflict.png)

The two cards show the incoming and the existing file with size and time, and
a badge on whichever is newer or larger. In a small window, or with long
paths, the cards scroll; the choices below them always stay in view. Choose
**More rules…** for **Replace if the copied file is newer** and **Replace if the files are different**.
For a move, the first rule reads **Replace if the file being moved is newer**.
If either item’s type is unknown or the comparison takes too long, the
replacement choices are unavailable. You can skip the item, keep both
or stop and check that both drives are accessible.

| Choice | What happens |
| --- | --- |
| **Replace the existing file** | The new file takes the place of the old one. The old file goes to the Recycle Bin when "Send files that are replaced to the Recycle Bin" is on and the drive has a bin; otherwise it is deleted. |
| **Skip this file** | The existing file stays. This is the choice selected when the dialog opens. |
| **Keep both** | The new file is saved under the next free name, `name (1).ext`. The choice shows the name it will get. |
| **Replace if the copied file is newer** | A rule: the existing file is replaced when the incoming one was changed more than two seconds later, and kept otherwise. |
| **Replace if the files are different** | A rule: the existing file is kept when the two count as the same, and replaced otherwise, whichever is newer. |

**Do this for all remaining conflicts** applies your choice to every later
conflict of the same task. With one of the two rules ticked this way, a whole
merge is answered at once: SumaFile asks nothing more and takes from each pair
what the rule says. **Continue** confirms the choice; **Stop transfer** ends
the task.

Conflicts among the items you selected are asked before copying starts.
Conflicts found deeper inside a folder are collected and asked when the pass
has finished everything else, one file at a time; the title then counts them
("Copy conflict (2 of 5)").

Replace never puts a file in place of a folder, or a folder in place of a
file. Such a pair stays a conflict, and nothing is deleted to make room.

### 4. When something fails

One failing file does not stop the task. The others go on, and SumaFile tries
the failing file again by itself when the reason may pass: a timeout, a
network hiccup, a file that another program holds open. While it waits, the
tuning line under Details says "Retrying failed I/O" with the step, the path
and the error.

![The Transfers window with a task whose tuning line under Details says "Retrying failed I/O", naming the file and the error, while the task goes on](assets/screenshots/transfer-guide/transfers-retrying.png)

A file gets up to 10 tries, with waits of 1, 2, 4, 8 and then 16 seconds
between them (a file that another program holds open gets 3 while it is
copied). A file that used them up is set aside and gets another round when
every other file is done: three rounds in all. Reasons that cannot pass
(access denied, file not found, a file too large for the drive) are not tried
again.

When the task ends, look at its row in **Transfers**. Choose
**Details → Review results** to see which files arrived, which failed
and why. **Retry failed files** starts a new pass for eligible failures
and checks existing files again. A conflict still asks what to do with
the two versions.

If a share reports an error when giving a new copy its final name,
SumaFile can check whether the file arrived. When it cannot confirm the
result, it records the affected file and continues with other independent
files. There is no destination lock to clear. Compare both ends of any
uncertain move or replacement before starting a new operation. See
[When the final file is uncertain](TRANSFER_TUNING.md#when-the-final-file-is-uncertain).

<details>
<summary>Upgrading from an earlier beta?</summary>

The old **Retry**, **Skip** and **Cancel** dialog shown below has been
replaced by the transfer summary and **Retry failed files**.

![Earlier beta dialog with two failed copies and a choice of Retry, Skip or Cancel](assets/screenshots/transfer-guide/retry.png)

</details>

**A drive that drops out** can interrupt a copy. If a retry is safe,
**Waiting for drive** names the missing drive or share. Reconnect the same
device. A detected change of volume stops further work on that drive.
Some devices cannot be identified reliably, so avoid swapping media.
[Drive checks and their limits](TRANSFER_TUNING.md#a-drive-that-drops-out)

**A full destination** stops new work. Free up space, then check the
failed files and any items that never started. Compare the folders before
starting another copy if the results do not cover the whole selection.

### 5. Run the same copy again

Copying a folder again into the place it went to before is safe and cheap.
SumaFile lists both folders, leaves every file that is already there and the
same, copies what is missing, and asks about what differs. This is how to
finish a copy that was cut short, and how to bring a backup up to date.

**See first what a copy would do.** Select the items, then choose **Send to**
and "Compare with right pane: *folder*…" (in the command palette:
**Compare with other pane…**). The comparison reads both sides and copies
nothing. It is a task in the Transfers window, with Pause and Cancel, and ends
in a result:

![The comparison's result "Compared with out": how many files and folders were read, a row for each class (missing, different size, same size other time, the same, only at the destination), the rule the classes go by, and the buttons Copy missing files, Copy missing and different files, and Close](assets/screenshots/transfer-guide/compare.png)

| Class | Meaning |
| --- | --- |
| Missing at the destination | No file of that name there. |
| Different size | A file of the name, of another size. |
| Same size, other time | The same size, and times more than two seconds apart. |
| The same | The same size, and times within two seconds. |
| In the way | A folder where the source has a file, or a file where it has a folder. |
| Only at the destination | Files the source does not have. They are counted and never touched. |
| Could not be read | Folders whose listing failed, with the first of them and its reason. |

**Show which** lists up to a hundred paths of a class. From the result you can
start the copy without answering anything further:

- **Copy missing files** copies what is missing and skips every file that is
  there.
- **Copy missing and different files** also replaces the files that differ.
- **Close**, the default, does nothing.

The copy does not start over. It reads again only the folders in which the
comparison found something for it to do: for Copy missing files, the folders
with a missing file. A folder whose files are all there is not read a second
time, also when they are of another size or time. The row's Details line
says how many folders were left unread ("212 folders finished earlier are
not read").

When "Same size, other time" is most of what differs, the dialog says so. Such
files are usually the same, at a destination that does not keep a file's time
(some cloud mounts and servers). Setting "Decide a file is already up to date
by" to **Size only** makes a copy leave them.

**Skipping folders that were finished.** SumaFile can remember for seven days
which folders below a copied folder were finished. A comparison saves such a
record, and so does a copy that runs with **Flush to disk before finishing
each file** on. With that setting off, which is the default, a copy saves
none: its files may not be on the drive yet when a folder is done. When you
start a copy of folders SumaFile has such a record for, it asks:

![The dialog "Part of this is already finished": how many of the selected folders were found finished and on which day, a warning that finished folders are not looked at, and the buttons Read everything, Skip finished folders and Cancel](assets/screenshots/transfer-guide/saved-scan.png)

| Button | What happens |
| --- | --- |
| **Read everything** | The default. Every folder is read again, and a copy with the flush setting on saves a new record. |
| **Skip finished folders** | Folders that were finished are not read at all. This saves the most time on a large tree, and it does not notice files added to those folders at the source since, or removed at the destination. |
| **Cancel** | Nothing starts. |

The dialog's title is **Part of this is already finished**. You are not asked
when the same job simply goes on: Retry after a failure, Continue after an
interruption, and the copy started from a comparison's result all skip
finished folders without a question. The record only ever makes a copy *not
look*; it never makes one write, replace or delete.

### 6. Move instead of copy

Choose "Move to right pane" in the toolbar, press `Ctrl+Alt+M`, choose
**Send to** and "Move to right pane: *folder*" in the context menu, or cut and
paste. A move differs from a copy in four ways:

- **On the same drive it is a rename.** A folder whose name is free at the
  destination is moved in one step; nothing is copied.
- **To another drive, each file is copied and then its source is deleted**,
  right after the copy has its final name. Before deleting, SumaFile checks
  that the source is still the file it copied.
- **It asks about every file that is already there**, also one that is the
  same, because it would delete that file's source.
- **A move can finish only partly.** Some files may have moved and others
  may remain at the source or appear on both sides. If the final name is
  uncertain, check both folders before moving any remaining files.

When all files are moved, the emptied source folders are removed. A folder
that still holds a failed or skipped file stays.

### 7. After an interruption

Closing SumaFile stops its transfers; it does not cancel them. The same holds
when the PC restarts, loses power, or SumaFile is ended. At the next start
SumaFile cleans up what the interrupted transfer left and offers to go on:

![The main window after a start: a message says that an interrupted transfer was cleaned up and that the copy was cut short and can be continued, with a Continue button](assets/screenshots/transfer-guide/interrupted.png)

Check the paths before choosing **Continue** or opening **Unfinished
transfers**. A saved copy checks the destination again. For an unconfirmed
move, compare both folders first. A stopped sync needs a fresh comparison.
**Forget** removes the saved request and leaves the files in place.

**Large files go on where they stopped.** While a file of 64 MiB or more is
copied, SumaFile notes every 15 seconds and 64 MiB how much of it is safely on
the drive. In between it has Windows write the file to the drive in small
steps, sized by how fast the drive takes them, so that the copy never waits
long for the drive at once. When such a file stops part-way it is kept under its temporary
name, and the next transfer of the same file continues from the last note. A
row whose task kept such files says so:

![The Transfers window with a failed task: the row says that one file can be continued and how much of it is kept, and its Retry button is on](assets/screenshots/transfer-guide/transfers-kept.png)

- **Retry** resumes eligible work such as kept files. **Retry failed files**
  targets specific failures in a completed pass.
- **Remove** can delete resumable data for an ordinary failed transfer.
  Check the tooltip first. Removing an unconfirmed report leaves recovery
  files in place.
- **Clear completed** leaves such a row in the list.
- Ordinary resumable copies can expire after seven days. A possible last copy of a moved file stays protected.

When kept files are found at a start, the message has a second button,
**Delete kept files**, beside **Continue**.

### 8. A very large copy to a NAS

For an rclone mount inside a share, start with [Mounted cloud folders](#mounted-cloud-folders).
The following settings suit an ordinary NAS share with hundreds of folders
and millions of small files.

1. **Leave the mode on Automatic.** It starts with more files at once on a
   network route and tunes each side's folder reading by itself. On a route
   like this, most of the time goes into opening and creating files, and that
   is what Automatic measures.
2. **Leave Verify copied contents before finishing off** unless you need the
   proof: it reads every new copy back from the NAS. Leave **Decide a file is
   already up to date by** on **Size and modification time**: **Contents, read
   in full** reads both files wherever a file is already there.
3. **If the copy stops, run it again.** Select the same folders and copy them
   to the same place. Nothing that is there is copied twice.
4. **Compare first when you are unsure.** **Compare with other pane…** reads
   both sides without copying and tells you how much is left. Start the rest
   from its result with **Copy missing files**.
5. **Answer "Skip finished folders"** when you are asked and you know that
   nobody changed the finished folders in between. On a tree of this size it
   is the difference between reading everything again and reading only what
   is left. You are asked only where a record of finished folders was saved:
   by the comparison of step 4, or by a copy that ran with **Flush to disk
   before finishing each file** on. A copy with the default settings saves
   none.
6. **If nearly everything shows as "Same size, other time"**, the destination
   or the mount does not keep modification times. Set "Decide a file is
   already up to date by" to **Size only**, or every run will ask about files
   that are the same.

## Commands and shortcuts

| Command | Shortcut | Where |
| --- | --- | --- |
| **Copy** | `Ctrl+C` | Context menu, command palette |
| **Cut** | `Ctrl+X` | Context menu, command palette |
| **Paste** | `Ctrl+V` | Context menu, command palette. On a selected folder it reads "Paste into folder" |
| **Paste as** | | Context menu, right after Paste: **Hard link**, **Symbolic link** or **Junction** to each copied item; command palette. Makes links, copies nothing |
| **Copy to other pane** | `Ctrl+Alt+C` | Toolbar (as "Copy to right pane" or "Copy to left pane"); **Send to** in the context menu (as "Copy to right pane: *folder*"); command palette |
| **Move to other pane** | `Ctrl+Alt+M` | Toolbar (as "Move to right pane" or "Move to left pane"); **Send to** in the context menu (as "Move to right pane: *folder*"); command palette |
| **Compare with other pane…** | | **Send to** in the context menu (as "Compare with right pane: *folder*…"); command palette |
| **Show transfers** | | Command palette. In the status bar: the status button, then **Transfers** |
| **Undo** | `Ctrl+Z` | Command palette. Also offered in the message after a transfer |
| **Redo** | `Ctrl+Y` | Command palette |

The three pane commands need a second pane and a selection; without them they
are greyed out.

**What Undo does with a transfer.** A copy or a merge records the files it
added and the folders it created. Undo recycles the copied files, or moves
moved files back to where they came from, and removes a created folder only
while it is empty. It does not bring a replaced file back; with the Recycle
Bin setting on, that file is in the Recycle Bin.

A transfer that was allowed to replace files records nothing for Undo, also
not the files it only added: started with **Replace** or one of the rules
that replace, the whole transfer is left out, and Undo then says so. Inside
a folder that is merged the same holds file by file. Use **Skip** or **Keep
both** where you want to be able to undo.

## The Transfers window

The line under the title counts the tasks: "No active transfers", or for
example "2 active (1 paused), 3 queued".

### A row

| Part | What it shows |
| --- | --- |
| Title and route | What is copied or moved, and from where to where. |
| State, at the right | One of the words in the table below. |
| Progress bar and percentage | Bytes done of the total. The total grows while folders are still being read, so the percentage can fall while the bytes rise. At the very end the row reads "Finishing". |
| File line | The file in progress, or one file "and *n* more files". |
| Status line | Bytes, speed and time remaining while running; how the task ended afterwards; the error when it failed. In place of the speed it reads "Calculating speed" until a speed is measured, and "Saving to disk" while every file in progress waits for the drive. |

| State | Meaning |
| --- | --- |
| Queued | Looking up a drive or waiting for a free place. “Queued behind another transfer on E:\” means a busy drive is connected. |
| Waiting | Its destination overlaps that of a running task; it starts when that task ends. |
| Running | Copying. |
| Paused in queue | Paused before the first file. It can resume or cancel without holding a place on the drive. |
| Paused | The transfer has started and is paused. |
| Waiting for drive | Reconnect the original drive or share. A detected change of volume stops the transfer. |
| Cancelling | **Cancel** was pressed and the clean-up is still running. |
| Complete, Cancelled, Failed, Skipped | How the task ended. |

### The buttons of a row

| Button | When it is on | What it does |
| --- | --- | --- |
| **Pause** / **Resume** | For a running copy, move or comparison, once it has reported its first progress. | Stops the task where it is, or lets it go on. |
| **Cancel** | For a queued or running task. | Ends the task. See [Watch, pause and cancel](#2-watch-pause-and-cancel). |
| **Retry failed files** | When specific failed items can be tried again. | Checks those paths again and retries eligible failures. |
| **Retry** | When a task never started or has kept files it can continue. | Queues the work again. |
| **Remove** (the bin icon) | When the task has ended. | Takes the row out of the list, and deletes the large files it kept. |
| **Details** | Always. | Opens the tuning line, the files in progress, and **Options**. |
| **Options** | While the task is queued or running. | Opens [Task transfer options](#settings-for-one-task): settings for this task only. |

Under **Details**, hover over a line for the whole path, or right-click it and
choose **Copy path**.

### The buttons at the bottom

| Button | What it does |
| --- | --- |
| **Transfer defaults** | Opens the settings for all transfers. See [Every setting](#every-setting). |
| **Clear completed** | Removes the rows of tasks that have ended. Rows with kept files stay. |
| **Close** | Closes the window. The transfers go on. |

SumaFile shows one dialog at a time, in all its windows together. If you
choose **Transfer defaults** or **Options** while a dialog is open in
another SumaFile window (a name that is taken, asked in the main window, for
example), the settings do not open and do not queue up behind it. A notice
above the buttons says which dialog is open, and the window that shows it
comes to the front. Answer it, or wait until it closes if it shows work in
progress, then choose the button again: the settings do not open by
themselves. The same notice
says when the settings could not be read, shown or saved, and why; it does
not open a second dialog. Choosing a button twice opens the settings once.

## The prompts

Every question a transfer can ask, in the order a task meets them:

| Prompt | When | Buttons |
| --- | --- | --- |
| **Before copying** / **Before moving** | Something is in the way: no room, no permission, files too large for FAT32. | **Continue anyway**, **Cancel** (default) |
| "Copy conflict" / "Move conflict" | A name is taken by a file that differs. | Five choices and **Do this for all remaining conflicts**; **Continue**, **Stop transfer** |
| **Part of this is already finished** | A copy you start has folders that were found finished in the last seven days. | **Read everything** (default), **Skip finished folders**, **Cancel** |
| The comparison's result | A comparison ran to its end. | **Copy missing files**, **Copy missing and different files**, **Close** (default) |
| The message at a start | A transfer was cut short, or kept large files. | **Continue**, **Delete kept files** |

## Every setting

The settings for all transfers are in two places, and they are the same
settings in both. The **Transfer defaults** button at the bottom of the
Transfers window opens them as a dialog, where **Apply** saves them. Settings
shows them on its **Transfers** page, where they are saved with **Save** like
the other pages, and **Reset this page** puts them back to their defaults:
after a reset, Save writes every setting as the page shows it.

![The Settings window on its Transfers page: Transfer speed, recovery for replaced files and Advanced options](assets/screenshots/transfer-guide/settings-transfers.png)

![The Transfer defaults dialog as it opens: Transfer speed and recovery for replaced files](assets/screenshots/transfer-guide/defaults.png)

Choose **Transfer speed** and whether to keep replaced files recoverable. **Advanced options…** opens the second page. **Back** returns to the first page and keeps your edits until you apply or cancel. Performance limits are under **Engine tuning**.

**Apply** saves what you changed, and **Cancel** closes the dialog without
saving. A setting you did not touch keeps the value that is saved, also when
it was changed on the Transfers page of Settings while the dialog was open;
**Save** on that page treats the dialog's changes the same way. Apply with
nothing changed saves nothing.

Defaults apply to new transfers. Mode, the file limits, the bandwidth limit,
the buffer budget and the folder scanners also reach running transfers within
a few seconds; most other settings are taken by each file when it starts, and
a file that is already being copied keeps the settings it started with.
Maximum queued items, Transfer order and the number of retry rounds are fixed
when a transfer starts copying. The dialog and the Settings page say so, in
short, under the settings. A transfer with
[settings of its own](#settings-for-one-task) does not follow the defaults;
when there are such transfers that are not finished, the dialog says how
many.

### Mounted cloud folders

Use this option when a cloud mount looks like an ordinary folder on a drive
or NAS. Two folders on the same drive letter can use different storage.

1. Open **Settings → Transfers → Advanced options…**. Under **Recovery and
   compatibility**, enter one full path per line in **Mounted cloud folders**.
2. For example, if the cloud folder is `X:\Mounts\Cloud\Photos`, enter
   `X:\Mounts\Cloud` to cover that mount and all its subfolders. You can
   also use a path such as `\\server\share\Mounts\Cloud`. Leave ordinary
   folders on the same drive out of the list.
3. Choose **Save** and start a new copy. You can also set the list in
   **Task transfer options** for one task. Remove a path to turn the mode
   off for future transfers there.

A transfer that includes a listed folder runs one file at a time through
this PC. SumaFile flushes and reads back the staged copy. When deciding
whether to skip an existing file, it can match the contents even if the
times differ. This extra reading can download online-only data.

If a **new copy** gets an unclear reply when it receives its final name,
SumaFile can compare the source and destination by SHA-256. This check
also works outside listed mounts. A confirmed match lets the copy finish,
but the check cannot prove who created the file. Undo leaves it in place.
The same check cannot authorize a deletion or overwrite.

For a mount inside a mapped drive, two folders on the same drive can use
different storage. If `X:\Photos` is local to the share and
`X:\Mounts\Cloud\Photos` is on the provider, list only `X:\Mounts\Cloud`.
Try a small copy in each direction before a large batch.

A successful read-back shows what the mount can return. Check the cloud
provider separately before deleting your originals.

### Shown at once

| Setting | Default | Range | What it does |
| --- | --- | --- | --- |
| **Transfer speed** | Automatic | | Choose **Automatic** for unlimited speed or **Limit bandwidth** to enter a limit. |
| **Bandwidth limit (MiB/s)** | Unlimited | 1–1,048,576 | Running tasks share the available bandwidth. |
| **Send files that are replaced to the Recycle Bin** | On | | A file that Replace replaces can be restored. A drive without a Recycle Bin (a network share, a memory stick) has no recovery through the bin. If an available bin refuses a file, that file is not replaced and the old one is kept; turn this off to replace it. |

![Advanced options with Mode set to Custom and the Files at once field visible](assets/screenshots/transfer-guide/defaults-custom.png)

### Modes

| Mode | What it does | Use it when |
| --- | --- | --- |
| **Automatic** | Starts from the kind of drives involved (one file at a time on a hard disk, more on SSDs and network routes), then measures and adjusts. A setting that worked for the same route before is remembered and measured again. | Nearly always. |
| **Conservative** | Starts low and never copies more than four files at once. | The PC or the network must stay responsive for other work. |
| **Maximum throughput** | Starts higher and explores up to your ceiling. | Nothing else needs the drives, and you want the copy done. |
| **Custom** | Uses **Files at once** as one fixed number and measures nothing. | You know the right number for a route, or you are measuring. |

No mode adds a speed limit of its own. In the automatic modes a file that had
to be retried halves the number of files at once for a while, so a server
that starts refusing work is not pushed harder.

### Advanced

![The Advanced section of the Transfer defaults dialog: verification, existing-file comparison, performance controls and Back](assets/screenshots/transfer-guide/defaults-advanced.png)

| Setting | Default | Range | What it does |
| --- | --- | --- | --- |
| **Mounted cloud folders** | Empty | 0–32 full paths | Use one path per line. The list applies to new transfers in either direction. |
| **Mode** | Automatic | | Chooses how many files to copy concurrently. |
| **Files at once** | 4 | 1–32 | Fixed concurrency in Custom mode. |
| **Verify copied contents before finishing** | Off | | Reads back the file data and named data streams and compares them with the source. Existing-file comparison is a separate choice. |
| **Most files at once in automatic modes** | 16 | 1–32 | The ceiling for Automatic and Maximum throughput. It also caps Custom. Conservative never passes 4. |
| **Transfer order** | As found | | The order in which found files start: **As found**, **Smallest first**, **Largest first** or **Alphabetical**. Any choice but As found puts small and large files in one queue. |
| **Decide a file is already up to date by** | Size and modification time | | How a file that is already there is recognized as the same. See [How a file counts as up to date](#how-a-file-counts-as-up-to-date). |
| **Write directly to the destination instead of a temporary file** | Off | | Available for individual copy tasks. New files appear under their final names while they copy. A file that replaces an existing one is still written under a temporary name first. Large files written this way cannot be continued after an interruption. |
| **Pre-allocate disk space** | On | | Reserves a file's size at the destination before writing it, for files larger than one copy buffer. It is not a check for free space. |
| **Flush to disk before finishing each file** | Off | | Off, a copy finishes each file as soon as Windows has taken its data. That is faster, and it is what Windows Explorer does, but if the power fails straight after a copy, a file can look complete and not be. On, the copy waits for Windows to flush the file before completion. For staged copies this happens before the final rename. Moves and verified copies always flush. With it off, a copy keeps no record of finished folders unless it is verified. |
| **Bypass the Windows cache for large files** | Off | | A file of 64 MiB or more is read and written without the Windows cache, so a big copy does not fill memory and slow other programs. Whether the copy itself gets faster depends on the drives: measure before you leave it on. |
| **Retry a failing file up to** | 10 | 1–50 | Tries one file gets in one round, the first included. Only files that fail are retried, each time waiting a little longer. |

**Flush to disk before finishing each file** used to be on by default. A
setting saved by an earlier version could not tell whether you had chosen it
or only never touched it, so after the update it is off for everyone, in the
defaults and in the settings of a running task. To have it on, tick it once
and apply. A note under the check box says what off and on mean.

### How a file counts as up to date

| Choice | A file that is there counts as the same when | Cost |
| --- | --- | --- |
| **Size and modification time** | it has the source's size and modification time (within two seconds). | None: both folders are listed, no file is opened. |
| **Size only** | it has the source's size. | None. Use it where the destination does not keep a file's time. A different file of the same size counts as the same. |
| **Contents, read in full** | both files, read in full, are identical. Verification of new copies is controlled separately. | Every existing file is read at both ends. |

A move compares the contents in every mode before it deletes a source whose
copy was already there.

### Engine tuning

These rarely need changing. The automatic modes work within them.

![The Engine tuning section in Custom mode: folder scanners for both sides and for each side, the queue length, buffer size and budget, the two settings for copying a large file in several streams, retry rounds and wait, and the check box for copies inside a file server](assets/screenshots/transfer-guide/defaults-engine-tuning.png)

| Setting | Default | Range | What it does |
| --- | --- | --- | --- |
| **Folder scanners** | 8 | 1–64 | How many folders are read at once at each end. In the automatic modes this is where each side starts; while it is 8 a side may rise to 32 by itself, and any other value is the most either side reads. In Custom it is the number for both sides. |
| **Folder scanners at the source (0 = as Folder scanners)** | 0 | 0–64 | Shown only in Custom mode: the folders listed at once at the source, when it should differ. |
| **Folder scanners at the destination (0 = as Folder scanners)** | 0 | 0–64 | Shown only in Custom mode: the folders made ready and listed at once at the destination. |
| **Maximum queued items** | 10,000 | 128–100,000 | How many found files may wait before folder reading pauses. It bounds memory on a huge tree. |
| **Stream buffer size (KiB)** | 4096 | 64–65,536 | The size of one copy buffer. While it is 4096, a file with a network or cloud drive at either end uses 512 KiB. |
| **Copy buffer budget (MiB)** | 256 | 16–512 | The memory one task may reserve for copy buffers. It also limits how many files can run at once. |
| **Multi-thread cutoff (MiB)** | 64 | 1–16,384 | The smallest file that may be copied in several streams. |
| **Streams per large file** | 0 | 0–16 | Parts of one large file copied in parallel. 0 or 1 turns this off. It is used only when both ends are local fixed disks and verification of copied contents is off. |
| **Retry rounds for the whole task** | 3 | 1–20 | Rounds one failing file gets, the first included. |
| **Wait before retrying (seconds)** | 1 | 0.01–60 | The wait after the first failed try. Later waits double, up to 16 times this value. |
| **Let a file server copy between its own folders** | On | | When both ends of a copy are on the same file server (a NAS), the server copies the file itself instead of sending it through this PC. Verifying copied contents uses the client-side path. Turn it off if a server copies files wrongly. |

A side never reads more than 32 folders at once, whatever these fields hold.

### Forget learned settings

When a task ends, Automatic remembers the number of files that measured best
for that route (which drives, in which direction, and roughly how large the
files were), and the number of folders read at once for each drive. A
remembered number is only where the next task starts; it is measured again.
Nothing is remembered from a Custom task or a task with a bandwidth limit.

**Forget learned settings**, at the bottom of Advanced options, empties that
memory. Use it after the hardware or the network changed and a route seems
stuck at a poor setting. The memory holds no paths, names or file contents.

### Settings for one task

Under **Details** of a row, **Options** opens the same dialog as
**Task transfer options**. What you **Apply** there holds for that task only,
and files already in progress finish with the settings they started with.
**Apply** with nothing changed leaves the task following the defaults. Once
you have changed something, the task keeps all the settings the dialog
showed, for as long as it is queued or running, and later changes to the
defaults do not reach it. **Use defaults** removes the task's own settings again.

![Task transfer options showing transfer speed, replacement recovery, Advanced options, and the Apply, Use defaults and Cancel buttons](assets/screenshots/transfer-guide/task-options.png)

Typical uses: give one large background copy a bandwidth limit while the
others run free, or switch a running task to Conservative when you need the
PC for something else.

## Limits worth knowing

- **Tasks at a time.** At most four tasks run at once. A hard disk, a
  removable drive and an optical disc take one task at a time; any other drive
  takes two. Further tasks are queued and start by themselves.
- **The same destination.** A task whose destination overlaps that of a
  running task waits until that task ends.
- **Files at once.** All tasks together run at most 32 files at once.
- **FAT32.** A file holds at most 4 GiB less one byte. exFAT and NTFS have no
  such limit.
- **Permissions are not copied.** As in Explorer, a copy gets the permissions
  of the folder it lands in. Content, alternate data streams, extended
  attributes, times and the read-only, hidden and system attributes are
  copied. A drive that cannot hold streams or extended attributes (FAT32,
  exFAT, some shares) gets the file without them, and `service.log` says so;
  any other failure to copy them fails a move, which keeps its source, and a
  copy only logs it. An EFS-encrypted file is never copied unencrypted: a
  destination that cannot encrypt it fails that file.
- **Links.** A symbolic link is made again as a symbolic link and a junction as
  a junction, with its reparse type and target kept, a dangling target
  included; what they point to is not copied. No junction is made on a network
  share: that item fails and the rest is copied. A drive mounted into a folder
  is not copied.

[Limits](TRANSFER_TUNING.md#limits) has the full list.

## Questions and answers

**The copy is slow. What should I change?** Usually nothing: open **Details**
and read the tuning line first, which says what Automatic is doing and why. If
**Verify copied contents before finishing** is on, turning it off saves a full
read-back of newly copied data. On a route with millions of small files the time goes into opening and
creating files, not into their bytes, and no setting changes that by much.

**The row says "Saving to disk", or the speed dips for a moment.** Windows
takes a copy's data faster than most drives write it, and now and then the
copy waits for the drive. SumaFile has a large file written out in small
steps so that each wait is short, and says "Saving to disk" when one lasts
longer than a second. Nothing is wrong, and nothing needs changing. With
**Flush to disk before finishing each file** on, a copy also waits at the end
of every file.

**Is a copy safe if the power fails right after it?** With the default
settings a copy finishes each file as soon as Windows has taken its data, as
Windows Explorer does. A file copied in the last moments before a power cut,
or before a drive was pulled out without ejecting it, can then be under its
name and still be incomplete. Turn on **Flush to disk before finishing each
file**, or **Verify copied contents before finishing**, when a copy has to be
on the drive before the file gets its name. A move always waits for the
drive before it deletes a source. Closing SumaFile, or a crash of it, does
not lose what Windows has taken.

**Transfer defaults or Options does not open.** A dialog is open in
another SumaFile window, and SumaFile shows one dialog at a time. The notice
above the buttons of the Transfers window says which one. Answer it, or wait
until it closes, then choose the button again.

**Every run asks about files I know are the same.** Compare contents
when modification times differ. Two files can have the same size and
different bytes. For an rclone mount, configure [Mounted cloud folders](#mounted-cloud-folders)
and check the result with the provider.

**There are hidden files ending in `.sumafile-partial` in my destination.**
Keep partial files, backups and their records together. Ordinary resumable
copies can expire after seven days. An interrupted move may have left its
only remaining copy here. Read [What a transfer can leave in a destination folder](TRANSFER_TUNING.md#what-a-transfer-can-leave-in-a-destination-folder)
before removing anything.

**I closed SumaFile in the middle of a copy.** Reopen **Unfinished
transfers** and check the paths. Resume the intended copy. If no job is
available, compare both folders before choosing what to copy again.

**A file was replaced by mistake.** With "Send files that are replaced to the
Recycle Bin" on (the default) and a drive that has a bin, the old file is in
the Recycle Bin. On a network share or a memory stick there is no bin, and the
old file is gone.

**Can SumaFile delete files found only at the destination?** Ordinary
copies leave them alone. [Mirror sync](USER_GUIDE.md#compare-a-project-with-its-backup)
can remove them. Check the preview, the direction and the deletion count
before running it. Keep an independent backup.

**Where are the logs?** `%LOCALAPPDATA%\SumaFile\operations.jsonl` has a line
for each pass that started and ended, with the files that failed.
`%LOCALAPPDATA%\SumaFile\service.log` has the warnings of the file service.
See [Where failures are recorded](TRANSFER_TUNING.md#where-failures-are-recorded).
The log can also say how long each wait for the drive took: under Settings >
Diagnostics, set "What the file service writes to its log" to "Problems and
what was done" for the waits of a quarter second or longer.
[Checkpoints](TRANSFER_TUNING.md#checkpoints) shows the line.

## Where the pictures come from

Every picture in this guide is taken of the running app by the UI smoke test,
in its `transfer-guide` scenario and in the transfer scenarios beside it. The
folders and files in them are test data the smoke makes on the machine it
runs on, which is why the paths are long and the names plain. To refresh the
pictures after the app changed, one command on Windows takes them and puts
them into the guide's folder:

```powershell
pwsh scripts/update-transfer-guide-screenshots.ps1 -Smoke
```

Every CI run takes them as well, and a run started by hand can open a pull
request with them; [Windows runtime
verification](development/WINUI_RUNTIME_VERIFICATION.md#refresh-the-transfer-guides-pictures)
says how, and what to look at before a picture is committed.

The pictures in the repository now were taken by CI run 48348296171, at commit
`f7d4481`, in its smoke without plugins.
