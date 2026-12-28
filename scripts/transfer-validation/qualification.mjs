// node scripts/transfer-validation/qualification.mjs <calibration Report.json>... <paired Report.json>...
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { settings } from './options.mjs';
import { assess, median, workloads } from './performance.mjs';
import { schema } from './report.mjs';
import { validDrivers, validSource } from './inputs.mjs';

const regression = 'performance-regression';
const commit = /^[0-9a-f]{40}$/;
const hash = /^[0-9a-f]{64}$/;
const metrics = [
  'seconds', 'filesPerSecond', 'mibPerSecond', 'firstDispatch', 'firstProgress', 'firstPublish',
  'offloadedBytes', 'resumedBytes', 'planningProbes', 'cpuSeconds', 'peakWorkingSetBytes', 'peakThreads', 'peakHandles',
];
const phases = ['read', 'write', 'flush', 'verify', 'publish', 'retire'];

// The benchmark-only runner calls the measured revision "candidate". Its SHA is the baseline for both comparisons.
function inputs(reports) {
  const ordered = [...reports].sort((a, b) => Date.parse(a.started) - Date.parse(b.started));
  const calibrations = ordered.filter(r => !r.modules.includes(regression));
  const comparisons = ordered.filter(r => r.modules.includes(regression));
  assert(calibrations.length >= 3 && comparisons.length >= 2, 'need at least three calibration and two paired reports');
  const { sha: baselineSha, machine, provider } = calibrations[0];
  const { sha: candidateSha, workingTree } = comparisons[0];
  assert(commit.test(baselineSha) && baselineSha !== candidateSha, 'invalid or identical revisions');
  if (workingTree) {
    assert(workingTree.base === baselineSha && hash.test(workingTree.binarySha256), 'invalid working-tree build');
    assert.equal(candidateSha, baselineSha + '+local.' + workingTree.binarySha256.slice(0, 16), 'wrong build SHA');
  } else assert(commit.test(candidateSha), 'invalid candidate SHA');
  assert(provider && machine?.platform && machine.release && machine.arch && machine.cpu && machine.node
    && machine.cores > 0 && machine.ram > 0, 'incomplete machine identity');

  let end = -Infinity;
  for (const r of [...calibrations, ...comparisons]) {
    // A historical baseline can predate checkout fingerprints. Keep those
    // sessions identifiable, and never mix schemas within one revision.
    assert((r.schema === 1 || r.schema === schema) && Array.isArray(r.warnings), 'invalid report schema');
    const start = Date.parse(r.started);
    assert(start >= end && Date.parse(r.finished) > start, 'duplicate, overlapping or out-of-order sessions');
    end = Date.parse(r.finished);
    assert.deepEqual(r.machine, machine, 'machine mismatch');
    assert.equal(r.provider, provider, 'provider mismatch');
    assert.deepEqual(r.options, settings(r.options), 'incomplete validation options');
    assert.deepEqual(r.modules, r.options.modules, 'module mismatch');
    assert(r.options.runs >= 7, 'at least seven trials required');
    const paired = r.modules.includes(regression);
    const reference = paired ? comparisons[0] : calibrations[0];
    assert.equal(r.schema, reference.schema, 'source schema mismatch');
    if (r.schema === 1) assert(!('source' in r || 'drivers' in r), 'unexpected legacy source');
    else {
      assert(validSource(r.source, r.workingTree?.base ?? r.sha), 'invalid checkout source');
      assert.deepEqual(r.source, reference.source, 'checkout source mismatch');
      assert(validDrivers(r), 'invalid benchmark driver identity');
    }
    assert.deepEqual(r.options, reference.options, 'session options mismatch');
    assert.equal(r.sha, reference.sha, 'revision mismatch');
    assert.deepEqual(r.workingTree, paired ? workingTree : undefined, 'working-tree build mismatch');
    assert.deepEqual(r.modules, paired ? ['benchmark', regression] : ['benchmark'], 'expected benchmark reports');
    const failures = r.tests.filter(t => t.passed !== true);
    assert.equal(r.status, failures.length ? 'failed' : 'passed', 'report status mismatch');
    // Strict mode records a failure for severe losses. Keep those results available for investigation.
    assert(failures.every(t => paired && r.options.strict && t.module === regression && t.passed === false),
      'failed benchmark or integrity check');
  }
  // These settings control the comparison itself, not the measured workload.
  const common = ({ modules, strict, baseline, ...rest }) => rest;
  assert.deepEqual(common(calibrations[0].options), common(comparisons[0].options), 'calibration options mismatch');
  const baseline = comparisons[0].options.baseline;
  assert(baseline === 'HEAD^' || baseline === baselineSha, 'baseline reference mismatch');
  return {
    calibrations, comparisons, baselineSha, candidateSha, workingTree, provider, machine,
    baselineSource: calibrations[0].source ?? null,
    candidateSource: comparisons[0].source ?? null,
  };
}

function summarize(rows, started, missing) {
  const { name, side } = rows[0];
  function measure(key, values) {
    const absent = values.filter(x => x == null).length;
    assert(values.every(x => x == null || (Number.isFinite(x) && x >= 0)), name + ': invalid ' + key);
    if (!absent) return median(values);
    missing.push({ started, name, side, metric: key, count: absent });
    return null; // Never report a median over a silently reduced sample.
  }
  const result = Object.fromEntries(metrics.map(key => {
    // A process that exits before measure.ps1's first 25 ms sample leaves these counters unobserved.
    const peak = key === 'peakWorkingSetBytes' || key === 'peakThreads' || key === 'peakHandles';
    return [key, measure(key, rows.map(row => peak && row[key] === 0 ? null : row[key]))];
  }));
  result.phaseNs = Object.fromEntries(phases.map(key =>
    [key, measure('phaseNs.' + key, rows.map(row => row.phaseNs?.[key]))]));
  return result;
}

function dataset([name, files, size], calibration) {
  const sample = calibration.performance.find(row => row.name === name);
  assert(sample && hash.test(sample.digest), name + ': missing manifest digest');
  const { bytes, entries, digest } = sample;
  assert(Number.isSafeInteger(bytes) && bytes >= 0 && (size < 0 || bytes === size * files)
    && Number.isSafeInteger(entries) && entries > files, name + ': invalid dataset');
  return { name, files, bytes, entries, digest };
}

function trials(r, expected, baselineSha, missing) {
  const { name } = expected;
  const paired = r.modules.includes(regression);
  const rows = r.performance.filter(row => row.name === name);
  const width = paired ? 2 : 1;
  assert.equal(rows.length, width * r.options.runs, name + ': missing or duplicate samples');
  for (const [i, row] of rows.entries()) {
    const pair = Math.floor(i / width);
    const side = !paired || pair % 2 === i % 2 ? 'candidate' : 'baseline';
    assert(row.pair === pair && row.side === side, name + ': missing or misordered pair');
    assert.equal(row.sha, side === 'candidate' ? r.sha : baselineSha, name + ': sample SHA mismatch');
    assert(Number.isFinite(row.seconds) && row.seconds > 0, name + ': invalid timing');
    if (row.filesPerSecond != null)
      assert.equal(row.filesPerSecond, row.files / row.seconds, name + ': inconsistent file throughput');
    if (row.mibPerSecond != null)
      assert.equal(row.mibPerSecond, row.bytes / 1048576 / row.seconds, name + ': inconsistent byte throughput');
    for (const key of Object.keys(expected)) assert.equal(row[key], expected[key], name + ': dataset mismatch');
  }
  const candidateRows = rows.filter(row => row.side === 'candidate');
  const candidate = summarize(candidateRows, r.started, missing);
  const checks = r.tests.filter(t => t.module === 'benchmark' && t.name === name + ' paired workload');
  const { name: _, ...manifest } = expected;
  assert.equal(checks.length, 1, name + ': missing or duplicate integrity check');
  assert.deepEqual(checks[0].details, { ...manifest, medianSeconds: candidate.seconds }, name + ': integrity mismatch');
  if (!paired) return { started: r.started, ...candidate };

  const baseRows = rows.filter(row => row.side === 'baseline');
  const baseline = summarize(baseRows, r.started, missing);
  const pairs = candidateRows.map((row, i) => ({ baseline: baseRows[i].seconds, candidate: row.seconds }));
  const result = assess(pairs);
  const slower = pairs.filter(pair => pair.candidate > pair.baseline).length;
  const tests = r.tests.filter(t => t.module === regression && t.name === name + ' throughput regression');
  assert.equal(tests.length, 1, name + ': missing or duplicate comparison');
  if (tests[0].passed) assert.deepEqual(tests[0].details, { ...result, pairs }, name + ': inconsistent comparison');
  else assert(result.severe, name + ': unexplained comparison failure');
  return { started: r.started, baseline, candidate, ...result, slower, sixOfSevenSlower: slower * 7 >= pairs.length * 6 };
}

export function qualify(reports) {
  const { calibrations, comparisons, ...identity } = inputs(reports);
  const { options } = comparisons[0];
  const plans = workloads(options.size);
  const warnings = [], severe = [], missing = [];
  for (const r of reports) {
    const width = r.modules.includes(regression) ? 2 : 1;
    assert.equal(r.performance.length, plans.length * options.runs * width, 'unexpected number of samples');
    assert.equal(r.tests.length, plans.length * width, 'unexpected number of checks');
    for (const message of r.warnings) warnings.push({ started: r.started, message });
  }

  const results = plans.map(plan => {
    const data = dataset(plan, calibrations[0]);
    const read = r => trials(r, data, identity.baselineSha, missing);
    const calibration = calibrations.map(read);
    const times = calibration.map(x => x.seconds);
    const baselineRangeSeconds = [Math.min(...times), Math.max(...times)];
    const sessions = comparisons.map(read);
    for (const session of sessions) {
      session.aboveRange = session.candidate.seconds > baselineRangeSeconds[1];
      const key = { name: data.name, started: session.started };
      const flags = ['warn', 'aboveRange', 'sixOfSevenSlower'].filter(flag => session[flag]);
      if (flags.length) warnings.push({ ...key, flags });
      if (session.severe) severe.push({ ...key, medianLossPercent: session.medianLossPercent });
    }
    return { ...data, baselineRangeSeconds, calibration, sessions };
  });
  return { ...identity, options, workloads: results, warnings, severe, missing };
}

if (import.meta.main) {
  try {
    const result = qualify(process.argv.slice(2).map(file => JSON.parse(readFileSync(file, 'utf8'))));
    console.log(JSON.stringify(result, null, 2));
    if (result.severe.length) process.exitCode = 1;
  } catch (error) {
    console.log(JSON.stringify({ error: error.message }));
    process.exitCode = 1;
  }
}
