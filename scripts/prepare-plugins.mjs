import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { buildEnvironment, checkPin, checkoutPlugins, readJson, releaseCheckout, root } from './lib/plugin-inputs.mjs';
import { importSet, verifyPayload, verifySet } from './lib/plugin-set.mjs';

const target = join(root, 'target');
const receipt = configuration => join(target, 'plugin-stage', configuration, 'receipt.json');
const sha256 = text => createHash('sha256').update(text).digest('hex');

export function validateOptions(options, env = process.env) {
  assert(['Debug', 'Release'].includes(options.configuration), 'Use Debug or Release');
  if (options.source !== undefined || options['sdk-source'] !== undefined) {
    assert(options.configuration === 'Debug' && !env.CI && !env.GITHUB_ACTIONS,
      'Local plugin sources are only allowed for local Debug development');
  }
  assert(!env.SUMAFILE_PLUGIN_SOURCE && !env.SUMAFILE_PLUGIN_SET,
    'Plugin environment overrides are unsupported. Use --source for local Debug development.');
}

export function verifyImport(payload, configuration) {
  const result = readJson(receipt(configuration));
  checkPin(result.index);
  verifyPayload(payload, configuration, result.index);
  assert.equal(sha256(result.notices), result.inventory.noticesSha256, 'Mismatched plugin notices');
  return result;
}

function prepare() {
  const { values: options } = parseArgs({ options: {
    configuration: { type: 'string', default: 'Debug' }, source: { type: 'string' },
    'sdk-source': { type: 'string' }, 'checkout-only': { type: 'boolean' },
    test: { type: 'boolean' }, verify: { type: 'string' },
  } });
  validateOptions(options);
  const configuration = options.configuration;
  if (options.verify) {
    verifyImport(resolve(options.verify), configuration);
    return;
  }
  const cache = checkoutPlugins(options.source, options['sdk-source']);
  if (options['checkout-only']) {
    console.log(cache);
    return;
  }
  const work = mkdtempSync(join(target, 'prepare-'));
  try {
    const dir = configuration === 'Release' ? releaseCheckout(cache, work) : cache;
    const output = join(work, 'artifacts');
    const args = ['scripts/build.mjs', '--configuration', configuration, '--output', output];
    if (options.test) args.push('--test');
    execFileSync(process.execPath, args, {
      cwd: dir, stdio: 'inherit', env: { ...buildEnvironment(), CARGO_TARGET_DIR: join(dir, 'target') },
    });
    const source = join(output, 'set');
    const digest = readFileSync(join(output, 'set.sha256'), 'utf8').trim();
    const index = verifySet(source, configuration, digest);
    checkPin(index);
    const inventory = readJson(join(output, 'THIRD-PARTY.json'));
    const notices = readFileSync(join(output, 'THIRD-PARTY-NOTICES.txt'), 'utf8');
    assert(inventory.schema === 1 && inventory.packages.length && sha256(notices) === inventory.noticesSha256,
      'Missing or corrupt plugin inventory');
    const stage = join(target, 'plugin-stage', configuration);
    importSet(source, stage, configuration, digest, { dir, inventory, notices });
    console.log('Verified', index.plugins.length, 'plugins at', index.sourceCommit, 'in', stage);
  } finally {
    rmSync(work, { recursive: true, force: true, maxRetries: 3 });
  }
}

if (import.meta.main) prepare();
