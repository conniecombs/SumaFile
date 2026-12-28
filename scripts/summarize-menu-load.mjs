// Local WinUI observations only. A single run cannot establish a regression.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

const labels = ['File', 'Edit', 'View', 'Transfer', 'Organize', 'Tools', 'Plugins', 'Help', 'Commands'];
const mode = ['10000:false', '10000:true', '100000:false', '100000:true'];
const duration = n => Number.isFinite(n) && n >= 0;
const count = n => Number.isSafeInteger(n) && n >= 0;
const p95Target = 100;

function stats(samples) {
  assert.ok(samples.length && samples.every(duration), 'Expected finite timing samples');
  const sorted = [...samples].sort((a, b) => a - b);
  const percentile = p => sorted[Math.ceil(sorted.length * p / 100) - 1];
  return { samples: samples.length, p50: percentile(50), p95: percentile(95), p99: percentile(99), max: sorted.at(-1) };
}

function timings(visits) {
  return { open: stats(visits.map(v => v.OpenMs)), close: stats(visits.map(v => v.CloseMs)) };
}

export const layoutCases = [
  [680, 1], [680, 1.25], [680, 1.5], [680, 2], [680, 1],
  [520, 2], [914, 2], [930, 2], [934, 2], [940, 2], [930, 2], [914, 2],
  [1280, 2], [1280, 1], [520, 2], [1280, 1],
];

function checkLayouts(layouts) {
  assert.deepEqual(layouts.map(row => [row.Width, row.TextScale]), layoutCases,
    'Missing menu resize or text scale transition');
  const observed = new Map();
  for (const row of layouts) {
    assert.equal(typeof row.Compact, 'boolean');
    assert.equal(typeof row.Caption, 'boolean');
    assert.ok(Number.isFinite(row.Gap) && row.Gap >= -1, 'Commands overlap menu headings');
    const size = [row.Width, row.TextScale].join('/');
    const visible = [row.Compact, row.Caption];
    if (observed.has(size)) assert.deepEqual(visible, observed.get(size), 'Menu was not restored after resize');
    observed.set(size, visible);
    if (row.Width === 520) assert.ok(row.Compact);
  }
  assert.ok(!layouts.at(-1).Compact && layouts.at(-1).Caption);
}

function sample(row, i) {
  assert.equal(typeof row.Copying, 'boolean');
  assert.ok(count(row.Entries) && mode[i] === row.Entries + ':' + row.Copying, 'Missing menu workload');
  assert.ok(duration(row.ListingMs) && Number.isFinite(row.Scale) && row.Scale > 0);
  assert.ok([row.HandlesBefore, row.HandlesAfter, row.WorkingSetBefore, row.WorkingSetAfter]
    .every(n => count(n) && n > 0) && duration(row.CpuMs), 'Missing resource measurements');
  assert.equal(row.Visits.length, labels.length * 7, 'Expected seven visits per control');
  for (const [index, visit] of row.Visits.entries()) {
    const pass = Math.floor(index / labels.length);
    assert.equal(visit.Label, labels[(index + pass) % labels.length], 'Menu rotation changed');
    assert.equal(typeof visit.CopyPending, 'boolean');
  }
  const pending = row.Visits.filter(v => v.CopyPending).length;
  assert.ok(count(row.ProgressReports) && row.Copying === (row.ProgressReports > 0) &&
    row.Copying === (pending > 0), 'Expected observed transfer progress only in copy runs');
  assert.equal(row.VerifiedBytes, row.Copying ? row.Visits.length * 16 * 1024 ** 2 : 0, 'Missing verified copies');
  const menu = timings(row.Visits.filter(v => v.Label !== 'Commands'));
  return {
    entries: row.Entries, copying: row.Copying, scale: row.Scale, listingMs: row.ListingMs,
    menu, palette: timings(row.Visits.filter(v => v.Label === 'Commands')), dispatcher: stats(row.DispatcherMs),
    withinMenuTarget: menu.open.p95 <= p95Target, cpuMs: row.CpuMs,
    handlesChange: row.HandlesAfter - row.HandlesBefore,
    workingSetChange: row.WorkingSetAfter - row.WorkingSetBefore,
    pending, progressReports: row.ProgressReports, verifiedBytes: row.VerifiedBytes,
  };
}

function checkManifests(report) {
  if (report == null) return null;
  const ids = ['com.sumafile.git', 'com.sumafile.remote', 'com.sumafile.sevenzip'];
  assert.deepEqual(report.Manifests.map(row => row.Id), ids, 'Unexpected plugin set');
  for (const row of report.Manifests) {
    assert.match(row.Version, /^\d+\.\d+\.\d+$/u);
    assert.match(row.Sha256, /^[0-9a-f]{64}$/u);
    assert.ok(count(row.Commands) && (row.Id === 'com.sumafile.sevenzip' || row.Commands > 0));
  }
  assert.equal(report.MenuVisits, mode.length * 7);
  assert.equal(report.PaletteVisits, mode.length * 7);
  assert.match(report.RetiredCommand, /^plugin:com\.sumafile\.git:[\w.-]+$/u);
  return report;
}

export function summarizeMenu(report) {
  assert.equal(report.passed, true);
  assert.equal(report.failure, null);
  assert.ok(report.openMilliseconds.length === 16 && report.openMilliseconds.every(duration));
  checkLayouts(report.layouts);
  assert.equal(report.load.length, mode.length);
  const samples = report.load.map(sample);
  assert.equal(new Set(samples.map(row => row.scale)).size, 1, 'Display scale changed');
  return { format: 3, releaseQualified: false, unit: 'milliseconds', menuOpenP95Target: p95Target,
    layouts: report.layouts, manifests: checkManifests(report.manifests), samples };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (process.argv.length !== 3) throw new Error('Supply the local menu JSON report.');
  const data = await readFile(process.argv[2], 'utf8');
  console.log(JSON.stringify(summarizeMenu(JSON.parse(data.replace(/^\uFEFF/u, ''))), null, 2));
}
