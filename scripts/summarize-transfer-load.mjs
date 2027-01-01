// Same-build measurements on one local volume. Keep worker publication
// separate from preparing a queue entry and projecting the terminal result.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { assess, median } from './transfer-validation/performance.mjs';

const rounds = 7;
const routes = ['ordinary', 'verified', 'background', 'stalled'];
const sizes = [4096, 64 * 1024 ** 2];
const sha = /^[0-9A-F]{64}$/u;
const count = n => Number.isSafeInteger(n) && n >= 0;
const duration = n => Number.isFinite(n) && n >= 0;
const elapsed = row => row.PrepareMs + row.PublishMs + row.FinishMs;

function check(row) {
  assert.ok(count(row.Round) && row.Round >= 1 && row.Round <= rounds);
  assert.ok(routes.includes(row.Route) && sizes.includes(row.Bytes));
  assert.equal(row.VerifyContents, row.Route !== 'ordinary', 'Unexpected readback policy');
  assert.equal(row.FlushOnClose, row.Route !== 'ordinary', 'Unexpected flush policy');
  assert.match(row.Sha256, sha);
  assert.match(row.Operation, /^[0-9a-f]{32}$/u);
  assert.ok(!/^0+$/u.test(row.Operation));
  assert.ok([row.PrepareMs, row.PublishMs, row.FinishMs, row.WorkerCpuMs].every(duration) &&
    row.PublishMs > 0 && Number.isFinite(elapsed(row)));
  assert.ok([row.WorkingSetBytes, row.HandlesBefore, row.HandlesAfter].every(n => count(n) && n > 0));
  assert.ok(count(row.UnreadBytes) && (row.Route === 'stalled') === (row.UnreadBytes > 0));
}

function describe(rows) {
  const publish = rows.map(row => row.PublishMs).sort((a, b) => a - b);
  return {
    samples: rows.length, medianPublishMs: median(publish), maxPublishMs: publish.at(-1),
    medianPublishMiBps: median(rows.map(row => row.Bytes * 1000 / (1024 ** 2 * row.PublishMs))),
    medianPrepareMs: median(rows.map(row => row.PrepareMs)),
    medianFinishMs: median(rows.map(row => row.FinishMs)),
    medianTotalMs: median(rows.map(elapsed)),
    medianWorkerCpuMs: median(rows.map(row => row.WorkerCpuMs)),
    maxObservedWorkingSetBytes: Math.max(...rows.map(row => row.WorkingSetBytes)),
    maxHandlesChange: Math.max(...rows.map(row => row.HandlesAfter - row.HandlesBefore)),
    minUnreadBytes: Math.min(...rows.map(row => row.UnreadBytes)),
  };
}

function compare(baseline, candidate) {
  function by(metric) {
    return assess(baseline.map((row, i) => ({ baseline: metric(row), candidate: metric(candidate[i]) })));
  }
  return { publication: by(row => row.PublishMs), total: by(elapsed) };
}

function workload(rows, bytes) {
  assert.equal(new Set(rows.map(row => row.Sha256)).size, 1, 'Input bytes changed between samples');
  const grouped = Object.fromEntries(routes.map(route => {
    const group = rows.filter(row => row.Route === route).sort((a, b) => a.Round - b.Round);
    assert.deepEqual(group.map(row => row.Round), Array.from({ length: rounds }, (_, i) => i + 1));
    return [route, group];
  }));
  return {
    bytes, sha256: rows[0].Sha256,
    routes: Object.fromEntries(routes.map(route => [route, describe(grouped[route])])),
    verifiedVsOrdinary: compare(grouped.ordinary, grouped.verified),
    backgroundVsVerified: compare(grouped.verified, grouped.background),
    backgroundVsOrdinary: compare(grouped.ordinary, grouped.background),
    stalledVsBackground: compare(grouped.background, grouped.stalled),
  };
}

export function summarizeTransferLoad({ format, engine, service, rows }) {
  assert.equal(format, 2);
  assert.match(engine, sha);
  assert.match(service, sha);
  assert.notEqual(engine, service);
  assert.ok(Array.isArray(rows) && rows.length === rounds * routes.length * sizes.length);
  rows.forEach(check);
  assert.equal(new Set(rows.map(row => row.Operation)).size, rows.length, 'Repeated operation');
  return {
    format, engine, service, releaseQualified: false,
    workloads: sizes.map(bytes => workload(rows.filter(row => row.Bytes === bytes), bytes)),
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (process.argv.length !== 3) throw new Error('Supply the local transfer JSON report.');
  const data = await readFile(process.argv[2], 'utf8');
  console.log(JSON.stringify(summarizeTransferLoad(JSON.parse(data.replace(/^\uFEFF/u, ''))), null, 2));
}
