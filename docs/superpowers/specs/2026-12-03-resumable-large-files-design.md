# Large files that can be continued: design

Date: 2026-12-03. Branch: `WorkingBranch`. Status: waiting for the user's
approval; nothing of it is built.

## What is wanted, and why

The user copied several large files from a mounted Google Drive to a
Sync.com folder that lives on a NAS share. After the last file was written
it failed, every file ended as failed, and most were left as temporary files
at the destination. Nothing could be retried or continued: the only way on
was to start the whole transfer again.

The user asked: "Can we treat certain transfers the same way that FTP works?
That way each file is completely resumable at the byte level." Offered three
ways to trust the bytes a stopped file already has, the user chose two:
continue from what was flushed to the drive without reading anything again
(called A below), and, when copies are verified with a checksum, verify what
is kept against fingerprints taken while it was copied (C).

Why it matters: from a cloud drive every byte is a download. Writing again
what was already written is the expensive part of such a failure, and today
SumaFile always does.

What stopped yesterday's transfer is not known: the log files are gone. The
likeliest cause fits what was seen. Another program (the sync client, or a
service of the NAS) had each new file open, so the rename that gives a file
its name was refused, and so was the deletion of the temporary file when the
file was given up. This design does not depend on that being the cause.

## How it works today

* A file is written under a temporary name beside its destination
  (`.<name>.<hash>.sumafile-partial`) and renamed when it is complete. The
  hash is made from the pass's ID, and every pass gets a new ID: the first
  pass, each Retry after the question about failed files, a Continue after a
  crash.
* Within one pass a failing file gets up to 10 tries. A try that follows a
  failure on the source's side goes on where the last one stopped. A try
  that follows a failed write, a failed flush or a checksum mismatch empties
  the file and writes it again from its first byte.
* When its tries are used up the file's temporary file is deleted. A file
  that could not be deleted (another program has it open) is reported as left
  behind.
* Every transfer cleans up the folders it writes into: a temporary file that
  no running pass holds is deleted, there and at the next start of SumaFile.
  The one exception is the only copy of a moved file, which is never deleted.
* After a crash the message at the next start has a Continue button. It
  recognises files that are complete at the destination. Every other file is
  copied from its first byte.
* A task that ended as Failed has no Retry.
* In Checksum mode a file's bytes are hashed while they are read, and the
  copy is read back from the drive and compared. After a try that continued
  a file, the source is read once more in full to get that hash.
* FTP/SFTP transfers have their own code for the remote side and restart a
  file from its first byte.

## Goals

1. A file of 64 MiB or more that stops is continued from where its bytes are
   known to be on the drive, whoever takes it up: a later try or round of the
   same pass, Retry after the question about failed files, Retry on the row
   of a failed task, Continue after a crash, or the same copy started again.
2. A file that was written completely and then failed its check or its rename
   is not written again.
3. What is kept of a file is not read from the source a second time. With
   "Verify copies with a checksum" on, it is verified against what was read
   from the source when it was written, by reading the destination only.
4. A task that failed or was stopped can be retried from its row.
5. Kept files do not stay for ever, and the user can delete them at once.

## Non-goals

* Files under 64 MiB. They are copied again from their first byte.
* Files written directly under their final name ("Write directly to the
  destination"). A half-written file under its real name looks like the
  file; it is deleted when it fails, as today.
* FTP/SFTP transfers. The plugin has its own code for the remote side; it
  can get the same treatment later.
* Files a file server copies between its own folders. Such a copy sends no
  bytes through this PC, and is made again.
* Writing temporary files somewhere else than beside the destination, and
  recognising folders that a cloud client syncs.
* A list of each file's failure reason in the Transfers window.

## Anti-goals

* A continued file that differs from its source.
* Recovery that deletes a file that may be the only copy, or that deletes
  anything it does not delete today.
* Kept files without a time limit, or that the user cannot get rid of.
* A normal copy that is measurably slower for the checkpoints.
* Keeping what the user cancelled.

## Approaches

How the bytes a stopped file already has are trusted:

* **A. What was flushed is trusted** (chosen). The file is flushed to the
  drive at intervals, and a checkpoint is written after each flush. A file is
  continued from its last checkpoint. Nothing is read again. What it trusts
  is the drive's word that a flush succeeded, as every copy does at its end.
* **B. Compare with the source.** What a try of unknown origin does today:
  every kept byte is read on both sides. It is the safest, and it downloads
  the kept part a second time, which is the cost this design is to remove.
  Not chosen as the rule; it stays as the fallback named under Checksum mode.
* **C. Compare with fingerprints** (chosen for Checksum mode). Each
  checkpoint carries a fingerprint of the bytes written since the last one,
  taken from what was read from the source. On resume the kept part is read
  from the destination only and compared. It costs one read of the kept part
  from the destination drive.

How a later pass finds the file (the user handed this to me):

* **By its record** (chosen). A kept file has a record that names its source
  and destination. A pass that is about to copy that source to that
  destination takes the kept file over under the name it has. Passes and
  tasks need no shared identity, and the ownership rule stays what it is:
  SumaFile acts on a file only through a record that names it.
* **By its name.** Temporary files named after the task or the destination
  alone. Not chosen: two transfers to one destination would collide on the
  name, and the app and the service would have to agree on a task identity
  that survives a restart.

## The design

### 1. Checkpoints

A file of 64 MiB or more that is copied under a temporary name keeps a record
of its own, as a file written directly already does. The record names the
source (path, length, modification time), the destination, the temporary file
and its identity on the volume, and it gains a line for each checkpoint.

A checkpoint says: the first `n` bytes of the temporary file are on the
drive. It is written only after the temporary file was flushed, and the line
is flushed too. One is taken

* while the file is copied, when at least 15 seconds have passed and at least
  64 MiB were written since the last one;
* when the last byte is written, together with the flush the file gets then;
* when the file is given up for a reason that leaves its bytes trustworthy
  (see part 2), after flushing what it has.

So what a stop can cost is the last 15 seconds of copying, or 64 MiB,
whichever is more. Checkpoints are taken whatever "Flush to disk before
finishing each file" says; that switch goes on deciding the flush at the end
of a file. A file that is copied in less than 15 seconds gets its only
checkpoint at its end.

A file written in several streams (local fixed drives only) notes at each
checkpoint how far each stream has got, and is continued range by range. A
file read and written past the Windows cache is checkpointed like any other.

### 2. A file that stops is kept

A file with at least one checkpoint is kept, with its record, when

* its tries in a pass are used up, or the pass is stopped (a full drive, a
  drive that came back as another one), or
* SumaFile or the PC stops in the middle of it (a crash, a kill, a power
  loss).

It is not kept, and is deleted as today, when

* the user cancels the task, or
* its source changed while it was copied (the kept bytes are of a file that
  no longer exists), or
* it has no checkpoint yet.

When a file is given up and what it has written is not in doubt (the failure
was on the source's side, or at the check or the rename of a complete file),
it is flushed and gets a checkpoint at its full written length first. When a
write or a flush failed, its earlier checkpoints stand and what came after
the last one is dropped.

### 3. A kept file is taken over

A pass that is about to copy source S to destination D looks, in D's folder,
for a kept file whose record names D and that no running pass holds. It
finds it in the look it already takes at a folder it writes into.

The kept file is taken over when all of this holds:

* the record's source is S, and S has the length and modification time the
  record notes;
* the temporary file is the recorded one (its identity on the volume, as
  recovery checks today) and is at least as long as its last checkpoint.

Then the temporary file is cut to its last checkpoint, the pass holds the
record from here on, and the copy goes on at that byte. The bytes that are
there count as done at once in the task's percentage and size, and not
toward its speed. A file whose last checkpoint is its full length is not
written at all: it goes straight to its check and its rename.

A kept file that does not fit (another source, or a source that changed) is
deleted, and the file is copied from its first byte under a new temporary
name. A kept file that a running pass holds is left alone, and the file is
copied as today.

The tries of one pass follow the same rule. After a failure that leaves the
written bytes in doubt, the next try goes on from the last checkpoint. Today
it starts at the first byte.

### 4. Checksum mode

With "Verify copies with a checksum" on:

* Each checkpoint carries a fingerprint (BLAKE3) of the bytes written since
  the checkpoint before it, taken from the bytes as they were read from the
  source.
* Before a kept file is continued, its kept part is read back from the drive,
  past the Windows cache where the drive allows it, and compared block by
  block with the fingerprints. The file is continued after the last block
  that matches; a block that does not match, and all after it, are written
  again. The source is not read for this.
* A file that fails its check at the end keeps its checkpoints. The next try
  finds the first block that does not match in the same way, and writes from
  there instead of from the first byte.
* When a file was continued, every block is still verified once after it was
  last written: the kept ones when the file is taken over, the new ones at
  the end. No whole-file hash of the source is needed for that, so the
  source is not read a second time. A move goes on reading its source once
  more before it deletes it, as it does today.
* A kept file whose record has no fingerprints (it was written with the
  switch off) is compared with the source before it is continued, as a file
  of unknown origin is today.

With the switch off, a record's fingerprints are not used: rule A applies.

One thing neither A nor C can see: a source whose bytes changed while its
length and modification time stayed the same. No copy that is continued
anywhere can see that without reading the source again.

### 5. Recovery, time limit, deleting

* Recovery (the clean-up every transfer makes in the folders it writes into,
  and the one at start) leaves a kept file and its record alone while the
  record is younger than 7 days, counted from its last line. After that it
  cleans them up as it does any temporary file today.
* The rule for a moved file stands and comes first: a temporary file that
  may be the only copy is never deleted, kept or not, whatever its age.
* The record has a new version number. An earlier SumaFile leaves a record
  of a version it does not know alone, and with it the file it names.
* The service gets one new request, `discard_kept_files { destinations }`:
  for each destination path it deletes the kept file and its record, if no
  running pass holds them. It answers how many it deleted and how many bytes.

### 6. The app

* **The question about failed files.** A failed file that was kept says so
  ("can be continued"). Retry continues it. Skip leaves it out of this task
  and keeps it. Cancel stops the task and deletes what the task kept.
* **Retry on a row.** A task that ended with kept files, whether it failed,
  was stopped, or finished with files skipped, shows how many files and bytes
  can be continued, and has a Retry button. Retry starts the files that are
  left as a new pass through the queue: the failed files themselves when the
  task knows them, otherwise the whole selection the way Continue does today
  (files already at the destination are recognised, the rest is copied).
* **Removing such a row** deletes what the task kept; the button says so.
  "Clear completed" leaves rows with kept files in the list.
* **At the next start.** A transfer that was cut short, or that ended with
  kept files while its row is gone, is named in the message at start. The
  message says how many files and bytes were kept and that they are deleted
  after 7 days, and has two actions: Continue, and Delete kept files. It is
  offered while something the transfer kept is still there.
* The service's report of a failed file gains the number of bytes kept for
  it, and its report at start gains the kept files of each transfer.

### 7. What a rename that is refused costs now

A complete file whose rename is refused because another program has it open
is kept instead of deleted. It is tried again at the end of the pass, in the
rounds a failed file already gets, and each of those tries is a check and a
rename, not a copy. If the other program still has it then, the file is
reported and stays kept: Retry later costs no copying.

## What changes in rules made earlier

* The professional-transfers design lists "Resuming one half-written large
  file after a crash or power loss" as a non-goal, because recovery's rule
  (remove a copy's partial file) is what makes the clean-up trustworthy.
  This design replaces that rule for files with checkpoints by a narrower
  one: such a file is kept for 7 days and then removed. Everything without a
  checkpoint is cleaned up as before.
* "A retry restarts from byte zero after a write, flush or checksum failure"
  becomes "from the last checkpoint". The reason for the old rule holds for
  the bytes after the last checkpoint, which are still written again.

## Calls I made (for the user to correct)

* 64 MiB is where it starts, for every drive, with no setting.
* A checkpoint every 15 seconds and 64 MiB, and a flush for each, whatever
  the flush setting says.
* Kept files are deleted after 7 days.
* Cancel deletes what was kept. Skip keeps it.
* Removing a row deletes what its task kept, and "Clear completed" leaves
  such rows alone.
* The message at start gets a second action, Delete kept files.
* Files written directly, FTP/SFTP transfers and files copied by their
  server are left out (see Non-goals).
* A kept file is found by its record, not by its name.
* A try after a failed write goes on from the last checkpoint.
* Not included, though discussed: writing temporary files outside a synced
  folder, and a per-file list of failure reasons.

## Left to the builder

The layout of the record and its lines, how a pass finds the kept files of a
folder, how a file in several streams notes its ranges, whether the block
fingerprints and the whole-file hash are computed in one pass over the bytes
(as long as every comparison in the engine uses the same function), the
wording of texts within the style of the existing ones, names, test
fixtures, and the order of the work.

## Review focus

What the tests of the obvious cases will not exercise, most likely first:

1. A kept file whose attributes were already set (read-only, not hidden)
   when its rename was refused. It must be opened, checked and renamed again.
2. A kept file on a volume that gives a file another identity when the share
   reconnects or the NAS restarts. It must not be taken for someone else's
   and left for ever; and it must not be taken over when it is not the file.
3. Two passes that want the same kept file at the same moment. One takes it,
   the other copies as today, and neither deletes what the other holds.
4. A power loss between the flush of the file and the flush of the
   checkpoint line, and one in the middle of a line. The last complete line
   is the checkpoint.
5. A move whose source is gone while a kept file with checkpoints is there.
   It is the only copy and is never deleted, at any age.

## Verification

* Every engine change has a Rust test that failed first.
* The crash sweeps get a large file with checkpoints: after a stop at any
  point, the transfer that is continued ends with a destination identical to
  its source, and a transfer that completes leaves no temporary file and no
  record. The FAT and exFAT runs in CI cover it too.
* On the share the Windows CI makes: a temporary file held open by another
  handle, so that its rename is refused. The file is kept, and once the
  handle is closed the retry gives it its name without reading the source.
* The transfer benchmark is run with and without checkpoints; the cost is
  written into the transfer guide.
* The app's rules (which rows offer Retry, what Remove and Clear completed
  do, the texts) are unit-tested on Linux; the buttons are covered by
  source-shape tests and a UI smoke scenario in CI.
* Not verifiable here or in CI: a real cloud mount, a real sync client
  holding a file, and a real power loss. The first two are the user's to try
  with the transfer that failed.
