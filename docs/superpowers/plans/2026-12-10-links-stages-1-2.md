# Links, stages 1 and 2: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development
> (recommended) or superpowers:executing-plans to implement this plan task by task. Steps use
> checkbox (`- [ ]`) syntax for tracking.

**Goal:** SumaFile shows each link for what it is (kind, target, broken or not, how many names a
file has), goes from a link to its target, copies junctions as junctions, and makes hard links,
symbolic links and junctions by "Paste as" and a "Create link" dialog, with Undo.

**Architecture:** Everything about links in the file service lives in one new module,
`simplefile_core::links` (kinds, reparse tags, the broken-link look, the number of names) with
its writing half in `links/make.rs` (junctions and `create_link`). The listing fills two new
optional `FileEntry` fields from the tag it already reads; binary frames carry them from version
4. Two new pipe methods, `get_link_info` (Properties) and `create_link`, bring the count from 96
to 98. On the app's side the rules and texts are pure code in `SimpleFile.Core`, tested there;
`SimpleFile.App` only wires menus, dialogs and the icon badge.

**Tech stack:** Rust (`simplefile-core`, `simplefile-service`, `sumafile-transfer`,
`simplefile-ipc`), `windows-sys` 0.61 (features already enabled in `simplefile-core`), C#
(`SimpleFile.Core`, `SimpleFile.Ipc`, `SimpleFile.App`), the JSON schema in `ipc/schema/v1`.

**Spec:** `docs/superpowers/specs/2026-12-10-links-design.md` (stages 1 and 2).

## Global constraints

- Branch `WorkingBranch`; no pull request; no force-push; commit after each task, push at the
  end of each stage.
- Test first: every behaviour below has a test that was seen to fail before the code existed.
  Each task: write its tests, run them and see each fail for the reason named (missing item or
  wrong value, not a typo), implement, run them and see them pass, run the suites its `Run:` line
  names, commit.
- Wire values, exactly: `link_kind` is `symbolic-file`, `symbolic-folder`, `junction` or
  `mount-point`, absent for anything else; `link_state` is `ok`, `broken` or `not-checked`,
  absent for anything that is not a link. `is_symlink` stays true for all four kinds.
- A mount-point tag whose target starts with `\\?\Volume{` is `mount-point`; any other
  mount-point tag is `junction`.
- Never infer "is a link" from `symlink_target`: Recycle Bin entries carry their original location
  there with `is_symlink: false`. Key on `is_symlink` or `link_kind`.
- The broken-link look happens for links only, at most one look per link, only for targets on
  local fixed drives, never for a link inside a network folder, and never follows past the first
  target (`symlink_metadata` of the resolved target).
- Nothing in a listing opens a file. The number of names is read only by the on-demand column and
  by Properties.
- `NEEDS_ELEVATION:` is produced only for raw OS error 1314 (ERROR_PRIVILEGE_NOT_HELD), never for
  access denied.
- A name that is taken is `CONFLICT: destination already exists: <path>` (the prefix the app
  turns into its conflict prompt).
- Any call in a file listed in `crates/sumafile-transfer/tests/crash_point_coverage.rs` that
  matches its list (`fs::create_dir(`, `fs::remove_dir(`, `fs::hard_link(`, `symlink_file(`,
  `symlink_dir(` — which `is_symlink_dir(` also matches — `DeviceIoControl(`, `.create(`, …)
  needs `crash_point(Op::…, path)` or `// crash-point: <reason>` within six lines above it, in
  the same function.
- Link tests must not have `journal`, `crash`, `interrupted::` or `open_list::` in their path (the
  FAT re-runs would pick them up). Junction tests need no right and never skip; symbolic-link tests
  skip where the right is missing, through the existing `try_symlink_file` / `try_symlink_dir`.
- Schema first for anything on the pipe: `ipc/schema/v1`, then `npm run generate:ipc-bindings`;
  never edit the three generated files by hand. The hard-coded method count lives in
  `ipc/schema/v1/commands.json`, `scripts/check-ipc-schema.mjs` and
  `scripts/check-winui-parity-gate.mjs`; each new method, `ctx-*` id and palette id gets a row in
  `docs/winui-migration/parity-gate.md`.
- `ExplorerWorkspace.cs` stays at or under 200 lines; new workspace calls go in its partial files.
  Dialogs open through `DialogHost.ShowAsync`, with a string `Title` and a `CloseButtonText`.
- `SimpleFile.App` is not compiled on Linux: its changes stay small, mirror existing code, are
  pinned by source tests, and their logic lives in `SimpleFile.Core`, tested there.
- Verification on Linux, with `S=/tmp/claude-0/s/399238902615/scratchpad`, before a task is done:
  the task's own tests; before a stage is done: `$S/rtall.sh` against its baseline,
  `$S/xcheck.sh clippy --locked --workspace --all-targets --all-features -- -D warnings`,
  `cargo fmt --all -- --check`, `$S/cstest.sh` against its baseline, `$S/appcheck.sh` on the
  changed App files, `npm run check`, `npm run test:maintenance`. Windows-only tests run on CI.

## Review focus

Input classes the tasks' tests do not obviously reach, most likely first; each has its test in
the task named.

1. A link inside a network folder whose target is written as a local path (`C:\…`): it is
   `not-checked`, never looked up on this PC's drive (Task 1.1, `a_link_in_a_network_folder_is_not_checked`).
2. A relative symbolic-link target (`..\data`): the state, Properties' resolved target and Go to
   target all resolve it against the link's own folder (1.1 `relative_targets_resolve_from_the_link_folder`,
   1.8 `GoToTarget_ResolvesARelativeTargetFromTheLinkFolder`).
3. A junction target read back as `\\?\C:\x` or `\??\C:\x`: shown, followed and copied as
   `C:\x` (1.1 `plain_target_drops_the_verbatim_prefix_but_keeps_unc`, 1.4 `a_junction_is_made_from_a_verbatim_target`).
4. "Paste as junction" when the clipboard holds files and folders: the folders get junctions, each
   file is reported as not made, and nothing else stops (2.4 `PasteAs_ReportsEachItemThatCannotBeLinked_AndMakesTheRest`).
5. Copying a folder that holds a junction whose target is gone: the copy makes a junction to the
   same missing target, and the copy goes on (1.4 `a_dangling_junction_is_copied_as_a_dangling_junction`).

---

## Stage 1: show links, go to the target, copy junctions as junctions

### Task 1.1: what a link is, as one module

**Files:** create `crates/simplefile-core/src/links/mod.rs`; modify
`crates/simplefile-core/src/lib.rs` (`pub mod links;`). Tests in `links/mod.rs`
(`#[cfg(test)] mod tests`).

**Produces:**

```rust
pub const IO_REPARSE_TAG_MOUNT_POINT: u32 = 0xA000_0003;   // moved here from dir_list.rs
pub const IO_REPARSE_TAG_SYMLINK: u32 = 0xA000_000C;
pub enum LinkKind { SymbolicFile, SymbolicFolder, Junction, MountPoint }
impl LinkKind { pub fn as_wire(self) -> &'static str; pub fn from_wire(s: &str) -> Option<Self>; }
pub enum LinkState { Ok, Broken, NotChecked }
impl LinkState { pub fn as_wire(self) -> &'static str; }
pub fn link_kind_from(tag: u32, is_dir: bool, target: Option<&Path>) -> Option<LinkKind>;
pub fn reparse_tag_of(path: &Path) -> Option<(u32, bool)>;        // (tag, is_dir of the link itself); None: not a reparse point
pub fn link_kind_of(path: &Path) -> Option<LinkKind>;              // reparse_tag_of + read_link
pub fn plain_target(target: &Path) -> PathBuf;                     // drops \\?\ and \??\, keeps \\?\UNC\ as \\
pub fn resolve_target(link: &Path, target: &Path) -> PathBuf;      // relative → link.parent().join, then plain_target
pub struct DriveLooks;                                             // memo of "is a local fixed drive" per drive root, one per listing
impl DriveLooks { pub fn new() -> Self; pub fn local_fixed(&mut self, path: &Path) -> bool; }
pub fn link_state_of(link: &Path, target: &Path, in_network_folder: bool, drives: &mut DriveLooks) -> LinkState;
pub struct LinkNames { pub count: Option<u32>, pub others: Option<Vec<String>> }
pub fn link_names(path: &Path) -> LinkNames;                       // count: None where the drive does not say
```

Rules:

- `link_kind_from`: `SYMLINK` → `SymbolicFolder` when `is_dir`, else `SymbolicFile`;
  `MOUNT_POINT` → `MountPoint` when the target's text starts with `\\?\Volume{`, else `Junction`;
  any other tag → `None`.
- `reparse_tag_of` (Windows): open as `staging::open_for_identity` does (access `0x80`, share
  read|write|delete, `FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT`), then
  `GetFileInformationByHandleEx(FileAttributeTagInfo)`; `None` unless
  `FILE_ATTRIBUTE_REPARSE_POINT` is set. Elsewhere `None`.
- `link_state_of`: `NotChecked` when `in_network_folder`, or when the resolved target is not on a
  local fixed drive (`drives.local_fixed`, which calls `utils::is_local_fixed_volume` once per
  drive root and remembers it); else `Ok` when `fs::symlink_metadata(resolved)` succeeds, else
  `Broken`.
- `link_names` (Windows): `GetFileInformationByHandle` for `nNumberOfLinks`; when it is above 1 and
  the drive is a local NTFS drive, `FindFirstFileNameW` / `FindNextFileNameW`, each name prefixed
  with the path's drive root, the path itself left out, at most 100 names. On a network path, FAT
  or any failure: `count: None, others: None`. Elsewhere both `None`.
- The file keeps no `DeviceIoControl`, `create_dir` or `hard_link`: those go in `links/make.rs`.

- [ ] Tests first (pure, run on Linux too): `every_tag_and_target_gives_its_kind` (both tags, both
      `is_dir`, a `\\?\Volume{…}\` target, an unknown tag), `wire_names_are_the_specs`,
      `plain_target_drops_the_verbatim_prefix_but_keeps_unc` (`\\?\C:\x` → `C:\x`, `\??\C:\x` →
      `C:\x`, `\\?\UNC\srv\s\x` → `\\srv\s\x`, `C:\x` unchanged),
      `relative_targets_resolve_from_the_link_folder` (`C:\a\link` + `..\data` → `C:\data`),
      `a_link_in_a_network_folder_is_not_checked` (target `C:\Windows`, `in_network_folder: true`).
- [ ] Windows only: `a_junction_is_seen_as_a_junction_with_its_folder_flag`,
      `a_junction_whose_folder_is_gone_is_broken`, `a_symbolic_file_link_is_seen` (skips without
      the right), `a_file_with_two_names_counts_two_and_lists_the_other`.
- [ ] `$S/rt.sh simplefile-core $S/t11.txt --lib -- links::` fails (no module), then passes.

### Task 1.2: the listing says what each link is

**Files:** modify `crates/simplefile-core/src/models.rs` (two fields after `attributes`),
`dir_list.rs` (`file_entry_from_find_data`, `enumerate_directory*`, `apply_light_mode`, the
`sort_tests` literal), `utils.rs` (`build_file_entry`, `get_file_entry`,
`get_file_entry_from_dir_entry`, `file_entry_from_watched_facts`), `listing_view.rs`
(`same_entry`, two test literals), `recycle_bin.rs` (three literals), `archive/list.rs` (one
literal), `crates/simplefile-service/src/session_cache.rs` (`estimate_file_entry_bytes`),
`crates/simplefile-service/src/listing_views.rs` and `binary.rs` (test literals),
`ipc/schema/v1/types.json`.

**Consumes:** Task 1.1. **Produces:**

```rust
// FileEntry, after `attributes`, both #[serde(default, skip_serializing_if = "Option::is_none")]
pub link_kind: Option<String>,
pub link_state: Option<String>,
```

- `enumerate_directory(path, in_network_folder: bool, on_entry)`; the three callers pass the
  `is_network` they already compute. `file_entry_from_find_data(parent, data, in_network_folder,
  drives: &mut DriveLooks)`: kind from `link_kind_from(data.dwReserved0, is_dir, target)`, state
  from `link_state_of` — both only when `is_symlink`. The std fallback and `get_file_entry*` use
  `link_kind_of` and `link_state_of` with `utils::is_network_path(parent)`, so the watcher and
  Properties agree with the listing; `is_dir` for the kind is the link's own folder flag in all
  three builders.
- `apply_light_mode` keeps both fields. `same_entry` compares both. Every other literal gets
  `link_kind: None, link_state: None`.
- `types.json`: both names appended to `FileEntry.fields` in struct order and to `optional`;
  documentation enums `LinkKind` and `LinkState`; the notes say they arrived with frame version 4.

- [ ] Tests first: `listing_view` `a_link_that_breaks_is_a_change` (same entry, `link_state`
      `ok` → `broken`, `same_entry` is false); `utils` `a_plain_entry_has_no_link_fields_in_json`
      (the existing exact-JSON test still holds); Windows: `dir_list`
      `a_junction_is_listed_with_its_kind_and_state`, `a_listed_junction_whose_folder_is_gone_is_broken`,
      `utils` `get_file_entry_gives_a_junction_the_listings_kind_and_state`.
- [ ] `node scripts/check-ipc-schema.mjs` passes with the new field order.
- [ ] `$S/rt.sh simplefile-core $S/t12.txt --lib` and `$S/rt.sh simplefile-service $S/t12s.txt
      --lib -- listing_views binary session_cache` show no failure beyond the baselines.

### Task 1.3: binary frames carry the link, version 4

**Files:** modify `crates/simplefile-service/src/binary.rs` (page flags, `BinaryWriter::entries`,
goldens and the golden test), `crates/simplefile-ipc/src/lib.rs` (`BINARY_FRAME_VERSION = 4`),
`ipc/schema/v1/protocol.json` (version, layout notes), `ipc/schema/v1/goldens/ipc.handshake.result.json`,
`docs/ARCHITECTURE.md:184`, `src-winui/SimpleFile.Ipc/Protocol.cs` (`BinaryFrameVersion = 4`),
`src-winui/SimpleFile.Ipc/BinaryFrameCodec.cs` (page and entries, both directions),
`src-winui/SimpleFile.Ipc/Models.cs` (`FileEntry.LinkKind`, `LinkState` with
`[JsonPropertyName("link_kind")]` / `("link_state")`); tests in
`src-winui/SimpleFile.Tests/ListingViewIpcTests.cs`, `ImagePreviewIpcTests.cs`, `ModelsTests.cs`,
`BinaryFrameCodecTests.cs` (or the file that holds codec round trips).

**Consumes:** Task 1.2. Layout (one rule, both languages):

- The link byte: bits 0–1 kind (0 none, 1 symbolic, 2 junction, 3 mount point; symbolic-file or
  -folder follows `is_dir`), bits 2–3 state (0 none, 1 ok, 2 broken, 3 not-checked).
- Tag 9 (listing view page): the link byte's four bits go into the flags byte's free bits 4–7
  (`flags |= link << 4`). Tags 1 and 2: one `u8` link byte appended after `attributes` per entry.
- Version 4 in the four places `check-ipc-schema.mjs` compares; all four golden hex strings are
  regenerated (the image preview ones change only in their version byte); the listing golden's
  entry carries a junction with state `broken`, so the golden covers the bits.

- [ ] Tests first: Rust `every_kind_and_state_round_trips_through_the_link_byte`,
      `listing_entries_carry_their_link` (tags 1 and 2); C#
      `BinaryPage_DecodesTheServicesGoldenFrame` with the new golden (fails on the old one),
      `Entries_RoundTripEveryLinkKindAndState`, `FileEntry_DeserializesLinkFields_AndDefaultsThemNull`.
- [ ] `npm run check` (schema and version agreement), `$S/rt.sh simplefile-service $S/t13.txt
      --lib -- binary`, `$S/cstest.sh $S/c13.txt "FullyQualifiedName~ListingViewIpc|FullyQualifiedName~ImagePreviewIpc|FullyQualifiedName~Models|FullyQualifiedName~BinaryFrame"` pass.

### Task 1.4: junctions are copied as junctions

**Files:** create `crates/simplefile-core/src/links/make.rs` (`mod make;` in `links/mod.rs`);
modify `crates/simplefile-core/src/utils.rs` (`recreate_symlink`),
`crates/sumafile-transfer/src/staging.rs` (`remove_path`),
`crates/simplefile-service/src/progress/execute.rs` (`copy_symlink_with_progress`),
`crates/sumafile-transfer/tests/crash_point_coverage.rs` (`FILES` gains
`../simplefile-core/src/links/make.rs`, `[&str; 10]`),
`crates/simplefile-service/src/progress/fidelity.rs` (tests), `docs/TRANSFER_GUIDE.md:572-573`,
`docs/TRANSFER_TUNING.md:473-474`, `docs/INTEGRITY_RULES.md` (rule 16).

**Consumes:** Task 1.1. **Produces:**

```rust
pub fn mount_point_reparse_buffer(target: &Path) -> Result<Vec<u8>, String>;   // pure; absolute targets only
pub fn make_junction(link: &Path, target: &Path) -> Result<(), String>;        // link must not exist
pub fn junction_refusal(destination: &Path) -> Option<&'static str>;          // Some(message) on a network path
pub const JUNCTION_ON_A_SHARE: &str = "A junction cannot be made on a network share.";
pub const MOUNTED_DRIVE_NOT_COPIED: &str = "A mounted drive is not copied.";
```

- `mount_point_reparse_buffer`: tag `IO_REPARSE_TAG_MOUNT_POINT`, `ReparseDataLength`, reserved 0,
  substitute name `\??\` + `plain_target(target)` at offset 0, print name `plain_target(target)`
  right after the substitute name's terminating NUL, both UTF-16 with a NUL each, offsets and
  lengths in bytes without the NULs. A relative target is an error.
- `make_junction`: `crash_point(Op::CreateDir)` + `fs::create_dir(link)`; open with
  `write(true)` and `FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS`;
  `crash_point(Op::Set)` + `DeviceIoControl(FSCTL_SET_REPARSE_POINT = 0x0009_00A4, …)`; on any
  failure after the folder was made, `crash_point(Op::Delete)` + `fs::remove_dir(link)` and the
  error. Non-Windows: an error.
- `recreate_symlink` reads `links::link_kind_of(source)` first: `MountPoint` → `Err(MOUNTED_DRIVE_NOT_COPIED)`
  before anything is made; `Junction` → `junction_refusal(dst)` before `create_dir_all(parent)`,
  then the conflict check, then `make_junction(dst, read_link(source))`; symbolic kinds as today.
  The message never starts with `CONFLICT:` or `RETRYABLE:`. `copy_symlink_with_progress` asks
  `link_kind_of(src_path)` first and fails a mounted drive before the conflict is settled and
  before anything is staged, so no one is asked about an item that will not be copied. Give it `#[cfg(not(windows))]` arms
  (`std::os::unix::fs::symlink`, with its crash point) so `simplefile-core` builds on Linux
  without the scratchpad patch's `utils.rs` hunk; drop that hunk from `$S/core-linux-build.patch`.
- `remove_path`: on Windows a link whose `FileTypeExt::is_symlink_dir()` is true goes to
  `fs::remove_dir` (marker `// crash-point: asks what kind of link this is; changes nothing.`).
- Ruling recorded here: a mounted drive is reported as a failed item with
  `MOUNTED_DRIVE_NOT_COPIED`, not as a skip, because no skip carries a reason today; the
  junction-on-a-share message has no "Copy what they point to" hint until Stage 4 adds that
  choice (and `recreate_symlink` also serves Recycle Bin restores).
- Docs: the guide's and tuning page's "Links" sentences say that symbolic links are made again as
  symbolic links, junctions as junctions (not on a network share, where that item fails), and a
  drive mounted into a folder is not copied. Integrity rule `## 16. Deleting a link never deletes
  its target`, held by `file_ops` `deleting_a_folder_junction_removes_the_link_and_keeps_its_folder`,
  `archive/tests` `a_folder_junction_is_removed_as_a_link`, `staging`
  `removing_a_folder_link_removes_the_link_and_keeps_its_folder` (new), and the Undo test of Task 2.3.

- [ ] Tests first: pure `the_reparse_buffer_has_the_layout_windows_reads` (offsets, lengths and
      bytes for `C:\data`, also from `\\?\C:\data`), `a_relative_junction_target_is_refused`,
      `junctions_are_refused_on_unc_paths`. Windows: `links::make`
      `a_junction_is_made_and_reads_back_its_target`, `a_junction_is_made_from_a_verbatim_target`,
      `a_failed_junction_leaves_no_folder` (target text over the buffer limit); `utils`
      `recreate_symlink_makes_a_junction_from_a_junction`; `staging`
      `removing_a_folder_link_removes_the_link_and_keeps_its_folder` (fails today: `remove_file` on a
      folder link); `fidelity` `a_copied_folder_keeps_its_junction_as_a_junction`,
      `a_dangling_junction_is_copied_as_a_dangling_junction`,
      `on_a_real_share_a_junction_fails_its_item_and_the_rest_is_copied`.
- [ ] Run: `$S/rt.sh simplefile-core $S/t14.txt --lib -- links:: utils::`,
      `cargo test --locked -p sumafile-transfer --test crash_point_coverage` (on Linux with the
      patch's `utils.rs` hunk removed), `$S/rt.sh sumafile-transfer $S/t14t.txt --lib -- staging`,
      `node --test scripts/tests/integrity-rules.test.mjs`; the Windows tests run on CI.

### Task 1.5: the number of names, on demand

**Files:** modify `crates/simplefile-core/src/entry_facts.rs` (`FactKind::Names`, wire `names`,
`ALL: [FactKind; 8]`, `is_cached`, `read_file_fact`),
`crates/simplefile-service/src/session/fact_jobs.rs` (no cache for kinds that are not cached),
`ipc/schema/v1/commands.json` (the kinds in the `get_entry_facts` notes),
`src-winui/SimpleFile.Core/LazyColumns.cs` (`Names = "names"`, `Kinds`, `CanHaveValue`),
`ColumnLayout.cs` (column `names`, "Names", off by default), `EntryPresentation.cs` (text and
number sort like the other fact columns), `src-winui/SimpleFile.App/MainWindow.LazyColumns.cs`
(`LazyColumnLabel`).

**Consumes:** Task 1.1 `link_names`. **Produces:** `FactKind::Names`,
`pub fn is_cached(self) -> bool` (false only for `Names`: a new name changes neither size nor time,
which the fact cache is keyed on); `LazyColumns.Names`.

- `read_file_fact(path, Names)`: `link_names(path).count` → ready with the count as text and sort;
  `None` → `STATE_NONE`. `CanHaveValue(Names, entry)`: a file that is not a link.

- [ ] Tests first: Rust `names_is_never_cached`, `every_kind_has_a_wire_name_and_comes_back`
      (extended to eight); Windows `a_second_name_is_counted_at_once` (fact job: read 1, add a hard
      link, read 2); C# `Names_IsForFilesThatAreNotLinks`, `ColumnLayout_HasANamesColumnOffByDefault`.
- [ ] Run: `$S/rt.sh simplefile-core $S/t15.txt --lib -- entry_facts`, `$S/rt.sh simplefile-service
      $S/t15s.txt --lib -- fact_jobs`, `$S/cstest.sh $S/c15.txt "FullyQualifiedName~LazyColumn|FullyQualifiedName~ColumnLayout"`.

### Task 1.6: Properties of a link

**Files:** `ipc/schema/v1/commands.json` (`get_link_info`, count 97), `types.json` (`LinkInfo`),
`scripts/generate-ipc-bindings.mjs` (wrapper), the three generated files (by the generator),
`scripts/check-ipc-schema.mjs` and `check-winui-parity-gate.mjs` (97),
`crates/simplefile-core/src/links/mod.rs` (`link_info`), `crates/simplefile-core/src/models.rs`
(`LinkInfo`), `crates/simplefile-service/src/dispatch/handlers.rs` (arm, `BlockingLane::General`,
not cached), `src-winui/SimpleFile.Ipc/ISimpleFileIpc.cs`, `Models.cs` (`LinkInfo`),
`SimpleFile.Tests/NullIpc.cs`, `ConfigurableIpc.cs`, `SimpleFile.Core/FileOperationService.cs`,
`SimpleFile.Core/InspectionDetails.cs`, `SimpleFile.App/MainWindow.InspectionDialogs.cs`
(`ShowPropertiesForRowAsync` asks for it beside `GetEntryInfoAsync`),
`docs/winui-migration/parity-gate.md`.

**Produces:**

```rust
pub struct LinkInfo {            // snake_case on the wire
    pub kind: Option<String>, pub target: Option<String>, pub resolved_target: Option<String>,
    pub state: Option<String>, pub name_count: Option<u32>, pub other_names: Option<Vec<String>>,
}
pub fn link_info(path: &Path) -> LinkInfo;    // kind/target/state for links: the state is looked at wherever the
                                              // target is, since Properties asks about one item; name_count and
                                              // other_names for files that are not links
```

```csharp
Task<LinkInfo> GetLinkInfoAsync(string path, CancellationToken ct = default);          // ISimpleFileIpc, FileOperationService
public static IReadOnlyList<InspectionDetailSection> PropertiesSections(
    IInspectionEntryPresentation row, string currentPath, FileEntry? info, FileMetadata? metadata, LinkInfo? link = null);
```

- Rows in a "Link" section: "Kind" ("Symbolic link to a file", "Symbolic link to a folder",
  "Junction", "Drive mounted here"), "Target as written", "Target", "Target is missing" ("Yes",
  only when broken). For a file: "Names" (the count) and, when above 1, "Other names" (one line
  each); a file with `name_count: None` shows "Names: Not known on this drive". The Attributes
  flag for `IsSymlink` reads "Link", not "Shortcut".

- [ ] Tests first: Rust `link_info_of_a_plain_file_has_no_link_fields`, Windows
      `link_info_names_a_junctions_kind_and_target`, `link_info_lists_the_other_name_of_a_file`;
      dispatch `get_link_info` in `filesystem_and_shell_calls_leave_the_session_loop`; C#
      `PropertiesSections_ShowsAJunctionsKindTargetAndMissing`, `PropertiesSections_ListsOtherNames`,
      `PropertiesSections_SaysNamesAreNotKnownOnThisDrive`, and the existing attributes test updated
      to "Hidden, Link".
- [ ] Run: `npm run generate:ipc-bindings`, `npm run check`, `$S/rt.sh simplefile-service
      $S/t16.txt --lib -- dispatch`, `$S/cstest.sh $S/c16.txt "FullyQualifiedName~InspectionDetails"`.

### Task 1.7: links in the file list

**Files:** create `src-winui/SimpleFile.Core/LinkPresentation.cs`; modify
`SimpleFile.Core/EntryPresentation.cs` (column `symlink` text and sort), `ColumnLayout.cs:69`
(label "Link", id `symlink` kept so saved layouts still load), `SimpleFile.App/ExplorerRows.cs`
(`FileRow.LinkKind`, `LinkState`, `LinkText`, `LinkBadge`), `MainWindow.Chrome.cs`
(`SameFileRow` compares the three), `FileRowView.xaml.cs` (badge over the icon in every layout),
`README.md:202`; tests `SimpleFile.Tests/LinkPresentationTests.cs`, `EntryPresentationTests.cs`,
`ColumnLayoutTests.cs`.

**Produces:**

```csharp
public static class LinkPresentation {
    public static string KindLabel(string? linkKind);                 // the Properties "Kind" texts
    public static string ColumnText(FileEntry entry);                 // "" for a non-link
    public static string? BadgeGlyph(FileEntry entry);                // null for a non-link
    public static string ResolveTarget(string linkPath, string targetAsWritten);   // mirrors resolve_target
}
```

- `ColumnText`: "Symbolic link to {target}", "Junction to {target}", "Broken link to {target}",
  "Drive mounted here"; the target is `plain_target`'s form of `SymlinkTarget`. A row that is not
  a link keeps today's text (the Recycle Bin's original location).
- The badge's look is the builder's: a small glyph over the icon's lower left, another glyph for a
  broken link. `SameFileRow` must compare the new properties or a link that breaks is not redrawn.

- [ ] Tests first: `ColumnText_NamesEachKindAndABrokenLink`, `ColumnText_KeepsTheRecycleBinsOriginalLocation`,
      `BadgeGlyph_IsNullForPlainEntries_AndDiffersWhenBroken`, `ResolveTarget_*` (the four cases of
      Task 1.1), the `symlink` column label test updated; a node pin in
      `scripts/tests/links.test.mjs` that `SameFileRow` mentions `LinkKind`, `LinkState` and `LinkText`.
- [ ] Run: `$S/cstest.sh $S/c17.txt "FullyQualifiedName~LinkPresentation|FullyQualifiedName~EntryPresentation|FullyQualifiedName~ColumnLayout"`,
      `node --test scripts/tests/links.test.mjs`, `$S/appcheck.sh` on `ExplorerRows.cs`,
      `MainWindow.Chrome.cs` and `FileRowView.xaml.cs`.

### Task 1.8: go to a link's target

**Files:** `SimpleFile.Core/LinkPresentation.cs` (`GoToTarget`), `ExplorerWorkspace.Navigation.cs`
(`GoToLinkTargetAsync`), `ContextMenuBuilder.cs` (request fields, item), `AppCommandCatalog.cs`,
`CommandIds.cs`, `CommandAliasCatalog.cs`, `ContextMenuIconCatalog.cs`,
`SimpleFile.App/MainWindow.CommandRouting.cs`, `MainWindow.Commands.cs`
(`BuildContextMenuRequest`), `docs/winui-migration/parity-gate.md`; tests
`ContextMenuBuilderTests.cs`, `LinkPresentationTests.cs`, a workspace test with `FakeExplorerBackend`.

**Produces:**

```csharp
public sealed record GoToTargetPlan(string? FolderToOpen, string? PathToSelect, string? Problem);
public static GoToTargetPlan GoToTarget(string linkPath, string? linkKind, string? linkState, string? targetAsWritten);
public Task<string> GoToLinkTargetAsync(PaneId pane, string linkPath, CancellationToken ct = default);   // returns the status text
// ContextMenuRequest
public string? SelectedLinkKind { get; init; }
public string? SelectedLinkState { get; init; }
```

- Folder links (`symbolic-folder`, `junction`): open the resolved target. File links: open its
  folder and select it (`MarkPathSelectedAfterRefresh` after the navigation, as
  `CreateShortcutInCurrentPaneAsync` does). Broken: no navigation, status "The link's target is
  missing: {target}". `mount-point` and non-links: the item is hidden.
- Command `go-to-link-target` ("Go to link target", group "Navigation"); menu item
  `ctx-go-to-target` after "Open in other pane", hidden unless one link is selected; alias to the
  command; a glyph; parity rows for both ids.

- [ ] Tests first: `GoToTarget_OpensAFolderLinksTarget`, `GoToTarget_OpensAFileLinksFolderAndSelectsIt`,
      `GoToTarget_ResolvesARelativeTargetFromTheLinkFolder`, `GoToTarget_SaysWhenTheTargetIsMissing`,
      `Menu_OffersGoToTargetOnlyForOneLinkThatIsNotAMountedDrive`, and
      `CommandIds_CoverTheWholeCatalogAndNothingElse` passing with the new id.
- [ ] Run: `$S/cstest.sh $S/c18.txt "FullyQualifiedName~LinkPresentation|FullyQualifiedName~ContextMenuBuilder|FullyQualifiedName~CommandId|FullyQualifiedName~Workspace"`,
      `npm run check`.
- [ ] Stage 1 done: the stage checks of the Global constraints; docs (`CHANGELOG.md` under
      `[1.2.0]`, a bold-lead entry for links in the file list, Properties and junction copies);
      push.

---

## Stage 2: make links

### Task 2.1: `create_link` in the file service's core

**Files:** `crates/simplefile-core/src/links/make.rs` (scanned by the crash-point check since 1.4).

**Consumes:** Tasks 1.1, 1.4. **Produces:**

```rust
pub enum NewLink { Hard, Symbolic, Junction }          // wire "hard", "symbolic", "junction"
impl NewLink { pub fn from_wire(s: &str) -> Option<Self>; }
pub fn create_link(kind: NewLink, target: &str, link_path: &str) -> Result<PathBuf, String>;
pub fn symlink_error_message(error: &io::Error) -> String;   // 1314 → "NEEDS_ELEVATION: …"
pub const DEVELOPER_MODE_HINT: &str =
    "Symbolic links need Developer Mode on this PC (Settings > System > For developers).";
```

Checks, in this order, each with its message:

1. `link_path` absolute, its name valid (`utils::validate_name`), not inside an archive, its folder
   exists; the path is taken (no-follow) → `CONFLICT: destination already exists: {link_path}`.
2. The target exists (resolved from the link's folder when relative) → else "The target does not
   exist: {target}".
3. Hard: the target is a file ("Hard links are for files."); same volume as the link's folder,
   by `staging::file_identity(..).0` ("Hard links need both names on the same NTFS drive.");
   fewer than 1,023 names ("This file already has 1,023 names, the most NTFS allows."); then
   `fs::hard_link` (with its crash point): OS error 17 → the same-drive message, 1142 → the
   1,023 message, 1 or 50 → "Hard links need an NTFS drive.", anything else "The hard link could
   not be made: {error}".
4. Junction: the target is a folder ("Junctions are for folders."), absolute ("A junction needs
   the full path of its folder."), not on a network path ("Junctions point to folders on a local
   drive."), `junction_refusal(link_path)`; then `make_junction`.
5. Symbolic: folder or file link by the target's kind; `symlink_dir` / `symlink_file` (std asks
   for the unprivileged create, so Developer Mode is used when it is on); an error goes through
   `symlink_error_message`: raw 1314 → `NEEDS_ELEVATION: ` + `DEVELOPER_MODE_HINT`, anything else
   "The symbolic link could not be made: {error}".

- [ ] Tests first: pure `only_1314_asks_for_elevation` (1314 vs 5 vs `PermissionDenied`),
      `wire_kinds_round_trip`; Windows: `a_hard_link_is_another_name_of_the_file`,
      `a_hard_link_to_a_folder_is_refused`, `a_junction_points_to_its_folder`,
      `a_junction_to_a_file_is_refused`, `a_relative_junction_target_is_refused_by_create_link`,
      `a_symbolic_link_keeps_its_relative_target` (skips without the right),
      `a_taken_name_is_a_conflict_and_changes_nothing`, `a_missing_target_is_refused`.
- [ ] Run: `$S/rt.sh simplefile-core $S/t21.txt --lib -- links::`,
      `cargo test --locked -p sumafile-transfer --test crash_point_coverage`.

### Task 2.2: `create_link` on the pipe

**Files:** `ipc/schema/v1/commands.json` (`create_link` after `create_shortcut`, count 98),
`types.json` (`CreatedLink`), `protocol.json` (`knownPrefixes` gains `NEEDS_ELEVATION:`),
`goldens/needs_elevation.error.json`, `scripts/generate-ipc-bindings.mjs` (wrapper),
`scripts/check-ipc-schema.mjs` (98, the golden), `check-winui-parity-gate.mjs` (98),
`crates/simplefile-ipc/src/lib.rs` (`PREFIX_NEEDS_ELEVATION`), `crates/simplefile-ipc/tests/schema_consistency.rs`,
`crates/simplefile-service/src/dispatch/params.rs` (`CreateLinkParams`), `handlers.rs` (arm),
`dispatch/tests.rs`, `src-winui/SimpleFile.Ipc/Protocol.cs` (`PrefixNeedsElevation`),
`IpcException.cs` (`IsNeedsElevation`), `ISimpleFileIpc.cs`, `Models.cs` (`CreatedLink`),
`SimpleFile.Tests/NullIpc.cs`, `ConfigurableIpc.cs` (`CreateLinkHandler`),
`SimpleFile.Core/FileOperationService.cs` (`CreateLinkAsync`, `IsNeedsElevation`),
`docs/winui-migration/parity-gate.md`.

**Consumes:** Task 2.1. **Produces:**

```text
create_link  params { kind: string, target: string, linkPath: string }  result CreatedLink { path, identity? }
```

```csharp
Task<CreatedLink> CreateLinkAsync(string kind, string target, string linkPath, CancellationToken ct = default);
public sealed class CreatedLink { [JsonPropertyName("path")] public string Path; [JsonPropertyName("identity")] public string? Identity; }
public bool IsNeedsElevation { get; }                       // IpcException
public static bool IsNeedsElevation(IpcException error);    // FileOperationService
```

- The arm runs on `BlockingLane::General`, invalidates the link's folder and path in the session
  cache as `create_file` does, and fills `identity` with the existing private
  `file_identity_token`. `FileOperationService.CreateLinkAsync` does not swallow errors.

- [ ] Tests first: dispatch `create_link` in `filesystem_and_shell_calls_leave_the_session_loop`,
      Windows `create_link_answers_the_path_and_the_links_own_identity` (a junction's identity
      differs from its folder's); `error_and_progress_goldens_preserve_ids_and_prefixes` with the new
      golden; C# `IpcException_RecognisesNeedsElevation` (and not as a conflict),
      `FileOperationService_IsNeedsElevation`.
- [ ] Run: `npm run generate:ipc-bindings`, `npm run check`, `cargo test --locked -p simplefile-ipc`,
      `$S/rt.sh simplefile-service $S/t22.txt --lib -- dispatch`,
      `$S/cstest.sh $S/c22.txt "FullyQualifiedName~IpcException|FullyQualifiedName~FileOperationService"`.

### Task 2.3: making links from the app, with Undo

**Files:** `src-winui/SimpleFile.Core/UndoStack.cs` (`PushCreateLinks`),
`WorkspaceControllers/WorkspaceFileOpsController.cs` (`CreateLinksAsync`),
`ExplorerWorkspace.FileOps.cs` (exposes it), `SimpleFile.Core/LinkRequests.cs` (request and
outcome types); tests `SimpleFile.Tests/UndoCreateLinkTests.cs` (on the `UndoCreateTests` harness in
`RecycleBinPartialTests.cs`); Rust `crates/simplefile-core/src/file_ops.rs` tests.

**Produces:**

```csharp
public sealed record LinkRequest(string Kind, string Target, string LinkPath);
public sealed record LinkMade(LinkRequest Request, string Path, string? Identity);
public sealed record LinkNotMade(LinkRequest Request, string Message, bool NeedsElevation, bool NameTaken);
public sealed record LinksOutcome(IReadOnlyList<LinkMade> Made, IReadOnlyList<LinkNotMade> NotMade);
public Task<LinksOutcome> CreateLinksAsync(PaneId pane, IReadOnlyList<LinkRequest> requests, CancellationToken ct = default);
public void PushCreateLinks(IReadOnlyList<LinkMade> made, FileOperationService ops);   // one entry per batch
```

- Each request is sent alone; a failure is recorded and the next request goes on. The made links
  go on the Undo stack as one entry ("Create link" or "Create N links"). Undo checks each name's
  identity (`RefuseAnotherItemAsync`) and sends it to the Recycle Bin; Redo calls `create_link`
  again with the same request and records the new identity. The pane refreshes and selects the
  links, as a new shortcut is.
- A hard link shares its identity with its file, so Undo cannot tell the new name from the old one;
  recycling the name removes only that name. Recorded as a ruling.

- [ ] Tests first: `CreateLinks_MakesTheRestWhenOneFails`, `CreateLinks_PushesOneUndoEntryForTheBatch`,
      `UndoCreateLinks_RecyclesEachLinkAfterItsIdentityCheck`, `UndoCreateLinks_LeavesANameThatHoldsAnotherItem`,
      `RedoCreateLinks_MakesTheLinksAgain`; Rust Windows `recycling_a_junction_keeps_its_folder_and_files`
      (named in integrity rule 16).
- [ ] Run: `$S/cstest.sh $S/c23.txt "FullyQualifiedName~UndoCreateLink|FullyQualifiedName~Undo"`.

### Task 2.4: Paste as

**Files:** `SimpleFile.Core/ClipboardState.cs` (`SetCopy(paths, systemSynced, folders)`,
`SourceIsFolder`), `SimpleFile.Core/LinkPaste.cs` (`MenuReason`, `Plan`),
`TransferConflictPromptFormatter.cs` (`TransferConflictPromptContext.Links`), `ContextMenuBuilder.cs`
(`ContextMenuEntry.UnavailableReason`, `VisibleEntries`, the submenu, `ContextMenuRequest`
clipboard fields), `AppCommandCatalog.cs`, `CommandIds.cs`, `CommandAliasCatalog.cs`,
`ContextMenuIconCatalog.cs`, `SimpleFile.App/MainWindow.FileOperations.cs` (`CopyToClipboard`
passes the folder flags; `PasteAsLinksFromClipboard` after `PasteFromClipboard`),
`MainWindow.Commands.cs` (`BuildContextMenuRequest`, `CreateMenuEntry`, `RunContextCommandAsync`),
`MainWindow.CommandRouting.cs`, `ConflictDialog.xaml.cs` (close text "Stop" for links),
`docs/winui-migration/parity-gate.md`; tests `LinkPasteTests.cs`, `ContextMenuBuilderTests.cs`,
`ClipboardStateTests.cs`, `TransferConflictPromptFormatterTests.cs`, node pins in
`scripts/tests/links.test.mjs`.

**Produces:**

```csharp
public static string? MenuReason(string kind, ClipboardOperation operation, IReadOnlyList<string> sources,
    IReadOnlyList<bool>? sourceIsFolder, string destination, Func<string, SimpleFile.Ipc.DriveInfo?> driveFor);   // null: offer it
public sealed record PlannedLink(LinkRequest Request, bool NameTaken, string? Refusal);
public static IReadOnlyList<PlannedLink> Plan(string kind, IReadOnlyList<string> sources,
    IReadOnlyList<bool>? sourceIsFolder, string destination, Func<string, bool> existsNoFollow);
public string? UnavailableReason { get; init; }                     // ContextMenuEntry
public bool ClipboardIsCopy { get; init; }                          // ContextMenuRequest
public string? PasteAsHardLinkReason { get; init; }                 // and ...SymbolicLinkReason, ...JunctionReason
```

- Submenu `ctx-paste-as` "Paste as", right after `ctx-paste` in the selection and background
  menus, with `ctx-paste-as-hard-link` "Hard link", `ctx-paste-as-symbolic-link` "Symbolic link",
  `ctx-paste-as-junction` "Junction"; into the selected folder when one folder is selected
  (`commandParameter`, as Paste into folder). Commands `paste-as-hard-link`,
  `paste-as-symbolic-link`, `paste-as-junction` (group "Clipboard"); `RunContextCommandAsync`
  routes the three ids with a destination as it routes `ctx-paste`.
- The submenu is offered when the clipboard holds files. With SumaFile's own clipboard the menu
  knows copy or cut and file or folder: `MenuReason` gives "Paste as needs copied items, not cut
  ones", "Hard links are for files", "Hard links are for files on the same drive", "Hard links
  need an NTFS drive", "Junctions are for folders", "A junction cannot be made on a network
  share." An item with a reason is shown dimmed, keeps its tooltip, and a click puts the reason
  in the status bar: the toolbar's pattern, because WinUI shows no tooltip on a disabled item.
  With the Windows clipboard only, the items are offered and the reasons come at the click.
- Click: read the clipboard as Paste does (internal payload or the Windows one, stamp
  reconciled); a cut is refused with its reason; `Plan` names each link after its target; a taken
  name goes to `PromptConflictActionAsync(..., allowReplace: false)` with the links' wording
  (`Links: true`: title "Name already taken", summary "Make N links", hint "Choose what to do with
  this name.", close button "Stop") and its "Do this for all remaining conflicts"; Keep both takes
  `TransferConflictComparisonLoader.NextName`; Skip leaves it. Then `CreateLinksAsync`; the status
  bar says how many were made, and a short dialog lists each one not made with its message.
- Paste as never clears the clipboard.

- [ ] Tests first: `MenuReason_*` (one per message above, and null for a mix that fits in part),
      `Plan_NamesEachLinkAfterItsTarget_AndMarksTakenNames`,
      `PasteAs_ReportsEachItemThatCannotBeLinked_AndMakesTheRest` (through `CreateLinksAsync` with
      `ConfigurableIpc`), `Menu_OffersPasteAsAfterPaste_InBothMenus`,
      `Menu_PasteAsItemsCarryTheirReason_AndVisibleEntriesKeepsIt`,
      `Format_UsesTheLinksWording`, `SetCopy_KeepsWhichSourcesAreFolders`; node pins: the three
      ids are routed with their destination, `CreateMenuEntry` dims and tooltips an item with a
      reason, `PasteFromClipboard` still contains `clipboard.Stamp == stamp`.
- [ ] Run: `$S/cstest.sh $S/c24.txt "FullyQualifiedName~LinkPaste|FullyQualifiedName~ContextMenuBuilder|FullyQualifiedName~ClipboardState|FullyQualifiedName~ConflictPrompt|FullyQualifiedName~CommandId|FullyQualifiedName~UiAudit|FullyQualifiedName~CodeAudit"`,
      `node --test scripts/tests/links.test.mjs`, `$S/appcheck.sh` on the changed App files,
      `npm run check`.

### Task 2.5: the Create link dialog

**Files:** `SimpleFile.Core/LinkDialogRules.cs`; `SimpleFile.App/FileOperationDialogService.cs`
(`PromptAndCreateLinkAsync`); `ContextMenuBuilder.cs` (`new:link` "Link..." after
`new:shortcut`); `AppCommandCatalog.cs` / `CommandIds.cs` (`create-link`, "Create link...",
group "File"); `MainWindow.CommandRouting.cs`; `MainWindow.Commands.cs` (`new:link` routed before
`RunNewItemCommandAsync`); parity rows; tests `LinkDialogRulesTests.cs`, node pins.

**Produces:**

```csharp
public sealed record LinkDialogState(string Kind, string Target, string Name, string Folder, bool Relative);
public sealed record LinkDialogCheck(bool CanCreate, string? WhyNot, string Rules, string TargetToSend, string LinkPath);
public static LinkDialogCheck Check(LinkDialogState state, Func<string, bool?> isFolder, Func<string, bool> sameDrive);
public static bool RelativeByDefault(string folder, string target);   // true when both are on one drive
public static string RelativeTarget(string linkFolder, string target);
```

- Fields: kind (Hard link, Symbolic link, Junction), target (typed or browsed for a file or a
  folder), name (from the target until edited), folder (the current folder), and for a symbolic
  link "Relative" / "Absolute", relative by default when both are on one drive. `Rules` is the
  kind's rules in one or two sentences; `WhyNot` sits under the fields and the Create button is
  off while it is set. Title "Create link", `CloseButtonText` "Cancel".
- Create calls `CreateLinksAsync` with one request; a refusal from the service is shown and the
  dialog opens again with the same fields; `NEEDS_ELEVATION` shows `DEVELOPER_MODE_HINT`'s text
  (Stage 3 replaces this with the admin prompt).

- [ ] Tests first: `Check_*` for each rule and its reason (empty target, folder target for a hard
      link, file target for a junction, relative junction, name invalid or empty),
      `RelativeByDefault_IsTrueOnOneDriveOnly`, `RelativeTarget_WalksUpWithDotDot`; node pins:
      the dialog's title, `DialogHost.ShowAsync`, `CloseButtonText`, the routing of `new:link`.
- [ ] Run: `$S/cstest.sh $S/c25.txt "FullyQualifiedName~LinkDialogRules|FullyQualifiedName~CommandId"`,
      `node --test scripts/tests/links.test.mjs`, `$S/appcheck.sh` on the changed App files.

### Task 2.6: the smoke, the documents, and the end of the stage

**Files:** create `src-winui/SimpleFile.App/MainWindow.UiSmoke.Links.cs` (`#if DEBUG`); modify
`MainWindow.UiSmoke.cs` (`CheckpointAsync("links")` after `compare-to-pane`),
`docs/WINUI_RUNTIME_VERIFICATION.md` (Modes list and an Assertions bullet), `docs/TRANSFER_GUIDE.md`
(Commands and shortcuts: Paste as), `README.md` (File operations), `docs/CHANGELOG.md` (`[1.2.0]`),
`scripts/tests/links.test.mjs`.

- Scenario `links`, with a hard link and a junction only (symbolic links need a right a
  developer's PC may not have): copy a file and a folder of the smoke folder to SumaFile's
  clipboard, Paste as hard link (the folder is reported, the file linked) and Paste as junction;
  the rows show the kinds, the Link column and the badge; Go to target on the junction opens its
  folder; Properties of the file show two names; the Create link dialog opens through
  `SmokeOpenDialogAsync(Content.XamlRoot!, "Create link")` and closes; Undo removes both links
  and the targets are still there with their contents; a capture `links-polish.png`. The scenario
  removes every junction it made before it ends, so the run folder can be deleted.

- [ ] Tests first: `links.test.mjs` pins the checkpoint and call, `scenario = "links"`, the dialog
      title, `Undo.UndoAsync(`, `SmokeCaptureAsync(`, and the scenario's two mentions in
      `WINUI_RUNTIME_VERIFICATION.md`.
- [ ] Stage 2 done: the stage checks of the Global constraints; push. The smoke runs on CI.
