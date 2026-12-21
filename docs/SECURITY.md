# Security Policy

## Supported Versions

Security fixes are made on `main` and shipped in the next release. Only the
[latest Public Beta](https://github.com/conniecombs/SumaFile/releases/latest)
is supported. The 1.x downloads are legacy releases. Their updaters cannot
switch to the lower version automatically. Follow the
[migration instructions](../README.md#switching-from-1x) to move to 0.x.

Reports are evaluated against the Windows release scope: local files, mapped network drives, archives, previews, metadata, cleanup tools, transfers, updater metadata, Windows installers, the plugin host and the bundled plugins.

SumaFile delegates Git status and the Git workbench, FTP/FTPS/SFTP sessions and 7-Zip archives into the bundled plugins `com.sumafile.git`, `com.sumafile.remote` and `com.sumafile.sevenzip`. Reports against those plugins and against the plugin host are in scope; see [Plugins](#plugins).

## Setup upgrades

Before staging a release, the publishing workflow checks the signed
Setup with the same verification code the installed updater uses.
The [manual build options](../.github/RELEASE.md#manual-release-build)
apply only to unsigned test builds. They cannot disable these release checks.

The release workflow checks an upgrade from the published Setup installer
when one exists. Before the first publication, it builds the 0.8.0 baseline
from source. If the original tag is absent, the pinned baseline commit
must be an ancestor of the build. A download failure for an existing public
release stops the workflow. Keep the same updater signing key across versions.

A numeric 0.x Public Beta uses the primary download feed. A release
candidate links to its own versioned Setup asset and stays off that
feed. Both require the same signature and package checks. See
[updater metadata](development/UPDATER_RELEASE.md#what-a-release-publishes-for-the-updater).

## Sensitive Files

Do not commit:

- Updater private keys.
- `.env` files or `.env.*` files.
- Local signing secrets.
- Personal settings exports.
- Plugin signing keys (`signing-key.pem` from `scripts/sign-plugin.mjs keygen`, or any other `*.pem`). Keep them in a
  folder outside every repository; `keygen` refuses a git work tree unless `--allow-repository` is passed.
- Paths or logs containing private user data unless redacted.

The repository ignores `.secrets/`, `*.key`, `*.pem`, `.env`, and `.env.*`.

## Reporting

Report a vulnerability privately through [Report a vulnerability](https://github.com/conniecombs/SumaFile/security/advisories/new) on the repository's Security tab. Do not open a public issue for it.

Include:

- A concise impact summary.
- A reproduction path using local files or a disposable test directory.
- Expected and actual behavior.
- Whether the issue affects the dev build, installed app, updater, NSIS installer, or MSI installer.

## Areas To Review Carefully

- Path validation and symlink handling before delete, rename, copy, move, folder size, and metadata operations.
- Archive virtual paths and extraction destination validation.
- Updater signature configuration and release artifact handling.
- Windows elevated PowerShell launch behavior.
- Mapped network drive naming and filesystem probing.
- File preview limits for large or untrusted files.

## Transfer recovery and remote sessions

Review ownership locks and filesystem identities before any staging/backup cleanup
or source deletion. Recovery journals contain source/destination paths and must
be redacted in reports. Unknown artifacts must not be treated as owned by name
alone. Checksum mode verifies content but is not a substitute for TLS/SSH peer validation.

FTP, FTPS and SFTP live in the bundled plugin `com.sumafile.remote`, not in the
file service. Its backend (`sumafile-remote-backend.exe`) runs in a kill-on-close
job owned by SumaFile and talks only to SumaFile over its plugin pipe. It owns
profiles (`<install folder>\plugins-data\com.sumafile.remote\remote-profiles.db`; every plugin file stays in the installation folder),
sessions, host-key trust and its own Windows Credential Manager code: secrets stay
under the `SumaFile.Remote.` targets that 1.0.4 wrote, are never returned over the
pipe, and are deleted with their profile. It imports 1.0.4 profiles read-only and
never writes the old `metadata.db` table. Plain FTP requires explicit
insecure-connection acknowledgement, and a changed SFTP host key fails with a
mismatch error instead of connecting. A backend killed mid-transfer cannot clean up:
its staged download is recovered by the next download into that folder, and an
interrupted upload's `.sumafile-partial.<nonce>` file stays on the server.

The release audit and bounded security updater share the checked-in advisory
policy in `scripts/lib/audit-policy.mjs`. It ignores two unmaintained-crate
advisories (paste and chrono), each with the crate it is about and the reason;
`npm run test:maintenance` fails when an ignored crate is no longer in
`Cargo.lock`, so a stale exception cannot hide the advisory if the crate
returns.
Eligible patch proposals require CI and installer validation.

## Plugins

SumaFile has no plugin sandbox. A plugin's UI half is .NET code loaded into
`SumaFile.exe`, and its backend is a separate process that runs as the
current user. An enabled plugin can do anything the user can do.

- **Consent.** SumaFile enables a plugin it did not ship only after the user
  answers **Enable plugin?**, which shows the name, publisher, version, id,
  signature state, declared `permissions` (informational, never enforced) and
  whether it runs a background process. The decision is stored in
  `<install folder>\plugin-approvals.json` with the SHA-256 of `plugin.json`,
  the signature state and the plugin folder. SumaFile asks again when any of
  the three changes, and after Install from file or Remove, which clear the
  plugin's stored approval. The three bundled plugins are trusted without a
  prompt only from the app's own `plugins` folder and only with the
  `plugin.json` hash that `plugins\bundled.json` lists.
- **Unsigned plugins.** Only `plugin.json` is hashed for consent. An unsigned
  plugin whose DLL or executable changes on disk keeps its approval. This is
  deliberate: the install folder is writable by the same user, and write
  access to it is already full control of SumaFile itself.
- **Signatures.** `signature.json` holds the SHA-256 of each plugin file and an
  Ed25519 signature over `plugin.json` and that list, checked with the
  `publisher.publicKey` in the plugin's own `plugin.json`. Settings shows a
  valid one as "Signed · key <fingerprint>". It proves that the files are
  unchanged since they were signed with that key; it does not prove who the
  publisher is, because the key comes from the plugin itself. A listed file
  that is missing or changed, or any file in the folder that `signature.json`
  does not list, makes the signature Invalid. `signature.json` is capped at
  1 MiB. The signature is checked when plugins are scanned (startup and
  Rescan), not on each load; the hashes are computed at scan time.
- **`.sfplugin` packages.** Install from file refuses, before writing
  anything: a file that is not a readable zip; a package without `plugin.json`
  at its root, with a `plugin.json` over 1 MiB, or with an invalid manifest; a
  package whose id is a bundled plugin; more than 10,000 entries or more than
  512 MiB uncompressed; and any entry with an absolute path, a drive or `:`, a
  `..` segment, a Windows device name (`CON`, `NUL`, `COM1` and the like), a
  segment ending in a dot or a space, or a path that would land outside the
  plugin folder. It extracts into a hidden staging folder and moves it into
  place.
- **Backend pipes.** The host checks that the server of a plugin's pipe is
  the backend process it launched and that it runs as the current user, so
  another process cannot pose as a plugin's backend. In the other direction,
  SumaFile gives each backend a new secret on its standard input when it
  starts it, and a backend built with the `sumafile-plugin` crate answers
  only a connection that presents it: SumaFile itself, and the file service,
  which SumaFile gives the secret to. This keeps out a program that merely
  opens the pipe; a program of the same user that can read the backend's
  memory is not kept out. Backends run in a kill-on-close job owned by
  SumaFile, so they end with SumaFile.
- **Overrides.** `SUMAFILE_PLUGIN_ROOTS`, `SUMAFILE_PLUGIN_PACKAGE_ROOT`, `SUMAFILE_PLUGIN_DATA_ROOT`,
  `SUMAFILE_PLUGIN_APPROVALS_PATH` and `SUMAFILE_PLUGIN_LOG_PATH` are test and
  development overrides, and release builds honour them too. Each one in
  effect is logged as a `[warn]` line in `plugins.log`. Anyone who can set the
  user's environment can already run code as that user.
- **Files and uninstall.** In the default configuration the installation folder holds
  `plugins\`, `plugins-data\` (each backend's data, including the FTP/SFTP
  profiles), `plugin-approvals.json` and `plugins.log`. Upgrades keep them.
  Uninstall removes all four, including user-installed plugins and the
  FTP/SFTP profiles. Saved FTP/SFTP passwords and passphrases stay in Windows
  Credential Manager under `SumaFile.Remote.*` targets; delete them there, or
  delete the profiles in SumaFile before uninstalling.

Areas to review carefully: the manifest reader's bounds, the package
installer's path checks, the signature verifier, the approval store's change
detection, and the plugin pipe's peer checks. The author guide,
[PLUGINS.md](PLUGINS.md), documents the plugin-facing rules.
