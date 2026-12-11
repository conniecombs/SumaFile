# Folder sync: mirroring and two-way sync

Date: 2026-12-10. Branch: `WorkingBranch`. Status: draft for the owner's approval.

One of three designs drawn up together on 2026-12-10, with [links](2026-12-10-links-design.md)
and [the context menu editor](2026-12-10-context-menu-editor-design.md). In the agreed order of the
work, sync comes after links stages 1 to 4 and the menu editor's stages 1 and 2.

A second reader went through this document as the one who would have to build it. The answers to
their questions are worked in; the ones the author decided alone are under
[Calls made in this design](#calls-made-in-this-design).

## What is wanted, and why

The owner wants SumaFile to keep two folders the same:

* **Mirroring:** one side is the original; the other is made equal to it, including deleting what
  the original no longer has.
* **Two-way sync:** changes on either side are carried to the other.

Their own case is a WebDAV server mounted as a drive by Air Live Drive and a NAS share, with about
two million images in 300 folders.

The owner decided:

* **Deleted and replaced files** go to the Recycle Bin where the drive has one, and otherwise to a
  dated versions folder at that side's root.
* **Two-way conflicts** are asked about, with an option to use the same answer for the rest.
* **Scheduled and automatic syncing** is not in scope: a sync runs when the user starts it.
* **On a pair's first sync, files of the same size but another time count as the same.** The
  comparison of 9 December found nearly every image of the owner's tree "same size, other time",
  because one side does not keep files' times; taken as different, the first run would copy about
  two million images again. They are listed in the preview as a group of their own that can be
  switched to "copy". The owner accepts that a file edited before the first sync without changing
  its size is missed.

## How it works today

Read on 2026-12-10 at commit `af60ea4`.

* **Compare** (`crates/simplefile-service/src/progress/comparing.rs`, design
  `2026-12-08-compare-by-listings-design.md`) lists each folder once at each side and puts every
  source entry in a class (`crates/sumafile-transfer/src/compare.rs`): missing, different size,
  same size other time, the same, in the way; and counts what only the destination has. It keeps
  counts and at most 100 example paths per class, not full lists. A folder only the destination
  has is counted and not looked into.
* **Copy missing files** and **Copy missing and different files** follow a comparison, through
  the transfer engine, with its journal, pause, cancel and resume, and a saved scan that lets the
  copy skip folders the comparison found finished.
* **How two files are compared:** size and time within two seconds (`SAME_TIME_WITHIN`), or by a
  policy's check mode: `size_and_mod_time`, `size_only`, `checksum`, `ignore_times`.
* **The conflict prompt** already has "Do this for all remaining conflicts".
* **Recycle Bin:** `crates/simplefile-core/src/recycle_bin.rs` `keeps_files(folder)` says whether
  a drive's Recycle Bin keeps what is moved to it (network shares do not).
* **Nothing deletes at a destination**: the comparison's design ruled it out on purpose.
* **The settings database** is SQLite (`rusqlite`, `crates/simplefile-core/src/settings_store.rs`).

## Goals

1. Saved sync pairs: two folders, a mode, and their options.
2. Mirroring, left to right or right to left.
3. Two-way sync, which tells "deleted here" from "new there" by remembering both sides after the
   last sync.
4. Before anything changes, a preview of every action, with deletions and conflicts listed in
   full; actions can be left out row by row.
5. Conflicts answered in the preview, with "use this answer for the rest".
6. Nothing lost: a deleted or replaced file goes to the Recycle Bin or the versions folder, unless
   the pair says to delete for good.
7. Running through the transfer engine as one row in Transfers, with pause, cancel and resume.
8. Millions of files: plans and state on disk, not in memory.

## Not in this design

* Scheduled, automatic or real-time syncing, and syncing while SumaFile is closed.
* More than two folders in a pair.
* FTP/SFTP sites through the plugin; a pair's folders are paths the file service can reach (local
  drives, mapped and UNC shares, mounted drives).
* Copying only the changed parts of a file.
* Permissions, owners and alternate streams beyond what a copy carries today.
* Detecting renames: a renamed file is a deletion and a new file in this version. The deleted copy
  goes to the Recycle Bin or versions folder, so nothing is lost.
* Undo of a whole sync run. The way back is the Recycle Bin and the versions folder; the run is in
  Operation history.

## What must not happen

* Anything is deleted because a side was unreachable, came back empty, or could not be read in
  part.
* Anything is deleted or written outside the pair's two folders, including by following a link.
* A two-way sync takes "never seen before" for "deleted".
* Both versions of a conflict are lost.
* An interrupted sync leaves the remembered state saying a file is in sync when it is not.
* A file changed between the preview and the run is overwritten or deleted on the strength of the
  preview.

## Approaches considered

**Mirroring.**

* **Compare, write a plan, preview it, then run it (chosen).** The plan is what the preview shows
  and what the run does, so nothing happens that was not shown.
* A walk that deletes as it goes, as `robocopy /MIR` does: rejected; there is nothing to preview,
  and deletions mix with copies.

**Telling a deletion from a new file in two-way sync.**

* **A record per pair of both sides after the last sync (chosen).** A file in the record and
  missing on one side was deleted there; a file in neither record nor other side is new.
* Going by times alone ("newer wins"): rejected; it cannot tell a deletion from a file never
  copied.
* Marker files in the synced folders: rejected; it writes into the user's folders.

**Where the record and the plan live.** **SQLite (chosen)**, already used for settings, in
SumaFile's own data folder, one database per pair. JSON was rejected for two million entries.

## The design

### Sync pairs

* **Stored** in the setting `sync.pairs.v1` (part of the whole-configuration export): a list of
  pairs, each with:
  * an ID and a name;
  * left and right folders;
  * the mode: `mirror-left-to-right`, `mirror-right-to-left`, `two-way`;
  * filters: names or patterns to leave out (`*.tmp`, `Thumbs.db`, `node_modules\`), and whether
    hidden and system files are included;
  * how files are compared: **size and time** or **size only**. The transfer engine's checksum
    and full-content modes are not offered for a sync: the plan would have to read every file of
    the same size at both sides before showing anything, which over WebDAV could take days. A
    run's copies are still checked by the transfer setting "Verify copies with a checksum";
  * where deleted and replaced files go: `auto` (Recycle Bin where the drive has one, else the
    versions folder) or `permanent`;
  * how many days the versions folder keeps a run (default 30);
  * the deletion warning threshold (default 20 percent of the files on the side that loses them);
  * what to do with links: keep them as links or leave them out (following links is not offered
    in a sync: it could lead outside the pair).
* **The record of a pair**, kept for both modes, holds each side's own size and time of every
  path as they were when the last run ended. It is not exported: it describes these two folders
  on this PC.

### The plan

A plan is made each time the user previews or runs a pair. It is written to
`%LOCALAPPDATA%\SumaFile\sync\<pair ID>\plan.db` and holds one row per path: the relative path,
the kind (file, folder, link), the size and time on each side, the action, and the recorded
state.

**Changed** means, in both modes, that a side's size or time differs from that side's own size and
time in the record (by the pair's compare mode, times within two seconds). The two sides' times are
never compared with each other once a pair has a record, so a side that does not keep files' times
does not make every file look different.

**Reading the two sides** uses the comparison's engine: one listing per folder per side, the same
scanners, retries and limits. Two things are added for sync:

* folders that only one side has are listed too, so that everything a mirror would delete is
  known;
* every entry is written to the plan, not counted.

**Mirroring.** For mirroring left to right (the other way is the same with the sides swapped):

| Record | Left | Right | Action |
| --- | --- | --- | --- |
| Any | There | Missing | Copy to the right |
| There | Unchanged | Unchanged | None |
| There | Changed | Any | Replace on the right (the old one is kept as a deleted file is) |
| There | Unchanged | Changed | Replace on the right: a mirror undoes changes made on its copy side (the changed one is kept as a deleted file is) |
| None (first run) | There | There, another size | Replace on the right |
| None | There | There, same size and another time | None; recorded. Listed in the group "Same size, other time", which can be switched to "Replace" |
| None | There | There, same size and time | None; recorded |
| Any | Missing | There | Delete on the right |
| Any | A file | A folder, or the other way | Delete on the right, then copy |

**Two-way.**

| Record | Left | Right | Action |
| --- | --- | --- | --- |
| None (first time) | There | Missing | Copy to the right |
| None | Missing | There | Copy to the left |
| None | There | There, same size and time | None; recorded |
| None | There | There, same size and another time | None; recorded. Listed in the group "Same size, other time", which can be switched to "Conflict" |
| None | There | There, another size | Conflict |
| There | Unchanged | Unchanged | None |
| There | Changed | Unchanged | Copy to the right |
| There | Unchanged | Changed | Copy to the left |
| There | Changed | Changed, now the same | None; recorded |
| There | Changed | Changed, different | Conflict |
| There | Missing | Unchanged | Delete on the right |
| There | Missing | Changed | Copy to the left (the changed file wins) |
| There | Missing | Missing | None; dropped from the record |
| There | Became a folder or a file | Unchanged | Delete the old kind on the right, copy the new |
| There | Changed kind | Changed kind | Conflict |

The same with left and right swapped holds for every row. A folder deleted on one side whose
other side holds changed files keeps those files: they are copied back, and the folder is made
again for them.

**On the first two-way sync of a pair** there is no record, so nothing is deleted: the table's
"None" rows apply.

**Names:** on Windows names are compared without regard to case, as the comparison does. Two
names on a side that differ only by case and meet one name on the other side are a conflict.

### Safeguards, checked while the plan is made

* **A side that cannot be reached** (its root is missing or cannot be listed) stops the plan;
  nothing is planned.
* **A folder that cannot be listed** at either side: nothing below it is deleted, copied over or,
  in two-way, taken as deleted; its record rows are kept as they are. The preview names it.
* **A side whose root came back empty** while the other side or the record has files stops the
  plan with "The left folder is empty. It may not be connected." The preview offers to go on for
  this run only.
* **The deletion warning:** a plan that deletes more than the pair's threshold shows a warning,
  and Run then asks a second time.
* **Leftovers of SumaFile** (partial files, ownership records), the versions folder and the
  filters' exclusions are never copied or deleted.
* **Links** are never followed in a sync.

### The preview

A window like the comparison's result, for one plan:

* **A summary:** how many files and bytes go each way, how many are deleted on each side, how many
  conflicts, how many folders could not be read.
* **Lists** of every action, searchable and paged from the plan database, one tab each: copies to
  the right, copies to the left, deletions on each side, conflicts, and on a first run "Same size,
  other time". Each row can be left out of the run, and the "Same size, other time" group can be
  switched as a whole or row by row.
* **Conflicts**, two-way only: each row shows both versions (size, time) and has the answers
  **Keep left**, **Keep right**, **Keep both** (the right one is renamed
  `name (conflict YYYY-MM-DD).ext` and both names go to both sides) and **Skip**. Answering one
  offers "Use this answer for the rest". Run is enabled when every conflict has an answer or is
  skipped.
* **Run** starts the run.

**Preview and Run in the Sync window.** Preview always makes a plan and shows it. Run makes a plan
and starts it at once only when the plan does nothing but copy files that are missing on the
other side; any replacement, deletion, conflict, unreadable folder or safeguard opens the preview
instead, with Run in it.

### The run

* **One row in Transfers**, "Sync <pair name>", with the engine's pause, cancel, resume and
  journal. The order: folders made, copies to the right, copies to the left, deletions last.
* **Each action checks its file first** against the plan's size and time on both sides. A file
  that changed since the plan is not touched and is reported as "changed since the preview". If
  the user starts the run again, a new plan is made.
* **When the Recycle Bin refuses a file** (too large for it, or full), it goes to the versions
  folder instead.
* **Changing a pair's folders, filters or mode** clears its record; the next run is a first run
  again.
* **Deleted and replaced files**, by the pair's option:
  * `auto`: to the Recycle Bin where `keeps_files` says that side's drive keeps files; otherwise
    moved to `<side root>\.sumafile-versions\<YYYY-MM-DD HHMM>\<relative path>` (a rename on the
    same drive, so fast), a folder with the hidden attribute;
  * `permanent`: deleted, after the preview said so in red.
* **Versions older than the pair's days** are removed at the start of each run of that pair, only
  dated run folders inside `.sumafile-versions`, never anything else.
* **The record** is updated row by row as each action is done, in the same database, so
  an interrupted run leaves the record true for what was done and unchanged for the rest; the
  next plan finds the rest again. Rows with no action are refreshed when the run ends.
* **A conflict that appears during the run** (a file changed after the plan, on both sides) is
  asked with the existing conflict prompt and its "Do this for all remaining conflicts".
* **Operation history** gets one entry for the run, with its counts and where the deleted files
  went.

### The Sync window, and where it is started

* **A window, Sync** (from the toolbar's Tools and the command palette): the saved pairs with
  their mode and last run, buttons New, Edit, Remove, Preview and Run, and the pair form.
* **From the comparison's result:** a button "Mirror to the other pane" makes one plan with a root
  for each compared item: each selected folder is mirrored onto the folder of its name in the other
  pane's folder, and each selected file is copied there when it is missing or different. Nothing
  else in the other pane's folder is touched. No pair is saved unless the user asks to. A plan can
  therefore hold several roots, which stage 1 provides for.
* **From Send to:** "Sync with the other pane…" opens the pair form filled with both panes'
  folders.

### Stages

1. Pairs, the record, mirroring (plan, safeguards, preview, run, Recycle Bin and versions
   folder).
2. Two-way sync (the two-way table, conflicts).
3. The entry points from the comparison's result and Send to, and the history.

## Tests

* The two tables as plain functions with a test per row, swapped sides included.
* Each safeguard on temporary folders: an unreachable root, a folder that cannot be listed, an
  empty root, the deletion warning, filters, SumaFile's leftovers, links not followed.
* Mirroring and two-way end to end on temporary folders, including a file changed between plan
  and run, and an interrupted run that resumes and leaves the record right. The crash-point
  coverage test covers the new file operations.
* The versions folder: moves, the dated folder, the cleanup that removes only dated run folders.
* A plan of a million made-up rows written and paged without holding it in memory.
* The UI smoke: the Sync window, a pair on temporary folders, the preview with a conflict and its
  answer for the rest, the run, and the visibility check.
* New integrity rules: "A sync never deletes below a folder it could not read", "A sync never
  deletes or writes outside its two folders", "The first two-way sync of a pair deletes nothing",
  "A file changed since the preview is not touched by the run".

## What is left to the builder

The plan database's tables and indexes, the preview's paging, the window's layout, the history's
look, the progress texts, and how the plan pass reuses the comparison's scanners.

## Calls made in this design

Decided by the author, not by the owner:

* Renames are not detected in this version.
* No Undo of a whole run; the Recycle Bin, the versions folder and the history are the way back.
* Replaced files are kept like deleted files, not only deleted ones.
* Following links is not offered in a sync.
* The deletion warning's default is 20 percent, and versions are kept 30 days by default.
* Mirroring keeps a record too, so that after the first run a file counts as changed only when it
  changed on its own side.
* Plans and records are SQLite databases in SumaFile's data folder, one per pair; records are not
  exported.
* "Keep both" renames the right side's version.
* A pair's folders are paths the file service can reach; the FTP/SFTP plugin is not covered.
* Sync offers "size and time" and "size only", not checksum or full-content comparison.
* Run starts without the preview only for a plan that only copies missing files.
* "Mirror to the other pane" mirrors each compared item onto its namesake, not the two panes'
  folders.
* A file the Recycle Bin refuses goes to the versions folder; changing a pair's folders, filters
  or mode clears its record.
