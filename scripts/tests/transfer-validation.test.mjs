import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, writeFileSync, readFileSync, renameSync, symlinkSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { sandbox, dispose, reset, windows } from '../transfer-validation/engine.mjs';
import { compare, manifest, summary, verifyCopy } from '../transfer-validation/manifest.mjs';
import { random } from '../transfer-validation/stress.mjs';
import { assess, growth, workloads, corpus, metrics } from '../transfer-validation/performance.mjs';
import { execFileSync } from 'node:child_process';
import { dimensions, pairwise } from '../transfer-validation/policy.mjs';
import { modules, settings, matrix, parse, planComparison } from '../transfer-validation/options.mjs';
import { checkSettingsPages, checkUi, rustResults } from '../transfer-validation/platform.mjs';
import { combine, failed, failure, writeReport, schema } from '../transfer-validation/report.mjs';
import { parseWorkflow } from '../lib/workflow-policy.mjs';

function fixture(t) {
  const dir = sandbox();
  t.after(() => dispose(dir));
  reset(dir);
  return [join(dir, 'in'), join(dir, 'out')];
}

test('oracle catches an equal-length edit, missing folder, rename and leaked stage', t => {
  const [a, b] = fixture(t);
  for (const root of [a, b]) {
    mkdirSync(join(root, 'empty'));
    writeFileSync(join(root, '雪'), 'abcd');
    writeFileSync(join(root, 'old'), 'content');
  }
  const original = manifest(a);
  verifyCopy(original, a, b);
  writeFileSync(join(b, '雪'), 'abce');
  rmSync(join(b, 'empty'), { recursive: true });
  renameSync(join(b, 'old'), join(b, 'new'));
  writeFileSync(join(b, 'stage'), '');
  assert.throws(
    () => verifyCopy(original, a, b),
    e => e.differences?.length === 5,
  );
  assert.throws(() => verifyCopy(original, b, a), /manifest differences/);
});

test('oracle does not recurse through a junction or symlink', t => {
  const [a, b] = fixture(t);
  symlinkSync(a, join(b, 'link'), windows ? 'junction' : 'dir');
  writeFileSync(join(a, 'outside'), 'a');
  assert.equal(manifest(b).size, 1);
  assert.equal(manifest(b).get('link').kind, 'link');
});

test('bench inputs and generated failure traces replay from a seed', t => {
  const [a, b] = fixture(t);
  const first = random(2026),
    next = random(2026);
  for (let i = 0; i < 500; i++) assert.equal(first(1234), next(1234));
  for (const path of [a, b]) corpus(path, ['mixed', 8, -1], 123);
  const expected = manifest(a);
  compare(expected, manifest(b));
  assert.equal(summary(expected).files, 8);
  assert.equal(workloads('extended').find(([name]) => name === 'large')[2], 8 * 1024 ** 3);
});

test('same-run paired timing rejects missing data and resists a slow outlier', () => {
  const pairs = values => values.map(candidate => ({ candidate, baseline: 1 }));
  assert.throws(() => assess([]));
  assert.throws(() => assess(pairs([1, 1, NaN])));
  assert.equal(assess(pairs([1, 1, 10])).warn, false);
  assert.equal(assess(pairs([1.1, 1.1, 1.1])).warn, true);
  assert.equal(assess(pairs([1.3, 1.3, 1.3])).severe, true);
  assert.equal(assess(pairs([1, 1.3, 1.3])).severe, false);
});

test('time parser requires the real libtest measurement', () => {
  assert.throws(() => metrics('test result: ok'));
  const result = metrics(
    'SUMAFILE_PAIR_SECONDS 2.5\r\nSUMAFILE_PHASE_NS verify 123\nSUMAFILE_FIRST_PUBLICATION_SECONDS 0.25',
  );
  assert.equal(result.firstPublish, 0.25);
  assert.equal(result.phaseNs.verify, 123);
  assert.equal(result.seconds, 2.5);
  assert.equal(result.firstDispatch, null);
});

test('a retained handle leak fails independently of memory', () => {
  const samples = Array.from({ length: 8 }, (_, i) => ({ handles: i * 20, privateBytes: 100, threads: 3 }));
  assert.throws(() => growth(samples), /handles/);
  assert.throws(() => growth([]));
});

test('every combination of two policy field values occurs in a real row', () => {
  const fields = Object.keys(dimensions);
  assert.equal(fields.length, 25);
  const rows = pairwise(1337);
  assert.deepEqual(rows, pairwise(1337));
  for (let i = 0; i < fields.length; i++)
    for (let j = i + 1; j < fields.length; j++) {
      const a = fields[i],
        b = fields[j];
      for (const x of dimensions[a])
        for (const y of dimensions[b])
          assert(
            rows.some(row => row[a] === x && row[b] === y),
            a + '=' + x + ', ' + b + '=' + y,
          );
    }
});

test('full profiles partition all 16 modules exactly once, including benchmark dependencies', () => {
  assert.equal(new Set(modules).size, 16);
  for (const profile of ['comprehensive', 'extreme', 'release']) {
    const options = settings({ profile });
    assert.deepEqual(
      matrix(options).include.flatMap(x => x.modules),
      modules,
    );
    for (const item of matrix(options).include)
      assert.deepEqual(
        parse(['--group', item.group], { SF_VALIDATION_OPTIONS: JSON.stringify(options) }).options.modules,
        item.modules,
      );
  }
  assert.deepEqual(settings({ modules: 'performance-regression' }).modules, [
    'benchmark',
    'performance-regression',
  ]);
  assert.equal(matrix(settings()).include.length, 1);
  assert.equal(settings({ profile: 'standard' }).modules.length, 15);
  assert.equal(settings({ seed: '0' }).seed, 0);
  assert.equal(settings({ seed: '' }, 4294967295).seed, 4294967295);
  for (const input of [
    { modules: 'bogus' },
    { modules: [] },
    { profile: '__proto__' },
    { runs: 0 },
    { cases: '23.4' },
    { seed: -1 },
    { seed: 4294967296 },
    { seconds: 14401 },
    { sweeps: 26 },
    { filesystem: 'C:' },
    { size: 'infinite' },
    { baseline: '--help' },
    { modules: 'performance-regression', runs: 2 },
    { driver: 'arbitrary' },
    { strict: 'no' },
  ])
    assert.throws(() => settings(input));
  assert.throws(() => parse(['--modules', 'integrity', '--group', 'host'], {}));
});

test('working tree comparisons require an explicit local paired run', () => {
  const args = ['--modules', 'performance-regression', '--working-tree'];
  assert.equal(parse(args, {}).workingTree, true);
  assert.throws(() => parse(args, { GITHUB_ACTIONS: 'true' }));
  assert.throws(() => parse([...args, '--baseline', 'HEAD^'], {}));
  assert.throws(() => parse(['--modules', 'benchmark', '--working-tree'], {}));
});

function planFixture(t) {
  const [dir] = fixture(t);
  // Pin the plan to a known, disposable revision even when run outside Git.
  const git = (...args) => execFileSync('git', args, { cwd: dir, encoding: 'utf8' }).trim();
  git('init', '--quiet', '--object-format=sha1');
  const commit = message => git('-c', 'user.name=Transfer fixture', '-c', 'user.email=fixture@example.test',
    '-c', 'commit.gpgsign=false', 'commit', '--quiet', '--allow-empty', '-m', message);
  commit('Validation fixture\n\nparent ' + 'f'.repeat(40));
  return { dir, git, commit };
}

test('a local working-tree plan compares with HEAD on the first and subsequent commits', t => {
  const { dir, git, commit } = planFixture(t);
  const parsed = parse(['--plan', '--strict', '--modules', 'performance-regression', '--working-tree'], {});
  for (let revision = 0; revision < 2; revision++) {
    if (revision) commit('Next release');
    const { options } = planComparison(parsed.options, dir, parsed.workingTree);
    assert.equal(options.baseline, git('rev-parse', 'HEAD'));
    assert.deepEqual(options.modules, ['benchmark', 'performance-regression']);
    assert.equal(parsed.options.baseline, 'HEAD^');
  }
});

test('first release verifies all candidate workloads and omits only the unavailable comparison', t => {
  const { dir, git, commit } = planFixture(t);
  const release = settings({ profile: 'release' });
  const first = planComparison(release, dir);
  assert.match(first.notice, /root commit/);
  assert.deepEqual(first.options.modules, modules.filter(id => id !== 'performance-regression'));
  assert.deepEqual(matrix(first.options).include.find(job => job.group === 'performance').modules, ['benchmark']);
  assert.throws(() => planComparison({ ...release, strict: true }, dir), /explicit baseline/);
  const explicit = { ...release, baseline: 'e'.repeat(40) };
  assert.deepEqual(planComparison(explicit, dir), { options: explicit });
  commit('Second revision');
  assert.deepEqual(planComparison(release, dir), { options: release });
  const shallow = join(dir, '..', 'shallow');
  git('clone', '--quiet', '--no-local', '--depth=1', '.', shallow);
  assert.deepEqual(planComparison(release, shallow), { options: release });
});

test('GitHub plan passes bounded numeric options as data and pins the revision', t => {
  const { dir, git } = planFixture(t);
  const file = join(dir, 'plan');
  const revision = git('rev-parse', 'HEAD');
  execFileSync(process.execPath, [join(import.meta.dirname, '../transfer-validation/ci.mjs'), 'plan'], {
    cwd: dir,
    env: {
      ...process.env,
      GITHUB_OUTPUT: file,
      GITHUB_STEP_SUMMARY: join(dir, 'summary'),
      GITHUB_EVENT_NAME: 'workflow_dispatch',
      SF_PROFILE: 'extreme',
      SF_STRICT: 'true',
      SF_MODULES: 'faults,benchmark,performance-regression',
      SF_RUNS: '4',
      SF_CASES: '200',
      SF_SWEEPS: '2',
      SF_SEED: '0',
      SF_SECONDS: '123',
      SF_SIZE: 'small',
      SF_FILESYSTEM: 'exfat',
      SF_BASELINE: 'f'.repeat(40),
    },
  });
  const lines = Object.fromEntries(
    readFileSync(file, 'utf8')
      .trim()
      .split(/\r?\n/)
      .map(line => line.split('=')),
  );
  assert.equal(lines.skip, 'false');
  assert.equal(lines.sha, revision);
  const result = JSON.parse(lines.options);
  assert.deepEqual(result, {
    profile: 'extreme',
    modules: ['faults', 'benchmark', 'performance-regression'],
    seed: 0,
    runs: 4,
    strict: true,
    cases: 200,
    seconds: 123,
    sweeps: 2,
    filesystem: 'exfat',
    size: 'small',
    baseline: 'f'.repeat(40),
  });
  assert.deepEqual(JSON.parse(lines.matrix), matrix(result));
});

test('missing, duplicate, stale, failed, foreign and empty groups cannot pass a gate', () => {
  const options = settings({ modules: 'integrity,policy,ui' }),
    sha = 'a'.repeat(40);
  const parts = matrix(options).include.map(({ group, modules }) => ({
    group,
    modules,
    schema,
    sha,
    provider: 'github-hosted',
    options: { ...options, modules },
    tests: modules.map(module => ({ module, name: 'verified', passed: true })),
    warnings: [],
    resources: [],
    performance: [],
  }));
  const run = p => failed(combine(options, sha, p));
  assert(!run(parts));
  assert(run(parts.slice(1)));
  assert(run([...parts, parts[0]]));
  for (const change of [
    { tests: [] },
    { tests: parts[0].tests.slice(1) },
    { sha: 'b'.repeat(40) },
    { schema: 333 },
    { options: { ...parts[0].options, seed: 1 } },
    { provider: 'hardware' },
    { tests: [...parts[0].tests, failure('policy', 'error', 'x')] },
  ])
    assert(run([{ ...parts[0], ...change }, parts[1]]));
  const hardware = parts.map(p => ({ ...p, provider: 'hardware' }));
  assert(!failed(combine(options, sha, hardware, 'hardware')));
});

test('reports retain replay seed, details, integrity failures, history and escaped markup', t => {
  const [dir] = fixture(t);
  const options = settings({ modules: 'randomized', seed: 9090 });
  const error = Object.assign(new Error('<script>alert("bad")</script>'), {
    reproduction: { seed: 99, steps: 1 },
  });
  const item = failure('randomized', 'bad <xml> & "data"', error);
  writeReport(
    dir,
    {
      schema,
      options,
      modules: options.modules,
      tests: [item],
      sha: 'b'.repeat(40),
      warnings: [],
      provider: 'local',
      resources: [{ module: 'resources', sequence: 2 }],
      performance: [{ name: 'tiny', side: 'candidate', seconds: 3 }],
    },
    [{ runSha: 'a'.repeat(40), name: 'previous' }],
  );
  const get = path => readFileSync(join(dir, path), 'utf8');
  assert.equal(JSON.parse(get('Report.json')).status, 'failed');
  assert.equal(JSON.parse(get('IntegrityReport.json')).tests[0].reproduction.seed, 99);
  assert.match(get('Summary.md'), /FAIL/);
  assert.match(get('JUnit.xml'), /failures="1"/);
  assert.match(get('JUnit.xml'), /&lt;xml&gt; &amp; &quot;data&quot;/);
  assert(!get('Report.html').includes('<script>alert'));
  assert.match(get('PerformanceHistory.csv'), /previous/);
  assert.match(get('ResourceUsage.csv'), /resources/);
  assert.deepEqual(parse(['--replay', join(dir, 'FailureReproduction.json')], {}).options, options);
});

test('a successful process without actual Rust or UI coverage is insufficient', () => {
  assert.throws(() => rustResults('test result: ok. 0 passed; 0 failed; 0 ignored'));
  const one = 'test fixture::copy ... ok\r\ntest result: ok. 1 passed; 0 failed; 0 ignored';
  assert.throws(() => rustResults(one, ['fixture::copy', 'missing::move']), /no passing/);
  assert.deepEqual(rustResults(one, ['fixture::copy']).names, ['fixture::copy']);
  assert.throws(() => rustResults('test result: ok. 2 passed; 0 failed; 0 ignored\ntest result: FAILED.'));
  assert.deepEqual(rustResults('test result: ok. 2 passed; 0 failed; 1 ignored'), { passed: 2, ignored: 1 });
  assert.throws(() => checkUi({ passed: true, results: [] }, 'with'), /transfer-policy-controls/);
  assert.throws(() =>
    checkUi(
      { passed: true, results: [{ scenario: 'transfer-policy-controls', fields: 24, passed: true }] },
      'none',
    ),
  );
});

test('a successful UI report still needs a live Settings search in the requested plugin mode', () => {
  const controls = { scenario: 'transfer-policy-controls', fields: 25, optionHelp: true, passed: true };
  assert.throws(() => checkUi({ passed: true, results: [{ ...controls, optionHelp: false }] }, 'none'),
    /transfer-policy-controls optionHelp/);
  const check = (settings, mode = 'none') => () => checkUi({
    passed: true, results: [controls, { scenario: 'plugins', mode }, { scenario: 'settings-pages', ...settings }],
  }, 'none');
  assert.throws(check({}, 'with'), /plugins mode/);
  assert.throws(check({ actionsWrapped: true }), /settings-pages searchRecovery/);
  assert.throws(check({ searchRecovery: true }), /settings-pages actionsWrapped/);
});

test('the Settings report includes the checked pages, an import round trip and both file orderings', () => {
  const good = {
    searchRecovery: true,
    actionsWrapped: true,
    pages: ['Diagnostics', 'Backup', 'Appearance', 'Behavior', 'Transfers'],
    settingsFile: { exportedLength: 1024, applied: 2, undone: true },
    numberedNames: { serviceSorted: true, byValue: ['a2', 'a10'], byCharacter: ['a10', 'a2'] },
  };
  checkSettingsPages(good);
  assert.throws(() => checkSettingsPages({ ...good, pages: good.pages.slice(1) }), /Diagnostics/);
  for (const change of [{ exportedLength: 0 }, { applied: 0 }, { undone: false }]) {
    assert.throws(() => checkSettingsPages({ ...good, settingsFile: { ...good.settingsFile, ...change } }), /import/);
  }
  for (const change of [{ serviceSorted: false }, { byValue: ['a2'] }, { byValue: good.numberedNames.byCharacter },
    { byValue: good.numberedNames.byCharacter, byCharacter: good.numberedNames.byValue }]) {
    assert.throws(() => checkSettingsPages({ ...good, numberedNames: { ...good.numberedNames, ...change } }),
      /service-backed|sorting/);
  }
});

test('validation is read-only on hosted jobs and blocks release packaging', () => {
  const read = name => parseWorkflow(readFileSync('.github/workflows/' + name + '.yml', 'utf8'));
  const workflow = read('transfer-validation'),
    release = read('release');
  assert.deepEqual(workflow.permissions, { contents: 'read', actions: 'read' });
  assert.deepEqual(workflow.on.push.branches, ['main']);
  assert.deepEqual(workflow.on.pull_request.branches, ['main']);
  assert.equal(workflow.jobs.plan.steps[0].with.ref, "${{ github.event_name == 'schedule' && 'main' || github.sha }}");
  assert.equal(workflow.on.schedule.length, 2);
  assert.equal(workflow.jobs.validate['runs-on'], 'windows-2025');
  assert.equal(workflow.jobs.validate.strategy['fail-fast'], false);
  assert.deepEqual(workflow.jobs.report.needs, ['plan', 'validate']);
  assert.equal(release.jobs['transfer-validation'].uses, './.github/workflows/transfer-validation.yml');
  assert.equal(release.jobs['transfer-validation'].with.profile, 'release');
  assert(release.jobs.build.needs.includes('transfer-validation'));
});
