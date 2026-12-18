# SumaFile Public Beta validation

**Status for 0.8.2** — Upgrade, automatic copy recovery, selective retry
and live cloud mount checks are pending. Use copies of your files and
keep an independent backup when trying the [Public Beta](RELEASE_0.8.2.md).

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
- Verify FTP, FTPS and SFTP with external test accounts. Check saved
  connections and Windows Credential Manager migration on a test machine.
- Follow the [release runbook](../.github/RELEASE.md) in disposable Windows
  environments. Check clean installs, migration from legacy packages, MSI
  repair, uninstall, profile recovery and a [signed update](development/UPDATER_RELEASE.md)
  between beta builds. Review third-party notices and redistribution terms.

For each run, record the source revision, package hashes, operating system,
storage, test settings, failures and skipped checks. Remove private paths
and credentials before sharing a report.
