import test from 'node:test';
import assert from 'node:assert/strict';
import { candidateCases, checkCandidate } from '../transfer-validation/candidate.mjs';
import { crashCoverageCases } from '../transfer-validation/filesystem.mjs';
import { candidateModules, groups, parse } from '../transfer-validation/options.mjs';
import { growth } from '../transfer-validation/performance.mjs';
import { ipcEvidence } from '../transfer-validation/platform.mjs';
import { pairwise } from '../transfer-validation/policy.mjs';
import { schema } from '../transfer-validation/report.mjs';

const source = { head: '1'.repeat(40), files: 10, sha256: '2'.repeat(64) };
const trx = Buffer.from('<Counters total="6" passed="6"/>' + [
  'InterleavedTransfersDoNotConsumeEachOthersReplies', 'LateDuplicateAndOutOfOrderUpdatesCannotInflateRetryTotals',
  'NamedPipeJsonClientTests', 'FrameCodecTests',
  'SharedPilotRejectsLegacyTransferFramesBeforeDispatch(copy_with_progress)',
  'SharedPilotRejectsLegacyTransferFramesBeforeDispatch(move_with_progress)',
].map(name => '<UnitTestResult testName="' + name + '" outcome="Passed"/>').join(''));

async function fixture() {
  const { options } = parse(['--profile', 'release', '--modules', 'candidate', '--seed', '4294967295'], {});
  const resources = Array.from({ length: 8 }, (_, i) => ({
    module: 'resources', sequence: 10 + 5 * i, elapsedMs: 100 + i, privateBytes: 8192, handles: 16, threads: 4,
  }));
  const policies = pairwise(options.seed);
  let steps = 0;
  const tests = (await candidateCases(options)).map(({ module, name, rust, filters }) => {
    let details;
    if (rust) {
      const names = filters?.map(filter => crashCoverageCases.includes(filter) ? filter : filter + 'test');
      details = { names, passed: names?.length ?? 1, ignored: 0 };
    }
    if (module === 'ipc') details = ipcEvidence(trx);
    if (module === 'randomized') {
      details = { seed: (options.seed + steps) >>> 0, steps: 100 };
      steps += 100;
    }
    if (name.startsWith('pairwise policy ')) details = { settings: policies.shift() };
    if (module === 'resources') details = { cycles: 45, retained: growth(resources) };
    return { module, name, passed: true, ms: 10, details };
  });
  return {
    schema, group: 'local', provider: 'local', status: 'passed', source, sha: source.head,
    options, modules: options.modules, tests, resources, warnings: [],
    drivers: { service: { origin: 'cargo', sha256: 'a'.repeat(64) }, ipc: { origin: 'cargo', sha256: 'b'.repeat(64) } },
  };
}

test('candidate uses release core and IPC cases without requesting optional volumes or network access', async () => {
  const report = await fixture();
  assert.deepEqual(candidateModules, [...groups.core, 'ipc']);
  const proof = await checkCandidate(report, trx, source);
  assert.equal(proof.cases, report.tests.length);
  assert.equal(proof.transitions, 10000);
  assert.equal(proof.crashSweeps, 3);
  assert.equal(proof.ipc.passed, 6);
  assert.equal(proof.ipc.trxSha256.length, 64);
});

test('candidate rejects unrelated sources, provided drivers, weaker options and substituted IPC rows', async () => {
  const report = await fixture();
  await assert.rejects(checkCandidate(report, trx, { ...source, files: 11 }), /checkout/);
  await assert.rejects(checkCandidate(report, Buffer.concat([trx, Buffer.from(' ')]), source), /IPC/);
  await assert.rejects(checkCandidate({ ...report, status: 'failed' }, trx, source), /local candidate/);
  const drivers = structuredClone(report.drivers);
  drivers.service.origin = 'provided';
  await assert.rejects(checkCandidate({ ...report, drivers }, trx, source), /locally built/);
  const options = { ...report.options, sweeps: 1 };
  await assert.rejects(checkCandidate({ ...report, options }, trx, source), /release-profile/);
});

test('candidate requires the mutation audit and each recovery parser group', async () => {
  const report = await fixture();
  const coverage = report.tests.find(row => row.name.startsWith('crash point coverage'));
  const audit = 'every_change_to_the_file_system_has_a_crash_point_before_it';
  assert(coverage.details.names.includes(audit));
  coverage.details.names[coverage.details.names.indexOf(audit)] = audit + '_unrelated';
  await assert.rejects(checkCandidate(report, trx, source), /no passing Rust test matched/);
  coverage.details.names = [...crashCoverageCases];
  const parsers = report.tests.find(row => row.name.startsWith('recovery journal'));
  parsers.details.names = parsers.details.names.filter(name => !name.startsWith('open_list::'));
  parsers.details.passed = parsers.details.names.length;
  await assert.rejects(checkCandidate(report, trx, source), /open_list::/);
});

test('candidate checks every case, Rust suite, policy, generated batch and raw resource sample', async () => {
  const report = await fixture();
  const mutations = [
    r => r.tests.pop(),
    r => { r.tests[0] = r.tests[1]; },
    r => { r.tests.at(-1).passed = false; },
    r => { r.tests.find(t => t.details?.names).details.names[0] = 'unrelated'; },
    r => { r.tests.find(t => t.module === 'randomized').details.steps--; },
    r => { r.tests.find(t => t.details?.settings).details.settings = {}; },
    r => { r.resources[1].sequence++; },
    r => { r.resources.at(-1).threads = r.resources.at(-2).threads = 5; },
  ];
  for (const change of mutations) {
    const edited = structuredClone(report);
    change(edited);
    await assert.rejects(checkCandidate(edited, trx, source), String(change));
  }
});
