<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/logo-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/logo-light.svg">
    <img alt="SumaFile" src="docs/assets/logo-light.svg" width="336" height="77">
  </picture>
</h1>

<div align="center">

[![Source version](https://img.shields.io/badge/version-0.8.6-2563eb)](docs/RELEASE_0.8.6.md)
[![CI](https://github.com/conniecombs/SumaFile/actions/workflows/ci.yml/badge.svg)](https://github.com/conniecombs/SumaFile/actions/workflows/ci.yml)
[![Installer checks](https://github.com/conniecombs/SumaFile/actions/workflows/installer-smoke.yml/badge.svg)](https://github.com/conniecombs/SumaFile/actions/workflows/installer-smoke.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-2563eb)](LICENSE)

</div>

<p align="center">
  <strong>SumaFile 0.8.6 Public Beta</strong><br>
  A dual-pane file manager for Windows 10 and 11
</p>

<p align="center">
  <a href="https://github.com/conniecombs/SumaFile/releases/latest"><strong>Download&nbsp;latest&nbsp;release</strong></a> ·
  <a href="#install">Install</a> ·
  <a href="#quick-start">Quick&nbsp;start</a> ·
  <a href="#release-notes">Release notes</a> ·
  <a href="docs/USER_GUIDE.md">User&nbsp;guide</a> ·
  <a href="#ai-assisted-development">How I use AI</a>
</p>

Open a project on the left and its backup on the right. Here, both copies of
`Budget.csv` have the same date but different sizes. The `≠` marks that
difference. A `+` marks a file or folder that appears on only one side.

[![SumaFile shows a working folder and its archive side by side. Only the left pane contains the Field images folder. Budget.csv differs in size.][paired-folders]][paired-folders]

**Try the beta on copies and keep a separate backup.** A mirror sync can
delete files that exist only at the destination.

## Quick start

1. Press **F6** to show the second pane. Open a different folder in each pane.
2. Select a few files and press **Ctrl+Alt+C** to copy them across. Open
   **Transfers** to [check each result](docs/USER_GUIDE.md#check-what-arrived).
3. Choose **Home → Sync folders → Preview**. Check the direction, conflicts
   and deletions before choosing **Run sync**. To check files with matching
   dates and sizes, [compare their contents](docs/USER_GUIDE.md#compare-a-project-with-its-backup).

## Screenshots

| Preview a sync | Review what a sync did |
| --- | --- |
| [![A photo archive sync proposes two copies to the right, one to the left and no deletions. Catalog.txt and Cover.jpg have conflicting contents.][sync-review]][sync-review] | [![Sync results show the changed CSV, a skipped PDF, a copied photo and both versions of the retouch notes.][sync-results]][sync-results] |

Use **Ctrl+Shift+P** to find a command and **F1** to look up shortcuts.
The [transfer guide](docs/TRANSFER_GUIDE.md) walks through copying to
several drives, resolving conflicts and resuming an interrupted copy.

## Install

Choose a [published download](https://github.com/conniecombs/SumaFile/releases/latest)
for **Windows 10 version 2004 or later, or Windows 11, x64**. For a personal PC,
choose **Setup**.

| Package | Install and update |
| --- | --- |
| **Setup** | Install for your Windows account. Use **Settings → Updates** for later betas or run the next Setup in the same folder. |
| **MSI** | For managed deployments. Upgrade with the next MSI. |
| **Portable ZIP** | Extract the entire ZIP to a new folder and open `SumaFile.exe`. Keep the old folder until you’ve checked your plugins and data. |

Windows may show an unknown publisher warning. The installers lack an
Authenticode signature. [Check the source of the download](#security)
before running it.

### Updating an earlier Public Beta

Finish transfers, back up your [profile and plugins](#settings-and-data-locations)
and use the same package type. Close SumaFile for a manual upgrade.
Check **Settings → About** and your plugin choices when you reopen it.

Checked in-app updates need signed file lists for both versions and
matching paths for your selected components. If either check fails,
use the verified Setup package manually. During a checked update,
Setup can [restore the previous version](docs/development/UPDATER_RELEASE.md#automatic-rollback-during-checked-setup)
if the new app exits with an error before it is ready and the previous
version can read your latest settings and transfers.

### Switching from 1.x

The original 1.x project is now legacy. Its updater cannot switch to
the beta. Keep the old installer or ZIP if you might want to go back.

1. Finish transfers, close the app and [back up your data](#settings-and-data-locations)
   outside the installation folder.
2. Download the matching beta package. Run Setup in its existing folder or
   extract the portable ZIP into a new one. **Uninstall a legacy MSI first**
   because Windows Installer blocks a lower version.
3. Check **Settings → About**, your connections and your sync destinations.

### Plugins

Both installers offer 7-Zip, Remote and Git by default. The portable ZIP
includes those three. Git requires Git for Windows on `PATH`. Text Inspector,
File Mix and [Intelligent Auto-Tagger](docs/REFERENCE.md#intelligent-auto-tagger) are optional.
Auto-Tagger suggests labels locally with a separate SigLIP 2 model. Automatic tagging
is off by default. Plugins run with your Windows permissions.
[Choose trusted plugins](docs/REFERENCE.md#plugins) or [write one](docs/PLUGINS.md).

## Settings and data locations

SumaFile reads the original SimpleFile profile automatically. Installed and
portable copies share it under the same Windows account. Use another account
to try the beta separately.

| Back up before uninstalling | What it contains |
| --- | --- |
| `%APPDATA%\com.simplefile.desktop` | Profile and settings |
| `%LOCALAPPDATA%\SumaFile` | Logs, indexes, sync records and unfinished jobs |
| `plugins`, `plugins-data` and `plugin-approvals.json` in the installation folder | Plugins, their data and approvals |

Uninstalling can remove plugin data. Saved passwords stay in Windows
Credential Manager. To remove them, delete the connections in SumaFile
first or remove the `SumaFile.Remote.*` entries in Credential Manager.

## Release notes

[Notes for this source version](docs/RELEASE_0.8.6.md) · [Changelog](docs/CHANGELOG.md) ·
[Roadmap](docs/ROADMAP.md)

The Setup filename for this revision is `SumaFile_0.8.6_x64-winui-setup.exe`.
The latest published build can differ from this checkout.

<details>
<summary>Nightly builds for testing</summary>

[![Nightly](https://github.com/conniecombs/SumaFile/actions/workflows/nightly.yml/badge.svg)](https://github.com/conniecombs/SumaFile/releases/tag/nightly)
[Setup](https://github.com/conniecombs/SumaFile/releases/download/nightly/SumaFile_nightly_x64-winui-setup.exe) ·
[MSI](https://github.com/conniecombs/SumaFile/releases/download/nightly/SumaFile_nightly_x64-winui.msi) ·
[Portable ZIP](https://github.com/conniecombs/SumaFile/releases/download/nightly/SumaFile_nightly_x64-winui-portable.zip)

Use disposable files with [nightly builds](https://github.com/conniecombs/SumaFile/releases/tag/nightly).
The updater skips them. Back up plugins and uninstall the nightly MSI
before installing a beta MSI with the same or a lower version.

</details>

## Known limitations

- Folder sync uses Windows paths, mapped drives and network shares. Use the
  [Remote plugin](docs/REFERENCE.md#ftpsftp-manager) for FTP, FTPS or SFTP.
- Content comparison reads the main file contents and skips permissions and
  alternate data streams. Reading an online-only file can download it.
- A successful copy to a [mounted cloud folder](docs/TRANSFER_TUNING.md#mounted-cloud-folders)
  can finish locally before the provider uploads it. Check the remote copy
  before removing originals.
- The interface is in English. See [other limits](docs/REFERENCE.md#known-limitations)
  and [what still needs testing](docs/VALIDATION.md#remaining-validation).

## Support

[Find a guide](docs/README.md) · [Troubleshoot a problem](docs/SUPPORT.md) ·
[Report a bug](https://github.com/conniecombs/SumaFile/issues/new/choose)

Include the app and Windows versions, package type and steps to reproduce.
Remove private paths and credentials from logs and screenshots.

## Security

Report vulnerabilities privately through the [security policy](docs/SECURITY.md).
The [release workflow](docs/SECURITY.md#setup-upgrades) uses the updater to
verify a separate signature on Setup before publishing. To check a release file’s build
attestation, run `gh attestation verify <file> --repo conniecombs/SumaFile`.

## Development

The WinUI 3 app talks to a Rust file service over a Windows named pipe.
The six first-party plugins and the starter template live in
[sumafile-plugins](https://github.com/conniecombs/sumafile-plugins). Windows builds use the
[verified plugin archives and source revisions](plugins.lock.json) selected by SumaFile.
See the [build instructions](docs/development/README.md#build-from-source),
[architecture](docs/development/ARCHITECTURE.md) and [contributor guide](docs/CONTRIBUTING.md).

## AI-assisted development

I use AI to generate a substantial share of SumaFile’s code, tests and
documentation. I set the priorities and decide what ships. The
[file integrity rules](docs/INTEGRITY_RULES.md) describe how SumaFile
handles your files. The [validation record](docs/VALIDATION.md) shows what
has been tested and where more testing is needed.

## License

Copyright © 2024–2026 conniecombs. SumaFile is distributed under the
[MIT License](LICENSE). Third-party components keep their own licenses,
including [7-Zip](https://github.com/conniecombs/sumafile-plugins/blob/main/third_party/7zip/win-x64/License.txt). Open **Settings → About →
Third-party notices** for the package inventory and available license texts.

[paired-folders]: docs/assets/screenshots/paired-folders.png
[sync-review]: docs/assets/screenshots/sync-review.png
[sync-results]: docs/assets/screenshots/sync-results.png
