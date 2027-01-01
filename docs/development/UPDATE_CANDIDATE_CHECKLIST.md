# Update candidate checklist

Start with the [offline historical upgrade matrix](HISTORICAL_UPGRADES.md)
for both Setup and MSI. Keep source rehearsals, original package results
and preparation records separate.

Use one record per source build, candidate, installation type and test environment.
This checklist records evidence for review. Publishing follows the
[release process](../../.github/RELEASE.md).

## Identify the exact inputs

- Record `git rev-parse HEAD`, `git status --short`, the version, channel,
  Windows build, architecture, toolchain versions and build flags. Include
  local changes and untracked inputs in the evidence for a development run.
  Repeat on a clean release revision before promotion.
- Record both package names, byte counts, SHA-256 hashes, manifest and
  signature identities, public key fingerprint and selected plugin versions.
  [Recheck the local updater files](UPDATER_RELEASE.md#recheck-a-local-package)
  with the expected public key and retain the result.
  Keep the verified source packages and per-file inventories. Distinguish
  updater signatures from Windows publisher signatures. Exclude secrets.
- [Verify both pinned plugin archives](README.md#verify-plugin-archives-offline)
  and their stages, including Debug test tools. After packaging, run
  `npm run --silent check:plugin-archives -- --payload dist/winui/payload`.
  Save the JSON report and both receipts. If only unpacked files are available, record
  compatibility tests separately and mark archive verification **BLOCKED**.
- Record the install owner, canonical root, profile identity, data schema
  and pending transfer IDs. Use generated files and disposable profiles.
  Save the launch command, exit code, elapsed time, logs and independent
  before/after checks for each row. Redact private paths before sharing.

## Local evidence matrix

Mark each row **PASS** for observed success including its refusal cases,
**FAIL** for a mismatch, or **BLOCKED** for missing inputs, skips or an
unavailable environment. Record the reason and evidence path. Keep results
for fixtures, installed packages and physical storage separate.

| Check | Evidence required | Result and evidence |
| --- | --- | --- |
| Source and contracts | Run `npm run check`, [live Windows Search](../CONTRIBUTING.md#live-windows-search) and [recovery validation](TRANSFER_VALIDATION.md). Check catalog replay, interrupted copies, command availability and Undo after two restarts. | |
| Production transfers | Run the [process suite](BACKGROUND_TRANSFERS.md#local-qualification) against the packaged desktop with `-DesktopSmoke -InstallationGate -TransferLoad`. Keep its results together. Run `verify-winui-packages.ps1 -RequireUpdaterSignature -BackgroundResults <results-directory>` and inspect each performance warning. Record physical drive checks separately. | |
| Managed pilot | Run [the expanded offline suite](MANAGED_UPDATE_PILOT.md#g12-installation-ownership) with `-DesktopSmoke -Bridge -Delta -Msi -Soak` from unelevated PowerShell. Review [the six journeys](MANAGED_UPDATE_PILOT.md#g11-local-candidate-check) against one unchanged build. Attach the TRX, evidence JSON and reports. Account for optional skips and repeat the installed cases separately. Require one selection and one receipt per completed operation. | |
| Delivery | Record [installer component comparisons](MANAGED_UPDATE_PILOT.md#installer-component-comparisons) and [distribution file measurements](MANAGED_UPDATE_PILOT.md#distribution-file-measurements). Compare full, whole-file and binary delta paths against the same signed target. Verify exact final paths, lengths and hashes. Exercise corrupt or missing bases, truncated changes, output limits and low space. Record fallback, transferred bytes including overhead, temporary disk, CPU, peak memory and wall time idle and while copying. | |
| Package contents | Run [package verification](../../scripts/verify-winui-packages.ps1) against the candidate. Check ZIP, Setup and MSI payloads, optional components and startup. Save extraction results separately from installation. | |
| Installed lifecycle | Complete the disposable VM checks below with the actual historic and candidate packages. Record setup logs and ownership before and after each transition. | |
| Physical storage | Follow [remaining validation](../VALIDATION.md#remaining-validation) on disposable SSD, HDD, removable and network storage. Test interruption, disconnection and power loss separately from process exits. Reconnect, restart twice and verify independent copies. | |

For a delivery rehearsal attach the [seven reconstructed trees and independent
check](MANAGED_UPDATE_PILOT.md#reconstruct-the-extracted-distributions)
before retiring scratch copies. Record which predecessor, feature set and
file-size policy each result covers. Keep the signed-release row open when
using a local key or reconstructed source packages.

### Cross-check the local runs

Immediately before saving a candidate report, the verifier compares the
payload file list and hashes again, then rereads the production and pilot
evidence and checks the referenced files. Keep the staging and results
directories unchanged until the verifier exits.

Build and test from one unchanged Git checkout. Keep generated reports
outside it. Use the production process suite on the packaged payload with
all three options above. Run the expanded managed pilot with its own
fixture binaries. Keep each results directory intact. From PowerShell 7
with the expected updater public key configured, choose a new report path
and run the following commands. Use a separate new directory for the
[transfer results](TRANSFER_VALIDATION.md#match-a-local-package-candidate).

~~~powershell
node scripts/transfer-validation/run.mjs --profile release --modules candidate --seed 4031 --out $transferResults
./scripts/verify-winui-packages.ps1 -RequireUpdaterSignature -TestSetupGate -BackgroundResults $backgroundResults -PilotResults $pilotResults -TransferResults $transferResults -CandidateReport $reportPath
~~~

For a run with three verified bridge predecessors, optionally add
`-ReconstructionResults $measurementDirectory`. This attaches the
[whole-file and delta comparison](SETUP_DELIVERY.md) to `runs.delivery`.
The verifier checks the reconstructed files against this signed Setup
and the original bridge catalogs. The resulting costs exclude network
overhead. Keep the measurement directory with the other evidence.

The verifier compares the Git revision, number of source files and digest
of their relative paths and actual bytes before accepting the runs.
Keep the two pinned ZIPs under `target/plugin-archives` and their Debug
and Release stages under `target/plugin-stage` until verification finishes.
The combined check imports both ZIPs offline before and after extraction,
checks both stages and compares the shipped plugins with the Release archive.
The `plugins` rows include the archive, metadata and receipt hashes. Missing
inputs, mismatches or changes block the combined report. Standalone package
and transfer checks still work independently.
With **-TransferResults**, the verifier also checks the core and IPC cases
and records both driver hashes, the report and TRX hashes, coverage and
seed under `runs.transfer`. Omitting that option leaves this comparison open.
It includes nonignored untracked files and local edits. Even a line ending
change can require a rerun. Earlier results without these fingerprints
remain useful separately. The pilot runner records the test assembly hash
and compares its Core and IPC libraries with the pilot launcher's copies
before and after the run. A mismatch requires rebuilding both. The
packaged Release desktop has a separate runtime inventory.
With **-MenuManifests**, the three plugin manifests and bundled approval
list must match the packaged payload byte for byte. With **-BridgePackages**,
the verifier rebuilds each historical catalog from its recorded inventory
and the two saved plugin lists, then checks all 96 historical component choices.
It also compares 64 current selections directly with each predecessor.
The `runs.delivery` rows bind each comparison to the signed Setup inventory
and source hashes. They count reusable and replacement bytes before
compression. Generated uninstallers, Setup internals and inventory signatures
are outside the measured payload. Keep source rebuilds labeled as rehearsals.
`setupGate` records whether all four startup cases ran through the NSIS
probe. Run this check after the engine and pilot have exited.
You can remove the extracted predecessor trees after saving the evidence.
Keep the original verified installers for any new run.
The verifier checks the required test cases and
recomputes the saved measurements from the original reports. It checks
the production runtime against the payload and records the three package
hashes, updater identity, enabled modes and skips. Add **-TestCommands**
to include portable startup and command checks in that invocation.

Review `runs.production.warnings` for publication and end-to-end slowdowns,
grouped by route comparison and file size. The verifier derives these from
the checked transfer samples. Separately inspect `runs.pilot.loadSummary`
and [`runs.pilot.loadImpact`](MANAGED_UPDATE_PILOT.md) for copy latency
during update staging, overlap counts and missing memory observations.
A missing comparison means the run had too few pairs to assess. Rerun the
pilot to generate the new measurements and the `CheckedSetup` test counts
before combining results from this revision.

This record identifies local test inputs. It cannot authenticate the
reports, prove how a binary was built, verify ignored dependencies or
replace plugin archive, signed release and installed lifecycle checks.
Keep the build log and both report directories with it. A rehearsal
remains a rehearsal even when every check passes.

## Disposable Windows installations

- **Setup** — Follow the [bridge matrix](MANAGED_BRIDGE_PREFLIGHT.md).
  Supply verified local `-PreviousInstaller` and `-NewInstaller` paths to
  [the upgrade smoke](../../scripts/smoke-winui-upgrade.ps1). Exercise
  default and custom paths, signed in-app installation, plugin choices,
  repair and uninstall separately. Manifest overrides can still initiate
  downloads. Leave that path blocked in an offline run.
- **Interrupted checked Setup** — In separate disposable VM snapshots,
  stop Setup during component replacement and after the version write
  before admission reopens. Check the [pending marker](UPDATER_RELEASE.md#interrupted-replacement-and-repair)
  after restart. With participating binaries, confirm the desktop,
  supervisor and workers refuse launch without changing the profile.
  Verify an unsigned repair cannot clear the marker. With intact
  ownership, run the signed repair and compare the installed selection
  against its inventory. Reopen twice and check the latest receipts,
  settings and plugin data. Record a missing owner or essential executable
  separately. A startup timeout after registration is a different case.
- **Checked Setup rollback** — Use two signed versions with matching
  selected paths. Force a nonzero exit before readiness after saving
  compatible settings and a receipt. Expect exit 11, the previous install
  and uninstaller, the prior registered version and the new user data.
  Reopen manually. Repeat with a changed file, incompatible saved state,
  a competing launcher, a normal close and a timeout. Require refusal
  to roll back. Interrupt the restore before registration and verify the
  pending marker requires signed repair.
- **MSI** — Verify product and upgrade identities, registered path and
  features against [the WiX definition](../../packaging/winui/Product.wxs).
  Repair a missing owned file, then perform a major upgrade without
  specifying the path. Check the remembered root, plugin choices and
  user data. Test downgrade refusal, Setup path collision, reinstall and
  removal in separate snapshots. The [lifecycle smoke](../../scripts/smoke-winui-msi-lifecycle.ps1)
  uses a test identity. Repeat with the actual historical UpgradeCode.
  Windows Installer must retain ownership throughout.
- **Portable** — Extract to a fresh dedicated folder. Move it, change drive
  letters, duplicate it and try an unrelated folder, copied marker and
  junction. Require manual ZIP replacement where no verified portable
  ownership marker binds the current root. Reject managed writes on
  ambiguity. A stray `uninstall.exe` must never establish ownership.
  Check the [Setup eligibility rules](../../crates/simplefile-core/src/updater/ownership.rs)
  at offer time and again before launch. Exercise a mismatched uninstaller
  command, a missing or partial registration, an overlapping MSI location
  and a registration change during download.
- **Shared profile** — Run the [portable queue and history handoff](HISTORICAL_UPGRADES.md#portable-queue-and-history-handoff)
  for all three portable baselines. Then start a portable and an installed copy under one
  account. Keep one transfer pending. Require deferral while any writer
  is unaccounted for. Verify both copies see the latest queue and plugin
  state after recovery. Preserve unrelated installations and user files.

## Hold, recover and support

Hold promotion on any required failure or blocker. Check the
[release signature requirement](UPDATER_RELEASE.md#what-a-release-publishes-for-the-updater)
and `-RequireUpdaterSignature` build record. Confirm version, channel,
size, hash and signature against the exact candidate. Verify that an explicit
`install_ready=false` prevents automatic installation in the
[updater](../../crates/simplefile-core/src/updater.rs). An omitted field
does not request a hold. Recheck the offer at install time.

On an interrupted switch, keep new writes closed. Preserve the journal,
latest profile and both generations. Check owner exit, receipts and schema
compatibility before selecting a verified predecessor. If it cannot read
the newest state, keep recovery read-only and prepare a compatible signed
forward repair. Never restore stale user data to make an older binary run.
Reopen only after startup checks and two consistent restarts.

For manual support, identify the owner before suggesting a package.
Use verified Setup for Setup installs, Windows Installer repair or upgrade
for MSI, and a fresh verified ZIP for portable copies. Follow the
[manual switch instructions](../../README.md#switching-from-1x) for legacy
versions. Repeat the failed checks on the repaired candidate and retain
the original failure record.
