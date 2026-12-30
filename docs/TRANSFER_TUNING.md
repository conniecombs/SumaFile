# Transfers

Use the [illustrated transfer guide](TRANSFER_GUIDE.md) for a first copy,
screenshots and [all control names, defaults and ranges](TRANSFER_GUIDE.md#every-setting).
This reference explains which settings apply to a job, what SumaFile checks
and what to do when a result is uncertain.

| Task | Go to |
| --- | --- |
| Change speed or memory use | [Settings](#settings) · [Scheduler](#how-the-scheduler-decides) · [Limits](#limits) |
| Copy through a provider | [Mounted cloud folders](#mounted-cloud-folders) · [FTP, FTPS and SFTP](#ftp-ftps-and-sftp) |
| Check existing data | [Compare](#comparing-before-copying) · [Saved scans](#going-on-with-a-copy) · [Check modes](#check-modes) |
| Protect an original | [Metadata](#how-a-file-is-copied) · [Conflicts](#conflicts-and-their-answers) · [Moves](#moves) |
| Recover after a stop | [Checkpoints](#checkpoints) · [Recovery](#recovery) · [Unconfirmed results](#when-the-final-file-is-uncertain) |
| Investigate a problem | [Drive waits](#a-drive-that-drops-out) · [Retries](#failures-and-retries) · [Report](#saving-a-transfer-report) · [Logs](#where-failures-are-recorded) |

## Where the settings are

- **Settings → Transfers → Save** and **Transfers → Transfer defaults → Apply**
  edit the same defaults. Open **Advanced options…** for comparison, recovery
  and performance controls. Expand **Engine tuning** for detailed limits.
- **Transfers → Details → Options** opens **Task transfer options** for one
  pending or active local job. Changing a value and choosing **Apply** saves
  a complete set of options for that job. **Use defaults** restores live
  tracking of the shared settings.
- Archive and remote jobs use their plugin’s settings. Close any other
  SumaFile dialog before opening transfer options.

## Settings

The [settings tables](TRANSFER_GUIDE.md#every-setting) list every field.
Use these controls to address common bottlenecks.

| Setting | Default | Range | Effect |
| --- | --- | --- | --- |
| Bandwidth limit (MiB/s) | Unlimited | 1–1,048,576 | Select **Limit bandwidth** to cap data movement. 1 MiB/s is 1,048,576 bytes/s. |
| Files at once | 4 | 1–32 | Fixed request in Custom mode. Route, memory and worker caps still apply. |
| Most files at once in automatic modes | 16 | 1–32 | Caps Custom too. A request for 32 with a ceiling of 16 can run at most 16. |
| Folder scanners | 8 | 1–64 | Source and destination listings. At most 32 per side. |
| Stream buffer size (KiB) | 4,096 | 64–65,536 | At the default, network and cloud transfers normally use 512 KiB. |
| Copy buffer budget (MiB) | 256 | 16–512 | Per-task limit. A lower value can reduce parallelism. |

Saving shared settings updates only fields you edited. A reset followed by
**Save** writes every field on that page. **Apply** without edits leaves
a job that follows defaults attached to them.

| When a change takes effect | Settings |
| --- | --- |
| During the current pass | Mode, worker limits, bandwidth, buffer budget and scanner counts within the starting thread pool. The service normally rereads policy every five seconds and on I/O retries. |
| As each file starts | Comparison, verification, writing directly, allocation, flushing, recycling, buffers, streams and per-file retry policy. An active file can finish under its earlier settings. |
| At the next pass | Queue capacity, transfer order and number of retry rounds. Start a new job for a changed mount list. |

## Modes

**Automatic** adjusts file and scanner counts to observed performance.
**Conservative** starts with fewer workers and caps both files and
scanners per side at four. **Maximum throughput** tries higher counts
within the applicable limits. **Custom** requests fixed counts. None of
these modes sets a byte rate. See [how the scheduler decides](#how-the-scheduler-decides).

## Mounted cloud folders

For a filesystem such as rclone inside a mapped drive, add the mount root
under **Advanced options… → Recovery and compatibility**. Use up to 32
absolute drive or UNC paths, one per line. For `X:\Pictures` and
`X:\sync\Cloud\Pictures` on different storage, list only `X:\sync\Cloud`.

Matching ignores case, respects path components and checks mapped-drive
aliases at startup. The rule covers subfolders and a selected parent that
could enter the mount. The whole mixed job uses one file and one scanner
per side. Separate unrelated paths into another task to use normal limits.

- Data travels through this PC. SumaFile disables server offload, uncached
  I/O, pre-allocation, parallel streams, direct writes and saved folder
  scans. A configured bandwidth cap still applies.
- The service stages, flushes and verifies each file. It checks resumed
  data against the source. Moving across the boundary uses verified copying
  before source removal, even under one drive letter.
- For regular files, the ordinary copy decision and **Replace if the files are different**
  compare SHA-256 digests. The newer-file rule still uses modification time.
  Replacement also checks that the destination version still matches.
- A new copy to a mount closes its writer before trying an exclusive rename.
  [An unclear reply](#when-the-final-file-is-uncertain) can require another read.
- For new regular files without resumable checkpoints (normally under
  64 MiB), the desktop keeps the ownership record on this PC. This saves
  the mount from uploading and downloading a changing `.state` file.
  The `.sumafile-partial` data file still goes through the mount. Moves,
  replacements and resumable files keep their destination records.

**Read-back can download online-only data.** It establishes what the mount
can return at that moment. Confirm the upload with the provider before
removing your originals.

Two folders under one network share can use different storage. Windows
may see only the file server. A mount behind it can queue a file locally,
then wait for a separate upload or retry. A full queue can stall even
after the server has accepted all the bytes. A faster LAN or more copy
workers may make little difference. Check the mount's pending uploads
and the provider's completed files before repeating a stalled transfer.
Keep any uncertain files and their recovery records together for review.

## The check before a transfer starts

The service estimates available space, checks the filesystem’s file-size
limit and requests permission to add a file without creating a probe file.
It walks the selection without following links. The initial count has a
two-second budget between operations. A blocked Windows call can run longer.
The initial UI wait is up to five seconds. “At least” means a partial count.

Where available, allocation units count per file. For example, 1,000
one-byte files can occupy nearly 4 MiB on a volume with 4 KiB units.
Compression, metadata, concurrent writes and resident or sparse data can
change actual use. A replacement can need space for both versions during
staging. Recycling the original also retains its storage. The check reserves
no space.

**Cancel** is the default. **Continue anyway** accepts the warning. The
service still enforces these limits.

- The service enforces a file-size limit of 4 GiB minus one byte on FAT32,
  FAT16 and FAT12. Smaller volumes can run out of space sooner.
  Oversized files fail before writing. Other files can proceed.
- **A full destination stops the task.** When a write hits a disk or quota
  limit, no further files start. Inspect results and compare the original
  selection with the destination after freeing space.

A retry or continuation can check remaining space again unless you already
accepted a space warning for the job. It credits known saved prefixes only
for matching paths. A same-volume rename usually needs no space for file data.

## Comparing before copying

**Send to → Compare with other pane…** reads both trees without copying,
deleting or running recovery. The preview always uses size and modification
time. A later copy uses the active [check mode](#check-modes).

| Preview | Meaning |
| --- | --- |
| Missing at the destination | No corresponding entry. An unfinished partial does not count as the final file. |
| Different size | Same name, different length. |
| Same size, other time | Times differ by more than two seconds or a timestamp is unavailable. |
| The same | Equal length and times within two seconds. No byte comparison. |
| In the way | The types conflict or a link intervenes. The comparison stops at that entry. |
| Only at the destination | No corresponding source. An extra folder counts once. SumaFile’s own transfer records are excluded. |
| Could not be read | A folder listing failed. A gap in the results is not evidence that the files are missing. |

The preview treats names that differ only by case as the same. **Show which**
shows up to 100 paths per category. Inspect each selected source and both
space estimates. A copy that could exceed available capacity asks for confirmation.

- **Copy missing files** skips existing files.
- **Copy missing and different files** allows replacement under the current
  comparison rule. An older file can overwrite a newer one.
- **Close** leaves both trees untouched.

Neither copy deletes destination-only files. Always review the direction
and deletion list separately when using mirror sync.

## Going on with a copy

A comparison can save the folders it finished. A copy can do so when
**Flush to disk before finishing each file** or **Verify copied contents before finishing**
is on. Ordinary copies with both options off and moves save no scan.
A saved scan describes folders, separate from [file checkpoints](#checkpoints).

A compatible scan can skip finished folders for seven days from their
last inspection. A new copy asks first. **Read everything** is the default.
**Skip finished folders** avoids reading them, so additions at the source
or deletions below a skipped destination can go unnoticed. Choose a fresh
scan whenever either tree might have changed.

Retries, continuations and copies launched from a comparison can reuse
compatible results automatically. A scan only avoids work. It grants no
permission to replace or delete files. Progress totals cover the part of the
tree actually visited. See [scan compatibility](development/TRANSFER_ENGINE.md#saved-scans).

## How a file is copied

Ordinary copies use a temporary file in the destination folder.

1. SumaFile opens the source, captures its size and times and records
   ownership of an exclusively created temporary file.
2. It writes the data, rechecks the source for changes and handles
   supported Windows metadata.
3. It flushes the data when required, verifies contents if enabled and
   applies times and attributes.
4. It renames the complete file into place. A new name must still be
   free. [Replacement](#conflicts-and-their-answers) needs a separate decision.

By default, Windows can still hold data in its cache after a successful copy.
Power loss or unsafe removal can leave a file with the expected size and
time but missing data. Enable flushing or verification for critical copies.
After an interruption, use **Contents, read in full** to check suspect files.
See the [integrity rules](INTEGRITY_RULES.md) for the safety checks.

Copies inherit destination permissions and compression policy. SumaFile
attempts to preserve creation, access and modification times, read-only,
hidden, system and indexing attributes, alternate data streams and
extended attributes other than system-managed `$KERNEL.` entries. Some
filesystems cannot store every time or attribute. Check `service.log`.
An EFS-encrypted file must remain encrypted. If Windows cannot arrange
encryption before writing, the file fails.

**Some Windows metadata won’t transfer** means the destination cannot store
a stream or extended attribute. That can include the Windows download warning.
**Skip these items** keeps the source intact. If you accept the loss, check
both paths and select specific pairs. **Select all matches** includes other
pages. Clear any filter before choosing **Copy selected** or **Move selected**.
A move without this metadata discards it permanently. The decision covers
only the selected pairs in this job. Locked streams and I/O errors still need
attention.

### Folders

New folders appear as the scan reaches them. SumaFile applies folder times
and attributes after the files finish. Cancelling can skip this step. A
new folder also receives supported streams and extended attributes.
An existing folder retains its metadata during a copy merge. A move leaves
the source folder in place if its metadata conflicts or cannot be checked.

Symbolic links and junctions retain their targets, including dangling ones.
SumaFile copies the link itself without traversing the target. It rejects
junction creation on a network share and skips traversal of a drive mounted
inside a folder.

### When the destination exists

Same-name directories merge. New names are added and destination-only
items stay. A repeated copy normally skips equal files. A first-pass move
can prompt even for equal files because it would remove the source.

#### Compared from two listings

When size and time or size alone can decide a match, SumaFile can use the
two folder listings without opening each file. A listing can become stale
while other programs write. A new copy still requires a free final name.
Choose a content comparison when metadata alone is unreliable.

#### Conflicts and their answers

**Skip** preserves the existing item. **Keep both** uses a free numbered
name. **Replace** allows the incoming version to take the old name.
The newer rule requires a modification time more than two seconds later.
The different-files rule follows [check modes](#check-modes). Neither rule
can replace a file with a folder or vice versa. Check the direction before
applying one answer to remaining conflicts.

Recycling defaults to on. A working bin receives the original first.
If an available bin refuses the file, replacement stops. On storage without
a usable bin, or with recycling off, SumaFile normally moves the original
to a temporary backup and removes it after confirming the new file.
A recorded backup can help [recovery](#recovery) after a stop. It is
short-lived. Keep an independent copy of anything you must be able to restore.

A replacement rule for the entire pass can disable Undo for the whole
operation. [Undo limits](TRANSFER_GUIDE.md#commands-and-shortcuts)

### Moves

On one volume, a free name usually allows a single rename. The original
object keeps its permissions and metadata. A merge or a cross-volume move
can proceed one file at a time. For a move that copies data, SumaFile
flushes before and after the rename and checks the source before removal.
If it must reopen a regular destination, it can lock and compare both files
in full. A change or failed final flush can leave both copies in place.

At the end, SumaFile removes empty source directories from the bottom up.
A skipped, failed or newly added item can leave its directory behind.
Resolving an individual conflict later can leave an empty parent directory.
Check both ends after a partial move.

### Large files in several streams

Set **Streams per large file** to at least 2. Eligible files must meet
**Multi-thread cutoff**, span at least two buffers and reside on eligible
local fixed storage at both ends. Verification, cloud or virtual storage
and uncached copying rule out this path. A single-stream partial stays
single-stream. The memory budget can reduce the requested count.

### Pre-allocation

With **Pre-allocate disk space** enabled, the service requests space for files
of at least 64 KiB that exceed one buffer. Multistream writes require the
full extent. A reservation attempt does not guarantee free space.

### Large files past the Windows cache

**Bypass the Windows cache for large files** requests unbuffered I/O for
files of at least 64 MiB starting at byte zero. It can reduce cache pressure.
It can also slow writes. A short final sector uses ordinary I/O. Unsupported
drives can fall back to the buffered path. Compare the
[uncached benchmark](development/TRANSFER_BENCHMARKS.md#measuring-a-transfer)
on the intended drives before enabling it routinely.

### Copies inside a file server

**Let a file server copy between its own folders** allows eligible SMB
transfers with at least 64 KiB remaining to stay on one server, including
between shares. Mapped letters can qualify. A host name and its IP address
can look like different servers. Verification and mounted compatibility
send the data through this PC.

A refusal can fall back to this PC. An ambiguous write requires a fresh
staging file. Confirmed offload counts against the bandwidth limit. A
length check alone cannot prove identical bytes. Choose verification if
you need that assurance.

### Write directly to the destination

Only individual copy tasks offer this option. Open **Task transfer options**
and select **Write directly to the destination instead of a temporary file**.
A new file appears under its final name before completion. Another program
can see incomplete data. The service records ownership for cleanup, but the
file cannot resume from a checkpoint. A direct write can reach its full
length before completion is confirmed. If recovery leaves one behind,
compare its contents with the source. Replacements always use staging.
Moves and configured cloud mounts exclude direct writes. This option is
independent of bypassing the Windows cache.

## Large files are continued

Files of 64 MiB or more can resume from saved checkpoints. This applies
to eligible local and network transfers using a temporary file.

### Checkpoints

A normal checkpoint requires **at least 15 seconds and at least 64 MiB**
since the previous one. SumaFile flushes the data before recording progress.
Intermediate flushes reduce the amount still in memory. They create no
checkpoint by themselves.

These flushes also occur with the final flush setting off. A fast,
unverified copy can finish without a checkpoint. A verified copy, a move
that writes data and a multistream copy flush at completion. A complete
file waiting for its rename can also be flushed and kept for another try.

To investigate a long pause, open **Settings → Diagnostics**. Set the service
log to **Problems and what was done** for data flushes of 250 ms or longer.
The most detailed level includes shorter ones. Stream and journal flushes
are outside that log. A typical entry looks like this.

```text
simplefile-service info: Flush of a partial file took 812 ms for 16777216 bytes since the last flush [E:\Backup\.film.mkv.0123456789abcdef.sumafile-partial]
```

### When a file is kept, and when it is deleted

| Event | What can be reused |
| --- | --- |
| Read fails or the final rename is refused | Safely written data after a successful flush and record update. |
| Write, flush or verification fails | Only validated data. A retry can roll back to the previous checkpoint or restart. |
| App closes, PC stops or a drive disconnects | The last usable checkpoint. Closing does not wait for another. |
| Source changes | The old data can no longer be trusted. A new copy can start from byte zero. |
| Replacement stops with a backup present | Recovery checks the original and new files before further work. |
| User cancels | SumaFile discards identifiable, disposable partial data. See [Cancel](#cancel). |

Ordinary kept files become eligible for cleanup **7 days after the last checkpoint**.
Cleanup runs at startup or on a later transfer into the folder. A file that
might be the last copy of a moved item stays protected regardless of age.

### How a kept file is found and continued

Retry, Continue or a new copy of the same source to the same destination
can find the saved record. The source and partial file must still qualify.
When verification requires it, the service checks saved blocks or compares
the retained bytes with the source. A resumed move must prove the retained
data before deleting the original. A change of identity, missing proof or
a gap between completed ranges can force extra reading or rewriting.

### In the Transfers window

A row can say “2 files can be continued (3 GB kept)”. Use **Retry** for
pending work or **Retry failed files** for specific eligible failures.
**Clear completed** retains rows with kept files. Check the **Remove**
tooltip. It can discard resumable data. Removing an unconfirmed report
preserves recovery files. At startup **Delete kept files** can discard the
partial data without removing the saved transfer request.

### What is not continued

Files under 64 MiB, direct writes and transfers without usable checkpoints
can restart at byte zero. Server offload and the FTP/SFTP plugin have
separate retry paths.

## What a transfer can leave in a destination folder

| Name pattern | Purpose |
| --- | --- |
| `.<name>.<hash>.sumafile-partial` | Staged data awaiting completion or rename. |
| `.sumafile-transfer.<hash>.<number>.sumafile-partial.state` | Shared ownership record for files in one folder. |
| `.<name>.<hash>.sumafile-partial.state` | Individual ownership record, sometimes with checkpoints. |
| `.<name>.<process>.<number>.sumafile-replace-backup` | Existing destination moved aside while replacing it. |

The hash has 16 hexadecimal characters. SumaFile hides dot-prefixed names
in normal listings. Other programs can show them. An interrupted task can
also leave `transfers\<task ID>.open` in application data.

For [new mounted-cloud copies](#mounted-cloud-folders) with local records,
look under `%LOCALAPPDATA%\SumaFile\transfers\<task ID>.cloud\` in the
default profile. Each `.jsonl` receipt names the source, destination and
temporary file. It can contain private paths. SumaFile removes the receipt
on success or confirmed cleanup. If the local record cannot be created,
the file stops before copying data. After an interruption, check the
remaining receipts against the originals and the provider. A local record
alone cannot authorize deleting a remote file or replaying the selection.

### Recovery

SumaFile checks transfer records at startup and when preparing an existing
destination for another transfer. Simply browsing a folder does not trigger
cleanup. Recovery leaves active, mismatched or ambiguous files alone.
A name by itself cannot prove ownership. Recovery never deletes the source.

If the original moved to a backup and its old name is free, recovery can
restore it. If the recorded new file holds the final name, recovery can
remove the backup. A competing file can leave both the record and backup
in place. See [ownership and recovery](development/TRANSFER_ENGINE.md#ownership-and-recovery).

#### Recovery at start

Reconnect the original drives before launching SumaFile. A saved list
directs recovery to the affected folders. A crash can leave subfolders
missing from that list. A later transfer into those folders can find their
records. If a drive remains offline, check it again when available.

#### Continuing an interrupted transfer

Check both paths and the selection. Choose **Continue** on an eligible
startup message, or **Resume selected** in **Unfinished transfers**.
Saved jobs wait for your decision. A new pass checks existing destinations,
can ask about conflicts again and may use saved scans or checkpoints.
A completed task offered only for its kept files resumes just those files.

**Forget** removes the saved job and leaves files intact. A saved job can exist
without any usable checkpoints. An unconfirmed move, sync, workflow or Undo
may require a fresh operation after checking both ends.

#### FAT and exFAT

These filesystems can change a file’s identity on rename and reuse old IDs.
Replacement recovery also uses recorded lengths, timestamps and the presence
of earlier names. FAT local-time changes can prevent recognition of the
original. Inspect any retained backup before proceeding.

### Deleting leftovers by hand

1. Let startup recovery run. Stop all pending writes into that folder,
   including remote downloads. Show hidden files.
2. Preserve partial files, backups and their records together. Check both
   the original and the destination by content. A full length or familiar
   filename alone is insufficient.
3. If a source is gone, preserve the possible last copy separately under
   a new name before attempting repair. Do not overwrite either version.
4. Discard only data you have positively identified as redundant. Deleting
   a record or `.open` list can prevent automatic recovery. When in doubt,
   keep it and inspect the [logs](#where-failures-are-recorded).

## Pause and resume

Pause takes effect between work units. Windows calls already in progress
can finish first. Files stay open. Pausing releases a queue slot but can
still block overlapping paths. **Resume** can briefly put the job count
above the normal admission limit. The pause is excluded from speed and
remaining-time estimates. After restarting the app, use
[Unfinished transfers](#continuing-an-interrupted-transfer).

## When the final file is uncertain

A server can apply a rename and lose its reply. Repeating the operation
immediately could overwrite a file that already arrived.

For a **new staged copy** of a regular file, SumaFile can check the expected
storage, absence of the temporary name, stability and lengths of both files,
their SHA-256 digests and any available original write fingerprint. This
works outside configured mounts too. A match can establish content without
proving who created the file. Undo leaves it in place.

If the result remains unclear, SumaFile records the affected file and
continues independent work. There is no review lock on the share. Active
jobs still protect overlapping paths. A matching digest after an uncertain
rename never authorizes a source deletion or an overwrite.

Compare both folders before another move or replacement. If a service reply
was lost, the entire result can be incomplete. An uncertain sync stops the
plan and needs a new preview. See [remote transfers](#ftp-ftps-and-sftp)
for upload and download behavior.

## A drive that drops out

**Waiting for drive** means a retry is still safe. The service checks the
unavailable root every two seconds without a fixed deadline. The wait
consumes no file try. SumaFile stops assigning new files, hides speed and remaining time, and
keeps the task’s queue slot unless paused.

Reconnect the **original** drive or share. A detected volume change stops
work there. For drives detected as removable or hot-pluggable, SumaFile
requires a serial number at the start and checks it before file operations
and before removing a move source. If the original serial was unavailable,
check the connection and start a new transfer. Other endpoints rely on
Windows information and periodic checks.
Polling cannot detect every swap immediately. Do not change media during
a transfer.

After restarting, new recovery records also check the local volume identity.
If another disk takes the letter or the original was reformatted, recovery
leaves the transfer pending. Reconnect the original volume at its original
letter and restart SumaFile. A saved list can expire after 30 days.

An eligible retry can reuse a validated checkpoint. A lost rename reply,
a link or a direct write can require a separate decision. Reconnecting
does not resolve an [uncertain final name](#when-the-final-file-is-uncertain).

## Cancel

**Cancel** stops remaining work, including paused work. Wait for active
Windows calls and cleanup to finish. Completed files stay. Busy partial
files can require later cleanup. SumaFile preserves unconfirmed results
and possible last copies of moved files. Closing the Transfers window only
hides it. Closing SumaFile preserves eligible interrupted work.

## Failures and retries

An individual failure usually allows independent items to continue.
An unreadable folder can stop a scan. A full disk or exhausted quota can
leave part of the original selection unstarted.

### Which errors are retried

| Failure | Handling |
| --- | --- |
| Temporary I/O or verification error | Retry within the configured budget, unless the final outcome is uncertain. |
| Sharing or lock violation | Up to three attempts while copying, bounded by the configured limit. The final rename gets its own full budget. |
| Conflict | Ask how to handle the name. |
| Access denied, missing or changed source, invalid data, unsupported size | Stop that file. Fix the cause before trying again. |
| Ambiguous final name | Check eligible new copies. Preserve unresolved evidence. |

### Tries and rounds

Defaults allow ten tries per round and three rounds per file, including
the first. Starting at one second, waits double to 2, 4, 8 and then
16 seconds. Nine waits total 95 seconds, excluding I/O. With a custom
base each delay is capped at 16 times that base and 60 seconds.

After a transient failure uses all tries, the file can wait for the rest
of the work before another round. A failed read can preserve progress.
A failed write, flush or verification can invalidate data after the last
safe checkpoint. A permanent error ends retries for that item.

### Retrying failed files

Open **Details → Review results**. **Retry failed files** checks known
source and destination paths again. It excludes successes, unconfirmed
moves, items without identified paths and folders that never started.
Compare the original selection after a full disk or incomplete report.
If two retries target the same destination, a second replacement is refused.
Use **Keep both** or **Skip**.

### How a retried item recognizes what is already there

A retried copy can skip a file matching the [check mode](#check-modes).
A missing file is copied. A different file can prompt again. Explicit
Replace and Keep both choices still apply. An eligible move retry must
compare the contents, protect the destination and flush it before deleting
the source.

## Saving a transfer report

Choose **Save report** on a finished local copy or move before clearing its
row or exiting. Choose a folder for the new file. The JSON includes the job, paths and available pass results.
A failed pass and successful retry stay separate. Large reports can retain
only counts for some passes. Check for that warning and remove personal
details before sharing.

### Where failures are recorded

Under `%LOCALAPPDATA%\SumaFile`, `operations.jsonl` records pass starts and
outcomes, counts, durations and up to 200 individual failures per failed
pass. At 4 MiB it rotates to `operations.jsonl.1`. `service.log` records
warnings, retries, recovery decisions and cleanup problems. It rotates at
1 MiB. [Flush diagnostics](#checkpoints) require more detailed logging.

In `operations.jsonl`, `bytes` is the last progress reading, including
skipped work. A stopped pass can withdraw in-flight work. `peak_bytes`
appears only if an earlier reading was higher. `transferred_bytes` counts
reported writes, including retries and server copies, excluding skips.
None of these fields measures uploads completed by a cloud provider.

When a measured step takes at least two seconds, look for **Slow transfer
calls** in `service.log` after the workers finish. The summary gives the
operation ID for desktop transfers, the mounted-cloud setting for this
pass, and each affected step's count and longest time in milliseconds.
For example, `RouteProbe` checks storage, `SourceOpen` opens a directory,
`DestinationScan` lists a folder and `Verify` checks a file. `ServerKey`
and `ServerUnconfirmed` can reveal delays before falling back from server
copy. `Publish` can include `CloudRename` and `Reconcile` (a check after
an unclear rename). Timings can overlap. Do not add them together or
treat the absence of a summary as proof that every operation was fast.

## Check modes

The **existing-file** decision defaults to size and modification time
within two seconds. **Size only** ignores timestamps and can miss edits.
**Contents, read in full** compares file data. Mounted cloud folders use
[stronger checks](#mounted-cloud-folders) for ordinary matches.

**Verify copied contents before finishing** checks new writes separately.
SumaFile flushes and compares BLAKE3 fingerprints with a destination
read-back. It requests uncached reads where supported. Unsupported storage
can use a cached read, logged once per task. Verification can neither bypass
a provider’s own cache nor establish remote upload completion.

## Progress readout

The percentage uses files found so far. New discoveries can lower it.
Skipped or renamed files count toward completion but add no copied bytes
to the speed. Rewritten bytes contribute to speed again. A failed file
can reach 100% before verification or rename fails. Check the final status.

Speed normally averages eight seconds of writes. **Calculating speed**
appears during startup or a long gap. **Saving to disk** indicates a flush.
**Finishing** can include verification, renames and directory metadata.
Open **Details** for paths, active files, current worker limits and waits.

## How the scheduler decides

### Storage and connection limits

Automatic scheduling considers both endpoints, including mapped drives,
network cost, shared disks, cloud storage and the active connection. It
starts cautiously when Windows cannot identify the hardware. A transfer
between two folders on one NAS starts with one file and may try a second.
[Route ceilings and feedback](development/TRANSFER_ENGINE.md#route-limits)

### Concurrent jobs and overrides

The local service and participating remote plugin processes share resource
reservations for the current user. Other computers and applications can
still compete for the same storage. **Custom** cannot bypass safety checks
or a constrained resource. [Inspect or calibrate a route](development/TRANSFER_CALIBRATION.md)

### Lane tuning within the route limits

The default order lets small files and large files progress together.
SumaFile compares files per second for small items and bytes per second
for bulk work. More workers help only if the storage keeps up. High latency,
transient errors or low memory can reduce parallel work. A sorted order
uses the files discovered so far in one queue.

### The folders read at once

Source and destination listings can have different bottlenecks. The
automatic modes adjust them separately. With **Folder scanners** at 8,
a side can grow to 32 within route limits. A different value sets a
ceiling. In Custom, the per-side fields override the common value when
nonzero. The service uses at most 32 per side.

## Learned settings

Successful, unconstrained automatic transfers can teach a starting value
for later jobs. A remembered value is checked again. Failed, cancelled,
uncertain or rate-limited transfers do not teach a new file count.
The service keeps up to 64 routes and 64 scanner histories for 30 days.
**Forget learned settings** clears them. An active transfer can save new
measurements when it ends.

## Limits

- **Tasks at a time, by drive.** The queue normally starts at most four
  local tasks. Hard disks, removable drives and optical discs admit one
  each. Other volumes generally admit two. Every source and destination
  counts. The service holds up to eight tasks including paused ones.
- **Overlapping paths.** A local writer can block jobs reading or writing
  its tree. A move also waits for readers of its source. Independent copies
  can read the same source.
- **Files and memory.** The service caps work at 32 files and 512 MiB of
  copy buffers across tasks. Each task also has its own budget. Folder
  information and selections require additional memory.
- **Bandwidth.** A limited task stays within its own cap. Together, limited
  tasks share at most the highest cap. Two jobs limited to 10 and 20 MiB/s
  can use up to 20 MiB/s together. Unlimited jobs remain outside this cap.
- **Depth.** SumaFile reports a directory 1,024 levels below a selected
  folder instead of entering it. Other work can continue.

## Where settings and learned values are stored

The `settings` table in `metadata.db` holds shared policy, task overrides
and learned values. Older policy records without an explicit current
flush choice can load with final flushing off. Check the box and save if
you depend on it. [Storage and migrations](development/TRANSFER_ENGINE.md#policy-storage)
· [Application data paths](development/ARCHITECTURE.md) · [Change history](CHANGELOG.md)

## Path handling

The service normalizes repeated separators after the path root and keeps
UNC and extended prefixes. Long temporary names can shorten the filename
portion and add `~` while keeping the suffix and hash. A NAS may limit
bytes as well as characters. SumaFile refuses to copy or move a folder into
itself or a descendant.

## FTP, FTPS and SFTP

The [FTP/SFTP plugin](PLUGINS.md) has separate transfer settings under
**Settings → Plugins → FTP/SFTP connections** or the manager’s **Transfer options**.
Each session transfers one file at a time. Sessions share the plugin limit.
Incomplete remote transfers restart the affected file at byte zero.

- **Downloads** can write a new file directly. Replacements use staging
  and check the original’s identity, length and times again. A changed
  destination or several server names mapping to one Windows name can
  require a decision. Local recycling defaults to on. If the required bin
  refuses the file, replacement stops.
- **Uploads** use a unique temporary name and recheck the existing item’s
  type, length and reported modification time before replacement. Coarse
  timestamps and concurrent writers can still hide changes. Use distinct
  names when several people publish into one folder.

After a lost upload reply, the plugin can reconnect, inspect both names and
check content before removing a backup. An uncertain upload stops the batch.
Independent downloads can continue after an uncertain local write. In both
cases retry is disabled for that batch. Check both endpoints and preserve
reported backups before starting a new transfer.

## Measuring a transfer

Use the [Windows hardware kit](development/TRANSFER_BENCHMARKS.md#measuring-a-transfer)
for local comparisons and [transfer validation](development/TRANSFER_VALIDATION.md)
for paired runs across revisions.

## Paired Windows and Synology measurements

Compare upload, download, same-share and cross-share routes separately.
[Commands and report fields](development/TRANSFER_BENCHMARKS.md#paired-windows-and-synology-measurements)

### Rebuild route validation

[Evidence to collect by transfer path](development/TRANSFER_BENCHMARKS.md#rebuild-route-validation)

### Checks run on GitHub-hosted Windows during the rebuild

[Historical runs and their limits](development/TRANSFER_BENCHMARKS.md#checks-run-on-github-hosted-windows-during-the-rebuild)
