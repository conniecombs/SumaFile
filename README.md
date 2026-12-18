<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/logo-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/logo-light.svg">
    <img alt="SumaFile" src="docs/assets/logo-light.svg" width="336" height="77">
  </picture>
</h1>

<div align="center">

[![Source version](https://img.shields.io/badge/version-0.8.3-2563eb)](docs/RELEASE_0.8.3.md)
[![CI](https://github.com/conniecombs/SumaFile/actions/workflows/ci.yml/badge.svg)](https://github.com/conniecombs/SumaFile/actions/workflows/ci.yml)
[![Installer checks](https://github.com/conniecombs/SumaFile/actions/workflows/installer-smoke.yml/badge.svg)](https://github.com/conniecombs/SumaFile/actions/workflows/installer-smoke.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-2563eb)](LICENSE)

</div>

<p align="center">
  <strong>SumaFile 0.8.3 Public Beta</strong><br>
  A dual-pane file manager for Windows 10 and 11
</p>

<p align="center">
  <a href="https://github.com/conniecombs/SumaFile/releases/latest"><strong>Download&nbsp;Public&nbsp;Beta</strong></a> ·
  <a href="#install">Install</a> ·
  <a href="#quick-start">Quick&nbsp;start</a> ·
  <a href="#screenshots">Screenshots</a> ·
  <a href="docs/USER_GUIDE.md">User&nbsp;guide</a> ·
  <a href="#ai-assisted-development">AI-assisted&nbsp;development</a>
</p>

Compare a project with its backup, copy a photo shoot to several drives
or sync a work folder with a network share. SumaFile shows you what
differs before you start and which files arrived afterwards.

> [!IMPORTANT]
> **Try the beta with copies of your files.** Keep an independent backup.
> This repository hosts the 0.x Public Beta series. SumaFile 1.x
> belongs to the original project and is now legacy. [Switching from 1.x](#switching-from-1x)
> requires a manual download.

[![SumaFile shows a working folder and its archive side by side. Only the left pane contains the Field images folder. Budget.csv differs in size.][paired-folders]][paired-folders]

Here a project folder sits on the left and its backup on the right. The two
copies of `Budget.csv` have the same date but different sizes, so SumaFile
marks the pair with `≠`. A `+` marks anything that exists on only one side.
When size and date match, you can still
[compare the contents](docs/USER_GUIDE.md#compare-a-project-with-its-backup).

## Why SumaFile

- **Copies use temporary names by default.** SumaFile finishes a staged
  copy before giving it its final name. [Write directly](docs/TRANSFER_TUNING.md#write-directly-to-the-destination)
  makes eligible new files visible while they copy. Replacements still use
  staging. [Bypassing the Windows cache](docs/TRANSFER_TUNING.md#large-files-past-the-windows-cache)
  is a separate setting. A move keeps its source until the required checks pass.
- **You see a sync before it runs.** The preview lists every planned copy
  and deletion, and **Run sync** stays off until each conflict is settled.
  A file that changes after the preview is left alone.
- **You can check what arrived.** Every transfer keeps per-file results:
  copied, skipped, failed and kept. After a crash, SumaFile shows the
  unfinished jobs before it resumes anything.
- **One selection, many destinations.** Copy the same files to several
  folders at once, with a free-space check for each drive.

The [file integrity rules](docs/INTEGRITY_RULES.md) list what SumaFile must
never do to a file and the tests that hold each rule. The
[transfer tests](docs/development/TRANSFER_VALIDATION.md) stop the process at different
points, run recovery twice and check what’s left on disk.

## What to try in the Public Beta

- **Find the right files.** Save [folder filters and selection rules](docs/USER_GUIDE.md#filter-the-current-folder),
  and [search large logs](docs/USER_GUIDE.md#investigate-a-log) line by line.
- **Deliver a batch.** [Send one selection to several folders](docs/USER_GUIDE.md#deliver-a-selection-to-several-folders)
  and save the destination list for next time.
- **Follow up after a transfer.** [Review individual results and retries](docs/USER_GUIDE.md#check-what-arrived),
  then choose **Retry failed files** to retry eligible items. A file with an
  unclear rename result no longer locks the destination.

[Full release notes](docs/RELEASE_0.8.3.md) · [Feature reference](docs/REFERENCE.md)

## Install

SumaFile 0.8.3 is Windows-only. You’ll need Windows 10 version 2004 or
later, or Windows 11, on x64. Choose a package from the
[Public Beta downloads](https://github.com/conniecombs/SumaFile/releases/latest).

| Package | What it’s for | How to update |
| --- | --- | --- |
| **Setup (.exe)** | Installs for your Windows account and lets you choose plugins. | Check **Settings → Updates** for newer public betas. |
| **Windows Installer (.msi)** | For deployment, with individual components to select. | Download the newer MSI. |
| **Portable (.zip)** | Runs without installing. Extract the whole archive and open `SumaFile.exe`. Settings still go to your normal Windows profile, not the folder. | Extract to a fresh folder. Keep the old one until you’ve moved your [plugin data](docs/REFERENCE.md#plugins). |

The installers aren’t code-signed yet, so Windows SmartScreen may warn about
an unknown publisher. Only choose **More info → Run anyway** for a file you
downloaded from this repository’s Releases page. To confirm where a file was
built, see [Security](#security).

### Updating an earlier Public Beta

Finish transfers and back up your profile and plugins first. If Setup cannot
install an update automatically, close the app and run the new Setup package
in the same folder. Keep your plugin selections and check **Settings → About**.
See the [release notes](docs/RELEASE_0.8.3.md) for MSI and portable upgrades.

### Switching from 1.x

The beta includes work completed after 1.2.0. The old updater checks the
original repository and treats 0.x as an earlier version. Download the
beta here. If you might need to switch back, keep a copy of your old
installer or ZIP. Legacy downloads may go offline.

1. Finish transfers and close SumaFile. Back up your
   [profile and recovery data](#settings-and-data-locations), plus `plugins`,
   `plugins-data` and `plugin-approvals.json` from the installation folder.
   Save these elsewhere before uninstalling anything.
2. Download the matching beta package. Run **Setup** in the existing Setup
   folder or extract **Portable** into a new folder. For **MSI**, uninstall
   the previous MSI first. Windows Installer blocks the lower version.
3. Open **Settings → About** to check the version. Review your plugins,
   connection profiles and sync destinations before resuming work.

Even the portable ZIP shares your normal Windows profile. To test without
changing that profile, use a separate Windows account and a fresh ZIP.

<details>
<summary><strong>Build details, package names and nightly downloads</strong></summary>

| Build detail | Value |
| --- | --- |
| Product version | `0.8.3` |
| Platform | Windows 10 version 2004 or later, or Windows 11, x64 |
| Setup | `SumaFile_0.8.3_x64-winui-setup.exe` |
| MSI | `SumaFile_0.8.3_x64-winui.msi` |
| Portable | `SumaFile_0.8.3_x64-winui-portable.zip` |
| Update metadata | `latest-winui.json` carries the setup file’s size, SHA-256 digest and signature for published updates. |

[![Nightly](https://github.com/conniecombs/SumaFile/actions/workflows/nightly.yml/badge.svg)](https://github.com/conniecombs/SumaFile/releases/tag/nightly)
[Setup](https://github.com/conniecombs/SumaFile/releases/download/nightly/SumaFile_nightly_x64-winui-setup.exe) ·
[MSI](https://github.com/conniecombs/SumaFile/releases/download/nightly/SumaFile_nightly_x64-winui.msi) ·
[Portable ZIP](https://github.com/conniecombs/SumaFile/releases/download/nightly/SumaFile_nightly_x64-winui-portable.zip)

The [nightly page](https://github.com/conniecombs/SumaFile/releases/tag/nightly)
lists the development commit behind those downloads. Nightly builds are for
trying things out, so use them with disposable copies of your files. The
updater doesn’t offer nightlies. Before installing a public beta MSI with
the same or a lower version, back up your [plugin data](#settings-and-data-locations)
and uninstall the nightly MSI.

</details>

### Plugins

Both installers let you choose any combination of these five plugins.

| Plugin | Default | What it adds |
| --- | --- | --- |
| **7-Zip** | Selected | Browse, create and extract `.7z` archives. ZIP support is built in. |
| **Remote** | Selected | Open FTP, FTPS or SFTP connections beside a local folder. |
| **Git** | Selected | Inspect changes, stage files and commit from the workbench. Requires Git for Windows on `PATH`. |
| **Text Inspector** | Optional | Check encoding, line endings and trailing whitespace in text files. |
| **File Mix** | Optional | Group files by extension and see counts and total sizes. |

The portable ZIP includes the three default plugins. You can add the other
two offline from **Settings → Plugins → Plugin marketplace** in any edition.

Plugins run with your Windows permissions, so only enable code you trust.
See [plugin management](docs/REFERENCE.md#plugins) or [write a plugin](docs/PLUGINS.md).

## Quick start

1. Open a folder and press **F6** to open a second pane beside it.
2. Select some files and press **Ctrl+Alt+C** to copy them to the other
   pane, or **Ctrl+Alt+M** to move them. **Transfers** shows the progress
   and, afterwards, the result for each file.
3. To compare a project with its backup, open one in each pane and choose
   **Home → Sync folders → Preview**. Nothing is copied or deleted until
   you choose **Run sync**.
4. Press **Ctrl+Shift+P** to find any command by name. Search for
   **SumaFile Help and task guide** for step-by-step instructions inside the app.

The [user guide](docs/USER_GUIDE.md) walks you through linked panes,
workspaces, filters, batch delivery, logs and duplicate cleanup.

## Screenshots

Select any image to open it at full size. The [user guide](docs/USER_GUIDE.md)
explains each of these tasks step by step.

| Preview a sync | Review what a sync did |
| --- | --- |
| [![A photo archive sync proposes two copies to the right, one to the left and no deletions. Catalog.txt and Cover.jpg have conflicting contents.][sync-review]][sync-review] | [![Sync results show the changed CSV, a skipped PDF, a copied photo and both versions of the retouch notes.][sync-results]][sync-results] |
| **Copy to several folders** | **Save a folder filter** |
| [![The copy dialog lists two destinations and a combined space estimate on the shared drive.][transfer-destinations]][transfer-destinations] | [![An Editorial handoff filter includes Markdown files over 8 KiB and excludes names starting with Design.][folder-filters]][folder-filters] |
| **Read a large log** | **Find a task** |
| [![The read-only viewer highlights retry queued beside Connection interrupted at byte 10,747,900.][file-viewer]][file-viewer] | [![The built-in task guide lists the steps for copying to several folders and a button to open the command.][task-guide]][task-guide] |
| **Return to a workspace** | **Review imported settings** |
| [![Home shows recent folders, saved workspaces, bookmarks, sync pairs and recent activity.][home]][home] | [![The import review shows old and new values with checkboxes for the settings to apply.][settings-review]][settings-review] |

[Transfer guide](docs/TRANSFER_GUIDE.md) · [Retries and recovery](docs/TRANSFER_TUNING.md) ·
[Reading a results report](docs/USER_GUIDE.md#check-what-arrived)

## Keyboard shortcuts

| Shortcut | Action |
| --- | --- |
| **F1** | Look up your current shortcuts |
| **Ctrl+Shift+P** | Find a command |
| **F6** | Show or hide the second pane |
| **Ctrl+Alt+C** | Copy to the other pane |
| **Ctrl+Alt+M** | Move to the other pane |
| **Ctrl+Alt+D** | Copy or move to chosen folders |
| **Ctrl+Alt+F** | Find files by name or content under the current folder |
| **Ctrl+Shift+F** | Search across indexed locations |
| **Alt+P** | Show or hide the preview pane |

You can change any shortcut in **Settings → Shortcuts**.
[All default shortcuts](docs/REFERENCE.md#keyboard-shortcuts)

## Settings and data locations

SumaFile used to be called SimpleFile, and it still reads that name’s
settings. No manual import is needed for normal SimpleFile-to-SumaFile use.
Your profile is in `%APPDATA%\com.simplefile.desktop`. Logs, indexes, sync
records and unfinished jobs live under `%LOCALAPPDATA%\SumaFile`. The
portable edition uses the same locations.

**Before uninstalling**, back up any plugins and connection profiles you
need. Setup removes the installation folder. The MSI removes application
files and plugin data. Either way, your profile settings and saved passwords
stay behind. To remove saved passwords, delete the connections in SumaFile
first, or remove the `SumaFile.Remote.*` entries in Windows Credential Manager.

[Settings and log locations](docs/REFERENCE.md#settings-and-data-locations) ·
[Plugin folders](docs/REFERENCE.md#plugins)

## Known limitations

- Folder sync works with Windows paths, including mapped drives and network
  shares. FTP, FTPS and SFTP go through the [Remote plugin](docs/REFERENCE.md#ftpsftp-manager).
- Content sync compares the main file contents. It doesn’t compare
  permissions or alternate data streams, and reading online-only files can
  trigger downloads.
- A sync can delete files. A one-way mirror removes files that exist only at
  the destination, so check the deletion count in the preview, keep an
  independent backup and [test on your own storage](docs/VALIDATION.md#remaining-validation) first.
- The interface is in English only, and the installers aren’t code-signed yet.

See [other limitations](docs/REFERENCE.md#known-limitations) and the [roadmap](docs/ROADMAP.md).

## Development

The C# [WinUI 3 app](src-winui/README.md) runs a Rust file service.
They communicate over a Windows named pipe using [JSON-RPC](ipc/schema/README.md).
The [architecture guide](docs/development/ARCHITECTURE.md) describes how the app, service
and plugin backends work together.

### Prerequisites

Use x64 Windows with the Windows SDK (10.0.19041 or later) and MSVC build tools.
Install the pinned versions of [Node.js](.node-version), [Rust](rust-toolchain.toml)
and the [.NET SDK](global.json). From a checkout, run the following in PowerShell.

```powershell
npm ci --ignore-scripts
npm run check
npm run dev
```

### Run from a source backup

To run a build without installing it, from a checkout or a restored source
archive, use the commands below. If you’re working from an archive, extract
the whole project to a short, writable path first, including `third_party`
and the hidden configuration folders. Archives don’t include build output,
settings or recovery data.

```powershell
npm ci --ignore-scripts
npm run check
npm run release:build -- -SkipInstaller
& '.\Run SumaFile.cmd'
```

[Run SumaFile.cmd](Run%20SumaFile.cmd) keeps a
[separate profile](docs/USER_GUIDE.md#run-from-this-project) in
`.sumafile-local`, but it still works on real files.

<details>
<summary><strong>Build installers and verify packages</strong></summary>

Install NSIS and WiX v3 (3.14.1 or later) with `WixUtilExtension` and
`WixUIExtension`. Package verification also requires PowerShell 7.2 or later
and `7z.exe` on `PATH`.

```powershell
npm run release:build -- -RequireInstaller
npm run check:packages -- -WriteHashes
```

Outputs go to `dist/winui/`. Local unsigned builds can’t install updates from
inside the app. Run install, upgrade and uninstall tests in a disposable Windows
environment. See the [test commands](docs/REFERENCE.md#testing-and-verification)
and [release runbook](.github/RELEASE.md).

</details>

## Documentation

[Browse all guides](docs/README.md) · [Roadmap to 1.0](docs/ROADMAP.md) · [Developer documentation](docs/development/README.md)

| Topic | Resources |
| --- | --- |
| Using SumaFile | [User guide](docs/USER_GUIDE.md) · [Feature reference](docs/REFERENCE.md) · [Workflows](docs/WORKFLOWS.md) · [Duplicate cleanup](docs/USER_GUIDE.md#review-duplicate-copies) |
| Releases | [Release notes](docs/RELEASE_0.8.3.md) · [Changelog](docs/CHANGELOG.md) · [Updates](docs/development/UPDATER_RELEASE.md) |
| Reliability | [Integrity rules](docs/INTEGRITY_RULES.md) · [Transfer validation](docs/development/TRANSFER_VALIDATION.md) · [Validation record](docs/VALIDATION.md) · [Desktop checks](docs/development/WINUI_RUNTIME_VERIFICATION.md) |
| Contributing | [Contributor guide](docs/CONTRIBUTING.md) · [Code of conduct](docs/CODE_OF_CONDUCT.md) · [Build commands](docs/REFERENCE.md#commands) · [CI](docs/development/CI_MAINTENANCE.md) |
| Extensions | [Plugin guide](docs/PLUGINS.md) · [Example plugin](templates/sumafile-plugin/README.md) |

## Support

[Report a bug](https://github.com/conniecombs/SumaFile/issues/new/choose)
with your Windows version, the SumaFile version from **Settings → About**,
how you installed it and the steps to reproduce. Remove private paths and
credentials from logs and screenshots. The [support guide](docs/SUPPORT.md)
explains which logs to include.

## Security

Report vulnerabilities privately using the [security policy](docs/SECURITY.md).
The release workflow publishes build attestations and a dependency inventory.
To verify where a release file was built, run
`gh attestation verify <file> --repo conniecombs/SumaFile`.

The in-app updater checks its own signature on each setup file, separately
from Windows code signing. The installers don’t carry an Authenticode signature.

## AI-assisted development

**A note from the maintainer**

SumaFile is an **AI-assisted project**. I use AI to explore designs, write
and review code, develop tests and draft documentation. I set the priorities,
coordinate changes across the Windows app, Rust service and installers,
and decide what ships.

I’ve invested a great deal of time in SumaFile, and that work continues.
The [file integrity rules](docs/INTEGRITY_RULES.md) and
[validation record](docs/VALIDATION.md) show what the tests cover and
[what still needs testing](docs/VALIDATION.md#remaining-validation).

## License

Copyright © 2024–2026 conniecombs. SumaFile is distributed under the
[MIT License](LICENSE). Third-party components keep their own licenses,
including [7-Zip](third_party/7zip/win-x64/License.txt). Open **Settings → About →
Third-party notices** for the package inventory and available license texts.

[paired-folders]: docs/assets/screenshots/paired-folders.png
[home]: docs/assets/screenshots/home.png
[task-guide]: docs/assets/screenshots/task-guide.png
[sync-review]: docs/assets/screenshots/sync-review.png
[folder-filters]: docs/assets/screenshots/folder-filters.png
[transfer-destinations]: docs/assets/screenshots/transfer-destinations.png
[sync-results]: docs/assets/screenshots/sync-results.png
[file-viewer]: docs/assets/screenshots/file-viewer.png
[settings-review]: docs/assets/screenshots/settings-review.png
