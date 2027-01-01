# Support

## Startup problems

Open **Technical details** on the startup message. Copy the version, failing
step and error code into your report. If SumaFile cannot find or verify its
file service, run the matching installer again. For a portable copy, extract
the whole ZIP into a fresh folder. Keep your old folder for its plugin data.

If Windows blocked access, check the account permissions with your
administrator. If startup timed out, close the window and reopen SumaFile.
If no window appears, check [`startup.log`](#logs). If the service stops
after startup, SumaFile tries to reconnect. Check `service.log` for the
last messages before it stopped. If the problem happens again, describe
what you were doing and include the time of the failure.

For a build from source, see [developer troubleshooting](development/README.md#troubleshoot-a-development-build).

## Moving to the Public Beta

If you are using legacy 1.x, [back up your data and switch manually](../README.md#switching-from-1x).
For migration problems, include the previous version and package type.

### Updating an early Setup build

If automatic installation is unavailable, finish transfers and close SumaFile.
Run the [latest Setup package](https://github.com/conniecombs/SumaFile/releases/latest)
in the same folder and check **Settings → About**. For an MSI or portable
installation, use the [matching package](../README.md#install).

The updater checks the primary release feed. If you need help with a
release candidate, nightly or manual build, include the full version
from **Settings → About** and the package filename. For a manual build,
include the Actions run link so maintainers can check which installer
tests ran.

## Reporting a problem

[Report a bug](https://github.com/conniecombs/SumaFile/issues/new/choose)
or [report a security issue privately](SECURITY.md). For a bug, include
the following details.

- The Windows version and architecture.
- The SumaFile version from **Settings → About**, or the commit when you run
  from source.
- Which package you used (Setup, MSI or portable ZIP) or how you ran it from source.
- An example path with personal details removed. Say whether it is on
  a local disk, removable media, a mapped network drive, or an FTP/SFTP
  connection.
- Which plugin is involved, if any (Git, FTP/SFTP, 7-Zip, or a third-party
  plugin).
- The relevant log lines from the files listed under [Logs](#logs).

## Save a report

In **Settings → Diagnostics** choose **Save diagnostic report**. Review
the versions, plugin list and settings in the editable preview. Recent
logs and plugin errors are optional and off by default. To include them,
select **Include recent logs and plugin errors** before opening the report.

Remove any personal paths, filenames, server addresses or confidential
values. Automatic filtering can miss sensitive text. Choose a location to
save a local text file. You decide whether to attach it to a report.

## Logs

Choose **Open log folder** under **Settings → Diagnostics**. The table
shows default locations. The project launcher redirects app data to
`.sumafile-local`. Remove personal paths before sharing a log.

| File | Written by | Contents |
| --- | --- | --- |
| `%LOCALAPPDATA%\SumaFile\startup.log` | The app | Startup failures and exceptions. Rotated at 1 MiB to `startup.log.1`. |
| `%LOCALAPPDATA%\SumaFile\service.log` | The app, from the file service's error output | File service errors, retries, recovery records and cleanup failures. Rotated at 1 MB to `service.log.1`. |
| `%LOCALAPPDATA%\SumaFile\operations.jsonl` | The app | Each operation’s start and outcome, with duration, byte and file counts, failed items and errors. Rotated at 4 MiB to `operations.jsonl.1`. |
| `%LOCALAPPDATA%\SumaFile\startup-timing.log` | The app | How long each startup stage took. Rotated at 1 MiB to `startup-timing.log.1`. |
| `%LOCALAPPDATA%\SumaFile\window.json` | The app | The main window's size, position and whether it was maximized. Delete it to open at the default size. |
| `plugins.log` in the installation folder | The app | Plugin discovery and loading, what plugins log through the host, and plugin failures. Rotated at 1 MB. |

## Transfer problems

For a stalled or failed transfer, include the following in your report.

- The action (copy or move), which end was the source, and the type of
  storage at each end. Mention cloud mounts and network shares.
- The transfer mode, any changes to **Settings → Transfers** or the
  task’s own options, and the counts and choices in the failure dialog.
- The relevant entry from `operations.jsonl`. It can identify the step,
  file and Windows error. If a file failed to resume, include the nearby
  lines from `service.log`. Remove private details first.

**Keep the original and any recovery files until you know what finished.**
A partial copy, its `.state` record or a replacement backup may be needed
to resume or recover the transfer. Check the
[guide to files left at the destination](TRANSFER_TUNING.md#what-a-transfer-can-leave-in-a-destination-folder)
before removing anything. **Clear completed** keeps rows with resumable
data. **Remove** and **Delete kept files** can discard it.
