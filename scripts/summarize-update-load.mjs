// The pilot evidence reader validates the rotation, deliveries, worker
// metrics and raw summaries first. Compare only matching rounds here.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { assess, median } from './transfer-validation/performance.mjs';

export function summarizeUpdateLoad({ rounds, samples }) {
  assert.ok(Number.isInteger(rounds) && rounds >= 20 && rounds <= 120 && rounds % 4 === 0);
  const modes = ['copy', 'full', 'whole', 'delta'];
  assert.equal(samples.length, rounds * modes.length);
  const byMode = new Map(modes.map(mode => [mode, new Map()]));
  for (const row of samples) {
    const series = byMode.get(row.Mode);
    assert.ok(series && Number.isInteger(row.Round) && row.Round >= 0 && row.Round < rounds);
    assert.ok(!series.has(row.Round), 'Duplicate load measurement');
    assert.ok(Number.isFinite(row.CopyMs) && row.CopyMs > 0, 'Missing copy duration');
    series.set(row.Round, row);
  }

  const baseline = byMode.get('copy');
  function compare(rows) {
    // Do not treat a staging attempt which missed the copy as contention.
    if (rows.length < 3) return null;
    return assess(rows.map(row => ({ baseline: baseline.get(row.Round).CopyMs, candidate: row.CopyMs })));
  }
  const comparisons = modes.slice(1).map(mode => {
    const rows = [...byMode.get(mode).values()];
    const overlapping = rows.filter(row => row.PacedChunks > 0);
    const admission = rows.map(row => row.AdmissionMs - baseline.get(row.Round).AdmissionMs);
    return {
      mode, overlap: overlapping.length, allRounds: compare(rows), overlappingRounds: compare(overlapping),
      medianAdmissionChangeMs: median(admission), medianHostCpuMs: median(rows.map(row => row.HostCpuMs)),
    };
  });
  const workers = [...byMode.get('delta').values()].map(row => row.Worker);
  const peaks = workers.map(worker => worker.PeakWorkingSetBytes).filter(value => value !== null);
  return {
    rounds, comparisons, medianControlCpuMs: median([...baseline.values()].map(row => row.HostCpuMs)),
    worker: {
      medianCpuMs: median(workers.map(worker => worker.CpuMs)),
      maxObservedBytes: peaks.length ? Math.max(...peaks) : null,
      missingPeaks: rounds - peaks.length,
    },
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  console.log(JSON.stringify(summarizeUpdateLoad(JSON.parse(readFileSync(0, 'utf8')))));
}
