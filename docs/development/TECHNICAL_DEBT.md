# SumaFile engineering plan

**Priorities 1–7 and 8A are implemented locally.** Choose
[further extractions](#8-choose-the-next-extraction-from-evidence) from
recurring maintenance problems. See
[validation for 8A](../VALIDATION.md#unpack-folder-here-and-086),
[validation for 7](../VALIDATION.md#release-checks-and-dialog-visibility),
[validation for 4–6](../VALIDATION.md#window-queue-and-transfer-decisions)
and [validation for 1–3](../VALIDATION.md#service-contract-transfer-receipts-and-test-reliability)
for measured results, skips and open timing questions.

| Completed work | What a maintainer can verify |
| --- | --- |
| [1. Service contract](#1-correct-the-service-contract) | Broken Rust source references fail the schema check. The summary distinguishes all 11 declared events from the seven required by the checker. |
| [2. Transfer outcomes](#2-prove-transfer-outcomes-before-moving-code) | Rust and C# consume the same six message sequences. A new module with an unmarked rename fails the crash check. |
| [3. Test reliability](#3-make-tests-observe-behavior) | Live search skips are visible. Late decoration tests wait for completion. WinUI checks the results of each run and exercises breadcrumb drops and link refresh. |
| [4. Window ownership](#4-simplify-the-window-and-sync-dialog) | Only the current sync page and folder picker can act. Settings can reopen after a failed launch. |
| [5. Transfer queue](#5-give-the-queue-one-admission-rule) | The same decision chooses the first eligible job and explains the wait for each blocked job. |
| [6. Rust transfer decisions](#6-split-rust-transfer-decisions-from-file-operations) | Stopped batches, retry rounds, directory scans and progress accounting have independent tests. |
| [7. Release automation](#7-give-each-release-check-one-owner) | Each selected check runs once. The manual build controls basic checks and installer tests independently. |
| [8A. Unpack folders](#8a-unpack-folders) | A single selection supplies the plan and the cleanup paths. Redo can remove only empty folders created by Undo. |

The [0.8.5 record](#085-public-beta) and [earlier work](#previous-work)
describe previous changes and local tests. Preserve the existing WinUI,
C# Core, Rust service and plugin boundaries, settings, shortcuts, transfer
defaults, saved jobs, journal formats, IPC v1 and the plugin SDK.

## Remaining work

| Order | Work and lead | Size | Start when | Finish when |
| --- | --- | --- | --- | --- |
| 8 | [Further extractions](#8-choose-the-next-extraction-from-evidence) · Feature owner | As needed | After reviewing the first results | Each chosen change removes a demonstrated maintenance cost |

Start the [field checks](#field-and-release-checks) early because they need
dedicated equipment. Record unavailable devices as open results and
continue unrelated test or presentation work.

## Baseline

These measurements come from a local review of `main` at `3dc73f1`.
Priority reflects the impact of an error and the difficulty of detecting it.
The eight commits in this checkout give little history for estimating defect
frequency. Earlier runtime results are in [Validation](../VALIDATION.md).

| Observation | What to track |
| --- | --- |
| [Window analyzer](../../tools/WindowArchitecture/Program.cs) found **15,305** handwritten Release lines in 66 `MainWindow` declarations. The [ceiling](../../tools/WindowArchitecture/limits.json) was 15,325. | Count all partial declarations together. Record the new owner and lower the ceiling after a real extraction. Keep Debug smoke code out of Release. |
| **42** allowed `async void` handlers, including **22** in `SyncDialog`. **11** methods exceed 150 lines and none exceed 250 in App/Core. | These are syntax findings. Review error handling and lifetimes before changing a handler. Keep the existing hard limits. |
| The analyzer detects **18** Core source-reading test methods. Four `*SourceShapeTests.cs` files declare **111** facts or theories. **13 of 58** Node test files reference `UiSmokeDriver*.cs`. | These are different, potentially overlapping counts. Record which behavior each source assertion protects and which executable test replaces it. |
| IPC v1 declares **112** domain methods and **11** emitted events. The previous schema checker printed **7** because it counted only its required subset. | Distinguish the declared set, required subset and cases exercised across the pipe. A matching method count alone says little about error handling. |
| Three Rust functions span **799**, **846** and **967** lines, including comments and blank lines. | Track which decisions can run without a filesystem, worker thread or pipe. Avoid a blanket line limit across Rust files containing embedded tests. |

Reproduce the window numbers with `npm run check:window-architecture` and
`dotnet run --no-build --project tools/WindowArchitecture -- --report` from
the repository root. The normal run prints the 150-line warnings. The JSON
report lists the exceptions and Core test count. A rise above the Core
threshold produces a warning. Review helpers, App and JavaScript separately.

## 1. Correct the service contract

[Events](../../ipc/schema/v1/events.json) now point `update-chunk` at
[session/jobs.rs](../../crates/simplefile-service/src/session/jobs.rs).
[Types](../../ipc/schema/v1/types.json) identify the listing implementation
and document the existing `uncertain` failure kind. Generated bindings and
wire formats are unchanged.

[The schema checker](../../scripts/check-ipc-schema.mjs) validates every
declared event and type source, including each element in an array. The
[schema tests](../../scripts/tests/ipc-schema-notes.test.mjs) cover a missing
file, a missing required event and a valid additional event. Keep the
required list independent of the declarations. See
[request scheduling](ARCHITECTURE.md#how-the-service-runs-a-request) for
the eight default transfer permits and the lanes for settings and file
operations. [Adding a method](ARCHITECTURE.md#adding-a-method) describes
the counts derived from `commands.json`.

## 2. Prove transfer outcomes before moving code

[Service tests](../../crates/simplefile-service/src/session/jobs/receipt_goldens.rs)
compare serialized frames with the [shared sequences](../../ipc/schema/v1/goldens/transfer-receipts.sequences.json).
[TransferReceiptIpcTests](../../src-winui/SimpleFile.Tests/TransferReceiptIpcTests.cs)
replays them through the named pipe client. Only per-run identifiers change.
Small test thresholds force chunking while production limits stay the same.

| Case | Required result |
| --- | --- |
| Inline and streamed success | Receipts arrive in the same order. A matching destination alone grants no Undo rights. |
| Cancelled partial merge | Confirmed additions remain individually undoable. The root may remain pending. |
| Retained partial | Retry uses the exact destination selected by Keep Both. The checkpoint retains its record ID and generation. |
| Uncertain cancellation, inline and streamed | Acknowledged results survive. The ambiguous write requires review. |
| Damaged or unrelated events | Ignore other operations. Reject a duplicate offset, missing tail, wrong operation in a required chunk or invalid checkpoint path. |

The [crash-point test](../../crates/sumafile-transfer/tests/crash_point_coverage.rs)
now discovers production Rust files recursively under `sumafile-transfer/src`
and the service's `progress` module, plus four shared filesystem helpers.
The nested-module regression test catches an unmarked `fs::copy` or
`fs::rename` and accepts a marked rename. The expanded scan found a missing
marker before creating a retry destination's parent. Keep exceptions
documented at each call.

Run `cargo test --locked -p sumafile-transfer --test crash_point_coverage`
and the recovery checks below. A source scan recognizes particular calls.
It cannot establish that a real interruption is safe.

## 3. Make tests observe behavior

- [The Rust test runner](../../scripts/test-rust.mjs) gives each
  `npm run check:rust` run a temporary settings database and thumbnail
  cache. This keeps the developer's media settings out of the tests.
- [Windows Search](../../src-winui/SimpleFile.Tests/LiveWindowsSearchTests.cs)
  reports four explicit integration skips when the index is unavailable
  or out of scope. A live run must find known files in a disposable folder.
  See [test setup](../CONTRIBUTING.md#live-windows-search) for the strict
  `npm run check:windows-search` command.
- [Late decoration tests](../../src-winui/SimpleFile.Tests/ExplorerWorkspaceTests.cs)
  complete the older request last and wait for its processing with a deadline.
  They verify the displayed folder, badges and content version, including
  an old callback dispatched before cancellation.
- [Normal smoke](../../scripts/smoke-winui-ui.ps1) and
  [transfer validation](../../scripts/transfer-validation/platform.mjs)
  check fresh reports by mode and requested workloads. The
  [runner tests](../../scripts/tests/transfer-validation.test.mjs) reject
  stale reports, missing layout transitions, incorrect paging counts,
  wrong plugin modes and hidden failures.
- The [gesture tests](../../src-winui/SimpleFile.Tests/PaneGestureSourceShapeTests.cs)
  retain tab and sidebar wiring checks. The Debug app verifies the primary
  breadcrumb's target and, with `-PointerInput`, the actual drop and its
  contents. The links scenario tests each displayed link field separately.

In a disposable build, removing breadcrumb drop wiring and ignoring link
text each failed the corresponding scenario. Renaming both private methods
and updating their callers passed the gesture and link tests and a
10,000-file smoke run. Repeat those controls before replacing further
source assertions. Keep structural checks for packaging, generated files,
dependencies and wiring without runtime coverage.

## 4. Simplify the window and sync dialog

**Sync.** [SyncReviewPager](../../src-winui/SimpleFile.Core/Sync/SyncReviewPager.cs)
owns one current request. A fresh page can appear while a cancelled read
finishes. Saving, handing the plan to the runner and disposal all wait for
the last reader to release the preview database. [Controlled tests](../../src-winui/SimpleFile.Tests/SyncReviewPagerTests.cs)
finish an older read after a newer success, with both late results and late
errors. They also exercise cancellation, repeated close, failed-page recovery,
a short final page and repeated Enter. The
[desktop review](../../src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Sync.cs)
checks actual selection, group changes, button state and an edited source.

All 22 asynchronous handlers in `SyncDialog` use `UiActionRunner`. Dialog
work still owns inline errors and control recovery. Primary and secondary
actions cancel automatic dismissal before awaiting and close explicitly.
[Review decisions](../../src-winui/SimpleFile.Core/Sync/SyncReview.cs)
check the displayed row, summary and current file stamps. A stale decision
requires a fresh comparison. Execution retains its own validation.

**Window.** [BreadcrumbPresenter](../../src-winui/SimpleFile.App/BreadcrumbPresenter.cs)
owns both trails and one picker. The [desktop tests](../../src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Windows.cs)
exercise reuse, tab creation, switching panes and closing the window. They
replay an earlier selection after another visit to the same folder. Use
`-PointerInput` to check the actual drop. Core still builds and fits the trail.

[SettingsWindowHost](../../src-winui/SimpleFile.App/SettingsWindowHost.cs)
owns the editor. A failed plugin menu lookup previously escaped cleanup
before loading began. [The Help scenario](../../src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.Help.cs)
now opens Settings twice, closes it, forces that failure and reopens the
editor. Plugin smoke [saves across a service restart](../../src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs)
and verifies both the current workspace and the stored value. These tests
replace assertions about private fields and cleanup call counts.

The [architecture gate](../../tools/WindowArchitecture/limits.json) now
allows 14,865 handwritten Release lines in `MainWindow` across 67 declarations,
down 423 lines from baseline. The [window responsibilities](ARCHITECTURE.md)
now identify separate owners for list presentation, Open with and transfer
dialogs. The allowance for unguarded handlers fell from
42 to 20, including 22 to zero in Sync. Review the other dialogs separately.
Keep [tab-strip rendering](../../src-winui/SimpleFile.App/MainWindow.Chrome.cs)
with the window for now. Keyboard focus, pointer capture, context menus and
detaching a tab share window commands. Preserve the reused tab's updated
caption, menu and drop address when testing a later extraction.

## 5. Give the queue one admission rule

[TransferAdmission](../../src-winui/SimpleFile.Core/TransferAdmission.cs)
checks pause, unresolved drives, path overlap, busy drives and capacity in
that order. An unnamed busy drive blocks work even when the row shows the
generic wait message. [PumpQueue](../../src-winui/SimpleFile.Core/TransferManagerViewModel.cs)
owns slot counts, mutation and reentrant completions. It recalculates
eligibility after each start. A paused running job retains path protection
and its service permit while making its active slot and drives available.

The [shared limits](../../ipc/fixtures/transfer-limits.json) link
[queue behavior](../../src-winui/SimpleFile.Tests/TransferDriveQueueTests.cs)
to [scheduler behavior](../../crates/simplefile-service/src/scheduler.rs).
The default is four active transfers. Eight running or paused jobs fill the
service. A ninth waits for a permit. Tests also exercise lookup timeout,
cancellation, restart, independent work bypassing a blocked job and
synchronous completion during a notification. `TransferCoordinator` still
owns the pass and `TransferRunReceipt` still records results.

## 6. Split Rust transfer decisions from file operations

The [copy stages](TRANSFER_ENGINE.md) and their I/O order are unchanged.
The following decisions live in the Rust service. The leaf crate
`sumafile-transfer` remains independent of the service and Core.

| Decision | Testable rule |
| --- | --- |
| [Stopped batches](../../crates/simplefile-service/src/progress/stopped.rs) | Cancellation settles actual failures. A drive stop leaves ordinary failures pending and lists planning refusals last. Both respect conflicts, uncertain writes, partially committed roots and input order. |
| [Directory scans](../../crates/simplefile-service/src/progress/parallel/traversal.rs) | A saved subtree needs evidence from its parent. A differently spelled name still needs a filesystem check. Exact replay forbids merging at every depth. |
| [Worker retries](../../crates/simplefile-service/src/progress/parallel/retries.rs) | Retryable failures need a remaining attempt and a live pass. Deferred work yields to fresh files until the scan ends or retries fill the backlog. |
| [Progress snapshots](../../crates/simplefile-service/src/progress/parallel/snapshots.rs) | A deferred file carries its bytes across rounds. Lane demand is sampled before completions and throughput afterwards. |

The caller emits terminal progress. The scanner retains enumeration, creation,
recovery and metadata restoration. The coordinator owns the bounded queues,
workers, channel shutdown and receipt publication. Preserve the
[receipt sequences](#2-prove-transfer-outcomes-before-moving-code) and
[paired measurements](#measuring-regressions) when revising these rules.

## 7. Give each release check one owner

[The build script](../../scripts/build-winui-release.ps1) owns startup,
packaged file operations and MSI extraction and launch. Both release
workflows used to repeat the same file operations on `dist/winui/payload`.
[The manual build](../../.github/workflows/release-build.yml) now passes
`-SkipSmoke` when `run_smoke` is false. The installer and upgrade tests
depend only on `full_installer_smoke`. See the [switch combinations](../../.github/RELEASE.md#manual-release-build).

[Publishing](../../.github/workflows/release.yml) requires both quality
checks and the release transfer profile before building. The basic group,
updater verification and installer tests are mandatory. [CI](CI_MAINTENANCE.md#ci)
owns full `check:winui` coverage. The release transfer profile exercises
the transfer and IPC subset and WinUI with and without plugins.

[Workflow tests](../../scripts/tests/workflow-policy.test.mjs) exercise the
PowerShell arguments and basic checks for all four manual choices and reject
duplicate calls and skipped release checks. When changing the steps, compare
the manual builds with `npm run check:packages` before publishing.

## 8. Choose the next extraction from evidence

At each milestone, use recent fixes, time spent updating unrelated tests
and repeated failures to choose at most one follow-up per affected area.
The [long-method review](QUALIFICATION_0.8.4.md#architecture-review)
lists the existing risks and tests for all 11 warnings.

| Trigger | Next change | Proof |
| --- | --- | --- |
| Workflow changes repeatedly touch planning and execution together | Review path and collision decisions in `WorkflowPlan` | Invalid input writes nothing. Partial success gives Undo only for owned items. |
| Index scan or preview lifetime changes | Separate publishing a completed `FileNameCatalog` scan from traversal, or isolate Quick Look session cleanup | Cancellation retains the prior index. Rapid selection cannot publish stale previews or leak handles. |
| Plugin approval or settings migration changes | Separate one decision in [PluginManager](../../src-winui/SimpleFile.PluginHost/PluginManager.cs) from discovery and activation | Changed plugins require the correct consent. A failed migration preserves legacy data. Test unload and reload with the fixture plugin. |

Defer new projects, abstraction layers and storage migrations until a
specific change needs them. Keep dependency updates separate from behavior
changes so each can be reverted independently.

### 8A. Unpack folders

The public beta history starts at `67258eb`. Two changes in the original
repository explain why unpacking warranted work. The [first review](https://github.com/conniecombs/SumaFile-Legacy/commit/49e94c264655ed6f38f40156b1fe22cda6ffe800)
changed the common-parent check alongside move and rollback rules. The
[follow-up](https://github.com/conniecombs/SumaFile-Legacy/commit/87406e464b887256373900a195d20c78fc6d61bd)
changed the collision prompt alongside recovery after a lost reply.
The same pattern did not recur in `WorkflowPlan` and `WorkflowRun`.

[UnpackFoldersAsync](../../src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceFileOpsController.cs)
captures the selected paths before it waits for directory listings.
`PlanUnpackAsync` reads the names and asks once if they conflict.
[UnpackPlanner](../../src-winui/SimpleFile.Core/UnpackPlanner.cs) still chooses
the destinations. Only an accepted plan reaches `ExecuteUnpackAsync`.
The single-folder archive path stays separate.

[Regression tests](../../src-winui/SimpleFile.Tests/UnpackFoldersTests.cs)
change the selection during the question and before Redo. They also check
cancellation, partial moves and a folder recreated by the user. Undo
records what moved and restores missing folders. Redo cleans up only the
folders that the successful Undo created and that are now empty.

## Verification and rollback

Follow [the contributor setup](../CONTRIBUTING.md#checks) for pinned tools,
the service and fixture plugins. Use the relevant checks during development,
then run the existing pull request checks. These focused checks add evidence
for the affected behavior.

| Change | Evidence to attach |
| --- | --- |
| Schema or tooling | `npm run check` includes `check:ipc-generated` and `check:ipc-schema`. Also run `npm run test:maintenance`. Show the negative fixture failing for the expected reason. |
| App or Core | `npm run check:winui` and [desktop smoke](WINUI_RUNTIME_VERIFICATION.md) in both plugin modes. Run `npm run check:winui-startup-budget -- --expect-plugins` before the second run replaces the report. Use `-PointerInput` on an idle test desktop for gestures. |
| Transfer, queue or IPC | `npm run check:rust`, `npm run check:winui`, `npm run validate:recovery` and `npm run validate:transfers -- --modules ipc,ui`. Run affected storage cases separately. |
| Release tooling | `npm run check:release`, maintenance tests, `npm run check:packages` on built packages and the affected installer checks from the [runbook](../../.github/RELEASE.md#manual-release-checks). |

For file operations, use disposable profiles and independent before/after
manifests. Compare contents, supported metadata, originals, replacements,
backups, kept files, pending paths, retries and Undo with the
[22 integrity rules](../INTEGRITY_RULES.md). Reopen interrupted work twice.
For persistence changes, exercise both reading directions with the prior
beta on separate snapshots, including damaged records and review-only jobs.

**Stop and isolate** any unexplained write, data loss, expanded retry,
unsafe Undo, stale UI action or reproducible regression. Preserve the
fixture, journal and reports. If the baseline also fails, fix it separately
with a regression test. Otherwise revert the smallest affected extraction
and rerun the same case. Retain independent tests. Never replay an ambiguous
move or sync to make a test pass.

## Measuring regressions

Compare each workload separately. For a change to the engine, calibrate
the baseline and use at least seven alternating verified pairs. Investigate
warnings, medians outside the baseline range or six slower pairs out of
seven. Repeat on a quiet machine. Conflicting measurements stay open.

Use the [original measurement protocol](archive/TECHNICAL_DEBT_0.8.4.md#measuring-regressions)
and the [transfer runner](TRANSFER_VALIDATION.md). Keep physical storage,
RAM-backed tests and real-provider results separate.

- Compare with the immediate predecessor and repeat against the series
  baseline at milestones. For replacement-heavy merges, measure journal
  and flush latency on physical NTFS both idle and under matched load.
  Preserve durability checks while investigating stalls.
- For row reuse, compare Details and List over 1,000 switches with 100
  timed returns between 100,000-entry folders. Match foreground returns
  and idle rendering rates. Use the [folder report](WINUI_RUNTIME_VERIFICATION.md#compare-folder-performance-runs)
  to compare visible names, p95 layout, allocations, retained controls,
  handles and process memory. Never recycle a control still attached to
  an earlier row.

## Field and release checks

- **Before 0.9 compatibility sign-off**, follow the
  [nested mount procedure](TRANSFER_VALIDATION.md#nested-mount-field-check)
  with disposable SMB and rclone storage. Test both directions, late
  cancellation, a lost final reply, independent provider verification and
  two restarts. Repeat on physical and removable media. Check keyboard,
  Narrator, high contrast and mixed scaling on Windows 10 and 11.
- **Before the 1.0 release candidate is accepted**, verify the signed
  in-app update from the previous beta, MSI repair, portable replacement,
  uninstall and rollback with a backed-up profile and plugins. Repeat
  interruption and recovery checks on installed builds. Keep extraction,
  installation and provider results separate in [Validation](../VALIDATION.md#remaining-validation).

## Keeping the plan current

For each further UI test migration, repeat a private rename in a disposable
checkout. The goal is zero unrelated test edits. Break the covered behavior
in the same checkout and confirm the replacement test fails. If either
check fails, improve that test before migrating the next group.

For each pull request record the owner, one responsibility changed, before
and after counts, replacement test and failure it catches, runtime results,
skips, and how to revert. Link the relevant test or report when closing a
row. At the end of each beta compare the baseline with the current analyzer
report, remaining source assertions, skipped environments and repeated CI
failures. Reprioritize unresolved work against the [roadmap](../ROADMAP.md).

Keep design ownership in [Architecture](ARCHITECTURE.md), file guarantees
in [Integrity rules](../INTEGRITY_RULES.md), command coverage in
[Parity](PARITY_GATE.md) and measurements in [Validation](../VALIDATION.md).
A new command or option should identify its owner, default, cancellation
behavior and test. Require an integration case when it interacts with saved
state, transfer policy or plugins.

## 0.8.5 Public Beta

This release makes common problems easier to diagnose and tests what
happens when a folder, setting or service changes. Transfer defaults,
metadata formats, plugin contracts and recovery decisions stay in place.

| Area | What changed | Evidence |
| --- | --- | --- |
| Startup and recovery | Separate service failures from workspace failures. Offer repair or restart steps and shareable technical details. Keep automatic reconnect and transfer recovery intact. | [Startup tests](../../src-winui/SimpleFile.Tests/StartupFailureTests.cs) and [reconnect tests](../../src-winui/SimpleFile.Tests/WorkspaceConnectionTests.cs) |
| Settings | Search takes keyboard users to a working control. Users can clear an empty search. Narrow button rows wrap. | [Desktop checks](WINUI_RUNTIME_VERIFICATION.md) |
| Navigation | Distinguish loading, an empty result, filtering and the Recycle Bin. Reproduce a late folder read without a fixed sleep. | [Pane messages](../../src-winui/SimpleFile.Tests/EmptyPaneStateTests.cs) and [navigation](../../src-winui/SimpleFile.Tests/WorkspaceNavigationTests.cs) |
| Detail columns | Share the media read limit across windows, test cancellation and isolate late responses. Remove unused viewport ranges and look up the affected pane directly. | [Column tests](../../src-winui/SimpleFile.Tests/LazyColumnWorkspaceTests.cs) |
| Recovery tests | Check stale split parts and corrupt contents separately. Verify that a busy remote session waits between disconnects and that cancellation stops retries. | [Split files](../../src-winui/SimpleFile.Tests/FilePartsTests.cs) and [remote sessions](../../src-winui/SimpleFile.Tests/Remote/RemoteManagerViewModelTests.cs) |
| Transfer benchmarks | Reject blank or unknown standalone workload names before creating files. Check all requested cases with flushing both on and off. | [Standalone benchmark](TRANSFER_BENCHMARKS.md#run-the-rust-benchmark-directly) and [case selection tests](../../crates/simplefile-service/src/progress/bench.rs) |
| Documentation | Give the [walkthrough](../TRANSFER_GUIDE.md), [settings reference](../TRANSFER_TUNING.md), [engine notes](TRANSFER_ENGINE.md) and [benchmark instructions](TRANSFER_BENCHMARKS.md) separate audiences. | Check local links and screenshots, numeric limits and real option names. |
| Releases | Check package names, profile identity, tag links and feature IDs. Share the media and Open With generators’ output handling. | [Release tests](../../scripts/tests/release-version.test.mjs), [parity checks](../../scripts/tests/winui-parity.test.mjs) and [generated files](../../scripts/tests/generated-output.test.mjs) |

Use the [validation record](../VALIDATION.md) for measured results and
the [release checklist](../../.github/RELEASE.md#manual-release-checks)
for checks that require a real installation or storage provider.

## Previous work

- The [implementation record through 0.8.4](archive/TECHNICAL_DEBT_0.8.4.md)
  includes the 0.8.2 reference, original work packages, stop conditions
  and the Windows runbook.
- The [0.8.4 qualification record](QUALIFICATION_0.8.4.md) includes the
  desktop and transfer timings, file ownership review and merge warnings.
- The [roadmap](../ROADMAP.md) summarizes the path to 1.0.
