# Closing the transfer engine

Status: a plan for the user to read and correct. Nothing in it is built.

## What is wanted

After this, the transfer engine is not opened again: no known defect, no
claim that was never tried on Windows or on a real drive, no open question in
the roadmap, and nothing that a change elsewhere in SumaFile would force it to
change for.

"The engine" here is `crates/sumafile-transfer`, the copy and move code of the
file service (`crates/simplefile-service/src/progress`), and the Transfers
window. The FTP/SFTP plugin has transfer code of its own and is named where it
matters.

## What stands between today and that

Three things, and more code is the smallest of them.

1. **What is built has not run where it ships.** Nothing after commit
   `da9bb88` has been through CI. The WinUI app has not been compiled with the
   last four tasks in it, and the Windows-only tests have not run.
2. **A good part of what the engine promises was only ever tried on
   stand-ins.** No file was ever stopped and continued on a real drive. No
   drive was pulled out, no share taken offline, no PC switched off in the
   middle of a move. The server-side copy has not met a NAS. The cache bypass
   has not met any real drive. The transfer that failed for you has not been
   run again.
3. **The roadmap has about forty open notes on transfers.** Some are defects,
   some wait for numbers nobody has measured, and most are limits that were
   written down honestly and never decided. While they are open, the engine
   is not finished, whatever state the code is in.

No plan can promise that no bug is ever found. This one removes every reason
I know of to come back.

## The plan

### Stage 1. Finish what is in flight

* The independent review of the resumable-large-files work, and one fix pass
  on what it finds. Done: one test that could not have passed on Windows,
  seven gaps and three errors in the documents, each fixed with a test that
  failed first. What the review found and I did not fix is rows 44 to 56 of
  the table.
* You run CI and the nightly build. I fix what Windows shows, until both are
  green. This is the first compile of the app with Retry in it.
* The two final reports that are owed (professional transfers, resumable
  large files) and their working folders deleted.

Nothing new is started before this is green.

### Stage 2. One session on real drives (yours; I cannot do it)

This is the stage that decides whether "the last time" is true. It needs a
Windows PC with the drives you use: an SSD, a hard disk, a USB stick, the NAS,
and the two cloud mounts.

* **The manual cases** in `docs/RELEASE_1.2.0.md` that concern transfers
  (15 and 17 to 25): a kill and Continue, pause, a drive pulled out, a folder
  copied again, two copies onto one disk, the cache bypass, a copy inside the
  NAS, and a large file stopped and continued.
* **The transfer that failed**, from the Google Drive mount to the Sync.com
  mount on the NAS, run again as it was. Either it goes through, or the files
  that fail at their end are kept and Retry names them without copying.
* **`scripts/measure-transfers.ps1`** once for each pair of drives. It takes
  a few minutes each and writes one report.

You send back the reports, `service.log`, and what you saw. Everything in
stage 3 that says "by the numbers" is decided from that.

### Stage 3. One last pass on the engine

Built the way everything was: design, plan, each change with a test that
failed first, the crash sweeps, one independent review. Its content is the
"Fix" rows of the table below, what stage 2 turned up, and the settings the
numbers decide. My proposal for the fixes:

1. **Closing SumaFile in the middle of a transfer offers the whole transfer
   at the next start**, not only the large file that was kept. Done on
   2026-12-03, ahead of this stage, on your word. A transfer that was still
   waiting in the queue is not offered; that needs the queue of note 9.
2. **A transfer of more than 200 selected items can be continued.** Today its
   selection is not kept, so Continue is not offered and recovery cannot tell
   which source a move's leftover came from.
3. **A destination whose file system reports no file ID can be copied to.**
   Today every file fails there. Some virtual drives and cloud mounts are of
   this kind.
4. **What a transfer could not keep is said to you, not only to the log**:
   the mark of a downloaded file lost on FAT or a share, a file that stayed
   hidden because the destination refused every attribute change.
5. **A hidden file of an interrupted move gets its name back** instead of
   staying under its temporary name.
6. **Cancel is seen during a checksum's read-back**, which for a large file
   can take minutes.
7. **A request the service refuses while planning** (a folder copied into
   itself) is reported as what it is, not as a name conflict, and what the app
   then offers is checked.
8. **Wording in the Transfers window**: the two kinds of waiting that read
   alike, and "Replace if the copied file is newer" in a move.
9. **Tests that are missing**: the queue's wait for the service to name a
   task's drives, a paused row that is cancelled, a benchmark case for the
   move clean-up figure the release notes quote, and the crash sweep's check
   after a power loss, which today passes whatever is left behind.

### Stage 4. Close the books

* Every row of the table that is not fixed is moved out of the roadmap: into
  the guide's "Limits" as how the engine behaves, or into a short "Not
  planned" list with its reason. The roadmap's Transfers section ends empty.
* The numbers from stage 2 go into the guide, and the settings they decide
  (the checkpoint interval, the cache bypass, one task or two on a removable
  drive) are set once.
* The guide becomes the engine's contract: what it does, what it leaves, what
  it never does. A note in `CONTRIBUTING.md` says that the engine is closed,
  what its tests are, and that a change to it needs a defect, not an idea.
* A last CI and nightly run, and the 1.2.0 release notes say what was tried
  on real drives and by whom.

## Every open note, and what I propose for it

"Fix" is stage 3. "Numbers" is decided from your measuring run and then
either set or closed. "Limit" is behaviour that stays and is documented as
such. "Not planned" is a feature that is not built, with its reason. "Try" is
a thing only your session on real drives can settle.

| # | Open note in the roadmap | Proposal | Why |
| --- | --- | --- | --- |
| 1 | No numbers recorded on real drives; no benchmark case for the move clean-up | Try, Fix | Your run; the case is small |
| 2 | Why partial files before 1.1.4 were not cleaned up | Close | Cannot be established now; that clean-up was rebuilt and the crash sweeps cover it |
| 3 | A destination that refuses every attribute change publishes the file hidden | Fix | Only the log says so (fix 4) |
| 4 | A planning refusal is reported as a name conflict | Fix | Fix 7 |
| 5 | The downloaded-file mark is lost on FAT and some shares, silently | Fix | Fix 4 |
| 6 | A hidden file of an interrupted move stays under its temporary name | Fix | Fix 5 |
| 7 | The bandwidth limit does not count FTP/SFTP transfers with the others | Limit | Two programs; joining them is plugin work |
| 8 | An interrupted FTP/SFTP transfer starts its file again | Limit (decided 2026-12-03) | Plugin code, not the engine; not planned |
| 9 | A queue that survives a restart, overlapped I/O, Windows' own copy function | Numbers, else Not planned | "Worth doing only where the benchmark shows a gain" |
| 10 | The cache bypass is off; where it helps is unknown | Numbers | Then on by drive kind, or left off for good |
| 11 | A stick swapped within two seconds gets files that count as copied | Limit | Closing it costs two calls for every file |
| 12 | The Recycle Bin is tested with a small check file | Limit | The alternative misses a letter that stands for a folder |
| 13 | Two waits read alike; "newer" wording in a move | Fix | Fix 8 |
| 14 | Two behaviours of the queue have no test | Fix | Fix 9 |
| 15 | Block cloning on ReFS and Dev Drive | Not planned | Cannot be tested without a ReFS disk in CI |
| 16 | Server-side copy never met a NAS; a server under two names counts as two | Try, Limit | Manual case 24 on your NAS; the rest is slower, not wrong |
| 17 | A Windows that answers an old length after a server-side copy | Limit | Falls back to the ordinary copy |
| 18 | FAT32: an interrupted Replace across a clock change | Limit | The original is kept and reported |
| 19 | A destination with no file ID cannot be copied to | Fix | Fix 3 |
| 20 | A folder where another volume is mounted costs one refused rename | Limit | Then it copies |
| 21 | Names that differ only by case, from a source that tells them apart | Limit | Asked after the copy instead of before |
| 22 | What the flushes of a replacing move and of Checksum cost | Numbers | |
| 23 | One ownership record for each destination folder | Numbers | The `one-file-folders` case decides |
| 24 | A real power cut was never tried; a drive that reports a flush it did not make | Try, Limit | One pulled plug on a test PC if you have one; no program can see through a lying drive |
| 25 | After a power loss, a subfolder of the last second is cleaned up late | Numbers | One flush per folder would close it |
| 26 | Recovery cannot name the source of a move's leftover beyond 200 items | Fix | Fix 2 |
| 27 | What a move's second flush costs | Numbers | |
| 28 | Recovery at start runs once while the service runs | Limit | The next start or the next transfer does the rest |
| 29 | The queue takes a volume for a drive; one task on every removable drive | Numbers | |
| 30 | Continue asks again about every conflict; not offered beyond 200 items | Limit, Fix | Remembering answers across a crash is not worth its risk; the 200 is fix 2 |
| 31 | Large files are continued only by the engine's own routine; 64 MiB, 15 s and 7 days are fixed | Numbers, Limit | The interval by the 3% rule; the rest stays |
| 32 | A sync program that watches the destination holds finished files | Try (decided 2026-12-03) | Wait for the rerun of your failed transfer. Temporary files elsewhere is built only if the rerun shows the sync program uploading half-written files in a way that hurts |
| 33 | The wait for a dropped drive covers only the copy of a file, and was never tried for real | Try, Limit | Manual case 20 |
| 34 | A paused task does not survive closing SumaFile | Not planned | Needs the queue of note 9 |
| 35 | A task cannot be paused while queued or between two passes | Limit | Cancel works there |
| 36 | Cancel is not seen during a checksum's read-back | Fix | Fix 6 |
| 37 | The Recycle Bin on removable drives, and files too large for it | Limit | The old file is deleted as before |
| 38 | The check before a transfer is an estimate | Limit | It says so |
| 39 | An FTP/SFTP download that replaces a local file does not use the Recycle Bin | Limit | Plugin code |
| 40 | A small file in a new folder costs 15 Windows calls | Numbers | With note 23 |
| 41 | Closing in the middle of a transfer offers only its kept large files (found while building) | Done | Fix 1, built 2026-12-03 |
| 42 | The crash sweep's check after a power loss passes whatever is left (found while building) | Fix | Fix 9 |
| 43 | A row forgets a kept file inside a folder its pass never reached (found while building) | Done | Fixed after the review: a row forgets only what a pass says arrived |
| 44 | "The source changed" is decided by length and modified time when a file is kept, though the copy itself also goes by the creation time (review) | Fix | One comparison; a file kept for a source that was replaced is otherwise found out only at the next try |
| 45 | A move whose source drive is offline at start: its kept file counts as the only copy and is not offered later (review) | Fix | Offer it once the source is back |
| 46 | A file kept by a failure is not named when the wait for a dropped drive ends in a cancel or another drive (review) | Fix | The outcome should name it; it is offered at the next start as it is |
| 47 | A record's torn last line is ended instead of cut off (review) | Limit | Needs a tear at one exact byte and a cut after it; no way seen to reach it |
| 48 | A version 3 record is not required to name a `.sumafile-partial` file (review) | Fix | Hardening; one check |
| 49 | A continued move in Checksum mode does not compare the whole-source hash with the destination (review) | Fix | The blocks are compared; the last comparison is missing |
| 50 | Retry on a row ignores whether the row could be removed; a delete that failed is forgotten by the row (review) | Fix | Small; with fix 1 |
| 51 | The sparse mark stays on a file begun in several streams and finished in one (review) | Try | Windows only; one look at such a file in your session |
| 52 | A retry that fails without writing renews no 7 days (review) | Limit | The days count from the last byte kept |
| 53 | Which transfer offers a kept file at start goes by the order of file names (review) | Limit | One transfer offers it either way |
| 54 | The app's part is covered by tests that read its source; the crash sweep never stops the pass that continues and has no changed-identity case (review) | Fix | Fix 9; the app's part is what the UI smoke run in CI is for |
| 55 | With a checksum on and the flush off, a complete file that cannot get its name is copied again (review) | Fix | Keep it and compare it with the source at the next try |
| 56 | "Delete kept files" at start also uses up the offer of transfers that were only cut short (review) | Done | Built 2026-12-03: Delete removes the kept files only |

## What is yours to decide

1. Whether this is the right meaning of "finished": proven on Windows, tried
   once on your drives, every note decided, and then closed.
2. The proposals in the table. Four are decided (2026-12-03): note 8
   (FTP/SFTP) stays a limit, note 32 (temporary files elsewhere) waits for
   your rerun of the transfer that failed, and fix 1 (the whole transfer
   after closing) and note 56 (Delete kept files) are built. The other rows
   are still proposals.
3. Whether you can do stage 2, and with which drives. Without it stage 3 is
   built on the same stand-ins as everything before it, and I would not call
   the engine closed.

## What this plan does not do

* It adds no transfer features beyond the fixes above. A sync or mirror mode,
  shadow copies, permissions, and a queue that survives a restart stay out.
* It does not make the engine proof against a drive or a driver that
  misreports what it did, or against a Windows that changes underneath it.
* It does not touch the FTP/SFTP plugin unless you say so under note 8.
