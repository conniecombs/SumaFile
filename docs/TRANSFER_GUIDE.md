# SumaFile transfer guide

Try your first copy with a folder you can spare. You’ll learn how to check the
destination, keep two versions of a file and pick up after an interruption.

This guide covers folders that Windows can open by path, including network
shares and [mounted cloud folders](#mounted-cloud-folders). For remote
connections, see [FTP, FTPS and SFTP](TRANSFER_TUNING.md#ftp-ftps-and-sftp).
For technical limits and recovery rules, see the [transfer reference](TRANSFER_TUNING.md).

## Contents

- [Start a copy](#tutorial) · [Pause or cancel](#2-watch-pause-and-cancel) · [Resolve conflicts](#3-when-a-name-is-taken)
- [Retry failed files](#4-when-something-fails) · [Compare folders](#5-run-the-same-copy-again) · [Move files](#6-move-instead-of-copy)
- [Recover interrupted work](#7-after-an-interruption) · [Copy to a NAS](#8-a-very-large-copy-to-a-nas)
- [Shortcuts and Undo](#commands-and-shortcuts) · [The Transfers window](#the-transfers-window) · [Prompts](#the-prompts)
- [Every setting](#every-setting) · [Limits](#limits-worth-knowing) · [Questions and answers](#questions-and-answers)

## Tutorial

### 1. Copy a folder

1. Open the folder containing your selection. For example, open `Pictures`
   if you want to copy the `Holiday` folder inside it.
2. Choose **Second pane** in the toolbar. In the right pane, open the
   destination, for example `E:\Backup`.
3. Select `Holiday` in the left pane. Check that the right pane still shows
   `E:\Backup`.
4. Choose **Transfer → Copy to right pane** or press `Ctrl+Alt+C`. You can also right-click
   the selection and choose **Send to**. The command shows the destination.

![Two panes with the source on the left and the destination on the right](assets/screenshots/transfer-guide/main-window.png)

Look for `E:\Backup\Holiday`. The original stays in `Pictures`. If you have
only one pane, use **Copy** (`Ctrl+C`), open the destination and choose
**Paste** (`Ctrl+V`).

> **Dragging within SumaFile moves files by default.** Hold `Ctrl` as you
> drop onto a folder, tab or another pane to copy. Dragging files into
> SumaFile from another program copies them.

If the initial check finds a problem, **Before copying** or **Before moving**
shows the warning. Choose **Cancel** to fix it before starting.

![Before copying warns about free space and a file that exceeds the FAT32 size limit](assets/screenshots/transfer-guide/before-copying.png)

**Continue anyway** starts the job with the same limits. A space estimate
marked “at least” covers only the items counted so far. FAT32 cannot hold a
file of 4 GiB or more. Those files fail individually. A full drive stops
new work. [How the check works](TRANSFER_TUNING.md#the-check-before-a-transfer-starts)

### 2. Watch, pause and cancel

Open the status button at the bottom of the main window and choose
**Transfers**, or run **Show transfers** from the command palette. The
window also opens automatically for transfers lasting over three seconds.

![A running transfer with the destination, speed, remaining time and active files under Details](assets/screenshots/transfer-guide/transfers-running.png)

Each row represents one task. Open **Details** for the individual files,
the number running at once and the reason for any wait. The percentage can
fall as SumaFile discovers more files. Watch the byte count too.

| To do this | Choose | What to expect |
| --- | --- | --- |
| Hide progress | **Close** | The task keeps running while SumaFile is open. |
| Take a break | **Pause**, then **Resume** | Current I/O can finish. Files can stay open, so leave the drives connected. |
| Stop the remaining work | **Cancel** | Completed files stay in place. SumaFile removes unfinished files it can safely identify as its own. |
| Shut down and return later | Close SumaFile | Check [interrupted transfers](#7-after-an-interruption) next time. A paused task does not stay paused across restarts. |

![A paused transfer shows Resume in place of Pause and hides the speed](assets/screenshots/transfer-guide/transfers-paused.png)

### 3. When a name is taken

Try copying `Holiday` to the same place again. SumaFile merges folders
with matching names and leaves destination-only files alone. By default a
copy skips files of equal size with modification times within two seconds.
That comparison can miss edits. To compare bytes, choose
[Contents, read in full](#how-a-file-counts-as-up-to-date).

If you edit a photo and copy the folder again, you may see a conflict.
Check both paths, sizes and dates before choosing a version.

![Copy conflict compares the two files and offers Skip, Replace, Keep both and More rules](assets/screenshots/transfer-guide/conflict.png)

| Choice | Result |
| --- | --- |
| **Skip this file** | Keeps the destination unchanged. This is the default. |
| **Keep both** | Saves the incoming file under a free name such as `beach (1).jpg`. |
| **Replace the existing file** | Overwrites the destination version. Check the [Recycle Bin limits](#questions-and-answers) first. |
| **Replace if the copied file is newer** | Replaces only if the source is more than two seconds newer. For a move this reads **Replace if the file being moved is newer**. |
| **Replace if the files are different** | Uses the [comparison setting](#how-a-file-counts-as-up-to-date). An older source can replace a newer destination. |

The last two choices are under **More rules…**. Select **Do this for all remaining conflicts**
only if the choice fits the rest of this task. Choose **Continue** to apply it
or **Stop transfer** to end the task. Items already transferred stay in place.

SumaFile asks about selected names first. Conflicts inside folders can
appear after other files have finished. A file cannot replace a directory
or vice versa. If SumaFile cannot determine the types in time, skip the
item, keep both or stop to check the drives.

### 4. When something fails

SumaFile retries temporary problems such as a timeout or a file held open by
another program. Other independent files can still finish.

![Details shows Retrying failed I/O with the affected path and the error](assets/screenshots/transfer-guide/transfers-retrying.png)

1. Open **Transfers → Details → Review results**. Use **Save report** if you
   need a record before removing the row.
2. Fix the reported problem. If you see **Waiting for drive**, reconnect the
   original drive or share. [Drive checks have limits](TRANSFER_TUNING.md#a-drive-that-drops-out).
3. Choose **Retry failed files** for identified failures. SumaFile rechecks
   those paths and asks about conflicts again. **Retry** can restart pending
   work or continue a kept file.
4. If space ran out, a share dropped or the service stopped responding,
   [compare both folders](#5-run-the-same-copy-again). Some files might
   never have started.

> **If a move or replacement is unconfirmed, keep both versions and any
> backups.** Check the files before trying again. A lost reply can mean the
> operation already succeeded. You need no separate review or unlock step.
> [How SumaFile handles an uncertain result](TRANSFER_TUNING.md#when-the-final-file-is-uncertain)

<details>
<summary>Using an older beta?</summary>

Earlier versions offered **Retry**, **Skip** and **Cancel** in this dialog.
Use the finished row and its results in the current beta.

![An earlier beta asks whether to retry or skip two failed copies](assets/screenshots/transfer-guide/retry.png)

</details>

### 5. Run the same copy again

To check what remains, select the original folders. In **Send to** choose
the comparison with the other pane, or run **Compare with other pane…**
from the command palette. Comparing reads directory listings and leaves
both trees intact.

![Comparison totals by category with buttons to copy missing files or include differences](assets/screenshots/transfer-guide/compare.png)

Expand **Show which** to see up to 100 paths in a category. The preview
uses size and modification time, even if a later copy will compare bytes.
“Same size, other time” can mean a server changed the timestamp or somebody
edited the file. Check important files by content.

- **Copy missing files** leaves existing files alone. This is a useful way
  to fill gaps after an interruption.
- **Copy missing and different files** also replaces files that differ under
  your current comparison setting. Check the direction and free space first.
- **Close** leaves the comparison without starting a copy.

If **Part of this is already finished** appears, SumaFile has a saved scan
from a recent comparison or a copy that flushed or verified its files.

![A saved scan offers Read everything, Skip finished folders or Cancel](assets/screenshots/transfer-guide/saved-scan.png)

Choose **Read everything** if either folder might have changed. **Skip finished folders**
can save time on a large tree but can miss new source files or deleted
destination files. A retry, continuation or copy from the comparison can
reuse compatible scans automatically. Start a fresh copy and read everything
if you need another full scan. [Saved scan rules](TRANSFER_TUNING.md#going-on-with-a-copy)

### 6. Move instead of copy

Use **Move to other pane** (`Ctrl+Alt+M`) or **Cut** (`Ctrl+X`) followed by
**Paste**. On one volume, SumaFile can often rename an entire folder at
once. Across volumes, it copies each file, checks the destination and the
source, and then removes the source when safe.

A move can ask about matching files too. After a partial move, some items
can be at the destination, others at the source and some in both folders.
Check both before deleting either copy. A skipped or failed file keeps its
source folder from being removed.

### 7. After an interruption

Reopen SumaFile. Read the recovery message or open **Unfinished transfers**.
Check the source and destination before choosing **Continue** in the startup
message or **Resume selected** in the list. **Forget** removes the saved
request and leaves the files alone.

![A startup message offers Continue for an interrupted copy after recovery](assets/screenshots/transfer-guide/interrupted.png)

For an unconfirmed move, compare both sides before making a new selection.
An interrupted sync needs a fresh comparison. Leave hidden partial files,
ownership records and backups together. A moved file may have its last
remaining copy there.

![A failed transfer shows the amount kept for one resumable file and offers Retry](assets/screenshots/transfer-guide/transfers-kept.png)

For eligible files of at least 64 MiB, **Retry** or a new transfer of the
same file to the same place can reuse data saved at a
[checkpoint](TRANSFER_TUNING.md#checkpoints). It can restart earlier than
the last percentage you saw. Ordinary kept copies can expire after seven days.

Use **Delete kept files** only if you can start those copies over.
Read the **Remove** tooltip carefully. On a failed task it can also delete
resumable data. Removing an unconfirmed report preserves recovery files.

### 8. A very large copy to a NAS

1. On an ordinary share, start in **Automatic** mode. For an rclone mount
   inside the share, configure [Mounted cloud folders](#mounted-cloud-folders)
   before copying.
2. Try one representative folder first. Check the result at the destination,
   including any metadata you depend on.
3. If you need to verify the data, allow time for a full read-back over the
   network. For millions of small files, opening and creating each file can
   take longer than transferring the bytes.
4. Use a comparison to check progress after a failure. If you can’t account
   for changes since the last scan, read every folder again.

## Commands and shortcuts

| Command | Shortcut | Where to find it |
| --- | --- | --- |
| **Copy**, **Cut**, **Paste** | `Ctrl+C`, `Ctrl+X`, `Ctrl+V` | Context menu or command palette |
| **Paste as** | — | After copying, right-click empty space and choose **Paste as**, or right-click a selection and open **Clipboard**. Creates a **Hard link**, **Symbolic link** or **Junction**. |
| **Copy to other pane**, **Move to other pane** | `Ctrl+Alt+C`, `Ctrl+Alt+M` | **Transfer**, **Send to** or command palette |
| **Compare with other pane…** | — | **Send to** or command palette |
| **Show transfers** | — | Command palette or status button |
| **Undo**, **Redo** | `Ctrl+Z`, `Ctrl+Y` | Command palette |

The pane commands need a selection and a second pane. The **Transfer** menu names
the target side. Check it before sending anything.

**Undo** can recycle confirmed additions, move files back and remove newly
created folders that are still empty. It cannot recover a replaced version.
If a transfer allows replacements throughout a pass, Undo excludes the entire transfer, including new files.
When you resolve individual retries separately, other confirmed additions
may still qualify. A file confirmed only by its content after a lost reply
stays in place.

## The Transfers window

### A row

| State | What to do |
| --- | --- |
| Queued or Waiting | Check which drive or overlapping task is holding the queue. Independent work can start first. |
| Running | Open **Details** for active files. Hover for the full path or right-click and choose **Copy path**. |
| Paused in queue or Paused | Choose **Resume** when ready. A paused transfer can still protect its paths. |
| Waiting for drive | Reconnect the same device. Do not swap media under the same drive letter. |
| Cancelling | Let work in progress and cleanup finish. |
| Complete, Cancelled, Failed or Skipped | Read the results before clearing the row. |

### The buttons of a row

Use [Pause, Resume or Cancel](#2-watch-pause-and-cancel) while work is
pending. **Details → Options** changes [one task](#settings-for-one-task).
Afterward, check the [retry choices](#4-when-something-fails) before using
**Remove**.

### The buttons at the bottom

**Transfer defaults** changes the shared settings. **Clear completed** removes
finished rows but retains rows with kept files. **Close** hides the window.
If options will not open, answer any prompt in another SumaFile window,
then try again. The notice above the buttons explains which dialog needs attention.

## The prompts

| If you see | Check before continuing |
| --- | --- |
| [Before copying or moving](#1-copy-a-folder) | Destination permissions, free space and file size limits |
| [Copy or move conflict](#3-when-a-name-is-taken) | Which version should survive and whether the rule should apply to later conflicts |
| **Some Windows metadata won’t transfer** | Review the selected paths and the [metadata that would be lost](TRANSFER_TUNING.md#how-a-file-is-copied). **Skip these items** keeps the originals. |
| [Comparison results or a saved scan](#5-run-the-same-copy-again) | Which files can be replaced and whether either folder has changed |
| [An interrupted transfer](#7-after-an-interruption) | Whether both original locations are available and what already arrived |

## Every setting

Open **Settings → Transfers** and choose **Save**, or choose **Transfer defaults**
in the Transfers window and then **Apply**. Both edit the same defaults.
**Cancel** discards dialog changes. After **Reset this page**, saving writes
the whole page. [When running jobs pick up changes](TRANSFER_TUNING.md#settings)

![The Transfers page in Settings shows speed, recovery and Advanced options](assets/screenshots/transfer-guide/settings-transfers.png)

![The Transfer defaults dialog with speed and replacement recovery controls](assets/screenshots/transfer-guide/defaults.png)

Choose **Advanced options…** for more settings. Expand **Engine tuning**
for performance limits. **Back** keeps your edits until you apply or cancel.

### Mounted cloud folders

A cloud mount can share a drive letter with ordinary folders. For example,
`X:\Photos` might be on a NAS while `X:\Mounts\Cloud\Photos` uses rclone.

1. In **Settings → Transfers**, open **Advanced options… → Recovery and compatibility**.
2. In **Mounted cloud folders**, enter the mount root, for example
   `X:\Mounts\Cloud` or `\\server\share\Mounts\Cloud`. Use one full path per
   line. Leave unrelated folders off the list.
3. Choose **Save**. Start a small copy in each direction. Check the results
   in the provider’s app or website before deleting any originals.

SumaFile copies through this PC one file at a time, flushes the data and
reads it back. This can download online-only files. A selection that
includes a mount can slow the whole task. Run ordinary folders separately
if needed. [Compatibility rules](TRANSFER_TUNING.md#mounted-cloud-folders)

### Shown at once

| Setting | Default | Range | Effect |
| --- | --- | --- | --- |
| **Transfer speed** | **Automatic** | — | Allows full speed. Choose **Limit bandwidth** to set a cap. |
| **Bandwidth limit (MiB/s)** | Unlimited | 1–1,048,576 | Limited tasks [share bandwidth](TRANSFER_TUNING.md#limits). |
| **Send files that are replaced to the Recycle Bin** | On | — | Uses the bin when available. If an available bin refuses a file, replacement stops. Drives without a bin offer no recovery this way. |

### Modes

![Custom mode reveals the Files at once box under Advanced options](assets/screenshots/transfer-guide/defaults-custom.png)

| Mode | When to use it |
| --- | --- |
| **Automatic** | Start here. SumaFile adjusts parallel work to the drives and measured performance. |
| **Conservative** | Keep the PC responsive. Limits transfers to at most four files at once. |
| **Maximum throughput** | Try more simultaneous files when the drives are otherwise idle. |
| **Custom** | Set a fixed number for a known workload. Resource and storage limits still apply. |

### Advanced

![Advanced options for verification, comparing existing files and performance](assets/screenshots/transfer-guide/defaults-advanced.png)

| Setting | Default | Range | Effect |
| --- | --- | --- | --- |
| **Mounted cloud folders** | Empty | 0–32 paths | Enables compatibility mode for transfers involving these paths. |
| **Mode** | Automatic | — | Controls how many files can run together. |
| **Files at once** | 4 | 1–32 | Sets the requested count in Custom. |
| **Most files at once in automatic modes** | 16 | 1–32 | Caps Custom too. |
| **Transfer order** | **As found** | — | **Smallest first**, **Largest first** and **Alphabetical** sort the files discovered so far. |
| **Decide a file is already up to date by** | Size and modification time | — | Chooses how to compare existing files. |
| **Verify copied contents before finishing** | Off | — | Flushes and reads back new copies, including named streams. |
| **Write directly to the destination instead of a temporary file** | Off | — | For one copy task only. New files become visible before completion and lose checkpoint recovery. Replacements still use temporary files. |
| **Pre-allocate disk space** | On | — | Requests space for a file larger than one copy buffer. |
| **Flush to disk before finishing each file** | Off | — | Waits for Windows to flush data. Moves that copy data and verified copies already do this. |
| **Bypass the Windows cache for large files** | Off | — | Requests uncached I/O for eligible files of at least 64 MiB. |
| **Retry a failing file up to** | 10 | 1–50 | Attempts per round, including the first. |

### How a file counts as up to date

| Choice | When SumaFile treats files as equal |
| --- | --- |
| **Size and modification time** | Equal sizes and modification times within two seconds. |
| **Size only** | Equal sizes. This can skip an edited file with the same length. |
| **Contents, read in full** | The file data matches byte for byte. Reading both sides costs time and may trigger downloads. |

Verification checks newly written files. Choose comparison and verification
separately. [Exceptions for retries, moves and mounts](TRANSFER_TUNING.md#check-modes)

### Engine tuning

![Engine tuning controls for folder scans, queues, buffers, parallel streams and server copies](assets/screenshots/transfer-guide/defaults-engine-tuning.png)

| Setting | Default | Range | Effect |
| --- | --- | --- | --- |
| **Folder scanners** | 8 | 1–64 | Folder listings in parallel per side. At most 32 per side. Automatic modes can adjust the default. |
| **Folder scanners at the source (0 = as Folder scanners)** | 0 | 0–64 | Source override in Custom. |
| **Folder scanners at the destination (0 = as Folder scanners)** | 0 | 0–64 | Destination override in Custom. |
| **Maximum queued items** | 10,000 | 128–100,000 | Pauses scanning when too many files await completion. |
| **Stream buffer size (KiB)** | 4,096 | 64–65,536 | Size of a copy buffer. Network and cloud routes normally use 512 KiB at the default. |
| **Copy buffer budget (MiB)** | 256 | 16–512 | Limits buffer memory per task. |
| **Multi-thread cutoff (MiB)** | 64 | 1–16,384 | Minimum size for copying parts of a file in parallel. |
| **Streams per large file** | 0 | 0–16 | 0 or 1 disables parallel streams. Requires eligible local disks and verification off. |
| **Retry rounds for the whole task** | 3 | 1–20 | Rounds per failing file, including the first. |
| **Wait before retrying (seconds)** | 1 | 0.01–60 | First delay. Later waits double, up to 16 times this value or 60 seconds, whichever is lower. |
| **Let a file server copy between its own folders** | On | — | Allows a compatible server to copy data internally. Verification uses this PC. |

### Forget learned settings

If you changed hardware or networks and Automatic starts poorly, choose
**Forget learned settings** under Advanced options. The next job measures
the route again without using the previous starting values.

### Settings for one task

In a queued or running task, open **Details** and choose **Options**.
In **Task transfer options**,
make your changes and choose **Apply**. The task now keeps its own complete
set of options. **Use defaults** lets it follow the shared settings again.
Files already in progress may finish with their original options.

![Task transfer options with Apply, Use defaults and Cancel buttons](assets/screenshots/transfer-guide/task-options.png)

## Limits worth knowing

- SumaFile normally starts up to four tasks and 32 files at once. Busy drives or
  overlapping paths can make a job wait. [Queue limits](TRANSFER_TUNING.md#limits)
- Copies inherit destination permissions. If a drive cannot store streams
  or extended attributes, review the omission prompt carefully. Approving
  a move without that metadata discards it permanently. If Windows cannot
  preserve EFS encryption, the file fails.
- A link can still point to its old target after copying. SumaFile copies
  supported links themselves. It cannot create junctions on a network
  share and does not traverse drives mounted inside folders. [Folders and links](TRANSFER_TUNING.md#folders)

## Questions and answers

**Why does the row say “Saving to disk”?** Windows is still writing data.
Give the drive time and check **Details** for a specific error or wait.
[Reading progress](TRANSFER_TUNING.md#progress-readout)

**Can a completed file be incomplete after a power cut?** Yes. Ordinary
copies can finish while data is still cached. Enable flushing or verification
when you need Windows to finish writing before the final rename. Eject
removable media safely.

**Can I recover a replaced file?** Check the Recycle Bin on the destination
drive first. If the drive has no bin or recovery was off, look for a backup
or provider version history.

**Can a copy delete files found only at the destination?** Ordinary copies
leave them alone. [Mirror sync](USER_GUIDE.md#compare-a-project-with-its-backup)
can delete them. Check the direction, preview and deletion count first.

**Can I delete hidden partial files?** Leave them with their records and
backups until you’ve [checked what the transfer left behind](TRANSFER_TUNING.md#what-a-transfer-can-leave-in-a-destination-folder).

**Where are the logs?** See [Where failures are recorded](TRANSFER_TUNING.md#where-failures-are-recorded).
Review reports and logs for personal paths before sharing them.

## Four words

| Term | Meaning |
| --- | --- |
| Task | One job in the Transfers window. |
| Pass | One run through the task’s items. A retry or conflict decision can start another. |
| Try | One attempt to transfer a file. |
| Round | A group of tries. A file can wait for the rest of the work before another round. |

## Where the pictures come from

The pictures use generated files on Windows.

<!-- guide-picture-sources -->
Six pictures show the light theme in a local build of 0.8.5. They cover
Settings, Transfer defaults, Advanced options and Task transfer options.
The other eleven were taken by CI run 48348296171, at commit `f7d4481`.
Both runs used the app without plugins.
<!-- /guide-picture-sources -->

Maintainers can refresh the set from the repository root on Windows.

```powershell
pwsh scripts/update-transfer-guide-screenshots.ps1 -Smoke
```

See [Windows runtime verification](development/WINUI_RUNTIME_VERIFICATION.md#refresh-the-transfer-guides-pictures)
for the CI workflow and review steps.
