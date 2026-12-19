import { readFileSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { parseArgs } from 'node:util';
import { checkFolderRun, folderConditions, summarizeFolderRun } from './lib/folder-performance.mjs';
import { folderReport } from './lib/folder-performance-html.mjs';

const usage = `Usage: node scripts/report-folder-performance.mjs [options] <run directory or report.json> ...
  --html FILE           Write a new, standalone HTML report
  --min-visits N        Require N or more timed returns per run
  --min-switches N      Require N or more switches between populated folders
  --max-p95-ms MS       Limit the 95th percentile of first-row layout time on return
  --max-controls N      Limit new row controls during the switch test
Exit codes: 0 passed, 1 budget missed, 2 invalid input.`;

function main() {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      help: { type: 'boolean', short: 'h' }, html: { type: 'string' },
      'min-visits': { type: 'string' }, 'min-switches': { type: 'string' },
      'max-p95-ms': { type: 'string' }, 'max-controls': { type: 'string' },
    },
  });
  if (values.help) return console.log(usage);
  if (!positionals.length) throw new Error(usage);
  function limit(key, min, fractional = false) {
    const raw = values[key];
    if (raw === undefined) return undefined;
    const value = Number(raw);
    if (!/^\d+(?:\.\d+)?$/u.test(raw) || !Number.isFinite(value) || value < min
        || (fractional ? value === 0 : !Number.isSafeInteger(value))) {
      throw new Error('Invalid value for --' + key);
    }
    return value;
  }
  const limits = {
    minVisits: limit('min-visits', 1), minSwitches: limit('min-switches', 1),
    maxP95Ms: limit('max-p95-ms', 0, true), maxControls: limit('max-controls', 0),
  };
  const runs = positionals.map((file, i) => {
    const path = statSync(file).isDirectory() ? join(file, 'reports', 'Performance', 'report.json') : file;
    try {
      const run = summarizeFolderRun(JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/u, '')));
      return { ...run, number: i + 1, errors: checkFolderRun(run, limits) };
    } catch (error) {
      throw new Error(path + ' — ' + error.message);
    }
  });
  for (const run of runs) {
    const { number, view, theme, visits, populatedPeer, first, p95, p99, maximum, stress, errors } = run;
    const label = `#${number} ${view} / ${theme} / ${populatedPeer ? 'full' : 'empty'} peer`;
    console.log(`${label} | ${visits} returns | median ${first.toFixed(2)} ms | p95 ${p95.toFixed(2)} ms`
      + ` | p99 ${p99.toFixed(2)} ms | max ${maximum.toFixed(2)} ms`);
    console.log(`  ${folderConditions(run)}`);
    if (stress) console.log(`  ${stress.visits} switches, ${stress.checkedRows} rows checked, ${stress.created} new controls`);
    if (errors.length) {
      process.exitCode = 1;
      console.error(label + ' — ' + errors.join(', '));
    }
  }
  if (values.html !== undefined) {
    if (!/\.html?$/iu.test(values.html)) throw new Error('Use an .html output path');
    writeFileSync(values.html, folderReport(runs, limits), { flag: 'wx' });
    console.log('Wrote ' + values.html);
  }
}

try {
  main();
} catch (error) {
  console.error(error.message);
  process.exitCode = 2;
}
