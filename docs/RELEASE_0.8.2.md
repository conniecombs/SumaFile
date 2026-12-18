# SumaFile 0.8.2 Release Notes — Public Beta Hotfix

**Windows 10 version 2004 or later and Windows 11, x64**

A single file with an unclear rename result no longer locks the destination
or sends you back through a review loop. SumaFile checks new copies, keeps
working on independent files and reports unresolved items in **Transfers**.

## What happens to my files?

- **New copies.** When a rename gives an unclear result, SumaFile can
  compare the source and the final file by SHA-256. This works even with
  **Mounted cloud folders** empty. A match must also pass checks for a
  stable source, destination and storage location. On Windows, SumaFile
  also checks required alternate streams and user extended attributes.
- **Moves and replacements.** A matching hash after an unclear rename
  never authorizes deleting a source or overwriting another file. Keep any
  remaining originals, partial files and backup files until you check both ends.
- **Retry.** Use **Details → Review results** to check the batch. Choose
  **Retry failed files** to retry specific failures. Successful files,
  unconfirmed moves and items without known paths stay out of that retry.
  A sync that stopped needs a new comparison.
- **Remote transfers.** A download with an uncertain result leaves other
  files free to continue. Compare both sides before starting a new transfer.
  An uncertain upload still stops the batch to protect server backups.
- **Older jobs.** In **Unfinished transfers**, check the paths and use
  **Compare contents…** if available. Choose **Resume selected** to
  rescan a saved copy. Compare both ends of
  an unconfirmed move or sync before starting a new operation. **Forget**
  removes the saved job and leaves files in place.

## Upgrade from 0.8.0 or 0.8.1

Let active transfers finish. Back up your profile and plugin data, close
SumaFile and use the package type you installed previously.

| Package | How to update |
| --- | --- |
| `SumaFile_0.8.2_x64-winui-setup.exe` | Run Setup in the current installation folder and keep your plugin selections. |
| `SumaFile_0.8.2_x64-winui.msi` | Run Windows Installer to upgrade your MSI installation. |
| `SumaFile_0.8.2_x64-winui-portable.zip` | Extract to a fresh folder and keep the old one until you have checked your plugins. |

Check **Settings → About** for **0.8.2 Public Beta**. In-app Setup updates
use the signature in `latest-winui.json`. If automatic installation is
unavailable, run the matching installer manually. Windows may display an
unknown publisher warning.

For 1.x installations, follow the [legacy migration guide](https://github.com/conniecombs/SumaFile/blob/v0.8.2/README.md#switching-from-1x).

## Known Limitations

- Verification can download online-only files. A successful read through
  a mount cannot confirm that the provider finished uploading a file.
- To limit transfers through a cloud mount to one file at a time and
  verify each copy, add its root under **Settings → Transfers → Advanced
  options… → Mounted cloud folders**. The list starts empty.
- A disconnected drive, a full disk or a lost service connection can
  still interrupt a batch. Check which items reached the destination
  before retrying. Keep a separate backup before a mirror sync.

<details>
<summary>Checks for testers and maintainers</summary>

## SimpleFile Data Import

SumaFile reads the `com.simplefile.desktop` profile automatically. Installed
and portable copies under the same Windows account share this profile.
Remote passwords remain in Windows Credential Manager.

## Dogfood 10-Step Script

Use disposable folders, a separate profile and copies of files.

1. Save the previous version and a profile with an unfinished copy.
2. Close the app and upgrade using the matching package.
3. Confirm the version in **Settings → About** and check plugin selections.
4. Open **Unfinished transfers** and check that nothing resumed automatically.
5. Manually resume the copy and verify the result.
6. Copy files to a mount that reports an error after a successful rename.
   Also include a source the app cannot read.
7. Check that matching copies complete and the unreadable file appears in the results.
8. Start an unrelated copy on the same share and check it can finish.
9. Choose **Retry failed files** and confirm successful items stay untouched.
10. Interrupt a move and a replacement on disposable data. Check the source,
    destination and any recovery files before taking further action.

Exercise the installer on a disposable Windows machine with
`npm run smoke:winui-upgrade-from-ref`. Use a signed test release before claiming in-app updater installation is proven.

</details>
