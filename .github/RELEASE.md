# Release Process

This is the release runbook for SumaFile: how a version is prepared, merged,
tagged, built and published from the `main` branch. SumaFile ships for Windows
x64 as a WinUI 3 host with the Rust `simplefile-service` IPC process.

The updater's signing key, and what an installed app checks before it installs
an update, are described in
[`docs/development/UPDATER_RELEASE.md`](../docs/development/UPDATER_RELEASE.md).

In the commands below `<version>` is the new version without a leading `v`,
and `v<version>` is its tag. See [Versioning](#versioning) for the accepted
form.

## Before publishing a beta

Use `conniecombs/SumaFile` for the 0.x series. Keep the original project’s
1.x tags and downloads separate. Confirm the [signing setup](../docs/development/UPDATER_RELEASE.md#one-time-signing-setup)
and keep a secure backup of the signing key.

For a manual release, select **Actions → Release → Run workflow**. Use
`main`, the version tag and the draft option. Check that the draft points
to the commit you tested. Review the [validation record](../docs/VALIDATION.md),
including repeated merge timings, and complete the checks below before
promoting it. After publication, confirm that **Latest** opens the intended
beta with all three packages and the correct updater metadata.

### Manual release checks

Use a disposable Windows account and generated files. Preserve the old
installer, profile, plugins and an interrupted copy for the upgrade test.
Record the version, storage type and outcome for each check.

1. Upgrade from the previous published package and check About, the selected plugins and the existing `com.simplefile.desktop` profile.
2. Open **Unfinished transfers** twice. Resume only the chosen copy.
3. Switch between two populated folders in Details and List and rename an item. Check the selection and names.
4. Replace a running search, switch folders and clear the results. Old results must stay out of the new view.
5. Restart the test service. Create a file in the open folder and check that it appears once.
6. Search Settings for “maximum cache size” and an unknown term. Use the keyboard to clear the query and check that nothing changed.
7. Copy a generated photo tree to a nested mount and back, with and without the mount listed. Confirm contents independently at the provider.
8. Interrupt a staged copy. Resume it and check both the result and any competing destination.
9. Check Undo after a lost rename reply alongside a successful copy. Retry only eligible failures.
10. Restart twice and check both folders, recovery records and independent new transfers.

`npm run smoke:winui-upgrade-from-ref` exercises a source-built upgrade.
Check the previously published installer separately. A signed candidate
must pass [updater testing](../docs/development/UPDATER_RELEASE.md#testing)
before claiming that installation from inside the app works.

## Prerequisites

Local release work uses the exact Node.js version in `.node-version`, the Rust
version in `rust-toolchain.toml` and the .NET SDK version in `global.json`.
Run `npm ci --ignore-scripts` first.

- `npm run check:security` needs `cargo-audit`.
- Building the installers locally needs NSIS (`makensis.exe`) and WiX Toolset
  v3, 3.14.1 or later, with `WixUtilExtension`.

The release workflow builds on GitHub-hosted `windows-2025` runners and
installs WiX and NSIS with Chocolatey when the runner does not have them, with
the shared action `.github/actions/setup-installer-tools`.

## Release Steps

### 1. Prepare the Version

Release preparation is a manual step run locally. Preview the change, then
apply it:

```powershell
npm run release:prepare -- <version>
npm run release:prepare -- <version> --write
```

Without `--write` the command prints the files it would change and writes
nothing. Either way it first reads the current version and applies the
version-field checks of step 4, so it stops on a tree whose version fields
already disagree.

With `--write` it rewrites these files and no others:

| File | What is rewritten |
|------|-------------------|
| `src-winui/Directory.Build.props` | `<Version>` (the numeric `MAJOR.MINOR.PATCH`) and `<InformationalVersion>` (the full version) |
| `crates/simplefile-core/Cargo.toml`, `crates/simplefile-ipc/Cargo.toml`, `crates/simplefile-service/Cargo.toml` | Package `version` (numeric) |
| `crates/sumafile-plugin/Cargo.toml` | The version of its `simplefile-ipc` dependency; the crate's own version is not changed |
| `Cargo.lock` | The entries of those three packages |
| `crates/simplefile-core/src/lib.rs` | `APP_DISPLAY_VERSION` (the full version) |
| `src-winui/SimpleFile.App/app.manifest` | The `assemblyIdentity` version (`<numeric>.0`) |
| `packaging/winui/sumafile-winui.nsi` | The `NUMERIC_VERSION` fallback |
| Every `packages.lock.json` in the repository | The versions of `SimpleFile.*` project references; a lock file without such an entry is left unchanged |
| [`README.md`](../README.md) | The version badge, product label, Setup filename and links to the current release notes |

Prepare the version locally. The automated maintenance recipe can stamp
the version and lockfiles, but it cannot write the release notes or
changelog. Its check will stop a version-only proposal.

Write the new `docs/RELEASE_<version>.md` for people using SumaFile.
This file becomes the public GitHub release body. Begin with
`# SumaFile <version> Release Notes`. Summarize the visible changes, how to
upgrade each package and any important limitations. Use links to files at
the new tag so they continue to work on the release page. Leave internal
checklists here.

Add the version below `## [Unreleased]` in the [changelog](../docs/CHANGELOG.md)
and link to the new notes. Keep earlier notes intact. From current user
guides, link to `../README.md#release-notes` so the link follows the next
version. `npm run check` checks the release label, notes, three package
names, `latest-winui.json`, profile location, migration and validation
links. It also rejects outdated release links in the current guides.

For a release that changes Windows drive enumeration, mapped network drive
display, process launching, updater behavior, installer behavior or the
release smoke tests, also update [`docs/SECURITY.md`](../docs/SECURITY.md),
[`docs/SUPPORT.md`](../docs/SUPPORT.md) and the relevant README sections.

Run the gates before opening the pull request:

```powershell
npm run check:release
npm run test:maintenance
```

`check:release` runs the repository checks (`npm run check`), Rust formatting,
tests and Clippy (`check:rust`), and the Rust dependency audit
(`check:security`). `test:maintenance` runs the Node tests under
`scripts/tests/`, which cover the release-version script and the workflow
policy.

To build and smoke-test the installers locally, see
[Local Packaging](#local-packaging).

### 2. Merge the Version Bump

Open a pull request into `main` with the version change, the release notes and
the changelog section. The branch protection baseline in
`.github/branch-protection.json` requires the `CI required` check on an
up-to-date branch and resolved conversations. Merge when CI passes.

### 3. Tag the Release

The tag is `v` followed by `<InformationalVersion>` from
`src-winui/Directory.Build.props`. Tag the merged commit on `main`:

```bash
git checkout main
git pull origin main
git tag v<version>
git push origin v<version>
```

Pushing a tag that starts with `v` starts the release workflow. A tag push
publishes the release when every job succeeds.

### 4. What the Release Workflow Does

[Release](workflows/release.yml) has five jobs. After version validation,
quality checks and transfer validation run in parallel. The Windows build
requires both to pass before it can stage a draft.

1. **Validate release version.** `node scripts/release-version.mjs --resolve`
   reads the version from `src-winui/Directory.Build.props` and fails unless
   all of these agree with it:
   - `<Version>` is the numeric part of `<InformationalVersion>`;
   - the package versions of `simplefile-core`, `simplefile-ipc` and
     `simplefile-service` (the other workspace crates version on their own and
     are not compared);
   - `APP_DISPLAY_VERSION` in `crates/simplefile-core/src/lib.rs`;
   - the `assemblyIdentity` version in `app.manifest`;
   - the `NUMERIC_VERSION` fallback in the NSIS script;
   - the `simplefile-ipc` requirement in `crates/sumafile-plugin/Cargo.toml`;
   - every `SimpleFile.*` project-reference version in every
     `packages.lock.json`;
   - `docs/RELEASE_<version>.md` exists and begins with
     `# SumaFile <version> Release `;
   - the pushed tag, or the version entered for a manual run, equals
     `v<version>`.

   `node scripts/release-version.mjs --require-unpublished` then stops the run
   when that version is already published. The job also looks up the
   previous public release to choose the upgrade test.
2. **Release quality gates.** `cargo fmt --all -- --check`, Clippy with
   warnings denied, `cargo test --locked --all-features`,
   `npm ci --ignore-scripts`, `npm run check`, `npm run test:maintenance` and
   the host and pinned plugin dependency audits (`npm run check:security`).
3. **Transfer validation.** [The reusable workflow](workflows/transfer-validation.yml)
   runs the [release profile](../docs/development/TRANSFER_VALIDATION.md).
   Its host checks include the transfer and IPC subset of the .NET tests
   and a 10,000-entry WinUI run with plugins and another without them.
   [CI](../docs/development/CI_MAINTENANCE.md#ci) owns the full
   `npm run check:winui` suite, including the architecture checks.
4. **Build Windows x64.** Runs `scripts/build-winui-release.ps1 -SkipChecks
   -RequireInstaller -RequireUpdaterSignature`. The script builds
   the host services and imports all six plugins from the Release ZIP pinned in
   [plugins.lock.json](../plugins.lock.json). Before tagging, verify a clean runner
   can fetch the plugin and SDK commits and validate both published ZIPs against
   the [reviewed archive and metadata hashes](../docs/development/PLUGIN_REPOSITORY_PLAN.md#review-a-plugin-set).
   Release has no source fallback, even with `-SkipChecks`. The host verifies
   the three bundled plugins and three optional marketplace packages again
   after publishing for `win-x64`, then builds the portable ZIP, NSIS and MSI.
   It signs the NSIS setup for the updater, writes `latest-winui.json`, and
   runs the payload startup smoke, the packaged file-operation smoke and the
   MSI extract-and-launch smoke once each. The job checks the signed
   setup with the installed updater's verification code before staging
   and runs the following installer tests.
   - `npm run smoke:winui-installer` installs, launches and uninstalls the NSIS setup.
   - `npm run smoke:winui-upgrade:required` checks NSIS upgrades from the
     previous public release. If none exists, `npm run smoke:winui-upgrade-from-ref`
     builds the original beta from `v0.8.0` or its pinned source commit
     `67258eb` and checks the upgrade. A failed release lookup or download
     still stops the build.
   - `npm run smoke:winui-msi-lifecycle` checks installation, repair, upgrade,
     downgrade refusal, uninstall and reinstall with a separate test MSI identity.

   It then uploads the artifacts to a draft GitHub release named
   `SumaFile <version>`, with `docs/RELEASE_<version>.md` as its body.
   Unsuffixed 0.x releases add **Public Beta** to the title. A version
   with a prerelease suffix is marked as a prerelease.
5. **Publish release.** Publishes the draft. It runs for every tag push, and
   for a manual run only when `draft` is set to `false`.

Every Cargo build, test and Clippy command in the workflow uses `--locked`, so
the root `Cargo.lock` must be committed and current.

A run stops at validation when its version is already published. The
installer, its signature and `latest-winui.json` of a published release are
what people installed and what the updater verifies, so a run never replaces
them. A draft can be rebuilt as often as needed. To rebuild a published
version on purpose, delete that release or return it to draft first; otherwise
bump the version.

### 5. Manual Run

The release workflow can also be started by hand:

1. Go to Actions → Release.
2. After the version pull request has merged, click **Run workflow** and
   select `main`. Start a fresh run so the checkout contains the new version
   files.
3. Leave the version blank to use the version in the checked-out files, or
   enter `v<version>` to assert it; the run fails if they differ.
4. Leave `draft` checked to stop at a draft release for review, or clear it
   to publish after the build succeeds.

If the run fails in **Validate release version** with "already published",
`main` still holds a version that has been released: merge a version bump and
start a new run.

## Local Packaging

```powershell
npm run release:build
```

`release:build` runs `scripts/build-winui-release.ps1` with no switches. It
runs the packaging check and the C# tests, builds the artifacts into
`dist/winui/`, and runs the payload startup smoke, the packaged file-operation
smoke and the MSI extract-and-launch smoke. Without NSIS or WiX it warns and
skips that installer. `npm run release:local` runs `check:release` first.

The install-level smokes run separately, against the artifacts in
`dist/winui/`:

| Command | What it does |
|---------|--------------|
| `npm run smoke:winui-installer` | Installs the NSIS setup into a temporary folder, launches it, reinstalls and uninstalls |
| `npm run smoke:winui-upgrade` | Installs the latest published NSIS setup, upgrades to the local one and uninstalls |
| `npm run smoke:winui-upgrade:required` | The same, but fails instead of skipping when no published installer can be downloaded. The release workflow runs this one |
| `npm run smoke:winui-upgrade-from-ref -- -PreviousRef <git-ref>` | Builds `<git-ref>` in a temporary worktree and upgrades from its NSIS setup to the local one |
| `npm run smoke:winui-msi-lifecycle` | Builds two test MSIs and exercises repair before and after upgrade, downgrade refusal, uninstall and reinstall. See [local qualification](../docs/development/MANAGED_UPDATE_PILOT.md#windows-installer-and-portable-release-checks) for feature selection and ZIP relocation |

These smokes refuse to run while SumaFile is running or installed for the
current user. `smoke:winui-upgrade` downloads the published installer with the
GitHub CLI (`gh`); without `gh`, or when no published installer can be
downloaded, it prints a skip message and exits successfully
(`smoke:winui-upgrade:required` fails instead). Pass
`-PreviousInstaller <path>` or set `SUMAFILE_PREVIOUS_INSTALLER` to upgrade
from a local installer instead.

### Manual release build

Use [Release build](workflows/release-build.yml) in Actions to build unsigned
packages and a software bill of materials without publishing a release.
The workflow uploads an Actions artifact. Both test inputs default to true.

| `run_smoke` | `full_installer_smoke` | Checks after packaging |
| --- | --- | --- |
| true | true | Basic checks and installer tests |
| true | false | Basic checks only |
| false | true | Installer tests only |
| false | false | Neither group |

The [build script](../scripts/build-winui-release.ps1) owns the basic checks
for payload startup, packaged file operations and MSI extraction and launch.
Clearing `run_smoke` passes `-SkipSmoke`. The separate `-SkipChecks` switch
skips the script's packaging preflight and full .NET suite.

The installer group runs NSIS installation and removal, the optional latest
public upgrade, the MSI lifecycle and the original beta upgrade. The separate
`clean` input clears `dist/winui` before building. These switches apply only
to **Release build**. The publishing workflow always requires its checks.

## Release Artifacts

| Artifact | File |
|----------|------|
| NSIS setup executable | `SumaFile_<version>_x64-winui-setup.exe` |
| MSI installer | `SumaFile_<version>_x64-winui.msi` |
| Portable zip of the staged payload (`SumaFile.exe`, `simplefile-service.exe`, the bundled plugins and the self-contained runtime) | `SumaFile_<version>_x64-winui-portable.zip` |
| Updater manifest: version, download URL, size, SHA-256 and signature of the NSIS setup | `latest-winui.json` |
| Updater signature of the NSIS setup | `SumaFile_<version>_x64-winui-setup.exe.sig` |
| Software bill of materials: the Rust crates and NuGet packages the release is built from, in SPDX JSON | `SumaFile-sbom.spdx.json` |

### Software bill of materials and attestation

The release build uses Syft with [.github/syft.yaml](syft.yaml) to inventory
Rust and NuGet dependencies. The [SBOM action](actions/make-sbom) copies
the pinned plugin Cargo lock and shipping UI locks alongside the host inputs.
The check requires both ecosystems and a plugin dependency. Test projects,
the starter template and compiled outputs stay out of the scan.

It then attests every release asset, the list among them, with
`actions/attest-build-provenance`: a statement, signed through GitHub's
Sigstore service and kept by GitHub, that the file was built by `release.yml`
from the tagged commit. Anyone can check a downloaded file against it with
the GitHub CLI:

```bash
gh attestation verify SumaFile_0.8.6_x64-winui-setup.exe --repo conniecombs/SumaFile
```

An attestation is not a code signature: Windows SmartScreen does not read it,
and the installers still show as from an unknown publisher (see
[Signing](#signing)).

## Signing

The release build reads three repository settings. They keep the
`SIMPLEFILE_*` names for release compatibility:

- `SIMPLEFILE_SIGNING_PRIVATE_KEY`: secret, the updater's Ed25519 private key.
- `SIMPLEFILE_SIGNING_PRIVATE_KEY_PASSWORD`: secret, the key's passphrase when
  it has one.
- `SIMPLEFILE_UPDATER_PUBLIC_KEY`: repository variable, the matching public
  key, compiled into the service.

With `-RequireUpdaterSignature` the build fails when the private key or the
public key is missing, when they do not match, or when `latest-winui.json`
would lack a signature, hash or size, so unsigned updater metadata cannot be
published. [`docs/development/UPDATER_RELEASE.md`](../docs/development/UPDATER_RELEASE.md) describes
how the key is created and what the app verifies.

The updater signature is the only signature. No workflow or script signs the
executables or installers with a code-signing certificate.

## Workflows

| File | Name | Trigger | Purpose |
|------|------|---------|---------|
| `ci.yml` | CI | Push or pull request to `main`, workflow dispatch | Rust formatting, Clippy, tests and a packaging dry run of the plugin crates; `npm run check` and `npm run test:maintenance`; Rust dependency audit; service release build; the WinUI host job (plugin build and staging, C# tests, SDK pack dry run, app build, release-hash check, UI smoke with and without plugins, startup budget, packaging check); installer verification for dispatches, same-repository `WorkingBranch` PRs, Dependabot pull requests and maintenance branches. The `CI required` gate checks all scheduled jobs |
| `working-branch.yml` | WorkingBranch CI selection | Push to `WorkingBranch` | Uses PR CI when a PR into `main` is open. Otherwise dispatches full CI for the current branch tip |
| `installer-smoke.yml` | Installer smoke | Daily at 06:00 UTC, manual dispatch, called by CI | Builds unsigned installers and runs the startup, file-operation, UI, MSI, NSIS, MSI lifecycle and upgrade smokes |
| `release.yml` | Release | Push of a `v*` tag, manual dispatch | Version validation, quality and transfer checks, signed build, updater verification, smokes, software bill of materials, attestation of the assets, draft upload and publishing |
| `release-build.yml` | Release build | Manual dispatch | Builds the release artifacts as an Actions artifact without a GitHub release |
| `nightly.yml` | Nightly | Daily at 05:17 UTC, manual dispatch | Builds the development branch when it changed and its CI passed, and replaces the files of the `nightly` prerelease; see [Nightly builds](../docs/development/CI_MAINTENANCE.md#nightly-builds) |
| `maintenance.yml` | Bounded maintenance | A failed CI or Installer smoke run, Mondays at 09:30 UTC, daily at 10:30 UTC, manual dispatch | Diagnoses failures, retries transport failures once and proposes bounded repair pull requests |
| `dependabot-automerge.yml` | Validated maintenance automerge | A completed CI run, dispatch from CI | Merges eligible Dependabot and maintenance pull requests after re-checking them |

`.github/dependabot.yml` is configuration, not a workflow: it schedules weekly
Dependabot updates for Cargo, GitHub Actions, npm and NuGet.
[`docs/development/CI_MAINTENANCE.md`](../docs/development/CI_MAINTENANCE.md) describes CI, the
maintenance workflow and the merge gate.

## Versioning

Starting at `v0.8.0`, publish Public Beta builds with a plain numeric tag
such as `v0.8.6`. These are the primary releases for the 0.x series, so
GitHub Latest serves the beta installers and update manifest. A tag with
a suffix, such as `-rc.1`, stays out of Latest. Legacy 1.x tags and
downloads belong to the original project. Before leaving 0.x, plan the
upgrade path as described in the [roadmap](../docs/ROADMAP.md).

Versions follow Semantic Versioning:

- **MAJOR**: breaking changes
- **MINOR**: backward-compatible features
- **PATCH**: backward-compatible fixes and release/process improvements

`release:prepare` accepts `MAJOR.MINOR.PATCH` with an optional prerelease
suffix such as `-beta.1` or `-rc.1`, and ignores a leading `v`. MAJOR and
MINOR may be at most 255 and PATCH at most 65535, which keeps the numeric
fields valid for the MSI.

For a prerelease, `<Version>`, the crate versions, the Windows manifest and
the MSI product version carry the numeric part. `<InformationalVersion>`,
`APP_DISPLAY_VERSION`, the artifact names, the release notes file name and the
tag carry the full version, suffix included.
