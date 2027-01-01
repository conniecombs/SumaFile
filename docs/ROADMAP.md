# Roadmap

## 0.8.6 Public Beta

This update protects Sync decisions when a preview changes and aligns
transfer queue messages with the rules for starting a task.
See the [release notes](../README.md#release-notes)
for the upgrade steps and the [changelog](CHANGELOG.md) for earlier betas.

The next decisions depend on [field tests](VALIDATION.md#remaining-validation),
including physical disks, mounted cloud storage and upgrades from earlier
versions. The [implementation plan](development/TECHNICAL_DEBT.md)
tracks the remaining engineering work.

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
