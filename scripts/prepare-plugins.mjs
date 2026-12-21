import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { buildEnvironment, checkoutPlugins, readJson, root } from './lib/plugin-inputs.mjs';
import { acquireArchive, archivePin, expandArchive, readBuild, verifyMetadata } from './lib/plugin-archives.mjs';
import { compareSets, importSet, verifyPayload } from './lib/plugin-set.mjs';

const target = join(root, 'target');
const receipt = configuration => join(target, 'plugin-stage', configuration, 'receipt.json');

export function validateOptions(options, env = process.env) {
  assert(['Debug', 'Release'].includes(options.configuration), 'Use Debug or Release');
  assert(!options.test || options.configuration === 'Debug', 'Source tests require Debug');
  if (options.source !== undefined || options['sdk-source'] !== undefined) {
    assert(options.configuration === 'Debug' && !env.CI && !env.GITHUB_ACTIONS,
      'Local plugin sources are only allowed for local Debug development');
  }
  assert(!env.SUMAFILE_PLUGIN_SOURCE && !env.SUMAFILE_PLUGIN_SET,
    'Plugin environment overrides are unsupported. Use --source for local Debug development.');
}

export function verifyImport(payload, configuration) {
  const result = readJson(receipt(configuration));
  verifyMetadata(result, configuration);
  verifyPayload(payload, configuration, result.index);
  return result;
}

function buildSource(work, options) {
  const dir = checkoutPlugins(options.source, options['sdk-source']);
  const output = join(work, 'artifacts');
  const args = ['scripts/build.mjs', '--configuration', 'Debug', '--output', output];
  if (options.test) args.push('--test');
  execFileSync(process.execPath, args, {
    cwd: dir, stdio: 'inherit', env: { ...buildEnvironment(), CARGO_TARGET_DIR: join(dir, 'target') },
  });
  const record = readBuild(output, dir, 'Debug');
  verifyMetadata(record, 'Debug');
  return record;
}

async function prepare() {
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
  if (options['checkout-only']) {
    console.log(checkoutPlugins(options.source, options['sdk-source']));
    return;
  }
  mkdirSync(target, { recursive: true });
  const work = mkdtempSync(join(target, 'prepare-'));
  try {
    let build;
    if (options.source !== undefined || options['sdk-source'] !== undefined) {
      build = buildSource(work, options);
    } else {
      const entry = archivePin(configuration);
      const archive = await acquireArchive(work, entry.url, entry.sha256);
      build = expandArchive(work, configuration, archive);
      verifyMetadata(build, configuration);
      // CI exercises the source independently, but stages the reviewed bytes.
      if (options.test) {
        const local = buildSource(work, options);
        const comparison = compareSets(build.source, local.source, configuration, build.digest, local.digest);
        console.log('Recompiled plugin differences:', comparison.differences);
      }
    }
    const stage = join(target, 'plugin-stage', configuration);
    const index = importSet(build.source, stage, configuration, build.digest, build);
    console.log('Verified', index.plugins.length, 'plugins at', index.sourceCommit, 'in', stage);
  } finally {
    rmSync(work, { recursive: true, force: true, maxRetries: 3 });
  }
}

if (import.meta.main) await prepare();
