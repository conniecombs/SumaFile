# SumaFile Public Beta validation

Keep an independent backup when trying the [Public Beta](../README.md#release-notes).

## Local release launcher and updater checks

**27 December 2026 UTC.** Windows x64, RAM-backed NTFS, changes on
`01f3354`. The old `npm run build:winui:release` failed in the default
Windows script shell with a 9,276-character `PATH`. The same command with
offline plugin mode enabled now reaches the 0.8.6 archive check. All three
build aliases also passed a long-path regression test covering switch
forwarding and preservation of an existing candidate.

Both pinned plugin ZIPs and the source checkout remain unavailable. A
separate rehearsal built the app and services from source, reusing 24
hash-checked files from the [earlier rehearsal](#offline-086-rehearsal)
for plugins, marketplace packages and notices. A disposable test key
signed Setup. No installer was run on the host.

- The portable ZIP matched 623 files. Setup and MSI each matched 633.
  Notices covered 384 dependencies. The portable launcher, repair advice,
  search, split, two-way sync, packaged file operations, bundled plugins
  and extracted MSI startup passed in disposable profiles. All 623 files
  matched before and after relocation to a path with spaces and Unicode.
- The [NSIS probe](../scripts/tests/installer-selection.test.mjs) compiled
  the plugin selection logic with empty payload sections and simulated
  registry values. All 184 cases passed, including older records with five
  choices, switch overrides and invalid values. The twelve installed
  historical upgrade cases still require a Windows guest.
- All 34 Release updater tests passed, including the new test-signed Setup
  over loopback. The simulated handoff checked cancellation after a feed
  change, owner loss, launch failure and registration failure. A real
  in-app installation remains untested.
- The Rust workspace passed 2,236 tests with nine opt-in cases ignored.
  Formatting, Clippy and architecture checks passed. Offline maintenance
  passed 586 cases with one POSIX skip and the pinned-source test excluded.
- The targeted .NET run passed 110 cases, including both changed and
  withdrawn update offers over the ordinary service pipe. Two additional
  checks need the pinned plugin source. Run the pipe tests after the
  desktop probe closes. Its writer lock blocked both cleanup probes in
  the first concurrent run.

### Repeated folder switches

With two populated 100,000-file folders, the Debug desktop probe recorded
100 background returns in each view. The first List run terminated with
WinUI `0x80004005` after checkpoint `list-switch-140`. The same build
passed on retry. The cause remains open. The successful runs checked
17,000 visible rows each and created no new row controls in 1,000 switches.

| View | Median return | 95th percentile | 99th percentile |
| --- | ---: | ---: | ---: |
| Details | 19.51 ms | 24.84 ms | 27.54 ms |
| List, retry | 20.70 ms | 31.17 ms | 72.07 ms |

A further List run with [switch diagnostics](development/WINUI_RUNTIME_VERIFICATION.md)
and the rebuilt service passed 1,000 switches and 17,000 row checks
with no new controls. Three of its 100 timed returns were in the foreground.

## Compiled installer and delta checks

**27 December 2026 UTC.** Windows x64, local changes on `450d4b3`,
RAM-backed NTFS. This run reused the [rebuilt packages](#local-package-comparisons)
and the disposable public key for the 0.8.6 rehearsal.

- The [compiled MSI check](development/HISTORICAL_UPGRADES.md#inspect-compiled-msi-features)
  verified upgrade bounds, migration flags, defaults and component ownership.
  All 2,518 file paths across four MSIs matched the administrative images.
  Filtering those paths by feature reproduced all 64 projected inventories
  for each version. All twelve historical Setup and MSI cases passed
  preparation. The verifier refused missing guest results. No guest ran.
- The package check matched 623 portable files, 633 files in each
  installer and notices for 384 dependencies. The Rust release updater
  verified the test-signed Setup over loopback without starting it.
- The maintenance pilot passed 555 cases, including bridge, MSI and
  delta recovery. Its 40 rounds recorded 160 copies of 8 MiB. All 120
  paired staging operations overlapped their copies.
- The Rust workspace passed 2,228 cases with nine opt-in tests ignored.
  Six 7-Zip tests initially lacked their backend. The successful rerun
  used the verified files from the local portable rebuild. Four opt-in
  tests passed separately, covering the updater, 4,097 catalog tickets,
  filtering 250,000 rows and duplicate scanning with and without a cache.
- Formatting, Clippy, source and architecture checks passed. The offline
  maintenance suite passed 583 cases, including eleven workflow tests
  using a local GitHub CLI fixture on Windows. One POSIX test skipped and
  the pinned plugin source check remained excluded.

### Measured file costs

The [offline codec comparison](development/MANAGED_UPDATE_PILOT.md#distribution-file-measurements)
decoded every eligible patch and compared it with the target bytes.
Each baseline had 14 eligible changes, of which 11 saved at least 20%
including entry metadata. The same eligible files occurred in both the
portable and complete installer trees. Three changed executables exceeded
the 8 MiB limit and contributed 51,401,216 raw bytes per comparison.

| From | Portable whole bytes | Portable with patches | All features whole bytes | All features with patches |
| --- | ---: | ---: | ---: | ---: |
| 0.8.0 | 56,929,796 | 55,366,641 | 57,003,427 | 55,440,272 |
| 0.8.2 | 56,928,041 | 55,333,873 | 57,001,672 | 55,407,504 |
| 0.8.5 | 56,927,218 | 55,319,569 | 57,000,849 | 55,393,200 |

Using compiled MSI ownership to select files, the 192 direct comparisons
saved 1.92% to 3.31% over compressed whole replacements. Keep whole-file
delivery as the baseline. None reached the pilot's 5% savings threshold
in this model. Signed bundle overhead and actual network transfer remain
unmeasured for these packages. No shipping update policy changed.

## Indexed search and offline release checks

**27 December 2026 UTC.** Windows x64, local changes on `3125e8c`.
The [live Windows Search check](CONTRIBUTING.md#live-windows-search)
passed all four cases in a temporary indexed folder in a local user
profile. The catalog found both selected files and an outside text file
before the scoped and streamed results, extension filter and literal
filename checks ran. The fixture was removed and indexing settings stayed
unchanged. The command rejected four skips on unindexed storage. Its
report validator also rejected nine inconsistent or incomplete reports.

- All 30 search unit tests passed. The broader .NET run passed 4,621
  cases. Its 50 skipped methods matched 135 passing cases in the separate
  pilot. The live tests ran separately. Checks requiring pinned plugin
  source or a mapped drive stayed outside this run. Counts overlap.
- The desktop, bridge, MSI and delta pilot on clean `3125e8c` passed all
  1,122 cases. On RAM-backed NTFS, 120 rounds recorded 480 copies of
  8 MiB each. Every full, whole-file and delta staging sample overlapped
  its paired copy. These are local test fixtures.
- Source and architecture checks passed. The maintenance suite passed
  570 cases with 12 platform skips and one pinned-source test excluded.
  All 18 offline updater trust probes passed with disposable keys.

### Local package comparisons

The local 0.8.2 build from `0ec0f69` joined earlier source rebuilds of
0.8.0 (`67258eb`) and 0.8.5 (`95d9842`). The target was the
[0.8.6 rehearsal](#offline-086-rehearsal) with installed plugin copies.
All twelve ZIP, Setup and administrative MSI extracts matched their
respective staged application files by path and SHA-256. All three
[portable handoffs](development/HISTORICAL_UPGRADES.md#portable-queue-and-history-handoff)
passed the lease, queue and journal checks through two candidate restarts.

The [inventory comparison](development/MANAGED_UPDATE_PILOT.md#installer-component-comparisons)
covered 64 plugin selections against each predecessor. An independent
calculation matched all 192 comparisons. Reconstructing the portable and
all-component application trees from each baseline plus changed and new
candidate files reproduced all six target inventories exactly.

| Target | Full bytes | Changed and added from 0.8.0 | From 0.8.2 | From 0.8.5 |
| --- | ---: | ---: | ---: | ---: |
| Portable | 315,417,442 | 69,441,583 | 69,437,953 | 69,436,713 |
| Installer with default plugins | 315,417,817 | 69,441,958 | 69,438,328 | 69,437,088 |
| Installer with all plugins | 315,584,412 | 69,608,553 | 69,604,923 | 69,603,683 |

These are uncompressed file bytes. Download size, signed production
updates, the original published packages and pinned plugin archives
remain unverified. The twelve Windows Sandbox upgrade cases still need
an available guest. Extraction did not exercise installation.

## Offline search and desktop checks

**27 December 2026 UTC.** Windows x64, RAM-backed NTFS, with local changes
on top of `837dc49`. The normal .NET test project built with the installed
plugin copies. The loopback SFTP server came from `95d9842` and the SDK 1.2
starter from `5af4362`. Both revisions have the same server source tree.
These fixtures exercise compatibility. The pinned plugin archives and
source checkout remain unverified.

- **Earlier unindexed run.** The running Windows catalog excluded
  the scratch tree. The provider answered scoped, batch, extension and
  random filename queries with zero hits. The [strict search check](CONTRIBUTING.md#live-windows-search)
  rejected four skips. An empty test selection also failed. The
  [indexed rerun](#indexed-search-and-offline-release-checks) later
  confirmed positive matches. SumaFile's own filename
  index passed its separate desktop checks.
- The broader offline .NET run passed 4,621 cases with 54 skips. Of
  those, 50 matched methods from the earlier dedicated pilot and four
  required live Windows Search. The separate transfer and IPC rerun
  passed all 795 cases, including the three previously blocked remote
  cases. The suites overlap.
- All eight remote backend tests passed with the loopback server. The
  desktop SFTP pane downloaded 48 selected files. The two template host
  checks covered unsigned consent and command execution. The five tests
  that require pinned source and the mapped-drive probe stayed outside
  the offline run.
- Desktop checks passed for file watching, memory, sync, Help, queue
  recovery after restart and both Marketplace layouts. All six plugins
  ran alone and survived disabling and re-enabling a peer.
- The default, plugins-disabled and plugins-enabled UI runs exercised
  10,000 and 100,000 files. The first enabled run overlapped an engine
  test and hit the account-wide writer guard. After the Debug harness
  change the conflict returned exit code 3 without creating a profile.
  The [serial rerun](development/WINUI_RUNTIME_VERIFICATION.md) passed
  with session-only passwords and checked 434 controls in 56 dialogs.
- With two populated 100,000-file folders, five warm returns per view
  gave medians of 17.44 ms in Details and 15.44 ms in List. Ten switches
  per view checked 340 visible rows in total with no new controls.
  These are local observations on this machine.

## Offline 0.8.6 rehearsal

**27 December 2026 UTC.** Windows x64 build 26300, RAM-backed NTFS,
disposable profiles and local changes on top of `bc05a30`. This run used
installed plugin copies and the earlier local 0.8.6 notices after checking
the dependency locks, plugin files and dependency manifests. These are
rehearsal artifacts. Their hashes do not identify published downloads.

| Local artifact | SHA-256 |
| --- | --- |
| Portable ZIP | `1fd92bfba8753c3d67e921dafa1601e0033dbc781c508bb65e4096350edcf9e4` |
| Setup | `c5e95deafb8181880efcf0c02a41195fc20605ffecd170adbfb1f5b321f10568` |
| MSI | `c374d394c7d7b29547f554b6d7ed1b23249998f8a8fa3804f65ec3eafa30f72e` |

- The initial managed pilot accepted a changed input folder during
  confirmation. The revised check compares immediate child names even
  when directory timestamps repeat. All 1,122 tests passed on the full
  rerun, including the fixed-revision regression, five changed-path cases,
  the desktop and installer fixtures, and 20 rounds of combined load.
- The broader offline .NET run passed 4,604 tests. Of the 54 skips,
  50 passed in the dedicated pilot and four required a live Windows
  Search index. The transfer and IPC run passed 792 of 795 cases.
  Three remote cases could not start without the SFTP test server.
  Rerunning just the available cases passed all 792. These suites overlap.
- All 173 release core cases passed with seed 4031, 10,000 generated
  operations and three crash sweeps. The 15-minute run completed 16,861
  cycles with 3,976 KiB of retained private memory growth, no handle
  growth and four successful post-load checks. All 50 paired transfer
  trials against `dceb31c` passed file verification. No workload reached
  the throughput warning threshold. The engine sources were identical
  and the pilot ran concurrently, so these timings cover this run only.
- The corrected portable ZIP matched all 623 staged files. Both installers
  matched 633 files including the optional plugin payloads. Relocation,
  split, two-way sync and a missing-service repair prompt passed.
  The [updater checks](development/UPDATER_RELEASE.md#recheck-a-local-package)
  rejected missing and incorrect public keys. The release-mode Rust
  updater verified the test-signed Setup over loopback without running it.
  The portable app restored its window on the secondary display and
  met the startup budget at 396 ms internally and 859 ms from launch.
- Both rebuilt predecessors passed the [portable queue and history
  handoff](development/HISTORICAL_UPGRADES.md#portable-queue-and-history-handoff).
  All twelve installer cases passed preflight. No Sandbox guests ran.

The pinned plugin ZIPs, plugin source and external test tools were
unavailable. The isolated .NET project excluded tests requiring those
inputs and a mapped-drive probe. Original historical packages, installed
upgrades and production signing still need separate evidence.

## Unpack folder here and 0.8.6

**20–21 December 2026 UTC.** Windows x64, [priority 8A](development/TECHNICAL_DEBT.md#8a-unpack-folders)
and the 0.8.6 version changes on top of `ee0cac4`. The runs used disposable
profiles and generated files on RAM-backed NTFS. Test selections overlap.

- [Unpack regressions](../src-winui/SimpleFile.Tests/UnpackFoldersTests.cs)
  reproduced removal of an unrelated empty folder when the selection
  changed during the collision question or before Redo. Another case
  reproduced Redo removing a folder left after a failed move. Tracking
  the original paths alone still removed a folder the user had recreated.
  Tracking the folders created by Undo fixed that case too. All 116
  focused unpack and workflow tests passed, including cancellation
  while answering, partial success, rollback and archive behavior.
- 4,256 .NET tests passed. Four live Windows Search integrations skipped
  in both test locations. The architecture check passed with 10 remaining
  long-method warnings, down from 11. The new unpack methods stayed below
  the warning threshold without a change to the limits.
- All 2,354 default Rust tests passed, along with formatting, Clippy and
  the dependency audit. Node.js passed 459 tests and skipped 12 on
  Windows, including 11 that use a script in place of the GitHub CLI.
  The repository checks, plugin staging, SDK and crate packaging and
  release hashing passed.
- All 173 core transfer cases passed with seed 4031, 10,000 generated
  inputs and three crash sweeps. The transfer and IPC subset passed
  787 tests. All three Sync scale tests passed. After comparing two
  trees of two million files and 300 directories each, the second
  comparison found 2,000,300 unchanged entries.
- All eight opt-in Rust tests ran, including FTPS over loopback,
  duplicate scanning, a 250,000-row filter, the queue and transfer
  benchmarks, paired copies, the validation driver and the signed updater.
  The 15-minute endurance run completed 13,665 cycles with 3,248 KiB
  of retained private memory growth and no growth in handles or threads.
  Four post-load tests passed.
- One Desktop attempt exited during the window-tab check without a
  report. It counted as a failure. The full rerun on the same binary
  passed all 176 observations across 13 scenarios with no dialog
  findings. The reason for the earlier exit remains unknown.
- The 10,000-entry host runs passed 58 observations with plugins and
  54 without. Both exercised the Unpack dialog. Peak UI heartbeat gaps
  of 1,247 ms and 18,200 ms exceeded the 1,000 ms warning threshold.
  After freeing memory, sequential runs covering both 10,000 and
  100,000 entries passed 60 observations with plugins and 56 without.
  The respective peak gaps fell to 880 ms and 764 ms. The plugin run
  met the startup budget at 436 ms. The standard run passed 52
  observations with a peak gap of 798 ms. All three passed the
  Unpack dialog and file checks.
- All 50 transfer pairs against `ee0cac4` passed manifest checks. Median
  paired throughput losses were 9.1% for small files, 5.4% for the large
  file and 7.7% for nested folders. None met the strict regression rule.
  Concurrent tests and builds exhausted most of the Windows commit
  limit. The RAM disk warned of a possible failed write. These timings
  cannot establish a performance change. After freeing memory, all
  source files matched both test checkouts and all three packages
  matched their recorded hashes.
- A local build using a disposable updater key passed startup, packaged
  file operations, MSI extraction and launch, and signed Setup verification.
  All 622 ZIP files and 629 files in each installer matched the payloads.
  Portable split and two-way sync hashes matched. A missing service
  triggered repair instructions. The app and updater both reported 0.8.6.

These tests did not install, upgrade or uninstall the app on the host.
The EFS certificate, virtual disk and SMB share tests need a disposable
Windows environment. The optional mouse injection tests were omitted.
No release was published.

## Release checks and dialog visibility

**20 December 2026 UTC.** Windows x64, local changes on top of `b8f5c55`,
disposable profiles and generated files on RAM-backed NTFS.

- Both [new regression tests](../src-winui/SimpleFile.Tests/DialogVisibilityTests.cs)
  failed with the old observation rule. All 16 visibility tests passed
  with the fix. An 8 ms timer caught the 44-unit opening offset in all
  five Search everywhere runs. Three recorded repeated samples at the
  same time. All five passed. A test build holding the list 44 units
  above the viewport failed. The normal timer remains 250 ms.
- [The four manual combinations](../.github/RELEASE.md#manual-release-build)
  passed with PowerShell recording the actual build arguments and basic
  smoke commands. The tests also check the installer step conditions
  and reject skipped publishing checks or duplicate file operations.
- Two unsigned builds used the manual workflow's PowerShell step. With
  `run_smoke` cleared, none of the three basic checks ran. With it set,
  each ran once. The 622 payload files had identical paths and SHA-256
  hashes in both builds. The outer package hashes differed. Each ZIP
  matched all 622 files and each NSIS and MSI package matched all 629.
- A separate build with a disposable signing key passed the three basic
  checks and the updater's loopback verification of the setup. All three
  packages matched their payloads. Windows UI Automation exercised
  portable Help, filters, search, split and two-way sync. The split and
  sync hashes matched. All 622 packaged files stayed unchanged. A copy
  missing its service displayed repair instructions and closed.
- 4,251 .NET tests passed. Four Windows Search integrations skipped
  because neither disposable location had an available index. All
  2,354 default Rust tests, formatting, Clippy and the audit passed.
  The eight opt-in Rust tests also ran, covering duplicate scans,
  filtering, queue and transfer benchmarks, paired copies, the validation
  driver, loopback FTPS and signed setup verification.
  Node.js passed 459 tests including 32 workflow tests. Windows skipped
  11 tests that use a script in place of the GitHub CLI and one filesystem
  case. Repository checks, plugin staging, release hashing and local
  packaging of the SDK and plugin crates passed.
- All 173 core release validation cases passed with 10,000 generated
  inputs, seed 4031 and three crash sweeps. The separate Sync scale run
  compared two trees with two million files each and confirmed all
  2,000,300 entries were unchanged after saving the matches.
- The 15-minute endurance run completed 14,352 mixed operations.
  Retained private memory grew by 3,391,488 bytes with no increase in
  handles or threads. Four post-load checks passed.
- The [desktop suite](development/WINUI_RUNTIME_VERIFICATION.md) passed
  176 observations across 13 reports, including Index, queue restart and
  loopback SFTP and FTP. No dialog checks failed or reported clipping.
- The release host selection passed all 787 transfer and IPC tests.
  WinUI passed 58 observations with plugins and 54 without them.
  Both runs verified the contents of the 10,000-file copy. With four
  plugins, startup met its budget at 400 ms.
- The separate 10,000 and 100,000-entry runs passed 52 observations in
  standard mode, 60 with plugins and 56 without plugins. The larger
  folder rendered 36, 33 and 36 rows respectively. All three runs had
  zero dialog findings. The plugin run met the startup budget at 367 ms.
- All 50 alternating transfer pairs against `b8f5c55` passed manifest
  verification. With other tests and builds running, the median paired
  throughput loss reached 5.3% for small files and 52.8% for merges.
  After the other jobs finished, nine more pairs per workload measured
  −0.1% and 3.4% respectively. Both fell below the 5% warning threshold.
  The Rust sources and dependencies were unchanged. Individual merge
  times varied widely in both runs, so the repeat cannot establish a
  consistent speed difference.

These local runs used no mouse injection. Installation, upgrade,
uninstallation and the dedicated EFS, VHD and SMB fixtures remain for
disposable Windows runners. No tag or release was created.

## Window, queue and transfer decisions

**20 December 2026 UTC.** Local [priorities 4–6](development/TECHNICAL_DEBT.md#4-simplify-the-window-and-sync-dialog)
on top of `e80ed22`, Windows x64, isolated profiles and generated files on
RAM-backed NTFS. The checks overlap.

- Repository checks, generated bindings, plugin staging and packaging the
  SDK and Rust crates passed. Node.js passed 453 tests and skipped 12 on
  Windows. Eleven use a script in place of the GitHub CLI. The other needs
  filenames that Windows cannot represent.
- The [window check](../tools/WindowArchitecture/limits.json) counted
  15,101 handwritten Release lines across 65 declarations, 20 unguarded
  async handlers and none in Sync. Eleven existing long-method warnings
  remain. The full .NET run passed 4,249 tests. Four live Windows Search
  tests skipped because neither disposable test location could use the index.
- In a disposable copy, renaming private Settings and breadcrumb members
  preserved all 193 focused .NET tests, 32 Node.js tests and both the Desktop
  and Help scenarios. The new failed-launch case reproduced the original
  Settings error before the fix. Changing the shared service capacity to
  seven made both the C# and Rust tests fail. Restoring eight let both pass.
  Making Save depend on the cancelled Settings launch token reproduced a
  lost save after a service restart. The restored build passed the same
  check against both the visible settings and the stored value.
- All 2,354 default Rust tests passed with all features, along with
  formatting, Clippy and the dependency audit. The [recovery suite](development/TRANSFER_VALIDATION.md)
  passed 172 cases with 10,000 generated inputs, seed 4031 and three crash
  sweeps. The crash groups covered 30 process and durability tests, 78
  checkpoint and restart tests and 221 journal and parser tests.
- The resource and endurance checks passed. Over 649 mixed operations
  in 60 seconds, retained private memory grew by 944 KiB with no increase
  in handles or threads. Four post-load checks passed.
- All eight opt-in Rust cases ran separately, including loopback FTPS,
  a 250,000-entry view, the queue and transfer benchmarks, the validation
  driver and the updater with a disposable signing key. The standalone
  transfer benchmark used one run per case with the default file counts.
- Three additional [scale tests](../src-winui/SimpleFile.Tests/SyncScaleTests.cs)
  ran on two trees of two million empty files and 300 folders each.
  The last preview pages loaded in 2.3 and 2.6 ms. The one-sided preview
  required review before deleting the destination's extra file. The
  two-sided comparison proposed no transfers. After saving the matches,
  all 2,000,300 entries were unchanged on the next comparison. The tests
  used size and date and did not hash contents.
- The separate transfer and IPC selection passed all 787 tests. The WinUI
  checks passed 58 observations with plugins and 54 without, including
  the contents of the 10,000-file copy in each mode. After a combined
  backend build, the runner rejected a stale 7-Zip payload before launch.
  Restaging all three bundled plugins resolved it. A separate 56-check run
  with real mouse input moved a file onto a breadcrumb and verified its
  contents, tab selection and drop highlight cleanup.
- Baseline and plugin runs with 10,000 and 100,000 entries each retained
  1,440 rows for the larger folder. They realized 36 and 33 rows
  respectively. With plugins, startup took 393 ms in the 10,000-entry
  run and 398 ms in the larger run. The UI heartbeat gaps were 45 ms
  at p95 in both runs, with maxima of 840 ms and 718 ms. Neither run
  reproduced the previous 1,000 ms warning.
- The [desktop suite](development/WINUI_RUNTIME_VERIFICATION.md) passed
  176 observations across 13 reports, including queue restart and loopback
  SFTP and FTP. The first Index run flagged the location list in Search
  everywhere. Three unchanged reruns passed. A diagnostic build sampling
  every 8 ms reproduced two observations of the same opening frame at the
  same timestamp, 44 units above the viewport. The list moved into view
  as the panel opened. See [the subsequent fix and retest](#release-checks-and-dialog-visibility).
- Startup, packaged operations and administrative MSI extraction passed.
  All 622 portable ZIP files and all 629 files in each of the setup and MSI
  packages matched their payloads. Nothing was installed or published.

### Paired transfer measurements for priority 6

Four release builds of the service test driver ran on the same
RAM-backed NTFS volume. Each step adds one change to its predecessor.
The whole series column compares the completed series directly with
`e80ed22`. The [runner](../scripts/transfer-validation/performance.mjs)
generated files with seed 4031, used automatic concurrency with the
optional flush off and checked source and destination manifests outside
the timed section. Each build had a separate profile and each trial a
fresh metadata database. All 1,789 trials passed manifest checks, including
758 alternating pairs. None met the strict regression threshold.

Calibration shows the range of three original-build session medians,
each from seven trials. Each comparison shows two sessions of seven
alternating pairs. A positive percentage means lower throughput. The
median of paired losses can differ from a comparison of elapsed medians.

| Workload | Calibration (ms) | Stopped batches (%) | Traversal (%) | Workers (%) | Whole series (%) | Final medians (ms) |
| --- | --- | --- | --- | --- | --- | --- |
| 512 empty | 62.6–65.8 | +0.46 / -4.51 | -0.88 / +2.59 | +7.33 / -3.92 | +1.94 / -3.38 | 63.7 / 66.4 |
| 512 × 1 KiB | 67.1–71.5 | -0.48 / -5.31 | -2.57 / +2.59 | -7.43 / -4.71 | -3.98 / +0.89 | 65.9 / 64.8 |
| 512 × 4 KiB | 66.5–69.9 | -1.63 / -8.57 | -2.91 / +10.35 | +1.66 / +7.52 | +9.61 / +1.79 | 69.0 / 60.9 |
| 64 × 64 KiB | 14.0–14.6 | -5.47 / -3.04 | +1.08 / -1.40 | -1.91 / +4.82 | -6.45 / +1.89 | 14.0 / 14.2 |
| 16 × 1 MiB | 9.9–10.8 | -3.34 / +1.10 | -2.90 / +2.46 | +0.47 / +1.75 | +1.34 / +0.11 | 10.5 / 10.5 |
| 3 × 10 MiB | 12.2–12.5 | -1.35 / +2.39 | -4.86 / +1.10 | +1.89 / +2.53 | -0.60 / +2.42 | 12.3 / 11.8 |
| 1 × 80 MiB | 42.4–46.2 | +2.04 / +0.42 | +0.99 / +0.92 | -0.69 / +0.12 | +0.38 / -0.95 | 44.1 / 44.3 |
| 512 nested | 57.5–69.6 | -5.61 / -0.18 | -5.43 / -4.06 | +6.14 / +4.96 | +0.65 / +16.57 | 60.9 / 70.7 |
| 512 mixed | 60.8–70.1 | -2.82 / -3.27 | -2.79 / +2.68 | -6.46 / -4.88 | -4.08 / -3.32 | 64.8 / 64.6 |
| 512 merge | 132.8–138.0 | +2.50 / +2.23 | +5.24 / +1.34 | +0.33 / -3.68 | -4.42 / +5.88 | 135.9 / 131.9 |

The 5% warnings varied between sessions. Some medians exceeded the
calibrated range even on the earlier build. Longer runs on the affected
workloads gave these paired losses over 15 pairs each.

| Change | Empty | 4 KiB | Nested | Merge |
| --- | --- | --- | --- | --- |
| Traversal | — | +1.55% | — | +3.89% |
| Workers | -2.24% | -0.24% | -2.59% | — |
| Whole series | — | +2.78% | +0.26% | +1.00% |

At 10,000 files the traversal step measured -3.07% for 4 KiB files,
-1.00% for nested folders and -3.15% for merges with half the files
already present. Both builds stalled during publication on the last
merge pair. A separate merge run without a competing build measured
-12.21%.

The 10,000-file worker comparison against traversal measured -3.51%
for 4 KiB files and -1.68% for nested folders. For the completed series,
the first 10,000-file runs measured +5.29% for 4 KiB files, -1.00% for
nested folders and -0.83% for merges. A 15-pair repeat of the 4 KiB case
after the builds measured +0.02% with eight slower pairs. Elapsed medians
were 1.135 s before and 1.142 s after. First publication took 10.0 and
9.9 ms respectively.
The warning did not repeat. The spread between sessions leaves small
differences inconclusive. Physical NTFS and provider timings remain open.

## Service contract, transfer receipts and test reliability

**20 December 2026 UTC.** Local [priorities 1–3](development/TECHNICAL_DEBT.md)
on top of `3dc73f1`, Windows x64 build 26300, generated files on RAM-backed
NTFS. Counts overlap. The test builds used separate profiles.

| Check | Result |
| --- | --- |
| Repository and automation | Generated bindings, IPC schema, repository checks and the Rust dependency audit passed. The schema reported 112 domain methods, 11 declared events and seven required events. 453 Node.js tests passed. Windows skipped 11 tests that use a Unix command stub and one filesystem test. |
| Rust | 2,343 tests passed with all features. Six media tests initially failed with the active profile. All six passed with fresh settings and a separate thumbnail cache. The eight opt-in cases also passed separately, including FTPS, signed setup and the transfer test driver. Benchmarks used generated files and reduced workloads. |
| Client | 4,239 .NET tests passed. Four live Windows Search tests reported a skip because the test directory lacked an available index. The separate transfer and IPC selection passed all 786 tests. The architecture check retained the 11 existing long-method warnings. |
| Recovery | 172 cases passed with 10,000 generated inputs, seed 4031 and three crash sweeps. The separate resource and endurance run passed with 813 verified mixed operations in 60 seconds and a post-load recovery check. |
| WinUI | Extended 10,000-file runs passed 57 checks with plugins and 54 without. A separate 55-check pointer run moved a file via its breadcrumb. Baseline and plugin runs with both 10,000 and 100,000 files exercised paging. The latter retained 1,440 rows for the larger folder. |
| Desktop | All 13 reports passed with 174 observations across the default scenarios, Help and loopback FTP. Queue stop and resume produced separate reports. The SFTP server also ran locally. |
| Packages | A disposable key exercised the signed-setup updater test. Startup, packaged file operations and administrative MSI extraction passed. The portable ZIP matched 622 expected files. NSIS and MSI each matched 629. No installation, in-place upgrade or publication was performed. |

**Timing warning.** The plugin run reached ready in 505 ms. Its longest
UI heartbeat gap was 1,028 ms during `ui-polish`. A second run without
the package build, including the larger folder, measured 1,066 ms at the
same stage. The 95th percentiles were 46 and 45 ms. Both maxima exceeded
the 1,000 ms warning threshold. The cause remains open.

## Local 0.8.5 evidence

**18 December 2026.** These runs used the 0.8.5 working tree based on
`0dd72e8` (0.8.4), Windows 11 Pro x64 build 26300, separate profiles
and generated files on RAM-backed NTFS. Counts overlap between suites.

| Check | Result |
| --- | --- |
| Automated tests | 4,234 .NET tests passed twice, including on four logical processors. 2,339 Rust and 446 Node.js tests passed. The main runs skipped eight opt-in Rust tests and 12 platform-specific Node.js tests. |
| Transfers | 173 cases passed with seed 4031, including 10,000 generated inputs and three simulated crash sweeps. The separate IPC run passed 768 tests. |
| Sustained use | 16,648 verified copy and move cycles in 15 minutes. Cancellation, retries, resource limits and recovery after the run passed. |
| Windows app | 57 scenarios passed with plugins and 54 without. Both runs checked all 14 Settings pages, clearing a failed search, transfer checkbox help and the contents of a 10,000-file copy. A separate light theme run passed 55 scenarios. |
| Large folders | Details and List each completed two runs of 1,000 switches between two 100,000-entry folders. All 72,000 visible names matched. The repeat created more row controls, as shown below. |
| Compatibility | Each version wrote seven unfinished jobs. The other version reopened them twice, then the writer read them back. Both refused to replay moves and syncs that required review. |
| Packages | The portable ZIP matched all 622 expected files. Setup and MSI matched 629 each. The portable app passed the split and two-way sync checks. A missing or mismatched file service brought up repair instructions without exposing workspace controls. |

### Large folders

The first 0.8.5 build preceded the final wording and test changes. The
same checks then ran on the final build and a separate copy of 0.8.4.
Each run used an optimized Debug app, a Release service, 100 timed
returns and 1,000 switches. The times measure layout of the first row.

| Version and view | Returns in foreground | Idle frames/s | Median | 95th percentile | New row controls |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0.8.5 Details, first run | 100 | 238.8 | 16.97 ms | 19.79 ms | 0 |
| 0.8.5 Details, final | 0 | 28.3 | 25.48 ms | 50.32 ms | 94 |
| 0.8.4 Details, repeat | 0 | 29.9 | 36.39 ms | 49.82 ms | 44 |
| 0.8.5 List, first run | 100 | 240.2 | 14.66 ms | 16.42 ms | 0 |
| 0.8.5 List, final | 0 | 27.8 | 36.17 ms | 50.25 ms | 248 |
| 0.8.4 List, repeat | 0 | 31.4 | 35.41 ms | 50.48 ms | 83 |

The idle frame rate is a separate sample. It does not measure every
switch. Both versions took about 50 ms at the 95th percentile in the
background. The 0.8.5 run created more row controls in both views.
Both builds exceeded the optional limit of zero new controls when running in the background.
Repeat under matched rendering conditions before attributing the
difference to a particular change.

On the final 0.8.5 build the number of new controls matched the number
of cache misses in each view. At most 54 rows were waiting or available
in any recorded cache sample. The new control count covers allocations
across all 1,000 switches.

### Failure handling and upgrades

A .NET run exposed two timing assumptions. Split file tests
now check stale inputs and changed contents independently. The remote
session tests hold each retry until the requested delay and attempt
count have been checked. The four affected cases each passed eight consecutive runs.

The release-mode filter test checked the result count after 32 changes
in a 250,000-entry list. The duplicate scan found the same 80 groups
in five runs with different cache and delay settings.

A folder filter saved in 0.8.4 opened in 0.8.5. The edited name and
filter expression survived a restart and a return to the older app.

The plugin staging checks and local SDK packaging passed.
The updater accepted the local Setup file over loopback using a
disposable signing key. It checked the signature, hash, size and version.
The test stopped before installation. A signed upgrade and rollback
still need a clean Windows test.

### Transfer timings

All ten standard workloads passed both full runs of the
[paired comparison](development/TRANSFER_VALIDATION.md#interpreting-performance)
against 0.8.4. The runner alternated order across seven pairs and checked
each copy against the original. The 364 measurements include three extra
comparisons of two workloads. The medium files came close to the 5%
warning threshold. Merges varied widely, so both tests were repeated.
Each number gives the median throughput loss across seven pairs.
Positive values mean the candidate was slower.

| Workload | First run | Repeat 1 | Same build | Repeat 2 | Rebuilt harness |
| --- | ---: | ---: | ---: | ---: | ---: |
| 5,000 files of 64 KiB | +4.88% | −0.14% | −2.61% | +2.24% | −3.29% |
| Merge 10,000 files of 1 KiB, replacing half | +1.96% | −10.25% | +3.59% | −11.33% | −23.47% |

Individual merges took up to 10.87 seconds on 0.8.4 and 16.06 seconds
on 0.8.5. Keep the recovery journal writes in place and repeat on
physical storage before claiming a speed change.

<details>
<summary>Local build identifiers and test limits</summary>

The script suite used Node.js 24.24.0. The performance runner used
26.15.1. Builds used Rust 1.100.1 and .NET SDK 10.0.405. The offline Rust
audit used the 24 November advisory snapshot and omitted yanked packages.
Repeat the online checks before publishing. Seven of the eight opt-in Rust
tests ran separately. The FTPS fixture requires pyftpdlib, which was
unavailable. The skipped Node.js tests use a Unix shell or POSIX symlinks.

The standalone Rust benchmark previously reported success for an empty
case list. It now rejects empty and unknown names before creating files.
The corrected run produced 22 measurements across 11 workloads with
flushing on and off. It used reduced input sizes. The paired comparison
uses a separate runner.

The first and last runs each rebuilt 0.8.4 from Git. The two repeats
used the local binary from [0.8.4 qualification](development/QUALIFICATION_0.8.4.md)
and the original 0.8.5 binary. The same-build run used 0.8.5 for both
sides. Those three extra runs used the same measurements, content checks
and thresholds in advisory mode. The last full run used the harness
rebuilt after the standalone case selection fix.

These SHA-256 hashes identify the local test builds only. Recheck the
published files against their own release metadata.

| File | SHA-256 |
| --- | --- |
| 0.8.5 transfer benchmark | `12c2ac737fd5e7eae0d27de81ad05436e9596e123260721e6d6c287fb6f91d95` |
| Rebuilt 0.8.5 benchmark | `5c57d2ea887b2070dbde00f8980089bea5e8b35a4f15cb253b18d7cc30264fdb` |
| Portable ZIP | `87c72e09b7a936a5b6f9138f646770bc028ad784c383fd3987c342d8e379208c` |
| Setup | `b6fa8ba864a087e36bb85606613c839284d7b12dac0abb1ac430ccdc9d032e1a` |
| MSI | `a252e9abdf8648073c450a31ddf87628189eb4d51f9c22d70d8453f5a6f8d019` |

</details>

## Local 0.8.4 evidence

The [0.8.4 qualification record](development/QUALIFICATION_0.8.4.md)
covers the local Windows build, folder refresh, reconnect, search, navigation,
copy and recovery checks. It separates timings on generated local data from
the outstanding installation and physical storage checks. Compare the
results for each workload before drawing a performance conclusion.

The local Windows run passed 4,208 .NET tests and 677 service tests.
Both views completed 1,000 folder switches with no new row controls.
Two loaded sessions warned on merges. Isolated repeats cleared the
warning and a same-build control showed large stalls. Repeat on physical
storage before publishing. Keep the existing journal flushes in place.

## Local 0.8.3 evidence

The local Windows development build compiled in Debug. The expanded .NET
run passed 1,014 cases covering transfers, Undo, file operations, the
operation log and sync plans. Named-pipe tests used a scripted service
with the real C# client. They covered partial and streamed replies,
incorrect operation IDs, invalid paths and missing results. Separate
Rust checks passed all 12 receipt and simulated cloud cases.

The recovery run passed 73 cases across eight modules
with seed 4031 and three simulated crash sweeps. Module counts include
groups of underlying tests and should be reported separately. The Core
checks covered recovery after reopening, legacy jobs, damaged records,
selective retry and Undo. The Rust checks used disposable files, simulated
drive identities and lost replies. Nested folders were tested in both
directions with the mount rule enabled and disabled. These checks do not
establish provider upload completion or behavior on physical media.

In both directions between the 0.8.2 and 0.8.3 Core builds, the reader
opened seven generated jobs twice across queue versions 1–3. The original
writer could still reopen the jobs. These checks used synthetic paths,
including exact targets, chosen folders and review-only jobs. A successful
queue read does not verify installation or an application downgrade.

In isolated copies, suppressing the waiting state, moving the cache
threshold by one byte and allowing an unresolved conflict to replace a
file each caused the relevant regression test to fail. The unmodified
candidate passed those tests. See the [implementation plan](development/TECHNICAL_DEBT.md)
for scope and the [field procedure](development/TRANSFER_VALIDATION.md#nested-mount-field-check)
for the real-provider checks.

## Historical development evidence

The following observations come from earlier development builds in the
original project. The December 15, 2026 report covered separate runs on
Windows 11 Pro with generated files, private profiles, an NTFS RAM disk
and local test servers. The results apply to those builds and fixtures.

| Area | Recorded observations |
| --- | --- |
| Desktop | Light and dark theme runs covered navigation, search, sync, queue recovery, settings and transfers. Local FTP and SFTP tests exercised upload, download, rename and deletion. |
| Large folders | Four trials switched between two 100,000-file folders 4,000 times in total. All 72,000 visible filenames matched. Median time to lay out the first row on return ranged from 18.2 to 21.9 ms. |
| Index and sync | A comparison covered two trees with two million empty files each. The preview blocked an immediate deletion. A repeat after saving the baseline proposed no changes. This workload compared size and time without copying or hashing file contents. |
| Transfer recovery | One run used 100,000 generated inputs and five process crash sweeps. A separate 30-minute run verified 30,140 mixed cycles. Neither simulated a power cut. |
| Packaging | A portable ZIP, extracted Setup and administrative MSI image each matched the 621 files in that build’s payload. Package extraction alone leaves installed upgrades and repairs unverified. |

## Current limitations

The beta targets Windows 10 version 2004 or later and Windows 11 on x64.
Legacy installations require a manual switch. Portable and installed
copies under the same account share profile data. Setup is the only
package that can install updates from inside the app. The updater
signature is separate from Windows code signing. The installers do
not carry an Authenticode signature.

## Remaining validation

- Repeat [desktop checks](development/WINUI_RUNTIME_VERIFICATION.md) on clean Windows
  10 and 11 systems. Check Narrator, keyboard navigation, high contrast,
  mixed display scaling and hardware video decoding.
- Run [transfer validation](development/TRANSFER_VALIDATION.md) on disposable SSD,
  HDD, USB, FAT32, exFAT and SMB or NAS storage. Check long stalls,
  disconnections, power loss and recovery against independent copies.
- Repeat the nested mount check on an actual SMB share and rclone test
  account. Check the provider separately after upload and restart twice.
- Verify FTP, FTPS and SFTP with external test accounts. Check saved
  connections and Windows Credential Manager migration on a test machine.
- Follow the [release runbook](../.github/RELEASE.md) in disposable Windows
  environments. Check clean installs, migration from legacy packages, MSI
  repair, uninstall, profile recovery and a [signed update](development/UPDATER_RELEASE.md)
  between beta builds. Review third-party notices and redistribution terms.

For each run, record the source revision, package hashes, operating system,
storage, test settings, failures and skipped checks. Remove private paths
and credentials before sharing a report.
