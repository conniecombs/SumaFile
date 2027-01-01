import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { matrix } from './options.mjs';
import { isDeepStrictEqual } from 'node:util';
import { validDrivers, validSource } from './inputs.mjs';

export const schema = 2;
export function failed(report) {
  return report.tests.some(t => !t.passed) || report.modules.some(id => !report.tests.some(t => t.module === id));
}

export function failure(module, name, error) {
  return {
    module,
    name,
    passed: false,
    error: String(error.stack ?? error).slice(0, 12000),
    differences: error.differences,
    reproduction: error.reproduction,
  };
}

// Accept a future hardware runner through the same evidence format. Its suite
// and provider must match the plan, so it cannot satisfy a hosted check by accident.
export function combine(options, sha, parts, provider = 'github-hosted') {
  const result = {
    schema,
    sha,
    provider,
    group: 'combined',
    options,
    modules: options.modules,
    started: new Date().toISOString(),
    tests: [],
    warnings: [],
    performance: [],
    resources: [],
    machines: [],
    drivers: {},
  };
  const expected = matrix(options).include;
  if (parts.some(p => !expected.some(row => row.group === p?.group)))
    result.tests.push(failure('infrastructure', 'group coverage', 'Unexpected group report'));
  for (const { group, modules } of expected) {
    const found = parts.filter(p => p?.group === group);
    const [r] = found;
    if (
      found.length !== 1 ||
      r.schema !== schema ||
      r.sha !== sha ||
      r.provider !== provider ||
      !validSource(r.source, sha) ||
      (result.source && !isDeepStrictEqual(r.source, result.source)) ||
      !isDeepStrictEqual(r.options, { ...options, modules }) ||
      !isDeepStrictEqual(r.modules, modules) ||
      !Array.isArray(r.tests) ||
      !Array.isArray(r.warnings) ||
      !Array.isArray(r.performance) ||
      !Array.isArray(r.resources) ||
      r.tests.some(
        t => typeof t?.passed !== 'boolean' || (!modules.includes(t.module) && t.module !== 'infrastructure'),
      ) ||
      r.status !== (failed(r) ? 'failed' : 'passed') ||
      (r.status === 'passed' && !validDrivers(r))
    ) {
      result.tests.push(failure('infrastructure', group, 'Missing, duplicate or mismatched group report'));
      continue;
    }
    result.source ??= r.source;
    result.drivers[group] = r.drivers;
    if (r.started < result.started) result.started = r.started;
    result.machines.push({ group, ...r.machine });
    for (const key of ['tests', 'warnings', 'performance', 'resources']) result[key].push(...r[key]);
    for (const id of modules)
      if (!r.tests.some(t => t.module === id))
        result.tests.push(failure(id, 'Missing coverage', 'No test cases recorded'));
  }
  return result;
}

function escape(value) {
  return String(value)
    .replace(/[\x00-\x08\x0b\x0c\x0e-\x1f]/g, '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&apos;');
}
const json = x => JSON.stringify(x, null, 2) + '\n';
const duration = t => ((t.ms ?? 0) / 1000).toFixed(3);

function csv(rows, columns) {
  const cell = v => '"' + String(v ?? '').replaceAll('"', '""') + '"';
  return [columns.join(','), ...rows.map(row => columns.map(k => cell(row[k])).join(','))].join('\n') + '\n';
}

function markdown(r) {
  const lines = [
    '## Transfer Engine Validation • ' + (failed(r) ? 'FAIL' : 'PASS'),
    '',
    '`' + r.sha + '` · ' + r.options.profile + ' · seed `' + r.options.seed + '` · ' + r.provider,
    ...(r.source ? ['', 'Checkout SHA-256 `' + r.source.sha256 + '` · ' + r.source.files + ' files'] : []),
    '',
    '| Module | Passed | Failed | Seconds |',
    '| --- | ---: | ---: | ---: |',
  ];
  for (const id of new Set([...r.modules, ...r.tests.map(x => x.module)])) {
    const items = r.tests.filter(t => t.module === id),
      pass = items.filter(t => t.passed).length;
    lines.push(
      '| ' +
        id +
        ' | ' +
        pass +
        ' | ' +
        (items.length ? items.length - pass : 'MISSING') +
        ' | ' +
        (items.reduce((n, t) => n + (t.ms ?? 0), 0) / 1000).toFixed(2) +
        ' |',
    );
  }
  lines.push('');
  for (const test of r.tests.filter(t => !t.passed).slice(0, 30))
    lines.push(
      '- **' +
        escape(test.module) +
        '** ' +
        escape(test.name) +
        ' — ' +
        escape(test.error?.split('\n')[0].slice(0, 240)),
    );
  for (const warning of r.warnings) lines.push('- Warning — ' + escape(warning));
  if (r.performance.length) {
    lines.push('', '| Workload | Median seconds | Median throughput loss |', '| --- | ---: | ---: |');
    for (const t of r.tests.filter(t => t.module === 'benchmark' && t.details?.medianSeconds)) {
      const name = t.name.split(' ')[0];
      const loss = r.tests.find(a => a.name === name + ' throughput regression')?.details?.medianLossPercent;
      lines.push(
        '| ' +
          escape(name) +
          ' | ' +
          t.details.medianSeconds.toFixed(3) +
          ' | ' +
          (Number.isFinite(loss) ? loss.toFixed(2) + '%' : '—') +
          ' |',
      );
    }
  }
  lines.push(
    '',
    'Open Report.html for individual checks, measurements and failure details. Counts are validation cases. Grouped tests list their own totals.',
    '',
  );
  return lines.join('\n');
}

export function writeReport(dir, r, history = []) {
  r.finished = new Date().toISOString();
  r.status = failed(r) ? 'failed' : 'passed';
  const save = (name, value) => writeFileSync(join(dir, name), value);
  const failures = r.tests.filter(t => !t.passed);
  save('Report.json', json(r));
  save('Summary.md', markdown(r));
  save(
    'IntegrityReport.json',
    json({
      sha: r.sha,
      source: r.source,
      drivers: r.drivers,
      seed: r.options.seed,
      tests: r.tests.filter(t =>
        [
          'integrity',
          'operations',
          'regressions',
          'faults',
          'crash',
          'filesystem',
          'concurrency',
          'randomized',
          'network',
        ].includes(t.module),
      ),
    }),
  );
  save('Performance.json', json(r.performance));
  const rows = [
    ...history.filter(row => row.runSha !== r.sha),
    ...r.performance.map(row => ({
      ...row,
      runSha: r.sha,
      profile: r.options.profile,
      size: r.options.size,
      provider: r.provider,
      date: r.started,
    })),
  ].slice(-3000);
  save('PerformanceHistory.json', json(rows));
  save(
    'PerformanceHistory.csv',
    csv(rows, [
      'date',
      'provider',
      'runSha',
      'profile',
      'size',
      'name',
      'side',
      'pair',
      'sha',
      'files',
      'bytes',
      'seconds',
      'filesPerSecond',
      'mibPerSecond',
      'firstProgress',
      'firstPublish',
      'cpuSeconds',
      'peakWorkingSetBytes',
      'peakHandles',
      'peakThreads',
    ]),
  );
  save(
    'ResourceUsage.csv',
    csv(r.resources, [
      'module',
      'sequence',
      'elapsedMs',
      'privateBytes',
      'workingSetBytes',
      'peakWorkingSetBytes',
      'handles',
      'threads',
      'cpuSeconds',
    ]),
  );
  const baseline = r.performance.find(row => row.side === 'baseline')?.sha;
  save(
    'FailureReproduction.json',
    json({
      schema,
      sha: r.sha,
      source: r.source,
      drivers: r.drivers,
      options: { ...r.options, baseline: baseline ?? r.options.baseline },
      command: r.options.physical
        ? null
        : 'npm run validate:transfers -- --replay FailureReproduction.json' + (r.workingTree ? ' --working-tree' : ''),
      ...(r.options.physical && { notice: 'Select the physical test device again after verifying its identity.' }),
      workingTree: r.workingTree,
      failures,
    }),
  );
  save(
    'JUnit.xml',
    '<?xml version="1.0" encoding="UTF-8"?>\n' +
      `<testsuite name="Transfer validation" tests="${r.tests.length}" failures="${failures.length}">\n` +
      r.tests
        .map(
          t =>
            `  <testcase classname="${escape(t.module)}" name="${escape(t.name)}" time="${duration(t)}">` +
            (t.passed ? '' : `<failure message="${escape(t.name)}">${escape(t.error)}</failure>`) +
            '</testcase>',
        )
        .join('\n') +
      '\n</testsuite>\n',
  );
  save(
    'Report.html',
    `<!doctype html><html lang="en"><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>Transfer validation</title>
<style>body{max-width:72rem;margin:auto;padding:1rem;font:16px/1.5 system-ui;color:#15293b}input{padding:.6rem;width:50%}
details{border-bottom:1px solid #ccd5de;padding:.45rem}summary{cursor:pointer}pre{white-space:pre-wrap;overflow-wrap:anywhere}
b{color:#066542}.bad b,.bad{color:#a62516}small{color:#45576b}</style>
<h1>Transfer validation · ${r.status}</h1>
<p>${escape(r.sha)} · ${escape(r.options.profile)} · seed ${r.options.seed} · ${r.tests.length} cases · ${failures.length} failures</p>
${r.warnings.map(w => '<p>' + escape(w) + '</p>').join('')}
<p><a href="Summary.md">Summary</a> · <a href="PerformanceHistory.csv">Benchmarks</a> · <a href="ResourceUsage.csv">Resources</a> · <a href="FailureReproduction.json">Replay</a></p>
<input aria-label="Filter" placeholder="Search modules and checks" id="search"> <label><input type="checkbox" id="errors" style="width:auto"> Failures only</label>
${r.tests
  .map(
    t =>
      '<details class="' +
      (t.passed ? 'ok' : 'bad') +
      '"><summary><b>' +
      (t.passed ? 'PASS' : 'FAIL') +
      '</b> · ' +
      escape(t.module) +
      ' · ' +
      escape(t.name) +
      ' <small>' +
      duration(t) +
      's</small></summary><pre>' +
      escape(t.passed ? json(t.details ?? {}) : t.error) +
      '</pre></details>',
  )
  .join('\n')}
<script>document.oninput=()=>{for(const row of document.querySelectorAll('details'))
row.hidden=(document.querySelector('#errors').checked && !row.classList.contains('bad')) ||
!row.innerText.toLowerCase().includes(document.querySelector('#search').value.toLowerCase())}</script></html>`,
  );
}
