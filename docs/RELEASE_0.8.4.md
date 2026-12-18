# SumaFile 0.8.4 Release Notes — Public Beta

**Windows 10 version 2004 or later and Windows 11, x64**

This update addresses stale search results and folder watches after a
service restart. The transfer engine now separates writing a file,
confirming its final name and deciding whether a move can safely remove
the source. Transfer defaults, saved jobs, plugin interfaces and the
update channel stay the same.

## What changed

- When you switch folders or start a new search, results from the
  previous request can no longer take over the new view. If Windows
  Search times out, the folder scan has its own results and count.
- Folder changes share a refresh while a listing is arriving. The last
  update runs promptly when the listing finishes. After a service
  restart, SumaFile subscribes to the open folders again.
- The copy engine checks partial files before resuming. A confirmed
  copy and a file with matching contents can have different ownership.
  That distinction matters for Undo and for protecting the original
  during a move.

## Transfer safety

- If a new copy loses its final rename reply, SumaFile can verify the
  contents. Undo leaves that file alone when ownership is unclear. If a
  batch includes a verified match and a new copy, Undo lists and removes
  only the new copy.
- If the service returns an incomplete reply or one for another transfer,
  check both folders before starting again. A cancellation at the same
  time cannot confirm which files arrived.
- **Retry failed files** keeps the exact destination recorded for a
  partially copied file, including its **Keep Both** name. If that name
  is now taken, SumaFile asks you how to proceed.
- Other independent files can continue. In **Transfers → Details → Review
  results**, check both ends of any unconfirmed move. **Retry failed files**
  excludes completed files and unconfirmed moves. A stopped sync needs a
  fresh comparison.
- If your cloud folder sits inside a mapped drive, add just the mount root
  under **Settings → Transfers → Advanced options… → Mounted cloud folders**.
  This applies in both directions. Verify the upload separately with the
  provider before you remove originals.
- Copies use temporary names by default. **Write directly** exposes eligible
  new files before completion. Bypassing the Windows cache does not turn
  on direct writing.

## Updating from 0.8.0, 0.8.1, 0.8.2 or 0.8.3

Finish transfers, back up your profile and plugins, then close SumaFile for
a manual upgrade. Keep the same package type and check **Settings → About**
for **0.8.4 Public Beta** afterward.

| Package | Upgrade |
| --- | --- |
| `SumaFile_0.8.4_x64-winui-setup.exe` | Use **Settings → Updates** or run Setup in the same installation folder and retain your plugin selections. |
| `SumaFile_0.8.4_x64-winui.msi` | Run Windows Installer with the new MSI. |
| `SumaFile_0.8.4_x64-winui-portable.zip` | Extract to a fresh folder. Keep the old folder until you have checked your plugins and data. |

Setup updates use the signature in `latest-winui.json`. Windows may still
show an unknown publisher warning. For a legacy 1.x installation, follow
the [manual migration steps](https://github.com/conniecombs/SumaFile/blob/v0.8.4/README.md#switching-from-1x).

## Known Limitations

- A merge that replaces many existing files can pause while SumaFile
  records recovery information. Local timings varied widely. Allow the
  transfer to finish or use the transfer controls to cancel.

- The nested mount tests use simulated faults. Local read-back can fetch
  online-only files and does not establish that an upload has finished.
- Drive identification depends on the information supplied by Windows.
  Keep the same device connected throughout the transfer.
- A lost reply during a move or replacement can leave copies on both sides.
  Preserve recovery files and compare the folders before acting.
- Keep an independent backup when trying the beta. See the
  [validation record](https://github.com/conniecombs/SumaFile/blob/v0.8.4/docs/VALIDATION.md)
  for the scope of the local measurements and outstanding checks.

<details>
<summary>Checks for testers and maintainers</summary>

## SimpleFile Data Import

SumaFile reads the `com.simplefile.desktop` profile automatically. Installed
and portable copies under one Windows account share the profile. Use an
isolated account for upgrade and recovery checks.

## Dogfood 10-Step Script

Use generated files and a disposable share and provider account.

1. Keep the previous installer and a profile with a paused copy.
2. Upgrade with the matching package and verify version and plugin choices.
3. Open **Unfinished transfers** twice. Resume only the chosen copy.
4. In Details and List, switch quickly between two populated folders. Check names and selection after a rename.
5. Replace a running search, change folders and clear the results. Check that no old results reappear.
6. Restart the test service. Create a file in the open folder and verify that it appears once.
7. Copy a generated photo tree to a nested mount and back. Repeat with the mount listed. Confirm remote contents independently.
8. Interrupt a staged copy. Resume, verify the result and check that a competing destination survives.
9. Check Undo after a lost rename reply alongside a successful copy. Retry only eligible failures.
10. Restart twice and check both folders, retained evidence and independent new work.

Use `npm run smoke:winui-upgrade-from-ref` for the source-built upgrade.
Check the last published installer separately. Use a signed test release before claiming in-app updater installation is proven.

</details>
