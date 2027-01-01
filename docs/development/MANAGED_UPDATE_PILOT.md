# Local maintenance and update trial

The pilot exercises a full-generation selection under an installation-wide
launch fence. It uses actual local copy engines, two different builds of a
read-only .NET probe, and a disposable signing key. All state belongs to the
test run. The normal app, system registration, updater and release
installers never participate.

## Run the checks

Use unelevated PowerShell 7 on Windows with fixed NTFS storage, cached NuGet
packages and an offline Cargo cache. At the repository root run

```powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot') -MaintenanceOnly
```

An elevated shell passes its token to child processes, even with
`-NoProfile`. If the runner reports administrator privileges, press
**Win+R**, enter `pwsh -NoProfile`, then press **Enter**. Run the command
from the repository in that window. Both the runner and the supervisor
check the Windows token. A failed token query also prevents launch.

The runner builds the engine, adapter, launcher, client and two versions of
the trial executable. It refuses identical trial assemblies. A new stage and
fresh profiles are used every run. The xUnit suite signs and stages files
locally. Expected refusals from deliberately competing launchers can appear
on stderr. Check the test summary and exit code. Use `-DesktopSmoke` instead
to include all tests and two offscreen WinUI probes.

## G6 owner coordination

The [route inventory](PILOT_ROUTES.md) identifies the only participating
endpoint. Each managed test installation has a fixed roster of one to eight
profiles under `pilot-install/profiles/<id>/profile`. Membership includes
the directory's volume and file ID. An unknown participant, stale engine
epoch or unverified build prevents admission.

An Undo in the
[desktop copy pilot](ENGINE_PILOT.md#what-undo-retains) creates a version 2
history ledger and may retain a file for Redo. [Receipt compaction](ENGINE_PILOT.md#copy-limits)
creates a version 3 or 4 catalog. Preserving a reviewed interruption
adds four to that version. The trial measures catalog versions 1–8
and the minimum and maximum ticket versions in each profile. Version 4
is a flat copy, 5 binds nested selections, 7 moves one file and 8 copies
to a reviewed alternate name. An unresolved version 6 skip cannot drain.
Version 9 binds a reviewed replacement to both file revisions. Version 10
retains a verified move's source and can span two fixed NTFS volumes.
Version 11 records creation of a single empty folder.
A version 5, 7, 8, 9, 10 or 11 ticket or a newer catalog
requires matching projected and acknowledged receipts for every job.
The original version 1 catalog with only version 4 tickets can still drain
after a durable terminal result. The trial is limited to 4,096 jobs and
128 MiB of sealed state per profile, including retained Undo files.
An unexpected or altered retained file, pending history action, live
Explorer lease or incomplete checkpoint defers the change. Even a brief
Explorer launch invalidates prior consent.
Keep the catalog with its original stage. Do not downgrade the catalog,
discard retained files or rerun the trial on a partial profile.

During drainage the updater compares each saved receipt with the frozen
engine history, including any receipts already projected for a version 1
catalog. A desktop that saved a receipt directly can lack replay tables.
Once present, saved events must form a contiguous prefix of the same
history. A cursor may lag the events or belong to an earlier engine
session. It cannot point past the saved events. A terminal event requires
its matching receipt even if the desktop has yet to observe the ACK.
The updater also checks for schema changes that would block the next
write, including triggers on tickets or the catalog and unexpected
triggers or views on the history and replay tables. The checkpoint check
never repairs the profile or sends an acknowledgment.

Enrollment checks the signed trial assembly for each supported reader. The membership
marker binds the installation and profile directory identities. Version 1
selections keep copies and skips. Version 2 adds move and Keep both.
Version 3 adds replacement. Version 4 adds verified moves. Version 5 adds
folder creation. Version 6 adds the preservation ledger. Enrollment records
the highest consecutive set of readers the initial build supports.
Each generation change, including rollback,
requires the readers promised by that selection, even in an empty profile.
The probe reads a version 2 shadow for the original copy layouts, version 3
for moves or Keep both, version 4 for replacements, version 5 for verified
moves, version 6 for folder creation and version 7 for a preserved
interruption. A mixed profile uses the highest
required version. Layout 6 is a pending conflict decision. Layout 12
belongs to the production background profile and binds a second volume
for folder creation. Neither layout is eligible for this trial.

An interrupted copy blocks maintenance until someone acknowledges its
receipt and explicitly chooses to keep the files. The engine checks the
enrolled reader before recording that decision. During the trial, each
preserved operation must be a version 4 or 5 plain copy with a matching
destination reservation, terminal interruption, command ID and checksum.
The trial leaves both files alone. It never retries, publishes or removes
them. The decision survives compaction and rollback, including when an
older successful copy has been undone.

If the engine recorded a stage before losing the final commit, the trial
requires its file ID at the exact destination. It checks the original
source revision, the expected parent folders, ordinary files and equal
content hashes within the shared snapshot budget. The original staging
name must be untruncated and vacant, with no state file. A shared transfer
journal in the same destination folder also defers this check. The ticket
does not identify the original pass, so the trial cannot rule out a claim
in a folder journal. Leave the journal in place for recovery. The trial seals
both revisions and the digest again at each fence. The receipt remains
interrupted and grants no Undo. Leftover staging data, changed files,
an interrupted move, an unfinished history action or a missing decision
defer activation. Changing sealed evidence after commit can require rescue.

For [folder creation](ENGINE_EXPLORER.md#create-a-matching-folder) the
trial checks the accepted proposal, terminal receipt and both parent
identities. It requires the original and created directories to keep their
names, volume IDs, file IDs and creation times. Adding children changes
directory timestamps and is allowed. Neither file staging nor Undo history
is valid for a directory. A late collision grants no rights to the
existing entry. An uncertain outcome blocks the trial.

For a completed replacement, the trial checks the staged identity, receipt,
checksums and each prepared, parked and published step against history.
The profile must retain exactly the original in `replace-<id>.kept` after
publication or Redo, or the new copy in `undo-<id>.kept` after Undo.
An incomplete exchange or an extra, missing or changed file blocks the trial.

For a completed [verified move](ENGINE_PILOT.md#verified-moves-between-volumes),
keep the original drive available for the owner, coordinator and rollback.
For histories spanning multiple destinations, set
`SUMAFILE_PILOT_MAINTENANCE_DRIVES` to a comma-separated list of distinct
uppercase drive letters without spaces (for example `D,E`). This list replaces
`SUMAFILE_PILOT_MOVE_DRIVE` only during maintenance checks. It never authorizes
new moves. Include every destination drive needed for update and rollback.

The trial checks both parent identities, both files and the return paths.
If a required output folder goes missing or a different folder takes its
place before handoff, the update defers. Return the original folder and
its contents before retrying. Copying identical bytes into a replacement
folder cannot restore the original identities.
Before Undo it expects the retained source in the profile
and the published copy at its destination. After Undo it expects the
source in input and the parked copy beside the destination. Return paths
must be vacant unless a later acknowledged transfer accounts for the exact
file revision or created directory identity there. The trial follows
subsequent transfers in receipt order and rejects missing or substituted
successors. Both move files
count toward the profile's 128 MiB limit and must still have equal contents.
A missing volume or changed file blocks a handoff. Restore access to the
original volumes before recovery. Never substitute a new drive at the old letter.

An undone version 7 move has returned the original file to input. It must have no
`.kept` file. An undone copy still requires exactly its own retained file.
The trial checks the receipts and journals, including compacted histories.
It leaves input and output files in place. The engine verifies current
ownership before performing any later Undo or Redo.

1. The coordinator checks the staged generation and a user-bound request
   covering source, target, selection revision, owner epochs, transaction ID
   and deadline. The tests issue consent directly. No production consent UI
   is installed.
2. A nonblocking launch lock excludes new clients and launches during the
   transition. An attached client defers the attempt. The coordinator
   publishes a protected selection record with admission closed, then releases
   this lock before waiting on any engine. A separate coordinator lease
   serializes update attempts.
3. Each owner freezes admission at an expected version. The coordinator
   records the catalog prefix and accepted operation IDs, then rechecks that
   no new operation appeared. During drain, the restricted control API can
   observe, resume or cancel only a captured operation. Each control holds
   a separate lock until its reply, so shutdown and thaw cannot pass it.
   If a job stays paused or unsettled, the coordinator defers and restores
   only admission transitions it owns.
4. A terminal receipt can remain unacknowledged. Each ticket must match the
   authoritative snapshot, catalog and profile. The supervisor checks clean
   process exit, the matching retired registration and the exclusive launch
   lock. The coordinator then opens the index and tickets read-only and
   measures state for the trial. Ambiguous ownership keeps admission closed.

## G7 generation selection

The [inventory verifier](../../src-winui/SimpleFile.Core/PilotInventory.cs)
uses a pinned disposable P-256 public key and signed JSON metadata.
The approved file set contains the child apphost, assembly, dependency and
runtime descriptors and an optional data component. Signatures cover the
install ID, target, sequence, expiry and exact file inventory. The selected
component set contributes to the generation digest. Both source and staged
files are bounded, checked for aliases, hashed and pinned. The staging
directory is published by same-volume rename.

### Review from the staged desktop

The [Settings coordinator](../../tools/SumaFile.PilotSettings/PilotSettingsSession.cs)
ships only in the disposable desktop built with `SumaFilePilotDesktop=true`.
The desktop smoke uses `--copy-pilot --update-settings` and binds
`SUMAFILE_PILOT_UPDATE_ROOT` to a fresh `sf-managed-*/pilot-install`
directly under the test temp directory. The supervisor, publisher key,
registered installation, runtime and selected generation must match.
There is no ordinary Settings command that accepts this test root.

On refresh, Settings copies the bounded selection record and closes the
file before authenticating it and checking membership. The supervisor
varies the delay between publication retries so a periodic refresh can
finish without blocking every attempt. The tests replace the journal
40 times with one and four concurrent readers. Each read must verify the
record. An exclusively held or damaged journal still blocks the update.

Enrollment refuses an existing selection before creating any lock or
membership marker. A [selection writer](../../src-winui/SimpleFile.Core/PilotInstallation.Journal.cs)
tracks the file identity, revision and exact protected bytes under the
installation lock. A same-size edit can fall within one timestamp tick.
The writer checks all three before each replacement attempt, including
retries after a sharing violation. It reopens the new file to confirm the
identity and bytes before the next step. The lock coordinates cooperating
writers. It cannot isolate arbitrary external edits across the final
Windows rename.

[Journal tests](../../tools/SumaFile.PilotTests/ManagedSelectionJournalTests.cs)
remove, damage or replace the record between phases, including a replacement
with identical bytes during rollback. The in-flight coordinator stops and
leaves the changed record alone. Only a fresh recovery can validate an
interrupted rollback and recheck the predecessor. Missing, damaged and
multi-stream records keep normal launch closed.

The tests give the window one of two sources in the parent directory.

- `settings-offer.json` describes a signed generation already staged for
  the test. Settings verifies it before offering consent.
- `settings-feed` contains signed manifest and bundle metadata and objects
  named by digest. The [offline handler](../../tools/SumaFile.PilotSupervisor/PilotOfflineFeed.cs)
  reads only the expected plain files. It opens no socket. Preparation
  holds `preparation.lock` and can continue when the window closes. A new
  window reads the durable selection and a protected `settings-ready.bin`
  report. That report can inform a review but cannot authorize activation.
  The supervisor checks the feed again before closing admission. A hold,
  changed selection, stale review or damaged bytes prevent activation.

Review expires after one minute. Preparation and review leave admission
open. Only approval starts the trial handoff. During drain the window can
resume or cancel only an operation on the recorded participant list. A
reopened window can request recovery of the observed transaction when
the owner is gone. The supervisor rechecks that transaction under the
selection lock. The desktop never kills an owner to get the lock.

The [checkpoint reader](../../src-winui/SimpleFile.Core/UpdateSettingsCheckpoint.cs)
opens the original settings database read-only after checking for sidecars.
It verifies shortcut bindings and the stored command layout before the
desktop can normalize it. A newer layout, damaged toolbar or unexpected
journal defers the trial. Restricted transfer workers keep adaptive copy
tuning out of desktop metadata.

The [workspace reader](../../src-winui/SimpleFile.Core/PilotWorkspaceCheckpoint.cs)
checks both protected files through the same handles used to hash them.
A new profile can have neither file. If a save was torn, the other file
must restore a complete layout. An oversized file or a protected document
with an unknown format blocks the trial even when the other file opens.
Maintenance never rotates or repairs these files. If the bytes change
after the profile is sealed, recovery keeps the changed data and blocks
launch until it can prove a safe selection.

### Stage a signed feed offer

[StageFeedAsync](../../src-winui/SimpleFile.Core/PilotInventory.Feed.cs)
uses the publisher key and committed sequence floor in the protected
installation record. The caller chooses the HTTPS origin and optional
component. The [transport](../../src-winui/SimpleFile.Core/PilotFeedTransport.cs)
does not follow redirects, send credentials or cookies, or accept encoded
or partial responses. The whole operation has a five-minute deadline.

1. Read `/v1/manifest.json` (at most 16 KiB) and its 64-byte
   `/v1/manifest.sig`. Verify the raw bytes, installation, target, sequence,
   expiry, hold and inventory before requesting any content.
2. Record the authenticated sequence, manifest SHA-256 and hold flag in
   the protected selection record before choosing files. A failed download
   or a missing optional component cannot erase that decision. Reject older
   metadata and conflicting offers at the same sequence. A signed hold can
   withdraw that sequence. Only a higher sequence can lift the hold.
3. Stream selected files from `/v1/objects/<sha256>`. Each file has a
   64 MiB limit and the complete inventory has a 128 MiB limit. Verify the
   actual length and hash even if the response has no length header.
4. Recheck the signed offer after downloading. A changed or withdrawn
   offer requires another check. File, bundle and feed paths share the
   [same staging and cleanup code](../../src-winui/SimpleFile.Core/PilotInventory.Preparation.cs).
   Reopen and verify even an already staged generation before offering it.
5. Obtain separate consent. `ActivateFeedAsync` fetches the signed metadata
   again within 30 seconds or the remaining consent lifetime, whichever is
   shorter. Require the approved manifest and recheck the latest decision
   under the writer lock before closing admission. Network waits hold
   neither the launch gate nor the selection lock. A concurrent handoff
   invalidates the old staging request.

The first authenticated offer binds this pilot installation to the feed
policy. The optional `Feed` field is absent from older records. Once present,
older strict readers reject the record. A pending offline approval can no
longer start activation. Observing a decision alone leaves the selected
generation, revision, admission and committed sequence floor unchanged.
An exact retry of a recorded transaction reads its outcome offline.

The [managed tests](../../tools/SumaFile.PilotTests/ManagedFeedTests.cs)
use in-memory HTTP responses, disposable keys and two local trial builds.
The [activation tests](../../tools/SumaFile.PilotTests/ManagedFeedActivationTests.cs)
include concurrent responses, withdrawals after consent and replay across
rollback. The feed has no production endpoint or release trust root.
The regular desktop uses the [Setup updater](UPDATER_RELEASE.md).
Both paths use the same [profile reader](../../src-winui/SimpleFile.Core/UpdateProfileSettings.cs)
for workspace layouts, profiles, shortcuts and command menus. The pilot
reads an already closed database. The regular desktop reads through its
service, compares the settings when saving and binds installation to
the resulting profile digest. Each path keeps its own publisher and
installation checks. A pilot key cannot authorize a production update.
Both paths share the [checkpoint reader](../../src-winui/SimpleFile.Core/TransferStorage.cs)
for unlinked, pinned transfer databases. They compare projected receipts
and saved event prefixes with the [same history reader](../../src-winui/SimpleFile.Core/TransferReplayCheckpoint.cs).
Ordinary Setup verifies the stopped catalog against tickets and archived
jobs, then runs the new service and desktop readers before replacing files.
The managed trial also requires the
coordinator's freeze, compatible selection, complete receipt evidence
and rollback checks.

### Select a verified generation

The [coordinator](../../src-winui/SimpleFile.Core/PilotInstallation.Activation.cs)
persists the selection and lifecycle phase together. The trial child receives
a bounded read-only shadow with the participant identity, compatibility
versions, accepted-set digest, state digest and receipt watermarks.
The parent checks the actual process handle, nonce, generation, image,
shadow, time limit, report and exit. The trial child has no desktop startup,
callbacks, write API or access path supplied to a live database.

Each probe uses a fresh shadow name and binds its result to the activation
transaction. The [recovery tests](../../tools/SumaFile.PilotTests/ManagedProbeRecoveryTests.cs)
interrupt the coordinator with an open shadow during trial, startup and
rollback. Recovery leaves abandoned shadows untouched. The coordinator
rechecks both inventories and consent before switching and again after
capturing retention evidence. A damaged predecessor keeps admission closed.

| Persisted state | Recovery |
| --- | --- |
| Quiescing or Draining | Recheck each owner and restore only the coordinator's freezes, or remain closed. |
| Ready or Trial | Retain the original selection and verify the predecessor against current profile state. |
| Committed | The new files are selected. A separate startup probe must pass before normal admission opens. An interrupted commit rechecks the predecessor. |
| RollingBack | Retry the predecessor probe with a fresh challenge. Preserve the highest committed sequence. |
| Stable, Deferred or RolledBack | Resume access to the selected verified generation. Replaying the same request returns its recorded outcome. |
| Rescue or unreadable selection | Refuse launch. Preserve the latest data and all available generations for diagnosis. |

The [process tests](../../tools/SumaFile.PilotTests/ManagedInstallationTests.cs)
interrupt a real coordinator at six boundaries, test receipt preservation,
change membership and predecessor bytes, and exercise timeout, rollback,
mixed tickets, attached clients and a parked copy. A rollback never restores
old copies of user data.

## G8 local NSIS bridge

With NSIS installed locally, add `-Bridge` to either runner mode. This
builds a [separate test executable](../../tools/SumaFile.PilotTests/NsisBridge.nsi).
It does not invoke the release installer, read HKCU, create shell links,
stop legacy processes or write into an installed SumaFile directory.

```powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot') -MaintenanceOnly -Bridge
```

The [process tests](../../tools/SumaFile.PilotTests/BridgeTests.cs)
run the compiled adapter with a final, unquoted `/D=` path containing a
space. A disposable signature pins the executable through process exit.
The adapter waits for normal exit of matching owners and refuses a timeout
or relaunch. The production installer retains its legacy shutdown behavior.
The supervisor verifies a separate signature covering the exact files and
directories, raw registration, runtime, adapter and target. It rechecks
pinned identities and contents at the switch. A byte-identical copy cannot
replace an approved file. Version 2 of this test statement invalidates old
pending approvals. Committed shortcut and registration records are unchanged.

The test models registration and both shortcuts in the same protected
selection record. They become visible together only after postcommit
readiness. The supervisor checks both shortcut targets, every profile
marker and the selected inventory before returning its digest. Replaying
a successful bridge also requires the same completed transaction. The
[continuity tests](../../tools/SumaFile.PilotTests/BridgeContinuityTests.cs)
follow both shortcuts through another update and a rollback, preserve
newer plugin data and reject damaged files or membership. Interrupted
activation rechecks the old installation before rollback. See the
[remaining VM matrix](MANAGED_BRIDGE_PREFLIGHT.md).

### Historical Setup inputs

With 7-Zip on PATH, add `-BridgePackages` to a run with `-Bridge`. Supply
an absolute path to a UTF-8 text file with exactly three lines. Each line
has a trusted SHA-256, two spaces and the absolute path to a Setup file
on a fixed local drive. Include one each of 0.8.0, 0.8.2 and 0.8.5.
Keep the [input provenance](HISTORICAL_UPGRADES.md#inputs-and-provenance)
with the report. Use separate runs for rebuilds and original packages.

~~~powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot') -MaintenanceOnly -Bridge -BridgePackages C:\Fixtures\setups.sha256 -Delta
~~~

The runner verifies the Setup metadata and pinned bytes, then extracts
each package without executing it. The temporary NSIS System helper stays
outside the installation. The preflight checks both bundled lists and
the five original plugin manifests. A separate fixture signature binds
the inventory, version and Setup hash. Each selected file must match the
signed length and digest before approval and again during activation.
Missing or extra children, unexpected plugins, links and changed sources
block the handoff.

The three disposable handoffs exercise core only, the default three
plugins and all five, respectively. They preserve the original files
and resolve the trial shortcut again after replay. With `-Delta`, the
runner independently recomputes all 32 file sets per predecessor from
the installer lists and records `bridgeSources` in the local evidence.
Without `-BridgePackages`, the same selection tests use small inert
files and no historical package claim is recorded. The six choices in
the candidate comparison include the new optional Intelligent Auto-Tagger.
It cannot be inherited from any of these predecessors.

## G9 whole-file delivery

### Signed feed

[StageFeedWithReportAsync](../../src-winui/SimpleFile.Core/PilotInventory.Feed.cs)
uses the same protected offer and consent checks as full staging. A version
1 manifest always downloads the selected files in full on a cache miss.
Version 2 signs `DirectBases`, a list of one to three distinct lowercase
SHA-256 digests of the exact prior manifest bytes. Signatures and the
local component choice are outside this digest. Sequence gaps are allowed.
An invalid list fails before recording the offer or requesting any object.

The [worker](../../src-winui/SimpleFile.Core/PilotInventory.FeedDelivery.cs)
uses only the selected, verified generation when its manifest is listed.
It copies unchanged bytes from pinned handles into independent files and
requests changed or newly selected objects by hash. An unselected sibling
cannot supply bytes. Omitting a component leaves the old generation intact.
Even a zero-payload update needs the final signed offer check.

A missing, damaged or unlisted base uses full delivery. Corrupt or expired
publisher evidence stops staging. Full delivery can prepare repair files
without changing the selection. Consent and activation still require a
verified predecessor. Failed object checks never authorize a second,
less restrictive download.

The [delivery tests](../../tools/SumaFile.PilotTests/ManagedFeedDeliveryTests.cs)
compare three disposable signed baselines and optional component choices.
The report counts verified payload and metadata response bytes during
successful staging. It excludes HTTP framing and the separate consent-time
refresh. Cache hits count one metadata read and no reused or downloaded
payload. These measurements do not qualify historical release artifacts.

With `-Delta`, the [measurement fixture](../../tools/SumaFile.PilotTests/ManagedFeedMeasurements.cs)
records `feed-measurements.json` beside `pilot.trx`. Each comparison uses
the same signed target twice, first with its selected baseline and then
with both that baseline and the staged cache moved aside. The evidence
runner requires all six combinations of baseline and component choice.
It checks that the reduction in downloaded bytes equals the verified
bytes reused. The samples also appear in `pilot-evidence.json` under
`directFeed`.

### Local staging

`PilotInventory.StageIncremental` accepts a signed target and either a
directory of changed files or the full payload. Only verified files from
the selected predecessor with the same path, component, length and SHA-256
can supply unchanged content. The worker copies bounded bytes from pinned
handles into independent files, rechecks the result and publishes the
complete generation via the existing staging path.

Local staging and package creation also enforce a version 2 target's
signed baseline list. Version 1 local fixtures retain their existing
incremental mode. The package builder accepts a version 2 release as a
later update's baseline.

If the predecessor is missing or damaged, the worker requires a complete
verified fallback. A corrupt changed payload fails staging. A full fallback
can prepare a target but cannot authorize activation without a verified
rollback path. The bridge tests exercise this delivery mode with both
compiled trial versions. [Inventory tests](../../src-winui/SimpleFile.Tests/LocalCopyInventoryTests.cs)
cover optional data selection, repeat staging, missing or altered inputs,
and independent files.

## G10 binary delta pilot

Use `-Delta` to build the [offline Rust worker](../../tools/SumaFile.PilotDelta/src/main.rs)
and include signed compressed packages. No worker ships in an installer.
The local package builder uses the existing locked Zstandard dependency
with a raw prefix and the built-in .NET Brotli codec for whole replacements.
Use the [distribution measurements](#distribution-file-measurements) for
separate comparisons on verified distribution binaries.

* The [fixture packager](../../tools/SumaFile.PilotTests/DeltaPackageBuilder.cs)
  accepts up to three distinct earlier signed inputs. Each representation
  targets one final signed inventory directly. Unchanged files are omitted
  and newly selected files travel whole. Removed files are absent from the
  new generation. No operation can delete a file from an old generation.
* The original bundle policy considers files of 128 KiB through 8 MiB. A patch
  must save at least 20% including entry metadata and reconstruct the exact
  target. The planner prefers simpler packages when total savings fall below
  5%. These thresholds remain provisional. Use ordinary staging outside
  the bundle limits.
* The signed index contains the representation, base and target references,
  content hashes and lengths. A body concatenates the ordered entries.
  [The assembler](../../src-winui/SimpleFile.Core/PilotInventory.Bundles.cs)
  checks the index signature, package digest, individual entries, actual
  base bytes, decoded output, selected file set and published directory.
  No path from the compressed data is interpreted as a filename.
* One worker accepts one bounded request on redirected pipes. Input,
  output and window limits are each 8 MiB. The job has a 128 MiB commit
  limit, below-normal process priority and a ten-second deadline. Each
  decoder accepts exactly one frame. A single staging lane in the
  coordinator yields between 64 KiB writes during observed transfer work.
  The worker receives only the bounded basis and compressed entry.
  The caller handles file and feed access. Pacing is local to this process.
* Invalid trust stops the transaction. A damaged or unsupported payload
  can try the signed whole replacement and then the signed full payload.
  There is at most one attempt per representation. Cancellation and
  uncertain worker exit stop publication. An already staged selection
  still requires complete verification.

### Large components in the signed pilot

Bundle format `sumafile/pilot-bundles/v2` enables a separate opt-in for
large components. The [packager](../../tools/SumaFile.PilotTests/DeltaBlocks.cs)
can select `zstd-blocks-v1` when both the signed base and target are
larger than 8 MiB and at most 32 MiB. The first format keeps its original
limits. The version of the signed offer is independent of the bundle format.

[The decoder](../../src-winui/SimpleFile.Core/PilotPatchSegments.cs)
derives the ranges from the target size. A four-byte little-endian
length precedes each encoded 1 MiB range, including a shorter last range.
The decoder checks all lengths and rejects trailing bytes before calling
a worker. A range with at least 128 KiB on both sides uses the matching
base range as a dictionary. Remaining short or newly added ranges use
complete Brotli replacements. The parent hashes the entire base, including
any suffix removed by the update, and checks the reconstructed target.
It allows 30 seconds across the file and checks cancellation between
ranges. Each worker still handles one bounded frame.

Both formats allow at most five entries, 40 MiB total decoded output and
40 MiB plus 320 KiB encoded. These are trial packages. Reconstructing
individual files in a distribution measurement does not qualify an
entire release for delivery through this path.

### Signed bundles on the pilot feed

Call `StageBundleFeedAsync` to opt into the [bundle route](../../src-winui/SimpleFile.Core/PilotInventory.FeedBundles.cs).
The normal feed continues to serve individual files. A verified cache hit
needs only the current signed offer. Otherwise the client requests
`/v1/bundles/<selection digest>.json` and its `.sig` from the pinned
origin. The digest binds the signed inventory and optional component
choice. The index has a 64 KiB limit. Only the selected representation
travels over `/v1/objects/<sha256>`. No package supplies a URL or output path.

Only a listed, intact version 2 baseline relationship permits reuse.
A version 1 offer, damaged predecessor or unlisted base requires the
signed full representation. An unchanged file set needs no body.
The planner includes both offer reads and the index in the cost estimate.
One lane holds at most one compressed body under the
[bundle limits](#large-components-in-the-signed-pilot).
Local and feed delivery share the planner, decoder
and private staging checks. Each retry starts with a fresh directory.

Missing or damaged bodies allow the next authenticated representation.
Invalid metadata, unexpected redirects, authorization errors and cancellation
stop the attempt. The coordinator refreshes the offer before publication,
checks the selection under its lock and reopens the generation for verification.
Activation still requires a usable predecessor, separate consent and a fresh
offer. These tests use in-memory responses and disposable signing keys.

The [comparison](../../tools/SumaFile.PilotTests/ManagedDeltaFeedTests.cs)
checks the same target against ordinary whole-file and full delivery. It
compares final file names, lengths, hashes and bytes. `bundleFeed` in
`pilot-evidence.json` retains four rows from `bundle-feed-1.json` through
`bundle-feed-4.json`. Baseline 1 is outside the window. Baselines 2–4
use direct deltas. Each total counts response body bytes including signed
metadata. The cache read and consent refresh are separate operations.
Failed representation bytes count toward actual transfer even on fallback.

## G11 local candidate check

Run from an unelevated PowerShell 7 window in this checkout. The command
requires a local NSIS compiler, Cargo cache and .NET package cache.

```powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot') -DesktopSmoke -Bridge -Delta
```

The runner records `pilot.trx` and `pilot-evidence.json` under a unique
`results-stage-*` directory. It compares the local revision, changed
source hashes and staged binaries before and after the tests. A changed
input invalidates that comparison. The [scenario requirements](../../scripts/lib/pilot-scenarios.ps1)
check distinct passing test rows by name and requested mode. Missing,
duplicate or skipped required cases invalidate the report. Both maintenance
and full runs require the `CheckedSetup` group. It covers the ordinary offer,
voluntary shutdown, read-only settings, desktop challenge and refusal to
reuse a checkpoint after user writes. Full runs require
the [publication and recovery cases](ENGINE_PILOT.md#process-interruption-coverage)
even when the maintenance-only checks pass. Skipped optional
checks are counted from the individual results. The report also checks
the signed target identities, representation costs, copy and worker metrics,
and recomputes the combined-load summaries when `-Soak` is selected.

| Journey | What the local fixtures exercise | Additional release evidence |
| --- | --- | --- |
| [J1](../../tools/SumaFile.PilotTests/ManagedSettingsDesktopTests.cs) | Lose the staged Settings process during signed preparation, complete an independent copy, reject stale conflict consent, reopen and approve. Verify one receipt and Undo. | Repeat through an installed UI with a release feed. |
| [J2](../../tools/SumaFile.PilotTests/ManagedJourneyTests.cs) | Defer unfinished work, preserve unread receipts, [workspace copies](../../tools/SumaFile.PilotTests/ManagedWorkspaceJourneyTests.cs) and Undo across failed trial. Refuse rollback after a simulated catalog upgrade. Check command settings without writing through a live WAL. [Reissue the baseline](../../tools/SumaFile.PilotTests/ManagedReturnJourneyTests.cs) at a higher signed sequence after new writes. Keep the latest settings and Redo history, reject incompatible readers and stale releases. | Repeat with actual versions of the application and supported migrations. |
| [J3](../../tools/SumaFile.PilotTests/ManagedSharedJourneyTests.cs) | Model an unconfirmed publication locally, lose the worker and block a rival service, overlapping write and maintenance. | Use two installed owners, an authorized remote provider and actual removal. |
| [J4](../../tools/SumaFile.PilotTests/ManagedDesktopJourneyTests.cs) | Recover pinned tabs and a paused transfer beyond recent history, refuse commands during maintenance and safe mode, and reject a stale Undo. Check [remaps and plugin pins](../../tools/SumaFile.PilotTests/ManagedCommandJourneyTests.cs) with a simulated plugin. | Check live remote context, real plugins and all installed UI entry points. |
| [J5](../../tools/SumaFile.PilotTests/ManagedDeltaJourneyTests.cs) | Damage a required or optional file, require independent predecessor repair, exit the worker at six durable activation phases and recover through Settings. | Repeat with release generations and isolated power interruption. |
| [J6](../../tools/SumaFile.PilotTests/ManagedBridgeJourneyTests.cs) | Run both legacy bridge fixtures with a live copy, contention, failed trial, manual repair, upgrade and absent root. Requires `-Bridge`. | Run installed migration, repair and uninstall in disposable Windows snapshots. |

Two test-key corpora exercise a rebuilt apphost and a small change in
generated data. Each compares the same signed target in full, whole-file
and hybrid form, first idle and then alongside a local engine copy. The
report separates body and metadata byte counts, elapsed time, test-host
CPU and lifetime peak working set, successful worker measurements, staging
bytes and observed throttling. Values are local samples. They do not
establish real network cost, cold-cache speed, p95 interference or release
eligibility. Use the [candidate checklist](UPDATE_CANDIDATE_CHECKLIST.md)
before making any release decision.

## G12 installation ownership

Use unelevated PowerShell on fixed NTFS, the installed WiX 3.14.1 or later
3.x toolset, NSIS and offline build caches. Leave room for the test copies.

~~~powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot') -DesktopSmoke -Bridge -Delta -Msi -Soak
~~~

**Portable.** The [portable fixture](../../src-winui/SimpleFile.Core/PilotPortable.cs)
requires explicit opt-in and creates a fresh `pilot-install` child. It leaves
an existing child and neighboring files untouched. The signed marker binds
the root, parent, marker file and current account. The protected selection
holds the marker digest. A missing marker, unexpected root entry, redirected
path, installer overlap or second writer blocks the switch. All profiles
participate in the usual drain, trial, rollback and receipt replay.

Enrollment alone creates `selection.lock` and `launch.lock`. The portable
owner requires both empty files. A missing lock blocks recovery. Drain
control checks ownership before creating its optional lock. A portable
feed transfer must still own the marker and locks at publication.

If the path disappears, leave it absent. Reconnect the original volume at
the original path and verify ownership again before recovery. Preserve a
moved or copied tree for inspection. Use a fresh manual ZIP in a separate
folder if identity remains uncertain. The [ownership tests](../../tools/SumaFile.PilotTests/PortableOwnershipTests.cs)
substitute an unrelated folder, a copy and a reparented tree after
interrupting activation. They check that these trees stay unchanged and
that recovery works after the original folder returns. They also exchange
profile and membership identities between two local owners. Physical
disconnection, drive letter changes, live plugins, real shared-profile
installations and other file systems need separate tests.

**MSI.** The [builder](../../scripts/build-pilot-msi.ps1) uses the WiX
LifecycleSmoke identity, two synthetic versions and inert feature payloads.
Both databases carry a blocking launch condition. The
[reader](../../src-winui/SimpleFile.Core/PilotMsiDatabase.cs) opens them
read-only and checks owner registry rows, feature mapping, version policy,
migration and downgrade rules. The [lifecycle checks](../../src-winui/SimpleFile.Core/PilotMsiDatabase.Lifecycle.cs)
compare component GUIDs and key paths, shortcuts, registry ownership and
the linked cleanup actions. Uninstall targets must use the remembered
installation directory only during ordinary removal. Repair and major
upgrades must keep the inert defaults. The [handoff](../../src-winui/SimpleFile.Core/PilotMsiUpdate.cs)
verifies the signed whole-package offer, length, hash and package identities.
It rechecks consent, ownership, features, policy and writers after transfer.
The transport, installer outcome and registration source are simulated.
No installation, repair, registry write, NSIS substitution or MSI patch runs.

Keep `msi-handoff.pending` and the staged package after an uncertain result.
Reconcile the protected claim with the registered product, version, location
and features. The claim binds its own file identity, the original directory
and parent, the component map and the old and offered sequence floors.
Replacing the directory or copying the claim requires review even if the
path and bytes match. [Fixture tests](../../tools/SumaFile.PilotTests/MsiLifecycleTests.cs)
exercise all 64 combinations of six optional features through a simulated
restart. Codes 1641 and 3010 require a restart check. Treat 1602 as
cancellation, 1618 as busy and 1625 as policy denial. A missing, damaged
or mismatched claim requires review. A zero exit code alone cannot confirm
success. The one-shot fixture retains the claim even on success. Start a
fresh fixture for another exercise. The shipped MSI has `ARPNOREPAIR=1`.
Real maintenance, upgrade and removal must pass the
[installation matrix](UPDATE_CANDIDATE_CHECKLIST.md) before enabling a
production action.

### Windows Installer and portable release checks

Build all three unsigned local packages from the same checkout. Run in a
standard user session on a fixed NTFS volume with WiX 3.14.1 and NSIS.
Close the SumaFile desktop. Keep the test path short enough for Windows
Installer and allow space for two embedded packages and a full installation.

~~~powershell
npm run smoke:winui-msi-lifecycle -- -InstallerOnly -FeatureProfile Matrix -KeepEvidence
npm run smoke:winui-portable-relocation -- -WorkRoot $env:TEMP
npm run check:packages -- -TestCommands
~~~

The [MSI lifecycle script](../../scripts/smoke-winui-msi-lifecycle.ps1)
executes Windows Installer. It creates two per-user products with the test
UpgradeCode, a dedicated shortcut and registry key, and new component GUIDs
shared only by this pair. Both use the current payload. The second package
increments the third MSI version field. Only the first install sets the
custom directory and optional features. The upgrade must discover both.

| Profile | Plugins |
| --- | --- |
| Default | Leave the MSI defaults untouched. Expect 7-Zip, Remote and Git. |
| Minimal | Install just the required feature and catalogs. |
| All | Select all six plugins. |
| Custom | Select 7-Zip, Text Inspector and File Mix. Preserve an unrelated file on uninstall. |

The matrix runs these profiles sequentially. It checks registration, the
remembered directory, feature states, catalog hashes, selected plugin bytes
and user plugin state. Repair must restore deliberately missing files both
before and after upgrade. A downgrade must fail for the recorded newer
product. Each uninstall must clear its registration and shortcut before
the next case. The default case also reinstalls the second package.
Installer-only mode checks the [Setup folder decision](../../scripts/tests/msi-path-probe.nsi)
against the default case's real MSI registration without running Setup.
It must reject the same folder, a parent and a child, and accept a fresh sibling.

The ordinary lifecycle command also opens the installed window and requires
a clean account. Installer-only mode skips the window and can coexist with
a recognized, separate NSIS installation. It compares that installation's
files and registry values before and after the run. Other per-user installs
block the test. If ownership changes, preserve the logged test directory
and inspect the product registration before attempting removal. The
[release checklist](UPDATE_CANDIDATE_CHECKLIST.md) still requires a separate
historical upgrade in a disposable Windows environment.

The [portable test](../../scripts/smoke-winui-portable-relocation.ps1)
requires PowerShell 7.2 or later. It compares the extracted ZIP against the
clean payload, runs service and plugin operations, moves the folder to a
path containing spaces and non-ASCII characters, then repeats the checks.
Package verification separately exercises the launcher and missing-service
recovery. Neither test enrolls the ZIP for managed updates.

## G13 hardening and recovery

- [Publisher rotation](../../src-winui/SimpleFile.Core/PilotInstallation.Publisher.cs)
  requires both the current and incoming publishers to sign a bounded,
  expiring change for the exact protected selection. The incoming publisher
  separately signs the unchanged active, rollback and selected worker
  manifests. The installer verifies both sets of attestations before
  publishing one protected record. New signatures leave generation digests
  and the sequence floor intact. Outstanding consent and deletion authority
  expire. A previously observed feed sequence stays blocked until a higher
  signed offer arrives. The portable marker retains its original verifier
  solely for that marker. The pilot remembers up to eight retired publisher
  identities and refuses reuse. Missing keys, expired installed inventories
  or exhausted history need separate repair. This is an offline test-key
  protocol. It does not rotate production keys or implement TUF.
- `-Soak` requires `-Delta`. It exercises 8,192 deterministic frame mutations
  and clean retries. A second optimized build of the same worker is staged
  separately. The [refresh check](../../src-winui/SimpleFile.Core/PilotWorkerRefresh.cs)
  authorizes one signed change after a cross-build decode probe. The next
  decode reads the protected selection. A damaged selection or incompatible
  bootstrap requires repair. After a lost reply, `ConfirmWorkerRefresh`
  verifies the exact ticket against the reopened selection. Preserve both
  images and the selection on any ambiguity.
  Never overwrite the running launcher or silently downgrade.
- `loadImpact` in the pilot report pairs each copy with the copy-only
  control in its round. [The comparison](../../scripts/summarize-update-load.mjs)
  reports the median change in admission time, host and worker CPU, and
  missing worker memory samples. Review both the complete series and the
  subset where the updater observed an unfinished copy. Fewer than three
  overlapping pairs leave that comparison null. The shared transfer rule
  flags 5% median throughput loss. A severe result requires at least 15%
  median loss and at least 15% loss in three quarters of the pairs.
- `combined-load.json` defaults to 20 rounds each of an 8 MiB copy alone and
  alongside full, whole-file and hybrid staging in rotated order. Each copy
  needs a published receipt and matching output hash. The nearest-rank p95
  covers second-client admission, copy completion and staging. Overlap counts
  indicate observed pacing. Memory and handle samples cover the test host,
  with separate measurements for the delta child. Use `-SoakRounds 120` with
  `-Delta -Soak` for 480 observations. Values from 20 through 120 must be
  multiples of four to balance the starting positions. After timing each
  copy, the test checks the operation, both names, both receipt revisions
  and both content hashes against the original generated data. It removes
  only that verified pair by handle. On a mismatch the test stops before
  removing either file. Staged generations and receipts remain available.
  Allow 8 MiB per round plus 528 MiB for a live pair and headroom in
  addition to build and other fixture space. The evidence
  reader checks the requested round count, order, byte totals and percentiles.
  Compare separate runs with the same inputs and flags. UI responsiveness, physical
  drives, metered downloads and release budgets remain unqualified.
- [Retention](../../src-winui/SimpleFile.Core/PilotInstallation.Retention.cs)
  requires two consecutive healthy switches and runs only before relaunch.
  It verifies both retained generations and permits one exact older selection.
  A reader, unexpected entry, changed file identity or stale evidence prevents
  collection. The coordinator reopens and pins the record with deletion
  authority consumed before removing any held file.
  Preserve leftovers after interruption for review. Never recursively remove
  a generation or restore an older user profile.
- The trust probe below exercises expired metadata, signer rotation, withdrawal
  and interrupted promotion. Keep the last coherent install until authorization
  is available. Never lower the sequence floor or reuse withdrawn content.

Keep cross-version checkpoint migration, unsupported file systems and
automatic restart disabled until their independent recovery checks pass.

### Local recovery drills

Use a new work root for each run and retain the TRX and evidence JSON.
Use `-MaintenanceOnly -Bridge -Delta -Msi -Soak` for a focused run or
the [desktop command](#g12-installation-ownership) for combined coverage.
All keys, claims and profiles in these drills are disposable.

| Interruption | Required observation |
| --- | --- |
| [Signer change](../../tools/SumaFile.PilotTests/PublisherRotationTests.cs) | Reopen before retrying the exact ticket. Before the save the old key remains active. After the save, verify the new key, worker and rollback without another revision. Reject the retired signer. |
| [Hold, expiry or rescue](../../tools/SumaFile.PilotTests/PublisherRecoveryTests.cs) | Reject expired approvals and in-flight old offers. Keep the hold across rotation. Do not use rotation to reopen a rescue selection. Preserve the latest user state for diagnosis. |
| [Worker probe](../../tools/SumaFile.PilotTests/WorkerRefreshTests.cs) | Reject replaced journals and changed membership. After losing the reply, distinguish an intact unselected worker from an exact confirmed selection. Never infer success from the image alone. |
| [Retirement](../../tools/SumaFile.PilotTests/RetentionTests.cs) | Interrupt after consuming permission, during removal and after the last file. Reopen and verify that retry leaves all remaining files and both retained generations intact. |

## Offline release feasibility checks

The [TUF probe](../../scripts/probe-updater-trust.mjs) uses a separately
installed `tuf-js` 4.1.0 package (MIT, Node ^20.17.0 or >=22.9.0). The
local evaluation used Node 26.15.1 on Windows x64 and npm's bundled copy.
Other npm installations may omit this package or supply a different version.
The probe checks the version explicitly and has no install step. Run it
in a fresh shell with a disposable local temporary directory.

```powershell
$npmRoot = Split-Path (Get-Command npm.cmd).Source -Parent
$env:SUMAFILE_TUF_CLIENT = Join-Path $npmRoot 'node_modules\npm\node_modules\tuf-js'
node --test scripts/probe-updater-trust.mjs scripts/tests/updater-inventories.test.mjs
```

An in-memory transport supplies one rotation from a pinned fixture root,
signed metadata and a tiny target. The probe exercises old and new root
authorization, separated signing roles, path delegation, expiry, a cached
rollback floor across restart, bounded timestamp input and exact target
length and hash. Keys are disposable. This is an independent client
evaluation. No Node dependency or TUF trust root ships in the app. A native
runtime choice, release key custody, feed policy, cache durability and
integration with the selected inventory still need qualification.

To compare two quiet, separately extracted trees after verifying their
provenance, run the following with their directory paths.

```powershell
node scripts/measure-updater-inventories.mjs $baselineDirectory $candidateDirectory
```

For G9, extract each verified prior release and the candidate into four
separate local folders. Record the release versions, artifact hashes and
selected components alongside the report. Use the same candidate selection
for all three comparisons. With preselected trees, repeat for each supported
component selection.

```powershell
node scripts/measure-updater-inventories.mjs --direct $oldest $middle $newest $candidateDirectory
```

The format 2 report contains one candidate inventory. Each `direct` row
uses only its own baseline in argument order. Its `wholeFile` bytes plus
`identical` bytes must equal the candidate's `full` bytes. No intermediate
update is assumed. Duplicate baseline inventories, overlapping folders or
detected changes during the scan invalidate the entire comparison.
The two-folder command retains the format 1 report.

### Installer component comparisons

For installers, use four complete, independently verified extracts. Point
each argument at the application directory containing `SumaFile.exe` and
both plugin lists. For an administrative MSI image, descend into the
application directory first. Keep portable ZIPs on the `--direct` path.

```powershell
node scripts/measure-updater-inventories.mjs --selections $oldest $middle $newest $candidateDirectory
```

Format 3 retains the complete inventories and adds `selections`. The six
current plugin choices give 64 candidate selections, each compared directly
with three baselines in argument order. Each baseline keeps the requested
plugins that it actually offered. A newly available plugin contributes
added files. The scanner checks both `bundled.json` lists against plugin
manifest hashes and requires all pinned candidate plugins. Verify the
whole payload separately to detect other missing binaries.

Only plugin directories vary. Host files, marketplace packages and both
lists stay in every selection. Record the selected IDs and inventory
digests with each comparison. These projections model file contents.
Check actual feature state, upgrades and removal in the
[installed lifecycle tests](UPDATE_CANDIDATE_CHECKLIST.md#disposable-windows-installations).

### Interpreting inventory measurements

The [comparison](../../scripts/measure-updater-inventories.mjs) records
per-file lengths and SHA-256, raw full fallback bytes, changed and added
bytes, and unchanged bytes at the same exact path. It reports the time,
CPU and process peak RSS of the scan. It never writes to the input trees or
authorizes reuse. It does not authenticate packages, measure compressed
downloads or benchmark a delta codec. A missing or unreadable base fails
the comparison. For a runner smoke check use `trial-baseline` and
`trial-source` in the same stage. Keep those measurements separate from
signed Release comparisons.

### Distribution file measurements

Start from a trusted local pilot stage built with `-Delta`. Run the
[comparison](../../scripts/measure-updater-deltas.ps1) in unelevated
PowerShell 7 on Windows. Supply four independently verified extractions
on fixed NTFS and an existing scratch folder outside all inputs. Use the
same distribution format throughout a run. The pilot stage must be
separate from every distribution. Only the trusted pilot worker runs.

```powershell
$comparison = @{
    Stage = $pilotStage
    WorkRoot = $scratch
    Baselines = @($oldest, $middle, $newest)
    Candidate = $candidateDirectory
}
& .\scripts\measure-updater-deltas.ps1 @comparison
```

The runner uses local NuGet packages and accepts `-OfflinePackages` for a
different cache. Keep `inventories.json`, `measure.trx`, `rescan.json`
and `measurements.json` together. The last file appears only after a
successful test and a matching second scan. Each predecessor must exercise
at least one patch. Missing workers, decode errors and changed inputs
invalidate the run. No installer or application from the inputs runs.

For files within the measurement budget, the test verifies each Brotli
replacement and decodes every eligible Zstandard patch, including patches
rejected on cost. Each entry cost includes its body and serialized pilot
metadata. Empty files and files above 8 MiB use raw bytes. `wholeCost`
counts changed and added replacements. `selectedCost` applies the 20%
per-file threshold. To model a plugin selection, sum the rows owned by
the host and selected features in the [compiled file map](HISTORICAL_UPGRADES.md#inspect-compiled-msi-features).
Check the selected paths and raw bytes against the direct inventories.

Repeat with `-Segmented` in a separate output directory to measure the
[large-component policy](#large-components-in-the-signed-pilot).
In this mode only empty files and files above 32 MiB use raw bytes.
Each measured patch includes the length prefixes, cumulative decoder CPU,
maximum worker peak working set and count of decoder invocations. The
reader derives the expected count from both file lengths. Compare each
mode to its own whole-file cost, since the compression limit changes.

These totals omit bundle and feed overhead. They do not establish signed
download size or authorize a delta. The five-entry bundle limit and 5%
whole-package savings policy remain in force for the signed pilot.

Use the [report reader](../../scripts/summarize-updater-measurements.mjs)
to recompute the costs and verify the two inventory scans. For the
installed layout, optionally supply the independent selection report
and compiled MSI maps in the same oldest-to-candidate order. The reader
checks file ownership and costs for every supported plugin combination.

```powershell
node scripts/summarize-updater-measurements.mjs $measurementDirectory
node scripts/summarize-updater-measurements.mjs $measurementDirectory `
    --selections $selectionReport $oldestMap $middleMap $newestMap $candidateMap
```

Keep the inputs together. The reader compares recorded measurements,
without executing or reopening any distribution binaries. A successful
summary still carries `releaseQualified: false`.

### Reconstruct the extracted distributions

Add `-Reconstruct` to the same command to write and restore seven separate
deliveries. The first delivers the full candidate. Each of the three
predecessors then gets a whole-file delivery and a delivery with the
selected patches. Use `-Segmented -Reconstruct` to include large components.
Allow space for seven full copies, the encoded bodies and the test build.
The preflight checks available space before writing the bodies.

The test signs a local index with a fresh, disposable P-256 key. Restore
reads the serialized index, the bodies and the applicable baseline.
Each output goes to a new tree under the measurement folder. The decoder
has no candidate files to copy from. No installed files change.

Before publishing `measurements.json`, the
[independent reader](../../scripts/check-updater-reconstruction.mjs)
checks the signature, inventory binding, codec and base choices, serialized
entry costs, body hashes, worker counts and all seven file trees. To repeat
the check while the trees are present, run
`node scripts/check-updater-reconstruction.mjs $measurementDirectory`.
Retain the scans, signed index, signature, public key, bodies, test
results, `reconstruction.json` and `verified-reconstruction.json`.
After review, the seven generated `tree-0` through `tree-6` directories
may be retired. Repeating the tree comparison then requires a fresh run.

For each delivery, `totalBytes` includes its body plus the shared inventory,
index and signature once. Feed metadata, network framing and key distribution
are outside this count. These numbers describe this rehearsal format.
The local key authenticates no publisher and the production updater cannot
activate these files. The signed pilot still enforces its own size and
file-count limits. Use separate measurements for each distribution type.

## Limits before release

The two trial versions are standalone probe builds. The health snapshot
uses a fixed compatible workspace/layout schema and measured queue data.
It does not validate a real WinUI migration or start a new release. The
pilot requires fresh metadata even for its incumbent. These local signatures
do not establish release publisher identity, TUF delegation, rotation or
Authenticode trust. Real plugin owners, legacy apps sharing profiles, network
storage, power-loss behavior, historical release upgrades, codec measurements
and production installer transitions remain separate qualification tasks.
See [G8 bridge preflight](MANAGED_BRIDGE_PREFLIGHT.md).
