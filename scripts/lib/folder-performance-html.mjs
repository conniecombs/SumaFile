import { folderConditions } from './folder-performance.mjs';

// Only validated numeric observations and enum values are included.
// Host paths, fixture names and other report details stay on the test PC.
const number = n => n.toLocaleString('en-US');
const ms = n => n.toFixed(1);
const mib = bytes => (bytes / 1048576).toFixed(1);

function graph(run, max) {
  const width = 600 / run.times.length;
  const marks = run.times.map((value, i) => {
    const height = value / max * 110;
    return `<rect x="${i * width}" y="${112 - height}" width="${width * .78}" height="${height}"
      class="${value > run.p95 ? 'tail' : 'usual'}"><title>Visit ${i + 1} · ${ms(value)} ms</title></rect>`;
  });
  const y = 112 - run.first / max * 110;
  return `<svg viewBox="0 0 600 114" role="img" aria-label="First row by visit. Median ${ms(run.first)} milliseconds, maximum ${ms(run.maximum)} milliseconds">
    ${marks.join('')}
    <path d="M0 ${y}H600" stroke="currentColor" stroke-width="1.6" stroke-dasharray="6 4"/>
  </svg><div class="axis"><span>Visit 1</span><span>0–${max} ms</span><span>Visit ${run.visits}</span></div>`;
}

function switchTable(stress) {
  if (!stress) return '<p>No switch test in this run.</p>';
  const { samples, visits, created, checkedRows } = stress;
  const begin = samples[0];
  const end = samples.at(-1);
  return `<h3>${number(visits)} folder switches</h3>
    <p>${number(checkedRows)} rows checked · ${created} new row ${created === 1 ? 'control' : 'controls'}</p>
    <p>Private memory ${mib(begin.privateBytes)} → ${mib(end.privateBytes)} MiB<br>
    Handles ${number(begin.handles)} → ${number(end.handles)}</p>
    <details><summary>View resource samples</summary>
      <table><thead><tr><th>Switch</th><th>Controls</th><th>Private MiB</th><th>Handles</th></tr></thead>
      <tbody>${samples.map(s => `<tr><th scope="row">${number(s.visit)}</th><td>${s.created}</td>
        <td>${mib(s.privateBytes)}</td><td>${number(s.handles)}</td></tr>`).join('')}</tbody></table>
    </details>`;
}

function panel(run, max) {
  return `<article>
    <header><h2>#${run.number} &nbsp;${run.view} · ${run.theme}</h2>
    <span>${run.populatedPeer ? 'Two full folders' : 'Empty peer'}</span></header>
    ${run.errors.length ? `<p class="miss">${run.errors.join(' · ')}</p>` : ''}
    <dl>${[['Median',run.first],['95th',run.p95],['99th',run.p99],['Maximum',run.maximum]]
      .map(([name, value]) => `<div><dt>${name}</dt><dd>${ms(value)}<small> ms</small></dd></div>`).join('')}</dl>
    ${graph(run, max)}
    <p>First open ${ms(run.initial)} ms · ${folderConditions(run)}<br>
    Average managed allocation per return ${number(run.allocated)} bytes</p>
    <details><summary>View return times in milliseconds</summary><ol>${run.times.map(t => `<li>${t.toFixed(2)}</li>`).join('')}</ol></details>
    ${switchTable(run.stress)}
  </article>`;
}

export function folderReport(runs, limits) {
  const max = Math.ceil(Math.max(...runs.map(r => r.maximum)) / 10) * 10;
  const rules = [
    limits.minVisits && 'Returns ≥ ' + limits.minVisits,
    limits.maxP95Ms && '95th percentile ≤ ' + limits.maxP95Ms + ' ms',
    limits.minSwitches && 'Switches ≥ ' + number(limits.minSwitches),
    limits.maxControls !== undefined && 'New controls ≤ ' + number(limits.maxControls),
  ].filter(Boolean);
  const missed = runs.filter(r => r.errors.length).length;
  const status = missed ? missed + ' failed' : 'All checks passed';
  return `<!doctype html>
<html lang="en">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
<title>SumaFile · Folder performance</title>
<style>
*{box-sizing:border-box}
:root{color-scheme:light dark;--page:#f0f5f7;--surface:#fff;--ink:#172e3e;--muted:#455f70;
--accent:#006b68;--bar:#399e99;--warn:#ae4206;--line:#ccdae1}
@media(prefers-color-scheme:dark){:root{--page:#111e28;--surface:#192e3c;--ink:#ebf4f9;--muted:#adc2d1;
--accent:#7fe5d8;--bar:#47b5aa;--warn:#ffaf72;--line:#355064}}
body{margin:auto;max-width:1280px;background:var(--page);color:var(--ink);font:15px/1.55 'Segoe UI',sans-serif;
font-variant-numeric:tabular-nums;padding:clamp(14px,4vw,52px)}
main{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,475px),1fr));gap:20px;margin:24px 0}
article{background:var(--surface);border:1px solid var(--line);border-radius:15px;padding:clamp(16px,2.3vw,30px);min-width:0}
header,.axis,dl{display:flex;align-items:baseline;justify-content:space-between;flex-wrap:wrap;gap:8px}
b,summary{color:var(--accent)} h1,h2,h3{margin:0;line-height:1.25}
h1{font-size:clamp(28px,4vw,40px);margin:6px 0 14px;letter-spacing:-.03em}
h2{text-transform:capitalize;font-size:21px}h3{font-size:17px;border-top:1px solid var(--line);padding-top:16px;margin-top:18px}
dd{margin:0;font-size:clamp(18px,2vw,25px);font-weight:650}
p,dt,.axis,small,header span,footer{color:var(--muted)}small,dt,.axis,header span{font-size:13px;font-weight:400}
p{margin:8px 0}svg{display:block;width:100%}.usual{fill:var(--bar)}.tail{fill:var(--warn)}
.miss{color:var(--warn);font-weight:600}summary{cursor:pointer;font-weight:600}
table{width:100%;border-collapse:collapse;text-align:right;font-size:14px}
td,th{border-bottom:1px solid var(--line);padding:5px}
@media(max-width:410px){table{font-size:12px}td,th{padding:4px 2px}}
ol{columns:7em;list-style-position:inside;padding:0}
li::marker{color:var(--muted);font-size:12px}
@media print{article{break-inside:avoid}details:not([open]){display:none}body{padding:0}}
</style>
<b>SumaFile &nbsp; / &nbsp; WinUI desktop</b>
<h1>Returns to a 100,000-file folder</h1>
<p>Each bar measures time to the first real row. The dashed line marks the median.
<span class="miss">Orange</span> marks visits above the 95th percentile.</p>
${rules.length ? `<p>${rules.join(' &nbsp; · &nbsp; ')} &nbsp; <b class="${missed ? 'miss' : ''}">${status}</b></p>` : ''}
<main>${runs.map(r => panel(r, max)).join('')}</main>
<footer>Reports appear in input order. Initial opens and switch tests are excluded from the percentiles.
The operating system may cache files. Compare runs with the same workload, storage and background activity.
Private memory covers the whole process. New controls are counted from the start of each switch test.</footer>
</html>
`;
}
