# Local maintenance and update trial

The pilot exercises a full-generation selection under an installation-wide
launch fence. It uses actual local copy engines, two different builds of a
read-only .NET probe, and a disposable signing key. All state belongs to the
test run. The normal app, registry, updater, NSIS and MSI never participate.

## Run the checks

Use unelevated PowerShell 7 on Windows with fixed NTFS storage, cached NuGet
packages and an offline Cargo cache. At the repository root run

```powershell
pwsh -NoProfile -File .\scripts\test-engine-pilot.ps1 -WorkRoot (Join-Path $env:TEMP 'SumaFile-Pilot') -MaintenanceOnly
```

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

The [coordinator](../../src-winui/SimpleFile.Core/PilotInstallation.Activation.cs)
persists the selection and lifecycle phase together. The trial child receives
a bounded read-only shadow with the participant identity, compatibility
versions, accepted-set digest, state digest and receipt watermarks.
The parent checks the actual process handle, nonce, generation, image,
shadow, time limit, report and exit. The trial child has no desktop startup,
callbacks, write API or access path supplied to a live database.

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

The [comparison](../../scripts/measure-updater-inventories.mjs) records
per-file lengths and SHA-256, raw full fallback bytes, changed and added
bytes, and unchanged bytes at the same exact path. It reports the time,
CPU and process peak RSS of the scan. It never writes to either tree or
authorizes reuse. It does not authenticate packages, measure compressed
downloads or benchmark a delta codec. A missing or unreadable base fails
the comparison. For a runner smoke check use `trial-baseline` and
`trial-source` in the same stage. Keep those measurements separate from
signed Release comparisons.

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
