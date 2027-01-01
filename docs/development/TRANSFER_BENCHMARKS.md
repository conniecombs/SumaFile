# Transfer benchmarks on Windows

Choose the measurement that answers your question.

| Question | Tool |
| --- | --- |
| Does a change add a read, write, flush or directory listing? | [Operation budgets](#operation-budgets) |
| How fast are these drives for common copies? | [Quick comparison](#measuring-a-transfer) |
| Which writer, route or setting accounts for a difference? | [Paired hardware kit](#paired-windows-and-synology-measurements) |
| Can one stalled observer slow another transfer? | [Paired background engine measurements](BACKGROUND_TRANSFERS.md#measure-a-stalled-observer) |
| Did performance change between two SumaFile revisions? | [Transfer validation](TRANSFER_VALIDATION.md#interpreting-performance) and the [measurement protocol](TECHNICAL_DEBT.md#measuring-regressions) |
| How does Automatic select a starting limit? | [Route calibration](TRANSFER_CALIBRATION.md) |

Use disposable folders on the intended storage. Allow several GiB of free
space on both ends, more for larger fixtures. Run on an idle machine. Record
the revision, build, Windows version, drive models, filesystem, link speed,
cache preparation, power settings and background activity. Keep confidential
paths and credentials out of reports you share.

## Get the Windows kit

On GitHub, open Actions, **CI**, **Run workflow**. Choose the revision and
enable **Build the transfer benchmark kit**. Extract the
`sumafile-transfer-benchmark` artifact from the **Transfer benchmark kit**
job. You can also build it locally with
[build-transfer-benchmark-kit.ps1](../../scripts/build-transfer-benchmark-kit.ps1).
Keep scripts and executable from the same build together.

Run the examples in PowerShell 7 from the extracted folder. Replace the
sample paths with existing test locations. Use a new report name each time.

## Measuring a transfer

```powershell
.\measure-transfers.ps1 -Source D:\Bench -Destination E:\Bench
```

Omit `-Destination` to measure within one drive. Open
`sumafile-transfer-report.md` for median seconds, files/s and MiB/s by
workload. The [script](../../scripts/measure-transfers.ps1) compares the
service benchmark with `robocopy /E /MT:8` and PowerShell `Copy-Item`.
It also runs `robocopy /J` on the large file. Compare those writers with
**SumaFile, flush off**. Each writer creates a fresh test tree. The script
cleans up generated fixtures afterward.

Adjust `-Runs`, `-SmallFiles`, `-MediumFiles` and `-LargeMiB` for your storage.
The script can use `-Benchmark`, the executable beside it or Cargo in a
source checkout. Without a benchmark executable or toolchain, the report
only covers the reference writers.

## Paired Windows and Synology measurements

The [paired script](../../scripts/measure-paired-transfers.ps1) randomizes
writer order in seven rounds by default. It measures SumaFile, Windows
Shell `IFileOperation` and robocopy against generated contents. Run upload,
download, same-share copy and cross-share moves separately. Include the NAS
model, firmware, filesystem, signing and encryption, snapshots and backup
activity when applicable.

```powershell
.\measure-paired-transfers.ps1 -Source D:\Bench -Destination '\\NAS\Share\Bench' -Report upload.json -NasDescription 'Model, DSM, filesystem, link rate, snapshot and backup state'
.\measure-paired-transfers.ps1 -Source '\\NAS\Share\Bench' -Destination D:\Bench -Report download.json
.\measure-paired-transfers.ps1 -Source D:\Bench -Destination E:\Bench -Operation move -Report cross-drive-move.json
```

Before interpreting speed, check the manifest. The script verifies paths,
empty directories, counts, lengths and SHA-256 outside the timed section.
Copy sources must remain intact. Each move starts with regenerated input.
A SumaFile move must remove its source completely. A reference writer that
leaves entries behind contributes to `retainedSourceRuns` and has no
completed-move time for that trial.

The kit stores scheduling history in a temporary database on the client,
never in the app's own database. `-Learning cold` starts a new database
per run and includes initialization in the time. `-Learning retained` uses
one database per report. Run both series to isolate the effect of learning.

### Choose a workload

| Cases or switches | What to check |
| --- | --- |
| `small-one-folder`, `small-300-folders`, `medium-files`, `one-large-file` | Default set. Compare each workload separately. |
| `-Cases small-one-folder,small-selected-files -SmallFiles 10000` | Same contents, selected as a folder or as individual files. The latter runs SumaFile only and collects the selection before the engine timer starts. |
| `empty-files`, `deep-tree`, `mixed-files`, `named-streams` | Discovery, depth, varied sizes and NTFS stream preservation. The stream case compares names and hashes for every stream. Unsupported streams fail that check. |
| `merge-unchanged`, `merge-changed` | Both seed sizes and times. In the changed case every tenth destination file is shorter and older. The test disables recycling for disposable replacements. |
| `competing-jobs` | Compare one request with two requests in the same service process, each handling half the tree. |
| `-FilesAtOnce 1,4,8,16 -BufferKiB 256,1024,4096` | Vary worker and buffer limits against the same controls. |
| `-NativeTrials` on a copy | Try staged CopyFile2, block cloning and sparse files. Use a local NTFS or ReFS source for sparse creation. Inspect `nativeRoute` and allocated bytes. A fallback does not demonstrate successful cloning. |

The native experiments run in the benchmark executable. The clone and
sparse writers use the empty staging handle and normal metadata and
publication steps. CopyFile2 uses a private directory and a new path.

### Read the comparisons

- **The source is warm.** Each writer receives recently written, flushed
  and hashed data. “Cold” describes scheduling history. The script flushes
  each output tree outside the timer before the next run.
- **Flushing.** The kit’s **SumaFile** row enables a flush per copied file.
  Compare Shell and robocopy copies with **SumaFile flush off**, the usual
  copy default. Moves that copy data must flush before deleting the source.
- **Merges.** Explorer replaces every file. For copies, SumaFile uses
  **Replace if the files are different** and robocopy considers size and
  times. Merge moves request replacement throughout. Robocopy adds
  `/IS /IT /IM` to include identical, tweaked and change-time-only matches.
  Check retained sources even with those switches.
- **Thresholds.** Compare SumaFile against itself on the same drives.
  Investigate a repeatable 5% median loss. For an optimization, look for
  a repeatable 10% gain or a material reduction in latency, CPU or network
  traffic. These hardware review thresholds differ from the
  [validation runner’s warning and strict rules](TRANSFER_VALIDATION.md#interpreting-performance).
  A faster result cannot offset a failed safety check.

### Interpret report version 2

| Field | Interpretation |
| --- | --- |
| `commandSeconds` | Process wall time including startup. This is the basis of the median and p95. |
| `engineSeconds` | Transfer time inside the optimized test program, including SumaFile’s initial checks. |
| `firstDispatchSeconds` | First file handed to a worker, relative to the engine timer. |
| `firstCompletedProgressSeconds` | First progress event with a completed file. Includes skips and unchanged files. |
| `firstFilePublicationSeconds` | First file successfully renamed, replaced or completed directly. A whole-folder rename, unchanged merge or writer without this hook can leave it null. |
| `planningSourceProbes` | Top-level source metadata probes during planning. Expect one per selected item, excluding preflight and worker checks. |
| `serverCopyBytes` | Bytes confirmed as copied by the server. |
| `checkpointPrefixBytes` | Reused contiguous bytes. This counter counts a retried file's kept prefix once for every try. |
| `cpuSeconds`, `peakWorkingSetBytes` | Measured client process only. Shell and robocopy may involve other processes. |
| `machineNetworkBytes` | System-wide adapter traffic when available. Other applications can affect it. |

The `measuredPhaseNanoseconds` counters add up, over all threads, the
time inside selected calls. Workers overlap, so their total can exceed
wall time. Read and write counters cover the overlapped single-stream path.
A file of one buffer or less, a multistream transfer, uncached I/O or server
offload can show zero here even when data moved.

Publication includes replacement work such as persisting a backup record.
A slow publication timer alone cannot distinguish a journal flush from a
rename or retry. The separate flush counter covers the staged file’s final
data flush. Other counters cover verification and removing a move source.
For end-to-end UI latency, use the `adaptive-bulk-copy` case in
[Windows runtime verification](WINUI_RUNTIME_VERIFICATION.md). Its first
observed rename depends on Windows delivering the notification.

### Rebuild route validation

For a change to the [transfer engine](TRANSFER_ENGINE.md), match evidence
to the path that ran.

| Route | Collect |
| --- | --- |
| Free-name folder move | Compare `-Operation move -Cases small-one-folder -SmallFiles 100000` within one volume and across volumes. Check whether the root was renamed. |
| Cross-volume or retried move | Verify content and metadata, interrupt between publication and source removal, and try changing the source while preserving length and modification time. |
| FAT32 and exFAT | Check identity changes on rename and content comparisons before source removal. Include crash recovery. |
| ReFS | Check stable identity across a same-volume move, the identity in the published revision, stream handling and replacement recovery. Record [ordinary ReFS and Dev Drive](TRANSFER_VALIDATION.md#qualify-local-filesystems) separately. Measure block cloning independently. |
| Removable media | [Select an existing physical drive](TRANSFER_VALIDATION.md#test-an-existing-physical-drive) and check the USB, SD or MMC bus in the result. Record the filesystem and verify both directions of the move. Test disconnect and remount separately. |
| Junctions and other links | Check the reparse type and target, including dangling targets. Exclude mounted volumes from traversal. |
| SMB offload | Separate same-share and cross-share trials. Record transport settings, confirmed server bytes and behavior after a refused request. |
| Replacement | Test recycling refusal, a competing destination name, recovery of the original and Undo eligibility. |

### Checks run on GitHub-hosted Windows during the rebuild

These historical runs describe older builds. Use current tests and real
target storage for release decisions.

- [Legacy NTFS run](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48647156412)
  checked 41 copies and 34 moves with small fixtures on one NTFS volume.
  Two robocopy merge moves retained sources. The kit did not run the move to another drive.
  Tests using `declare_other_volume` exercise that code on a single volume.
  [Earlier results](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48620347330)
  accompanied failures in FAT32 and exFAT crash tests.
- The [queue comparison](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48619897906)
  timed sorting and dispatch alone. At 10,000 items the heap took about
  1 ms versus 11–13 ms for the list. No change in transfer speed was measured.
- A [Windows fidelity run](https://github.com/conniecombs/SumaFile-Legacy/actions/runs/48627176255)
  exercised EFS, ACLs and protected destinations. The UI smoke failed in that
  revision. No second physical drive was involved.
- A Windows loopback share and simulated server failures cannot qualify a
  physical NAS, removable device, power loss or ReFS clone performance.

## Operation budgets

[bench.rs](../../crates/simplefile-service/src/progress/bench.rs) counts
logical file operations in test builds. The small-file test subtracts a
one-file copy from an eleven-file copy. For each extra Windows file in a new
folder it expects two opens, six queries, one read, two writes (data and
journal), one attribute update and one rename. Add two closes and the
estimate is 15 calls, or 16 with a data flush. Additional named streams cost
more. Cross-volume moves require flushes before and after the rename.

`every_benchmark_case_stays_within_its_budget` checks smaller fixtures,
operation counts and peak buffer reservations. It fixes the intermediate
flush interval at 16 MiB for the checkpoint case. The app adapts that
interval to the storage. Investigate a changed count before updating a
budget.

### Run the Rust benchmark directly

From a checkout with the pinned toolchain, set disposable application data
and metadata paths as described in [transfer validation](TRANSFER_VALIDATION.md).
Run the ignored benchmark in release mode.

```powershell
$env:SUMAFILE_BENCH_ROOT = 'D:\Bench'
cargo test --locked -p simplefile-service --lib --release -- --ignored --nocapture transfer_benchmark
```

Each case runs with flushing on and off. The report includes individual
times, medians, rates, operation counts and peak buffer memory. Learning
resets between runs.

| Case | Default input or behavior |
| --- | --- |
| `small-one-folder` | 3,000 files of 4 KiB in one folder |
| `small-300-folders` | The same files in 300 folders |
| `one-file-folders` | One file per folder |
| `medium-files` | 300 files of 3 MiB |
| `one-large-file` | One 1 GiB file |
| `one-large-file-no-cache` | Uncached I/O for an eligible large file |
| `one-large-file-checkpoints` | Checkpoints every 64 MiB without waiting for the production time threshold |
| `one-large-file-checksum` | Verification with a full read-back |
| `skip-all-300-folders` | Existing tree with Skip |
| `copied-again-300-folders` | Existing tree with equal files |
| `merge-move-300-folders` | Move into existing empty folders |

Leave `SUMAFILE_BENCH_CASES` unset to run every case. For a subset, use
the exact names from the table, separated by commas. A blank or unknown
name stops the benchmark before it creates any files. Check that each
requested case has a row for both flush settings.

For example, set `$env:SUMAFILE_BENCH_CASES = 'small-one-folder,medium-files'`
before running the command above. Afterward, use
`Remove-Item -LiteralPath Env:SUMAFILE_BENCH_CASES` to restore the default.

Use `SUMAFILE_BENCH_DST_ROOT` for a different destination.
`SUMAFILE_BENCH_RUNS` sets the number of runs (default 3).
`SUMAFILE_BENCH_MODE` accepts `automatic` or a fixed file count. Adjust input sizes
with `SUMAFILE_BENCH_SMALL_FILES`,
`SUMAFILE_BENCH_MEDIUM_FILES` and `SUMAFILE_BENCH_LARGE_MIB`.
