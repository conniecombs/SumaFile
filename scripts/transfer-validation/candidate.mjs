// Replay the local release-profile roster against two fixed files. The
// validation drivers are test programs, not part of the installed payload.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { lstatSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { qualificationSource } from '../lib/qualification-source.mjs';
import { checks } from './checks.mjs';
import { root } from './engine.mjs';
import { checkRustFilters } from './filesystem.mjs';
import { validDrivers, validSource } from './inputs.mjs';
import { candidateModules, settings } from './options.mjs';
import { growth } from './performance.mjs';
import { ipcEvidence } from './platform.mjs';
import { pairwise } from './policy.mjs';
import { schema } from './report.mjs';

// The module list comes from this checkout. Never invoke a test callback,
// executable, or path from a saved report.
export async function candidateCases(options) {
  const expected = [];
  for (const module of candidateModules) {
    const count = expected.length;
    await checks[module]({
      options,
      test: name => expected.push({ module, name }),
      service: (name, filters) => expected.push({ module, name, rust: true, filters }),
      cargo: (name, args, filters) => expected.push({ module, name, rust: true, filters }),
    });
    assert(expected.length > count, 'empty candidate suite ' + module);
  }
  return expected;
}

const positive = value => Number.isSafeInteger(value) && value > 0;

function checkRust(details, filters) {
  assert(positive(details?.passed) && Number.isSafeInteger(details.ignored) && details.ignored >= 0,
    'missing Rust counters');
  if (!filters) return;
  const { names } = details;
  assert(Array.isArray(names) && names.length === details.passed && new Set(names).size === names.length
    && names.every(name => typeof name === 'string' && name.length), 'invalid Rust case list');
  checkRustFilters(names, filters);
}

function checkSamples(rows, details) {
  assert(Array.isArray(rows) && rows.length === 8 && details?.cycles === 45, 'incomplete resource run');
  for (const [index, row] of rows.entries()) {
    assert(row.module === 'resources' && row.sequence === 10 + index * 5
      && Number.isFinite(row.elapsedMs) && row.elapsedMs > (rows[index - 1]?.elapsedMs ?? 0)
      && positive(row.privateBytes) && positive(row.handles) && positive(row.threads),
    'missing or out-of-order resource sample');
  }
  assert.deepEqual(details.retained, growth(rows), 'resource summary differs from the samples');
}

export async function checkCandidate(report, trx, source) {
  assert(report?.schema === schema && report.group === 'local' && report.provider === 'local'
    && report.status === 'passed' && !report.workingTree, 'expected a local candidate transfer run');
  assert(validSource(report.source, report.sha), 'invalid transfer source');
  assert.deepEqual(report.source, source, 'different transfer checkout');
  const options = settings({ profile: 'release', modules: 'candidate', seed: report.options?.seed });
  assert.deepEqual(report.options, options, 'expected release-profile core and IPC options');
  assert.deepEqual(report.modules, candidateModules, 'incomplete transfer modules');
  assert(validDrivers(report) && report.drivers.service.origin === 'cargo', 'expected locally built drivers');
  assert.deepEqual(report.warnings, [], 'unexpected validation warnings');
  const expected = await candidateCases(options);
  const policies = pairwise(options.seed);
  const ipc = ipcEvidence(trx);
  let transitions = 0, policyIndex = 0;
  assert(Array.isArray(report.tests) && report.tests.length === expected.length, 'incomplete transfer cases');
  for (const [index, test] of expected.entries()) {
    const row = report.tests[index];
    assert(row?.module === test.module && row.name === test.name && row.passed === true
      && Number.isFinite(row.ms) && row.ms >= 0 && !Object.hasOwn(row, 'error'), 'invalid case ' + test.name);
    const { details } = row;
    if (test.rust) checkRust(details, test.filters);
    if (row.module === 'randomized') {
      assert.deepEqual(details, { seed: (options.seed + transitions) >>> 0, steps: 100 }, 'randomized batch mismatch');
      transitions += details.steps;
    }
    if (row.module === 'policy' && row.name.startsWith('pairwise policy '))
      assert.deepEqual(details?.settings, policies[policyIndex++], 'different policy inputs');
    if (row.module === 'resources') checkSamples(report.resources, details);
    if (row.module === 'ipc') assert.deepEqual(details, ipc, 'different IPC test results');
  }
  assert.equal(transitions, options.cases);
  assert.equal(policyIndex, policies.length);
  return { cases: expected.length, seed: options.seed, transitions, policies: policyIndex,
    crashSweeps: options.sweeps, drivers: report.drivers, ipc };
}

function read(directory, name) {
  const file = join(directory, name);
  const stat = lstatSync(file);
  assert(stat.isFile() && stat.size > 0 && stat.size <= 64 * 1024 * 1024, 'invalid candidate file ' + name);
  return readFileSync(file);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  assert.equal(process.argv.length, 3, 'supply one transfer results folder');
  const bytes = read(process.argv[2], 'Report.json');
  const trx = read(process.argv[2], 'transfers.trx');
  const proof = await checkCandidate(JSON.parse(bytes), trx, qualificationSource(root));
  console.log(JSON.stringify({ sha256: createHash('sha256').update(bytes).digest('hex'), ...proof }));
}
