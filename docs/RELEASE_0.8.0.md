# SumaFile 0.8.0 Release Notes — Public Beta

**Windows 10 version 2004 or later and Windows 11, x64**

SumaFile 0.8.0 Public Beta is the first release in this repository. Use
two panes to compare folders, preview a sync or copy one selection to
several drives. Open **Transfers** to see which files arrived and which
need attention.

**Start with copies of your files.** Keep an independent backup, especially
before testing moves, mirror sync or duplicate cleanup.

## Choose a download

| Package | When to use it |
| --- | --- |
| `SumaFile_0.8.0_x64-winui-setup.exe` | Install for your Windows account, choose plugins and check for later beta updates in Settings. |
| `SumaFile_0.8.0_x64-winui.msi` | Deploy with Windows Installer. Use a new MSI for each update. |
| `SumaFile_0.8.0_x64-winui-portable.zip` | Extract the entire ZIP to a fresh folder and open `SumaFile.exe`. This still uses your Windows profile. |

Get the packages from [this release](https://github.com/conniecombs/SumaFile/releases/tag/v0.8.0).
The installers do not have an Authenticode signature. Windows may warn
about an unknown publisher. The in-app updater checks a separate signature
on Setup using the metadata in `latest-winui.json`.

## Switching from a legacy installation

**Download the beta manually.** Legacy installations check a different
repository for updates. Keep your existing installer or ZIP in case you
need to switch back.

1. Finish any pending transfers, review unfinished jobs and close SumaFile.
2. Back up `%APPDATA%\com.simplefile.desktop` and `%LOCALAPPDATA%\SumaFile`.
   Separately save `plugins`, `plugins-data` and `plugin-approvals.json`
   from your installation folder if present. `plugins-data` includes Remote
   connection profiles. Keep the backups outside that folder.
3. Use the same package type you have now. For **Setup**, run the new
   installer and choose the existing Setup folder. For **MSI**, uninstall
   the previous MSI first. Windows Installer blocks the lower version, and
   uninstalling may remove plugin data. For **portable**, keep the previous
   folder intact and extract the new ZIP separately.
4. Check **Settings → About** for 0.8.0. Review your plugins, saved paths
   and sync destinations before running a job.

To test without sharing settings or recovery records, use a separate
Windows account and a fresh copy of the portable ZIP.

## What to try

- **Compare two folders by content.** Select **Contents (SHA-256)** to
  detect edits even if the file sizes and timestamps match. Inspect
  conflicts side by side, then export the preview before you run a sync.
- **Copy a batch to several folders.** Press **Ctrl+Alt+D**, select the
  destinations and review space per drive. In **Transfers**, filter results
  by path or error to find files that need a retry.
- **Copy to a mounted cloud folder.** In **Settings → Transfers → Advanced
  options…**, add the mount path under **Mounted cloud folders**. SumaFile
  copies through this PC one file at a time and verifies the data it reads
  back. Check the provider separately to confirm the upload.
- **Large files are continued.** When an interrupted copy has a valid
  checkpoint, retry it to the same destination to resume from that point.
- **Find a file again.** Save folder filters and selection rules, search
  logs line by line or use **Ctrl+Alt+I** to inspect text and hex.

See the [user guide](https://github.com/conniecombs/SumaFile/blob/v0.8.0/docs/USER_GUIDE.md)
and [changelog](https://github.com/conniecombs/SumaFile/blob/v0.8.0/docs/CHANGELOG.md).
[Report a problem](https://github.com/conniecombs/SumaFile/issues/new/choose)
with your Windows version, package type and steps to reproduce. Remove
private paths and credentials from screenshots and logs.

## Known Limitations

- A mirror sync can delete files that exist only at the destination.
  Check the deletion count and the direction before running a sync.
- Content comparison can download online-only files. It compares the main
  data stream and skips permissions and alternate data streams.
- Test interruptions and reconnects on your own storage before relying
  on a network transfer. See the [remaining validation](https://github.com/conniecombs/SumaFile/blob/v0.8.0/docs/VALIDATION.md#remaining-validation).

<details>
<summary>Checks for testers and maintainers</summary>

## SimpleFile Data Import

SumaFile reads the `com.simplefile.desktop` profile automatically.
Installed and portable copies under the same Windows account share this
profile. Remote passwords remain in Windows Credential Manager.

## Dogfood 10-Step Script

Use disposable folders with copies of files.

1. Check the package version under **Settings → About**.
2. Open two folders, link the panes and save the layout as a workspace.
3. Reopen the workspace from Home and compare two different text files.
4. Give the files the same name in their respective folders, length and timestamp.
5. Preview a two-way sync by content and inspect the conflict.
6. Choose **Keep both**, run the sync and verify both files on each side.
7. Open the results and compare the reported names to the files on disk.
8. Copy the selection to two more folders and check the per-file results.
9. Save a folder filter, restart SumaFile and apply it again.
10. Review the diagnostics report and remove personal details before sharing.

For future releases, test Setup on a disposable Windows machine with
`npm run smoke:winui-upgrade-from-ref` and `SUMAFILE_PREVIOUS_REF` set to
the preceding release in this repository.
Use a signed test release before claiming in-app updater installation is proven.

</details>
