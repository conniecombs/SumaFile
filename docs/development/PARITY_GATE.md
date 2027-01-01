# WinUI parity gate

The WinUI desktop replaced the Svelte and Tauri front end on 2026-08-15.
This record maps each feature to the Windows implementation and its
automated or manual check. The original wiring review was on 2026-11-20.

`npm run check:winui-parity-gate` checks the IDs in the tables against
the Rust dispatcher, context menu, command palette and emitted events.
Each ID needs one row with a status. Manual checks and the descriptions
of what a test covers still need human review.

The backend includes `crates/simplefile-core`, `crates/simplefile-ipc`,
`crates/simplefile-service` and `crates/sumafile-transfer`. See the
[architecture](ARCHITECTURE.md) for plugin and process boundaries.

## Status legend

| Status | Meaning |
| --- | --- |
| `PASS` | Implemented in WinUI/IPC and covered by an automated check that still runs. |
| `MANUAL` | Exercise this feature with the desktop checklist. |
| `OPEN` | Required feature with unresolved work. Fails the parity check. |
| `WAIVED` | Explicitly not required for WinUI (contract-only, unused event, or host-owned replacement). Reason is in the row. |

Required = every row except those marked `WAIVED`.

---

## How to run the plan

```powershell
# Automated (CI + local)
npm run check                 # ipc-generated, open-with-policy, ipc-schema, identity, updater, workflows, provider-surface, windows-assets, packaging, parity-gate, dotnet-packages
npm run check:winui           # xUnit (SimpleFile.Tests): workspace, IPC, transfers, menus, plugins
npm run check:ipc-schema      # Compare the schema with Rust and C#
npm run check:winui-packaging
cargo test --locked --all-features

# WinUI smokes (after npm run build:winui:release)
npm run smoke:winui
npm run smoke:winui-file-ops # packaged copy/move/conflict/drop-target/progress IPC smoke
npm run smoke:winui-msi       # needs WiX MSI
npm run smoke:winui-installer # needs NSIS setup
npm run smoke:winui-upgrade   # previous NSIS -> new NSIS
```

Manual host: `npm run dev:winui` or `dist\winui\payload\SumaFile.exe`.

---

## 1. Process / IPC host

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `host.service` | UI starts `simplefile-service` via job object | `BackendSession` + `ServiceLocator` | `BackendSessionTests` | Launch exe; service process appears | `PASS` |
| `host.pipe` | Named pipe JSON-RPC length-prefix | `NamedPipeJsonClient` | `FrameCodecTests`, `NamedPipeJsonClientTests` | — | `PASS` |
| `host.handshake` | `ipc.handshake` first | Client + service dispatch | `BackendSessionTests`, service unit tests | — | `PASS` |
| `host.errors` | `-32000` exact `Err(String)`; `CONFLICT:`; `TRASH_UNAVAILABLE:`; `HOST_OWNED:` | `IpcException` + `FileOperationService` | `IpcExceptionTests`, `FileOperationServiceTests` | Conflict / trash fallback dialogs | `PASS` |
| `host.select_directory` | Folder picker is host-owned | `FolderPicker` in Settings / extract-to | Service returns `HOST_OWNED:`; `BackendSessionTests` | Browse custom start path | `PASS` |
| `show_main_window` | Service no-op; UI `Activate()` | Schema `hostOwned`/`compatOnly`; the service returns `Ok(())` and WinUI activates locally | Schema + client method | — | `WAIVED` |
| `host.convertFileSrc` | Media via filesystem path | Preview uses path / base64 | `PreviewPathSupportTests` | Open image preview | `PASS` |
| `host.browser-dev-fs` | In-memory Tauri DEV FS | Not ported; inventory §5.5 says do not ship | — | — | `WAIVED` |

---

## 2. IPC commands

Each command must appear here. Service registry is `crates/simplefile-service/src/dispatch/`. C# names are `SimpleFile.Ipc.Protocol` + `ISimpleFileIpc`.

### 2.1 Filesystem and listing

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `get_home_dir` | Home path | `ExplorerWorkspace.InitializeAsync` | `ExplorerWorkspaceTests` | Starts at home | `PASS` |
| `select_directory` | Host picker | Settings / extract-to | `HOST_OWNED` test | Browse | `PASS` |
| `list_drives` | This PC | Sidebar drive list | `ExplorerWorkspaceTests` | Offline badge | `PASS` |
| `list_directory` | Whole-folder listing + chunks; a pane's fallback when it has no listing view (`open_listing_view` comes first) | `PaneNavigator`: `list_directory.chunk` then result | `ExplorerWorkspaceTests` huge-folder / `RESULT_TOO_LARGE`; `ListingViewWorkspaceTests` fallback tests | First paint on large folder | `PASS` |
| `open_listing_view` | Pane listing: the service sorts and filters, first page back | `PaneNavigator` + `ListingViewController` | `ListingViewWorkspaceTests` / `ListingViewIpcTests` / service session tests | Open a large folder; change the sort | `PASS` |
| `session_cache` | Session memory and counters | `FileOperationService.SessionCacheAsync` | Rust cache and WinUI memory settings tests | Change the budget and clear the session in Memory and performance | `PASS` |
| `get_listing_positions` | Exact name positions in a sorted listing | `ExplorerWorkspace.LocateSelectionAsync` | Rust session `listing_view_pages_resorts_and_reports_a_refresh_as_a_delta` and the WinUI performance smoke | Select a range and reverse the column sort | `PASS` |
| `get_listing_view_range` | Rows after the first page | `ListingViewController.StartFill` | `ListingViewWorkspaceTests` / `ListingViewIpcTests` | Scroll to the end of a large folder | `PASS` |
| `refresh_listing_view` | Refresh as a row delta | `ListingViewController.TryRefreshAsync` | `ListingViewWorkspaceTests` / service session tests | F5 after an external change | `PASS` |
| `close_listing_view` | Drop a pane's view | IPC | `ListingViewIpcTests` / service session tests | — | `PASS` |
| `get_entry_facts` | Lazy column values, streamed as `entry-facts` | `LazyColumnController` | `LazyColumnWorkspaceTests` / service session tests | Show Dimensions in a photo folder | `PASS` |
| `cancel_entry_facts` | Drop a pane's fact request | `LazyColumnController` | service session tests | Navigate while a column fills | `PASS` |
| `put_entry_facts` | Cache what the Windows fallback found | `BackendSession` | service session tests | Duration of an AVI | `PASS` |
| `list_subdirectories` | Sidebar tree children | `LoadTreeChildrenAsync` + Folders list | `FolderTreeTests` tree flatten | Expand a tree node | `PASS` |
| `create_directory` | New folder | New menu template + rename + IPC | `ExplorerWorkspaceTests` / `FileOperationServiceTests` | Ctrl+Shift+N | `PASS` |
| `create_file` | New text/blank file | New menu template + selection + IPC | `ExplorerWorkspaceTests` / `FileOperationServiceTests` | New > Text document | `PASS` |
| `create_link` | Make a hard link, symbolic link or junction | Paste as + Create link dialog + Undo | Rust `links` tests + `UndoCreateLinkTests` + `LinkPasteTests` | Paste as junction, Undo | `MANUAL` |
| `create_shortcut` | New shortcut | New menu shortcut dialog + ShellLink IPC | `ExplorerWorkspaceTests` / `FileOperationServiceTests` / core shortcut tests | New > Shortcut | `PASS` |
| `delete_entry` | Permanent delete | Shift+Delete confirm | Core `file_ops.rs` tests (`delete_entry_removes_readonly_directory_tree`); no C# test calls `DeleteAsync` | Shift+Delete | `PASS` |
| `delete_archive_members` | Delete confirmed archive entries | Delete inside an archive, always confirm | `ArchiveRemovalTests`, archive tests, SevenZip plugin | Select two ZIP members, cancel and confirm | `PASS` |
| `move_to_trash` | Recycle Bin | Delete; the prompt follows the `ConfirmDelete` setting | `FileOperationServiceTests` trash prefix | Delete; network `TRASH_UNAVAILABLE:` | `PASS` |
| `restore_recycle_bin` | Restore Recycle Bin items | Context Restore | Core recycle_bin tests | Restore a deleted file | `PASS` |
| `move_to_trash_each` | Recycle Bin, one outcome per path | Undo of a merged copy (`MergeTransferUndo`) | Core `file_ops.rs` tests, dispatch tests, `UndoRobustnessTests` | Undo a copy into an existing folder | `PASS` |
| `restore_recycle_bin_each` | Restore, one outcome per item | Redo of a merged copy (`MergeTransferUndo`) | Core recycle_bin tests, dispatch tests, `UndoRobustnessTests` | Undo, then Redo, a copy into an existing folder | `PASS` |
| `empty_recycle_bin` | Empty Recycle Bin | Command palette | Core recycle_bin tests | Empty Recycle Bin | `PASS` |
| `rename_entry` | Rename | F2 dialog | `FileOperationServiceTests` | F2 | `PASS` |
| `batch_rename` | Advanced rename apply | Prefix/suffix/number dialog | IPC wrapper | Advanced rename on 3 files | `MANUAL` |
| `copy_entry` | Legacy single copy | Schema `legacy`/`compatOnly`; no live App/Core caller | Schema | — | `PASS` |
| `move_entry` | Legacy single move | Schema `legacy`/`compatOnly`; no live App/Core caller | Schema | — | `PASS` |
| `copy_entry_resolved` | Conflict-aware copy / undo | Redo of an undone copy (`UndoStack.PushCopy`) | Core `copy_entry_resolved` tests (`crates/simplefile-core/src/archive/tests.rs`); `UndoStackTests` covers the copy entry, not its redo call | Undo a copy, then redo | `PASS` |
| `move_entry_resolved` | Conflict-aware move / undo | Undo and redo of a move (`UndoStack.PushMove`) | `FileOperationServiceTests` (`WorkspaceMove_CancelAfterSomeFilesCommit_RegistersEligibleUndoForCommittedItems`), `Sprint2WindowTests` (`PushMove_UndoResumesWithTheRemainingItemsAfterAFailure`) | Undo a move | `PASS` |
| `get_entry_info` | Properties / type probe | Properties dialog | IPC wrapper + properties source-shape guard | Properties on file | `PASS` |
| `submit_local_copy` | Submit one create-only file copy | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `submit_local_move` | Rename or explicitly verify a move to a vacant name | Background transfers through the shared engine | IPC schema, move receipt and recovery tests | Verify in the fixed NTFS workspace | `MANUAL` |
| `submit_local_folder` | Create one matching empty directory | Background transfers through the shared engine | Folder golden, named pipe, recovery and rollback tests | Verify in the fixed NTFS workspace | `MANUAL` |
| `submit_local_replace` | Replace one reviewed file while retaining its original | Background transfers through the shared engine | Replacement golden and named pipe test | Verify in the fixed NTFS workspace | `MANUAL` |
| `get_local_copy_receipt` | Query a durable copy outcome | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `get_local_copy_snapshot` | Read one job's progress and receipt | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `get_local_copy_page` | Page through profile changes in order | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `wait_local_copy_change` | Wait for the profile's high-water mark to advance | Optional long poll. WinUI polls snapshots | Idle and changed pipe replies | — | `WAIVED` |
| `get_local_copy_progress` | Poll an active copy's byte counters | Background transfers through the shared engine | Active and inactive pipe replies | Verify in the fixed NTFS workspace | `MANUAL` |
| `get_local_copy_pause` | Observe a pending or effective pause | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `set_local_copy_pause` | Pause or resume an accepted copy | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `get_local_copy_history` | Read the current history version and action state | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `apply_local_copy_history` | Request Undo or Redo for one receipt | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `cancel_local_copy` | Request cancellation before publication | Background transfers through the shared engine | Cancellation and retry pipe tests | Verify in the fixed NTFS workspace | `MANUAL` |
| `get_local_copy_conflict` | Inspect both revisions at an existing destination | Background transfers through the shared engine | Conflict golden and pipe tests | Verify in the fixed NTFS workspace | `MANUAL` |
| `resolve_local_copy_conflict` | Skip a reviewed conflict without changing either file | Background transfers through the shared engine | Skip receipt and stale decision pipe tests | Verify in the fixed NTFS workspace | `MANUAL` |
| `get_local_copy_admission` | Read admission and drain state | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `set_local_copy_admission` | Freeze or reopen admission | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `acknowledge_local_copy` | Acknowledge a saved copy outcome | Background transfers through the shared engine | `BackgroundEngineTests` | Verify in the fixed NTFS workspace | `PASS` |
| `get_local_copy_reviews` | Find unresolved job and history decisions | Background transfers | `BackgroundEngineTests` | Check the review list after an interruption | `PASS` |
| `preserve_local_copy_review` | Keep all files and record review | Background transfers | `BackgroundEngineTests` | Confirm a reviewed copy stays interrupted | `PASS` |
| `copy_with_progress` | Copy + progress | Paste / drop / pane copy | `FileOperationServiceTests` | Copy large folder; cancel | `PASS` |
| `move_with_progress` | Move + progress | Cut-paste / drop | `FileOperationServiceTests` | Move across folders | `PASS` |
| `cancel_operation` | Progress cancel | Progress panel | `FileOperationServiceTests` + transfer cancel guard | Cancel mid-copy | `PASS` |
| `transfer_drives` | Storage identities and types for the queue | `TransferDrivesAsync` groups volume and share aliases. The service also reserves shared disks, servers and interfaces across windows. | `TransferDriveQueueTests`, service tests in `progress/adaptive.rs` and `dispatch/tests.rs` | Start two copies onto one hard disk and check the second waits | `PASS` |
| `review_transfer_hold` | Legacy IPC compatibility | Always reports a clear destination. The UI handles unresolved files in transfer results. | `progress.rs` | Confirm an old review record does not block a new transfer | `WAIVED` |
| `pause_operation` | Pauses a running copy or move: no further file starts, and each file in flight stops before its next buffer (added after the migration) | The **Pause** button of a row of the Transfers window (`PauseOperationAsync`); a paused task leaves its place in the queue to the next one | `TransferPauseTests`, `TransferManagerViewModelTests`, service tests in `progress/control.rs` and `task.rs` | Pause a large copy; the bytes stop and the row says Paused | `PASS` |
| `resume_operation` | Lets a paused transfer go on from where it stopped (added after the migration) | The same button, which reads **Resume** while the task is paused (`ResumeOperationAsync`) | `TransferPauseTests`, `TransferManagerViewModelTests`, service tests in `progress/control.rs` | Resume it; the copy finishes and the files match | `PASS` |
| `preflight_retry` | Remaining space on Retry | Transfers | Desktop smoke | Partial files and existing names | `PASS` |
| `preflight_transfer` | What is in the way of a transfer before it starts: too little room, files the destination's file system cannot hold, a destination that takes no file (added after the migration) | `PreflightTransferAsync`, asked at the start of each transfer; a dialog only when something was found | `TransferPreflightIpcTests`, `TransferPreflightTextTests`, service tests in `preflight.rs` | Copy a file larger than 4 GB to a FAT32 stick: the dialog names it before anything is copied | `MANUAL` |
| `compare_with_progress` | A comparison of a selection with a folder, through their subfolders, that copies nothing: every entry in a class by size and time, from the listings of both sides (added after the migration) | `CompareAsync`, started by **Compare with other pane…**; a row in the Transfers window, and a dialog with the result | `TransferComparisonTextTests`, `FileOperationServiceTests`, service tests in `progress/comparing.rs` and `session/tests.rs` | Select folders, Compare with other pane: the dialog shows what is missing, different and the same; nothing is written at either side | `MANUAL` |
| `recover_interrupted_transfers` | Cleans up what a transfer that was cut short left in its destination folders, once in the life of the service (added after the migration, with recovery at start) | `RecoverInterruptedTransfersAsync`, asked once after the first folder is shown; the message bar says what was done | `InterruptedTransfersIpcTests`, `InterruptedTransfersTextTests`, service tests in `interrupted_transfers.rs` and the session test; UI smoke scenario `interrupted-transfer` | End SumaFile's file service during a large copy; start SumaFile again | `PASS` |
| `discard_kept_files` | Deletes the large files a transfer kept to be continued, by their destination paths, and answers how many and how many bytes (added after the migration, with resumable large files) | `DiscardKeptFilesAsync`: when a row with kept files is removed, when a task with kept files is cancelled, and from Delete kept files in the message at start | `KeptFilesIpcTests`, dispatch test `discard_kept_files_deletes_what_is_kept_for_the_destinations`, `scripts/tests/kept-files.test.mjs` | Stop a copy of a large file by ending SumaFile, start it again, choose Delete kept files; the partial file is gone | `MANUAL` |
| `watch_directory` | Live refresh | After navigate | Client + MainWindow watch | Create file in Explorer; pane reloads | `MANUAL` |
| `unwatch_directory` | Drop watch | Shutdown / navigate | Client | — | `PASS` |
| `calculate_folder_size` | Folder metrics | Metrics dialog | IPC wrapper | Folder metrics on a folder | `MANUAL` |
| `count_folder_items` | Folder metrics | Metrics dialog | IPC wrapper | Same dialog | `MANUAL` |
| `get_folder_metrics` | Combined folder metrics | Metrics dialog | IPC service | Folder metrics on a folder | `PASS` |
| `cancel_folder_size` | Abort size on nav | Wired on IPC | `FileOperationServiceTests` | Navigate during metrics | `PASS` |
| `cancel_folder_item_count` | Abort counts | IPC | Schema/client | — | `PASS` |
| `cancel_count_items` | Unused wrapper | Schema `compatOnly`; no live App/Core caller; use `cancel_folder_item_count` | Schema | — | `WAIVED` |
| `cancel_folder_metrics` | Abort combined metrics | IPC service | Schema | Navigate during metrics | `PASS` |

### 2.2 Preview, open, inspection

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `read_file_preview` | Preview pane / Quick Look | Preview + Space dialog + rendered-data option | `FileOperationServiceTests` + preview capability guards | Text, Markdown/data, image, video files | `PASS` |
| `generate_thumbnail` | Single thumb | Preview image fallback + automatic path-backed image preview | IPC wrapper + preview path support tests | Image without inline preview | `PASS` |
| `generate_thumbnails` | Batch thumbs | `GenerateThumbnailsAsync` + preview thumbs | FileOps wrapper | Preview image folder | `PASS` |
| `render_image_preview` | Picture for the preview pane, from the media process (added after the migration; PSD, EXR, camera RAW and others) | `RenderImagePreviewAsync` + preview pane, before Windows' own thumbnail | `ImagePreviewIpcTests`, `ThumbnailRoutingTests`, service session test | Preview a `.psd` file | `MANUAL` |
| `get_media_status` | Video thumbnails decoded since the service started, by the graphics card and by the processor (added after the migration, with hardware-decoded video thumbnails) | `GetMediaStatusAsync` + Settings, Storage & Cache, under "Use the graphics card for video thumbnails" | `VideoThumbnailIpcTests`, `MediaStatusTextTests`, service session test | Open Settings after browsing a folder of videos | `MANUAL` |
| `open_file` | Default app / archive materialize | Double-click file | `ExplorerWorkspace` + FileOps | Double-click `.txt` | `PASS` |
| `reveal_in_folder` | Explorer select | Preview Reveal | IPC | Reveal selected | `MANUAL` |
| `open_external_url` | http(s) only | About / GitHub | IPC | About link | `MANUAL` |
| `open_file_with` | Named app | Open With dialog | IPC | Open With notepad | `MANUAL` |
| `compare_files` | Two-file diff | Compare dialog | IPC | Select two files → Compare | `MANUAL` |
| `file_identity` | Whether a path still names the same file | Undo of New file, New folder, New shortcut | IPC + `UndoCreateTests` | Create a file, replace it, Undo | `MANUAL` |
| `get_link_info` | A link's kind, target and whether it is broken; a file's number of names and other names | Properties: the Link and Names sections | Rust `links` tests + `InspectionDetailsTests` | Properties of a junction, of a broken junction, of a file with two names | `MANUAL` |
| `compute_checksum` | MD5/SHA1/SHA256 | Preview checksums | IPC | Checksums button | `MANUAL` |
| `get_image_metadata` | EXIF | Preview metadata | IPC + preview metadata source-shape guard | JPEG with EXIF | `PASS` |
| `get_file_metadata` | Unified metadata | Preview metadata | Rust generated media/document/data/archive/font/ebook/message fixtures + grouped metadata tests | PDF / audio / MP4 / data / archive / font / ebook / message | `PASS` |

### 2.3 Search, smart folders, organization

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `search_files` | Search + batches | Sidebar search box | Client batch callbacks | Search current folder | `MANUAL` |
| `cancel_search` | Cancel / Escape | Cancel button + Escape | `SearchViewModel` cancel test | Cancel long search | `PASS` |
| `load_smart_folders` | Sidebar list | Initialize load | Workspace init | Sidebar shows saved folders | `MANUAL` |
| `save_smart_folder` | Save current search | Sidebar Save button | Workspace method | Save current query | `PASS` |
| `delete_smart_folder` | Sidebar × | Delete button | Workspace method | Delete a smart folder | `MANUAL` |
| `disk_cleanup` | Large-file analyze | Disk cleanup dialog | IPC + progress | Analyze a folder | `MANUAL` |
| `cancel_disk_cleanup` | Cancel analyze | IPC | Schema/client | — | `PASS` |
| `remove_cleanup_file` | Recheck a large file before removal | Disk cleanup dialog | IPC, revision and receipt tests | Recycle a reviewed file and restore it through the Windows bin | `MANUAL` |
| `duplicate_check` | Duplicate groups | Duplicate checker dialog | IPC + progress | Find duplicates | `MANUAL` |
| `cancel_duplicate_check` | Cancel scan | IPC | Schema/client | — | `PASS` |
| `duplicate_verify` | Files still as scanned | Duplicate checker dialog | IPC + engine tests | Before an action | `MANUAL` |
| `duplicate_remove` | Verify and remove duplicate files | Duplicate checker dialog | IPC + engine tests | Recycle and delete after confirmation | `MANUAL` |
| `duplicate_hard_link` | Replace with hard links | Duplicate checker dialog | IPC + engine tests | Replace with hard links | `MANUAL` |

### 2.4 Archives

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `list_archive` | Archive viewer; `.7z` through the SumaFile 7-Zip plugin, and the plugin note without it | Archives open as folders (`nav.open-archive-folder`), and the Extract commands read the archive with `list_archive` first (`ExtractSelectedArchiveAsync`). `ArchiveViewerDialog` is still in the code, but no menu item or command opens it | `ArchivePaths` tests; `sevenzip_plugin.rs` | Extract here on a zip / 7z / rar | `MANUAL` |
| `get_archive_capabilities` | Creatable/extractable archive formats; `.7z` is `plugin:com.sumafile.sevenzip` once registered, otherwise an `unavailable` row with the plugin note | Create archive dialog | IPC + source-shape guard; core capability tests; `sevenzip_plugin.rs` | Tools tab / create dialog | `PASS` |
| `extract_archive` | Extract here / folder / to; with `operationId` it reports `operation-progress` and `cancel_operation` stops it | Context extract + dialog; plugin formats as a Transfers row with progress and Cancel (`ExtractArchiveTrackedAsync`) | IPC; session, `hello_plugin.rs` and `sevenzip_plugin.rs` progress and cancel tests; `FileOperationServiceTests` tracked tests | Extract zip / 7z / rar | `MANUAL` |
| `create_archive` | zip/tar/tar.gz, and 7z through the SumaFile 7-Zip plugin; with `operationId` it reports `operation-progress` and `cancel_operation` stops it | Create archive dialog; plugin formats as a Transfers row with progress and Cancel (`CreateArchiveTrackedAsync`) | IPC; RAR create rejected; `sevenzip_plugin.rs` create, progress and cancel tests; `FileOperationServiceTests` tracked tests | Compress selection | `MANUAL` |
| `register_archive_engine` `unregister_archive_engine` | Plugin archive engines (extensions served by a plugin backend) | `ArchiveEngineRegistrar` | `crates/simplefile-service/tests/plugin_archive.rs`, `hello_plugin.rs` + dispatch tests | — | `PASS` |

### 2.5 Terminals, tags, settings, updater

The eleven Git methods (`get_git_status`, `get_git_repository_status`, `get_git_file_statuses`, `git_stage_paths`, `git_unstage_paths`, `git_discard_paths`, `git_diff_path`, `git_commit`, `git_fetch`, `git_pull`, `git_push`) left the core IPC surface in plugin system phase 4; the service answers them `ERR_METHOD_NOT_FOUND` (`removed_git_methods_return_method_not_found`). See §2.7.

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `open_terminal` | Terminal shortcut (``Ctrl+` ``; F4 in the retired app) / context | IPC | — | ``Ctrl+` `` | `MANUAL` |
| `open_powershell_admin` | Context | IPC | Context menu ID | Elevate PS | `MANUAL` |
| `get_all_tags` | Color labels | Compatibility API | Rust label tests | Fetch definitions | `PASS` |
| `create_tag` | Create a label | `LabelsDialog` | Desktop smoke | Custom name and color | `PASS` |
| `update_tag` | Label editor | `UpdateTagAsync` | Desktop smoke | Rename a label | `PASS` |
| `delete_tag` | Label editor | `DeleteTagDefinitionAsync` | Desktop smoke | Delete a label and preserve others | `PASS` |
| `set_tags_for_paths` | Batch labels | Workspace | Rust and controller tests | Add, remove or replace labels | `PASS` |
| `validate_search` | Check live folder search patterns | Find files | Desktop smoke | Invalid pattern before scan | `PASS` |
| `apply_label_changes` | Checked batch label updates | Label picker | Desktop smoke | Undo and redo | `PASS` |
| `get_label_page` | Read label definitions and assignments in pages | Workspace | Revision and cursor checks | Desktop smoke with 5,123 assignments and undo | `PASS` |
| `get_file_annotations` | Read ratings and notes | Ratings and notes | Local metadata | Page and refresh | `PASS` |
| `set_file_annotations` | Save ratings and notes | Ratings and notes | Local metadata | Review, save, undo and redo | `PASS` |
| `get_tags_for_path` | Per-file tags | IPC | Schema/client | Properties | `MANUAL` |
| `set_tags_for_path` | Apply label | Compatibility API | `tags` tests | Set or clear one path | `PASS` |
| `get_files_with_tag` | Filter by label | `SetTagFilter` / `FilesWithTag` | Workspace filter | Click a tag | `PASS` |
| `get_all_file_tags` | All assignments | Compatibility API | Rust label tests | Preserve all labels for one file | `PASS` |
| `get_db_setting` | Settings KV | Settings dialog | Workspace restore test | Change theme; relaunch | `PASS` |
| `get_db_settings` | Batched settings KV | Startup workspace settings load | Workspace settings tests / schema | Relaunch with saved layout | `PASS` |
| `update_db_settings` | Transactional settings changes | Bulk save, import and undo | Settings archive and backend tests | Review and undo an import | `PASS` |
| `set_db_setting` | Persist settings | Settings save | Workspace save | Change theme; relaunch | `PASS` |
| `get_app_version` | Updates tab | Settings | Settings load | Settings → Updates | `MANUAL` |
| `get_app_about_info` | About | Settings About + dialog | IPC | About panel | `MANUAL` |
| `check_for_update` | Check updates | Settings Updates | Rust signed-metadata tests + schema | Check for updates | `PASS` |
| `install_checked_update` | Install + restart handshake | Settings sends the checked offer. The service verifies the download, rechecks the offer and starts the installer with `/S`. No restart event is sent. | Rust verification, named-pipe refusal and FileOperationService progress tests | Signed build smoke | `PASS` |

### 2.6 FTP/SFTP (plugin `com.sumafile.remote`)

Paths under `plugins/` in the Remote and Git sections refer to the
[pinned plugin workspace](README.md#build-the-plugins). SumaFile runs the
real-host tests against the staged binaries.

FTP, FTPS and SFTP left the core IPC surface in plugin system phase 3: the 13 `remote_*` methods are gone, and the bundled plugin `com.sumafile.remote` serves its own methods over the plugin pipe. Its method, event and error table is [`plugins/remote/protocol.json`](https://github.com/conniecombs/sumafile-plugins/blob/main/plugins/remote/protocol.json). The rows below track the feature by coverage level.

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `remote.sftp-password` | Profiles, connect, browse, create, rename, delete, upload, download and cancel over SFTP with password auth | Plugin manager window, Connections sidebar section and Transfers rows | Remote backend handler and process tests (`plugins/remote/backend/tests/handler.rs`, `transfers.rs`, `process.rs`); `RemotePluginBackendTests` (real host, real backend, SFTP test server); the `remote` UI smoke | — | `PASS` |
| `remote.legacy-import` | 1.0.4 profiles and saved passwords after the upgrade | Connections section lists the imported profiles; Connect needs no password | `plugins/remote/backend/tests/legacy_import.rs`; `backend_process_imports_a_1_0_4_profile_and_connects_with_its_saved_password`; `UpgradedProfile_IsImportedAndConnectsThroughTheRealHost`; UI smoke step 2 | — | `PASS` |
| `remote.ftp` | Plain FTP after the unencrypted-connection consent, and anonymous login | Plugin manager window | Only the ported `ftp.rs` tests: retry classification, list parsing, streaming against the scripted server | Connect, browse, create, rename, delete, upload and download against a real FTP server | `MANUAL` |
| `remote.ftps` | FTPS (explicit TLS) | Plugin manager window | Only the shared `ftp.rs` tests | The same steps against a real FTPS server whose certificate the system trusts | `MANUAL` |
| `remote.sftp-key` | SFTP private-key auth, with and without a saved passphrase | Plugin profile dialog | None; the test server accepts passwords only | Connect with a key file; with a saved passphrase, reconnect without retyping it | `MANUAL` |
| `remote.sftp-agent` | SFTP agent auth | Plugin profile dialog | None | Connect through a running OpenSSH agent or Pageant | `MANUAL` |

### 2.7 Git (plugin `com.sumafile.git`)

Git left the core in plugin system phase 4: `crates/simplefile-core/src/git.rs`, the eleven `git_*` / `get_git_*` service methods, the core palette commands and context-menu group, the `GitPanel` workbench and the `EnableGitIntegration` setting are gone. The bundled plugin `com.sumafile.git` serves its own methods over the plugin pipe (backend `plugins/git/backend`, UI `plugins/git/ui/SumaFile.Git`); its method and error table is [`plugins/git/protocol.json`](https://github.com/conniecombs/sumafile-plugins/blob/main/plugins/git/protocol.json). `FileEntry.git_status` stays in the v1 wire format and binary frame, always absent. The rows below track the feature by coverage level.

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `git.decorations` | Status column and row text inside a repository; `inRepository` folder flag for menus and the toolbar | Plugin row decoration provider (`activateOn: startup`) | `plugins/git/backend/tests/handler.rs`, `repo.rs` (`decorations_mark_changed_children_with_native_paths`, `missing_git_reports_git_not_found_without_spawning`); `GitDecorationProviderTests`; `RowDecorationCoordinatorTests`; `GitPluginBackendTests` (`Decorations_ThroughTheRealHost_MarkTheChangedChildren`, `Decorations_OutsideARepository_AreEmpty`); the `git` UI smoke steps 3 and 4 | Open a repo with changes; the Status column shows them | `PASS` |
| `git.workbench` | Stage, unstage, discard (with confirmation), diff and commit | Plugin panel `workbench` (bottom or detached `PluginPanelWindow`) | `GitWorkbenchControllerTests`, `GitWorkbenchViewModelTests`, `GitTextTests`; `repo.rs` (`discard_removes_only_the_selected_untracked_paths`, `file_commands_treat_names_literally`); `GitPluginBackendTests` (`StageCommitAndDiff_ThroughTheRealHost_ChangeTheRepository`); the `git` UI smoke steps 4-6 | Open the workbench; stage, diff, commit a scratch change | `MANUAL` |
| `git.sync` | Fetch, pull and push as Transfers rows with Cancel | Plugin commands and Transfers rows | `plugins/git/backend/tests/process.rs`; `repo.rs` (`fetch_pull_push_against_a_local_bare_remote`, `pull_with_diverged_branches_fails_with_gits_message`, `cancelled_fetch_kills_git_and_its_children`); `run.rs` (`spawn_in_job_assigns_the_job_before_the_process_runs`); `handler.rs` (`failed_pull_fails_its_row_with_gits_message`); `GitWorkbenchControllerTests` (cancel); `GitPluginBackendTests` (`FetchCancelledFromItsRow_StopsGitAndFailsTheRow`); the `git` UI smoke step 5 | Fetch, pull and push against a real remote | `MANUAL` |
| `git.commands` | The ten `plugin:com.sumafile.git:git-*` commands, the Git context-menu group (`when` expressions) and the primary toolbar toggle | Command palette, omnibar, context menu, toolbar | `GitPluginManifestTests`; `PluginContributionAdapterTests`; the `git` UI smoke steps 1, 3, 6 and 7, and its `none` mode | Right-click a changed file in a repo | `PASS` |
| `git.disable` | Settings > Plugins > Git > `enabled` (migrated from `enableGitIntegration`): off clears decorations, the menu group and the toggle, and hides the workbench; commands stay listed and refuse | Plugin settings | `Commands_WhenDisabled_NotifyTheDisabledMessageAndRunNothing`, `GetAsync_EnabledFalse_ReturnsNothingAndCallsNoBackend`, `GetAsync_TurnedOff_HidesAShownWorkbenchOnce`; `PluginManagerTests` migration tests; `GitPluginBackendTests` (`DisablingThePlugin_StopsTheBackendProcess`); the `git` UI smoke step 2 | Turn Git off; nothing Git is drawn and the commands refuse | `PASS` |

Automation. Besides the Rust tests of Task 12 (`plugins/git/backend/tests/repo.rs`, `handler.rs`, `process.rs` and the `run.rs` unit tests) and the real-host tests of Task 14 (`GitPluginBackendTests`, with `GitBackendHarness`), the `git` scenario of `npm run smoke:winui-ui` (`src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Git.cs`, fixture made by `scripts/smoke-winui-ui.ps1` under `SUMAFILE_SMOKE_GIT`) drives the bundled plugin in the real App against a local repository, a bare origin and a peer clone, and checks each change with the git command line:

- `-PluginsDir` mode: bundled trust, the ten commands and the offered toolbar toggle; the `enableGitIntegration` migration, the turned-off message and the Settings > Plugins switch; decorations in a repository and none outside it; the bottom workbench from its toggle; stage, unstage, diff, discard, fetch (a `Fetching repo` row), the fast-forward pull, commit and push; detach, dock, resize and Disable with the commit dialog open; the toolbar item kept through a save while disabled, and a removed one kept removed. `service-reconnect` requires the Git backend to survive a service restart.
- `-NoPlugins` mode: no Git command, toolbar action, panel element, menu entry, Settings text, decoration or backend process, and no decoration provider.

The WinUI CI job runs the `-PluginsDir` smoke, `npm run check:winui-startup-budget`, then the `-NoPlugins` smoke.

---

## 3. Events

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `file-change` | Watcher refresh | MainWindow subscription | Client `On<T>` | External create/delete | `MANUAL` |
| `listing-view-changed` | Row delta of a watched folder's views | `BackendSession` → `ListingViewController.OnDelta` | `ListingViewWorkspaceTests` / service session tests | Create a file in Explorer; one row appears, scroll and selection stay | `MANUAL` |
| `entry-facts` | Lazy column values of a pane's fact request | `BackendSession.EntryFactsReceived` → `LazyColumnController.OnBatch` | `LazyColumnWorkspaceTests` / service session tests | Show Dimensions in a photo folder; the cells fill in | `PASS` |
| `operation-progress` | Copy/move/cleanup/dup | Progress panel | `FileOperationServiceTests` | Watch bar + cancel | `PASS` |
| `transfer-changes` | Chunked Undo receipts for large folder merges | `FileOperationService` collects each operation's changes | `CopyAsync_ReassemblesLargeMergeReceiptsByOperationAndRoot` | Undo and redo a large merge | `MANUAL` |
| `transfer-results` | The receipts of a selection too large for one reply, in pieces ahead of it | `FileOperationService` puts each operation's pieces together | `CopyAsync_PutsTogetherReceiptsThatArrivedInPieces` | Copy and undo several hundred thousand selected items | `MANUAL` |
| `transfer-tuning` | Transfer policy and active files | Transfer options and active file list | `TransferPolicyTests`, parallel worker tests, adaptive UI smoke | Change policy while copying | `PASS` |
| `search-results-batch` | Incremental search | Search box batches | Client | Search streams rows | `MANUAL` |
| `search-complete` | Count notification | Status text | Client complete callback | Search finishes | `PASS` |
| `update-chunk` | Updater download | Settings install progress | FileOperationService progress subscription test | Signed update smoke | `PASS` |
| `list_directory.chunk` | First-chunk paint | Workspace progressive list | `ExplorerWorkspaceTests` | Huge folder | `PASS` |
| `operation-complete` | Unused typed event | Must **not** invent | Schema `typedNotEmitted`/`compatOnly` | — | `WAIVED` |
| `operation-error` | Unused typed event | Must **not** invent | Schema `typedNotEmitted`/`compatOnly` | — | `WAIVED` |
| `tauri://drag-*` | OS drag | WinUI `DragOver`/`Drop` | `DropDestination` tests | Drop files from Explorer | `PASS` |

---

## 4. Navigation, tabs, sidebar

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `nav.home-start` | Start at home | `ResolveStartPath` | `ExplorerWorkspaceTests` | Cold start | `PASS` |
| `nav.start-last` | `startLocation=last` | Settings + `LastPath` | `ResolveStartPath` unit | Set Last; relaunch | `MANUAL` |
| `nav.start-custom` | Custom start path | Settings + picker | `ResolveStartPath` unit | Set custom; relaunch | `MANUAL` |
| `nav.quick-access` | Home/Desktop/Downloads/Documents/Pictures | Sidebar list | Workspace constants | Click each | `PASS` |
| `nav.drives` | My PC + refresh | Drive list + ↻ | `RefreshDrives` tests | Refresh; offline retry | `PASS` |
| `nav.tree` | Expandable folder tree | Sidebar Folders list | `FolderTree` tests | Expand/open | `PASS` |
| `nav.breadcrumbs` | Click segments | `BreadcrumbBuilder` | `BreadcrumbBuilderTests` | Click crumb | `PASS` |
| `nav.path-edit` | Ctrl+L / Alt+D / Enter / Escape | Path box | `PathCompletionTests` + source-shape guard | Edit path | `PASS` |
| `nav.history` | Back/forward per pane | History stack | `ExplorerWorkspaceTests` | Alt+Left/Right | `PASS` |
| `nav.up` | Parent; no-op on root | `GoUpAsync` | `GoUp` test | Alt+Up at `C:\` | `PASS` |
| `nav.open-folder` | Double-click / Enter folder | `OpenEntryAsync` | Workspace tests | Open folder | `PASS` |
| `nav.open-archive-folder` | Zip as folder; a plugin format (7z) only while its engine is registered | `IsSupportedArchivePath` (`ArchivePaths.IsBrowsableArchive`) | `OpenArchiveFile_NavigatesIntoArchive`; `ArchiveEngineNavigationTests` | Open zip | `PASS` |
| `nav.dual-pane` | F6; first enable copies path | `ToggleDualPaneAsync` | `DualPaneAndTabsTests` | F6 twice | `PASS` |
| `nav.pane-activate` | Click / Alt+1/2 / Ctrl+Shift+Left/Right | `ActivatePane` | Dual-pane tests | Switch panes | `PASS` |
| `nav.pane-tab` | Tab switches panes when not in text | `OnRootPreviewKeyDown` | — | Tab in dual | `MANUAL` |
| `nav.pane-resize` | 20–80% divider | Divider handlers | — | Drag divider | `MANUAL` |
| `nav.sidebar-target` | Left/Right follows active | `SidebarTarget` | Dual-pane tests | Dual + Desktop on right | `PASS` |
| `nav.tabs` | Per-pane tabs Ctrl+T/W/Tab | `FileTab` | `DualPaneAndTabsTests` | New/close/cycle | `PASS` |
| `nav.tabs-middle` | Middle-click close | Pointer handler | — | Middle-click tab | `MANUAL` |
| `nav.tabs-arrows` | Arrow wrap on tab | `OnTabKeyDown` | — | Focus tab; Left/Right | `MANUAL` |
| `nav.tabs-persist` | Restore workspace | `workspace-layout` IPC | `Initialize_RestoresSavedWorkspaceLayoutFromIpcSettings` | Relaunch after tabs | `PASS` |
| `nav.profiles` | Named workspace profiles | `workspace-profiles` IPC + Profiles toolbar | `WorkspaceProfiles_SaveApplyDuplicateExportResetAndDelete` | Apply each built-in profile | `PASS` |
| `nav.folder-view-settings` | Per-folder view defaults | `folder-view-settings` IPC + View options | `FolderViewSettings` tests | Save folder/default scopes; revisit folders | `PASS` |
| `nav.sidebar-collapse` | Persist Quick Access / My PC | Settings keys | Save/load settings | Collapse; relaunch | `MANUAL` |
| `nav.bookmarks` | Bookmark list | Sidebar Bookmarks | `PlacesStore` tests | Pin current folder | `PASS` |
| `nav.recents` | Recent locations | Sidebar Recent | `PlacesStore` recents cap | Navigate; see recents | `PASS` |
| `nav.network-retry` | Offline drive dialog | `PendingReconnect` | Workspace test | Offline mapped drive | `MANUAL` |

---

## 5. Lists, selection, columns, preview

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `list.hide-dot` | Hide `.` files by default | `ShowHiddenFiles` | `EntryPresentationTests` | Toggle show hidden | `PASS` |
| `list.sort` | Dirs-first; name/size/date/type | Header clicks | `EntryPresentationTests` | Click headers | `PASS` |
| `list.columns-default` | Name, Size, Modified, Type | Header + `FileRowView` | `ColumnLayout` tests | — | `PASS` |
| `list.columns-resize` | Drag header thumbs | `ColumnLayout.Resize` | Clamp/preset tests | Drag thumbs | `PASS` |
| `list.columns-presets` | details/media/developer/photo | `ColumnLayout.ApplyPreset` | `ColumnLayout` tests | Settings column preset | `PASS` |
| `list.extra-columns` | items/status (column id `git`)/extension/path/parent/symlink | FileRow decoration/extension/tag | ColumnLayout + FileRow | Enable the Status column | `PASS` |
| `list.multi-select` | Ctrl/Shift multi | `ListView` Multiple | — | Ctrl-click range | `MANUAL` |
| `list.marquee` | Rubber-band | `MarqueeSelection` + ListView multi-select | `MarqueeSelectionTests` | Drag-select rows | `PASS` |
| `list.typeahead` | Type-to-select | `MatchTypeAhead` on list keys | `TypeAheadTests` | Type letters in a list | `PASS` |
| `list.quick-filter` | Filter box | `SetFilterQuery` | Presentation + workspace tests | Type in filter | `PASS` |
| `list.cut-dim` | Cut items dim | `FileRow.IsCut` | — | Cut; see opacity | `MANUAL` |
| `list.virtualize` | Large folders | `ListingWindow` and `VirtualFileRows` serve both views from one ordered revision | `ListingViewWorkspaceTests` and `SmokePerformanceAsync` | Scroll through 100k files, select a distant range, jump to an indexed match | `PASS` |
| `list.thumbs` | Grid/list thumbs | `generate_thumbnail(s)` + preview | FileOps | Open image folder | `PASS` |
| `list.folder-sizes` | Passive sizes/counts | `FillFolderSizesAsync` | Workspace | Enable show folder sizes | `PASS` |
| `list.grid-photo` | Auto grid for photo folders | `PhotoFolderActive` | `PhotoFolderTests` | Open a photo folder | `PASS` |
| `preview.pane` | Side preview | Preview column with rendered-data and video-playback options | `PreviewPane_UsesPathBackedPdfAndMediaControls` + metadata grouping tests + preview capability guards | Select file | `PASS` |
| `preview.toggle` | Hide/show preview | Preview button | Source-shape guard | Toggle | `PASS` |
| `preview.quicklook` | Space | `ShowQuickLookAsync` | Source-shape guard | Space | `PASS` |
| `preview.markdown-html` | Sanitized markdown/data HTML | Persisted opt-in rendered preview in WinUI WebView2; rendering stays sanitized and raw text remains the default | `PreviewCapabilitiesTests` + source-shape guard for CSP/sanitizer/renderer | Toggle Rendered on Markdown/data file | `PASS` |
| `preview.modal-html` | Modal HTML sinks | Native XAML dialogs; WinUI has no innerHTML sink | None; the Svelte html-sink-safety check was removed with the frontend | — | `WAIVED` |

---

## 6. File operations and progress

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `ops.new-folder` | Template name + rename | New menu | NewItemTemplate / workspace tests | Ctrl+Shift+N | `PASS` |
| `ops.new-file` | Text document / blank file | New menu + blank-file prompt | NewItemTemplate / workspace tests | New > Text document; New > Blank file | `PASS` |
| `ops.new-shortcut` | Windows shortcut | New menu shortcut dialog | Workspace + IPC + core shortcut tests | New > Shortcut | `PASS` |
| `ops.rename` | F2 | Dialog | FileOps tests | F2 | `PASS` |
| `ops.advanced-rename` | Full templates/filters/numbering | `AdvancedRename` find/replace/number | `AdvancedRenameTests` | Advanced rename | `PASS` |
| `ops.delete-confirm` | Confirm setting | Settings + dialog | — | Toggle confirm | `MANUAL` |
| `ops.clipboard` | Copy/cut/paste | `ClipboardState` | `ClipboardStateTests` | Ctrl+C/X/V | `PASS` |
| `ops.copy-path` | Ctrl+Shift+C | System clipboard | — | Paste path in Notepad | `MANUAL` |
| `ops.conflict` | Probe + Skip/Replace/Keep Both | `ConflictDialog` + `DropDestination` | `DropDestination` tests + packaged file-op smoke | Paste onto existing name | `PASS` |
| `ops.progress` | Transfer manager + per-transfer cancel | `TransferManagerViewModel` + `TransferProgressWindow` | FileOps progress + manager tests + packaged file-op smoke | Multiple large copies | `PASS` |
| `ops.escape-progress` | Escape hides UI, no cancel | Escape stack | — | Escape during copy | `MANUAL` |
| `ops.copy-to-pane` | Ctrl+Alt+C | `CopyOrMoveToOtherPaneAsync` | Context ID test | Dual-pane copy | `MANUAL` |
| `ops.move-to-pane` | Ctrl+Alt+M | `CopyOrMoveToOtherPaneAsync` | Context ID test | Dual-pane move | `MANUAL` |
| `ops.pack` | Pack into folder | `PackIntoFolderAsync` | — | Pack selection | `MANUAL` |
| `ops.unpack` | Unpack folder, or several at once with a question when names collide | `UnpackFoldersAsync` | `UnpackPlannerTests`, `UnpackTextTests`, `UnpackFoldersTests` | Unpack three folders that share a file name | `MANUAL` |
| `ops.undo` | Ctrl+Z copy/move | `UndoStack` | `UndoStackTests` | Undo paste | `PASS` |
| `ops.redo` | Ctrl+Y / Ctrl+Shift+Z | `UndoStack` | `UndoStackTests` | Redo | `PASS` |
| `ops.op-history` | Full retry log | `OperationLog` + Retry selected transfer in the history dialog (`ShowOperationHistoryAsync`) | `ExplorerWorkspaceTests` (`RememberOperation_StoresStatusNewestFirstAndCapsHistory`), `OperationHistoryFormatterTests`; no automated test of the retry | Palette → history | `PASS` |
| `ops.clipboard-history` | Ctrl+Shift+V | `ClipboardHistory` | `ClipboardHistoryTests` | Palette → clipboard history | `PASS` |
| `ops.drop-internal` | Intra-app move/copy | Drag handlers | `DropDestination` + packaged drop-target smoke | Drag between panes | `PASS` |
| `ops.drop-external` | OS drop copies in | `StorageItems` | `DropDestination` + packaged drop-target smoke | Drop from Explorer | `PASS` |
| `ops.archive-aware-io` | Copy/move inside archive VFS | Service/core | Core tests via Rust | Copy inside zip | `MANUAL` |

---

## 7. Command palette, menus, shortcuts, chrome

In the Automated column of this table, "Catalog" and "Catalog test" mean `AppCommandCatalogTests` together with `CommandIdConsistencyTests` (every catalog command has a handler, every context menu id routes). "Dual-pane tests", here and in §4, means `DualPaneAndTabsTests`. "Shortcut map" and "Shortcut tests" mean `KeyboardShortcutMapTests`.

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `ui.command-palette` | Ctrl+Shift+P | Overlay + `AppCommandCatalog` | `AppCommandCatalogTests` | Open; run Refresh | `PASS` |
| `go-home` | Palette Go Home | Catalog + handler | Catalog test | — | `PASS` |
| `go-recycle-bin` | Palette Recycle Bin | Catalog + handler | Catalog + workspace tests | Open Recycle Bin | `PASS` |
| `restore-selected` | Restore Recycle Bin selection | Catalog + handler | Catalog test | Restore from Bin | `PASS` |
| `empty-recycle-bin` | Empty Recycle Bin | Catalog + handler | Catalog test | Empty Bin | `PASS` |
| `go-back` `go-forward` `go-up` | Palette history navigation | Catalog + handler | Catalog test | Alt+Left/Right/Up | `PASS` |
| `focus-path` | Focus path bar | Catalog + handler | Catalog test | Ctrl+L / Alt+D | `PASS` |
| `refresh` | Palette/F5 | Handler | Catalog | F5 | `PASS` |
| `copy` `cut` `paste` | Palette clipboard | Handlers | Catalog + clipboard tests | — | `PASS` |
| `copy-path` | Palette copy path | Catalog + handler | Catalog test | Ctrl+Shift+C; paste the path in Notepad | `PASS` |
| `clipboard-history` | Palette | `ClipboardHistory` | Catalog + tests | — | `PASS` |
| `operation-history` | Palette | `OperationLog` retry | Catalog + workspace | — | `PASS` |
| `transfers` | Palette opens transfer manager | `TransferProgressWindow` | Catalog + manager tests | Close and reopen while copying | `PASS` |
| `background-transfers` | Switch to the supervised transfer workspace | `BackgroundActivation`, `BackgroundTransferWindow` | `BackgroundEngineTests` | Confirm the switch, reopen Explorer and drain | `MANUAL` |
| `clear-recent-history` | Palette clears recents | `ClearRecentHistoryAsync` | Catalog test | — | `PASS` |
| `undo` `redo` | Palette | Undo stack | Tests | — | `PASS` |
| `delete` `delete-permanent` `rename` `new-folder` `new-file` `new-shortcut` | Palette | Dialogs | Catalog | — | `PASS` |
| `advanced-rename` | Palette | Find/replace/number | Catalog + rename tests | — | `PASS` |
| `edit-metadata` | Edit dates and attributes | `MetadataDialog` | `MetadataEditTests`, desktop smoke | Review and undo | `PASS` |
| `checksums` | Create or verify checksum lists | `ChecksumWindow` | `ChecksumManifestTests`, desktop smoke | Portable SHA-256 and SHA-512 | `PASS` |
| `view-archive` | Archive inspection | `ArchiveViewerDialog` | `ArchiveReviewTests` and desktop smoke | Search mapped output names | `PASS` |
| `create-archive` | Palette | Dialog | Catalog | — | `MANUAL` |
| `terminal` | Palette / ``Ctrl+` `` (F4 in the retired app) | IPC | Catalog | ``Ctrl+` `` | `MANUAL` |
| `preview` | Toggle preview | Handler | Catalog | — | `MANUAL` |
| `toggle-hidden` | Show or hide hidden files | Handler + workspace setting | Catalog test | Ctrl+H | `PASS` |
| `toggle-side-menu` | Toggle sidebar | Handler | Catalog test | — | `PASS` |
| `sidebar-wider` | Widen the sidebar by one step | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `sidebar-narrower` | Narrow the sidebar by one step | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `preview-wider` | Widen the preview pane by one step | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `preview-narrower` | Narrow the preview pane by one step | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `pane-divider-left` | Move the divider between the panes one step left | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `pane-divider-right` | Move the divider between the panes one step right | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `panel-larger` | Enlarge the docked plugin panel by one step | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `panel-smaller` | Shrink the docked plugin panel by one step | Handler + UI setting | Resize command tests; `typing-and-columns` smoke (sidebar) | — | `PASS` |
| `dual-pane` | Toggle | Handler | Dual-pane tests | F6 | `PASS` |
| `switch-pane` | Switch active pane | Catalog + shortcut handler | Catalog test | Tab in dual pane | `PASS` |
| `close-left-pane` | Close left pane | Palette + handler | `DualPaneAndTabsTests` (`CloseLeftPane_PromotesRightPane`) | Dual pane | `PASS` |
| `copy-to-pane` `move-to-pane` | Copy or move the selection to the other pane | Catalog + handler (`CopyOrMoveToOtherPaneAsync`) | Catalog test | Ctrl+Alt+C / Ctrl+Alt+M in dual pane | `PASS` |
| `compare-to-pane` | Compare the selection with the other pane's folder, through their subfolders, without copying (added after the migration) | Catalog + handler (`CompareWithOtherPaneAsync`) | Catalog test, `TransferComparisonShapeTests` | Compare with other pane… in dual pane: a Transfers row, then the result dialog | `MANUAL` |
| `profile-import` | Review and import a profile as a new copy | Profile manager and palette | `ProfileTransferTests` | Check tab locations before importing | `PASS` |
| `profile-manage` | Manage workspace profiles | Profiles dialog | Profile workspace tests | Open manager | `PASS` |
| `profile-save` | Save current workspace profile | Save dialog | Profile workspace tests | Save profile | `PASS` |
| `profile-standard` `profile-developer` `profile-photos` `profile-transfer` `profile-minimal` | Apply built-in profiles | Profile command handlers | Profile workspace tests | Apply each built-in | `PASS` |
| `view-details` `view-list` `view-tiles` `view-content` | Palette display style commands | Handler applies file-list presentation | Catalog test | Switch each view | `MANUAL` |
| `icon-size-small` `icon-size-medium` `icon-size-large` `icon-size-extra-large` `icon-size-huge` | Palette icon size commands | Handler updates file-list icon size | Catalog test | Change each icon size | `MANUAL` |
| `new-window` | Independent window | `MainWindow.Windows` | `SmokeWindowTabsAsync` | Ctrl+N, move a tab and check both windows | `PASS` |
| `link-panes` `ctx-link-panes` | Pair locations for relative navigation | `ExplorerWorkspace.LinkedPanes` | `LinkedPanesTests`, `SmokeLinkedPanesAsync` | Ctrl+Shift+L, open a directory present on just one side | `PASS` |
| `windows-menu` `ctx-windows-menu` | Explorer verbs for a selection or background | Isolated `ShellMenuHost` | UI smoke enumerates both menus | Invoke a third-party shell action by hand | `MANUAL` |
| `unfinished-transfers` | Review work interrupted by a restart | `SavedTransfersDialog` | `TransferQueueStoreTests`, `SmokeRestartQueueAsync` | Resume a paused file and a queued batch | `PASS` |
| `home-dashboard` `ctx-home-dashboard` | Show and customize Home | `HomeView` | `HomePreferencesTests`, `SmokeHomeAsync` | Ctrl+Alt+H, hide a section and reopen Home | `PASS` |
| `memory-performance` | Set the session memory budget | `SessionMemoryDialog` | `SessionCachePolicyTests` and WinUI smoke | Disable, clear and re-enable the caches | `PASS` |
| `space-map` `ctx-space-map` | Explore logical disk space | `SpaceMapDialog` | `SpaceMapTests`, WinUI smoke | Drill down and reveal a file | `PASS` |
| `workflows` `ctx-workflows` `ctx-workflows-menu` | Define and run commands on selected paths | `WorkflowDialog` | `WorkflowTests`, WinUI smoke with argument recorder | Ctrl+Alt+W, review and run a saved workflow | `PASS` |
| `plugin-marketplace` `ctx-marketplace` | Inspect, install and remove local packages | `MarketplaceDialog` | `PluginMarketplaceTests`, `SmokeMarketplaceAsync` | Decline then grant consent in a temporary profile | `PASS` |
| `sync-folders` `ctx-sync-folders` | Preview and run a saved folder pair | `SyncDialog` | `SyncPlanTests`, `SyncScaleTests` and WinUI smoke | Review changed files and preserve both versions | `PASS` |
| `find-files` `ctx-find-files` | Name masks, regular expressions, text and exclusions | `FindFilesDialog` | Search tests | Ctrl+Alt+F and inspect the matching line | `PASS` |
| `search-everywhere` `ctx-search-everywhere` | Find a filename across indexed locations | `SearchEverywhereDialog` | `FileNameCatalogTests`, `ListingViewIpcTests` | Ctrl+Shift+F, reveal a result without filtering the folder | `PASS` |
| `search` | Focus find in folder | Handler | Catalog | Ctrl+F | `MANUAL` |
| `filter` | Focus filter list | Handler | Catalog | Overflow filter | `MANUAL` |
| `quick-look` | Space | Handler | Catalog + source-shape guard | Space | `PASS` |
| `find-tab` | Find open tabs in both panes by path, label, status or color | `TabSearchDialog` | Tab options and navigation tests | Ctrl+Alt+T and switch panes | `PASS` |
| `open-selected-tab` `open-other-pane` `reopen-closed-tab` | Tab and pane open commands | Catalog + handlers | Tab workspace tests | Ctrl+Enter / reopen tab | `PASS` |
| `go-to-link-target` | Open a link's target, selecting a file link's target | Catalog + handler + `ExplorerWorkspace.GoToLinkTargetAsync` | `GoToLinkTargetTests`, `LinkPresentationTests` | Select a junction, Go to link target | `MANUAL` |
| `create-link` | The Create link dialog (also New > Link...) | Catalog + handler + `FileOperationDialogService.PromptAndCreateLinkAsync` | `LinkDialogRulesTests` | Create a junction to a folder | `MANUAL` |
| `transfer-to` `ctx-transfer-to` | Copy to multiple folders or move to one | `TransferDestinationsDialog` | `TransferDestinationTests` | Check space and submit independent transfers | `PASS` |
| `file-parts` `ctx-file-parts` | Split, check and join numbered files | `FilePartsWindow` | `FilePartsTests`, desktop smoke | Per-part and whole-file SHA-256, no overwrite | `PASS` |
| `view-file` `ctx-view-file` | Read large files by offset in text or hex | `FileInspectorWindow` | `FileInspectorTests` | Search across blocks, jump and follow end | `PASS` |
| `export-file-list` | Export selected rows or a whole view | `FileListReportDialog` | `FileListReportTests` | Desktop smoke for selected paths and whole-list JSON | `PASS` |
| `paste-as-file` | Preview text, path lists and PNG images as new files | `PasteDocumentDialog` | `ClipboardDocumentTests`, `UndoRobustnessTests` | Desktop smoke with private WinRT packages | `PASS` |
| `paste-as-hard-link` `paste-as-symbolic-link` `paste-as-junction` | Paste as from the palette | Catalog + handlers | `LinkPasteTests`, `UndoCreateLinkTests` | Copy a file, Paste as hard link | `MANUAL` |
| `properties` | Properties | Dialog | Catalog + properties source-shape guard | — | `PASS` |
| `folder-properties` | Current folder properties | Dialog (shared with `properties`) | Catalog + `ContextMenuBuilderTests` + source-shape guard | Blank-space menu > Properties | `PASS` |
| `shortcut-for-selected` | Create shortcut to the selected item | Shortcut dialog with target pre-filled | Catalog + `ContextMenuBuilderTests` + source-shape guard | Right-click item > Create shortcut | `PASS` |
| `rate-files` | Edit rating and note | `RatingDialog` | `FileAnnotationsTests`, desktop smoke | Edit and undo | `PASS` |
| `find-annotations` | Find ratings, notes and labels | `ReviewCatalogDialog` | Desktop smoke | Find and collect items | `PASS` |
| `manage-labels` | Manage labels | `LabelsDialog` | Desktop smoke | Names, colors and removal | `PASS` |
| `color-label` | Edit labels | `TagPickerDialog` | Desktop smoke | Mixed assignments and undo | `PASS` |
| `clear-tag-filter` | Clear active tag filter | Sidebar Tags + command handler | Catalog + source-shape guard | Click a tag, clear it | `PASS` |
| `save-smart-folder` | Save the current search as a smart folder | Command handler (`SaveSearchAsSmartFolderAsync`) | Catalog test | Search, run the command, open the smart folder | `MANUAL` |
| `bookmark-folder` | Bookmark current folder | Workspace places | Catalog + places tests | Ctrl+B | `PASS` |
| `select-by-rule` `invert-selection` | Select filtered files or invert the active selection | Rule dialog and commands | `SelectionRuleTests`, professional smoke | Check Ctrl+Shift+A and Ctrl+I | `PASS` |
| `file-collections` | Open and manage file collections | `CollectionsDialog` | `FileCollectionTests`, desktop smoke | Check availability and relink | `PASS` |
| `collect-selection` | Add selection to a collection | `MainWindow.Collections` | `FileCollectionTests`, desktop smoke | Preserve full paths | `PASS` |
| `collect-results` | Save filtered results | `PaneContextBar` | `ResultProjectionTests`, desktop smoke | Preserve filtered order | `PASS` |
| `remove-from-collection` | Remove references | `MainWindow.Collections` | `FileCollectionTests`, desktop smoke | Retain originals | `PASS` |
| `flat-view` | Recursive pane, filter and sort | `SearchViewModel`, `PaneContextBar` | `ResultProjectionTests`, professional desktop smoke | Review duplicate names and return | `PASS` |
| `toggle-folder-tree` | Anchored folder tree in sidebar | `FolderTreeController` | `FolderTreeTests`, professional desktop smoke | Expand and collapse a branch | `PASS` |
| `display-rules` | Calculated columns, row spacing and highlights | `DisplayRulesDialog` | `DisplayRulesTests`, professional desktop smoke | Try sorting a size formula | `PASS` |
| `compare-files` | Inspect two files in a pane or across panes | `FileComparisonView` | `ComparisonDocumentTests`, sync desktop smoke | Search and review differences | `PASS` |
| `folder-metrics` | Metrics | Dialog | Catalog | — | `MANUAL` |
| `disk-cleanup` | Cleanup | Dialog | Catalog | — | `MANUAL` |
| `duplicate-checker` | Duplicates | Dialog | Catalog | — | `MANUAL` |
| `plugin:com.sumafile.remote:ftp-sftp-manager` | FTP/SFTP manager (plugin command; palette and toolbar overflow) | Plugin command routed through `PluginManager` | `RemotePluginBackendTests`; the `remote` UI smoke | Open manager | `MANUAL` |
| `settings` | Settings | Dialog | Catalog | Ctrl+, | `MANUAL` |
| `customize-toolbar` `toggle-toolbar-labels` | Toolbar customization | Pane More toolbar submenu + Settings Toolbar page | Catalog + `ContextMenuBuilderTests` | More > Toolbar | `PASS` |
| `command-palette` | Open command palette | Handler | Catalog test | Ctrl+Shift+P | `PASS` |
| `keyboard-help` | F1 | `HelpWindow` | `HelpCatalogTests`, desktop smoke | Search current and customized shortcuts | `PASS` |
| `task-guide` | Home and command palette | `HelpWindow` | `HelpCatalogTests`, desktop smoke | Find instructions and open a related tool | `PASS` |
| `git-panel` `git-refresh` `git-fetch` `git-pull` `git-push` `git-commit` `git-stage-selected` `git-unstage-selected` `git-discard-selected` `git-diff-selected` | Palette | Moved to the Git plugin in phase 4 as `plugin:com.sumafile.git:<id>` (§2.7) | `GitPluginManifestTests`; `AppCommandCatalogTests` (no core `git-*`) | See §2.7 | `PASS` |
| `ctx-open` | Context Open | `ContextMenuBuilder` | `ContextMenuBuilderTests` | Right-click | `PASS` |
| `ctx-open-tab` `ctx-open-other-pane` | Context folder navigation | `ContextMenuBuilder` + handler | `ContextMenuBuilderTests` | Right-click folder | `PASS` |
| `ctx-go-to-target` | Go to link target, on one link that is not a drive mounted here | `ContextMenuBuilder` + alias | `ContextMenuBuilderTests` | Right-click a junction | `MANUAL` |
| `ctx-paste-as-file` | Paste as file into the current or selected folder | `ContextMenuBuilder` + `PasteAsFileAsync` | `ContextMenuBuilderTests` | Check the selected destination | `PASS` |
| `ctx-paste-as` `ctx-paste-as-hard-link` `ctx-paste-as-symbolic-link` `ctx-paste-as-junction` | Paste as a link of each copied item, a reason on an item that fits none | `ContextMenuBuilder` + aliases + `PasteAsLinksFromClipboard` | `ContextMenuBuilderTests`, `LinkPasteTests` | Copy a folder, Paste as junction | `MANUAL` |
| `ctx-open-with` `ctx-open-with-app-` `ctx-open-with-choose` | Open With | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-preview` | Quick Look | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-send-to-menu` `ctx-tools-menu` `ctx-archive-menu` | Grouped context menu sections | Builder | `ContextMenuBuilderTests` | Right-click file/folder | `PASS` |
| `ctx-toolbar-menu` `ctx-toggle-toolbar-labels` `ctx-customize-toolbar` | Pane More toolbar shortcuts | Builder + handlers | `ContextMenuBuilderTests` | More > Toolbar | `PASS` |
| `overflow-tools-menu` | Pane More Tools submenu (history, cleanup, terminal) | Builder | `ContextMenuBuilderTests` | More > Tools | `PASS` |
| `ctx-compare` | Compare | Builder | `ContextMenuBuilderTests` | Two files | `PASS` |
| `ctx-terminal` | Terminal | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-powershell-admin` | Admin PS | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-collection-add` | Add to collection | Tools | `ContextMenuBuilderTests` | Selection | `PASS` |
| `ctx-collection-remove` | Remove from collection | Tools | `ContextMenuBuilderTests` | Collection selections only | `PASS` |
| `ctx-collections` | File collections | Tools | `ContextMenuBuilderTests` | Background | `PASS` |
| `ctx-edit-metadata` | Edit dates and attributes | Tools | `MetadataEditTests` | Selected files and folders | `PASS` |
| `ctx-export-file-list` | Export file list | Tools | `UiAuditSprint4Tests` | Selection or list | `PASS` |
| `ctx-checksums` | Create or verify checksums | Tools | `ChecksumManifestTests` | Selection or list | `PASS` |
| `ctx-rate-files` | Edit rating and note | Builder | `FileAnnotationsTests` | Selected files and folders | `MANUAL` |
| `ctx-color-label` | Color label | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-folder-metrics` | Metrics | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-cleanup` | Cleanup | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-duplicates` | Duplicates | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-rename` | Rename | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-create-shortcut` | Create shortcut to selection | Builder + handler | `ContextMenuBuilderTests` | Right-click item | `PASS` |
| `ctx-advanced-rename` | Advanced rename | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-copy` `ctx-cut` `ctx-paste` | Clipboard | Builder | `ContextMenuBuilderTests` for `ctx-copy` and `ctx-paste`; `CommandIdConsistencyTests` routes `ctx-cut` | — | `PASS` |
| `ctx-copy-path` | Copy full path | Builder + handler | `ContextMenuBuilderTests` | Paste path in Notepad | `PASS` |
| `ctx-bookmark` | Bookmark selected folder | Builder + handler | `ContextMenuBuilderTests` | Right-click folder | `PASS` |
| `ctx-copy-to-pane` `ctx-move-to-pane` | Other pane | Builder | `ContextMenuBuilderTests` | Dual pane | `PASS` |
| `ctx-compare-to-pane` | Other pane: compare without copying (added after the migration) | Builder | `ContextMenuBuilderTests` | Dual pane | `MANUAL` |
| `ctx-plugin-menu` | Plugin context menu groups (`ctx-plugin-menu:<pluginId>`) | Builder | `ContextMenuBuilderTests` | Right-click with the Hello fixture enabled | `PASS` |
| `ctx-close-dual-pane` | Close right pane | Builder + handler | `ContextMenuBuilderTests` | F6 or pane menu | `PASS` |
| `ctx-close-left-pane` | Close left pane | Builder + handler | `ContextMenuBuilderTests` | Dual pane | `PASS` |
| `ctx-pack` `ctx-unpack` | Pack/unpack | Builder | `ContextMenuBuilderTests` for `ctx-unpack` (any number of folders, its label); `UnpackFoldersShapeTests` for the window and the question; `CommandIdConsistencyTests` routes `ctx-pack` | — | `PASS` |
| `ctx-compress` | Compress | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-view-archive` | Inspect contents for one archive | Builder | `ContextMenuBuilderTests` | Archive | `PASS` |
| `ctx-extract` `ctx-extract-folder` `ctx-extract-to` | Extract items of the Archive submenu (`ctx-archive-menu`), shown for archives | Builder | `ContextMenuBuilderTests` | Archive | `PASS` |
| `ctx-delete-recycle` `ctx-delete-permanent` | Delete and Delete permanently, as top-level items | Builder | `ContextMenuBuilderTests` | Delete / Shift+Delete | `PASS` |
| `ctx-info` | Properties | Builder | `ContextMenuBuilderTests` | — | `PASS` |
| `ctx-refresh` | Refresh (blank-space menu) | Builder + alias to `refresh` | `ContextMenuBuilderTests` | Right-click blank space | `PASS` |
| `ctx-folder-info` | Current folder properties (blank-space menu) | Builder + alias to `folder-properties` | `ContextMenuBuilderTests` | Right-click blank space | `PASS` |
| `ctx-restore` | Restore Recycle Bin item | Recycle context menu | `ContextMenuBuilderTests` | Restore | `PASS` |
| `ctx-empty-recycle-bin` | Empty Recycle Bin | Recycle context / more menu | `ContextMenuBuilderTests` | Empty Bin | `PASS` |
| `ctx-git-menu` `ctx-git-panel` `ctx-git-refresh` `ctx-git-diff` `ctx-git-stage` `ctx-git-unstage` `ctx-git-discard` `ctx-git-fetch` `ctx-git-pull` `ctx-git-push` `ctx-git-commit` | Git context menu | Retired in phase 4: the Git plugin's context-menu group (`ctx-plugin-menu:com.sumafile.git`) replaces it (§2.7) | `ContextMenuBuilderTests` (no `ctx-git-*`); `GitPluginManifestTests` | Right-click changed file in repo | `PASS` |
| `keys.path.focus` | Ctrl+L / Alt+D | Accelerators | `KeyboardShortcutMap` | Focus path | `PASS` |
| `keys.nav` | Alt+arrows, Backspace (Back in WinUI, parent in the retired app), F5 | Accelerators | Shortcut map | — | `PASS` |
| `keys.file` | F2 Del Shift+Del Ctrl+C/X/V. Ctrl+N was New file in the retired app; in WinUI it opens a new tab and New text document has no default key | Accelerators | Shortcut map | — | `PASS` |
| `keys.tabs` | Ctrl+T/W/Tab | Accelerators | Dual-pane tests | — | `PASS` |
| `keys.panes` | F6 Alt+1/2 Ctrl+Alt+C/M | Accelerators | Dual-pane tests | — | `PASS` |
| `keys.escape-order` | Full overlay stack | Partial (palette, path, progress hide, search, filter, selection) | — | Escape through each overlay | `MANUAL` |
| `keys.help.ctrl` | Ctrl+? (Ctrl+/ in WinUI) | `help.keyboard` defaults F1 and Ctrl+/ in `KeyboardShortcutMap` | Shortcut map | Ctrl+/ | `PASS` |
| `keys.shortcut-overrides` | Settings remaps | `ApplyOverrides` + persisted map | Shortcut tests | — | `PASS` |
| `ui.theme` | Dark/light | ThemeDictionaries + settings | NormalizeTheme test | Switch theme | `MANUAL` |
| `ui.status` | Count / selection size / path | `StatusBarFormatter` | Formatter tests | Select files | `PASS` |
| `ui.empty-loading` | Empty / loading overlays | `UpdateEmptyStates` | — | Empty folder | `MANUAL` |
| `ui.a11y` | Automation names | XAML + tab/crumb names | — | Inspect with Accessibility Insights | `MANUAL` |
| `ui.window` | Window size and title (1200×800 in the retired app) | `MainWindow` constructor: 1280×840, title SumaFile | `smoke:winui` checks the title; no automated check of the size | — | `PASS` |

---

## 8. Settings, persistence, updater, packaging

| ID | Feature | WinUI verification | Automated | Manual | Status |
| --- | --- | --- | --- | --- | --- |
| `set.theme` | Theme | Settings Appearance | Save/load | — | `MANUAL` |
| `set.showHidden` | Hidden files | Toggle | Workspace `SetShowHidden` | — | `PASS` |
| `set.confirmDelete` | Ask before moving to the Recycle Bin. The retired app's useTrash setting has no WinUI counterpart: Delete goes to the Recycle Bin and Shift+Delete deletes permanently | Settings Behavior (`ConfirmDeleteSwitch`) | `WorkspaceSettingsStoreTests` (`SaveAndLoadAsync_RoundTripsSettingsPlacesAndColumnWidths`) | Turn it off; Delete moves a file without a prompt | `MANUAL` |
| `set.keepFoldersOnTop` | Folders on top vs mixed sort | Settings Behavior | `EntryPresentationTests` | Toggle; sort by name | `PASS` |
| `set.startLocation` | home/last/custom | Settings Navigation | `ResolveStartPath` | — | `PASS` |
| `set.openInNewTab` | Open in tab | `OpenPathAsync` opens a tab | Workspace | Toggle; open folder | `PASS` |
| `set.enableGit` | Git integration | Moved in phase 4: Settings > Plugins > Git > `enabled`, migrated from `enableGitIntegration` (§2.7 `git.disable`); core no longer reads or writes the key | `SaveAsync_NoLongerWritesEnableGitIntegration`; §2.7 tests | Disable Git; panel/actions disappear and no status calls run | `PASS` |
| `set.showFolderSizes` | Folder sizes | `FillFolderSizesAsync` | Workspace | Enable folder sizes | `PASS` |
| `set.columnPreset` | Column preset | `ApplyPreset` | `ColumnLayout` | Change preset | `PASS` |
| `persist.workspace` | Tabs/dual/sort | `workspace-layout` | Restore test | Relaunch | `PASS` |
| `persist.appdata` | `%APPDATA%\com.simplefile.desktop` | `settings_store::app_data_dir` in `crates/simplefile-core` | Core `settings_store` tests (`metadata_db_path_prefers_stable_compatibility_folder`) | Tags survive | `PASS` |
| `persist.startup-log` | `%LOCALAPPDATA%\SumaFile\startup.log` | Written by the App (`App.LogCrash`): launch stages and unhandled exceptions. The service has no panic log; its stderr goes to `service.log` in the same folder (`BackendSession`) | No automated test | Force a parse error | `PASS` |
| `upd.latest-json` | Retired Tauri `latest.json` | Replaced by `latest-winui.json`; the shipping updater is WinUI | — | — | `WAIVED` |
| `upd.latest-winui` | `latest-winui.json` | `write-latest-winui.mjs` | `check:updater` / packaging | — | `PASS` |
| `pkg.tauri` | Retired Tauri NSIS/MSI/`latest.json` | Replaced by WinUI packagers; the Tauri packagers are removed | — | — | `WAIVED` |
| `pkg.winui-portable` | `x64-winui-portable.zip` | `build-winui-release.ps1` | Packaging check + `smoke:winui` | Unzip and launch | `PASS` |
| `pkg.winui-nsis` | `x64-winui-setup.exe` | NSIS script | Packaging check + `smoke:winui-installer` on CI | — | `PASS` |
| `pkg.winui-msi` | `x64-winui.msi` | WiX `Product.wxs` | Packaging check + `smoke:winui-msi` on CI | — | `PASS` |
| `pkg.winui-upgrade` | Previous NSIS to new NSIS | `smoke-winui-upgrade.ps1` | `smoke:winui-upgrade` on CI | — | `PASS` |
| `pkg.legacy-keep` | Retired Svelte/Tauri packagers | Removed after gate close; retirement completed | Retirement record | — | `WAIVED` |

---

## 9. Automated check matrix

| Check | What it gates |
| --- | --- |
| `npm run check:winui-parity-gate` | This file names every service command, ctx id, palette id and emitted event, and has no required open row |
| `npm run check:ipc-schema` | 82 commands + events vs Rust/C# |
| `npm run check:winui` | xUnit (SimpleFile.Tests): workspace, dual-pane, IPC, file ops, menus, plugins |
| `npm run check:winui-packaging` | NSIS/WiX/scripts/workflows |
| `npm run check:updater` / `check:workflows` | WinUI updater + installer artifacts |
| `npm run check:rust` | rustfmt, the tests of every workspace crate and plugin backend, clippy |
| `npm run smoke:winui` | Payload exe title + service process |
| `npm run smoke:winui-file-ops` | Packaged service copy/move/conflict/drop-target/progress |
| `npm run smoke:winui-msi` / `smoke:winui-installer` / `smoke:winui-upgrade` | Installer extract/install/upgrade (CI) |

---

## 10. Manual desktop checks

Use a clean folder with mixed files (txt, png, zip), a git repo, and a large folder if possible.

1. Launch `dist\winui\payload\SumaFile.exe`. Title is **SumaFile**. Home lists.
2. Quick Access: Desktop, Downloads, Documents, Pictures, Home.
3. Breadcrumb click; path edit Enter/Escape; Up at drive root is a no-op.
4. F6 dual pane; Alt+2; sidebar Desktop opens on the **right** only.
5. Ctrl+T / Ctrl+Tab / Ctrl+W / middle-click tab; relaunch restores tabs.
6. Multi-select, copy, paste, conflict Skip/Replace/Keep Both, Undo/Redo. Packaged contract: `npm run smoke:winui-file-ops`.
7. Delete (trash) and Shift+Delete; confirm setting off/on.
8. Drag between panes (move) and Ctrl-drag (copy); drop from Explorer (copy).
9. Search current folder; cancel; Escape clears search.
10. Right-click: Open, Open With, Quick Look, Compress, Extract, Pack, tags.
11. Preview pane: text, image, checksums, compare two files.
12. Settings: theme light/dark, show hidden, start last/custom, the archive support text on the Tools page, Check for updates. Confirm the offered version or the “No newer version found” result.
13. Smart folder: save current search, open it, delete it.
14. ``Ctrl+` `` terminal; F1 help; Ctrl+Shift+P command palette.
15. Watcher: create a file in Explorer; list refreshes.
16. Close app; confirm `simplefile-service` exits.
17. FTP/SFTP plugin (`com.sumafile.remote`), the four `MANUAL` rows of §2.6: `remote.ftp` (plain FTP after the consent, and anonymous login, against a real FTP server), `remote.ftps` (the same steps against a real FTPS server), `remote.sftp-key` (connect with a private key file; with a saved passphrase, reconnect without retyping it) and `remote.sftp-agent` (connect through a running OpenSSH agent or Pageant).
