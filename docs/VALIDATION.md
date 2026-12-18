# SumaFile Public Beta validation

Keep an independent backup when trying the [Public Beta](RELEASE_0.8.4.md).

## Local 0.8.4 evidence

The [0.8.4 qualification record](development/QUALIFICATION_0.8.4.md)
covers the local Windows build, folder refresh, reconnect, search, navigation,
copy and recovery checks. It separates timings on generated local data from
the outstanding installation and physical storage checks. Compare the
results for each workload before drawing a performance conclusion.

The local Windows run passed 4,208 .NET tests and 677 service tests.
Both views completed 1,000 folder switches with no new row controls.
Two loaded sessions warned on merges. Isolated repeats cleared the
warning and a same-build control showed large stalls. Repeat on physical
storage before publishing. Keep the existing journal flushes in place.

## Local 0.8.3 evidence

The local Windows development build compiled in Debug. The expanded .NET
run passed 1,014 cases covering transfers, Undo, file operations, the
operation log and sync plans. Named-pipe tests used a scripted service
with the real C# client. They covered partial and streamed replies,
incorrect operation IDs, invalid paths and missing results. Separate
Rust checks passed all 12 receipt and simulated cloud cases.

The recovery run passed 73 cases across eight modules
with seed 4031 and three simulated crash sweeps. Module counts include
groups of underlying tests and should be reported separately. The Core
checks covered recovery after reopening, legacy jobs, damaged records,
selective retry and Undo. The Rust checks used disposable files, simulated
drive identities and lost replies. Nested folders were tested in both
directions with the mount rule enabled and disabled. These checks do not
establish provider upload completion or behavior on physical media.

In both directions between the 0.8.2 and 0.8.3 Core builds, the reader
opened seven generated jobs twice across queue versions 1–3. The original
writer could still reopen the jobs. These checks used synthetic paths,
including exact targets, chosen folders and review-only jobs. A successful
queue read does not verify installation or an application downgrade.

In isolated copies, suppressing the waiting state, moving the cache
threshold by one byte and allowing an unresolved conflict to replace a
file each caused the relevant regression test to fail. The unmodified
candidate passed those tests. See the [implementation plan](development/TECHNICAL_DEBT.md)
for scope and the [field procedure](development/TRANSFER_VALIDATION.md#nested-mount-field-check)
for the real-provider checks.

## Historical development evidence

The following observations come from earlier development builds in the
original project. The December 15, 2026 report covered separate runs on
Windows 11 Pro with generated files, private profiles, an NTFS RAM disk
and local test servers. The results apply to those builds and fixtures.

| Area | Recorded observations |
| --- | --- |
| Desktop | Light and dark theme runs covered navigation, search, sync, queue recovery, settings and transfers. Local FTP and SFTP tests exercised upload, download, rename and deletion. |
| Large folders | Four trials switched between two 100,000-file folders 4,000 times in total. All 72,000 visible filenames matched. Median time to lay out the first row on return ranged from 18.2 to 21.9 ms. |
| Index and sync | A comparison covered two trees with two million empty files each. The preview blocked an immediate deletion. A repeat after saving the baseline proposed no changes. This workload compared size and time without copying or hashing file contents. |
| Transfer recovery | One run used 100,000 generated inputs and five process crash sweeps. A separate 30-minute run verified 30,140 mixed cycles. Neither simulated a power cut. |
| Packaging | A portable ZIP, extracted Setup and administrative MSI image each matched the 621 files in that build’s payload. Package extraction alone leaves installed upgrades and repairs unverified. |

## Current limitations

The beta targets Windows 10 version 2004 or later and Windows 11 on x64.
Legacy installations require a manual switch. Portable and installed
copies under the same account share profile data. Setup is the only
package that can install updates from inside the app. The updater
signature is separate from Windows code signing. The installers do
not carry an Authenticode signature.

## Remaining validation

- Repeat [desktop checks](development/WINUI_RUNTIME_VERIFICATION.md) on clean Windows
  10 and 11 systems. Check Narrator, keyboard navigation, high contrast,
  mixed display scaling and hardware video decoding.
- Run [transfer validation](development/TRANSFER_VALIDATION.md) on disposable SSD,
  HDD, USB, FAT32, exFAT and SMB or NAS storage. Check long stalls,
  disconnections, power loss and recovery against independent copies.
- Repeat the nested mount check on an actual SMB share and rclone test
  account. Check the provider separately after upload and restart twice.
- Verify FTP, FTPS and SFTP with external test accounts. Check saved
  connections and Windows Credential Manager migration on a test machine.
- Follow the [release runbook](../.github/RELEASE.md) in disposable Windows
  environments. Check clean installs, migration from legacy packages, MSI
  repair, uninstall, profile recovery and a [signed update](development/UPDATER_RELEASE.md)
  between beta builds. Review third-party notices and redistribution terms.

For each run, record the source revision, package hashes, operating system,
storage, test settings, failures and skipped checks. Remove private paths
and credentials before sharing a report.
