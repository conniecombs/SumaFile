// The desktop harness records the first open separately. Recompute return
// times from the individual visits so a partial report cannot pass a budget.
function requireSample(condition, message) {
  if (!condition) throw new Error(message);
}

const count = n => Number.isSafeInteger(n) && n >= 0;
const positive = n => Number.isFinite(n) && n > 0;
const ordered = values => [...values].sort((a, b) => a - b);
const median = sorted => (sorted[Math.floor((sorted.length - 1) / 2)] + sorted[Math.floor(sorted.length / 2)]) / 2;
const percentile = (sorted, p) => sorted[Math.ceil(sorted.length * p / 100) - 1];

function summarizeSwitches(row, summary) {
  if (!row) return null;
  const { visits, checkedRows, created, samples } = row;
  requireSample(summary.populatedPeer && row.view === summary.view && count(visits) && visits > 0 && visits <= 2000
    && count(checkedRows) && checkedRows >= visits && count(created), 'Incomplete folder switch checks');
  requireSample(Array.isArray(samples) && samples.length === 1 + Math.ceil(visits / 100)
    && samples.every((entry, i) => entry?.visit === Math.min(100 * i, visits)
      && count(entry.handles) && count(entry.privateBytes) && entry.privateBytes > 0 && count(entry.created)
      && (i ? entry.created >= samples[i - 1].created : entry.created === 0))
    && samples.at(-1).created === created, 'Missing or inconsistent switch samples');
  return { visits, checkedRows, created, samples: samples.map(({ visit, created, handles, privateBytes }) =>
    ({ visit, created, handles, privateBytes })) };
}

export function summarizeFolderRun(report) {
  requireSample(report?.passed === true && report.failure == null && Array.isArray(report.results),
    'Expected a completed, successful Performance report');
  const results = report.results;
  const single = (scenario, optional = false) => {
    const rows = results.filter(r => r?.scenario === scenario);
    if (optional && !rows.length) return null;
    requireSample(rows.length === 1, 'Expected one ' + scenario + ' result');
    return rows[0];
  };
  const requested = single('window-theme', true);
  const theme = requested ? requested.theme : 'system';
  const cadence = single('idle-cadence', true);
  if (cadence) {
    requireSample(positive(cadence.fps) && count(cadence.frames) && cadence.frames > 0
      && typeof cadence.foreground === 'boolean', 'Invalid idle rendering sample');
  }
  const warm = single('warm-median');
  const { view, visits, populatedPeer } = warm;
  requireSample(['light', 'dark', 'system'].includes(theme) && ['list', 'details'].includes(view)
    && typeof populatedPeer === 'boolean', 'Unknown theme, view or peer folder');
  const opens = results.filter(r => r?.scenario === 'measured-open');
  requireSample(count(visits) && visits >= 5 && visits <= 100 && opens.length === visits + 1,
    'Expected one initial open and all return visits');
  for (const [i, row] of opens.entries()) {
    requireSample(row.run === i && row.total === 100000 && positive(row.first) && positive(row.ready)
      && row.ready >= row.first && count(row.allocated) && typeof row.foreground === 'boolean',
      'Invalid measured-open sample at visit ' + i);
  }
  const returns = opens.slice(1);
  const times = returns.map(r => r.first);
  const sorted = ordered(times);
  const distribution = {
    first: median(sorted), ready: median(ordered(returns.map(r => r.ready))),
    p95: percentile(sorted, 95), p99: percentile(sorted, 99), maximum: sorted.at(-1),
  };
  for (const [key, value] of Object.entries(distribution)) {
    requireSample(positive(warm[key]) && Math.abs(warm[key] - value) <= 1e-6,
      'Return visit summary disagrees with raw samples for ' + key);
  }
  return {
    theme, view, visits, populatedPeer, initial: opens[0].first, times, ...distribution,
    foreground: returns.filter(row => row.foreground).length,
    idle: cadence ? { fps: cadence.fps, foreground: cadence.foreground } : null,
    allocated: Math.round(returns.reduce((sum, row) => sum + row.allocated, 0) / visits),
    stress: summarizeSwitches(single('stress-switch', true), warm),
  };
}

// The idle sample is a separate observation. Focus can change after the timed returns.
export function folderConditions({ foreground, visits, idle }) {
  const focus = `${foreground} of ${visits} returns in the foreground`;
  if (!idle) return focus;
  return `${focus} · idle sample ${idle.fps.toFixed(1)} fps (${idle.foreground ? 'foreground' : 'background'})`;
}

// Timing limits are machine-specific. Requiring a switch count also
// requires two populated folders, even when the control limit is zero.
export function checkFolderRun(run, { maxP95Ms, minVisits, minSwitches, maxControls }) {
  const errors = [];
  if (run.visits < minVisits) errors.push('fewer than ' + minVisits + ' timed returns');
  if (run.p95 > maxP95Ms) errors.push('p95 above ' + maxP95Ms + ' ms');
  if ((run.stress?.visits ?? 0) < minSwitches) errors.push('fewer than ' + minSwitches + ' switches');
  if (maxControls !== undefined) {
    if (!run.stress) errors.push('missing switch test for row control limit');
    else if (run.stress.created > maxControls) errors.push('more than ' + maxControls + ' new row controls');
  }
  return errors;
}
