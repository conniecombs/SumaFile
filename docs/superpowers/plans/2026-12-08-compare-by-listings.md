# Comparing by listings: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this
> plan task by task, in this session. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A copy into folders that exist compares the two folders' listings instead of asking
about each file, scans each side at a number of its own that the automatic modes tune, can be
run as a comparison that copies nothing, and does not read again what an earlier run finished.

**Architecture:** The decisions are pure functions in `sumafile-transfer` (no I/O, tested
anywhere). The file service's scanner (`progress/parallel.rs`) lists the destination folder,
asks the pure functions, settles files or marks them absent, and keeps a ledger of finished
folders. The app gains two policy fields, one command with a result dialog, and one question.

**Tech stack:** Rust (`sumafile-transfer`, `simplefile-service`), C# (`SimpleFile.Core`,
`SimpleFile.Ipc`, `SimpleFile.App`), the JSON schema in `ipc/schema/v1`.

**Spec:** `docs/superpowers/specs/2026-12-08-compare-by-listings-design.md`

## Global constraints

- Branch `WorkingBranch`; no pull request; no force-push; commit and push at the end of a stage.
- Test first: every behaviour has a test that was seen to fail.
- `sumafile-transfer` stays independent of `simplefile-core` and `simplefile-service`.
- New calls on the file system are reads. Any call that matches the list in
  `crates/sumafile-transfer/tests/crash_point_coverage.rs` needs its crash point or its marker.
- Schema first for anything on the pipe: `ipc/schema/v1`, then `npm run generate:ipc-bindings`.
- Nothing new before `MainWindow.Connect.ready`; the startup limits are not touched.
- The same two seconds everywhere: `SAME_TIME_WITHIN`.
- Before a stage is called done: `$S/rtall.sh` (every crate on Linux, only the known
  Windows-only failures), `$S/xcheck.sh clippy --locked --workspace --all-targets --all-features
  -- -D warnings`, `cargo fmt --all -- --check`, `$S/cstest.sh` against the baseline,
  `npm run check`, `npm run test:maintenance`.
- `SimpleFile.App` is not compiled on Linux: its changes are kept small, mirrored on existing
  code, pinned by source tests, and their logic lives in `SimpleFile.Core` where it is tested.

## Review focus

Input classes the tests of a task do not obviously reach, most likely first; each has its test
in the task named.

1. A name at the destination that differs from the source's only by case (Task 1.2).
2. A file that appears at the destination after its folder was listed, under each answer (1.3).
3. A destination folder that cannot be listed (1.2).
4. A source or destination whose times are missing or coarser than two seconds (1.1).
5. A saved scan made under another answer, torn at its last line, or older than seven days (4.1).

---

## Stage 1: comparing from two listings

### Task 1.1: the comparison as pure logic

**Files:** create `crates/sumafile-transfer/src/compare.rs`; modify
`crates/sumafile-transfer/src/lib.rs` (`pub mod compare;`).

**Produces:**

```rust
pub const SAME_TIME_WITHIN: Duration = Duration::from_secs(2);
pub enum Kind { File, Folder, Link }
pub struct Listed { pub kind: Kind, pub size: u64, pub modified: Option<SystemTime> }
pub enum Answer { Ask, Skip, ReplaceDifferent, ReplaceOlder, Other }   // Other: Replace, Keep both, Undo replay
pub enum Check { SizeAndTime, SizeOnly, Contents }
pub enum There<'a> { Nothing, Named(&'a Listed), OtherSpelling }
pub enum Decision { Absent, Settled, Worker }
pub fn same(source: &Listed, there: &Listed, check: Check) -> Option<bool>;   // None: only reading tells
pub fn decide(source: &Listed, there: There<'_>, answer: Answer, check: Check, moving: bool) -> Decision;
pub enum Class { Missing, DifferentSize, OtherTime, Same, InTheWay }
pub fn classify(source: &Listed, there: There<'_>) -> Class;               // for Stage 3
pub struct Table;                                                          // one destination folder
impl Table { pub fn new() -> Self; pub fn insert(&mut self, key: String, name: OsString, listed: Listed);
             pub fn find(&self, key: &str, name: &OsStr) -> There<'_>; pub fn len(&self) -> usize;
             pub fn unmatched(&self) -> impl Iterator<Item = (&OsStr, &Listed)>; /* Stage 3 */ }
```

Rules (`decide`), in this order:

1. `source.kind != File` → `Worker`.
2. `There::Nothing` → `Absent`.
3. `There::OtherSpelling` → `Worker`.
4. `moving` → `Worker`.
5. `Answer::Skip` → `Settled` (whatever is there).
6. there is not a `File` → `Worker`.
7. `Answer::ReplaceOlder` → `Settled` when the source is not newer than there by more than
   `SAME_TIME_WITHIN` (both times known), else `Worker`.
8. `Answer::Ask` or `ReplaceDifferent` → `Settled` when `same(..) == Some(true)`, else `Worker`.
9. `Answer::Other` → `Worker`.

`same`: `Contents` → `None`; sizes differ → `Some(false)`; `SizeOnly` → `Some(true)`;
`SizeAndTime` → both times known and no more than `SAME_TIME_WITHIN` apart, in either direction.
A missing time is "not the same".

- [ ] Tests first, in `compare.rs`: `every_row_of_the_table`, `times_one_two_and_three_seconds_apart`
      (1 s and 2 s the same, 3 s not, both directions), `a_missing_time_is_not_the_same`,
      `contents_are_never_decided_here`, `a_move_settles_nothing_and_still_marks_absent`,
      `skip_settles_whatever_is_there_but_not_another_spelling`,
      `the_table_tells_the_name_from_its_other_spelling`, `classes_for_the_comparison`.
- [ ] `cargo test -p sumafile-transfer compare::` fails (the module is missing), then passes.

### Task 1.2: the scanner lists the destination and settles

**Files:** modify `crates/simplefile-service/src/progress/parallel.rs` (scanner loop,
`FileTask`, `ConflictAction`), `crates/simplefile-service/src/progress/reporting.rs` or wherever
`ProgressContext` is defined (a counter of settled bytes); create
`crates/simplefile-service/src/progress/listed.rs` (tests), registered beside `copied_again`.

**Consumes:** Task 1.1. **Produces:** `FileTask::absent: bool`; `ConflictAction::answer()`,
`CheckMode` → `Check`; settled files counted as `FileOutcome::Skipped` is counted (completed
files, skipped bytes) without entering the queue.

- The destination folder is listed when `!created_here`, before the source's entries are
  handled; a listing that fails leaves the folder's files unmarked (and is logged once).
- Keys are `simplefile_core::path_conflict::path_collision_key` of the full child path, as the
  engine keys names elsewhere.
- `in_new_folder` files are `absent`.
- Test seams, `#[cfg(test)]` only: a listing of a named folder fails; a hook runs after a
  destination folder was listed.

- [ ] Tests first (`listed.rs`, with `sumafile_transfer::ops::Counter::under`):
  - `a_folder_copied_again_asks_about_no_file`: ten files, all there and the same; result as
    today (nothing failed, nothing copied); under the destination folder `Stat == 0`,
    `List == 2` (the search for leftovers and the full listing); under the source `Stat == 0`,
    `List == 1`.
  - the same under `skip`, `replace_different`, `replace_older`, and with "Size only".
  - `checksum_still_reads`: with Checksum the files reach the workers and end as today.
  - `a_move_still_asks_about_each_file`: outcome as today, `Stat > 0`.
  - `files_already_there_never_wait_for_a_worker`: 2,000 files all there, "Maximum queued
    items" at 128, one file at once; the pass ends, and no task reached a worker.
  - `a_destination_that_cannot_be_listed_is_asked_file_by_file`: outcome as today.
  - Windows only: `another_spelling_goes_to_the_worker`.
- [ ] `copied_again.rs`, `rules.rs`, `readout.rs` pass unchanged.

### Task 1.3: an absent file is copied without a look

**Files:** modify `parallel.rs` (`copy_task`), `execute.rs` only if the refused rename needs a
distinguishable failure.

- For a task that is `absent`, not a link, and without "Write directly": the file is copied as
  with nothing decided in a new folder (`ConflictAction::Error`, `in_new_folder = true`), with
  no rule settled first. When that ends in a conflict because the name is taken, the bytes
  counted for the attempt are taken back and the task is handled as today, unmarked.

- [ ] Tests first (`listed.rs`):
  - `a_missing_file_costs_what_a_file_in_a_new_folder_costs`: the same tree copied into an
    existing empty folder under each of `error`, `skip`, `replace`, `keep_both`,
    `replace_different`, `replace_older` makes the same number of `Stat` under the destination
    as under `error` into a folder the pass creates.
  - `a_rule_into_a_new_folder_looks_at_no_file`.
  - `a_name_taken_after_the_listing_ends_as_today`, for each answer: the hook writes the file
    after the listing; the result and the file's bytes equal those of the same pass with the
    file written before it starts.
  - `writing_directly_still_asks`.
- [ ] Whole service suite against the baseline.

### Task 1.4: documents and the benchmark

- [ ] `docs/TRANSFER_TUNING.md`: "Folders", "When the destination exists", and the stale
      paragraph of "Check modes" ("never makes a first pass skip a file").
- [ ] `docs/CHANGELOG.md` under 1.2.0 Transfers; README's transfer features.
- [ ] `progress/bench.rs`: a case "copied again" (a tree of small files that are all there),
      reporting requests and time; its numbers before and after go into the ledger.
- [ ] Stage gates (Global constraints), commit, push.

---

## Stage 2: a limit for each side, tuned

### Task 2.1: permits, and the selected folders in the scanners

`parallel.rs`: a permit pool for each side (`Mutex<usize>` + `Condvar`, resizable while a pass
runs); a source listing holds a source permit; making a destination folder ready and listing it
hold one destination permit; scanner threads = both limits, 32 at most. The selected folders
are queued unprepared and made ready by the scanner that takes them; `roots_created`,
`merged_roots` and the receipts are filled as they are made ready; a selected folder that
cannot be made ready is reported exactly as today (`root_errors`).

Tests: with a hook that holds listings, no more than S source listings and D destination
visits run at once; a selection of 64 existing folders has several made ready at the same
time; the pass's result for a selected folder that is a file at the destination, and for one
that cannot be created, equals today's.

### Task 2.2: a listing that fails is tried again

A listing (either side) that fails with an error `transfer_reliability` classes as retryable is
tried again with the tries and waits of `Retry::from_policy`; the wait is cancellable and shown
as a file's is; other errors fail the folder as today. Each retry tells its side's controller.

Tests: a listing that fails twice with a retryable error and then succeeds copies its folder;
one that fails with another error fails the folder as today; Cancel ends the wait.

### Task 2.3: the scan controllers, pure

`crates/sumafile-transfer/src/tuning.rs`: `Controller::new_for_scan(policy, remembered)` built
on the small-file lane's item counting; start = `policy.checkers` (Conservative 2), ceiling =
32 while `checkers == 8` else `checkers` (Conservative 4); Custom: fixed, measures nothing;
`policy.scan_limits() -> (usize, usize)` from `checkers`, `checkers_source`,
`checkers_destination`.

Tests: rises while the rate rises and stops when it does not; a retry halves; Conservative
stays within 4; a changed "Folder scanners" is the ceiling; Custom is fixed; the two new
fields win over `checkers` when not 0.

### Task 2.4: the session tunes and remembers both sides

`adaptive.rs`/`tuning.rs`: two scan controllers in `Session`, sampled with entries listed per
second and the share of the window its permits were all taken; the permit pools are resized
from their answers; `TuningUpdate` gains `scan_source` and `scan_destination`; remembered under
`scan:<role>:<volume identity>` for 30 days, 64 volumes at most, not from Custom and not below
what retries forced; "Forget learned settings" clears them.

### Task 2.5: the policy's two fields, end to end

Rust `Policy` (`checkers_source`, `checkers_destination`, serde `checkersSource`,
`checkersDestination`, 0–64, 0 = as `checkers`), C# `TransferPolicy`, `TransferOptionsDialog`
(two number boxes, Custom only), the settings table and "Where settings are stored" in
`docs/TRANSFER_TUNING.md`, every test that pins the policy's fields.

### Task 2.6: the row says how many folders are read at each side

C# model of the tuning update and the Details line ("Reading folders: 4 at the source, 12 at
the destination") while a pass scans; text in `SimpleFile.Core`, tested.

Stage gates, documents ("How the scheduler decides", "Learned settings"), changelog, push.

---

## Stage 3: a comparison that copies nothing

### Task 3.1: the report, pure

`compare.rs`: `Report` (per class: files, bytes, up to 100 example paths; folders only at the
destination; folders that could not be read with the first reason) and `Report::add`.

### Task 3.2: the scanner without workers

`parallel.rs`: `compare_selection(roots, files, ctx) -> Vec<Report>`: the same queue, permits,
tuning and listing compare; no `prepare_directory`, no recovery, nothing created; a destination
folder that is not there makes everything below it Missing while the source is still listed;
SumaFile's own leftovers are not "only at the destination". It writes a saved scan (Stage 4).

### Task 3.3: the method on the pipe

`ipc/schema/v1` (`compare_with_progress`, `TransferComparison`, `ComparisonClass`), generated
bindings, handler beside `copy_with_progress` (task registry, cancel, pause, progress events),
service tests.

### Task 3.4: the app's side

`SimpleFile.Ipc` models, `FileOperationService.CompareAsync`, fakes; `TransferComparisonText`
in `SimpleFile.Core` (title, rows, the note about times, button labels), tested.

### Task 3.5: the command and the dialog

`compare-to-pane` / `ctx-compare-to-pane` mirrored on `copy-to-pane` in every catalog, the
parity gate, the handler, a Transfers row for the task, the result dialog with **Copy missing
files** (Skip), **Copy missing and different files** (the rule), **Close** (default).

### Task 3.6: smoke and documents

A UI smoke scenario `compare-to-pane`; `docs/WINUI_RUNTIME_VERIFICATION.md`;
`docs/TRANSFER_TUNING.md` ("Comparing before copying"); README; changelog. Stage gates, push.

---

## Stage 4: a saved scan

### Task 4.1: the ledger and the file, pure

Create `crates/sumafile-transfer/src/saved_scan.rs`: `Ledger` (folders by index with parent,
pending files, pending subfolders, failed; `file_ended(folder, ok)`, `listed(folder, files,
subfolders)`; yields `Finished(path)` / `Whole(path)` events) and the file format (first line:
version, source, destination, answer, check, started; then `{"f": "<relative>"}` and
`{"w": "<relative>"}` lines; flushed at most once a second; read back with a torn last line
ignored, 64 MiB at most, seven days at most, another version refused), `SavedScan::state(path)
-> Unknown | Finished | Whole`, `usable_by(answer, check)`, `summary()`.

### Task 4.2: the pass writes and uses it

`parallel.rs`: folders carry their ledger index; workers' outcomes and settled files feed it;
a whole folder is not visited; a finished one is listed at the source for its subfolders only;
nothing for a move. `open_list::directory()`'s sibling `scans` holds the files.

### Task 4.3: asking for it

Schema: `copy_with_progress` gains `savedScan: "use" | "ignore"` (absent = ignore);
`preflight_transfer`'s answer gains `savedScan` (selected folders with a usable scan, how many
are whole, folders finished, when last written). Service tests.

### Task 4.4: the app asks, and the same job goes on

`SavedScanText` in Core (the question, tested); the question before a copy the user starts
(**Read everything** default, **Skip finished folders**, **Cancel**); Retry passes, Continue
and the copy from the comparison's dialog send `use`; the row's Details say how many folders
are not read.

### Task 4.5: documents

`docs/TRANSFER_TUNING.md` ("Going on with a copy"), README, changelog, the design's status.
Stage gates, push, then the final review of the whole branch range by a fresh reader.
