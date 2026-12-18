# Roadmap

The [Public Beta](RELEASE_0.8.3.md) focuses on reliable file operations
on Windows 10 and 11. These targets depend on the results of the preceding
work. See the [implementation plan](development/TECHNICAL_DEBT.md) and
[remaining validation](VALIDATION.md#remaining-validation).

## 0.8.3 — Recovery and transfer checks

- Exercise drive waits, conditional replacement and cache bypass with
  behavioral checks. Use generated files for nested mounts and repeated
  recovery. Track live provider checks separately.
- Document safe cancellation, source preservation and selective retry.

## 0.8.4 — Retry and result handling

Separate retry decisions from presentation in the transfer coordinator.
Preserve exact destinations and limit Undo to verified ownership. Keep the
existing queue, receipt and IPC formats.

## 0.8.5 — Window, search and navigation

Separate refresh scheduling, pane updates and service reconnection.
Check selection, focus and responsiveness during delayed searches and
rapid navigation. Keep pointer checks until real input covers each case.

## 0.9.0 — Transfer engine

Separate copy decisions, staging, publication and source removal in small
reviewed changes. Compare performance with the previous revision and the
fixed 0.8.2 baseline. Require recovery and interruption evidence for each
affected operation.

## 0.9.x — Compatibility and usability

- Settle the feature set for 1.0 and document known limits.
- Test large folders, search and transfers on local disks, removable
  drives and network shares. Measure delays and memory use.
- Check keyboard navigation, screen reader output and display scaling
  in the transfer and sync dialogs.

## 1.0 release candidate — Installation and recovery

- Exercise a signed update from the Public Beta, a fresh installation,
  an MSI upgrade and a portable ZIP replacement.
- Verify that backed-up settings and plugin data can be restored.
- Repeat interruption and recovery checks on the packaged builds.

## 1.0 — Production release

Review the results, resolve outstanding data loss risks and publish
installation instructions, supported configurations and known limitations.
