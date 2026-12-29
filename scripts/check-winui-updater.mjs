// Re-open the final files independently of the writer. Never fetch or execute Setup.
import { createHash } from 'node:crypto';
import { existsSync, readFileSync, statSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { readReleaseVersion } from './lib/release-version.mjs';
import { maxManifestBytes, updaterTarget, verifyGeneration, verifySetup } from './lib/updater-artifacts.mjs';

const digest = bytes => createHash('sha256').update(bytes).digest('hex');

export function checkUpdaterFiles(directory, release, { key, requireSignature = false } = {}) {
  const manifestPath = join(directory, 'latest-winui.json');
  if (statSync(manifestPath).size > maxManifestBytes) throw new Error('Updater manifest exceeds 256 KiB.');
  const manifest = readFileSync(manifestPath);
  const metadata = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(manifest));
  const target = updaterTarget(release);
  if (metadata.version !== release.display) throw new Error('Updater version differs from the checkout.');
  if (metadata.channel !== target.channel) throw new Error('Unexpected updater channel.');
  const platform = metadata.platforms?.['windows-x86_64'];
  if (platform?.url !== target.url) throw new Error('Unexpected Windows Setup URL.');
  if (typeof platform.signature !== 'string') throw new Error('Missing or invalid signature field.');

  const setup = join(directory, target.setup);
  const sidecar = setup + '.sig';
  const signed = platform.signature !== '';
  if (signed) {
    if (!key) throw new Error('Set SIMPLEFILE_UPDATER_PUBLIC_KEY to verify this signed setup.');
    if (!existsSync(sidecar) || statSync(sidecar).size > 90 ||
        readFileSync(sidecar, 'utf8').replace(/\r?\n$/u, '') !== platform.signature) {
      throw new Error('The detached Setup signature is missing or differs from the manifest.');
    }
  } else {
    if (requireSignature) throw new Error('A signed setup is required.');
    if (existsSync(sidecar)) throw new Error('Unsigned setup has a stale detached signature.');
  }
  const verified = verifySetup(setup, platform, key);
  if (metadata.install_ready !== verified) throw new Error('Unexpected updater install_ready value.');
  if (!verified && metadata.generation !== undefined) throw new Error('Unexpected unsigned Setup generation.');
  const generationSha256 = verified ? verifyGeneration(release, platform, metadata.generation, key) : null;
  return {
    version: release.display, channel: target.channel, installReady: verified,
    setup: target.setup, size: platform.size, sha256: platform.sha256, manifestSha256: digest(manifest),
    publicKeySha256: verified ? digest(Buffer.from(key, 'base64')) : null,
    generationSha256,
  };
}

if (import.meta.main) {
  try {
    const root = resolve(import.meta.dirname, '..');
    const { values } = parseArgs({ options: { 'require-signature': { type: 'boolean' } } });
    const result = checkUpdaterFiles(join(root, 'dist/winui'), readReleaseVersion(root), {
      key: process.env.SIMPLEFILE_UPDATER_PUBLIC_KEY?.trim(),
      requireSignature: values['require-signature'],
    });
    console.log(JSON.stringify(result));
  } catch (error) {
    console.error('Updater package verification failed:', error.message);
    process.exitCode = 1;
  }
}
