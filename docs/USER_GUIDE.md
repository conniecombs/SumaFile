# Using SumaFile Public Beta

[Install SumaFile](../README.md#install) and start with two folders of
test files. Keep an independent backup before trying a move, a mirror
sync or duplicate cleanup. If you already use SumaFile, back up your
[profile and plugin data](../README.md#settings-and-data-locations) first.

Press **Ctrl+Shift+P** to find any command by name or shortcut. For
example, type `copy move` to choose where a selection goes. **F1** shows
the shortcuts currently in effect. Choose **SumaFile Help and task guide**
in the command palette for instructions and a button that opens each tool.

![Task guide with steps for sending files to another folder](assets/screenshots/task-guide.png)

[Get started](#get-started) · [Navigate](#keep-two-projects-open) ·
[Compare and sync](#compare-a-project-with-its-backup) ·
[Copy](#deliver-a-selection-to-several-folders) ·
[Filter](#filter-the-current-folder) · [Search](#investigate-a-log) ·
[Review](#review-a-photo-shoot) · [Clean up](#review-duplicate-copies) ·
[Automate](#repeat-a-workflow) · [Verify](#send-a-large-file-in-parts)

## Get started

Use the **magic box** to enter a path, search, filter the active folder or
run a command. Press **Ctrl+L** to edit the path or **Ctrl+F** to search.
The **Second pane** and **View** buttons sit beside the box. In a narrow
window, open the **View** menu to find both controls.

Choose **Second pane** or press **F6**. Open a test folder in each pane,
select a file and press **Ctrl+Alt+C** to copy it across. Check the
destination and open **Transfers** to review the result. Use **Ctrl+Alt+H**
to return to Home and reopen recent folders or saved workspaces.

In a narrow window, open **Menu** to reach the same eight headings.
Use **Transfer** to copy to the other pane. For other tasks, follow these paths.

| Task | Menu |
| --- | --- |
| Create a blank file or a text document | File → New file |
| Create a link or follow its target | File → Links and shortcuts |
| Restore deleted items | File → Recycle Bin |
| Use a saved selection rule | Edit → Selection |
| Show hidden files or change the folder layout | View → Layout |
| Reopen a closed tab | View → Home and tabs |
| Apply a workspace profile | View → Profiles |
| Edit ratings, notes or labels | Organize → Labels and ratings |
| Search the current folder or across indexed folders | Tools → Search |
| Apply a saved folder filter | Tools → Folder filters |
| Compare files or verify checksums | Tools → Inspection |
| Find duplicates or see disk usage | Tools → Storage |
| Run a saved workflow | Tools → Workflows |

Under **Plugins**, choose a plugin by name to see its commands.
Open **Plugins → Pinned** for pinned actions. A pinned panel action shows
or hides its panel.

Right-click a file or folder to cut, copy, rename or delete it. For several
items, choose **Advanced rename**. Use **Copy or move to** to pick a folder.
When another pane or an upload destination is available, look under **Send to**.

| Right-click | Where to look |
| --- | --- |
| A selection | **Clipboard** for Copy path, Paste as file and link options |
| A folder | **Organize** to bookmark it, create a shortcut or edit labels |
| An archive | **Archive** to inspect or extract its contents |
| A selection | **Inspect** for file type summaries, image labels and text format, depending on your enabled plugins |
| A selection | **More actions** for checksums, the Windows context menu and Delete permanently |
| Empty space | **Storage** for a disk map or duplicates, **Tools** for workflows and terminals |
| A column header in Details | **Presets**, **Move column** or **Size to fit** |

Plugins that contribute to **Inspect** share one submenu at the position of
the first visible plugin in each menu. In **Settings → Context menus**, you
can still move or remove each plugin by name. Preview shows the combined menu.

Customized right-click menus keep their saved order. To use the new layout
for one menu, open **Settings → Context menus**, select it and choose
**Reset this menu**. Saving replaces your custom arrangement for that menu.

**Settings → Toolbar** keeps your saved command order, separators and
plugin pins when you save settings or export and import them. **Icons only**
and **Icons and labels** change how **Second pane** and **View** appear.
Labels hide automatically when space is tight.

![Home with recent folders, workspaces, saved pairs and shortcuts](assets/screenshots/home.png)

| I want to | Shortcut |
| --- | --- |
| Open Home | Ctrl+Alt+H |
| Find an open tab by name, color or path | Ctrl+Alt+T |
| Open a second pane and link its navigation | F6, then Ctrl+Shift+L |
| Find names and file contents under the current folder | Ctrl+Alt+F |
| Search across indexed folders | Ctrl+Shift+F |
| Read a large file as text or hex | Ctrl+Alt+I |
| Select by rule or invert the selection | Ctrl+Shift+A or Ctrl+I |
| Copy or move to a chosen folder | Ctrl+Alt+D |
| Copy or move directly to the opposite pane | Ctrl+Alt+C or Ctrl+Alt+M |
| Create a file from clipboard data | Ctrl+Alt+V |
| Export the selection or current view | Ctrl+Alt+E |
| Edit and preview workflows | Ctrl+Alt+W |

## Keep two projects open

1. Open your working folder. Right-click its tab, choose **Customize tab**
   and call it *Studio*. Give it a color. Lock it to keep a starting point
   while you browse in other tabs. Pinning keeps the tab from being closed.
2. Select an arrow in the path bar. The menu marks the current subfolder.
   Type part of a sibling's name and use the arrow keys to select a match.
   **Enter** opens it here, **Ctrl+Enter** opens a new tab and **Shift+Enter**
   opens the other pane. Press **Ctrl+L** to edit the full path.
3. Use **F6** and open the corresponding archive folder on the other side.
   Press **Ctrl+Shift+L**. Both panes now follow matching subfolders.
   A missing counterpart leaves the other side in place.
4. Choose **Home → Workspaces → Save current**. To reuse that setup on
   another machine, export the workspace profile and inspect its paths
   before importing it. Profiles arrange views. They do not copy files.

![Two linked folders with one changed budget file and different sets of photos](assets/screenshots/paired-folders.png)

Back, Forward and switching tabs can restore the first visible row and
up to 512 selected items in the current window. If a selected file has
vanished or changed, check the selection again. **Alt+Up** returns to
the parent and reveals the folder you left.

If a location hangs, stop the read with **Esc**, go back or retry. When
a refresh fails, a warning can appear above the last successful listing.
Use **F5** to confirm the current contents before acting on it.

## Filter the current folder

Open **Filter this folder** in the command palette. Type in the bar to
narrow the active pane. The other pane keeps its own filter. **Esc**
clears the filter. A plain word matches anywhere in a name.

| Type this | What stays visible |
| --- | --- |
| `*.jpg;*.png;!draft*;size:>=2MiB` | JPEG and PNG files of at least 2 MiB, excluding names starting with draft |
| `kind:folder;202?` | Folders named 202 followed by one character |
| `size:>=1MB;size:<5MB` | Files from 1,000,000 to 4,999,999 bytes |
| `name:plan;draft` | Names containing the literal text `plan;draft` |

Masks match the entire name, ignoring case. Use `*` for any number of
characters and `?` for one. Any included name can match. An exclusion
or unmet size condition removes the entry. Use whole numbers for sizes.

Press **Ctrl+Enter** in Filter mode to open **Folder filters**. Enter a
name, choose **Add**, then **Save and apply**. Find the saved name with
**Ctrl+Shift+P** in another folder. **Update** edits an existing filter.
**Cancel** discards changes in the dialog. You can keep up to 100 filters.

![Filter examples, editable expression and saved filters](assets/screenshots/folder-filters.png)

## Compare a project with its backup

The `+` and `≠` markers in the linked panes use available listing details.
For a decision about file contents, use the comparison tools.

- **Compare with other pane** reviews differences and lets you inspect
  proposed transfers. Review space and the direction before copying.
- **Compare files side by side** accepts two selected files or one in
  each pane. Use **Changes only**, **Ctrl+F** and **F7** or **Shift+F7**.
  Select a row to see the full text. The text comparison covers UTF-8
  files up to 2 MiB and 2,000 lines per side. Larger or binary comparisons
  display a bounded sample of differing offsets.
- **Home → Sync folders** offers two-way sync and one-way mirrors. In
  a mirror, extra destination files may be deleted. Confirm both roots,
  the deletion count and any exclusions before starting.

![Sync preview with proposed copies, two conflicts and a disabled Run sync button](assets/screenshots/sync-review.png)

Choose **Contents (SHA-256)** when file sizes and dates might be
misleading. This reads the included files and can download remote data.
The check covers the main file contents. Check access permissions, named
streams and other metadata separately. Switching comparison methods starts
a new baseline.

For example, to mirror a photo library, open the source on the left and
a dedicated backup folder on the right. Choose **Mirror left → right**.
An extra photo on the right is a proposed deletion even on the first run.
If both folders contain originals you want to keep, preview **Two-way
sync** instead.

1. In **Filters and protection**, review exclusions, retention and the
   deletion threshold. **Save pair** keeps the settings and comparison
   history for later.
2. Choose **Preview**. If a drive unexpectedly appears empty, close the
   preview and check its connection and folder path before continuing.
3. Select **Compare** on a conflict. Return to the review and decide
   which copy to keep, keep both or skip the item. A bulk choice can
   affect rows hidden by your filter.
4. Check the proposed deletions and the direction of each copy. **Export**
   saves a JSON preview outside both folders. It may contain full paths.
5. Choose **Run sync** when you’re ready to apply the reviewed changes.

A sync waits for a local copy, move or sync in the same transfer queue
that overlaps either folder. A paused job still reserves the folders.
The sync checks the reviewed items again after waiting. If you restart
SumaFile, compare the folders again before starting a new sync.

**Keep both** preserves the two versions under the original name and a
dated conflict name on each side. Both copies are staged before either
conflict name appears. If a file is open, close the program using it and
compare again. After an interruption, check both folders before retrying.

In **Transfers**, expand **Details** on the finished sync and choose
**Review results**. Select **Failed** to see what needs attention, or
**All items** to find a saved conflict name. **Copy relative paths**
copies the filtered list. An unconfirmed item may have changed on disk.
Compare the folders again before deciding what to do with it.

![Sync results with the actual conflict name, one failed action and one skipped file](assets/screenshots/sync-results.png)

**Save report** writes the outcome as JSON outside both roots. This
includes counts for the entire run and details for up to 5,000 completed
actions and 1,000 each for failed, skipped and protected items. Long
paths or messages can reduce those limits. Check the count of omitted
details. Save the report before removing the row or closing SumaFile.

After a run, open **Operation history** or the saved pair to review
retained versions. Check the proposed restore target and the date of any
newer copy before restoring.

## Deliver a selection to several folders

Select the files and press **Ctrl+Alt+D**. Type part of a tab, bookmark,
drive or recent folder name. Click a result, browse, or paste a full
folder path and choose **Add**. You can copy to 16 distinct folders.
A move takes one destination.

![Two destinations with estimated space on their shared volume](assets/screenshots/transfer-destinations.png)

For regular deliveries, add the folders once. Choose **Saved lists**,
enter a name and click **Save current**. Next time, select a different
batch of files, open **Saved lists**, review the paths and choose **Add
list**. This checks every location. It leaves the files untouched until
you start the transfer. Removing a list keeps its folders. The lists are
specific to this profile and store folder identities.

![A saved destination list with both paths visible before use](assets/screenshots/destination-lists.png)

**Check space** combines estimates for folders on the same volume. Free
space can change. Compression, quotas, sparse files and allocation units
can affect actual use. Review any warning about named streams or extended
attributes before approving a copy to a filesystem with different support.

Each destination has its own job, conflicts and Undo step. If one fails,
check **Transfers** for the result of the others. After restarting, open
**Unfinished transfers** and review the proposed paths. If a destination
was replaced, select it again only after checking the drive and folder.
New saved jobs include checksums for the requested operation and each
pair of paths. If a job cannot be read, check the source and destination
before starting a new transfer. Older saved jobs still open with their
original checks. These checksums cover the queue record. To check the
copied data, use content verification.

If a drive or NAS share contains an rclone mount, add just that folder in
**Settings → Transfers → Advanced options… → Mounted cloud folders** and
choose **Save**. New transfers in either direction use one file at a time
and verify the copy through the mount. Confirm the upload in the provider’s
own app or website before deleting originals. See [mounted cloud folders](TRANSFER_GUIDE.md#mounted-cloud-folders)
for examples and recovery advice.

See the [transfer guide](TRANSFER_GUIDE.md) for queue controls and retries.

### Check what arrived

When a rename returns an unclear result, SumaFile checks eligible new
copies even if the list of mounted folders is empty. An unresolved file
appears in the transfer results. Other independent files can continue.
Choose **Retry failed files** on the finished row to repeat eligible
failures. Check both ends of an unconfirmed move or replacement before
starting it again.

An older saved job does not lock its destination. In **Unfinished transfers**,
use **Compare contents…** if available to check files without changing them.
Choose **Resume selected** for a saved copy. For an unconfirmed move or
sync, compare the folders and start a fresh operation. **Forget** removes
only the queue entry.

In **Transfers**, open **Details → Review results** for a finished copy
or move. Search the source, destination or error message. Pick a pass to
check a retry. A file can fail on the first pass and succeed on the next.
**Omitted streams** identifies results for which some Windows data
streams were left out. **Partial files** shows what was kept at the end
of that pass. Later retries or cleanup can change what remains on disk.

Use **Next** or **Previous** to browse up to 200 results per page.
**Copy listed paths** copies just that page. Completed copies and moves
show their destinations. For folder merges the list also includes the
changes reported inside the folder. **Save report** includes all retained
passes. Very large passes may have counts only. The report can contain
full paths and error messages. Check it before sharing.

## Investigate a log

1. Press **Ctrl+Alt+F** in a log folder. Use **Wildcards** with `*.log; *.txt`,
   put `error \d{3}` in **Text inside the file**, and enable **Regular
   expression** for the contents. Exclude `archive/; **/temporary/*.txt`.
   Set date, depth and result limits if needed.
2. Choose **Find**. By default the content scan reads UTF-8 and
   BOM-marked UTF-16 files under 2 MB. For larger logs, select **Search
   line by line**. This checks files up to 256 MiB. Matches stay within
   one line and `^` and `$` refer to that line. Files with a line over
   2 MiB are skipped. Check the coverage message for skipped items.
   Use **View match** to inspect the matching bytes. A changed file
   opens without the old highlight.
3. In the viewer try `L5000`, `0x1000`, `4096` or `75%`. Use **Follow end**
   for a growing log. Switch to hex to inspect the bytes around a match.
   The viewer reads blocks and leaves the file available to its writer.
4. Use **Adjust search** to refine the criteria. **Save search as smart
   folder** keeps the search for next time. **Save these results as a
   collection** keeps the particular paths you found.

![A read-only viewer with a match at byte 10,747,900 in a 16 MiB file](assets/screenshots/file-viewer.png)

For filename lookup across drives, use **Ctrl+Shift+F**. Add local folders
under **Indexed locations**, choose exclusions and decide whether to keep
them up to date. Other windows can search the last completed index during
a refresh. Cancelling a scan keeps the prior snapshot. Searches of very
short names use a prefix.

## Review a photo shoot

Use **Flat view including subfolders** to bring a tree into one view.
Press **Ctrl+Shift+A**. Include `*.jpg; *.png`, exclude `draft*` and try
`!isFolder && size > 1MiB` as the condition. Review the count before
applying the selection. **Ctrl+I** inverts it.

Open **Save or manage rules**, enter a name and choose **Save as new**.
Pick the rule under **Start with** or type its name in the command
palette. Preview it against the current folder before applying it.
**Update** changes a saved rule or its name. You can keep up to 100.

![Saving a named selection with include, exclude and size criteria](assets/screenshots/saved-selection.png)

Use **Manage labels** to create *Ready for print*. Choose **Edit labels**
to add it to a selection, then **Edit rating and note** to give the batch
a rating. **Columns and highlights** accepts expressions such as
`hasLabel('Ready for print')`. Use the Labels column to see assignments.

![Saved ratings and notes filtered by the Ready for print label](assets/screenshots/review-catalog.png)

**Home → Ratings and labels** searches saved paths, notes and labels
even when a drive is disconnected. Edit a note, reveal one file, save a
collection or export the matching records. Ratings and labels belong to
the local profile. A catalog match can point at a file that has moved.

Use **Ctrl+Alt+E** to make an inventory. Pick the selected rows or the
filtered view, choose and order columns, then preview CSV, TSV, JSON or
HTML. **Copy table** puts tab-separated text on the clipboard. Folder
totals and unavailable on-demand details can be blank.

![Choosing columns and checking an inventory before saving JSON](assets/screenshots/file-list-report.png)

Use **Ctrl+Alt+V** to turn clipboard text, a bitmap or file paths into a
new file. For text choose encoding and line endings. Images are saved as
PNG. Pasting a set of paths creates a list, leaving the originals in place.

## Review duplicate copies

1. Run **Duplicate checker**. Choose a content scan and add the folders
   you want to compare. Mark any folders whose copies must always stay.
2. Review the groups. Check only copies you want to remove. Keep at least
   one copy per group. A name or size match alone cannot authorize cleanup.
3. Choose **Move to the Recycle Bin** when possible. If the bin is
   unavailable, the app asks before deleting permanently. Cancel that
   prompt to keep the files.
4. For a long check or cleanup, **Cancel** stops further work. Wait for
   the current operation to finish. Undo covers files for which Windows
   returned a Recycle Bin entry.

The service reads file contents again before removal or hard-link
replacement. On Windows it also checks alternate data streams, user
extended attributes and encryption status. A difference can explain
why two apparent copies were left alone. Inspect those files separately.

Hard links are names for the same file on one drive. Changes, permissions
and timestamps are shared. Replacing a file with a hard link and deleting
permanently cannot be undone. Keep a separate backup.

**Large files and duplicates** offers a shorter scan of the current tree.
The size threshold controls the large-file list. Recycle on a duplicate
checks its group, even from the large-file list. If a unique large file
has changed or been replaced, scan again before deciding what to remove.

### Check a partially completed batch

After a problem with recycling, restoring, removing duplicate copies or
creating hard links, the results window lists the items that need
attention first. Select a row to read the full path and reason. Search
by part of a path or message, or choose **Completed** to see what
succeeded. **Copy listed paths** copies only the paths matching the
current view. Check the Undo count before relying on it for recovery.

![Review files that need attention and copy just their paths](assets/screenshots/file-results.png)

## Repeat a workflow

Try this on copies of a few files with extensions.

1. Press **Ctrl+Alt+W**. Create a workflow that uses the selection.
2. Add a **Copy** step to `Sorted\{ext}` with the condition
   `size > 0 && !isFolder`. Add a **Rename** step using
   `{=pad(index,3)}-{stem}{suffix}`.
3. Preview the source, output and sequence of changes. Check the
   numbering and the proposed locations. Resolve collisions before
   approving the run.
4. Save the workflow, assign a button or shortcut, and try it with
   another selection. Inspect imported steps, conditions, executables
   and arguments before running them.

For a rename alone, try **Advanced Rename**. Change the order before
numbering, check the preview and save a preset. For timestamps and file
attributes, choose **Edit dates and attributes** and review the affected
paths before applying changes.

## Send a large file in parts

1. Select a file and choose **Split or join files**. Pick a part size
   and a new folder name. A set can contain up to 9,999 parts.
2. Choose **Split** and then **Open folder**. Keep the numbered files
   and the `.sfparts.json` manifest together. The manifest contains SHA-256
   hashes for the parts and the combined file. Splitting preserves file
   contents only.
3. At the destination select a part or the manifest. Use **Check parts**
   to verify without writing an output. Use **Join parts** with a new
   name, then **Show in folder**. Both operations keep the original parts.
4. With plain numbered files, a missing last part can go unnoticed.
   Supply the SHA-256 from the sender when possible. If you confirm the
   part count yourself, compare the joined hash with the original.

For separate files, use **Create or verify checksums**. For an archive,
start with **Inspect archive contents**. Review names that Windows will
change and entries that cannot be extracted. Choose a fresh destination.

To recycle a ZIP file, select the ZIP itself in its containing folder.
Removing entries from inside the archive rewrites it permanently.
SumaFile asks for confirmation even if ordinary Recycle Bin prompts
are off. Select archive entries separately from ordinary files.

## Find a setting

Search in **Settings** for a control such as **Maximum cache size**. If
the thumbnail cache is off, the search takes you to the switch that
reveals the slider. Press **Escape** or choose **Clear search** when
there are no matches. Searching does not save or reset your preferences.

## Move settings between profiles

Use **Settings → Shortcuts** to search for a command or chord. Record
a new shortcut, check which command currently uses it, then choose
**Reassign** only if you want to move it. Save the change. **F1** shows
the new binding. The shortcut page also imports and exports bindings.

For a broader transfer, choose **Settings → Backup & reset → Export
settings** in the source profile. In the destination profile choose
**Import settings** and inspect the list. Select **Details** for the
current value and the proposed value. Review unchecked changes carefully,
especially workflows, sync pairs and disabling delete confirmations.

![Settings import review with selected changes and per-item details](assets/screenshots/settings-review.png)

Choose **Apply selected** to save the checked changes together. If a
reviewed value changed while the dialog was open, reopen the review.
Choose **Undo last import** to compare current values with the ones
saved before import. SumaFile leaves later edits unchecked. Select the
values you want back and choose **Restore selected**. Unchecked changes
remain available until you import another file. An older backup can
require you to check each change yourself.

![Restoring one setting while protecting a later edit](assets/screenshots/settings-restore.png)

A settings file may contain personal folder paths and command arguments.
Keep it private.

## Run from this project

After building, double-click **[Run SumaFile.cmd](../Run%20SumaFile.cmd)**.
It runs `dist\winui\payload\SumaFile.exe` and keeps a separate profile,
index, logs and optional plugin packages in `.sumafile-local`. Launching
the executable directly uses the usual user profile. Close the project
copy before replacing the build.

The local launcher still works on real files. Start with two disposable
folders. Keep a separate copy of any profile or recovery data you need,
especially on a temporary drive. A source archive excludes both the build
and the local profile. Saved remote credentials use Windows Credential
Manager. Choose a session sign-in to avoid keeping a password there.

## Report a problem

Open **Settings → Diagnostics → Save diagnostic report**. Logs and plugin
errors are optional. Edit any private information out of the preview before
choosing a file. Saving writes a local text document. Review it before
sharing. See [Support](SUPPORT.md) for the log locations.

See the [Public Beta release notes](../README.md#release-notes) and
[remaining validation](VALIDATION.md#remaining-validation) for known limits.
