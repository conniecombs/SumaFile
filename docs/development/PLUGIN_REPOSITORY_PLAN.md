# Moving SumaFile plugins into one repository

**Windows x64** · [SumaFile 0.8.6 baseline](https://github.com/conniecombs/SumaFile/commit/f23534f74624d7b8d6f6acd8ab5c61ab4927dcb9) · [Plugin repository](https://github.com/conniecombs/sumafile-plugins)

All six first-party plugins now share **one Cargo workspace and one .NET solution** in
`conniecombs/sumafile-plugins`. A contributor can change a shared library and update every
consumer in one pull request. Each plugin keeps its own manifest, version and installable files.
SumaFile continues to decide which plugins ship, how installers present them and when to ask for consent.

## Current checkpoint

**Option C** uses a verified prebuilt ZIP for each Windows x64 configuration.
[plugins.lock.json](../../plugins.lock.json) pins the plugin and SDK commits, six
plugin versions, `archives.version` and each configuration's `url`, `sha256` and
`metadataSha256`. The app itself never downloads plugin sets. Auto-Tagger's
model remains a separate opt-in.

### Windows development

Run these commands from SumaFile with the [Windows toolchain](README.md#build-from-source).

```powershell
npm run build:plugins
npm run plugins:verify
npm run build:plugins -- -Configuration Release
npm run build:plugins -- -Test
```

The first and third commands import the corresponding ZIP. The build checks the
digest even on a cache hit in `target/plugin-archives/<sha256>.zip`. If the archive
is unavailable or fails verification, the build stops. There is no source fallback.
`-Test` tests the pinned Debug sources and compares the result with the archive.
Manifests and 7-Zip files must match. Review reported binary and packaging differences.
The archive supplies the staged files. Keep both Git revisions fetchable for CI.

For local Debug development, supply Git repositories containing the pinned commits.
Omit `-SdkSource .` to use the default SDK source. The build uses committed objects
only and ignores working files. CI and Release reject local overrides.

```powershell
npm run build:plugins -- -Source ..\sumafile-plugins -SdkSource .
dotnet build src-winui\SimpleFile.sln -c Debug
```

Build the solution directly to keep the source-built stage. `npm run build:winui`
and `npm run dev:winui` both restage the pinned Debug archive. The [bootstrap](../../scripts/lib/plugin-inputs.mjs)
keeps the local plugin checkout in `target/plugin-source/<first 12 characters of commit>`.
GitHub Actions uses `RUNNER_TEMP/sumafile-plugin-source/<first 12 characters of commit>`
to keep the checkout outside the restored Rust cache. Both use `.sdk/SumaFile`
inside that checkout for the SDK. Keep both repositories clean.

The [importer](../../scripts/prepare-plugins.mjs) checks the configuration, revisions,
SDK compatibility, IDs, versions, allowed paths, hashes, marketplace packages and
dependency notices. SumaFile generates `bundled.json`. The template and SFTP test
server stay in `target/plugin-stage/Debug/test-tools`, outside the app.

The importer verifies a fresh tree before replacing `target/plugin-stage/<configuration>`.
CI can leave empty directories behind. Only expected directories qualify for this
exception, and the whole tree must contain zero files. Unknown paths, links, junctions
and partial payloads stop replacement. A failed swap restores the previous stage.
Avoid simultaneous builds of the same configuration in one checkout.

### Review a plugin set

[Plugin set 1.0.0](https://github.com/conniecombs/sumafile-plugins/releases/tag/plugin-set-v1.0.0)
is the first published set. Use an unused version for each new set. For example,
in a clean `sumafile-plugins` checkout, run `.\scripts\new-plugin-set.ps1 -Version 1.0.1`.
It builds and tests both configurations. From the SumaFile checkout, review those
local ZIPs before publication.

```powershell
$commit = git -C ..\sumafile-plugins rev-parse HEAD
npm run plugins:review -- 1.0.1 $commit ..\sumafile-plugins\artifacts\releases\1.0.1
```

The review command validates both ZIPs, checks that their manifests agree, caches
the archives and prints candidate lockfile JSON. It leaves the lockfile untouched.
Compare the hashes with the producer's checksums and review the source, SDK,
permissions, versions, dependencies and licenses separately.

After the maintainer publishes the approved set at the reviewed commit, repeat
`npm run plugins:review -- 1.0.1 $commit` without the directory. Check the exact
published bytes before updating the host lockfile. Investigate any differences
from the reviewed files. Never move a tag or replace an existing asset. Run the
[Windows checks](#windows-regression-checks) with the new pin before merging.

### Source backups and offline builds

Save both verified ZIPs alongside the Git histories. Git bundles omit the archive
cache and uncommitted work. Keep the Windows toolchains, NuGet and Cargo caches,
licenses and 7-Zip sources. In full clones, ensure local branches or tags contain
both pinned commits. From SumaFile, choose a new backup directory and populate
the cache before going offline.

```powershell
npm run build:plugins
npm run build:plugins -- -Configuration Release
$backup = 'D:\Backups\SumaFile'
New-Item -ItemType Directory -Path "$backup\archives" -ErrorAction Stop
$pin = Get-Content plugins.lock.json -Raw | ConvertFrom-Json
foreach ($config in 'Debug', 'Release') {
    $hash = $pin.archives.$config.sha256
    Copy-Item -LiteralPath ".\target\plugin-archives\$hash.zip" -Destination "$backup\archives"
}
git bundle create "$backup\host.bundle" --branches --tags
git -C ..\sumafile-plugins bundle create "$backup\plugins.bundle" --branches --tags
```

Restore in fresh directories with populated package caches and an offline NuGet
source. Check each command's exit code.

```powershell
git clone -b WorkingBranch "$backup\host.bundle" "$backup\app"
git clone --no-checkout "$backup\plugins.bundle" "$backup\plugins"
Set-Location "$backup\app"
New-Item -ItemType Directory -Path target
Copy-Item -LiteralPath "$backup\archives" -Destination target\plugin-archives -Recurse
$pin = Get-Content plugins.lock.json -Raw | ConvertFrom-Json
git -C ..\plugins cat-file -e "$($pin.commit)^{commit}"
git cat-file -e "$($pin.sdkCommit)^{commit}"
npm run build:plugins -- -Source ..\plugins -SdkSource .
npm run build:plugins
npm run release:build -- -SkipChecks -RequireInstaller
npm run check:packages
```

### What changed in the first comparison

The [initial plugin pin](https://github.com/conniecombs/sumafile-plugins/commit/fda325a8075cdf20a4c1872125b6d4cbb26e10de)
and SumaFile `f23534f` produced the same five manifests, bundled approvals, file lists,
installer choices and 7-Zip tool and license bytes. Source comparisons in Debug and Release
each reported 11 differing hashes. The three Rust executables and six UI or model DLLs
were rebuilt in different workspaces. The two marketplace ZIPs contain rebuilt DLLs.
The product Rust and C# source files matched byte for byte.

The actual self-contained Release payload produced two additional differences. Its optional
UI descriptors name the Windows x64 runtime pack. The standalone packages target
`net10.0-windows` and use the running host's runtime. Verify these packages in the
marketplace and keep this distinction visible during the step 4 installer rehearsal.
Neither set adds a private copy of the host SDK.

The regression checks cover failed imports, altered DLLs and ZIPs, stale manifests,
unsafe paths, wrong configurations, a failed directory rename and SDK fetch retries.

## Testing Auto-Tagger in SumaFile

Use the matching local `sumafile-plugins` checkout for `scripts\Get-AutoTaggerModel.ps1`
and `scripts\Get-AutoTaggerSamples.ps1`. Point the following command at their output
folders. The test copies `chelsea.png` and `dog.jpg` into an isolated Debug app
fixture and adds a deliberately corrupt file. It exercises marketplace approval,
model validation, missing labels, thresholding, cancel, changed-file rejection,
applying suggestions, native label search, repeat, Undo, Redo and removal.

```powershell
.\scripts\smoke-desktop.ps1 -Scenario Marketplace -TaggerModel $model -TaggerSamples $samples -Theme Light
.\scripts\smoke-desktop.ps1 -Scenario Marketplace -TaggerModel $model -TaggerSamples $samples -Theme Dark -ProjectPlugins -SkipBuild
```

Without the two asset arguments the test still covers installation, consent,
the missing-model notice and removal. No test downloads a model automatically.

## How the two repositories work together

| Option | How SumaFile gets its plugins | Benefit | Cost |
| --- | --- | --- | --- |
| **A. Pinned source** | A bootstrap script checks out an exact plugin commit and builds it locally and in CI. A Git submodule can hold the same pin instead. | Smallest change to today's workflow. Easy to step through both projects. | Every complete build needs both source trees and toolchains. A submodule adds checkout and source archive work. |
| **B. Prebuilt packages** | SumaFile downloads a specific Windows plugin build and checks its hash. Plugin developers build and test in the plugin repo. | App contributors and release jobs can use the exact same tested binaries. | A new integration build is needed to try a plugin change in the app. Artifacts must remain available for older releases. |
| **C. Packages with a local source option** | Use B by default. An explicit development flag builds a local checkout into the same staging format. | Fast app builds and direct plugin debugging. Release inputs stay fixed. | CI must exercise both paths and prevent local overrides from reaching releases. |

Option A established the handoff. Option C keeps that source path available for
development while CI, nightly and release packaging use the reviewed archives.

## What moves

All six plugins target SDK `1.2.0`. See the [lockfile](../../plugins.lock.json) for versions.
Preserve their IDs, settings, permissions, data directories and distribution.

| Plugin and stable ID | Move to `sumafile-plugins` | Delivery in the portable app |
| --- | --- | --- |
| 7-Zip · `com.sumafile.sevenzip` | Rust archive backend, tests, pinned 7-Zip tools and license files | Bundled |
| Remote · `com.sumafile.remote` | FTP/SFTP backend, UI, model, protocol, test server and tests | Bundled |
| Git · `com.sumafile.git` | Backend, UI, model, protocol and tests. Keep using the user's `git.exe`. | Bundled |
| Text Inspector · `com.sumafile.textinspector` | Managed UI, report code and tests | Offline marketplace `.sfplugin` |
| File Mix · `com.sumafile.filemix` | Managed UI, report code and tests | Offline marketplace `.sfplugin` |
| Intelligent Auto-Tagger · `com.sumafile.intelligentautotagger` | Managed UI, model pins, local inference, model helper and tests | Offline marketplace `.sfplugin`, separate model pack |

The starter template lives with the examples. SumaFile keeps the Hello fixture,
its Rust backend, the signed test vectors and the [author guide](../PLUGINS.md)
with the SDK.

### Plugin repository layout

```text
sumafile-plugins/
  Cargo.toml, Cargo.lock                 Rust workspace and dependency versions
  SumaFile.Plugins.sln                   WinUI, model and test projects
  Directory.Build.props, Directory.Build.targets, Directory.Packages.props
  plugins/
    sevenzip/  remote/  git/  text-inspector/  file-mix/  intelligent-auto-tagger/
    shared/ui/                           C# helpers compiled into each consumer
    shared/reports/                      SDK-only report command for two plugins
  crates/                                Private Rust libraries and test support
  templates/sumafile-plugin/             Starter UI and backend
  third_party/7zip/win-x64/              Tools, license and provenance
  tests/  scripts/                       Integration fixtures, build and packaging
```

### Where code should be shared

- **5A — Windows process tests.** Git and Remote use `crates/plugin-test-host` as a
  dev-dependency in the plugin workspace. It starts the backend, checks the handshake
  against its manifest, handles named-pipe requests and notifications, and checks exit
  on disconnect. Git supplies its isolated configuration. Remote supplies its private
  metadata database and owns its server and credential fixtures.
- **5B — Diagnostics.** Both executables link `crates/plugin-log` and pass their own
  binary name. Warnings and errors still reach `plugins.log` through the host's stderr
  forwarding. In the plugin workspace, run `cargo test --locked -p sumafile-git-backend --test process`
  and repeat with `sumafile-remote-backend`. Check each backend with `cargo tree -p <package> -e normal`.
  The normal dependencies should include the logger and exclude the test host.
- **5C — Report commands.** File Mix and Text Inspector compile
  `plugins/shared/reports/ReportCommand.cs` into their own assemblies. This SDK-only
  helper handles background execution, cancellation and errors. Each plugin owns
  its command ID, title, lifecycle and report logic. Git and Remote continue to
  share `Xaml.cs` and `ListRows.cs` and keep their distinct splitter behavior.
- **5D — Independent operation.** Exercise each plugin with its peers disabled or
  removed in turn. The [Windows checks](#windows-regression-checks) cover both
  desktop behavior and the two installers.
- **Larger C# helpers.** Defer a shared DLL. Larger libraries can use
  project references with a private copy of the DLL in each consuming package. First extend
  the [file allowlists](../../scripts/lib/plugin-staging.ps1) and test both plugins loading,
  upgrading and unloading independently. The optional packages currently contain exactly
  `plugin.json`, a DLL and its `.deps.json`. Retain their in-memory loading until on-disk
  dependencies have been tested. Never bundle host-shared assemblies.
- **Versions** — Run every consumer's tests on a shared change. Bump the versions of plugins
  whose shipped behavior or payload changes. A plugin set identifies one tested combination.
  No plugin needs another plugin installed or a machine-wide shared DLL directory.

## Build inputs and outputs

Keep the dependency order simple. **SumaFile SDK and protocol → plugin build → app packaging.**
The host can build its SDK and run its own contract tests without fetching any product plugins.

1. **SumaFile supplies the contract.** The host owns `SimpleFile.PluginHost`,
   `SimpleFile.PluginSdk`, the plugin IPC schema, `simplefile-ipc`, `sumafile-plugin`
   and [sumafile-transfer](../../crates/sumafile-transfer/Cargo.toml). The plugin
   repository pins these inputs in `sdk.lock.json`. It packs the SDK locally for
   compile-time use and references the Rust crates by path.
2. **The plugin build produces two Windows x64 ZIPs.** Each contains three
   plugin folders, three unopened marketplace packages, a license, a dependency
   inventory, notices and a file index with hashes, IDs, versions, SDK requirements
   and source revisions. Only Debug includes the Remote test server and template.
3. **SumaFile selects the set.** Review the source and both archive pins together.
   Verify the archive digest and allowed entries before extraction. Check file
   hashes and SDK compatibility in a fresh directory before staging. Keep the
   previous good stage intact on failure.
4. **SumaFile owns trust and delivery.** Generate `bundled.json` from the approved IDs
   and staged manifest bytes in SumaFile. That file covers manifests only, so it cannot
   substitute for verifying the complete archive. Preserve the [offline marketplace](../PLUGINS.md#offline-marketplace),
   all six independent NSIS and MSI choices and the installer-only `plugins/.sumafile-setup`
   path. Merge the plugin inventory into [third-party notices](../../scripts/write-third-party-notices.mjs),
   including optional packages and 7-Zip. Keep updater signing in the app release job.

[Review the set](#review-a-plugin-set) in a separate SumaFile change. Publishing
a plugin set alone changes no user's installation.

For an SDK change, land a backward-compatible contract first, build the updated plugins against
that revision, then review the new pin in SumaFile. Test the current set against the candidate
host before merging. Keep a verified cache and include the pinned inputs and license files
in source backups so a prepared offline build can reproduce the same set.

## Migration sequence

1. **Define the handoff.** Export and import a clean plugin set with the host
   [build](../../scripts/build-plugins.ps1) and [staging](../../scripts/lib/plugin-staging.ps1)
   scripts. Test integrity checks and rollback.
2. **Establish the plugin repository.** Preserve history and attribution, pin
   toolchains and prove a clean checkout can bootstrap the SDK.
3. **Compare both builds.** Check manifests, file lists, behavior and installer
   choices against the [baseline](#what-changed-in-the-first-comparison).
4. **Switch to pinned sources.** Route all host builds through the importer and
   remove duplicate source after a full release rehearsal.
5. **Share code and test isolation.** Cover the process harness (5A), logger (5B),
   report commands (5C) and independent operation and installation (5D).
6. **Adopt Option C.** Review both archive pins, test the source path against
   Debug, and rehearse a clean Release build using only the approved Release ZIP.

## Windows regression checks

- **Plugin repository** — Run locked Rust and .NET builds, formatting, lint, dependency
  checks, model and report tests, shared UI tests, template tests, real 7-Zip operations,
  Git repository tests and loopback FTP/SFTP transfers. Exercise unknown report
  commands, cancellation and errors in both consumers.
- **SumaFile repository** — Run `npm run build:plugins -- -Test`, check the host SDK
  and IPC contract and exercise all three backends together. Run
  `.\scripts\smoke-desktop.ps1 -Scenario Marketplace`. First exercise each
  plugin with the other five off or absent. With all six installed,
  disable each in turn, check the other five, run a report and re-enable it.
  Repeat with `-ProjectPlugins` to reverse the removal order for the two reports.
- **Both together** — Run the [Windows checks](TECHNICAL_DEBT.md#verification-and-rollback),
  staging and copy-target tests, and [desktop smoke](WINUI_RUNTIME_VERIFICATION.md) with
  and without plugins. Exercise the real app-local bundled directory as well as the Hello
  fixture. A development root override replaces discovery defaults and cannot prove bundled
  trust. Check backend loss and restart, SDK mismatch, invalid signatures and disabled plugins.
- **Release rehearsal** — Run `npm run check:packages`. In PowerShell 7.2 or later,
  run the [lifecycle rehearsal](../../scripts/smoke-winui-plugin-lifecycle.ps1)
  with `-PreviousRoot` pointing to a pre-Auto-Tagger 0.8.6 checkout. Both checkouts
  need their matching `dist\winui\payload`. The rehearsal isolates NSIS and MSI
  identities, paths and registry keys. Check individual and empty selections, then
  remove each plugin from a full install and verify the remaining five, approvals
  and private data. Cover upgrades, user-installed overrides, disabled state and
  renewed consent after marketplace replacements. Confirm a marketplace package
  cannot overwrite a bundled ID. Test an offline rebuild from the saved inputs.

## Rollback

Restore the last compatible lockfile, including both archive and metadata hashes,
the plugin and SDK commits and all six versions. Restage and verify both configurations.
For a rollback to Option A, restore the matching host importer and lockfile together.
After a release, ship the correction through the normal app updater. Avoid uninstalling
the app because this can remove plugin data and approvals.
