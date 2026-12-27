# WinUI runtime verification

This guide describes how to exercise the Windows app. See the
[validation record](../VALIDATION.md) for historical observations and
the checks still needed for the Public Beta.

Run the ordinary UI and desktop checks separately from engine pilot tests.
Writer mode applies to the entire Windows account, including apps using
different profiles. If a Debug smoke exits with code 3 before creating a
report, let any engine session finish and retry. The smoke reports the
refusal immediately without waiting for a dialog.

## Desktop scenarios

Run `npm run smoke:desktop` from a Windows desktop. Each scenario uses
a dedicated profile under `test-results\desktop\<run>`. Successful runs
retain reports, timings and screenshots. Pass `-- -IncludeFtp` to add
loopback FTP with Python and pyftpdlib, or `-- -IncludeScale` to create
two local trees of two million files each. The scale run needs adequate
free space and time to create and remove four million entries.

- `Performance` measures process startup, actual first-row layout, folder
  returns, idle and scrolling render callbacks, a separate rapid layout
  exercise and a filename query. It sorts and verifies 6,385 offscreen
  selections in each view of a 100,000-file folder. The layout exercise
  measures CPU-side layout. Read callback intervals alongside the idle
  rate and foreground flag. GPU frame delivery needs separate measurement.
  A 50,000-hit live search must replace the 100,000-item folder in List
  and Details.
  The smoke checks the last row, a 640-hit selection, Quick Look by
  keyboard and selection across a change of order at 64 and 4,000 hits.
  Six filter changes check a 100,000-file folder with broad, narrow and
  empty results. The retained list must stay within 2,048 entries.
  The switch test records process memory, handles and the row container
  pool every 100 visits and at the last visit.
  For a longer sample, run
  `pwsh -File scripts/smoke-desktop.ps1 -Scenario Performance -WarmVisits 100`.
  The default is five visits in List, opening an empty folder between
  visits. Use `-WarmView details -PopulatedPeer` to measure Details with a
  second 100,000-file folder between visits. Its files have a different
  prefix, so a stale row cannot satisfy the first-file check. The report
  gives the median, nearest-rank 95th and 99th percentiles and maximum for
  first-row time on return.
  Individual visits include the host's allocated bytes, managed memory,
  private memory, number of new row views and garbage collection pauses
  through first layout and the end of navigation. These process-wide
  counters also include background work in the app. Separately, the test
  alternates folders in List, Details, Content and Tiles, checking every
  visible filename and the selection of each recycled container.
  Use `-StressSwitches 1000 -TimeoutSeconds 1200` for a longer run between
  two full folders. It varies the delay between visits from 1 to 250 ms,
  checks each visible filename against the target folder, and records the
  total checked. The test keeps those results separate from timed visits.
- `Desktop` verifies linked folders, independent windows, pinning, the
  Windows shell menu, sync, Home, disk usage, command previews and Undo.
  It checks that the tab menu, drop target and breadcrumbs follow a
  change of folder, that newly read metadata replaces pending values and
  that link and label markers stay with their files in all five layouts.
  Home checks each panel edge in two layouts. The command palette scenario
  searches in a compact window, checks shortcut lookup and sends real arrow
  and Escape keystrokes to verify selection and focus restoration.
  The Details menu check uses the Menu key and verifies selection after
  Escape and Down. The optional `-PointerInput` switch right-clicks a file
  and blank space with the real pointer. Run it only on an idle desktop.
  A separate test blocks both read slots of a simulated share until the
  conflict dialog opens. The local drive probe must still work and Replace
  must be disabled. The check reverses the direction and repeats with
  an unavailable source. Both cases must default to Skip.
  Recycled row views must add link and color markers when needed, hide
  both markers for an ordinary file and reuse them for the next link.
  The test covers List, Details, Content and two tile layouts.
  `duplicate-streams` checks that duplicate cleanup refuses different
  named streams. `cleanup-recheck` checks the same for disk cleanup,
  rejects a same-size replacement with the old write time and removes
  a freshly reviewed disposable file. `duplicate-stop` presses Cancel
  and checks the progress dialog stays open until the final result.
  Use `-LinkedPanePasses 100` to repeat navigation, pane swaps and layout
  restoration. Each pass validates the active path in both panes.
- `Professional` runs tools against disposable data in the actual desktop
  app. It covers file and folder comparison, workflow and rename previews,
  editing and finding ratings, rule selection, a large list export,
  numbered parts, text and hex viewing, content searches, stored copy
  destinations, stale folder handling and diagnostic report preview.
  It also saves named filters and selection rules, reopens them and
  checks cancellation. `archive-removal` cancels both prompts and removes
  two of three ZIP members with Recycle Bin confirmation disabled.
  `file-results` filters a mixed batch, checks a later query
  wins and captures the matching paths without modifying the clipboard.
  Paste-as-file uses prepared clipboard input.
- `Help` exercises the task guide, current bindings, reassignment,
  settings comparison and cancellation in `settings-review`. In
  `settings-restore` it simulates an edit from a different window, checks
  that the edit starts unchecked and restores two settings in stages.
  The Professional run includes these checks.
- `Watch` creates, renames and deletes files outside the app, including
  a burst of 700 changes. It rebuilds a watched folder 24 times, then
  checks additions and removals in each new folder. A separate case
  switches pane focus while a replacement watch is pending. The view
  must show both a file written during that handoff and one written later.
- `Memory` checks the budget, twelve cache records and persistence at
  four window sizes. Turning caching off and clearing it must preserve
  the active folder, sample file and searchable index.
- `Scale` records fresh lookups and repeated cache hits separately.
  The comparison groups two million same-size, different-date files.
- `Sync` exercises `sync-live-conflict` with simultaneous edits after the
  preview. `sync-history-restore` checks a one-off recovery from operation
  history, including the filter, exact version folder and restore action.
  `sync-pause` verifies that real transfer bytes hold steady during a
  pause, resume correctly and agree with the source. Compact checks
  include a jump to the final page of a 241-item comparison. A separate
  first comparison saves 221 timestamp-only matches without a second scan
  and checks how skipped items appear during the next preview.
- `Queue` launches two processes in sequence. `restart-queue` checks that
  a paused copy, 266 queued items and a move paused before drive detection
  all wait for approval. It resumes each job separately, verifies the
  contents and checks that a new destination file survives a conflict.
  The compact queue check opens the selected job from Home, reviews all
  six pages, jumps to a page, rejects invalid input and checks full paths.
- `Index`, `Marketplace` and `Sftp` cover the filename index, optional
  package lifecycle and a loopback transfer in a real connection pane.
  The index check resizes a narrow window and toggles live updates
  while keeping the unsaved exclusions and the same selected root.
  `Marketplace` exercises each plugin as the only active provider.
  With all six plugins installed, it then disables each in turn,
  checks its five peers, runs a report and re-enables the plugin.
  Use `-ProjectPlugins` to exercise installation into the same kind of
  separate package directory used by the local launcher.

For a focused run use `pwsh -File scripts/smoke-desktop.ps1 -Scenario Sync`.
Use `-Theme light` or `-Theme dark` to exercise a theme in the private profile.
The checks use generated files.

## Compare folder performance runs

Use `npm run report:folders` with one or more desktop run directories
or their `reports\Performance\report.json` files. It reads the reports
without starting the app. Run numbers follow the order of the arguments.
To compare Details and List, run the same workload in both views. Replace
the two sample directories in the last command with the paths printed by
the preceding commands.

```powershell
pwsh -File scripts/smoke-desktop.ps1 -Scenario Performance -WarmView details -WarmVisits 100 -PopulatedPeer -StressSwitches 1000 -TimeoutSeconds 1200
pwsh -File scripts/smoke-desktop.ps1 -Scenario Performance -WarmView list -WarmVisits 100 -PopulatedPeer -StressSwitches 1000 -TimeoutSeconds 1200
npm run report:folders -- --min-visits 100 --min-switches 1000 --html .\test-results\returns.html .\test-results\desktop\details-run .\test-results\desktop\list-run
```

The optional HTML file works offline and must have a new name. It gives
every chart the same vertical scale. Expand each chart's return times or
resource samples for the individual readings. The first visit in a new
process is separate. The chart does not assume a cold filesystem cache.
The system theme label means no theme was forced.

If WinUI exits during a switch before it writes a report, keep the failed
run's `work/desktop/state/startup.log` and `work/desktop/progress.json`.
The last checkpoint precedes a group of up to 20 switches. A Debug
`Folder stress` log entry gives the zero-based switch, phase, most recent
navigation step and last resource sample for an unhandled XAML exception.

Check the foreground return count in both the console and HTML reports.
When available, the idle sample shows the rendering rate and window
focus at a separate point in the run. When rendering slows down, WinUI may have
fewer opportunities to detach rows between switches. Compare similar
conditions before treating extra row allocations as a regression.

The command recalculates the median and nearest-rank percentiles from
the raw visits. A failed run, missing visit or inconsistent summary
returns exit code 2. For repeated checks on a fixed test machine, set
`--max-p95-ms` for the 95th percentile on return or `--max-controls` for
new row controls during switching. The limits apply to each run.
A missed limit returns exit code 1 and still produces the requested
report. An absent switch test cannot pass a control limit, even zero.
Use `--min-switches` to require two populated folders and a minimum
number of switches. Choose timing limits from repeated runs on the same
hardware, with comparable system load, view, theme and foreground state.
A successful check returns zero.

## Full desktop smoke test

`npm run smoke:winui-ui` drives the real Debug application and Rust service
through rendering, layout, transfer and plugin scenarios. Run it from a
Windows desktop session.

The script, `scripts/smoke-winui-ui.ps1`, builds the Debug service, the
bundled plugin backends, the SFTP test server and the WinUI application,
generates folders containing 10,000 and 100,000 mixed text/image files, and
launches the real application.
Use `-SkipBuild` after an existing Debug build, or `-Counts 10000` for the
smaller PR-sized run:

```powershell
npm run smoke:winui-ui
npm run smoke:winui-ui -- -SkipBuild -Counts 10000
npm run smoke:winui-ui -- -SkipBuild -Counts 10000 -MaxWindowWidth 1000
```

Rendering and stale-navigation checks exercise every requested folder size.
Layout, cancellation and bulk-copy correctness use the smallest requested
fixture (10,000 files in the default suite). This keeps the 100,000-entry
rendering gate independent of durable per-file copy/flush throughput. A
deliberate 100,000-file copy stress run can use
`-Counts 100000 -TimeoutSeconds 3600`; its elapsed time is diagnostic, not a
rendering performance measurement.

## Parameters

| Parameter | Effect |
| --- | --- |
| `-Counts <n>` | Sizes of the generated folders, each between 1,000 and 100,000. Default: 10,000 and 100,000 |
| `-SkipBuild` | Use the existing Debug build instead of building first |
| `-TimeoutSeconds <n>` | How long the script waits for the application to finish. Default 600, at most 7,200 |
| `-MaxWindowWidth <n>` | Caps the logical window width the layout scenarios request, from 1,000 to 3,840. Default 3,840 |
| `-PluginsDir <folder>` | Plugins-on mode: load the bundled plugins and, pre-approved, the plugins in `<folder>`. `<folder>` is one plugin folder or a folder of plugin folders |
| `-NoPlugins` | Plugins-off mode: load no plugin. It cannot be combined with `-PluginsDir` |
| `-Baseline` | Record only the large-folder and navigation scenarios, without the virtualization assertion |
| `-KeepResults` | Keep the run folder after a passing run |
| `-PointerInput` | Also make the gestures that have no keyboard or automation route, with the real mouse: a marquee selection and a drag onto a folder's row in a file pane, the mouse's side buttons, middle-clicks, drops onto a tab, a breadcrumb and a bookmark, a tab drag and a column header drag (the `pane-pointer-gestures` scenario, in every mode), a drag-select in a folder longer than the pane (the `marquee-scroll` scenario, in every mode: a click on the empty part of a row selects it, a drag from there is a selection rectangle, held at the pane's bottom edge it scrolls the list and the rows that scroll away stay selected, and the wheel scrolls the list under it), and a click, a double-click, a right-click and drags in the FTP/SFTP manager (plugins-on mode). The pointer moves and its buttons are pressed for a few seconds, so leave the mouse alone meanwhile. A step fails, without clicking, if another window covers the point it is about to click. Off by default, and not used in CI |

## Modes

The plugin switches select one of three modes. Every mode runs the common
scenarios: `large-folder` and `navigate-during-loading` for each folder size,
`interrupted-transfer`, `transfer-preflight`, `compare-to-pane`, `links`, `unpack-folders`, `thumbnails`, `video-thumbnails`, `dual-pane-layout`, `single-pane-layout`,
`pane-filter-search-controls`, `preview-collapse-expand-pin`,
`conflict-comparison-dialog`, `rename-before-after-preview`,
`transfer-cancellation`, `adaptive-transfer-ui`, `storage-pressure-recovery`,
`transfer-pause`, `transfer-drive-wait`, `transfer-kept-files`, `adaptive-bulk-copy`,
`transfer-guide`, `duplicate-checker`, `settings-pages` and, last,
`dialog-visibility`.

| Mode | Switch | Plugins loaded | Additional scenarios | Needs |
| --- | --- | --- | --- | --- |
| Plain | none | The bundled plugins staged with the Debug build | None | Nothing extra |
| Plugins on | `-PluginsDir target\fixture-plugins\com.sumafile.hello` | The bundled plugins and the Hello fixture plugin | `plugins`, `sevenzip`, `sevenzip-backend-loss`, `remote`, `remote-backend-loss`, `git`, `service-reconnect` | The fixture plugin, the bundled 7-Zip, Git for Windows, the SFTP test server |
| Plugins off | `-NoPlugins` | None | `plugins`, `sevenzip`, `remote` and `git`, each asserting that the feature is absent | The bundled 7-Zip, Git for Windows |

What the plugin modes need:

- **The fixture plugin.** `scripts/build-fixture-plugin.ps1` builds the Hello
  plugin into `target\fixture-plugins\com.sumafile.hello`. The `plugins`
  scenario requires it, so `-PluginsDir` must include it.
- **The bundled 7-Zip.** The script packs the `sample.7z` fixture with
  `plugins\com.sumafile.sevenzip\7za.exe` from the built Debug app.
- **Git for Windows** on the `PATH`. The script creates the repositories of
  the `git` scenario with it.
- **The SFTP test server** in `target\plugin-stage\Debug\test-tools\sumafile-remote-test-server.exe`.
  `npm run build:plugins` stages it. The smoke starts the server on the
  loopback interface and stops it afterwards.
- **The bundled plugins**, staged in the Debug build's `plugins` folder. The
  script's own build stages them. Plugins-on mode fails when they are missing,
  and every mode fails when the staged files no longer match the build outputs
  they were copied from, which `-SkipBuild` can leave behind.

What the additional scenarios check:

| Scenario | Plugins on | Plugins off |
| --- | --- | --- |
| `plugins` | The Hello fixture is discovered and enabled, its command is in the command palette and runs, its backend starts and registers the `.hello` archive format, and its sidebar section, window, dialog, settings page, panels and row decorations work, including decorations of the folder shown at startup. After replacement, the retired panel service cannot inspect, hide or reopen the new panels | No plugin, plugin command, plugin sidebar section or row decoration provider exists |
| `sevenzip` | The bundled 7-Zip plugin is trusted through `bundled.json` and serves `.7z` listing, browsing, folder creation inside the archive, create and extract as Transfers rows, Cancel of a long create, and its executable override setting | `.7z` is unavailable everywhere, with the note that names the plugin |
| `sevenzip-backend-loss` | Killing the 7-Zip backend faults the plugin and shows the note in the pane; a restart brings the listing back | Not run |
| `remote` | The bundled FTP/SFTP plugin against the SFTP test server: a profile imported from a legacy database fixture, the manager window, a new profile with a saved password, host-key trust, browsing (Enter on a folder, a typed remote path, Backspace), the Size column, a splitter moved with the keyboard, upload, download, Cancel from the Transfers row, folder operations by button, by F2 and Delete and from the context menu, disabling the plugin during a transfer, profile deletion and the settings page | No remote command, toolbar action, menu entry or Settings text exists |
| `remote-backend-loss` | Killing the remote backend faults the plugin and removes its sidebar section; a restart brings both back | Not run |
| `git` | The bundled Git plugin: trust and commands, the legacy setting migration, row decorations, the workbench panel, stage, unstage, diff, discard, fetch, pull, commit and push (each checked with the `git` command line), detaching and disabling, and a removed toolbar toggle staying removed | No Git command, toolbar action, menu entry, Settings text, decoration or backend exists |
| `service-reconnect` | Killing the service reconnects the application; `.7z` is served through the plugin again and the remote and Git backends keep running | Not run |

## Isolation and results

The harness exists only in Debug builds. It starts after the normal backend
handshake and workspace initialization, before deferred startup navigation.
The marker file created by the script must exist before the host accepts the
smoke root. Release binaries do not contain the scenario runner.

Settings, metadata database, operation journal, thumbnail cache, plugin data,
plugin approvals, plugin log, Git configuration, fixtures and report are
isolated under `test-results/ui-smoke/<run>/`, which Git ignores. A run
touches two things outside `test-results/ui-smoke/`:

- The application appends to its diagnostic logs in `%LOCALAPPDATA%\SumaFile`:
  `startup-timing.log`, which `npm run check:winui-startup-budget` reads, and
  `service.log` when the service writes to its error stream.
- In plugins-on mode the `remote` scenario saves one password as a generic
  Windows Credential Manager entry named `SumaFile.Remote.<profile id>` and
  deletes it again. When the application left the entry behind, the script
  removes it. When any other new `SumaFile.Remote.*` entry appeared, the
  script fails the run and deletes nothing.

After the application exits, the script also checks that the run changed
neither the legacy plugin locations under `%LOCALAPPDATA%\SumaFile` nor
the plugin data, approvals and plugin log in the Debug build folder. The
script stops only the application and the SFTP server it started.

Before publishing a pass, the script calls
[`check-ui-smoke-report.mjs`](../../scripts/check-ui-smoke-report.mjs).
It checks report freshness, the requested plugin mode, folder counts and
the scenarios required by the selected switches. Baseline runs check the
folder workloads and requested plugin checks. Full runs also require the
main interaction scenarios. Only extended runs with
`SUMAFILE_VALIDATE_OPTIONS=1` require the transfer policy controls.

The folder check verifies the current primary breadcrumb accepts drops
for the displayed folder. With `-PointerInput`, the smoke also drags a
file to a breadcrumb and verifies its contents at the destination and
the active tab. The links scenario varies each link property independently
to check when an existing row needs to be refreshed.

A failed run keeps its `<run>` folder as evidence. A passing run copies its
`report.json` to `test-results/ui-smoke/last-passed-report.json` and its polish
screenshots (`*-polish.png`) to `test-results/ui-smoke/last-passed/`, then
deletes the `<run>` folder; pass `-KeepResults` to keep it. Each run first
deletes the previous run's `last-passed-report.json` and `last-passed/*-polish.png`,
so a failed run never leaves an older pass's files looking like its own. A
folder that cannot be deleted (a helper process still running, a link inside
it, a file that cannot be listed or made writable) is kept with a warning and
does not fail a run that passed. Close the test process before removing a kept
run folder by hand.

## Assertions

- Directory enumeration uses the real named-pipe client and Rust service.
  The first rendered row and final UI collection are observed independently.
- List view realizes fewer than 1,000 containers and fewer than half the
  fixture entries. This catches accidental loss of UI virtualization.
- Scrolling to the start, middle and end preserves visible rows without
  overlaps. Selecting the last row must realize and retain that selection.
- Two pending navigations must leave only the newer folder's rows visible;
  late chunks from the previous folder cannot repaint the pane.
- Both panes are exercised at logical window widths 1,000, 1,280 and 1,920 while
  changing List, Tiles and Details views. Details must stay the effective
  view at every width, and the run must see it both in a pane narrower than
  720 pixels and in a full-width single pane, which cycles through all views
  as well; resizing must never silently substitute List for Details.
  Requested window sizes may be capped by the desktop. `-MaxWindowWidth 1000`
  reproduces that constraint locally without changing the desktop resolution.
  Window sizes account for DPI scaling and the divider is recentered
  at each size (the product normally preserves its stored pixel width).
  Actual pane widths and the effective view are included in the report.
- A real copy runs through the application's transfer queue, progress window,
  service and cancellation route. Cancellation must occur while running,
  reach the cancelled terminal UI state, remove staging paths and leave the
  source files unchanged.
- The transfer options dialog persists its mode, concurrency and bandwidth
  limit. "Flush to disk before finishing each file", ticked in the dialog, is
  saved as on, and saved as off again before the transfers run. A copy of eight files shows four active file rows, accepts a live
  concurrency change and produces files whose SHA-256 matches the source. A
  destination file held open by another reader makes the transfer show that
  it is retrying, keeps the original file until the reader lets go, and then
  completes without a manual retry. A bulk copy of the smallest fixture folder
  must match its source byte for byte.
- A copy slowed to 4 MB/s is paused and resumed with its row's own button in
  the Transfers window, found by the name a screen reader reads (the
  `transfer-pause` scenario). The copy runs in 64 KB buffers, because a
  transfer stops between two buffers, and it is paused once its first bytes
  have arrived. After Pause the row says Paused and its button Resume, it
  shows no speed and no time left, and once what was in flight is written,
  its percentage stands still for a second and a half and no further file
  arrives. After Resume the copy completes, and each of its six files has the
  bytes of its source.
- `transfer-drive-wait` sends controlled running, waiting and resumed
  progress to a real Transfers row in both plugin modes. Check the visible
  drive name and badge, then the restored file name. The Rust service
  tests independently simulate disconnects, swaps, pause and cancellation.
- A row whose task failed and kept a large file to be continued says so
  ("1 file can be continued (3 GB kept)"), and its Retry button is on, found
  by the name a screen reader reads (the `transfer-kept-files` scenario).
  The capture waits for the row to appear and records the idle meter in
  `driveCounts`. Check that the row is legible and the meter agrees with
  the header before using the image in the guide.
  Clear completed leaves the row in the list, and its Remove button, whose
  name says that the kept files are deleted, takes it out.
- Pane-local filters remain visible across pane/omnibar changes; Clear filter
  affects only its pane. A real search exposes Return to folder and that button
  restores the listing.
- With nothing selected, the unpinned preview stays open and shows its empty
  state. A cramped dual-pane layout collapses it to its rail, the rail reopens
  it, and the pin button keeps it open. The toolbar reserves the omnibar's
  minimum usable width.
- The conflict dialog renders incoming/existing metadata and Keep both names.
  Choosing Keep both is checked against an actual backend copy without
  overwriting the existing file.
- Typing in the omnibar and in a pane's path box brings up suggestions that
  the keyboard works (Down, Tab, Enter, Esc); F2 renames in place in the List
  and Tiles views with the box over the name; and a Details column moves from
  its header's menu without passing Name (the `typing-and-columns` scenario).
- Quick Look shows the item's place beside its name, has the Source | Rendered
  switch for a Markdown file and none for plain text, steps with Right, zooms
  a picture with + and - and fits it again with 0, and closes on Space (the
  `quick-look` scenario).
- A folder that changes from outside while a pane shows it (the
  `live-folder-changes` scenario): a new file is one new row; a selected
  row that is renamed stays selected, in the Details view and in the List
  view; 700 files made at once are all shown and all gone again after they
  are deleted; a pane whose folder is deleted or renamed goes to the folder
  above it; and a folder that is removed and made again stays open, shows
  its new contents and is followed again.
- What a copy that was cut short left is cleaned up when the window asks, as
  it does after a start (the `interrupted-transfer` scenario): the scenario
  plants the list of a stopped copy in the file service's data folder and its
  partial file in a folder, written as the service writes them; the message
  bar then says "An interrupted transfer was cleaned up: 1 leftover removed.",
  the partial file and the list are gone, and the folder's other file is
  untouched. The file the copy was at is still at its source, so the message
  goes on "The copy into ... was cut short and can be continued" and has a
  **Continue** button; the scenario presses it, and the copy must end as
  completed with the file at the destination, byte for byte. It runs before
  any scenario that transfers files, because the service does this once in
  its life.
- The check before a transfer starts is asked of the real file service (the
  `transfer-preflight` scenario): for a small tree it answers two files and
  their bytes, nothing in the way, the drive's file system and free space,
  and leaves nothing in the destination; a move within the drive needs no
  room. The dialog a full FAT32 stick would bring is then opened with the
  window's own code: it shows a line for each finding, Cancel is its default
  button and ends the transfer, and "Continue anyway" goes on. Cancelling a
  queued preflight leaves the dialog ahead of it open. Cancelling a visible
  preflight dismisses that prompt and cancels the request. A full drive
  and a FAT32 drive themselves are not in the smoke; the file service's
  tests cover what the engine does on them.
- A comparison is asked of the real file service (the
  `compare-to-pane` scenario): an album with one file that is the same, one
  of another size, two that are missing (one in a folder the destination
  does not have) and a file only the destination has is compared with that
  destination. The answer must name each class with its count, and nothing
  below either folder may have changed. The window's own result dialog is
  then opened: it says what was read, shows every class and the rule the
  classes go by, and Close is its default button and starts nothing.
  **Copy missing files** must answer Skip, and the copy started with that
  answer must bring the two missing files and leave the file of another
  size as it is; a second comparison then finds nothing missing. The command
  itself, which needs a second pane, is not pressed.
- Links (the `links` scenario): a file and a folder are copied to SumaFile's
  own clipboard. Paste as hard link links the file and reports the folder
  ("1 link was not made"); Paste as junction links the folder and reports the
  file; the clipboard stays. The pane lists the junction as `junction`, `ok`,
  with "Junction to …" in the Link column, and the hard link as no link; the
  file has two names. Go to link target opens the junction's folder. The
  Create link dialog opens and closes through its Cancel button. Two Undo
  steps remove both links, and the folder and file they point to stay as they
  were. The scenario removes any junction it left before it ends, and captures
  `links-polish.png`.
- No dialog cuts a control off (the `dialog-visibility` scenario, which is
  the report of a check that runs through all the others). A dialog cuts off
  what does not fit without a scroll bar or any other sign of it: a check box
  below the last line that fits is simply not there. So every dialog that is
  open while the smoke runs is looked at, four times a second and twice when
  a scenario opens it, whichever scenario that is. So is every window of the
  app other than the main one (the duplicate checker, Transfers, Settings),
  with the window's content in place of a dialog's card:
  - each button, check box, choice, field, list box, switch and slider must
    lie within the dialog's card, and within the part above the buttons that
    holds the title and the content. Content that is larger than its place
    in that part is cut off at the edges of the place.
  - within a list or a pane that scrolls, a control is held only the way
    that does not scroll, and the list or pane must be in view itself.
  - a button with a plain text on one line must have room for it: its width
    less its padding and border, against the width of the text.

  A finding must appear in at least two looks in a row at the same
  dialog and persist for 100 ms. This keeps a timer tick and the opening
  check from counting one animation frame twice. A clean observation
  resets that finding immediately. Coverage also requires looks at least
  100 ms apart. The failure report names the dialog, the clipped control
  and the amount cut off. The standard UI smoke also fails if it covers
  fewer than five dialogs or 20 controls. SimpleFile.Core's `DialogVisibility`
  implements these rules and has its own tests.
  Running text is not held to anything, and nothing is looked for inside a
  field, a list box, a switch or a slider.
- The duplicate checker works with the real file service (the
  `duplicate-checker` scenario). Its window opens on a made-up folder, a
  second folder is added, and the scan finds the three groups of copies there
  (three of a photo, two of a video, two of a document; a file of the photo's
  size with other contents is not one). "Keep the newest copy" selects four
  copies and enables Apply. The check before an action passes every group,
  and after one selected file is changed it stops that group alone, saying
  the file changed. A copy is replaced by a hard link and a change made under
  the kept name shows under the other, with no temporary name left. At 620 by
  520 the window cuts nothing off (the list scrolls). The run captures
  `duplicates-options-polish.png`, `duplicates-results-polish.png` and
  `duplicates-small-polish.png`.
- The Settings pages added for transfers, the file lists, the settings file
  and diagnostics work with the real file service (the `settings-pages`
  scenario). A folder of names with numbers is listed by value (`scan2`
  before `scan10`) and, with the setting off, character by character; on
  Windows the first order comes from ICU's numeric collation in the file
  service, which no test off Windows reaches. Settings opens on Transfers
  with the transfer options on the page, and Transfers, Behavior,
  Appearance, Backup & reset and Diagnostics are each shown and held to
  cutting no control off; Reset this page is off on Backup & reset alone.
  On Transfers, Mode is not shown until Advanced options… is pressed; the
  advanced page, and its Engine tuning section opened, are held to the same
  rules, and Back shows the opening page again.
  A settings file is exported and read back, holds no plugin setting, puts
  back a setting changed after the export, and the import is undone; a
  damaged file is refused and changes nothing. The settings are left as they
  were found. The run captures `settings-transfers-polish.png`,
  `settings-transfers-advanced-polish.png`,
  `settings-behavior-polish.png`, `settings-appearance-polish.png`,
  `settings-backup-polish.png` and `settings-diagnostics-polish.png`.
  In the same window, search for the maximum cache size with the cache
  on and off. Check the target control and its accessible name. A query
  with no matches must disable the page reset command. Clear the search
  with Escape and the button. Verify that Appearance opens with no
  unsaved changes. Constrain the width of the backup action row and check
  that the three buttons wrap without overlapping. The empty
  state is captured in `settings-no-matches-polish.png`.
- The conflict prompt keeps its choices in view. It is shown for two
  versions of a picture under long names (each card then has a thumbnail,
  which leaves its path less width and more lines) in a window 620 units
  tall, which is less than the prompt would take. The choices and "Do this
  for all remaining conflicts" must lie above the dialog's buttons, and the
  dialog within the window; `conflict-short-polish.png` is a picture of it.
  A dialog cuts off what does not fit, from its end, and the check box is
  the last thing in this one. The prompt is also held there to the rules of
  `dialog-visibility`, which go by where the content is cut off and not by
  where the buttons begin. The check runs with three choices, again with
  all five once More rules… is pressed (`conflict-short-expanded-polish.png`),
  and again after the prompt is set up anew and reused, as a transfer reuses
  it; hiding the rules leaves no hidden rule chosen.
- The conflict prompt offers five choices, with Skip selected. The fourth,
  "Replace if the copied file is newer", is chosen and confirmed, and the
  rule is then sent through the real file service for two files: the one
  whose existing copy is older is replaced, the one whose existing copy is
  newer is kept (part of the `conflict-comparison-dialog` scenario).
- Two folders that both hold `cover.txt` are unpacked through the window's own
  question and the real file service (the `unpack-folders` scenario): the
  question opens with three answers, the first selected, each with its name
  for a screen reader; pressing Unpack gives `Album 1 - cover.txt` and
  `Album 2 - cover.txt` beside the other file, and the folders go. Undo puts
  every file back into its folder under its own name, and Redo unpacks again.
  The run captures `unpack-question.png`.
- The conflict dialog's cards show a thumbnail for a picture and none for a
  text file, and "Make the sidebar wider" and "narrower" move the sidebar by
  one step.
- Advanced Rename renders its Before/After columns aligned with their headers,
  disables Rename while the new names conflict, and preserves extensions. The
  run captures `workspace-polish.png`, `conflict-polish.png`, and
  `rename-polish.png` alongside the JSON report. The plugins-on run also
  captures the connected FTP/SFTP manager as `remote-manager-polish.png`.

## Startup failure checks

Run `npm run check:packages -- -TestCommands` after building all three packages.
It opens the extracted app, exercises file commands and starts another
copy without the service. Windows UI Automation checks for repair advice,
a keyboard-accessible close button and an expandable error code. Use a
temporary directory outside the checkout to avoid service discovery.

For manual checks, use a disposable profile and a copy of the Release payload outside any
checkout. Leave the original payload and your installation intact.

1. In the test copy, omit `simplefile-service.exe`. Clear the service
   override for the test process. Confirm that no ancestor contains a
   service [that the app could discover](ARCHITECTURE.md). Launch the
   copy with `--no-plugins` and check for the missing service message.
2. Expand **Technical details**. Check the build version, startup step
   and error code. Paths, pipe names and service output should be absent.
   Choose **Close window** and confirm that the process exits.
3. In a fresh test profile, set `SIMPLEFILE_SERVICE_PATH` for that process
   to the service from a previous trusted beta. The app must reject the
   mismatch and offer repair instructions. Expect an IPC handshake error
   in **Technical details**.
4. Start an intact, matching copy with its own profile and verify that
   navigation and a small copy work.

## Manual folder merge checks

Use disposable folders. Exercise the same [merge rules](../TRANSFER_TUNING.md#when-the-destination-exists)
with copy and paste, drag and drop, and the commands for the other pane.

1. Copy a populated folder into an empty one of the same name. The merge
   should proceed without prompting. Undo should leave the empty folder.
2. Add a destination-only file and a nested name conflict. Try **Skip**,
   **Replace** and **Keep both** on fresh copies. Compare the contents,
   including a case with identical sizes and dates but different bytes.
3. After copying a subfolder, create an unrelated file inside it. Undo
   and redo the merge. The unrelated file should survive both actions.
4. Move a tree containing empty subfolders into an existing tree. Undo and
   redo the move, checking the source paths and destination-only files.

## Video thumbnails on a real PC

The automated runs cannot prove hardware decoding: the test machines have no graphics card, and
the smoke's videos are uncompressed, which no graphics card decodes. Check by hand on a PC with a
graphics card, after a change to `crates/sumafile-video` or to how video thumbnails are asked for.

1. In Settings, Storage & Cache, choose a new, empty folder as the thumbnail cache location.
   Thumbnails already cached are not decoded again, so they would not be counted.
2. Browse a folder with a 4K H.264 file, an HEVC or AV1 file if the codec pack is installed, a
   phone video shot upright, and a folder of a few hundred videos. Thumbnails appear and are
   upright. Look at the bottom edge of a 1080p video's thumbnail: there is no stray line of green
   or grey. A video with non-square pixels (a DVD rip, old DV footage) has its real shape.
3. Open Settings, Storage & Cache. Under **Use the graphics card for video thumbnails** the first
   line counts those thumbnails as decoded by the graphics card. After browsing an old AVI or WMV
   file, the second line reads "the graphics card has no decoder for that video's format", not
   "hardware decoding failed".
4. Turn the switch off, choose another empty cache folder and browse the same folders. Thumbnails
   still appear, and Settings counts processor decodes, with the reason "the graphics card is
   turned off above".
5. Restart SumaFile and open the folder again: the thumbnails come from the disk cache at once, and
   the counts stay at zero.

If the phone video shows on its side, the turn direction in `rules::Turn::from_degrees`
(`crates/sumafile-video/src/rules.rs`) is the wrong way round.

## Refresh the transfer guide's pictures

Every picture in [the transfer guide](../TRANSFER_GUIDE.md) is taken by the UI
smoke. A scenario that already shows a transfer screen takes the guide's
picture of it there (`SmokeGuideShotAsync`), and the `transfer-guide` scenario
opens the screens no other scenario has: the main window with a folder in each
pane, Settings on its Behavior page, the transfer options dialog (as it opens,
with Advanced open, with Engine tuning open, in Custom mode, and for one
task), the question about a saved scan and the older failed-files dialog.
That dialog is retained for the guide's upgrade illustration. New copy
and move failures appear in the Transfers window. The scenario closes
each dialog with Cancel and checks that the saved transfer defaults are as
they were.

A picture is written to the run folder as `guide-<name>.png`, laid over an
opaque colour so that it reads on a dark page, and the run fails when the
upper or the lower third of a picture has nothing drawn in it. A section
that is longer than its dialog shows at once (Advanced, Engine tuning) is
scrolled through and taken a screenful at a time: rendered in one piece,
what is far out of view comes out empty. A passing run
copies `guide-*.png` to `test-results/ui-smoke/last-passed/` with the polish
screenshots, and prints their names and sizes. CI keeps them in the
`sumafile-winui-runtime` artifact, under `last-passed/` and `plugins-passed/`.

To take new pictures and bring them into the guide, on Windows, in one
command (`npm run guide:screenshots` is the same):

```powershell
pwsh scripts/update-transfer-guide-screenshots.ps1 -Smoke
```

`-Smoke` runs the smoke first, as `scripts/smoke-winui-ui.ps1 -Counts 10000
-NoPlugins`, in a process of its own; add `-SkipBuild` to use the build that
is there. When the smoke fails, nothing is changed. The script then copies
each picture the guide shows to `docs/assets/screenshots/transfer-guide/`,
removes the pictures the guide no longer shows, and changes nothing when a
picture is missing.

To have a CI run put its pictures into a pull request, start the run by
hand (Actions, **CI**, **Run workflow**, the branch) with "Open a pull
request with new pictures for the transfer guide" chosen. When its smoke has
passed, the run opens a pull request into that branch with the pictures that
changed; [CI maintenance](CI_MAINTENANCE.md#options-of-a-run-started-by-hand)
says what the job does and what it needs. Nothing has to be downloaded, and
GitHub shows each old picture beside the new one.

To bring the pictures of a CI run in by hand instead:

1. Download the `sumafile-winui-runtime` artifact of a successful **WinUI
   host** job and unpack it.

2. Run the script without `-Smoke`, with the artifact's `last-passed` folder
   as `-From`. Without `-From` it takes the pictures of the last smoke that
   passed on this PC.

   ```powershell
   pwsh scripts/update-transfer-guide-screenshots.ps1 -From <unpacked>\last-passed
   ```

Review each picture at full size. Check the visible text, private paths,
earlier notifications and whether a transfer has actually started.
The automated check can detect blank pictures but cannot judge the contents.

For a manual update, edit the one paragraph between the two
`guide-picture-sources` comments in the guide. Identify any pictures
retained from another run. When the CI job refreshes the whole set,
it replaces that paragraph with the new run and commit.

The [guide tests](../../scripts/tests/transfer-guide.test.mjs) check links,
settings and the set of pictures. The [refresh tests](../../scripts/tests/guide-pictures.test.mjs)
check which files and which part of the guide a refresh can change.

## Refresh the README screenshots

Run `npm run smoke:desktop` on Windows. From a passing run’s `reports`
folder, use `Desktop` for paired folders and Home, `Sync` for the review
and results windows, and `Professional` for folder filters, transfer
destinations, file inspection, help and settings review. Check each
image at full size for private details, especially the sidebar, paths
and window title. Use generated sample data. Copy the chosen PNGs to
`docs/assets/screenshots/` and update the [README](../../README.md) and
[user guide](../USER_GUIDE.md) together.

The `sumafile-winui-runtime` CI artifact provides additional screenshots
from the full UI smoke. In a successful **WinUI host** job, `last-passed/`
holds the plugins-off run’s `workspace-polish.png`, `conflict-polish.png`
and `rename-polish.png`. Use `plugins-passed/` for the bundled plugins and
the Hello fixture. The corresponding report is `plugins-passed-report.json`.

## Measurements and evidence

Each run writes `report.json` with per-folder entry count, first painted-row
latency, final navigation/render time, realized containers, working set and
managed memory. A 30 ms dispatcher timer records p95 and maximum heartbeat
gaps throughout the run, including layout/view changes and cancellation.
Timing and memory are diagnostic values rather than machine-dependent CI
thresholds; rendering/selection/cancellation/container assertions are gates.
The harness also atomically updates `progress.json` before each major scenario,
including transfer options, concurrency, storage pressure and bulk copying.
If the host exceeds its process timeout, the script prints the last checkpoint;
both CI workflows retain it even when a final report could not be written.

The `video-thumbnails` scenario makes thumbnails of 24 small videos the script writes itself
(uncompressed, so they need no codec). It makes each through the file service's video process
with a fresh cache (`coldMs`), then again from the cache (`warmMs`). Every video must get a
thumbnail, each must be decoded exactly once, the thumbnail cache folder must hold a file for each
(`thumbnailsOnDisk`), and none may be counted as decoded by the graphics card; those are gates.
The times are for reading. The script builds the video program optimised, as it ships, and points
the service at it with `SUMAFILE_VIDEO_HELPER`.
The app and the file service are debug builds here, so the cold time is longer than in a release.

The `thumbnails` scenario opens a folder of 96 camera-like photos (1600x1200
JPEGs; every other one a portrait stored on its side with Exif orientation 6,
two of three with the 160x120 preview cameras embed) in the tiles view with a
fresh thumbnail cache. It reports the time until every visible row has its
thumbnail (`viewportMs`), then loads the remaining thumbnails one at a time
cold (`coldMs`, decoded by the service and written to its disk cache) and all of
them again warm (`warmMs`, served from that cache with the in-app cache
dropped), with per-thumbnail averages. Every photo must get a thumbnail and
every portrait must come out taller than wide; those are gates, the times are
diagnostic.

First-row latency is measured from navigation until layout produces a
container for the first row. Final navigation/render time includes a 200 ms
settling interval. Working set is a process snapshot, not a peak measurement.
Of the managed memory figures, compare `liveManagedBytes` (the heap after a
full collection) and `allocatedBytes` (allocated process-wide from navigating
until the listing settled) between runs. `managedBytes` is the heap at that
moment, garbage included, and moves by megabytes with where the collector is
in its cycle.
Heartbeat gaps measure dispatcher scheduling delays, not display frame times.
Use the same machine, configuration and fixture size for before/after results.

`-Baseline` records the large-folder and navigation scenarios without the
virtualization assertion; it skips every scenario after them and is for
comparing an older implementation, not for acceptance or CI.

Pull-request CI (the **WinUI host** job) compiles the entire application/XAML,
verifies production artifact hashing, and runs the 10,000-entry scenarios
twice: first in plugins-on mode with the Hello fixture, then in plugins-off
mode. Between the two it runs `npm run check:winui-startup-budget`, which
reads the startup timings of the plugins-on run, and copies that run's report
and screenshots to `plugins-passed-report.json` and `plugins-passed/`. The job
uploads the reports and screenshots as the `sumafile-winui-runtime` artifact,
also when a step failed. The installer workflow runs the plain mode with
10,000 and 100,000 entries and uploads its reports alongside installer
evidence. It runs daily, on manual dispatch, and in CI for Dependabot and
maintenance pull requests. Both run on GitHub-hosted `windows-2025` runners.

## Other gates

A release build compiles the Rust file service before running the C# tests.
It sets `SIMPLEFILE_SERVICE_PATH` to the executable Cargo reported for this
build, then restores the previous value. The same executable goes into the
payload. An older Debug or Release service can have a different IPC method
count even when both builds have the same version number.

For a standalone `npm run check:winui`, first run
`cargo build --locked -p simplefile-service`, `scripts/build-fixture-plugin.ps1`
and `npm run build:plugins`. If you set `SIMPLEFILE_SERVICE_PATH` yourself,
check that it points to the freshly built service.

`npm run build:winui` compiles the application and XAML.
`npm run check:winui-release-hash` loads only the production hash function from
the packaging script and checks known SHA-256 vectors, concurrent readers,
paths with spaces and missing-artifact failure. It does not build installers.
Run the packaged startup, file operation, MSI, NSIS and upgrade checks in
[the release runbook](../../.github/RELEASE.md) when changing those features.
