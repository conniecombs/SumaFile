// Keep the evaluation workspace separate. Cargo path dependencies cannot
// interpolate the source checkout selected by plugins.lock.json.
import { execFileSync, spawnSync } from 'node:child_process';
import { copyFileSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { parseArgs } from 'node:util';
import { buildEnvironment, checkoutPlugins, root } from '../../scripts/lib/plugin-inputs.mjs';

const { values } = parseArgs({ options: {
  'compatibility-only': { type: 'boolean' },
  'refresh-lock': { type: 'boolean' },
} });
const plugins = checkoutPlugins();
const project = mkdtempSync(join(tmpdir(), 'sumafile-sevenz-'));
try {
  const manifest = readFileSync(join(import.meta.dirname, 'Cargo.toml.in'), 'utf8')
    .replaceAll('@host@', () => root.replaceAll('\\', '/'))
    .replaceAll('@plugins@', () => plugins.replaceAll('\\', '/'));
  const manifestPath = join(project, 'Cargo.toml');
  writeFileSync(manifestPath, manifest);
  const lock = join(import.meta.dirname, 'Cargo.lock');
  copyFileSync(lock, join(project, 'Cargo.lock'));
  const options = {
    cwd: root, // Honor the host's rust-toolchain.toml.
    env: {
      ...buildEnvironment(),
      CARGO_TARGET_DIR: join(root, 'target', 'sevenz-evaluation'),
      SUMAFILE_EVALUATION_ROOT: root,
      SUMAFILE_EVALUATION_PLUGINS: plugins,
    },
    stdio: 'inherit',
  };
  if (values['refresh-lock']) {
    execFileSync('cargo', ['metadata', '--manifest-path', manifestPath, '--format-version', '1'], {
      ...options, stdio: ['ignore', 'ignore', 'inherit'],
    });
    copyFileSync(join(project, 'Cargo.lock'), lock);
  } else {
    const args = ['run', '--manifest-path', manifestPath, '--release', '--locked'];
    if (values['compatibility-only']) args.push('--', '--compatibility-only');
    const run = spawnSync('cargo', args, options);
    if (run.error) throw run.error;
    process.exitCode = run.status ?? 1;
  }
} finally {
  rmSync(project, { recursive: true, force: true, maxRetries: 3 });
}
