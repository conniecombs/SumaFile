# Changelog

All notable changes to SumaFile are documented here.
This project follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [Unreleased]

Nothing yet. Until 1.2.0 is released, a nightly build holds what is listed
under 1.2.0 below.

---

## [1.2.0] - 2026-12-11

See the [v1.2.0 release notes](RELEASE_1.2.0.md).

### Transfer engine rebuild

- **Transfer options on two pages.** The opening page of Transfer defaults,
  Task transfer options and the Transfers page of Settings has **Transfer
  speed** (Automatic, or Limit bandwidth with its rate) and
  **Send files that are replaced to the Recycle Bin**. **Advanced options…** opens the rest,
  and **Back** returns with your edits kept. Mode and Files at once are now
  under Advanced options, and so is **Forget learned settings**, which says
  beside it what it did. The sections are headings to a screen reader, and a
  keyboard user sees where the focus went.
- **Verifying copies is its own setting.**
  **Verify copied contents before finishing** reads back newly copied file
  data and named streams from the
  drive and compares them with the source. It used to be the Checksum choice
  of "Decide a file is already up to date by", which also compared existing
  files in full; that list now offers Size and modification time, Size only,
  and Contents, read in full. A saved Checksum setting keeps doing both.
  Earlier items of this release that say "Checksum mode" mean these two
  settings together.
- **Write directly to the destination is chosen per task.** It is offered
  only in Task transfer options of a copy. Transfer defaults and Settings no
  longer have it, and a default saved as on by an earlier version is neither
  applied nor kept, so ordinary copies always publish each file from a hidden
  temporary name.
- **Conflict prompt: More rules.** Replace if the copied file is newer and
  Replace if the files are different are under **More rules…**. The note
  under Replace says whether a replaced file can be recovered; on a network
  share, a server-named one included, it cannot be restored from the Recycle
  Bin.
- **A Recycle Bin that refuses a file stops the replace.** A file the bin did
  not take (one larger than the bin holds, say) used to be deleted and
  replaced anyway. Now that file's replace stops and the existing file stays,
  and the message says how to go on: turn off
  **Send files that are replaced to the Recycle Bin** (the task's Options, or
  Settings > Transfers), then retry. A replace that meets a file another program holds, the old one or
  the new one, waits for it without sending the old file to the bin and back,
  and one whose record another pass holds waits for that too.
- **Moves keep their source until the copy is proven.** A move to another
  drive deletes a source file only after the copy is complete, flushed and
  under its final name, and the source is unchanged; meanwhile the copy is
  held so that no other program can change it. A move that is retried or
  continued compares what it kept with the source as it is now, also after
  an edit that kept the size and time. On FAT32 and exFAT, which can give a
  new file a deleted file's ID, the destination's contents are compared
  under a lock first. A read-only file moved to another drive, with Replace,
  after a retry or continued, now completes. A file whose data is brought in
  as it is read (offline, or online only in a cloud folder) is not refused
  for the change that brings about.
- **Moves within a drive rename, also into a folder that is there.** A move
  to a free name on the same drive renames the folder without reading what
  is inside. If Windows refuses that rename because a file in it is in use,
  each file is renamed on its own; only a folder that is on another drive
  than its path shows is copied, after a check of the free space. The check
  before a transfer no longer warns of missing space for a same-drive move
  into a folder that is there or onto a name that is taken.
- **Extended attributes are copied.** A copy now takes a file's NTFS extended
  attributes with its named streams, and a new folder gets its source
  folder's streams and extended attributes. Attributes Windows keeps for
  itself ($KERNEL.…) are never copied. A destination that cannot hold streams
  or extended attributes (FAT32, exFAT, some shares) gets the file without
  them, for copies and moves alike, as before, and `service.log` says so; so
  does a source whose extended attributes cannot be read. Any other failure
  to write them fails a move, which keeps its source, and a copy only logs
  it. A folder's own metadata never stops what is in it: a folder that was
  already there keeps its own, and is given a moved folder's only when it has
  none of its own or only part of the moved folder's (what an earlier pass
  left unfinished). A moved folder's source is removed once its destination
  is still a folder, unless its own streams or extended attributes could not
  go with it, to a drive that holds them or to a folder there whose own
  differ: then it is kept, with them, and the move says so.
- **Encrypted files stay encrypted.** An EFS-encrypted file is copied as an
  encrypted file, also into an unencrypted NTFS folder. Where the destination
  cannot encrypt (FAT32, exFAT, a share), that file fails with a message
  saying so rather than being written decrypted, and the rest of the folder
  is copied; on FAT32 and exFAT, the files of an encrypted folder arrive
  encrypted. A copy that another program holds while it is encrypted is
  tried again. Before, a copy took the destination folder's encryption.
- **Compatibility junctions are copied.** A junction whose ACL denies its
  listing, as Windows' own Application Data and My Documents do, is copied
  and moved as a junction; profile and AppData folders now go whole.
- **Server copies on a NAS.** When the server refuses to copy, this PC goes
  on from where the file stood and keeps what an earlier try kept. A share
  pair whose server refused is asked again after five minutes, with the
  usual request, instead of never again in that task. A server copy with an
  unclear result starts the file again from its first byte in a new
  temporary file, without using up one of its tries; a partial the server
  was given that cannot be deleted at once is tried again like any other
  failure.
- **Clearer failures.** Only a move's failure says that the original was
  kept. A full drive is named as such whichever step it stopped, and a
  replace the Recycle Bin stopped says how to go on.
- **For developers: a paired benchmark.** The transfer benchmark kit has
  `measure-paired-transfers.ps1`: SumaFile, Explorer's copy (IFileOperation)
  and robocopy on the same generated files in shuffled order, with every
  copy's files, streams and SHA-256 checked outside the timer. The report
  lists what is not like-for-like, a copy is also timed with SumaFile's
  flush off, and SumaFile's settings go in a database of its own. It has
  been run only on GitHub's Windows runners, on one volume with a few small
  files; nothing was measured on a NAS or on physical drives.

### Links

- **Links are shown for what they are, and junctions are copied as
  junctions.**
  - *In the file list.* The Link column (once "Link target") says "Symbolic
    link to …", "Junction to …", "Broken link to …" or "Drive mounted here",
    and a link's icon carries a small badge, another one when its target is
    missing. Whether a target is there is looked at only for links, once per
    link, and only on local fixed drives: a listing never waits for a server.
  - *Names.* A new on-demand column, off by default, shows how many names
    (hard links) a file has. It is read each time, never from the cache.
  - *Properties.* A link shows its kind, its target as written and as a full
    path, and whether the target is missing; a file shows its number of names
    and, on a local NTFS drive, its other names. A link's attribute reads
    "Link", not "Shortcut".
  - *Go to link target.* On one link: a folder link opens its target, a file
    link opens the target's folder with the target selected. A broken link
    says so.
  - *Copies.* A junction was made again as a folder symbolic link, which needs
    Developer Mode or admin rights: copying a folder that held one failed at
    that item on an ordinary PC. It is now made as a junction pointing where
    the first one points. No junction is made on a network share (that item
    fails and the rest is copied), and a drive mounted into a folder is not
    copied. A temporary or replaced folder link left by a copy is now removed
    as a folder link; before, Windows refused the removal and the temporary
    name stayed behind.
  - *Paste as.* After a Copy, "Paste as" (right after Paste) makes a hard
    link, a symbolic link or a junction to each copied item, named after it.
    An item that fits none of the copied items is dimmed, and its tooltip and
    the status bar say why. A taken name is asked about with Skip and Keep
    both, and what was not made is listed after. The clipboard stays.
  - *Create link.* New > Link... and the palette open a dialog with the kind,
    the target, the name, the folder and, for a symbolic link, a relative or
    absolute target; it shows the kind's rules and why Create is off.
  - *Undo.* The links of one paste or one dialog are one Undo step: each name
    is checked to be the link that was made, then sent to the Recycle Bin,
    which removes the link and never what it points to.
  - *Symbolic links* need Developer Mode on the PC; without it the link is
    not made and the message says how to turn it on.
  - *For other builds.* Binary listing frames are version 4: each entry
    carries its link in four bits. Two new file-service methods,
    get_link_info and create_link, and a new error prefix, NEEDS_ELEVATION.

### Fixed after the code audit of 2026-12-09

Each item names its entry in [CODEBASE_AUDIT_2026-12-09.md](CODEBASE_AUDIT_2026-12-09.md),
which lists all 85 findings and what became of each.

- A move that is tried again or continued deletes its source only after it
  compared the source as it is now with the whole destination, copied the
  alternate streams and flushed the destination (F01, F02, F04, F06).
- The custom thumbnail cache removes only files it wrote (F03).
- A copy in several streams fails when a stream opens another file than the
  copy did (F05). A replacing move whose old file cannot be cleared away is
  reported as made (F21).
- Archives: a built-in archive is written under a temporary name and is not
  made without one of its inputs (F12, F13); a folder that holds a link is
  not moved into one (F08); replacing a file from an archive keeps the old
  file when it fails (F09); members that differ only by case are listed apart
  (F61); Move to Recycle Bin no longer deletes archive members without their
  own confirmation (F18); folders inside a tar open without reading the whole
  archive again (F77).
- Duplicates: the file service checks a group itself before it makes hard
  links, and groups are checked again after every confirmation (F10, F11).
- Recycle Bin: a restore that has to copy never replaces what is there (F17);
  a partly finished trash or restore keeps Undo for what was done and says
  how many items it reached (F29, F32).
- Undo: Undo of a new file removes it only while it is still that file (F20);
  an action made while Undo ran is not buried (F23); Pack into Folder keeps
  its Undo step after a failure part-way (F30); the receipts of a very large
  selection reach Undo whole (F33).
- Advanced Rename returns the right paths for chains of sibling names (F19).
- The NSIS setup refuses a folder that holds other files, and ends running
  copies when the installation begins, not when the setup opens (F15, F16).
  The in-app update is offered only to a copy the setup installed (F28).
- Settings: a failed import puts back what it wrote (F26); import and its
  Undo ask before they replace unsaved changes (F57, F64); whole-number
  settings are validated (F66); the Settings window cannot be made smaller
  than its content (F81).
- Comparison: names that differ only by case are two entries (F22); a missing
  folder is counted, also when empty (F47); a few selected items are asked
  for by name instead of listing the whole folder (F67); Pause and Cancel take
  effect inside the listing of a large folder (F68).
- Compare Files calls files identical only when they are the same (F49).
- Search: an index that cannot be asked is not a search without results (F54);
  indexed results respect the depth (F53); leaving a search stops it in the
  file service (F41); a left search's query is not saved later (F62).
- Panes and tabs: Paste goes where it was asked for (F44); a late listing
  chunk no longer restores the previous folder (F50); the hidden second pane
  no longer disturbs the first, and is listed anew when shown (F51, F63);
  Reopen Closed Tab brings the tab back with its history (F52); the preview
  shows a changed file again (F58); a watcher change is no longer undone by a
  refresh that read the folder earlier (F35).
- Labels in a case-sensitive folder are kept apart by spelling (F31).
- Thumbnails: an edit within the same second and a change of a link's target
  give a new thumbnail (F48, F59).
- Git plugin: a command run for the file list acts on those files (F45);
  unstaging handles renames and the time before the first commit (F46, F60);
  a status git could not read is not shown as a clean tree (F55).
- FTP/SFTP plugin: Retry of a folder leaves alone what already arrived (F14);
  a failed delete refreshes the list (F24); a folder whose name ends in a
  space opens (F25); upload totals count files only (F56); uploads no longer
  list the growing folder for every file (F72); the history is written in one
  pass and capped (F73).
- 7-Zip plugin: Cancel works during the size walk before packing (F74).
- Keyboard and screen readers: contrast themes are followed again (F78); no
  shortcut reaches the window behind the command palette (F79); the preview
  button and the sidebar section buttons are named for what they do (F82,
  F83); the Advanced Rename divider moves with Ctrl+Alt+Left and Right (F84).
- Smaller costs removed in the file service and the app (F36 to F40, F65,
  F69 to F71, F75, F76).

Not changed: F42, F43 and F85; F80 is not decided. The document says why.

### Fixed after the code audit of 2026-12-05

Each item names its entry in [CODEBASE_AUDIT_2026-12-05.md](CODEBASE_AUDIT_2026-12-05.md).

- A transfer stopped by a full drive no longer hands back the conflicts it met
  as selections it never started (B15). They went into the next pass without
  the user's answer, so a Replace or Keep both was asked again or lost, and
  "N selected items were not started" counted the file that had failed.
- Retry of a folder no longer meets again the files the user answered for:
  the answers go with the next pass as items of their own, and the folder's
  walk leaves those files alone (B7). In a move, a file the user skipped,
  whose destination held the same bytes, used to lose its source. A file in a
  retried folder that the destination already held, and that the stopped pass
  never reached, is now a conflict, as in the first pass; its source was
  deleted without a question.
- Opening a terminal, or PowerShell as administrator, in a folder whose name
  holds a typographic quote (’ and its kin) works, and the name can no
  longer run commands (B1). PowerShell ends a quoted string at five quote
  characters, and only the plain one was escaped: "Bob’s Docs" failed, and a
  name made for it could run code, elevated in the administrator variant.
  The folder now reaches PowerShell encoded, never inside a quoted string.
- A file copied in several streams whose copy failed before its first
  checkpoint, and that could then not be emptied, is no longer kept as a
  complete file (B4). Its last stream had given it its full length, with
  holes where the others had not got to; it was flushed and noted as whole,
  and the next pass named it as it was (a move then deleted the source). It
  is now written again from its start. Only a file written whole whose name
  was refused is kept as complete without a checkpoint.
- A file opened from inside an archive, or shown in Explorer, is there when
  the program or Explorer looks for it (B9). Its extracted copy was deleted
  as soon as the program was started, before it opened the file. The copy
  now stays, as for Open with, and copies older than a day are swept.
- A folder link or junction can be deleted permanently (B10): it was taken
  for a file's link, and Windows refused to remove it that way. The same
  mistake listed folder links as files where the slow listing is used
  (paths longer than 260 characters), failed to remove a folder link moved
  into an archive, and made a copied link whose folder was gone into a
  file's link.
- A .tar.gz whose end cannot be written (the drive filled up) is reported
  as failed (B29). The last compressed block and the gzip trailer were left
  to be written as the stream was dropped, where a failure was never seen,
  and an edit inside the archive then replaced it with the cut-off file.
  Compress to .tar or .tar.gz leaves links out of folders, as .zip does: a
  link to a folder above was followed again and again, and a link to a
  folder elsewhere put that folder in the archive.
- On a PC with more than one signed-in user, another user can no longer
  stand in for SumaFile's file service or a plugin (B3). The window
  connected to the service's pipe by a name that can be guessed, without
  checking who served it: whoever made the pipe first received the session
  token and every path browsed. It now connects to its own user's pipe and
  requires the service it started to serve it. The service creates its pipe
  for its user alone from the first moment, and connects to plugin pipes
  only when they belong to the same user, at a level that lets the other
  end identify the service but not act as it.
- Closing the Transfers or Settings window while one of its dialogs is open
  no longer leaves every dialog in the app unable to open (B11). A dialog
  whose window closed could hold the one gate all dialogs wait at; both
  windows now close their dialogs as they close, as plugin windows do. A
  second close of Settings while "Discard changes?" is open no longer asks
  twice, and a failure there no longer ends the app.
- A Smart Folder opened from another folder keeps its results (B18). They
  went at the next refresh, which compared the pane's folder with the smart
  folder's saved one; the results now go only when the pane moves. A search
  started while the backend was still answering a Cancel no longer loses its
  results.
- Folder sizes and counts for the lazy columns can be stopped again after a
  long browse (B25). After 64 requests the service forgot the stop switch of
  every walk still running, which then ran to its end, holding the
  background lane. Finished requests are let go instead, and a running walk
  that must be let go is stopped.
- A share that stops answering, or a drive that sleeps, no longer freezes
  the file service (B27). Creating, renaming, opening, showing in Explorer,
  opening a terminal, reading one entry's details and listing subfolders ran
  inside the service's one request loop, where a slow disk held every other
  request, Cancel included; so did the start of a folder watch and, for file
  changes, a disk read made while the list of open views was locked. All of
  them now run beside the loop.
- Advanced Rename with "include what is inside folders" works when a folder
  and entries inside it are renamed together (B13). The folder was renamed
  first, and nothing inside it was found under its old path: the rename
  always failed. Entries are now renamed deepest first, one level at a time.
- A batch rename that fails part way puts every name back, also names that
  were swapped or handed on in a chain (B14). Put straight back, they could
  stay swapped.
- Deleting permanently a file whose name starts with "$" and a non-ASCII
  character ("$€budget.xlsx") no longer fails with an internal error (B8).
- Video details: a file with an unknown duration (fragmented and streamed
  MP4) no longer fails to be read, the size of a video with 64-bit headers
  is shown, and a header that claims an impossible size is refused (B17).
- A file can be opened or previewed from a ZIP that also holds
  password-protected files; nothing can be created below a file inside a
  ZIP; and a rename that changes only the case of a name inside a .tar or
  .tar.gz is no longer reported done without being done (B30).
- Tags and labels follow a file that is moved with Replace (B24). A moved
  file that replaced what was there was reported with nothing moved, so
  that Undo would not offer it, and its tags stayed on a path that no
  longer exists; "Replace for all" into an existing folder lost the tags of
  every file. After a Retry or an Undo of a merge, the folders moved out of
  no longer show their old sizes.
- Git: Unstage and Discard work in a repository that has no commit yet
  (B33); they failed with "could not resolve HEAD". Unstage with staged and
  untracked files selected together unstages the staged ones instead of
  failing whole. Discard of a file both branches added restores this
  branch's file instead of leaving the conflict markers on disk.
- Find Duplicates: empty duplicate files can be moved to the Recycle Bin
  (B19). The button went by the size selected, which is zero for them.
- Settings opens again after it once failed to load (B20): the unshown
  window was kept, and every later click only brought it forward. A Save
  made after SumaFile reconnected to its file service is applied and saved
  instead of dropped without a word.
- The address bar no longer opens a list of suggestions after it was left;
  "Stop calculating" appears in a column header's menu while a column is
  being read; and showing or hiding a column from that menu works every
  time in a narrow pane (B21).
- A double-click on the sidebar divider that fails to save is reported
  instead of ending the app. A Cut that finishes after something else was
  copied no longer empties the clipboard, and a slow Copy no longer
  replaces a later one. Changes in two folders at once refresh both. A
  change to the file shown in the preview pane renews its thumbnail. A row
  selected while its folder was being refreshed stays selected (B37).
- Cancel and Remove on a transfer delete every kept partial file again
  (B22): after a folder was merged in part, the kept files the pass had not
  reached were forgotten with it and stayed on the drive. A kept file is
  found again when only the case of its name differs (B23).
- A folder restored from the Recycle Bin to another drive keeps its links as
  links, and a deleted link whose target is gone is listed and restored
  (B31). A float or 32-bit TIFF of one value is no longer shown black, one
  sample beyond every number no longer blackens the rest, and the opacity
  of a picture brighter than white is kept (B32).
- A folder cannot be copied or moved into an archive that lies inside it
  (B5; no command of the app did this). The service no longer keeps a time
  for every folder ever listed (B28).
- A bundled plugin that names a signing key is enabled without asking only
  when its signature holds (B2; the bundled plugins carry no key today). A
  plugin that stops just as it starts an operation no longer leaves a
  "running" row in Transfers for good (B36). A re-sort queued for the
  second pane no longer lands in the first when dual pane is closed at that
  moment (B16). The text put on a drag of SumaFile's own rows is read back
  whole (B12; no drop used that text).
- Remote: a folder download goes on after the connection was made again in
  the middle of it, on FTP servers that list with LIST only; the files
  left were refused as "changed during download". A Connect that is
  cancelled lets go of the session it made, also one that connects after
  the cancel, instead of leaving it open until SumaFile closes. Enter or a
  double-click on a remote folder during a transfer waits instead of
  showing "the session is busy" (B34).
- 7-Zip plugin: a folder the listing marks only with `Folder = +` (a tar
  or zip under a `.7z` name) is a folder, not an empty file. An entry the
  listing calls a link is refused before 7-Zip extracts it, with the same
  "Archive entry is a link" as before, and no longer after the link was
  on disk for a moment (B35).
- A request made at the moment the connection to the service (or to a
  plugin's backend) ended on a frame it could not read is failed at once.
  It was written to the pipe with nothing left to answer it, and waited
  until the connection was made again (B26).
- An update is started only when the downloaded installer is the version
  the update names. The list of updates is not signed, the installer is: a
  changed list could name a new version and point at an older installer,
  which passed the signature check (B31).
- Remote names that start or end with a space keep it (B6). Trimmed, a
  listed " report.txt" was deleted, renamed or downloaded as "report.txt",
  another file when one had that name. Names typed for New folder and Rename
  still lose the spaces around them.

### Thumbnails, previews and properties

- SumaFile makes its own thumbnails and previews for more picture formats,
  whatever codecs Windows has: Photoshop (PSD and PSB), OpenEXR, Radiance
  HDR, JPEG XL, TIFF, SVG, DDS, Targa, QOI, PNM, Krita and OpenRaster. They
  used to depend on Windows having a codec for them, and most showed a plain
  icon.
- Camera RAW files (DNG, NEF, CR2, CR3, ARW, RAF, RW2, PEF and others) show
  the preview the camera stored in the file, turned the way the camera was
  held. SumaFile does not develop the raw sensor data.
- These formats are decoded in a separate program, `sumafile-media.exe`,
  which starts the first time one is needed and stops when idle. A file that
  crashes or hangs a decoder now costs only its own thumbnail: Windows'
  thumbnail or the file's icon is shown for it, and that file is not tried
  again until it changes.
- Thumbnails of these formats load in their own queue, so a slow Photoshop
  file does not hold up the JPEG thumbnails beside it.
- A Photoshop file in the preview pane shows its picture. It used to show a
  "design" icon card.
- Windows' own thumbnail remains the fallback for every format, and the only
  source for HEIC, AVIF and JPEG 2000.
- Video thumbnails are decoded by the graphics card, where Windows has a
  hardware decoder for the video's format, and scaled there. They are made
  in a separate program, `sumafile-video.exe`, so a video that hangs a
  decoder or crashes a graphics driver costs only its own thumbnail. The app
  no longer decodes video for thumbnails in its own process.
- Video thumbnails are kept in the thumbnail cache. They used to be made
  again after every restart.
- Settings, Storage & Cache: **Use the graphics card for video thumbnails**,
  on by default. Under it, SumaFile says how many video thumbnails the
  graphics card and the processor decoded since it started, and why the
  processor was last used. An old AVI, or a format Windows has no hardware
  decoder for, is counted under the processor even on a PC with a good
  graphics card.
- A graphics card that fails on several videos in a row is left out for the
  next ones, and tried again later, so a folder of videos it cannot decode is
  not slowed by a failed attempt for each.
- Videos on a network drive load their thumbnails one at a time, in a queue
  of their own, so a slow share does not hold up the videos on local drives.
  A thumbnail still queued when its folder is left is not made.
- A Windows without Media Foundation (the "N" editions) keeps Windows' own
  video thumbnails; the picture formats above are not affected.
- Quick Look shows a PDF with the same restrictions as the preview pane: no
  developer tools, context menu or scripting interfaces, and no navigation
  away from the file.
- Closing Quick Look, or stepping to the next item, releases the file. A PDF
  or a video shown there could stay locked for a while, as could a video in
  the preview pane after a PDF or an HTML file replaced it.
- Files named only by an extension, such as `.gitignore`, `.env` and
  `.npmrc`, are previewed as text instead of being reported as unsupported.
- A PDF title, author or subject stored as UTF-16 is shown correctly. It
  appeared with a gap between every two letters.
- Properties of a compressed tar archive (`.tar.gz` and the like) decompress
  at most 64 MiB to count entries. When that is not the whole archive, the
  panel says the count covers the start of the archive only. Before, an
  archive of large files was decompressed almost whole.

### Quick Look, dialogs and accessibility

- Quick Look shows where the item is among the pane's files beside its
  name ("3 of 12").
- An image in Quick Look zooms: + and - step in and out up to eight times,
  0 fits it again, and Ctrl with the mouse wheel zooms as well. The image
  scrolls while it is zoomed.
- A text file that can be rendered (Markdown, HTML, CSV, JSON and the like)
  has the preview pane's Source | Rendered choice in Quick Look. It opens in
  the mode the pane is set to; changing it there changes that Quick Look
  only.
- Left and Right step through the files in Quick Look also while the text
  of a file has the focus. The text used to take those keys for its caret,
  so stepping stopped at the first text file.
- The conflict dialog shows a small picture of each side when the two files
  are pictures (JPEG, PNG, GIF, WebP, BMP).
- In the Transfers window, Tab now reaches a row's Cancel before its
  Details, as the row reads. Each row's buttons name their transfer for a
  screen reader, and a finished row has a Remove button of its own beside
  Clear completed for all of them.
- The sidebar, the preview pane, the divider between the two panes and a
  docked panel can be resized from the keyboard: eight commands in the
  command palette, such as "Make the sidebar wider" and "Move the pane
  divider left", move them one step. They have no keys of their own; give
  them some in Settings -> Shortcuts.
- In a Windows High Contrast theme, the parts of the window that are drawn
  from code (file row marks, the active pane's border, preview details) now
  use SumaFile's High Contrast colours. They kept the colours of the light
  or dark theme underneath.

### File lists and keyboard

- **Unpack folder here** works on several folders at once. With every
  selected item a folder, the entry reads "Unpack 5 folders here" and moves
  what is directly inside them up one level in one go; one Undo puts every
  item back into the folder it came from. It was offered for a single folder
  only.
- **A question when names collide.** Before an unpack moves anything it looks
  for names that are already taken: by an item of another selected folder, or
  by something already beside the folders. When there are any, it asks once
  what to do with them: put the folder's name in front (`Album 3 -
  cover.jpg`), keep both with a number (`cover (1).jpg`), or leave those
  items in their folders. A single folder is asked as well; until now a taken
  name was numbered without a word. The question says how many of those items
  are hidden (album folders often hold a hidden `desktop.ini` or `Folder.jpg`)
  and gives one the pane shows as its example when there is one.
- After an unpack that left something where it was, the message bar says how
  many items were unpacked, how many stayed and why (for an item that could
  not be moved, in the file service's own words), and which folders are still
  there. An unpack in which one item could not be moved, or that was
  stopped, used to leave the items that had moved with no Undo step.
- An unpack never replaces or merges into what is beside the folders: an item
  whose name was taken by the time it moved stays in its folder and is
  counted. Its Undo and Redo do the same, and are all or nothing: when one
  item cannot go back, the others that did are moved out again, nothing
  changes, and the step can be run again. An item whose drive cannot be
  reached is not taken for gone.
- A folder that is a link (a junction, a symbolic link) is not removed while
  the folder it points to still holds something.
- **Pack into folder** and **Unpack folder here** no longer delete a folder
  that still holds something. Undoing a pack deleted the new folder for
  good, with every file put into it since the pack. Unpacking deleted the
  folder with any file that could not be moved out of it. The folder is now
  removed only when it is empty, and stays with what it holds otherwise;
  Redo then uses the folder that stayed.
- **A drag-select scrolls the list.** While a selection rectangle is dragged,
  the list scrolls when the pointer nears the top or bottom edge of the pane
  or passes it, faster the further it goes, and when the wheel is turned.
  Every row the rectangle has passed stays selected, on screen or not; Ctrl
  still reverses the rows it touches. Before, the rectangle selected only the
  rows on screen and nothing scrolled, so a drag could not reach past the
  pane.
- **A drag-select can start on a row.** A drag from the empty part of a row
  (anywhere but its icon and the text of its name) is a selection rectangle,
  so one can start in a folder whose rows fill the pane. A click there still
  selects the row, and the icon and the name still drag the row. Works with
  a mouse or a pen; a finger on a row scrolls the list as before.
- Rubber-band selection works in the Details view. Press on the blank space
  below the rows and drag over the files to select; with Ctrl held, the
  files the rectangle touches are added to the selection or taken out of
  it. A click on the blank space clears the selection, as it does in the
  other views. Details was the one view without it.
- While files are dragged over a folder's row, that row is marked as where
  they will go. The pane's border is now highlighted only when the files
  would go into the pane's own folder; it used to light up either way, so
  nothing told the two apart but the tooltip.
- The highlight of a pane's border is cleared when a drag that started in
  the Details view ends outside the panes.
- Typing a name in a file list selects the match in that list. The match was
  looked up in the active pane's folder, so typing into the other pane, or
  into a pane showing search results, selected nothing or a row that was not
  shown. With several items selected, typing a name now selects the one
  match; before, the selection on screen did not change.
- Alt+P opens the preview pane on a narrow two-pane window, as the preview
  button does. It used to show only the collapsed strip.
- Ctrl+1 to Ctrl+9 no longer switch tabs behind an open dialog.
- After the file service restarts, a pane goes back to reading a large
  folder in pages. It used to list the whole folder until it navigated away.

### Typing, renaming and columns

- The omnibar suggests as you type. A path gets the folders that complete
  it, and a bare name the folders of the current folder that start with it;
  after `>`, or in Command mode, it lists the commands that match, best match
  first. A search or a filter gets no list, as its results are the file list.
- The suggestion list works from the keyboard, under the omnibar and under a
  pane's path box: Down and Up choose a line, Tab takes the chosen line or
  the first, Enter takes the chosen line, and Esc closes the list and leaves
  what you typed. With no line chosen, Enter runs what you typed, as before.
  The list under the path box could only be clicked.
- F2 renames in place in the List, Tiles and Content views, as it did in
  Details. In a tile the box sits under the icon, over the name. These views
  used to open the Rename dialog.
- A Details column can be moved: drag its header onto another column's, or
  use Move Column Left and Move Column Right on the header's menu. The Name
  column stays first. The order is saved with the rest of the column layout.

### Tabs, breadcrumbs and sidebar

- The mouse's side buttons go back and forward, in the pane the pointer is
  over, or in the active pane when it is elsewhere in the window.
- A middle-click on a folder opens it in a new tab: on its row in a file
  list, on a breadcrumb, and on a sidebar entry (Quick Access, drives, the
  folder tree, bookmarks and recent folders). A middle-click on a tab still
  closes it.
- Files can be dropped onto a tab, a breadcrumb or one of those sidebar
  entries, and go into its folder: moved when dragged from a pane, copied
  with Ctrl held or when they come from another program, as in a pane. The
  tab, breadcrumb or entry is marked while the files are over it. The Recycle
  Bin takes no drop.
- A tab can be dragged along its strip to another position; it takes the
  place of the tab it is dropped on. From the keyboard, Ctrl+Shift+PageUp and
  Ctrl+Shift+PageDown move the focused tab one place left or right.

### Window

- SumaFile opens where it was closed: on the same screen, at the same size,
  maximized if it was. If that screen is no longer attached, or is smaller
  now, the window is fitted to the nearest screen.

### Search

- The list of results keeps its scroll position and its selection while a
  search is still finding files. Each batch of results used to empty the
  list and fill it again.

### Folders that change while they are shown

- A folder deleted and made again while it is shown (as a build does with
  its output) is listed once more after its new watch is in place. A file
  made in it between the listing and the new watch was never shown.
- The part of the file service that notices changes in the folders shown
  was rewritten on Windows' own change notifications; the `notify` library
  is no longer used. One thread follows both panes, and going to another
  folder no longer stops and restarts it.
- A file that is renamed outside SumaFile keeps its selection. The row
  used to be removed and added again under the new name, which dropped it
  from the selection.
- When the folder a pane shows is deleted, renamed or moved elsewhere, or
  its drive is taken out, the pane goes to the nearest folder above it
  that still exists and the status bar says the folder is no longer
  there. It used to keep showing the old rows. A folder that is removed
  and made again at once, as a build does with its output folder, stays
  open and shows the new contents. A deletion is noticed at once; a rename
  or a move within two seconds.
- When so much changes at once that Windows cannot list every change, the
  folder is read again. Such a burst used to end the watching of that
  folder without a word, and the pane then stayed as it was until it was
  refreshed by hand.
- A burst of more than 512 changes in one pane's folder reads that folder
  again once. It used to read both panes' folders, and each of them twice.
- A changed row shows its new size, dates and attributes without the file
  being opened again: Windows reports them with the change. On drives
  that do not (some network and FAT volumes) the file is read as before.

### Archives

- Changing a ZIP no longer unpacks the archive and compresses it again. That
  goes for deleting, renaming, creating a folder or a file, copying files in,
  and copying or moving an entry to another folder of the same archive. The
  entries that stay are copied as they are stored, so the change takes about
  as long as copying the archive, needs no free space for its unpacked
  contents, and keeps each entry's compression, comment and permissions.
  Archives with unusual names, encrypted entries or links are handled as
  before.
- Deleting an entry that is no longer in a ZIP says "Archive entry not
  found" instead of "Failed to stat path".

### Labels

- A label stays with its file when the file is renamed or moved, and with
  every labelled file in a folder that is renamed or moved. Labels are stored
  by path, so a renamed file used to lose them, and the next file to get the
  old name inherited them.
- A file deleted for good loses its labels. One sent to the Recycle Bin
  keeps them, so restoring it brings them back.

### Git

- The diff preview is coloured: added lines, removed lines, the range line
  of each hunk and the file's header lines each have their own colour. A
  diff of more than 4,000 lines is shown plain.
- The Git panel has a commit message box under the list of changes. With a
  message in it, Commit (the button beside it, the one in the panel's
  toolbar, or Ctrl+Enter in the box) commits at once and empties the box.
  With the box empty, Commit asks in its dialog as before.
- The commit dialog takes a message of several lines, and its Commit button
  is enabled once a message is typed.

### FTP/SFTP manager

- A click on a folder selects it, and a double-click or Enter opens it, in
  the local and in the remote list. A click used to open the folder, so a
  folder could not be selected with the mouse to download, rename or delete
  it.
- The remote folder box takes a typed path: press Enter, or the Go button
  beside it. A folder the server does not have is reported, and what you
  typed stays so you can correct it. Esc puts back the folder the list
  shows, in the local box as well.
- The two lists have a Size column and a header, and show when a file was
  modified as a local date and time. They used to show the server's
  timestamp as it was sent.
- Keys in the lists: Backspace or Alt+Up goes to the parent folder and F5
  refreshes. In the remote list F2 renames, Delete deletes after asking, and
  Ctrl+Shift+N makes a folder.
- A right-click, or the menu key, opens a menu of the same commands for what
  is selected.
- Drag files from the local list onto the remote list to upload them, and
  from the remote list onto the local list to download them. Files dragged
  from Explorer or from a SumaFile pane onto the remote list are uploaded as
  well. A drop goes into the folder the list shows, also when it lands on a
  folder's row.
- The gaps between the profiles, the local list and the remote list are
  splitters. Drag one, or move to it with Tab and press Left or Right; a
  double-click or Home resets it. The widths last until the window closes.

### Transfers

- **Checksum mode is held up less by the processor.** Checksum mode hashes
  every byte twice, and on one core the hash is slower than a fast SSD reads.
  A piece of 128 KiB or more is now hashed on several cores: at most four, and
  one core is always left to everything else. The hash also uses the BLAKE3
  crate's assembly, and AVX-512 on a processor that has it. The hashes are the
  same ones. Measured on a 4-core Linux machine with AVX-512: the hash alone
  went from 2.5 GiB/s to 4.8 on one core, 9.1 on two and 15.2 on four, and a
  2 GiB file copied in Checksum mode on a RAM disk took 1.9 s instead of 2.5
  (0.8 s without Checksum). Between drives slower than the hash, which is
  every hard disk and network share, nothing changes. It has not been
  measured on Windows; the benchmark has a case for that,
  `one-large-file-checksum`.
- **A guide to transfers.** [The transfer guide](TRANSFER_GUIDE.md) is a
  tutorial (a first copy, pausing, names that are taken, failures, running a
  copy again, moves, what happens after an interruption, a very large copy to
  a NAS) followed by a description of every button of the Transfers window,
  every prompt and every setting, with a picture of each screen. The UI smoke
  takes the pictures of the running app, and a test holds the guide to the
  app: a setting, button or answer that is added or renamed fails it until
  the guide names it.
- **The conflict prompt keeps its choices in view.** "Do this for all
  remaining conflicts" could be missing from the prompt, and with it the
  hint and the last choices: a dialog is as tall as its window at most and
  cuts off what does not fit, from its end. Two versions of a picture were
  enough, since a thumbnail beside each card's text leaves the path less
  width and more lines; so were long paths, or a window under some 780
  units. The choices, their hint and the check box now keep their place
  above the buttons, and the comparison above them takes the height that is
  left and scrolls when it has to.
- **The comparison's result shows its buttons in full.** With files missing
  and files that differ, the result has three buttons, and "Copy missing and
  different files" was cut off after "diffe": a dialog's buttons share its
  width in thirds. The dialog is now as wide as three such buttons need,
  where the window has the room. The first picture taken for the guide
  showed it.
- **A folder that is already there is compared from its listing.** A copy
  into a folder that exists used to ask about each file by its path: up to
  three requests at the destination and one at the source for every file
  that was there, before anything was decided. The scan now lists the
  destination folder once and looks each source file up in that list. A file
  that is there and the same (by "Size and modification time" or "Size
  only"), or that the answer skips, is settled there and never reaches a
  worker; a file that is missing is copied without a look. A folder of 7,000
  photos that were all copied before costs two listings instead of some
  28,000 requests, which on a cloud drive or a NAS is most of what a second
  run took. Checksum and "Contents, read in full" still read both files, a
  move still asks about every file that is there, and what a transfer
  reports, counts and offers to undo is unchanged. A file that appears at the
  destination after its folder was listed is still found, by the rename that
  gives the copy its name. The same listing says whether an interrupted
  transfer left a record in the folder, and which of its subfolders are
  there, so the search for leftovers and the look at each subfolder, one
  request each for every folder, are made only where the listing calls for
  them: a folder that was copied before costs one request at the destination
  instead of three, and a new folder below a new folder is created without a
  look. A move within one volume with nothing decided lists no destination
  folder, since its renames refuse a taken name by themselves. See
  [Compared from two listings](TRANSFER_TUNING.md#compared-from-two-listings).
- **A copy that is run again can skip what the last one finished.** The
  file service now keeps, for each selected folder of a copy, which folders
  below it were finished: read to the end, with every file at the
  destination. A comparison keeps the same for folders in which everything
  was the same. Retry, Continue after a restart, and the copy started from
  a comparison go by it without a question: they no longer read again the
  folders that needed nothing. A copy you start yourself is asked each
  time, "212 of the 300 selected folders were found finished on 7
  December", with **Read everything** as the default and **Skip finished
  folders** beside it, because a folder that is not looked at does not show
  what changed in it since. The question counts what the copy would really
  skip under the answer it was given for names that are taken: folders
  whose files were the same hold for every answer, and what Skip called
  finished holds for a copy that skips. The marks are used for seven days,
  and only ever make a copy not look: they never make it write, replace or
  delete. See
  [Going on with a copy](TRANSFER_TUNING.md#going-on-with-a-copy).
- **Compare with other pane…** A command beside "Copy to other pane" that
  compares the selected items with the other pane's folder, through their
  subfolders, and copies nothing: to see how far an earlier copy got, or
  what a copy would do. It is a task in the Transfers window with Cancel
  and Pause, reads folders as a copy does (each end at its own tuned pace,
  listings tried again) and opens no file. Its result puts every file in a
  class by size and time (missing, different size, same size and another
  time, the same, in the way), counts what only the destination has and
  what could not be read, and shows up to a hundred files of a class on
  request. **Copy missing files** and **Copy missing and different files**
  start the copy that would follow, without another question; Close is the
  default. That copy does not start over: it reads again only the folders
  in which the comparison found something for it to do. For Copy missing
  files those are the folders with a missing file; a folder whose files are
  all at the destination is left unread, also when they are of another size
  or time, as on a destination that does not keep a file's time. For 300
  folders with two million photos that were copied before, a comparison is
  some 600 folder listings and no request for any file. See
  [Comparing before copying](TRANSFER_TUNING.md#comparing-before-copying).
- **Each end of a transfer reads folders at its own pace.** "Folder
  scanners" was one number of threads that made a destination folder ready
  and then listed its source folder, one after the other. Now the source
  has a number of folders it lists at once, and the destination a number it
  makes ready and lists at once. In the automatic modes each is tuned from
  the entries it lists in a second: it starts at Folder scanners (8), rises
  to as many as 32 while each step lists more, is halved by a listing that
  had to be tried again, and is remembered for its drive, by role, for the
  next task. A slow source no longer holds back a fast destination, or the
  other way round. Custom has two new fields in Engine tuning, **Folder
  scanners at the source** and **at the destination** (0 = as Folder
  scanners). While folders are read, the tuning line of the row says
  "Reading folders: 4 at the source, 12 at the destination", also when no
  file is being copied. The selected folders are made ready by the scanners,
  several at a time: 300 selected folders on a share used to be 300 visits
  one after another before the first folder was read. See
  [The folders read at once](TRANSFER_TUNING.md#the-folders-read-at-once).
- **A folder listing that fails for a moment is tried again.** A source
  folder whose listing failed with a timeout or a dropped connection failed
  at once, with every file below it, and the task ended with a failure to
  retry by hand. A listing is now tried again by the tries and waits a
  file's read is tried again by, at both ends, and the row says so while it
  waits. A listing that breaks off part-way is listed again without handing
  any file on twice.
- **Pause and Resume.** Each row of the Transfers window has a **Pause**
  button. A paused copy or move starts no further file, and the files it was
  copying stop where they are, with their partial files kept. The row says
  Paused and shows no speed; **Resume** goes on from the same byte. A paused
  task leaves its place to the next task in the queue, and a resumed one
  never waits. Cancel works on a paused task. The pause is left out of the
  speed, the time remaining and what the automatic modes measure. A pause
  does not survive closing SumaFile.
- **A queue for each drive.** Tasks are started by the drives they touch,
  not two at a time whatever they are. A hard disk, a USB stick or memory
  card and an optical disc take one task at a time, so that two copies onto
  one hard disk no longer slow each other down; an SSD or a network share
  takes two; four tasks run at most. A waiting task says which drive it waits
  for, and a task on other drives starts ahead of it.
- **A file server copies between its own folders.** When both ends of a copy
  are on the same file server (two folders of a NAS, two shares of one
  server, letters mapped to them), SumaFile asks the server to copy the
  file's bytes itself, as Windows' own copy does, instead of bringing them to
  this PC and sending them back. A server that does not do it gets the
  ordinary copy. Checksum mode does not use it. The switch, **Let a file
  server copy between its own folders**, is under Engine tuning and is on.
- **Large files can bypass the Windows cache.** A new switch under
  Advanced, **Bypass the Windows cache for large files**, is off by default.
  With it on, a file of 64 MiB or more is read and written without the
  Windows cache, as `robocopy /J` does, so that a very large copy does not
  fill memory and slow other programs down. Whether the copy itself gets
  faster depends on the drives, which is why it is off: the benchmark and
  `scripts/measure-transfers.ps1` now measure it beside `robocopy /J`. A drive
  that does not allow it gets the ordinary copy.
- **Fewer transfer settings at once.** In the transfer options, Advanced
  keeps what changes how a transfer behaves. The eight numbers that only tune
  the engine (scanners, queue length, buffer size and budget, the two
  multi-stream settings, retry rounds and wait) are in a closed section,
  **Engine tuning**, at its end. The choice "Always copy" under "Decide a
  file is already up to date by" is now called **Contents, read in full**,
  which is what it does; saved settings are unchanged. The rebuild moved them
  again: see Transfer options on two pages.
- **Conflicts can be answered with a rule.** The conflict prompt has two more
  choices: **Replace if the copied file is newer** and **Replace if the files
  are different**. With "Do this for all remaining conflicts" they settle a
  whole merge without another question: each existing file is replaced or
  kept by the rule. Times within two seconds count as the same.
- **A folder copied again asks only about what changed.** Copied into the
  folder it went to before, a folder's files that are already there and up to
  date (by "Decide a file is already up to date by") are left as they are and
  count as done in the task's percentage and size while the copy runs. They
  used to count as conflicts: the bar showed only the new files until the
  question about them came. A move still asks about each, since it would
  delete their sources.
- **Use defaults puts a task back on automatic tuning.** A task that had its
  own number of files at once and was put back on the defaults in its options
  starts tuning as a new task does. It used to go on with its own number, as if
  it had learned it.
- **Large files are continued instead of copied again.** A file of 64 MiB or
  more that stops part-way stays in the destination folder under its
  temporary name, with a record of how much of it is on the drive, and the
  next transfer of the same file to the same place goes on from there. That
  holds for a failed read or write, a drive that drops out, a full
  destination, SumaFile closing, a crash and a power loss; **Cancel** still
  deletes. A file that is complete and could not be given its name, because
  another program had it open, is kept as well: the next try renames it and
  copies nothing. Until now such a file was deleted and copied again from
  its first byte, on every try.
  - While a large file is copied, a checkpoint is taken every 15 seconds and
    64 MiB: the file is flushed, and a line in its record says how far it is.
    With "Verify copies with a checksum" on, the record also keeps a
    fingerprint of each block, and a file that is continued is checked
    against those without reading the source again.
  - A row in the Transfers window says what its task kept ("2 files can be
    continued (3 GB kept)") and has a **Retry** button: on when the task
    failed or was stopped, or finished while files of it are kept. Retry
    sends each file that is left where the task was sending it, also a file
    deep in a folder. Removing such a row deletes what it kept, which the
    button's tooltip says, and "Clear completed" leaves it in the list.
  - The question about failed files marks the files that can be continued.
    Retry goes on where they stopped, Skip keeps them for later, Cancel
    deletes them.
  - Closing SumaFile stops its transfers; it used to cancel them, which
    deleted what they had written of the file in flight. The next start
    offers each transfer that was running to be continued, with everything
    that was selected for it, as after a crash.
  - The message at the next start names the kept files and has **Continue**
    and **Delete kept files**. Delete removes the kept files and nothing
    else: a transfer that was cut short stays on offer. Kept files that nobody continues or deletes
    are cleaned up after 7 days.
  - A file copied in several streams notes how far each stream got, and each
    goes on from there.
  - A cancelled file that cannot be deleted at that moment, because another
    program has it open, is not a kept file: it is not offered again, and is
    deleted the next time SumaFile comes to its folder.
  - A Replace that stopped after it had moved the old file aside is not a
    kept file either: the old file is put back the next time SumaFile comes
    to the folder, as after any interrupted Replace.
  - A kept file that turns up under another identity (a share that
    reconnected, a sync program that put a copy in its place) is compared
    with the source before it is gone on with, also when the first try at
    that failed.
  - Not continued: files under 64 MiB, files written directly to the
    destination, FTP/SFTP transfers, and files a file server copies itself.
- **An interrupted transfer can be continued.** After a crash, a kill or a
  power cut, the message at the next start has a **Continue** button. It
  starts the transfer again for what is left: files that already arrived are
  recognised and not copied again, and a move removes their sources after
  comparing them. Offered once, for a transfer of up to 200 selected items
  whose sources are still there.
- **A drive that drops out is waited for.** When a USB drive is pulled out
  or a share goes offline in the middle of a transfer, the task no longer
  fails its files one after the other. It says "Waiting for drive", looks
  every two seconds, and goes on when the drive is back; the files it was
  copying are copied again from their first byte. Cancel ends the wait. A
  different drive under the same letter is recognised by its serial number:
  nothing is written to it, and the task stops with that reason.
- **A transfer that cannot work says so before it starts.** When a task
  starts, SumaFile looks at the selection and the destination first. A
  destination it cannot write to, too little free space, and files larger
  than a FAT32 drive can hold (4 GB) are shown in a dialog, "Before copying",
  with **Cancel** and **Continue anyway**. With nothing in the way nothing is
  shown. The look takes at most two seconds; a selection too large to count
  in that time is reported as "at least" what was counted.
- A file too large for the destination's file system is refused before its
  first byte is written. It used to fail after 4 GB had been copied.
- **A full destination stops the task.** When a write fails because the drive
  is full, no further file is started, and the prompt says how many selected
  items were not copied; Retry, after room was made, goes on with them.
  Every remaining file used to fail one by one with the same error.
- **Replaced files go to the Recycle Bin.** A file that Replace replaces is
  sent to the Recycle Bin instead of being deleted, where its drive has one
  (a fixed local drive whose bin is not turned off; not a network share, a
  memory stick or a card). The
  switch, **Send files that are replaced to the Recycle Bin**, is in the
  transfer options and is on. If the new file cannot take the name, the old
  one is taken back out of the bin. After a crash between the two steps, the
  message at the next start says that the file is in the Recycle Bin. A file
  the bin refuses stops that replace (see Transfer engine rebuild). Recycling
  takes a few milliseconds for each replaced file.
- **Verification reads the drive.** In Checksum mode the copy is read back
  without the Windows cache, so that what is compared is what the drive
  returns. It used to be read through the cache, which could answer from
  memory. Where a drive does not allow such a read, the cache is used as
  before and `service.log` says so.
- **A faster checksum.** Checksum mode hashes with BLAKE3 in place of
  SHA-256. On the machine it was measured on, whose processor has SHA
  instructions, BLAKE3 hashed 2.4 to 2.9 GiB a second against 1.5 for
  SHA-256; a processor without those instructions gains more. A verified copy
  between fast drives is held up less by the processor. No hash is stored, so
  nothing else changes.
- **After a crash, a kill or a power cut, SumaFile cleans up when it next
  starts.** A transfer keeps a small list of the folders it writes into, and
  one that did not end leaves the list behind. Once the first folder is shown
  after the next start, SumaFile looks into those folders: it finishes moved
  files whose last step was lost, puts back originals that a Replace had
  moved aside, and removes partial files. The message bar says once what was
  done, and names any file that was kept because it may be the only copy.
  Until now this clean-up waited for the next transfer into the same folder.
  A transfer whose folders cannot be reached (a drive that is not plugged in)
  is named once, by where it went, and SumaFile looks again at each start
  without saying it again; a folder that is there and could not be cleaned up
  is named apart, as a warning, with `service.log` saying why. The message is
  shown even when the window shows another folder by then. A list torn by a
  power loss keeps its other lines, and a list that a later SumaFile wrote is
  left for it.
- A partial file that no record names (its line had not reached the disk, or
  the copy was stopped between two steps) is removed at the next start when
  it is provably that transfer's and nothing is lost with it. Such a file
  used to stay until someone deleted it.
- A move to another drive forces each file to disk once more, under its final
  name, before it deletes the source. A power loss could otherwise keep the
  delete and lose the rename, leaving the only copy under its hidden partial
  name.
- An interrupted Replace on a FAT32 or exFAT drive (most USB sticks and
  memory cards) is recovered. Those file systems give a renamed file a new
  ID, and recovery, which went by the ID, left the original hidden under its
  backup name and the file's own name empty.
- A Replace within one drive that cannot write its record (a full drive)
  renames the file over the existing one in one step and leaves nothing
  behind. Before, a stop between its two renames left the original under a
  backup name that nothing knew about. A read-only file is replaced that way
  too.
- An empty file of the user's beside an empty record of an interrupted
  Replace is kept at the next start; only an empty file that the transfer
  itself created is removed with its record.
- A record that could not be deleted when its transfer was done with it is
  removed at the next start, not only by the next transfer into its folder.
- A record left empty by a stop no longer makes every later transfer of the
  same file fail with "File exists" for a day.
- A transfer row no longer looks as if one file were copied at a time. While
  several files run at once its line names one and counts the rest ("Movie
  A.mkv and 7 more files").
- The Details section lists the files being copied under the folder each
  comes from, in alphabetical order, with the byte figures in one column.
  Right-click a folder or a file there for **Copy path**.
- A folder path or a file name too long for its line is shortened with "…"
  instead of being cut at the end: a path keeps its root and its last
  folders, a name keeps its start and its end with the extension, and the
  count on a row's line is never cut. The whole text is in the tooltip.
- With a bandwidth limit, large files no longer stand still until every small
  file is done. A large file asks for a whole buffer at a time and never
  collected that much while small files kept taking the allowance as it
  appeared. The files being copied now take turns at the limit.
- A same-drive move no longer reads a file back after renaming it. That cost
  several requests per file, most of all on a network share, and a file that
  could be renamed but not opened for reading was reported as failed although
  it had been moved.
- A same-drive move of a file that another program holds open no longer
  copies the whole file and then fails to delete the source, leaving it in
  both places. The file is reported as busy and is not copied.
- The Transfers window is no longer sent one tuning update for every file
  when files are copied one at a time (a hard disk, an optical disc, or a
  custom limit of one). Updates are at most five a second.
- After a move that leaves many files behind (skipped, conflicting or
  failed), deciding which source folders stay no longer takes time in
  proportion to folders times files. A tree of 8,000 folders with 80,000
  skipped files took 43 seconds at this step in a test and now takes 0.1.
- The copy buffer cache no longer fills up with buffers of sizes that are
  never asked for again. A folder of files that each fit in one buffer left
  thirty-two of them, after which every later large file allocated its
  buffers anew for as long as SumaFile ran.
- A copy no longer opens every source folder to record its identity, which
  only a move uses, and a move no longer creates and syncs a temporary record
  file for each selected folder.
- With "Write directly to the destination" on, Replace no longer destroys
  the existing file when the source cannot even be opened (held by another
  program, or not readable). The existing file was emptied and then deleted
  without one byte having been read; the source is now opened first.
- A file copied in several streams whose partial file could not be emptied
  after a failed try is not tried again in that pass. The next try would have
  taken the partial file's length for bytes already written.
- The ownership record of a file is written in one piece. Written in two, a
  stop between them left a record that recovery ignores, and with it a
  partial file that nothing cleaned up.
- A transfer starts a copy thread when a file needs one. It used to start
  thirty-two before the first file, whatever it went on to use.
- A large file reserves a copy buffer per stream only when it will be copied
  in several streams. With "Streams per large file" at 2 or more it also did
  so on drives where several streams are never used (removable drives, cloud
  folders), which lowered the number of large files copied at once.
- With a chosen transfer order, a file found by the scan is put at its place
  in the queue. The whole queue used to be sorted again for every file.
- The times and the read-only attribute of the folders a transfer created
  are restored by several threads when there are many folders, which shortens
  "Finishing" on a network share.
- **Copy to other pane** and **Move to other pane** act on the pane that was
  the other one when the command started. If the active pane changed during
  the transfer, the pane the files came from was sent to the destination.
  When both panes show the same folder the command is refused, because every
  item would land on itself.
- A moved file can no longer be deleted as a leftover. A move deletes its
  source once the file has its final name; when the power failed or the drive
  was pulled out before that rename had reached the disk, the complete file
  was back under its `.sumafile-partial` name, and the next transfer into
  the folder deleted it, the only copy. The record of a move now says so. A
  partial file whose source is gone is never deleted: it gets its final name
  when it is complete and the name is free, and is kept otherwise. A move now
  also writes each file to disk before deleting its source, whatever "Flush
  to disk before finishing each file" says.
- A file that a move wrote directly under its final name is covered by the
  same rule as a moved partial file: with its source gone, recovery never
  deletes it. And a different file that has taken the source's name since
  does not make the moved file a leftover again.
- A file written directly whose record can be neither removed nor marked
  complete is removed at once and reported as failed. It used to stay until
  some later transfer into the folder deleted it.
- "Write directly to the destination" no longer applies to a file that
  replaces an existing one. Written directly, the existing file was emptied
  before the first byte was copied, so a failed or cancelled Replace left
  neither the old file nor the new one. Such a file is now copied under a
  temporary name first, and the existing file stays until the new one is
  complete. FTP/SFTP downloads follow the same rule.
- A file written directly to its final name is complete as soon as its
  record is removed. Finishing it used to write a mark into the record first;
  on a full drive that failed, the file was reported as copied all the same,
  and the next transfer into the folder deleted it.
- Replace no longer removes a folder. A folder that took the destination's
  name while the file was being copied used to be moved aside and deleted
  with everything in it; it is now reported as a conflict.
- A file is copied again from its first byte after a failed write, a failed
  flush or a checksum mismatch. The next try used to continue the partial
  file where it stood. After a checksum mismatch that meant writing nothing
  and verifying the same wrong bytes until the tries ran out; after a failed
  write it meant keeping bytes the drive may never have taken. A try that
  failed while reading the source still continues the partial file.
- Retrying a failed move no longer deletes the source of a file that was
  never copied. A file found at the destination counted as the copy when it
  matched by the chosen check mode, and with "Size only" or "Size and
  modification time" a different file can match. A retried move now compares
  the two files in full before it deletes the source.
- Two conflicts with one destination can no longer both be answered with
  Replace. Two files of one name from different folders, both answered with
  Replace, were transferred one over the other, and in a move the first was
  then gone from both places. Replace is offered for the first only, and the
  service refuses a second item for a destination another item of the same
  pass already has.
- A retried item that cannot be started, such as one whose source is gone,
  fails by itself. It used to end the whole retry before anything was
  transferred, without saying which item it was.
- A move within one drive that replaces a file records the replacement
  before it starts. The existing file is renamed aside and the moved file
  renamed into its place; when SumaFile stopped between the two, the
  destination was missing and its file lay under a hidden
  `.sumafile-replace-backup` name that nothing ever restored. The next
  transfer into the folder now puts the file back, or deletes the backup when
  the replacement had already happened. This costs one flush to disk for each
  replaced file.
- An internal error while one file is copied fails that file, and the rest
  of the task carries on. It used to end the file's copy thread; the task
  then stopped with "Copy workers stopped unexpectedly", or never ended and
  could not be cancelled.
- What an interrupted transfer of 1.1.5 or earlier left is cleaned up after
  an upgrade. Those versions recorded a file's identity in a shorter form
  that this version never matched, so their partial files stayed and an
  interrupted Replace was not undone.
- One line that cannot be read no longer keeps recovery away from every file
  a folder's record names. A write that fails, on a full drive for example,
  leaves part of a line; the lines before and after it are now acted on.
- A record that names nothing is deleted once it is a day old. A transfer
  that stopped right after creating its record left an empty file for good.
- The file service writes its warnings to `service.log`: each retried try
  with its reason, a record that recovery kept, a file whose times could not
  be set. They were produced and then dropped, because no logger was
  installed.
- `operations.jsonl` records, for the pass that ends, its duration, bytes
  and files, and every item that failed with its reason (the first 200). It
  used to carry the first failure's message only. The file is begun again at
  4 MiB, with the full one kept as `operations.jsonl.1`; it used to grow
  without limit.
- When a file cannot be given its final name and its partial file cannot be
  removed either, the failure says both. The clean-up's error was discarded.
- One file that fails again and again no longer empties the lane. Every
  window with a retry halved the number of files copied at once, so one
  file retried for four seconds took 32 files at once down to 2. A file's
  first retry now halves the lane, and the lane halves again each time the
  number of files that have retried in the bout doubles: one file retried
  again and again halves it once, many files failing bring it down fast.
- A number of files at once that retries forced down is no longer
  remembered for the route; every later transfer on it started that low. The
  setting it is compared with is the one the lane had settled on before the
  retries, and a change of settings during the task keeps it. In exchange,
  what a task learned is now saved also when some of its files failed or met
  a conflict, which say nothing about the route.
- A file costs fewer calls to Windows: 15 for a small file copied into a
  new folder, from 22, counting the look for alternate data streams below. The source is opened once and its size and times are
  read through that handle; a copy no longer reads the source's file ID,
  which only a move needs; in a folder the transfer created, SumaFile no
  longer looks for a file under the final name first; and the partial file
  is renamed through the handle it was written through instead of being
  opened again. How much faster that makes a transfer has not been measured
  on Windows yet.
- Creating the record of one destination folder no longer holds up the
  files of every other folder, and forcing one file's line to disk no
  longer holds up the other files of its folder.
- A transfer benchmark and a count of the file-system operations each file
  costs, for developers. A test pins the count, so a change that adds a
  call to every file shows. See
  [Measuring a transfer](TRANSFER_TUNING.md#measuring-a-transfer).
- The speed is measured on the bytes written. Skipped files, files
  recognized as already copied and files a same-drive move renames no longer
  raise it, in the first pass or after Retry; a file copied again in a later
  round counts again. Their bytes still count toward the percentage.
- The time remaining follows how fast the bytes done grow, skipped files
  included. In a merge that skipped most of a tree it read hours for minutes
  of work.
- A file set aside for a later retry round keeps its bytes in the task's
  bytes done, so the bytes done no longer fall and rise again around a
  retry, nor fall while the folders' times are set after a file failed.
- When nothing has been written for three seconds, or for two and a half of
  the usual gaps between writes when they come further apart, the speed
  reads "Calculating speed" and no time remaining is shown. The last speed
  used to stay on screen. A slow transfer, whose file is written a buffer at
  a time seconds apart, keeps its speed, and a file's line moves at least
  every half second.
- "Finishing" is shown while the task's last file finishes and while the
  times of the folders it created are set, until the task ends. It used to
  appear for every file that finished while others were still being copied
  or waited for another round, and the next update took it off the row.
- The row names the file just done between two files, also a skipped or
  renamed one. With one file at a time it used to show no name for a moment
  after each file, or "Preparing transfer" for a whole merge that skipped
  every file. Details is emptied once no file has been in flight for half a
  second in a row; it kept files that were done while a slow scan found the
  next. (Counted from the first gap between two files, it emptied Details in
  the middle of any copy of one file at a time that ran half a second.)
- A copied file keeps its alternate data streams, among them the mark
  Windows puts on a downloaded file, which makes Windows ask before the file
  is run. A copy used to carry the bytes only, so a copied download ran
  without the warning. A destination that cannot hold streams (FAT, some
  shares) gets the file without them, and `service.log` says so. Any other
  failure to copy a stream (another program holds it, the disk is full)
  fails a move, which keeps its source and tries the file again.
- A copied file or folder keeps its Hidden, System and not-indexed
  attributes; only read-only was kept, so a copied `desktop.ini` showed in
  every folder it was copied into. A copied folder also keeps its creation
  time.
- A destination that refuses a file's times (FAT holds no date before 1980),
  or one of its attributes, still makes the copy visible, and read-only when
  its source is. All were refused together, and the copy kept the Hidden
  attribute of its temporary file.
- A file whose name is as long as a name can be (255 characters, or 255
  bytes on a share a NAS serves) can be copied, replaced and written
  directly. Its temporary names added up to 41
  characters to its own, so any name longer than about 214 characters
  failed. A temporary name that would be too long now cuts the file's name
  and marks the cut with `~`.
- A move between two drive letters of one volume, from a `subst` letter
  into the folder's own drive, or from a mapped drive to its share's path,
  renames the files. It used to copy every file and delete the source,
  because the paths began differently.
- Tasks running at the same time share the bandwidth limit: together they
  use at most the highest of their limits, and each stays within its own.
  Two tasks limited to 10 MB/s used 20. They take turns a task at a time,
  however many files each copies at once. FTP/SFTP transfers share the
  plugin's limit the same way.
- An FTP/SFTP download clears its temporary file's Hidden attribute once the
  file has passed its checks, before it gets its name; nothing did. A drive
  that refuses is noted in the log. A retry empties the temporary file
  through its handle.
- A move with Replace into a folder where another drive is mounted copies
  the file. The refused rename went into the Replace swap, which was refused
  the same way, and the file failed.
- Recovery also cleans up what an interrupted copy of 1.1.5 left with "Write
  directly" on. Its records are named after another hash of the path, and
  were passed over: the half-written file stayed under its name for good.
- A folder that cannot be read while a task scans the selection fails the
  files already found and not yet copied with its error, so that Retry
  offers them. They were reported neither copied nor failed.
- An app and a file service of different builds that write different
  binary frames say so when they connect. The connection used to end on the
  first folder listing with "IPC pipe closed".
- Checksum mode flushes each file to disk before it reads the file back, and
  verifies it before the file gets the source's read-only attribute. A
  read-only file whose checksum did not match could not be tried again.
- Cleaning up after an interrupted transfer never removes a folder that a
  record names, and a damaged record no longer stops the transfer that finds
  it.
- Before copying into an existing folder, SumaFile looks for records of an
  interrupted transfer there. On Windows it now asks for those records by
  name instead of listing the folder, which on a network share was the full
  listing of a large folder before the first file. Recovery at start asks
  for its own files by name the same way.
- The transfer options dialog shows the service's own defaults when nothing
  has been saved: a 256 MiB copy buffer budget and no extra streams per large
  file. It used to show 192 MiB and 4 streams, so the first change to any
  setting also saved those two values.
- A task's own transfer settings apply for as long as the task runs. They
  used to lapse 24 hours after they were saved, also while the task was still
  queued or running.
- Copying many small files is faster: about 1.8 times the files per second
  in a test on an NVMe SSD with the default settings (3,000 files of 4 KiB
  into one folder: 1,199 a second before, 2,139 now; into 300 folders of ten:
  1,850 and 3,480). SumaFile keeps a record of every file it is copying,
  which is what lets it clean up after an interruption. Each file used to
  get a record of its own, created, written to disk and deleted beside it. A
  transfer now keeps one record per destination folder and adds a line to it
  for each file.
- What that changes after an interruption: a crash or a kill of SumaFile is
  cleaned up as before. After a power loss, a file that was being copied may
  leave a hidden `.sumafile-partial` file that no record names, at most one
  for each file being copied at that moment, and SumaFile does not delete
  those by itself. No file under its final name is affected, and the original
  of a file being replaced is protected as before. Records left by earlier
  versions are still cleaned up, and an earlier version leaves the new
  records alone. See [Recovery](TRANSFER_TUNING.md#recovery).
- Undo and Redo of a copy or a move no longer take a file they could not
  check for one that is gone. A file whose path is longer than 260
  characters, or one on a share that is offline or refused access, counted
  as already undone: Undo said it was done and left the file where it was,
  and a Redo of it failed every time. Such a file is now sent to the file
  service, which handles long paths; only a file that is missing is left
  alone.
- Undo, Redo and Undo again of a copy removes every copy. When the first
  Undo had failed part-way, the copies it removed before the failure were
  made again by Redo and then left behind by the next Undo.
- An Undo or Redo of a copy into an existing folder that fails on one file
  keeps what it did with the others. A Redo that had restored some files
  from the Recycle Bin before one failed then stopped at the first of them,
  "The destination already exists", every time after; an Undo that could not
  remove one file forgot where the others had gone in the Recycle Bin, so
  Redo copied them again from their sources and left the old copies in the
  Recycle Bin.
- Redo no longer takes a file put in a copy's place since the Undo for the
  copy. It counted as copied again, and the next Undo sent it to the Recycle
  Bin. Redo now reports it in the way until it is moved or renamed. A file
  that is no longer where Redo would take it from is left out, and the status
  line says how many were; Redo used to fail on it every time.
- Undoing the move of several folders into existing folders moves the files
  of each back in a call of its own. The first file of each folder used to
  go back with the previous folder's files, under that folder's settings.
- A refresh of the panes that fails after a successful Undo is shown as such.
  It used to read as a failed Undo, with a **Remove from undo history**
  button that did nothing.
- `operations.jsonl` goes on being written when the full file cannot be set
  aside as `operations.jsonl.1`, because that file is read-only or in use.
  Every line was dropped from then on.

### Plugins

- A plugin's backend answers only SumaFile. Each time SumaFile starts a
  backend it gives it a new secret on its standard input, and the backend
  answers no connection that does not present it. Any program of the same
  user could open a backend's pipe and send it requests; without the secret
  it is now refused. The bundled plugins and plugins built with the `sumafile-plugin`
  crate get this by being rebuilt; a backend that does not read the secret
  works as before. Plugin authors: see
  [Launch token](PLUGINS.md#launch-token).
- A backend that serves the file service as well (an archive plugin) no
  longer exits when the service connects and leaves before SumaFile itself
  has connected. It waits for SumaFile.

### Keyboard shortcuts

- A shortcut on Plus, Minus, Comma, Period, Slash or Backslash is registered
  on that key of the main keyboard, and on the numeric keypad's key as well
  where there is one. Plus, Minus, Comma, Period and Slash used to answer
  only on the keypad, Backslash answered on the keypad's Divide, and a
  PrintScreen shortcut on nothing. A shortcut recorded in Settings names the
  key the same way, so what is recorded is what is registered.

### Other changes

- **Settings has pages for transfers, for all settings as one file, and for
  diagnostics, and four choices for file lists.**
  - *Transfers.* The transfer defaults are a page of Settings, with the same
    form as the Transfer defaults dialog of the Transfers window. They are
    saved with Save, like the other pages. The button under Behavior that
    opened the dialog is gone.
  - *Backup & reset.* Export settings writes SumaFile's own settings to one
    file, and Import settings applies such a file at once. The file leaves
    out the settings of plugins, which can hold account details, and what
    belongs to a session: the recent folders, the open tabs and what the
    transfer engine measured on this PC. An import checks every value for
    its kind and skips and names the ones it cannot use; a file that is not
    a settings file, or was made by a newer SumaFile, changes nothing. The
    settings from before an import are kept, and Undo last import puts them
    back.
  - *Reset this page* puts the settings of the page that is showing back to
    their defaults. Restore defaults still does it for every page, and now
    includes the transfer defaults and the log detail.
  - *File lists.* Numbers in names are ordered by their value, so `file2`
    comes before `file10`, as in Windows Explorer. This is on unless turned
    off under Behavior, and it changes the order of folders that have such
    names. One click can open files and folders instead of two. Sizes can be
    written as Windows shows them, in decimal units, or as exact bytes, and
    dates as Windows is set or year first.
  - *Diagnostics.* The file service's log can be set to problems only (as
    before), to problems and what was done, or to everything; the change
    takes effect on Save, without a restart. Save diagnostic report writes a
    text file with the version, Windows, the plugins, the settings and the
    end of each log, without the folders the user set, the bookmarks or any
    plugin setting, and with the user's name taken out of the log lines.
    Restart without plugins, and the command line option `--no-plugins`,
    start SumaFile with no plugin read or run; the window's title says so.
- **The duplicate checker is faster, fits its window, and has its options.**
  - *Its window* no longer has to be stretched: a group's line was as wide as
    its three buttons and was cut off. Rows now fit the list and shorten long
    names, and the actions are in menus: **Select** (keep the newest, the
    oldest, the shortest path, the copies in a folder, or select by pattern),
    **Protect** (folders nothing is selected in), and a right-click on a row
    (preview, open, show in folder, keep only this copy). A double-click
    previews. The list draws only the rows in view. The window opens at the
    size it was closed at, and its options are kept between scans.
  - *Its scan* lists folders and reads files several at once (one at a time
    on a hard disk, eight on an SSD or a share), reads a small file once
    instead of twice, looks at the two ends of a file before reading all of
    it, and hashes with BLAKE3. It can keep its hashes, so that a scan of the
    same files again reads only what changed. Measured on 20,060 made-up
    files: 2.0 s before and 0.56 s now on a RAM disk; with a share's delay on
    each listing and file, 60 s before, 6.6 s now and 0.25 s for a second
    scan. It finds the same copies.
  - *Its options:* several folders, and copies across them alone; a largest
    size; kinds of file (photos, videos, music, documents, archives, or a
    list of extensions) and extensions to skip; hidden and system files left
    out; links and junctions followed; and a quick preview by size and name,
    or by name, which reads nothing and is marked as unconfirmed.
  - *Its actions:* the Recycle Bin, a move into a folder (through the
    Transfers window), a permanent delete, or replacing copies with hard links
    on an NTFS drive. Before any of them every group is checked again by the
    file service, and a group whose files changed since the scan is left as it
    is and named. One copy of every group always stays.
  - The list can be sorted, filtered, and exported as CSV.
- A damaged saved scan can no longer make the file service's reader panic.
  The first line of a scan says when its pass began, in seconds since 1970; a
  line damaged so that the number is too large to be a time (thirteen digits
  are enough on Windows) was added to a time all the same, which panics. Such
  a file is now no scan, like any other with a first line that cannot be
  read. The tests with made-up input found it when they were run at twenty
  times their usual number of cases.
- Comparing two large files that differ nearly everywhere is about twice as
  fast (measured: 507 to 976 MiB/s on a RAM disk). Once the 128 rows that are
  shown have been found, the rest of the differing bytes are counted many at
  a time instead of one by one. The result is the same.
- Searching for a name or in file contents without regard to case uses one
  function, the core's, in place of a second one the file service had for
  itself. It finds the same and was as fast or faster in everything measured:
  300,000 names in 4 to 7 ms instead of 5 to 18, and 64 MiB of text in 26 to
  45 ms instead of 52 to 67.
- A damaged frame from the file service can no longer make the app set aside
  memory for entries that are not in it. A frame's lists begin with a count,
  and the count was taken at its word: fourteen bytes that claimed eight
  million entries made the reader ask for 64 MB before it found the frame too
  short. A count larger than what is left of the frame is now refused at
  once. The new tests with made-up input found it.
- Uninstalling SumaFile removes its Start menu and desktop shortcuts also
  when one of them is open elsewhere at that moment (the shell showing its
  icon, a virus scanner reading it). The uninstaller tried once and said
  nothing, and the shortcut stayed, pointing at a folder that was gone. It
  now tries for five seconds.
- An Undo that fails can be taken out of the undo history. The message now
  has a **Remove from undo history** button. A step that could never succeed,
  such as undoing the copy of a file that is in use for good, used to stand
  before every earlier step until the window was closed.
- Undo no longer fails on a file that is already gone. Undoing a copy, a move
  or a new file whose result had been deleted or moved since failed every
  time; such an item now counts as undone.
- Undoing a copy or move into an existing folder asks the file service once
  for every 500 files instead of once for every file, and an Undo that
  stopped part-way goes on with the files that are left.
- A smart folder with a quote in one of its file types or dates no longer
  comes up empty in an indexed folder.
- Closing a Properties window stops the size calculation of its own folder.
  With two calculations running it used to stop the newer one and leave the
  older running, and a calculation could go on after the app had closed.
- Settings and cached column values are read on a second database
  connection, so they no longer wait while a batch of column values is
  being saved.
- The cache of column values (dimensions, duration and the like) is kept to
  200,000 entries; the ones saved longest ago are removed first. It used to
  grow for as long as the profile existed.
- Opening a folder whose path differs from the current one only in case or in
  a trailing separator no longer adds a second Back entry.
- Copying items into the folder they are already in makes duplicates whether
  one item or several are pasted or dropped; the conflict prompt offers to
  keep both. A move into that folder, which would change nothing, is refused
  for any number of items. One item used to be refused where two or more
  were duplicated.
- In a development checkout the app starts whichever of the debug and
  release builds of the file service was written last, instead of a debug
  build whenever one exists.
- **Open with**: a shortcut with a harmless name can no longer start a
  program on the blocked list; the list is also applied to the program the
  shortcut points to.
- A file opened from inside an archive with **Open with** is no longer
  deleted under a program that handed it to a window already open. The
  temporary copy is removed a day later instead.
- Saving two smart folders at nearly the same time no longer loses one of
  them.
- Deleting or moving many selected files no longer rescans the listing cache
  once per file.
- Comparing two files opens each of them once, not once per row shown.
- Remote: saved connections no longer fail with "database is locked" when a
  new connections database is opened twice at the same moment.

### Maintenance, CI and releases

- Built with Rust 1.100.1, the .NET SDK 10.0.404 and Node 24.22.3 (#109).
  The `filetime` crate marks its functions as deprecated when built with
  Rust 1.99 or later, and CI treats every warning as an error, so
  `simplefile-core` sets file and folder times with the standard library now
  and no longer depends on `filetime`. On Windows the times of a read-only
  file can be set by path as well.
- The UI smoke takes the pictures of the transfer guide (`guide-*.png`, kept
  beside the polish screenshots of a passing run and in CI's
  `sumafile-winui-runtime` artifact), in the scenarios that show a transfer
  screen and in a new `transfer-guide` scenario for the settings dialogs and
  two prompts. `scripts/update-transfer-guide-screenshots.ps1` brings them
  into `docs/assets/screenshots/transfer-guide/`, and with `-Smoke` it runs
  the smoke first: one command on Windows takes new pictures and puts them
  into the guide's folder (`npm run guide:screenshots` is the same). When
  the smoke fails, nothing is changed.
- **The UI smoke looks at every dialog for controls it cuts off.** A dialog
  cuts off what does not fit without any sign of it; a button's text and a
  check box were lost that way. Every dialog that is open while the smoke
  runs is now looked at, whichever scenario opened it: each button, check
  box, choice, field, list box, switch and slider must lie within the part of
  the dialog that shows it (within a list or pane that scrolls, only the way
  that does not scroll), and each button with a plain text must have room for
  it. The run fails at its end with every finding, and it fails too when
  fewer than 5 dialogs were looked at. The rules are `DialogVisibility` in
  SimpleFile.Core, with tests; running text is not checked.
- **What SumaFile must never do to a file is written down and held to its
  tests.** [INTEGRITY_RULES.md](INTEGRITY_RULES.md) has thirteen rules (a
  half-written file never has its final name, a move never destroys the only
  copy, a comparison changes nothing, recovery touches only what a record
  carries the identity of, and so on), each with the tests that hold it.
  `scripts/tests/integrity-rules.test.mjs` runs with the repo checks and
  fails when a test a rule names is renamed, removed or switched off.
- **Release builds are optimized across crates.** The workspace has a release
  profile with "thin" link-time optimization. Measured on the file service in
  a Linux build: the program is 38% smaller (1.8 MB against 2.9), and a build
  takes about a minute longer for each program on four cores. The transfer
  benchmark showed no change in speed beyond its own noise, as a transfer is
  held up by its drives; the full kind of optimization and a single codegen
  unit cost two to four minutes a program and gained nothing more in speed.
- **CI has options when it is started by hand.** Actions, **CI**, **Run
  workflow** now offers five: open a pull request with the transfer guide's
  new pictures, build the transfer benchmark kit, run every job even after an
  earlier one failed, make 20 or 100 times the usual cases in the tests with
  made-up input, and make ten sweeps of the crash tests instead of three. A
  push has none of them, and none takes a check away: a run started without
  options is the run a push makes, which the nightly and the merge gate rely
  on. [CI maintenance](CI_MAINTENANCE.md#options-of-a-run-started-by-hand)
  describes each. The pictures job is the one job of CI that can write to the
  repository, and only to open that pull request.
- **The transfer benchmark kit can be built again.** The documentation said
  to start the "Transfer benchmark kit" workflow, which GitHub offers no
  button for: a workflow file can be started by hand only once it is on the
  default branch, and that one is not. The kit is now built through CI's
  option, from any branch.
- **Tests with made-up input for what is read back.** The files and frames
  SumaFile reads without having written them just now (a saved scan, the
  ownership records recovery goes by, frames from the file service's pipe,
  plugin manifests) are now also tested with thousands of cut-off, repeated
  and damaged inputs made from a case's number, so every run makes the same
  ones and a failure names its case. They use no new dependency and run with
  the other tests on every push. A run of CI started by hand can make 20 or
  100 times as many cases (`SUMAFILE_FUZZ_CASES`); the first cases are the
  usual ones either way.
- Every file of a release is attested with GitHub's build provenance:
  `gh attestation verify <file> --repo conniecombs/SumaFile` checks that it
  was built by the release workflow from the tagged commit. A release also
  carries `SumaFile-sbom.spdx.json`, the Rust crates and NuGet packages it is
  built from; the step fails when the list misses either kind.
- Every push to the development branch runs CI in full, with the installer
  verification; the nightly takes a passing run as its gate.
- Every action a workflow uses is pinned to a commit, with its version in a
  comment, and Dependabot keeps the pins, those of the composite actions
  included, up to date.
- The four workflows that build installers set WiX and NSIS up with one
  shared action.
- What a transfer costs is pinned for every benchmark case, in every CI run:
  its reads, writes, flushes, renames, deletes and listings exactly, the
  other file-system calls (one more per file allowed on Windows) and the
  most memory its buffers hold. A change that makes a transfer do more
  fails the run on the commit that made it. The benchmark reports that
  memory too.
- The Release build workflow's "Clean" option is passed to the build; it did
  nothing. The workflow checker now fails on any option a workflow offers and
  does not use.

- **Measuring on your own drives.** `scripts/measure-transfers.ps1` runs the
  transfer benchmark between two folders, copies trees of the same shape with
  robocopy and with Windows' own copy, and writes the times side by side to a
  report. A PC without the Rust toolchain gets the benchmark as a program
  from the new "Transfer benchmark kit" workflow. See
  [Measuring a transfer](TRANSFER_TUNING.md#measuring-a-transfer).
- Removed code nothing reached: the staged-folder path of the transfer
  engine with its completion manifest, an unused transfer view model, the
  old folder-metrics controller, fourteen unwired event handlers and several
  unused helpers.
- The check for Windows device names (`CON`, `COM1`, ...) and the rule for a
  free "name (n)" each exist once, in the transfer crate. Row decoration keys
  and thumbnail cache keys share one path rule.
- **Crash tests for the transfer engine.** Every call that changes the file
  system during a transfer has a marker before it, and a test fails when one
  is missing. The tests stop thirteen kinds of transfer at each marker in
  turn, run recovery and check that no file is lost, that nothing
  half-written has a final name, that nothing is left behind and that a
  second run finishes the job; a variant also cuts everything that was never
  flushed, as a power loss does. They found the empty record and, on their
  first run on FAT32 and exFAT disks, the Replace that was not recovered. CI
  makes every sweep three times and runs the recovery and crash tests once
  more on a disk of each of those file systems. See
  [CI](CI_MAINTENANCE.md#ci).
- **Nightly builds.** A new workflow builds the development branch
  (`WorkingBranch`) on each night it changed, after that commit passed the
  branch's CI with the installer verification, and publishes the setup, the
  MSI and the portable ZIP as one prerelease tagged `nightly`. Its files are
  replaced every night and keep their names, and the README's Install section
  links to them beside the stable release. A nightly shows a version such as
  `1.2.0-nightly.20261128.gaf2dde9`, does not update itself, is never offered
  by the updater, and offers the stable release once that is newer. See
  [Nightly builds](CI_MAINTENANCE.md#nightly-builds).

### Dependencies

- Added the Rust crates the new picture decoders use: `exr`, `tiff`,
  `jxl-oxide`, `resvg`, `image_dds`, `zune-jpegxl` and `zune-core`. Video
  thumbnails use the `windows` crate for Media Foundation and Direct3D.
- Removed the Rust crate `notify`; SumaFile's own folder watcher replaces
  it. `windows-sys` replaces `winapi` in SumaFile's own code.
- Updated the Rust crates `fast_image_resize` from 6.1.0 to 6.2.0, `zip`
  from 9.6.1 to 9.8.2 and `russh` from 0.65.2 to 0.65.4.
- Updated the Rust crate `curve25519-dalek` from 5.0.0 to 5.1.0 for
  RUSTSEC-2026-0620, a wrong result in its AVX-512 code. SumaFile uses the
  crate to check the signature of an update and for SFTP. By the advisory,
  the worst case for a signature check is that a valid signature is taken
  for invalid.
- Updated the Rust crates `serde`, `serde_core` and `serde_derive` from
  1.0.229 to 1.0.230. Their 1.0.229 release was withdrawn from crates.io,
  and the dependency audit refuses a withdrawn release.

---

## [1.1.5] - 2026-11-22

See the [v1.1.5 release notes](RELEASE_1.1.5.md).

### Transfers

- Copy and move merge matching folders, including empty folders, without a confirmation.
  Same-path files and file/folder conflicts still prompt. An individual answer applies
  to its exact path, and Keep both also works when both files have matching size and date.
- Merge Undo and Redo track the files added and the directories created. A move also
  records the source directories it removed. Undo preserves existing destination content.

---

## [1.1.4] - 2026-11-20

See the [v1.1.4 release notes](RELEASE_1.1.4.md).

### Transfers

- Copies into a folder reached by clicking a middle breadcrumb failed after
  every file had been written. The breadcrumb bar joined a drive root and its
  first folder as `V:\\sync` (two separators), as did the path-join helper for
  a drive root. In the failure this was diagnosed from, files were written
  under such a path but the rename that moves a finished copy into place was
  refused ("The parameter is incorrect"), so every file was reported failed
  and its `.sumafile-partial` file stayed behind. Both joins are fixed, and
  the transfer service now collapses repeated separators in every source and
  destination it receives before planning.
- A file that fails for good after its last byte no longer makes the progress
  bar run backwards: its bytes stay in the readout, and the final error report
  counts what was written. A file set aside for a later retry round is not
  resumed: its partial file is removed and the retry copies the file again
  from the start. While it waits for its round its bytes are out of the
  readout; they return when the retry starts.
- The rename that publishes a fully copied file waits out a file held open by
  a scanner or indexer with the whole retry budget rather than three attempts;
  when the Replace flow fails while moving the existing file aside, the error
  also names the rename refusal that came first; and a retry no longer fails on
  the ownership record an earlier attempt's failed cleanup left behind, it
  recovers that attempt's partial and takes the record over.

### Details view columns

- Right-click a column header, or open "Columns" from the list background's
  menu in the Details view, to pick columns: a toggle per column, the presets
  as starting points, and the name column always on. Each pane keeps its own
  choice, saved with the layout.
- Three new free columns come with every listing: Created, Accessed and
  Attributes (Explorer's R H S A C E O T letters, L for a reparse point). They
  sort in the service like the others.
- Five columns are read per row on demand: Dimensions (images), Duration
  (audio and video), Date taken and Camera (photos), Pages (PDF). Folder size
  and Items are read the same way. A cell shows "…" while the row can have a
  value that has not been read; click it to read that one value. The Rust
  service reads the files (JPEG, PNG, GIF, WebP, BMP headers; MP3, FLAC, WAV,
  M4A, OGG, Opus, AAC and MP4, MOV, MKV, WebM containers; EXIF; PDF page
  trees), caches each value by the file's size and modified time in
  metadata.db, and never reads more than two folder trees and four files at a
  time. AVI, WMV, MPEG and ASF durations come from the Windows property system
  instead, two at a time, and are cached too.
- Each on-demand column reads either as rows appear (the default for all but
  folder size) or only when asked ("Read as rows appear" in the header menu).
  "Calculate … for this folder" reads a column for the whole folder, with its
  progress in the status line and a "Stop calculating" item. Sorting by a
  column that reads as rows appear reads the whole folder first, 5,000 rows at
  most; above that the status line says how many were left unread. The
  "folder sizes" setting makes the Size column read folder sizes as rows
  appear, as it did before.
- The binary listing frame is version 2: every entry carries the three free
  columns. Three IPC methods: `get_entry_facts` (streams `entry-facts`
  notifications), `cancel_entry_facts`, `put_entry_facts`.

### Dependencies

- Updated the NuGet package `System.Drawing.Common` from 10.0.11 to 10.0.15.

---

## [1.1.3] - 2026-11-18

See the [v1.1.3 release notes](RELEASE_1.1.3.md).

### Properties

- A folder's Properties dialog counts its files, folders and size through
  every subfolder as soon as it opens, instead of after a "Calculate totals"
  click. The one button stops the walk, and starts it again once stopped or
  failed; closing the dialog stops it too.

### Thumbnails

- Photos are turned the way their Exif orientation says. A portrait photo
  from a phone or camera stores the sensor's landscape picture plus a tag
  that says how to turn it; thumbnails ignored the tag and showed such photos
  on their side. The thumbnail in the file grid, the preview pane's image and
  the Properties picture are all made by the same code and are all upright
  now. The disk cache key carries a format version, so thumbnails cached by
  earlier versions are made afresh once rather than shown sideways.
- The small preview most cameras embed in a JPEG is used as the thumbnail
  when it is at least as large as the thumbnail asked for and has the
  picture's shape. For the file grid's 128-pixel thumbnails that skips
  decoding the photo entirely: under 1 ms instead of about 80 ms for a
  24-megapixel photo (measured one thread, on a Linux server processor). A
  preview padded to another shape, damaged, or smaller than the thumbnail is
  not used. The preview pane and Properties ask for larger thumbnails than
  cameras embed, so they still decode the photo at reduced size as in 1.1.2.

### CI, releases and maintenance

- Dependabot's NuGet updates failed the locked restore (NU1004) because
  Dependabot regenerates the lock file of the project it bumps but not those
  of the projects that reference it. A `nuget-locks` maintenance recipe now
  repairs that: it applies the pull request's package versions to current
  main, restores every lock file and proposes a superseding pull request,
  which the merge gate verifies by replaying the restore. Plugin and template
  projects join the dependency-only merge allowlist.
- `System.Drawing.Common` is back on the .NET 10 line (10.0.11); the 11.0.0
  bump had mixed the next .NET's runtime packages into the app build.
  `npm run check:dotnet-packages` keeps `System.*` and `Microsoft.Extensions.*`
  on the targeted .NET's major.
- The Windows UI smoke has a `thumbnails` scenario: a folder of camera-like
  photos with embedded previews and portrait orientation tags, timed for the
  viewport, cold and warm, with every portrait checked to come out upright.
- A release run stops at validation when its version is already published;
  a draft can still be rebuilt.
- Dependabot's NuGet updates: the three packages `docs/PLUGINS.md` pins for
  plugin authors leave the grouped update, and major versions of `System.*`
  and `Microsoft.Extensions.*` (the next .NET's) are ignored.
- The Windows UI smoke waits for the state each step needs instead of fixed
  delays in five places, and reports managed memory figures that can be
  compared between runs (`liveManagedBytes`, `allocatedBytes`).
- Dependabot ignores the three packages `docs/PLUGINS.md` pins
  (`CommunityToolkit.Mvvm`, `Microsoft.Windows.SDK.BuildTools` and
  `Microsoft.WindowsAppSDK`) altogether: left only out of the grouped update,
  each arrived as a failing pull request per project directory. A bump of one
  is made by hand, together with that table.
- The merge gate closes maintenance proposals that can no longer merge: one
  that `main` has moved past, and a lock-file repair whose Dependabot pull
  request has closed or moved. Each is closed with a note saying why. See
  [CI maintenance](CI_MAINTENANCE.md).

### Dependencies

- Updated the Rust crates `rusqlite` from 0.41.1 to 0.43.0, `zip` from 9.5.0
  to 9.6.0 and `ureq` from 3.5.1 to 3.5.2.
- Updated the NuGet packages `Markdig` from 1.3.2 to 1.6.0,
  `Microsoft.Extensions.DependencyInjection` from 10.0.0 to 10.0.15,
  `System.Data.OleDb` from 9.0.6 to 9.0.23, `Microsoft.NET.Test.Sdk` from
  18.9.0 to 18.12.0 and `xunit.runner.visualstudio` from 4.0.0 to 4.0.1.

---

## [1.1.2] - 2026-11-18

See the [v1.1.2 release notes](RELEASE_1.1.2.md).

### Thumbnails

- A JPEG is decoded straight to a half, a quarter or an eighth of its size
  when the thumbnail is that much smaller than the picture. The file service
  used to decode the whole photo and then shrink it; decoding was about 80%
  of the time a new thumbnail took. The reduced decode keeps at least two
  source pixels for each thumbnail pixel.
- Thumbnails are scaled with SIMD (`fast_image_resize`): a Lanczos filter
  for sources up to 2.5 megapixels, a box average above that.
- Measured on generated photos at 128 pixels, one thread: a 24-megapixel
  JPEG went from 209 ms to 89 ms, a 12-megapixel JPEG from 111 ms to 47 ms,
  a 12-megapixel PNG from 120 ms to 99 ms. Progressive JPEGs gain about 20%.
- Thumbnail sizes are unchanged. CMYK and 16-bit JPEGs, damaged files,
  pictures smaller than the thumbnail and images deeper than 8 bits per
  channel are handled as before. Thumbnails already in the disk cache are
  kept.

### Dependencies

- Added the Rust crates `fast_image_resize` 6.1 and `jpeg-decoder` 0.3
  (without its worker threads), both MIT or Apache-2.0.

---

## [1.1.1] - 2026-11-17

See the [v1.1.1 release notes](RELEASE_1.1.1.md).

### Folder listings

- The file service now keeps each pane's folder sorted and filtered (a
  *listing view*). The app used to receive every entry of a folder, then sort
  and filter the whole list itself on every change. Now it tells the service
  the order, the filter and the hidden-file setting, and the service does the
  work: changing the sort column, typing in the filter box or toggling hidden
  files no longer re-sorts or re-filters anything in the app, and never
  enumerates the folder again.
- A folder opens with its first 512 rows already in order. The rest is read
  behind them in pages and the complete list is published once, so the
  scroll bar, Select all and type-ahead work on the whole folder as before.
  The app does not show placeholder rows.
- A file created, deleted, renamed or changed in a watched folder arrives as
  the rows that moved, not as a new listing. The list keeps its scroll
  position and its selection; before, most changes cleared and refilled it.
  Refresh, and the refresh after a copy, move, rename or delete, also ask the
  service what changed and apply only that.
- Going back to a folder you visited opens it from the session cache at
  once, however long ago that was. If the cached listing is older than ten
  seconds the service enumerates the folder again behind the page already
  shown and sends what differs. A folder you left keeps the changes it
  received while it was open.
- Names sort in the service the way they sorted in the app: by the Windows
  culture's rules, ignoring case, using the ICU that ships with Windows.
- Fixed: with "Show hidden files" off, files and folders that have the
  Windows Hidden or System attribute but no leading dot were still listed.
  The listing frames did not carry those attributes; the new page frame
  does, so such entries are now hidden, and shown dimmed when hidden files
  are on.
- Sorting by a column the service does not know (Path, Items, the plugin
  status column, and Size while folder sizes are shown) is still done by the
  app, over the complete list.
- IPC: four methods (`open_listing_view`, `get_listing_view_range`,
  `refresh_listing_view`, `close_listing_view`), one event
  (`listing-view-changed`) and one binary frame (tag 9, a listing view
  page). The schema goes from 75 to 79 domain methods; no existing method
  or type changed.

### Other changes

- FTP/SFTP manager: the local and remote lists keep your selection when they
  refresh after a transfer, rename, delete or Refresh. Before, the refresh
  cleared it, so a Download or Upload clicked next had nothing to act on. A
  transfer asked for while another operation is running now says so in the
  status line instead of doing nothing.
- Folder metrics comparison (two or more folders selected) is a table: one
  row per folder with Files, Folders and Size, and a Total row. Files and
  folders are counted through every subfolder; the old text listed only the
  number of items at each folder's top level.

---

## [1.1.0] - 2026-11-12

### The plugin system

Developed as the Beta branch. See the
[v1.1.0 release notes](RELEASE_1.1.0.md).

- A plugin system: a plugin is a folder with a `plugin.json` manifest, an
  optional C# UI half that SumaFile loads into its own process, and an
  optional backend process that talks to SumaFile over a named pipe. The
  WinUI plugin host renders commands, context menus, toolbar buttons, sidebar
  sections, panels, file row decorations, declarative settings, settings
  pages and archive formats from the manifest before any plugin code runs.
  Settings -> Plugins lists every plugin, with Install from file (`.sfplugin`
  packages), Rescan and Open plugins folder, and gives each plugin its own
  page under Plugins for its switch, settings and Remove.
- SumaFile asks before it enables a plugin it did not ship (**Enable
  plugin?**) and asks again when the plugin's `plugin.json`, its signature
  state or its folder changes, and after Install from file or Remove. There
  is no sandbox; see [Security](SECURITY.md#plugins).
- Optional Ed25519 signatures (`signature.json`): the plugin card shows
  "Signed · key <fingerprint>". A signature proves that the files are
  unchanged since they were signed with the key in the plugin's own
  `plugin.json`, not who the publisher is. A file in the folder that
  `signature.json` does not list makes the signature invalid.
- Git, FTP/FTPS/SFTP and 7-Zip moved out of the core product into three
  first-party plugins that install with SumaFile and are trusted without a
  prompt: `com.sumafile.git`, `com.sumafile.remote` and
  `com.sumafile.sevenzip`. A default install keeps the 1.0.4 features. FTP/SFTP
  profiles are imported, read-only, from the 1.0.4 `metadata.db`, and saved
  passwords stay in Windows Credential Manager under `SumaFile.Remote.`.
- The file service's IPC schema drops the 13 remote and 11 Git methods and
  adds `register_archive_engine` and `unregister_archive_engine`: 97 domain
  methods become 75.
- Every plugin file stays in SumaFile's installation folder: `plugins\`,
  `plugins-data\` (each backend's data and temporary files),
  `plugin-approvals.json` and `plugins.log`. Upgrades keep them. Uninstall
  removes them, including user-installed plugins and the FTP/SFTP profiles
  in `plugins-data\com.sumafile.remote`; saved passwords and passphrases
  stay in Windows Credential Manager (`SumaFile.Remote.*`).
- Third-party readiness: the author guide [PLUGINS.md](PLUGINS.md), the
  template in `templates/sumafile-plugin`, the signing tool
  `scripts/sign-plugin.mjs`, and dry-run packages of the SDK
  (`SumaFile.PluginSdk`, `npm run pack:sdk`) and the Rust helper crate
  (`sumafile-plugin`, `npm run pack:crates`). Nothing is published yet.

### Other changes

- "Write directly to the destination" now applies to folder copies, replaced
  files and remote downloads, not only to new single files. Folders are
  created under their final names and replaced files are overwritten in
  place; the option's note states that a cancelled or failed transfer leaves
  partial files behind.
- Show hidden files now lists SumaFile's own transfer artifacts (partial
  files, ownership records and replacement backups) instead of always
  dropping them; they stay hidden while hidden files are hidden.
- Automatic transfer tuning decides sooner and with more to go on. The first
  number of simultaneous files depends on the drives (one or two for a hard
  disk, more between solid-state drives, in between for a network share).
  Speed is read in windows of one to two seconds instead of pairs of five
  seconds, so a decision takes about three to five seconds on a steady
  transfer. Files under 1 MiB and larger files are scheduled in two lanes
  that share the file ceiling, so a few huge files no longer slow a batch of
  small ones. A sustained rise in write latency ends a test of more files
  early. Custom mode and chosen queue orders are unchanged. See
  [Transfer tuning](TRANSFER_TUNING.md#how-the-scheduler-decides).
- Many small files to or from a network share or cloud drive copy with more
  files at once. The small-file lane is now judged on files per second
  instead of bytes per second, starts with 16 files on such routes, tries
  more before it tries fewer, and may grow to 32 while the file ceiling is
  still the default 16 (a ceiling you changed is kept). Repeated bouts of
  I/O retries hold the reduced setting longer each time. Files that fit in
  one copy buffer are no longer pre-allocated, which saves one request per
  small file on a network share.
- The status bar's item count, with the selection's count and size, now sits
  beside the folder address at the bottom left instead of at the far right.
- Properties is grouped: the item's name and type as a heading, then General,
  Attributes, the file's metadata groups (the ones the preview pane uses),
  and Checksums for a file or Contents for a folder. Values can be selected
  and copied.
- A folder's Properties has a **Calculate totals** button that counts every
  file and folder inside it, including subfolders: Files, Folders, Total
  items and Total size, plus the number of items directly inside. Properties
  no longer walks a folder as soon as it opens, so the size also waits for
  the button; the Folder metrics command on one folder still measures at
  once. The row that used to read "Total Items" counted only the top level
  and is now "Directly inside". `get_folder_metrics` returns two new fields,
  `total_files` and `total_folders`.
- Maintenance pull requests can now reach the automatic merge check: their
  CI run starts it directly when it passes, and a pull request whose only
  outstanding check is its own approval-held CI run is no longer refused.
  Branch protection on `main` is still required before anything merges. See
  [CI maintenance](CI_MAINTENANCE.md).

---

## [1.0.4] - 2026-11-06

- Context menus grey out unavailable commands, Delete is a direct item, and
  the More menu keeps only toolbar, Tools, Profiles and pane commands.
- Tab, Space and Backspace act on the file list only; new default chords for
  new tab (Ctrl+N), back (Backspace), terminal (Ctrl+`), Settings (Ctrl+,),
  shortcut help (Ctrl+/) and the preview pane (Alt+P).
- The omnibar returns to Path mode after a search or filter and resolves bare
  names against the current folder before falling back to a filter.
- Conflict dialog with one choice list and Continue; the Transfers window no
  longer activates itself; transfer options split into basic and Advanced;
  failure text in plain language; Recycle Bin prompt defaults to confirm.
- Advanced Rename drops its second confirmation; Large files and duplicates
  replaces Disk cleanup; Duplicate Checker hides engine settings; Quick Look
  becomes a lightbox; inline rename in Details.
- Preview collapses only when cramped; Source/Rendered switch; Git UI only
  inside repositories; Discard warns about untracked files.
- FTP/SFTP connections: visible plain-FTP consent, SFTP trust prompt, hidden
  credential target. Settings search covers controls, Light theme, sentence
  case labels, Developer group, Transfer options row.
- One name per concept: Labels, sidebar, Profiles, Connections.
- See the [v1.0.4 release notes](RELEASE_1.0.4.md).

---

## [1.0.3] - 2026-11-06

- The omnibar combines navigation, commands, search and filtering. Multi-selection
  survives refreshes, previews release media when closed, and dialogs respect DPI,
  theme, keyboard focus and customized shortcuts.
- One scheduler serves an entire selection. Transfers continue past individual
  failures and retry the exact failed paths. Folder merges preserve skipped move
  sources, and the receipt distinguishes them from completed items.
- Improved Windows staging and metadata handling, bounded busy-file retries,
  adaptive concurrency, opt-in service-level multistream and checksum verification.
- Slow operations release the IPC loop. Archive extraction, search, recycle-bin
  restore, multi-tag persistence, Git status, SFTP sessions and updater downloads
  have fixes detailed in the [v1.0.3 release notes](RELEASE_1.0.3.md).
- Updated the WinUI, Rust, installer and lockfile versions and refreshed the
  README screenshots using generated files on a hosted Windows runner.

---

## [1.0.2] - 2026-11-05

Tagged November 5, 2026 as [v1.0.2](https://github.com/conniecombs/SumaFile/releases/tag/v1.0.2).
No GitHub release is published for the tag, so the Releases page has no
Windows downloads for this version.
The baseline is the published v1.0.1 tag (October 20, 2026), not the earlier
checklist date. See [complete release notes](RELEASE_1.0.2.md) for all 19
application commits, dependency changes, upgrade instructions and limitations.

### Added
- Automatic, Conservative, Maximum throughput and Custom transfer policies;
  persisted defaults, per-job overrides, active-file rows and tuning explanations.
- Controls for concurrency, directory checkers, ordering/backlog, buffer budgets,
  Windows multistream copying, integrity, preallocation, in-place behavior,
  flush-on-close, bandwidth and retry limits.
- Bounded route-specific transfer learning, shared worker/buffer resource limits,
  exact-capacity buffer reuse and disk-backed recursive completion manifests.
- Locked local staging ownership journals, identity-based interrupted-replacement
  recovery, SHA-256 verification and verified-handle Windows move deletion.
- FTP MLST/SFTP stat paths, effective native remote checksum verification and
  bounded retry passes with explicit provider capability limits.
- Persistent pane filter/search controls, preview collapse/pinning, conflict
  comparisons and Keep both previews, and highlighted Rename Before/After states.
- Daily bounded security repair and timeout scenario checkpoints retained by CI.

### Changed
- Unified filesystem/compatibility transfer paths and native remote policy handling.
  Same-volume moves retain direct rename; native remote sessions retain one stream.
- Improved directory scanning and scheduling, policy refresh, cancellation/history,
  conflict retries and source/destination protection during copy/move finalization.
- Details remains usable in narrow panes. Refined toolbar defaults/directional
  transfer labels, pane/drop styling, path-bar editing, Git status colors and
  duplicate metadata presentation.
- Updated locked dependencies: crypto-bigint, ctutils, lofty, log, lzma-rust2,
  notify, ogg_pager, suppaftp, tokio, typed-path, ureq, ureq-proto and zip;
  updated target-specific transitive graph. The service directly uses locked sha2.
- Aligned runtime, installer, manifest, lockfile and documentation identities at
  1.0.2. Release preparation now includes the Windows manifest and NSIS fallback;
  publishing requires and uses version-specific release notes.

### Fixed
- Unrelated/stale partial adoption and unsafe cleanup, replacement rollback gaps,
  premature directory publication, read-only source deletion and hidden promoted files.
- Source pathname replacement races, missing identity handling, hashing that
  depended on read boundaries, and serialization of modification dates before 1970.
- Incorrect stripe/scratch memory accounting and oversized pooled allocations.
- Remote downloads ignoring failed/missing final stats, ineffective checksum/retry
  settings, and retries replaying already completed selections.
- Cancellation misreported as success, sibling cancellation masking the real I/O
  failure, structured conflicts bypassing the UI, and work stranded on IPC disconnect.
- Inconsistent flush-on-close behavior and stale policy snapshots for new workers.
- Dependency audit/maintenance permission failures and missing formatting diagnostics.
- UI smoke timeout coupling: retain 10k/100k rendering/navigation checks while
  transfer regressions use the smallest fixture. Explicit 100k copy stress remains
  available with an appropriate timeout; this is not a 100k-copy speed claim.

### Validation
- The integrated application baseline passed Rust and .NET tests, Windows/XAML
  builds, UI smoke checks, MSI/NSIS install and both release/baseline upgrades.
- Release preparation receives its own CI. Live physical NAS/cloud throughput,
  provider durability and signed in-app delivery require their respective environments.

---

## [1.0.1] - 2026-10-20

See the [v1.0.1 release checklist](RELEASE_1.0.1.md).

### Added
- Settings now opens as a standalone, resizable WinUI window with `NavigationView`
  categories, a scrollable workspace, explicit Save/Cancel commands, and normal
  title-bar close behavior.
- Toolbar customization is available from Settings -> Toolbar. Users can choose
  icon-only or labeled buttons, reorder the primary toolbar, insert separators,
  remove commands, and reset the command surface.
- Git integration now has a bottom panel with repository summary, changed-path
  rows, diff, stage, unstage, discard, fetch, pull, push, and commit actions.
  Settings -> Behavior can completely disable the Git UI and backend calls.
- FTP/SFTP manager (Tools -> FTP/SFTP Manager) with saved FTP, FTPS and SFTP
  profiles. A profile signs in with a password, anonymously, through an SSH
  agent or with a private key, can be tested before it is saved, and can keep
  its password or passphrase in Windows Credential Manager. A connected
  profile browses remote folders with create folder, upload, download, rename,
  delete, refresh and disconnect actions. Plain FTP requires an explicit
  insecure-connection acknowledgement. Profiles are not mounted into the panes.
- The sidebar lists the saved FTP/SFTP profiles and opens the manager on the
  chosen one, and the manager browses a local folder beside the remote one for
  uploads and downloads.
- FTP/SFTP folder uploads and downloads are recursive and streamed, with byte
  progress, cancellation, per-item outcomes, retry of incomplete selections,
  and report, skip, replace or keep-both conflict choices. Existing files are
  preserved until the transfer of their replacement completes.
- Markdown previews now render through Markdig with GitHub-flavored tables and
  task lists, and the preview waits for WebView2 to initialize before it
  navigates to HTML content.

### Changed
- The published tag includes MIT licensing consistently across the license text,
  README, npm metadata and Rust crates (previously left under Unreleased).
- Version identity is now **1.0.1**. About, Settings, handshake `appVersion`,
  README badge, artifact names, Cargo package versions, MSBuild `<Version>`,
  assembly identity, installer DisplayVersion, WiX Product Version, and NSIS
  VIProductVersion all use `1.0.1`.
- Toolbar overflow and context menu labels now resolve through the shared app
  command catalog so customized command surfaces keep consistent naming.
- Drive details are now probed lazily. The light drive listing skips
  disk-space queries for network drives and for fixed drives whose file system
  looks remote, and one drive is resolved on demand (`list_drives` with
  `mode: "drive"` and a path).
- The Details view now renders through a virtualized `ListView` instead of
  creating a row control for every entry of a folder up front.
- `.7z` archives now use a 7-Zip console tool bundled with SumaFile instead of
  a separately installed 7-Zip.
- Node, Rust and .NET versions are now pinned in `.node-version`,
  `rust-toolchain.toml` and `global.json`. npm and NuGet lock files are
  committed, and CI restores in locked mode.
- A maintenance workflow (`maintenance.yml`) now retries or proposes bounded
  repairs for failed CI runs and checks weekly for toolchain updates.
  Dependency updates and those repairs merge only through a validated merge
  policy. See [CI maintenance](CI_MAINTENANCE.md). `npm run release:prepare`
  previews or applies a coordinated release-version change.

### Fixed
- Removed stale merge-conflict markers from the WinUI settings branch.
- Restored WinUI thumbnail preview loading to the byte-backed image pipeline.
- Release builds now report MSI/package lock holders without failing on
  singleton PowerShell pipeline output.

### Removed
- The optional WinRAR install flow under Settings -> Tools, with its four IPC
  methods (`check_rar_installed`, `prepare_rar_install`, `discard_rar_install`
  and `install_rar`). RAR archives are listed and extracted by built-in code;
  creating RAR archives is not supported.

---

## [1.0.0] - 2026-09-02

See the [v1.0.0 release checklist](RELEASE_1.0.0.md).

### Added
- Recycle Bin is a first-class location (Quick Access). Restore, permanent delete, and Empty Recycle Bin work from the pane.
- Properties, clipboard history (`Ctrl+Shift+V`), and operation history are real dialogs instead of text dumps.
- `Ctrl+H` now follows Windows Hidden and System attributes, not just leading-dot names.
- Empty panes distinguish loading, search, filters, access errors, and hidden-only folders.
- Conflict dialog “Apply to all remaining conflicts” is honored for the rest of the transfer.
- Search uses the Show Hidden setting and can include file contents from the search box toggle.
- Path bar suggests folders while typing. Settings → Shortcuts lists the live keybindings.
- `Ctrl+Mouse wheel` changes icon size; `Alt+Enter`, `Ctrl+Enter`, `Ctrl+1–9`, and `Ctrl+B` match the command list.

### Changed
- Version identity is now **1.0.0**. About, Settings, handshake `appVersion`,
  README badge, installer DisplayVersion/branding, artifact names, Cargo
  package versions, MSBuild `<Version>`, assembly identity, WiX Product
  Version, and NSIS VIProductVersion all use `1.0.0`.
- Product branding and runtime identity changed from SimpleFile to SumaFile:
  visible app chrome/About/Settings text, installer display names, shortcuts,
  release artifact names, packaged host executable, and startup log path now
  use SumaFile. Internal namespaces, crate names, environment variables, and
  `com.simplefile.desktop` remain stable for compatibility.
- Settings → Behavior now has “Keep folders on top when sorting” (on by
  default, matching Explorer). Turning it off mixes files and folders in
  one column order.
- Details-view columns now resize like Windows File Explorer: each column,
  including Name, has its own width; drag a header divider to resize the
  column on the left; double-click a divider to size that column to fit
  (Shift+double-click sizes all); right-click a header for Size Column/All
  Columns to Fit; extra-wide columns scroll horizontally with the header.
- Shipping UI is now the WinUI 3 host plus the Rust `simplefile-service` IPC
  process. The Svelte/Tauri renderer, Tauri packaging hooks, and unused Tauri
  glue have been retired. Reusable Rust domain lives in `crates/simplefile-core`.
- Tags, smart folders, git, cleanup, RAR, updater, and terminal commands now
  live in `simplefile-core` and are dispatched by `simplefile-service`. Unknown
  methods return a normal method-not-found error instead of the leftover IPC
  MVP stub.

### Fixed
- Large folder lists append incoming chunks instead of rebuilding the whole collection on every page.
- Closing SumaFile no longer closes files opened in external programs
  (Notepad, image viewers, video players). The service job still dies with
  the UI; shell children break away, matching Explorer.
- Cancelling a copy/move no longer races operation history into "Completed".
  History stays cancelled, partial results can be undone, and success toasts are
  suppressed. The backend returns any completed items with a `cancelled`
  progress status instead of treating cancel as a hard error.
- Archive extraction now re-checks that final output paths stay under the chosen
  destination after join/rename (ZIP/TAR/RAR), and TAR skips symlink/special
  entries so unpack cannot plant out-of-tree links.

### Removed
- Cloud-drive support through rclone and WinFsp, as described under
  SimpleFile 1.0.0: the Google Drive, OneDrive, Dropbox, pCloud and
  S3-compatible providers, drive-letter mounts, cloud-to-cloud transfers and
  `CLOUD_DRIVES.md`. Account-backed storage integrations are not part of
  1.0.0; local folders, local drives, removable media, mapped network shares
  and archives are the supported storage.
- macOS and Linux builds. CI and the release workflow build Windows x64 only,
  and the macOS- and Linux-specific backend code (drive enumeration, terminal
  launch, Unix metadata and symlink handling) was removed.

---

## [SimpleFile 1.1.0] - 2026-05-29

### Added
- Local release validation now includes repeatable Windows smoke tests for the
  release executable, MSI artifact extraction, NSIS installer install/launch/
  uninstall behavior, and startup settings persistence.
- Added startup-location resolution coverage for Home, Last Used, Custom Path,
  blank custom-path fallback, persisted tabs, and stale active-tab fallback.
- Added filesystem command smoke coverage for create, rename, copy, and move
  operations, plus conflict-behavior coverage for copy/move skip, rename,
  replace, and conflict refusal paths.
- Added `src-tauri/tauri.local.conf.json` so local release bundles can be built
  without requiring updater signing secrets.
- Added dedicated 1.1.0 release documentation in
  [`RELEASE_SIMPLEFILE_1.1.0.md`](RELEASE_SIMPLEFILE_1.1.0.md).

### Changed
- SimpleFile is now proprietary software. The former MIT license text was
  replaced with an all-rights-reserved project license, package metadata now
  declares the app as unlicensed/proprietary, and contributor terms now grant
  conniecombs the rights needed to incorporate contributions into SimpleFile.
- The repository and updater documentation now point to
  `conniecombs/SimpleFile-Windows`.
- The desktop app now ships from the Svelte/Vite entry generated into
  `svelte-frontend/dist`, while the old `frontend/index.html` entry is retired.
- Root release validation now includes combined Svelte, legacy frontend, Rust,
  and Rust dependency-audit checks through `npm run check:release`.
- The Start Location setting now supports selecting and persisting a custom path
  instead of only exposing the option.
- File-list column resizing now behaves like Windows File Explorer, with resize
  handles between visible columns instead of a trailing handle that implied a
  blank extra column.
- Copy, cut, paste, drag/drop, and dual-pane transfers now queue through the
  transfer manager with stable operation IDs so mounted remote-drive transfers
  can report progress without freezing the whole UI.
- Progress copy/move commands now run on a blocking worker and emit chunk-level
  byte progress while preserving network-mount buffering and retries.
- Version metadata now targets `1.1.0` in `src-tauri/Cargo.toml`,
  `src-tauri/Cargo.lock`, `src-tauri/tauri.conf.json`, and the browser mock
  About response.
- README badges now include the Release workflow and Security Policy links.

### Fixed
- Copy and move commands now explicitly refuse destination conflicts in their
  non-resolved public command paths so existing files are not silently
  overwritten.
- Custom Path startup falls back safely when the stored custom path is blank.
- Last Used startup recovers when persisted tab state points at a missing active
  tab.

---

## [SimpleFile 1.0.3] - 2026-05-26

### Added
- Recursive Advanced Rename targeting for files inside selected folders, with
  filters, template tokens, regex remove/replace, whitespace cleanup,
  separator conversion, extension transforms, sanitization, and duplicate or
  invalid-name preview warnings.
- Browser mock coverage for nested rename targets and a Rust regression test
  for batch renames across nested directories.
- Header-only column menu with visible-column toggles, resizable column widths,
  and an optional folder item-count column.
- Folder size and folder item counts now load for visible folders and cache
  results so list refreshes stay responsive.
- Status bar drive-space meter for the active location.

### Changed
- `formatSize()` now treats missing or invalid byte counts as unavailable
  instead of throwing during list refresh.
- Version metadata now targets `1.0.3` in `src-tauri/Cargo.toml`,
  `src-tauri/Cargo.lock`, `src-tauri/tauri.conf.json`, and the browser mock
  About response.

---

## [SimpleFile 1.0.2] - 2026-05-26

### Added
- **Compare Files** workflow for two selected UTF-8 text files, including a Rust
  `compare_files` command, frontend API wrapper, context-menu action, `Ctrl+=`
  shortcut, and side-by-side added/removed/modified row display.
- Unit coverage for the line-diff pairing behavior used by file comparison.

### Changed
- Version metadata now targets `1.0.2` in `src-tauri/Cargo.toml`,
  `src-tauri/Cargo.lock`, and `src-tauri/tauri.conf.json`.
- README now better reflects SimpleFile's distinctive feature set, including
  advanced rename, clipboard history, file comparison, metadata inspection,
  cloud-to-cloud transfers, rclone/WinFsp drive mounts, safety guardrails, and
  updater behavior.
- The browser mock page now includes representative files and a mocked
  comparison response so the compare dialog can be exercised outside Tauri.

---

## [SimpleFile 1.0.1] - 2026-05-25

### Added
- GitHub-hosted Tauri updater configuration with a signed updater public key,
  `createUpdaterArtifacts: true`, and a GitHub Releases `latest.json` endpoint.
- `UPDATER_RELEASE.md` with the updater signing, GitHub secret, release, and
  validation checklist.
- `frontend/scripts/check-updater-config.mjs` and `npm run check:updater` to
  keep updater config and release workflow signing settings from regressing.

### Changed
- Release workflow now requires `TAURI_SIGNING_PRIVATE_KEY`, passes updater
  signing environment variables into Tauri builds, uploads updater signatures,
  uploads `latest.json`, and prefers the NSIS updater asset on Windows.
- README and release documentation now describe the active updater channel
  instead of the former disabled placeholder state.
- Version metadata now targets `1.0.1` in `src-tauri/Cargo.toml`,
  `src-tauri/Cargo.lock`, `src-tauri/tauri.conf.json`, and release-facing
  README status text.

---

## [SimpleFile 1.0.0] - 2026-05-24

### Added
- Committed `src-tauri/Cargo.lock` so CI, local builds, and release builds use the same dependency graph.
- `frontend/scripts/check-js-syntax.mjs` and `npm run check:js` for local and CI JavaScript module syntax checks.
- `frontend/scripts/check-tauri-invokes.mjs` and `npm run check:invokes` for verifying frontend
  Tauri IPC wrappers against backend command registration.
- Startup panic logging to `%LOCALAPPDATA%\SimpleFile\startup.log` on Windows, with app-data/home fallbacks on other platforms.
- **About SimpleFile dialog** in the More Actions dropdown, with live backend metadata, major
  feature details, project links, and explicit rclone/WinFsp credits.
- **Disk Cleanup workflow** with backend progress events, cancellation, large-file results,
  SHA-256 duplicate grouping, and a frontend results modal.
- **WinFsp installer/status support** in Settings -> Cloud Tools. The UI exposes a separate
  **Install WinFsp Driver** button and explains that WinFsp is a Windows filesystem driver/runtime
  used by rclone mounts.
- **Windows rclone drive-letter mounts**. Cloud mount configs now store `mount_point`; Windows
  mounts use available high drive letters such as `Z:\` instead of app-data mount folders.
- `CLOUD_DRIVES.md` documenting rclone, WinFsp, Windows drive-letter mounts, install behavior,
  freeze/WinFsp safeguards, troubleshooting, security notes, and credits.
- **Plugin-based cloud drive system** — replaced hardcoded per-provider code with a
  trait-based plugin registry. Each cloud provider is now fully self-contained.
  - `src-tauri/src/cloud/mod.rs` — `CloudPlugin` trait, `all_plugins()` / `find_plugin()`
    registry, and the new `cloud_list_plugins` Tauri command that exposes provider metadata
    to the frontend.
  - `src-tauri/src/cloud/gdrive_plugin.rs` — Google Drive `CloudPlugin` implementation
    (metadata for rclone-backed Google Drive sign-in and mount restore).
  - `src-tauri/src/cloud/pcloud_plugin.rs` — pCloud `CloudPlugin` implementation
    (metadata for rclone-backed pCloud sign-in and mount restore).
  - `src-tauri/src/cloud/onedrive_plugin.rs` — OneDrive `CloudPlugin` implementation
    (metadata for rclone-backed Microsoft sign-in and mount restore).
  - `src-tauri/src/rclone.rs` — Generic rclone command adapter for remote creation, listing,
    upload/download, folder creation, rename/delete, mounting, and restore.
  - `src-tauri/src/models.rs` — New `CloudPluginMeta`, `AuthField`, and `SelectOption`
    types so the backend can describe any provider's connect form to the frontend.
  - `svelte-frontend/src/lib/legacyCloudPluginRegistry.ts` — Frontend registry that
    discovers Svelte-side plugin modules and merges them with backend metadata from
    `cloud_list_plugins` at startup.
  - `svelte-frontend/src/lib/legacy-cloud-plugins/gdrive.ts` — Self-contained Google
    Drive frontend plugin: SVG icon, rclone-backed Sign in with Google dialog, and
    cloud operation wrappers.
  - `svelte-frontend/src/lib/legacy-cloud-plugins/pcloud.ts` — Self-contained pCloud
    frontend plugin: rclone-backed pCloud sign-in with US/EU region selection and cloud
    operation wrappers.
  - `svelte-frontend/src/lib/legacy-cloud-plugins/onedrive.ts` — Self-contained
    OneDrive frontend plugin: rclone-backed Microsoft sign-in dialog and cloud
    operation wrappers.
  - `svelte-frontend/src/lib/legacyRclonePluginCommon.ts` — Shared frontend helpers
    for rclone-backed providers.
  - `svelte-frontend/src/lib/cloudTransferWorkflow.ts` — Shared cloud-to-cloud transfer picker and
    Transfer Manager queue integration for rclone remotes.
  - `svelte-frontend/src/lib/legacyCloudManager.ts` — Generic cloud UI with zero provider-specific
    code: provider picker dialog, file browser (list / navigate / rename / delete /
    upload / create folder), auth dialog mounting, and session management with automatic
    OAuth2 token refresh.
  - `frontend/js/api.js` — New `cloudListPlugins()` wrapper for the backend command.
- `ROADMAP.md` — phased development plan from v0.3 to v1.0
- `CONTRIBUTING.md` — contributor guide covering setup, style, and PR process
- `CHANGELOG.md` — this file
- `CODE_OF_CONDUCT.md` — Contributor Covenant v2.1
- `SECURITY.md` — vulnerability reporting policy
- `SUPPORT.md` — support channels and guidance
- `LICENSE` — standalone project license file at repository root
- GitHub issue templates for bug reports and feature requests

### Changed
- Version metadata is aligned at `1.0.0` in `src-tauri/Cargo.toml`,
  `src-tauri/Cargo.lock`, `src-tauri/tauri.conf.json`, the README badge, and
  release documentation.
- CI now uses the committed lockfile instead of generating a fresh lockfile inside each job.
- CI backend build now uses `--locked --all-features` for release-mode build verification.
- CI now runs the frontend/backend invoke consistency check and covers both macOS Intel and
  Apple Silicon backend targets.
- Release builds are now gated by Rust formatting, Clippy, tests, frontend syntax checks,
  frontend/backend invoke checks, and `cargo audit` before installer assets are uploaded.
- Release workflow now uses the resolvable `tauri-apps/tauri-action@action-v0.6.2`
  release tag instead of the non-existent `v1` tag.
- Updater artifact generation is disabled until a signed production updater channel has a real public key and endpoint.
- Rust dependency audit remains a hard failure, with explicit accepted RustSec advisory IDs for current Tauri/Linux GTK transitive dependencies.
- `reqwest` 0.13 feature flags now use the current `rustls`, `form`, and `query` features.
- Tauri bundle identifier changed from `com.simplefile.app` to `com.simplefile.desktop` to avoid macOS `.app` bundle-extension conflicts.
- Google Drive, OneDrive, Dropbox, pCloud, and S3-compatible storage now use rclone as the shared cloud
  backbone for normal sign-in/configuration, browsing, transfers, and mounts.
- Google Drive, OneDrive, and pCloud no longer require app-owned OAuth client IDs or password forms
  for normal users; rclone
  opens the provider browser sign-in and stores provider tokens in the local rclone config.
- Mounted rclone cloud paths on Windows are treated as cloud/network paths rather than normal local
  folders for expensive background behavior. SimpleFile avoids watchers, automatic previews,
  automatic thumbnails, folder-size scans, recursive properties, and Windows volume/free-space
  probing for known cloud drive-letter mounts.
- Known rclone mount folders are listed through `rclone lsjson` and mapped back to local
  drive-letter child paths instead of being listed through WinFsp with `std::fs::read_dir`.
- Cloud-to-cloud copy and move flows now transfer selected files or folders between configured
  rclone remotes from the provider panels and generic cloud browser.
- `src-tauri/src/mounts.rs` — `restore_mounts` and `unmount_drive` now dispatch cloud
  provider operations through the plugin registry (`find_plugin`) instead of a hardcoded
  `match` on provider name strings. Adding a new cloud provider no longer requires editing
  `mounts.rs`.
- Terminal launching no longer depends on `tauri-plugin-shell`; platform terminal commands are
  launched from scoped Rust backend commands with separated arguments.
- `Open With...` now launches only trusted executable targets and blocks shells/scripting runtimes
  such as `cmd`, `powershell`, `bash`, `python`, `node`, and similar interpreters.
- `README.md` — Updated feature list, comparison table, and project structure tree to
  reflect the cloud plugin system and OneDrive support.

### Fixed
- Cargo dependency resolution failure caused by the old `reqwest` `rustls-tls` feature name.
- Rust Clippy failures under `-D warnings`.
- Segmented FTP, Google Drive, pCloud, and OneDrive downloads now clamp worker counts so tiny files cannot produce zero-length chunks or underflowed byte ranges.
- Disk cleanup duplicate hashing now hex-encodes SHA-256 digests without relying on removed digest formatting behavior.
- Startup no longer panics before the main window opens when the updater plugin is present but production updater endpoints are not configured.
- Google Drive and OneDrive authorization now open the system browser from backend commands, fixing
  auth flows where the frontend opener API was unavailable.
- Missing Google sign-in build configuration is now reported as a broken build/configured-release
  issue instead of telling normal users to set developer environment variables.
- rclone-backed sign-in now serializes OAuth setup and clears stale SimpleFile rclone auth
  listeners on Windows before starting a new sign-in, preventing Google Drive, OneDrive, and
  pCloud from failing when an abandoned rclone process is still holding the local callback port.
- Remote Drives actions keep a selected row after cloud refreshes, nested prompts now appear above
  the Remote Drives window, and Windows rclone mounts no longer pre-create the mount folder that
  rclone expects to own.
- Browsing mounted rclone/WinFsp cloud drives on Windows no longer fails with
  "Failed to resolve path" / OS error 1005; file listing and file actions now preserve the
  mounted path instead of canonicalizing through the provider junction.
- Accessing known mounted rclone/WinFsp cloud drives no longer triggers the background filesystem
  probes that could hard-freeze the app when the rclone process or WinFsp mount became wedged.
- rclone mount liveness checks on Windows avoid `read_dir` probing of drive roots when the saved
  mount process cannot be found.
- Windows drive listing skips `GetVolumeInformationW` and `GetDiskFreeSpaceExW` probes for saved
  cloud drive letters, avoiding another WinFsp blocking path.
- PowerShell-as-administrator launch now uses an encoded PowerShell command with a literal path
  rather than interpolating untrusted path text into shell syntax.
- Disk cleanup scans can be cancelled through the progress dialog and no longer rely on blocking
  alert output for results.

### Removed
- Miller columns (column view) toolbar button and feature — the sidebar directory tree
  provides equivalent hierarchical navigation with less UI clutter
- `tauri-plugin-shell` dependency and broad shell plugin exposure; terminal and Open With flows use
  scoped backend process-launch commands instead.

---

## [0.2.1] — 2026-04-30

### Added
- `UI_BACKEND_REVIEW.md` with the v0.2.1 GUI, UI usability, Rust backend wiring,
  reliability, and CI/CD review.
- Frontend JavaScript module syntax sanity checks in CI.
- Pull-request dependency review in CI.
- Release workflow version validation that checks release tags/manual versions against
  both `src-tauri/Cargo.toml` and `src-tauri/tauri.conf.json`.

### Changed
- `src-tauri/Cargo.toml` and `src-tauri/tauri.conf.json` bumped from `0.2.0` to `0.2.1`.
- CI now runs on pushes and pull requests targeting the actual default branch,
  `prototype`, instead of `main`, `master`, and `develop`.
- CI is split into explicit quality, frontend sanity, security, and platform build jobs.
- Release workflow supports draft/manual releases, validates version consistency, and
  builds Windows x64, macOS x64, macOS ARM64, and Linux x64 Tauri artifacts.
- README updated with the v0.2.1 badge, correct CI branch, review-status section,
  current CI/CD behavior, and release version rules.
- `.github/RELEASE.md` updated to use `prototype` and the current release workflow.

### Fixed
- CI badge branch mismatch in README.
- Release documentation that still referenced pushing tags to `main` and a stale
  updater workflow.

---

## [0.2.0] — 2025-01-01

### Added
- Google Drive and pCloud cloud storage mounting with multi-threaded transfers
- Intelligent network drive detection and per-drive optimization
- File checksum calculation (MD5, SHA-1, SHA-256) via `checksum.rs`
- `BUGS.md` — comprehensive 20-bug analysis with fix status
- `FEATURE_OPPORTUNITIES.md` — 20 prioritized feature proposals
- `CODE_ANALYSIS.md` — initial architecture review (23 issues, most now fixed)
- Cross-platform CI/CD pipeline (`ci.yml`, `release.yml`)
- `dependabot.yml` for automated dependency updates

### Fixed
- B01: `get_entry_info` now uses `validate_existing_path()` (path traversal)
- B02: `copy_entry` / `move_entry` now validate destination paths
- B03: `move_to_trash` now canonicalizes paths before deletion
- B04/B05: Shell metacharacter injection via `validate_shell_path()` on Windows
- B06: `move_entry` falls back to copy+delete on cross-device moves (`EXDEV`)
- B07: `getParentPath` preserves trailing backslash for Windows drive roots (`C:\`)
- B08: Drag-and-drop JSON parse wrapped in try-catch; drag state always cleaned up
- B09: Progress dialog now hidden in all `paste()` / `copyTo()` / `moveTo()` error paths
- B10: `_savedEntries` added to `initialState` so `resetState()` clears it
- B11: Tab and bookmark IDs use a monotonic counter instead of `Date.now()` (collision fix)
- B13: Array/Set mutations replaced with assignment patterns to trigger reactive proxy
- B14: `count_items` and `calculate_size_recursive` converted to iterative stacks (stack overflow fix)
- B15: `read_file_preview` reads only first 8 KB for binary detection (was reading up to 1 MB)
- B17: Redundant thumbnail dimension pre-calculation removed; `image::thumbnail()` handles it
- B18: Linux drive listing now checks `/run/media/$USER` for modern udisks2 mounts
- B19: File watcher changed from global 2 s debounce to per-path 500 ms debounce
- B20: `createElement` utility no longer exposes raw `innerHTML` assignment
- TOCTOU race in `create_file` fixed with `OpenOptions::create_new()` (atomic)
- Folder size calculation made cancellable to prevent UI freezes
- Folder size calculated on highlight (on-demand) instead of eagerly on navigation
- `reqwest` upgraded from 0.12 to 0.13; CI/CD workflow updated accordingly

---

## [0.1.0] — 2024-06-01

### Added
- Initial release
- File browsing with list and grid view modes
- Core file operations: create, rename, delete (to trash), copy, cut, paste
- Multiple tab support
- Folder tree sidebar and breadcrumb navigation
- Archive support: ZIP, TAR, TAR.GZ, TAR.BZ2, RAR
- Recursive file search
- Git status integration
- File preview (text and image thumbnails)
- File system watcher (auto-refresh)
- Terminal integration (platform-specific)
- FTP browsing
- Internal drag-and-drop
- Dark and light theming
- Settings persistence via localStorage
- Keyboard shortcuts
- Internationalization scaffolding (i18n.js)

---

[Unreleased]: https://github.com/conniecombs/SumaFile/compare/v1.1.5...HEAD
[1.1.5]: https://github.com/conniecombs/SumaFile/compare/v1.1.4...v1.1.5
[1.1.4]: https://github.com/conniecombs/SumaFile/compare/v1.1.3...v1.1.4
[1.1.3]: https://github.com/conniecombs/SumaFile/compare/v1.1.2...v1.1.3
[1.1.2]: https://github.com/conniecombs/SumaFile/compare/v1.1.1...v1.1.2
[1.1.1]: https://github.com/conniecombs/SumaFile/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/conniecombs/SumaFile/compare/v1.0.4...v1.1.0
[1.0.4]: https://github.com/conniecombs/SumaFile/compare/v1.0.3...v1.0.4
[1.0.3]: https://github.com/conniecombs/SumaFile/compare/v1.0.2...v1.0.3
[1.0.2]: https://github.com/conniecombs/SumaFile/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/conniecombs/SumaFile/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/conniecombs/SumaFile/releases/tag/v1.0.0
[SimpleFile 1.1.0]: https://github.com/conniecombs/SimpleFile-Windows/compare/v1.0.3...v1.1.0
[SimpleFile 1.0.3]: https://github.com/conniecombs/SimpleFile-Windows/compare/v1.0.2...v1.0.3
[SimpleFile 1.0.2]: https://github.com/conniecombs/SimpleFile-Windows/compare/v1.0.1...v1.0.2
[SimpleFile 1.0.1]: https://github.com/conniecombs/SimpleFile-Windows/compare/v1.0.0...v1.0.1
[SimpleFile 1.0.0]: https://github.com/conniecombs/SimpleFile-Windows/compare/v0.2.1...v1.0.0
[0.2.1]: https://github.com/conniecombs/SimpleFile-Windows/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/conniecombs/SimpleFile-Windows/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/conniecombs/SimpleFile-Windows/releases/tag/v0.1.0
