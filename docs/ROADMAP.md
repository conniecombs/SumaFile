# Roadmap

Open work for SumaFile, in one place. An item leaves this page when it ships;
what shipped is in the [changelog](CHANGELOG.md). Nothing here is a promise or
a schedule.

## Direction

- Keep local file navigation fast and reliable, including in very large
  folders.
- Preserve Windows drive labels, mapped network share names and native drive
  types.
- Keep folder openings inside SumaFile unless the user opens a file
  externally.
- Keep transfers safe first: no half-written file under its final name, no
  source deleted before its copy is verified, and an honest report of what
  happened.
- Keep signed updates, verified downloads and the Windows installers reliable.
- Grow by plugins where a feature is not for everyone.

Out of scope:

- Cloud-provider integrations and provider-backed mounts built into the app.
  FTP, FTPS and SFTP are served by the bundled remote plugin.
- macOS or Linux builds and installers.

## Taken from other file managers

- What SumaFile takes from [Arke](https://github.com/Koimsurai/Arke), in which
  order, and what keeps the rest as it is:
  [Taking Arke's strengths into SumaFile](superpowers/plans/2026-12-07-arke-strengths-integration.md).
  A plan, decided on 2026-12-07; nothing in it is built yet.
- Saved for later, not planned: a service with administrator rights that
  reads a drive's file table and change journal, so that the name index is
  built in seconds and is exact after any time away. What it would add and
  when to take it up is in
  [item 3.3 of that plan](superpowers/plans/2026-12-07-arke-strengths-integration.md#33-saved-for-later-reading-the-drives-file-table).

## Performance

The session cache, service-side sorting and filtering, paged listings, row
deltas, the byte-budgeted thumbnail cache, the foreground-first scheduler and
on-demand column values have shipped. What remains:

- **A data-virtualized file list.** The app still reads every row of a folder,
  in pages behind the first one. Leaving rows unread until they scroll into
  view needs a data-virtualized list in the WinUI app.
- **Measurements.** Record cold and warm timings for 10,000 and 100,000 file
  folders on SSD, HDD, a network share and removable media: first visible row,
  complete listing, return to a recent folder, first thumbnail, peak memory,
  frame drops while scrolling. Startup stages and the UI smoke are measured
  today; nothing else is.
- **A benchmark suite in CI** on fixed fixtures, tracking p50, p95 and p99, so
  a performance claim comes with a before and after. Transfers have a
  benchmark (see [Measuring a transfer](TRANSFER_TUNING.md#measuring-a-transfer)),
  run by hand only.
- **Cache budgets and controls.** One session budget chosen from physical
  memory, a setting (Off, sizes, Auto), a "Clear session cache" control, and
  trimming under Windows low-memory notifications: thumbnails first, then
  previews and search results, then old listings.
- **A diagnostics view** of each cache: bytes, entries, hit rate, evictions,
  active work.
- **Search-result caching** for a query revisited in the same session.
- **Limited prefetch**: a small scroll-ahead window and the other pane's
  visible range, cancelled as soon as the user changes direction; none on
  network or removable locations.
- **Allocation and rendering hygiene.** Profile allocations and frame times
  while scrolling, sorting and receiving updates; batch collection changes;
  format lazily for visible rows only.
- **Slow locations.** Shorter time budgets and lower concurrency for network,
  offline and failing sources, and brief caching of timeouts with backoff.
  Network drive probes already time out.

## Listing, columns and views

- A sort by an on-demand column reads at most 5,000 rows; larger folders sort
  the rest as unknown. Raise the cap or read in the background.
- Nothing is read automatically for on-demand columns on a network path.
  Consider a slower automatic mode there.
- The column presets have different names in Settings (Basic, Full details)
  and in the column picker (Default, Details). Use one set.
- Every folder shows "…" in Size by default because folder size is read on
  request. Decide whether an unread folder size should show nothing instead.

## Transfers

- Run `scripts/measure-transfers.ps1` on SSD, HDD, USB, a network share and
  a physical NAS, and record what it reports beside robocopy and Windows' own
  copy. No numbers have been recorded yet; the script and the "Transfer
  benchmark kit" workflow are there, and a PC with those drives is what is
  missing. Explorer itself is not measured, only the copy function it uses.
  The 1.2.0 notes quote one figure, the move clean-up of 8,000 folders with
  80,000 skipped files going from 43 seconds to 0.1. It came from a single
  run and the benchmark has no case for it; add one.
- Why the partial files of the copies that failed before 1.1.4 were not
  removed by the clean-up that follows a failed file was not established.
- A destination that refuses every attribute change, even the removal of
  Hidden alone, keeps the Hidden attribute of its partial file on the file,
  which is published all the same; `service.log` says so. Refused times, or
  one refused attribute, no longer do this.
- A request the service refuses while planning, such as copying a folder into
  itself, is reported with the "CONFLICT:" prefix of a name conflict. What
  the app offers the user then was not checked.
- A copy to a destination that cannot hold alternate data streams (FAT, some
  shares) loses the mark of a downloaded file, and only `service.log` says
  so. Explorer asks first. The same goes for a folder's own streams and
  extended attributes, which a folder the transfer makes gets otherwise.
- After an interrupted move, the partial file of a hidden file stays under
  its partial name instead of getting its final name: the Hidden attribute is
  what tells recovery that a partial file is complete. A file the move wrote
  directly under its final name is settled.
- The bandwidth limit is shared by the tasks of the file service and,
  separately, by the transfers of the FTP/SFTP plugin; the two are not
  counted together.
- An FTP/SFTP transfer that is interrupted starts its file again from the
  first byte. Decided on 2026-12-03 to stay so: continuing such a file is
  work in the remote plugin, not in the transfer engine, and is not planned.
- A queue of tasks that survives a restart, overlapped I/O, and copying
  through Windows' own copy function: worth doing only where the benchmark
  shows a gain, and it has no numbers yet.
- "Bypass the Windows cache for large files" is off and stays the user's
  choice until `scripts/measure-transfers.ps1` has numbers that say between
  which drives it helps; the service could then turn it on by drive kind. A
  drive that refuses such a copy gets the ordinary one without a word in the
  log, and with the switch on a large file is not copied in several streams.
  A drive with sectors larger than 4,096 bytes ends up with the ordinary copy.
  The setting has not been tried on a compressed, encrypted or sparse
  destination, nor on any real drive: its tests run on stand-ins on Linux and
  on the CI runner's one disk.
- A stick that is swapped for another while a task runs is noticed when a
  file fails, and otherwise within two seconds. Files that were begun in
  those two seconds, with nothing open on the stick, are on the other stick
  and count as copied. Looking at the drive before every file would close
  that, at the price of two more calls for each file.
- Whether a drive's Recycle Bin keeps files is found out by sending it a
  small check file once, which shows in the destination folder and in the
  bin for a moment. Reading the bin's setting instead would leave no trace,
  but would not see a letter that stands for a folder of another drive.
- In the Transfers window, a task that waits for its drive to have room
  ("Waiting for another transfer on E:\ to finish") and one whose drive
  dropped out ("Waiting for drive") read alike. In the conflict prompt, the
  rule "Replace if the copied file is newer" is worded for a copy also when
  the task is a move.
- The queue's wait for the file service to name a task's drives (five
  seconds) has no test of its own, and neither has a paused row that is
  cancelled.
- Block cloning on ReFS and Dev Drive (a copy within one such volume that
  shares the file's blocks) is not built. It needs a ReFS disk in CI to be
  tested at all, and none is set up.
- The copy a file server makes between its own folders (SMB server-side
  copy) is tested on a share the CI runner makes of one of its own folders,
  which is Windows' own file server. It has not been tried on a NAS, whose
  server is another program (usually Samba), nor across two shares of one
  server. A server that is reached once by its name and once by its address
  is taken for two and copied through this PC; so is a share behind a DFS
  name. Between two folders of one ReFS share, the server could share the
  file's blocks instead of copying them; that is not asked for.
- After a server reported a complete copy, the copy's length is checked
  through the handle the requests went through. On the CI runner Windows
  knows that length at once (the step "Server-side copy on a share of the
  runner" tests it). A Windows that answered an older length would fail
  every such check: the file is then written again through this PC, and the
  rest of the task is copied the ordinary way, which is slower and not
  wrong.
- On a FAT32 drive, the original that an interrupted Replace moved aside is
  not recognised when the clock's offset changed between the interruption and
  the next start (daylight saving time, another time zone), because FAT32
  keeps local time. It stays under its backup name and is reported as kept.
  Comparing the times with the offsets Windows can have would close this.
- A destination whose file system reports no file ID cannot be copied to:
  ownership cannot be recorded there, and the file fails.
- A folder where another volume is mounted is taken for part of the drive it
  is in, so a move into it tries a rename, which is refused, before it
  copies.
- In a folder the pass created, a file's name is not looked up before the
  file is copied. From a source that tells names apart by case, a file and a
  folder whose names differ only by case meet at the destination, and the
  file's conflict shows only after it was copied. Looking the names of each
  source folder over first would hold up the first copy of a large folder.
- A move within one drive that replaces files flushes one record per
  replaced file, and Checksum mode flushes every file. Measure what these
  cost on a hard disk and a share.
- A pass keeps one ownership record per destination folder, so a folder that
  receives a single file still costs a record of its own. One record per
  worker at the transfer's destination root would cost a fixed number per
  pass whatever the shape of the tree. A record would then name partial files
  in subfolders, and recovery would have to look in parent folders as well.
  Measure trees of small folders (the benchmark's `one-file-folders` case)
  before deciding.
- The crash tests stop the engine before each change it makes to the disk and
  model a power loss by cutting what was never flushed. A real power cut
  during a large move was never tried, and no test models a drive that
  reports a flush it did not make; there, a complete moved file can still end
  under its partial name with its source gone, and recovery keeps and reports
  it. Where the engine uses a second thread, a sweep of crash points is a
  sample of the orders its steps can take.
- After a power loss, a subfolder a copy reached in its last second can be
  missing from the copy's list of folders, and more when the copy then spent
  long on a single file. What is left there is found by the next transfer
  into that folder, not at the next start. A move does not have this gap: it
  forces the list to disk before it deletes a source. Forcing a folder's line
  to disk before the first file is created in it would close it for copies,
  for one flush per folder.
- Recovery at start keeps a move's partial file that has data in it when it
  cannot tell which source it came from: a selection of more than 200 items
  is not written into the transfer's list.
- A move to another drive flushes each file a second time, after its rename,
  before the source is deleted. What that costs on a hard disk, a USB drive
  and a share was not measured
  (see [Measuring a transfer](TRANSFER_TUNING.md#measuring-a-transfer)).
- Recovery at start runs once for as long as the file service runs. A task
  that ends later and leaves something it could not remove is cleaned up at
  the next start of SumaFile, or by the next transfer into its folder.
- The queue takes a volume for a drive: two partitions of one hard disk each
  get a task, and a hard disk behind a USB bridge that does not answer the
  seek-penalty question counts as unknown and gets two. Asking for the
  physical disk behind a volume would close both. Whether one task at a time
  is right for every removable drive (a fast external SSD is one too) wants
  numbers from `scripts/measure-transfers.ps1`.
- A transfer that is continued after a crash asks again about every
  conflict, and is offered as cut short at one start only. A selection of
  more than 200 items is not kept and cannot be continued. A file under
  64 MiB that the transfer was at is copied again from its first byte;
  larger files go on from their last checkpoint.
- Large files are continued from a checkpoint only where SumaFile's own copy
  routine writes them under a temporary name. Files written directly to the
  destination, FTP/SFTP transfers and files copied by their file server
  start again. 64 MiB, 15 seconds and 7 days are fixed; whether a setting is
  wanted, and what a checkpoint costs on a hard disk or a share, wants
  numbers from the benchmark's `one-large-file-checkpoints` case.
- A sync program that watches the destination folder (a NAS's cloud sync, a
  desktop sync client) sees the temporary file while it is written and can
  hold it open when it is complete, which is what refuses its rename. The
  file is now kept and renamed later instead of copied again. Writing
  temporary files into a folder such a program does not watch would avoid
  the refusal; it was discussed and not built.
- A transfer waits for a drive that dropped out only while it copies a file.
  The scan of the selection, a move's rename within one drive, a link, a file
  written directly to its destination and the deletion of a moved file's
  source fail as before. The wait was never tried with a real drive pulled
  out or a real share taken offline.
- A paused task keeps its files open and does not survive closing SumaFile:
  the task is stopped then, and the next start offers it to be continued,
  where it runs. A task that was still waiting in the queue is not offered.
  A pause that closes its files, and a queue that is kept across a restart,
  would let a paused task wait for days.
- A task can be paused once it has reported progress, not while it is queued
  or between two passes (while the retry prompt is open).
- A verification read in Checksum mode pauses, but Cancel is still seen only
  when that file's read is done.
- A replaced file goes to the Recycle Bin only on a fixed local drive. A
  removable drive that has a bin (an external hard disk Windows reports as
  removable) is treated as having none, and the old file is deleted as
  before. A file the bin refuses (one too large for it, for example) is not
  replaced: the replacement stops, the old file is kept, and the failure says
  to turn off Send files that are replaced to the Recycle Bin to replace it
  without the bin.
- The check before a transfer starts counts the selection for two seconds at
  most and compares it with the free space. It does not subtract what a
  Replace frees, does not know the cluster size of the destination, and is
  not asked again before a Retry.
- An FTP/SFTP download that replaces a local file deletes it; it does not
  use the Recycle Bin.
- A small file copied into a new folder costs 16 Windows calls (see
  [Measuring a transfer](TRANSFER_TUNING.md#measuring-a-transfer)). A plain
  copy makes none of these: the file's line in its folder's record, the query
  for the ID the line names, the rename, and with "Flush to disk before
  finishing each file" on, the flush.

## Search

- Every search hit is sent in a batch notification and again in the final
  reply. The final reply is not a plain repeat: it is the list sorted, folders
  first and then by name, where the batches come in the order files were
  found. Dropping it means sorting in the app, and it is at most 1,000 hits
  by default, so the gain is small.
- Windows Search integration is used when a folder is indexed. Say in the UI
  whether results are indexed or live, and how fresh they are.
- The rename preview runs user regular expressions on the UI thread without a
  timeout.

## App and UI

Open findings from the [UI audit of November 2026](UI_AUDIT_2026-11-05.md),
by its ids:

| Id | Problem |
| --- | --- |
| S27 | The command palette has a fixed width that clips in a narrow window, and does not restore focus when it closes. |
| F15 | The Details list handles both the right-tap and the context-request event, so one right-click may build its menu twice. Not confirmed at runtime. |
| F16 | After a context menu closes in the Details list, arrow keys do nothing until a row is clicked. |
| F26 | Dragging over a pane makes it the active pane before anything is dropped. |
| T21 | The keep-both preview may probe up to 10,000 names per conflict while the prompt is held. |
| T23 | `MainWindow.Transfer.cs` holds the transfer retry and undo logic that belongs in Core. |
| T24 | `FileOperationDialogService` takes dozens of delegates and builds dialogs three different ways. |
| C11 | Profile export suggests a double extension, and there is no profile import. |
| P13 | See Search: rename preview on the UI thread. |
| P15 | See Search: result batches replace the list. |
| P23 | See Search: unescaped values in the Windows Search query. |

Also open:

- Reduce the adapter code duplicated between the window's partial classes when
  a workflow is next changed; move behaviour into Core where possible.
- Review the lifetime of the static `AppServices` when reconnect or session
  ownership changes.
- Interactive actions in archive previews, and visual smoke coverage per
  preview format.
- The archive viewer dialog can no longer be opened: the context-menu id that
  led to it is not produced any more, and no other control reaches it. Restore
  an entry point or remove the dialog.
- Add C# coverage for permanent delete, ordinary whole-item copy redo and
  `startup.log`. The merge-specific copy Undo/Redo regression is in
  `UndoStackTests`.

## Service and storage

Open findings from the
[backend audit of November 2026](RUST_BACKEND_AUDIT_2026-11-05.md), by its ids:

| Id | Problem |
| --- | --- |
| M15 | See Search: the final reply repeats the hits, sorted. |
| M19 | FTP transfers make more round trips than needed. This now belongs to the remote plugin. |
| L2 | Blocking filesystem calls run on the async runtime. The watcher's half of this finding is closed: its folders are opened and let go on its own thread, and the session awaits the answer. |
| L3 | The pipe's access control list is applied after the pipe is created. |
| L8 | A file opened from inside an archive is extracted to a temporary file that may be removed before the launched program has read it. |

## Plugins

- Publish `SumaFile.PluginSdk` to NuGet and `sumafile-plugin` to crates.io.
  Both are packed and checked in CI and neither is published.
- Decide whether the `SUMAFILE_PLUGIN_*` environment overrides should be
  honoured in release builds.
- Decide what a plugin signature should mean beyond integrity.
- Decide whether uninstalling removes the remote plugin's saved credentials.
- The two clients of a plugin backend disagree in the handshake: the app
  sends its four-part assembly version as `hostVersion` and the file service
  the display version, and they check the reply's `sdkVersion` by different
  rules. Pick one form and one rule.
- `ipc/schema/plugin/v1/protocol.json` does not list error `-32700`, which the
  helper crate sends, so the documentation test does not pin it.
- The Rust example in the plugin guide and the crate README is compiled by
  nothing.
- The template's staging script hard-codes the project, assembly and backend
  names that a rename has to change; derive them instead.

## Build, release and repository

- The maintenance workflow's `release` recipe cannot publish the change
  `npm run release:prepare` makes: its allowlist omits four files the command
  now edits. Release preparation is done by hand; see
  [the release runbook](../.github/RELEASE.md).
- The `rustfmt` repair recipe's allowlist covers three crates, while the
  formatter and CI cover the whole workspace, so a formatting failure in any
  other crate produces a repair that is refused.
- No smoke runs the in-app update end to end. It is offered only to a copy
  the NSIS setup installed, and that rule has a unit test only.
- Workflow leftovers: the release build is passed two signing variables of the
  retired application that nothing reads; one release step runs only for
  `v1.0.0`; the upgrade smoke in the release gate skips silently when no
  published installer can be downloaded; the Release build workflow has an
  input with no effect and installs an audit tool it never runs; two step
  names still say "dual-stack"; CI is triggered for a `C#` branch that does
  not exist.
- The UI smoke appends to the user's own `startup-timing.log` and
  `service.log`, because neither path can be redirected.
- `tools/sevenz-evaluation` has its own lock file, which no longer matches the
  workspace crates, and nothing builds it in CI.
- There is no third-party notices file for the Rust crates and NuGet packages
  the installers bundle. Only 7-Zip's licence ships.
- `ipc/schema/v1/events.json` still lists event names of the retired
  application, and an `app.restart-required` notification, that nothing emits.
- The notes in `ipc/schema/v1/protocol.json` are out of date: they give 79
  methods where there are 82, a log path under `%LOCALAPPDATA%\SimpleFile`,
  and a list of cancel methods without `cancel_entry_facts`.
- Adding an IPC method means editing the literal count 82 in two check
  scripts as well as the schema. Derive the count from the schema.
- The handshake reply carries the service's method count, which the app logs
  and never compares with its own. `Protocol.ErrHandshake` (-32002) is mapped
  by the app and never sent by the service.
- The startup budget check has a rule for `MainWindow.StartupDriveRefresh`
  stages, which the app no longer writes, so the rule never applies.
