# SumaFile engineering plan

**Priorities 1–3 are implemented locally.** The checks now distinguish
files a transfer owns from matching files it found, and catch more errors
before they affect Retry or Undo. See the [test results and open timing warning](../VALIDATION.md#service-contract-transfer-receipts-and-test-reliability).
The next proposed change is the
[sync dialog paging pilot](#4-simplify-the-window-and-sync-dialog).

| Completed work | What a maintainer can verify |
| --- | --- |
| [1. Service contract](#1-correct-the-service-contract) | Broken Rust source references fail the schema check. The summary distinguishes all 11 declared events from the seven required by the checker. |
| [2. Transfer outcomes](#2-prove-transfer-outcomes-before-moving-code) | Rust and C# consume the same six message sequences. A new module with an unmarked rename fails the crash check. |
| [3. Test reliability](#3-make-tests-observe-behavior) | Live search skips are visible. Late decoration tests wait for completion. WinUI checks the results of each run and exercises breadcrumb drops and link refresh. |

The [0.8.5 record](#085-public-beta) and [earlier work](#previous-work)
describe previous changes and local tests. Preserve the existing WinUI,
C# Core, Rust service and plugin boundaries, settings, shortcuts, transfer
defaults, saved jobs, journal formats, IPC v1 and the plugin SDK.

## Remaining work

The suggested order assumes one maintainer. The lead column identifies the
area responsible for review. Small items fit one focused pull request. Medium
items need separate test and implementation reviews. Large items are a series
of independently reversible changes.

| Order | Work and lead | Size | Start when | Finish when |
| --- | --- | --- | --- | --- |
| 4 | [Sync and window ownership](#4-simplify-the-window-and-sync-dialog) · WinUI | Large | After the relevant behavior tests | Six paging handlers reviewed, breadcrumb lifetime owned outside the window, limits tightened |
| 5 | [Queue decisions](#5-give-the-queue-one-admission-rule) · C# Core | Medium | After 2 and queue tests | One rule explains both admission and waiting, including paused work |
| 6 | [Transfer internals](#6-split-rust-transfer-decisions-from-file-operations) · Rust service | Large | After 2, with a measured baseline | Outcome and scheduling decisions can be tested independently with identical file results |
| 7 | [Release automation](#7-give-each-release-check-one-owner) · Build maintainer | Medium | Document now, change automation separately | Each build mode runs exactly its intended checks once |
| 8 | [Further extractions](#8-choose-the-next-extraction-from-evidence) · Feature owner | As needed | After reviewing the first results | Each chosen change removes a demonstrated maintenance cost |

Start the [field checks](#field-and-release-checks) early because they need
dedicated equipment. Record unavailable devices as open results and
continue unrelated test or presentation work. Start with the sync
paging pilot before attempting the larger extractions.

## Baseline

These measurements come from a local review of `main` at `3dc73f1`.
Priority reflects the impact of an error and the difficulty of detecting it.
The eight commits in this checkout give little history for estimating defect
frequency. Earlier runtime results are in [Validation](../VALIDATION.md).

| Observation | What to track |
| --- | --- |
| [Window analyzer](../../tools/WindowArchitecture/Program.cs) found **15,305** handwritten Release lines in 66 `MainWindow` declarations. The [ceiling](../../tools/WindowArchitecture/limits.json) is 15,325. | Count all partial declarations together. Record the new owner and lower the ceiling after a real extraction. Keep Debug smoke code out of Release. |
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
- [Windows Search](../../src-winui/SimpleFile.Tests/WindowsSearchServiceTests.cs)
  reports four explicit integration skips when the index is unavailable
  or out of scope. A live run must find known files in a disposable folder.
  See [test setup](../CONTRIBUTING.md#checks) for `SUMAFILE_TEST_INDEXED_ROOT`.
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

**First pilot, six paging handlers.** Start with `OnFilter`, `OnGroup`,
`OnPrevious`, `OnNext`, `OnGo` and `OnPageKey` in
[SyncDialog.Review.cs](../../src-winui/SimpleFile.App/SyncDialog.Review.cs).
`PageAsync` and [WorkAsync](../../src-winui/SimpleFile.App/SyncDialog.xaml.cs)
already handle many errors. Test the event boundary, cleanup and late
completions before adding error handling.

- Hold request A, finish B, then release A. Run once with a late result
  and once with a late error. Only B may change rows, buttons or status.
  Close during paging and verify cancellation and disposal. Press Enter
  twice and check selection, page bounds and the number of actions.
- Keep one owner for paging cancellation and one for dialog work. Use the
  existing [UiActionRunner](../../src-winui/SimpleFile.Core/UiActionRunner.cs)
  for unexpected event errors where appropriate. Preserve inline recovery,
  expected cancellation and exactly one completion of each dialog deferral.
- Remove verified allowances in the same change. Aim to reduce allowances from
  **42 to 36** overall and **22 to 16** in Sync. Document any retained exception
  with its test and reason. Next review decisions, then save and run actions,
  then the other dialogs in groups. Require a fresh comparison when a sync
  decision has gone stale.

**Second pilot, breadcrumbs.** Move rendering and per-pane reuse from
[MainWindow.Chrome.cs](../../src-winui/SimpleFile.App/MainWindow.Chrome.cs)
and flyout lifetime from [MainWindow.FolderBranches.cs](../../src-winui/SimpleFile.App/MainWindow.FolderBranches.cs)
to an App presenter. Give it narrow navigation and drop callbacks.
`BreadcrumbBuilder` and `BreadcrumbLayout` stay in Core. Test switching
panes or navigating while a picker is open, closing the window, opening
another tab and dropping onto a breadcrumb. A late selection must never
navigate a newer visit.

After both pilots, review tab-strip ownership separately. Move Settings
window lifetime out of [FileOperationDialogService](../../src-winui/SimpleFile.App/FileOperationDialogService.cs)
only after testing reopen, failed launch and close. Keep deletion and duplicate
handling outside that change. Lower the `MainWindow` ceiling with each net
extraction, update the architecture guide and record the new count.
Moving methods between partial files does not complete an extraction.

## 5. Give the queue one admission rule

[TransferManagerViewModel](../../src-winui/SimpleFile.Core/TransferManagerViewModel.cs)
repeats pause, drive resolution, overlapping path and busy-drive decisions
in `Ready` and `ShowWait`. Test their current precedence, then return
eligibility and the waiting reason from a single Core decision. Compute it
from current state when needed. Keep queue mutation, UI notifications,
slot accounting and reentrant completions in `PumpQueue` and its caller.

- Exercise an unresolved drive, timeout, overlapping destination, busy
  drive followed by independent work, pause and resume, synchronous
  completion, cancellation and a service restart. Start the first eligible
  job. For blocked jobs, display the reason the rule returned.
- Distinguish the default four active transfers from the service limit of
  eight. A paused running job retains its service slot and path protection.
  Replace the literal Rust declaration check in
  [TransferDriveQueueTests](../../src-winui/SimpleFile.Tests/TransferDriveQueueTests.cs)
  with a shared test fixture checked by Rust scheduler and C# queue tests.
  Reuse `PausedTasksCountAgainstTheLimitOfTheFileService` to prove that a
  ninth job waits and starts when a slot is released.
- Run `TransferDriveWaitTests`, `TransferPauseTests`,
  `TransferManagerViewModelTests` and `SyncTransferHoldTests`. Preserve
  `TransferCoordinator` as the pass owner and `TransferRunReceipt` as the
  record of results. A restart must never widen the requested work.

## 6. Split Rust transfer decisions from file operations

Keep [the current copy stages](TRANSFER_ENGINE.md), ownership receipts and
publication order. `sumafile-transfer` stays independent of the service and
Core. Each step below gets its own before-and-after results.

1. **Classify a stopped batch.** In
   [progress.rs](../../crates/simplefile-service/src/progress.rs),
   `transfer_with_policy_blocking` spans 799 lines. Start at the two
   calculations of settled and pending sources. Write table tests, then
   extract a pure decision with an explicit stop reason. User cancellation
   and a drive stop treat failures differently. Preserve planning refusals,
   conflicts, uncertain writes, partially committed roots, the first error
   and original receipt order. Leave progress emission with the caller.
2. **Separate traversal decisions.** In
   [parallel.rs](../../crates/simplefile-service/src/progress/parallel.rs),
   `copy_selection` spans 846 lines. Isolate one decision about a directory
   collision or a retry subtree at a time. Test a destination created during
   a scan, a changed source and a denied listing. Leave enumeration, directory
   creation and metadata restoration with their current owners.
3. **Isolate worker scheduling.** `copy_files_streaming_with_sink` spans
   967 lines. Build on `enqueue_ready` and `open_lanes`. Separate retry
   eligibility from queue mutation, then progress snapshots from channel
   handling. Use controlled completions to test out-of-order results,
   pressure, pause, worker failure and shutdown. Keep memory bounds,
   progress accounting and the number of concurrent operations unchanged.

Stop after the first step if later changes would only redistribute lines.
Keep disk writes, flushes, verification, backup retention and source removal
in their current order. Evaluate performance tuning in a separate proposal.

## 7. Give each release check one owner

First reconcile the [release runbook](../../.github/RELEASE.md) with
[release.yml](../../.github/workflows/release.yml). The release build waits
for both quality checks and a separate transfer validation workflow. Its
release profile runs filtered .NET tests and WinUI with and without plugins.
Full `check:winui` remains a CI responsibility. Keep the distinction visible
in [CI maintenance](CI_MAINTENANCE.md).

[build-winui-release.ps1](../../scripts/build-winui-release.ps1) runs
startup, packaged file operations and MSI smoke by default. Both release
workflows also call packaged file operations explicitly. In
[release-build.yml](../../.github/workflows/release-build.yml),
`run_smoke=false` only suppresses the extra call.

- Keep the build script responsible for the basic smoke group. Remove
  duplicate invocations after verifying they target the same payload.
  Connect the manual basic smoke switch to `-SkipSmoke` and clarify its
  description. Keep the full installer and upgrade group on its own switch.
- Test all four combinations of the two manual switches in
  [workflow policy tests](../../scripts/tests/workflow-policy.test.mjs).
  The publishing workflow must always retain the basic checks, signature
  verification, transfer validation and installer lifecycle checks.
  Exercise a nonpublishing build and compare the steps and package contents.
  Do not push a release tag to test this change.

## 8. Choose the next extraction from evidence

At each milestone, use recent fixes, time spent updating unrelated tests
and repeated failures to choose at most one follow-up per affected area.
The [long-method review](QUALIFICATION_0.8.4.md#architecture-review)
lists the existing risks and tests for all 11 warnings.

| Trigger | Next change | Proof |
| --- | --- | --- |
| Workflow or unpack changes repeatedly touch planning and execution together | Isolate path and collision decisions in `WorkflowPlan` or `UnpackFoldersAsync` before changing effects | Invalid input writes nothing. Partial success gives Undo only for owned items. |
| Index scan or preview lifetime changes | Separate publishing a completed `FileNameCatalog` scan from traversal, or isolate Quick Look session cleanup | Cancellation retains the prior index. Rapid selection cannot publish stale previews or leak handles. |
| Plugin approval or settings migration changes | Separate one decision in [PluginManager](../../src-winui/SimpleFile.PluginHost/PluginManager.cs) from discovery and activation | Changed plugins require the correct consent. A failed migration preserves legacy data. Test unload and reload with the fixture plugin. |

Defer new projects, abstraction layers and storage migrations until a
specific change needs them. Keep dependency updates separate from behavior
changes so each can be reverted independently.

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
