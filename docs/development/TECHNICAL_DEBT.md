# SumaFile engineering plan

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

## Remaining work

1. **Protect the original file.** Exercise loss of a final reply, late
   cancellation and repeated recovery on physical storage, a disposable
   SMB share and a nested rclone mount. Check ownership before allowing
   Undo or deleting a source. Verify remote completion independently.
2. **Understand merge stalls.** Repeat the replacement-heavy merge on
   dedicated hardware. Compare per-file journal and flush latency.
   Keep the durability checks in place.
3. **Check the installed experience.** Test the signed update from the
   last beta, rollback with a saved profile, Windows Installer repair,
   portable upgrades, keyboard-only navigation, Narrator and scaling.
4. **Reduce the remaining UI risks.** The 0.8.5 architecture check counted
   15,305 lines in MainWindow against the new [limit](../../tools/WindowArchitecture/limits.json)
   of 15,325. It flagged 11 methods longer than 150 lines and the same 42
   `async void` handlers where it could not identify an error boundary.
   Check these handlers as their features change. Reproduce the failure
   first, then test cancellation, error reporting and file ownership.
5. **Recheck row reuse under load.** Compare foreground returns and idle
   rendering rates in the [folder report](WINUI_RUNTIME_VERIFICATION.md).
   Check visible names, retained controls and process memory together.
   A control still attached to an earlier row must stay out of reuse.

## Measuring regressions

Compare each workload separately. For a change to the engine, calibrate
the baseline and use at least seven alternating verified pairs. Investigate
warnings, medians outside the baseline range or six slower pairs out of
seven. Repeat on a quiet machine. Conflicting measurements stay open.

Use the [original measurement protocol](archive/TECHNICAL_DEBT_0.8.4.md#measuring-regressions)
and the [transfer runner](TRANSFER_VALIDATION.md). Keep physical storage,
RAM-backed tests and real-provider results separate.

## Previous work

- The [implementation record through 0.8.4](archive/TECHNICAL_DEBT_0.8.4.md)
  includes the 0.8.2 reference, original work packages, stop conditions
  and the Windows runbook.
- The [0.8.4 qualification record](QUALIFICATION_0.8.4.md) includes the
  desktop and transfer timings, file ownership review and merge warnings.
- The [roadmap](../ROADMAP.md) summarizes the path to 1.0.
