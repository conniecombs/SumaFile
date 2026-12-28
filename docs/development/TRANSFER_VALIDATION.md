# Transfer Engine Validation

Run the host group separately from the [managed pilot](MANAGED_UPDATE_PILOT.md#g11-local-candidate-check).
They share the account-wide writer lock even with different test folders.
The IPC module builds a private service with `local-copy-pilot` under the
temporary fixture directory. It requires both legacy frame refusals to pass
and rejects skipped tests. The ordinary service stays separate.
The host filter excludes the [production process suite](BACKGROUND_TRANSFERS.md#local-qualification)
by class. That suite needs a staged desktop and supervisor, including
when a method name happens to contain “Transfer”. Require its own report
alongside the IPC results for a candidate.

[Workflow](../../.github/workflows/transfer-validation.yml) · [Runner](../../scripts/transfer-validation/run.mjs) · [Windows benchmark kit](TRANSFER_BENCHMARKS.md)

Use **Actions → Transfer Engine Validation → Run workflow** to choose a profile or specific modules. Select the branch to check. A push runs the quick profile independently of the normal CI workflow. GitHub exposes manual dispatch and schedules once the workflow is on the default branch.

## When checks run

| Profile | Trigger | Modules | Generated operations | Crash sweeps | Paired trials per dataset | Endurance |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Quick | Push to `main` | 6 | 100 | — | — | — |
| Standard | PR targeting `main` or manual default | 15 | 1,000 | 1 | 3 small | — |
| Comprehensive | Monday through Saturday at 04:43 UTC when `main` changes | 16 | 10,000 | 3 | 5 standard | 30 min |
| Extreme | Every Sunday at 04:43 UTC on `main` | 16 | 100,000 | 5 | 5 standard | 2 h |
| Release | Called by the release workflow before packaging | 16 | 10,000 | 3 | 5 standard | 15 min |

Quick runs integrity, operations, regressions, faults, concurrency and randomized tests. Standard adds everything except endurance. A successful scheduled run records the exact commit on `main` for 14 days. On other nights a matching marker skips that commit. A failed lookup runs the suite. Sunday always runs. The release workflow waits for validation and the existing quality checks. New branch protection rules are outside this workflow.

**First release from the root commit.** With no parent to measure, the default release plan runs 15 modules. It omits only `performance-regression`. The benchmark still runs all ten datasets five times, verifies every copy and records timings for the new baseline. The plan explains why no percentage comparison is available. A later commit automatically restores paired trials, even when the planning job uses a shallow checkout.

The plan pins one commit for every job. Core, Windows storage, host, performance and endurance run independently on GitHub-hosted Windows 2025 machines. A failure in one group leaves the other groups running. Report collection rejects a missing group, a different commit, a different profile or seed, foreign runner evidence, missing module coverage and individual failures. Group artifacts are retained for 14 days and the combined report for 30.

## Choosing local checks

Keep the existing CI and release workflows. Choose extra local checks by
what can change for the user.

| Change | Minimum local evidence |
| --- | --- |
| Documentation or test maintenance | Relevant checks, working links and a failing control for a replaced assertion. Run the affected behavioral tests. |
| Window or application logic | Focused Core tests, WinUI smoke with plugins enabled and disabled, and timing for affected interactions. |
| Transfer engine, storage or recovery logic | Integrity and recovery scenarios, fault injection, affected storage checks and paired performance trials. Compare against the pinned baseline at milestones. |

Use `npm run validate:recovery` on a Windows test machine for the local
recovery check. It runs integrity, operations, regressions, faults,
concurrency, randomized inputs, policy and crash checks with seed 4031
and three crash sweeps. It stops at the first reported failure and keeps
the generated fixture. Use `npm run validate:recovery -- --plan` to preview
the modules. Keep the evidence separate from the normal user profile.

Copy the retained tree, reports and journal together before replay. The
reproduction JSON records inputs and options. It cannot reconstruct the
exact failed filesystem state. Review paths and filenames before sharing
reports. The release validation profile runs **before** packaging. Keep
separate results for package installation, the last published beta upgrade
and an in-app signed update.

### Nested mount field check

Use a disposable mapped test share containing an ordinary `Photos` folder
and a sibling `Mounts\Cloud\Photos` folder backed by a test rclone account.
Keep original files elsewhere. Never use a personal photo library.

1. Generate unique names, identical copies with different timestamps and
   files with the same size but different bytes. Record hashes independently.
2. Copy both ways on the same drive letter, first with no rule and then with
   only the cloud root listed. Reset to equivalent inputs between runs.
   Check the selected policy and each conflict decision separately.
3. On an isolated fault-capable setup, lose a final rename reply for one
   fresh copy and allow another file to finish. Check the actual bytes,
   per-file report, eligible retries and Undo. An uncertain move must
   retain its source. Keep any staging files and backups for inspection.
4. Reopen twice and start independent work on the same share. Check for
   repeated prompts, broadened retries or changes to unrelated files.
   Compare remote contents through a separate provider connection after
   upload settles. Record any faults you could not induce as unverified.

## Running locally

Use a Windows test machine with the [development prerequisites](../../README.md#development), an NTFS temporary directory, PowerShell 7 and Windows PowerShell. Run commands at the repository root. Plan mode and the maintenance tests also run on Linux with Node and the repository's npm dependencies.

```powershell
npm ci --ignore-scripts
npm run validate:transfers -- --profile release --plan
npm run validate:transfers -- --profile quick --keep-failed
npm run validate:recovery
npm run validate:transfers -- --modules randomized --cases 10000 --seed 4031
npm run validate:transfers -- --modules performance-regression --size small --runs 5
npm run validate:transfers -- --profile release --group performance --working-tree
npm run validate:transfers -- --modules filesystem --filesystem exfat
npm run validate:transfers -- --modules filesystem --filesystem refs
npm run validate:transfers -- --modules filesystem --filesystem refs --refs-dev-drive
npm run validate:transfers -- --modules endurance --seconds 1800
```

For IPC and WinUI integration, prepare the real host dependencies as CI does. The first UI run builds the Debug app, media and video helpers. It needs an interactive desktop and Media Foundation. The second run reuses those binaries with plugins disabled.

```powershell
cargo build -p simplefile-service --locked --release
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:plugins
npm run validate:transfers -- --modules ipc,ui
```

Use a disposable Windows VM for the filesystem and network modules. The network module creates a temporary local share and requires an administrator and the Windows Server service. To test only local volumes, select `--modules filesystem` and omit `smb`. The runner generates the share, VHDs and test fixtures. It never asks for a production destination or NAS credentials.

### Qualify local filesystems

Use an NTFS temporary directory. The EFS checks require encryption support and can create a certificate for the current user. Run the virtual disk tests from an elevated PowerShell 7 session in a trusted checkout. The tests require a free drive letter and use new, expandable VHDX files. They never format a supplied device.

| Target | Test volume | Required evidence |
| --- | --- | --- |
| `ntfs` | Local temporary directory | Verified copy, replacement and move, permissions, streams, junctions and encryption |
| `fat32` and `exfat` | Separate 512 MiB images | Recovery when a rename can change identity, interrupted replacement, consent for metadata loss and refusal to expose encrypted data |
| `refs` | 64 GiB expandable image on hosts supporting ordinary ReFS formatting | Recovery with stable file identities, published revisions, stream handling and encryption policy |
| `refs` with `--refs-dev-drive` | 64 GiB expandable ReFS image on Windows clients with Dev Drive formatting enabled | Same ReFS checks using the host's existing Dev Drive configuration |

On a Windows client that rejects ordinary ReFS formatting, explicitly add `--refs-dev-drive` to the `refs` or `all` command to test a Dev Drive separately. This changes only the ReFS fixture. The runner leaves host filter and Dev Drive settings alone. For a direct run use `.\scripts\test-on-filesystem.ps1 -FileSystem refs -DevDrive`. An unavailable format fails the run.

Each virtual disk runs the recovery, crash and transfer suites. The runner checks the image's partition, the assigned volume ID, format and label before and after the tests. Native tests also read the destination filesystem through an open directory handle. ReFS checks query the format-time Dev Drive flag with `FSCTL_QUERY_PERSISTENT_VOLUME_STATE`. An unknown or mismatched mode fails qualification. The report requires named passing cases and one matching `SUMAFILE_FILESYSTEM_VERIFIED` line after cleanup. The `refs-dev-drive` result cannot satisfy an ordinary `refs` request. If cleanup cannot establish ownership, inspect the reported path and attachment before retrying.

### Test an existing physical drive

Use an already formatted test device with at least 256 MiB free, a local NTFS temporary directory on a different volume, and the filesystem module alone. Check the current letter before every run. The examples assume an NTFS USB stick on F and an ordinary ReFS data disk on G. Change both the letter and expected format to match the device. Append `--plan` to preview without opening the device.

```powershell
npm run validate:transfers -- --modules filesystem --filesystem ntfs --media-drive F
npm run validate:transfers -- --modules filesystem --filesystem refs --refs-volume G
```

- `--media-drive` requires a USB, SD or MMC disk with a matching FAT32, exFAT, NTFS or ordinary ReFS partition. A cloud provider advertising removable storage cannot qualify by drive type alone.
- `--refs-volume` accepts an existing fixed ordinary ReFS data volume on a local SATA, ATA, SAS, NVMe or USB disk. Use this when Windows can mount an existing ReFS volume but cannot format one. Both commands reject system disks, virtual disks, ambiguous mappings and mismatched filesystems.
- The runner sets up a unique `SumaFile-MediaTest-…` directory under the selected volume GUID. It checks the disk, partition and volume again before running and before cleanup. It never formats or ejects the existing device. The native tests exercise verified moves in both directions, compare bytes and published identities, and observe verification before source retirement.
- Keep the device connected until the report is complete. Flash media can be slow during repeated crash recovery. Cleanup requests deletion of the pinned folder only when empty. On failure, inspect the reported path on the original device before retrying. A saved report cannot reselect a physical drive. Run the command again with a freshly checked letter.

These runs exercise the ordinary transfer engine. They leave the isolated pilot's fixed NTFS requirement in place. Record physical disconnects, power loss, network behavior and ReFS block cloning separately.

### Disconnect and reuse a letter

Run [the supervised NTFS check](../../scripts/test-media-remount.ps1) from PowerShell 7 as a standard user with cached Rust dependencies. Set `TEMP`, `TMP` and `CARGO_TARGET_DIR` on a separate local disk. Choose a disposable NTFS USB drive and a new state directory. For example, with the USB at F, run each step separately.

1. Set `$run = @{ Letter='F'; State=(Join-Path $env:TEMP ([guid]::NewGuid().ToString('N'))) }`. Run `./scripts/test-media-remount.ps1 @run -Phase prepare`. The test stages a partial copy and writes the local list. Wait for the completion marker and process exit.
2. Safely eject and unplug the USB. Leave it unplugged. Run `./scripts/test-media-remount.ps1 @run -Phase absent`. Two simulated service starts should report the unreachable transfer only once.
3. Have the operator mount a **fresh disposable NTFS VHDX** at the vacant letter. Obtain its volume GUID path through the known image and partition. Run `./scripts/test-media-remount.ps1 @run -Phase replacement -ReplacementVolume $volumeId`. The test checks an absent folder, then a matching partial and journal. Discard the disposable image with its decoys after the script exits.
4. Verify the letter is free. Reconnect the original USB unchanged at the same letter. Run `./scripts/test-media-remount.ps1 @run -Phase return`. The test compares device and filesystem identity, file IDs and hashes before recovery. It requires exactly one continuation offer, an empty second recovery and deletion of the empty pinned test directory.

The script never formats, ejects or detaches storage. If the original was independently reformatted, `-Phase reformatted` checks that recovery refuses to scan it. This is a separate negative result. Keep the local evidence private as it contains device identifiers. An interrupted test can leave its test directory for manual inspection. This procedure covers recovery between processes after safe removal. It does not simulate pulling power during a write.

### Power-loss qualification

Use isolated local fixtures. Keep the results of these checks separate.

| Check | Evidence required |
| --- | --- |
| Ordinary transfer crash sweeps | Set `SUMAFILE_CRASH_SWEEPS=3` and run `cargo test --offline --locked --all-features -p simplefile-service --lib progress::crash::`. After the child exits, recovery runs twice for the original tree, for modeled loss of unflushed writes where durability is promised, and for lost bytes read as zeros in resumable files. The second recovery must preserve names and bytes. |
| Verified move pilot | With a matching `SUMAFILE_ENGINE_TEST_ROOT` and `SUMAFILE_COPY_TEST_SERVICE`, run `dotnet test tools/SumaFile.PilotTests --filter FullyQualifiedName~VerifiedMove`. Check the executed test names and skips. Service exits at retirement journal boundaries must preserve the original and the copy. Only a committed receipt permits completed history. |
| Modeled loss after commit | The verified move cases revert input and output renames independently and together, before and after Undo. Run the same pilot project with `--filter FullyQualifiedName~DataLossWithIntactMetadata` for Copy, Keep both, Replace and verified move. Each case changes a byte on one side and restores the recorded NTFS metadata. Two fresh services must refuse unsafe history changes and preserve the intact data. |
| Fixed NTFS remount | Follow the [pilot procedure](ENGINE_PILOT.md#disconnect-and-remount-the-pilot-output). Record the result separately from the ordinary USB test. |

**Physical power loss remains an independent release gate.** Use only a
dedicated disposable lab machine or an independently powered sacrificial
test device with operator authorization. Never interrupt power to a working
PC or a drive containing personal data. Keep reference bytes and a manifest
on independent storage. Record which device lost power and the observed
transfer phase, including active copying, publication and source retirement.
After reconnecting, inspect both volumes before retrying. Check receipts,
file identities, names and bytes against the independent reference. Restart
twice. Require no missing last good copy, duplicate mutation, false success
or changes on the second recovery. Preserve ambiguous files for review and
record unobserved phases as untested. Process exits, simulated data loss
and virtual disk detachments do not establish physical durability.

### Controls

| Input | Meaning |
| --- | --- |
| `profile` | Preset above. Local default is quick. |
| `modules` | `profile`, `all` or comma-separated IDs below. Selecting performance-regression automatically includes benchmark. |
| `filesystem` | `all` runs NTFS, FAT32, exFAT and ReFS. Select `ntfs`, `fat32`, `exfat`, `refs` or `smb` to focus the filesystem module. Network always includes SMB, with duplicate work suppressed. |
| `size` | `small`, `standard` or `extended`. Changes the benchmark corpus only. |
| `seed` | Unsigned 32-bit integer. GitHub defaults to the first eight hex digits of the commit. Local default is 42. |
| `cases`, `sweeps` | 1–100,000 generated operations and 1–25 crash sweeps per scenario. |
| `runs`, `seconds` | 1–15 measurements, at least three for comparisons. Endurance accepts 1–14,400 seconds with at least 45 cycles and six samples. |
| `baseline` | First parent by default, or a full SHA available in the checkout. A strict comparison on the root commit requires an explicit baseline. Both commits must implement `progress::bench::paired_hardware_copy`. Fetch missing history before comparing locally in a shallow clone. |
| `strict` | Fail a consistent severe throughput regression. Correctness, coverage and retained-resource failures always fail the run. |

The CLI uses these names with `--`. Local-only options include `--plan`, `--group`, `--out` for a new report directory, `--keep-failed` to stop and retain the generated fixture on failure, `--replay` and `--driver` for a trusted prebuilt service test binary. The workflow accepts no executable, input directory or runner label from dispatch. The default local report directory is `test-results/transfer-validation/<timestamp>`.

## Coverage and evidence

Version 2 reports record the checkout commit, file count and SHA-256
fingerprint of the source paths and bytes. The runner includes untracked
inputs, excludes ignored files and skips its newly created output directory.
It also records the hashes of the service test drivers used for the run
and identifies any supplied with `--driver`. Changed inputs at the end
of a run fail validation. The checks cover both endpoints of the run and
cannot detect an edit reverted between them.

The default Cargo target stays in the checkout. If a shared target
directory is configured, the runner uses a separate `build-<key>`
subdirectory for each checkout path. This keeps a newer executable from
another checkout out of the measurement. The baseline and IPC builds
still use private targets in the temporary test folder.

Use the same checkout contents and line endings for all groups. The
collector rejects mixed fingerprints and incomplete group reports. A
benchmark comparison checks its calibration and paired sessions separately.
Older benchmark reports remain readable with a null source fingerprint.
Keep those historical measurements separate from current build evidence.

### Match a local package candidate

Use a fresh folder outside the checkout for a single run of all nine core
modules plus IPC. This selection runs the transfer driver and the isolated
IPC service built by Cargo. It requests no external volumes or network shares.

~~~powershell
node scripts/transfer-validation/run.mjs --profile release --modules candidate --seed 4031 --out $transferResults
node scripts/transfer-validation/candidate.mjs $transferResults
~~~

Keep `Report.json` and `transfers.trx` together. The second command checks
the current checkout, enumerates every expected test in order, verifies
the Rust filters and policy settings, checks the generated batches and
recomputes resource growth. The crash suite requires all five source
coverage checks and a passing test from each recovery parser group.
The command rereads the IPC results and checks their
digest against the report. A supplied driver, reduced workload, changed
source tree or missing case invalidates the comparison. The release
profile sets the workload size. Separate runs still cover filesystem,
network, UI, endurance and throughput.

In a full UI run, check the wide, medium, narrow and restored menu rows.
The plugin fixture must toggle a panel on and off through the attached
wide and compact menus after a reload. These checks use native automation
peers. A physical keyboard and screen reader still need a separate pass.

| # | Module ID | What a passing check establishes |
| ---: | --- | --- |
| 1 | `integrity` | An independent Node reader enumerates the complete tree, hashes every regular file with SHA-256 and compares copy bytes in chunks. Moves must empty the source and match the original manifest. Windows adds creation and write times, attributes and two named streams. |
| 2 | `operations` | Real copies and moves cover skip, replace, keep both, replace older, replace different, merge, empty and nested folders, Unicode, zero-byte and buffer-boundary files. |
| 3 | `crash` | Existing child processes terminate at filesystem mutation boundaries. Recovery is checked twice, including a model that discards unflushed bytes, damaged checkpoints, resumed work and journal parsing. Actual machine power loss remains a hardware test. |
| 4 | `faults` | Read, write, cancellation and transient faults at 64 KiB during replacement check original preservation and retry. Service tests cover full disks, locks, failed verification and rollback. Mid-file cancellation waits for worker acknowledgement. |
| 5 | `filesystem` | NTFS fidelity checks exercise EFS, streams, permissions, junctions and long names. Fresh FAT32, exFAT and ReFS virtual disks exercise recovery where file identity and metadata differ. |
| 6 | `benchmark` | Release builds exercise ten reproducible datasets. Timings exclude independent verification. Every result must pass the manifest and byte checks before entering the comparison. |
| 7 | `performance-regression` | Candidate and baseline alternate first position on the same worker against the same generated source. Each measurement uses a separate settings DB. Missing samples fail. |
| 8 | `concurrency` | Two separate service test processes race for one unowned name. Exactly one must commit, both sources must survive, and the destination must match the winner. Additional tests cover scheduler overlap, cancellation and write races. |
| 9 | `policy` | Deterministic pairwise generation covers every pair of sampled values across the 25 policy fields. Mounted folder cases use the isolated input or output folder on Windows. They do not exercise a live provider. Each row executes an actual copy and checks normalized policy, applicable limits, counters and output. A separately timed transfer checks bandwidth. Pair coverage does not exhaust higher-order combinations. |
| 10 | `resources` | The same live process is sampled after warmup. The last three sample medians may grow over the first three by at most 64 MiB private memory, 32 handles and eight threads. |
| 11 | `randomized` | A separate in-memory model predicts both trees after every generated copy, move, edit and collision. Each 100-step epoch has its own replay seed. |
| 12 | `endurance` | Repeated verified work, moves, cancellations, transient retries and resource samples run for the selected duration. Pause, resume and continuation tests follow. |
| 13 | `ui` | Debug WinUI exercises every policy editor in the real copy form and checks saved defaults, task isolation and reopening. The visible smoke walk verifies live overrides, conflicts, 10,000-file copy, waiting, pause, cancellation, retry, plugin loss, reconnect and layout with and without plugins. |
| 14 | `ipc` | .NET tests exercise framing, disconnects, retries and progress. New cases interleave 32 transfer requests with reverse-order replies and send stale or duplicate progress through 100 passes. The TRX must include the required test classes and pass every selected case. |
| 15 | `network` | Local SMB checks actual server copy behavior. Loopback FTP covers binary content and a truncated reply. SFTP and provider tests exercise failure and recovery. Hosted timings do not measure NAS performance. |
| 16 | `regressions` | Permanent cases guard equal-length edits with identical times, recursive moves, unapproved replacement, file/folder conflicts, skipped move sources, retry collisions and changed input identity. Add each reproduced defect here or in its owning Rust or .NET test group. |

The Rust driver is a test-only, ignored libtest entry point. It calls the real service transfer implementation, accepts only fixture-relative paths under a marked private root and reuses one process across jobs. The independent reader checks names and empty directories as well as contents. A complete file under the wrong name or an unexpected temporary file fails comparison. No test protocol is included in the shipping service. The additional form walk is Debug-only.

## Interpreting performance

The small corpus uses up to 512 entries per small-file case and an 80 MiB large file. Standard uses 10,000 entries and a 1 GiB large file. Extended reaches 250,000 empty files and 8 GiB for one file. Other cases cover 1 KiB, 4 KiB, 64 KiB, 1 MiB, 10 MiB, nested trees, mixed sizes and directory merges. Extended needs at least 17 GiB free after compilation. The runner checks free space before each dataset and may hit the hosted time limit on slow storage. Run the performance group separately for large manual trials.

For a local comparison before committing, add `--working-tree` to a paired run. This compares your current build with a fresh archive of HEAD, compiles the baseline into a private Cargo target and labels the candidate with a digest of the measured executable. Replaying it requires the same local changes. Git, tar, Rust and the Windows desktop tools must be available. Leave the machine idle during measurements.

For equal work, percentage throughput loss is `100 × (1 − baseline seconds / candidate seconds)`. A median loss of 5% produces a warning. Strict mode fails at a median loss of 15% or more when at least 75% of pairs also lose at least 15%. Hosted timings are advisory by default, including for releases. Negative values mean the candidate was faster. UI p95 heartbeat gaps over 120 ms or a maximum over one second produce a warning. Peak process samples can miss very short transfers.

### Comparing repeated sessions

Use a clean checkout of the previous revision for three benchmark-only
runs. Run two comparisons from the new revision against that same commit.
Use a fresh output directory every time, the same host, profile, seed,
dataset size and policy, and at least seven trials. Use `--strict` for
the pairs. Leave `--keep-failed` off so a severe loss does not end the
comparison early. The local `--working-tree` comparison records a hash
of the measured executable and uses HEAD as its reference.

```powershell
node scripts/transfer-validation/qualification.mjs cal1/Report.json cal2/Report.json cal3/Report.json pairs1/Report.json pairs2/Report.json > qualification.json
```

Use the complete reports. The command checks session order, input digests,
revision, machine, options, alternating pairs and rates. It reports the
calibration range and per-side medians. `missing` identifies incomplete
metrics. A zero sample for a process peak means no observation. Zero
offload and resume counts remain valid. Inspect `warnings` even on success.
Review any 5% median loss, six of seven slower pairs or candidate median
above the calibration range. A severe loss or invalid input returns a
nonzero exit code. Repeat on a quiet host before attributing a change to
the code. Keep other reference commits and seeds in separate comparisons.

## Reading and reproducing a failure

Download **transfer-validation-report**. Start with `Summary.md` or open `Report.html` locally to search and filter failures. `Report.json` contains case details, hashes, timings, machine information, warnings and failures. `JUnit.xml` lists validation cases. A grouped case includes its underlying test counts in the JSON. `IntegrityReport.json`, `Performance.json`, `ResourceUsage.csv` and `PerformanceHistory.csv` isolate the relevant measurements. Performance history retains up to 3,000 rows across successful non-PR benchmark runs. Historical rows are descriptive only.

The **transfer-evidence-…** artifacts contain individual job reports, failed command logs, IPC TRX and the WinUI reports and screenshots from passing sessions. If setup fails before a report is available, the combined report flags the missing group and the Actions job log contains the build error.

Check out the recorded candidate SHA, prepare the same host dependencies, and run the replay file from the extracted artifact.

```powershell
npm run validate:transfers -- --replay C:\validation\FailureReproduction.json
npm run validate:transfers -- --replay C:\validation\FailureReproduction.json --modules randomized --keep-failed
```

Replay repeats the selected work with the original inputs. A randomized failure also carries the failing epoch's seed, step count and sequence. Pass that seed and count to `--modules randomized` for a shorter reproduction. Timing and process scheduling can vary. A manifest mismatch records expected and observed entries. Retained fixtures are local only and may be large.

## Testing physical drives and network shares

Keep the hosted gate and add a separately authorized hardware workflow for physical drives and a NAS. Run it only on trusted revisions. Provision dedicated disposable roots, capacity limits, credentials and cleanup on that runner. The existing [benchmark kit](../../.github/workflows/transfer-benchmark.yml) can supply the Windows binaries.

1. Reuse `settings` and `matrix` in [options.mjs](../../scripts/transfer-validation/options.mjs). Add a fixture provider that allocates fresh children on the approved volumes. Preserve the owned-root checks when extending the test driver's path model to multiple volumes.
2. Implement the measurement interface in [platform.mjs](../../scripts/transfer-validation/platform.mjs). It receives the side, source, destination, optional merge tree and isolated DB. Return the benchmark text and process counters. Keep generation, hash verification, trial order and thresholds in [performance.mjs](../../scripts/transfer-validation/performance.mjs).
3. Emit the same versioned group report with a distinct provider and storage topology. Pass the expected provider to `combine` in [report.mjs](../../scripts/transfer-validation/report.mjs). The collector rejects hardware evidence in a hosted gate. Store separate histories for each topology.

The current workflow uses GitHub-hosted machines only. No self-hosted runner, NAS access or physical-device fault operation is enabled.
