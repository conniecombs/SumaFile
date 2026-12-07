# SumaFile Full-Codebase Bug Audit — 2026-12-05

> **Audit baseline:** Commit `fdedf2f` (2026-12-05).  
> **Scope:** Full read-only bug hunt across all Rust workspace crates (`simplefile-core`, `simplefile-ipc`, `simplefile-service`, `sumafile-transfer`, `sumafile-plugin`, `sumafile-media`, `sumafile-media-client`, `sumafile-video`, `sumafile-imaging`), all WinUI 3 / .NET projects (`SimpleFile.App`, `SimpleFile.Core`, `SimpleFile.Ipc`, `SimpleFile.PluginHost`, `SimpleFile.PluginSdk`), and all bundled plugins (`plugins/git`, `plugins/remote`, `plugins/sevenzip`).  
> **Criteria:** Concrete, directly verified defects only (security, data loss/corruption, crashes/panics, deadlocks/races, broken features, resource leaks). Style nits and speculative issues are excluded.

---

## Summary

| Severity | Count | Focus Areas |
| :--- | :---: | :--- |
| **Critical** (`B1–B7`) | 7 | Command injection, signature-check bypass, named-pipe impersonation/TOCTOU, sparse multi-stream silent corruption, archive self-inclusion data loss, remote whitespace path corruption, retried Move deleting skipped source files |
| **High** (`B8–B21`) | 14 | UTF-8 slice panic on delete, archive open/reveal temp deletion race, Windows symlink/junction `is_dir()` misclassification, app-wide `DialogHost.Gate` deadlock, drag-drop `Skip(1)` path drop, recursive Advanced Rename failure, `batch_rename` rollback failure, stopped-transfer retry overwriting conflict choices, dual-pane listing corruption, MP4 parser panics & wrong offsets, Smart Folder drift wipe & search cancel race, 0-byte duplicate trash disabled, Settings window wedging, stale path-suggestion flyout |
| **Medium** (`B22–B37`) | 16 | Transfer kept-file & cache/label bugs, IPC/service concurrency & blocking-loop bugs, TAR/ZIP/Recycle Bin/Updater/TIFF defects, Git/Remote/SevenZip/PluginHost defects |
| **Total** | **37** | All items open as of 2026-12-05; all verified and closed on 2026-12-07, see [Verification and fixes](#verification-and-fixes-2026-12-07) |

---

## Verification and fixes (2026-12-07)

Each of the 37 items was checked against the code at `fdedf2f` before anything was changed. 34 were real at least
in part and are fixed on `WorkingBranch`, each with a test that failed first. Three more (B2, B5, B12) are in the
code as described but cannot be reached today; they are closed as well. The rest of this document is the audit as
written; where a claim did not hold, the table says so.

**What has run:** the fixes were built and tested on Linux, and the Rust code was type-checked for Windows. The
Rust tests that need Windows (junctions, named pipes, the real `7za.exe`, the installer's version resource) ran in
CI run 47871583605 on `65358f5`. That run found one error in a fix: the owner check added for B3 refused an
elevated service's own plugin pipes (corrected in `c6cbb8c`), and one source check that took a query from B10 for
a change to the disk (`3b4d222`). **Not yet run:** the WinUI app and Remote window are not compiled on Linux, and
their job was skipped in that run because the Rust job failed. They are compiled for the first time in the CI of
the push that carries `c6cbb8c`.

| Item | Verdict | Fixed in | What did not hold, or what else was found |
| :--- | :--- | :--- | :--- |
| B1 | Confirmed | `8dc44f8` | |
| B2 | The code is as described; not reachable today | `4b53629` | No bundled plugin is signed and the plugin folder is per user. The guard is in place for when one is. |
| B3 | Partly | `7f300c8`, `c6cbb8c` | The plugin pipe client had no owner check (a window after a backend exits). The service pipe's DACL window allows a denial of service only. Found in addition: the app connected to the service's pipe without checking who serves it. |
| B4 | Confirmed | `2ccee34` | |
| B5 | The code is as described; not reachable from the UI | `b7dfeb8` | Only undo and redo reach it. |
| B6 | Confirmed | `827b924` | |
| B7 | Confirmed | `9344748` | |
| B8 | Confirmed | `90dd2fb` | The panic was caught and came back as an error; nothing crashed. |
| B9 | Confirmed | `86efc66` | |
| B10 | Confirmed, four sites | `86efc66` | |
| B11 | Confirmed | `a219b82` | |
| B12 | The parser is wrong as described; not reachable | `4b53629` | A drop always carries storage items, so the text branch never ran. The parser moved to Core with tests. |
| B13 | Confirmed | `90dd2fb` | It failed safely: nothing was renamed. |
| B14 | Confirmed | `90dd2fb` | |
| B15 | Partly | `9344748` | Leaving the file that met the full drive out of `settled` is intended. The defect was a conflict counted as pending, which replaced the user's answer on Retry. |
| B16 | Partly, low | `4b53629` | |
| B17 | (1) partly, (2) confirmed, (3) partly | `90dd2fb` | (1) panics only with a timescale of 1, and the panic was caught. |
| B18 | Confirmed, both | `849b48d` | |
| B19 | Confirmed | `7e33873` | |
| B20 | Partly | `7e33873` | |
| B21 | Confirmed | `7e33873` | |
| B22 | Confirmed | `b7dfeb8` | |
| B23 | Confirmed | `b7dfeb8` | |
| B24 | Confirmed | `1d62a8f` | |
| B25 | Confirmed | `2d79e00` | |
| B26 | (1) confirmed, (2) no defect in effect | `4c6ec38` | (1) reproduced: a stress test left one of 227 calls waiting until the client was disposed. (2) a call that is being written while the client is disposed fails either way; only the exception differs. |
| B27 | Confirmed | `f9afa45` | The `batch_rename` deadlock on an archive path does not exist. |
| B28 | Partly | `b7dfeb8` | The map grew by about 100 to 200 bytes per folder listed. |
| B29 | Confirmed | `838b168` | |
| B30 | Confirmed, all three | `90dd2fb` | |
| B31 | (1) confirmed, (2) not a bug, (3) not a bug; manifest partly | `b7dfeb8`, `7829e70` | (2) the zip reader enforces the declared size. (3) only x64 is built and published. The unsigned manifest allowed a downgrade to an older signed installer; the installer's own version is now compared with the manifest's. |
| B32 | Confirmed | `b7dfeb8` | |
| B33 | Confirmed, except renames | `1127d59` | Discard on an overwrite-rename (`R`) works. |
| B34 | Confirmed, all three | `e89f5bb` | |
| B35 | Partly | `f97e361` | The 7z handler prints `D` among the attributes of every folder, so a `.7z` made on Unix lists correctly. `Folder = +` matters for a tar or zip under a `.7z` name. Links were refused after extraction; now before. |
| B36 | (1) and (2) not defects, (3) confirmed | `4b53629` | (1) the caller catches the overflow and shows it in the Plugins status line; nothing is written. (2) forgetting the approval before the move is deliberate: the installed code must ask for consent again. |
| B37 | Confirmed, except the smart-folder handler | `7e33873` | In `OnDeleteSmartFolderClicked` the call to the service is inside the `try`/`catch`; only the confirmation dialog is outside it. |

---

## Status Checklist

### Critical — Security, Data Loss & Corruption
- [x] **B1.** [Critical — Core / Security] PowerShell command injection (including elevated Admin) & parser breakage via Unicode single quotes
- [x] **B2.** [Critical — PluginHost / Security] Tampered/invalidly signed bundled plugins bypass signature verification and auto-enable without consent
- [x] **B3.** [Critical — Service / Security] Plugin archive named-pipe client lacks owner check & impersonation restriction; service pipe creation has DACL TOCTOU window
- [x] **B4.** [Critical — Transfer Engine / Data Corruption] Multi-stream `discard_stripes` strips `Failure::restart`, letting `needs_flush` certify an incomplete sparse zero-hole file as 100% complete
- [x] **B5.** [Critical — Core / Archives / Data Loss] Copying or moving a directory into an archive inside that directory fills disk (ZIP) or deletes the archive (Move)
- [x] **B6.** [Critical — Remote Plugin / Wrong Target] `normalize_remote_path` and `join_remote_path` call `.trim()`, corrupting remote names with leading/trailing whitespace
- [x] **B7.** [Critical — Transfer Engine / Data Loss] Retrying a stopped cross-volume folder Move silently deletes pre-existing or user-skipped matching source files

### High — Crashes, Deadlocks & Broken Core Features
- [x] **B8.** [High — Core / Panic] Runtime panic when deleting any file or folder named `$<non-ASCII>...`
- [x] **B9.** [High — Service / Archives] Opening or revealing an archive entry deletes the extracted temp file before the external app or Explorer opens it
- [x] **B10.** [High — Core / Windows Symlinks] `Metadata::is_dir()` / `FileType::is_dir()` used on symlinks & NTFS junctions breaks delete, replace, fallback listing, and dangling-link copy
- [x] **B11.** [High — WinUI / Deadlock] App-wide `DialogHost.Gate` permanent deadlock (and crash risk) when `TransferProgressWindow` or `SettingsWindow` closes while hosting a `ContentDialog`
- [x] **B12.** [High — WinUI / Drag & Drop] `ReadDroppedPathsAsync` text-fallback parsing drops the first dragged path (or all paths for a 1-item drag)
- [x] **B13.** [High — WinUI / Rename] Recursive Advanced Rename always fails when both a folder and any entry inside it are renamed
- [x] **B14.** [High — Core / Rename] `batch_rename` Phase 2 rollback fails on swaps and chained renames
- [x] **B15.** [High — Transfer Engine / Retry] `stopped` branch omits `failed` from `settled`, causing `TransferRetryPlan.WithPending` to overwrite user conflict resolutions
- [x] **B16.** [High — WinUI / Dual Pane] Closing Dual Pane while a Secondary-pane `ListingViewController` async op is in flight corrupts the Primary pane
- [x] **B17.** [High — Core / Metadata] MP4 parser: panic on ISO unknown-duration sentinel, off-by-2 `tkhd` v1 dimension offsets, and unchecked `u64` atom-bound overflow
- [x] **B18.** [High — WinUI / Search] Smart Folders with a saved `SearchPath` are wiped on the next workspace sync; `CancelActiveAsync` race drops newly started search results
- [x] **B19.** [High — WinUI / Duplicate Checker] `DuplicateCheckerDialog` disables the Trash button when only 0-byte duplicates are selected
- [x] **B20.** [High — WinUI / Settings] `ShowSettingsAsync` permanently wedges the Settings window if `LoadSettingsAsync` fails or cancels
- [x] **B21.** [High — WinUI / UI] Stale `UpdatePathSuggestionsAsync` opens flyout on a collapsed address bar; lazy-column `"Stop calculating"` menu never appears and narrow-pane column toggles capture stale state

### Medium — State, Cache, IPC, Media & Plugin Defects
- [x] **B22.** [Medium — Transfer UI] `NotePassLeft` erases still-kept partial files under a partially merged folder, leaving orphaned `.sumafile-partial` files on Cancel/Remove
- [x] **B23.** [Medium — Transfer Journal] Case-sensitive prefix filter in `records_for` breaks kept-file resume and `discard_kept_files` on Windows when filename casing differs
- [x] **B24.** [Medium — Service / Cache & Labels] `MoveItemsWithProgressAsync` never invalidates `SessionCache` for moved source paths; replaced moves drop SumaFile tags/labels
- [x] **B25.** [Medium — Service / Cancellation] `entry_facts_cancel` clears active cancel tokens without cancelling them when hitting 64 entries
- [x] **B26.** [Medium — IPC Client] `NamedPipeJsonClient` pending-request hang/leak on receive-loop fault/disconnect and `DisposeAsync` write-lock race
- [x] **B27.** [Medium — Service / Concurrency] Synchronous blocking filesystem/archive/shell/DB/watch calls on the Tokio session loop and blocking I/O while holding the `ListingViews` mutex
- [x] **B28.** [Medium — Service / Memory Leak] `SessionCache::listing_stored_at` grows unboundedly and is ignored by `invalidate_paths()` and `clear_all()`
- [x] **B29.** [Medium — Core / Archives] `create_tar_archive` follows symlinks/junctions and swallows `GzEncoder::finish()` errors
- [x] **B30.** [Medium — Core / Archives] Mixed encrypted ZIP single-file extraction fails; `zip_inplace` allows entries beneath an existing file; case-only archive rename silently no-ops on TAR/TAR.GZ/non-plain ZIP
- [x] **B31.** [Medium — Core / Recycle Bin & Metadata & Updater] Recycle Bin cross-volume restore follows symlinks and hides dangling symlinks; `read_zip_text` trusts untrusted ZIP size header; ARM64 updater rejected by hardcoded `x64` suffix
- [x] **B32.** [Medium — Media / TIFF] `tiff::autoscale` divides by zero (`NaN -> 0`) on constant-value float/32-bit/signed TIFFs and corrupts `inf` pixels & HDR RGBA alpha
- [x] **B33.** [Medium — Git Plugin] `paths.unstage` and `paths.discard` always fail on unborn branches; mixed selection with untracked file breaks Unstage; `discard` fails on overwrite-renames (`R`) and `AU` conflicts
- [x] **B34.** [Medium — Remote Plugin] FTP folder download fails remaining files after mid-transfer reconnect on servers with `MLST` but without `MLSD`; cancelling Connect leaks a live session/OS thread; opening a remote folder bypasses `!IsBusy`
- [x] **B35.** [Medium — SevenZip Plugin] `parse_list_output` ignores `Folder = +`, misclassifying Unix/libarchive directories without Windows `Attributes = D` as files; symlink entries only checked post-extraction
- [x] **B36.** [Medium — PluginHost] Uncaught `OverflowException` in `PluginPackageInstaller.Install` on ZIP64 sizes; premature `ForgetApproval` on failed upgrade/remove; `host.progress_begin` vs `connection.Closed` stuck Transfers row race
- [x] **B37.** [Medium — WinUI / Races & Async] Unhandled `async void` handlers (`OnSidebarDividerDoubleTapped`, `OnDeleteSmartFolderClicked`), `WorkspaceNavigationController` `NavigationToken` TOCTOU & stale `SelectedPath`, Clipboard Cut-Paste race, and `ScheduleInPlaceRefresh` / `OnFileChange` drops

---

## 1. Critical — Security, Data Loss & Corruption

### [x] B1. [Critical — Core / Security] PowerShell command injection (including elevated Admin) & parser breakage via Unicode single quotes
- **Locations:** [terminal.rs](../crates/simplefile-core/src/terminal.rs#L5-L29), [terminal.rs](../crates/simplefile-core/src/terminal.rs#L46-L65)
- **Mechanism:** `open_terminal` and `open_powershell_admin` (`powershell_encoded_command`) embed the directory path inside single-quoted PowerShell string literals and escape only ASCII `'` (`U+0027`) via `.replace('\'', "''")`. Windows PowerShell's lexer also treats four Unicode quotation characters—`‘` (`U+2018`), `’` (`U+2019`), `‚` (`U+201A`), and `‛` (`U+201B`)—as single-quote string delimiters. All four are legal NTFS directory name characters.
- **Trigger & Impact:**
  - *Functional:* Opening a terminal in an ordinary folder containing a typographic apostrophe (e.g., `C:\Users\me\Bob’s Docs`) fails with `TerminatorExpectedAtEndOfString`.
  - *Security:* Opening a terminal—or an **elevated Administrator PowerShell** (`Start-Process PowerShell -Verb RunAs`)—in a directory whose name contains one of these Unicode quotes followed by shell metacharacters (e.g., `dir’; <command> #`) breaks out of the single-quoted literal and executes arbitrary PowerShell code (elevated in `open_powershell_admin`).
- **Suggested Direction:** Avoid interpolating raw paths into PowerShell command strings (e.g., set `Command::current_dir(&directory)` for non-elevated shells, or pass the directory via `-WorkingDirectory` / environment variable / Base64-decoded UTF-8 string, or escape all five PowerShell single-quote characters).

### [x] B2. [Critical — PluginHost / Security] Tampered/invalidly signed bundled plugins bypass signature verification and auto-enable without consent
- **Locations:** [PluginManager.cs](../src-winui/SimpleFile.PluginHost/PluginManager.cs#L418-L451), [BundledPluginList.cs](../src-winui/SimpleFile.PluginHost/Trust/BundledPluginList.cs#L10-L14), [BundledPluginList.cs](../src-winui/SimpleFile.PluginHost/Trust/BundledPluginList.cs#L84-L94)
- **Mechanism:** `PluginManager.Evaluate` calls `PluginSignatureVerifier.Verify(...)`, which returns `SignatureStatus.Invalid` if any signed binary is modified or an unlisted DLL is planted in the plugin folder, causing `store.Resolve(...)` to return `ApprovalState.NeedsConsent`. Lines 420–430 then execute:
  ```csharp
  if (approval == ApprovalState.NeedsConsent && IsBundled(plugin, hash, bundled, bundledRoot))
  ```
  `IsBundled(...)` only checks that `plugin.json`'s SHA-256 matches `bundled.json` and `SameRoot(plugin.Root, bundledRoot)`—it never checks `signature.Status != SignatureStatus.Invalid`.
- **Trigger & Impact:** Modifying a signed bundled plugin's UI DLL, backend executable, or dependency—or dropping an unlisted DLL beside it—without altering `plugin.json` causes `Verify` to report `SignatureStatus.Invalid`, yet `Evaluate` still transitions the plugin to `PluginState.Enabled` and loads/executes it automatically without consent.
- **Suggested Direction:** Guard the `IsBundled` auto-enable path with `signature.Status != SignatureStatus.Invalid` (and require `SignatureStatus.Verified` whenever a bundled plugin carries a publisher key / signature).

### [x] B3. [Critical — Service / Security] Plugin archive named-pipe client lacks owner check & impersonation restriction; service pipe creation has DACL TOCTOU window
- **Locations:** [connection.rs](../crates/simplefile-service/src/plugin_archive/connection.rs#L127-L142), [connection.rs](../crates/simplefile-service/src/plugin_archive/connection.rs#L414-L436), [main.rs](../crates/simplefile-service/src/main.rs#L54-L84)
- **Mechanism:**
  1. `open_pipe` opens `\\.\pipe\<pipe_name>` using plain `std::fs::OpenOptions::new().read(true).write(true).open(pipe_path)` without `SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION` (or `SECURITY_ANONYMOUS`) and without verifying the server pipe's owner SID (unlike `NamedPipeJsonClient.cs:51-52`, which uses `PipeOptions.CurrentUserOnly` + `verifyServer`). `Connection::open` then immediately sends `authToken` in `plugin.handshake`.
  2. In `simplefile-service/src/main.rs`, `CreateNamedPipeW` is called with `lpSecurityAttributes = null` (default DACL) and `nMaxInstances = 1`, and `apply_creator_only_dacl(&server)` is only applied afterward at line 84.
- **Trigger & Impact:** On a multi-user Windows host, `\Device\NamedPipe\` is global across user sessions. Another local user squatting a plugin's pipe name can accept `simplefile-service`'s connection, capture the plugin's `authToken`, and impersonate the service user via `ImpersonateNamedPipeClient`. For the main service pipe, connecting in the pre-`SetKernelObjectSecurity` window consumes the single pipe instance and denies service to host startup.
- **Suggested Direction:** Open plugin pipes with `SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION` and verify the server owner SID matches the current user before writing the handshake. Construct the creator-only `SECURITY_ATTRIBUTES` before calling `CreateNamedPipeW` in `main.rs`.

### [x] B4. [Critical — Transfer Engine / Data Corruption] Multi-stream `discard_stripes` strips `Failure::restart`, letting `needs_flush` certify an incomplete sparse zero-hole file as 100% complete
- **Locations:** [execute.rs](../crates/simplefile-service/src/progress/execute.rs#L2483-L2561), [execute.rs](../crates/simplefile-service/src/progress/execute.rs#L3401-L3409), [execute.rs](../crates/simplefile-service/src/progress/execute.rs#L3487-L3520), [reliability.rs](../crates/sumafile-transfer/src/reliability.rs#L66-L89)
- **Mechanism:** `copy_file_multistream` marks the partial file sparse and writes stripes concurrently; as soon as the final stripe writes to EOF, `fs::symlink_metadata(staged).len() == file_len` even while earlier stripes contain uncopied sparse zero holes. If a stream fails before a `ranges` checkpoint is recorded and `discard_stripes`'s `dst_file.set_len(0)` fails, `discard_stripes` returns `Failure::with_kind(..., FailureKind::Permanent)`, which sets `restart: false` (dropping `failure.restart`). `copy_file_once` then calls `keep_or_clean_up`, where `needs_flush` evaluates `kept.ranges.is_empty() && !failure.restart && !failure.is_cancelled() && check_mode != Checksum && meta.len() == file_len` (all `true`). Once stripe handles have closed, if `OpenOptions::new().write(true).open(staged)` + `sync_all()` succeeds, line 3513 writes `owner.checkpoint(file_len, None, &[])`—certifying the zero-hole sparse file as 100% complete.
- **Trigger & Impact:** With multi-stream copy enabled (`multi_thread_streams >= 2`, default `SizeAndModTime`) on a `>= 64 MiB` local fixed-disk transfer, a transient failure on `set_len(0)` followed by a successful reopen+flush marks an incomplete sparse file as complete. On Retry/Continue, `StagingLease::take_over` promotes the zero-filled file to the final destination without copying the missing stripes—and on a **Move**, deletes the original source file.
- **Suggested Direction:** Have `discard_stripes` preserve/set `.restart_file()` on its returned `Failure`, and restrict `needs_flush` exclusively to the post-copy rename-failure call site (never for a failed copy).

### [x] B5. [Critical — Core / Archives / Data Loss] Copying or moving a directory into an archive inside that directory fills disk (ZIP) or deletes the archive (Move)
- **Locations:** [mutate.rs](../crates/simplefile-core/src/archive/mutate.rs#L71-L117), [mutate.rs](../crates/simplefile-core/src/archive/mutate.rs#L184-L196), [zip_inplace.rs](../crates/simplefile-core/src/archive/zip_inplace.rs#L106), [create.rs](../crates/simplefile-core/src/archive/create.rs#L206-L233)
- **Mechanism:** Unlike `create_archive` (`validate_archive_create_request`), `copy_entry_resolved` does not check whether `destination_parsed.archive_path` lies inside the source directory, and `move_entry_resolved` (line 186) only checks exact equality (`same_archive_path`), not directory containment.
- **Trigger & Impact:**
  - *Copy into ZIP (`C:\work` -> `C:\work\out.zip`):* `zip_inplace::try_add` creates `.out.zip.simplefile-new-...` inside `C:\work`, and `add_dir_to_zip` enumerates `C:\work` and copies that actively-written temp archive into itself until the volume runs out of disk space.
  - *Move into TAR/TAR.GZ/engine archive (`C:\work` -> `C:\work\out.tar`):* copies `C:\work` into `C:\work\out.tar`, and line 193 then runs `remove_local_path("C:\\work")`, recursively deleting `C:\work` **and `C:\work\out.tar` with it** (total data loss).
- **Suggested Direction:** Reject any local-source copy/move into an archive whose canonicalized `archive_path` equals or is contained within the canonicalized source directory.

### [x] B6. [Critical — Remote Plugin / Wrong Target] `normalize_remote_path` and `join_remote_path` call `.trim()`, corrupting remote names with leading/trailing whitespace
- **Locations:** [path.rs](../plugins/remote/backend/src/path.rs#L7-L40), [sftp.rs](../plugins/remote/backend/src/sftp.rs#L72), [sftp.rs](../plugins/remote/backend/src/sftp.rs#L283-L288), [ftp.rs](../plugins/remote/backend/src/ftp.rs#L434)
- **Mechanism:** `normalize_remote_path` calls `path.trim()` (line 9) and `join_remote_path` calls `child.trim()` (line 25). POSIX SFTP/FTP filesystems allow leading and trailing spaces in filenames. Listing a directory containing `" report.txt"` or `"notes.txt "` strips the whitespace when constructing `entry.name` / `entry.path`.
- **Trigger & Impact:** Downloading, renaming, or deleting `" report.txt"` targets `"/dir/report.txt"` instead. If a sibling `"report.txt"` exists in the same folder, **delete, rename, or download silently operates on the wrong file**; otherwise every operation fails with `NoSuchFile`.
- **Suggested Direction:** Do not trim whitespace from remote path segments or filenames in `normalize_remote_path` / `join_remote_path` (only trim user-entered text at UI input boundaries if desired, never in protocol path helpers).

### [x] B7. [Critical — Transfer Engine / Data Loss] Retrying a stopped cross-volume folder Move silently deletes pre-existing or user-skipped matching source files
- **Locations:** [progress.rs](../crates/simplefile-service/src/progress.rs#L841), [parallel.rs](../crates/simplefile-service/src/progress/parallel.rs#L681), [parallel.rs](../crates/simplefile-service/src/progress/parallel.rs#L941-L1001), [staging.rs](../crates/sumafile-transfer/src/staging.rs#L1923-L1935), contrast with [execute.rs](../crates/simplefile-service/src/progress/execute.rs#L3012-L3028)
- **Mechanism:** On Pass 1 (`Request::Selection`, `retry = false`), `execute.rs:3018-3027` explicitly refuses to delete a source file just because an identical file already exists at the destination, raising `CONFLICT` instead. When a stopped or interrupted folder Move is retried via `Request::Items` (`retry = true`, `action = "error"`), `parallel.rs:681` propagates `task.retry = true` to every child file. `parallel.rs:941-1001` then sees `already_copied == true` for any destination file with matching bytes (including 0-byte files like `.gitkeep` or files the user explicitly chose **Skip** for) and calls `delete_verified_source(&task.source, version)`.
- **Trigger & Impact:** Moving `C:\Src\Docs` into existing `D:\Dest\Docs` where `report.txt` already exists with matching content: Pass 1 reports `CONFLICT` on `report.txt` and stops on `big.bin` (disk full). User chooses **Skip** for `report.txt` and **Retry** for `big.bin`. Pass 2 re-walks `C:\Src\Docs` with `retry = true` and **silently deletes `C:\Src\Docs\report.txt`**, violating the Skip choice and discarding any differing timestamps, attributes, or alternate data streams on the source.
- **Suggested Direction:** Only treat a destination file as already transferred during retry when ownership/journal state proves this transfer created or replaced it—not merely because pre-existing bytes match—or respect explicit skipped paths during folder retries.

---

## 2. High — Crashes, Deadlocks & Broken Core Features

### [x] B8. [High — Core / Panic] Runtime panic when deleting any file or folder named `$<non-ASCII>...`
- **Locations:** [recycle_bin.rs](../crates/simplefile-core/src/recycle_bin.rs#L412-L420), called unconditionally by [file_ops.rs](../crates/simplefile-core/src/file_ops.rs#L88-L95)
- **Mechanism:** Line 417 evaluates:
  ```rust
  name.len() > 2 && name.starts_with('$') && name[1..2].eq_ignore_ascii_case("R")
  ```
  When `name` starts with `$` (1 byte) followed by any multi-byte UTF-8 character (2–4 bytes), `name.len() > 2` and `name.starts_with('$')` are both `true`, while byte index `2` falls inside the multi-byte character. Slicing `&name[1..2]` panics with `byte index 2 is not a char boundary`.
- **Trigger & Impact:** Deleting any file or folder such as `C:\Temp\$€budget.xlsx`, `C:\Temp\$é.txt`, or `C:\Temp\$日本語.txt` via `file_ops::delete_entry` immediately panics.
- **Suggested Direction:** Check bytes safely, e.g. `name.len() > 2 && matches!(name.as_bytes().get(..2), Some([b'$', b'R' | b'r']))`.

### [x] B9. [High — Service / Archives] Opening or revealing an archive entry deletes the extracted temp file before the external app or Explorer opens it
- **Locations:** [shell.rs](../crates/simplefile-service/src/shell.rs#L6-L36), [mutate.rs](../crates/simplefile-core/src/archive/mutate.rs#L447-L450), [mutate.rs](../crates/simplefile-core/src/archive/mutate.rs#L550-L570)
- **Mechanism:** Both `open_file` and `reveal_in_folder` call `materialize_archive_entry_to_temp(path)?`, returning a `MaterializedSource` whose `Drop` recursively deletes `cleanup_root` via `fs::remove_dir_all`. Both functions launch asynchronously (`opener::open(path_buf)` and `Command::new("explorer.exe").args(["/select,", ...]).spawn()`) and immediately return, dropping `materialized` and deleting the extracted file/folder out from under the spawned process (unlike `open_with`, which hands off ownership via `into_open_with_handoff`).
- **Trigger & Impact:** Opening or clicking "Reveal in Folder" on any file inside an archive races with `MaterializedSource::drop`, causing the launched application or Explorer to fail with "File not found" or fail to select the item.
- **Suggested Direction:** Hand off extracted temp files for `open_file` and `reveal_in_folder` using the same deferred/session-scoped handoff mechanism as `into_open_with_handoff`.

### [x] B10. [High — Core / Windows Symlinks] `Metadata::is_dir()` / `FileType::is_dir()` used on symlinks & NTFS junctions breaks delete, replace, fallback listing, and dangling-link copy
- **Locations:**
  - [file_ops.rs](../crates/simplefile-core/src/file_ops.rs#L98-L105) (`delete_entry`)
  - [mutate.rs](../crates/simplefile-core/src/archive/mutate.rs#L906-L914) (`remove_local_path`)
  - [utils.rs](../crates/simplefile-core/src/utils.rs#L223-L236) (`get_file_entry_from_dir_entry`)
  - [utils.rs](../crates/simplefile-core/src/utils.rs#L670-L690) (`classify_symlink_target`)
- **Mechanism:** On Windows, Rust's `FileType::is_dir()` (which `Metadata::is_dir()` delegates to) checks `!is_symlink && is_directory`, so it is **always `false`** for symlinks and NTFS junctions. Checking directory-ness of a symlink/junction requires `std::os::windows::fs::FileTypeExt::is_symlink_dir()` (or `FILE_ATTRIBUTE_DIRECTORY` on `file_attributes()`).
- **Trigger & Impact:**
  - `delete_entry` and `archive::mutate::remove_local_path` never take the `fs::remove_dir` branch for directory symlinks/junctions; they call `fs::remove_file`, which always fails on Windows with `Access is denied` (OS error 5).
  - Fallback directory listing (`get_file_entry_from_dir_entry`) reports every Windows directory symlink and junction as a file (`is_dir: false`).
  - Copying or moving any dangling directory symlink (`classify_symlink_target` -> `recreate_symlink`) always misclassifies it as `SymlinkTargetKind::File` and recreates it with `symlink_file`, permanently breaking directory traversal even when the target reappears.
- **Suggested Direction:** Introduce a shared Windows-aware helper (`is_symlink_dir(&fs::Metadata)` / `file_type.is_symlink_dir()`) and use it in all four sites.

### [x] B11. [High — WinUI / Deadlock] App-wide `DialogHost.Gate` permanent deadlock (and crash risk) when `TransferProgressWindow` or `SettingsWindow` closes while hosting a `ContentDialog`
- **Locations:** [DialogHost.cs](../src-winui/SimpleFile.App/DialogHost.cs#L15), [DialogHost.cs](../src-winui/SimpleFile.App/DialogHost.cs#L51-L120), [TransferProgressWindow.xaml.cs](../src-winui/SimpleFile.App/TransferProgressWindow.xaml.cs#L26-L68), [SettingsWindow.xaml.cs](../src-winui/SimpleFile.App/SettingsWindow.xaml.cs#L938-L973)
- **Mechanism:** `DialogHost.Gate` is a single static `SemaphoreSlim(1, 1)` shared across all windows. WinUI may never complete `ContentDialog.ShowAsync()` if its host window closes while the dialog is open, which is why `DialogHost.HideDialogsOn(xamlRoot)` exists—but only `PluginWindowHost` calls it; neither `TransferProgressWindow` nor `SettingsWindow` does. Additionally, `SettingsWindow.OnAppWindowClosing` is `async void` with no re-entrancy guard or `try/catch`.
- **Trigger & Impact:**
  - Closing `TransferProgressWindow` (e.g., by user or via `ReconnectBackendAsync` -> `CloseTransferProgressWindow()`) while `TransferOptionsDialog` is open can leave `DialogHost.Gate` held forever, permanently freezing every `ContentDialog` in `MainWindow` (Delete Permanently, Rename, Conflict prompt, etc.).
  - Pressing Alt+F4 or clicking X twice rapidly on `SettingsWindow` with unsaved changes queues two `"Discard changes?"` dialogs behind `Gate`; confirming the first closes the window without `HideDialogsOn`, so the second acquires `Gate` against a closing/closed window—either crashing via unhandled `async void` exception or deadlocking `Gate`.
- **Suggested Direction:** Call `DialogHost.HideDialogsOn(Content?.XamlRoot)` on close/closing in both `TransferProgressWindow` and `SettingsWindow`, and add a re-entrancy guard + `try/catch` to `SettingsWindow.OnAppWindowClosing`.

### [x] B12. [High — WinUI / Drag & Drop] `ReadDroppedPathsAsync` text-fallback parsing drops the first dragged path (or all paths for a 1-item drag)
- **Locations:** [MainWindow.Transfer.cs](../src-winui/SimpleFile.App/MainWindow.Transfer.cs#L72), [MainWindow.Transfer.cs](../src-winui/SimpleFile.App/MainWindow.Transfer.cs#L278-L297)
- **Mechanism:** `PopulateFileDragData` encodes internal drag text with a pipe separator on line 0:
  ```csharp
  data.SetText($"{InternalDragFormat}|{string.Join('\n', _dragPaths)}");
  // Produces: "simplefile-internal|C:\a.txt\nC:\b.txt"
  ```
  `ReadDroppedPathsAsync` splits on `\n` and calls `.Skip(1)`:
  ```csharp
  return text.Split('\n').Skip(1).Where(path => path.Length > 0).ToList();
  ```
  `.Skip(1)` discards `"simplefile-internal|C:\a.txt"` completely instead of stripping the `"simplefile-internal|"` prefix.
- **Trigger & Impact:** Whenever drag-and-drop falls back to internal text format (e.g., cross-window drop between SumaFile windows when `StorageItems` is unavailable), a 1-item drag drops 0 files (silently does nothing) and an N-item drag silently drops the first item.
- **Suggested Direction:** Check `text.StartsWith($"{InternalDragFormat}|", StringComparison.Ordinal)` and split `text[(InternalDragFormat.Length + 1)..]` on `'\n'` without `.Skip(1)`.

### [x] B13. [High — WinUI / Rename] Recursive Advanced Rename always fails when both a folder and any entry inside it are renamed
- **Locations:** [AdvancedRename.cs](../src-winui/SimpleFile.Core/AdvancedRename.cs#L404-L464), [MainWindow.Transfer.cs](../src-winui/SimpleFile.App/MainWindow.Transfer.cs#L1777-L1779), [file_ops.rs](../crates/simplefile-core/src/file_ops.rs#L457-L525)
- **Mechanism:** `CollectTargetsAsync` collects directories in pre-order (parent before descendants) and `BuildRequests` sends them in that order to `BatchRenameAsync`. In `file_ops::batch_rename`, Phase 1 renames each `source_path` to a temp name in order. Renaming parent `C:\Photos\Trip 2024` to a temp name immediately invalidates `C:\Photos\Trip 2024\img 1.jpg`, failing the batch. (Even child-first order fails in Phase 2 because the parent is still at its temp path when Phase 2 finalizes the child under the parent's old path.)
- **Trigger & Impact:** Running Recursive Advanced Rename on a folder whose rule matches both the folder and any file/subfolder inside it shows a valid preview with 0 errors, then fails every time on Rename with path-not-found.
- **Suggested Direction:** Group/execute recursive renames by depth (deepest children first, completing each depth level before renaming ancestor directories) or rewrite descendant paths relative to renamed ancestors in `batch_rename`.

### [x] B14. [High — Core / Rename] `batch_rename` Phase 2 rollback fails on swaps and chained renames
- **Locations:** [file_ops.rs](../crates/simplefile-core/src/file_ops.rs#L488-L520)
- **Mechanism:** Phase 1 moves all entries to unique temp names specifically to support swaps (`A -> B, B -> A`) and chains (`A -> B, B -> C`). However, if Phase 2 fails partway through, lines 497–501 roll back finalized entries by calling `rename_no_replace(final_path, source_path)` directly instead of moving finalized entries back to their `temp_path`s first and then restoring all `temp_path`s to `source_path`s.
- **Trigger & Impact:**
  - Chain `A -> B`, `B -> C`, `X -> Y` (where `X -> Y` fails in Phase 2): rolling back `(C, B)` fails with `AlreadyExists` because `B` is still occupied by `A`'s finalized file; `(B, A)` then succeeds, stranding `B` permanently at `C`.
  - Swap `A -> B`, `B -> A`, `X -> Y` (where `X -> Y` fails): both rollback renames fail with `AlreadyExists`, leaving `A` and `B` permanently swapped.
- **Suggested Direction:** In Phase 2 rollback, first move every finalized entry back from `final_path` to its `temp_path`, and then move all `temp_path`s back to `source_path`.

### [x] B15. [High — Transfer Engine / Retry] `stopped` branch omits `failed` from `settled`, causing `TransferRetryPlan.WithPending` to overwrite user conflict resolutions
- **Locations:** [progress.rs](../crates/simplefile-service/src/progress.rs#L1110-L1141) (compare with [progress.rs](../crates/simplefile-service/src/progress.rs#L1090-L1102)), [TransferRetryPlan.cs](../src-winui/SimpleFile.Core/TransferRetryPlan.cs#L19-L44), [MainWindow.Transfer.cs](../src-winui/SimpleFile.App/MainWindow.Transfer.cs#L758-L811)
- **Mechanism:** In `progress.rs:1090-1095` (`cancelled`), `settled` includes `transferred`, `skipped`, and `failed`. In `progress.rs:1120-1131` (`if let Some(message) = stopped`, triggered by `storage_full()` or `is_another_drive()`), `failed` is omitted from `settled`, duplicating failed and conflicted top-level sources into `outcome.Pending`. `TransferRetryPlan.WithPending` then strips every `chosen` item matching `pending` and replaces it with `Action = "error"` (or the prior pass's action).
- **Trigger & Impact:**
  - Copying `[conflict.txt, big.bin, third.txt]` where `conflict.txt` exists and the drive fills on `big.bin`: when the user chooses **Replace**, **Keep both**, or **Skip** for `conflict.txt` and **Retry** for `big.bin`, `WithPending` discards the `conflict.txt` resolution and re-queues it with `Action = "error"` (re-prompting the conflict and ignoring Skip).
  - Even on a single-file copy to a full drive, `Pending` contains that file and falsely prompts *"1 selected item was not started"*.
- **Suggested Direction:** Include `failed.iter().map(|item| item.source.as_str())` in `settled` in the `stopped` branch of `progress.rs` (matching the `cancelled` branch; partial folder roots are already re-added via `partial_roots`).

### [x] B16. [High — WinUI / Dual Pane] Closing Dual Pane while a Secondary-pane `ListingViewController` async op is in flight corrupts the Primary pane
- **Locations:** [ListingViewController.cs](../src-winui/SimpleFile.Core/WorkspaceControllers/ListingViewController.cs#L100), [ListingViewController.cs](../src-winui/SimpleFile.Core/WorkspaceControllers/ListingViewController.cs#L239-L310), [ListingViewController.cs](../src-winui/SimpleFile.Core/WorkspaceControllers/ListingViewController.cs#L342-L422), [ExplorerWorkspace.cs](../src-winui/SimpleFile.Core/ExplorerWorkspace.cs#L113-L120)
- **Mechanism:** `ExplorerWorkspace.Pane(PaneId)` calls `Normalize(pane)`, which maps `PaneId.Secondary` to `Primary` whenever `DualPaneEnabled == false`. Unlike `FillAsync` (line 117) and `ExplorerWorkspace.Navigation.cs:293`, `StartFill`, `ReconcilePane`, `ReloadAsync`, `ReopenAsync`, `FallBackAsync`, and `TryRefreshAsync` call `workspace.Pane(paneId)`. Additionally, `OnDelta` (lines 368–395) checks `pane.ListingViewId` outside `lock (workspace.Gate)` without re-verifying inside the lock, so a concurrent `SwapFilePanes()` can apply a delta to the wrong pane.
- **Trigger & Impact:** In dual-pane mode with Primary at `C:\FolderA` (epoch 2) and Secondary at `C:\FolderB` (epoch 2), toggling sort/hidden/filter queues `ReopenAsync(..., PaneId.Secondary, 2, desired)`. Closing Dual Pane immediately causes `ReopenAsync` to resolve `workspace.Pane(PaneId.Secondary)` to `Primary`, match `Primary.ListingEpoch == 2`, and overwrite `Primary.Entries` and `Primary.Listing.Request` with `C:\FolderB` while `Primary.Path`, breadcrumbs, and tab title remain `C:\FolderA`.
- **Suggested Direction:** Address raw panes directly (`paneId == PaneId.Secondary ? workspace.Secondary : workspace.Primary`) inside `ListingViewController` (or pass the `ExplorerPane` instance and verify `ListingViewId` inside `lock (workspace.Gate)`).

### [x] B17. [High — Core / Metadata] MP4 parser: panic on ISO unknown-duration sentinel, off-by-2 `tkhd` v1 dimension offsets, and unchecked `u64` atom-bound overflow
- **Locations:** [metadata.rs](../crates/simplefile-core/src/metadata.rs#L483-L486), [metadata.rs](../crates/simplefile-core/src/metadata.rs#L585), [metadata.rs](../crates/simplefile-core/src/metadata.rs#L664-L700)
- **Mechanism:**
  1. In `mvhd` v1, ISO/IEC 14496-12 defines `u64::MAX` as "unknown duration" (common in fragmented/streaming MP4s). `u64::MAX as f64` rounds up to `2^64`; when `timescale == 1`, `Duration::from_secs_f64(secs)` **panics** in both debug and release builds (`overflow when converting float to duration`).
  2. In `parse_tkhd`, version 1 widens `creation_time`, `modification_time`, and `duration` from 4 to 8 bytes (+12 bytes total over v0's `(76, 80)`), placing `width` at **88** and `height` at **92**. Line 688 reads `(90, 94)` instead, shifting into the low fractional bytes of the 16.16 fixed-point numbers.
  3. Line 585 computes `let content_end = atom_start + size;` without `checked_add`. A crafted 64-bit extended-size atom (`size == 1`, `large = u64::MAX`) panics in debug builds and wraps backwards in release builds, bypassing `content_end > stream_end`.
- **Trigger & Impact:** Inspecting metadata on streaming/fragmented MP4s can panic; 64-bit (`tkhd` v1, e.g., >4 GB) MP4/MOV recordings report missing or bogus dimensions; crafted MP4 headers trigger overflow/looping.
- **Suggested Direction:** Ignore `u64::MAX` / `u32::MAX` duration sentinels and use `Duration::try_from_secs_f64`; fix `tkhd` v1 offsets to `(88, 92)`; use `atom_start.checked_add(size)`.

### [x] B18. [High — WinUI / Search] Smart Folders with a saved `SearchPath` are wiped on the next workspace sync; `CancelActiveAsync` race drops newly started search results
- **Locations:** [SearchViewModel.cs](../src-winui/SimpleFile.Core/SearchViewModel.cs#L96-L111), [SearchViewModel.cs](../src-winui/SimpleFile.Core/SearchViewModel.cs#L191-L255), [MainWindow.Places.cs](../src-winui/SimpleFile.App/MainWindow.Places.cs#L22-L29), [MainWindow.Places.cs](../src-winui/SimpleFile.App/MainWindow.Places.cs#L191-L200)
- **Mechanism:**
  1. `StartSmartFolderAsync` sets `IsActive = true` and `_searchRoot = folder.Options.SearchPath` (e.g. `C:\FolderA`) without navigating the active pane to `C:\FolderA`. On the next `SyncFromWorkspaceCore()`, `CheckSearchRootDrift()` sees `_workspace.Pane(Pane).Path` (`C:\FolderB`) != `_searchRoot` and calls `ClearState()`, cancelling the search and wiping all results.
  2. `CancelActiveAsync` awaits `_workspace.FileOps.CancelSearchAsync(searchId)` and unconditionally runs `_activeSearchId = null; CanCancel = false;` in `finally` without checking `if (_activeSearchId == searchId)`.
- **Trigger & Impact:** Clicking a saved Smart Folder from any other directory immediately loses its results on the next workspace event. Cancelling Search 1 and quickly starting Search 2 before `CancelSearchAsync` returns causes `finally` to null out Search 2's `_activeSearchId`, silently discarding all of Search 2's streamed results.
- **Suggested Direction:** Either navigate the pane to the smart folder's `SearchPath` (or track the pane's path at search-start separately from the search root so drift detects actual pane navigation). In `CancelActiveAsync`'s `finally`, only clear `_activeSearchId` / `CanCancel` when `_activeSearchId == searchId`.

### [x] B19. [High — WinUI / Duplicate Checker] `DuplicateCheckerDialog` disables the Trash button when only 0-byte duplicates are selected
- **Locations:** [DuplicateCheckerDialog.xaml.cs](../src-winui/SimpleFile.App/DuplicateCheckerDialog.xaml.cs#L32-L35), [DuplicateCheckerDialog.xaml.cs](../src-winui/SimpleFile.App/DuplicateCheckerDialog.xaml.cs#L210-L223), [DuplicateCheckerDialog.xaml.cs](../src-winui/SimpleFile.App/DuplicateCheckerDialog.xaml.cs#L261)
- **Mechanism:** `DuplicateCheckerDialog` supports finding empty files (`IncludeEmptyCheck` -> `MinSizeBytes = 0`), but `UpdateSummary()` computes `long selectedSize = ...Sum(f => f.Size)` and sets `TrashButton.IsEnabled = selectedSize > 0;` instead of checking selected item count.
- **Trigger & Impact:** Selecting duplicate 0-byte files leaves `TrashButton` permanently disabled (and blocks `Ctrl+Enter`), making empty duplicates impossible to trash.
- **Suggested Direction:** Enable `TrashButton` when selected file count `> 0` rather than `selectedSize > 0`.

### [x] B20. [High — WinUI / Settings] `ShowSettingsAsync` permanently wedges the Settings window if `LoadSettingsAsync` fails or cancels
- **Locations:** [FileOperationDialogService.cs](../src-winui/SimpleFile.App/FileOperationDialogService.cs#L605-L668)
- **Mechanism:** `_settingsWindow` is assigned at line 615 before `await settingsWindow.LoadSettingsAsync(...)` (line 623). If `LoadSettingsAsync` throws or `utilityCts` is cancelled before `settingsWindow.ShowAsync()` (line 637), the method returns early without calling `settingsWindow.Close()` or clearing `_settingsWindow = null`. Because `settingsWindow.IsClosed` remains `false`, all subsequent Settings clicks hit `if (_settingsWindow is { IsClosed: false } open) { open.Activate(); return; }` (line 605).
- **Trigger & Impact:** A single load error or backend reconnect leaves Settings permanently broken: reopening activates an unawaited window whose Save button closes without ever calling `ApplyTo` / `SaveUiSettingsAsync`. Similarly, if `ReconnectBackendAsync` cancels `utilityCts` while Settings is already open, clicking Save later silently discards changes at line 642.
- **Suggested Direction:** Close and clear `_settingsWindow` in error/cancellation paths before `ShowAsync()`, and avoid tying the Settings window's save commit to a shared cancellable utility token.

### [x] B21. [High — WinUI / UI] Stale `UpdatePathSuggestionsAsync` opens flyout on a collapsed address bar; lazy-column `"Stop calculating"` menu never appears and narrow-pane column toggles capture stale state
- **Locations:** [MainWindow.Path.cs](../src-winui/SimpleFile.App/MainWindow.Path.cs#L46-L66), [MainWindow.Path.cs](../src-winui/SimpleFile.App/MainWindow.Path.cs#L105-L149), [MainWindow.LazyColumns.cs](../src-winui/SimpleFile.App/MainWindow.LazyColumns.cs#L119-L152), [MainWindow.Columns.cs](../src-winui/SimpleFile.App/MainWindow.Columns.cs#L101-L134), [MainWindow.Columns.cs](../src-winui/SimpleFile.App/MainWindow.Columns.cs#L292-L313)
- **Mechanism:**
  1. Neither `EndPathEdit` nor `HidePathSuggestions` increments `_pathSuggestToken`, and `UpdatePathSuggestionsAsync` does not re-check editing state or `input.Visibility` after `await Task.Delay(150)` and `await ListFolderCandidatesAsync(...)`.
  2. `ApplyColumnHeader` rebuilds column header `ContextFlyout`s only when `renderedKey` (visible columns + sort) changes. `AppendLazyColumnItems` checks `workspace.LazyColumnFill is { Done: false }` at flyout-creation time instead of in `flyout.Opening`, and `ColumnMenuItems` captures `var (id, shown) = (column.Id, toggle.IsChecked)` at creation time rather than reading `toggle.IsChecked` on click.
- **Trigger & Impact:** Pressing Enter/Escape within 150ms (or during a slow folder lookup) pops up an orphan suggestion flyout on the collapsed address bar. Starting a lazy-column calculation never adds `"Stop calculating"` to the header menu, and toggling an auto-hidden column in a narrow pane gets stuck sending the same stale visibility boolean.
- **Suggested Direction:** Increment `_pathSuggestToken` in `EndPathEdit`/`HidePathSuggestions` and re-check editing state before showing the flyout. Populate dynamic lazy-column items in `flyout.Opening` and read `toggle.IsChecked` inside the click handler.

---

## 3. Medium — State, Cache, IPC, Media & Plugin Defects

### [x] B22. [Medium — Transfer UI] `NotePassLeft` erases still-kept partial files under a partially merged folder, leaving orphaned `.sumafile-partial` files on Cancel/Remove
- **Locations:** [TransferManagerViewModel.cs](../src-winui/SimpleFile.Core/TransferManagerViewModel.cs#L526-L534), [TransferManagerViewModel.cs](../src-winui/SimpleFile.Core/TransferManagerViewModel.cs#L567-L578), [progress.rs](../crates/simplefile-service/src/progress.rs#L1053-L1065), [MainWindow.Transfer.cs](../src-winui/SimpleFile.App/MainWindow.Transfer.cs#L471-L510)
- **Mechanism:** When a retried folder merge commits some files before failing/stopping, `progress.rs` adds the folder root to `outcome.Committed` with `changes: Some(TransferChanges { files: [...] })`. `NotePassLeft` passes `outcome.Committed.Select(r => r.Destination)` directly to `ForgetKept`, which uses `PathRules.PathContains(path, kept.Destination)`—wiping any still-kept partial files inside that folder that Pass 2 never reached.
- **Trigger & Impact:** Clicking Cancel (*"Cancel deletes it"*) or Remove (*"Remove and delete kept files"*) never passes those forgotten partial files to `discard_kept_files`, leaving hidden multi-hundred-MB `.sumafile-partial` + `.state` files orphaned on disk.
- **Suggested Direction:** When `result.Changes is not null`, forget only the specific committed file destinations under `result.Destination` (`result.Changes.Files`) instead of the entire folder subtree.

### [x] B23. [Medium — Transfer Journal] Case-sensitive prefix filter in `records_for` breaks kept-file resume and `discard_kept_files` on Windows when filename casing differs
- **Locations:** [kept.rs](../crates/sumafile-transfer/src/journal/kept.rs#L93-L139)
- **Mechanism:** Line 131 matches destinations with case-insensitive `same_path`, but the pre-filter at line 107 checks case-sensitive `record.starts_with(&prefix)` (with `prefix = format!(".{}.", name)`).
- **Trigger & Impact:** If a kept file was recorded for `E:\Out\Video.MKV` and a subsequent transfer or `discard_kept_files` queries `E:\Out\video.mkv`, `records_for` skips the record—failing to resume (re-copying from byte 0) and failing to delete the kept partial/state files.
- **Suggested Direction:** Perform case-insensitive prefix comparison on Windows (`cfg!(windows)`).

### [x] B24. [Medium — Service / Cache & Labels] `MoveItemsWithProgressAsync` never invalidates `SessionCache` for moved source paths; replaced moves drop SumaFile tags/labels
- **Locations:** [jobs.rs](../crates/simplefile-service/src/session/jobs.rs#L1057-L1129), [progress.rs](../crates/simplefile-service/src/progress.rs#L87-L104), [progress.rs](../crates/simplefile-service/src/progress.rs#L955-L960), [parallel.rs](../crates/simplefile-service/src/progress/parallel.rs#L744-L756)
- **Mechanism:**
  1. `MoveItemsWithProgressAsync` passes `items` and omits `sources`, leaving `sources_for_cache` empty so `cache.invalidate_paths(&sources_for_cache)` is a no-op.
  2. Replaced/reused moves set `TransferResult.changes = Some(TransferChanges::default())` to disable Undo; `TransferResult::moved_paths()` returns empty for `Some(empty)`, so `carry_labels(&moved)` is skipped.
- **Trigger & Impact:** Targeted move retries/resumes leave `SessionCache` (especially ancestor `folder_metrics`) stale; moving tagged/labeled files with **Replace** / **Replace if newer** / **Replace if different** (or "Apply to all: Replace") orphans their tags/labels on the deleted source paths.
- **Suggested Direction:** Derive `sources_for_cache` from `items` when `params.items` is `Some`, and carry labels using the actual moved `(source, destination)` pairs independent of undo suppression.

### [x] B25. [Medium — Service / Cancellation] `entry_facts_cancel` clears active cancel tokens without cancelling them when hitting 64 entries
- **Locations:** [async_ops.rs](../crates/simplefile-service/src/dispatch/async_ops.rs#L197-L230), [session/mod.rs](../crates/simplefile-service/src/session/mod.rs#L445-L448)
- **Mechanism:** Finished `get_entry_facts` jobs are never removed from `state.entry_facts_cancel`. At `MAX_ENTRY_FACT_REQUESTS` (64), `state.entry_facts_cancel.clear()` drops every stored `Arc<AtomicBool>` without setting them to `true`.
- **Trigger & Impact:** Once 64 distinct `requestId`s accumulate in a session, clearing the map makes any currently in-flight `get_entry_facts` walks permanently uncancellable—even on explicit `cancel_entry_facts` or client disconnect.
- **Suggested Direction:** Store `Weak<AtomicBool>` (pruning dead entries on insert, as `FolderJobs` does) or remove completed entries on job finish; if evicting live entries, store `true` before dropping.

### [x] B26. [Medium — IPC Client] `NamedPipeJsonClient` pending-request hang/leak on receive-loop fault/disconnect and `DisposeAsync` write-lock race
- **Locations:** [NamedPipeJsonClient.cs](../src-winui/SimpleFile.Ipc/NamedPipeJsonClient.cs#L38), [NamedPipeJsonClient.cs](../src-winui/SimpleFile.Ipc/NamedPipeJsonClient.cs#L391-L420), [NamedPipeJsonClient.cs](../src-winui/SimpleFile.Ipc/NamedPipeJsonClient.cs#L595-L635), [NamedPipeJsonClient.cs](../src-winui/SimpleFile.Ipc/NamedPipeJsonClient.cs#L871-L938)
- **Mechanism:**
  1. Non-volatile `IsConnected` is checked at line 400 before `_pending.TryAdd` (line 406). In `ReceiveLoopAsync`'s `finally`, `IsConnected = false` and `FailAllPending` run without cancelling `_loopCts` or closing `_pipe`; and a malformed frame in `HandlePayload` exits the loop leaving `_pipe` open. A caller racing across line 400 inserts into `_pending` after `FailAllPending`, writes to the still-open pipe, and awaits `completion.Task` forever (when `cancellationToken == default`).
  2. `DisposeAsync` disposes `_writeLock` and `_loopCts` without synchronizing against in-flight `WriteFrameAsync` callers, causing `ObjectDisposedException` inside `finally { _writeLock.Release(); }`.
- **Trigger & Impact:** Concurrent RPC calls racing with disconnect or decode failure can hang callers and leak `_pending` entries; disposing while writes are active throws `ObjectDisposedException`.
- **Suggested Direction:** Make connection state volatile/interlocked and re-check after `_pending.TryAdd` (failing immediately if closed); cancel `_loopCts` on receive-loop exit; avoid disposing `_writeLock` while writers are active (or guard release against disposal).

### [x] B27. [Medium — Service / Concurrency] Synchronous blocking filesystem/archive/shell/DB/watch calls on the Tokio session loop and blocking I/O while holding the `ListingViews` mutex
- **Locations:** [handlers.rs](../crates/simplefile-service/src/dispatch/handlers.rs#L161-L210), [handlers.rs](../crates/simplefile-service/src/dispatch/handlers.rs#L286-L320), [handlers.rs](../crates/simplefile-service/src/dispatch/handlers.rs#L365-L466), [session/mod.rs](../crates/simplefile-service/src/session/mod.rs#L114-L129), [session/mod.rs](../crates/simplefile-service/src/session/mod.rs#L223-L249), [listing_views.rs](../crates/simplefile-service/src/listing_views.rs#L229-L252), [listing_views.rs](../crates/simplefile-service/src/listing_views.rs#L284-L301)
- **Mechanism:**
  1. `METHOD_BATCH_RENAME` (without checking `is_archive_path`), `METHOD_LIST_SUBDIRECTORIES`, `METHOD_GET_ENTRY_INFO`, `METHOD_CREATE_SHORTCUT`, non-archive create/rename, shell/terminal launch, SQLite handlers, and `Dispatch::WatchDirectory` (`watching.done().await`) execute synchronously on the single-task `serve_connection` read loop.
  2. `ListingViews::apply_path_change` and `apply_path_rename` invoke `lookup(path)` (`get_entry_info_simple`, blocking filesystem I/O) **while holding `self.lock()`**, while `GetListingViewRange` / `CloseListingView` acquire `self.lock()` synchronously on the Tokio session loop.
- **Trigger & Impact:** Slow/unreachable SMB shares or sleeping drives freeze the entire IPC session (blocking all requests and cancellation). Calling `batch_rename` on archive paths can deadlock if an archive engine calls back into the host.
- **Suggested Direction:** Offload blocking handlers via `reply_blocking` (especially `batch_rename`, `list_subdirectories`, `get_entry_info`, and `watch_directory`), and perform `lookup(path)` outside the `ListingViews` mutex.

### [x] B28. [Medium — Service / Memory Leak] `SessionCache::listing_stored_at` grows unboundedly and is ignored by `invalidate_paths()` and `clear_all()`
- **Locations:** [session_cache.rs](../crates/simplefile-service/src/session_cache.rs#L324), [session_cache.rs](../crates/simplefile-service/src/session_cache.rs#L468-L484), [session_cache.rs](../crates/simplefile-service/src/session_cache.rs#L755-L788)
- **Mechanism:** `listing_stored_at: Mutex<HashMap<String, Instant>>` is never pruned on LRU eviction, is inserted even when oversized listings bypass the LRU, and is never cleared in `invalidate_paths` or `clear_all`.
- **Trigger & Impact:** Unbounded memory retention over long sessions and stale freshness timestamps surviving `clear_all()`.
- **Suggested Direction:** Store the `Instant` inside the cached listing value (so LRU eviction, `invalidate_paths`, and `clear_all` automatically manage it).

### [x] B29. [Medium — Core / Archives] `create_tar_archive` follows symlinks/junctions and swallows `GzEncoder::finish()` errors
- **Locations:** [create.rs](../crates/simplefile-core/src/archive/create.rs#L235-L280)
- **Mechanism:** `tar::Builder::new` defaults to `follow_symlinks(true)` and never calls `follow_symlinks(false)` (unlike `add_dir_to_zip`). For `Some("gz")`, only `archive.finish()` is called; `archive.into_inner()?.finish()` is never called on the `GzEncoder`, so I/O errors flushing the final block and gzip trailer are silently ignored in `Drop`.
- **Trigger & Impact:** Archiving a directory with a circular junction/symlink to `.tar`/`.tar.gz` recurses infinitely or leaks external symlink targets. A disk-full error during `.tar.gz` trailer flush during `mutate_archive` goes undetected and overwrites the user's valid archive with a truncated file.
- **Suggested Direction:** Call `archive.follow_symlinks(false)` on `tar::Builder`, and finish the inner `GzEncoder` explicitly (`archive.into_inner()?.finish()?`).

### [x] B30. [Medium — Core / Archives] Mixed encrypted ZIP single-file extraction fails; `zip_inplace` allows entries beneath an existing file; case-only archive rename silently no-ops on TAR/TAR.GZ/non-plain ZIP
- **Locations:** [extract.rs](../crates/simplefile-core/src/archive/extract.rs#L495-L509), [zip_inplace.rs](../crates/simplefile-core/src/archive/zip_inplace.rs#L319-L328), [zip_inplace.rs](../crates/simplefile-core/src/archive/zip_inplace.rs#L374-L383), [mutate.rs](../crates/simplefile-core/src/archive/mutate.rs#L412-L420)
- **Mechanism:**
  1. `extract_zip_entry` calls `archive.by_index(i)` (instead of `by_index_raw(i)`) on every entry before prefix matching, failing immediately on any unrelated encrypted entry in the archive.
  2. `zip_inplace::try_create` and `place` only check exact match `entry.key == dest_key` rather than whether any ancestor prefix of `dest_key` is a file, allowing `archive.zip\readme.txt\sub` to be written alongside file `readme.txt` (breaking subsequent extraction).
  3. `rename_archive_entry` skips `fs::rename` whenever `same_archive_path(&source_path, &new_path)` is `true`, which is always true for case-only renames (`readme.txt` -> `README.txt`) on Windows NTFS.
- **Trigger & Impact:** Single-file extraction/preview fails on mixed-encryption ZIPs; in-place ZIP creation/copy can create unextractable archives; case-only renames in `.tar`/`.tar.gz`/non-plain `.zip` rewrite the whole archive unchanged while reporting success.
- **Suggested Direction:** Use `by_index_raw(i)` during selection in `extract_zip_entry`; check ancestor prefixes in `zip_inplace`; allow `fs::rename` when the final filename differs in case even if `same_archive_path` is true.

### [x] B31. [Medium — Core / Recycle Bin & Metadata & Updater] Recycle Bin cross-volume restore follows symlinks and hides dangling symlinks; `read_zip_text` trusts untrusted ZIP size header; ARM64 updater rejected by hardcoded `x64` suffix
- **Locations:** [recycle_bin.rs](../crates/simplefile-core/src/recycle_bin.rs#L484-L488), [recycle_bin.rs](../crates/simplefile-core/src/recycle_bin.rs#L557-L573), [recycle_bin.rs](../crates/simplefile-core/src/recycle_bin.rs#L638), [metadata.rs](../crates/simplefile-core/src/metadata.rs#L1374-L1384), [updater.rs](../crates/simplefile-core/src/updater.rs#L17), [updater.rs](../crates/simplefile-core/src/updater.rs#L246-L292)
- **Mechanism:**
  1. Recycle Bin `copy_dir_all` checks `entry.path().is_dir()` (following symlinks/junctions instead of checking `file_type`), and `for_each_item` / `restore_one` use `Path::exists()` (following symlinks, hiding/failing dangling links).
  2. `metadata::read_zip_text` checks `file.size() > MAX_PART_BYTES` (untrusted header) then calls `file.read_to_string(&mut buf)` without `.take(MAX_PART_BYTES)`.
  3. `updater::current_platform_key()` maps `"aarch64"` to `"windows-aarch64"`, but `validate_update_url` unconditionally requires `_x64-winui-setup.exe`. (Additionally, Ed25519 verification covers only the installer binary, not the manifest JSON, enabling silent downgrade if the manifest is tampered with.)
- **Suggested Direction:** Use `symlink_metadata` / `file_type` in Recycle Bin restore/listing; wrap `read_zip_text` with `.take(MAX_PART_BYTES + 1)`; make `validate_update_url` suffix arch-aware (and sign the manifest).

### [x] B32. [Medium — Media / TIFF] `tiff::autoscale` divides by zero (`NaN -> 0`) on constant-value float/32-bit/signed TIFFs and corrupts `inf` pixels & HDR RGBA alpha
- **Locations:** [tiff.rs](../crates/sumafile-media/src/decoders/tiff.rs#L58-L93), [tiff.rs](../crates/sumafile-media/src/decoders/tiff.rs#L104-L116)
- **Mechanism:** `autoscale` computes `range = highest - lowest` and maps every sample via `((value - lowest) / range * 255.0) as u8` across the flat interleaved buffer:
  - Constant-value float/32-bit/signed TIFFs yield `range == 0.0` -> `NaN` -> `0` (solid black).
  - Any `±inf` sample makes `range == inf`/`NaN`, turning all finite pixels black.
  - For HDR `RGBA`/`GrayA` float TIFFs with RGB values `> 1.0`, scaling interleaved channels together divides opaque alpha `1.0` by `range`, making the image nearly transparent.
- **Suggested Direction:** Handle `range == 0.0` explicitly, ignore non-finite values when computing min/max, and scale colour channels separately from alpha (clamping alpha `[0.0, 1.0]` -> `[0, 255]`).

### [x] B33. [Medium — Git Plugin] `paths.unstage` and `paths.discard` always fail on unborn branches; mixed selection with untracked file breaks Unstage; `discard` fails on overwrite-renames (`R`) and `AU` conflicts
- **Locations:** [commands.rs](../plugins/git/backend/src/commands.rs#L80-L97), [commands.rs](../plugins/git/backend/src/commands.rs#L150-L206), [GitWorkbenchViewModel.cs](../plugins/git/ui/SumaFile.Git.Model/GitWorkbenchViewModel.cs#L268-L271), [GitWorkbenchController.cs](../plugins/git/ui/SumaFile.Git.Model/GitWorkbenchController.cs#L423-L445)
- **Mechanism:**
  1. `unstage` and `discard` invoke `git restore --staged -- <paths>`, which defaults `--source` to `HEAD`. On an unborn branch (fresh `git init`, no commits yet), Git fails with `fatal: could not resolve HEAD`.
  2. `GitWorkbenchController.RunPathsCommandAsync` checks `panelRows.Any(command.Applies!)` and then passes **all** selected paths unfiltered to `UnstageAsync`—including untracked files, causing Git to fail with `did not match any file(s) known to git`.
  3. In `discard`, `index_status == "R"` puts the rename destination only in `staged_restore` and `cleanable` (not `worktree_restore`); if the rename overwrote a `HEAD`-tracked file, `git clean -fd` skips it, leaving stale content on disk. Similarly, `index_status == "A"` does not check `!change.conflicted`, leaving `AU` conflicts un-restored in the working tree.
- **Suggested Direction:** Use `git rm --cached -r --` when `HEAD` is unborn; filter `paths` in `RunPathsCommandAsync` to those matching `command.Applies`; include tracked/conflicted destinations in `worktree_restore` (or check `HEAD` presence) during `discard`.

### [x] B34. [Medium — Remote Plugin] FTP folder download fails remaining files after mid-transfer reconnect on servers with `MLST` but without `MLSD`; cancelling Connect leaks a live session/OS thread; opening a remote folder bypasses `!IsBusy`
- **Locations:** [ftp.rs](../plugins/remote/backend/src/ftp.rs#L115-L119), [provider.rs](../plugins/remote/backend/src/provider.rs#L144-L147), [transfer.rs](../plugins/remote/backend/src/transfer.rs#L931-L937), [transfer.rs](../plugins/remote/backend/src/transfer.rs#L1018-L1035), [RemoteManagerViewModel.cs](../plugins/remote/ui/SumaFile.Remote.Model/RemoteManagerViewModel.cs#L254-L276), [RemotePaneCommands.cs](../plugins/remote/ui/SumaFile.Remote.Model/RemotePaneCommands.cs#L51-L59), [RemoteManagerWindow.Gestures.cs](../plugins/remote/ui/SumaFile.Remote/Views/RemoteManagerWindow.Gestures.cs#L38-L45), [RemoteManagerWindow.Gestures.cs](../plugins/remote/ui/SumaFile.Remote/Views/RemoteManagerWindow.Gestures.cs#L115-L125)
- **Mechanism:**
  1. `ReconnectingProvider::reconnect` constructs a fresh `FtpRemoteProvider` resetting `mlsd_supported = true`. During an in-progress folder download holding pre-reconnect coarse `LIST` entries, `list_matches_stat_precision()` now erroneously returns `true`, comparing coarse `LIST` timestamps against exact `MLST` post-download timestamps and failing every remaining file with `"Remote source changed during download"`.
  2. Cancelling Connect only cancels the C# await (`NamedPipeJsonClient` sends no backend cancel), leaking the connected backend session + dedicated SFTP OS thread in `RemoteSessionRegistry`. Cancelling during initial `RefreshRemoteDirectoryCoreAsync` leaves `CurrentSession` set (`IsConnected == true`) with an empty listing.
  3. `RemotePaneCommand.Open` (and double-click / Enter gestures) omit `state.CanMutateRemote` (`!IsBusy`), dispatching `fs.list` mid-transfer and popping up a session-busy error dialog.
- **Suggested Direction:** Preserve negotiated FTP capability flags (`mlsd_supported`, `mlst_supported`) across reconnect (or record precision on the `FileEntry` listing); disconnect orphaned sessions on Connect cancellation/failure; guard `RemotePaneCommand.Open` and gestures with `CanMutateRemoteEntries`.

### [x] B35. [Medium — SevenZip Plugin] `parse_list_output` ignores `Folder = +`, misclassifying Unix/libarchive directories without Windows `Attributes = D` as files; symlink entries only checked post-extraction
- **Locations:** [entries.rs](../plugins/sevenzip/backend/src/entries.rs#L14-L75), [ops.rs](../plugins/sevenzip/backend/src/ops.rs#L123-L235)
- **Mechanism:**
  1. `parse_list_output` computes `is_dir = attributes.contains('D') || path.ends_with(['\\', '/'])` and ignores `Folder = +`. `.7z` archives created without Win32 attributes (`libarchive`, `py7zr`, Unix tools) emit `Folder = +` with empty `Attributes =` and no trailing slash, causing `archive.list` to report directories as 0-byte files and `archive.read_entry` to fail at `ops.rs:200` (`!is_file()`).
  2. `parse_list_output` ignores `Symbolic Link` / `Hard Link` / `Attributes` (`L`) entries during pre-extract validation, so `7za x` extracts links to disk before `check_no_links` catches them (dangerous if `binaryOverride` points to an older 7-Zip version prior to 24.09).
- **Suggested Direction:** Parse `Folder = +` to set `is_dir = true`, and reject link entries during pre-extract `l -slt` validation before running `7za x`.

### [x] B36. [Medium — PluginHost] Uncaught `OverflowException` in `PluginPackageInstaller.Install` on ZIP64 sizes; premature `ForgetApproval` on failed upgrade/remove; `host.progress_begin` vs `connection.Closed` stuck Transfers row race
- **Locations:** [PluginPackageInstaller.cs](../src-winui/SimpleFile.PluginHost/Install/PluginPackageInstaller.cs#L83-L87), [PluginPackageInstaller.cs](../src-winui/SimpleFile.PluginHost/Install/PluginPackageInstaller.cs#L152-L153), [PluginPackageInstaller.cs](../src-winui/SimpleFile.PluginHost/Install/PluginPackageInstaller.cs#L226-L253), [PluginHostMethods.cs](../src-winui/SimpleFile.PluginHost/Backend/PluginHostMethods.cs#L42-L51), [PluginHostMethods.cs](../src-winui/SimpleFile.PluginHost/Backend/PluginHostMethods.cs#L97-L104)
- **Mechanism:**
  1. Line 84 runs checked `zip.Entries.Sum(entry => entry.Length)` outside both `try/catch` blocks; a ZIP64 archive whose declared sizes sum past `Int64.MaxValue` throws an uncaught `OverflowException` instead of `PluginInstallException`.
  2. `beforeMove?.Invoke(id)` / `beforeRemove(name)` (`ForgetApproval`) runs *before* `Directory.Move` verifies the plugin folder isn't locked, wiping the user's stored approval even when upgrading or removing an in-use plugin fails and leaves the plugin untouched.
  3. `PluginHostMethods` has no lock/`closed` guard between `connection.Closed` and `ProgressBegin`'s `operations[id] = 0`, so a backend crash/stop racing with `host.progress_begin` leaves a permanently stuck running Transfers row.
- **Suggested Direction:** Accumulate entry sizes with overflow-safe checking (`if (entry.Length > limits.MaxUncompressedBytes - total)`); invoke `ForgetApproval` after the filesystem move succeeds (or restore on failure); synchronize `closed` + `operations` in `PluginHostMethods` (matching `crates/sumafile-plugin/src/host.rs:298-315`).

### [x] B37. [Medium — WinUI / Races & Async] Unhandled `async void` handlers, `WorkspaceNavigationController` `NavigationToken` TOCTOU & stale `SelectedPath`, Clipboard Cut-Paste race, and `ScheduleInPlaceRefresh` / `OnFileChange` drops
- **Locations:**
  - [MainWindow.Transfer.cs](../src-winui/SimpleFile.App/MainWindow.Transfer.cs#L1935-L1944) (`OnSidebarDividerDoubleTapped`), [MainWindow.Places.cs](../src-winui/SimpleFile.App/MainWindow.Places.cs#L228-L245) (`OnDeleteSmartFolderClicked`)
  - [WorkspaceNavigationController.cs](../src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceNavigationController.cs#L311-L341), [WorkspaceNavigationController.cs](../src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceNavigationController.cs#L665-L760)
  - [MainWindow.FileOperations.cs](../src-winui/SimpleFile.App/MainWindow.FileOperations.cs#L96-L175)
  - [MainWindow.xaml.cs](../src-winui/SimpleFile.App/MainWindow.xaml.cs#L1467-L1471), [MainWindow.xaml.cs](../src-winui/SimpleFile.App/MainWindow.xaml.cs#L1550-L1565)
- **Mechanism:**
  1. `OnSidebarDividerDoubleTapped` awaits `ToggleSidebarAsync()` without `RunUiActionAsync`/`try/catch`, and `OnDeleteSmartFolderClicked` awaits `DialogHost.ShowAsync` outside its `try/catch`—allowing IPC/UI exceptions to crash the process on the `DispatcherQueue`.
  2. `WorkspaceNavigationController` checks `if (token == state.NavigationToken)` outside `lock (workspace.Gate)` in `catch`/`finally`, so an older navigation can clear `IsNavigating`/`ListingInProgress` for a newer in-flight navigation; `RefreshAsync` captures `selected` before awaiting I/O and overwrites a user selection made during the refresh.
  3. `PasteFromClipboard` unconditionally calls `clipboard.Clear()` when a Cut finishes without verifying `clipboard.Stamp` still matches, wiping a newer Cut/Copy made while the move was running; `CopyToClipboard`/`CutToClipboard` don't check staleness after `TrySetWindowsFileClipboardAsync`.
  4. `ScheduleInPlaceRefresh` replaces `affectedPaths` instead of accumulating them over the 350ms debounce window (dropping an earlier pane's refresh), and `OnFileChange` returns early for `_previewPresenter.CurrentPath` before invalidating thumbnails, shell icons, or scheduling a refresh.
- **Suggested Direction:** Wrap `async void` handlers in `RunUiActionAsync`/`try/catch`; verify `NavigationToken` inside `lock (workspace.Gate)` and preserve changed selections in `RefreshAsync`; check clipboard `Stamp` before clearing/writing; accumulate `affectedPaths` across debounce and invalidate caches even for the currently previewed file.
