import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, writeFileSync, readFileSync, renameSync, symlinkSync, rmSync, utimesSync } from 'node:fs';
import { join } from 'node:path';
import { sandbox, dispose, reset, validationTarget, windows } from '../transfer-validation/engine.mjs';
import { compare, manifest, summary, verifyCopy } from '../transfer-validation/manifest.mjs';
import { random } from '../transfer-validation/stress.mjs';
import { assess, growth, workloads, corpus, metrics } from '../transfer-validation/performance.mjs';
import { execFileSync } from 'node:child_process';
import { dimensions, pairwise } from '../transfer-validation/policy.mjs';
import { modules, settings, matrix, parse, planComparison } from '../transfer-validation/options.mjs';
import { checkIpcResults, checkSettingsPages, checkUi, ipcTestFilter } from '../transfer-validation/platform.mjs';
import {
  filesystem, filesystemCases, physicalMediaResults, rustResults, virtualDiskResults,
} from '../transfer-validation/filesystem.mjs';
import { combine, failed, failure, writeReport, schema } from '../transfer-validation/report.mjs';
import { parseWorkflow } from '../lib/workflow-policy.mjs';
import { qualificationSource } from '../lib/qualification-source.mjs';
import { startInputs } from '../transfer-validation/inputs.mjs';

test('a shared Cargo target keeps separate incremental builds for each checkout', () => {
  const one = join(process.cwd(), 'first checkout'), two = join(process.cwd(), 'other checkout');
  const shared = join(process.cwd(), 'work area');
  const target = validationTarget(one, shared);
  assert.notEqual(target, validationTarget(two, shared));
  assert.equal(target, validationTarget(one, join('..', 'work area')));
  assert.equal(target, validationTarget(join(one, '.'), shared));
  assert.ok(target.startsWith(join(shared, 'build-')));
  assert.equal(validationTarget(one, 'target'), join(one, 'target'));
  assert.equal(validationTarget(one, join(one, 'target')), join(one, 'target'));
});

test('IPC evidence requires the two distinct service refusal results and no skips', () => {
  const row = name => '<UnitTestResult testName="' + name + '" outcome="Passed"/>';
  const frame = method => row('SharedPilotRejectsLegacyTransferFramesBeforeDispatch(' + method + ')');
  const copy = frame('copy_with_progress'), move = frame('move_with_progress');
  const other = ['InterleavedTransfersDoNotConsumeEachOthersReplies',
    'LateDuplicateAndOutOfOrderUpdatesCannotInflateRetryTotals', 'NamedPipeJsonClientTests', 'FrameCodecTests']
    .map(row).join('');
  const report = '<Counters total="6" passed="6"/>' + other + copy + move;
  assert.deepEqual(checkIpcResults(report), { passed: 6 });
  assert.throws(() => checkIpcResults(report.replace(move, copy)), /legacy frame/);
  assert.throws(() => checkIpcResults(report.replace(move, move.replace('Passed', 'NotExecuted'))), /failed .NET result rows/);
  assert.throws(() => checkIpcResults(report.replaceAll('="6"', '="7"')), /incomplete/);
  assert.throws(() => checkIpcResults(report.replace(copy, frame('copy_with_progress move_with_progress'))), /ambiguous/);
  assert.throws(() => checkIpcResults(report.replace('total="6"', 'total="7"')), /incomplete/);
  const staged = 'SimpleFile.Tests.BackgroundEngineTests.SavedTransfersRejectNewStreamsAndHardLinksBeforeArchiving';
  assert.throws(() => checkIpcResults(report.replaceAll('="6"', '="7"') + row(staged)), /staged production/);
  assert.match(ipcTestFilter, /^\(FullyQualifiedName~Transfer\|.*\)&FullyQualifiedName!~SimpleFile\.Tests\.BackgroundEngineTests\.$/);
});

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

test('checkout checks ignore only the new report directory while detecting edited or added inputs', t => {
  const { dir, git, commit } = planFixture(t);
  const input = join(dir, 'input.txt');
  writeFileSync(input, 'original');
  git('add', 'input.txt');
  commit('Tracked test input');
  const before = qualificationSource(dir);
  const out = join(dir, 'evidence');
  const run = startInputs(dir, out);
  writeFileSync(join(out, 'Partial.json'), '{}');
  assert.deepEqual(run.source, before);
  run.verify();
  assert.throws(() => startInputs(dir, out), /EEXIST/);
  writeFileSync(input, 'modified');
  assert.throws(run.verify, /Checkout changed/);
  writeFileSync(input, 'original');
  writeFileSync(join(dir, 'evidence-other'), 'extra');
  assert.throws(run.verify, /Checkout changed/);
});

test('transfer evidence detects a changed prebuilt driver outside the checkout and keeps its path private', t => {
  const { dir } = planFixture(t);
  const [external] = fixture(t);
  writeFileSync(join(dir, 'source.txt'), 'unchanged');
  const path = join(external, 'service.exe');
  writeFileSync(path, 'original');
  const run = startInputs(dir, join(dir, 'reports'));
  run.track('service', path, 'provided');
  assert.deepEqual(Object.keys(run.drivers.service), ['origin', 'sha256']);
  assert.equal(run.drivers.service.origin, 'provided');
  run.verify();
  writeFileSync(path, 'modified');
  assert.throws(run.verify, /service driver changed/);
});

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
  const source = { head: sha, files: 2000, sha256: 'f'.repeat(64) };
  const parts = matrix(options).include.map(({ group, modules }) => ({
    group,
    modules,
    schema,
    sha,
    source,
    status: 'passed',
    drivers: group === 'core' ? { service: { origin: 'cargo', sha256: '1'.repeat(64) } } : {},
    provider: 'github-hosted',
    options: { ...options, modules },
    tests: modules.map(module => ({ module, name: 'verified', passed: true })),
    warnings: [],
    resources: [],
    performance: [],
  }));
  const run = p => failed(combine(options, sha, p));
  assert(!run(parts));
  assert.deepEqual(combine(options, sha, parts).source, source);
  assert(run(parts.slice(1)));
  assert(run([...parts, parts[0]]));
  assert(run([...parts, { ...parts[0], group: 'unknown' }]));
  for (const change of [
    { tests: [] },
    { status: 'failed' },
    { drivers: {} },
    { drivers: { service: { origin: 'provided', sha256: '1'.repeat(64) } } },
    { tests: parts[0].tests.slice(1) },
    { sha: 'b'.repeat(40) },
    { source: undefined },
    { source: { ...source, sha256: '0'.repeat(64) } },
    { source: { ...source, files: source.files + 1 } },
    { schema: 333 },
    { options: { ...parts[0].options, seed: 1 } },
    { provider: 'hardware' },
    { tests: [...parts[0].tests, failure('policy', 'error', 'x')] },
  ])
    assert(run([{ ...parts[0], ...change }, parts[1]]));
  for (const mismatch of [{ head: 'c'.repeat(40) }, { files: 0 }, { files: '2000' }, { sha256: 'bad' }])
    assert(run(parts.map(p => ({ ...p, source: { ...source, ...mismatch } }))));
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

function rustLog(names) {
  return [
    ...names.map(name => 'test ' + name + ' ... ok'),
    'test result: ok. ' + names.length + ' passed; 0 failed; 0 ignored',
  ].join('\r\n');
}

test('filesystem qualification requires exact passing cases from every selected Rust group', () => {
  const { ntfs, fat32, exfat, refs } = filesystemCases;
  assert.deepEqual(fat32, exfat);
  for (const disk of [fat32, refs]) {
    for (const filter of ['journal::', '::crash::', 'interrupted::', 'open_list::', 'on_the_test_drive::'])
      assert(disk.some(name => name.includes(filter)), 'missing filesystem filter ' + filter);
    assert(disk.some(name => name.endsWith('replacement_records_use_the_test_volumes_native_layout')));
    assert(disk.some(name => name.endsWith('verified_moves_round_trip_across_volumes')));
  }
  assert(fat32.includes('file_ops::metadata_preserve::tests::fat_metadata::an_ea_and_a_stream_copied_to_a_drive_without_streams_or_eas'));
  assert(fat32.includes('progress::fidelity::a_download_needs_consent_on_a_drive_without_streams_or_eas'));
  assert(!refs.some(name => name.includes('drive_without_streams_or_eas')));
  for (const required of [ntfs, fat32, refs]) {
    assert(required.includes('progress::fidelity::on_the_test_drive::verified_copy_replace_and_move_keep_bytes_and_attributes'));
    const complete = rustLog(required.slice(0, 2)) + '\r\n' + rustLog(required.slice(2));
    assert.deepEqual(rustResults(complete, required).names, required);
    assert.throws(() => rustResults(complete + '\ntest unrelated ... ok', required), /pass counts disagree/);
    for (const missing of required) {
      const partial = rustLog(required.filter(name => name !== missing));
      const skipped = 'test ' + missing + ' ... ignored\ntest result: ok. 0 passed; 0 failed; 1 ignored';
      for (const misleading of ['filter: ' + missing, skipped, rustLog([missing + '_other'])])
        assert.throws(() => rustResults(partial + '\n' + misleading, required), /no passing Rust test/);
    }
  }
});

test('virtual disk evidence must identify exactly one matching completed filesystem', () => {
  for (const fs of ['fat32', 'exfat', 'refs']) {
    const cases = filesystemCases[fs];
    const log = rustLog(cases);
    const marker = '\r\nSUMAFILE_FILESYSTEM_VERIFIED ' + fs + '\r\n';
    assert.equal(virtualDiskResults(log + marker, fs).filesystem, fs);
    for (const invalid of [log, marker + log, log + marker + marker, log + marker.replace(fs, 'ntfs')])
      assert.throws(() => virtualDiskResults(invalid, fs), /expected completion/);
    assert.throws(() => virtualDiskResults(rustLog(cases.slice(1)) + marker, fs), /no passing Rust test/);
  }
  const log = rustLog(filesystemCases.refs) + '\nSUMAFILE_FILESYSTEM_VERIFIED refs';
  assert.equal(virtualDiskResults(log + '-dev-drive', 'refs', true).devDrive, true);
  assert.throws(() => virtualDiskResults(log + '-dev-drive', 'refs'), /expected completion/);
  assert.throws(() => virtualDiskResults(log, 'refs', true), /expected completion/);
});

test('filesystem selection runs only the requested local volumes', { skip: !windows }, async () => {
  for (const selected of ['ntfs', 'fat32', 'exfat', 'refs', 'all']) {
    const flags = selected === 'all' ? ['--refs-dev-drive'] : [];
    const options = parse(['--modules', 'filesystem', '--filesystem', selected, ...flags], {}).options;
    const ran = [];
    await filesystem({
      dir: 'fixture',
      options,
      test: (_name, run) => run(),
      command: (_program, args) => args.at(-1).includes('GetLogicalDrives') ? 'C:\\\r\nT:\\\r\n' : 'NTFS',
      service: (_name, filters, env, skip) => {
        assert.deepEqual(filters, ['progress::fidelity::', ...filesystemCases.ntfs]);
        assert.equal(env.SUMAFILE_EFS, 'required');
        assert(skip.some(name => name.includes('drive_without_streams_or_eas')));
        assert(skip.some(name => name.includes('on_a_real_share')));
        ran.push('ntfs');
      },
      powershell: (script, args, env) => {
        const fs = args[1];
        assert.equal(script, '../test-on-filesystem.ps1');
        const extra = selected === 'all' && fs === 'refs' ? ['-DevDrive'] : [];
        assert.deepEqual(args, ['-FileSystem', fs, '-Letter', 'S', ...extra]);
        assert.equal(env.SUMAFILE_CRASH_SWEEPS, String(options.sweeps));
        ran.push(fs);
        const mode = extra.length ? 'refs-dev-drive' : fs;
        return rustLog(filesystemCases[fs]) + '\nSUMAFILE_FILESYSTEM_VERIFIED ' + mode;
      },
    });
    assert.deepEqual(ran, selected === 'all' ? ['ntfs', 'fat32', 'exfat', 'refs'] : [selected]);
  }
});

test('Dev Drive formatting requires a ReFS target and an explicit boolean', () => {
  const args = ['--modules', 'filesystem', '--refs-dev-drive', '--filesystem'];
  assert.equal(parse([...args, 'refs'], {}).options['refs-dev-drive'], true);
  assert.throws(() => parse([...args, 'exfat'], {}), /requires ReFS/);
  assert.throws(() => parse(['--modules', 'operations', '--refs-dev-drive'], {}), /requires ReFS/);
  assert.throws(() => settings({ modules: 'filesystem', 'refs-dev-drive': 'false' }), /must be boolean/);
});

test('physical tests require fresh explicit local selection and never replay a saved drive', () => {
  const args = ['--modules', 'filesystem', '--filesystem', 'ntfs', '--media-drive'];
  const { options } = parse([...args, 'f'], {});
  assert.deepEqual(options.physical, { letter: 'F', ordinaryRefs: false });
  for (const bad of ['', 'F:', 'F:\\', 'FF', '\\\\host\\share']) {
    assert.throws(() => parse([...args, bad], {}), /single drive letter/);
  }
  assert.throws(() => parse([], { SF_VALIDATION_OPTIONS: JSON.stringify(options) }), /fresh command-line/);
  assert.throws(() => parse([...args, 'F'], { GITHUB_ACTIONS: 'true' }), /explicit targets/);
  assert.throws(() => parse([...args, 'F', '--refs-volume', 'F'], {}), /select one/);
  assert.throws(() => parse(['--modules', 'filesystem', '--media-drive', 'F'], {}), /expected local/);
  assert.throws(() => parse([...args.slice(0, 4), '--refs-volume', 'F'], {}), /requires ReFS/);
  assert.throws(() => parse([...args, 'F', '--modules', 'filesystem,network'], {}), /only the filesystem/);
});

test('a VHD, another letter or incomplete transfer evidence cannot qualify physical media', () => {
  const expected = { letter: 'F', ordinaryRefs: false };
  const record = { Letter: 'F', FileSystem: 'ntfs', OrdinaryRefs: false, DriveType: 'Removable',
    BusType: 'USB', DiskNumber: 5, PartitionNumber: 1 };
  const log = rustLog(filesystemCases.refs);
  const check = (changes, tests = log) => physicalMediaResults(
    tests + '\nSUMAFILE_PHYSICAL_VERIFIED ' + JSON.stringify({ ...record, ...changes }), 'ntfs', expected,
  );
  assert.deepEqual(check({}).disk, record);
  for (const fault of [{ Letter: 'G' }, { BusType: 'SATA' }, { FileSystem: 'exfat' }, { DiskNumber: -1 },
    { PartitionNumber: 0 }, { OrdinaryRefs: true }, { DriveType: 'Network' }]) {
    assert.throws(() => check(fault));
  }
  assert.throws(() => check({}, rustLog(filesystemCases.ntfs)), /no passing Rust test/);
  assert.throws(() => check({}, log + '\nSUMAFILE_FILESYSTEM_VERIFIED refs'), /expected completion/);
});

test('physical ReFS runs only the preformatted test path', { skip: !windows }, async () => {
  const { options } = parse(['--modules', 'filesystem', '--filesystem', 'refs', '--refs-volume', 'G'], {});
  const disk = { Letter: 'G', FileSystem: 'refs', OrdinaryRefs: true, DriveType: 'Fixed',
    BusType: 'NVMe', DiskNumber: 2, PartitionNumber: 1 };
  const result = await filesystem({
    options, dir: 'fixture',
    test: (_name, run) => run(),
    powershell: (script, args) => {
      assert.equal(script, '../test-on-physical-media.ps1');
      assert.deepEqual(args, ['-FileSystem', 'refs', '-Letter', 'G', '-OrdinaryRefs']);
      return rustLog(filesystemCases.refs) + '\nSUMAFILE_PHYSICAL_VERIFIED ' + JSON.stringify(disk);
    },
  });
  assert.deepEqual(result.disk, disk);
});

const goodSettings = {
  searchRecovery: true,
  actionsWrapped: true,
  pages: ['Diagnostics', 'Backup', 'Appearance', 'Behavior', 'Transfers'],
  settingsFile: { exportedLength: 1024, applied: 2, undone: true },
  numberedNames: { serviceSorted: true, byValue: ['a2', 'a10'], byCharacter: ['a10', 'a2'] },
};

function uiReport(mode, counts = [10000]) {
  const results = [];
  const passed = scenario => ({ scenario, passed: true });
  for (const entries of new Set(counts)) {
    results.push({ scenario: 'large-folder', entries }, { ...passed('navigate-during-loading'), entries });
    if (entries >= 16_384) results.push({ scenario: 'paged-list-and-details', total: entries, resident: 256 });
  }
  if (mode !== 'plain')
    for (const key of ['plugins', 'remote', 'sevenzip', 'git']) results.push({ ...passed(key), mode });
  if (mode === 'with') {
    results.find(row => row.scenario === 'plugins').pluginPinMenus = ['wide', 'compact'];
    results.push(...['remote-backend-loss', 'sevenzip-backend-loss', 'service-reconnect', 'settings-reconnect'].map(passed));
  }
  for (const [name, width] of [['wide', 1280], ['medium', 680], ['narrow', 520], ['restored', 1280]]) {
    results.push({ scenario: 'classic-menu', name, width, collapsed: width === 520, labeled: width === 1280,
      widths: width === 520 ? [56] : [41, 44, 50, 69, 76, 52, 65, 49] });
  }
  const views = ['list', 'tiles', 'details', 'list'];
  for (const width of [1000, 1280, 1920])
    for (const requestedView of views)
      results.push({ ...passed('dual-pane-layout'), width, appliedWidth: width, requestedView });
  for (const requestedView of views) results.push({ ...passed('single-pane-layout'), requestedView });
  results.push(
    ...['interrupted-transfer', 'unpack-folders', 'transfer-preflight', 'comparison-report', 'compare-to-pane', 'links',
      'quick-look', 'live-folder-changes', 'thumbnails', 'video-thumbnails',
      'pane-filter-search-controls', 'preview-collapse-expand-pin', 'rename-before-after-preview', 'transfer-guide',
      'duplicate-checker', 'duplicate-streams', 'duplicate-stop', 'cleanup-recheck'].map(passed),
    { ...passed('typing-and-columns'), renameCancellation: true },
    { scenario: 'row-snapshots', folderRefresh: true },
    { scenario: 'preview-exact-name', hiddenReads: 0, names: 2 },
    { scenario: 'watch-partial-download', published: 1, selectionPreserved: true },
    { scenario: 'settings-pages', ...goodSettings },
    { scenario: 'adaptive-bulk-copy', files: Math.min(...counts), contentsMatch: true },
    { scenario: 'adaptive-transfer-ui', hashesMatch: true, optionsPersisted: true, liveOverride: true,
      activeRowsRendered: true, completedRowsRemoved: true, groupedByFolder: true, longTextShortened: true },
    { ...passed('transfer-pause'), resumed: true, contentsMatch: true },
    { ...passed('transfer-drive-wait'), waitingRendered: true, resumedRendered: true },
    { scenario: 'storage-pressure-recovery', waitingRendered: true, originalProtected: true },
    { ...passed('transfer-cancellation'), status: 'Cancelled' },
    { ...passed('transfer-kept-files'), retryOffered: true, clearCompletedLeftIt: true, removed: true,
      driveCounts: '0 active · 0 paused · 0 queued' },
    { ...passed('dialog-visibility'), failedLooks: 0, findings: [] },
    { ...passed('conflict-comparison-dialog'), rules: true, choicesInViewInAShortWindow: true },
  );
  return { passed: true, results, uiHeartbeat: { samples: 125, p95GapMs: 8 } };
}

test('the normal desktop report requires rename cancellation and folder refresh checks', () => {
  for (const [scenario, field] of [['typing-and-columns', 'renameCancellation'], ['row-snapshots', 'folderRefresh']]) {
    const report = uiReport('plain');
    delete report.results.find(row => row.scenario === scenario)[field];
    assert.throws(() => checkUi(report, 'plain', { extended: false }), new RegExp(scenario + ' ' + field));
  }
});

test('the failed transfer capture cannot carry over activity from the preceding operation', () => {
  const report = uiReport('plain', [10000]);
  const row = report.results.find(x => x.scenario === 'transfer-kept-files');
  row.driveCounts = '1 active · 0 paused · 0 queued';
  assert.throws(() => checkUi(report, 'plain', { extended: false }), /transfer-kept-files driveCounts/);
});

test('the normal smoke checks every requested size, optional mouse input and the smallest copy fixture', () => {
  const counts = [100000, 5000];
  const report = uiReport('plain', counts);
  const run = pointer => checkUi(report, 'plain', { counts, pointer, extended: false });
  assert.equal(run(false).bulk.files, 5000);
  assert.throws(() => run(true), /marquee-scroll/);
  report.results.push({ scenario: 'marquee-scroll', passed: true }, { scenario: 'pane-pointer-gestures', passed: true });
  run(true);
  report.results.find(x => x.scenario === 'adaptive-bulk-copy').files = 100000;
  assert.throws(() => run(true), /adaptive-bulk-copy files/);
  report.results.splice(1, 1);
  assert.throws(() => run(true), /navigate-during-loading folder sizes/);
});

test('a valid menu report covers resize, compact layout and restoration with visible headings', () => {
  const report = uiReport('plain');
  const run = () => checkUi(report, 'plain', { extended: false });
  const menus = report.results.filter(row => row.scenario === 'classic-menu');
  const [wide, medium, narrow, restored] = menus;
  run();
  // Text scaling can also collapse the medium row.
  Object.assign(medium, { collapsed: true, widths: [65] });
  run();
  for (const [row, invalid] of [
    [wide, { name: 'restored' }], [medium, { width: 520 }], [medium, { collapsed: 1 }],
    [narrow, { collapsed: false, widths: wide.widths }], [narrow, { labeled: true }],
    [narrow, { widths: [40, 50] }], [narrow, { widths: ['40'] }], [narrow, { widths: [NaN] }],
    [wide, { widths: wide.widths.slice(1) }], [wide, { widths: Array(8).fill(0) }],
    [wide, { widths: Array(8).fill(170) }], [restored, { labeled: false }],
  ]) {
    const original = { ...row };
    Object.assign(row, invalid);
    assert.throws(run, /classic-menu/);
    Object.assign(row, original);
  }
  report.results.push(restored);
  assert.throws(run, /classic-menu/);
  report.results = report.results.filter(row => row !== restored);
  assert.throws(run, /classic-menu/);
  report.results = report.results.filter(row => row.scenario !== 'classic-menu');
  checkUi(report, 'plain', { baseline: true });
});

test('with plugins the pin must work through both attached menus', () => {
  const report = uiReport('with');
  const plugins = report.results.find(row => row.scenario === 'plugins');
  for (const menus of [undefined, ['wide'], ['compact', 'compact']]) {
    plugins.pluginPinMenus = menus;
    assert.throws(() => checkUi(report, 'with', { extended: false }), /pluginPinMenus/);
  }
});

test('capped window sizes still require each layout transition at every requested width', () => {
  for (const mode of ['plain', 'with', 'none']) {
    const report = uiReport(mode);
    const run = () => checkUi(report, mode, { extended: false });
    const dual = report.results.filter(row => row.scenario === 'dual-pane-layout');
    for (const row of dual) row.appliedWidth = 1000;
    run();
    const details = dual.find(row => row.width === 1280 && row.requestedView === 'details');
    const index = report.results.indexOf(details);
    report.results.splice(index, 1);
    assert.throws(run, /dual-pane-layout.*1280, details/);
    report.results.splice(index, 0, { ...details, width: 1000 });
    assert.throws(run, /dual-pane-layout.*1280, details/);
    report.results[index] = details;
    const single = report.results.filter(row => row.scenario === 'single-pane-layout');
    single[2].requestedView = 'list';
    assert.throws(run, /single-pane-layout.*details/);
  }
});

test('normal and baseline smokes require bounded List and Details pages at the unfiltered threshold', () => {
  const counts = [100000, 16383, 16384, 16384];
  for (const baseline of [true, false]) {
    const report = uiReport('plain', counts);
    const run = () => checkUi(report, 'plain', { counts, baseline, extended: false });
    run();
    const edge = report.results.find(x => x.scenario === 'paged-list-and-details' && x.total === 16384);
    edge.resident = 2049;
    assert.throws(run, /paged-list-and-details resident/);
    edge.resident = 2048;
    run();
    edge.total = 16383;
    assert.throws(run, /paged-list-and-details folder sizes/);
    report.results = report.results.filter(x => x !== edge);
    assert.throws(run, /paged-list-and-details folder sizes/);
  }
});

test('a passing comparison or watch summary cannot replace its individual scenarios', () => {
  for (const key of ['comparison-report', 'preview-exact-name', 'watch-partial-download']) {
    const report = uiReport('plain');
    report.results = report.results.filter(x => x.scenario !== key);
    assert.throws(() => checkUi(report, 'plain', { extended: false }), new RegExp('missing UI scenario ' + key));
  }
});

test('an extended smoke checks plugin mode, live Settings, reconnects and failed rows under a passing summary', () => {
  for (const mode of ['with', 'none']) {
    const report = uiReport(mode);
    const run = () => checkUi(report, mode);
    checkUi(report, mode, { extended: false });
    assert.throws(run, /transfer-policy-controls/);
    const controls = { scenario: 'transfer-policy-controls', fields: 25, optionHelp: false, passed: true };
    report.results.push(controls);
    assert.throws(run, /transfer-policy-controls optionHelp/);
    controls.optionHelp = true;
    assert.equal(run().controls, controls);
    assert.throws(() => checkUi(report, mode === 'with' ? 'none' : 'with'), /plugins mode/);
    assert.throws(() => checkUi(report, 'plain'), /unexpected plugins mode/);
    const settings = report.results.find(x => x.scenario === 'settings-pages');
    for (const field of ['searchRecovery', 'actionsWrapped']) {
      settings[field] = false;
      assert.throws(run, new RegExp('settings-pages ' + field));
      settings[field] = true;
    }
    report.results.push({ scenario: 'dual-pane-layout', passed: false });
    assert.throws(run, /failed UI scenario dual-pane-layout/);
    report.results.pop();
    for (const missing of mode === 'with' ? ['service-reconnect', 'settings-reconnect'] : ['transfer-pause']) {
      const present = report.results;
      report.results = present.filter(x => x.scenario !== missing);
      assert.throws(run, new RegExp('missing UI scenario ' + missing));
      report.results = present;
    }
  }
});

test('the smoke command accepts a fresh baseline and rejects a stale report from a prior run', t => {
  const [folder] = fixture(t);
  const file = join(folder, 'report.json');
  const results = [
    { scenario: 'large-folder', entries: 2000 },
    { scenario: 'navigate-during-loading', entries: 2000, passed: true },
    // Baseline exits before the dialog scenarios. The driver's final summary still includes their statistics.
    { scenario: 'dialog-visibility', passed: false, findings: [], failedLooks: 0 },
  ];
  const started = Date.now() - 5000;
  writeFileSync(file, JSON.stringify({ passed: true, results }));
  const run = () => execFileSync(process.execPath, [
    'scripts/check-ui-smoke-report.mjs', '--report', file, '--started', String(started),
    '--mode', 'plain', '--counts', '2000', '--baseline',
  ], { stdio: 'pipe' });
  run();
  results.at(-1).failedLooks = 1;
  writeFileSync(file, JSON.stringify({ passed: true, results }));
  assert.throws(run, /dialog-visibility failedLooks/);
  utimesSync(file, 1000, 1000);
  assert.throws(run, /stale WinUI report/);
});

test('the Settings report includes the checked pages, an import round trip and both file orderings', () => {
  const good = goodSettings;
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
