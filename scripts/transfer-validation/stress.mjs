import { mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import assert from 'node:assert/strict';
import { engine, reset, success, windows } from './engine.mjs';
import { crashCoverageCases } from './filesystem.mjs';
import { compare, manifest, verifyCopy } from './manifest.mjs';

export function random(seed) {
  let x = seed >>> 0;
  return n => {
    x = (Math.imul(x, 1664525) + 1013904223) >>> 0;
    return Math.floor((x / 4294967296) * n);
  };
}

export async function faults(c) {
  const { dir, client } = c;
  for (const fault of ['read', 'write', 'cancel', 'transient']) {
    await c.test(fault + ' at 64 KiB during replacement', async () => {
      reset(dir);
      const name = fault + '.bin';
      writeFileSync(join(dir, 'in', name), Buffer.alloc(512 * 1024, 0x73));
      writeFileSync(join(dir, 'out', name), 'previous occupant');
      const src = join(dir, 'in'),
        out = join(dir, 'out'),
        input = manifest(src),
        old = manifest(out);
      const job = {
        sources: ['in/' + name],
        conflict: 'replace',
        policy: {
          bufferSizeKib: 64,
          lowLevelRetries: fault === 'transient' ? 2 : 1,
          highLevelRetries: 1,
          retrySleepMs: 10,
          verifyContents: true,
        },
      };
      const r = await client.transfer({ ...job, fault });
      if (fault === 'transient') success(r, 1);
      else {
        assert(r.error, 'injected failure was invisible');
        assert.equal(r.committed, 0);
        assert.equal(r.status, fault === 'cancel' ? 'cancelled' : 'error');
        compare(old, manifest(out));
        compare(input, manifest(src));
        success(await client.transfer(job), 1);
      }
      verifyCopy(input, src, out);
      return { initial: r.status, seconds: r.seconds };
    });
  }
  await c.service('disk full, refused names, verification and rollback', [
    'progress::safety::',
    'progress::safety::recovery_names_are_left_in_place_during_folder_copy_and_merge_move',
    'progress::safety::recovery_names_cannot_be_adopted_by_ordinary_requests_or_targeted_retries',
    'progress::comparing::tests::recovery_names_are_omitted_from_both_sides_of_automatic_comparisons',
    'progress::execute::verify_failure_tests::',
    'progress::kept::a_damaged_block',
    'progress::tests::a_checksum',
    'progress::tests::inplace_replace',
    'progress::tests::copy_file_cancellation_removes_staged_partial',
    ...(windows ? ['progress::tests::storage_pressure_recovers_or_cancels'] : []),
  ]);
}

export async function crash(c) {
  await c.cargo('crash point coverage for filesystem mutations', [
    '-p', 'sumafile-transfer', '--test', 'crash_point_coverage',
  ], crashCoverageCases);
  await c.service('process termination and loss of unflushed writes', ['progress::crash::'], {
    SUMAFILE_CRASH_SWEEPS: String(c.options.sweeps),
  });
  await c.service('checkpoint damage, retained data and restart', [
    'progress::kept::',
    'progress::copied_again::',
  ]);
  const recovery = ['journal::', 'interrupted::', 'open_list::', 'resume::', 'saved_scan::'];
  await c.cargo('recovery journal and interrupted-record parsers', [
    '-p', 'sumafile-transfer', '--lib', '--', ...recovery,
  ], recovery);
}

export async function concurrency(c) {
  const { dir, client } = c;
  await c.test('independent writers contend for one unowned name', async () => {
    const rival = engine(c.exe, dir);
    try {
      const rounds = c.options.profile === 'quick' ? 3 : 12;
      for (let i = 0; i < rounds; i++) {
        reset(dir);
        for (const side of ['a', 'b']) {
          mkdirSync(join(dir, 'in', side));
          writeFileSync(join(dir, 'in', side, 'same.bin'), Buffer.alloc(side === 'a' ? 524289 : 524291, side));
        }
        const src = manifest(join(dir, 'in'));
        const run = (worker, side) =>
          worker.transfer({ sources: ['in/' + side + '/same.bin'], policy: { verifyContents: true } });
        const replies = await Promise.all([run(client, 'a'), run(rival, 'b')]);
        const actual = manifest(join(dir, 'out'));
        const evidence = JSON.stringify({
          round: i,
          results: replies.map(({ status, error, committed }) => ({ status, error, committed })),
          input: [...src],
          output: [...actual],
        });
        assert.equal(replies.filter(x => x.status === 'completed' && x.committed === 1).length, 1, evidence);
        const winner = replies[0].error ? 'b' : 'a';
        assert(replies[winner === 'a' ? 1 : 0].error, evidence);
        compare(src, manifest(join(dir, 'in')));
        compare(new Map([['same.bin', src.get(winner + '/same.bin')]]), actual);
      }
      return { rounds };
    } finally {
      await rival.close();
    }
  });
  await c.service('cancellation, scheduling and write races', [
    'progress::parallel::tests::workers_overlap',
    'progress::parallel::tests::cancellation_joins',
    'progress::parallel::tests::slow_file',
    'progress::tests::destination_created_immediately',
    'progress::tests::concurrent_failure',
    'progress::tests::streamed_move_deletes',
    'progress::parallel::tests::streaming_completion',
    ...(c.options.profile === 'quick' ? [] : ['progress::control::', 'progress::registry::']),
  ]);
}

// A state machine separate from the transfer implementation. Keep the model small
// even at 100k transitions. A failed epoch is replayable from its own seed.
export async function randomized(c) {
  const { dir, client, options } = c;
  for (let start = 0; start < options.cases; start += 100) {
    const seed = (options.seed + start) >>> 0;
    const steps = Math.min(100, options.cases - start);
    await c.test(`generated ${start + 1}–${start + steps}, seed ${seed}`, async () => {
      reset(dir);
      const pick = random(seed),
        state = { in: new Map(), out: new Map() },
        trace = [];
      function put(side, name, bytes) {
        writeFileSync(join(dir, side, name), bytes);
        state[side].set(name, bytes);
      }
      function check() {
        for (const side of ['in', 'out']) {
          assert.deepEqual(readdirSync(join(dir, side)).sort(), [...state[side].keys()].sort());
          for (const [key, value] of state[side]) {
            assert(readFileSync(join(dir, side, key)).equals(value), 'model mismatch ' + side + '/' + key);
          }
        }
      }
      try {
        for (let step = 0; step < steps; step++) {
          const name = `file-${pick(9)}.bin`;
          if (!state.in.has(name) || !pick(3)) put('in', name, Buffer.from(`input/${seed}/${step}/${pick(1000)}`));
          if (!pick(4)) put('out', name, Buffer.from('external change ' + step));
          const operation = pick(2) ? 'copy' : 'move';
          const conflict = ['error', 'skip', 'keep-both', 'replace'][pick(4)];
          const exists = state.out.has(name);
          const job = {
            sources: ['in/' + name],
            operation,
            conflict,
            policy: { verifyContents: !!pick(2), flushOnClose: !!pick(2) },
          };
          trace.push(job);
          const result = await client.transfer(job);
          if (exists && conflict === 'error') {
            assert(result.error);
            assert.equal(result.committed, 0);
          } else {
            const skip = exists && conflict === 'skip';
            success(result, skip ? 0 : 1);
            if (!skip) {
              let target = name;
              if (conflict === 'keep-both') {
                for (let i = 1; state.out.has(target); i++) target = name.replace('.bin', ` (${i}).bin`);
              }
              state.out.set(target, state.in.get(name));
              if (operation === 'move') state.in.delete(name);
            }
          }
          check();
        }
      } catch (error) {
        error.reproduction = { seed, steps, trace };
        throw error;
      }
      return { seed, steps };
    });
  }
}
