# Links: hard links, symbolic links and junctions

Date: 2026-12-10. Branch: `WorkingBranch`. Status: draft for the owner's approval.

One of three designs drawn up together on 2026-12-10. The other two are
[the context menu editor](2026-12-10-context-menu-editor-design.md) and
[folder sync](2026-12-10-folder-sync-design.md). The owner agreed the order of the work across all
three: links stages 1 and 2 first, then the menu editor's first two stages, then links stages 3 and
4, then sync.

A second reader went through this document as the one who would have to build it. The answers to
their questions are worked in; the ones the author decided alone are under
[Calls made in this design](#calls-made-in-this-design).

## What is wanted, and why

The owner wants to work with links in SumaFile: see them for what they are, make them, and have
copies treat them correctly. On Windows there are three kinds:

* **Hard link:** another name of the same file. All names are equal; the file goes away with its
  last name. Files only, on one NTFS drive.
* **Symbolic link:** a small entry that points to a file or a folder by path, relative or
  absolute, on any drive or share. Making one needs Developer Mode or admin rights.
* **Junction:** a folder that points to another folder by absolute path on a local drive. Needs
  no special rights.

The owner decided: when a symbolic link cannot be made because Developer Mode is off, SumaFile
offers to make it with an admin prompt (UAC).

## How it works today

Read on 2026-12-10 at commit `af60ea4`.

* **Listing** (`crates/simplefile-core/src/dir_list.rs`, about line 850): a reparse point with the
  symbolic-link tag or the mount-point (junction) tag is `is_symlink: true`, with its target in
  `symlink_target`. The two kinds are not told apart. Hard links are not seen: a listing does not
  open files, and the number of names is only known from an open handle.
* **Copy** (`copy_symlink_with_progress` in `crates/simplefile-service/src/progress/execute.rs`,
  `recreate_symlink` in `crates/simplefile-core/src/utils.rs`): a link is made again at the
  destination as a link, through staging and the journal like a file.
* **A real gap:** `recreate_symlink` makes every folder link with `symlink_dir`, a *symbolic*
  link. A junction is copied as a directory symbolic link, which needs Developer Mode or admin.
  On an ordinary PC, copying a folder that holds a junction fails at that item.
* **Delete** (`delete_entry` in `crates/simplefile-core/src/file_ops.rs`): a link is removed as a
  link (`remove_dir` for a folder link), never its target. A folder holding links is removed with
  `remove_dir_all`, which does not follow them.
* **Duplicates** can replace copies with hard links (`crates/simplefile-core/src/duplicates/act.rs`)
  and count hard links to one file once.
* **Nothing makes a link on request.** No part of the app runs elevated.

## Goals

1. Show what each link is: its kind, its target, whether the target is missing, and for a file
   how many names it has and what they are.
2. Go from a link to its target.
3. Make hard links, symbolic links and junctions: by "Paste as" after a Copy, and from a
   "Create link" dialog.
4. Undo the making of a link.
5. Make symbolic links without Developer Mode, after an admin prompt.
6. Copy junctions as junctions.
7. Let the user choose what a copy does with links: keep them as links, copy what they point to,
   or leave them out.
8. Keep a copied tree's hard links: a file with several names inside the selection is copied once
   and its other names are linked to the copy.
9. Count a file with several names once in folder sizes.

## Not in this design

* Mounting drives into folders (volume mount points), cloud placeholders, Windows Subsystem for
  Linux links and `.lnk` shortcuts (shortcuts exist already).
* Making links on FTP/SFTP sites.
* Changing where an existing link points (delete it and make a new one).
* An admin prompt during transfers. A copy that cannot make a symbolic link fails that item and
  says how to turn on Developer Mode; it does not stop a running copy for a prompt.

## What must not happen

* Deleting a link deletes what it points to.
* A copy that follows links goes round a loop, or follows a link out of the drive's folders it was
  asked to copy without the user having chosen "copy what they point to".
* The elevated helper does anything but make the symbolic links it was asked to make, at paths
  that do not exist yet.
* One link that cannot be made fails a whole copy.
* A listing gets slower because of links: nothing is opened per file to show them.

## Approaches considered

**Symbolic links without Developer Mode.**

* **A small elevated helper per batch (chosen).** One admin prompt for all the links of one paste
  or dialog. Everything else stays unelevated.
* Restarting SumaFile as admin: rejected. Drag and drop from unelevated programs stops working,
  and every plugin would run as admin.
* Only explaining Developer Mode: what the owner did not choose. It stays as the message where a
  prompt is not possible (during a copy).

**Keeping hard links in a copy.**

* **Note each file's identity while it is copied (chosen).** The copy opens every file anyway, and
  the handle gives the number of names and the file ID at no cost.
* Finding them afterwards by comparing the destination: rejected; it reads everything twice.

## The design

### Stage 1: show links, go to the target, copy junctions as junctions

* **Kind in the listing.** `FileEntry` gets `link_kind`: `symbolic-file`, `symbolic-folder`,
  `junction`, `mount-point`, or absent for anything else, from the reparse tag the listing already
  reads. A mount-point tag whose target starts with `\\?\Volume{` is a drive mounted into the
  folder (`mount-point`); any other is a junction. `is_symlink` stays for older readers and is true
  for all four. The IPC schema adds the field as optional, and the binary listing frame gets flag
  bits for it.
* **Broken links.** For entries that are links only, the listing asks whether the target exists
  (one look per link, not per file) and sets `link_state`: `ok`, `broken` or `not-checked`. Only
  targets on local fixed drives are looked at; a target on a share, a removable drive or a drive
  that is not there is `not-checked`, so that a listing never waits for a server or wakes a
  sleeping disk. A folder of ten thousand files and two links costs at most two looks.
* **Drives mounted into a folder** are shown as "Drive mounted here". Opening one shows the drive,
  as today. They are never made again by a copy and never followed (see Stage 4).
* **Display.** A link badge on the icon. A "Link" column, off by default, says "Symbolic link to
  …", "Junction to …", or "Broken link to …". The number of names of a hard-linked file is an
  on-demand column like the other columns that read file details (it opens each file), off by
  default.
* **Properties** of a link: its kind, its target as written, the target resolved, and whether it
  is missing. Of a file: the number of names, and when more than one, the list of its other names
  on the drive (`FindFirstFileNameW`, local NTFS only; elsewhere "not known on this drive").
* **Go to target.** A command and a menu item on links: a folder link opens its target folder; a
  file link opens the target's folder with the target selected. A broken link says so. Not offered
  on a drive mounted into a folder.
* **Junctions copied as junctions.** `recreate_symlink` reads the source's reparse tag. A
  junction is made again as a junction (see Stage 2 for how), pointing where the source points. A
  symbolic link is made as today. A junction cannot be made on a network share (the server would
  resolve it on its own drives): there that item fails with "A junction cannot be made on a
  network share. Choose 'Copy what they point to' to copy its contents." A drive mounted into a
  folder is skipped and reported as "A mounted drive is not copied".

### Stage 2: make links

* **One file-service method, `create_link`,** with `kind`, `target`, `link_path`. It checks the
  rules of the kind, makes the link, and returns the path and the link's identity (as
  `file_identity` does since audit fix F20). Errors say what is wrong in words:
  * hard link: the target is a file; both paths are on the same NTFS drive; the file has fewer
    than 1,023 names;
  * junction: the target is a folder on a local drive (not a share), given as an absolute path;
  * symbolic link: Developer Mode is used when it is on (the unprivileged-create flag); without
    it the method fails with a distinct error, `NEEDS_ELEVATION`, and the app offers the prompt
    (Stage 3 until then: the message says how to turn on Developer Mode).
* **Making a junction.** There is no system call for it. The service creates an empty folder,
  opens it as a reparse point and sets the mount-point reparse data with
  `FSCTL_SET_REPARSE_POINT` (target as `\??\C:\…`). If that fails, the empty folder is removed.
* **Paste as.** A "Paste as" submenu next to Paste, enabled when the clipboard holds copied (not
  cut) files: "Hard link", "Symbolic link", "Junction". An item that cannot apply to what is on
  the clipboard is greyed out with the reason in its tooltip (for example "Hard links are for
  files on the same drive"). Each link takes the name of its target. A name that is taken goes to
  the existing conflict prompt with Skip and Keep both; Replace is not offered.
* **Create link dialog.** Kind, target (typed or browsed), name and folder (the current folder by
  default), and for a symbolic link "relative" or "absolute" (relative by default when both are on
  one drive). It shows the rules of the kind chosen and why the Create button is off when it is.
* **Undo.** Each link made goes on the Undo stack with its identity, as a new file does
  (`src-winui/SimpleFile.Core/UndoStack.cs`): Undo checks that the name still holds that link and
  sends the link to the Recycle Bin. That removes the link, never its target.

### Stage 3: the admin prompt for symbolic links

* **The helper.** A new program, `sumafile-link-helper.exe`, in a crate of its own
  (`crates/sumafile-link-helper`), installed beside the service by the setup, the MSI and the
  portable ZIP.
* **What it does, and nothing else:** makes the symbolic links named on its command line. For each
  it refuses a link path that already exists, a link path under the Windows folder or a Program
  Files folder, and a path that is not absolute. It writes one result line per link to the result
  file named on its command line and exits.
* **How it is started:** `ShellExecuteExW` with the verb `runas`, which shows the admin prompt.
  The links of one paste or one dialog go in one start, so one prompt; a list too long for one
  command line (32,767 characters) is split into several starts. The app waits for the helper
  (`SEE_MASK_NOCLOSEPROCESS`) for at most a minute, then reads the result file from its own
  temporary folder.
* **A declined prompt** is reported as "Not made: the admin prompt was declined", per link.
* **Undo** of a link made by the helper works as for any link: removing a symbolic link needs no
  special right.

### Stage 4: links in transfers, and folder sizes

* **A setting, "Links when copying"**, in the transfer policy (`links`: `keep`, `follow`, `skip`),
  on the Transfers settings page and in a task's own options. It applies to copies, including the
  copies that follow a comparison. **A move always moves links as links**, whatever the setting: a
  move that followed a link would delete the files it points to, which lie outside the selection.
  The FTP/SFTP plugin keeps its own rule (it does not follow links) and is not changed here.
  * **Keep as links** (the default, today's behaviour): files and folders that are links are made
    again as links of the same kind.
  * **Copy what they point to:** a link is copied as the file or folder it points to. A loop is a
    folder link that leads to one of the folders above it (told by identity along the chain of
    folders that led there); such a link is made at the destination as a link, as "keep" would,
    and reported. Two links to the same folder, or a link beside the folder it points to, are not
    loops: both places are copied in full. A link whose target is missing is reported and skipped.
    A drive mounted into a folder is never followed.
  * **Leave out:** links are skipped and counted as skipped.
* **A symbolic link a copy cannot make** for lack of rights fails that item with "Symbolic links
  need Developer Mode on this PC (Settings > System > For developers)". The rest of the copy goes
  on.
* **Hard links kept.** When a copied file has more than one name, the pass notes its identity and
  the destination path of its copy. A later name of the same file within the same pass is made as
  a hard link to that copy when the destination supports it (same NTFS drive); otherwise it is
  copied as today. Moves within one drive are renames and are not affected.
* **Folder sizes** count a file once per identity, using the file ID that the folder query
  returns where the drive gives one; no file is opened for it. Where no ID is given (FAT, many
  shares), each name counts, as today.

## Tests

* Rust, on Windows: making each kind; each rule's refusal; a junction copied as a junction; a
  link-following copy that meets a loop; hard links kept within a pass; Undo removing a link and
  never its target. Symbolic-link tests run where the right is held (CI runners have it) and skip
  where it is not, as the existing link tests do.
* The helper: its argument reading and its refusals as plain functions; one run unelevated on CI
  making a link in a temporary folder.
* C#: Paste as availability and its reasons; the dialog's rules; Undo.
* The UI smoke: Paste as hard link and junction in the smoke folder, the Link column, Go to
  target, and the visibility check on the dialog.
* New integrity rules: "Deleting a link never deletes its target", "A copy that follows links
  never goes round a loop", "The link helper makes only symbolic links, at paths that do not
  exist".

## What is left to the builder

The badge's look, the column texts, how the on-demand column is fetched, the helper's result file
format, and the order of the work within a stage.

## Calls made in this design

Decided by the author, not by the owner:

* The listing tells symbolic links and junctions apart from the tag it already reads, and checks
  only links for a missing target.
* The number of names is an on-demand column, not part of every listing.
* "Paste as" offers Skip and Keep both for a taken name, not Replace.
* No admin prompt during a transfer; a symbolic link the copy cannot make fails that item.
* The helper is a separate Rust program, started once per batch, that makes symbolic links only.
* Folder sizes count a file once only where the drive gives file IDs without opening files.
* A move always moves links as links; "Links when copying" applies to copies only, and the
  FTP/SFTP plugin keeps its own rule.
* "Copy what they point to" stops only at real loops; a loop's link is made as a link.
* Drives mounted into folders are shown as such, and never copied or followed.
* The broken-link check looks only at targets on local fixed drives.
* A junction that would land on a network share fails that item.
* Undo of a made link follows the pattern of a new file: identity check, then the Recycle Bin.
