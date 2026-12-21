# Moving SumaFile plugins into one repository

**Windows x64** · [SumaFile 0.8.6 baseline](https://github.com/conniecombs/SumaFile/commit/f23534f74624d7b8d6f6acd8ab5c61ab4927dcb9) · [Plugin repository](https://github.com/conniecombs/sumafile-plugins)

All six first-party plugins now share **one Cargo workspace and one .NET solution** in
`conniecombs/sumafile-plugins`. A contributor can change a shared library and update every
consumer in one pull request. Each plugin keeps its own manifest, version and installable files.
SumaFile continues to decide which plugins ship, how installers present them and when to ask for consent.

## Current checkpoint

**Priorities 5A and 5B retain Option A.** The Windows app builds a verified source revision from
[plugins.lock.json](../../plugins.lock.json). The same importer runs during development,
CI, nightly and release builds, including builds with `-SkipChecks`. There is no
runtime download. Option C needs a versioned plugin archive and an independently
reviewed digest before the app can consume prebuilt packages.

Git and Remote use 1.0.1. Their backend executables now link the shared logger.
7-Zip, Text Inspector and File Mix remain at 1.0.0. Intelligent Auto-Tagger 0.2.1
is an optional marketplace package. Its model remains a separate opt-in.
Keep both pinned Git commits available. **Before pushing a host change**, confirm
a fresh checkout can fetch the exact plugin and SDK revisions on the build runners.
A local commit alone can only be used on machines with its Git objects.

### Windows development

Use the [Windows toolchain](README.md#build-from-source). To seed the cache from a sibling
checkout, run the first command below. Omit `-Source ..\sumafile-plugins` to fetch
from the configured repository. A local source supplies Git objects for the exact
pin. Edit and commit changes in the plugin repository and review the new pin before
testing them with SumaFile. Working files from that repository are never copied.

```powershell
npm run build:plugins -- -Source ..\sumafile-plugins -Test
npm run plugins:verify
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:winui
npm run check:winui
npm run smoke:winui-ui -- -PluginsDir target\fixture-plugins\com.sumafile.hello
npm run smoke:desktop
```

The [bootstrap](../../scripts/lib/plugin-inputs.mjs) keeps the checkout under
`target/plugin-source/<first 12 characters of commit>`, with its SDK in
`.sdk/SumaFile`. The [producer and importer](../../scripts/prepare-plugins.mjs)
check the commits, manifest IDs, versions, compatible SDK range, file lists, individual
SHA-256 values, ZIP entries and dependency notices. The host writes `bundled.json`
and exchanges the whole `target/plugin-stage/<configuration>` directory after
verification. The template and SFTP test server live under `target/plugin-stage/Debug/test-tools`.
The Hello fixture, host SDK and plugin contracts stay in SumaFile.

Debug and Release have separate staging directories. Release always rebuilds in a
fresh checkout and verifies the final payload against the imported files. CI and
Release reject local source arguments. Never run two builds of one configuration
in the same checkout simultaneously. Save completed output before cleaning `target`.

### Source backups and offline builds

Keep the app source, the plugin and SDK Git histories, and the pinned Windows
toolchains, NuGet packages and Cargo caches together. Keep the repository licenses
and 7-Zip sources. For example, run the following in SumaFile once the changes are
committed. Choose an empty backup directory outside the app checkout.

```powershell
$backup = 'D:\Backups\SumaFile'
New-Item -ItemType Directory -Path $backup -ErrorAction Stop
git bundle create "$backup\host.bundle" --branches --tags
git -C ..\sumafile-plugins bundle create "$backup\plugins.bundle" --branches --tags
git clone -b WorkingBranch "$backup\host.bundle" "$backup\app"
git clone --no-checkout "$backup\plugins.bundle" "$backup\plugins"
Set-Location "$backup\app"
$pin = Get-Content plugins.lock.json -Raw | ConvertFrom-Json
git -C ..\plugins cat-file -e "$($pin.commit)^{commit}"
git cat-file -e "$($pin.sdkCommit)^{commit}"
npm run build:plugins -- -Source ..\plugins -SdkSource .
npm run release:build -- -SkipChecks -RequireInstaller
npm run check:packages
```

Check each command's exit code. Create the bundles in full repositories with
local branches containing the pins. If a commit exists only on a remote branch,
preserve it locally before creating the backup. For an offline rebuild use populated
restore caches and the matching offline NuGet source. The SDK checkout never builds
the app, so an older host pin cannot recursively trigger a plugin build. Back up
uncommitted changes separately. Git bundles contain only committed history.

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

The Windows checks cover failed imports, altered DLLs and ZIPs, stale manifests, unsafe
paths, wrong configurations and a failed directory rename. They also cover a failed SDK
fetch followed by a successful retry. Test the app against both sets again whenever
the pin changes. The [lifecycle rehearsal](../../scripts/smoke-winui-plugin-lifecycle.ps1)
uses private installer identities, directories and registry keys. Supply a pre-Auto-Tagger
0.8.6 checkout with its matching payload via `-PreviousRoot`. It checks both installers,
per-plugin and no-plugin selections, upgrade, retained user files and removal.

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

**Start with A and move to C for regular use.** Build one packaging script in the
plugin repo and one importer in SumaFile. Once the external build passes the same Windows checks
as the current build, switch the importer to verified packages by default. If maintaining binary
releases is more overhead than the time saved, stay on A. All three options allow the same code sharing.

## What moves

All six plugins target SDK `1.2.0`. See the [lockfile](../../plugins.lock.json) for versions.
Preserve their IDs, settings,
permissions, data directories and distribution on the first move.

| Plugin and stable ID | Move to `sumafile-plugins` | Delivery in the portable app |
| --- | --- | --- |
| 7-Zip · `com.sumafile.sevenzip` | Rust archive backend, tests, pinned 7-Zip tools and license files | Bundled |
| Remote · `com.sumafile.remote` | FTP/SFTP backend, UI, model, protocol, test server and tests | Bundled |
| Git · `com.sumafile.git` | Backend, UI, model, protocol and tests. Keep using the user's `git.exe`. | Bundled |
| Text Inspector · `com.sumafile.textinspector` | Managed UI, report code and tests | Offline marketplace `.sfplugin` |
| File Mix · `com.sumafile.filemix` | Managed UI, report code and tests | Offline marketplace `.sfplugin` |
| Intelligent Auto-Tagger · `com.sumafile.intelligentautotagger` | Managed UI, model pins, local inference, model helper and tests | Offline marketplace `.sfplugin`, separate model pack |

Move the starter template with the examples. Keep the Hello fixture, its Rust backend and the
signed test vectors in SumaFile so the host can test discovery, signatures and activation alone.
Keep the [author guide](../PLUGINS.md) with the SDK and link it to the new examples.

### Plugin repository layout

```text
sumafile-plugins/
  Cargo.toml, Cargo.lock                 Rust workspace and dependency versions
  SumaFile.Plugins.sln                   WinUI, model and test projects
  Directory.Build.props, Directory.Build.targets, Directory.Packages.props
  plugins/
    sevenzip/  remote/  git/  text-inspector/  file-mix/  intelligent-auto-tagger/
    shared/ui/                           C# helpers compiled into each consumer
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
- **5C — C# assessment.** Git and Remote already compile `Xaml.cs` and `ListRows.cs`
  from `plugins/shared/ui`. Keep their splitters separate because sizing, keyboard and
  accessibility behavior differ. The next candidate is the report command shared by
  File Mix and Text Inspector. Link an SDK-only source file for cancellation, execution
  and error handling. Keep command IDs, titles and report generation in each plugin.
  Test unknown commands, cancellation, errors and independent removal before adopting it.
  This would require no WinUI reference or additional package files.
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

1. **SumaFile supplies the contract.** Keep `SimpleFile.PluginHost`, `SimpleFile.PluginSdk`,
   the plugin IPC schema, `simplefile-ipc` and `sumafile-plugin` with the host. Remote also
   uses [sumafile-transfer](../../crates/sumafile-transfer/Cargo.toml), which the service
   uses and which has `publish = false`. Keep one owner for it. The plugin repo pins one
   SumaFile commit for these inputs. Initially use that checkout to run `npm run pack:sdk`,
   reference the local NuGet package compile-only and resolve all three crates by path,
   including their test features. Automate the checkout location. A versioned SDK archive
   can later replace the checkout. [Public registry publication](../PLUGINS.md#packages)
   is unnecessary.
2. **The plugin build produces one Windows x64 set.** Separate Debug, Release and test-only
   outputs. Include three plugin folders, three unopened marketplace packages, a dependency
   and license inventory, and a machine-readable file list with hashes, IDs, versions,
   SDK requirements and source revisions. Keep the Remote test server and template test
   output out of shipping payloads. Build without app updater keys.
3. **SumaFile selects the set.** Add a reviewed `plugins.lock.json` with the repository,
   full commit, expected IDs and versions. For prebuilt sets, pin each archive's location,
   configuration and SHA-256. Never resolve a moving branch or “latest” during release.
   Check the archive digest, entry paths and file allowlists before extraction. Verify
   file hashes and SDK compatibility in a fresh directory before staging. A missing,
   unexpected or incompatible input fails the build. Keep the previous good staging intact.
4. **SumaFile owns trust and delivery.** Generate `bundled.json` from the approved IDs
   and staged manifest bytes in SumaFile. That file covers manifests only, so it cannot
   substitute for verifying the complete archive. Preserve the [offline marketplace](../PLUGINS.md#offline-marketplace),
   all six independent NSIS and MSI choices and the installer-only `plugins/.sumafile-setup`
   path. Merge the plugin inventory into [third-party notices](../../scripts/write-third-party-notices.mjs),
   including optional packages and 7-Zip. Keep updater signing in the app release job.

For the first packaged release, attach the archives and inventory to a versioned release in
`sumafile-plugins`. A SumaFile pull request updates the pin and shows the changed IDs, versions,
permissions and dependencies. Publishing a plugin set alone changes no user's installation.

For an SDK change, land a backward-compatible contract first, build the updated plugins against
that revision, then review the new pin in SumaFile. Test the current set against the candidate
host before merging. Keep a verified cache and include the pinned inputs and license files
in source backups so a prepared offline build can reproduce the same set.

## Migration sequence

1. **Define the handoff in SumaFile.** Make the first pull request on `WorkingBranch`
   a round trip through the current [build](../../scripts/build-plugins.ps1) and
   [staging](../../scripts/lib/plugin-staging.ps1) scripts. Export the six existing plugins
   into a clean directory, then import them without reading source. Compare manifests,
   file hashes and installer choices. Prove that an altered DLL, a missing file or a wrong
   configuration leaves the last good staging untouched. Keep the current release path active.
2. **Establish the new repository.** From a disposable clone, filter history to the plugin
   paths, tests, template, tools and license. Review the result for public release, record
   the commit mapping and leave SumaFile history intact. If a history import is impractical,
   take a snapshot with its exact source revision and attribution. Replace the imports from
   `src-winui` with local build rules. Pin toolchains and lockfiles and prove a clean checkout
   can bootstrap the SDK and build.
3. **Compare both builds.** Start with Text Inspector and File Mix, then Git for a UI plus
   backend, Remote for transfers and SFTP, and 7-Zip for native tools. Compare the external
   set to the baseline and explain any binary differences. Require identical manifests,
   intended file lists, behavior and installer choices. Run the Windows checks below.
4. **Switch the app.** Pin the accepted set. Route development, CI, nightly builds, releases
   and source backup instructions through the importer. Remove direct project references,
   Cargo members and duplicate source only after a full release rehearsal. Repeat in a
   clean app checkout. Verify the local development option and reject it in release jobs.
5. **Start sharing more code.** Extract the common test harness, then assess the logger and
   larger UI helpers separately. Test every affected consumer. Removing or disabling one
   plugin must leave all others working.

## Windows regression checks

- **Plugin repository** — Run locked Rust and .NET builds, formatting, lint, dependency
  checks, model and report tests, shared UI tests, template tests, real 7-Zip operations,
  Git repository tests and loopback FTP/SFTP transfers. Move the Git, Remote and 7-Zip
  source checks out of [the host schema checker](../../scripts/check-ipc-schema.mjs).
  Keep host IPC and SDK compatibility checks in SumaFile.
- **SumaFile repository** — Replace the [app's marketplace project references](../../src-winui/SimpleFile.App/SimpleFile.App.csproj)
  and the [test project's model and report dependencies](../../src-winui/SimpleFile.Tests/SimpleFile.Tests.csproj)
  with staged inputs or tests in the plugin repo. Run mixed backend tests through the host.
  Require the expected plugins and test server before running integration tests so a missing
  fixture cannot turn a failure into a skip. Update the [release build](../../scripts/build-winui-release.ps1),
  packaging checks, maintenance policies and [transfer validation](../../scripts/transfer-validation/platform.mjs).
  Give [the 7-Zip comparison tool](../../tools/sevenz-evaluation/README.md) an explicit pinned
  source checkout for its optional comparison against the backend crate.
- **Both together** — Run the [Windows checks](TECHNICAL_DEBT.md#verification-and-rollback),
  staging and copy-target tests, and [desktop smoke](WINUI_RUNTIME_VERIFICATION.md) with
  and without plugins. Exercise the real app-local bundled directory as well as the Hello
  fixture. A development root override replaces discovery defaults and cannot prove bundled
  trust. Check backend loss and restart, SDK mismatch, invalid signatures and disabled plugins.
- **Release rehearsal** — Run `npm run check:packages` on built packages. Verify the portable
  ZIP, NSIS and MSI on clean installs and upgrades from 0.8.6 using disposable profiles.
  Exercise default, individual and no-plugin selections. Check that user-installed copies of
  optional plugins take precedence over installer copies, disabled plugins stay disabled, settings
  and data survive, and marketplace replacements require approval again. Confirm a marketplace
  package cannot overwrite a bundled ID. Test an offline rebuild from the saved inputs.

## Rollback

Keep the pre-switch host revision and both external Git pins until release verification is complete.
Before release, revert the switch if behavior differs. After release, restore the last
compatible host and plugin pins and ship a corrective patch through the normal updater.
Avoid uninstalling to roll back because it can remove plugin data and approvals.
Keep automatic plugin downloads, independent plugin updaters and changes to the consent
model outside this migration.
