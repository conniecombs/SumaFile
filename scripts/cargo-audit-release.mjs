import { spawnSync } from 'node:child_process';
import { resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { auditArgs } from './lib/audit-policy.mjs';
import { checkoutPlugins, root } from './lib/plugin-inputs.mjs';

// A plugin finding requires a reviewed pin update. Keep it separate from the
// host audit whose failures can trigger an automatic Cargo.lock repair.
const { values } = parseArgs({ options: { plugins: { type: 'boolean' } } });
const cwd = values.plugins ? checkoutPlugins() : root;
console.log('Auditing', resolve(cwd, 'Cargo.lock'));
const result = spawnSync('cargo', auditArgs, { cwd, stdio: 'inherit' });

if (result.error) {
  console.error(result.error.message);
}

process.exit(result.status ?? 1);
