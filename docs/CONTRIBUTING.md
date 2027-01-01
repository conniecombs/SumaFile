# Contributing

SumaFile is a Windows-only file manager: a WinUI 3 app in C#, a Rust file
service, and three bundled plugins. Changes should serve local files, Windows
drives, mapped network drives, archives, search, previews, transfers and the
plugin system. [Roadmap](ROADMAP.md) lists open work and what is out of scope.

Read [Architecture](development/ARCHITECTURE.md) before a first change: it says which
process and project owns what, and which contracts a change must keep.
Participation is covered by the [code of conduct](CODE_OF_CONDUCT.md).

## Setup

Work on Windows 10 version 2004 or later, or Windows 11, x64. Install
PowerShell 7 and put `pwsh.exe` on `PATH`. Use 7.6 or later to run every test.
CI uses the same version pins for the following tools.

| Tool | Install the version specified by |
| --- | --- |
| Node.js | [`.node-version`](../.node-version) |
| Rust | `channel` in [`rust-toolchain.toml`](../rust-toolchain.toml), including rustfmt and clippy |
| .NET SDK | `sdk.version` in [`global.json`](../global.json). Roll-forward is disabled. |

```powershell
npm ci --ignore-scripts
npm run dev
```

`npm ci` installs the repository tooling that `npm run check` needs.
`npm run dev` builds the Rust service, builds and stages the bundled plugins,
and starts the app.

## Where things are

| Path | Contents |
| --- | --- |
| `src-winui/SimpleFile.App` | The WinUI 3 window, dialogs and controls |
| `src-winui/SimpleFile.Core` | Workspace state, navigation, transfers, menus, settings; no WinUI types |
| `src-winui/SimpleFile.Ipc` | The named-pipe client and the wire models |
| `src-winui/SimpleFile.PluginSdk`, `SimpleFile.PluginHost` | The plugin contract and its host |
| `src-winui/SimpleFile.Tests` | xUnit tests for all of the above |
| `crates/simplefile-service` | The file service process: sessions, dispatch, listing views, transfers, search, watcher |
| `crates/simplefile-core` | Filesystem and domain logic without transport |
| `crates/simplefile-ipc` | Framing and generated protocol names |
| `crates/sumafile-transfer` | Transfer policy, staging, ownership records, retry and tuning |
| `crates/sumafile-plugin` | The helper crate for plugin backends |
| [plugins.lock.json](../plugins.lock.json) | Plugin and SDK commits, six plugin versions, Debug and Release URLs and hashes |
| [sumafile-plugins](https://github.com/conniecombs/sumafile-plugins) | Git, Remote, 7-Zip, Text Inspector, File Mix, Intelligent Auto-Tagger and the [starter template](https://github.com/conniecombs/sumafile-plugins/tree/main/templates/sumafile-plugin) |
| `ipc/schema/` | The IPC contract both sides are generated from and checked against |
| `scripts/`, `.github/workflows/` | Checks, build, smoke and release tooling |

To change a plugin, work in a clone of `sumafile-plugins` and run
`node scripts/build.mjs --check-only` there. Follow the
[plugin set review](development/PLUGIN_REPOSITORY_PLAN.md#review-a-plugin-set)
before and after publication. Update the host lockfile with the reviewed pins,
then run `npm run build:plugins -- -Test`. See [building plugins](development/README.md#build-the-plugins)
for local Debug development.

## Rules that keep the two sides in step

- **IPC is schema first.** A command, event or wire type is declared in
  `ipc/schema/v1`, then `npm run generate:ipc-bindings` writes the method
  constants and client wrappers for C# and Rust. Do not edit a `*.Generated.cs`
  or `protocol_generated.rs` file by hand. `npm run check` fails when the
  schema, the generated files, the service's handlers and the Rust models
  disagree. [Architecture](development/ARCHITECTURE.md) lists the steps to add a method.
- **A folder opens inside SumaFile.** Navigation keeps the intent "open this
  folder" until it reaches the pane; only files are handed to Windows.
- **Mapped network drives are ordinary drives.** They stay visible in the drive
  list with their share names. Drive behaviour lives in
  `crates/simplefile-core/src/drives.rs`.
- **The startup budget does not move.** `npm run check:winui-startup-budget`
  holds plugin discovery and the startup stages to fixed limits.
- **Plugin documentation is checked.** A new host method, contribution kind or
  host-shared assembly must be described in [the plugin guide](PLUGINS.md) or
  the checks fail.
- **NuGet versions are locked.** Every project commits a `packages.lock.json`;
  a package change must update the lock files of the projects that reach it.

## Checks

Before opening a pull request:

```powershell
npm run check
npm run test:maintenance
npm run check:rust
npm run check:security
```

`npm run check` covers the IPC schema, generated bindings, workflow policy,
packaging and identity checks. `npm run test:maintenance` runs the script
tests, including the ones that read the documentation. `npm run check:rust`
runs rustfmt, clippy with warnings denied, and the Rust tests.
`npm run check:security` runs the dependency audit and needs `cargo-audit`.

The Rust check gives Cargo a disposable profile so the active user's
thumbnail limits and video settings cannot affect the media tests. If
you invoke `cargo test` directly and need the same isolation,
set `SIMPLEFILE_APP_DATA_DIR`, `LOCALAPPDATA` and `APPDATA` to fresh test
directories and `SIMPLEFILE_METADATA_DB` to a new database path in that
profile. Scope those overrides to the test process.

The C# tests start the real service and the plugins, so build those first:

```powershell
cargo build --locked -p simplefile-service
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:plugins
npm run check:winui
```

The five .NET checks that read the pinned plugin checkout carry the
`Category=PluginSource` trait. The host checks for Git UI isolation and
template consent run independently against the host and staged fixtures.
The normal WinUI check runs both groups.

A full drive refresh can contact mapped shares. To run the service checks
without that probe, add `--filter "Category!=FullDriveProbe"` to the
`dotnet test` command. The remaining session tests exercise the lightweight
drive list, directory streaming and host-owned commands. Include the full
drive refresh when qualifying mapped drives.

### Live Windows Search

The [four integration tests](../src-winui/SimpleFile.Tests/LiveWindowsSearchTests.cs)
use the temporary directory by default. The ordinary test suite reports skips
if Windows Search is unavailable or the folder is outside the index. For
release evidence, run the following after the build above. Point the variable
at an existing, writable local test folder already indexed by Windows.

```powershell
$env:SUMAFILE_TEST_INDEXED_ROOT = 'C:\Path\To\IndexedTestFolder'
npm run check:windows-search
```

The PowerShell 7 command saves a fresh `test-results/windows-search/<run>/search.trx`
and requires one pass each for scoped results, streamed batches, extension
filtering and literal filenames. Skips, duplicate results and incomplete
reports fail the check.

The tests reject network drives and redirected folders. They create two
files in a selected subfolder and a third text file outside that subfolder
but inside the temporary fixture. They wait up to 60 seconds for the catalog
to find all three before checking that the scoped queries exclude the third
file. The fixture removes its own files and leaves indexing settings unchanged.

### UI smoke

For a change to what the window shows or how it performs, also run the UI
smoke, described in [runtime verification](development/WINUI_RUNTIME_VERIFICATION.md):

```powershell
npm run smoke:winui-ui
```

For release or installer changes, follow [the release runbook](../.github/RELEASE.md).

Pull requests into `main` need the `CI required` check to pass on an up-to-date
branch and every review conversation resolved.
[CI and maintenance](development/CI_MAINTENANCE.md) describes the jobs and the automation
that maintains dependencies.

## Pull requests

- Keep unrelated refactors out of a focused fix.
- Add a test that fails without the fix, and say in the description what was
  verified on Windows and what was not.
- Update the documentation the change makes untrue: the feature reference in
  the [README](../README.md), the `[Unreleased]` section of the
  [changelog](CHANGELOG.md), and the reference for the area
  ([transfers](TRANSFER_TUNING.md), [plugins](PLUGINS.md),
  [architecture](development/ARCHITECTURE.md)).
- Do not commit signing keys, private settings, logs with personal paths, or
  built installers.
