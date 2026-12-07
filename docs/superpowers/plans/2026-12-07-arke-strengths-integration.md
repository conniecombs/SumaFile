# Taking Arke's strengths into SumaFile

A plan, written 2026-12-07 and decided the same day (see [Decisions](#decisions)). Nothing in it
is built yet. Each item below becomes its own design and implementation plan before any code is
written; this page says what is taken, in which order, where it goes in SumaFile, and what keeps
the rest of SumaFile as it is.

**Goal.** SumaFile gains what [Arke](https://github.com/Koimsurai/Arke) does better, without a
regression and without a major change to SumaFile's architecture.

**What Arke was read at.** Version 0.12.0, commit `af4169e` (2026-12-07): its README, `docs/`, and
the header notes of the modules named below. Nothing of Arke was run.

**Licence.** Arke is AGPL-3.0-only; SumaFile is MIT. Every item here is built from the behaviour
Arke documents, written new for SumaFile. No code, test, table or text of Arke's is copied, and
whoever implements an item works from this plan and Arke's user-facing documents, not from its
source files.

## What is taken, and what is not

| Arke's strength | What SumaFile takes | Phase |
| --- | --- | --- |
| "Never freezes": an offline server is reported within a second | An offline server answers at once | 1 |
| Previews never download online-only cloud files; sync status is shown | Online-only files are not downloaded by accident, and say what they are | 1 |
| "Report a problem" with scrubbed logs; its own timings in a log | A stall is recorded when it happens; a report the user can send | 1 |
| The full Windows context menu, hosted outside the app | "More options": the Windows menu, from a helper process | 2 |
| Quick Look for Word, Excel, PowerPoint, archives; EPUB covers | The same three previews | 2 |
| Two panes that browse in sync and compare; pinned and named tabs | Linked browsing, folder compare, pinned tabs | 2 |
| Big folders go to the Recycle Bin at once | The same, as an option the user turns on | 2 |
| Whole-PC name search as you type, without administrator rights | A name index in the file service | 3 |
| Folder sizes answered from the index | The same, for indexed drives | 3 |
| Updates that wait for a good moment | Download in the background, install at the next start | 4 |
| ARM64 builds | An ARM64 build | 4 |
| Optional "open folders in Arke"; a read-only interface for scripts | Both, as options | 4 |
| Ten languages; interface scale | Looked into, not committed (see Phase 4) | 4 |

Not taken, and why:

- **The GPU toolkit and the single small exe.** It is a different application, not an addition.
- **Dragging a tab out into its own window.** SumaFile has one main window, and much of
  `MainWindow` assumes it. A second window is an architectural change, which this plan excludes.
  Left alone (decision 4).
- **Tabs in a vertical sidebar.** A matter of taste with a large layout cost. Left alone
  (decision 4).
- **A copy through the Windows shell engine.** SumaFile's own transfer engine does more.
- **"No plugins."** SumaFile keeps its plugins; their backends already run as separate processes.
- **An administrator service that reads the drive's file table.** Not built. It is the one thing
  here that would add to the architecture; item 3.3 documents it so that it can be taken up later
  (decision 5).

## Ground rules

### What "no major architectural change" means here

SumaFile stays what [ARCHITECTURE.md](../../ARCHITECTURE.md) describes: the WinUI app, the Rust file
service on a named pipe, the media and video processes the service owns, and the plugin backends.

- New work is a module in an existing crate or project. The table under each item names it.
- **One new process** (decision 1): a helper that hosts the Windows context menu (item 2.1). It
  is of the kind SumaFile already has (`sumafile-media.exe`): started and owned by the file service on
  first use, in the job object, replaced when it dies. Code from other programs is never loaded
  into the app or the file service.
- The IPC contract grows by addition only, schema first, as
  [Adding a method](../../ARCHITECTURE.md#adding-a-method) prescribes.
- The contracts in [Contracts a change must keep](../../ARCHITECTURE.md#contracts-a-change-must-keep)
  hold. Three matter most here: nothing that can block runs on the session loop; the light drive
  list at startup probes no network drive; network paths are not cached.

### What keeps the rest from regressing

Every item is delivered under all of these:

1. **Test first.** The failing test is written and seen to fail before the code. A change to the
   file system gets its crash-point reasoning written down, as the transfer engine's has.
2. **A switch.** Each item has a setting. A risky item ships switched off and is switched on by
   default only in a later release (marked "off first" below). The Recycle Bin shortcut is an
   option for good: it is on only where the user turned it on (marked "optional"). Switched off,
   an item costs nothing: no thread, no file, no call.
3. **Today's behaviour is the fallback.** When the new path cannot be sure (a drive it does not
   know, an error it did not expect, a time limit), it steps aside and the present code runs.
4. **The startup limits do not move.** Nothing new runs before `MainWindow.Connect.ready`, and
   plugin discovery stays within its 50 ms. Background work starts after ready and yields to
   transfers.
5. **The gates stay green and are not loosened**: `npm run check`, `npm run test:maintenance`,
   every crate's tests on Linux, the Windows CI in full, the UI smoke with its 100,000-file
   listing, the startup budget check, the parity gate.
6. **A UI smoke scenario of its own** for everything that is on screen, and a line in the
   changelog and in the README's feature list.
7. **Measured before and after** where speed or memory is the point (items 1.2, 2.4, 3.1): the
   number is recorded in the item's plan before the change and after it.

An item is done when its tests pass on Windows CI, its smoke scenario passes, the gates above are
green, and its switch has been tried in both positions.

## Phase 0: a green base

Before any item starts:

- CI on `WorkingBranch` is green in full, the UI smoke included. The smoke has not run to its end
  since 2026-11-30; what it still finds is fixed first.
- The open question of the build that froze the PC is either answered or has the recorder of
  item 1.3 in place to catch it the next time.

## Phase 1: stay responsive on slow and cloud locations

Small items, no new process, the highest value for the least risk. They are independent of each
other.

### 1.1 Online-only cloud files are not downloaded by accident

- **Today.** A listed entry carries Explorer's attribute letters, and nothing looks at them
  before a file is read. I found no check for an online-only file (OneDrive "available when
  online") before a thumbnail, a preview, an on-demand column value or a content search reads it.
  If that is so, opening such a folder downloads its files. **The first step is a test that
  proves or disproves this**; the rest of the item depends on its result.
- **Design.** One function in `crates/simplefile-core/src/utils.rs` answers "would reading this
  file download it?" from the file's attributes (recall on data access, recall on open, offline).
  It is asked wherever SumaFile reads a file without being told to: `preview.rs`
  (`generate_thumbnail*`, `read_file_preview`), the media providers (`media.rs`),
  `entry_facts::read_file_fact`, and content search. There the file is skipped and shown as it
  is: the icon instead of a thumbnail, "online only" instead of a value.
- **What the user asked for still happens.** Opening the file, copying it, a checksum, the
  duplicate checker: these read the file because the user said so. Checksum and the duplicate
  checker say first that the files will be downloaded.
- **On screen.** A listed entry gains an optional field (`availability`: online only, on this
  device, always kept), an addition to the schema. A Details column "Availability" shows it;
  it is read from the listing, never from the file.
- **Where.** `simplefile-core` (`utils.rs`, `dir_list.rs`, `models.rs`, the readers above),
  `ipc/schema/v1`, `SimpleFile.Core` (the column), `ContextMenuBuilder` unchanged.
- **Tests.** The function against attribute values; each reader with a stand-in that reports an
  online-only file and fails the test if the file is opened. A real cloud folder cannot be made
  on the CI runner, so one check on a real PC with OneDrive is part of the item.
- **Risk.** Low. An ordinary file has none of the three attributes and takes the present path.

### 1.2 An offline server answers at once

- **Today.** The drive list probes a mapped drive with a 3-second limit (`drives.rs`). Opening a
  folder on a server that is asleep or unreachable waits for Windows' own time limit, 20 to 60
  seconds, with the pane loading. The window does not freeze, but the pane does not answer.
- **Design.** When a listing of a network folder starts (`session/listing_jobs.rs`), the service
  also tries to connect to the server's file-sharing port, with a limit of one second. Three
  outcomes: the server refuses or cannot be reached, and the listing fails at once with an error
  of its own kind ("\\\\server cannot be reached"), which the pane shows with Retry; the server
  answers, and the listing goes on as today; it cannot be told (a name that resolves slowly),
  and the listing goes on as today. An unreachable server is remembered for ten seconds, so a
  pane and its retries do not each wait again.
- **Left out.** Showing the last known contents of an offline folder. Network paths are not
  cached, by contract; changing that is a decision of its own.
- **Only where it is right.** Only for paths Windows' own file sharing serves: not WebDAV
  (`\\server@SSL\...`), not `\\wsl$`, `\\wsl.localhost` or `\\tsclient`, not a drive served by
  another network provider. Never at startup: the probe runs when a network folder is opened.
- **Where.** `simplefile-core` (`drives.rs` for the server of a path, a new small `net.rs`),
  `simplefile-service` (`session/listing_jobs.rs`, the error's data), `SimpleFile.Core` (the
  pane's message).
- **Tests.** The probe against a port that is open, one that refuses and one that does not
  answer, with the connection behind a function the test replaces. The service test: a listing
  of an unreachable server fails within two seconds. This also closes the roadmap's "brief
  caching of timeouts with backoff".
- **Risk.** Low to medium. The wrong answer would be "cannot be reached" for a server that can.
  That is why only a refusal or no route counts, never a slow answer, and why the switch exists.

### 1.3 A stall is recorded when it happens, and can be reported

- **Today.** `startup.log`, `startup-timing.log`, `service.log`, `operations.jsonl` and
  `plugins.log` exist. Nothing records that the window stopped answering, and a user who reports
  a problem has to find and send the files by hand.
- **A stall recorder.** A background timer in the app asks the UI thread for an answer every
  quarter second. When none comes within a quarter second more, it writes a line to
  `ui-stalls.log` when the thread answers again: how long it stood, and the command that was
  running. One line per stall, rotated like the other logs. In Debug builds the UI smoke fails
  when a scenario records a stall longer than its limit.
- **"Report a problem"** under Settings, About: it gathers the versions, the main settings and the
  last lines of the logs, with the user's name, the computer's name, server names and file names
  taken out, shows the text, and copies it or opens a new issue with it filled in. Nothing is sent
  without that click. The roadmap's "diagnostics view" can grow from the same page.
- **Where.** `SimpleFile.Core` (the scrubber and the report's text, no WinUI types),
  `SimpleFile.App` (the timer, the page).
- **Tests.** The scrubber against names in paths, UNC paths and log lines; the recorder with a
  UI thread stand-in that is held for a known time.
- **Risk.** Low. The recorder does nothing but measure; its switch turns the timer off.

### 1.4 Shell work that can hang gets a time limit

Smaller than it first looked. Windows already runs thumbnail handlers of other programs in a
process of its own, and SumaFile reads file-specific icons (`ShellIconLoader`) off the UI thread.
What remains: an icon read from a file on a server that stopped answering holds one of the few
icon workers until Windows gives up. Such reads get a time limit and are not started for a
location item 1.2 knows to be unreachable. No new process.

## Phase 2: everyday reach

### 2.1 "More options": the Windows context menu

- **Today.** SumaFile's context menu is its own (`ContextMenuBuilder`). The commands other
  programs add to Explorer's menu (7-Zip, a virus scan, a cloud client's "free up space", Send
  to) cannot be reached from SumaFile.
- **Design.** A helper process, `sumafile-shell.exe`, started and owned by the file service the
  first time it is needed. SumaFile's menu gains one item at its end, "More options". Choosing
  it asks the helper to show Windows' own menu for the selection at the pointer; the helper runs
  the command that is chosen. The menu extensions of other programs are loaded in the helper
  only. If the helper does not answer within two seconds or dies, the item says the Windows menu
  is not available, and SumaFile's own menu is untouched.
- **Later, not in the first step.** Windows commands pinned into SumaFile's own menu, which
  needs the menu's items read out of the helper and drawn by the app.
- **Where.** A new crate `crates/sumafile-shell` beside `sumafile-media`; `simplefile-service`
  (starting it, as `media_provider.rs` does for the media process); `ipc/schema/v1` (two
  methods); `ContextMenuBuilder.cs`, `CommandIds.cs` and the parity gate (one new context id).
- **Tests.** The helper's protocol with a stand-in menu; on Windows CI, the real menu of a
  temporary text file contains Windows' own verbs (open, properties); a helper that is killed
  mid-request leaves the service answering. A smoke scenario opens the item and cancels.
- **Risk.** Medium. The menu belongs to another process's window, so focus and placement need
  care; that is what the first step's own plan is for. The app and the service load nothing new.

### 2.2 Previews for Office documents, archives and EPUB

- **Today.** Office files get Windows' thumbnail and no preview. `metadata.rs` already opens
  these files (they are zip files of XML) to read their properties.
- **Design.** `preview.rs` gains three kinds. A Word document or a presentation shows its text;
  a workbook shows its first sheet in the table view the CSV preview already has. An archive
  shows its first entries, from the archive code that lists it today. An EPUB gets its cover as
  thumbnail. The preview says "Text of the document": the layout is not rendered, by choice.
- **Where.** `simplefile-core` (`preview.rs`, `metadata.rs`), `ipc/schema/v1/media-formats.json`,
  `PreviewPresenter.*.cs`.
- **Tests.** Small fixture files of each kind; the existing limits on what is read from a zip
  apply and are tested with an oversized part.
- **Risk.** Low. New kinds only; a file that fails falls back to the icon and metadata as today.

### 2.3 Two panes that work together

Three small additions in `SimpleFile.Core/WorkspaceControllers`, none of them in the service:

- **Linked browsing.** A toggle. While it is on, going into a subfolder or up in one pane does
  the same in the other when that folder exists there, and says so when it does not.
- **Folder compare.** Marks each row of both panes as only here, different (size or date) or the
  same, from the two listings, without reading a file; "Select different" and "Select only here"
  follow. The comparison of two files' contents stays as it is.
- **Pinned tabs.** A pinned tab stays at the front, is not closed by a middle-click or with the
  tabs around it, and is saved with the layout (one added field; an older layout loads without
  it).

Tests are view-model tests, plus one smoke scenario. Risk: low.

### 2.4 Big folders go to the Recycle Bin at once (optional)

- **Today.** Delete to the Recycle Bin goes through Windows' engine, which visits every file of a
  folder first. Arke measures 47 seconds for 20,000 files that way.
- **Design.** For a folder on a local, fixed NTFS drive, `recycle_bin.rs` moves the folder into
  the drive's bin with one rename and writes the bin's record for it, as Windows does. SumaFile
  already reads these records to show and restore the bin. It does this only when every
  condition holds: the user's bin folder exists; the bin is not set to delete at once and no
  policy turns it off; the item fits the bin's size limit; the records already there are of the
  layout written. The record is written before the rename, and removed when the rename is
  refused. Anything else, and any failure, goes to Windows' engine as today.
- **What must be proven.** An item deleted this way is listed and restored by Explorer and by
  SumaFile, and SumaFile's Undo of a delete works on it. A crash between the two steps leaves at
  worst a record without an item, which Windows ignores.
- **Where.** `simplefile-core` (`recycle_bin.rs`, `file_ops.rs`). The transfer engine's own use
  of the bin (`recycler.rs`) is not touched.
- **An option, not a default** (decision 2). It is included, switched off, and stays the user's
  choice under Settings: no later release switches it on by itself. The setting says what it
  does and that Windows' own way is used wherever SumaFile cannot be sure.
- **Risk.** The highest in this plan: it writes into a folder Windows owns. It is the last item
  of the phase. If its proof cannot be made complete on CI and on a real PC, the option is not
  shipped.

## Phase 3: find anything

A project of its own, in stages. The present searches stay: the walk of a folder, and the Windows
Search index where Windows has one.

### 3.1 A name index in the file service (off first)

- **Design.**
  - **Built** by background threads of the file service that walk the local, fixed drives after
    startup is ready, at low priority, and stand back while a transfer runs. Links are not
    followed; system folders and the user's exclusions are skipped. Network and removable drives
    are not indexed.
  - **Kept** in memory in a compact form (a name pool and a parent per entry) and saved under
    `%LOCALAPPDATA%\SumaFile\index`, so the next start loads it and answers at once while a new
    walk runs behind it.
  - **Kept current** while SumaFile runs by watching the indexed drives, on a thread of its own,
    apart from the watcher of the visible folders.
  - **Asked** from the omnibar's Search mode through a new scope, "This PC", beside the present
    ones. Results arrive in batches and can be cancelled, as search results do today. The
    present filters (size, date, hidden files) apply.
- **The cost is shown.** Settings, Search states the index's size in memory and on disk, and has
  Rebuild and Off. The plan for this item sets a memory limit per million entries before any
  code is written, and the item is not done until a drive of four million files stays within it.
- **Where.** A new module `crates/simplefile-core/src/index/`; `simplefile-service/src/search.rs`
  and the scheduler; `SearchViewModel`, `SearchOptionsFactory`, the Settings page.
- **Tests.** Build, save, load and query on generated trees; a change made while the index is
  loaded is found; a drive that goes away. Timings and memory for 100,000 and 1,000,000 entries
  are recorded.
- **Risk.** Medium, and contained: switched off there is no thread and no file. The risks are
  memory and background disk use, which is why both are measured and shown.

### 3.2 Folder sizes from the index

With the index on, the Size of a folder on an indexed drive is answered from it instead of a walk
of the folder. It closes the roadmap's question about "…" in every folder's Size, for those
drives.

### 3.3 Saved for later: reading the drive's file table

Not built, by decision 5. Written down here so that it can be taken up without starting over.

- **What it is.** Arke's optional search service reads the NTFS file table and the change journal
  with administrator rights. Its index of a drive is built in seconds instead of by a walk, and
  after any time away it is brought up to date from the journal instead of walked again.
- **What it would add to SumaFile.** A Windows service installed with administrator approval,
  running whether SumaFile runs or not; a pipe between it and the file service that only the
  installed SumaFile of that user may use; an installer and an uninstaller that put it in and
  take it out for both NSIS and MSI; and a security review of all three, since it reads the names
  of every file on the drive for whoever can reach its pipe. That is a second program with
  rights SumaFile has nowhere else, which is why it is not part of this plan.
- **What it would not change.** The index itself. Item 3.1 is to be built so that where the
  names come from is behind one seam: a first listing of a drive, and a stream of changes. The
  walk and the folder watching of 3.1 are one source; the file table and the journal would be
  another, feeding the same index, the same queries and the same Settings page.
- **What 3.1 must therefore do now.** Keep that seam, and store with the saved index which
  source built it and how far it had read, so that a second source can be added without a new
  format.
- **When to take it up.** When 3.1 is in use and one of these is measured, not guessed: the
  walk after a start takes long enough that searches are answered from a stale index often; or
  the background walk's use of the disk is itself the complaint.
- **What is known about the journal** from Arke's own notes: it is shared with other programs
  and limited in size (about a day of ordinary use at its default), so an index that was away
  longer has to be rebuilt in any case; and Windows makes a journal larger on request but never
  smaller again, so SumaFile would only ever read it.

## Phase 4: reach and polish

Independent items, taken by demand.

- **4.1 Updates that wait for a good moment.** After the check finds a newer version, the
  installer is downloaded in the background and verified as today (size, SHA-256, signature, its
  own version). It is started at the next start of SumaFile, never while a transfer runs, and
  nothing is downloaded on a metered connection. "Install now" stays. Where:
  `updater.rs`, the update dialog.
- **4.2 An ARM64 build.** The service, the helpers and the app built for ARM64; the installer's
  name and the updater's check by architecture (`updater.rs` already has the platform key); the
  bundled 7-Zip for ARM64; CI builds it and, on an ARM runner, tests it.
- **4.3 "Open folders in SumaFile"** (off first). An option that registers SumaFile for folders,
  for the current user only, with every key it writes listed in the documents and removed when
  the option is turned off or SumaFile is uninstalled.
- **4.4 A read-only interface for scripts and launchers.** What the window shows (folders, tabs,
  selection) and "open this folder", as JSON. Nothing that changes a file.
- **4.5 Languages and interface scale: looked into, not committed.** Languages need every text on
  screen moved into resources first, a large mechanical change with a real risk of regressions;
  it is worth doing only with a decision to translate. For scale, WinUI offers no setting of its
  own; whether the window's content can be scaled without blurred text and broken hit-testing is
  to be found out before anything is promised.

## Order, size and risk

| Item | Size | Risk | Depends on | Ships |
| --- | --- | --- | --- | --- |
| 0 Green base | small | none | | |
| 1.1 Online-only files | small | low | 0 | on |
| 1.2 Offline servers | small | low to medium | 0 | on |
| 1.3 Stall recorder and report | small | low | 0 | on |
| 1.4 Time limit for icon reads | small | low | 1.2 | on |
| 2.2 Office, archive, EPUB previews | medium | low | 0 | on |
| 2.3 Linked browsing, compare, pinned tabs | medium | low | 0 | on |
| 2.1 Windows context menu | medium | medium | 0 | on |
| 2.4 Recycle Bin at once | medium | high | 1.3 | optional, off |
| 3.1 Name index | large | medium | 1.3 | off first |
| 3.2 Folder sizes from the index | small | low | 3.1 | with 3.1 |
| 4.1 Updates that wait | small | low | 0 | on |
| 4.2 ARM64 | medium | low | 0 | separate download |
| 4.3 Open folders in SumaFile | small | medium | 0 | off first |
| 4.4 Interface for scripts | medium | low | 0 | on |

Phase 1 comes first because it is cheap and guards against hangs and unwanted downloads. Within
Phase 2 the two low-risk items come before the context menu, and the Recycle Bin last. Phase 3
starts when Phase 1 is in, since the stall recorder is how its background work is watched.

## Decisions

Made by the owner on 2026-12-07.

1. **One new process for the Windows context menu (2.1): yes.**
2. **The Recycle Bin shortcut (2.4): included, as an option.** It is off unless the user turns it
   on, and no release turns it on by itself.
3. **The name index (3.1) ships switched off in its first release: yes**, with its cost shown.
4. **Tab windows and vertical tabs: left alone.** Neither is built.
5. **The administrator service (3.3): documented and saved for later.** Item 3.3 holds what it
   is, what it would add, and when to take it up; the roadmap names it as saved.

## What this plan rests on

- Arke's side: its README and documents, and the header notes of `crates/core/src/net.rs`,
  `index.rs`, `loader.rs` and `crates/platform/src/windows/fast_recycle.rs`. Its numbers are its
  author's own measurements.
- SumaFile's side: [ARCHITECTURE.md](../../ARCHITECTURE.md), [ROADMAP.md](../../ROADMAP.md) and a
  search of the code on 2026-12-07 at `5821962`. Two statements above are from that search alone
  and are to be confirmed by a test before they are acted on: that nothing checks for an
  online-only file before reading it (1.1), and that no reachability check runs when a network
  folder is opened (1.2).
