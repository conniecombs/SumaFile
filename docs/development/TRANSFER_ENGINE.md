# Transfer engine

A useful way to trace a transfer is to follow one file through three
questions. Which object can the worker write? Did the intended destination
acquire the final name? For a move, can the source be removed safely?
A successful write alone answers only the first question.

For UI controls and recovery instructions see the
[transfer reference](../TRANSFER_TUNING.md). For the guarantees and
corresponding tests see [integrity rules](../INTEGRITY_RULES.md).
[Hardware measurements](TRANSFER_BENCHMARKS.md) and
[transfer validation](TRANSFER_VALIDATION.md) cover different evidence.

## Source map

| Responsibility | Start here |
| --- | --- |
| Selection, conflict answers, retries, confirmed additions and Undo | [TransferRunReceipt.cs](../../src-winui/SimpleFile.Core/TransferRunReceipt.cs) and [TransferManagerViewModel.cs](../../src-winui/SimpleFile.Core/TransferManagerViewModel.cs) |
| Folder traversal, worker queues and existing entries | [parallel.rs](../../crates/simplefile-service/src/progress/parallel.rs) and [scans.rs](../../crates/simplefile-service/src/progress/scans.rs) |
| One file, from destination choice through publication | [execute.rs](../../crates/simplefile-service/src/progress/execute.rs) |
| Replacement and recovery | [staging.rs](../../crates/sumafile-transfer/src/staging.rs), [journal.rs](../../crates/sumafile-transfer/src/journal.rs) and [open_list.rs](../../crates/sumafile-transfer/src/open_list.rs) |
| Drive checks and cloud mounts | [drives.rs](../../crates/simplefile-service/src/progress/drives.rs) and [cloud.rs](../../crates/simplefile-service/src/progress/cloud.rs) |
| Resource decisions | [route.rs](../../crates/simplefile-service/src/progress/route.rs), [tuning.rs](../../crates/sumafile-transfer/src/tuning.rs) and [policy.rs](../../crates/sumafile-transfer/src/policy.rs) |

## From the selection to a worker

Preflight asks Windows for the volume, free space and permission to add a
file. It inspects the selection without following links. The selection
walk has a two-second budget and the UI initially waits up to five seconds.
A blocking OS call may exceed the walk budget. Round allocation estimates
per file before summing them. A thousand one-byte files on a 4 KiB
allocation unit can occupy 4,096,000 bytes.

After conflict choices, the space check can cost up to 4,096 groups
individually. Replace and Keep both may require the full incoming size.
The original can survive in the Recycle Bin. A retry or continuation can
sample up to 4,096 remaining files within a 900 ms counting budget and a
two-second UI timeout. Exact source and destination pairs can receive
credit for a kept prefix. Reuse still requires validation when the file
opens. Partial counts, free-space races and compression can all affect
the estimate.

An existing destination folder normally needs one listing. If it contains
ownership records, recovery runs first and the service refreshes the
listing. A new folder starts empty. A stale listing can miss a change by
another process. The exclusive final rename still protects a competing
creation. A pre-existing file removed after the listing can remain counted
as present. A destination listing waiting over 30 seconds for its source
is refreshed.

| Situation | Worker behavior |
| --- | --- |
| Missing destination entry | The worker can proceed toward a new name. It still checks direct writes before touching that name. |
| Exact regular-file match under Skip | The scan can account for the skip. |
| Equal under the applicable size or size-and-time rule | The scan can finish an ordinary copy item without opening either file. |
| Newer-only rule | Modification times within two seconds count as equal. |
| Case variant, link, type collision, explicit replacement or content comparison | A worker resolves the item using the applicable checks. |
| Move | A listing can identify a missing target. A match alone never grants permission to delete the source. |

A transient or busy listing error can trigger a retry. A source restart suppresses names
already handed to workers. A persistent source listing failure stops that
branch and may stop the pass. An unreadable destination listing can fall
back to individual lookups. A listing failure does not enter the file
worker’s indefinite drive wait.

## Saved scans

[SavedScan](../../crates/sumafile-transfer/src/saved_scan.rs) stores
observations under `scans` in application data. The key hashes the selected
source and destination folders. The header checks the actual pair, format
version, conflict answer, comparison mode and age. Scans over 64 MiB or
with an unsupported version are ignored. Reading stops at an incomplete
line. Reusing a mark carries its age forward. Eligibility expires after
seven days.

| Mark | Work an eligible copy can omit |
| --- | --- |
| Finished | Files directly inside this folder. The service still discovers subfolders at the source. |
| Whole | The entire subtree, including descendants. |
| Present / PresentWhole | The corresponding coverage for Skip only. A comparison found everything present but some entries differed. |
| Unknown | Nothing. A failed, unread or unresolved item can prevent a mark. |

A scan saved under any answer can serve **Skip**. A scan under the same
answer and check mode can serve another such pass. An ordinary equality
scan, a comparison, Replace or Replace different can also support compatible
equality decisions under the original check or size alone. A size-and-time
match can satisfy the newer-only rule. A scan made under Skip cannot in
general satisfy Replace different. Consult `SavedScan::usable_by` when
adding a check mode.

Comparisons can record marks immediately. A copy needs flushing or
verification and holds new marks back for a minute to avoid trusting
recently renamed files after a power interruption. Stop, cancellation and
drive loss can discard pending marks. Concurrent passes cannot both write
the same scan. Moves cannot reuse this optimization as proof of safe
source removal. Configured cloud compatibility bypasses the scan.

## One copy attempt

`copy_file_once` resolves the destination first. A skip avoids opening the
source. The first attempt gets its length, times and version information
from the handle it reads. The retry path can reopen the file only after
checking the earlier observations. Destination planning also separates
direct writes from staged promotion and distinguishes a fresh copy from
a replacement.

```mermaid
flowchart TD
    A[Resolve destination] --> B[Open and identify source]
    B --> C[Acquire exclusive stage or validate kept data]
    C --> D[Write data and recheck source]
    D --> E[Handle streams and attributes, flush and verify as required]
    E --> F{Final destination confirmed?}
    F -->|Uncertain| G[Keep evidence and report the item]
    F -->|New copy confirmed only by content| H[Report success without Undo ownership]
    F -->|Owned result| I{Move?}
    I -->|No| J[Finish copy]
    I -->|Yes| K[Protect destination, flush final name and check source]
    K -->|Safe| L[Remove source]
    K -->|Check failed| M[Keep source and report both paths]
```

The diagram covers staged writes. A same-volume rename, a link and an
explicit direct write have different entry and completion paths.

`FileCopy::begin_stage` gets a lease. `FileCopy::write_with_retries` keeps
it across attempts unless an unsafe server write requires a new staging
object. `PartialState::select` decides what can be reused.
`copy_file_attempt_versioned` keeps the source alive through the final
checks. A successful attempt returns a byte count, a source version and
the open destination handle. `FileCopy::finish` handles cancellation,
publication, the additional move flush and the lease outcome.

### Retry boundaries

[Failure classification](../../crates/sumafile-transfer/src/reliability.rs)
separates retryable I/O, busy handles, conflicts, permanent errors and
uncertain outcomes. On Windows, 32 and 33 indicate sharing and lock
violations. The transient list includes 21, 54, 64, 121, 170, 995, 1117,
1231, 1450 and 1453, as well as portable timeout and connection errors.
A write reporting 39, 112 or 1295 stops admission of new files. Reaching
a publication boundary changes the decision. A dropped connection can
make the rename outcome unknowable even for a normally transient code.

The retry pacer doubles waits through a factor of 16 and caps each at
60 seconds. A copy attempt and a final rename have separate budgets.
See [tries and rounds](../TRANSFER_TUNING.md#tries-and-rounds).

### Data paths

- Small files use a single stream and can fit in one exact-size buffer.
  Larger buffered files can overlap reads and writes. A reopened source
  must still match the original observations.
- Pre-allocation uses the file size only when the normal file exceeds one
  buffer. A multistream writer reserves the extent before writing ranges.
  Logical file length cannot prove the absence of holes.
- Unbuffered I/O uses sector-aligned transfers and an ordinary handle for
  a tail shorter than a sector. Verify that the extra source handle
  identifies the original. An unsupported first operation can fall back.
  An uncertain write can force a restart on the ordinary path.
- With at least 64 KiB left and eligible endpoints on one SMB server,
  server-side copying can move bytes in requests of up to 16 MiB. A
  multi-range refusal can lead to a single-range attempt. A definite
  refusal can resume through the client at the confirmed offset. The
  service remembers a refusal for the share pair for five minutes.
- A short or lost server reply or wrong final length can leave a remote
  write in progress. Relinquish the stage and acquire a fresh identity
  before writing from byte zero. This switch does not consume a file try.
  Failure to release or recreate the stage can itself require a retry.
  Server-side copy is disabled for verification and configured mounts.

### Checks and metadata

Fresh verified copies compute a BLAKE3 fingerprint while reading, flush the
staged file and read it back. Unbuffered read-back is preferred. A provider
that rejects it can require a cached read. The service logs that fallback
once per task. A content mismatch invalidates suspect data. Mounted
decision and lost-reply checks also use SHA-256 for their separate purposes.

Copy supported alternate streams and extended attributes before completion.
Windows owns the `$KERNEL.` namespace. A destination without support requires
the user’s decision for each source/destination pair. A full volume or
locked stream cannot be treated as a lack of filesystem support. EFS
encryption has to be established while the staged file is empty. Applying
read-only attributes comes after verification so a failed check can retry.
If timestamps are unsupported, the service can apply attributes separately.

### Resuming a partial file

A resumable file starts at 64 MiB. [resume.rs](../../crates/sumafile-transfer/src/resume.rs)
defines the byte and time thresholds. An ordinary checkpoint requires both
64 MiB of additional work and 15 seconds. A completed flush precedes the
checkpoint line. A source read failure or a final rename refusal can allow
a separate save of completed work. A failed write or flush cannot extend
the trusted prefix.

The flush pacer starts at 16 MiB and stays between 4 and 256 MiB. It estimates
fixed request time from consecutive flushes of different sizes. Its target
is the larger of 250 ms and four times the estimated fixed cost. A full
step can double when the projected time fits. A slow step shrinks according
to the measured byte rate. The initial samples can deliberately vary the
step to estimate overhead. Intermediate flushes update neither the saved
offset nor the block fingerprint.

| Evidence | Reuse decision |
| --- | --- |
| Fresh stage | Begin at zero. |
| Read interrupted in this attempt sequence | A copy may continue from bytes already written to the owned stage. |
| Destination data in doubt | Discard the suspect suffix or restart if no checkpoint proves a usable prefix. |
| Verified copy with saved fingerprints | Read back saved blocks. Rewrite from the first mismatch. Without fingerprints, compare retained bytes to the source. |
| Mounted verified transfer | Check retained data against the source as well as available fingerprints. |
| Reopened or unproven stage | Require identity and content evidence before trusting bytes. A changed identity cannot grant ownership by name. |
| Resumed move | Check current source identity and change stamp where available. Prove retained bytes before removal. A verified move needs a whole-content check against the current source. |

Parallel checkpoints record completed ranges by stream. A compatible writer
can resume those ranges. A return to a single stream continues from the
first gap. On takeover the service changes the generation under the record
lock. A stale UI row cannot discard another job’s newly claimed progress.
Explicit deletion and expiration must still preserve a potential last copy.

## Ownership and recovery

See [temporary names](../TRANSFER_TUNING.md#what-a-transfer-can-leave-in-a-destination-folder)
and [manual cleanup](../TRANSFER_TUNING.md#deleting-leftovers-by-hand)
before inspecting artifacts.

### Record lifetime

A short file normally shares its folder’s locked record. The service creates
the stage exclusively, obtains its identity and appends a line with the
source, destination and stage. This first line need not be durable before
the data write. A line that identifies an original about to move aside
must be durable **before** that operation. The distinction affects both
recovery and performance.

A folder record rotates around 256 KiB. Up to 64 recent folder records
remain open in the pass cache. Appending serializes the write. The code
releases the write lock before flushing, preferentially opening another
handle to avoid serializing later writes behind synchronous I/O. If that
open fails, the original handle performs the flush. When diagnosing a
merge, include this flush in publication time even if copied-file flushing
is off.

Links, direct writes, same-volume replacement moves and resumable files
can need individual records. In direct mode the service persists the
record before writing data under the final name. After the writer closes,
the service checks that the file still has its recorded identity. Removing
the record confirms completion. If removal fails, the service attempts to
persist a completion mark. If both fail, the result is uncertain. Recovery
preserves an unconfirmed file at or above the recorded target length for
inspection. A direct write has no checkpointed stage. A move never uses
the copy task’s direct-write option.

The app’s `transfer-queue` describes saved user requests. The service’s
`transfers\<task ID>.open` lists destination folders for recovery.
The two serve different purposes. A pass can update its open list at
one-second intervals. A move must settle its folder evidence before
retiring a source. The origin description has a 16 MiB encoded budget.
If the selection cannot be represented safely, automatic continuation
can be unavailable even when folder cleanup remains possible.

[Startup recovery](../../crates/sumafile-transfer/src/interrupted.rs)
reads up to 64 MiB of an open list. A list can survive an offline drive for
up to 30 days. A missing or expired list does not authorize deleting files
by suffix. A later job can still find records in its destination.

New Windows lists with drive letters use version 3. The [media binding](../../crates/sumafile-transfer/src/open_list/media.rs)
records a digest of the volume GUID and format serial for each local drive
in the destination and saved selection, including compact and paired paths.
Recovery checks the bindings before probing a folder. A missing or different
volume keeps the list pending and reports the destination once. An explicit
retry with the same task ID also has to pass this check. A replacement disk
can contain a valid journal with exactly the same names.

Version 1 and 2 lists keep their original path-based behavior. Older services
skip version 3 during startup recovery. A remote drive letter records only
the remote drive type. Share remapping, mounted subdirectories and swaps
during an active file operation need separate checks.

### Publication and replacement

New local Windows files generally rename through the open staging handle.
A confirmed refusal may allow a path fallback after checking the stage.
A sharing violation uses the rename retry budget. A failed transport
response cannot establish a refusal. A new file on a configured mount
closes the writer before exclusive publication.

Replacement closes the writer before a path rename. The existing object
can go to the Recycle Bin after the service persists that intent. If a
working bin refuses it, the operation fails. With no usable bin or with
recycling disabled, the normal path journals a backup, moves the original
aside, installs the staged file, checks the recorded identities and removes
the backup. A confirmed install failure can restore the original. A missing
reply or failed restoration requires preservation and review.

FAT, FAT32 and exFAT can change file IDs on rename. Before moving a
backup aside, the journal records content hashes for both the original
and incoming file. This costs additional full reads on these volumes.
Replacement records use versions 5, 6 and 7 for ordinary, folder and
resumable work respectively. Recovery holds the files open while checking
their contents and acts on the verified backup handle. Older size-only
records, missing evidence and mismatches leave the files for review.
An unresolved replacement in an interrupted job also blocks replay of the
parent move. This applies even if only the backup survives or a later
checkpoint follows the damaged record.
If the volume or required metadata cannot be read, the service stops
before starting the replacement.

A same-volume replacement move has its own swap record. Under the narrow
conditions accepted by the move path, including a full disk that prevents
record creation, an atomic replacement can avoid the gap between two
renames. A live swap record cannot be bypassed that way.

An unclear rename of a fresh regular copy permits a content check only
when the expected devices remain, the stage is gone and both regular files
are stable. A matching destination is a successful copy without a claim of
ownership. Such an item must stay out of Undo and must never justify
removing a move source. Uncertainty about a replacement or move prevents
automatic replay. Independent items can still continue.

### Source removal

A single-writer move on stable-ID storage can retain the protected Windows
handle through publication, the final flush and source deletion. If the
destination must reopen, the service protects it and compares content
before removing the original. Failure to reopen or flush leaves the source.
The service can temporarily clear a read-only attribute to open the file
for a final flush, then restore it through that handle.

FAT-family volumes can renumber files after a rename and reuse directory
entry IDs. The service must validate the published object. A volume that
cannot supply a suitable source change time can require another full read.
Do not infer safety from length and last-write time alone.

### Recovery decisions

- A writer checks an existing destination before using it. Startup recovery
  also checks unlocked open lists, including folders with no current writer.
  A disconnected location can defer cleanup until a later launch.
- The reader rejects locked, oversized (over 4 MiB), unreadable or
  out-of-folder records. It can skip torn lines. A record with no complete
  line may be reclaimed by a new owner or age out. No record authorizes
  deleting a source.
- Restore a recorded backup if its name and identity match and the original
  name is free. If the expected new file owns the final name, the backup
  can be removed. Keep evidence if another object took that name. FAT
  recovery uses the recorded original length and modification time with
  two-second tolerance, the new length and the state of the other names.
- A recycled original can remain in the bin after interruption. Recovery
  can report its earlier disposition. The report cannot establish that
  the bin still contains it.
- A full-length staged move can be the only surviving copy. Check the
  recorded source version and content before discarding it. When safe,
  recovery can finish the rename into a free name. Hidden moves additionally
  record a digest so recovery can verify completed hidden content. Lacking
  evidence, preserve the stage and record.
- An orphaned name alone is insufficient. Startup has additional task and
  origin information. For a move with an unknown source or unproven
  prefix, preserve the file. Shortened staging names can prevent exact
  reconstruction. Recovery should remain safe on a second pass.

## Route limits

On Windows the service considers all selected sources and targets,
including destinations in targeted retries. It resolves mapped drives,
volumes, shared physical disks, transport, media, cloud hints and
connection cost. Automatic decisions rely on local information. No
synthetic write probe runs against a destination.

The first applicable row determines the route’s starting ceiling and
upper bounds across both file lanes. Policy, memory and saved route limits
can reduce these numbers. Explicit mounted-cloud compatibility separately
enforces one file and one scanner per side.

| Route | Initial files at most | Maximum files | Scanners per side |
| --- | ---: | ---: | ---: |
| Shared rotating or optical storage | 1 | 1 | 1 |
| Metered or cellular | 1 | 2 | 1 |
| Same server across one or more shares | 1 | 2 | 1 |
| Cloud files or rotating storage | 1 | 2 | 1 |
| Confirmed local RAM or virtual storage paired with RAM, virtual or solid-state storage | 6 | 8 | 6 |
| Unconfirmed or unknown storage | 1 | 2 | 1 |
| Wi-Fi or tunnel | 1 | 4 | 2 |
| Network with uncertain capacity | 1 | 3 | 1 |
| Recognized unmetered wired network | 2 | 8 | 3 |
| Other constrained storage, including USB | 1 | 4 | 2 |
| Shared local storage | 2 | 8 | 3 |
| Independent solid-state storage | 8 | 32 | 32 |

For mixed selections the service can group work by source. It allows
active writes to finish before switching limits. Scanners shared across
the selection keep the cautious setting. A confirmed device change stops
the job. A loss of reliable identity reduces concurrency while retaining
the last confirmed IDs. Route checks normally refresh every five seconds.

### Two levels of feedback

The route controller sets the upper bound. The file and scanner controllers
request work within that bound. Their thresholds serve different purposes.

1. **Route feedback.** A retry or high p95 I/O latency can halve the
   admitted count. The thresholds are 250 ms for metadata work and
   500 ms for reads or writes. Two stable windows can admit one extra
   worker. A trial needs a rate above 103% of the comparable baseline and
   latency no greater than twice the previous value or 32 ms, whichever is
   larger. Without that evidence the extra worker is removed and the
   controller waits six windows before another trial.
2. **File feedback.** With automatic arrival order, files under 1 MiB use
   a small-file lane measured in completed files/s. Larger files use
   bytes/s. A selected sort order or Custom mode uses one queue. An idle
   lane releases its share. With only one eligible slot, the older item
   wins. Only one lane probes a new count at a time.

The initial file-count proposals below precede resource checks. Remembered
measurements and the dedicated small-file lane can change the proposal.
For example, Automatic may propose eight workers on a network share but
the same-server route initially admits only one.

| Slower endpoint | Conservative | Automatic, large / small | Maximum throughput, large / small |
| --- | ---: | ---: | ---: |
| Rotating disk | 1 | 1 / 2 | 2 / 2 |
| Optical | 1 | 1 / 1 | 1 / 1 |
| Removable | 1 | 2 / 2 | 4 / 4 |
| Network | 2 | 3 / 8 | 6 / 12 |
| Solid-state | 2 | 6 / 16 | 8 / 24 |
| Unknown | 2 | 4 / 12 | 8 / 16 |

The separate small-file controller can request 16 workers in Automatic
or 24 in Maximum throughput on a latency-bound route. With the default
ceiling of 16 it can propose up to 32 for that lane. An explicit nondefault
ceiling, the route controller and memory limits can all reduce that request.

The lane controller needs a sufficiently busy sample. It ignores empty
windows and normally requires at least 85% occupancy. A file-count window
targets 32 completed items. A byte-rate window considers moved buffers
and bytes. Repeated evidence matters more than a single slow write.
An upward trial adds roughly half the current count, at least one, and
normally needs at least 8% gain. A lower limit can be retained at 95%
of the best rate. Pauses, retries, changes of route and underfilled queues
can invalidate a comparison. Short jobs may finish before a decision.

Source listing and destination preparation have independent limits.
A source scanner blocked by a full work queue does not count as actively
reading. A listing retry can reduce just that side. The shared scanner
pool tops out at 32 threads. A pass cannot grow beyond its starting
pool by changing the setting midway.

### Memory and sharing

The scheduler accounts for copy buffers separately from selection and
directory bookkeeping. An ordinary file uses one buffer when it fits,
otherwise three. A multistream file reserves at least three and enough
for the funded streams. Per-file allowance adds 128 KiB. For example,
three 4 MiB buffers plus 128 KiB permit 21 such reservations within
256 MiB before the worker and route caps apply.

The service-wide limit is 512 MiB including cached buffers. The buffer
cache keeps up to 64 MiB and 32 entries. Exact-size small-file buffers
are not cached. In low memory the route controller can cap a task at
32 MiB, 512 KiB per buffer and one active file. Custom bypasses automatic
count selection but remains subject to memory, device and explicit caps.

Participating local processes coordinate through per-user file locks.
Resource requests cover endpoints together. The busiest routes can admit
one job, others up to two. A process exit also releases its locks. Rate
limits count logical bytes, including server offload. Other devices and
unrelated processes can still contend for the network.

## Policy storage

The app writes defaults and overrides. The service consumes them and
records eligible learning in the `settings` table of `metadata.db`.
See [application data resolution](ARCHITECTURE.md) and the
[UI policy model](../../src-winui/SimpleFile.Core/TransferPolicy.cs).

| Key | Contents and retention |
| --- | --- |
| `transfer.policy` | Shared JSON settings. Save overlays changed fields unless the user resets the form. |
| `transfer.overrides.v1` | Per-pass snapshots. Up to 32 entries, prioritizing active jobs. On update, inactive entries aged 24 hours or more can expire. |
| `transfer.learning.v1` | Up to 64 routes and 64 scanner histories. Entries expire after 30 days. A forgotten route can be learned again by a running job. |

Policy fields use camelCase. The stored names matter for compatibility.

| Group | Fields |
| --- | --- |
| Admission | `mode`, `manualConcurrency`, `maxConcurrency`, `bandwidthMib`, `maxBacklog`, `orderBy` |
| Scanning | `checkers`, `checkersSource`, `checkersDestination` |
| Data paths | `bufferSizeKib`, `memoryBudgetMb`, `multiThreadCutoffMib`, `multiThreadStreams`, `preallocate`, `directIo`, `serverSideCopy`, `mountedCloudFolders` |
| Integrity and recovery | `checkMode`, `verifyContents`, `inplace`, `flushOnClose`, `recycleReplaced` |
| Retry | `lowLevelRetries`, `highLevelRetries`, `retrySleepMs` |

`policyVersion` is 3. Older or unversioned settings default to flushing
off because previous saves cannot distinguish an explicit choice from
the earlier default. Version 3 retains the choice. Missing `verifyContents`
falls back to the legacy checksum decision. Current UI controls separate
comparison from verification. A persisted global `inplace` value cannot
enable direct writes for future jobs. Numeric values normalize to policy
bounds. `manual` corresponds to Custom.

Learning keys distinguish direction, operation, endpoint identities,
filesystem, connection and cost, verification and file class. A mapped
drive and its UNC form can match. The value stores a hashed key, count and
time. A successful, unconstrained sample can seed later limits. Retries,
pressure, failure, cancellation or uncertainty invalidate file learning.
Offloaded bytes cannot establish client streaming throughput. Scanner
learning is separate by endpoint and role.

For a concrete route use [calibration](TRANSFER_CALIBRATION.md). For
safety and performance evidence see [transfer validation](TRANSFER_VALIDATION.md).
