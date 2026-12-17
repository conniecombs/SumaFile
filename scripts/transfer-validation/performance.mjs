import assert from 'node:assert/strict';
import {
  closeSync,
  mkdirSync,
  openSync,
  readFileSync,
  readdirSync,
  statfsSync,
  writeFileSync,
  writeSync,
} from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { compare, manifest, summary, verifyCopy } from './manifest.mjs';
import { reset, success, windows, dispose } from './engine.mjs';
import { random } from './stress.mjs';

const MiB = 1024 * 1024;
export function median(series) {
  assert(series.length && series.every(Number.isFinite), 'empty or invalid measurement');
  const a = [...series].sort((a, b) => a - b);
  return (a[Math.floor(a.length / 2)] + a[Math.floor((a.length - 1) / 2)]) / 2;
}

export function assess(rows, threshold = 15) {
  assert(rows.length >= 3, 'at least three paired samples required');
  const deltas = rows.map(({ candidate, baseline }) => {
    assert(candidate > 0 && baseline > 0, 'non-positive timing');
    return 100 * (1 - baseline / candidate); // same bytes, positive is throughput lost
  });
  const loss = median(deltas);
  const consistent = deltas.filter(n => n >= threshold).length >= Math.ceil(rows.length * 0.75);
  return { medianLossPercent: loss, consistent, warn: loss >= 5, severe: loss >= threshold && consistent };
}

export function workloads(size) {
  const extended = size === 'extended',
    tiny = size === 'small';
  const small = tiny ? 512 : extended ? 100000 : 10000;
  return [
    ['empty', extended ? 250000 : small, 0],
    ['tiny', small, 1024],
    ['small', small, 4096],
    ['medium', tiny ? 64 : extended ? 25000 : 5000, 65536],
    ['oneMiB', tiny ? 16 : extended ? 5000 : 1000, MiB],
    ['tenMiB', tiny ? 3 : extended ? 500 : 100, 10 * MiB],
    ['large', 1, (tiny ? 80 : extended ? 8192 : 1024) * MiB],
    ['nested', small, 127],
    ['mixed', small, -1],
    ['merge', small, 1024],
  ];
}

export function corpus(tree, [name, count, size], seed) {
  const space = statfsSync(tree);
  const required = 2 * count * (Math.max(size, 0) + (size < 0 ? 16384 : 4096)) + 512 * MiB;
  assert(space.bavail * space.bsize > required, 'insufficient disposable storage for ' + name);
  const block = Buffer.alloc(MiB);
  const pick = random(seed);
  for (let i = 0; i < block.length; i += 4) block.writeUInt32LE(pick(2 ** 32), i);
  for (let i = 0; i < count; i++) {
    const parent = name === 'nested' ? join(tree, 'level', String(Math.floor(i / 10))) : tree;
    if (parent !== tree && i % 10 === 0) mkdirSync(parent, { recursive: true });
    const bytes = size < 0 ? pick(16384) : size;
    const file = join(parent, 'file-' + i + '.bin');
    block.writeUInt32LE(i);
    if (bytes <= block.length) writeFileSync(file, block.subarray(0, bytes));
    else {
      const fd = openSync(file, 'wx');
      try {
        for (let pos = 0; pos < bytes; ) {
          block.writeUInt32LE((pos / MiB) >>> 0, 4);
          const n = writeSync(fd, block, 0, Math.min(block.length, bytes - pos));
          assert(n > 0);
          pos += n;
        }
      } finally {
        closeSync(fd);
      }
    }
  }
}

export function metrics(text) {
  function value(key, required = false) {
    const match = text.match(new RegExp('^SUMAFILE_' + key + ' ([0-9.]+)', 'm'));
    if (required) assert(Number(match?.[1]) > 0, 'missing benchmark field ' + key);
    return match ? Number(match[1]) : null;
  }
  return {
    seconds: value('PAIR_SECONDS', true),
    firstPublish: value('FIRST_PUBLICATION_SECONDS'),
    firstProgress: value('FIRST_PROGRESS_SECONDS'),
    firstDispatch: value('FIRST_DISPATCH_SECONDS'),
    planningProbes: value('PLANNING_PROBES'),
    offloadedBytes: value('SERVER_BYTES'),
    resumedBytes: value('RESUMED_BYTES'),
    phaseNs: Object.fromEntries(
      [...text.matchAll(/^SUMAFILE_PHASE_NS (\w+) (\d+)/gm)].map(m => [m[1], Number(m[2])]),
    ),
  };
}

// Use the existing release-mode entry point on both revisions. Timed code
// never hashes its own result on the oracle's behalf.
export async function benchmark(c) {
  const { dir, options } = c;
  for (const workload of workloads(options.size)) {
    const [name] = workload;
    await c.test(name + ' paired workload', async () => {
      reset(dir);
      const source = join(dir, 'in'),
        tree = join(source, 'tree'),
        out = join(dir, 'out');
      mkdirSync(tree);
      corpus(tree, workload, options.seed);
      const expected = manifest(source),
        stats = summary(expected);
      const contestants = options.modules.includes('performance-regression')
        ? ['candidate', 'baseline']
        : ['candidate'];
      const samples = [];
      for (let pair = 0; pair < options.runs; pair++) {
        for (const side of pair % 2 ? [...contestants].reverse() : contestants) {
          dispose(out);
          const db = join(dir, side + '-' + name + '-' + pair + '.db');
          let existing;
          if (name === 'merge') {
            const staged = join(dir, 'existing');
            dispose(staged);
            mkdirSync(staged);
            for (let i = 0; i < workload[1]; i += 2) writeFileSync(join(staged, 'file-' + i + '.bin'), 'older');
            existing = staged;
          }
          const { text, ...resources } = await c.measure({ side, source: tree, destination: out, existing, db });
          const measurement = metrics(text);
          verifyCopy(expected, source, out);
          const row = {
            name,
            side,
            pair,
            sha: side === 'candidate' ? options.sha : options.baselineSha,
            ...stats,
            ...measurement,
            ...resources,
            filesPerSecond: stats.files / measurement.seconds,
            mibPerSecond: stats.bytes / MiB / measurement.seconds,
          };
          c.performance.push(row);
          samples.push(row);
        }
      }
      reset(dir);
      return { ...stats, medianSeconds: median(samples.filter(x => x.side === 'candidate').map(x => x.seconds)) };
    });
  }
}

export async function performanceRegression(c) {
  for (const [name] of workloads(c.options.size)) {
    await c.test(name + ' throughput regression', async () => {
      const rows = c.performance.filter(r => r.name === name);
      const pairs = Array.from({ length: c.options.runs }, (_, i) => {
        const read = side => rows.find(r => r.pair === i && r.side === side)?.seconds;
        return { candidate: read('candidate'), baseline: read('baseline') };
      });
      const result = assess(pairs);
      if (result.warn) c.warn(name + ' median throughput loss ' + result.medianLossPercent.toFixed(1) + '%');
      if (c.options.strict) assert(!result.severe, 'consistent throughput regression in ' + name);
      return { ...result, pairs };
    });
  }
}

function sample(c) {
  if (windows) return JSON.parse(c.powershell('resources.ps1', ['-EngineId', String(c.client.pid)]));
  const proc = '/proc/' + c.client.pid;
  const status = readFileSync(join(proc, 'status'), 'utf8');
  const number = key => Number(status.match(new RegExp('^' + key + ':\\s+(\\d+)', 'm'))?.[1]);
  return {
    workingSetBytes: number('VmRSS') * 1024,
    privateBytes: number('RssAnon') * 1024,
    peakWorkingSetBytes: number('VmHWM') * 1024,
    threads: number('Threads'),
    handles: readdirSync(join(proc, 'fd')).length,
  };
}

export function growth(samples) {
  assert(samples.length >= 6);
  const limits = { privateBytes: 64 * MiB, handles: 32, threads: 8 };
  const result = {};
  for (const [key, limit] of Object.entries(limits)) {
    const values = samples.map(row => row[key]);
    const delta = median(values.slice(-3)) - median(values.slice(0, 3));
    result[key] = delta;
    assert(delta <= limit, `${key} sustained growth of ${delta} exceeds ${limit}`);
  }
  return result;
}

// Use one live service test process across all cycles. Sampling the Node
// parent or starting a process per transfer would hide retained resources.
async function cycles(c, endurance) {
  const { client, dir } = c;
  const start = performance.now(),
    samples = [];
  const deadline = start + (endurance ? c.options.seconds * 1000 : 0);
  const interval = endurance ? Math.max(1000, (c.options.seconds * 1000) / 120) : 0;
  let sequence = 0,
    last = -Infinity;
  do {
    reset(dir);
    const file = 'cycle.bin',
      src = join(dir, 'in'),
      dst = join(dir, 'out');
    writeFileSync(join(src, file), Buffer.alloc(196611, sequence % 251));
    const expected = manifest(src);
    const job = {
      sources: ['in/' + file],
      operation: sequence % 3 === 1 ? 'move' : 'copy',
      policy: { bufferSizeKib: 64, verifyContents: sequence % 2 === 0, retrySleepMs: 10, lowLevelRetries: 2 },
    };
    if (sequence % 6 === 0) {
      const cancel = await client.transfer({ ...job, fault: 'cancel' });
      assert.equal(cancel.status, 'cancelled');
      compare(expected, manifest(src));
      compare(new Map(), manifest(dst));
    }
    if (sequence % 6 === 3) job.fault = 'transient';
    success(await client.transfer(job), 1);
    compare(expected, manifest(dst));
    compare(job.operation === 'copy' ? expected : new Map(), manifest(src));
    sequence++;
    if (sequence >= 6 && (endurance || sequence % 5 === 0) && performance.now() - last >= interval) {
      last = performance.now();
      const row = {
        module: endurance ? 'endurance' : 'resources',
        sequence,
        elapsedMs: last - start,
        ...sample(c),
      };
      samples.push(row);
      c.resources.push(row);
      if (endurance)
        console.log('Verified cycles:', sequence, 'elapsed seconds:', Math.round(row.elapsedMs / 1000));
    }
    if (endurance) await sleep(30);
  } while (sequence < 45 || performance.now() < deadline || samples.length < 6);
  return { cycles: sequence, retained: growth(samples) };
}
export const resources = c => c.test('retained memory, handles and threads after warmup', () => cycles(c, false));
export const endurance = async c => {
  await c.test('timed mixed operations, cancellation and automatic retry', () => cycles(c, true));
  await c.service('pause, resume and interrupted transfers after sustained load', [
    'progress::control::a_paused_task',
    'progress::kept::a_later_pass_continues',
  ]);
};
