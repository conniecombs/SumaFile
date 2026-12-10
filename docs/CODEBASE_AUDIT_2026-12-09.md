# SumaFile code audit, 2026-12-09: verification and fixes

This is the record of what became of the 85 findings of the code audit of
9 December 2026, which was made of commit `dc4caa5` on `WorkingBranch`. Each
finding was first checked against the code, and then fixed where it held.

## Result

| | Findings |
| --- | --- |
| Confirmed | 79 |
| Partly right | 5 (F07, F33, F36, F39, F57) |
| Not decided by reading | 1 (F80) |
| Refuted | 0 |
| Fixed | 81 |
| Not changed | 4 (F42, F43, F80, F85) |

The findings were confirmed by reading the code, not by running it, with one
exception: F60 was reproduced with git. The report's severities were often
higher than the code supports; the table keeps the report's own.

The fixes are in four commits on `WorkingBranch`: `44ccc9e`, `d451370`,
`a00252d` and the commit that adds this document.

## How the fixes were checked

- Each fix has a test that fails without it, beside the code it tests. A fix
  in the Windows-only app, which is not compiled or run outside Windows, is
  pinned by reading its source in `scripts/tests/audit-20261209.test.mjs`,
  and its decision is in tested shared code where it has one.
- On Linux: the Rust workspace and C# suites match their baselines there, the
  lint for the Windows target is clean, and the script tests and repository
  checks pass.
- **Not run on Windows here.** The CI run of each push is the first build and
  run of these changes on Windows. In particular nothing here could try: the
  installer change and its smoke (F15, F16), alternate streams on a retried
  move (F04), the contrast-theme check (F78), the Settings window's minimum
  size (F81), the command palette's focus cycle (F79), the preview reload
  (F58), and the FTP provider against a server (F72, whose rule is tested and
  whose wiring is not).

## What was not changed

- **F42** and **F43** are costs, not defects, and each fix would change an
  order of events that a run on Windows has to judge.
- **F80** is not decided. Microsoft's documentation supports the report, and
  common sample code assumes the opposite.
- **F85** needs a change to a XAML template that could not be built here.

## Every finding

Severity is the report's. "Partly" means the mechanism was real and its
consequence smaller than reported; what was fixed is the real part.

| Finding | Severity | Title | Verdict | Outcome |
| --- | --- | --- | --- | --- |
| F01 | Critical | Retrying a move can delete a newer file saved at the source path | Confirmed | Fixed. A retried move compares source and destination through one handle on the source and deletes only the version it compared. |
| F02 | Critical | Resuming a checksum-verified move can delete a source whose newer prefix was never copied | Confirmed | Fixed. A continued move is no longer verified by blocks; the whole destination is compared before the source goes. |
| F03 | Critical | Custom thumbnail cache can evict unrelated user files | Confirmed | Fixed. The cache counts, evicts and clears only files it wrote, told by their name and place; the marker file is no longer trusted. |
| F04 | High | A retried move can drop NTFS named streams even when both volumes support them | Confirmed | Fixed. A retried move copies the alternate streams before the source is deleted. |
| F05 | High | Multistream copies can publish ranges read from different versions of a source | Confirmed | Fixed. Each stripe of a multistream copy checks that it opened the file the copy opened. |
| F06 | High | Retry bypasses a failed durability check before deleting a move source | Confirmed | Fixed. The retry flushes the destination under its final name before the source is deleted. |
| F07 | High | Undo skips files newly added during a merge under a replacement rule | Partly | Fixed for what was real. Undo leaving such files out is deliberate and loses nothing; the message and the guide now say that a transfer allowed to replace files is not recorded for Undo. |
| F08 | High | Moving a folder into an archive can erase omitted links | Confirmed | Fixed. A folder that holds a link is not moved into an archive. |
| F09 | High | Replacing a local file from an archive can destroy the previous destination on failure | Confirmed | Fixed. The old destination is moved aside and put back when the replacement fails. |
| F10 | High | Duplicate hard-link action can overwrite a valid copy with changed content | Confirmed | Fixed. The file service checks the whole group itself before it links, and links only to a copy that is unchanged. |
| F11 | High | Duplicate deletion uses a stale verification after the confirmation dialog | Confirmed | Fixed. The groups are checked again after every confirmation, and only what passes is acted on. |
| F12 | High | A failed built-in archive create leaves a partial file at its final name | Confirmed | Fixed. A built-in archive is written under a temporary name and takes its final name when it is whole. |
| F13 | High | Built-in archive creation reports success for disappeared selected inputs | Confirmed | Fixed. An archive is not made without one of its selected inputs. |
| F14 | High | Remote folder retry resubmits children that already finished | Confirmed | Fixed. Retry names the files an earlier try brought, and the backend leaves those alone instead of meeting them as conflicts. |
| F15 | High | NSIS uninstall recursively removes unrelated files in a custom installation folder | Confirmed | Fixed. The setup refuses a folder that is not empty and is not a SumaFile installation. |
| F16 | High | Opening the NSIS setup can terminate another running copy before the user chooses to install | Confirmed | Fixed. Running copies are ended when the installation begins, not when the setup opens. |
| F17 | High | Recycle Bin restore can overwrite a newly arrived destination during its copy fallback | Confirmed | Fixed. A restore that has to copy never replaces what is there and removes its own partial copy. |
| F18 | High | Move to Recycle Bin permanently removes writable archive members | Confirmed | Fixed. Archive members are deleted through the archive's own delete, with its own confirmation. |
| F19 | High | Advanced Rename returns the wrong paths for sibling name chains | Confirmed | Fixed. A batch rename maps only the folders an entry's source was below. |
| F20 | High | Undo New File can recycle a different file that acquired the name | Confirmed | Fixed. Undo removes the new file only while it is still the file that was created (new IPC method `file_identity`). |
| F21 | Medium | A committed same-volume replacement move disappears from the success receipt after a cleanup failure | Confirmed | Fixed. A leftover that cannot be cleared away is logged, and the move is reported as made. |
| F22 | Medium | Compare to other pane silently drops case-distinct destination siblings | Confirmed | Fixed. The comparison's table keeps every spelling of a name. |
| F23 | Medium | A new edit can leave an old redo action available | Confirmed | Fixed. The Undo stack is guarded, and an action recorded while Undo ran is not buried below the Redo entry. |
| F24 | Medium | Remote bulk delete loses partial-success information | Confirmed | Fixed. A delete that fails part-way reads the folder again. |
| F25 | Medium | Opening a remote folder with a trailing space targets a different name | Confirmed | Fixed. A listed remote path is no longer trimmed; only typed text is. |
| F26 | Medium | Interrupted settings import can leave a mixed configuration and weaken undo on retry | Confirmed | Fixed. A failed import puts back what it wrote, and an unfinished import keeps the earlier backup. |
| F27 | Medium | An interrupted nightly publication can leave stale release notes indefinitely at an unchanged commit | Confirmed | Fixed. The nightly release uploads and edits before it moves the tag. |
| F28 | Medium | The in-app update action upgrades a different installation for MSI and portable users | Confirmed | Fixed. The in-app update is offered only to a copy the NSIS setup installed, and upgrades the folder that copy runs from. |
| F29 | Medium | Restore Selected discards partial successes when one Recycle Bin item fails | Confirmed | Fixed. A partly finished restore reports "N of M", refreshes the panes and keeps what was restored. |
| F30 | Medium | Pack into Folder drops undo for files moved before a later failure | Confirmed | Fixed. A pack that fails or is cancelled part-way gets its Undo step and refresh for what it moved. |
| F31 | Medium | Assigning a label can clear a different file's label in a case-sensitive folder | Confirmed | Fixed. Labels go by exact spelling when another spelling names another file, in the store and in the UI's map. |
| F32 | Medium | A partly successful Recycle Bin action loses Undo for its successes | Confirmed | Fixed. A partly finished trash records Undo for what went. |
| F33 | High | A completed bulk transfer can exceed the terminal IPC receipt limit | Partly | Fixed for what was real (it takes several hundred thousand selected items). Receipts too large for one reply go ahead of it in pieces (event `transfer-results`). |
| F34 | High | Concurrent recovery callers can tear down the service that just reconnected | Confirmed | Fixed. A reconnect restarts the service only when it is still the one the caller saw fail. |
| F35 | High | A completed background enumeration can resurrect rows removed by the watcher | Confirmed | Fixed. A folder read for a refresh is dropped when the view's rows were set from the disk after the read began, and is read again; a dropped read is not cached. |
| F36 | Medium | Overlapping folder opens can supersede a newer pane navigation | Partly | Fixed for what was real (a spurious error and a view left open; wrong rows were already guarded). The open's ticket is taken on the session loop, and close revokes an open under way. |
| F37 | Medium | Cancelling a queued IPC request can still send it and delay completion | Confirmed | Fixed. A call cancelled while it waits for the write lock ends at once and is never sent. |
| F38 | Medium | Large binary replies make two avoidable full-payload copies | Confirmed | Fixed. Payloads are passed by value, a large frame is written by itself, and a batch's size is checked before a frame is added. |
| F39 | Medium | The media-helper timeout starts only after a blocking pipe write | Partly | Fixed for what was real (the wait was bounded in all but one case). The time limit counts from before the write, and the helper's watcher ends a helper whose write is overdue. |
| F40 | Medium | Settings database contention blocks unrelated requests on the same pipe | Confirmed | Fixed. Settings are read and written on a lane that runs in arrival order, off the session loop. |
| F41 | Medium | Leaving a search can leave the Rust filesystem walk running | Confirmed | Fixed. Leaving a search stops it in the file service. |
| F42 | Medium | Filesystem search sends every result record twice | Confirmed | **Not changed.** The second copy is about 100 to 200 KB for a search at its result limit; removing it means changing what the terminal reply holds, on both sides. |
| F43 | Medium | One watcher update copies the whole pane on the shared pipe reader | Confirmed | **Not changed.** The copy is what keeps a reader's snapshot of the rows safe. Moving the apply to a worker changes its order against page replies, which needs a run on Windows to judge. |
| F44 | High | Paste can move files into a pane the user switched to after pressing Ctrl+V | Confirmed | Fixed. Paste settles its destination before it waits for the clipboard. |
| F45 | High | Git file-list commands can act on the workbench selection | Confirmed | Fixed. A Git command the host runs with files named acts on those files; the workbench's own rows are for its own buttons. |
| F46 | High | Unstaging a Git rename can leave the old path staged for deletion | Confirmed | Fixed. Unstaging a rename takes back both of its names. |
| F47 | Medium | The pane comparison says there is nothing to copy when empty directories are missing | Confirmed | Fixed. A source folder the destination lacks counts as missing, also when it is empty, and the copy is offered for it. |
| F48 | Medium | Same-size edits within a second can return an obsolete disk thumbnail | Confirmed | Fixed. The disk thumbnail's key uses the whole modified time. |
| F49 | Medium | Compare Files labels byte-different text files identical | Confirmed | Fixed. Files are identical only when they are the same; lines that match with other line endings are worded as such. |
| F50 | Medium | A late directory chunk can restore the previous folder's path and rows | Confirmed | Fixed. A listing chunk checks the navigation token under the gate. |
| F51 | Medium | A failed request from a hidden right pane can disable the left pane's listing view | Confirmed | Fixed. The fallback is bound to the pane the work was queued for. |
| F52 | Medium | Reopen Closed Tab can discard a tab's navigation history | Confirmed | Fixed. The closed tab comes back with its history when another tab shows its folder. |
| F53 | Medium | Indexed searches disregard the requested maximum depth | Confirmed | Fixed. Results deeper than the walk would go are dropped, and more rows are asked of the index when a depth applies. |
| F54 | Medium | An index-provider setup failure looks like a successful search with no matches | Confirmed | Fixed. An index that cannot be asked is reported as such, and the folder is walked instead. |
| F55 | Medium | Git workbench can report a clean tree after a status failure | Confirmed | Fixed. A status git could not read carries the failure, and the workbench shows it instead of "Working tree clean." |
| F56 | Medium | Remote upload totals count subfolders as files | Confirmed | Fixed. An upload's totals count files only. |
| F57 | Medium | Import or Undo Import can discard unrelated unsaved settings edits | Partly | Fixed for what was real (the page already said an import replaces unsaved changes). Import and Undo now ask first. |
| F58 | Medium | An edited file can keep its old contents in the preview pane | Confirmed | Fixed. The preview loads a changed file again once it has been left alone, if it is another file by size or time. |
| F59 | Medium | A symbolic-link thumbnail can survive changes to the actual image | Confirmed | Fixed. A thumbnail of a link is stamped by what the link leads to. |
| F60 | Medium | Unstage fails for an edited addition before the first Git commit | Confirmed | Fixed. Unstage before the first commit takes an added file that was edited since. |
| F61 | Medium | ZIP members whose names differ only by case collapse into one row | Confirmed | Fixed. Archive members whose names differ only by case are listed apart. |
| F62 | Medium | Save as smart folder can persist an old query under a new folder | Confirmed | Fixed. A search that was left has no executed query to save. |
| F63 | Medium | Reopening the second pane can show files that no longer exist | Confirmed | Fixed. Showing the second pane again lists its folder anew. |
| F64 | Low | A transient Undo Import failure disables its retry button | Confirmed | Fixed. The Undo button is refreshed whatever came of the undo. |
| F65 | Low | Duplicating a profile with an 80-character name reports success without saving the copy | Confirmed | Fixed. Room is made for the number in a name at the limit, and names are compared as they are stored. |
| F66 | Low | Settings import accepts a cache limit that its readers cannot use | Confirmed | Fixed. Whole-number settings are validated on import. |
| F67 | Medium | Comparing a single file enumerates the entire destination directory before producing its result | Confirmed | Fixed. Up to four selected items are asked for by name; more are answered from one listing. |
| F68 | Medium | Pause and Cancel can wait through an entire destination listing | Confirmed | Fixed. The destination lister and the comparison's source loop wait out a pause and end on a cancel every 256 entries. |
| F69 | Medium | Label maintenance scans the entire label catalog for an unrelated move or delete | Confirmed | Fixed. Only the labels at and below the changed paths are read. On Windows the store still looks at every row, without handing each to the program; an index for it would need a change to the store's schema. |
| F70 | Medium | Search reconstructs every earlier result row for every new batch | Confirmed | Fixed. A batch that only adds results gets rows for the new results alone. |
| F71 | Medium | Permanent bulk delete refreshes the folder and tag state once per item | Confirmed | Fixed. Several items are deleted with one refresh of the panes, also after a failure or a cancel part-way. |
| F72 | Medium | FTP uploads repeatedly enumerate the growing destination directory | Confirmed | Fixed. "Not there" is answered from the folder's last stat listing for 30 seconds, kept up with the session's own changes; a name that is there is always listed again. |
| F73 | Medium | Large remote transfers build the on-screen history in quadratic time | Confirmed | Fixed. A finished transfer's rows are written in one pass, and the history keeps 2,000 rows. |
| F74 | Medium | 7-Zip create/add cannot cancel its preliminary size walk | Confirmed | Fixed. The size walk asks about a cancel at every entry. |
| F75 | Medium | Rapid video selection can queue obsolete frame decodes behind the latest selection | Confirmed | Fixed. A frame request that was sent is waited for, so the pane's one slot stays taken while the service works. |
| F76 | Medium | Transfer completion and Retry repeatedly rescan and normalize selected paths | Confirmed | Fixed. The three scans ask a set in which each path is made comparable once. |
| F77 | Medium | Browsing successive TAR.GZ folders repeatedly inflates the whole archive | Confirmed | Fixed. The members of the two tar archives browsed last are kept for the file as it was read, and forgotten when the program rewrites it. |
| F78 | High | Code-created file-row and preview brushes ignore Windows Contrast themes | Confirmed | Fixed. The contrast-theme check runs again at most once a second instead of never. |
| F79 | Medium | The command palette permits tab switches behind its overlay | Confirmed | Fixed. No shortcut reaches the window behind the open palette, and Tab cycles within it. |
| F80 | Medium | Restoring a window can move it onto the wrong monitor | Not decided | **Not decided, not changed.** It depends on whether Windows reports a monitor's work area in desktop coordinates. Closing and reopening the app on a right-hand monitor settles it. |
| F81 | Medium | A small Settings window can put Save and Cancel outside the client area | Confirmed | Fixed. The Settings window cannot be made smaller than its content and frame; on a display smaller than that, the content's minimum is lowered to what the display holds. |
| F82 | Low | The preview toolbar's Show action can hide the preview rail | Confirmed | Fixed. With the preview shown as a rail the button is named "Hide preview rail". |
| F83 | Low | Collapsed sidebar sections still announce the action as Collapse | Confirmed | Fixed. Each section button is named "Expand ..." or "Collapse ..." for what a click does now. |
| F84 | Low | Advanced Rename’s pane widths can only be adjusted with a pointer | Confirmed | Fixed. Ctrl+Alt+Left and Ctrl+Alt+Right move the divider and Ctrl+Alt+0 resets it. |
| F85 | Low | Copy path in transfer details has no keyboard invocation | Confirmed | **Not changed.** It needs the details' lines to become focusable controls, a change to their template that could not be built or tried here. |
