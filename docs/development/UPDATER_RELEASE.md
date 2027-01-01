# SumaFile Updater Releases

Every SumaFile release publishes updater metadata, `latest-winui.json`, next
to its installers. Installed apps read it from:

```text
https://github.com/conniecombs/SumaFile/releases/latest/download/latest-winui.json
```

The flow that prepares, builds, signs and publishes a release is in
[the release runbook](../../.github/RELEASE.md). This document covers what is
specific to the updater: the signing key, what a release publishes for it,
what the app verifies, and how to test it.

## One-time signing setup

The updater uses one Ed25519 key pair. The private key signs the NSIS Setup
executable and a separate declaration of its release identity and supported
settings and transfer formats. The public key is compiled into `simplefile-service` and
verifies both signatures.

The private key must be an Ed25519 key in PEM/PKCS#8 form. Any tool that
writes one works; with Node.js:

```powershell
New-Item -ItemType Directory -Force .secrets | Out-Null
node -e "const k=require('node:crypto').generateKeyPairSync('ed25519').privateKey.export({type:'pkcs8',format:'pem'});require('node:fs').writeFileSync('.secrets/updater-private-key.pem',k)"
```

`.secrets/` is ignored by Git. Never commit the private key.

The public key is the base64 form of the 32-byte Ed25519 public key. The
signer prints it as `publicKey` whenever it signs a file:

```powershell
$env:SIMPLEFILE_SIGNING_PRIVATE_KEY = Get-Content .secrets\updater-private-key.pem -Raw
node scripts/sign-update-payload.mjs --file=README.md --out=.secrets/probe.sig
```

Store the pair in the repository's GitHub Actions settings:

| Name | Kind | Value |
| --- | --- | --- |
| `SIMPLEFILE_SIGNING_PRIVATE_KEY` | Secret | The private key: the PEM text, the PEM with its line breaks written as `\n`, or the PEM base64-encoded |
| `SIMPLEFILE_SIGNING_PRIVATE_KEY_PASSWORD` | Secret | The key's passphrase; only for an encrypted key |
| `SIMPLEFILE_UPDATER_PUBLIC_KEY` | Variable | The base64 public key |

The names keep the `SIMPLEFILE_` prefix: the release workflow, the build
script and the service read them under these names.

`scripts/sign-update-payload.mjs` rejects a key that is not Ed25519, and fails
when `SIMPLEFILE_UPDATER_PUBLIC_KEY` is set and differs from the public key
derived from the private key.

The public key is fixed in each build. An installed app accepts only updates
signed with the private key that matches the key it was built with.

## What a release publishes for the updater

`scripts/build-winui-release.ps1` does the updater's part of a release build:

1. It builds `simplefile-service`. When `SIMPLEFILE_UPDATER_PUBLIC_KEY` is set
   in the environment, its value is compiled into the service as the public
   key.
2. For a signed build, it [lists the exact host and plugin files](../../scripts/setup-inventory.mjs)
   and signs `SumaFile.Setup.inventory.json` before compiling Setup.
   NSIS carries that file and its detached signature in both its private
   reader trial and the installed root. Neither the portable ZIP nor MSI
   owns this inventory. The build takes the size and SHA-256 of the
   finished NSIS executable.
3. When `SIMPLEFILE_SIGNING_PRIVATE_KEY` is set, it signs the setup with
   `scripts/sign-update-payload.mjs`: an Ed25519 signature over the file's
   bytes, base64-encoded, written beside the setup as a `.sig` file. With
   `--setup-version` the signer also returns a generation signature for the
   manifest writer. Both signatures use the same bytes read from disk to
   identify Setup.
4. It writes `latest-winui.json` with `scripts/write-latest-winui.mjs`. The
   manifest holds the version (`<InformationalVersion>` from
   `src-winui/Directory.Build.props`; the release tag is `v` followed by it),
   the channel, and a `windows-x86_64` entry with Setup’s URL, size,
   SHA-256 and signature. A plain 0.x release uses `beta`. A plain
   1.0 or later release uses `stable`. Both use
   `https://github.com/conniecombs/SumaFile/releases/latest/download/`.
   Versions with a suffix use `prerelease` and link directly to
   `releases/download/v<version>/`. The nightly workflow publishes no
   updater manifest.

### Signed Setup generation

An installable manifest includes `generation.schema` (currently 2), an
ordered `readers` list and a separate Ed25519 `signature`. Each row names
a format and the first and last versions the desktop can read. Zero
means unversioned text or the original shortcut map. The
[release writer](../../scripts/lib/updater-artifacts.mjs) signs a compact
UTF-8 JSON array in this order.

```json
["SumaFile.Setup",2,"windows-x86_64","<version>","<channel>","<url>",123,"<sha256>",[["workspace-layout",1,2],["workspace-profiles",1,1],["workspace-layouts",1,1],["shortcutOverrides",0,1],["commandSurface.layout",1,2],["lastPath",0,0],["saved-transfer",1,3],["transfer-catalog",1,8],["copy-proposal",4,5],["reviewed-transfer",7,12]]]
```

The number after the URL is the exact Setup byte count. The
[service](../../crates/simplefile-core/src/updater/generation.rs) requires
the complete supported list, an explicit `install_ready=true` and a valid
signature before offering an automatic update. Schema 2 also requires
the target to support the post-exit handoff. A new format needs a
reader review and a release compatibility test. The manifest writer
continues to supply the detached Setup signature for older clients.
This declaration covers the ordinary Setup handoff only. The managed
pilot's persistent generation store and rescue tools remain separate.

The release workflow passes `-RequireUpdaterSignature`. The build then fails
when the private or public key is missing, when they do not match, or when the
manifest would lack a signature, hash or size. It also reopens the finished
manifest, Setup and detached signature to check the published file set.
Do not publish a release built without it.

`npm run check:updater`, part of `npm run check`, fails when this wiring is
removed: when the manifest writer stops publishing under the GitHub release
URL, when the signer, the build script or `updater.rs` lose their signing and
verification steps, or when the version fields disagree.

## Recheck a local package

Run these checks from the matching checkout. Supply the expected
`SIMPLEFILE_UPDATER_PUBLIC_KEY` from a trusted build record. The checks
need no private key, download or installation.

```powershell
node scripts/check-winui-updater.mjs --require-signature
npm run check:packages -- -RequireUpdaterSignature
```

The first command checks the version, channel and Windows URL against the
checkout, then verifies the actual Setup size, SHA-256 and signature.
The detached `.exe.sig` must match the manifest and `install_ready` must
be true. Keep the JSON output with the release record. It includes the
manifest digest, the signed generation digest and a SHA-256 fingerprint of
the raw public key.

The second command also compares the ZIP, Setup and administrative MSI
image with the staged files. The MSI image must contain the rewritten
installer database at its root and all app files under
`Programs\SumaFile-WinUI`. Run without the signature switch for unsigned
local packages. These require an empty signature, no leftover `.sig` and
an explicit `install_ready=false`. A signed package still requires the
public key. An intentional hold cannot pass the signed release check.

With NSIS installed, exercise the private extraction and reader path too.

```powershell
pwsh -NoProfile -File scripts/verify-winui-packages.ps1 -RequireUpdaterSignature -TestSetupGate
```

All signed checks reconstruct the inventory independently, compare the
trial and installed files and start the extracted service and WinUI readers
on disposable profiles. Workspace layouts 1 and 2 must pass. A future
layout or a misdirected queued target must fail even with matching hashes.
The current fixture also commits a changed layout and queue record. The
private reader must reject each stale digest separately and accept the
new pair without rolling back either database.
All four profiles must remain byte-identical. **-TestSetupGate** repeats
those cases through a non-installing NSIS probe under its own mutex.
It supplies a dummy source digest and never queries the host registration.

## What Settings -> Updates does

SumaFile 0.8.0 starts the Public Beta series. Both the offer and install
paths in a 0.x build reject packages outside 0.x. The new repository
publishes its own update manifest and installer signatures. Existing
1.x installations require a [manual switch](../../README.md#switching-from-1x).
Before leaving 0.x, ship and test a migration path that distinguishes the
new release from the legacy 1.x installations on users' machines.

**Check for updates** calls `check_for_update`. The service reads the manifest
and compares its version with the running app's version, number by number.
With equal numbers, a release is newer than its own prerelease and a
prerelease is never offered over its release. When the manifest is not newer,
Settings reports that the latest version is installed.

When it is newer, the service also reports whether the update is installable
in the app. It is installable only when the manifest's entry for this platform
has a trusted URL, a signature, a 64-character hex SHA-256 and a non-zero
size up to 512 MiB, the signed generation verifies against the compiled
public key and Setup owns the running copy. Settings offers **Download and
install** when these checks pass. Otherwise it offers **Open download page**,
including for older releases without a generation declaration.

**Download and install** first checks [saved transfers](../../src-winui/SimpleFile.Core/UpdateTransferCheckpoint.cs)
while ordinary mode excludes the background engine. It repeats the check
before closing voluntarily. It checks every queued item, archived
handoff original and background proposal in place. The
[catalog check](../../src-winui/SimpleFile.Core/UpdateCatalogCheckpoint.cs)
reconstructs the ordered events, verifies the receipts, reservations,
staging and interrupted exchange records, then checks acknowledgements
against the saved history. A cursor can lag a verified event prefix.
An acknowledged outcome cannot be missing. The check never opens saved source
or destination paths or takes over a job. An active lease, an incomplete
checkpoint, an unknown format or inconsistent membership blocks the
handoff. Ticket 6 requires the engine to finish a skip. Production can
read cross-volume folder tickets (12) that the managed trial rejects.
Production allows up to 16,384 tickets per queue and as many archived
jobs, including IDs whose receipts were compacted. It checks up to
128 MiB per file and 4 GiB in total. The pilot retains its own
4,096-job trial limit. No check resubmits work, advances the replay
cursor or holds a queue lock during the download.

The desktop then checks the saved workspace, named profiles,
legacy layouts, shortcuts and command menus before saving. The main
window remembers the previous layout in its startup settings request,
even when it opens Home or a custom folder. This lets it detect edits
from another window without restoring old tabs. It compares the settings
snapshot and commits the layout, last path and changed preferences in
one transaction. Independent windows only check the shared snapshot.
A concurrent edit, an unreadable document or an unsupported version
stops the handoff.

The desktop calls `install_checked_update` with the version, channel, URL,
SHA-256 and byte count captured at check time plus three SHA-256 values.
`profileSha256` binds the first six rows (the settings) in reader order using the prefix
`SumaFile update profile v1` followed by a zero byte. Each key and value
uses a four-byte signed little-endian length followed by UTF-8 bytes.
Length −1 means a missing value. `transfersSha256` binds the ordered
relative names and file digests of both queues, archived jobs, the history
database and stopped owner records. `installationSha256` is the service's
proof of the installed files and component choices at offer time. The
install request contains no saved paths or commands. A missing or changed
digest stops automatic installation.

1. The service reads the manifest again and requires the same offer, a
   newer version and matching profile, transfer and installation digests. A withdrawn offer stops
   installation.
2. It requires the package URL to start with
   `https://github.com/conniecombs/SumaFile/releases/`, to end with
   `_x64-winui-setup.exe`, and to contain no backslash or space.
3. It authenticates the generation and requires the installer signature,
   SHA-256 and size from the manifest.
4. It downloads the setup into the temporary folder and stops as soon as more
   bytes arrive than the manifest declares.
5. It compares the byte count and the SHA-256 with the manifest.
6. It opens the downloaded file for read sharing only, checks its length
   and digest again, verifies the Ed25519 signature against the compiled-in
   public key and checks the executable version.
7. It fetches the manifest once more and checks the offer, signed generation,
   installer signature, installation ownership and saved transfers. It rechecks the profile
   in an immediate SQLite transaction and holds that transaction and the
   verified file through process creation. Network waits finish before the
   transaction begins. Setup starts with `/S /SumaFileUpdateV2=<token>`
   followed by the registered folder as the last, unquoted `/D=` argument.
   The token concatenates the three lowercase hex digests in the order
   above. The exact `/SumaFileUpdate` switch remains for legacy callers.

The [transport](../../crates/simplefile-core/src/updater/transport.rs)
limits decoded UTF-8 manifests to 256 KiB, including local overrides.
HTTP requests require HTTPS through at most five redirects. A manifest
request has a 60-second deadline and an installer download has 30 minutes.
The installer limit also bounds the bytes held in memory for signature
verification. The manifest writer enforces the same size limits.

On failure before launch the service attempts to remove the temporary installer.
Settings shows the error and switches its button to **Open download page**.

After launch the service has no Setup exit result. Settings keeps further
update actions disabled for that app session. If Setup refuses the upgrade
and leaves SumaFile open, transfer cancellation and kept-file cleanup remain
available. Wait for Setup to exit and restart SumaFile before retrying.

Setup and Uninstall check ownership again under an exclusive installation
gate. A first install needs an empty or missing local folder. A new folder
cannot take over another NSIS registration. The desktop hands off only
after checking active work and saving its workspace. It closes voluntarily
if still idle, the workspace is unchanged and the queues pass again.
Automatic close skips a second workspace save.
An in-app update waits up to 30 seconds
for shared launch handles to close. An incomplete process scan, a live
participant of a transfer-capable installation or an observed relaunch
blocks replacement. Legacy installs retain their separate shutdown path.
Under the gate, [checked Setup](../../packaging/winui/UpdateCheckpoint.nsh)
extracts the new host into a private folder. The new service rechecks the
stopped profile, authenticates the entire trial and launches the new
WinUI reader without a window, migrations, plugins or ordinary startup.
The service holds the checked transfer files open through Setup launch.
The private reader process takes its own handles for the trial and
rechecks workspace settings and transfer membership after the reader
signals readiness. These handles do not span separate processes.

Before a checked replacement, the private service pins the stopped
transfers again, verifies the original installation and all six choices,
then rechecks the workspace and queue membership. This catches a change
during the source scan even if the earlier reader trial passed.
The selected files must have the same paths in both signed inventories.
This lets Setup reverse the overlay without adding or deleting payload
paths. Layout changes require manual installation. Changes confined to
unselected plugins are allowed.

The service copies the pinned predecessor beside the extracted candidate.
It retains only selected files, the signed inventory and the generated
uninstaller. It excludes user plugins, approvals, logs and profile data.
Budget temporary disk space for both generations. The service reopens
the copy, rejects extra entries and binds its contents and file identities
to the registration, installation directory, choices, original uninstaller
and signed target. Failure stops Setup before replacement.

### Interrupted replacement and repair

Under exclusive maintenance, [Setup](../../packaging/winui/UpdateAdmission.nsh)
creates an empty `SumaFile.Setup.pending` directory in the registered
installation before the first component removal. The name is reserved.
If Setup exits unexpectedly, the installation mutex disappears but the
directory remains. On builds with this guard the desktop, supervisor,
service and engine check the name after joining the installation gate.
Any object there or an uncertain lookup blocks startup. Older binaries
that predate this guard cannot enforce it.

After copying files and before writing the new registration, the same
private service checks the installed selection against the signed target,
the saved workspace and transfer checkpoint, and the earlier digest. If
this check fails, Setup exits with code 8 and requests a repair. Files
may already have changed.

For a pending installation, rerun the signed Setup manually in the
registered folder. Keep the pending directory in place. Repair requires
intact ownership records and an ordinary empty marker. The private
service must confirm the new registration, selected files and exact
signed inventory against the repair package before Setup removes the
empty directory. A missing owner, extra content or a failed check
requires investigation. Repair cannot replay the original consent or
launch a checked session. It does not roll back files or user data.

### Checked startup after registration

For a checked V2 handoff, Setup carries a separate digest across the
registration write. It binds the installation directory, signed manifest,
selected components and physical identities of the verified files. The
generated uninstaller changes during registration and the temporary
directory disappears at commit. Both are excluded from the candidate
digest. The retained generation remains bound across registration.
Setup checks each component flag, the uninstaller write,
the registration strings and ownership before publishing the new version.
While maintenance still excludes launches, the private service reopens
the new registration and checks the digest, signed membership and
stopped workspace. Setup checks the owner and component flags once more
before removing the empty directory. Failure stops the update with exit
code 9. The displayed version alone cannot establish a successful update.

Once maintenance ends, the [private service](../../crates/simplefile-core/src/updater/ownership/activation.rs)
opens the registered installation again. It requires the new version, the
same signed selection and the same file identities. It runs the installed
desktop reader against the stopped checkpoint before starting a writable
session. Transfer handles close before startup. The verified application
files and the matching private host stay open through the readiness
check. The helper compares the full signed inventories even for two
packages with the same display version.

The ordinary desktop gets a fresh challenge and the original checkpoint
in one environment value. It clears that value before starting children.
After joining ordinary writer mode and acquiring the installation lease,
it checks the resolved metadata database and saved transfers again. This
check runs before logging, migrations or startup of the ordinary service.
A background owner blocks this launch. The desktop cannot reattach to the
engine instead. Ordinary windows still share writer mode, so this check
does not grant exclusive access to the profile.

A successful response
requires the installed service connection, an initialized workspace and
the first UI synchronization. Deferred folder navigation can still be
pending. The helper verifies the registration and pinned file membership
again after readiness. It allows subsequent user writes to the profile.
An unconfirmed startup, a changed installation or a missing
response within 150 seconds of launch returns code 10. This includes a
60-second cancellation budget for the desktop checkpoint. Check for a running
desktop before starting another copy. Setup leaves a slow process alone,
never retries the launch and never restores an earlier workspace.

### Automatic rollback during checked Setup

Only a nonzero exit of the launched process before readiness can select
the [retained version](../../crates/simplefile-core/src/updater/ownership/rollback.rs).
A normal close, timeout, live error window or exit after readiness
cannot authorize a write. Setup keeps the registration gate, reacquires
exclusive access to the installation and requires the previous desktop
to read a fresh checkpoint of the **latest** settings and transfers.
The earlier consent checkpoint cannot establish compatibility after
the candidate has run.

The service checks registration and both signed generations again.
It opens changed files exclusively, verifies their identities and
contents, and creates the pending marker before rewriting any bytes.
It verifies the restored selection and uninstaller, publishes the prior
display version, checks ownership and the current workspace, and removes
only the same empty marker. An interruption after marker creation
requires signed repair. Exit code 11 means Setup restored the previous
version. Reopen it manually. Setup never starts a second desktop.

Both generations coexist only during this Setup invocation. Shortcuts
still target the registered folder. There is no persistent version picker
or automatic rescue after Setup exits. The portable `-TestLauncher` check
still requires readiness. Legacy silent updates keep their existing behavior.
See the [managed bridge preflight](MANAGED_BRIDGE_PREFLIGHT.md) for the
remaining ownership and shutdown checks.

### Install kinds

The running service folder, version, display icon, quoted uninstaller,
quiet command and six plugin choices must match the current user's NSIS
registration. The updater checks the local path for redirects and refuses
an overlapping or incomplete MSI registration. It never runs a registry command.

The [source inventory](../../crates/simplefile-core/src/updater/inventory.rs)
requires a valid publisher signature for the running version, exact
membership and file hashes for the host and selected plugins. Separate
user plugin folders, `plugins-data`, `plugin-approvals.json` and `plugins.log`
are outside this ownership claim. The proof also binds physical file and
directory identities, the selected components and the generated uninstaller's
bytes. Setup generates the uninstaller locally, so its hash only detects
change since consent. Copies without a trusted inventory need a manual
installation of a signed Setup before this path is available.

The release build reserves the root `uninstall.exe` for NSIS. Package
verification rejects that name in the shared payload, portable ZIP and MSI.
Older clients may still use that file alone to classify a copy.

Every other copy is told a new version exists and gets **Open download page**;
nothing is downloaded or run.

| Running copy | Result of an in-app update |
| --- | --- |
| Verified signed NSIS install | Upgraded in place, in the folder it runs from |
| Unknown, unsigned or incomplete NSIS install | Manual review and installation |
| MSI install | Not offered. Install the new `.msi`: its major upgrade reuses the folder the MSI remembered |
| Portable zip | Not offered. Extract the new zip |

## Testing

The service reads two overrides each time it loads the manifest. Set them in
the environment SumaFile is started from; the service inherits it.

| Variable | Effect |
| --- | --- |
| `SIMPLEFILE_UPDATE_MANIFEST_JSON` | The manifest JSON itself; takes precedence |
| `SIMPLEFILE_UPDATE_MANIFEST_PATH` | The path of a manifest file; read when the JSON variable is not set |

The overrides replace only the manifest. The package URL in it must still pass
the trusted-URL check, and a download must still match its size, hash and
signature under the public key compiled into the build.

A local updater-enabled build needs NSIS, both keys in the environment and the
signature switch:

```powershell
$env:SIMPLEFILE_SIGNING_PRIVATE_KEY = Get-Content .secrets\updater-private-key.pem -Raw
$env:SIMPLEFILE_UPDATER_PUBLIC_KEY = '<base64 public key>'
npm run release:build -- -RequireUpdaterSignature
```

`release:build` runs the payload startup smoke, the packaged file-operation
smoke and the MSI extract-and-launch smoke. It does not install the NSIS
setup: `npm run smoke:winui-installer` and `npm run smoke:winui-upgrade` do,
and the [release runbook](../../.github/RELEASE.md#local-packaging) lists what
each needs.

The [ordinary service test](../../src-winui/SimpleFile.Tests/LocalCopyUpdateOfferTests.cs)
saves a workspace through the production settings transaction. It checks
all six documents, changed and withdrawn offers, and missing, stale and
matching profile digests over the named pipe with a local manifest.
It stops before download. The Windows
[handoff tests](../../crates/simplefile-core/src/updater/handoff_tests.rs)
check the pinned file, refreshed offer, installation owner and cleanup on
both sides of process creation. They simulate the launch. The opt-in
`signed_setup_passes_the_installed_updater` test takes a signed Setup through
the same checks over loopback. No smoke test runs `install_checked_update`
through installation. The upgrade smokes run the
same NSIS setup silently over an NSIS install, but they do not go through the
updater's download and verification, and none covers an in-app update of an
MSI install or a portable copy. Proving the in-app path needs a signed test
release.
