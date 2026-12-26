# G8 preflight for a per-user NSIS installation

**Keep the release bridge disabled.** G0 §§7–8 require proof of ownership,
safe exit and recovery before replacing a legacy installation. The
[managed fixture](../../tools/SumaFile.PilotTests/ManagedInstallationTests.cs#L10-L49)
uses disposable keys, an isolated `pilot-install` and a trial executable.
It exercises the [selection and recovery protocol](../../src-winui/SimpleFile.Core/PilotInstallation.Activation.cs#L10-L84)
without registering or upgrading SumaFile.

The [local NSIS exercise](MANAGED_UPDATE_PILOT.md#g8-local-nsis-bridge)
uses synthetic 0.8.0 and 0.8.5 labels, inert legacy files and a file-backed
registration. It checks a custom path with spaces, six setup choices, both
bundle manifests and a known user plugin, its data, approvals and log.
Unexpected files cause refusal. The labels do not establish compatibility
with historical binaries. Only the disposable NSIS adapter, supervisor,
copy engines and trial programs actually run.

## What closes today

* [Settings](../../src-winui/SimpleFile.App/SettingsWindow.Tools.cs#L185-L269)
  asks about this window's active and queued counts. Zero skips the warning.
  Placement, layout and settings saves are best effort. After installer launch,
  [the callback](../../src-winui/SimpleFile.App/MainWindow.xaml.cs#L189-L192)
  [suppresses transfer cancellation messages](../../src-winui/SimpleFile.Core/FileOperationService.cs#L475-L480).
  A normal [window close](../../src-winui/SimpleFile.App/MainWindow.TransferQueue.cs#L34-L53)
  waits up to five seconds for pending queue writes. Forced termination can bypass
  that wait and [window cleanup](../../src-winui/SimpleFile.App/MainWindow.xaml.cs#L1368-L1424).
* [The service](../../crates/simplefile-core/src/updater.rs#L74-L172)
  [checks Setup registration](../../crates/simplefile-core/src/updater/ownership.rs)
  and the running folder before an automatic upgrade. Older clients may
  check only for an adjacent `uninstall.exe`. The service reloads unsigned
  `latest-winui.json`, requires a newer version within the 0.x line for 0.x
  clients, rejects explicit `install_ready=false` and checks the release URL
  and filename. It checks declared size, SHA-256, detached Ed25519 signature
  and numeric PE product version. [Launch](../../crates/simplefile-core/src/updater.rs#L513-L620)
  returns after spawning setup with `/S` and a final unquoted `/D=<running service folder>`.
  The caller gets no setup completion or health result.
* [Setup](../../packaging/winui/sumafile-winui.nsi#L85-L133)
  accepts a nonempty folder containing `uninstall.exe`, `simplefile-service.exe`
  and either `SumaFile.exe` or `SimpleFile.exe`.
  [StopInstalledProcesses](../../packaging/winui/InstalledProcesses.nsh#L13-L72)
  checks listed image paths, calls `TerminateProcess` and waits up to five
  seconds per match. It skips failed process opens and image queries.
  Silent success relaunches an existing `SumaFile.exe` only when setup
  successfully terminated that image. See the [release guide](UPDATER_RELEASE.md#L130-L134).
* Setup replaces bundled and optional setup-owned plugin directories in place.
  [Six selection flags](../../packaging/winui/sumafile-winui.nsi#L166-L228)
  load for the registered path, with explicit switches taking precedence.
  [Registration and uninstall](../../packaging/winui/sumafile-winui.nsi#L230-L275)
  point shortcuts directly at the app and permit recursive removal of the
  registered root, including plugin data. Never use uninstall as a migration step.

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
