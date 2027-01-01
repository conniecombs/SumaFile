import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import test from 'node:test';
import { dispose, root, sandbox } from '../transfer-validation/engine.mjs';
import { settings } from '../transfer-validation/options.mjs';
import { assess, median, workloads } from '../transfer-validation/performance.mjs';
import { qualify } from '../transfer-validation/qualification.mjs';
import { schema } from '../transfer-validation/report.mjs';

const baseline = 'a'.repeat(40);
const build = { base: baseline, binarySha256: 'b'.repeat(64) };
const candidate = baseline + '+local.' + build.binarySha256.slice(0, 16);

function reports({ runs = 7, strict = false, local = true, times = () => [100, 100] } = {}) {
  return [99, 100, 101, null, null].map((calibration, index) => {
    const paired = calibration === null;
    const sha = paired ? (local ? candidate : 'c'.repeat(40)) : baseline;
    const options = settings({
      seed: 123, runs, strict: paired && strict, modules: paired ? 'performance-regression' : 'benchmark',
      baseline: paired ? baseline : 'HEAD^',
    });
    const r = {
      schema, options, modules: options.modules, sha, provider: 'local', status: 'passed',
      source: { head: local ? baseline : sha, files: 1200, sha256: (paired ? 'd' : 'e').repeat(64) },
      drivers: {
        candidate: { origin: 'cargo', sha256: paired ? build.binarySha256 : '1'.repeat(64) },
        ...(paired && { baseline: { origin: 'cargo', sha256: '1'.repeat(64) } }),
      },
      machine: { platform: 'win32', release: '1', cpu: 'example', cores: 4, ram: 8000, arch: 'x64', node: 'v24' },
      started: new Date(index * 10000).toISOString(), finished: new Date(index * 10000 + 5000).toISOString(),
      tests: [], performance: [], warnings: [],
    };
    if (paired && local) r.workingTree = { ...build };
    for (const [name, files, size] of workloads(options.size)) {
      const stats = { entries: files + 1, files, bytes: files * (size < 0 ? 1 : size), digest: 'd'.repeat(64) };
      const pairs = [];
      for (let pair = 0; pair < runs; pair++) {
        const [base, next] = times(name, pair, index);
        const sample = { candidate: calibration ?? next, baseline: base };
        pairs.push(sample);
        const sides = paired ? ['candidate', 'baseline'] : ['candidate'];
        for (const side of pair % 2 ? sides.reverse() : sides) {
          const seconds = sample[side];
          r.performance.push({
            name, side, pair, sha: side === 'candidate' ? sha : baseline, ...stats, seconds,
            filesPerSecond: files / seconds, mibPerSecond: stats.bytes / 1048576 / seconds,
            firstDispatch: 0, firstProgress: 1, firstPublish: 2, offloadedBytes: 0, resumedBytes: 0,
            planningProbes: 1, cpuSeconds: 3, peakWorkingSetBytes: 1000, peakThreads: 2, peakHandles: 10,
            phaseNs: { read: 3, write: 1, flush: 0, verify: 0, publish: 5, retire: 0 },
          });
        }
      }
      r.tests.push({ module: 'benchmark', name: name + ' paired workload', passed: true,
        details: { ...stats, medianSeconds: median(pairs.map(x => x.candidate)) } });
      if (!paired) continue;
      const result = assess(pairs);
      const passed = !strict || !result.severe;
      if (!passed) r.status = 'failed';
      r.tests.push({ module: 'performance-regression', name: name + ' throughput regression', passed,
        ...(passed ? { details: { ...result, pairs } } : { error: 'consistent throughput regression in ' + name }) });
    }
    return r;
  });
}

test('paired qualification checks the actual source even when the executable and HEAD are unchanged', () => {
  const data = reports();
  assert.deepEqual(qualify(data).candidateSource, data.at(-1).source);
  const last = data.at(-1);
  last.drivers.candidate.sha256 = '1'.repeat(64);
  assert.throws(() => qualify(data), /invalid benchmark driver identity/);
  last.drivers.candidate.sha256 = build.binarySha256;
  last.source.sha256 = 'a'.repeat(64);
  assert.throws(() => qualify(data), /checkout source mismatch/);
  delete last.source;
  assert.throws(() => qualify(data), /invalid checkout source/);
  last.schema = 1;
  assert.throws(() => qualify(data), /source schema mismatch/);
});

test('historical calibration without source hashes stays identifiable', () => {
  const data = reports({ local: false });
  for (const r of data.slice(0, 3)) {
    r.schema = 1;
    delete r.source;
    delete r.drivers;
  }
  const result = qualify(data);
  assert.equal(result.baselineSource, null);
  assert.deepEqual(result.candidateSource, data.at(-1).source);
});

test('calibration uses session medians and losses use individual pairs, keeping each workload separate', () => {
  const data = reports({ times(name, pair, index) {
    if (name === 'tiny') return [100, pair < 6 ? 101 : 99];
    if (name === 'small') return [100, index === 3 ? 106 : 97];
    if (name === 'medium') return pair < 3 ? [100, 111] : [110, pair === 3 ? 110 : 112];
    if (name === 'large') return [100, 75];
    return [100, 100];
  } });
  const outlier = data[0].performance[0];
  outlier.seconds = 999;
  outlier.filesPerSecond = outlier.files / outlier.seconds;
  data[0].warnings.push('original warning');
  const result = qualify(data.reverse());
  const workload = name => result.workloads.find(w => w.name === name);
  assert.deepEqual(workload('empty').baselineRangeSeconds, [99, 101]);
  assert.equal(workload('tiny').sessions[0].sixOfSevenSlower, true);
  assert.equal(workload('tiny').sessions[0].aboveRange, false);
  assert.equal(workload('tiny').sessions[0].warn, false);
  assert.equal(workload('medium').sessions[0].medianLossPercent, 100 * (1 - 110 / 112));
  assert.equal(workload('medium').sessions[0].aboveRange, true);
  assert.deepEqual(workload('small').sessions.map(s => s.warn), [true, false]);
  assert(result.warnings.some(w => w.message === 'original warning'));
  assert(result.warnings.some(w => w.name === 'small' && w.flags.includes('warn')));
  assert(!result.warnings.some(w => w.name === 'large'));
  assert.deepEqual(result.severe, []);
  assert.deepEqual(result.missing, []);
});

test('strict failures remain visible and the frequency check scales to longer sessions', () => {
  const data = reports({ strict: true, local: false, runs: 14, times(name, pair) {
    return [100, pair < (name === 'empty' ? 12 : 11) ? 130 : 99];
  } });
  const result = qualify(data);
  assert.equal(result.severe.length, result.workloads.length * 2);
  assert(result.workloads[0].sessions.every(s => s.sixOfSevenSlower && s.slower === 12));
  assert(result.workloads[1].sessions.every(s => !s.sixOfSevenSlower && s.slower === 11));
});

test('six of eight pairs at 15% loss are severe while five of eight only warn', () => {
  const data = reports({ strict: true, runs: 8, times(name, pair, index) {
    return pair < (index === 3 ? 6 : 5) ? [85, 100] : [100, 100];
  } });
  const result = qualify(data);
  const [six, five] = result.workloads[0].sessions;
  assert(Math.abs(six.medianLossPercent - 15) < 1e-10);
  assert.equal(five.medianLossPercent, six.medianLossPercent);
  assert(six.warn && six.severe && six.consistent);
  assert(five.warn && !five.severe && !five.consistent);
  assert.equal(result.severe.length, result.workloads.length);
  assert(result.severe.every(x => x.started === six.started));
});

test('unsampled process peaks are missing without discarding valid zero CPU time or byte counters', () => {
  const data = reports();
  for (const row of data[3].performance) row.cpuSeconds = 0;
  const peaks = ['peakWorkingSetBytes', 'peakThreads', 'peakHandles'];
  for (const key of peaks) data[3].performance[0][key] = 0;
  const result = qualify(data);
  const { baseline, candidate } = result.workloads[0].sessions[0];
  for (const key of peaks) {
    assert.equal(candidate[key], null);
    assert(baseline[key] > 0);
  }
  assert.equal(candidate.cpuSeconds, 0);
  assert.equal(candidate.resumedBytes, 0);
  assert.equal(candidate.offloadedBytes, 0);
  assert.deepEqual(result.missing, peaks.map(metric =>
    ({ started: data[3].started, name: 'empty', side: 'candidate', metric, count: 1 })));
});

test('missing measurements are counted per session and side, separately from real zeroes', () => {
  const data = reports();
  data[3].performance[0].firstDispatch = null;
  delete data[3].performance[0].phaseNs.flush;
  const result = qualify(data);
  const { baseline, candidate } = result.workloads[0].sessions[0];
  assert.equal(candidate.firstDispatch, null);
  assert.equal(candidate.phaseNs.flush, null);
  assert.equal(baseline.firstDispatch, 0);
  assert.equal(candidate.resumedBytes, 0);
  assert.deepEqual(result.missing.map(x => [x.metric, x.side, x.count]),
    [['firstDispatch', 'candidate', 1], ['phaseNs.flush', 'candidate', 1]]);
});

test('rejects incomplete, duplicated, unverified or incomparable evidence', () => {
  assert.throws(() => qualify(reports().slice(1)), /three calibration/);
  assert.throws(() => qualify(reports().slice(0, 4)), /two paired/);
  assert.throws(() => qualify(reports({ runs: 6 })), /seven trials/);
  const data = reports();
  for (const change of [
    r => { r[4] = r[3]; },
    r => { r[3].options.seed++; },
    r => { r[0].machine.cores++; },
    r => { r[2].sha = candidate; },
    r => { r[4].workingTree.binarySha256 = 'b'.repeat(63) + 'a'; },
    r => { r[1].tests[0].passed = false; r[1].status = 'failed'; },
    r => { r[1].performance[0].digest = '0'.repeat(64); },
    r => { r[4].performance[1].sha = candidate; },
    r => { r[3].performance[0].seconds = null; },
    r => { r[3].performance[0].filesPerSecond *= 2; },
    r => { r[3].performance[0].mibPerSecond++; },
    r => { r[3].performance.pop(); },
    r => { r[3].performance[1] = r[3].performance[0]; },
    r => { [r[4].performance[2], r[4].performance[3]] = [r[4].performance[3], r[4].performance[2]]; },
    r => { r[4].tests[1].details.medianLossPercent = -1; },
  ]) {
    const edited = structuredClone(data);
    change(edited);
    assert.throws(() => qualify(edited), String(change));
  }
});

test('CLI emits JSON for valid measurements, severe regressions and missing reports', t => {
  const dir = sandbox();
  t.after(() => dispose(dir));
  const run = reports => {
    const paths = reports.map((report, index) => {
      const path = join(dir, 'report ' + index + '.json');
      writeFileSync(path, JSON.stringify(report));
      return path;
    });
    const output = spawnSync(process.execPath, ['scripts/transfer-validation/qualification.mjs', ...paths],
      { cwd: root, encoding: 'utf8', windowsHide: true });
    return { code: output.status, result: JSON.parse(output.stdout) };
  };
  const valid = run(reports());
  assert.equal(valid.code, 0);
  assert.equal(valid.result.candidateSha, candidate);
  const severe = run(reports({ times: () => [100, 130] }));
  assert.equal(severe.code, 1);
  assert(severe.result.severe.length > 0);
  const missing = run([]);
  assert.equal(missing.code, 1);
  assert.match(missing.result.error, /three calibration/);
});
