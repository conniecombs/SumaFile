# SumaFile reference

[Project overview](../README.md) · [Installation](../README.md#install) ·
[Public Beta walkthroughs](USER_GUIDE.md) · [Troubleshooting](SUPPORT.md)

Use this reference to look up a command, setting, file location or build step.
The [user guide](USER_GUIDE.md) walks through the same tools with sample files.

| Area | Topics |
| --- | --- |
| Workspace | [Navigation](#navigation-and-layout) · [Columns and thumbnails](#views-columns-and-thumbnails) · [Shortcuts](#keyboard-shortcuts) |
| File management | [Transfers](#file-operations-and-transfers) · [Sync and workflows](#sync-disk-space-and-workflows) · [Archives](#archives) |
| Find and inspect | [Search](#search-and-smart-folders) · [Previews](#preview-and-inspection) · [Organization](#organization) |
| Integration | [Git](#git-and-developer-tools) · [FTP, FTPS and SFTP](#ftpsftp-manager) · [Plugins](#plugins) |
| Configuration | [Settings and data](#settings-and-data-locations) · [Limitations](#known-limitations) |
| Development | [Local overrides](#run-locally) · [Commands](#commands) · [Architecture](#architecture-and-project-layout) · [Tests](#testing-and-verification) · [Releases](#releasing) |

## Features

### Navigation and Layout

- Link two panes at their current folders. Navigate matching subfolders
  together and see inline differences based on listing metadata.
- Select an arrow on the path bar to filter and open a subfolder.
  Press Enter to open it here, Ctrl+Enter for a new tab or Shift+Enter
  for the other pane.
- Right-click a tab and choose **Customize tab** to give it a name and
  color, or lock its folder. Browsing away from a locked folder opens an
  independent tab. Use **Find open tab** (Ctrl+Alt+T) to search both panes
  by folder, name, pane, color, or pinned and locked state.
- Switching tabs or going Back or Forward remembers the top row and
  selections of up to 512 items in this window. A missing or changed item
  cancels the whole selection. Up reveals the folder you just left.
- Pin a tab or open it in an independent window. A tab moves only after
  the new window confirms it has opened the folder.
- A native **Windows context menu** for file associations and shell extensions
- On-demand file rows, recently visited folder caching and thumbnail
  prefetch that yields to the visible rows
- Dual-pane browsing with independent pane history, tabs, sort, view and
  selection
- Pane-local tabs with history, close, switch, direct tab shortcuts, and
  Reopen closed tab from the command palette. Drag a tab to reorder it,
  middle-click a tab to close it, and middle-click a folder, a breadcrumb or
  a sidebar entry to open it in a new tab
- Files dropped onto a folder's row, a tab, a breadcrumb or a sidebar entry
  go into that folder
- Back and forward with the mouse's side buttons
- Open in other pane on a folder's menu
- Breadcrumbs and a single omnibar for paths, commands, search, and filtering,
  with folder and command suggestions as you type
- Quick Access, drives with labels and network-share status, bookmarks, recent
  locations, smart folders, and folder tree sections
- [Folder filters](USER_GUIDE.md#filter-the-current-folder) with live
  counts and masks, exclusions and sizes such as `*.jpg;!draft*;size:>=2MiB`.
  Press **Ctrl+Enter** in Filter mode to save one for other folders.
- Search result banners with **Return to folder**
- Marquee selection that scrolls the list at the pane's edges and with the
  wheel and can start on the empty part of a row, multi-selection, type-ahead
  selection and live directory refresh. An item renamed elsewhere stays
  selected. If the open folder disappears, the pane moves to its parent.
- Recycle Bin as a browsable location with restore, permanent delete, and empty
  actions
- Status bar with the item count and the selection's count and size, shown
  beside the folder address
- Use **Profiles** to start from Standard, Developer, Photos, Transfer or
  Minimal. Save your own combination of panes, tabs, views, columns,
  sorting and window controls.

### Views, Columns and Thumbnails

- Details, list, tiles, and content views, with a per-pane view style, icon
  size, sort column, and sort direction
- A view can be remembered everywhere, for one folder, or for a folder and its
  subfolders ("Remember this view for" in the view menu), and applied to both
  panes at once
- Details can show Name, Size, Items, Modified, Created, Accessed, Attributes,
  Availability, Type, Ext, Status, Link, Path, Parent, Labels, Rating, Note,
  Dimensions, Duration, Date taken, Camera, Pages and Names.
  **Names** shows how many names point to the file. The Link
  column identifies junctions, symbolic links, broken links and mounted
  drives. A badge marks links. **Attributes** uses Explorer’s letters.
- Right-click a column header or right-click empty space in Details and open
  **Columns**. Toggle **Size**, **Modified** and **Type** directly. The other
  columns are under **File details**, **Paths and status**, **Ratings and notes**
  and **Media and documents**. Fields you define in **Columns and highlights**
  appear under **Custom columns**. Each pane remembers its own layout.
- On a header, **Move column** shifts that column left or right. **Size to fit**
  fits just that column or all visible columns to their contents.
- Some values require a separate read, including image dimensions, media
  duration, photo dates and camera models, PDF page counts, folder sizes
  and item counts. Click an ellipsis to calculate one value.
- Use **Read as rows appear** in a column’s header menu to calculate values
  automatically. Folder size waits by default. The folder sizes setting
  enables automatic reads.
  "Calculate … for this folder" reads a column for the whole folder, with
  progress in the status line and "Stop calculating". Sorting by an automatic
  column works through every eligible row in a local folder, including rows
  outside the visible pages. Stopping keeps the values already calculated.
- SumaFile caches values between sessions using file size and modification
  time to decide when to read them again.
- SumaFile generates JPEG, PNG, GIF, WebP and BMP thumbnails, respects
  orientation tags and uses embedded camera previews when large enough.
  Videos show a frame. Windows supplies PDF and Office thumbnails.
  Manage the thumbnail cache in **Settings → Storage & cache**.
- Video thumbnails use hardware decoding when Windows has a compatible
  decoder. **Settings → Storage & cache** controls this feature and shows
  separate counts for GPU and CPU decoding.
- Built-in decoders provide previews for Photoshop (PSD, PSB), OpenEXR,
  Radiance HDR, JPEG XL, TIFF, SVG, DDS, Targa, QOI, PNM, Krita and
  OpenRaster. SumaFile can display embedded previews in RAW files such as
  DNG, NEF, CR2, CR3, ARW, RAF, RW2 and PEF. Separate processes isolate
  image and video decoding. HEIC and AVIF use the codecs available in Windows.
- Keep-folders-on-top sorting, and settings-controlled visibility of hidden
  and system files

### File Operations and Transfers

- A restart queue for local copies and moves. Open **Unfinished transfers**
  to review saved paths, continue a job or remove it from the queue.
- **Transfers → Details → Review results** shows the outcomes of a copy,
  move or sync. Search paths, review retries and save JSON reports.
  Use **Retry failed files** for eligible failures. An uncertain result
  does not lock the destination. [Check what arrived](USER_GUIDE.md#check-what-arrived).
- A speed graph, drive activity and searchable **Operation history**
- Undo and Redo checks for changes to affected files and newly created folders
- Create file and folder
- Rename and Advanced Rename
- Copy, cut, paste, drag, drop, copy to other pane, and move to other pane
- **Paste as file** saves a screenshot as a PNG, a set of file paths as a
  list, or text with your choice of encoding and line endings. Preview it
  first and choose a new name. Existing files stay in place.
- **Export file list** saves selected rows or the full filtered view in
  listing order. Choose CSV, TSV, JSON or printable HTML. Adjust the columns,
  include your calculated fields or copy the table for a spreadsheet.
- After copying, paste a hard link, symbolic link or junction. You can
  also use **New → Link**. Use **Undo** to remove the new link or
  **Go to link target** to follow it. Symbolic links may require Developer Mode.
- **Transfers** shows bytes, totals, rate, estimated time remaining, options
  and Cancel for each task. Expand **Details** to see the files in progress
  grouped by source folder.
- Copying or moving a folder into a same-name folder merges their contents automatically,
  including nested folders. A file at the same relative path prompts for Replace, Skip,
  or Keep both. Each answer applies to that conflict unless you select **Do this for all remaining conflicts**.
- When you repeat a folder copy, SumaFile compares the two listings and
  skips prompts for unchanged files. This reduces the work needed on a
  mounted cloud drive or NAS.
- **Compare with other pane…** groups missing, different, matching and
  blocked items by size and modification time. Inspect selected roots,
  check available space for each copy option, or save a JSON report with
  totals and up to 100 example paths per group. Use **Sync folders** in
  content mode when you need to check the file bytes.
- Retry and Continue can skip folders completed on the previous pass.
  A manual repeat asks first and defaults to reading everything again.
- Undo for a folder merge removes the additions made by that transfer and preserves existing
  destination folders and files. Undoing a merged move returns its files to their source paths.
- Overwrite comparisons show incoming/existing paths, sizes, modification
  dates, and a preview of the Keep both filename
- The default transfer policy writes to a hidden file beside the destination
  and renames it when complete. Verified copies and moves flush the file
  before that rename. For ordinary copies, **Flush to disk before finishing
  each file** is off by default. Read the [integrity rules](INTEGRITY_RULES.md)
  for the consequences of power loss or an unplugged drive.
- Four transfer modes (Automatic, Conservative, Maximum throughput, Custom),
  a bandwidth limit, checksum verification, and automatic retries of files that
  fail, under **Settings → Transfers**
- Recycle Bin delete and permanent delete
- Undo/redo for create, rename, copy, move, and Recycle Bin delete flows
- Clipboard history for recent copy/cut sets
- Operation journal written to `%LOCALAPPDATA%\SumaFile\operations.jsonl`

The [illustrated transfer guide](TRANSFER_GUIDE.md) walks through copies, moves and conflict choices.
The [transfer reference](TRANSFER_TUNING.md) covers automatic modes,
failed or cancelled transfers and recovery. FTP, FTPS and
SFTP transfers run in the FTP/SFTP plugin with the plugin's own settings.

### Sync, disk space and workflows

- **Sync folders** offers a one-time comparison and saved pairs. Mirror in
  either direction or use two-way sync. Check copies, replacements, deletions
  and conflicts in a searchable preview. Review **Same size, other time**
  on a first run. The default leaves these files alone.
- Choose **Contents (SHA-256)** to detect edits even when size and date
  match. Compare the two files in a conflict, keep both versions or pick
  one. Export the review as JSON outside the folders being compared.
- Review versions from a sync on the pair or in **Operation history**.
  [The workflow guide](WORKFLOWS.md) covers filters, recovery and drives
  that sometimes appear empty. Sync always starts manually.
- Choose **Edit rating and note** or **Edit labels** to organize files
  without changing their contents. The star by Labels opens a searchable
  library. Filter by rating and label, collect the matches, export their
  notes or reveal a file in its folder.
- **Disk space map** shows what occupies a folder. Drill into its largest
  subfolders or reveal a file.
- **Custom commands and workflows** combines file filters, copies, moves,
  renames, folder creation, clipboard text and local executables. Preview
  paths and program arguments before running a saved command.

### Preview and Inspection

| Kind | Support |
| --- | --- |
| Images | PNG, JPG/JPEG, GIF, SVG, WebP, BMP, ICO, TIFF |
| PDF | Path-backed PDF preview and metadata |
| Video | MP4, WebM, AVI, MOV, MKV, FLV, WMV, MPEG, OGV |
| Audio | MP3, WAV, FLAC, OGG, AAC, WMA, M4A, AIFF |
| Text and code | Plain text, source files, scripts, config, logs |
| Markdown | Raw text or rendered Markdown with GitHub-flavored tables and task lists |
| Data text | Rendered HTML, JSON/JSONL, CSV/TSV, XML/XAML, YAML, TOML, AsciiDoc, and reStructuredText views |
| Fonts | TTF, OTF, WOFF, WOFF2 |
| Other files | Shell icon and basic metadata fallback |

The following tools are available from the file list and the preview pane.

- Preview pane with Open, Open With, Reveal in folder, Compare, and Checksum
  actions
- Pin preview open, or let unpinned preview collapse when empty or panes are
  cramped. Change this behavior in **Settings → Behavior**.
- In **Quick Look**, press Left or Right to step through files, zoom images
  with + and −, or switch between Markdown source and rendered text.
- Properties dialog grouped into General, Attributes, and the file's metadata,
  with values you can select and copy
- A folder's Properties counts its files, folders and total size through every
  subfolder as soon as it opens. Use the same button to stop or restart the count.
- Compare folder metrics for two or more selected folders, shown as a table
- Image dimensions and EXIF where available
- Office/PDF/media metadata where available
- MD5, SHA-1, and SHA-256 checksums
- **Split or join files** creates numbered parts and a `.sfparts.json`
  manifest. Verify the parts separately or reassemble a file with
  per-part and whole-file SHA-256 checks.
- **Export file list** saves selected rows or the filtered view as CSV,
  TSV, JSON or HTML with a choice of columns. **Paste as file** writes
  clipboard text, a bitmap or a list of file paths to a new file.
- **Copy or move to** (Ctrl+Alt+D) opens a searchable list of other tabs,
  bookmarks, recent folders and drives. Browse or paste a full folder path.
  Choose up to 16 separate destinations for copies or one for a move. Check
  space before starting. Copies to the same volume share one free-space
  estimate. Each copy uses the normal queue, conflict choices and Undo.
  The queue checks the selected folder again before each pass, including
  Retry and jobs recovered after a restart. Use **Saved lists** to name
  groups of destinations and reuse them for future copies.
- **View file as text or hex** (Ctrl+Alt+I) opens a read-only window for
  a regular file. Use Ctrl+G to jump to a decimal or hex offset, enter a
  percentage, or type `L42` for line 42. Search for exact text or bytes,
  or follow the end of a growing log.
  The viewer reads blocks and allows the file to be written or rotated.
- Text diff for two small UTF-8 files
- Binary comparison with hex/ASCII rows for images, executables, oversized text,
  invalid UTF-8, or other binary content
- A persisted Rendered toggle for Markdown and data files

### Search and Smart Folders

- **Find files** (Ctrl+Alt+F) scans the current folder and its subfolders.
  Combine names, exclusion masks, matching text, size and date filters. Select
  a result to read the first match with its line number. **View match** opens
  the viewer at that text. If a SHA-256 check detects an edit since the
  search, the viewer opens the current file without a stale highlight.
  Choose **Adjust search** to revise the criteria or **Save as smart folder**
  to run them again.
- Choose Wildcards for multiple masks such as `*.txt; *.log`, or choose
  Regular expression. Exclude `build/` to prune folders of that name or
  `**/logs/*.old` to skip matching files under any logs folder. The default
  content search reads UTF-8 and BOM-marked UTF-16 files under 2 MB.
  With a content filter active, a matching filename alone is insufficient.
  **Search line by line** handles logs up to 256 MiB and skips files with
  a line longer than 2 MiB. Check the [coverage notes](USER_GUIDE.md#investigate-a-log)
  before drawing conclusions from missing results.
- **Search everywhere** combines Windows Search with an optional local
  filename catalog. Filter by type, extension, size and modification date.
- Folder searches report incomplete coverage, including skipped content
  and inaccessible folders.
- Filter the active pane as you type in the omnibar’s Filter mode
- Recursive filename search
- Optional content search in the omnibar’s Search mode
- Filters for size, date, depth, and hidden-file inclusion
- Batched, cancellable search results for large trees
- Folders that Windows has indexed can be answered from the Windows Search
  index instead of a walk of the folder
- Smart folders saved from reusable search criteria

### Archives

| Format | Extension(s) | Support |
| --- | --- | --- |
| ZIP | `.zip` | Built in |
| TAR | `.tar` | Built in |
| TAR.GZ | `.tar.gz`, `.tgz` | Built in |
| RAR | `.rar` | Built-in list/extract only |
| 7-Zip | `.7z` | 7-Zip plugin (`com.sumafile.sevenzip`), selected by default in setup |

Archive commands support browsing, extraction to the current folder or a
chosen destination, and packing selected items. Unpack one or more folders
in place with a single undo step and a prompt for name collisions. RAR
support covers browsing and extraction only.

Extraction validates final output paths before writing. TAR extraction skips
links and special entries that could escape the destination.

### Organization

- Labels for files and folders, shown under Labels in the sidebar
- Bookmarks and recent locations
- Smart folders
- [Duplicate checker and disk cleanup](USER_GUIDE.md#review-duplicate-copies)
  with a fresh content check before removal and protection for alternate
  streams and user extended attributes on Windows
- [Saved selections](USER_GUIDE.md#review-a-photo-shoot) with a preview
  in the current folder. Find a saved rule by name in the command palette.
- Advanced Rename with live preview and collision checks
- Rename preview shows full Before/After names, highlights changes, and labels
  each target Ready, Unchanged, or Conflict

### Git and Developer Tools

- Git integration comes from the Git plugin (`com.sumafile.git`), which needs Git
  for Windows with `git.exe` on `PATH`
- Developer column preset with a Status column of Git status labels
- The dockable Git workbench shows the current branch, upstream, changed
  paths and a resizable diff. Stage, unstage, discard or commit changes.
  Fetch, pull and push appear in **Transfers** with a Cancel button.
- Turn off Git in **Settings → Plugins → Git** to hide Git panels and stop
  status queries. Commands stay listed and explain that Git is disabled.
- Stage, commit, fetch, pull and push run your Git hooks and filters.
  The read-only Status column, workbench status and diff preview skip them.
- Open terminal here with ``Ctrl+` ``
- Elevated PowerShell launch
- Open With menu and chooser
- Pinned and recent Open With apps per extension
- Command palette with searchable app commands

### FTP/SFTP Manager

The **Remote** plugin (`com.sumafile.remote`) adds FTP, FTPS and SFTP.
It provides the FTP/SFTP manager, the Connections sidebar section and a
page under **Settings → Plugins**. Choose Remote during setup to use these
tools. The portable ZIP includes it by default.

- **Open FTP/SFTP in a pane** places a saved connection beside a local
  folder. Filter, sort and manage files, upload, download or drag between
  the panes. You can sign in for just the current session.
- Saved FTP, FTPS, and SFTP profiles
- Password, anonymous, SSH agent, and private-key authentication modes
- Optional Windows Credential Manager storage for passwords and passphrases
- Profile test before save
- Remote folder browsing with create folder, upload, download, rename, delete,
  refresh, and disconnect actions
- In local and remote lists, double-click or press Enter to open a folder.
  Both support typed paths, Name, Size and Modified columns, context menus,
  Backspace, F5, F2 and Delete. Drag between lists or from Explorer to
  the remote list. Adjust the splitters to resize panels.
- Recursive folder uploads and downloads, including empty folders
- Transfers stream with byte progress, item results and retries for
  incomplete selections. Temporary files and replacement backups preserve
  existing files during transfer. Cancel a transfer in **Transfers**.
- Report, skip, replace or keep both when files conflict. Folders merge.
  Downloads check for local edits before replacement and can recycle the
  previous version on fixed drives with a working Recycle Bin. For shares
  and drives without a bin, choose **Keep both** to preserve the old file.
- Multi-file downloads share the initial directory lookup where possible.
  After an uncertain upload rename, SumaFile checks the content of the
  apparent result before removing the server backup.
- Reconnect to the same profile to retry. Incomplete files restart
  from the beginning. If a rename result is unknown, check the server
  and local folder before starting a new transfer.
- Symbolic links are reported as unsupported during folder transfers
- Plain FTP requires an explicit insecure-connection acknowledgement and is
  marked Insecure in the manager and under Connections in the sidebar
- Remote transfer settings (bandwidth limit, up-to-date check, direct writes,
  pre-allocation, flushing, recycling and retries) are the plugin's settings, under
  Settings → Plugins → FTP/SFTP connections and in the manager's Transfer
  options dialog

By default, the plugin stores profiles in
`<install folder>\plugins-data\com.sumafile.remote\remote-profiles.db`.

On first use after upgrading from 1.0.4, the plugin reads profiles from
the earlier service’s `metadata.db` without modifying it. Passwords and
passphrases stay in Windows Credential Manager under `SumaFile.Remote.`
targets. Remote sessions end when the plugin backend exits.

A new SFTP server's key is shown for approval ("Trust this server?"), and a
changed key is refused until you replace the trusted one.

## Keyboard Shortcuts

Press **F1** or **Ctrl+/** for the current bindings. Use **Settings → Shortcuts**
to record or reassign keys. The [user guide](USER_GUIDE.md#move-settings-between-profiles)
covers conflicts, selective settings import and restoring changes.

| Shortcut | Action |
| --- | --- |
| `Ctrl+L` / `Alt+D` | Focus path bar |
| `Enter` | Open selected item |
| `Ctrl+Enter` | Open folder in new tab |
| `Alt+Enter` | Properties |
| `Alt+Home` | Go home |
| `Alt+Up` | Parent folder |
| `Alt+Left` / `Alt+Right` | Back / forward |
| `Backspace` | Back (when a file list has focus) |
| `F5` | Refresh |
| `F6` | Open or close second pane |
| `Tab` | Switch active pane when a file list has focus and dual pane is open |
| `Alt+1` / `Alt+2` | Focus left / right pane |
| `Ctrl+Shift+Left` / `Ctrl+Shift+Right` | Focus left / right pane |
| `Ctrl+T` / `Ctrl+W` | New tab / close tab |
| `Ctrl+N` | New window |
| `Ctrl+Shift+L` | Link or unlink the two panes |
| `Ctrl+Alt+H` | Home dashboard |
| `Ctrl+Alt+W` | Custom commands and workflows |
| `Ctrl+Alt+F` | Find files by name and contents |
| `Ctrl+Shift+F` | Search everywhere |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / previous tab |
| `Ctrl+Alt+T` | Find open tab in either pane |
| `Ctrl+Shift+PageUp` / `Ctrl+Shift+PageDown` | Move the focused tab left / right |
| `Ctrl+1`–`Ctrl+9` | Jump to a tab. `9` selects the last tab. |
| `F2` | Rename |
| `Delete` / `Shift+Delete` | Recycle Bin delete / permanent delete |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | Copy / cut / paste |
| `Ctrl+Shift+C` | Copy path |
| `Ctrl+Shift+V` | Clipboard history |
| `Ctrl+Alt+V` | Paste as file |
| `Ctrl+Alt+E` | Export file list |
| `Ctrl+Alt+D` | Copy to one or more folders or move to one folder |
| `Ctrl+Alt+I` | View a file as text or hex |
| `Ctrl+A` | Select all |
| `Ctrl+Shift+A` | Select by rule |
| `Ctrl+I` | Invert the selection |
| `Ctrl+Shift+N` | New folder (New text document is in the New menu) |
| `Ctrl+Z` | Undo |
| `Ctrl+Y` / `Ctrl+Shift+Z` | Redo |
| `Ctrl+Alt+C` / `Ctrl+Alt+M` | Copy / move to other pane |
| `Space` | Quick Look (when a file list has focus) |
| `Alt+P` | Show or hide the preview pane |
| `Ctrl+H` | Show or hide hidden/system files |
| `Ctrl+B` | Bookmark current folder |
| `Ctrl+Mouse wheel` | Change icon size |
| `Ctrl+F` / `F3` | Focus the omnibar in Search mode |
| `Ctrl+Shift+P` | Command palette |
| ``Ctrl+` `` | Open terminal here |
| `Ctrl+,` | Settings |
| `Escape` | Close transient UI, clear filter, or clear selection |

## Settings and Data Locations

In **Settings**, type a control name or an option in **Search settings**.
Press `Enter` to focus the first match. If the search finds nothing,
choose **Clear search** or press `Escape` in the search box.

| Section | Controls |
| --- | --- |
| Appearance | Theme, view style, icon size, columns, hidden files, file sizes and date formats |
| Navigation | Start location, tabs, mouse actions, sidebar sections and recent history |
| Behavior | Recycle Bin prompt, sorting, folder sizes, previews and single-click opening |
| Transfers | [Transfer defaults](TRANSFER_GUIDE.md), including speed, verification, retries and advanced options |
| Storage & cache | Indexed locations, memory use, thumbnail cache, background downloads and video thumbnails |
| Shortcuts | Find, edit, reset, import or export keyboard shortcuts |
| Toolbar | Icons or icons and labels for Second pane and View, saved command order, separators and plugin pins |
| Context menus | Add, remove or reorder commands and submenus |
| Tools | Archive formats supported by the app and its plugins |
| Plugins | [Installed plugins](#plugins), marketplace, installation from a file, rescanning, approvals and plugin settings |
| Backup & reset | Export, review or import settings and undo the last import |
| Diagnostics | File service log level, diagnostic report, log folder and restart without plugins |
| Updates | Current version, update checks, installer or download page |
| About | Version, third-party notices and GitHub repository |

Startup can open Home, the last used workspace, or a custom path. Last-used
state persists panes, active pane, tabs, view mode, icon size, sort, and filter
context. Find named profiles under **View → Profiles** in the classic menu bar.
Applying a profile preserves the folders-on-top
setting and Git plugin settings.

The default profile stores settings, labels, layouts and remembered column values here.

```text
%APPDATA%\com.simplefile.desktop
```

No manual import is needed for normal SimpleFile-to-SumaFile use. SumaFile
keeps this path for compatibility with earlier SimpleFile builds and also falls
back to legacy `SimpleFile` / `SumaFile` app-data folders when an existing
metadata database is found there.

By default, SumaFile writes logs under `%LOCALAPPDATA%\SumaFile`.

```text
startup.log           failures while the window starts
service.log           what the file service printed to its error stream
operations.jsonl      one line per started, finished or failed file operation
startup-timing.log    how long each startup stage took
```

The local filename index, sync records and unfinished jobs live under
`search`, `sync` and `transfer-queue` in the same data directory as the logs.
See [where SumaFile stores your data](WORKFLOWS.md#where-the-new-data-lives).

See [Plugins](#plugins) for package and data locations and [Support](SUPPORT.md)
for help reading the logs.

## Plugins

Both [Windows installers](../README.md#plugins) let you choose plugins individually.
The portable ZIP includes the three defaults and offers Text Inspector,
File Mix and Intelligent Auto-Tagger through the offline marketplace.

| Plugin | ID | Setup default |
| --- | --- | --- |
| [7-Zip archives](#archives) | `com.sumafile.sevenzip` | Selected |
| [Remote connections](#ftpsftp-manager) | `com.sumafile.remote` | Selected |
| [Git integration](#git-and-developer-tools) | `com.sumafile.git` | Selected |
| Text Inspector | `com.sumafile.textinspector` | Optional |
| File Mix | `com.sumafile.filemix` | Optional |
| [Intelligent Auto-Tagger](#intelligent-auto-tagger) | `com.sumafile.intelligentautotagger` | Optional |

SumaFile checks a bundled plugin's folder and manifest against its local
`bundled.json` catalog. A matching bundled plugin can load without an
approval prompt. Disable it in **Settings → Plugins** or use the installer
to change the installed components. If you installed an optional plugin yourself,
your copy takes precedence over the setup copy.

**Settings → Plugins** shows each plugin's status and flags any that need
attention. Choose **Open** to inspect a plugin or change its settings.

The overview offers the following actions.

- **Plugin marketplace** browses the included offline catalog or a folder
  of packages you choose. Review and enable each optional plugin separately.
  **Text inspector** reports encoding and line endings. **File mix** shows
  the size and count of each file type. **Intelligent Auto-Tagger** suggests image labels.
- **Install from file…** installs a `.sfplugin` package (a zip of a plugin
  folder) into the plugins folder. A package that would replace a bundled
  plugin is refused.
- **Rescan** reads the plugins folder again, for example after you copied a
  plugin folder into it.
- **Open plugins folder** opens `<install folder>\plugins`.

Each plugin has a page with the following controls and details.

- Its publisher, version, state and signature state.
- An **Enabled** switch, or **Review…** while it waits for your approval.
- Its declared settings, and its own settings page if it has one. Settings save
  as soon as you change them. Settings search covers every plugin's declared
  settings and opens the page of the plugin that matches.
- **Remove** appears only on plugins you installed. It asks first, then deletes
  the plugin’s folder and approval. Settings and `plugins-data` remain
  until you uninstall SumaFile.

**Consent.** Plugins run with your permissions without a sandbox. The first
time SumaFile finds a plugin it did not ship, it asks **Enable plugin?** and
shows the plugin's name, publisher, version, signature state (`Signed · key <fingerprint>`, Unsigned or Invalid signature), the permissions it declares and
whether it runs a background process. **Keep disabled** leaves it off until you
choose **Review…**. SumaFile asks again when the plugin's `plugin.json`, its
signature state or its folder changes, and after you install it from a file or
remove it.

**Signatures.** `Signed · key <fingerprint>` means the files match the
signature made with that key. The plugin supplies the key in `plugin.json`,
so you still need to verify who published it. An extra file missing from
`signature.json` invalidates the signature. SumaFile checks signatures when
it scans the plugin folder at startup or on **Rescan**.

**Default plugin locations**

| Path under the installation folder | Contents |
| --- | --- |
| `marketplace\` | Offline packages for Text Inspector, File Mix and Intelligent Auto-Tagger |
| `plugins\<id>\` | Default plugins and packages you installed |
| `plugins\.sumafile-setup\<id>\` | Installer copies of Text Inspector, File Mix and Intelligent Auto-Tagger |
| `plugins-data\<id>\` | Plugin data, including Remote connection profiles |
| `plugin-approvals.json` | Your enable and disable decisions |
| `plugins.log` | Plugin errors and other log messages |

Back up your plugin data before [uninstalling](../README.md#settings-and-data-locations).
Saved remote credentials live separately in Windows Credential Manager.
The [project launcher](USER_GUIDE.md#run-from-this-project) redirects the
optional packages, data and logs to its own profile.

A plugin whose background process stops is listed as Stopped, and the status
center offers Restart. `plugins.log` has the details.

To write a plugin, start with the [plugin guide](PLUGINS.md) and the
[example plugin](https://github.com/conniecombs/sumafile-plugins/tree/main/templates/sumafile-plugin).

### Intelligent Auto-Tagger

1. Install **Intelligent Auto-Tagger** from **Settings → Plugins → Plugin marketplace**
   and review the requested access, or select it in Windows setup.
2. Run **Manage image tagging models** from the command palette to verify or switch packs,
   request a download from Hugging Face or unload the session. You can also use
   `scripts\Get-AutoTaggerModel.ps1` from the matching
   [sumafile-plugins checkout](development/README.md#build-the-plugins)
   to prepare a local SigLIP 2 Base pack. The recommended 224 pack takes about 412 MB
   including the tokenizer. The 384 pack uses about 414 MB and takes longer to process.
   The helper also accepts an existing pack through `-FromFolder`. Only an explicit download contacts Hugging Face. Photo inference runs locally.
   CPU is the default. DirectX is optional and can fall back to CPU.
3. In **Settings → Plugins → Intelligent Auto-Tagger**, set **SigLIP 2 folder** to the
   directory containing `model_quantized.onnx` and `tokenizer.json`. Choose your
   **Photo labels**. For example, `Pets=cat|dog, Beach, Sunset` maps two synonyms
   to **Pets**. Use **library** to score existing names or **both** to combine them. Create any missing names in **Manage labels**.
4. Select 1–32 local JPEG, PNG, BMP or single-page TIFF images and run **Suggest image labels**.
   By default you’ll see up to three suggestions per image, all unchecked.
   Scores rank matches and can be wrong. Only existing, unambiguous label names have checkboxes.
5. Select the suggestions you want and choose **Add checked**. The plugin adds labels
   to SumaFile's library and preserves the photos and prior labels. **Cancel** leaves
   everything as it was. **Undo** reverses the batch, and **Redo** restores it.

Choose **Review labels for this folder** for a whole folder. Subfolders require an
explicit setting. Review, skip or pause groups of 32. Cancel via Transfers and use
**Resume tagging this folder** to continue after a new confirmation. Navigation
invalidates approval. Changed files or settings may require starting over.

**Automatic tagging is off by default.** In Auto-Tagger 0.2.1 you can choose
how many labels to add per photo. Turn on **Enable automatic tagging commands**
in the plugin’s settings. Set **Maximum automatic labels per photo**, then run
**Auto-tag selected images** or **Auto-tag this folder** and confirm the scope.

| Maximum | Which labels qualify |
| --- | --- |
| **1** (default) | The winner must meet the minimum score and lead the runner-up by the configured amount. Ties are skipped. |
| **2–5** | Each label must meet the minimum score. The plugin picks the strongest qualifying matches up to your limit. The lead setting has no effect. |

The minimum score and lead both default to 10 thousandths (0.010). Try a small
selection first. Only existing label names qualify, and a winning label already on
the photo counts toward the limit. Rerunning the same match preserves earlier labels.
Use **Undo** once per changed group.

## Known Limitations

- [Switch from legacy 1.x](../README.md#switching-from-1x) manually. Once
  on the Public Beta, in-app installation requires a Setup installation
  and a newer 0.x release with trusted `latest-winui.json` metadata.
  Update MSI and portable copies by downloading the matching package.
- RAR archives can be listed and extracted, but RAR creation and in-place RAR
  rewrites are not supported.
- Folder sync operates on Windows paths, including mapped drives and shares.
  FTP, FTPS and SFTP pane sessions use the remote plugin's transfer settings.
- The local filename index covers the locations you add. Live updates are
  opt-in. Access restrictions and excluded paths affect completeness.
- Network folders read on-demand columns when you click a cell or choose
  **Calculate** from the column menu.
- A copy that failed in a version before 1.1.4 may have left
  `.sumafile-partial` files in its destination. Read
  [Deleting leftovers by hand](TRANSFER_TUNING.md#deleting-leftovers-by-hand)
  before deleting them.
- Edit Markdown task lists in the source file. Preview checkboxes are read-only.
- Windows reserves some shortcuts. Use **Settings → Shortcuts** to remap,
  import and export available bindings.
- F2 renames a single item in place. With several selected, it opens the
  rename dialog.

## Development

See the [build instructions](development/README.md#build-from-source) and
[how to run from a source backup](development/README.md#run-from-a-source-backup).

### Run Locally

```powershell
git clone https://github.com/conniecombs/SumaFile.git SumaFile
cd SumaFile
npm ci --ignore-scripts
npm run dev
```

`npm run dev` builds the Rust service, stages all six plugins and starts the WinUI app.
The [plugin build](development/README.md#build-the-plugins) uses the
[pinned Debug archive](../plugins.lock.json). To choose a service binary, set the override first.

```powershell
$env:SIMPLEFILE_SERVICE_PATH = "R:\path\to\simplefile-service.exe"
npm run dev:winui
```

Use these overrides for local development and isolated tests.

| Variable | Purpose |
| --- | --- |
| `SIMPLEFILE_SERVICE_PATH` | Use a specific `simplefile-service.exe` |
| `SIMPLEFILE_APP_DATA_DIR` | Redirect app data for fixtures or tests |
| `SIMPLEFILE_METADATA_DB` | Point settings/tags to a specific metadata database |
| Settings → Plugins → 7-Zip archives → 7-Zip executable override | Use a specific executable or a folder containing `7zz.exe`, `7z.exe` or `7za.exe` |
| `SUMAFILE_PLUGIN_ROOTS` | Semicolon-separated [plugin roots](PLUGINS.md) that replace `<install folder>\plugins` in development and tests |
| `SUMAFILE_PLUGIN_PACKAGE_ROOT` | Set a writable folder for optional packages while keeping bundled plugins with the app |
| `SUMAFILE_PLUGIN_DATA_ROOT`, `SUMAFILE_PLUGIN_APPROVALS_PATH`, `SUMAFILE_PLUGIN_LOG_PATH` | Redirect the plugin data folders, the approvals file and `plugins.log` (smokes) |
| `SIMPLEFILE_UPDATE_MANIFEST_PATH` | Test updater metadata from a local file |
| `SIMPLEFILE_UPDATE_MANIFEST_JSON` | Test updater metadata from inline JSON |

`SIMPLEFILE_7Z` is no longer read. While it is set and the override is empty,
the 7-Zip plugin's backend logs a one-time warning that names the setting.

### Commands

Run these from the repository root.

| Command | Purpose |
| --- | --- |
| `npm run dev`, `npm run dev:winui` | Build the service, stage the pinned plugins and run the WinUI app |
| `npm run build:plugins` | Verify and stage the Debug ZIP. Add `-- -Test` to test and compare the pinned sources. |
| `npm run build:plugins -- -Configuration Release` | Verify and stage the Release ZIP |
| `npm run build:plugins -- -Source ..\sumafile-plugins` | Build Debug from pinned Git sources locally. Add `-SdkSource .` to supply the SDK commit from this checkout. |
| `npm run plugins:verify` | Check Debug shipping files against the stage receipt |
| `npm run check:plugin-archives` | [Verify both pinned ZIPs and existing stages offline](development/README.md#verify-plugin-archives-offline). Add `-- --payload dist/winui/payload` to compare the Release plugin files. |
| `npm run plugins:review -- <version> <commit> [release-directory]` | Validate both candidate ZIPs, cache them and print [proposed lockfile JSON](development/PLUGIN_REPOSITORY_PLAN.md#review-a-plugin-set) |
| `npm run build:winui` | Stage the pinned plugins and build the WinUI solution in Debug |
| `npm run generate:ipc-bindings` | Regenerate the Rust and C# IPC bindings from `ipc/schema` |
| `npm run generate:open-with-policy` | Regenerate the Open With policy both sides share |
| `npm run check` | Verify the IPC schema, generated files, identity, updater, workflows, packaging, parity record and NuGet rules |
| `npm run test:maintenance` | Test maintenance and merge policy, releases, plugin packaging, signing and documentation |
| `npm run check:rust` | Rust format check, tests, and Clippy with warnings denied |
| `npm run check:winui` | The C# xUnit suite |
| `npm run check:security` | Audit Rust dependencies in both workspaces using `cargo-audit` |
| `npm run check:release` | `check`, `check:rust` and `check:security` together |
| `npm run check:winui-release-hash` | Verify production release artifact hashing |
| `npm run check:winui-startup-budget` | Check the startup timings the last run recorded against the startup budget |
| `npm run smoke:desktop` | Exercise the Public Beta workflows on a Windows desktop with private profiles and generated files |
| `npm run check:packages` | Verify the ZIP, both installer payloads and [updater files](development/UPDATER_RELEASE.md#recheck-a-local-package). Add `-- -RequireUpdaterSignature` for a signed release. Signed packages require the expected public key. Use `-- -TestLauncher` to open a disposable copy, or `-- -TestCommands` to check Home, search, split, sync and recovery instructions for a missing service. Requires PowerShell 7.2+ and 7-Zip |
| `npm run smoke:winui-ui` | Check rendering, large folders, layout, navigation, plugins and cancellation in the real app |
| `npm run validate:transfers -- --plan` | Preview the transfer validation plan without running it |
| `npm run smoke:winui` | Launch smoke for the built payload |
| `npm run smoke:winui-file-ops` | File operation smoke |
| `npm run smoke:winui-portable-relocation -- -WorkRoot $env:TEMP` | Check the portable ZIP, service and plugins before and after a folder move with PowerShell 7.2+ |
| `npm run smoke:winui-msi` | MSI extraction and launch smoke |
| `npm run smoke:winui-msi-lifecycle` | Install, launch, repair, upgrade, reject a downgrade, uninstall and reinstall a test MSI. Add `-- -InstallerOnly -FeatureProfile Matrix -KeepEvidence` for [four plugin selections without launching the desktop](development/MANAGED_UPDATE_PILOT.md#windows-installer-and-portable-release-checks) |
| `npm run smoke:winui-installer` | NSIS install, launch and uninstall smoke |
| `npm run check:historical-profile -- …` | [Verify a saved queue and history handoff](development/HISTORICAL_UPGRADES.md#portable-queue-and-history-handoff) using two pinned portable ZIPs |
| `npm run check:historical-upgrade -- …` | [Prepare or verify offline Windows Sandbox upgrade cases](development/HISTORICAL_UPGRADES.md) for local Setup and MSI pairs |
| `npm run check:historical-matrix -- …` | [Check all four installer pairs together](development/HISTORICAL_UPGRADES.md#check-the-complete-matrix) before launch or after collecting twelve results |
| `npm run smoke:winui-upgrade` | Previous release to local installer upgrade smoke |
| `npm run smoke:winui-upgrade-from-ref` | Upgrade smoke from a specific Git ref |
| `npm run release:prepare -- VERSION` | Preview a coordinated version change. Add `--write` to apply it. |
| `npm run release:build` | Build the release payload and installers (`npm run build` and `build:winui:release` are aliases) |
| `npm run release:local` | `check:release`, then `release:build` |
| `npm run pack:sdk`, `npm run pack:crates` | Pack the plugin SDK and the plugin crates as a dry run |
| `npm run sign:plugin` | Create a plugin signing key, sign a plugin, or verify one |
| `npm run maintenance:plan` | Preview GitHub protection rules and settings offline |
| `npm run maintenance:toolchains` | Read-only preview from official toolchain release feeds |

### Architecture and Project Layout

```text
SumaFile.exe                      WinUI 3 app and plugin host
  |      | named pipe, JSON-RPC
  |      v
  |    simplefile-service.exe     Rust file service
  |      | named pipe (archive formats a plugin provides)
  v      v
plugin backends                   Separate processes for 7-Zip, Remote and Git
```

- Each app process starts its own file service and ties it to itself with a
  Windows job object, so the service never outlives the app. Programs opened
  through the shell are not part of that job.
- SumaFile generates and checks the Rust and C# bindings against the IPC
  contract in `ipc/schema`.
- Plugins load into the app from the installation folder. A plugin's backend
  is its own process, started by the app when the plugin is activated.
- Windows packaging ships `SumaFile.exe`, `simplefile-service.exe`,
  `resources.pri`, the XBF files, the Windows App SDK files and the
  `plugins` and `marketplace` folders together.
- Some internal namespaces and the application data path retain the
  SimpleFile name for compatibility.

```text
SumaFile/
|-- src-winui/
|   |-- SimpleFile.App/         WinUI window, dialogs, preview, toolbar, panes
|   |-- SimpleFile.Core/        Workspace, navigation, transfers, menus, settings
|   |-- SimpleFile.Ipc/         Named-pipe client, wire models, generated bindings
|   |-- SimpleFile.PluginSdk/   The contract a plugin's UI is built against
|   |-- SimpleFile.PluginHost/  Plugin discovery, consent, loading, backends
|   `-- SimpleFile.Tests/       xUnit tests
|-- crates/
|   |-- simplefile-core/        Filesystem, archive, preview, metadata logic
|   |-- simplefile-ipc/         Protocol constants, framing, schema tests
|   |-- simplefile-service/     The file service process
|   |-- sumafile-transfer/      Transfer policy, staging, recovery, tuning
|   `-- sumafile-plugin/        Helper crate for plugin backends
|-- plugins.lock.json           Plugin and SDK revisions, plugin versions and archive pins
|-- ipc/schema/                 The app-to-service contract and the plugin protocol
|-- packaging/winui/            NSIS, WiX, and Windows assets
|-- scripts/                    Checks, release scripts, smoke tests, codegen
|-- docs/                       Reference, process and historical documents
|-- .github/workflows/          CI, release, installer smoke, maintenance
|-- package.json                Root command runner
|-- Cargo.toml                  Rust workspace
`-- LICENSE                     MIT License
```

[sumafile-plugins](https://github.com/conniecombs/sumafile-plugins) contains the six plugins,
starter template and licensed 7-Zip files. See [Architecture](development/ARCHITECTURE.md)
for the process and build boundaries.

### Testing and Verification

[Transfer Engine Validation](development/TRANSFER_VALIDATION.md) runs a quick suite on
pushes and checks all 16 modules before release. Use
`npm run validate:transfers -- --plan` to preview a local run.

The release command builds the service and tests the same executable
it packages. Standalone C# tests also start the real service and load
plugins. Refresh those dependencies after pulling changes to the IPC schema.

```powershell
npm run check
npm run test:maintenance
npm run check:rust
cargo build --locked -p simplefile-service
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:plugins
npm run check:winui
npm run build:winui
npm run smoke:winui-ui
```

Run installer and upgrade checks on a disposable Windows machine. These tests
install and remove software for the current user.

```powershell
npm run check:release
npm run release:build
npm run smoke:winui
npm run smoke:winui-file-ops
npm run smoke:winui-msi
npm run smoke:winui-installer
npm run smoke:winui-upgrade
```

The NSIS and upgrade tests refuse to run while SumaFile is running or
installed for the current user. See [runtime verification](development/WINUI_RUNTIME_VERIFICATION.md)
for desktop checks and [CI and maintenance](development/CI_MAINTENANCE.md) for the
checks on each pull request.

### Releasing

`npm run release:build` writes the runnable `payload/` folder, portable ZIP
and `latest-winui.json` under `dist/winui/`. Use `-RequireInstaller` to require
both the NSIS and MSI packages. A local unsigned build sets `install_ready`
to `false`. For published updates, the manifest carries the setup executable's
signature, SHA-256 digest and size.

Use `npm run release:prepare -- VERSION` to preview a version change and
add `--write` to apply it. Write the release notes and changelog by hand.

[The release runbook](../.github/RELEASE.md) covers publication. The
[updater guide](development/UPDATER_RELEASE.md) describes signing and installation checks.

See the [documentation index](README.md) for architecture, validation and
contributor guides.
