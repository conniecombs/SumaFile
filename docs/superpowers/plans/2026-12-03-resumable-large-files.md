# Large Files That Can Be Continued: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A file of 64 MiB or more that stops is continued from its last checkpoint instead of being copied again, by any later try, round, pass, Retry or Continue, and a failed task can be retried from its row.

**Architecture:** A large file gets a record of its own (version 3) beside its partial file; the record gains a line for every checkpoint, which is written only after the partial file was flushed. A file that stops is left with its record instead of being deleted; recovery leaves such a pair alone for 7 days. A pass that copies the same source to the same destination takes the pair over through its record and goes on at the last checkpoint. In Checksum mode each checkpoint carries a BLAKE3 fingerprint of its block, and kept blocks are read back from the destination and compared before they are trusted.

**Tech Stack:** Rust (`sumafile-transfer` = XFER, `simplefile-service` = SVC), C# WinUI (`SimpleFile.Core`, `SimpleFile.App`, `SimpleFile.Ipc`), the IPC schema in `ipc/schema/v1`, PowerShell 7 for the share test.

**Spec:** `docs/superpowers/specs/2026-12-03-resumable-large-files-design.md`

## Global Constraints

- Branch `WorkingBranch` only. No push to `main`, no pull request, no force-push, no amend or rebase of pushed commits.
- Test first: every change of behaviour has a test that failed before the change.
- 64 MiB is where a file becomes resumable. A checkpoint is taken when at least 15 seconds have passed and at least 64 MiB were written since the last one, at the last byte, and when a file is given up with its bytes not in doubt. Kept files are cleaned up after 7 days, counted from the record's last line. All four values are reachable from tests through seams.
- A checkpoint line is written only after the partial file was flushed, and is flushed itself.
- Recovery never deletes a file that may be the only copy of a moved file, kept or not, whatever its age.
- The record stays in the destination folder, is named `<partial name>.state`, and holds the partial file's name, so that this build's recovery at start and earlier builds leave the pair alone.
- Cancel by the user deletes what was kept. A stopped pass, a failed file, a crash and closing SumaFile keep it.
- Not resumable, and unchanged: files under 64 MiB, files written directly under their final name, files copied by their server, FTP/SFTP transfers.
- The startup budget of 50 ms is not raised. No setting is added.
- Texts follow the style of the existing ones: plain sentences, no jargon.
- Local checks before every push: `rust-check.sh` (baselines: core 8, service 10 failures on Linux), the Windows type-check (`xcheck.sh clippy … -D warnings`), `cstest.sh` against the 65 baseline names, `npm run check`, `node --test scripts/tests/*.test.mjs`.

## Review Focus

1. A kept file whose attributes were already set (read-only, not hidden) when its rename was refused: it is opened, checked and renamed again. Test in Task 3.
2. A kept file whose identity on the volume changed: continued only after its bytes were compared, deleted only as a copy's and by its name, never taken over under a name its record's pass did not make. Tests in Tasks 1 and 3.
3. Two passes that want the same kept file: one takes it, the other copies as today, neither deletes what the other holds. Test in Task 1.
4. A stop between the flush of the file and the flush of the checkpoint line, and in the middle of a line: the last complete line is the checkpoint. Tests in Tasks 1 and 12.
5. A move whose source is gone while a kept file with checkpoints is there: never deleted, at any age. Test in Task 1.

---

## File structure

| File | Responsibility |
| --- | --- |
| `crates/sumafile-transfer/src/resume.rs` (new) | The values (64 MiB, 15 s, 7 days), the record's header and checkpoint lines, folding lines into what is on the drive. No I/O. |
| `crates/sumafile-transfer/src/journal.rs` | The version 3 record: begin, checkpoint, keep, take over, list and discard kept files; recovery's rules for it. |
| `crates/sumafile-transfer/src/task.rs` | Whether a file that ends now deletes what it kept (the user cancelled) or keeps it. |
| `crates/sumafile-transfer/src/reliability.rs` | `Failure.kept`. |
| `crates/sumafile-transfer/src/interrupted.rs`, `open_list.rs` | A list stays while something of it is kept; the report at start names kept files. |
| `crates/simplefile-service/src/progress/checkpoint.rs` (new) | `Checkpointer`: when a checkpoint is due, the flush, the block fingerprint. |
| `crates/simplefile-service/src/progress/execute.rs` | Which files are resumable, taking over, `Partial::Kept`, keeping instead of deleting, verification by blocks. |
| `crates/simplefile-service/src/progress/parallel.rs`, `progress.rs` | Rounds take over; a stop is told from a cancel; the outcome lists kept files. |
| `crates/simplefile-service/src/progress/kept.rs` (new) | Service-level tests of the whole behaviour, and `discard_kept_files`. |
| `ipc/schema/v1/*.json`, `scripts/generate-ipc-bindings.mjs`, generated bindings | `discard_kept_files`, the new fields. |
| `src-winui/SimpleFile.Core/TransferKeptFiles.cs` (new) | What a row kept, which rows offer Retry, what Retry starts, the texts. |
| `src-winui/SimpleFile.Core/TransferManagerViewModel.cs` | The row's kept files, `CanRetry`, Remove, Clear completed. |
| `src-winui/SimpleFile.App/*` | The Retry button, the question about failed files, the message at start, closing. |

---

### Task 1: The record of a file that can be continued (XFER)

**Files:**
- Create: `crates/sumafile-transfer/src/resume.rs`
- Modify: `crates/sumafile-transfer/src/journal.rs`, `crates/sumafile-transfer/src/lib.rs`
- Test: in both files' `tests` modules

**Interfaces:**
- Produces (`resume.rs`):
  - `pub const RESUMABLE_FROM: u64 = 64 * 1024 * 1024; pub const CHECKPOINT_AFTER: Duration = 15 s; pub const CHECKPOINT_BYTES: u64 = 64 MiB; pub const KEEP_FOR: Duration = 7 days;`
  - `pub struct Header { pub pass: String, pub source_len: u64, pub source_modified: i64 }` (nanoseconds since 1970; serde)
  - `pub struct Checkpoint { pub at: u64, pub time: u64, pub hash: Option<String>, pub ranges: Vec<[u64; 3]> }` (`time` in seconds since 1970; `ranges` are `[start, done, end]`)
  - `pub struct Block { pub end: u64, pub hash: Option<[u8; 32]> }`
  - `pub struct Kept { pub at: u64, pub time: u64, pub blocks: Vec<Block>, pub ranges: Vec<[u64; 3]> }`
  - `pub fn fold<'a>(lines: impl Iterator<Item = &'a [u8]>) -> Kept` (a checkpoint line adds a block; a line `{"cut": n}` drops every block that ends after `n`; any other line is passed over)
  - `pub fn contiguous(ranges: &[[u64; 3]]) -> u64` (the first byte that is not on the drive)
  - `impl Kept { pub fn fingerprinted(&self) -> bool; pub fn expired(&self, now: SystemTime) -> bool }`
  - `pub fn modified_nanos(time: SystemTime) -> i64`
- Produces (`journal.rs`):
  - `Record.resume: Option<resume::Header>`; a record with it has `version == 3`.
  - `StagingLease::begin_resumable(source: &str, destination: &Path, staged: &Path, moved: Option<u64>, header: resume::Header) -> Result<Self, String>`
  - `StagingLease::take_over(source: &str, destination: &Path, wanted: &resume::Header, moved: Option<u64>, now: SystemTime) -> Option<TakenOver>`; `pub struct TakenOver { pub lease: StagingLease, pub proven: bool }`
  - `StagingLease::checkpoint(&mut self, at: u64, hash: Option<[u8; 32]>, ranges: &[[u64; 3]]) -> Result<(), String>`
  - `StagingLease::cut_to(&mut self, at: u64) -> Result<(), String>`
  - `StagingLease::kept(&self) -> Option<&resume::Kept>` (`None` for a lease that is not resumable)
  - `StagingLease::staged(&self) -> &Path`
  - `StagingLease::keep(self) -> u64` (ends the lease, leaves file and record, tells the list; answers `kept().at`)
  - `StagingLease::adopt_identity(&mut self) -> Result<(), String>`
  - `pub struct KeptFile { pub source: String, pub destination: PathBuf, pub staged: PathBuf, pub bytes: u64 }`
  - `pub fn kept_files(directory: &Path, now: SystemTime) -> Vec<KeptFile>`
  - `pub fn discard_kept(destination: &Path) -> Result<Option<u64>, String>`
  - `pub fn recover_directory_as_of(directory: &Path, report: &mut Report, now: SystemTime) -> Result<(), String>`; `recover_directory_into` calls it with the time now.

- [ ] **Step 1: Tests of `resume.rs`** (`fold` and `contiguous`)

```rust
#[test] fn the_last_complete_line_is_the_checkpoint() {
    let lines = [br#"{"at":100,"time":5}"#.as_slice(), br#"{"at":250,"time":9,"hash":"ab"}"#, br#"{"at":4"#];
    let kept = fold(lines.into_iter());
    assert_eq!((kept.at, kept.time, kept.blocks.len()), (250, 9, 2));
}
#[test] fn a_cut_drops_the_blocks_after_it() {
    // checkpoints at 100, 250, 400, then {"cut":250}, then a checkpoint at 300
    // => at == 300, blocks end at [100, 250, 300]
}
#[test] fn the_ranges_of_the_last_checkpoint_say_what_is_missing() {
    assert_eq!(contiguous(&[[0, 40, 100], [100, 200, 200]]), 40);
    assert_eq!(contiguous(&[[0, 100, 100], [100, 150, 200]]), 150);
    assert_eq!(contiguous(&[]), 0);
}
#[test] fn a_kept_file_expires_seven_days_after_its_last_line() { /* time + KEEP_FOR */ }
```

- [ ] **Step 2: Run** `cargo test --locked --lib -- resume::` in `crates/sumafile-transfer`. Expected: does not compile (module missing).
- [ ] **Step 3: Implement `resume.rs`.** Run again. Expected: PASS.
- [ ] **Step 4: Tests of the record** (in `journal.rs`)

```rust
fn a_resumable_lease_keeps_its_file_and_record()            // begin_resumable, checkpoint(3 MiB), keep() == 3 MiB; both files there; recover_directory leaves them
fn a_kept_file_is_taken_over_by_its_record()                 // take_over with the same source/len/time => Some, proven, lease.kept().at == checkpoint; staged path is the old one
fn a_kept_file_of_another_source_is_deleted_not_taken_over() // other source path, other length, other time: each => None, and both files are gone
fn a_kept_file_a_pass_holds_is_left_alone()                  // while a lease lives: take_over => None, discard_kept => Ok(None), files there
fn a_kept_file_is_cleaned_up_after_seven_days()              // recover_directory_as_of(now + 7 d + 1 s) removes both; at 6 days leaves both
fn a_kept_file_of_a_move_whose_source_is_gone_is_never_deleted() // moved = Some(len), source removed, 30 days later: still there
fn a_kept_file_that_changed_identity_is_unproven()           // replace the partial by a copy of it: take_over => Some with proven == false
fn a_file_under_a_name_the_pass_did_not_make_is_not_taken_over() // record's pass does not give the staged name: None, files kept, logged
fn a_torn_checkpoint_line_is_passed_over()                   // append half a line to the record: kept().at is the line before
fn discarding_deletes_the_file_and_its_record()              // discard_kept => Ok(Some(bytes)); kept_files is empty after
fn an_earlier_build_leaves_the_record_alone()                // the record's last line parsed as today's `Record` with version 1 or 2 fails or says 3
```

- [ ] **Step 5: Run them.** Expected: do not compile.
- [ ] **Step 6: Implement in `journal.rs`.** The record is the file's own record (`record_path(staged)`); its first line is the `Record` with `version: 3` and `resume`; `checkpoint` appends one line with `persist`'s rules (one write, then `sync_all`, the 4 MiB limit, a torn line before it closed with a newline). `take_over` looks at the folder's records whose name starts with `.` + the destination's name, locks one, reads its lines, and compares. Recovery (`recover_directory_as_of`): only copy first; then a version 3 record with a checkpoint that is not expired is left with its file; otherwise it is cleaned up, and a copy's file whose identity changed is deleted when `staging_path_for(destination, pass)` gives its name.
- [ ] **Step 7: Run** the crate's tests. Expected: all pass (307 before this task, plus the new ones).
- [ ] **Step 8: Commit** `Transfers: a record for a file that can be continued`.

### Task 2: Checkpoints while a file is copied, and a file that stops is kept (SVC)

**Files:**
- Create: `crates/simplefile-service/src/progress/checkpoint.rs`, `crates/simplefile-service/src/progress/kept.rs` (tests)
- Modify: `crates/simplefile-service/src/progress/execute.rs`, `progress.rs`, `crates/sumafile-transfer/src/reliability.rs`, `crates/sumafile-transfer/src/task.rs`

**Interfaces:**
- Consumes: Task 1.
- Produces:
  - `Failure.kept: Option<u64>`, `Failure::keeping(self, bytes: u64) -> Self` (XFER `reliability.rs`).
  - `Task::cancel_by_user(&self)`, `Task::stop(&self)`, `Task::discards(&self) -> bool` (true after `cancel_by_user` unless `stop` came first).
  - `pub(crate) struct Checkpointer<'a>` with `new(lease: &'a mut StagingLease, at: u64, fingerprints: bool, dst: &Path) -> Self`, `wrote(&mut self, file: &fs::File, bytes: &[u8], upto: u64) -> Result<(), Failure>`, `complete(&mut self, file: &fs::File, upto: u64) -> Result<(), Failure>`, `at(&self) -> u64`.
  - Test seams in `execute.rs::test_faults`: `resumable_under(root: &Path, from: u64, every_bytes: u64)` (a file under `root` is resumable from `from` bytes and is checkpointed every `every_bytes`, whatever time has passed), `fail_reading_at(name: &str, offset: u64, times: u32)`.
  - `copy_file_attempt_versioned(..., checkpoints: Option<&mut Checkpointer<'_>>)`.

- [ ] **Step 1: Tests** (`kept.rs`, against `transfer_with_policy_blocking`, 4 MiB files, resumable from 1 MiB, a checkpoint every 1 MiB)

```rust
fn a_file_copied_in_one_go_leaves_nothing_behind()            // destination identical; no partial, no record
fn a_file_that_fails_is_kept_with_its_record()                // the source fails for good at 2.5 MiB: outcome names the file; partial there, length >= 2 MiB; kept_files(folder) says 2 MiB or more
fn a_file_under_the_size_is_deleted_as_before()               // 512 KiB file, same failure: no partial
fn a_cancelled_file_is_deleted()                              // cancel flag set at 2.5 MiB: no partial, no record
fn a_file_whose_source_changed_is_deleted()                   // source rewritten at 2.5 MiB: no partial
fn a_file_written_directly_is_deleted_as_before()             // policy.inplace: no file left
fn checkpoints_cost_one_flush_and_one_line_each()             // ops counted: Flush(dst) and Write(record) once a checkpoint, none in a file under the size
```

- [ ] **Step 2: Run** (`git apply core-linux-build.patch`, `cargo test --locked --lib -- kept::`, unpatch). Expected: fail (nothing is kept).
- [ ] **Step 3: Implement.** In `copy_file_once`: a file that is not written directly and has `file_len >= RESUMABLE_FROM` begins with `StagingLease::begin_resumable` (`.in_list(ctx.records.list())`, the folder entered as for a file with its own record); the three sequential routines call `Checkpointer::wrote` after each buffer they wrote and `complete` after the flush at the end. A checkpoint flush that fails is a failed flush of the file; a line that cannot be written ends checkpointing for the file and is logged once. In the `Err` arm: the lease is kept (`lease.keep()`, the failure `.keeping(bytes)`) when it has a checkpoint, the failure is not "source changed", and `!ctx.progress.task.discards()`; before that, when the failure does not put the bytes in doubt and is no cancel, what is written is flushed and checkpointed. Otherwise `abort` as today.
- [ ] **Step 4: Run** the service's tests. Expected: `kept::` pass; the rest as before (10 baseline failures).
- [ ] **Step 5: Commit** `Transfers: checkpoints while a large file is copied; a file that stops is kept`.

### Task 3: A kept file is taken over (SVC)

**Files:** Modify `execute.rs`, `parallel.rs`; tests in `kept.rs`.

**Interfaces:**
- Consumes: Tasks 1 and 2.
- Produces: `Partial::Kept { at: u64, proof: Proof }`, `pub(crate) enum Proof { Trusted, Fingerprints, Source }`.

- [ ] **Step 1: Tests**

```rust
fn the_next_round_takes_the_kept_file_over()                  // a failure that is retried in a later round: reads of the source in round 2 start at the checkpoint (ops log), destination identical
fn a_later_pass_continues_where_the_file_stopped()            // pass 1 fails for good; pass 2 (new ID, items with "error"): source read from the checkpoint on; identical; nothing left
fn the_same_copy_started_again_continues_it()                 // a plain first pass over the same selection takes it over too
fn a_complete_kept_file_is_renamed_without_reading_the_source() // the rename is refused once (seam): kept at full length; next pass: 0 reads of the source
fn a_complete_kept_file_that_is_read_only_is_renamed()        // the source is read-only: as above (Review Focus 1)
fn a_source_that_changed_starts_the_file_again()              // other length before pass 2: kept file gone, file copied whole
fn a_try_after_a_failed_write_goes_on_from_the_checkpoint()   // write failure at 2.5 MiB: the retry of the same file writes from 2 MiB, not 0
fn a_drive_that_came_back_goes_on_from_the_checkpoint()       // unplug at 2.5 MiB, plug in again: written from 2 MiB
fn a_kept_file_that_changed_identity_is_compared_with_the_source() // replace the partial by a copy before pass 2: the source's first 2 MiB are read once; identical
fn kept_bytes_count_as_done_and_not_as_speed()                // first running update of pass 2: current >= checkpoint, transferred == 0
```

- [ ] **Step 2: Run.** Expected: fail (every file is copied whole).
- [ ] **Step 3: Implement.** `copy_file_once` asks `StagingLease::take_over` before it begins a new lease (not in a folder the transfer created). A taken-over lease gives the staged path. The first attempt gets `Partial::Kept { at, proof }` (`Trusted` when proven and not in Checksum mode); an attempt after a failure that put the bytes in doubt, and after a drive came back, gets `Partial::Kept` with the lease's last checkpoint, or `Discard` when there is none. In the attempt: the partial file is opened for writing (a read-only attribute is cleared first), proven (`Source`: today's comparison over `at` bytes), cut to `at` (`set_len`, then `lease.cut_to` when blocks were dropped), `adopt_identity` after a proof, and both files stand at `at`. `at == file_len` skips the routines. `completed_bytes` and the readout get `at` as done bytes that were not transferred. In `parallel.rs` the comment and the code that carry a deferred file's bytes stay; the round's retry now finds the kept file.
- [ ] **Step 4: Run.** Expected: pass.
- [ ] **Step 5: Commit** `Transfers: a kept file is taken over and goes on from its checkpoint`.

### Task 4: Checksum mode verifies kept blocks by their fingerprints (SVC)

**Files:** Modify `checkpoint.rs`, `execute.rs`, `crates/sumafile-transfer/src/staging.rs`; tests in `kept.rs`.

**Interfaces:**
- Produces: `pub fn verify_blocks(path: &Path, blocks: &[resume::Block], from: u64) -> Result<(u64, ReadBack), String>` in XFER `staging.rs`: reads `path` from the drive from byte `from` (the end of a block), compares each block's BLAKE3 with its fingerprint, and answers the end of the last block that matched.

- [ ] **Step 1: Tests**

```rust
fn checksum_mode_notes_a_fingerprint_for_every_block()        // record lines have "hash"; fingerprinted()
fn a_kept_file_is_verified_without_reading_the_source()       // pass 2 in Checksum mode: 0 reads of the source below the checkpoint; reads of the partial cover it
fn a_damaged_block_is_written_again_from_its_start()          // flip a byte in block 2 of the kept file: pass 2 writes from the end of block 1; identical
fn a_copy_that_fails_its_check_keeps_its_good_blocks()        // corrupt-once seam on block 3 of a single-pass copy: the retry writes from the end of block 2, not from 0
fn a_record_without_fingerprints_is_compared_with_the_source()// kept with the switch off, continued with it on
fn a_continued_file_is_not_hashed_from_its_source_again()     // a copy continued in Checksum mode: the source is read once, from the checkpoint on
fn a_continued_move_still_reads_its_source_before_deleting_it()
```

- [ ] **Step 2: Run.** Expected: fail.
- [ ] **Step 3: Implement.** `Checkpointer` hashes the bytes it is told of when fingerprints are on and puts the block's hash into the line. `Proof::Fingerprints` calls `verify_blocks` and cuts to its answer. After a continued copy in Checksum mode the end check is `verify_blocks` from the byte the attempt started at, in place of the whole-file hash; `content_hash` of the source is computed as today only for a move. A whole-file mismatch of a file copied in one go stays as today, and its next try proves by fingerprints.
- [ ] **Step 4: Run.** Expected: pass.
- [ ] **Step 5: Commit** `Transfers: Checksum mode verifies a kept file by its blocks`.

### Task 5: A stop is told from a cancel; the outcome lists kept files (SVC)

**Files:** Modify `parallel.rs`, `progress.rs`, `progress/registry.rs`, `session/mod.rs`; tests in `kept.rs` and `registry.rs`.

**Interfaces:**
- Produces: `pub struct TransferKept { pub source: String, pub destination: String, pub bytes: u64 }` (serde); `TransferBatchOutcome.kept_files: Vec<TransferKept>` (left out of the JSON when empty); `OperationRegistry::stop_all(&self)`.

- [ ] **Step 1: Tests**

```rust
fn a_stopped_pass_keeps_the_files_in_flight()                 // full-drive seam on file 1 while file 2 is at 2.5 MiB: file 2 kept; outcome.kept_files names it; pending as today
fn a_cancelled_pass_keeps_nothing()                           // the user's cancel: no kept files, outcome.kept_files empty
fn a_pass_stopped_for_closing_keeps_its_files()               // task.stop() then the cancel flag: kept, status "cancelled", kept_files named
fn a_failed_file_is_named_among_the_kept()                    // outcome.kept_files has the failed file with its bytes
fn stop_all_stops_before_it_cancels()                         // registry: after stop_all, find(id).discards() is false and the flag is set
```

- [ ] **Step 2: Run.** Expected: fail.
- [ ] **Step 3: Implement.** The coordinator calls `shared.cancel_by_user()` where it sees the task's own cancel flag, before it sets `worker_cancel`. A worker's failure that carries `kept` is collected (`CopyResult.kept_files`), also when it is a cancellation. `transfer_with_policy_blocking` puts them into every outcome it builds. `session/mod.rs` calls `operations.stop_all()` where it calls `cancel_all()` today.
- [ ] **Step 4: Run.** Expected: pass.
- [ ] **Step 5: Commit** `Transfers: a pass that is stopped keeps its files; the outcome names what was kept`.

### Task 6: Recovery at start, and `discard_kept_files` (XFER, SVC, IPC)

**Files:** Modify `crates/sumafile-transfer/src/interrupted.rs`, `open_list.rs`, `crates/simplefile-service/src/interrupted_transfers.rs`, `dispatch/handlers.rs`, `dispatch/params.rs`, `ipc/schema/v1/commands.json`, `ipc/schema/v1/types.json`, `scripts/generate-ipc-bindings.mjs`, the generated bindings; tests there and in `scripts/tests/kept-files.test.mjs` (new).

**Interfaces:**
- Produces: `Resumable.kept: Vec<journal::KeptFile>`, `Resumable.ended: bool`; `ResumableTransfer.keptFiles: Vec<ResumableItem>`, `keptBytes: u64`, `ended: bool`; the request `discard_kept_files { destinations: string[] } -> KeptFilesDiscarded { files: number, bytes: number }`.

- [ ] **Step 1: Tests**

```rust
// interrupted.rs
fn a_transfer_cut_short_keeps_its_large_file_and_offers_it()  // list + kept record: nothing removed, resumable has kept == [file], ended == false, items as today
fn a_transfer_that_ended_with_kept_files_is_offered_for_them() // list told "ended": resumable with ended == true and kept; items empty
fn a_list_stays_while_something_is_kept()                     // the list file is there after recovery; gone once the kept file is gone
fn a_transfer_is_not_offered_when_nothing_is_kept_and_it_ended()
// interrupted_transfers.rs
fn the_reply_names_kept_files_and_bytes()
// dispatch/tests.rs
fn discard_kept_files_deletes_what_is_kept_for_the_destinations()
```

```js
// scripts/tests/kept-files.test.mjs: the schema has the command and the fields; the handler and the generated C# method exist
```

- [ ] **Step 2: Run.** Expected: fail.
- [ ] **Step 3: Implement.** `recover_with` uses `recover_directory_as_of(folder, report, now)` and collects `kept_files(folder, now)` of the list's folders; a list is removed only when nothing of it is kept; `resumable` is offered for a list that ended when it has kept files. The handler runs `journal::discard_kept` for each destination. Regenerate the bindings (`node scripts/generate-ipc-bindings.mjs`), and correct the counts of methods the docs and tests state.
- [ ] **Step 4: Run** XFER and SVC tests, `node --test scripts/tests/*.test.mjs`, `npm run check`. Expected: pass at baselines.
- [ ] **Step 5: Commit** `Transfers: the next start names kept files; discard_kept_files`.

### Task 7: The app knows what a row kept and which rows offer Retry (C# Core)

**Files:**
- Create: `src-winui/SimpleFile.Core/TransferKeptFiles.cs`, `src-winui/SimpleFile.Tests/TransferKeptFilesTests.cs`
- Modify: `src-winui/SimpleFile.Ipc/Models.cs`, `ISimpleFileIpc.cs` and generated client, `SimpleFile.Core/FileOperationService.cs`, `TransferManagerViewModel.cs`, `InterruptedTransfersText.cs`, `SimpleFile.Tests/NullIpc.cs`

**Interfaces:**
- Produces:
  - `TransferKept { Source, Destination, Bytes }`; `TransferBatchOutcome.KeptFiles`; `ResumableTransfer.KeptFiles`, `.KeptBytes`, `.Ended`; `KeptFilesDiscarded { Files, Bytes }`.
  - `FileOperationService.DiscardKeptFilesAsync(string[] destinations, CancellationToken)`; `FileOperationService.StopTransfersOnClose()` (after it, a cancelled token no longer sends `cancel_operation`).
  - `TransferOperationViewModel.KeptFiles` (`IReadOnlyList<TransferKept>`), `NoteKept(IEnumerable<TransferKept>)`, `ForgetKept(IEnumerable<string> destinations)`, `KeptText`, `CanRetry`, `RetryLabel`, `RemoveLabel`.
  - `TransferKeptFiles.Summary(int files, ulong bytes) -> string`; `TransferKeptFiles.RetryItems(TransferOperationViewModel row, IReadOnlyList<TransferFailure> failed, IReadOnlyList<string> pending) -> TransferItemRequest[]?` (null: continue the whole selection).
  - `TransferManagerViewModel.ClearCompleted()` leaves rows with kept files; `Remove(operation)` answers the destinations of what the row kept.

- [ ] **Step 1: Tests** (`TransferKeptFilesTests.cs`)

```csharp
[Fact] void ARowSaysWhatCanBeContinued()            // 2 files, 3 GiB: "2 files can be continued (3 GB kept)"; one file: "1 file can be continued (…)"
[Fact] void AFailedRowOffersRetryAndACancelledOneDoesNot()
[Fact] void AFinishedRowWithKeptFilesOffersRetry()
[Fact] void ClearCompletedLeavesRowsWithKeptFiles()
[Fact] void RemovingARowAnswersWhatItKept()         // and RemoveLabel says that the kept files are deleted
[Fact] void RetryStartsTheFilesThatAreLeft()        // kept + failed + pending => items with "error"; nothing known => null
[Fact] void AFileThatWasContinuedIsNoLongerKept()   // NoteKept then ForgetKept
[Fact] async Task DiscardNamesTheDestinations()     // FakeIpcServer: method "discard_kept_files", params.destinations
[Fact] async Task AfterStopOnCloseACancelSendsNothing()
[Fact] void TheMessageAtStartNamesKeptFilesAndTheirLimit()   // InterruptedTransfersText: "... can be continued ... deleted after 7 days"
[Fact] void AnEndedTransferIsContinuedForItsKeptFilesOnly()  // Continuations(): Items == KeptFiles
```

- [ ] **Step 2: Run** `cstest.sh … "FullyQualifiedName~TransferKeptFiles"`. Expected: does not compile.
- [ ] **Step 3: Implement.** Run. Expected: pass; the whole suite at its 65 baseline names.
- [ ] **Step 4: Commit** `Transfers window: a row knows what it kept and when it offers Retry`.

### Task 8: Retry, the question about failed files, the message at start, closing (C# App)

**Files:** Modify `src-winui/SimpleFile.App/TransferProgressWindow.xaml(.cs)`, `MainWindow.Transfer.cs`, `MainWindow.FileOperations.cs`, `MainWindow.xaml.cs`, `MainWindow.UiSmoke.Transfers.cs`; tests in `src-winui/SimpleFile.Tests/TransferKeptFilesTests.cs` (source-shape) and `scripts/tests/kept-files.test.mjs`.

**Interfaces:** Consumes Task 7. Produces `TransferProgressWindow.RetryRequested`.

- [ ] **Step 1: Tests** (source-shape, as `DialogsAndTransfersUxTests` does)

```csharp
[Fact] void TheRowHasARetryButtonBoundToCanRetry()             // XAML: Click="OnRetryOperationClicked", IsEnabled/Visibility bound to CanRetry, AutomationProperties.Name bound to RetryLabel
[Fact] void TheMainWindowWiresRetryAndRemove()                  // RetryRequested += …; Remove calls DiscardKeptFilesAsync with what the row kept
[Fact] void TheQuestionSaysWhichFilesCanBeContinued()           // ResolveTransferFailuresAsync passes the pass's kept files to the prompt text
[Fact] void SkipKeepsAndCancelDiscards()                        // the two paths in RunTransferOperationAsync
[Fact] void TheMessageAtStartHasContinueAndDeleteKeptFiles()
[Fact] void ClosingStopsTransfersInsteadOfCancellingThem()      // the close path calls StopTransfersOnClose() before _transfer.Reset()
```

- [ ] **Step 2: Run.** Expected: fail.
- [ ] **Step 3: Implement.** The row's kept files are noted from every pass's outcome and forgotten for files a later pass transferred. Retry enqueues what `TransferKeptFiles.RetryItems` gives as a new row and removes the old one without discarding. The UI smoke gets one scenario: a row with kept files shows Retry and its text.
- [ ] **Step 4: Run** `cstest.sh`, the node tests. Expected: pass at baselines.
- [ ] **Step 5: Commit** `Transfers window: Retry on a row, kept files in the question and at start; closing stops`.

### Task 9: A file written in several streams notes its ranges (SVC, Windows)

**Files:** Modify `execute.rs` (`copy_file_multistream`, `discard_stripes`), `checkpoint.rs`; tests in `kept.rs` (`#[cfg(windows)]`) and in `resume.rs` (ranges, all platforms).

**Interfaces:** `copy_file_multistream(..., starts: Option<&[[u64; 3]]>, checkpoints: Option<&mut Checkpointer<'_>>)`; `Checkpointer::ranges(&mut self, file: &fs::File, ranges: &[[u64; 3]]) -> Result<(), Failure>`.

- [ ] **Step 1: Tests**

```rust
#[cfg(windows)] fn a_file_in_several_streams_is_continued_range_by_range() // fail one stream after a checkpoint; next pass reads only the missing ranges; identical
#[cfg(windows)] fn a_file_in_several_streams_that_cannot_use_them_again_goes_on_from_its_first_gap() // continued with Checksum mode on: from contiguous(ranges)
fn a_failed_stream_does_not_empty_a_file_with_a_checkpoint()   // all platforms: the decision function
```

- [ ] **Step 2: Run** on Linux what runs there; the Windows tests are type-checked (`xcheck.sh`) and first run in CI.
- [ ] **Step 3: Implement.** Each stripe publishes its position; the coordinator's loop takes a checkpoint when one is due (positions read, then the file flushed, then the line). A failure after a checkpoint leaves the file as it is; before one, `discard_stripes` as today. A continued file uses its recorded ranges when the multistream routine is still eligible, and otherwise goes on at `contiguous(ranges)`.
- [ ] **Step 4: Commit** `Transfers: a file written in several streams is continued range by range`.

### Task 10: Crash sweep, the share, the benchmark, the documents

**Files:** Modify `crates/simplefile-service/src/progress/crash.rs`, `scripts/test-on-smb-share.ps1`, `scripts/tests/powershell-scripts.test.mjs`, `crates/simplefile-service/src/progress/bench.rs`, `docs/TRANSFER_TUNING.md`, `docs/CHANGELOG.md`, `docs/RELEASE_1.2.0.md`, `docs/ARCHITECTURE.md`, `docs/SUPPORT.md`, `docs/ROADMAP.md`, the two design documents.

- [ ] **Step 1: A crash scenario** `a_large_file_with_checkpoints`: after a stop at any point (with the power loss the sweep models), the transfer that is continued ends with the destination identical to the source, and a transfer that completes leaves no partial file and no record. Run it; expected: fails before Tasks 1–4 would have (it is written to fail on a checkpoint that names bytes the drive lost).
- [ ] **Step 2: A test on the share** (`#[cfg(windows)]`, name contains `on_a_real_share`): the partial file is held open by another handle without delete sharing, so the rename is refused; the file is kept; the handle is closed; the next pass gives the file its name with no read of the source.
- [ ] **Step 3: The benchmark** gets the case `large-file-checkpoints` (one file that takes more than 15 seconds is not possible in CI; the case forces a checkpoint every 64 MiB) beside the same file without checkpoints, and prints both times.
- [ ] **Step 4: The documents.** The guide: a section "Large files are continued", the tables of what a transfer leaves and of the records, Retry, the question about failed files, closing, the drive that drops out, rounds. Changelog and release notes. The professional-transfers design: its non-goal now points here.
- [ ] **Step 5: All local checks, commit, push.**

---

## Self-review notes

- Spec parts 1–7 map to Tasks 1–2 (checkpoints), 2 and 5 (kept, stop and cancel, closing), 3 (taking over, identity), 4 (Checksum mode), 1 and 6 (recovery, limit, discard), 7–8 (the app), 3 (rename refused; rounds).
- The five Review Focus lines have tests in Tasks 1, 3 and 10.
- Names used across tasks: `Kept`, `KeptFile`, `TransferKept`, `kept_files`, `discard_kept`, `discard_kept_files`, `Checkpointer`, `Partial::Kept`, `Proof`.
