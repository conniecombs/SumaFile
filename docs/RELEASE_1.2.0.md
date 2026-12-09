# SumaFile 1.2.0 Release Notes

Prepared November 29, 2026 for Windows x64.

This release has three parts. SumaFile now makes its own thumbnails for many
more picture formats and decodes video thumbnails on the graphics card, each
in a program of its own. The file lists, tabs, breadcrumbs, the sidebar and
the FTP/SFTP manager take the mouse the way Explorer does: a drag-select that
scrolls, drops onto tabs and breadcrumbs, middle-click, the side buttons. And
it fixes the open medium-severity findings of the
[November 23 code audit](CODEBASE_AUDIT_2026-11-23.md) and the ways a transfer
could lose a file or stop for good that two reviews of the transfer engine
found. What is still open is in the [roadmap](ROADMAP.md). The complete list
of changes is in the [changelog](CHANGELOG.md).

## Thumbnails and previews

- **More picture formats.** SumaFile makes its own thumbnails and previews
  for Photoshop (PSD and PSB), OpenEXR, Radiance HDR, JPEG XL, TIFF, SVG, DDS,
  Targa, QOI, PNM, Krita and OpenRaster, whatever codecs Windows has. Camera
  RAW files show the preview the camera stored in the file, turned the way
  the camera was held; the raw sensor data is not developed.
- **A decoder cannot take the app down.** These formats are decoded in a
  separate program, `sumafile-media.exe`, which starts when one is needed and
  stops when idle. A file that crashes or hangs a decoder costs only its own
  thumbnail, and is not tried again until it changes. Their thumbnails load
  in a queue of their own, so a slow Photoshop file does not hold up the
  JPEGs beside it.
- **Video thumbnails on the graphics card.** Where Windows has a hardware
  decoder for a video's format, the graphics card decodes and scales the
  frame. Video thumbnails are made in a separate program,
  `sumafile-video.exe`, so a video that hangs a decoder or crashes a graphics
  driver costs only its own thumbnail. They are kept in the thumbnail cache;
  they used to be made again after every restart.
- **A switch and a count.** Settings, Storage & Cache has **Use the graphics
  card for video thumbnails**, on by default. Under it SumaFile says how many
  video thumbnails the graphics card and the processor decoded since it
  started, and why the processor was last used.
- **Network videos** load their thumbnails one at a time in a queue of their
  own, and a thumbnail still queued when its folder is left is not made.
- **Quick Look** shows where the item is among the pane's files ("3 of 12"),
  zooms a picture (+, -, 0, Ctrl with the wheel), offers Source | Rendered
  for Markdown, HTML, CSV and JSON, and steps with Left and Right also while
  a text file has the focus. It shows a PDF with the preview pane's
  restrictions, and releases the file when it closes or moves on.
- `.gitignore`, `.env`, `.npmrc` and other files named only by an extension
  are previewed as text. PDF titles stored as UTF-16 are shown correctly. A
  Photoshop file in the preview pane shows its picture.
- The conflict dialog shows a small picture of each side when the two files
  are pictures.
- Properties of a compressed tar archive decompress at most 64 MiB to count
  entries, and say so when the count covers only the start of the archive.

## File lists, tabs and the window

- **Drag-select.** A selection rectangle works in the Details view, scrolls
  the list when the pointer nears the top or bottom edge and when the wheel
  is turned, and keeps every row it has passed selected. It can start on the
  empty part of a row, so one can start in a folder whose rows fill the pane;
  the icon and the name still drag the row.
- **Drops.** Files can be dropped onto a tab, a breadcrumb or a sidebar
  entry, and go into its folder. While files are dragged over a folder's row,
  that row is marked; the pane's border is marked only when they would go
  into the pane's own folder.
- **Mouse.** A middle-click on a folder, a breadcrumb or a sidebar entry
  opens it in a new tab. The side buttons go back and forward. A tab can be
  dragged along its strip, or moved with Ctrl+Shift+PageUp and
  Ctrl+Shift+PageDown.
- **Typing.** The omnibar suggests folders and commands as you type, and its
  list works from the keyboard. Typing a name in a file list selects the
  match in the list you typed into, including a list of search results. F2
  renames in place in the List, Tiles and Content views as well.
- **Columns.** A Details column can be moved by dragging its header or from
  the header's menu.
- **Window.** SumaFile opens where it was closed: the same screen, the same
  size, maximized if it was.
- **Folders that change.** A file renamed outside SumaFile keeps its
  selection. When the folder a pane shows is deleted, renamed or moved, the
  pane goes to the nearest folder above it that still exists and says so.
  A burst of changes too large for Windows to list makes the folder be read
  again; it used to end the watching of that folder silently.
- **Search.** The result list keeps its scroll position and selection while
  a search is still finding files.
- **Labels** stay with a file or a folder that is renamed or moved.
- Alt+P opens the preview pane on a narrow two-pane window. Ctrl+1 to Ctrl+9
  no longer switch tabs behind an open dialog. After the file service
  restarts, large folders are read in pages again.

## Archives, Git and FTP/SFTP

- **ZIP.** Deleting, renaming, adding files or folders, and copying or moving
  an entry within a ZIP no longer unpack the archive and compress it again.
  The entries that stay are copied as they are stored, so the change takes
  about as long as copying the archive.
- **Git.** The diff preview is coloured. The Git panel has a commit message
  box; with a message in it, Commit commits at once.
- **FTP/SFTP manager.** A click selects a folder and a double-click opens it.
  The remote folder box takes a typed path. The lists have a Size column, a
  header, local dates, keys (F2, Delete, F5, Backspace, Ctrl+Shift+N) and a
  right-click menu. Files are uploaded and downloaded by dragging between the
  two lists, and uploaded by dragging from Explorer or a SumaFile pane. The
  gaps between the lists are splitters.

## Transfers

- **Pause and Resume.** A running copy or move can be paused from its row in
  the Transfers window and resumed from where it stopped. A paused task lets
  the next task in the queue start.
- **A queue for each drive.** A hard disk, a USB stick and an optical disc
  take one transfer at a time, an SSD or a share two, and four run at most.
- **Conflict rules.** A conflict can be answered with "Replace if the copied
  file is newer" or "Replace if the files are different", for one file or for
  all that remain.
- **A folder copied again.** Files already at the destination and up to date
  are not asked about; they count as done in the progress bar and size while
  the copy runs, and only files that changed are asked about.
- **Large files are continued.** A file of 64 MiB or more that stops
  part-way (a failed read or write, a drive that dropped out, a full
  destination, SumaFile closing, a crash, a power loss) is kept under its
  temporary name and goes on where it stopped: on the task's next try, with
  **Retry** on its row, with **Continue** at the next start, or when the
  same copy is started again. A complete file that could not be renamed
  because another program had it open is renamed on the next try and not
  copied again. **Cancel** deletes, and kept files nobody continues are
  cleaned up after 7 days. See [Large files are
  continued](TRANSFER_TUNING.md#large-files-are-continued).
- **Closing stops transfers.** Closing SumaFile used to cancel its
  transfers. It now stops them, and the next start offers each one that was
  running to be continued: everything that was selected for it, with large
  files going on where they stopped. A transfer that was still waiting in
  the queue is not offered.
- **Continue after a crash.** The message that an interrupted transfer was
  cleaned up has a Continue button, which copies or moves what was left.
- **A drive that drops out.** A transfer waits for a USB drive that was
  pulled out, or a share that went offline, and goes on when it is back. A
  different drive under the same letter gets nothing written to it.
- **Before a transfer starts.** SumaFile checks the destination first and
  says, in a dialog with Cancel and Continue anyway, when it cannot write
  there, when the free space is not enough, or when files are larger than a
  FAT32 drive can hold. Such a file is refused before it is copied instead of
  failing after 4 GB, and a drive that fills up during a transfer stops the
  task instead of failing every remaining file; Retry goes on after room was
  made.
- **Replaced files can be got back.** A file that Replace replaces goes to
  the Recycle Bin, where its drive has one. The switch is in the transfer
  options and is on.
- **Checksum mode reads the drive.** The copy is read back without the
  Windows cache.
- **A faster checksum.** Checksum mode hashes with BLAKE3 in place of
  SHA-256, which took about half the processor time for each byte where it
  was measured, and hashes a large piece on several cores (at most four, with
  one left over), so that between fast SSDs the copy is held up less by the
  processor.
- **A file server copies between its own folders.** A copy between two
  folders of the same NAS or server no longer sends every byte through this
  PC: the server is asked to copy the file itself, as Windows' own copy
  does. On by default; Checksum mode does not use it.
- **Large files can bypass the Windows cache.** A switch under Advanced, off
  by default: a file of 64 MiB or more is copied without the Windows cache,
  as `robocopy /J` does. It keeps a very large copy from filling memory;
  whether it is faster depends on the drives.
- **Bandwidth limit.** Large files no longer stand still until every small file
  is done. The files being copied take turns at the limit, and tasks running
  at the same time share it: two tasks limited to 10 MB/s use 10 together,
  not 20.
- **What a copy keeps.** A copied file keeps its alternate data streams, among
  them the mark Windows puts on a downloaded file, so a copied download still
  asks before it is run. Files and folders keep their Hidden and System
  attributes, and folders their creation time. A file whose name is 255
  characters long can be copied; names longer than about 214 characters
  failed.
- **Many small files.** Copying them is about 1.8 times as fast in a test on
  an NVMe SSD (3,000 files of 4 KiB into one folder: 1,199 a second before,
  2,139 now). A transfer keeps one record per destination folder instead of
  one per file.
- **Moves between drive letters.** A move from a `subst` letter into its
  folder's drive, from a mapped drive to its share's path, or between two
  letters of one volume renames the files instead of copying them.
- **Same-drive moves.** A moved file is no longer read back after it is renamed,
  which saves several requests per file on a network share. A file that another
  program holds open is reported as busy; before, it was copied whole and the
  source could not be deleted, leaving the file in both places.
- **Write directly to the destination.** The option no longer applies to a file
  that replaces an existing one. Such a file is copied under a temporary name
  first, so a failed or cancelled Replace leaves the existing file as it was.
- **After a crash, a kill or a power cut.** SumaFile cleans up when it next
  starts, instead of waiting for the next transfer into the same folder. Once
  the first folder is shown it looks into the folders of every transfer that
  did not end, finishes moved files whose last step was lost, puts back
  originals that a Replace had moved aside and removes partial files, also
  those that no record names. The message bar says once what was done and
  names any file that was kept because it may be the only copy. A transfer
  whose folders cannot be reached is named once, by where it went, and looked
  at again at each start; a folder that could not be cleaned up is named
  apart, as a warning.
- **Interrupted moves.** A moved file whose final rename did not survive a
  power loss lay under its `.sumafile-partial` name with its source already
  deleted, and the next transfer into the folder deleted it. Such a file is
  now kept, and gets its final name when it is complete. A move to another
  drive also forces each file to disk under its final name before it deletes
  the source, so that a power loss cannot keep the delete and lose the
  rename. A file replaced by a move within one drive is recorded first, so a
  stop between its two renames is undone at the next start.
- **USB sticks and memory cards.** An interrupted Replace on a FAT32 or exFAT
  drive is recovered. Before, the original stayed hidden under a backup name
  and the file's own name stayed empty.
- **Retries.** After a failed write, a failed flush or a checksum mismatch a
  file is copied again from its first byte instead of being continued. A
  retried move compares the two files in full before it deletes a source
  whose copy it finds at the destination. A retried item that cannot be
  started fails by itself, and two conflicts with the same destination can no
  longer both be answered with Replace.
- **Recovery.** What an interrupted transfer of 1.1.5 or earlier left is
  recognised and cleaned up. One damaged line in a record no longer keeps
  recovery away from the other files the record names. A record that names
  nothing is deleted after a day, and no longer makes every later transfer of
  its file fail with "File exists" until then.
- **Errors inside the service.** An internal error while one file is copied
  fails that file and the task carries on; it could stop the task for good.
- **Logs.** `service.log` gets the service's warnings, such as each retried
  try with its reason. `operations.jsonl` records, for each transfer, its
  duration, bytes and files and every item that failed, and is kept to 4 MiB.
- **Fewer calls per file.** A small file copied into a new folder costs 15
  calls to Windows instead of 22, one of them the look for its streams. The
  gain in speed has not been measured on Windows yet.
- **Files at once after a retry.** A file retried again and again halves the
  number of files copied at once a single time; many files failing halve it
  again each time their number doubles. A number that retries forced down is
  not remembered for the route.
- **Progress.** While several files run at once, a row names one and counts
  the rest, and Details lists the files under the folder each comes from. The
  speed is measured on the bytes written, so skipped files count toward the
  percentage but no longer raise the speed. When nothing is written for a
  while, the speed reads "Calculating speed" instead of the last value.
  "Finishing" is shown for the last file and the folders' times until the
  task ends.
- **Moves that leave files behind.** Deciding which source folders stay after a
  move with many skipped or failed files took time in proportion to folders
  times files. A tree of 8,000 folders with 80,000 skipped files took 43 seconds
  at this step in a test and now takes 0.1.
- **Memory and threads.** The copy buffer cache no longer fills with buffers
  of sizes that are never asked for again. A transfer starts a copy thread
  when a file needs one instead of thirty-two before the first file.
- **Copy to other pane, Move to other pane.** The command acts on the pane that
  was the other one when it started, and is refused when both panes show the
  same folder.

## Plugins, shortcuts and accessibility

- **A plugin's backend answers only SumaFile.** Each time SumaFile starts a
  backend it gives it a new secret, and the backend answers no connection
  that does not present it. The bundled plugins have this. Plugin authors:
  see [Launch token](PLUGINS.md#launch-token).
- **Shortcuts on punctuation keys** (Plus, Minus, Comma, Period, Slash,
  Backslash) answer on the main keyboard's key; most answered only on the
  numeric keypad.
- The sidebar, the preview pane, the pane divider and a docked panel can be
  resized from the keyboard, with commands in the command palette.
- In a Windows High Contrast theme, the parts of the window drawn from code
  use SumaFile's High Contrast colours.
- In the Transfers window, Tab reaches a row's Cancel before its Details,
  each row's buttons name their transfer for a screen reader, and a finished
  row has a Remove button.

## Other fixes

- **Undo.** An Undo that fails can be taken out of the undo history with a
  button in its message, so that earlier steps can be undone. Undo no longer
  fails on an item that is already gone, and undoing a transfer into an
  existing folder handles 500 files with each request instead of one. Undo
  and Redo no longer take a file they could not check (a long path, an
  offline share) for one that is gone.
- **Pack into folder** and **Unpack folder here** remove a folder only when
  it is empty. Undoing a pack, or unpacking a folder with a file that could
  not be moved out, deleted the folder with everything left in it.
- **Unpack folder here** takes several folders at once, as one step to undo.
  When names collide (ten albums that each hold `cover.jpg`), it asks once,
  before anything moves: put the folder's name in front (`Album 3 -
  cover.jpg`), keep both with a number, or leave those items in their
  folders.
- **Open with** applies its blocked-program list to the program a shortcut
  points to, and no longer deletes a file opened from an archive under a
  program that handed it to a window already open.
- Copying items into the folder they are already in makes duplicates for one
  item as for several; a move into that folder is refused.
- Closing a Properties window stops the size calculation of its own folder.
- Saving two smart folders at nearly the same time no longer loses one, and a
  smart folder with a quote in a file type no longer comes up empty.
- Remote: saved connections no longer fail with "database is locked" when a new
  connections database is opened twice at the same moment.

## Nightly builds

A build of the development branch is published each night it changed, as one
prerelease tagged `nightly`; the README links to it beside the stable
release. A nightly does not update itself and is never offered by the
updater. See [Nightly builds](CI_MAINTENANCE.md#nightly-builds).

## Verifying a download

Every file of this release is attested: `gh attestation verify <file> --repo
conniecombs/SumaFile` checks that it was built by the release workflow from
the tagged commit. `SumaFile-sbom.spdx.json` lists the Rust crates and NuGet
packages the release is built from. The installers are still not
code-signed, so Windows SmartScreen shows them as from an unknown publisher.

## Manual verification

1. Set a bandwidth limit and copy a folder that holds one large file and a few
   thousand small ones. Check in the Transfers window that the large file
   advances while small files are still being copied.
2. Move a folder within one drive while one of its files is open in another
   program. The file is reported as busy, stays in the source only, and the
   rest moves.
3. In two panes on different folders, type the first letters of a file name
   into the pane that is not active. The match is selected in that pane.
   Repeat in a pane showing search results, and with several items selected.
4. Open Quick Look on a PDF, close it, and rename the file. Repeat with a
   video. Both renames succeed at once.
5. Narrow the window with two panes open until the preview pane folds to its
   strip, then press Alt+P twice. The strip goes away, then the pane opens.
6. Open Settings and press Ctrl+2. The tab behind the dialog does not change.
7. Select `.gitignore` in a repository. The preview pane shows its text.
8. Find two files with the same name in different folders (a search does
   it), select both, and move them into a folder that already has a file of
   that name. Answer the first conflict with Replace and "do this for all".
   The second file is asked about again, without Replace.
9. Copy a file, delete the copy, and press Ctrl+Z. The step is undone without
   an error. Then copy a file, open the copy in a program that locks it, and
   press Ctrl+Z: the message has a **Remove from undo history** button, and
   after using it Ctrl+Z undoes the step before.
10. On a PC with a graphics card, run the check in
    [Video thumbnails on a real PC](WINUI_RUNTIME_VERIFICATION.md#video-thumbnails-on-a-real-pc):
    thumbnails of H.264 and HEVC videos appear upright, and Settings counts
    them under the graphics card.
11. Open a folder with a PSD, a TIFF, an SVG and a camera RAW file in the
    Tiles view. Each shows its picture. Select the PSD: the preview pane
    shows it.
12. In the Details view of a folder longer than the pane, press on the empty
    part of a row and drag down past the bottom edge. The list scrolls and
    the rows passed stay selected. Turn the wheel during the drag. Then drag
    a file by its name: the file is dragged, not a rectangle.
13. Drag a file onto another tab, onto a breadcrumb and onto a sidebar
    folder. Each is marked while the file is over it, and the file is moved
    there.
14. Rename the folder a pane shows from another program. The pane goes to
    the folder above and the status bar says the folder is no longer there.
15. Start a copy of a folder of a few gigabytes. While it runs, end
    `simplefile-service.exe` in Task Manager, close SumaFile and start it
    again. Soon after the first folder is shown, the message bar says that an
    interrupted transfer was cleaned up, and with hidden files shown the
    destination holds no `.sumafile-partial` file. The message has a
    **Continue** button: press it, and the copy finishes without asking about
    the files that had arrived; the folder then matches its source. Do the same with a move to
    another drive: every file is in the source or in the destination, and
    none is in neither.
19. Start a copy of several gigabytes and press **Pause** on its row. The row
    says Paused, the speed disappears, and the drive's activity stops within
    a second or two. Start a second copy: it runs although two tasks are in
    the list. Press **Resume**: the first copy goes on and both finish with
    complete files. Pause once more and press Cancel: the task ends as
    cancelled and leaves no `.sumafile-partial` file.
20. Copy a few gigabytes to a USB drive and pull the drive out part-way. The
    row says "Waiting for drive" and names it; no file is reported as failed.
    Plug the drive in again: the copy goes on and finishes, and the files on
    the drive match their sources. Repeat, and plug in a different drive
    under the same letter: the task stops and says that the drive was
    replaced, and nothing is written to the other drive.
21. Copy a folder into a folder that holds an older copy of it in which you
    changed one file and deleted another. Answer the first conflict with
    **Replace if the copied file is newer** and "Do this for all remaining
    conflicts". The deleted file is copied, the file you changed is kept, and
    nothing else is asked. Repeat with **Replace if the files are
    different**: the file you changed is replaced.
22. Start two large copies onto the same hard disk or USB stick. The second
    row says Queued and "Waiting for another transfer on E:\ to finish", and
    starts when the first ends. Start a third copy between two SSDs meanwhile:
    it runs at once.
23. In the transfer options, under Advanced, turn on **Bypass the Windows
    cache for large files**. Copy a file of several gigabytes between two
    local drives with Task Manager's Memory page open: the copy arrives
    whole (compare it with the source, or copy it in Checksum mode), and
    "Cached" does not grow by the size of the file as it does with the
    switch off. Copy the same file to a network share: it arrives too. Turn
    the switch off again.
24. On a NAS or another PC's share, copy a file of a few gigabytes from one
    folder of the share to another, over Wi-Fi if you can, with Task
    Manager's network graph open: the copy runs at the speed of the server's
    disks, and the graph stays near zero. The copy is the same as the source
    (compare the two). Turn on **Verify copies with a checksum** and copy it
    again: the graph now shows the file going down and up. Turn **Let a file
    server copy between its own folders** off under Engine tuning and copy
    once more without the checksum: the graph shows it again.
25. Copy a file of several gigabytes to another drive, a NAS or a cloud
    mount. When it is more than a minute in, do one of these, each in its own
    run: let the drive run full (copy to one with room for only part of
    the file, and answer **Continue anyway**); end `simplefile-service.exe`
    in Task Manager; close SumaFile. With hidden files shown, the
    destination still holds the file's `.sumafile-partial` and its `.state`
    record. (A drive that is pulled out, or a share that goes offline, does
    not fail the file: the transfer waits for it, and goes on from the last
    checkpoint when it is back. That is case 20.)
    * After the full drive the row says "1 file can be continued (… kept)"
      and has **Retry**. Make room and press it: the progress starts where
      the file stopped, not at zero, and the finished file is the same as
      its source (compare the two).
    * After the kill or the close, start SumaFile again: the message names
      the kept file and has **Continue** and **Delete kept files**. Continue
      goes on where the file stopped, and copies what else of the transfer
      was not done. In another run, Delete kept files
      removes the partial file and its record.
    * Start a large copy and press **Cancel** part-way: nothing of the file
      is left in the destination.
    * On a destination that a sync program watches (a NAS folder synced to a
      cloud), copy a few large files. If a file fails at its end because the
      program holds it, the row offers Retry, and Retry gives the file its
      name without copying it again: the progress for it is done at once.
17. Copy a folder to a drive with less free space than the folder needs. A
    dialog titled "Before copying" names the drive and both figures; Cancel
    copies nothing. Copy a file larger than 4 GB to a FAT32 stick: the dialog
    names the file, and after Continue anyway the file is reported as too
    large at once, without 4 GB being written first.
18. Copy a file over a file of the same name on a local drive and answer
    Replace. The replaced file is in the Recycle Bin and can be restored. Do
    the same with **Send files that are replaced to the Recycle Bin** off:
    nothing is added to the bin.
16. Make three folders that each hold a file of the same name and one file of
    their own. Select the three, right-click, Archive, **Unpack 3 folders
    here**. The question names the file and the three folders. Answer "Put
    the folder's name in front": the three files are beside each other with
    their folder's name in front, the folders are gone, and one Ctrl+Z brings
    back all three folders with their files under their own names. Repeat
    with each of the other two answers, and with a file among the selected
    items: the entry is then greyed out.

## Upgrading

Windows 10 version 2004 or later, or Windows 11, x64. Close SumaFile after
active transfers finish. Choose the same installation format used for v1.1.5.
Use the [Releases page](https://github.com/conniecombs/SumaFile/releases) for
published files.

| Artifact | Use |
| --- | --- |
| `SumaFile_1.2.0_x64-winui-setup.exe` | Per-user install or upgrade |
| `SumaFile_1.2.0_x64-winui.msi` | Windows Installer deployment |
| `SumaFile_1.2.0_x64-winui-portable.zip` | Extract the complete archive into a fresh folder and launch SumaFile.exe |
| `SumaFile_1.2.0_x64-winui-setup.exe.sig` | Detached signature for the NSIS installer |
| `latest-winui.json` | Signed updater manifest used by the application |

Open About after upgrading and check for 1.2.0. Settings, bookmarks, profiles,
connections and plugins are kept. The app, its service and the two new
programs beside them (`sumafile-media.exe` and `sumafile-video.exe`) always
ship together. A nightly build installed by MSI has to be uninstalled before
the 1.2.0 MSI is installed, because both carry the same MSI version.

## Dogfood 10-Step Script

1. Install 1.2.0 over a disposable v1.1.5 installation.
2. Run the sixteen [Manual verification](#manual-verification) cases above.
3. Copy a folder of mixed large and small files to a removable drive with
   "Streams per large file" set to 4. The transfer finishes and the files match.
4. With "Write directly to the destination" on, copy a large file onto an
   existing one, answer Replace, and cancel part-way. The existing file is
   unchanged.
5. Move a tree onto a same-name tree, skip every conflict, and check that
   "Finishing" ends promptly and the skipped files' folders stay in the source.
6. Use **Copy to other pane** (Ctrl+Alt+C) with both panes on the same folder.
   The status bar says the other pane shows the same folder, and nothing is
   copied.
7. Stop `simplefile-service.exe` in Task Manager while a folder of more than
   10,000 files is shown, let the app reconnect, and scroll the folder. Rows
   load as you scroll.
8. Open a document inside a zip archive with **Open with** and a program that
   is already running. The document opens and stays readable.
9. Open Properties on a `.tar.gz` that holds more than 64 MiB of data. The
   panel says the count covers the start of the archive only.
10. Verify MSI, NSIS and portable startup and exercise both the latest-release
    upgrade and `npm run smoke:winui-upgrade-from-ref` against the v1.1.5
    baseline.

## SimpleFile Data Import

No manual import is needed for normal SimpleFile-to-SumaFile use. SumaFile keeps the existing application data identifier, `com.simplefile.desktop`.

## Known Limitations

- **Hardware video decoding has not run on a real graphics card.** The test
  machines have none, so every video thumbnail in the automated tests was
  decoded on the processor. The path that uses the graphics card compiles
  and is covered by its rules' tests; manual case 10 is its first real run.
- **The drag-select that scrolls has not been run by the automated tests.**
  Its rules are tested, and the gesture itself runs only in the UI smoke's
  real-mouse steps (`npm run smoke:winui-ui -- -PointerInput`), which CI
  does not pass. Manual case 12 covers it.
- HEIC, AVIF and JPEG 2000 thumbnails still come from Windows, and need its
  codecs. A camera RAW file shows the preview the camera stored, not a
  developed picture.
- A Windows without Media Foundation (the "N" editions) keeps Windows' own
  video thumbnails.
- Recovery after a crash or a power loss was tested by stopping the transfer
  engine before each change it makes to the disk, and by cutting what was
  never flushed, not by cutting power. A drive that reports a flush it did
  not make is not covered by that. That records written by 1.1.5 are
  recognised was established from the code of both versions, not by
  upgrading over an interrupted transfer.
- The clean-up at start and its message have run in the automated tests and
  the UI smoke, not on a real PC after a real crash; manual case 15 is that
  run. The recovery of a Replace, and recovery at start, have run on a
  virtual FAT32 and exFAT disk in CI, not on a USB stick.
- After a power loss, what a copy left in a subfolder it reached in its
  last second is cleaned up by the next transfer into that folder, not at the
  next start. On a FAT32 drive, an original that an interrupted Replace moved
  aside stays under its backup name when the clock's offset changed in
  between (daylight saving time, another time zone); the message at start
  names it.
- A move to another drive flushes each file a second time. What that costs
  on a hard disk or a USB drive has not been measured.
- That large files are continued was tested with files of a few megabytes
  and the limits set to a megabyte, in the engine's tests on Linux and (from
  the next CI run) on Windows; files copied in several streams ran on Linux
  only until that run. No file of 64 MiB or more was stopped and continued
  on a real drive, a NAS or a cloud mount; manual case 25 is that run. What
  the checkpoints cost on a hard disk or a share has not been measured: the
  benchmark's `one-large-file-checkpoints` case prints it. A source whose bytes
  changed while its length and modified time stayed the same is continued
  as if it had not changed, as by any copy that is continued.
- Continue was tested on lists written as a stopped transfer leaves them, in
  the engine's tests and in the UI smoke, not after a real crash; manual
  case 15 is that run. It does not remember what the interrupted transfer
  had been told about conflicts, and it is offered at one start only.
- The wait for a drive that dropped out was tested by making a folder stand
  for a drive that stops answering, not by pulling a drive out or taking a
  share offline: which errors Windows gives then, and what a drive holds of a
  half-written file when it comes back, were not observed. Manual case 20 is
  that run. Only the copy of a file waits; a folder that cannot be read
  because its drive is gone fails as before and is offered by Retry.
- Pause was tested on the engine with real files and in the UI smoke with a
  copy slowed to 4 MB/s, not on a hard disk, a USB drive or a share. Files
  stay open while a task is paused, so a drive cannot be removed safely until
  the task is resumed or cancelled, and a pause does not survive closing
  SumaFile.
- Sending a replaced file to the Recycle Bin, and reading a copy back without
  the Windows cache, are Windows calls that ran in the automated tests on a
  CI machine's own drive, not on a hard disk, a USB drive or a share; manual
  cases 17 and 18 are the runs on a real PC. Which drives have a Recycle Bin
  is decided by the kind of drive Windows reports (a fixed local drive has
  one), not by asking the bin. A file the bin holds but that is too large for
  it is replaced without the bin.
- A destination that cannot hold alternate data streams (FAT, some shares)
  gets a copied file without them; `service.log` says so.
- How much faster the smaller number of calls per file makes a transfer has
  not been measured on Windows.
- Type-ahead, the Alt+P and Ctrl+1 to Ctrl+9 changes, and Quick Look's release
  of a file have no UI smoke test. They are covered by tests of the shared
  logic and of the source, and by the manual cases above.
- A file opened from inside an archive with **Open with** and handed to a
  running program keeps its temporary copy for a day.
- Properties of a large compressed tar archive count only the entries in the
  first 64 MiB of decompressed data.
- A rename or a move of the folder a pane shows is noticed within two
  seconds; a deletion at once.

Checklist before tagging `v1.2.0`: run the repository, Rust, .NET, packaging and Windows UI checks on the release commit. Require a signed test release before claiming in-app updater installation is proven.
