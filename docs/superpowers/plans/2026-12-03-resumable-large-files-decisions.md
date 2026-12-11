# Resumable large files: the decisions taken while building

The design (`../specs/2026-12-03-resumable-large-files-design.md`) and the plan
(`2026-12-03-resumable-large-files.md`) left these to the builder, or were found
wrong or silent while building. Each line says what was decided, why, and what it
costs if the decision is wrong. They are in the order they were made.

## Before task 1

* **The word "kept" already names, in the start report, files left because they may be the only copy (`kept`, `keptCount`); the new data lives inside each `resumable` entry (`keptFiles`, `keptBytes`) and in the outcome (`kept_files`), and the request keeps the design's name `discard_kept_files`.** The design fixed that name; a second vocabulary would cost more than the overlap. *If wrong:* a reader confuses the two in the reply; the schema notes say which is which.
* **The plan was not handed to the user for a separate review before execution.** The user's answer to the design was "Yes. Do it", and execution inline (no CPU-burning helpers) is the standing method of this session. *If wrong:* the user wanted to see the plan first; it is committed (dbbc6d3) and each task is pushed separately, so a correction lands on small commits.

## Task 1

* **A kept file is taken over whatever its age (take_over ignores `now`).** A file still there after 7 days is as good as on day 6, and recovery, not take-over, is what the limit is for. *If wrong:* none seen; the limit bounds how long files lie about, not how long they are valid.
* **The name rule (is_named_by_its_pass) holds for a move's kept file too, since is_only_copy is asked before anything is deleted (recover, delete).** The design says a move's file is never deleted "while its source is gone", not never. *If wrong:* a move's changed kept file whose source is still there is deleted at 7 days by its name; the source still holds everything.
* **`checkpoint` takes (at, hash, ranges) and stamps the time itself; `KeptFile.bytes` is the last checkpoint.** Plan interfaces unchanged.

## Task 2

* **The coordinator tells the task of the user's cancel (Task::cancel_by_user) in this task, not in Task 5.** "a cancelled file is deleted" cannot be tested without it; Task 5 keeps stop/closing and the outcome. *If wrong:* none, the code is the same.
* **A routine takes no checkpoint at the file's last byte; the flush at the end of the file is the checkpoint there (Checkpointer knows the file's length).** Otherwise the end cost two flushes. *If wrong:* with "Flush to disk before finishing each file" off, a file that then fails its rename is flushed at that moment (keep_or_clean_up) instead of having been flushed before.
* **A source that cannot be looked at (drive dropped out) counts as unchanged, so its kept file stays.** Deleting it would throw away the bytes exactly when the transfer was cut off. *If wrong:* a kept file of a source that was really deleted stays 7 days.
* **`retry` helper and the "for now" faults are added with Task 3, where they are first used (clippy -D warnings on dead code).**
* **Checkpointer holds a second handle to the partial file (try_clone) to flush through, because the stream routine writes through `dyn Write`.** One DuplicateHandle a large file. *If wrong:* a platform where a duplicated handle does not flush the file; none known.

## Task 3

* **Every large file asks its folder for kept files (one listing by name pattern), also in a folder the transfer created.** A later round of the same pass meets its own kept file there. *If wrong:* one filtered directory query a file of 64 MiB or more.
* **Until Task 4, a kept file continued in Checksum mode is compared with the source (Proof::Source), the fallback the design names.** Cost if wrong: none after Task 4.
* **A kept file under the pass's name that does not hold the source's bytes is emptied and written again, and is the pass's from then on (identity adopted).** The design says "written again"; failing the file instead would leave it stuck. *If wrong:* a stranger's file under a name only SumaFile makes is overwritten.
* **A test seam refuses the rename (FailureKind::Busy) before promote is called.** The real refusal needs another process holding the file on Windows; Task 10's share test does that for real.

## Task 4

* **Verify_blocks answers BlocksRead{good, differs, read_back}, not (u64, ReadBack) as the plan wrote.** The caller has to tell a block that differs from a block without a fingerprint (then the whole file is compared, as before). *If wrong:* none; the plan's shape lost that difference.
* **DirectFile gains seek_to (sector boundary) so that the blocks after a checkpoint are read past the cache without reading the file from its start.** Cost if wrong: a drive that refuses the seek falls back to the cached read, as hash_file_from_disk does when a direct read is refused.
* **A block whose bytes the try did not all see (it went on beyond the last checkpoint) gets no fingerprint, and a file with such a block is compared whole at the end.** Rare (the flush when a try is given up failed). *If wrong:* one more read of the source for that file.
* **The "continued move" test checks the property (a source that changed after it was read is not deleted), not read counts.** Hash reads were not counted and a count would not show whose hash it was.

## Task 5

* **`Failure.kept` carries the whole `KeptFile` (source, destination, staged, bytes) and `StagingLease::keep()` returns it, instead of a byte count.** The outcome then names the destination the record has (Keep both writes for another name than the planned one), which is the name a kept file is deleted by. *If wrong:* a boxed struct per kept failure if wrong.
* **What a pass names as kept is read from the drive when the pass ends (one listing per folder that has a kept file).** A later try can start the file again or fail before it comes to it without saying so. *If wrong:* one directory listing per such folder at the end of a pass that did not finish.
* **The user's cancel also deletes a kept file that was waiting for its next round (the plan named only the files in flight).** Cancel leaves nothing of the transfer everywhere else. *If wrong:* a user who cancels loses a file that could have been continued.
* **Every end of a client session is a stop, not a cancel: closing, a crash of the app, a dropped pipe.** The design says closing stops; the service cannot tell the three apart. *If wrong:* transfers of a crashed app leave kept files, which the next start offers and seven days clean up.
* **The plan's `a_stopped_pass_keeps_the_files_in_flight` runs two workers and holds the large file until the pass told it to end (`task::cancelled()`); `a_full_drive_keeps_the_file_that_met_it` added beside it; "pending as today" includes the file that met the full drive.**
* **`TransferKept` and `kept_files` were added to ipc/schema/v1/types.json now, ahead of Task 6.** The Rust type changed here.

## Task 6

* **A kept file is "of" a list when the list's pass made it (the record names the pass; `KeptFile.pass` added) or the list's selection or items name its source and destination; a file is offered by one list only, the latest by its ID, so the pass that made a file and the retry that took it over do not both offer it.** The plan said "the kept files of the list's folders", which offered such a file twice. *If wrong:* a kept file is offered by a later transfer than the user expects, with the same Continue and Delete.
* **A transfer that was cut short and kept files is offered as cut short once; its list is then marked "ended" and stands for its kept files alone at later starts.** The design says a transfer is offered while something it kept is there, and "offered once as cut short" is today's rule. *If wrong:* a user who dismisses the first message is later offered the kept files only, not the whole selection.
* **Recovery notes the kept files as it passes their records (`recover_directory_noting`), instead of a second listing of every folder of a list (`kept_files`).** A list can name tens of thousands of folders.
* **The C# wire models (`ResumableTransfer.KeptFiles/KeptBytes/Ended`, `KeptFilesDiscarded`), the interface method and the client test were done here, not in Task 7.** The generated client does not compile without them. *If wrong:* task 7 keeps the Core behaviour.
* **`keptFiles` is not capped at twenty as the other names in the answer are.** Continue and Delete need every destination. *If wrong:* an answer with thousands of kept files is large.

## Task 7

* **The row also remembers what its last pass left (`NoteLeft`, `LeftFailed`, `LeftPending`), beside the plan's `RetryItems(row, failed, pending)`.** Retry is pressed after the pass's outcome is gone, and the row is the one place that outlives it.
* **Retry's items are matched by source, so a file that was kept and also reported as failed is one item, sent to the destination its record has (for Keep both that is not the name the failure reports).** The plan did not say which destination wins. *If wrong:* a Keep-both file is retried under the name the user did not ask for.
* **`HasTerminalOperations` now means "rows Clear completed takes out", so its button is off when only rows with kept files are left.** The two buttons bound to it are both Clear completed. *If wrong:* if another reader of the property appears it must know.
* **`Remove(operation, out string[] keptDestinations)` was added beside `Remove(operation)`, which stays.** A source-shape test pins the old call in MainWindow until Task 8 changes it.
* **The message at start: "The copy into X left 2 files that can be continued (3 GB kept)." for an ended transfer, "… was cut short and can be continued: 1 file goes on where it stopped (1 GB kept)." for one cut short, "N transfers can be continued (into …): 3 files go on where they stopped (4 GB kept)." for several, each followed by "Kept files are deleted after 7 days.".** The design gave the content, not the words. *If wrong:* the user may want other wording.

## Task 8

* **Only a cancel by the user deletes what a task kept; a task that ends because the queue was reset (app closing, file service gone) keeps it (`TransferOperationViewModel.EndedByReset`).** The plan named closing only; a reset after the service crashed would have deleted the files a crash is meant to keep.
* **What a row kept is said in the row's item line, as its suffix (" · 2 files can be continued (3 GB kept)"), not in a line of its own.** A new line needs a visibility converter in XAML that cannot be compiled or seen here, and the suffix is the part of the line that is never shortened. *If wrong:* the user may want a line of its own.
* **The Retry button is always in the row and off when there is nothing to retry, as Pause, Cancel and Remove are.** The plan allowed IsEnabled or Visibility. *If wrong:* a row is about 90 px wider.
* **Delete kept files at start deletes the files and uses the whole offer up, also for transfers in the same message that were cut short.** Those can be copied again, which recognises what is there. *If wrong:* a user who deletes kept files loses the Continue button for the other transfers of that message. *Changed afterwards, by the user's decision on 2026-12-03: Delete now removes the kept files only, and a transfer that was cut short stays on offer.*
* **`keptFiles` in the answer at start is `TransferKept[]` (source, destination, bytes), not `ResumableItem[]` as Task 6 made it.** The row that continues a transfer needs each file's size to say and delete what it has. *If wrong:* the wire was not released.
* **A pass that did not finish forgets the kept files it was given by exact destination and does not name again; a kept file inside a folder item that the pass never reached is forgotten by the row though it is still on the drive.** The outcome does not say which files of a folder were reached. *If wrong:* such a file is offered at the next start and cleaned up after seven days, but the row's Remove does not delete it.
* **The UI smoke scenario `transfer-kept-files` tells a row what it kept instead of keeping a real file, and does not press Retry.** A real kept file needs 64 MiB past its first checkpoint under the smoke's 4 MB/s limit, and Retry of a made-up source ends in a question dialog. *If wrong:* the engine tests cover the real file; Retry is covered by its source-shape and Core tests.

## Task 9

* **`copy_file_multistream` is one routine for every platform (positioned reads and writes behind two small helpers), where the plan kept it Windows-only with tests that would first run in CI.** Its tests now run on Linux with the rest; only Windows between two local fixed disks uses it in the app. *If wrong:* a Windows-only difference in positioned I/O is found in CI and not here.
* **`Checkpointer::ranges(&mut self, ranges)` takes no file: the checkpointer already holds a handle of the partial file for its flushes.** The plan's signature had one.
* **A try in several streams that stops with nothing in doubt notes each stream's position once more before it ends (as a file in one stream is flushed and noted where it stopped), and the plan's "a failure after a checkpoint leaves the file as it is; before one, discard" holds for a failed write, a failed flush and a stop.** Otherwise a read error in the first 15 seconds would empty a file that could go on. *If wrong:* one flush at a failure.
* **A file whose record notes ranges is flushed and noted as whole when its last byte is written, whatever "Flush to disk before finishing each file" says, and is never taken for whole by its length.** Its length says nothing; without this a refused rename left a record that still named holes, or, worse, a file with a hole was noted as complete. *If wrong:* one flush per such file.
* **A file that goes on in one stream has its ranges taken back in the record (a cut line) before it is cut at its first gap.** A record that still named them could, after a power loss, have unflushed bytes continued as if they were there. *If wrong:* one more line in the record.
* **Ranges are gone on with only when they follow one another over the whole file, none is written past its end, and none that has written anything reaches past the partial file's length (`ranges_go_on`); the plan had no such check.** A record of another version or of a cut file would otherwise be trusted. *If wrong:* no cost. Found on the way: a stream that had written nothing made the whole file fall back to one stream; fixed with the same rule.
* **A write failure in a stream is now marked as leaving bytes in doubt, as in the one-stream routines.** It did not matter while the file was always emptied.
* **Each stream's thread works for the task (`task::working_for`), so that `task::cancelled()` answers there too.** The tests hold a stream until it is told to end.

## Task 10

* **The sweep models a power loss for kept files a second way, a drive that keeps the length and loses the data (zeros).** The engine itself starts a file again when it is shorter than its checkpoint says, so the cut model alone would never have failed on a checkpoint that names unflushed bytes. *If wrong:* two more child runs per crash point of the two new scenarios.
* **The benchmark case is called `one-large-file-checkpoints` (the plan said `large-file-checkpoints`) and the other cases take no checkpoint at all.** The measuring script groups rows by a suffix of the case name, and a plain large file that takes 15 seconds on a slow drive would otherwise take one. *If wrong:* `one-large-file` no longer shows the one checkpoint a real copy of that length takes on a slow drive.
* **The held-file test also runs on a local folder on Windows, not only on the share.** The share step is skipped on pull requests from forks.
* **The 3% rule of the design (lengthen the interval if the benchmark shows checkpoints more than 3% slower on a hard disk or a share) was not applied: no such run exists here.** It waits for the user's run of scripts/measure-transfers.ps1, and the release notes say so.

## The final review

* **The row forgets only what a pass says arrived, and the service still names only the kept files its own failures left (the reviewer's other option was to have the service ask the drive for every unfinished item).** One small change on the app's side keeps the Cancel, Remove and Clear completed promises, and the service's end of a pass stays as tested. *If wrong:* a kept file that a later pass started again and lost stays on the row as "can be continued" until the next pass or Remove; Retry then copies it from its first byte.
* **The Replace finding is fixed where recovery and take-over decide, not in the service's decision to keep.** A Replace whose two renames both failed keeps its record until the next visit to the folder, which puts the original back and removes the new file; the service's own path needs two rename failures in a row, which no test here can make. *If wrong:* the complete new file is copied again in that case, and until the next visit the original is under its backup name, which the failure message gives.
* **A cut that cannot be written to the record fails the try (as `end_ranges` already does) instead of going on without checkpoints.** A record must not say for a moment that bytes are on the drive which are about to go. *If wrong:* a file whose record cannot be written to fails where it was copied without checkpoints before.
* **"Delete kept files" at start uses up the whole offer, also for transfers in the same message that were only cut short (the reviewer: risky).** The person pressed Delete on a message that names both; the cut-short transfer's files that arrived are still there, and starting the same copy again recognizes them. *If wrong:* someone who wanted the kept files gone and the cut-short transfer continued has to start that copy by hand. It is in the closure plan's list for the user to decide. *Changed afterwards, by the user's decision on 2026-12-03: Delete now removes the kept files only, and a transfer that was cut short stays on offer.*
* **The 3% rule still waits for a measured run (the reviewer: the design makes it a gate before shipping).** No drive here can measure it; the release notes and the closure plan's stage 2 name the run. *If wrong:* if checkpoints cost more than 3% on a hard disk or a share, 1.2.0 would ship with the interval too short until that run is read.
* **The values 64 MiB, 15 seconds and 7 days stand (reviewer declined: the design's calls).** The user approved the design with them, and each is one constant. *If wrong:* a checkpoint too often or too seldom, or kept files lying about too long.
* **A sync client that uploads hidden temporary files uploads complete partial files and their records too (reviewer declined: a design non-goal).** It did before, for as long as a copy ran; a kept file now stays up to 7 days. *If wrong:* cloud space and upload used by files nobody asked to sync. The closure plan asks the user whether temporary files should live outside a synced folder.
* **A NAS that acknowledges a flush it did not do is taken at its word (reviewer declined: the design trusts the drive).** Every checkpoint stands on a flush; nothing can check a drive that lies. *If wrong:* after a power loss of such a NAS, a continued file could be wrong where the NAS lied, and only "Verify copies with a checksum" would notice.
* **A source whose bytes changed while its length and modified time stayed is continued as the same file (reviewer declined: acknowledged in the design).** Length and time are what every sync tool goes by, and a kept file is deleted when either differs. *If wrong:* a file that mixes old and new bytes, which no mode notices.
* **FTP/SFTP transfers, files written directly and files a server copies itself are not continued (reviewer declined: non-goals).** The design leaves them out and the guide says so. *If wrong:* such a file is copied again from its first byte, as before. The closure plan asks about FTP/SFTP.
* **What an earlier build does with a version 3 record at start was judged from this build's reader and the test `an_earlier_build_leaves_the_record_alone` (reviewer declined: only this build was read).** An earlier build acts only on versions it knows. *If wrong:* after a downgrade, kept files and records lie in the destination until this build runs again.
* **Whether a cloud mount reports the same modified time for a source after a remount cannot be known from code (reviewer declined).** When it does not, the kept file does not fit, is deleted and the file is copied from its first byte: safe, and not continued. *If wrong:* no resume on such a mount, which the user's try on the Google Drive mount will show.
* **The wording of the messages, and the plan not having been shown before it was built, stand (reviewer declined: process).** The first was the design's, the second an earlier ruling. *If wrong:* the user would have changed a wording or a task; both are in the documents to be read.
* **A transfer waits for a lost drive without a limit (reviewer declined: older than this work).** It is the behaviour of the drive-drops-out feature, with Cancel always there. *If wrong:* a transfer nobody watches waits for ever.
