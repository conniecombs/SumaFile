# Developer documentation

[Documentation home](../README.md) · [Project home](../../README.md) · [Contributor guide](../CONTRIBUTING.md)

## Build from source

Use x64 Windows with the Windows SDK (10.0.19041 or later), MSVC build tools and
Git for Windows on `PATH`. Install the pinned versions of [Node.js](../../.node-version),
[Rust](../../rust-toolchain.toml) and the [.NET SDK](../../global.json).
Run the following from the repository root in PowerShell. For a local-only
plugin revision, [prepare the pinned checkout](#build-the-plugins) before running checks.

```powershell
npm ci --ignore-scripts
npm run check
npm run dev
```

### Build the plugins

`npm run dev:winui` and `npm run build:winui` both run `npm run build:plugins`.
It fetches the exact [sumafile-plugins](https://github.com/conniecombs/sumafile-plugins) revision
and SDK in [plugins.lock.json](../../plugins.lock.json). The first build needs
network access unless those revisions and package dependencies are available locally.

The pinned checkout lives in `target/plugin-source/<first 12 hex digits of the plugin commit>`.
Keep it clean. The host verifies and stages the three bundled plugins and three
offline marketplace packages in `target/plugin-stage/Debug`. To inspect the imported
files, run `npm run plugins:verify`.

For offline Debug development, supply a local repository containing the pinned commit.
The host checkout must also contain the pinned SDK commit. If it doesn't, add
`-SdkSource` followed by the path to a SumaFile repository that does.

```powershell
npm run build:plugins -- -Source ..\sumafile-plugins
npm run build:winui
```

Local sources supply Git objects only. CI and Release builds reject these overrides.
To work on plugin code, edit a separate clone and run `node scripts/build.mjs --check-only`
in that clone.

### Run from a source backup

To run a build without installing it, from a checkout or a restored source
archive, use the commands below. If you’re working from an archive, extract
the whole project to a short, writable path including hidden configuration folders.
Use the [plugin backup and restore instructions](PLUGIN_REPOSITORY_PLAN.md)
to preserve both pinned revisions for offline use. The host source archive alone
doesn’t contain plugin sources, build output, settings or recovery data.

```powershell
npm ci --ignore-scripts
npm run check
npm run release:build -- -SkipInstaller
& '.\Run SumaFile.cmd'
```

[Run SumaFile.cmd](../../Run%20SumaFile.cmd) keeps a
[separate profile](../USER_GUIDE.md#run-from-this-project) in
`.sumafile-local`, but it still works on real files.

### Build installers and verify packages

Install NSIS and WiX v3 (3.14.1 or later) with `WixUtilExtension` and
`WixUIExtension`. Package verification also requires PowerShell 7.2 or later
and `7z.exe` on `PATH`.

```powershell
npm run release:build -- -RequireInstaller
npm run check:packages -- -WriteHashes
```

To exercise the extracted Windows app, run
`npm run check:packages -- -TestCommands` on an interactive desktop.
This also [checks the missing service instructions](WINUI_RUNTIME_VERIFICATION.md#startup-failure-checks).

Outputs go to `dist/winui/`. Local unsigned builds can’t install updates from
inside the app. Run install, upgrade and uninstall tests in a disposable Windows
environment. See the [test commands](../REFERENCE.md#testing-and-verification)
and [release runbook](../../.github/RELEASE.md).

## Understand the application

- [Architecture](ARCHITECTURE.md) describes the WinUI host, Rust service, data stores and process boundaries.
- [Look up service methods and tests by command or event](PARITY_GATE.md).
- [Plugin development](../PLUGINS.md) covers the SDK, example project and package layout.
- [Plugin repository plan](PLUGIN_REPOSITORY_PLAN.md) describes the two repositories, source pins, backups and release checks.
- [Transfer engine](TRANSFER_ENGINE.md) details copy strategies, retries and recovery. [Route calibration](TRANSFER_CALIBRATION.md) explains how to inspect routing decisions.

## Validate a change

- [Technical debt plan](TECHNICAL_DEBT.md#remaining-work) prioritizes refactors and lists the [current baseline](TECHNICAL_DEBT.md#baseline) and [verification steps](TECHNICAL_DEBT.md#verification-and-rollback).
- [File integrity rules](../INTEGRITY_RULES.md) list the guarantees that tests must preserve.
- [Desktop verification](WINUI_RUNTIME_VERIFICATION.md) covers the running app, UI scenarios and screenshots.
- [Transfer validation](TRANSFER_VALIDATION.md) covers workloads, storage targets and performance comparisons.
- [Windows benchmarks](TRANSFER_BENCHMARKS.md) compare transfer settings on your own hardware.
- [Validation status](../VALIDATION.md) distinguishes earlier evidence from open checks for the beta.

## Troubleshoot a development build

- **No window opens.** Check [the startup logs](../SUPPORT.md#logs).
  A packaged build needs `resources.pri` and the compiled `.xbf` files.
  The release script stages them in `dist/winui/payload`.
- **Service missing or incompatible.** Run `cargo build --locked -p simplefile-service`
  in the same checkout. Check that `SIMPLEFILE_SERVICE_PATH` is unset or
  points to the matching binary. See [service discovery](ARCHITECTURE.md)
  and [development overrides](../REFERENCE.md#run-locally).
- **Checks fail.** Include the result of `npm run check`. For a
  [desktop smoke test](WINUI_RUNTIME_VERIFICATION.md), check `progress.json`
  for the last scenario and `report.json` for the failure under
  `test-results/ui-smoke/<run>/`. Include the run URL if it failed in CI.
  Remove private details before sharing reports.

### Find the relevant code

| Symptom | Start reading in |
| --- | --- |
| Drive names, mapped network shares, offline drives | [`crates/simplefile-core/src/drives.rs`](../../crates/simplefile-core/src/drives.rs) |
| A folder opens in Windows Explorer instead of in the pane | [`src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceNavigationController.cs`](../../src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceNavigationController.cs), then [`crates/simplefile-service/src/shell.rs`](../../crates/simplefile-service/src/shell.rs) |
| A folder lists slowly, rows are missing or stale | [`crates/simplefile-service/src/listing_views.rs`](../../crates/simplefile-service/src/listing_views.rs), [`src-winui/SimpleFile.Core/PaneNavigator.cs`](../../src-winui/SimpleFile.Core/PaneNavigator.cs) |
| Settings or layout are not kept | [`src-winui/SimpleFile.Core/WorkspaceSettingsStore.cs`](../../src-winui/SimpleFile.Core/WorkspaceSettingsStore.cs), [`crates/simplefile-core/src/settings_store.rs`](../../crates/simplefile-core/src/settings_store.rs) |
| Archives | [Built-in formats](../../crates/simplefile-core/src/archive/) and [7-Zip plugin](https://github.com/conniecombs/sumafile-plugins/tree/main/plugins/sevenzip) |
| Copy and move | [`crates/simplefile-service/src/progress/`](../../crates/simplefile-service/src/progress/), [`crates/sumafile-transfer/src/`](../../crates/sumafile-transfer/src/) |
| Git status, FTP/SFTP | [Git](https://github.com/conniecombs/sumafile-plugins/tree/main/plugins/git), [Remote](https://github.com/conniecombs/sumafile-plugins/tree/main/plugins/remote) |
| Optional marketplace packages | `plugins/text-inspector`, `plugins/file-mix` and `plugins/intelligent-auto-tagger` in the [pinned checkout](#build-the-plugins) |
| Updates and releases | [`.github/RELEASE.md`](../../.github/RELEASE.md), [updater](UPDATER_RELEASE.md) |

## Build and publish

- [CI and maintenance](CI_MAINTENANCE.md) covers automated checks and nightly builds.
- [Release process](../../.github/RELEASE.md) covers draft releases, tags and Windows packages.
- [Updater signing](UPDATER_RELEASE.md) explains keys, manifest fields and installer verification.
