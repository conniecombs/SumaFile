import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

// The media tests use the real settings store and disk thumbnail cache. Isolate
// the entire process, including background workers, from the desktop profile.
export function runRustTests(run = spawnSync) {
  const root = mkdtempSync(join(tmpdir(), 'sumafile-rust-'));
  try {
    const profile = {
      SIMPLEFILE_APP_DATA_DIR: join(root, 'app'),
      SIMPLEFILE_METADATA_DB: join(root, 'app', 'metadata.db'),
      LOCALAPPDATA: join(root, 'local'),
      APPDATA: join(root, 'roaming'),
    };
    for (const path of [profile.SIMPLEFILE_APP_DATA_DIR, profile.LOCALAPPDATA, profile.APPDATA]) {
      mkdirSync(path);
    }
    // Windows environment names are case insensitive, including inherited overrides.
    const env = { ...process.env };
    for (const key of Object.keys(env)) {
      if (Object.hasOwn(profile, key.toUpperCase())) delete env[key];
    }
    const result = run('cargo', ['test', '--locked', '--all-features', '--no-fail-fast'], {
      env: { ...env, ...profile },
      stdio: 'inherit',
    });
    if (result.error) throw result.error;
    return result.status ?? 1;
  } finally {
    rmSync(root, { recursive: true, force: true, maxRetries: 5 });
  }
}

if (import.meta.main) process.exitCode = runRustTests();
