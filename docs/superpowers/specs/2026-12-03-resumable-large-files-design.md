# Large files that can be continued: design

Date: 2026-12-03. Branch: `WorkingBranch`. Status: approved by the user on
2026-12-03 ("Yes. Do it"), with the proposal on closing SumaFile (part 2).
The plan is `docs/superpowers/plans/2026-12-03-resumable-large-files.md`.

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
  crash. The file service knows passes; only the app knows which passes make
  up one task.
* A failing file gets up to 10 tries, and up to three rounds of them when its
  error is transient or the file is busy. Between rounds its temporary file
  is deleted, and the next round starts at the first byte.
* Within a round, a try that follows a failure on the source's side goes on
  where the last one stopped. A try that follows a failed write, a failed
  flush or a checksum mismatch empties the file and writes it again from its
  first byte. So does every try of a file written in several streams, and
  every try after a drive dropped out and came back.
* When its tries are used up the file's temporary file is deleted. A file
  that could not be deleted (another program has it open) is reported as left
  behind.
* Every transfer cleans up the folders it writes into: a temporary file that
  a record names is deleted when no running pass holds the record and the
  file is still the recorded one. The next start does the same in the
  folders of a transfer that was cut short. Two things are never deleted: the
  only copy of a moved file, and a file that is no longer the recorded one,
  which stays with its record for good.
* A pass that is stopped (a full drive, a drive that came back as another
  one) and a pass the user cancels reach the files being copied through the
  same flag.
* Closing SumaFile cancels its transfers; what they wrote is cleaned up.
* After a crash the message at the next start has a Continue button, when
  the transfer's list holds what was selected (up to 200 items), the sources
  are still there and the pass was cut short, not ended. Continue recognises
  files that are complete at the destination. Every other file is copied
  from its first byte.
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
* Recovery that deletes a file that may be the only copy, or a file that is
  not SumaFile's own.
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
  Not chosen as the rule; it stays as the fallback where the design names it.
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
source (path, length, modification time), the destination, the temporary
file, its identity on the volume and the pass that made its name, and it
gains a line for each checkpoint.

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

* its tries in a round are used up (the next round takes it over, see
  part 7), or the pass is stopped (a full drive, a drive that came back as
  another one), or
* SumaFile or the PC stops in the middle of it (a crash, a kill, a power
  loss).

It is not kept, and is deleted as today, when

* the user cancels the task, or
* its source changed while it was copied (the kept bytes are of a file that
  no longer exists), or
* it has no checkpoint yet.

A stopped pass and a cancelled one reach a file through one flag today. They
have to be told apart: one keeps, the other deletes.

When a file is given up and what it has written is not in doubt (the failure
was on the source's side, or at the check or the rename of a complete file),
it is flushed and gets a checkpoint at its full written length first. When a
write or a flush failed, its earlier checkpoints stand and what came after
the last one is dropped.

**Closing SumaFile stops its transfers** (the user approved this proposal).
Until now closing SumaFile cancelled its transfers and cleaned up what they
wrote. Now closing stops them, and so do signing out and a restart of
Windows. Files with checkpoints are kept and offered at the next start, as
after a crash; everything else is cleaned up as before. The close does not
wait for a flush: what is kept is what the last checkpoint says. The Cancel
button stays the way to say "delete it". The answer that was not chosen,
closing stays a cancel, would have made the close wait for the clean-up:
the service is ended a second and a half after the window, and a clean-up
of large files on a share that loses that race would leave them kept by
accident.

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
written bytes in doubt, and after a drive that dropped out came back as the
same drive, the next try goes on from the last checkpoint. Today both start
at the first byte.

**A kept file that is no longer the recorded one.** On some shares a file
gets another identity when the share reconnects or the server restarts, and
a sync client can put a copy in a file's place. Then the identity in the
record proves nothing. What is left is the name: it is SumaFile's own, and
the record says which pass made it for which destination, so the name can be
made again and compared. A file under such a name

* is not continued on trust. It is continued only when its bytes prove
  themselves: in Checksum mode against the fingerprints, otherwise by
  comparing its kept part with the source, which reads that part of the
  source once more;
* is deleted where a kept file is deleted (after 7 days, on request, when it
  does not fit), if it is a copy's. A move's is never deleted while its
  source is gone.

A temporary file whose name cannot be made again from its record stays as
today: kept with its record, and logged.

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
* The record has a new version number, lies in the destination folder, is
  named like the records of today (`….sumafile-partial.state`) and holds the
  temporary file's name. That is what makes this build's recovery at start,
  and earlier builds, leave the file alone: they skip a record of a version
  they do not know, and keep a temporary file that a record beside it names.
* The service gets one new request, `discard_kept_files { destinations }`:
  for each destination path it deletes the kept file and its record, if no
  running pass holds them. It answers how many it deleted and how many bytes.

### 6. The app

* **What a pass reports.** The outcome of a pass lists the files it kept,
  each with its source, its destination and the bytes kept: the failed ones,
  and the ones a stop interrupted, which are not failed files today. The
  service knows no tasks, so the app adds up what the passes of a row kept.
* **The question about failed files.** A failed file that was kept says so
  ("can be continued"). Retry continues it. Skip leaves it out of this task
  and keeps it. Cancel stops the task and deletes what the task kept.
* **Retry on a row.** A row that failed or was stopped has a Retry button,
  and so has a row that finished while files of it are kept; a cancelled row
  has none. The row says how many files and bytes can be continued. Retry
  starts what is left as a new pass through the queue: the kept and failed
  files and the selected items the task never started, when the task knows
  them, otherwise the whole selection the way Continue does today (files
  already at the destination are recognised, the rest is copied).
* **Removing such a row** deletes what the task kept; the button says so.
  "Clear completed" leaves rows with kept files in the list.
* **At the next start.** The message at start names the transfers that have
  kept files: how many files and bytes, and that they are deleted after 7
  days. It has two actions, Continue and Delete kept files. A transfer that
  was cut short is continued as today, over its whole selection, and takes
  its kept files over on the way. A transfer that had ended (its row is gone
  with the app) is continued for its kept files only, which their records
  name exactly, so that nothing else is walked or read again. A transfer is
  offered while something it kept is still there, and its list stays that
  long.

### 7. What a rename that is refused costs now

A complete file whose rename is refused because another program has it open
is kept instead of deleted. The rounds a failed file already gets take it
over at the end of the pass, so each of those tries is a check and a rename,
not a copy. If the other program still has it then, the file is reported and
stays kept: Retry later costs no copying.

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
* "When the drive answers again, each file that was being copied is copied
  again from its first byte" becomes "from its last checkpoint", for the same
  reason: a checkpoint is written only after the drive said that the bytes
  before it are on it. In Checksum mode they are read back as well.
* "A round copies the file again from its first byte" becomes "takes the
  kept file over".
* "Closing SumaFile cancels its transfers" becomes "stops them" (part 2).

## Calls I made (for the user to correct)

* 64 MiB is where it starts, for every drive, with no setting.
* A checkpoint every 15 seconds and 64 MiB, and a flush for each, whatever
  the flush setting says.
* Kept files are deleted after 7 days.
* Cancel deletes what was kept. Skip keeps it.
* Retry is on every row that failed or was stopped, and on a finished row
  with kept files; not on a cancelled one.
* Removing a row deletes what its task kept, and "Clear completed" leaves
  such rows alone.
* The message at start gets a second action, Delete kept files. A transfer
  that had ended is continued for its kept files only.
* Files written directly, FTP/SFTP transfers and files copied by their
  server are left out (see Non-goals).
* A kept file is found by its record, not by its name.
* A try after a failed write, and after a drive came back, goes on from the
  last checkpoint.
* A kept file whose identity on the volume changed is continued only after
  its bytes were compared, and can be deleted on the evidence of its name.
* If a run of the benchmark on a hard disk or a share shows the large-file
  case more than 3% slower with checkpoints, the interval is lengthened
  before this ships. Otherwise the measured cost goes into the guide.
* Not included, though discussed: writing temporary files outside a synced
  folder, and a per-file list of failure reasons.

## Left to the builder

The layout of the record and its lines within what part 5 fixes, how a pass
finds the kept files of a folder, how a stop and a cancel are told apart,
how a file in several streams notes its ranges, whether the block
fingerprints and the whole-file hash are computed in one pass over the bytes
(as long as every comparison in the engine uses the same function), the
wording of texts within the style of the existing ones, names, test
fixtures, and the order of the work.

## Review focus

What the tests of the obvious cases will not exercise, most likely first:

1. A kept file whose attributes were already set (read-only, not hidden)
   when its rename was refused. It must be opened, checked and renamed again.
2. A kept file whose identity changed (part 3): continued only after its
   bytes were compared, deleted only as a copy's and by its name, and never
   taken over when its name is not the one its record's pass made.
3. Two passes that want the same kept file at the same moment. One takes it,
   the other copies as today, and neither deletes what the other holds.
4. A power loss between the flush of the file and the flush of the
   checkpoint line, and one in the middle of a line. The last complete line
   is the checkpoint.
5. A move whose source is gone while a kept file with checkpoints is there.
   It is the only copy and is never deleted, at any age.

## Verification

* Every engine change has a Rust test that failed first. The thresholds (64
  MiB, 15 seconds, 7 days) are reachable from tests through seams, as the
  threshold of the cache bypass is today; the FAT and exFAT test disks hold
  512 MB.
* The crash sweeps get a large file with checkpoints, with the power loss
  they already model: after a stop at any point, the transfer that is
  continued ends with a destination identical to its source, and a transfer
  that completes leaves no temporary file and no record. The FAT and exFAT
  runs in CI cover it too.
* On the share the Windows CI makes: a temporary file held open by another
  handle, so that its rename is refused. The file is kept, and once the
  handle is closed the retry gives it its name without reading the source.
* The transfer benchmark is run with and without checkpoints (see the 3%
  rule under "Calls I made"). A checkpoint in the middle of a file is taken
  only in a file that takes more than 15 seconds, so the small cases of the
  benchmark do not show it; the run that counts is the user's, on real
  drives, with the measuring script.
* The app's rules (which rows offer Retry, what Remove and Clear completed
  do, the texts) are unit-tested on Linux; the buttons are covered by
  source-shape tests and a UI smoke scenario in CI.
* Not verifiable here or in CI: a real cloud mount, a real sync client
  holding a file, and a real power loss. The first two are the user's to try
  with the transfer that failed.

## As built (2026-12-03)

The design is built on `WorkingBranch` as written, with these differences,
each decided while building:

* **Which name a kept file is reported under.** The outcome of a pass names
  a kept file with the destination its record has. For Keep both that is
  the free name the file was being written for, not the name that was
  taken. It is the name the file is deleted by.
* **What a pass reports as kept is read from the drive** when the pass
  ends, because a later try can start a file again, or fail before it comes
  to the file, without saying so.
* **Cancel also deletes a kept file that was waiting for its next round**,
  not only the files that were being copied. And only a cancel by the user
  deletes: a task that ends because the queue was reset (SumaFile closing,
  the file service gone) keeps what it kept.
* **Every end of a client session is a stop**, not only closing: the
  service cannot tell a closed app from a crashed one.
* **A kept file is offered by one transfer at start**, the last that worked
  on it, so that the pass that made a file and the retry that took it over
  do not both offer it. A transfer that was cut short and kept files is
  offered as cut short once; after that it is offered for its kept files
  only.
* **In the Transfers window** a row says what it kept in the line that
  named the file while it ran ("Transfer failed · 2 files can be continued
  (3 GB kept)"), not in a line of its own. Retry is always in the row and
  off when there is nothing to retry. **Delete kept files** at start used
  the whole offer up at first, also for transfers in the same message that
  were only cut short; see "Decided afterwards" below.
* **Files in several streams.** A try that stops with nothing in doubt
  notes each stream's position once more. A file whose record notes ranges
  is flushed and noted as whole when its last byte is written, whatever the
  flush setting says, and is never taken for whole by its length, which it
  has as soon as its last stream is done. A file that goes on in one stream
  has its ranges taken back in the record before it is cut at its first gap.
  Ranges are gone on with only when they follow one another over the whole
  file and the partial file reaches as far as they say. The routine runs on
  every platform, so that its tests do; only Windows between two local fixed
  disks uses it.
* **The crash sweep has a second model of a power loss** for these files: a
  drive that keeps a file's length and loses its unflushed data, which then
  reads as zeros. A file that is cut is found out by its length; this one
  only by checkpoints that name nothing that was not flushed.
* **The benchmark case is `one-large-file-checkpoints`**, so that the
  measuring script puts its rows beside the plain large file's. It takes a
  checkpoint for every 64 MiB however little time has passed, which is the
  most they can cost; the other cases take none. The 3% rule under "Calls I
  made" waits for a run on real drives: none was made here.

An independent review of the whole branch followed, and one pass of fixes,
each with a test that failed first:

* **A delete that is refused takes the checkpoints back.** A file that is to
  be deleted (the user's cancel, Remove, "Delete kept files", a kept file
  that no longer fits its source) has a cut to 0 written to its record
  first. When the delete then fails, because another program has the file
  open, what stays is a file left behind, removed at the next visit to its
  folder, and not a kept file that is offered again.
* **A Replace that moved the original aside is never a kept file.** Recovery
  puts the original back at the next visit, as for any interrupted Replace,
  and a pass that would take the new file over does that first. A backup the
  record names but that was never made (the original could not be moved) is
  the ordinary kept file.
* **A kept file under another identity stays unproven until a try has
  compared it or written it again.** A try that failed before it got there
  proves nothing, and the try after it compares. Where a file gets its name
  through the handle it was written through, the earlier code could name
  such a file without anybody having looked at it.
* **The record is cut before the file is, and vouches after.** A kept file
  that is cut or emptied has its checkpoints taken back first, and the
  record takes the file's present identity only once that is done.
* **A complete file whose rename is refused is kept with the flush off too**,
  also when it has no checkpoint in its middle. Only with a checksum on and
  the flush off is it copied again.
* **A row forgets only what a pass says arrived.** A pass names the kept
  files its own failures left, not the ones it was given and never reached,
  so the row keeps those. A kept file a pass started again and lost stays
  listed until the next pass or Remove.
* **A row remembers the exact items of its last pass**, and Retry sends what
  that pass never started where the pass was sending it.
* **The Remove button's tooltip says what it deletes.**
* **The Windows test of a held file holds the file that has the name**, under
  Replace. A second handle on the partial file cannot be opened without
  sharing delete access, and one that shares it refuses no rename.

Decided afterwards, by the user on 2026-12-03, and built the same way:

* **Closing in the middle of a transfer offers the whole transfer.** A pass
  that is stopped (SumaFile closing, or its session ending) leaves its list
  as the list of a transfer that a crash cut short. The next start offers
  everything that was selected, and the kept files go on where they
  stopped. Before, only a large file that was in flight was offered, and
  the files that had not started were offered to nobody. A transfer that
  was still waiting in the queue, or had not begun its first file, is not
  offered: nothing of it was done.
* **"Delete kept files" deletes the kept files and nothing else.** A
  transfer in the same message that was cut short stays on offer, over what
  was selected, in a message that no longer speaks of kept files.
* **FTP/SFTP transfers are not continued.** It is work in the remote plugin
  and is not planned.
* **Temporary files stay beside their destination.** Whether a sync program
  that watches the destination needs them elsewhere is decided by the
  user's rerun of the transfer that failed; the expectation is that keeping
  the file and renaming it later is enough.

Not done, and not possible here: a run on a real cloud mount or with a real
sync program holding a file, a real power loss, and a file of 64 MiB or more
stopped and continued on a real drive. The release notes list them, and
manual case 25 is that run.
