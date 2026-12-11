# Transfer Safety Hardening (Part 1) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Prove by tests that an interrupted transfer never costs a file, recover what an interruption left when SumaFile next starts, and close the known power-loss gaps.

**Architecture:** A test-only crash point sits before every call that changes the file system; a test starts the engine in a child process that dies at crash point N, then runs recovery in the parent and checks invariants. While a task runs, the file service keeps a small list of the folders it writes into; a list still there at the next start names what to recover. A move makes each copy durable under its final name before it deletes the source.

**Tech Stack:** Rust (`sumafile-transfer`, `simplefile-service`, `simplefile-core`), C#/WinUI (`SimpleFile.App`, `SimpleFile.Core`, `SimpleFile.Ipc`), the IPC schema in `ipc/schema/v1`, GitHub Actions.

**Spec:** `docs/superpowers/specs/2026-11-29-transfer-safety-hardening-design.md`. Read it first; this plan argues from it. Its section "Found while planning" records what this plan changed in it.

## Global Constraints

- Branch `WorkingBranch` only. No push to `main`, no pull request, no force-push, no rebase of pushed commits. Do not push while a CI run the user started is going.
- Test first: every production change follows a test that was seen failing.
- Nothing is added to every copied file. `a_small_file_copied_into_a_new_folder_costs_these_operations` (`crates/simplefile-service/src/progress/bench.rs`) must pass unchanged.
- Crash points and everything that serves the crash tests compile only under the `test-support` feature of `sumafile-transfer` (or `#[cfg(test)]`). The app's build contains none of it.
- The 50 ms start-up budget is not raised. Start-up recovery is asked for after the first folder is shown and runs in the file service.
- Records written by this version are left alone by 1.1.5 and earlier nightlies; theirs are still recovered.
- Recovery never deletes a file that might be the only copy. Where it cannot tell, it keeps the file and reports it.
- No CPU-burning helpers; subagents that only read are fine.
- Linux development: the tests of `simplefile-service` and `simplefile-core` build on Linux only with a local patch that is not in the repository (the executor of this plan has it; it is applied before those tests and reversed before every commit). Known Linux-only failures: 8 in core, 10 in the service, 65 names in the C# suite; a run is good when it fails exactly those. Windows-only code is checked here with `cargo clippy --target x86_64-pc-windows-gnu` and proven only by CI, which the user starts.
- CI gates cost the user a manual run each. This plan has two: after Task 7 and after Task 13.
- Commit messages and docs: plain words, no model identifiers.

## Review Focus

Failure modes the spec implies and the tasks' main tests would not otherwise exercise. Each has a test in the task named.

1. **A drive that does not honour a flush** (some USB enclosures): a complete moved file can still end under its partial name with its source gone and no record line. Expected: recovery keeps it and reports it, never deletes it. Test in Task 10.
2. **Two SumaFile instances:** one recovers at start while the other runs a task into the same folders. Expected: a list or record held by a running task is skipped whole. Test in Task 9.
3. **A listed folder that cannot be reached** (drive unplugged, share offline): Expected: skipped without delay, its list kept for the next start, deleted after 30 days. Test in Task 9.
4. **A task with a great many destination folders:** Expected: one line per folder, written once, no flush per folder in a copy. Test in Task 8.
5. **Another spelling of the same folder** (case, a trailing separator, a `\\?\` prefix): the recomputed partial name does not match. Expected: the file is left alone; a wrong spelling never causes a delete. Test in Task 10.

---

### Task 1: Crash points

**Files:**
- Modify: `crates/sumafile-transfer/src/ops.rs`
- Modify: `crates/sumafile-transfer/Cargo.toml` (Windows: add the `Win32_System_Threading` feature of `windows-sys`)

**Interfaces:**
- Produces:
  - `pub fn crash_point(op: Op, path: &Path)`: empty without `test-support`.
  - Under `test-support`, `pub mod crash`: `pub const ROOT: &str = "SUMAFILE_CRASH_ROOT"`, `pub const AT: &str = "SUMAFILE_CRASH_AT"`, `pub const LOG: &str = "SUMAFILE_CRASH_LOG"`; `pub struct Entry { pub number: u64, pub op: Op, pub path: PathBuf, pub length: Option<u64> }`; `pub fn read_log(path: &Path) -> std::io::Result<Vec<Entry>>`; `pub fn arm(root: &Path, at: Option<u64>, log: &Path)` and `pub fn disarm()` for tests in one process.
  - Behaviour: armed from the three environment variables on first use, or by `arm`. A crash point on a path under the root gets the next number (from 1), appends one line `number<TAB>op<TAB>length or -<TAB>path` to the log with a single unbuffered write, and when its number equals `at` the process dies without unwinding: `TerminateProcess(GetCurrentProcess(), 0xC4A5)` on Windows, `std::process::abort()` elsewhere. `length` is the file's length at that moment for `Op::Flush`, `-` otherwise. Counting, logging and dying happen under one lock, so "the Nth" is one point.
  - For `Op::Rename` the path is the new name.

- [ ] **Step 1: Write the failing tests** in `ops.rs` (`mod tests`), using `arm` with a test-only action in place of dying (a `#[cfg(test)]` hook that records the number it fired at):
  - `a_crash_point_outside_the_root_is_not_counted`
  - `crash_points_are_numbered_and_logged_in_order`: three points on two paths; `read_log` returns numbers 1, 2, 3 with their ops and paths.
  - `only_the_nth_crash_point_fires_and_only_once`: `at = Some(2)`, four points; the action fired once, at 2.
  - `a_flush_logs_the_length_the_file_has`: a 5-byte file; the `Flush` entry has `length == Some(5)`, a `Write` entry has `None`.
  - `without_a_number_everything_is_logged_and_nothing_fires`
- [ ] **Step 2:** Run `cargo test -p sumafile-transfer --lib ops`. Expected: FAIL to compile (`crash_point`, `crash` not found).
- [ ] **Step 3:** Implement as specified above.
- [ ] **Step 4:** Run `cargo test -p sumafile-transfer --lib ops`. Expected: PASS. Run `cargo clippy -p sumafile-transfer --all-targets --all-features -- -D warnings` here and for `x86_64-pc-windows-gnu`. Expected: clean. Run `cargo build -p sumafile-transfer` (no features) and confirm `crash_point` compiles to an empty function (`cargo clippy -p sumafile-transfer -- -D warnings`).
- [ ] **Step 5:** Commit: `Crash points: a test-only marker before a change to the file system`.

### Task 2: A crash point before every change to the file system

**Files:**
- Create: `crates/sumafile-transfer/tests/crash_point_coverage.rs`
- Modify: `crates/sumafile-transfer/src/journal.rs`, `staging.rs`, `path_conflict.rs`
- Modify: `crates/simplefile-service/src/progress/execute.rs`, `parallel.rs`
- Modify: `crates/simplefile-core/src/file_ops/metadata_preserve.rs` (the functions the engine calls: `apply_basic_metadata_to_handle`, `preserve_basic_metadata`, `copy_alternate_streams`), `crates/simplefile-core/src/utils.rs` (`recreate_symlink`)

**Interfaces:**
- Consumes: `sumafile_transfer::ops::crash_point` (Task 1).
- Produces: every call that creates, writes, flushes, sets (times, attributes, length, allocation), renames, deletes, creates a folder or locks, in the files above and outside their test modules, has `crash_point(op, path)` before it.

- [ ] **Step 1: Write the failing test** `every_change_to_the_file_system_has_a_crash_point_before_it`. It reads each file above (by path from `CARGO_MANIFEST_DIR`), cuts it at its test module (`#[cfg(test)]` followed by `mod tests`), and for each line that makes one of these calls requires `crash_point(` within the six lines before it, or the comment `// crash-point: <reason>` on the line before (for a call that is not on a transfer's files, or that a caller's crash point covers): `fs::rename(`, `fs::remove_file(`, `fs::remove_dir(`, `fs::remove_dir_all(`, `fs::create_dir(`, `fs::create_dir_all(`, `fs::write(`, `File::create(`, `.write_all(`, `.write(`, `.sync_all(`, `.sync_data(`, `.set_len(`, `.set_permissions(`, `rename_exclusive(`, `recreate_symlink(`, an `OpenOptions` chain with `.create(true)` or `.create_new(true)`, and the Windows calls `SetFileInformationByHandle(`, `SetFileAttributesW(`, `DeleteFileW(`, `MoveFileExW(`, `LockFileEx(`. The failure message lists every uncovered `file:line`.
- [ ] **Step 2:** Run `cargo test -p sumafile-transfer --test crash_point_coverage`. Expected: FAIL, listing the uncovered calls.
- [ ] **Step 3:** Add the crash points (and the few waivers, each with its reason). Do not move or remove any `ops::record` call.
- [ ] **Step 4:** Run the coverage test. Expected: PASS. Run `cargo test -p sumafile-transfer`, the service's and core's tests (Linux patch), both clippy targets with `--all-features -D warnings`. Expected: the known baselines, lint clean. The bench test `a_small_file_copied_into_a_new_folder_costs_these_operations` passes unchanged.
- [ ] **Step 5:** Commit: `A crash point before every change a transfer makes to the file system`.

### Task 3: The crash runner and the first scenarios

**Files:**
- Create: `crates/simplefile-service/src/progress/crash.rs` (test code; `#[cfg(test)] mod crash;` in `progress.rs`)
- Modify: `crates/simplefile-service/src/progress/plan.rs` (`same_volume`: a `#[cfg(test)]` seam)

**Interfaces:**
- Consumes: `ops::crash::{ROOT, AT, LOG, read_log, Entry}`; `transfer_with_policy_blocking` and `Request` as `bench.rs` uses them; `sumafile_transfer::journal::recover_directory`.
- Produces (all test code):
  - `struct Fixture { operation: &'static str, sources: Vec<PathBuf>, destination: PathBuf, conflict: &'static str, policy: Policy, files: Vec<Expected>, replaced: Vec<(PathBuf, Vec<u8>)> }` and `struct Expected { source: PathBuf, destination: PathBuf, content: Vec<u8> }`.
  - `struct Scenario { name: &'static str, build: fn(&Path) -> Fixture }`. `build` creates the tree under the given root and is deterministic, so the child rebuilds the same description without touching the disk again (`describe` flag).
  - `fn sweep(scenario: &Scenario)`: for N = 1, 2, …: a fresh root; `build`; start the child; when the child ends normally, check the end state and stop; otherwise `recover`, `check`, `recover` again and check that nothing changed. Repeats `SUMAFILE_CRASH_SWEEPS` times (default 1).
  - The child: `#[test] fn crash_child()` returns at once unless `SUMAFILE_CRASH_SCENARIO` is set; otherwise it runs that scenario's transfer on the root named by `ROOT`. Started with `std::env::current_exe()` and `--exact progress::crash::crash_child --nocapture --test-threads=1`, and given up after 60 seconds.
  - `fn recover(fixture: &Fixture)`: `recover_directory` on the destination and every destination folder below it. (Task 9 adds start-up recovery here.)
  - `fn check(fixture: &Fixture, context: &str)`: invariants 1 to 5 of the spec. A failure names the scenario, N and the last five log entries.
  - Other volume: `SUMAFILE_CRASH_OTHER_VOLUME` names a folder; under `#[cfg(test)]`, `plan::same_volume` answers `false` for two paths of which exactly one lies under it. A move into that folder then copies and deletes, on one real volume.

- [ ] **Step 1: Write the scenarios and their tests** (they fail by not compiling until the runner exists; write runner and tests together, then prove the runner can fail in step 3):
  - `one_small_file_copied_into_an_empty_folder`: one 20 KiB file. The order is fixed here, so this sweep is exhaustive.
  - `three_files_copied_with_replace`: 20 KiB, 1 byte, and one of 9 MiB (more than two buffers); the destination already holds different files under two of the names.
  - `files_moved_to_another_volume`: the same three files, into the folder named as the other volume.
  - `a_folder_moved_on_the_same_volume`: one rename.
- [ ] **Step 2:** Run `cargo test -p simplefile-service --lib progress::crash` (Linux patch). Record what fails: each failure is a finding (see "Findings" in the spec). Expected for the runner itself: every sweep ends, and N reaches at least 8 for the one-file copy.
- [ ] **Step 3: Prove the checks can fail.** Temporarily make `recover` a no-op and run `one_small_file_copied_into_an_empty_folder`. Expected: FAIL on invariant 5 (a partial file or record left). Restore. Temporarily break invariant 3's subject by renaming the partial file to its final name in `check`'s setup for one N. Expected: FAIL on invariant 3. Restore.
- [ ] **Step 4:** Fix local findings test-first (a recovery rule, an order of two steps, a missing flush); bring a finding that needs a change of a record format or of the copy steps to the user before fixing it. List each finding in the commit message.
- [ ] **Step 5:** Run the service's tests. Expected: the 10 known failures and no other. Commit: `Crash tests: the engine is stopped before each change to the disk, and recovery is checked`.

### Task 4: The remaining scenarios, a second run, and lost unflushed data

**Files:**
- Modify: `crates/simplefile-service/src/progress/crash.rs`

**Interfaces:**
- Produces: invariant 6 (`fn rerun(fixture: &Fixture)`: the same request again with `replace` where the scenario replaced, then every expected file complete at its destination and a copy's sources intact; an item reported failed only because its source was already moved is allowed); `fn lose_unflushed(root: &Path, log: &[Entry])`: every file with a `Write` after its last `Flush` is cut, in place, to the length of that `Flush` (to zero without one); records included.

- [ ] **Step 1: Add the scenarios**, each a `#[test]` calling `sweep`: `a_copy_that_keeps_both` (invariants 1 to 5 only); `a_move_to_another_volume_with_replace`; `a_move_on_the_same_volume_with_replace` (the swap); `a_copy_written_directly` (`inplace: true`); `a_file_copied_in_several_streams` (`multi_thread_streams: 4`, `multi_thread_cutoff_mib: 1`, a 9 MiB file); `a_tree_two_levels_deep`; `a_hidden_source_file` (Windows: the Hidden attribute; elsewhere a dot name); `a_copy_in_checksum_mode`; `two_files_at_once` (`manual_concurrency: 2`, four small files).
- [ ] **Step 2: Add `rerun`** to every sweep but `a_copy_that_keeps_both`, and the derived state: after each crash and its checks, a second child run to the same N is made, `lose_unflushed` is applied in place to the tree it left, then `recover`, then invariants 1 to 4 and `rerun`. With "Flush to disk before finishing each file" on (the default) and for moves.
- [ ] **Step 3:** Run `cargo test -p simplefile-service --lib progress::crash`. Record findings; fix as in Task 3 step 4.
- [ ] **Step 4:** Commit: `Crash tests: every kind of transfer, a second run, and data that was never flushed`.

### Task 5: A move deletes a source only after its copy is durable under its name

Found while planning; see the spec. Today a move renames the partial file to its final name and deletes the source at once. Nothing forces the rename to disk first, so a power loss or a pulled drive in that moment leaves the file under its hidden partial name with its source gone, usually without its record line (which is never flushed) and without the attribute that tells recovery it is complete.

**Files:**
- Modify: `crates/simplefile-service/src/progress/execute.rs` (`copy_file_with_progress_versioned`, the step after the partial file has its final name)
- Modify: `crates/simplefile-service/src/progress/crash.rs`
- Modify: `crates/simplefile-service/src/progress/bench.rs` only if it pins a move's operations

**Interfaces:**
- Produces: in a move, after the partial file has its final name, the file is flushed once more (through the handle it was renamed through; reopened for writing when the rename went by path), with `crash_point(Op::Flush, dst)` before it. If that flush fails, the source is kept and the file is reported as failed: "Copied, but the copy could not be forced to disk; the source was kept".

- [ ] **Step 1: Write the failing tests** in `crash.rs`. They run a scenario to its end with logging on and no crash, and read the log:
  - `a_move_deletes_a_source_only_after_its_copy_is_durable_under_its_name`: in `files_moved_to_another_volume`, for every `Delete` of a path under the source root there is, before it, a `Rename` to that file's destination, and between the two a `Flush` of a path under the destination root.
  - `an_existing_file_is_moved_aside_only_after_its_record_is_on_disk`: in `three_files_copied_with_replace` and `a_move_on_the_same_volume_with_replace`, every `Rename` to a name ending `.sumafile-replace-backup` has before it a `Write` and then a `Flush` of a `.sumafile-partial.state` file in that folder.
- [ ] **Step 2:** Run them. Expected: the first FAILS (no flush between the rename and the delete); the second is expected to PASS and pins what holds.
- [ ] **Step 3:** Implement the flush.
- [ ] **Step 4:** Run both. Expected: PASS. Run the crash sweeps and the service's tests. Expected: baselines.
- [ ] **Step 5:** Count the cost: with `ops::Counter`, a moved small file costs one `Flush` more than before (two); a copied file costs what it did. Put both numbers in the commit message.
- [ ] **Step 6:** Commit: `A move forces each copy to disk under its final name before it deletes the source`.

### Task 6: A same-drive Replace without a record replaces in one step

**Files:**
- Modify: `crates/sumafile-transfer/src/path_conflict.rs` (a replacing rename)
- Modify: `crates/simplefile-service/src/progress/execute.rs` (`swap_source_into_place`)

**Interfaces:**
- Produces: `pub fn rename_replacing(source: &Path, destination: &Path) -> std::io::Result<()>` in `path_conflict.rs`: `MoveFileExW` with `MOVEFILE_REPLACE_EXISTING` on Windows, `fs::rename` elsewhere; refuses a destination that is a folder. `swap_source_into_place`: when `SwapRecord::begin` fails, the file is replaced by `rename_replacing(source, dst)`; no backup name is used. When that is refused, the file fails and nothing has changed.

- [ ] **Step 1: Write the failing tests:** in `path_conflict.rs`, `a_replacing_rename_puts_the_file_in_place_of_the_other` and `a_replacing_rename_refuses_a_folder`; in the service (beside the existing tests of the swap), `a_replace_without_a_record_leaves_no_backup_name_at_any_point`: with the record made impossible (a folder already under the record's name), the swap succeeds, the destination holds the source's content, and the crash log shows no `Rename` to a `.sumafile-replace-backup` name.
- [ ] **Step 2:** Run. Expected: FAIL (`rename_replacing` not found; the log shows the backup rename).
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run. Expected: PASS; service baselines; both clippy targets clean.
- [ ] **Step 5:** Commit: `Replace on a full drive: one rename, with no state in between to recover`.

### Task 7: CI: three sweeps, and a FAT and exFAT disk

**Files:**
- Modify: `.github/workflows/ci.yml` (the Rust job on `windows-2025`)
- Create: `.github/actions/setup-test-disk/action.yml`
- Modify: `scripts/lib/workflow-policy.mjs`, `scripts/tests/workflow-policy.test.mjs` if the policy pins the job's steps
- Modify: `crates/simplefile-service/src/progress/crash.rs`, `crates/sumafile-transfer/src/journal.rs` tests (roots from an environment variable)

**Interfaces:**
- Produces: the composite action makes a 256 MB virtual disk with `diskpart` (`create vdisk`, `attach vdisk`, `create partition primary`, `format fs=<exfat|fat32> quick`, `assign letter=<X>`), takes `filesystem` and `letter` as inputs, and fails with a clear message when the runner refuses. The test step sets `SUMAFILE_CRASH_SWEEPS=3`. A second test step runs `cargo test --locked -p sumafile-transfer -p simplefile-service -- journal crash` once with `SUMAFILE_TEST_ROOT=X:\` on exFAT and once on FAT32; the tests take their roots from `SUMAFILE_TEST_ROOT` when it is set and from the temp folder otherwise. The disk steps are `continue-on-error: false` only once they have been seen to work; in the first run they are allowed to fail (`continue-on-error: true`) so the gate still reads the rest.

- [ ] **Step 1:** Failing maintenance test in `scripts/tests/` : the Rust job sets `SUMAFILE_CRASH_SWEEPS` to 3 and runs the journal and crash tests with `SUMAFILE_TEST_ROOT` on a disk made by the action for `exfat` and for `fat32`.
- [ ] **Step 2:** Run `node --test scripts/tests/*.test.mjs`. Expected: FAIL. Implement the action, the workflow steps and the environment variable in the tests. Run again and `npm run check`. Expected: PASS.
- [ ] **Step 3:** Commit and push: `CI: crash sweeps three times, and the recovery tests on exFAT and FAT32`.
- [ ] **Step 4: User gate 1.** Ask the user to start CI. Read from the run: whether the crash sweeps pass on Windows (NTFS) and how long they take; whether the disk could be made; on exFAT and FAT32, whether the journal and crash tests pass. Then:
  - Windows-only findings on NTFS: fix as in Task 3 step 4.
  - The disk cannot be made: remove the disk steps, record F4 as a manual check in the roadmap, and go on.
  - Tests fail on exFAT or FAT32 because a file's ID changes on a rename: implement the rule of the spec's F4 test-first in `journal.rs` and `staging.rs` (on a file system without stable IDs, a partial file is recognised by its name alone and a file a Replace moved aside by its name, size and modification time; the record gains `backup_size` and `backup_modified`, both optional), and say so to the user. Which file systems lack stable IDs is decided from the volume's file-system name (`GetVolumeInformationW`): `FAT`, `FAT32`, `exFAT`.
  - Tests pass there: nothing changes; say so in the roadmap.

### Task 8: The list of folders a running task writes into

**Files:**
- Create: `crates/sumafile-transfer/src/open_list.rs` (and `pub mod open_list;` in `lib.rs`)
- Modify: `crates/sumafile-transfer/src/journal.rs` (`FolderRecords`, `StagingLease`, `FolderRecord`)
- Modify: `crates/simplefile-service/src/progress.rs`, `progress/reporting.rs` (`CopyContext`), `progress/parallel.rs`, `progress/execute.rs`
- Modify: `crates/simplefile-service/src/main.rs` or `lib.rs` (where the service starts: the lists' folder)

**Interfaces:**
- Produces:
  - `pub enum TaskKind { Copy, Move }`.
  - `pub struct Origin { pub sources: Vec<String>, pub pairs: Vec<(String, String)> }`: what the task was asked to transfer, kept only when there are at most 200 entries (`Origin::of_selection(&[String])`, `Origin::of_items(&[(String, String)])`, each returning an empty `Origin` above the limit).
  - `pub struct OpenList`; `OpenList::begin(directory: &Path, task: &str, kind: TaskKind, destination: &Path, origin: &Origin) -> Result<Arc<OpenList>, String>`: creates `<directory>/<task>.open`, held open and locked for the task's life; writes and flushes the first line `{"version":1,"task":…,"kind":"copy"|"move","destination":…,"sources":[…],"pairs":[[…,…]],"started":<seconds since 1970>}`.
  - `OpenList::enter(&self, folder: &Path)`: appends `{"folder":…}` once for each folder (spelled exactly as given), before anything is created in it; flushes when the last flush is more than a second ago. A failure is logged and does not fail the transfer.
  - `OpenList::left_behind(&self)`; `OpenList::end(self: Arc<Self>)`: deletes the file unless `left_behind` was called.
  - `pub fn use_directory(directory: Option<PathBuf>)` and `pub fn directory() -> Option<PathBuf>`: where lists go, for the process. Unset: no lists (existing tests are unaffected). The service sets `app_data_dir()/transfers` when it starts.
  - `FolderRecords::listed(operation_id: &str, list: Option<Arc<OpenList>>) -> Self`; `FolderRecords::new` stays and means no list. `FolderRecords::begin` calls `enter` with the partial file's folder before it creates the partial file. `FolderRecords::enter(&self, folder: &Path)` for the paths that keep a file's own record (write directly, links, the same-drive swap), called before that record is created.
  - Where a lease, a folder record or the swap ends without having removed what it made (the places that write a warning today: `StagingLease`'s and `FolderRecord`'s `Drop`, and the failed swap in `execute.rs`), `left_behind` is called.
  - `CopyContext` gains `list: Option<Arc<OpenList>>`. `transfer_with_policy_blocking` begins the list (when `open_list::directory()` is set) before the pass and ends it after, on every way out.

- [ ] **Step 1: Write the failing tests** in `open_list.rs`:
  - `the_first_line_names_the_task_and_is_on_disk_at_once` (read the file back while the list is open, through a second handle; with the crash log, a `Flush` of the list precedes the first `Write` of any other file).
  - `a_folder_is_listed_once_however_often_it_is_entered`
  - `ten_thousand_folders_cost_no_flush_each`: enter 10,000 folders in a loop; the crash log holds at most three `Flush` entries for the list. (Review Focus 4.)
  - `a_list_ends_with_its_task`, `a_task_that_left_something_keeps_its_list`
  - `more_than_two_hundred_sources_are_not_kept`
  - `a_list_that_cannot_be_written_does_not_stop_the_transfer` (the folder is a file)
  and in `journal.rs`: `a_folder_is_in_the_list_before_its_first_partial_file_exists` (crash log: the list's `Write` of the folder line comes before the `Open` that creates the partial file) and `a_lease_that_could_not_clean_up_keeps_the_list`.
- [ ] **Step 2:** Run `cargo test -p sumafile-transfer --lib open_list journal`. Expected: FAIL to compile.
- [ ] **Step 3:** Implement the module and the journal changes. Then the service: failing test in `progress.rs` tests, `a_finished_copy_leaves_no_list_and_a_killed_one_leaves_it` (the second half through `crash.rs`: after any crash of `one_small_file_copied_into_an_empty_folder` at N ≥ 2, exactly one `.open` file names the destination folder). Run, see it fail, wire `transfer_with_policy_blocking`, `CopyContext` and the own-record call sites, run again.
- [ ] **Step 4:** Run the transfer crate's tests, the service's tests, the crash sweeps, both clippy targets. Expected: baselines; `a_small_file_copied_into_a_new_folder_costs_these_operations` unchanged (the list is outside the counted folder).
- [ ] **Step 5:** Commit: `A running transfer keeps a list of the folders it writes into`.

### Task 9: Recovery at start

**Files:**
- Create: `crates/sumafile-transfer/src/interrupted.rs` (and `pub mod interrupted;`)
- Modify: `crates/sumafile-transfer/src/journal.rs` (`recover_directory` reports what it did)
- Modify: `crates/simplefile-service/src/progress/crash.rs` (`recover` also runs start-up recovery; invariant 5 now covers lists)

**Interfaces:**
- Consumes: `open_list` (Task 8).
- Produces:
  - `#[derive(Default)] pub struct Report { pub finished_moves: Vec<PathBuf>, pub removed: Vec<PathBuf>, pub restored: Vec<PathBuf>, pub kept: Vec<PathBuf>, pub unreachable: usize }`.
  - `pub fn recover_directory_into(directory: &Path, report: &mut Report) -> Result<(), String>` in `journal.rs`; `recover_directory` calls it with a report it drops. `finished_moves`: a file `keep_only_copy` gave its name; `removed`: a partial file or a backup deleted; `restored`: an original put back; `kept`: what a retained record names.
  - `pub(crate) struct ParsedList { pub task: String, pub kind: TaskKind, pub destination: PathBuf, pub sources: Vec<String>, pub pairs: Vec<(String, String)>, pub started: u64, pub folders: Vec<PathBuf> }` and `fn parse(text: &str) -> Option<ParsedList>`.
  - `pub fn recover_interrupted(directory: &Path) -> Report`: for each `*.open` in `directory` that can be locked (its task is not running): parse it; for each listed folder that exists, `recover_directory_into` (and Task 10's leftovers); delete the list when every listed folder was dealt with; a folder that cannot be reached counts in `unreachable` and keeps the list; a list whose `started` is more than 30 days ago is deleted whatever it names. A list that cannot be parsed past its first line is used as far as it reads. Reaching a folder is one `symlink_metadata`; nothing is retried.

- [ ] **Step 1: Write the failing tests** in `interrupted.rs` (states built by hand, as `journal.rs` tests do):
  - `a_dead_tasks_folders_are_recovered_and_its_list_removed`
  - `a_running_tasks_list_is_left_alone` (the list is held locked by a live `OpenList`; nothing in its folders is touched). (Review Focus 2.)
  - `a_folder_that_cannot_be_reached_keeps_its_list`, `a_list_older_than_thirty_days_is_removed`. (Review Focus 3.)
  - `the_report_says_what_was_done` (one finished move, one removed partial file, one restored original, one kept file: each path in its field).
  - `a_torn_last_line_does_not_lose_the_folders_before_it`
- [ ] **Step 2:** Run `cargo test -p sumafile-transfer --lib interrupted`. Expected: FAIL to compile.
- [ ] **Step 3:** Implement. Then in `crash.rs`: `recover` calls `recover_interrupted` on the scenario's lists folder (the child is given it through `open_list::use_directory`), and invariant 5 requires that no `.open` file is left.
- [ ] **Step 4:** Run the transfer crate's tests and the crash sweeps. Expected: PASS; findings handled as in Task 3 step 4.
- [ ] **Step 5:** Commit: `Recovery at start: the folders of a transfer that did not end are cleaned up, with a report`.

### Task 10: Files that no record names

**Files:**
- Modify: `crates/sumafile-transfer/src/interrupted.rs`
- Modify: `crates/sumafile-transfer/src/staging.rs` only to make `staging_path_for` and the record-name helpers reachable from `interrupted.rs`

**Interfaces:**
- Consumes: `staging_path_for(final_path, operation_id)`; the own record's name (`staging_path_for(final_path, "ownership")` plus `.state`); the folder record's name (`FOLDER_RECORD_PREFIX`, the hash of the folder's key and the task); the list's `kind`, `destination`, `sources` and `pairs`.
- Produces, inside `recover_interrupted`, after `recover_directory_into` on a folder of a dead task:
  - `fn source_of(list: &ParsedList, final_path: &Path) -> Option<PathBuf>`: for `pairs`, the pair whose destination is `final_path`; for `sources`, the source whose file name is the first component of `final_path` below the list's destination, joined with the rest. `None` when neither applies.
  - For each file named `.<name>.<16 hex>.sumafile-partial` that no remaining record names: `final = folder/<name>`; skipped when `<name>` ends with `~` (a shortened name) or when `staging_path_for(final, task)` is not this path. Otherwise: a **copy's** is removed; a **move's** that is empty is removed; a move's with data is removed only when `source_of(final)` is a file whose first bytes are exactly the partial file's bytes (and it is at least as long); else it is kept and reported in `kept`.
  - For each own record without one complete line, at least ten seconds old and not locked: when the file it stands for exists, is a regular file and is **empty**, both are removed; otherwise the rule of today stands.
  - A folder record of this task without one complete line is removed at once.

- [ ] **Step 1: Write the failing tests:**
  - `a_copys_partial_file_without_a_line_is_removed`
  - `a_moves_empty_partial_file_is_removed`
  - `a_moves_partial_file_whose_source_still_holds_its_bytes_is_removed`
  - `a_moves_partial_file_whose_source_is_gone_is_kept_and_reported` (Review Focus 1: complete data, no line, no source: never deleted)
  - `a_moves_partial_file_that_differs_from_its_source_is_kept`
  - `a_partial_file_of_another_task_is_left_alone`
  - `a_partial_file_under_another_spelling_of_its_folder_is_left_alone` (the list names `…/Dest/` or another case; the name does not match; nothing is deleted). (Review Focus 5.)
  - `a_shortened_partial_name_is_left_alone`
  - `an_empty_file_that_write_directly_never_wrote_is_removed_with_its_record`
  - `a_file_with_content_beside_an_empty_record_is_never_removed`
  - `source_of_maps_a_selection_and_a_list_of_pairs`
- [ ] **Step 2:** Run `cargo test -p sumafile-transfer --lib interrupted`. Expected: the new tests FAIL (files still there).
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the transfer crate's tests and the crash sweeps (invariants 3 and 5 are now expected to hold at every N for `a_copy_written_directly`). Expected: PASS.
- [ ] **Step 5:** Commit: `Leftovers no record names: removed when they are provably a dead transfer's and no only copy`.

### Task 11: The request, and the service's part

**Files:**
- Modify: `ipc/schema/v1/commands.json`, `ipc/schema/v1/types.json`
- Run: `node scripts/generate-ipc-bindings.mjs` (regenerates `crates/simplefile-ipc/src/protocol_generated.rs`, `src-winui/SimpleFile.Ipc/Protocol.Generated.cs`, `NamedPipeJsonClient.Generated.cs`)
- Create: `crates/simplefile-service/src/interrupted_transfers.rs`
- Modify: `crates/simplefile-service/src/dispatch/handlers.rs`, `dispatch/tests.rs`, `session/tests.rs`, `lib.rs`
- Modify: `src-winui/SimpleFile.Ipc/ISimpleFileIpc.cs`, `src-winui/SimpleFile.Core/FileOperationService.cs`, `src-winui/SimpleFile.Tests/NullIpc.cs`
- Modify: `docs/winui-migration/parity-gate.md` (the method count goes from 86 to 87) and whatever `npm run check` pins about it

**Interfaces:**
- Produces: request `recover_interrupted_transfers`, no parameters, result `InterruptedTransfers { finishedMoves: number, removed: number, restored: number, kept: string[], unreachable: number }` (`kept`: at most 20 paths; the counts are complete). Answered on the transfer lane (`BlockingLane::Transfer`), not on the session loop. The service runs `recover_interrupted` on `open_list::directory()` (nothing to do when it is unset) at most once per process: a second request answers with zeros. C#: `Task<InterruptedTransfers> RecoverInterruptedTransfersAsync(CancellationToken ct = default)` on `ISimpleFileIpc` and `FileOperationService`.

- [ ] **Step 1: Write the failing tests:** Rust, in `session/tests.rs`: `recover_interrupted_transfers_answers_what_it_did` (a planted dead list and partial file in a temp lists folder; the answer counts one removed) and `…_answers_once` ; in `dispatch/tests.rs` add the method to the table of methods. C#, in a new `InterruptedTransfersIpcTests.cs`: the client sends `recover_interrupted_transfers` and reads the five fields.
- [ ] **Step 2:** Run both suites. Expected: FAIL (unknown method; `RecoverInterruptedTransfersAsync` not found).
- [ ] **Step 3:** Schema, generator, handler, C# interface and service.
- [ ] **Step 4:** Run the service's tests, the C# suite, `npm run check`, `node --test scripts/tests/*.test.mjs`. Expected: baselines and green.
- [ ] **Step 5:** Commit: `The app can ask the service to recover interrupted transfers`.

### Task 12: The app asks once, and says what was done

**Files:**
- Create: `src-winui/SimpleFile.Core/InterruptedTransfersText.cs`
- Create: `src-winui/SimpleFile.Tests/InterruptedTransfersTextTests.cs`
- Modify: `src-winui/SimpleFile.App/MainWindow.xaml.cs` (after `RunDeferredStartupNavigationAsync` completes), `MainWindow.UiSmoke.cs` and a new `MainWindow.UiSmoke.InterruptedTransfer.cs`, `scripts/smoke-winui-ui.ps1` (plants the state before the app starts)
- Modify: `src-winui/SimpleFile.Tests/` a source-shape test for the wiring

**Interfaces:**
- Produces: `public static class InterruptedTransfersText { public static string? Message(InterruptedTransfers result) }`: `null` when all counts are zero and nothing is kept or unreachable. Otherwise one text, parts joined by ", " after "An interrupted transfer was cleaned up: ": "N moved file(s) finished", "N leftover(s) removed", "N original(s) put back". Then, when files were kept: " N file(s) were kept because they may be the only copy: " and the first three paths, then "and N more". When folders could not be reached and nothing else happened: "N folder(s) of an interrupted transfer cannot be reached now; SumaFile will look again at the next start." The app shows it with `ShowMessage("Transfers", text, InfoBarSeverity.Informational)`, or `Warning` when anything was kept.
- The call is made once per window start, after the deferred start-up navigation has finished, off the UI thread; an exception from it is written to the status text and nothing else.

- [ ] **Step 1: Write the failing tests** `InterruptedTransfersTextTests`: nothing done gives `null`; "1 moved file finished"; singular and plural for each part; three kept paths listed and "and 2 more" for five; the unreachable sentence. And the shape test `TheAppAsksForInterruptedTransfersAfterTheFirstFolderIsShown`: `RecoverInterruptedTransfersAsync` is called in the continuation of `RunDeferredStartupNavigationAsync` and nowhere before the window is shown.
- [ ] **Step 2:** Run the C# suite. Expected: FAIL (types not found).
- [ ] **Step 3:** Implement the text, the call and the message.
- [ ] **Step 4:** Smoke: the script plants, in the run's app-data folder, a dead list and beside a test folder a copy's partial file; the scenario `interrupted-transfer` waits for the message bar and asserts its text names one leftover removed and that the partial file is gone. Add the scenario's name to `docs/WINUI_RUNTIME_VERIFICATION.md`.
- [ ] **Step 5:** Run the C# suite, the App type-check, `npm run check`, the maintenance tests. Expected: baselines and green. Commit: `After a start, SumaFile says what it cleaned up from an interrupted transfer`.

### Task 13: Docs, the benchmark's counts, the second gate and the review

**Files:**
- Modify: `docs/TRANSFER_TUNING.md` ("How a file is copied" step 6, "Moves", "What a transfer can leave in a destination folder", "Recovery"), `docs/ROADMAP.md` (Transfers: remove what is closed, add what the review focus leaves open), `docs/CHANGELOG.md` (Unreleased), `docs/RELEASE_1.2.0.md` only if this ships in 1.2.0 (ask the user), `docs/ARCHITECTURE.md` (the list, start-up recovery, the request), `docs/CI_MAINTENANCE.md` (the crash sweeps and the test disk), the spec ("What was built")

- [ ] **Step 1:** Write the docs from what was built, not from this plan. State plainly: what the crash tests cover and that the sweep is a sample where the engine uses a second thread; that the power-loss check is a model; the cost of Task 5 in operations (and that its time on a hard disk or a USB drive was not measured here); how to run the benchmark's move case on the user's PC before and after.
- [ ] **Step 2:** Final checks: `cargo fmt --all -- --check`; both clippy targets with CI's flags; every Rust test here against the baselines; the C# suite; the App type-check; `npm run check`; `node --test scripts/tests/*.test.mjs`; `npm run check:security`. Commit and push.
- [ ] **Step 3: User gate 2.** Ask the user to start CI (or Nightly, which starts it). Read the Rust job, the WinUI job's `interrupted-transfer` scenario, and the installer verification. Fix what fails, test-first.
- [ ] **Step 4:** Whole-branch review by a fresh reviewer on the most capable model, with this plan, the spec, the Review Focus and the ledger's rulings. Fix Critical and Important findings test-first in one pass; ledger the rest.
- [ ] **Step 5:** Report to the user: what is proven here, what CI proved, the findings the crash tests made and their fixes, the rulings, the deferred minors, and the manual check that remains (a real power cut during a large move).
