# SumaFile 0.8.4 Public Beta qualification

**18 December 2026 · local Windows x64 build**

**Status** · Local functional validation passed. Merge timings varied widely. Repeat on physical storage before promotion.

## Scope

The integration base was `ea06bb0768d63f134974e6943b6f952d5a45b1d3`
(0.8.3). The cumulative comparison used
`0ec0f694671e5f333aa3cd81bd50d244a6bea212` (0.8.2). Both earlier builds
came from those local Git revisions. The candidate was the 0.8.4 source
tree before the release commit. Non-comparison runner reports record the
checkout's HEAD, which at test time was 0.8.3. The measured candidate
executable is identified separately below.

The host ran Windows build 26300 on a Ryzen 9 9950X with 32 logical
processors. Test files and per-run metadata were on an NTFS RAM disk.
Each workload used generated inputs. No production share, cloud account,
installed application or original photo collection was a test target.
Local timing does not predict performance on an SSD, HDD, USB device,
SMB share or mounted cloud provider.

## Functional coverage

| Area | Local evidence |
| --- | --- |
| Windows | Optimized Debug WinUI build and Release assembly 0.8.4.0, both with zero warnings and errors. 4,208 .NET tests passed. Both UI smoke modes passed with 10,000 entries and session-only test credentials. |
| Service | 677 Rust library tests passed. Four opt-in driver and benchmark entries were ignored by the ordinary suite. The validation runner exercises its own driver and paired benchmark separately. Formatting and service Clippy with all targets, all features and warnings denied passed. |
| Comprehensive core | All 173 cases passed. Integrity 5, operations 14, regressions 9, faults 5, concurrency 2, randomized 100 batches of 100, policy 34, resources 1 and crash 3. Seed 4031, three sweeps. Crash simulation exercises recovery after process death and loss of unflushed writes. |
| IPC and providers | 768 transfer and IPC tests passed in the filtered run, also included in the .NET total. Remote backend and loopback FTP/SFTP tests passed 94 cases. The explicit FTPS case needs additional Python dependencies and was ignored. No SMB share was created. |
| Saved jobs | The 0.8.3 and 0.8.4 Core assemblies each wrote seven generated jobs. The other reader reopened them twice, followed by the original writer. Both directions preserved selected paths, destination identity and review restrictions for moves and sync. This does not establish an installer downgrade path. |
| Release maintenance | Version resolution selected 0.8.4, a draft and the matching notes. Repository checks passed. Node maintenance tests passed 430 with 12 skipped. |
| Short resource run | Across 45 cycles the last three samples had median private memory 384 KiB higher than the first three. Handle and thread medians were unchanged. The limits are 64 MiB, 32 handles and 8 threads. |
| Endurance | 29,948 verified cycles over 1,800 seconds in one service process, followed by pause, resume and interruption checks. Across 120 samples, the last three medians changed by +6.29 MiB private memory, zero handles and −3 threads relative to the first three. Memory grew through most of the run, peaking at 10.10 MiB. Recheck that trend during a longer soak. |

## File ownership

The call sequence remains in [execute.rs](../../crates/simplefile-service/src/progress/execute.rs).
The caller distinguishes a known failure, cancellation and an
ambiguous result. The journal and recovery checks cover process death.

| Path | Owner while active | Success | Error, cancellation or restart |
| --- | --- | --- | --- |
| Destination and source | The planner chooses the actual name and conflict guard. The first source handle supplies length, identity and the retry version. The attempt takes the source handle. | The attempt rechecks its source before publication. An ordinary copy leaves it alone. | A skip opens no source. A stale identity stops reuse. Only a separately confirmed move can retire a source. |
| Staged write or resume | The stage holds the lease. The writer owns the open file. A checkpointer borrows the evidence during the attempt. | Durable ranges precede checkpoint updates. Whole-file proof and metadata checks precede promotion when required. | End the checkpoint borrow before moving a lease. Keep proven progress according to policy or clean only a known, owned object. No lease means no cleanup authority. Restart validates the journal, identity and prefix again. |
| Direct write | An exclusive writer exposes a new final name. The no-replay flag is set before attempting the write. | Close the writer and confirm the destination identity before completing the lease. | A replaced name is uncertain. Never replay a direct mutation through drive recovery. Leave unknown objects for review. |
| Publish a new file | Promotion owns the guard. An ordinary promotion can keep the handle. A fresh mounted copy closes its writer before the rename. | A receipt records either ownership or reconciliation. A verified match after a lost reply grants no Undo ownership. | Preserve ambiguous names and evidence. Only a fresh copy is eligible for content reconciliation. Do not replay the rename. A known naming failure can keep an eligible completed stage. |
| Replace or swap | Existing guarded promotion and rollback code owns any backup. The caller has no independent right to delete it. | The original replacement and same-volume rename rules still apply. | A lost reply cannot be inferred from matching content. Existing rollback or journal recovery handles the backup and leaves disputed objects alone. |
| Cross-volume move | The destination handle or validated path protects the final name. The source remains under the move caller's control. | Flush under the final name, settle recovery tracking, release handles and finish the journal before allowing source retirement. A confirmed retry needs a protected, flushed destination. | A durability or journal error, uncertain ownership or an unconfirmed move keeps the source. Reusing a destination alone grants no authority to remove it. |

A separate instrumented comparison used a 4 MiB verified file with
64 KiB chunks. Both revisions produced the following logical counts.
These are application operations, independent of hardware write caching.

| Start | Source opens | Source reads | Destination opens | Destination reads | Writes | Flushes | Renames |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Fresh | 1 | 64 | 3 | 9 | 69 | 9 | 1 |
| Resume at 2 MiB | 1 | 32 | 6 | 7 | 35 | 5 | 2 |

The resumed case reads only the suffix from the source. The service tests
also exercise failed cache bypass, short and refused offload replies,
hidden moves, cloud retries, competing writers and repeated recovery.
The crash marker checks retain their existing scope and distance limits.

## Desktop measurements

Each dedicated folder run used two populated 100,000-entry folders, 100
timed returns and 1,000 switches. The workload order was 0.8.3 Details,
0.8.4 Details, 0.8.4 List and 0.8.3 List. The performance harness used
optimized Debug WinUI and the Release service. It measures first display
for each return. The first open is separate. The normal UI smoke runs
below keep the virtualization checks enabled.

| Build and view | First open ms | Return median ms | p95 ms | Worst ms | New row controls | Rows checked | Live search ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0.8.3 Details | 88.49 | 22.19 | 28.25 | 57.79 | 0 | 18,000 | 158.32 |
| 0.8.4 Details | 80.99 | 23.15 | 28.16 | 70.45 | 0 | 18,000 | 86.13 |
| 0.8.3 List | 83.35 | 20.94 | 24.96 | 60.17 | 0 | 18,000 | 104.32 |
| 0.8.4 List | 85.69 | 20.19 | 24.75 | 58.97 | 0 | 18,000 | 84.70 |

The search scenario delivers 50,000 results in batches. Allocation is the
mean managed allocation per return. Pause is the largest recorded GC
pause total for one return. Private memory and handle changes compare
the first and final switch snapshots.

| Build and view | KiB allocated | Pause ms | Private MiB change | Handle change |
| --- | ---: | ---: | ---: | ---: |
| 0.8.3 Details | 688.0 | 30.88 | +8.28 | -22 |
| 0.8.4 Details | 676.9 | 37.07 | +9.92 | -21 |
| 0.8.3 List | 680.8 | 32.65 | +10.19 | -32 |
| 0.8.4 List | 683.6 | 29.90 | +6.61 | -30 |

### UI smoke and startup

The plugin run exercised service replacement with existing FTP/SFTP
and Git backends and checked that the new service re-established the
watch without another navigation. Each run verified the bulk copy
against 10,000 generated files. The heartbeat limits are 120 ms at p95
and 1,000 ms maximum. The startup budget is 8,000 ms to ready.

| Build and mode | Ready ms | Heartbeat p95 ms | Worst gap ms | Copy ms | First publication ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0.8.4 plugins | 625.9 | 48.2 | 972.4 | 2876.8 | 29.9 |
| 0.8.4 disabled | 436.2 | 44.8 | 1034.6 | 2451.3 | 27.5 |
| 0.8.3 disabled | 430.3 | 45.0 | 632.9 | 2394.2 | 23.5 |
| 0.8.4 disabled repeat | 407.4 | 45.2 | 814.4 | 2557.3 | 28.1 |

All four runs kept startup within budget. The first plugin-free 0.8.4
run exceeded the maximum heartbeat gap by 34.6 ms. That warning did
not recur on the second attempt, although its worst gap still exceeded
the 0.8.3 result. Recheck with the desktop otherwise idle. Do not infer
a speed improvement from one set of observations.

The 0.8.4 p95 return times stayed within the respective 0.8.3 values.
Details had a slower worst return. Neither view created additional row
controls over 1,000 switches. Each view checked 18,000 rows. Startup
and folder experiments used disposable profiles. For the initial 0.8.3
folder runs, ancillary plugin binaries came from the 0.8.4 build. The
host and service came from 0.8.3. The separate plugin-free repeats
verified fresh staging for each build before launch.

## Transfer timings

The comprehensive profile used seven trials per workload in each of
three baseline-only sessions on 0.8.3. Two further sessions alternated
0.8.4 and 0.8.3 in seven pairs per workload, reversing order on alternate
pairs. Seed 4031 and the standard dataset were held constant. A separate
session compared 0.8.4 to 0.8.2 with seed 1849. Every timed copy used
the same paired driver with flush off, a fresh destination and database,
and a manifest check outside the clock. Merge seeded half the files with
older content. These measurements do not exercise an actual provider
offload or a partial resume.

The local harness selected three separately built optimized executables
before invoking the repository's benchmark and regression checks. It
avoided rebuilding between sessions. The 0.8.4 test executable had SHA-256
`bca3fd8427e1c23e1e15d2229b44a547e57e37514ba456fdc387a38ad6830b33`.
Use [the runner and session checker](TRANSFER_VALIDATION.md#comparing-repeated-sessions)
to reproduce the comparison from source after committing.

### Paired throughput

The range gives the fastest and slowest 0.8.3 calibration medians.
Each time column is the median seconds for 0.8.3 → 0.8.4 within that
session. Each loss is the median of the individual paired losses,
`100 × (1 − reference time / candidate time)`. Positive values indicate
slower throughput on 0.8.4. The final column uses the older reference
and second seed. No workload offsets another.

| Dataset | Calibration s | Session 1 s | Loss | Session 2 s | Loss | Loss vs 0.8.2 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| empty | 1.799–1.952 | 1.963 → 1.996 | +4.24% | 1.814 → 1.863 | +3.79% | +1.06% |
| tiny | 1.608–1.979 | 1.750 → 1.844 | +7.48% | 1.804 → 1.850 | +1.03% | +0.82% |
| small | 1.421–2.065 | 1.974 → 2.017 | +4.30% | 1.854 → 1.821 | -1.81% | +0.77% |
| medium | 0.630–1.046 | 0.928 → 0.910 | -3.23% | 0.924 → 0.921 | -0.05% | -4.46% |
| oneMiB | 0.241–0.359 | 0.318 → 0.313 | -1.67% | 0.323 → 0.324 | -0.74% | +3.17% |
| tenMiB | 0.211–0.232 | 0.221 → 0.208 | -6.68% | 0.212 → 0.217 | -0.06% | -0.83% |
| large | 0.693–0.826 | 0.783 → 0.769 | +2.98% | 0.707 → 0.692 | -2.65% | -2.78% |
| nested | 1.062–1.682 | 1.531 → 1.561 | +1.90% | 1.505 → 1.541 | +4.30% | +3.96% |
| mixed | 1.448–2.039 | 1.715 → 1.684 | -1.61% | 1.865 → 1.814 | -3.30% | -2.67% |
| merge | 4.076–4.354 | 4.037 → 6.521 | +42.07% | 4.110 → 11.280 | +63.21% | -5.91% |

The following medians are from the second 0.8.4 session. Times to
first dispatch, progress and publication are in milliseconds. A dash
indicates an unavailable measurement or an empty payload for MiB/s.
CPU is process CPU time. Worker phases can overlap, so their totals
are not wall times.

| Dataset | Files/s | MiB/s | Dispatch ms | Progress ms | Publish ms | CPU s | Peak working set MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| empty | 5,366.42 | — | 10.68 | 210.68 | 11.68 | 4.47 | 21.46 |
| tiny | 5,404.79 | 5.28 | 10.65 | 210.66 | 11.68 | 4.91 | 21.54 |
| small | 5,491.51 | 21.45 | 10.22 | 210.24 | 11.25 | 4.97 | 21.52 |
| medium | 5,430.33 | 339.40 | 8.31 | 208.26 | 9.68 | 2.69 | 18.62 |
| oneMiB | 3,082.01 | 3,082.01 | 6.63 | 206.81 | 8.47 | 1.23 | 19.63 |
| tenMiB | 461.04 | 4,610.42 | 6.66 | 208.11 | 15.94 | 1.14 | 63.22 |
| large | 1.44 | 1,478.71 | 6.52 | 692.12 | 691.95 | 0.62 | 26.68 |
| nested | 6,489.11 | 0.79 | 28.67 | 228.68 | 29.90 | 5.22 | 22.52 |
| mixed | 5,512.83 | 43.11 | 9.71 | 209.81 | 11.13 | 5.38 | 21.56 |
| merge | 886.54 | 0.87 | 165.05 | 365.35 | 166.88 | 11.25 | 23.57 |

| Dataset | Read ms | Write ms | Flush ms | Verify ms | Publish ms | Retire ms | Resumed bytes | Offloaded bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| empty | 0.00 | 0.00 | 0.00 | 0.00 | 6,957.53 | 0.00 | 0 | 0 |
| tiny | 0.00 | 0.00 | 0.00 | 0.00 | 6,347.92 | 0.00 | 0 | 0 |
| small | 0.00 | 0.00 | 0.00 | 0.00 | 6,349.51 | 0.00 | 0 | 0 |
| medium | 0.00 | 0.00 | 0.00 | 0.00 | 3,109.56 | 0.00 | 0 | 0 |
| oneMiB | 0.00 | 0.00 | 0.00 | 0.00 | 181.34 | 0.00 | 0 | 0 |
| tenMiB | 402.87 | 605.21 | 0.00 | 0.00 | 19.99 | 0.00 | 0 | 0 |
| large | 191.88 | 297.34 | 0.00 | 0.00 | 0.16 | 0.00 | 0 | 0 |
| nested | 0.00 | 0.00 | 0.00 | 0.00 | 4,107.29 | 0.00 | 0 | 0 |
| mixed | 0.00 | 0.00 | 0.00 | 0.00 | 6,337.31 | 0.00 | 0 | 0 |
| merge | 0.00 | 0.00 | 0.00 | 0.00 | 68,068.51 | 0.00 | 0 | 0 |

### Interpretation

Calibration and paired runs shared the host with other local checks,
including the endurance and desktop workloads. The automated strict
threshold requires both a median loss of at least 15% and a loss of
at least 15% in six of seven pairs. Neither full session crossed that
threshold. The [review criteria](TECHNICAL_DEBT.md#measuring-regressions)
also flag smaller losses and medians outside the calibration range.
The session checker reported complete metrics on both standard sessions.

- Empty files exceeded the slower calibration median in session one.
  Tiny files crossed the 5% loss threshold once. Both warranted retesting.
- Merge crossed both thresholds for review in both sessions. The
  candidate was slower in four of seven and five of seven pairs.
  Total elapsed time for one merge ranged from about 3.5 to 36.2 seconds
  across both binaries. The first calibration also included an 11.9 s
  baseline merge. Large waits appeared in the publication phase.
- In this dataset 5,000 of 10,000 names already exist. Each replacement
  records durable backup intent before moving the original. The journal
  flush runs inside publication even when payload flushing is off.
  A zero in the flush column does not mean that no durability work ran.
  Buffered small copies also do not populate every read and write phase
  counter. Retain all ownership, verification and durability checks.

### Additional comparisons

The 0.8.2 reference session triggered no throughput warning. Its different
seed and reference cannot clear an issue against 0.8.3. Two additional
extended datasets used seven pairs against 0.8.3 with seed 1849. They
ran separately from the standard sessions.

| Extended workload | Median 0.8.3 s | Median 0.8.4 s | Paired throughput loss |
| --- | ---: | ---: | ---: |
| 25,000 × 64 KiB | 4.127 | 3.877 | -3.83% |
| 5,000 × 1 MiB | 2.109 | 1.998 | +0.72% |

After the desktop, build and endurance jobs ended, the same standard
driver repeated the three flagged datasets with seed 4031. The following
results supplement the original measurements. All checks used fresh
output trees and compared the source and destination after every copy.

| Repeat | Median 0.8.3 s | Median 0.8.4 s | Paired throughput loss | Slower pairs |
| --- | ---: | ---: | ---: | ---: |
| empty | 1.060 | 1.075 | +2.78% | 4/7 |
| tiny | 1.132 | 1.174 | +4.64% | 4/7 |
| merge | 2.664 | 2.590 | -3.74% | 3/7 |
| Merge, reversed starting order | 2.754 | 2.691 | -1.69% | 3/8 |

The reversed run alternated from 0.8.3 first and used a separate,
pre-created profile for each invocation. A four-pair control then ran
the **same 0.8.3 executable on both sides**. That control's individual
merges ranged from 2.57 to 15.35 seconds. The nominal second slot
showed a 40.96% median advantage with identical code. The large
variation makes it unsafe to attribute the original losses to the
refactor or to claim an improvement from the repeats.

### Publication diagnostics

Four more pairs used separately instrumented scratch builds. Each run
recorded 5,000 replacement publications, 5,000 backup intents, 5,000
durable journal flushes, 5,000 backup renames and 5,000 install renames.
Neither revision recorded a retry wait. In the slowest traced 0.8.4
run, the longest replacement took 1,387.6 ms, including 1,384.7 ms
in a journal flush. Up to seven workers were flushing concurrently.
The longest 0.8.3 journal flush in the trace was 120.8 ms. This shows
one cause of a publication stall. It cannot identify the cause of
every earlier outlier. The release code contains no timing probes
from these diagnostic builds.

**Decision.** Local functional checks passed. The merge loss did not
repeat consistently after isolating the workload. Performance under
contention remains inconclusive. Before publishing, repeat the merge
comparison on an idle physical NTFS test drive and under a matched
background load. Compare journal flush latency and retain the existing
durability requirements. Do not claim general performance parity.

## Architecture review

The Windows analyzer reports 15,390 handwritten Release lines across 66
MainWindow declarations, down from 15,609. The ceiling fell from 15,680
to 15,400. The 15,300 smoke lines are counted separately. There are
18 Core source-reading allowances and no method over 250 lines requiring
an exception. The scheduling and reconnect checks now exercise the
owners directly. Keep structural checks for platform boundaries,
startup ordering, focus and pointer wiring until equivalent behavior
is tested on a real desktop.

The long-method warning count fell from 14 to 11. Window synchronization,
provider selection and pane navigation left that list. The remaining
methods have separate risks and follow-up checks.

| Owner and method | Decision and effect to keep together | Check before changing it |
| --- | --- | --- |
| Dialogs · PromptAndCreateLinkAsync | Link kind, destination and creation | Cancel, existing target and denied creation |
| Dialogs · PromptAndCreateShortcutAsync | Shortcut options and shell write | Quoting, icon and destination conflicts |
| Window · ShowOpenWithChooserAsync | App choice and process launch | Cancel and unsupported associations |
| Plugins · SettingControl | Setting type, validation and persistence | Defaults, invalid values and failed save |
| Properties · PresentPropertiesAsync | Entry identity and asynchronous inspection | Close or change selection during inspection |
| Quick Look · ShowQuickLookAsync | Preview lifetime and resource disposal | Rapid selection and unsupported media |
| Profiles · ShowWorkspaceProfileManagerAsync | Profile choice, rename and application | Cancel, duplicate name and restoration |
| Index · Scan | Coverage, cancellation and index replacement | Stop during scan and retain the last complete index |
| Workflows · Build | Resolve paths and plan the operation sequence | Invalid input, collisions and cancellation before writes |
| Workflows · RunAsync | Apply steps and record eligible Undo actions | Failure after a successful step and retry eligibility |
| File operations · UnpackFoldersAsync | Collision answers and folder changes | Cancel, partial success and conflicting names |

Eight handlers in search, memory and settings now use `UiActionRunner`.
The remaining 42 allowances are listed in
[limits.json](../../tools/WindowArchitecture/limits.json). The sync owner
has 22 involving review, paging and actions. The remaining 20 cover
duplicates, results, comparison, reports, inline rename, labels,
Marketplace, saved transfers, selection rules and the space map.
Migrate each group with close, reentrancy and error tests. A runner
lifetime test does not exercise every real dialog.

## Remaining release checks

- Repeat noisy or flagged measurements on a quiet physical test machine.
  Include long-running transfers on SSD, HDD and removable media, cold and
  warm runs, and the full extended corpus. Capture traces if the same
  workload deteriorates again.
- Run the complete filesystem and network modules on a disposable Windows
  VM with NTFS/EFS, FAT32, exFAT and SMB support. Check FTPS, real Synology
  shares, drive swaps and delayed listings. Verify rclone uploads from a
  second client after the provider finishes syncing.
- Complete the extreme and release profiles, 100,000-entry full UI smoke,
  pointer and keyboard checks, accessibility, mixed scaling and independent
  Windows 10 and 11 testing. The dedicated folder measurements and the full
  smoke scenarios cover different paths.
- Verify Setup, MSI and portable artifacts, retained profiles, signed updates
  and an actual upgrade from the previous published beta on a disposable
  machine. Preserve the earlier installer and a separate profile backup.

See the [implementation plan](TECHNICAL_DEBT.md) for field procedures,
stop conditions and rollback. No package, signed update or field
qualification is implied by the local results.
