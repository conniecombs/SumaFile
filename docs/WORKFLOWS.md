# SumaFile Public Beta workflows

[Sync a photo library](#sync-a-photo-library-to-a-second-drive) ·
[Remote files](#remote-files) · [Workflow templates](#workflow-templates) ·
[Memory](#memory-and-performance) · [Data locations](#where-the-new-data-lives)

Use **Ctrl+Shift+P** to find a command by name. The
[user guide](USER_GUIDE.md) covers navigation, comparing files and reading
transfer reports.

## Sync a photo library to a second drive

Start with the [photo library example](USER_GUIDE.md#compare-a-project-with-its-backup)
using copies of a few photos. **Sync folders** works with Windows paths,
including mapped drives and NAS shares. For FTP, FTPS or SFTP, use the
[Remote plugin](#remote-files).

### Choose the direction

Suppose `Beach.jpg` appears only on the right. A left-to-right mirror
proposes deleting it. **Two-way sync** uses the history from **Save pair**
to tell a new file from a deletion.

| History of `Beach.jpg` | What two-way sync proposes |
| --- | --- |
| First comparison | Copy the photo to the left. |
| Previously on both sides, removed on the left | Delete the unchanged photo on the right. |
| Removed on the left, edited on the right | Copy the edited photo back to the left. |

Open **Filters and protection**. To exclude temporary files and cache
folders, enter `*.tmp; Thumbs.db; Cache\`. SumaFile never follows symbolic
links. You can choose to recreate the links themselves. Leave permanent
removal off if you want to recover replaced or deleted files.

### Read the first comparison

1. Choose **Preview**. The separate **Run** button can immediately start
   a simple copy of missing files. Click **Left** or **Right** in the
   preview to check the full path.
2. With **Size and date**, review **Same size, other time**. On a first
   scan, these files count as matches unless you intervene. Two different
   photos can have the same byte count. To check them before syncing,
   choose **Contents (SHA-256)** and preview again. **Verify copied files
   with a checksum** checks only the files you actually copy.
3. Select **Actions and conflicts** to hide assumed matches. **All unresolved
   conflicts** applies across every page, including rows hidden by a filter.
4. Check **Delete left**, **Delete right** and **Protected**. If a folder
   unexpectedly looks empty, close the preview. Reconnect the drive,
   open a known file and preview again. A provider can return an incomplete
   listing. The default warning appears above 20% deletions on either side.
5. Choose **Run sync**. If the saved pair already matches, choose
   **Record matches** to keep the comparison for next time. A one-time
   preview with **Done** leaves the saved history alone.

![Reviewing photos with the same size and different timestamps](assets/screenshots/sync-time-differences.png)

**Size and date** allows a two-second difference. Changing the folders,
direction, comparison method, filters or link handling starts a fresh
comparison. Use **Save as new pair** to keep the original pair intact.
Sync runs only when you start it.

### Recover a replaced or deleted photo

Cancelling leaves completed changes in place. Check the Recycle Bin first.
For retained versions, open **Versions** on the pair or find the run in
**Operation history**. The latter also covers one-time syncs. Use **Open
version folder** to check an unconfirmed save after an interruption.
Restoring to an occupied path gives the recovered file a separate name.

Keep the `.sumafile-versions` folder on the affected drive together with
the [sync records](#where-the-new-data-lives). The default retention period
for saved versions is 30 days. Later runs check for expired versions.
Preview again before resuming work after a restart or disconnection.

For a local copy or move, open **Unfinished transfers**. Turn on
**Full paths** and check both ends before choosing **Resume selected**.
For an older job with an unconfirmed move or sync, compare both folders
and start a fresh operation. **Forget** removes the saved job and leaves
files in place.

## Remote files

1. In **FTP/SFTP manager**, create and test a profile. For SFTP, compare
   the displayed host fingerprint with the one supplied by the server
   owner. Plain FTP sends passwords and data unencrypted.
2. Choose **Open FTP/SFTP in a pane**, select the profile and connect.
   Choose a session sign-in to avoid saving a password.
3. Open the local folder in the other pane. Select local files and choose
   **Upload**, or select remote files and choose **Download**. Check the
   destination before replacing anything. A remote deletion can be permanent.
4. After an interruption, reconnect to the same profile and choose
   **Retry**. Incomplete files restart from the beginning. The local
   **Unfinished transfers** queue cannot reconnect to a server. If a
   rename result is unknown, check the remote and local files before
   starting a new transfer.

![An SFTP folder beside the local destination](assets/screenshots/connection-pane.png)

Adjust bandwidth, retries and replacement options under **Settings →
Plugins → FTP/SFTP connections**. See the [connection reference](REFERENCE.md#ftpsftp-manager)
for authentication options and transfer limits.

## Workflow templates

In the [workflow editor](USER_GUIDE.md#repeat-a-workflow), try
`{date}-{index}-{stem}{suffix}` to number photos while keeping their
extensions. For `Beach.JPG`, `{stem}` gives `Beach`, `{suffix}` gives
`.JPG` and `{ext}` gives `jpg`. Use `{folder}` and `{other}` for the two
local panes. Double braces to insert a literal brace.

**Run program** takes one argument per line. Put `{paths}` on a line by
itself to pass each selected path as a separate argument. Preview the
expanded command before approving it. Stopping the workflow cannot undo
changes made by another program.

## Find missing files and check disk space

If a recent file is missing from a folder search, look for **Windows
index** above the results. Choose **Adjust search** and select **Read the
live folder instead of the Windows index**. For a location you added to
**Search everywhere**, open **Indexed locations** and choose **Refresh**
after changing exclusion patterns. **Remove** drops the index entry
and leaves the files in place.

Open **Disk space map** in the folder you want to check. Select a
rectangle or use the list to explore a subfolder. The map groups entries
beyond the largest 100 per folder. It sums logical sizes, counts each
hard link separately and skips links to other locations. Check for skipped
items before estimating how much disk space you could reclaim.

## Memory and performance

Open **Settings → Storage & cache → Memory and performance**. **Auto**
budgets 64–512 MiB based on physical memory. Choose a fixed limit up to
1 GiB or **Off**, then **Apply**. The choice takes effect in this window
and in new windows. Low memory can temporarily reduce the budget.

Choose **Refresh** after reopening a large folder. A **hit** means the
cache supplied the requested data. **Evicted** counts entries removed
to stay within limits. **Bypassed** counts items too large to retain.
**Clear session cache** releases reusable data and keeps the counters.
Active folders, transfers and the on-disk thumbnail cache use space
outside this budget.

## Where the new data lives

Installed and portable copies use the same Windows profile by default.
Settings, labels and layouts live under `%APPDATA%\com.simplefile.desktop`.
The following paths are relative to `%LOCALAPPDATA%\SumaFile`.

| Path | What it holds |
| --- | --- |
| `search\names.db` | Filename index and indexed locations |
| `sync\<pair ID>\plan.db` | Comparison history, review decisions and version records |
| `transfer-queue\` | Unfinished local copies and moves |
| `operations.jsonl` and `operations.jsonl.1` | Current and previous operation journals |

The Remote plugin keeps profiles in
`plugins-data\com.sumafile.remote\remote-profiles.db` under the application
folder. Saved secrets live in Windows Credential Manager. Back up plugin
data before uninstalling. A settings export leaves out file contents,
sync history, unfinished jobs and credentials. The
[project launcher](USER_GUIDE.md#run-from-this-project) keeps its profile
and plugin data under `.sumafile-local`.
