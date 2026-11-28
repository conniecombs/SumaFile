# Nightly builds: design

Decided with the user on 2026-11-28. Built in pull request #106 into `main`.

## Intent

People who want to try what is coming can install a build of the development branch (`WorkingBranch`) made each
night, from links in the README beside the stable release. Stable users and the in-app updater never see it.

## Goals

- One place to download the newest nightly, by links that never change.
- A nightly is published only for a commit that passed the branch's tests and installer smokes.
- A nightly is told apart from a release at a glance: in About, on its page, in its file names.

## Non-goals

- Nightlies do not update themselves (no nightly channel in the updater).
- No history of nightlies: only the newest is kept.

## Anti-goals

- A nightly offered to a stable user as an update.
- A nightly built from a commit nobody tested.
- The development branch's code running with a token that can write to the repository.

## Constraints

- GitHub runs a schedule, and shows the Run button, only for a workflow file on the default branch. The README people
  see is the default branch's. So the workflow and the README table are on `main`, and the workflow checks the
  development branch out.
- The branch's CI does not run on a push; it is started by hand.
- The existing release tooling: `scripts/release-version.mjs` writes a version into every file that carries it, and
  `scripts/build-winui-release.ps1` builds the three installers.

## Approaches

- **A. One rolling prerelease, tagged `nightly` (chosen).** Each build replaces its three files, which keep their
  names. The README links straight to the files and never changes. Only the newest build exists.
- **B. One prerelease per night, the last seven kept.** An earlier night can be installed to find when something
  broke. The file names change nightly, so the README could only link to a page, and the Releases page would list
  seven nightlies above the stable release.
- **C. Workflow artifacts only.** Least work. Downloads need a GitHub sign-in, expire, and come zipped.

The user chose A, and a small pull request into `main` now over waiting for the 1.2.0 merge.

## What was decided

- **When:** daily at 05:17 UTC, and by hand (another branch can be named; a build can be forced). A night without
  new commits builds nothing: the `nightly` tag is at the commit of the last build.
- **The gate is the branch's own CI** for exactly that commit, started by hand or by the nightly, because those runs
  include the installer verification. A run that passed is taken; with none, the nightly starts CI on the branch and
  waits; a failed run stops the nightly. The steps of CI are not copied into the nightly workflow: that copy would
  live on `main` and fall behind the branch.
- **Whose code runs where:** only the build job runs the branch's code, with a read-only token. Plan, gate and
  publish run the tools of the commit the workflow is at (`scripts/nightly.mjs`).
- **Version:** `<numbers>-nightly.<YYYYMMDD>.g<commit>`. The numbers are the branch's while no stable release has
  them, and one patch above the latest stable release once one has. The app offers a stable release to a nightly
  with the same numbers (a release is newer than its own prerelease), and would otherwise offer a nightly the
  release it already contains.
- **Never an update:** the release is marked as a prerelease on every publish and read back; it holds no
  `latest-winui.json` and no signature; the build is not given the updater's private key. The public key is
  compiled in, so a nightly can install a stable release from inside the app.
- **Files:** `SumaFile_nightly_x64-winui-setup.exe`, `SumaFile_nightly_x64-winui.msi`,
  `SumaFile_nightly_x64-winui-portable.zip`.
- **README:** a Stable / Nightly table in Install. The Stable row links to the latest release page, because stable
  file names carry the version. The Nightly badge is the workflow's status badge.

## Known limits

- A nightly MSI and the stable MSI with the same numbers have the same MSI version: the nightly is uninstalled first.
- GitHub turns a public repository's schedules off after 60 days without activity; one click turns them on again.
- A commit whose CI failed is tried again only after a new commit or a passing CI run of that commit.
- The workflow could not run before it was on `main`: its first run there is its first real test.

## Left for later

- A badge that shows the nightly's version or date. It needs a third-party badge service reading a file from the
  nightly release, which could not be tried before a nightly exists.
- A nightly channel in the updater, if nightly users should get the next nightly by themselves.
