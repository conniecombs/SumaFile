# Historical installer upgrades in Windows Sandbox

Use this [64-bit PowerShell 7.2+ runner](../../scripts/test-historical-upgrade.ps1)
on a local Windows x64 machine. Preparation and verification only read the
packages. Each installer runs inside a new, offline Windows Sandbox. Keep
the host installation and the normal user profile out of the test.

## Inputs and provenance

Test 0.8.0 and 0.8.5 directly to 0.8.6. Use one pair of the same format per
run. Record the source revision or release, file sizes, trusted SHA-256
digests, Windows build and tools alongside the run. A checksum computed
from an unverified download cannot establish its origin.

- **Rebuilt** is the default. Use it whenever either file is a source
  rebuild. A successful rehearsal leaves the published-package row open.
- **Published** is an operator-supplied label. Use it only for original
  packages after verifying provenance, signatures and release checksums.
  The runner checks identities and bytes. It cannot certify a publisher.

To reproduce the source rehearsal, export each revision into its own
empty local scratch directory with `git archive` and extract it there.
Use the following local history.

| Version | Source |
| --- | --- |
| 0.8.0 | `67258eb6952835a05d06a7dab4300c774bc4fed9` |
| 0.8.5 | `v0.8.5` at `95d9842566813539c6f9f607a8bd455fdcd8058c` |
| 0.8.6 | `2de456ea22d28d9271d520b5f3254c2781ae4f57` |

Use a short workspace path. Build offline with installed NSIS and WiX,
a populated Cargo cache, `CARGO_NET_OFFLINE=true`, `CARGO_TARGET_DIR` set
to each export's own `target`, local NuGet sources only, auditing disabled
for the disconnected restore and no signing keys. The older revisions
build plugins from the source tree. For 0.8.6, put both digest-named
archives in `target\plugin-archives` and [verify the pins offline](README.md#verify-plugin-archives-offline)
first. Keep network access disabled during the build. Stop on missing
dependencies. Run the following in each exported tree.

```powershell
cargo metadata --locked --offline --format-version 1 --filter-platform x86_64-pc-windows-msvc > $null
if ($LASTEXITCODE) { throw 'Incomplete local Cargo inputs' }
& .\scripts\build-winui-release.ps1 -SkipChecks -SkipSmoke -RequireInstaller
Get-FileHash .\dist\winui\SumaFile_* -Algorithm SHA256
```

Record fresh hashes for every build. Product and component GUIDs can
change on rebuild. The skipped checks still apply to release candidates.

## Inspect compiled MSI features

An administrative image contains optional files even when the default
installation omits them. The package verifier and the historical preparation
script also check the compiled MSI tables. To inspect one trusted package
without installing or extracting it, run this in PowerShell 7 on Windows.

```powershell
$map = & .\scripts\check-msi-features.ps1 -MsiPath $path -Sha256 $trustedDigest -Version '0.8.6'
$map.FileCounts
$map | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $report -NoClobber
```

The read-only check verifies product identity, upgrade bounds, migration
flags, directory layout, feature defaults and each file's component owner.
Preparation records the file count and SHA-256 digest of the sorted
relative paths for the administrative image and each selection in the
pinned plan. Each selection includes `MainFeature` and only the optional
features chosen for that case. Registered feature states, repair and
removal still require guest tests.

## Prepare and run

Use the current repository for these commands. Supply an existing local
fixed-drive folder and absolute package paths. Keep the preparation
record outside both mapped directories.

```powershell
$runner = '.\scripts\test-historical-upgrade.ps1'
$params = @{
    WorkRoot = $scratch
    PreviousInstaller = $oldPath
    PreviousSha256 = $oldDigest
    CandidateInstaller = $newPath
    CandidateSha256 = $newDigest
    Source = 'Rebuilt'
}
$run = & $runner @params
$run | ConvertTo-Json | Set-Content -LiteralPath "$($run.CheckRun)\prepared.json"
$check = @{ CheckRun = $run.CheckRun; PlanSha256 = $run.PlanSha256 }
& $runner @check -VerifyInputsOnly
Get-ChildItem -LiteralPath $run.CheckRun -Filter '*.wsb'
```

Preparation copies the current PowerShell 7 runtime and the required built-in
modules to `inputs\pwsh`. Reserve about 250 MiB of extra space per installer
pair. The guest starts that copy directly from the existing read-only mapping.
It needs no PowerShell installation or download. The plan binds the runtime
file names and contents to a SHA-256 digest. Regenerate any older plans.

`Prepared` means the inputs are ready. Preflight requires empty output
folders for every case in the pair. Both preflight and result verification
require the original host and matching guest helpers in the current checkout.
Run preflight again after storing or moving files. A changed path, digest,
script or Sandbox configuration requires a fresh run. Save work on volatile
storage before restarting Windows. Regenerate missing packages and plans.

1. Confirm Windows Sandbox is available. If the feature requires a restart
   or client download, leave the run blocked until the environment is ready.
2. Open one generated `.wsb` at a time. It maps just `inputs` read-only
   and `results\<case>` writable. Networking, clipboard, printer, camera,
   microphone and virtual GPU are disabled. The guest checks its identity,
   network state, inputs and existing installations before proceeding.
3. Wait for `results\<case>\result.json`, then close and discard the guest.
   If there is no result within ten minutes, capture any error, discard the
   guest and investigate. Never run the guest script or installer directly
   on the host. Use a new run after a failure.
4. After every case for that pair, run `& $runner @check`. Retain the plan,
   digests, transcripts, per-case JSON and MSI logs. Review failures and
   redact paths before sharing. Treat incomplete output as blocked.

| Package | Cases per predecessor | Checks |
| --- | --- | --- |
| Setup | Default and custom paths, each with registry selection and explicit `/D=` | Version, installer owner, shortcuts, core files, bundled manifests, optional plugin exclusion, user plugin data, approvals and roaming settings. Verify removal and surviving settings. |
| MSI | Default path and selection, custom path with a mixed selection | Product and upgrade codes, administrative images, install, missing-file repair, upgrade with no path or feature overrides, downgrade refusal, removal and seven installer logs. Check the sixth feature stays absent. |

The four pairs produce twelve independent cases. These tests exercise
silent installer commands. Explicit `/D=` covers the argument passed to
Setup. The signed in-app handoff, running desktop, shared-profile writers,
collisions, rollback and full [release checklist](UPDATE_CANDIDATE_CHECKLIST.md)
still require separate evidence.

For each returned case, the host checks the reported guest installation
path and the preserved plugin files, approvals and data. MSI receipts also
require the seeded log digest and four payload checks. After installation,
repair, upgrade and downgrade refusal the guest compares every installed
product file with the corresponding administrative image. It excludes
only the separately checked user seed. Extra files, missing dependencies,
linked entries and altered bytes fail the check. The host verifies each
file count and path digest against the selected features. The desktop
hash and aggregate content hash must both change on upgrade and remain
unchanged across repair and downgrade refusal.

Setup receipts must identify the registry
owner, include the roaming settings digest and record the application,
service and uninstaller digests before and after upgrade. The application
digest must change. These checks never open guest paths on the host.

## Check the complete matrix

Collect the four preparation records in `$runs`, one Setup and one MSI
pair for each previous version. Save the matrix outside the guest mappings
and retain its SHA-256 with the operator's build record. Use the same host
and checkout for both checks.

```powershell
$matrix = Join-Path $scratch 'matrix.json'
$runs | Select-Object CheckRun, PlanSha256 | ConvertTo-Json |
    Out-File -LiteralPath $matrix -NoClobber -Encoding utf8
$pin = (Get-FileHash -LiteralPath $matrix -Algorithm SHA256).Hash
$check = @{ Matrix = $matrix; MatrixSha256 = $pin }
& .\scripts\test-historical-matrix.ps1 @check -VerifyInputsOnly
```

The preflight returns twelve `Prepared` configurations only when all
output folders are empty. It checks the current guest helpers and rejects
duplicate pairs, mixed rebuilt and published inputs, or two different
candidates of the same installer format. It never starts Sandbox.
An installed launcher alone does not establish offline readiness. On a
fresh Windows installation the launcher can start a Store download before
guest networking settings take effect. For an offline run, leave execution
blocked until the Sandbox client is already installed.

After running the guests individually, use the **original** matrix pin.
The command returns all twelve results together only if every case passes
the individual evidence checks. Retain failures and create fresh pairs
for retries.

```powershell
& .\scripts\test-historical-matrix.ps1 @check
```

## Portable queue and history handoff

Use 64-bit PowerShell 7.6 or later on Windows. Run this separately for
each trusted portable ZIP pair from 0.8.0, 0.8.2 and 0.8.5 to 0.8.6.
The middle baseline expands portable coverage only. The twelve Setup
and MSI cases above still cover 0.8.0 and 0.8.5. The script loads
code from the archives. Verify their origin before supplying the pins.
It extracts only Core and IPC into a fresh local directory and uses
generated files and a private profile. Windows Sandbox is unnecessary for
this library check.

```powershell
$pair = @{
    WorkRoot = $scratch
    PreviousZip = $oldPortablePath
    PreviousSha256 = $oldPortableDigest
    CandidateZip = $newPortablePath
    CandidateSha256 = $newPortableDigest
}
$run = & .\scripts\test-historical-profile.ps1 @pair -CheckUpdater
Get-Content -LiteralPath "$($run.Directory)\profile-evidence.json"
```

The earlier reader records a completed copy and pauses a two-item copy.
A second process must see no available job and must fail to claim the
leased ticket. The candidate takes over after release, records an
interruption and tests the lease in the opposite direction. The previous
reader then reads the changed state, followed by two fresh candidate
processes. Compare the ticket, paths, source bytes, queue hashes and one
merged history row across all seven processes. For 0.8.0 a separate move
awaiting destination review must reject replay without changing its database.

With `-CheckUpdater`, the candidate's ordinary Setup guard must refuse
the previous process's live lease, read the released ticket before handoff
and read it again on both restarts. Each check must leave the ticket
hash unchanged. For older libraries without this guard, omit the switch
to exercise the queue alone. The evidence identifies untested phases.

Retain `profile-evidence.json` and record whether these were source builds.
This checks the saved transfer queue and operation journal. It leaves
installed desktop concurrency, service receipts, Undo, managed catalog
migration and rollback qualification open.
