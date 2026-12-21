# SumaFile 0.8.6 Release Notes — Public Beta

**Windows 10 version 2004 or later and Windows 11, x64**

## What changed

- **Unpack folder here** keeps the original selection while you decide
  what to do with duplicate names. Redo leaves folders you recreated
  before Undo in place, even when they end up empty.
- **Sync folders** keeps the latest preview on screen when you switch
  pages or filters quickly. If the review changes before you apply a
  decision, SumaFile asks you to compare the folders again. Check the
  proposed copies and deletions before choosing **Run sync**.
- If the **Settings** window fails to open, you can try again without
  restarting SumaFile.
- **Transfers** uses the same rules to start a queued task and explain
  why it is waiting. Your transfer defaults and saved jobs stay the same.
- New [photo examples](https://github.com/conniecombs/SumaFile/blob/v0.8.6/docs/assets/screenshots/photo-sets/README.md)
  show the same collection in Photos view, Quick Look, Advanced Rename
  and Duplicate Checker.

## Updating

Finish transfers, back up your profile and plugins, and keep the same
package type. After updating, check **Settings → About** for **0.8.6 Public Beta**.

| Package | How to update |
| --- | --- |
| `SumaFile_0.8.6_x64-winui-setup.exe` | Use **Settings → Updates** or close SumaFile and run Setup in the existing installation folder. |
| `SumaFile_0.8.6_x64-winui.msi` | Close SumaFile and run the new MSI. |
| `SumaFile_0.8.6_x64-winui-portable.zip` | Extract the entire ZIP into a fresh folder. Keep the old folder until you have checked your data and plugins. |

The updater verifies Setup using the signature in `latest-winui.json`.
Windows may still show an unknown publisher warning. For a legacy 1.x
installation, follow the [manual migration steps](https://github.com/conniecombs/SumaFile/blob/v0.8.6/README.md#switching-from-1x).

## Known limitations

- Merges with many replacements can pause while SumaFile records
  recovery information.
- If a move loses its final reply, compare both locations before trying
  again. For cloud storage, confirm the upload with the provider before
  removing originals.
- Keep an independent backup while using the beta. See the
  [validation record](https://github.com/conniecombs/SumaFile/blob/v0.8.6/docs/VALIDATION.md)
  for completed checks and remaining field tests.
