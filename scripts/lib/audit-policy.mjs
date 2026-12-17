/**
 * RustSec advisories that `cargo audit` is told to ignore, each with the crate it is about and why it is ignored.
 * scripts/tests/audit-policy.test.mjs fails when a crate here is no longer in Cargo.lock: drop its advisory then, so
 * that it is reported again if the crate comes back through another dependency.
 */
export const ignoredAdvisories = [
  // paste is unmaintained. lofty (audio tags in simplefile-core) uses it as a proc-macro at build time only, and no
  // lofty release drops it.
  { id: 'RUSTSEC-2024-0436', crate: 'paste', reason: 'Unmaintained; a build-time proc-macro of lofty with no replacement release' },
  // chrono is unmaintained; no fixed upgrade exists. simplefile-core, the service and the remote backend use it, and
  // so do russh-sftp and russh-util.
  { id: 'RUSTSEC-2026-0543', crate: 'chrono', reason: 'Unmaintained; no fixed upgrade exists and the SFTP client also depends on it' },
];

/** The package names in a Cargo.lock. */
export function lockedCrates(lock) {
  return new Set([...lock.matchAll(/^name = "([^"]+)"\r?$/gm)].map(match => match[1]));
}

/** The ignored advisories whose crate is not in `lock`, as "ID (crate)". */
export function staleAdvisories(advisories, lock) {
  const locked = lockedCrates(lock);
  return advisories.filter(advisory => !locked.has(advisory.crate)).map(advisory => `${advisory.id} (${advisory.crate})`);
}

export const auditArgs = ['audit', '--deny', 'warnings'];
for (const advisory of ignoredAdvisories) {
  auditArgs.push('--ignore', advisory.id);
}
