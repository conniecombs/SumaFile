// Which JSON-RPC error codes the plugin crate (crates/sumafile-plugin) sends. Shared by the IPC schema check and its
// test, so that both read the crate the same way.

import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

/** `ERR_*` constant name to its code, as a string, from simplefile-ipc. */
export function ipcErrorCodes(repoRoot) {
  const source = readFileSync(join(repoRoot, 'crates/simplefile-ipc/src/lib.rs'), 'utf8');
  return Object.fromEntries([...source.matchAll(/pub const (ERR_[A-Z_]+): i32 = (-\d+);/g)].map((match) => [match[1], match[2]]));
}

/**
 * The codes the plugin crate names in any `.rs` file under its src, a module added later included; a constant
 * simplefile-ipc does not define is kept by its name.
 */
export function pluginSentErrorCodes(repoRoot) {
  const codes = ipcErrorCodes(repoRoot);
  const sourceDir = join(repoRoot, 'crates/sumafile-plugin/src');
  const source = readdirSync(sourceDir, { recursive: true })
    .filter((file) => file.endsWith('.rs'))
    .sort()
    .map((file) => readFileSync(join(sourceDir, file), 'utf8'))
    .join('\n');
  return new Set([...source.matchAll(/\b(ERR_[A-Z_]+)\b/g)].map((match) => codes[match[1]] ?? match[1]));
}
