# PLAN-005 implementation and qualification

This is the handoff for the integrated SumaFile design, reviewed against
SumaFile-Planning revision `bb56ccf42e6dbd950d0d29254822d93a32a6d22f`.
It maps the transfer, recovery, menu and updater designs to the current
code. Use the [candidate checklist](UPDATE_CANDIDATE_CHECKLIST.md) for
results from one exact build. A test with a disposable profile, locally
rebuilt package or test key establishes only the behavior it exercised.

## What a desktop build can do

- Ordinary mode remains the default. A user can choose **Transfer →
  Background transfers…** to change modes after the ordinary session
  is idle. The supervisor, engine and desktop must come from the same
  installation. Closing the monitor can leave work running or paused.
  Requesting cancellation leaves the monitor open to show the outcome.
- [Background transfers](BACKGROUND_TRANSFERS.md) cover local NTFS files
  and bounded folder selections. Moving folder contents leaves source
  directories intact. The source and destination can use different
  supported volumes. Admission, receipts and history are per operation.
- The classic menus use existing desktop commands. A compact window
  groups the headings under **Menu**. The normal updater still follows
  the [installed updater contract](UPDATER_RELEASE.md). The managed
  update worker, trial generation and delta decoder remain fixtures.

## Delivery gates

| Gate | Implemented and locally testable | Evidence or work still needed for a broader claim |
| --- | --- | --- |
| G2 · Admission and replay | Exclusive writer modes, versioned proposals, snapshots, active IDs, receipt paging, projection, acknowledgements and tombstones. Startup checks command history and the recorded admission state before allowing recovery or a catalog upgrade. Explicit handoff of one eligible saved copy or move preserves the GUID and original database. | Keep active, ambiguous, multi-item and policy-bearing legacy jobs with their owner. Qualify storage aliases, unsupported writers and throughput on representative media. |
| G3 · Engine and supervisor | The product uses a separate engine, account and installation gates, protected registration, process identity checks and startup serialization. | Exercise installed versions, logon changes and independent Windows sessions on the target platforms. Older builds cannot be assumed to cooperate. |
| G4 · Recovery | Check live engine writes after separate desktop and listing service failures. Reattach, pause and close, or cancel after a normal reopen. Adopt a surviving engine after supervisor loss. Recheck all saved pages on reattachment. Verify an outstanding receipt against the ticket before retrying its acknowledgement without resubmitting. Bounded retries, safe mode, a workspace backup and review preserve uncertain results. | Verify shutdown and login changes on real installations. The monitor watch ends when that window closes. No promise of continuous progress through engine death. |
| G5 · Classic menus | Native and compact layouts, remaps, plugin pins and command availability. The desktop probe checks arrow handling, focus across resizes, text scaling and menu and palette latency under load with optional bundled manifests. | Compare matched Release builds at multiple display scales with active plugins, physical keyboard navigation, screen reader and high contrast. |
| G6 · Route compatibility | Verified moves, reviewed replacement, nested folder creation, conflict reminders, guarded Undo and Redo, user-selected storage, participant drainage and installer exclusion. [Route inventory](PILOT_ROUTES.md) describes excluded owners. | Finish physical storage and metadata checks. Other filesystems, archive, provider, plugin and network operations retain ordinary ownership. Do not extend the background route until its recovery and admission contract is proven. |
| G7 · Full transaction | [Checked Setup](UPDATER_RELEASE.md#signed-setup-generation) binds consent to installed files, settings and stopped transfers. An [interrupted replacement](UPDATER_RELEASE.md#interrupted-replacement-and-repair) blocks participating launchers until signed registration or repair passes. The private service checks the installed generation against the exact signed inventory through [desktop readiness](UPDATER_RELEASE.md#checked-startup-after-registration). | Qualify a published update with the production key and real installed versions. Exercise interrupted replacement and repair on an installed build. Connect side-by-side generation selection to release inventories and demonstrate rollback and rescue after new writes without restoring old user data. |
| G8 · Setup bridge | [Setup preflight](MANAGED_BRIDGE_PREFLIGHT.md) verifies the signed source and six choices, requires voluntary exit and rehearses the new readers through NSIS. Setup and Uninstall serialize changes to the same user's registration across folders. Checked updates preserve shortcut choices and confirm registration. The managed fixture exercises interruption and repair. | Verify a signed installed bridge, user-selected paths and components, shell registrations, repair and uninstall in disposable Windows installations. Legacy sources without signed inventories still need a manual route. |
| G9 · Whole-file delivery | The [candidate checker](UPDATE_CANDIDATE_CHECKLIST.md) compares all 64 signed Setup selections against each of three archived predecessors. Optional reconstruction checks the source trees, signed target and decompressed fallback bytes. | Use published predecessors and a signed release target with actual delivery, fallback and activation. |
| G10 · Binary deltas | Bounded worker, segmented test codec and independently checked reconstruction. [Delivery comparisons](SETUP_DELIVERY.md) estimate request order, retry ceilings and retained plus staged storage with and without a decoder across 192 combinations. | Measure the final signed payloads and real download overhead. Qualify storage, metered links, resource limits and failure handling before shipping a decoder. |
| G11 · Integrated qualification | [Six local journeys](MANAGED_UPDATE_PILOT.md#g11-local-candidate-check), required checked Setup cases, a separate production process suite and a [local cross-check](UPDATE_CANDIDATE_CHECKLIST.md#cross-check-the-local-runs) against the checkout, both pinned plugin archives, stages and package payload. Include core and IPC results with `-TransferResults`. | Complete the installed versions of J1–J6 and the same-build release matrix with authenticated packages and representative storage. Keep recovery readers and legacy routes until the retirement criteria are met. |
| G12 · Portable and MSI | Portable ownership checks, MSI inspection, feature and upgrade rules, extraction and isolated lifecycle fixtures. The historical MSI runner checks every selected file against the administrative image after install, repair, upgrade and downgrade refusal. | Run the [historical upgrade matrix](HISTORICAL_UPGRADES.md) and installed maintenance cases. An administrative extraction cannot prove upgrade, repair or removal. |
| G13 · Hardening | Publisher rotation and withdrawal exercises, incident and recovery tests, offline inventory comparisons and soak measurements. Candidate reports separate production throughput warnings from paired copy and update tests, including observed overlap and missing worker memory samples. | Repeat with production identities and representative devices. Validate the release runbook, rollback and resource budgets before promotion. |

## Verification order

1. Check both [pinned plugin archives](README.md#verify-plugin-archives-offline),
   schema compatibility, contract tests and the MainWindow size budget.
   A rehearsal using installed plugin files leaves archive verification open.
2. Run the [production process suite](BACKGROUND_TRANSFERS.md#local-qualification)
   on the staged build, then on its packaged payload. Keep the test results
   and runtime identities in each **background-evidence.json**. Recheck
   the packaged run with **verify-winui-packages.ps1 -BackgroundResults**
   before accepting its measurements. Repeat drive-pair cases only on
   authorized disposable storage.
3. Run the [managed pilot](MANAGED_UPDATE_PILOT.md) separately. Record
   each enabled option, the generated evidence and the compatibility of
   every reader. Test signatures and reconstructed packages stay out of
   release feeds.
4. Complete the [remaining storage checks](../VALIDATION.md#remaining-validation)
   and installed journeys. Mark missing inputs and unavailable environments
   as blocked. Process termination, virtual disk removal and physical power
   loss are different experiments.
5. Reconcile every open row against the same candidate before recommending
   a release. Pass [the core and IPC results](TRANSFER_VALIDATION.md#match-a-local-package-candidate)
   to the candidate checker with **-TransferResults** to match sources
   across all three suites. Check other transfer reports separately.
   Never use a successful
   script exit alone as release approval.
