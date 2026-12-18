# SumaFile 0.8.1 Release Notes — Public Beta Hotfix

**Windows 10 version 2004 or later and Windows 11, x64**

This patch includes the mounted cloud transfer option missing from early
0.8.0 builds. It also fixes the automated check that could time out while
closing Transfer defaults.

## Upgrade from 0.8.0

Finish transfers, review unfinished jobs and back up your settings and
plugin data. Close SumaFile before running a downloaded installer. Use the
same package type you installed for 0.8.0.

| Package | How to update |
| --- | --- |
| `SumaFile_0.8.1_x64-winui-setup.exe` | Run Setup and confirm the existing installation folder. Keep your plugin selections. |
| `SumaFile_0.8.1_x64-winui.msi` | Use Windows Installer to upgrade the MSI installation. |
| `SumaFile_0.8.1_x64-winui-portable.zip` | Extract to a fresh folder. Keep the old folder until you have checked your plugins. |

[Download 0.8.1](https://github.com/conniecombs/SumaFile/releases/tag/v0.8.1).
Open **Settings → About** after the upgrade and confirm **0.8.1 Public Beta**.
If the app reports that automatic installation is unavailable, run the new
Setup package manually. Published Setup updates use the signature in
`latest-winui.json`. Windows may still show an unknown publisher warning.

For 1.x installations, follow the [legacy migration guide](https://github.com/conniecombs/SumaFile/blob/v0.8.1/README.md#switching-from-1x).

## Using a mounted cloud folder

In **Settings → Transfers → Advanced options… → Mounted cloud folders**,
enter one full folder path per line and choose **Save**. For example, if
`X:\Mounts\Cloud` is a mount inside a NAS share, enter just that folder.
The list is empty by default.

New transfers involving a listed folder run one file at a time through
your PC and verify each copy. Matching contents can prevent repeat copies
when timestamps differ. If a mount gives an unclear response after renaming
a new copy, SumaFile checks the file contents before continuing. That
recovery check cannot authorize deleting a move source or replacing a file.

## Known Limitations

- Verification can download online-only files. Check the provider before
  deleting originals. A local read-back cannot confirm that an upload finished.
- Existing transfer review holds still need manual review.
- A mirror sync may delete destination-only files. Review its preview first.

<details>
<summary>Checks for testers and maintainers</summary>

## SimpleFile Data Import

SumaFile reads the `com.simplefile.desktop` profile automatically.
Installed and portable copies under the same Windows account share this
profile. Remote passwords remain in Windows Credential Manager.

## Dogfood 10-Step Script

Use disposable folders with copies of files.

1. Back up the profile and record the installed version.
2. Close the app and upgrade with the matching package.
3. Check the new version in **Settings → About**.
4. Confirm your saved locations and plugin selections.
5. Enter a mounted folder and save the transfer defaults.
6. Reopen the defaults, choose **Cancel** and confirm the list is unchanged.
7. Copy two sample files into the folder and check their contents.
8. Repeat the copy after changing only a destination timestamp.
9. Modify one destination file and confirm a conflict preserves that edit.
10. Copy the samples back to a fresh folder and compare their contents.

Test Setup on a disposable Windows machine with
`npm run smoke:winui-upgrade-from-ref` to verify the upgrade from 0.8.0.
Use a signed test release before claiming in-app updater installation is proven.

</details>
