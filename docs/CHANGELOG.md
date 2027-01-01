# Changelog

## [Unreleased]

## [0.8.6] — Public Beta

- Add [Intelligent Auto-Tagger 0.2.1](REFERENCE.md#intelligent-auto-tagger)
  to both Windows installers and the offline marketplace. Review suggestions
  for selected photos or a folder, pause and resume folder reviews, and undo
  label changes. The plugin uses a separate local SigLIP 2 model.
- Keep automatic tagging off by default. When enabled, it asks for confirmation
  and applies a minimum score to each match, with a configurable limit of
  one to five labels per photo.
- Let plugins use [SDK 1.2](PLUGINS.md) to add existing labels to selected
  files or files in an approved folder. Each batch supports Undo and Redo.
- Move all six plugins to [sumafile-plugins](https://github.com/conniecombs/sumafile-plugins).
  SumaFile builds verify the SHA-256 hashes of [Windows plugin set 1.0.0](https://github.com/conniecombs/sumafile-plugins/releases/tag/plugin-set-v1.0.0)
  before packaging. Each plugin can still be installed and removed independently.
- Keep late Sync results from replacing the current preview and reject
  decisions based on an outdated review.
- Allow Settings to reopen after a failed launch. Use the same queue
  rules to start transfers and explain waits.
- Keep **Unpack folder here** tied to the original selection while you
  resolve conflicts. Redo preserves folders left after a partial move
  and folders you recreated before Undo.
- Group main menu, right-click and column header commands by task. Collect
  plugin inspection commands under one **Inspect** submenu.
- Add optional [background transfers](development/BACKGROUND_TRANSFERS.md)
  between local NTFS folders. Accepted work can continue after the monitor
  closes. Review interrupted operations and use Undo or Redo when eligible.
- Avoid rereading unchanged application files in background Explorer.
  Reduce preparation for small selections and calculate checksums while
  writing verified copies.
- Check signed file lists for both versions before an in-app Setup update.
  For matching layouts, keep the previous version during the update so
  Setup can restore it if the new app exits with an error before the
  window is ready. The previous version must first pass a check against
  the latest settings and saved transfers.
- Add [photo examples](assets/screenshots/photo-sets/README.md) for browsing,
  previewing, renaming and finding duplicates. [Read the upgrade notes](RELEASE_0.8.6.md).

## [0.8.5] — Public Beta

- Recover from an empty Settings search, reach the right cache control
  and keep action buttons visible in narrow windows.
- Add screen reader help to transfer checkboxes. Explain how to keep
  both files when replacement fails and when a save may still finish.
- Distinguish loading from empty results in searches, Flat view and
  collections. Remove folder creation advice from the Recycle Bin.
- Give installed users startup and recovery guidance. Keep technical
  details separate from the instructions.
- Test competing folder reads, media read limits, column results and
  release links independently of the wording in the interface.
- Separate the illustrated transfer walkthrough, settings reference and
  developer benchmarks. [Read the upgrade notes](RELEASE_0.8.5.md).

## [0.8.4] — Public Beta

- Coalesce folder updates per window, preserve selection through chained
  renames and renew folder watches after the file service reconnects.
- Keep late index replies, cancelled searches and obsolete folder requests
  from changing the active results, count or navigation state.
- Separate copy planning, partial validation, I/O, publication and move
  completion. Preserve the existing retry rules and on-disk formats.
- Add a report for repeated calibration and paired transfer runs.
  [Read the upgrade notes](RELEASE_0.8.4.md) and
  [local qualification results](development/QUALIFICATION_0.8.4.md).

## [0.8.3] — Public Beta

- Reject incomplete or mismatched transfer receipts. A lost reply takes
  precedence over a simultaneous cancellation.
- Preserve Keep Both names on failed-file retries. Count only the items
  the operation owns in Undo history.
- Check nested cloud copies in both directions, interrupted moves, exact
  retries and Undo after an unclear rename using disposable files.
- Exercise the waiting and resumed transfer states, the 64 MiB cache
  threshold and conflict decisions independently of implementation wording.
- Clarify how staging, cancellation, removable drives and remote uploads
  affect recovery. Transfer defaults and saved job formats are unchanged.
  [Read the upgrade notes](RELEASE_0.8.3.md).

## [0.8.2] — Public Beta hotfix

- Verify new copies after an unclear rename, even without a configured
  cloud mount. An unresolved file no longer locks the destination.
- Continue copying independent files and report failures together. Use
  **Retry failed files** to retry eligible items.
- Keep uncertain move and replacement results out of automatic retries.
  [Upgrade and handle unfinished jobs](RELEASE_0.8.2.md).

## [0.8.1] — Public Beta hotfix

- Early 0.8.0 installations can upgrade to the build with **Mounted cloud
  folders**. See the [upgrade steps and configuration](RELEASE_0.8.1.md).
- The Windows UI check now presses the dialog's own Cancel button when a
  validation message also has a close button.
- Release builds check the upgrade from the original beta source when
  there is no published installer yet.

## [0.8.0] — Public Beta

This version started the Public Beta series. See the [release notes](RELEASE_0.8.0.md)
for Windows requirements, downloads and known limitations.

- **Compare and sync folders.** Preview copies and deletions, compare file
  contents with SHA-256 and inspect conflicts side by side.
- **Copy to or from mounted cloud folders.** Choose which folders need
  one file at a time, read-back verification and content checks when a
  mounted drive reports inconsistent timestamps or rename results.
- **Track transfers.** Copy a selection to multiple destinations, review
  individual results and check unfinished jobs after restarting.
- **Work across folders.** Link two panes, save a workspace and reuse
  filters or selection rules.
- **Inspect files.** Search large logs line by line, view text or hex
  and review duplicate files before removing them.
- **Recover settings.** Use **Backup & reset** to export a profile or
  **Undo last import** to reverse a change. **Reset this page** affects
  only the current page. To investigate a problem, start with
  `--no-plugins` or choose **Save diagnostic report**.
- **Sort filenames naturally.** With natural sorting enabled,
  `file2` appears before `file10`.

### Transfer safeguards

- **Transfer options on two pages.** Speed and conflict settings are on
  the first page. Open **Advanced options** to tune the engine.
- **Verifying copies is its own setting.** Select **Verify copied contents before finishing**
  to compare the contents before completing the operation.
- **Write directly to the destination is chosen per task.** Only copy
  tasks offer this option. Review the risk of partial files before using it.
- **A Recycle Bin that refuses a file stops the replace.** This applies
  when **Send files that are replaced to the Recycle Bin** is enabled.
- **Moves keep their source until the copy is proven.** If a cross-volume
  copy fails verification, the source remains in place.
- **Large files are continued instead of copied again.** Eligible interrupted
  copies can resume from a verified checkpoint on the same destination.
- **Extended attributes are copied.** See the [transfer reference](TRANSFER_TUNING.md)
  for filesystem limitations, including `$KERNEL` attributes and `service.log`.
- **Encrypted files stay encrypted.** A destination that cannot preserve
  EFS encryption causes that file to fail.

## Legacy

SumaFile 1.x belongs to the original project. Its updater cannot switch to
the Public Beta. Back up your profile and plugin data, keep a copy of your
installer and download the beta manually.

[Unreleased]: https://github.com/conniecombs/SumaFile/compare/v0.8.4...HEAD
[0.8.4]: https://github.com/conniecombs/SumaFile/releases/tag/v0.8.4
[0.8.3]: https://github.com/conniecombs/SumaFile/releases/tag/v0.8.3
[0.8.2]: https://github.com/conniecombs/SumaFile/releases/tag/v0.8.2
[0.8.1]: https://github.com/conniecombs/SumaFile/releases/tag/v0.8.1
[0.8.0]: https://github.com/conniecombs/SumaFile/releases/tag/v0.8.0
