import assert from 'node:assert/strict';
import { copyFileSync, globSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { checkoutPlugins, root } from '../../../scripts/lib/plugin-inputs.mjs';

// Syft excludes target, including the plugin checkout and its SDK. Give the
// release runner a fresh directory with just the product dependency inputs.
export function stagePluginLocks(source, destination) {
  const projects = globSync('plugins/*/ui/*/*.csproj', { cwd: source });
  assert(projects.length, 'Missing plugin UI projects');
  mkdirSync(destination);
  copyFileSync(join(source, 'Cargo.lock'), join(destination, 'Cargo.lock'));
  for (const project of projects) {
    const folder = dirname(project);
    mkdirSync(join(destination, folder), { recursive: true });
    const file = join(folder, 'packages.lock.json');
    copyFileSync(join(source, file), join(destination, file));
  }
}

if (import.meta.main) stagePluginLocks(checkoutPlugins(), join(root, 'plugin-dependencies'));
