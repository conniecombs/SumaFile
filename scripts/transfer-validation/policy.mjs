import assert from 'node:assert/strict';
import { join } from 'node:path';
import { writeFileSync } from 'node:fs';
import { reset, success, windows } from './engine.mjs';
import { manifest, verifyCopy } from './manifest.mjs';
import { makeTree } from './integrity.mjs';
import { random } from './stress.mjs';

// Include every behavior field. Nondefault choices exercise both sides of
// conditionals, while still running real copies in every generated row.
export const dimensions = {
  mode: ['automatic', 'conservative', 'maximum', 'manual'],
  maxConcurrency: [1, 16, 32],
  manualConcurrency: [1, 4, 24],
  checkers: [1, 8, 64],
  checkersSource: [0, 1, 64],
  checkersDestination: [0, 3, 64],
  maxBacklog: [128, 10000, 100000],
  orderBy: ['default', 'name', 'size_asc', 'size_desc'],
  bufferSizeKib: [64, 4096, 65536],
  memoryBudgetMb: [16, 256, 512],
  multiThreadCutoffMib: [1, 64, 16384],
  multiThreadStreams: [0, 2, 16],
  checkMode: ['size_only', 'size_and_mod_time', 'ignore_times', 'checksum'],
  verifyContents: [true, false],
  inplace: [true, false],
  preallocate: [true, false],
  flushOnClose: [true, false],
  recycleReplaced: [true, false],
  directIo: [true, false],
  serverSideCopy: [true, false],
  mountedCloudFolders: ['', 'in', 'out'],
  bandwidthMib: [0, 512],
  lowLevelRetries: [1, 10, 50],
  highLevelRetries: [1, 3, 20],
  retrySleepMs: [10, 1000, 60000],
};

export function pairwise(seed) {
  const keys = Object.keys(dimensions),
    pick = random(seed),
    uncovered = new Set();
  const pairs = row => {
    const items = [];
    for (let j = 1; j < keys.length; j++)
      for (let i = 0; i < j; i++) items.push(i + ':' + row[i] + '/' + j + ':' + row[j]);
    return items;
  };
  for (let j = 1; j < keys.length; j++)
    for (let i = 0; i < j; i++)
      for (const x of dimensions[keys[i]])
        for (const y of dimensions[keys[j]]) uncovered.add(i + ':' + x + '/' + j + ':' + y);
  const rows = [];
  while (uncovered.size) {
    const need = uncovered.values().next().value;
    let best,
      covered = [];
    for (let trial = 0; trial < 48; trial++) {
      const row = keys.map(k => dimensions[k][pick(dimensions[k].length)]);
      for (const term of need.split('/')) {
        const [i, value] = term.split(':');
        row[i] = dimensions[keys[i]].find(v => String(v) === value);
      }
      const hits = pairs(row).filter(x => uncovered.has(x));
      if (hits.length > covered.length) {
        best = row;
        covered = hits;
      }
    }
    assert(covered.length);
    for (const key of covered) uncovered.delete(key);
    rows.push(Object.fromEntries(keys.map((k, i) => [k, best[i]])));
  }
  return rows;
}

export async function policy(c) {
  const { dir, client } = c;
  const rows = pairwise(c.options.seed);
  for (const [i, settings] of rows.entries())
    await c.test('pairwise policy ' + (i + 1), async () => {
      reset(dir);
      makeTree(dir);
      const src = join(dir, 'in'),
        dst = join(dir, 'out'),
        before = manifest(src);
      // Map the sampled folder to this run's private tree. The reported
      // policy is the saved setting. Dispatch applies the effective limits.
      const policy = {
        ...settings,
        mountedCloudFolders: settings.mountedCloudFolders ? join(dir, settings.mountedCloudFolders) : '',
      };
      const r = success(await client.transfer({ policy }), 1);
      assert.deepEqual(r.policy, { policyVersion: 3, ...policy });
      if (windows && policy.mountedCloudFolders) {
        assert(r.workers <= 1);
        assert(r.scanners.every(count => count <= 1));
        assert(r.flushes > 0, 'mounted copy was not flushed');
      }
      assert.equal(r.verifies, settings.verifyContents);
      assert.deepEqual(
        r.scanLimits,
        ['checkersSource', 'checkersDestination'].map(k =>
          Math.min(32, (settings.mode === 'manual' && settings[k]) || settings.checkers),
        ),
      );
      assert(r.bufferBytes <= settings.bufferSizeKib * 1024);
      assert(3 * r.bufferBytes <= settings.memoryBudgetMb * 1024 * 1024);
      if (settings.mode === 'manual')
        assert(r.workers <= Math.min(settings.maxConcurrency, settings.manualConcurrency));
      if (settings.mode === 'conservative') assert(r.workers <= 4);
      if (settings.flushOnClose || settings.verifyContents) assert(r.flushes > 0, 'no flush recorded');
      verifyCopy(before, src, dst);
      return { settings, active: r.workers, scans: r.scanners, flushes: r.flushes, bufferBytes: r.bufferBytes };
    });
  await c.test('rate limit delays a 4 MiB verified transfer', async () => {
    reset(dir);
    writeFileSync(join(dir, 'in/speed'), Buffer.alloc(4 * 1024 * 1024, 7));
    const before = manifest(join(dir, 'in'));
    const r = success(
      await client.transfer({
        sources: ['in/speed'],
        policy: { bandwidthMib: 4, bufferSizeKib: 64, verifyContents: true },
      }),
      1,
    );
    assert(r.seconds >= 0.75, '4 MiB/s limit was bypassed');
    verifyCopy(before, join(dir, 'in'), join(dir, 'out'));
    return { seconds: r.seconds };
  });
  await c.service('route eligibility, order, learning and live updates', [
    'progress::tuning::',
    'progress::adaptive::tests::mounted_cloud_',
    ...(windows ? ['progress::cloud::tests::'] : []),
    'progress::past_cache::',
    'progress::parallel::tests::order_by_',
    ...(windows ? ['progress::parallel::tests::overlapped_and_multistream'] : []),
    'progress::parallel::tests::a_file_is_queued',
    'progress::rules::',
    'progress::execute::conflict_guard_tests::',
    'progress::kept::a_copy_is_flushed',
    'progress::safety::a_replaced_file_goes_to_the_bin',
    'progress::safety::without_the_setting',
    'progress::parallel::tests::high_level_retry',
  ]);
}
