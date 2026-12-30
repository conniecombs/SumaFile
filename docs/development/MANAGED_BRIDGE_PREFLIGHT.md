# G8 preflight for a per-user NSIS installation

Use the [offline Sandbox procedure](HISTORICAL_UPGRADES.md) for direct
Setup command lines and MSI ownership. Record source rebuilds separately
and pair accepted installer results with the in-app checks below.

**Keep the release bridge disabled.** G0 §§7–8 require proof of ownership,
safe exit and recovery before replacing a legacy installation. The
[managed fixture](../../tools/SumaFile.PilotTests/ManagedInstallationTests.cs#L10-L49)
uses disposable keys, an isolated `pilot-install` and a trial executable.
It exercises the [selection and recovery protocol](../../src-winui/SimpleFile.Core/PilotInstallation.Activation.cs#L10-L84)
without registering or upgrading SumaFile.

The [local NSIS exercise](MANAGED_UPDATE_PILOT.md#g8-local-nsis-bridge)
uses inert files and a file-backed registration by default. It checks a
custom path with spaces, the five original setup choices, both bundle
manifests and a known user plugin, its data, approvals and log. A disposable
helper runs as `SumaFile.exe` inside the synthetic legacy folder for the
process exit checks. Add [historical Setup inputs](MANAGED_UPDATE_PILOT.md#historical-setup-inputs)
to verify the selected files from 0.8.0, 0.8.2 and 0.8.5. Intelligent
Auto-Tagger was introduced later and must remain unselected. Neither mode
changes Windows registrations or demonstrates an installed transition.

The adapter compiles a wait-only version of the
[process scan](../../packaging/winui/InstalledProcesses.nsh). It shares a
five-second wait budget among matching owners, checks for relaunch and
refuses uncertain results. It cannot forcibly terminate an owner. The
[process tests](../../tools/SumaFile.PilotTests/BridgeProcessTests.cs)
release a helper normally or hold it past the deadline, check the original
selection and retry after exit. This covers a known executable at one
verified path. A scan alone cannot fence legacy clients on a shared profile.

## What closes today

* [Settings](../../src-winui/SimpleFile.App/SettingsWindow.Tools.cs#L185-L269)
  defers for active or queued transfers, other utility work, archive tasks
  or pending queue writes. The user confirms restart. A failed workspace
  save prevents launch. Recheck after saving and again before voluntary
  shutdown. Starting Setup
  blocks duplicate launches for this session. Users can still cancel a
  transfer if Setup refuses the upgrade. Only actual window closure
  [suppresses cancellation during cleanup](../../src-winui/SimpleFile.Core/FileOperationService.cs#L475-L480).
  A normal [window close](../../src-winui/SimpleFile.App/MainWindow.TransferQueue.cs#L34-L53)
  waits up to five seconds for pending queue writes. Forced termination can bypass
  that wait and [window cleanup](../../src-winui/SimpleFile.App/MainWindow.xaml.cs#L1368-L1424).
* [The service](../../crates/simplefile-core/src/updater.rs)
  [checks Setup registration](../../crates/simplefile-core/src/updater/ownership.rs)
  and the running folder before an automatic upgrade. Older clients may
  check only for an adjacent `uninstall.exe`. The current client verifies a
  signed source inventory, version, all six selections and physical identities.
  It requires a newer version within the 0.x line for 0.x clients, an
  installable signed generation, the release URL, filename, declared size,
  SHA-256, detached Ed25519 signature and numeric PE product version.
  [Launch](../../crates/simplefile-core/src/writer_child/windows.rs)
  returns after spawning Setup with `/S /SumaFileUpdateV2=<token>` and a
  final unquoted `/D=<running service folder>`. Three digests bind the saved
  settings, transfers and installed source to that handoff.
  The caller gets no setup completion or health result.
* The [registration gate](../../packaging/winui/RegistrationGate.nsh)
  coordinates Setup and Uninstall for the Windows account. Two fresh
  installations in different folders would otherwise share one registration
  and set of shortcuts. Setup reserves the account before reading component
  choices. Uninstall reserves it before evaluating the registered path.
  Windows releases the handle on process exit, including cancellation or
  failure. A competing owner, missing identity or conflicting object stops
  maintenance with code 3. This protects cooperating Setup versions only.
  Older installers and Windows Installer do not participate.
* The [installation gate](../../packaging/winui/InstallationGate.nsh)
  uses the same volume serial and directory file index as both launchers.
  The service gives Setup its account mode handle. Setup needs to claim
  the installation separately, so it waits up to 30 seconds on an in-app
  update. Manual Setup and uninstall refuse a busy gate immediately.
  An existing mutex, unknown object type or inaccessible folder cannot
  authorize maintenance. Only the successful creator proceeds.
* [Checked Setup](../../packaging/winui/UpdateCheckpoint.nsh) waits for a
  voluntary exit, extracts the signed host privately and requires the new
  service and desktop to read the stopped profile. It rechecks the
  original installation and component choices before extraction in place.
  Exercise the reader branch without installing or reading HKCU with
  `scripts/verify-winui-packages.ps1 -RequireUpdaterSignature -TestSetupGate`.
  Run it separately from the engine and pilot suites. All three respect
  the account writer gate even when each has a different test directory.
* [Setup and Uninstall](../../packaging/winui/sumafile-winui.nsi) share a
  [folder check](../../packaging/winui/SetupOwnership.nsh) before and after
  process shutdown. A first install needs a missing or empty local folder.
  An existing registration must match the exact location and quoted
  uninstall command, even for an empty destination. A nonempty root also
  needs ordinary uninstaller, service and current or legacy app files.
  Setup refuses incomplete registrations, overlapping MSI folders, short
  path aliases and redirects in the root or known plugin cleanup paths.
* [Process checks](../../packaging/winui/InstalledProcesses.nsh) scan the
  listed images before shutdown, verify each matching path on the handle
  used for termination, wait up to five seconds per match and scan again.
  An incomplete snapshot, unresolved process or observed relaunch blocks
  file replacement. A process that already exited or a verified unrelated
  copy can be skipped. Transfer-capable installations require every
  participant to exit voluntarily. The legacy shutdown path remains for
  older setups. A checked V2 update verifies the registered target and
  waits for a [desktop readiness response](UPDATER_RELEASE.md#checked-startup-after-registration).
  A stopped legacy window still uses the original relaunch path.
* Setup replaces bundled and optional setup-owned plugin directories in place.
  [Six selection flags](../../packaging/winui/sumafile-winui.nsi)
  load for the registered path, with explicit switches taking precedence.
  [Registration and uninstall](../../packaging/winui/sumafile-winui.nsi)
  point shortcuts directly at the app and permit recursive removal of the
  registered root, including plugin data. Checked upgrades keep existing
  shortcut choices, including shortcuts the user removed. Setup checks
  that the selected flags and required registration strings can be read
  back and that ownership still matches before it publishes the version.
  Never use uninstall as a migration step.

## Run the local installer checks

With Node, PowerShell 7 and NSIS on Windows, run

```powershell
node --test scripts/tests/installer-ownership.test.mjs scripts/tests/installer-processes.test.mjs scripts/tests/installer-registration.test.mjs scripts/tests/installer-selection.test.mjs
```

These tests compile the production decision logic against a synthetic
registration and simulated process calls. The account probe uses the current
Windows SID and private, randomly named objects. It checks contention, object
type conflicts and retry after release. Another check compiles the isolated
[plugin lifecycle definition](../../scripts/lib/nsis-lifecycle.ps1)
with inert payloads. The tests do not run Setup, change HKCU or stop real
applications. Check for skips when NSIS is unavailable.

The legacy checks do not authenticate the whole installation, prove
identity across drive aliases or hold every path through extraction.
Another writer can start after the last scan. Forced termination still
bypasses application cleanup. Keep the managed bridge disabled until the
following conditions have been demonstrated.

## Admission boundary

Require a dedicated local NTFS root matching the running files, HKCU
`Software\Microsoft\Windows\CurrentVersion\Uninstall\SumaFile-WinUI`
`InstallLocation`, uninstaller and trusted source inventory. Verify custom
roots as strictly as the default `%LOCALAPPDATA%\Programs\SumaFile-WinUI`.
[MSI](../../packaging/winui/Product.wxs#L48-L82) can use that same default.
Leave MSI, portable, legacy 1.x and unknown lineages on their own manual routes.

The bridge must satisfy the installed client's detached signing key and
package format. Verify target inventory, freshness, sequence and component
selection independently. Bind consent to the installation, source, exact
target, participant epochs and deadline. Branch into bridge preflight before
the legacy core section and bypass its forced stop and in-place extraction.
Let legacy owners finish
normally and ask the user to close them. Verify actual process and handle exit
across all profiles and other copies sharing their data. Defer if relaunch
cannot be excluded. Never use the legacy forced stop as drain evidence.

Preserve a verified predecessor and separate mutable data before switching
shortcuts to a stable bootstrap. Keep launches fenced through a bounded,
read-only trial, durable selection and postcommit readiness checks.

## Required evidence in a disposable Windows x64 VM

| Exercise | Acceptance condition |
| --- | --- |
| Verified local 0.8.0 and 0.8.5 setups, default and custom paths with spaces, skipped bridge version | Demonstrate each supported direct path or explicit refusal. Check both in-app `/D=` and registry-selected reinstall. Record exact artifact digests. |
| Copied markers, junction, stale registration, MSI collision, changed bundle or foreign file | Refuse before stopping processes or changing files, shortcuts or registration. Verify unrelated copies remain usable. |
| Changed offer, expired consent, damaged payload, insufficient space for predecessor, target and scratch | Reject before activation. Recheck trust, capacity and participants under the launch fence. |
| Active, paused or queued work, another profile writer, locked helper, relaunch or lost drain reply | Defer on uncertainty. Require durable accepted-set and receipt evidence for cooperating owners. Retain unacknowledged outcomes. |
| Interrupt before and after fence, selection, shortcut or registry write, trial health and commit | Restart twice. Require one coherent bootstrap target and registration. Keep admission closed through readiness. Restore a compatible predecessor or enter read-only rescue. |
| Toggle each plugin, seed user packages and approvals, then fail migration or trial | Preserve selections, external roots and newest profile, queue, receipts and plugin data. Roll back executable selection only. |

Use [the upgrade smoke](../../scripts/smoke-winui-upgrade.ps1#L1-L12)
with explicit local installer paths and [plugin lifecycle cases](../../scripts/smoke-winui-plugin-lifecycle.ps1#L213-L256)
as legacy controls. Neither exercises the signed in-app bridge.
[Manifest overrides](../../crates/simplefile-core/src/updater.rs#L324-L335)
still leave setup download enabled. Keep offline tests on local fixture assets.
