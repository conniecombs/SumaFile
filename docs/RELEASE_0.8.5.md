# SumaFile 0.8.5 Release Notes — Public Beta

**Windows 10 version 2004 or later and Windows 11, x64**

## What changed

- **Settings search** now explains when there are no matches. Choose
  **Clear search** or press **Escape** to get back to the settings pages.
  Search for “maximum cache size” to reach the slider or the switch that
  turns the cache on.
- Settings buttons wrap when space is tight. Storage actions report errors
  in the window where you started them.
- Transfer options explain how to verify a copy and use mounted cloud
  folders. If the Recycle Bin refuses a replacement, SumaFile suggests
  **Keep both**. If saving takes too long, check the settings before
  trying again. The first save may still finish.
- While a search, Flat view or collection is loading, the pane says what
  it’s waiting for. An empty Recycle Bin no longer offers to create a folder.
- If SumaFile can’t start, it suggests a next step for missing files,
  access problems or a timeout. **Technical details** gives you a version,
  startup step and error code to include in a report.
- The [transfer guide](https://github.com/conniecombs/SumaFile/blob/v0.8.5/docs/TRANSFER_GUIDE.md)
  puts the walkthrough first. [Transfer settings](https://github.com/conniecombs/SumaFile/blob/v0.8.5/docs/TRANSFER_TUNING.md)
  explains when to change a default and what it costs.

## Updating

Finish transfers and back up your profile and plugins. If you use 0.8.4
or an earlier beta, keep the same package type. After updating, check
**Settings → About** for **0.8.5 Public Beta**.

| Package | How to update |
| --- | --- |
| `SumaFile_0.8.5_x64-winui-setup.exe` | Use **Settings → Updates** or close SumaFile and run Setup in its existing folder. |
| `SumaFile_0.8.5_x64-winui.msi` | Close SumaFile and run the new MSI. |
| `SumaFile_0.8.5_x64-winui-portable.zip` | Extract the whole ZIP to a new folder. Keep the old folder until you’ve checked your plugins and data. |

Setup updates use the signature in `latest-winui.json`. Windows can still
show an unknown publisher warning. If you use 1.x, follow the
[manual migration steps](https://github.com/conniecombs/SumaFile/blob/v0.8.5/README.md#switching-from-1x).

## Known limitations

- Merges that replace many files can pause while SumaFile records recovery
  information. Use the transfer controls to cancel if necessary.
- A local check of a cloud mount can trigger downloads. Confirm the upload
  with your provider before removing originals.
- If a move loses its final reply, keep both copies and compare the folders
  before retrying. Keep an independent backup while using the beta.

See the [validation record](https://github.com/conniecombs/SumaFile/blob/v0.8.5/docs/VALIDATION.md)
for local checks and remaining field tests.
