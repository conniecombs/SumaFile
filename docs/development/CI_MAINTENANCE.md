# CI maintenance

This document describes how CI and the maintenance automation work: what each
CI job runs, how dependency and toolchain updates arrive, which failures the
maintenance workflow repairs by itself, and when a pull request is merged
without a person. The release flow is in
[the release runbook](../../.github/RELEASE.md).

## CI

The **CI** workflow runs for pushes to `main`, pull requests into `main` and
manual dispatches. On a push to `WorkingBranch`, the small
[`working-branch.yml`](../../.github/workflows/working-branch.yml) job checks
for an open PR from this repository's `WorkingBranch` into `main`.

- With an open PR, the PR run tests the proposed merge and verifies the installers.
- Without one, the job checks that the pushed commit is still the branch tip and
  dispatches full CI on `WorkingBranch`, including installer verification.

The selector has no checkout. A failed lookup or dispatch fails the job.
A newer run for the same ref cancels its predecessor. Transfer Engine Validation
runs separately on PRs into `main` and pushes to `main`.

| Job | What it runs |
| --- | --- |
| Rust quality gate | `cargo fmt --all -- --check`, Clippy with warnings denied, `npm run build:plugins -- -Test` to test the pinned sources and compare them with the Debug archive, `cargo test --locked --all-features --no-fail-fast` (every test binary runs even after one has failed, so one run shows every failure), the transfer engine's recovery and crash tests once more on an exFAT disk and on a FAT32 disk, and a packaging dry run of the `simplefile-ipc` and `sumafile-plugin` crates. A formatting failure uploads the repair as the `rustfmt-repair` artifact |
| Repo checks | `npm ci --ignore-scripts`, `npm run check`, `npm run test:maintenance` |
| Security checks | `npm run check:security` audits both the host and pinned plugin dependency graphs |
| Build (Windows x64) | A locked release build of `simplefile-service` |
| WinUI host | Builds the service and Hello fixture, stages the six plugins from the pinned Debug archive, tests plugin staging, then runs `npm run check:winui`, `npm run pack:sdk`, `npm run build:winui`, the release-hash check, the 10,000-entry UI smoke with the Hello fixture, the startup budget check, the same UI smoke with `-NoPlugins`, the Marketplace checks with each plugin alone and with its peers, and the packaging check. It uploads the reports and screenshots as the `sumafile-winui-runtime` artifact |
| Installer verification | Calls `installer-smoke.yml` after Rust, repo checks, security and the x64 build pass. It can overlap WinUI. The aggregate requires both when the installer is scheduled. It runs for CI dispatches, this repository's `WorkingBranch` PR into `main`, Dependabot PRs and `connie/maintenance/` PRs |
| Transfer benchmark kit | Calls `transfer-benchmark.yml`. Only in a run started by hand with that option; see [Options of a run started by hand](#options-of-a-run-started-by-hand) |
| Guide pictures as a pull request | Opens a pull request with the pictures this run's UI smoke took for the transfer guide. Only in a run started by hand with that option, after a passing WinUI host job. It is the one job of CI that can write to the repository |
| CI required | Always runs. It fails unless each of the six jobs from Rust quality gate to Installer verification succeeded; a skipped Installer verification is accepted only on a run that does not require it. It does not wait for the two optional jobs, whose failure fails the run all the same |
| Hand the run to the merge gate | Runs only for a dispatched run on a `connie/maintenance/` branch whose `CI required` succeeded; see [Merging](#merging) |

### Options of a run started by hand

A run started from Actions, **CI**, **Run workflow** has five options. Choose the branch under "Use workflow
from" first: the form shows the options of that branch's `ci.yml`. A push has none of them, and neither has a
run the maintenance automation starts. Such a run is taken for CI in full by the nightly build and by the merge
gate, so every option adds to a run or changes when its jobs run, and none takes a check away;
`scripts/tests/ci-options.test.mjs` and `npm run check:workflows` hold the workflow to that.

| On the form | What it does | What it costs |
| --- | --- | --- |
| Open a pull request with new pictures for the transfer guide | After the WinUI host job passed, the job **Guide pictures as a pull request** downloads this run's `sumafile-winui-runtime` artifact, brings its pictures into `docs/assets/screenshots/transfer-guide/` with `scripts/update-transfer-guide-screenshots.ps1`, runs the guide's test, and opens a pull request into the branch the run is of with the pictures that changed and the guide's note of which run took them (`scripts/publish-guide-pictures.mjs`). No picture changed: no pull request | That job may write contents and pull requests. Nothing reaches the branch until the pull request is merged |
| Build the transfer benchmark kit | The job **Transfer benchmark kit** builds the benchmark as a program and uploads it as the `sumafile-transfer-benchmark` artifact; see [Measuring a transfer](TRANSFER_BENCHMARKS.md#measuring-a-transfer) | One more job, which builds the file service's tests in release mode |
| Run every job even after an earlier one failed | Build and WinUI host run although a job they wait for failed, and in WinUI host the steps after the tests run although a step before them failed. One run then shows every failure: without it, a failing Rust test hides what the app's tests and the UI smoke would have said. The Rust quality gate runs every step after a failure in every run | A failing run takes as long as a passing one. The run fails all the same: CI required is as it is |
| Tests with made-up input | The tests that make their input from a case's number (saved scans, ownership records, frames, manifests) make 20 or 100 times their usual number of cases. Rust and C# read `SUMAFILE_FUZZ_CASES` | Longer test steps |
| Crash tests (3 on NTFS and 1 per FAT disk by default, or 10 on each) | The crash tests make 10 sweeps on each of NTFS, exFAT and FAT32 (`SUMAFILE_CRASH_SWEEPS`), which can show an order of the engine's threads that three sweeps missed | About a minute per sweep on the primary drive. The virtual disks each have a 35-minute timeout for this option |

A pull request that a workflow opens starts no CI run of its own; merging it into the branch does. Look at every
picture in it at full size first: under **Files changed** GitHub shows the old and the new side by side. The
pictures job needs "Allow GitHub Actions to create and approve pull requests" in the repository's Actions
settings, as the maintenance proposals do; without it the job fails after it has made the branch
`guide-pictures/run-<run>`, and says so.

A workflow file has a **Run workflow** button only once it is on the default branch. That is why these are
options of CI, which is there, and why the benchmark kit is built through CI: `transfer-benchmark.yml` can be
started by itself only after it has reached `main`.

There is no option that turns a check off, and none that runs only the tests of the files that changed: a run
that passed has to mean the same whoever started it.

The Windows runners are Windows Server, where Media Foundation is an optional feature that is not installed. The
video program (`sumafile-video`) cannot start without it, so the jobs that make video thumbnails (the Rust tests and
the UI smoke, here and in `release.yml` and `installer-smoke.yml`) first run
`.github/actions/setup-media-foundation`. It installs the feature, which takes about three minutes, and fails when
`mfplat.dll` is still missing afterwards.

The four workflows that build installers (`release.yml`, `release-build.yml`, `installer-smoke.yml` and
`nightly.yml`) set their tools up with one shared action, `.github/actions/setup-installer-tools`: WiX 3.14.1 or later
with WixUtilExtension, found by the build's own `scripts/lib/wix-msi.ps1`, and NSIS, each installed with Chocolatey
only when the runner does not have it. `npm run check:workflows` fails when one of them sets the tools up another way.

The transfer engine's crash tests (`crates/simplefile-service/src/progress/crash.rs`) stop a transfer before each
change it makes to the disk, run recovery and check what is left. Where the engine uses a second thread, one sweep
is a sample of the orders its steps can take, so the test step sets `SUMAFILE_CRASH_SWEEPS` to 3 and every sweep is
made three times; they take about three minutes of the step. A run started by hand can ask for ten. Run locally, a
sweep is made once. A push or default dispatch runs one sweep each on exFAT and FAT32.
Choosing ten applies to all three filesystems. Each suite reports its filesystem and configured
rounds per scenario in the job summary. A failing test may stop a scenario early.

Recovery tells files by their IDs, and FAT and exFAT give a file a new ID when it is renamed. Two more steps
therefore run the recovery and crash tests with their folders on another file system:
`scripts/test-on-filesystem.ps1 -FileSystem exfat` and `-FileSystem fat32` make a 512 MB virtual disk with
`diskpart`, format it, run `cargo test --locked --all-features --no-fail-fast -- journal crash interrupted::
open_list:: drive_without_streams_or_eas on_the_test_drive::` with `SUMAFILE_TEST_ROOT` set to the disk, and detach
it again: the record tests, the crash tests, those of recovery at start and of the lists it reads, the copies of a
file with named streams and extended attributes to a drive that holds neither, including move refusal and explicit consent, and the
folders with streams and the encrypted files that go there from this PC's NTFS drive. `SUMAFILE_EFS=required` runs
the EFS tests there and in the test step: an encrypted file goes encrypted or fails alone, and a host that cannot
encrypt fails the tests rather than passing them untested. On a PC they run only when asked so, as the first
encryption makes a certificate for the user. A detach is tried whenever the disk file is there, also after
`diskpart` stopped half-way. That is the test step's own command with the test names added, so nothing is built a
second time. A disk that cannot be made and a failing test both fail the step; the
outcome is also in the run summary. The script needs an administrator, which the runners are, and can be run on a
PC the same way. The separate [transfer validation filesystem module](TRANSFER_VALIDATION.md#qualify-local-filesystems)
also tests ReFS. Its ReFS selection omits the FAT-specific tests for drives without streams or extended attributes.
Both runners use `scripts/lib/filesystem-suite.ps1`. Cross-volume tests move a file out and back and
check the order of verification and source removal. Physical media selection is local and opt-in.

The branch protection baseline in `.github/branch-protection.json` requires
the `CI required` check on an up-to-date branch.

`.github/workflows/installer-smoke.yml` (**Installer smoke**) also runs daily
at 06:00 UTC and on manual dispatch. It builds unsigned installers and runs
the payload startup smoke, the packaged file-operation smoke, the full UI
smoke (10,000 and 100,000 entries), the MSI extract-and-launch smoke, the NSIS
install smoke, the MSI lifecycle smoke, and the NSIS upgrade smokes from the
latest published release when available and from the original Public Beta.
If the `v0.8.0` tag is absent, the baseline build uses the pinned 0.8.0
ancestor of the current checkout.
[WinUI runtime verification](WINUI_RUNTIME_VERIFICATION.md) describes the UI
smoke. Installer smoke passes `-SkipSmoke` and runs its checks as separate steps.

**Release checks.** [Release](../../.github/workflows/release.yml) waits for
both quality checks and [release transfer validation](TRANSFER_VALIDATION.md).
The latter runs filtered transfer and IPC tests and exercises WinUI with and
without plugins. CI's WinUI host job owns the full `npm run check:winui` run.
The signed build runs startup, packaged file operations and MSI extraction
and launch once in [the build script](../../scripts/build-winui-release.ps1).
The workflow verifies the updater signature and runs the installer lifecycle
and required upgrade tests before staging.

The separate [manual release build](../../.github/RELEASE.md#manual-release-build)
lets maintainers switch the script's basic checks and the workflow's
installer tests on or off independently. Both default to on.

`npm run check:workflows`, part of `npm run check`, parses the workflow files
and `.github/dependabot.yml` and fails when a trigger, job dependency,
required command, permission or action reference no longer matches
`scripts/lib/workflow-policy.mjs`. `npm run test:maintenance` runs the Node
tests under `scripts/tests/`, which cover the maintenance, merge, release and
workflow policies.

A compiler or API error, a failing test, a security advisory without a
bounded patch and a version mismatch are real failures. The automation below
does not suppress them or weaken a check to make a build green.

## Nightly builds

`nightly.yml` builds `main` by default and publishes the installers
as one prerelease, tagged `nightly`. Every build replaces
its three files, which keep their names, so the links in the README's Install
table never change:

| File | Link |
| --- | --- |
| `SumaFile_nightly_x64-winui-setup.exe` | `releases/download/nightly/SumaFile_nightly_x64-winui-setup.exe` |
| `SumaFile_nightly_x64-winui.msi` | `releases/download/nightly/SumaFile_nightly_x64-winui.msi` |
| `SumaFile_nightly_x64-winui-portable.zip` | `releases/download/nightly/SumaFile_nightly_x64-winui-portable.zip` |

It runs at 05:17 UTC each day, and from Actions -> Nightly -> Run workflow,
where another branch can be named and a build can be forced. Leave "Use
workflow from" at `main`: the Nightly badge in the README shows the last run
on `main` only, so a run started from `WorkingBranch` publishes without
changing the badge, which then goes on showing an earlier night's failure. A schedule runs
only from the default branch, so the workflow file lives on `main` and checks
the development branch out. GitHub turns the schedules of a public repository
off after 60 days without activity in it; Actions -> Nightly -> Enable
workflow turns this one on again.

| Job | What it does |
| --- | --- |
| Plan the nightly | Reads the branch's commit and version. When the `nightly` tag is already at that commit, the branch has not changed and nothing else runs |
| CI passed for this commit | Reuses a passing full CI dispatch for the exact commit. Without a qualifying run, the nightly dispatches CI on the branch and waits. A failed gate stops publication. |
| Build the installers | Checks the commit out, writes the nightly version into it with the branch's own `scripts/release-version.mjs` (nothing is committed) and runs `scripts/build-winui-release.ps1 -SkipChecks -RequireInstaller`, with the script's start-up, file-operation and MSI smokes |
| Publish the Nightly prerelease | Renames the three files, uploads them over the old ones, rewrites the release page, publishes the release again so that it is dated that day, and moves the `nightly` tag to the commit. Then it reads the release back and fails unless it is a prerelease, is not the latest release, was published by this run, holds exactly the three files and is tagged at the commit |

The rules are in `scripts/lib/nightly.mjs` and its tests; the commands the
jobs run are in `scripts/nightly.mjs`.

- **The branch says how it is tested.** The gate is the branch's own `ci.yml`,
  not a copy of its steps here, so a test or a set-up step added on the branch
  is part of the gate at once. A commit whose CI failed is tried again only
  after a new commit, or after a CI run of that commit passes: start one from
  Actions -> CI -> Run workflow, then run the nightly.
- **Which result counts.** A full dispatch from the branch selector, the nightly
  or a manual run qualifies. PRs test the prospective merge. A direct push to
  `main` omits installer verification. The nightly excludes both kinds of run.
- **Whose code runs where.** Plan, gate and publish run the tools of the commit
  the workflow itself is at. Only the build job runs the development branch's
  code, and its token can read the repository and nothing else. The gate may
  start workflows; only publish may write.
- **The version.** `<numbers>-nightly.<YYYYMMDD>.g<commit>`, for example
  `0.8.1-nightly.20261217.gaf2dde9`. The numbers are the branch's while no
  public release has them, and one patch above the latest public release once
  one has: the app offers a public beta to a nightly with the same
  numbers, and would otherwise offer a nightly the release it already
  contains. A 0.x branch ignores a legacy 1.x release when calculating the
  next nightly. Its updater also stays within the Public Beta series.
- **Never an update.** The release is marked as a prerelease on every publish,
  so it is never "the latest release" that the in-app updater reads. It holds
  no `latest-winui.json` and no signature, and the build is not given the
  updater's private key. The public key is compiled in, so a nightly can
  verify and install a public beta.
- **MSI.** A nightly and the public beta with the same numbers have the
  same MSI version: uninstall the nightly MSI before installing that public beta
  MSI. The setup and the portable ZIP need no such step.

To stop the nightlies, disable the workflow (Actions -> Nightly -> Disable
workflow). To take the build away as well, delete the `nightly` release and
its tag; the next nightly makes both again.

## Update coverage and reproducibility

Dependabot opens weekly update pull requests for Cargo, npm, GitHub Actions
and NuGet (`.github/dependabot.yml`). Action updates are grouped so that every
workflow moves to the same version together.

Every action of another repository, in the workflows and in the composite
actions under `.github/actions`, is pinned to a commit, with the version that
commit is in a comment:
`uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1`.
A tag can be moved to other code by whoever controls the action's
repository; a commit cannot. Dependabot updates the commit and the comment
together, for the workflows and for `/.github/actions/*`, and the merge gate
takes such a change as a version update. `npm run check:workflows` fails on
an action given by a tag or branch, and on a pin without its version. Cargo and NuGet minor and patch
updates are grouped as well.

Every project in `src-winui/SimpleFile.sln` has a committed
`packages.lock.json`, and CI restores in locked mode
(`src-winui/Directory.Build.props` sets `RestoreLockedMode` when `CI` is
`true`). Run `dotnet restore src-winui/SimpleFile.sln --force-evaluate`
locally when intentionally updating package references, then review the lock
file changes.

Two NuGet rules keep Dependabot's pull requests mergeable without a person:

- `CommunityToolkit.Mvvm`, `Microsoft.Windows.SDK.BuildTools` and
  `Microsoft.WindowsAppSDK` are ignored. `docs/PLUGINS.md` pins their versions
  for plugin authors and
  `PluginsDoc_PinnedVersions_MatchTheVersionsTheHostBuildsWith` holds that table
  to the lock file, so a bump is a plugin-compatibility decision: a person
  changes the version and the table together, in a release.
- Major versions of `System.*` and `Microsoft.Extensions.*` are ignored. Those
  packages follow the .NET runtime's version, so their next major is for the
  next .NET. Remove the rule when the app moves to that .NET.
  `npm run check:dotnet-packages` holds the project files to the same rule.

Dependabot regenerates the lock file of the project whose package it bumps,
but a lock file also records the dependencies of every project it references,
so the referencing projects (the App, for a Core bump) fail CI's locked restore
with NU1004. That failure is repaired by the `nuget-locks` maintenance recipe:
it applies the pull request's package versions to current main, runs the
solution-wide forced restore, and proposes the result as a maintenance pull
request that supersedes Dependabot's. Only version attributes are taken from
the pull request; its code never runs. The merge gate replays the restore from
the same Dependabot head before merging. Restoring on Linux with
`EnableWindowsTargeting` reproduces the Windows lock files byte for byte,
which is what makes the replay possible on the ordinary runners.

Rust, Node and .NET have one version source each: `rust-toolchain.toml`,
`.node-version` and `global.json`. Every workflow installs its toolchains from
those files. The weekly toolchain check reads the official stable release
feeds and proposes updates within the current major versions: Node stays on
the LTS releases of its current major and .NET on its current release channel.
A new major version fails the check and needs a deliberate migration.

These commands preview without changing files or GitHub:

```powershell
npm ci --ignore-scripts
npm run maintenance:toolchains
npm run maintenance:plan
npm run release:prepare -- <version>
```

Add `-- --write` to `maintenance:toolchains` to apply its proposal locally.
Release preparation, the files it rewrites and what is still written by hand
are described in [the release runbook](../../.github/RELEASE.md). Version
preparation never tags, signs or publishes a release.

## Bounded repair

`.github/workflows/maintenance.yml` (**Bounded maintenance**) starts when a CI
or Installer smoke run completes, on Mondays at 09:30 UTC, daily at 10:30 UTC,
and on manual dispatch. Its runs never overlap.

For a failed run, the `assess` job checks out the default branch, reads the
failed steps and their logs, and classifies the failure with
`scripts/lib/maintenance-policy.mjs`. It also compares the failing steps with
a CI run for the current main commit. Matching steps are evidence of a
possible baseline problem, not proof of an identical root cause. The
assessment is written to the workflow summary.

| Case | Automated action |
| --- | --- |
| Recognized connection, DNS or HTTP 502–504 error, when every failed step is a checkout, setup, install, cache, download, restore or audit step | Retry the failed jobs once; a second failure requires review |
| Current main fails only its Rust formatting check | Run the pinned formatter and propose a repair (`rustfmt`) |
| Current main fails only its repository checks, reporting stale IPC or Open With generated files | Regenerate from the existing schemas and propose a repair (`generated`) |
| The daily security schedule, or a run on a current same-repository branch whose only failed step is the dependency audit | Re-audit current main and propose Cargo patch updates (`security`) |
| The Monday toolchain schedule | Propose stable updates within the current major versions (`toolchains`) |
| A Dependabot NuGet branch fails the locked restore (NU1004) in the WinUI host job only | Apply its package versions to current main, restore every lock file and propose a superseding pull request (`nuget-locks`) |
| A pull request's code failure, a failure of an old main commit, a fork, a compiler, test, package or security error, missing logs, or an unknown cause | Record the diagnosis and fail the assessment so that it gets attention |

A manual dispatch takes three inputs and prepares the chosen recipe from
current main:

| Input | Meaning |
| --- | --- |
| `recipe` | `security` (the default), `toolchains`, `generated`, `rustfmt`, `release` or `nuget-locks` |
| `version` | The version for `release` |
| `pr` | The Dependabot pull request number for `nuget-locks`; the run fails without it |

Prepare releases [locally](../../.github/RELEASE.md#1-prepare-the-version).
The `release` recipe stamps versions and lockfiles. The following
`npm run check` also requires the new release notes and changelog entry.
The recipe cannot supply those documents, so a version-only change stops
before publication.

### What a repair may change

The `prepare` job checks out the assessed main commit, never pull request
code (the `nuget-locks` recipe reads a Dependabot pull request's version
attributes, nothing else). It runs the recipe without a token, then
`npm run check` and `npm run test:maintenance`, and publishes the result only
when every changed file is in the recipe's allowlist.

| Recipe | Command | Files it may change |
| --- | --- | --- |
| `rustfmt` | `cargo fmt --all` | Rust files under `src/`, `tests/`, `benches/` and `examples/`, and `build.rs`, of every member listed in the workspace `Cargo.toml` |
| `generated` | `scripts/generate-ipc-bindings.mjs`, `scripts/generate-open-with-policy.mjs` | The five generated protocol and Open With policy files |
| `toolchains` | `scripts/update-toolchains.mjs --write` | `rust-toolchain.toml`, `global.json`, `.node-version` |
| `security` | `scripts/update-security.mjs` | `Cargo.lock` |
| `nuget-locks` | `dotnet restore src-winui/SimpleFile.sln --force-evaluate -p:EnableWindowsTargeting=true` | The `.csproj` and `packages.lock.json` files of the .NET projects |
| `release` | `scripts/release-version.mjs <version> --write` | What the command edits (`releaseVersionFiles` in `scripts/lib/release-version.mjs`): the README, `Cargo.lock`, the WinUI version properties, manifest and NSIS script, `simplefile-core`'s `lib.rs`, the manifests of the three `simplefile-*` crates and of `sumafile-plugin`, and any `packages.lock.json` outside build output |

`cargo fmt --all` formats every workspace crate, so the `rustfmt` allowlist
follows the workspace members: a new crate is covered once it is added to
`Cargo.toml`.

A proposal changes at most 30 files, 1,500 lines in total and 1 MB per file.
It only modifies existing files: it cannot add or delete one, and no allowlist
contains a workflow or the advisory exception list. When main has moved since
the assessment, publication stops and the repair is recomputed on the next
run. New main commits can receive new proposals; this is not an unlimited
retry loop on the same failed revision.

### How a repair is published

A proposal is one commit on the assessed main commit, on the branch
`connie/maintenance/<recipe>-<main commit>-<content fingerprint>` (twelve
characters of each hash), opened as a pull request titled
`Maintenance: <recipe>`. Its commit message is `Maintain <recipe>` followed by
trailers that the merge gate reads:

```text
SumaFile-Maintenance: <recipe>
SumaFile-Source: <main commit>
SumaFile-Dependabot: <pull request number>@<its head commit>
```

The last trailer is written only for `nuget-locks`.

The branch name identifies the proposal, so an identical proposal is not
opened twice, even when its pull request was closed. An interrupted
publication is recovered on the next run: an existing branch gets its pull
request, and an open pull request without a CI run gets one.

Pull request creation uses the workflow token and then dispatches CI on the
branch, because GitHub does not run CI by itself for a pull request opened
with that token: its `pull_request` run is held for approval. No personal
access token is needed. An unknown fix is not guessed.

## Merging

`.github/workflows/dependabot-automerge.yml` (**Validated maintenance
automerge**) is the merge gate. It runs when a CI run completes successfully
for a pull request or a dispatch, checks out the default branch, and applies
`scripts/lib/merge-policy.mjs` to the pull request whose head is the commit CI
ran on.

A CI run dispatched with the workflow token raises no `workflow_run` event, so
the gate cannot follow a maintenance proposal's CI the usual way. Instead, the
last CI job, `Hand the run to the merge gate` (it holds only `actions: write`),
dispatches the gate from main with the run's id. The gate re-reads that run,
waits for it to complete and applies the same policy.

The gate merges a pull request only when all of this holds:

- It is open, not a draft, from this repository, and targets `main`.
- Its author and its head commit's author are `dependabot[bot]`, or
  `github-actions[bot]` for a commit that carries the maintenance trailers.
- The assessed run is a successful, completed CI run of this repository for
  the pull request's current head commit.
- Each of these jobs succeeded exactly once: `Rust quality gate`,
  `Repo checks`, `Security checks`, `Build (Windows x64)`, `WinUI host`,
  `Installer verification / Windows NSIS and MSI smoke` and `CI required`.
  After a partial rerun the gate uses the latest result of each job across the
  attempts of the same run; a newer failure or skip overrides an older
  success.
- Branch protection on `main` requires `CI required`, requires an up-to-date
  branch and is enforced for administrators. When the rule cannot be read, the
  gate refuses to merge.
- GitHub reports the pull request as mergeable and `clean`. A maintenance
  proposal is reported as `unstable` instead, because its held `pull_request`
  CI run counts as a check that is not green. The gate accepts `unstable`
  only when such held CI runs are the sole checks on the head commit that did
  not succeed.
- A Dependabot update is a patch or minor update of every dependency it names
  and changes at most 30 files, each within the dependency-only allowlist:
  lock files, version-only edits of `package.json`, a crate's `Cargo.toml` or
  a `.csproj`, and `uses:` version changes in workflow and action files. A
  major or unrecognized update requires review.
- A maintenance repair is a single commit on current main, matches its
  recipe's allowlist, and is reproduced exactly when the gate reruns the
  recipe from main. A toolchain feed or advisory database that changed in the
  meantime defers the merge until a fresh proposal exists.
- A `release` proposal is never merged by the gate.

The gate merges with a squash merge and passes the expected head commit to
GitHub, which closes the race between verification and merge.

Each time it runs, the gate first closes the maintenance proposals that can
no longer merge, with a comment saying why: those that main has moved past,
and `nuget-locks` repairs whose Dependabot pull request has closed or moved.

## Security repair boundaries

The security recipe uses the same advisory exceptions and denied-warning policy
as the release audit (`scripts/lib/audit-policy.mjs`). It audits current main;
pull request logs supply no package names or commands. Only vulnerable,
actionable-warning or yanked stable crates.io packages are targeted, using
non-yanked updates within the existing major and minor version. Cargo writes
the lock file. Any transitive change must also be a patch update; added or
removed packages and source changes require review. A failed lookup,
resolution, graph check or final audit restores the original lock file and
fails the job. An unchanged, clean main produces no pull request.

The daily schedule also detects an advisory published without a new commit.
A security proposal receives the full CI and installer gates, and the merge
gate replays the recipe from main before merging.

To run the recipe locally (it writes `Cargo.lock` when patches are needed):

```powershell
node scripts/update-security.mjs
```

It needs `cargo-audit` installed and network access to crates.io. The
workflows install `cargo-audit` themselves.

## Repository settings

The automation depends on two repository settings.
`scripts/configure-maintenance.mjs` checks both and can set them. It needs an
authenticated GitHub CLI with repository Administration write access, prints
its plan and changes nothing unless `--apply` is given, and is safe to repeat.

**Pull request creation.** Publishing a proposal needs **Settings → Actions
→ General → Workflow permissions → Allow GitHub Actions to create and approve
pull requests**. It is a repository setting, separate from the workflow's
`pull-requests: write` permission. GitHub exposes creation and approval as one
setting; these workflows do not submit approving reviews. Without it,
publication fails with an error that names the setting and this command:

```powershell
node scripts/configure-maintenance.mjs --plan --permissions-only
node scripts/configure-maintenance.mjs --apply --permissions-only
```

The command keeps the default token permissions and all branch protection,
and verifies the setting after applying it.

**Branch protection.** The merge gate needs the rule described under
[Merging](#merging). Without `--permissions-only` the command also checks it:

```powershell
node scripts/configure-maintenance.mjs --apply
```

Existing protection is validated and kept, including extra checks and review
requirements; protection that does not require `CI required` on an up-to-date
branch, enforced for administrators, stops the command for manual review. When
`main` has no protection, the baseline in `.github/branch-protection.json` is
installed, and only when `CI required` succeeded on the current main commit.
Repository auto-merge settings are not changed; the merge gate performs its
own guarded merge.

To exercise the whole path, run **Bounded maintenance → Run workflow** with
`security` and inspect the audit, the pull request, the dispatched CI, the
installer results and the merge decision.

## Local verification

```powershell
npm run check
npm run test:maintenance
dotnet restore src-winui/SimpleFile.sln --locked-mode
cargo build --locked -p simplefile-service
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/build-fixture-plugin.ps1
npm run build:plugins
npm run check:winui
npm run build:winui
npm run check:release
npm run check:winui-release-hash
npm run smoke:winui-ui -- -Counts 10000 -MaxWindowWidth 1000
npm run smoke:winui-ui
```

`check:winui` needs the service, Hello fixture and pinned plugin files that the three
lines before it stage, as the CI job does. `check:release` needs
`cargo-audit`. `-MaxWindowWidth 1000` reproduces a desktop that caps the
window width.

`actionlint` is not part of the repository's tooling and no workflow runs it.
`npm run check:workflows` is the workflow check that CI runs; install
`actionlint` separately to lint workflow syntax as well.

Run the release build and the packaged smokes when changing packaging or
toolchain behavior; the release runbook lists them. `test-results/` and
`dist/` are ignored by Git.
