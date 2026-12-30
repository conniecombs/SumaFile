# Developer documentation

[Documentation home](../README.md) · [Project home](../../README.md) · [Contributor guide](../CONTRIBUTING.md)

## Build from source

Use x64 Windows with the Windows SDK (10.0.19041 or later), MSVC build tools and
Git for Windows on `PATH`. Install the pinned versions of [Node.js](../../.node-version),
[Rust](../../rust-toolchain.toml) and the [.NET SDK](../../global.json).
Install x64 PowerShell 7 and make `pwsh.exe` available on `PATH`. Use 7.6 or
later for the complete test suite. Package verification needs at least 7.2.
This is a contributor prerequisite. The installed app and the portable build
do not require PowerShell 7.

Run these commands in PowerShell 7 from the repository root. For offline builds,
[restore the plugin archives](PLUGIN_REPOSITORY_PLAN.md#source-backups-and-offline-builds) first.

```powershell
npm ci --ignore-scripts
npm run check
npm run dev
```

On Windows, npm starts PowerShell scripts through [run-pwsh.cmd](../../scripts/run-pwsh.cmd).
If a long `PATH` prevents command lookup, it checks the standard PowerShell 7
installation and the Microsoft Store app alias. To check the selected host, run
`.\scripts\run-pwsh.cmd -Command "(Get-Host).Version"` in the repository root.

### Build the plugins

`npm run dev:winui` and `npm run build:winui` call the Debug plugin preparation script directly.
This imports the Debug ZIP from [plugins.lock.json](../../plugins.lock.json),
checking its SHA-256 even when cached in `target/plugin-archives/<sha256>.zip`.
If the archive is unavailable or invalid, the build stops. The three bundled
plugins and three offline marketplace packages go to `target/plugin-stage/Debug`.

- `npm run plugins:verify` checks Debug shipping files against the stage receipt.
- `npm run build:plugins -- -Configuration Release` imports the separate Release ZIP.
- `npm run build:plugins -- -Test` also tests and compares the pinned Debug source
  build with the archive. It needs the pinned plugin and SDK commits.

The pinned 1.0.0 producer hardcodes the old shell name for SDK packaging
and a Git timeout test. For that revision only, the
[source build](../../scripts/lib/plugin-inputs.mjs) puts a temporary copy
of PowerShell 7 under the requested name on the producer's private `PATH`.
If the path is too long for its batch tests, the producer gets just the
Windows, Node, Git, .NET, Rust and PowerShell tool directories. The build
removes the copy on exit. Both pinned checkouts and the caller's environment
stay unchanged. Archive imports skip this step.

#### Verify plugin archives offline

Use a local directory containing the ZIPs from the [backup](PLUGIN_REPOSITORY_PLAN.md#source-backups-and-offline-builds).
Each file can use its published name from `plugins.lock.json` or `<sha256>.zip`.
If both names exist, both must match. Keep the ZIPs through package verification.

Run `npm run --silent check:plugin-archives` to compare both existing stages
in `target/plugin-stage` with fresh imports from `target/plugin-archives`.
The check leaves both directories unchanged. It includes receipts, approvals,
marketplace packages and Debug test tools. Add `-- --payload dist/winui/payload`
to verify the shipping plugin files against the Release ZIP. The JSON report
lists each configuration separately. Missing inputs give **BLOCKED** and a
mismatch gives **FAIL**. Either result exits with a nonzero status.

For a backup without stages, check the archives first. Then import them into
a new scratch directory and check the staged files.

```powershell
$archives = 'D:\Backups\SumaFile\archives'
npm run --silent check:plugin-archives -- --archives-only --archive-dir $archives
if ($LASTEXITCODE) { throw 'Plugin archives unavailable or invalid' }
$stage = Join-Path $env:TEMP ("sumafile-plugin-check-" + [guid]::NewGuid())
foreach ($config in 'Debug', 'Release') {
    node scripts/prepare-plugins.mjs --configuration $config --archive-dir $archives --stage-root $stage
    if ($LASTEXITCODE) { throw "Failed to import $config" }
}
npm run --silent check:plugin-archives -- --archive-dir $archives --stage-root $stage
if ($LASTEXITCODE) { throw 'Plugin stage verification failed' }
```

Preparation can replace a previous stage. To inspect existing evidence,
run only the final check with the existing paths. For one configuration,
use `node scripts/prepare-plugins.mjs --configuration Release --verify-stage`.
Both `--archive-dir` and `--verify-stage` imply `--offline`.

For a build with local plugins, put both ZIPs in `target/plugin-archives`
and run `npm run release:build -- -OfflinePlugins`. To use that setting for
all three release build aliases in the current PowerShell session, set
`$env:SUMAFILE_PLUGINS_OFFLINE = '1'`. Either method checks both ZIPs before
`-Clean`, even with `-SkipChecks`, and disables plugin downloads during import.
Full WinUI tests still need the pinned plugin and SDK Git objects. Configure
offline Cargo, npm and NuGet sources separately. Without either setting a
normal build can download missing inputs.

Run `scripts/test-plugin-staging.ps1 -Configuration Release` to exercise
installer extraction and approval hashes against the Release stage. The
default configuration is Debug.

For compatibility testing when only unpacked files are available, run
`node scripts/inspect-plugin-payload.mjs <folder>` on a clean copy of the
shipping `plugins` and `marketplace` folders. Exclude setup state and user
plugins from this copy. The inventory checks manifest approvals, SDK and
version compatibility, package layout and entry hashes. It reports observed
hashes and `archiveVerified: false`. It cannot authenticate binaries or create
a release receipt.

#### Build plugins from local source

For local Debug builds from source, supply a Git repository containing the pinned
plugin commit. Optionally add `-SdkSource` and a SumaFile repository containing
the pinned SDK commit. Build the solution directly to retain the source-built files.

```powershell
npm run build:plugins -- -Source ..\sumafile-plugins
dotnet build src-winui\SimpleFile.sln -c Debug
```

Only committed Git objects are used. CI and Release reject these overrides.
Work on plugin changes in a separate [sumafile-plugins](https://github.com/conniecombs/sumafile-plugins)
clone and [review the new set](PLUGIN_REPOSITORY_PLAN.md#review-a-plugin-set) before updating the pin.

### Run from a source backup

To run a build without installing it, from a checkout or a restored source
archive, use the commands below. If you’re working from an archive, extract
the whole project to a short, writable path including hidden configuration folders.
Use the [plugin backup and restore instructions](PLUGIN_REPOSITORY_PLAN.md#source-backups-and-offline-builds)
to preserve both ZIPs and Git revisions for offline use. The host source archive
alone omits plugin sources, build output, settings and recovery data.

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
- [PLAN-005 status](PLAN_005_STATUS.md) maps G2–G13 to desktop features, local fixtures and outstanding release evidence.
- [Look up service methods and tests by command or event](PARITY_GATE.md).
- [Plugin development](../PLUGINS.md) covers the SDK, example project and package layout.
- [Plugin repository plan](PLUGIN_REPOSITORY_PLAN.md) describes the two repositories, source pins, backups and release checks.
- [Transfer engine](TRANSFER_ENGINE.md) details copy strategies, retries and recovery. [Route calibration](TRANSFER_CALIBRATION.md) explains how to inspect routing decisions.
- [Background transfers](BACKGROUND_TRANSFERS.md) describes the opt-in desktop workspace, queue migration, local NTFS support, review and restart checks.
- [Isolated local copy engine](ENGINE_PILOT.md) covers the offline Windows harness, handoff, process failures and receipt recovery.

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
