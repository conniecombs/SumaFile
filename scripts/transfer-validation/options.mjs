import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { parseArgs } from 'node:util';
import { readFileSync } from 'node:fs';

export const groups = {
  core: [
    'integrity',
    'operations',
    'regressions',
    'faults',
    'concurrency',
    'randomized',
    'policy',
    'resources',
    'crash',
  ],
  windows: ['filesystem', 'network'],
  host: ['ipc', 'ui'],
  performance: ['benchmark', 'performance-regression'],
  endurance: ['endurance'],
};
export const modules = Object.values(groups).flat();
export const candidateModules = [...groups.core, 'ipc'];
export const virtualFilesystems = ['fat32', 'exfat', 'refs'];

const presets = {
  quick: { cases: 100, sweeps: 1, runs: 3, seconds: 60, size: 'small' },
  standard: { cases: 1000, sweeps: 1, runs: 3, seconds: 300, size: 'small' },
  comprehensive: { cases: 10000, sweeps: 3, runs: 5, seconds: 1800, size: 'standard' },
  extreme: { cases: 100000, sweeps: 5, runs: 5, seconds: 7200, size: 'standard' },
  release: { cases: 10000, sweeps: 3, runs: 5, seconds: 900, size: 'standard' },
};
const keys = [
  'profile',
  'modules',
  'seed',
  'cases',
  'sweeps',
  'runs',
  'size',
  'seconds',
  'filesystem',
  'refs-dev-drive',
  'strict',
  'baseline',
];

export function settings(raw = {}, defaultSeed = 42) {
  assert(raw && typeof raw === 'object' && !Array.isArray(raw), 'expected validation options');
  for (const name of Object.keys(raw)) assert(keys.includes(name), 'unknown option ' + name);
  const profile = raw.profile || 'quick';
  assert(typeof profile === 'string' && Object.hasOwn(presets, profile), 'unknown profile');
  const defaults = presets[profile];
  let selection = raw.modules;
  if (!selection || selection === 'profile') {
    selection =
      profile === 'quick'
        ? groups.core.slice(0, 6)
        : profile === 'standard'
          ? modules.filter(x => x !== 'endurance')
          : modules;
  } else if (selection === 'candidate') selection = candidateModules;
  else if (selection === 'all') selection = modules;
  else if (typeof selection === 'string') selection = selection.split(',').map(x => x.trim());
  assert(
    Array.isArray(selection) && selection.length > 0 && selection.every(s => modules.includes(s)),
    'invalid module selection, choose from ' + modules.join(', '),
  );
  const chosen = modules.filter(
    s => selection.includes(s) || (s === 'benchmark' && selection.includes('performance-regression')),
  );
  function number(key, min, max) {
    const input =
      raw[key] === undefined || raw[key] === '' ? (key === 'seed' ? defaultSeed : defaults[key]) : raw[key];
    assert(
      ['string', 'number'].includes(typeof input) &&
        /^\d+$/.test(input) &&
        Number(input) >= min &&
        Number(input) <= max,
      key + ' must be an integer between ' + min + ' and ' + max,
    );
    return Number(input);
  }
  const size = raw.size && raw.size !== 'profile' ? raw.size : defaults.size;
  const filesystem = raw.filesystem || 'all';
  assert(['small', 'standard', 'extended'].includes(size), 'unknown workload size');
  assert(['all', 'ntfs', ...virtualFilesystems, 'smb'].includes(filesystem), 'unknown filesystem');
  const devDrive = raw['refs-dev-drive'] ?? false;
  assert(typeof devDrive === 'boolean', 'refs-dev-drive must be boolean');
  if (devDrive) {
    assert(chosen.includes('filesystem') && ['all', 'refs'].includes(filesystem), '--refs-dev-drive requires ReFS');
  }
  const strict = raw.strict === '' ? false : (raw.strict ?? false);
  assert([true, false, 'true', 'false'].includes(strict), 'strict must be boolean');
  const baseline = raw.baseline || 'HEAD^';
  assert(
    typeof baseline === 'string' && (baseline === 'HEAD^' || /^[0-9a-f]{40}$/i.test(baseline)),
    'baseline must be a full Git commit SHA or HEAD^',
  );
  return {
    profile,
    modules: chosen,
    size,
    filesystem,
    ...(devDrive && { 'refs-dev-drive': true }),
    baseline,
    strict: strict === true || strict === 'true',
    seed: number('seed', 0, 4294967295),
    cases: number('cases', 1, 100000),
    sweeps: number('sweeps', 1, 25),
    runs: number('runs', chosen.includes('performance-regression') ? 3 : 1, 15),
    seconds: number('seconds', 1, 14400),
  };
}

export function planComparison(options, cwd, workingTree = false) {
  if (workingTree) {
    // Show the same reference in --plan and in the report, including for root commits.
    const baseline = execFileSync('git', ['rev-parse', 'HEAD'], { cwd, encoding: 'utf8' }).trim();
    return { options: { ...options, baseline } };
  }
  // A depth-one checkout hides a real parent from rev-list, but the commit
  // headers still name it and the performance job fetches it.
  if (options.baseline !== 'HEAD^' || !options.modules.includes('performance-regression')) return { options };
  const commit = execFileSync('git', ['cat-file', 'commit', 'HEAD'], { cwd, encoding: 'utf8' });
  const headers = commit.split('\n\n', 1)[0];
  if (/^parent /m.test(headers)) return { options };
  assert(!options.strict, 'A strict comparison on the root commit needs an explicit baseline SHA.');
  return {
    options: { ...options, modules: options.modules.filter(id => id !== 'performance-regression') },
    notice: 'The root commit has no parent. Benchmarking and verifying the candidate without a throughput comparison.',
  };
}

export function matrix(options) {
  return {
    include: Object.entries(groups).flatMap(([group, ids]) => {
      const selected = ids.filter(s => options.modules.includes(s));
      return selected.length ? [{ group, modules: selected }] : [];
    }),
  };
}

export function parse(args, env = process.env) {
  const { values } = parseArgs({
    args,
    options: {
      ...Object.fromEntries([...keys, 'group', 'out', 'driver', 'replay'].map(k => [k, { type: 'string' }])),
      strict: { type: 'boolean' },
      'refs-dev-drive': { type: 'boolean' },
      'media-drive': { type: 'string' },
      'refs-volume': { type: 'string' },
      plan: { type: 'boolean' },
      'keep-failed': { type: 'boolean' },
      'working-tree': { type: 'boolean' },
    },
  });
  const {
    group, out, driver, plan, replay, 'keep-failed': keep, 'working-tree': workingTree,
    'media-drive': mediaDrive, 'refs-volume': refsVolume, ...overrides
  } = values;
  const saved = replay
    ? JSON.parse(readFileSync(replay, 'utf8')).options
    : JSON.parse(env.SF_VALIDATION_OPTIONS || '{}');
  assert(saved && typeof saved === 'object' && !Array.isArray(saved), 'invalid saved options');
  // A letter can refer to a different device next time. Never take it from
  // a replay file or the CI environment, even when the profile is the same.
  assert(!Object.hasOwn(saved, 'physical'), 'physical media requires fresh command-line selection');
  const options = settings({ ...saved, ...overrides });
  if (mediaDrive !== undefined || refsVolume !== undefined) {
    assert(env.GITHUB_ACTIONS !== 'true' && !replay, 'physical drives are local, explicit targets only');
    assert(mediaDrive === undefined || refsVolume === undefined, 'select one drive');
    assert.deepEqual(options.modules, ['filesystem'], 'select only the filesystem module for a physical drive');
    const letter = mediaDrive ?? refsVolume;
    assert(/^[A-Za-z]$/.test(letter), 'provide a single drive letter');
    assert(['fat32', 'exfat', 'ntfs', 'refs'].includes(overrides.filesystem), 'name the expected local filesystem');
    assert(!options['refs-dev-drive'], 'Dev Drive formatting is only available on disposable images');
    assert(refsVolume === undefined || options.filesystem === 'refs', '--refs-volume requires ReFS');
    options.physical = { letter: letter.toUpperCase(), ordinaryRefs: refsVolume !== undefined };
  }
  const jobs = matrix(options);
  if (group) {
    const selected = jobs.include.find(x => x.group === group);
    assert(selected, 'unknown group or no selected modules in ' + group);
    options.modules = selected.modules;
  }
  if (workingTree) {
    assert(env.GITHUB_ACTIONS !== 'true', '--working-tree is only for local comparisons');
    assert(options.modules.includes('performance-regression'), '--working-tree requires performance-regression');
    assert(!overrides.baseline, '--working-tree always compares with HEAD');
  }
  return { group, out, driver, plan, keep, workingTree, options, jobs };
}
