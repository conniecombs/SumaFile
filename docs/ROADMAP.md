# Roadmap

The [Public Beta](RELEASE_0.8.4.md) focuses on reliable file operations
on Windows 10 and 11. These targets depend on the results of the preceding
work. See the [implementation plan](development/TECHNICAL_DEBT.md) and
[remaining validation](VALIDATION.md#remaining-validation).

## 0.8.4 — Window, search, navigation and transfer engine

- Separate per-window refresh scheduling, pane updates and service
  reconnection. Preserve selection and ignore stale search and folder
  completions.
- Separate copy decisions, staging, publication and source retirement.
  Retain the protection for uncertain moves and destination ownership.
- Compare with 0.8.3 and the fixed 0.8.2 baseline. Review measurements
  per workload, plus startup, large folders and recovery. Track open
  field checks in the [qualification record](development/QUALIFICATION_0.8.4.md).

## 0.8.3 — Recovery, retries and Undo

- Exercise drive waits, conditional replacement and cache bypass with
  behavioral checks. Use generated files for nested mounts and repeated
  recovery. Track live provider checks separately.
- Document safe cancellation, source preservation and selective retry.
- Separate retry decisions from the prompts. Keep exact destinations and
  check transfer receipts before offering another pass or registering Undo.
  Keep the existing queue, receipt and IPC formats.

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
