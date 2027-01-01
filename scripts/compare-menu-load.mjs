// Compare matched runs on one machine. Neither a single fast run nor
// average timings establish cross-device accessibility or release readiness.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { summarizeMenu } from './summarize-menu-load.mjs';
import { median } from './transfer-validation/performance.mjs';

const metrics = {
  menuOpenP95Ms: row => row.menu.open.p95,
  menuCloseP95Ms: row => row.menu.close.p95,
  paletteOpenP95Ms: row => row.palette.open.p95,
  paletteCloseP95Ms: row => row.palette.close.p95,
  dispatcherP95Ms: row => row.dispatcher.p95,
  dispatcherP99Ms: row => row.dispatcher.p99,
  listingMs: row => row.listingMs,
  cpuMs: row => row.cpuMs,
  handlesChange: row => row.handlesChange,
  workingSetChangeBytes: row => row.workingSetChange,
};

function compare(pairs, get) {
  const delta = pairs.map(([before, after]) => get(after) - get(before));
  return {
    baseline: median(pairs.map(([before]) => get(before))),
    candidate: median(pairs.map(([, after]) => get(after))),
    pairedDelta: median(delta),
    increasedPairs: delta.filter(n => n > 0).length,
  };
}

export function compareMenuLoads(reports) {
  assert.equal(reports.length, 14, 'Supply seven baseline and candidate pairs');
  const runs = reports.map(summarizeMenu);
  const timings = new Set();
  const { manifests, menuOpenP95Target } = runs[0];
  const scale = runs[0].samples[0].scale;
  for (const [index, run] of runs.entries()) {
    assert.equal(run.samples[0].scale, scale, 'Different display scales');
    assert.deepEqual(run.manifests, manifests, 'Different plugin inputs');
    const visits = reports[index].load.flatMap(row => row.Visits.map(v => [v.OpenMs, v.CloseMs]));
    const signature = JSON.stringify(visits);
    assert.ok(!timings.has(signature), 'Repeated menu measurements');
    timings.add(signature);
  }

  const samples = runs[0].samples.map(({ entries, copying }, index) => {
    const pairs = Array.from({ length: 7 }, (_, i) =>
      [runs[2 * i].samples[index], runs[2 * i + 1].samples[index]]);
    return {
      entries, copying,
      baselineOverTarget: pairs.filter(([before]) => !before.withinMenuTarget).length,
      candidateOverTarget: pairs.filter(([, after]) => !after.withinMenuTarget).length,
      metrics: Object.fromEntries(Object.entries(metrics).map(([name, get]) => [name, compare(pairs, get)])),
    };
  });
  return { format: 1, releaseQualified: false, pairs: 7, scale, manifests, menuOpenP95Target, samples };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const files = process.argv.slice(2);
  if (files.length !== 14) throw new Error('Supply baseline.json candidate.json for each of seven rounds');
  const reports = await Promise.all(files.map(async file =>
    JSON.parse((await readFile(file, 'utf8')).replace(/^\uFEFF/u, ''))));
  console.log(JSON.stringify(compareMenuLoads(reports), null, 2));
}
