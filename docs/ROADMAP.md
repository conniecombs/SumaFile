# Roadmap

The [Public Beta](RELEASE_0.8.0.md) focuses on reliable file operations
on Windows 10 and 11. These milestones describe the work planned before
1.0. See [remaining validation](VALIDATION.md#remaining-validation) for
the checks still to run.

## 0.8.x — Reliability

- Reproduce reported transfer failures with disposable data. Check both
  folders after cancellation, a restart or a disconnected drive.
- Verify that sync previews flag conflicts and deletions before a run.
  Compare the final files with the reported results.
- Check that users can bring their settings and plugin data into the beta.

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
