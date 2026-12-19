# SumaFile technical debt implementation plan

Historical record through 0.8.4. See the [current plan](../TECHNICAL_DEBT.md)
for decisions and open work since that revision.

**18 December 2026 · Windows x64 · 0.8.4 Public Beta · Local implementation record and remaining work**

The goal is to make SumaFile easier to change while preserving its features, speed and file safety. The fixed comparison build is 0.8.2. Source links to that revision show the original behavior, including tests that have since been replaced.

## Release milestones

| Target | Scope | Status |
| --- | --- | --- |
| 0.8.3 Public Beta | Drive waits, cache bypass, conflicts, nested mounts, repeated recovery, Phase 4 transfer decisions, selective retry, Undo ownership and guide corrections | Implemented locally. Package, desktop and physical-provider qualification remain open. |
| 0.8.4 Public Beta | Phases 5–8. MainWindow, refresh, pane updates, reconnect, search, navigation, Rust copy stages, publication and comprehensive performance qualification. | Implemented locally. Review the [qualification record](../QUALIFICATION_0.8.4.md) for measurements, warnings and remaining release checks. |
| 0.9.x | Consolidation, platform coverage, package compatibility and justified tuning. | Repeat field checks and compare results against both references. |
| 1.0 | Stable release after qualification. | Require release evidence and resolve outstanding risks to data. |

## 0.8.4 implementation record

This release combines the two previously separate desktop and Rust milestones.
The integration base is [0.8.3](https://github.com/conniecombs/SumaFile/commit/ea06bb0768d63f134974e6943b6f952d5a45b1d3).
The earlier 0.8.2 reference stays fixed. The [qualification record](../QUALIFICATION_0.8.4.md)
contains the results and limits. The dated standalone copy uses the same
relative references as the repository document in `docs/development`.

| Work | Evidence and next decision |
| --- | --- |
| 5A–5C | One scheduler and one service binding per window. A controllable timer, fake clients and pane tests cover rejected dispatch, coalescing, reentrancy, failed recovery, closure, competing reconnects and selection through renames. Keep the real pointer and focus checks open. |
| 5D | 15,390 handwritten Release lines across 66 declarations. Ceiling lowered to 15,400. Eight async allowances removed. Review the remaining 42 in groups with their own close and cancellation tests. |
| 6A–6C | Separated provider selection, per-attempt streaming and navigation commit. Delayed results, fallback, cancellation, clearing and cross-pane changes have executable checks. Measure real delayed network listings separately. |
| 7A–7E | Separate partial proof, open, resume, route and finish steps. Compare fresh and resumed I/O counts and verify bytes outside the timed interval. |
| 8 | Separate destination planning, lease, retry, publication receipt and finalization. Review [ownership by path](../QUALIFICATION_0.8.4.md#file-ownership) and retain the original crash markers. |
| 9–10 | Reviewed 11 remaining long methods. Compare seven-trial sessions per workload, retain warnings and repeat unresolved results on a quiet machine. Package, real-provider and independent desktop checks remain release decisions. |

The numbered work packages below retain the original acceptance criteria.
Checked implementation items describe the code change. Each exit condition
still needs its own evidence. The combined local update has one integrated
comparison. It cannot establish timings for every intermediate extraction.

**Local decision for 0.8.4.** The service passed 677 tests and the Windows
suite passed 4,208. Both views completed 1,000 folder switches. A 30-minute
run completed 29,948 verified cycles. Two full paired sessions warned
on merge throughput. The quieter repeat and reversed order did not
reproduce those losses. The identical-binary control also showed stalls.
Repeat on physical NTFS under idle and matched load before publication.
Keep the signed upgrade and field checks open.

## 0.8.3 implementation record

- [x] Replace drive-wait function-name and guide-sentence checks. Keep the public IPC contract and guide anchor. Exercise pause, resume, cancellation, changed media, retained move sources, stale progress and destination bytes. The Debug `transfer-drive-wait` scenario checks visible row text in both plugin modes.
- [x] Exercise missing, false and true `directIo` in both languages. Check 64 MiB minus one byte, exactly 64 MiB and one byte over, with complete content comparisons, ordinary fallback and staging. Retain separate dialog wiring coverage.
- [x] Keep the conflict enum contract. Verify rule parsing, the final guard with and without an existing target and a resolved replacement. Require the conflict smoke result to include both rule and short-window checks.
- [x] On disposable storage, exercise a nested mount layout in both directions with and without a rule. Include modified timestamps, equal-length competing data, committed renames with missing replies, a source changed after staging, independent files and two recovery passes.
- [x] Check mixed owned and reconciled receipts, exact retry exclusions, cancellation versus shutdown, legacy copy and move states, damaged sync records and independent work after an unconfirmed result.
- [x] Separate the coordinator’s failure decisions from prompts and failed-file selection. Reject incomplete or mismatched receipts and keep reconciled files out of Undo history.
- [x] Bring safety documentation forward from 9C. Add `npm run validate:recovery` and preserve failed local fixtures. Keep the existing GitHub workflows and transfer defaults.
- [ ] Run the interactive WinUI checks, real SMB and rclone field procedure and physical media cases. Verify the published installer upgrade and signed update separately. No package, release or live-storage result is implied by these local checks.

### Evidence from the local source candidate

| Check | Evidence | Boundary |
| --- | --- | --- |
| Transfer validation | 73 passing cases, eight modules, seed 4031, three crash sweeps | Generated files and simulated faults. Grouped checks overlap the focused tests. |
| Rust | 42 focused checks passed across drive control, rules, final guard, cache, policy and cloud tests. Formatting and Clippy passed for the affected components. | No throughput or physical power-loss claim. |
| Repository | All 13 repository checks passed. Windows maintenance checks passed with 12 platform skips. | Hosted CI and installer jobs remain separate. |
| Desktop | The expanded .NET run passed 1,014 cases, including the transfer coordinator, Undo, sync plans and the operation log. WinUI Debug build succeeded. Architecture check retained 15,609 Release lines in 66 declarations, 15,292 smoke lines and 14 existing long-method warnings. | Rendering and device interaction still need a desktop run. |
| Phase 4 receipts | The .NET run includes real named-pipe client tests with scripted replies. All 12 Rust checks for receipt streaming and simulated cloud transfers passed separately. | The two suites exercise opposite ends of the wire contract. Live storage still needs the field procedure. |
| Queue compatibility | The 0.8.2 and 0.8.3 Core assemblies each wrote seven disposable jobs across queue versions 1–3. The other build read them twice, then the writer reopened them. Exact paths, folder identities and safe replay rules held. | This covers saved requests. Installer migration and a general downgrade are separate concerns. |
| Failure controls | In disposable source copies, suppressing the waiting status, excluding exactly 64 MiB and granting unconditional replacement each failed its corresponding check. The candidate passed. | No broken variant is retained in the release. |

### Choosing evidence

| Affected behavior | Local checks | When to expand |
| --- | --- | --- |
| Documentation or test maintenance | Relevant contracts, links, behavior and a negative control for a replaced assertion | No benchmark calibration for prose or test-only edits. |
| Desktop and Core logic | Relevant unit tests and both UI smoke modes, with measurements of affected interactions | Include transfer checks if the UI can change the operation, a retry or recovery decision. |
| File I/O, publication, recovery and performance | Integrity and fault matrix, recovery twice, paired timings and the affected storage types | Use the full profiles at the milestones below and review destructive changes independently. |

Preserve existing CI. Keep separate results for simulated faults, physical media, remote provider checks, installed upgrades and the signed updater. A change can be ready for review before every platform is qualified.

[Delivery order](#delivery-order) · [Work packages](#work-packages) · [Performance](#measuring-regressions) · [Windows commands](#windows-verification-runbook) · [Rollback](#stop-conditions-and-rollback) · [Review checklist](#pull-request-completion-record)

## Decision summary

| Decision | Implementation |
|---|---|
| Keep all existing capabilities | Preserve the C# WinUI host, Rust service, named-pipe protocol, transfer library, plugin boundaries, command surface, settings and recovery formats. No feature removal, default changes or engine rewrite. |
| Control change size | One observable behavior or one extraction per review. Separate production changes from test migrations, bug fixes, tuning, dependencies and formatting. Stop adding unrelated features to a component while it is being refactored. |
| Protect user data first | Compare actual files, metadata, recovery records and actions the UI permits. Any unexplained integrity difference blocks promotion. A baseline defect gets its own regression test and fix. |
| Protect speed | Measure affected production paths against their immediate predecessor. Repeat against the fixed baseline at milestones and investigate repeatable losses even if CI passes. |
| Define success | Fewer reasons to change each large method, independently testable decisions and fewer tests coupled to implementation text. Line counts are supporting evidence. |

## Starting point

Use [`0ec0f694671e5f333aa3cd81bd50d244a6bea212`](https://github.com/conniecombs/SumaFile/commit/0ec0f694671e5f333aa3cd81bd50d244a6bea212) as the reference for this plan. This is the checked `main` revision after the earlier review of `b34a1985`. Historical source links below are pinned. Use the release checkout for current entry points. If development begins later, record both this reference and the actual integration base. Keep both available for cumulative comparisons.

| Verified observation | Why it affects the plan |
|---|---|
| [Standard CI](https://github.com/conniecombs/SumaFile/actions/runs/50311167252) and [quick transfer validation](https://github.com/conniecombs/SumaFile/actions/runs/50311167156) passed. [Repository checks](https://github.com/conniecombs/SumaFile/actions/runs/50311167252/job/155189516706) recorded 440 passes and one skip. | The earlier red check is historical. The [guide](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/TRANSFER_TUNING.md#L1678-L1691) restored the exact sentence. The test still depends on it. |
| The [Windows job](https://github.com/conniecombs/SumaFile/actions/runs/50311167252/job/155202703353) recorded 4,139 passing .NET tests, 15,609 handwritten Release lines in 66 MainWindow declarations and 15,242 separate smoke lines. | Measure production and smoke code separately. The test count includes source inspections. Preserve the behavior each test protects. |
| Two production functions in [execute.rs](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/execute.rs) span 797 and 723 lines including comments. | Separate decisions from file I/O before moving any mutation point. Preserve handles, retry state and recovery ordering. |
| [Installer smoke](https://github.com/conniecombs/SumaFile/actions/runs/50311233576/job/155189746969) passed a source-built 0.8.0 to 0.8.2 upgrade. The published-installer check skipped when the old package was unavailable. | Track those as separate results. A source-built upgrade does not establish the signed update path. |
| [Transfer validation](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/development/TRANSFER_VALIDATION.md#L66-L95) already provides 16 modules and an independent file reader. The [validation record](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/VALIDATION.md) still identifies real-world coverage gaps. | Extend the existing runner. Preserve hosted Windows coverage and qualify physical storage separately. |

The original review used source and existing CI evidence. Keep it separate from the local release records above. The [0.8.4 measurements](../QUALIFICATION_0.8.4.md) apply only to their stated workloads and host.

## What must remain true

Before moving code, map each of the [22 integrity rules](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/INTEGRITY_RULES.md) to the tests that execute it. Record the applicable rule numbers in every change. Use the following cases to test interactions between those rules.

| Scenario | Required result |
|---|---|
| Default copy, opt-in direct write and replacement | Staged copies get their final name only after completion. Direct write remains an explicit option for eligible new copies. A replacement never truncates an existing destination in place. Preserve the configured verification and flush policy. |
| Move or replacement interrupted at a mutation | Keep a recoverable original or a complete verified result as the operation requires. Never delete a source on an uncertain rename, missing receipt or failed durability check. Retain necessary backups and recovery records. |
| Lost rename reply for a fresh copy | Check the original source version, staging name, content, required metadata and volume. Matching bytes may confirm delivery. They cannot grant ownership for Undo. Never extend this exception to a move or replacement. |
| Resume after a failure | A checkpoint covers only the durable ranges it records. A same-size, same-time edit, a gap, a changed file identity or a replaced staging object must not splice unrelated bytes together. |
| Cancel, close, crash or disconnect | Keep committed work. Distinguish explicit cancellation from shutdown. Clean only owned, safely disposable state. Preserve ambiguous evidence. Running recovery twice must produce the same safe result as running it once. |
| Retry or Undo | Retry only the exact eligible work. Exclude an ambiguous move and its ancestors. Never infer a whole-selection retry from a lost response. Undo must leave later edits and replacements alone. |
| Sync and destructive tools | Recheck roots, reviewed items and consent. An unreadable subtree stays protected. Stop dependent deletes after a failed action. Preserve the last duplicate, link targets and unrelated files. |
| Interactive use | Preserve visible commands, selection, progress, cancellation, conflict choices, error reporting, plugin jobs and keyboard access in both panes. No stale result may overwrite a newer operation. |

## Delivery order

These ten phases are checkpoints across releases. Each numbered phase may contain several independently reversible pull requests. The roles describe responsibilities. A maintainer can cover multiple roles and owns promotion. A reviewer familiar with the affected subsystem checks the evidence. For publication, deletion, recovery and Undo, use an independent reviewer who can trace ownership and error paths.

| Phase | Primary owner | Prerequisite | Exit evidence |
|---|---|---|---|
| 1. Capture baseline | Maintainer | Pinned revision | Repeatable inputs for the affected change. Collect full timing ranges before performance-sensitive work. |
| 2. Replace brittle checks | Maintainer | Relevant baseline | Drive, cache and conflict checks in 0.8.3. Pane and refresh coverage in 0.8.4. |
| 3. Exercise recovery and compatibility | Rust and C# maintainers | Relevant checks from 1–2 | Begin nested mount, retry and recovery checks in 0.8.3. Require field evidence before the affected engine changes. |
| 4. Separate retry and result decisions | C# Core engineer | 3 | Implemented in 0.8.3. Verify exact retry requests, per-file reports and Undo ownership on each change. |
| 5. Reduce window responsibilities | WinUI engineer | 2–3 | Responsive panes, reconnect and plugin parity |
| 6. Isolate search and navigation | C# Core engineer | 5 | Deterministic ordering tests and folder latency comparison |
| 7. Split the Rust copy attempt | Rust engineer | 3–4 | Same I/O routes, checkpoints, counters and verified bytes |
| 8. Split publication and recovery | Rust engineer plus independent reviewer | 7 | Crash sweeps, source preservation and cross-version recovery |
| 9. Consolidate and document | Maintainer and subsystem owners | 4, 6 and 8 | Reduced debt inventory, accurate docs and compatibility evidence |
| 10. Qualify the integrated build | Release engineer and beta testers | 9 | Package, hardware, rollback and release decision record |

The UI and transfer work can proceed independently once the relevant safety cases pass. Integrate one production responsibility at a time and check the combined tree. Independent feature work can continue outside the component under review. Keep performance measurements on a quiet machine.

## Work packages

### 1. Capture the baseline

- [ ] **1A. Freeze the inputs.** Record the full commit, Windows build, runner image, pinned SDKs, dependency locks, CPU, RAM, storage topology, filesystem, network link, power mode, cache preparation and app profile. Use clean worktrees and disposable profiles. Never benchmark against a live user queue or production data.
- [ ] **1B. Inventory the feature surface.** Extend the [parity checklist](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/development/PARITY_GATE.md#L1-L24) with the active commands, shortcuts, context menus, settings and defaults, policy serialization, accepted file types, previews, sync modes, plugins, installers and recovery entry points. Mark every row automated, manual or unverified. The current check verifies IDs and events, leaving behavior and wiring for separate review.
- [ ] **1C. Capture expected outcomes.** For each fixture save before/after trees, expected operations, actual report, available Undo entries, selected items, failed and pending paths, prompts and queue state. Record which fields may vary, such as generated operation IDs and timestamps. Compare relative paths, casing, metadata and contents exactly where the filesystem supports them.
- [ ] **1D. Record cost.** For affected production paths, run the baseline-only measurements in the runbook. Retain individual results and setup details outside short-lived CI artifacts. Produce the architecture report and inventory methods over 150 lines, existing unguarded async handlers and tests that open implementation files.

**Exit** — For production changes, two clean executions of the affected baseline agree on correctness. Every unresolved difference has a reproducer and disposition. Establish machine-specific performance ranges before examining candidate timings.

### 2. Replace brittle tests before changing their subjects

Keep checks for public schema, generated bindings, packaging contents, Release boundaries and crash instrumentation. Replace assertions about spelling, internal statement order or exact documentation sentences when equivalent behavior is demonstrated.

| Existing check | Replacement and failure it must catch |
|---|---|
| Implemented for 0.8.3 · [Drive waiting](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/tests/transfer-pause.test.mjs#L58-L75) | Retain the schema enum agreement. Reuse [drive-change tests](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/control.rs#L506-L652). Exercise waiting, pause and cancel, return of the same volume and a different volume under the same letter. Assert status, pending items, unchanged destination after swap and retained move source. |
| Implemented for 0.8.3 · [Cache bypass](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/tests/transfer-cache-bypass.test.mjs#L14-L39) | Round-trip the missing, false and true `directIo` field in Rust and C#. Exercise eligible inputs at 64 MiB minus one byte, exactly 64 MiB and plus one byte. Inject refusal, verify fallback and compare the entire output. Distinguish cache bypass from writing under the final name. |
| Implemented for 0.8.3 · [Conflict rules](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/tests/conflict-rules.test.mjs#L13-L34) | Parse supported names through the actual policy boundary. Send an unresolved conditional action to the final guard and prove it cannot replace an existing file. Also check the absent-target and normal resolved paths. |
| Implemented for 0.8.4 · [Pane interaction and refresh](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.Tests/WinUiSourceShapeTests.cs#L30-L95) | Test which pane receives focus and which rows remain selected after real input. Drive a fake dispatcher and clock to prove coalescing, failed enqueue recovery, final refresh and disposal. Keep residual wiring checks until a real pointer run covers the behavior. |

**Test replacement procedure**

1. Map each assertion to existing behavioral coverage. The drive cases now span service tests, view-model tests and a controlled WinUI rendering scenario.
2. Introduce an observable regression in a disposable source copy. For example, suppress the waiting event or allow further writes after a detected swap. Verify that the new assertion fails for that reason and that the unchanged candidate passes.
3. Rephrase the guide in a temporary test copy. It must pass with the same semantics. Keep the warning findable through the guide link and heading. Remove only the superseded function-name and sentence checks.
4. Record old assertion, replacement test, failing example, passing run and remaining manual coverage. Apply the same process to the next row in a separate change.

**Exit** — No retired assertion lacks a replacement, retained contract check or documented duplicate. Keep [integrity-rule references](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/INTEGRITY_RULES.md#L7-L16) and the [crash-point coverage check](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/sumafile-transfer/tests/crash_point_coverage.rs#L14-L83) active.

### 3. Prove file safety and backward compatibility

Extend `scripts/transfer-validation/`, the existing Rust fault hooks and .NET tests. Use the [independent manifest reader](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/transfer-validation/manifest.mjs#L23-L88) for bytes and names. Add separate Windows metadata checks wherever the manifest lacks a field. Check the app report separately. Agreement between two binaries is insufficient if both violate a safety rule.

- [ ] **3A. Create a small deterministic corpus.** Include empty folders, Unicode and long paths, conflicting names, hard links and junctions, hidden/read-only files, alternate data streams, supported extended attributes, sparse files, permission failures, files around buffer and checkpoint boundaries and equal-length edits with restored timestamps. Include a destination created by another writer mid-copy.
- [ ] **3B. Inject faults at actual mutation boundaries.** Stop before and after staging, checkpoint truncation, flush, verification, moving the old target aside, final rename, final-name flush, journal completion and source retirement. Inject disk-full, read/write failures, cancellation, stale or missing responses and changed media. Run recovery twice. Compare source, destination, held files, backups, journal state and reported results after each pass.
- [ ] **3C. Build cross-version fixtures.** Use each version’s writer for ordinary and interrupted jobs. Keep pre-checksum fixtures separately, either captured from an older writer or explicitly constructed from the documented schema. The current writer includes checksums. Test baseline → candidate and candidate → baseline on isolated snapshots, including [queue schema versions 1, 2 and 3](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.Core/TransferQueueStore.cs#L263-L300), pre-checksum records, held jobs, exact items, chosen-folder identity, legacy move review and sync review. Include a damaged checksum, partial schema and out-of-root target. Unknown or damaged input must not authorize a write. Do not revive obsolete destination locks.
- [ ] **3D. Exercise dependent operations.** Use [SyncTransferHoldTests](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.Tests/SyncTransferHoldTests.cs) with a disconnect during Keep Both, version retirement and a 128-item batch followed by more work. Check both trees and the sync history. A new comparison must be required after ambiguity. Confirm unrelated transfers can continue.
- [ ] **3E. Protect the rest of the application.** Run duplicate cleanup after a file changes, delete a link with a live target, extract archives with conflicting entries and round-trip settings and plugin approvals. Confirm the originals and unrelated paths remain intact.

- [x] **3F. Simulate a nested mount before engine work.** Keep the local fixtures and fault cases in `progress/cloud.rs` and the queue tests in `SimpleFile.Tests`.
- [ ] **3G. Check a real nested mount early.** On a disposable mapped SMB share, copy between `Photos` and `Mounts\Cloud\Photos` in both directions. Repeat with no mount rule and with only the mount root listed. Compare at the provider after upload settles. Include reconnect, changed timestamps and a second independent transfer. Restart twice and record any unconfirmed results or repeated prompts. See `docs/development/TRANSFER_VALIDATION.md` for the field procedure.

**Exit** — Zero unexpected modifications, missing files, metadata losses, unsafe retries or broadened requests. A retained recovery file must be explainable. If a fixture exposes an existing defect, isolate and fix it before the affected refactor. Preserve both the original test case and the corrected expected outcome.

### 4. Make transfer decisions explicit in C# Core

Implemented in 0.8.3 Public Beta. The window still delegates to `TransferCoordinator` through the existing prompt and presentation interfaces. The IPC version and saved-job schema are unchanged.

- [x] **4A. Classify once.** `TransferPassDecision` distinguishes a failure during setup from a lost reply after dispatch. An explicit legacy uncertainty marker or incomplete receipt takes precedence over cancellation. When planning rejects the entire request before any work starts, the report keeps the original reason. Sync retains its separate Windows disconnect handling.
- [x] **4B. Separate retry selection from presentation.** `TransferRetryPlan.FailedFiles` selects exact targets, keeps checkpoint names and removes duplicate paths. An absent plan leaves ordinary continuation available. An empty plan disables retry. Eligible items require fresh conflict and metadata decisions. An unconfirmed move excludes its source and parent chain. A partially merged folder can still report a separate cleanup failure.
- [x] **4C. Keep a single owner for each effect.** `TransferRunReceipt` captures all confirmed work for the report and registers one Undo entry for owned changes. `TransferQueueJournal` still orders persistence, waits for the start record and distinguishes closing from explicit cancellation. The view model presents the result.
- [x] **4D. Lock the wire behavior.** `TransferReceiptCollector` checks operation IDs and validates inline and streamed results before use. `TransferReceiptIpcTests` covers full, partial, missing, malformed, stale and out-of-order data using a scripted peer. An absent `changes` field keeps classic ownership. Empty changes confer no ownership. Mixed-batch tests perform Undo and check the files left on disk.

The coordinator tests assert the following decisions.

| Observed outcome | Permitted next action |
|---|---|
| Service connection lost after dispatch, no complete result | Show the unconfirmed result and preserve review evidence. Do not offer a whole-batch retry. |
| Move failed for a folder and one child has an uncertain outcome | Exclude the uncertain child and its parent chain. Retry an independent, exactly identified failure only after the user chooses it. |
| Copy confirmed after a lost reply, plus an unrelated owned copy | Show both completed copies. An Undo action must leave the reconciled path in place. |
| Ordinary copy failed after Keep Both chose a new name | Offer only the eligible recorded destination. Check free space and ask again if a conflict appears. |
| A sync loses its reply while replacing a batch | Preserve versions and staging files. Stop dependent work and require a fresh comparison. |

**Exit evidence** — `TransferCoordinatorTests` checks pass counts, emitted items, recorded destinations, fresh consent, warnings, late events and Undo history. Missing replies and invalid chunks produce no second transfer. Rust receipt tests verify chunk sizes, counts and offsets independently. Interactive and provider checks remain open under Phase 3.

### 5. Reduce MainWindow responsibilities without changing the desktop

- [x] **5A. Extract refresh scheduling.** Move the scheduling state from [MainWindow.xaml.cs](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.App/MainWindow.xaml.cs#L657-L762) to one per-window owner. Preserve thread-safe enqueue deduplication, recovery after a rejected enqueue, the 75 ms listing interval, immediate flush when idle, reentrant updates and shutdown. Keep WinUI dispatcher and timer objects in App. Test the decisions with a controllable clock.
- [x] **5B. Extract pane updates separately.** Split [SyncFromWorkspaceCore](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.App/MainWindow.xaml.cs#L836-L1044) into row updates, navigation controls and status presentation, one pull request at a time. Preserve the address update before rows, chained renames, balanced `BeginUpdate` and `EndUpdate` in `finally`, secondary search when the second pane is hidden, cut highlighting and selection before watch and preview requests. Do not rebuild entire row collections to simplify the interface.
- [x] **5C. Separate reconnect and subscriptions.** Move [reconnect wiring](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.App/MainWindow.xaml.cs#L528-L655) into a per-window session owner. Preserve generation checks, idempotent client replacement, disposal of the old watcher and one current subscription. Keep archive re-registration asynchronous. Preserve plugin-owned FTP, SFTP and Git jobs when the local Rust service restarts.
- [x] **5D. Reduce remaining UI exceptions.** Review each existing async-handler allowance in [limits.json](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/tools/WindowArchitecture/limits.json). Migrate handlers in related groups to the existing error boundary. Preserve expected cancellation, window closure and recoverable errors. Remove allowances only after proving behavior. Lower the Release line ceiling after each genuine extraction. Never move code into another partial declaration merely to change a count.

**Exit** — Exercise populated panes, chained renames, failed refreshes, rapid switching, two disconnects during recovery, closing during recovery and a plugin job that outlives the service. No duplicate subscriptions, abandoned controls, stale completion, lost selection or blocked archive refresh. Compare UI metrics with phase 1.

### 6. Isolate search and navigation

- [x] **6A. Provider selection.** Extract index scope probing and fallback from [SearchViewModel.RunAsync](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.Core/SearchViewModel.cs#L378-L560). Keep the two concurrent scope probes, one-second scope wait and eight-second provider timeout. Hold the probe slot until the underlying call actually ends. Preserve eligibility rules and separate coverage data for the fallback walk.
- [x] **6B. Result delivery.** Separate batch accumulation from provider choice. Preserve intent, search ID and provider-attempt checks, one pending dispatcher callback per provider, first display, 90 ms intermediate publication and final snapshot. Avoid adding per-row allocations. Test a late index after fallback, A completing after B, cancellation between snapshots and a cleared pane.
- [x] **6C. Navigation.** Split [NavigatePaneAsync](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceNavigationController.cs#L228-L410) into starting a request, reading a listing, committing the current result and final cleanup. Keep token checks under the workspace lock, asynchronous waits outside it and stale-resource disposal separate. Preserve partial listings, linked navigation, history, tabs, decoration updates and selection.

**Exit** — A delayed success, error or cleanup from folder A cannot change folder B. Compare visible names, counts, selection, first paint, return latency, new row controls, CPU and memory in Details and List views. Test local and delayed network listings.

### 7. Decompose the Rust copy attempt

The 0.8.4 changes preserve the entry points in [execute.rs](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/execute.rs#L1185-L1981). Use private functions with borrowed handles and compact state for values that genuinely travel together. Preserve buffer reuse, cancellation checkpoints, I/O counters and phase timing. Avoid new per-file heap allocations, virtual dispatch, locks or extra filesystem probes in the normal path.

| Change | Extract in this order | Essential proof |
|---|---|---|
| 7A | The [partial-file decision](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/execute.rs#L4209-L4256) from the outer retry loop | Table-test the existing `Partial` and `Proof` choices across checkpoint, takeover, verification, move, mount, fingerprint, distrust and unproven flags. Consume takeover only in the existing branch. Keep distrust until successful restaging. |
| 7B | Source opening, identity, encryption and initial staging setup | Preserve open flags, exclusive creation, EFS handling, preallocation eligibility and all error classifications. Compare handle lifetimes and count open calls. |
| 7C | Reopening and validating a partial file | Check object identity and the proven prefix before writes. Shorten checkpoint evidence before truncating bytes. Preserve sparse ranges, offsets and the difference between a trustworthy prefix and an unproven one. |
| 7D | [I/O selection and execution](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/execute.rs#L1574-L1759) | Preserve server offload and both seek positions after a partial reply. Keep cache bypass, multistream, overlapped and buffered eligibility and fallback order. Experimental native paths stay test-only. Compare selected route and logical reads/writes on controlled fixtures. |
| 7E | Source recheck, flush, verification and metadata | Retain the existing source and stream checks, durable checkpoint order, required whole-file proof, block verification and read-back before read-only attributes. Preserve error versus warning behavior for each metadata class. |

**Tests to retain** — In [kept.rs](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/kept.rs), run the verified-prefix, retry, matching-size-and-time edit, gap and checkpoint rollback tests. Include `a_kept_file_is_verified_without_reading_the_source` so a seemingly safer implementation cannot silently add a full source reread. Exercise a refused offload, short offload, failed cache bypass, hidden move and resumed cloud copy.

**Exit** — Each extraction passes fault, resource, crash and paired timing checks before the next is applied. Review a before/after trace for representative normal and resumed copies. Any extra full-file pass, lost route, extra flush or unexpected source read requires investigation.

### 8. Separate publication from source retirement

The 0.8.4 orchestration remains in [`copy_file_once`](../../../crates/simplefile-service/src/progress/execute.rs).
Compare the [original sequence](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/execute.rs#L3903-L4625)
and review each of the four decisions independently.

1. **Destination and lease.** Extract conflict resolution, actual Keep Both path, destination guard, staged lease acquisition and eligibility for direct write. Retain exclusive creation and the direct-write no-retry barrier. Test a competing file appearing after preflight.
2. **Attempt and retry.** Extract retries and restaging. Release checkpoint borrows before transferring ownership of a lease. Preserve retry delay, rate-limit notices, cancellation, media checks and late errors. Never retry a mutation whose result is unknown.
3. **Publish.** Keep the [fresh-copy reconciliation](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/execute.rs#L4363-L4468) narrow. A fresh mounted copy closes its writer before rename. Ordinary promotion can use an owned handle. Preserve the moment the destination is considered named. Return an explicit internal outcome for confirmed ownership, reconciled contents or uncertainty, mapped to the unchanged receipt format.
4. **Finalize.** For a staged cross-volume move, preserve final-name flush, recovery-list settlement, handle release, durability error handling and journal completion before downstream source retirement. Revalidate the direct-write identity after closing. Preserve handle-based source and destination checks on filesystems that renumber files. An eligible exact move retry after a confirmed copy still needs a protected and flushed destination. Test this separately from a lost move reply, where the source must remain. A reused destination alone grants no deletion authority. Leave same-volume rename and swap behavior intact.

**Mandatory review** — For each path, draw up who owns the source handle, destination handle, stage, backup, lease and cleanup responsibility after success, error, cancel and process death. Keep Rust drop order explicit where it affects Windows share modes. Never run two mutating implementations against the same tree to compare them.

**Exit** — Run [lost-reply and competing-writer tests](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/cloud.rs#L295-L438), [crash tests](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/crates/simplefile-service/src/progress/crash.rs), direct-copy replacement, drive-swap and same-volume rollback tests. Verify failure reports and recovery twice on each supported test filesystem. When moving code into a new module, register it in `crash_point_coverage.rs` in the same change. Keep the six-line marker check and existing mutation coverage. Do not widen the check or add exemptions to get a pass.

### 9. Consolidate the remaining debt and correct the guides

- [x] **9A. Review the remaining long methods.** Use the Windows architecture report to prioritize dialog and shortcut creation, Properties, Quick Look, workflow planning and execution, index scanning and folder unpacking. For each, write down its decisions, external effects and tests. Separate validation from effects only where the split makes a behavior independently testable. Retain specialized code where ownership or platform behavior differs.
- [ ] **9B. Control feature growth.** Give each command one owner, default, cancellation behavior and test route. Require an integration test for a new option that interacts with transfer policy, plugins or persistence. Preserve every existing feature. Defer unrelated feature work from the cleanup series.
- [x] **9C. Correct the guides in 0.8.3.** Clarified default staging, optional direct writing, cache bypass, tracked media and polling limits, remote upload verification, cancellation and retention of uncertain evidence. Recheck these claims whenever behavior changes.
- [ ] **9D. Keep one authoritative location per claim.** Put invariants and their tests in the integrity rules, user instructions in the transfer guide, advanced limitations in tuning, ownership in the architecture guide and measured results in the validation record. Link across them. Consolidate duplicate explanations only after checking links, examples and discoverability.
- [ ] **9E. Prevent recurrence.** Keep the existing WinUI dependency and Release checks. Record before/after counts, long-method warnings and remaining source-test exceptions. The [analyzer](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/tools/WindowArchitecture/Program.cs#L50-L107) only finds some source-reading tests, so include JavaScript and UI source assertions in review. Retain a short, reasoned list of structural tests.

**Exit** — Publish the following before/after record. Every remaining debt item needs a justified retention or a named follow-up with risk and owner.

| Indicator | Starting evidence | Completion target |
|---|---|---|
| Release window | 15,609 lines across 66 declarations, ceiling 15,680 | Lower active count and ceiling. Scheduling, pane presentation and session subscriptions have separate owners and focused tests. |
| Large C# methods | 14 warnings in the pinned Windows job | The window sync, search and navigation methods leave the over-150-line warning list. Review the other 11 individually. Add no new over-250-line exception. |
| Async handlers | 50 entries in the existing allowance list | Verify which entries still apply, retire stale allowances and reduce the live count with error-path tests. No new exemptions. |
| Rust decisions | Two functions contain setup, decisions, I/O and completion | Both become readable orchestration functions. The proof table and I/O fallback can be tested independently. Every filesystem mutation remains covered. |
| Brittle tests | Four initial groups in phase 2 | Each has executable coverage and a demonstrated failing case. No new test depends on private method spelling or prose. |

Measure each extraction by whether it creates a clear owner and an independently testable decision. Moving code between partial declarations, weakening a check or removing a feature earns no credit.

### 10. Qualify the integrated build

| Stage | Required checks | Promotion decision |
|---|---|---|
| Every production change | Standard CI and the local checks selected above. Keep the standard transfer profile on pull requests. | Merge only the reviewed revision after applicable checks pass. |
| End of phases 4, 6, 7 and 8 | Comprehensive profile, fixed-reference comparison, both UI views, recovery matrix for touched paths | Compare cumulative results before starting another high-risk change. |
| Integrated release candidate | All 16 modules, extreme stress run, release-profile run and package tests using the same commit | Record each module, warnings and skips. Require separate evidence for physical storage. |
| Limited beta | Independent testers on Windows 10 and 11 using generated files, isolated accounts and a rollback build | Stop on any unexplained file change, stale decision, repeatable slowdown, broken upgrade or inaccessible feature. |

**Physical storage and field checks**

- Use disposable NTFS SSD and HDD roots, removable FAT32 and exFAT media and a dedicated Synology SMB test share. Exercise upload, download, same-share copy and cross-share move separately. Include multi-destination copy with one full destination, stalled connections, interruption, reconnect and a different volume reusing a drive letter. Never touch production shares or the only copy of any data.
- Repeat phase 3G and run real provider checks on disposable mounted-cloud and remote test accounts. Verify remote contents independently after upload settles. Cover FTP, FTPS and SFTP disconnects, plugin restart and credential migration. A loopback server establishes only the local test case.
- Use the [hardware kit](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/TRANSFER_TUNING.md#L2621-L2635) from each revision. Its built-in competitors are Shell and Robocopy. Alternate baseline and candidate kits on equivalent fresh trees. Separate cold and retained learning history from OS cache state. Keep credentials and personal paths out of artifacts.
- Keep crash simulation results separate from actual hardware failure evidence. Perform any physical power-interruption trial only on an isolated expendable rig designed for that test. Mark unavailable scenarios unverified and withhold the affected reliability claim.
- Check clean Setup and MSI installations, portable extraction to a fresh folder, repair, uninstall and a real upgrade from the previous published beta. Test signed updater installation separately. Verify settings, plugin data, approvals, pending work and profile recovery. Exercise keyboard-only use, Narrator, high contrast and mixed display scaling in progress, conflicts and sync. See the [release workflow](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/.github/workflows/release.yml#L187-L220).

**Exit** — A reviewer can trace each preserved feature and safety rule to a passing artifact for the candidate. Keep unsupported or untested conditions explicit. Do not claim parity for an affected path with missing evidence.

## Measuring regressions

### Existing limits and proposed decisions

A green status alone cannot demonstrate unchanged performance. Keep the [current benchmark logic](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/transfer-validation/performance.mjs#L25-L33) and [startup limits](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/check-winui-startup-budget.mjs#L19-L26). Add the following review criteria to the evidence for each change.

| Measure | Existing check | Proposed promotion rule |
|---|---|---|
| Data integrity and functionality | Independent manifests, regression tests, crash recovery and UI smoke | Zero unexplained differences. Any loss of a supported operation, prompt, eligible retry or recovery option blocks the change. |
| Transfer throughput | Warn at 5% median loss. Strict mode fails at 15% or more median loss when at least 75% of pairs also lose at least 15%. | Review every workload separately. Hold on any warning or a smaller repeatable loss outside normal variation. A faster large file cannot compensate for slower small files. |
| Interactive latency | Heartbeat warnings above 120 ms at p95 or 1,000 ms maximum. Folder reports accept fixed limits. | Compare p95 return time, control creation, worst pause, time to first progress and first completed file. Investigate each warning and any consistent deterioration. |
| Startup | Backend 1,500 ms, workspace 6,000 ms, first sync 7,000 ms, ready 8,000 ms, plugin discovery span 50 ms | Keep all caps. Compare repeated launches against the original even when both builds clear the caps. |
| Retained resources | Last three sample medians versus first three after warmup. Maximum growth of 64 MiB private bytes, 32 handles and 8 threads. | Also investigate rising trends, duplicate watchers, extra handles per job and persistent growth below the caps. Compare CPU, working set and managed allocation or GC pauses under matched loads. |

### Repeatable measurement protocol

1. **Calibrate.** Before performance-sensitive engine changes, run at least three baseline-only sessions of seven trials per dataset on the intended machine. Record the range of session medians, individual samples and environmental conditions. Use repeated folder and startup runs for their own limits. The [paired runner](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/transfer-validation/run.mjs#L150-L170) rejects identical commits. Use benchmark-only mode for this step.
2. **Compare.** Run at least seven alternating pairs per dataset with the same input seed, machine, policy, dependency versions and cache preparation. Retain separate profiles for the two revisions. Verify contents outside timed sections. Report median files/s and MiB/s where meaningful, elapsed time, first dispatch, first progress, first publication, resumed and offloaded bytes and phase timings. For latency compare like-for-like percentiles. Capture missing metrics separately instead of treating them as zero.
3. **Decide.** For each workload calculate the median of the paired throughput losses, using `100 × (1 − baseline time / candidate time)`. Flag any warning, candidate median outside the slower edge of the baseline range, or at least six of seven pairs slower. Run a second independent session on stable hardware. A consistent negative change beyond measured variation blocks promotion until corrected. If results disagree or the baseline is too noisy, stabilize the host and repeat. Mark unresolved results inconclusive.
4. **Check accumulation.** Repeat the comparison against the original pinned revision at phase boundaries. Use a second seed and an extended dataset before release. Do not normalize away changed routes, extra full-file reads, weakened verification or altered flush counts. A new policy or optimization needs a separate proposal and comparison.

**Example decision** — A 7% slowdown on the small-file workload can survive strict mode. If it repeats on the same host outside baseline variation, hold that extraction, compare route selection, metadata calls, flush counts and allocation traces, then retest the fix. A UI improvement elsewhere cannot offset it.

## Windows verification runbook

Use the current checkout for the recovery shortcut introduced in 0.8.3. Earlier entry points were checked against [package.json](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/package.json) and the [validation options](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/scripts/transfer-validation/options.mjs). Run from the repository root using the pinned toolchains. Execute each command separately and stop on an unexpected nonzero exit. Use disposable, suitably provisioned Windows VMs for the filesystem, installer and networking checks. The filesystem and network suites can attach temporary virtual disks, exercise EFS and create a local SMB share. WinUI runs need an interactive desktop and Media Foundation.

### A. Prepare the candidate and run applicable checks

Use an isolated Windows account. Before invoking service tests set `SIMPLEFILE_APP_DATA_DIR` and `SIMPLEFILE_METADATA_DB` to separate disposable paths for each revision. Keep temporary and output folders on disposable storage. For a test migration, run relevant suites and repository checks. Reserve the larger profiles and paired trials for changes covered by the table above.

```powershell
npm ci --ignore-scripts
npm run check
npm run test:maintenance
npm run check:rust
cargo build -p simplefile-service --locked --release
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:plugins
npm run check:winui
dotnet run --project tools/WindowArchitecture -- --report
npm run validate:transfers -- --profile quick --seed 4031 --keep-failed
```

For the targeted local recovery check on 0.8.4, preview and run the following from the repository root.

```powershell
npm run validate:recovery -- --plan
npm run validate:recovery
```

The shortcut runs eight modules and stops at a failure with `--keep-failed`. Preserve the reported fixture directory before reproducing the failure. The reproduction JSON records options and cannot replace the failed tree. Keep the existing CI jobs for packaging, security, bindings, plugins and Windows storage.

### B. Reproduce a transfer change and compare performance

Run the first command on the reference build for calibration. Run the remaining commands from a clean, different committed candidate with the reference available in Git history. For the immediate-parent comparison, substitute the predecessor's full commit hash. Keep the original reference for cumulative comparisons.

```powershell
npm run validate:transfers -- --modules benchmark --size standard --runs 7 --seed 4031
```

```powershell
$reference = '0ec0f694671e5f333aa3cd81bd50d244a6bea212'
npm run validate:transfers -- --modules operations,crash,faults,regressions --sweeps 3 --seed 4031 --keep-failed
npm run validate:transfers -- --modules performance-regression --baseline $reference --size standard --runs 7 --seed 4031 --strict --keep-failed
npm run validate:transfers -- --profile comprehensive --baseline $reference --seed 4031 --strict --plan
npm run validate:transfers -- --profile comprehensive --baseline $reference --seed 4031 --strict --keep-failed
```

The plan command previews the run. The following command executes it. Comprehensive covers 16 modules, 10,000 generated operations, three crash sweeps, five standard benchmark pairs and 30 minutes of endurance. The dedicated seven-pair comparison adds precision. Use the existing Extreme profile for 100,000 generated operations, five sweeps and two hours of endurance. Use the Release profile before packaging. Test Setup, MSI, portable extraction, an upgrade from the published beta and a signed update independently. The validation profile can be run independently of the publishing workflow.

### C. Exercise UI and folder performance

```powershell
npm run smoke:winui-ui -- -Counts 10000 -PluginsDir target\fixture-plugins\com.sumafile.hello
npm run check:winui-startup-budget -- --expect-plugins
npm run smoke:winui-ui -- -Counts 10000 -SkipBuild -NoPlugins
pwsh -File scripts/smoke-desktop.ps1 -Scenario Performance -WarmView details -WarmVisits 100 -PopulatedPeer -StressSwitches 1000 -TimeoutSeconds 1200
pwsh -File scripts/smoke-desktop.ps1 -Scenario Performance -WarmView list -WarmVisits 100 -PopulatedPeer -StressSwitches 1000 -TimeoutSeconds 1200
```

For full desktop qualification, repeat both smoke modes without `-Counts 10000` to include 100,000-entry folders. Run the [pointer scenarios](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/development/WINUI_RUNTIME_VERIFICATION.md#L184-L214) separately on an available interactive desktop. Avoid `-Baseline` for acceptance because it disables a virtualization assertion. Use `npm run report:folders` with each run directory, `--min-visits 100`, `--min-switches 1000` and the previously established `--max-p95-ms` and `--max-controls` values for that view.

## Stop conditions and rollback

1. **Stop the affected change.** Any unexpected deletion, overwrite, incorrect Undo, apparent success with a corrupt result, expanded retry, irrecoverable job or failed second recovery is a release blocker. Stop rollout and preserve the build, evidence and affected state. Prevent automatic replay.
2. **Preserve before investigating.** Keep both trees, temporary files, backups, journals and the user profile together. Diagnose on isolated copies or snapshots. Never clean ambiguous files, re-run a mirror sync or restore an old queue over newer user data as part of a code rollback.
3. **Reproduce and isolate.** Retain the exact build hashes, seed, operation sequence and failure artifact. Replay with the [existing runner](https://github.com/conniecombs/SumaFile/blob/0ec0f694671e5f333aa3cd81bd50d244a6bea212/docs/development/TRANSFER_VALIDATION.md#L97-L110) against fresh fixtures. Find the first failing change. For timing regressions repeat on the same host with identical settings.
4. **Revert safely.** Revert the smallest responsible production change and any dependent changes in reverse order. Keep applicable regression tests. For deployed builds, use a compatible reviewed build only after the cross-version recovery test passes. If an older reader cannot safely interpret state, stop and issue a forward fix that preserves it.
5. **Requalify.** Repeat the failing test, both recovery passes, affected benchmarks, standard CI and the applicable full profile. Record residual uncertainty. Resume rollout only after independent review of the evidence.

## Pull request completion record

Copy this checklist into each pull request. Keep raw reports in the test artifacts, with a durable summary and sanitized links in the review record. Collect `Report.json`, `IntegrityReport.json`, `Performance.json`, `ResourceUsage.csv`, the .NET test results, architecture report and applicable UI reports. Archive `FailureReproduction.json` for failures.

- [ ] **Scope** — One responsibility changed. Baseline, predecessor and candidate hashes recorded. Existing behavior and excluded changes stated.
- [ ] **Coverage** — Relevant integrity rule numbers, user workflows, replacement tests, observed failing control and successful runs linked. All skips explained.
- [ ] **Data** — Independent source and destination comparison, supported metadata, pending work, retry, Undo and recovery results recorded where applicable.
- [ ] **Performance** — Workload, hardware, seed, paired medians, tail latency, resource deltas, warnings and cumulative comparison attached where applicable.
- [ ] **Maintainability** — Before/after ownership, long methods, architecture limits, removed text assertions and any new dependencies or exceptions explained.
- [ ] **Rollback** — Revert boundary identified. Compatibility and interrupted-operation recovery verified. Independent reviewer and decision recorded.

**Completion standard** — The affected features behave as before, the evidence shows no unresolved integrity defect or reproducible performance regression, and a future maintainer can modify the extracted decision without reconstructing unrelated UI, file I/O or recovery behavior.
