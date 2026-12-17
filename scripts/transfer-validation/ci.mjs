// Only data crosses the job boundary. Module names and numeric limits are
// validated before producing the matrix and again on the Windows runner.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { appendFileSync, mkdirSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { settings, matrix, planComparison } from './options.mjs';
import { combine, failed, failure, writeReport } from './report.mjs';

const env = process.env;
const output = (key, value) => appendFileSync(env.GITHUB_OUTPUT, key + '=' + value + '\n');
const sha = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim();
const gh = (...args) => execFileSync('gh', args, { encoding: 'utf8', timeout: 120000 });
const historyName = 'transfer-validation-history';
function previous(name) {
  const path = 'repos/' + env.GITHUB_REPOSITORY + '/actions/artifacts?per_page=100&name=' + name;
  try {
    const data = JSON.parse(gh('api', path));
    return data.artifacts.find(
      a =>
        a.name === name &&
        !a.expired &&
        String(a.workflow_run.id) !== env.GITHUB_RUN_ID &&
        a.workflow_run.head_repository_id === a.workflow_run.repository_id,
    )?.workflow_run.id;
  } catch {
    console.warn('Artifact lookup unavailable. Running without previous history.');
  }
}

if (process.argv[2] === 'plan') {
  const fields = [
    'profile',
    'modules',
    'size',
    'filesystem',
    'seed',
    'cases',
    'sweeps',
    'runs',
    'seconds',
    'strict',
    'baseline',
  ];
  const raw = Object.fromEntries(fields.map(k => [k, env['SF_' + k.toUpperCase()]]));
  const { options, notice } = planComparison(settings(raw, parseInt(sha.slice(0, 8), 16)), process.cwd());
  const skip =
    env.GITHUB_EVENT_NAME === 'schedule' &&
    options.profile === 'comprehensive' &&
    Boolean(previous('transfer-validation-nightly-' + sha));
  output('sha', sha);
  output('skip', String(skip));
  output('options', JSON.stringify(options));
  output('matrix', JSON.stringify(matrix(options)));
  appendFileSync(
    env.GITHUB_STEP_SUMMARY,
    (skip ? 'Already validated ' : 'Selected ') +
      sha +
      ' • ' +
      options.profile +
      ' • seed ' +
      options.seed +
      '\n\n' +
      options.modules.join(', ') +
      '\n' +
      (notice ? '\n' + notice + '\n' : ''),
  );
} else {
  assert.equal(process.argv[2], 'combine');
  const options = settings(JSON.parse(env.SF_VALIDATION_OPTIONS));
  const parts = [];
  try {
    gh(
      'run',
      'download',
      env.GITHUB_RUN_ID,
      '--repo',
      env.GITHUB_REPOSITORY,
      '--pattern',
      'transfer-evidence-*',
      '--dir',
      'evidence',
    );
    const entries = readdirSync('evidence');
    // gh may flatten a single artifact, depending on its version and selector.
    for (const dir of entries.includes('Report.json') ? ['.'] : entries) {
      try {
        parts.push(JSON.parse(readFileSync(join('evidence', dir, 'Report.json'), 'utf8')));
      } catch {
        console.error('Incomplete report for ' + dir);
      }
    }
  } catch {
    console.error('Evidence download failed');
  }
  const report = combine(options, sha, parts);
  if (env.SF_MATRIX_RESULT !== 'success')
    report.tests.push(failure('infrastructure', 'Windows jobs', env.SF_MATRIX_RESULT ?? 'missing result'));
  let history = [];
  if (options.modules.includes('benchmark')) {
    const id = previous(historyName);
    if (id)
      try {
        gh(
          'run',
          'download',
          String(id),
          '--repo',
          env.GITHUB_REPOSITORY,
          '--name',
          historyName,
          '--dir',
          'previous',
        );
        const rows = JSON.parse(readFileSync('previous/PerformanceHistory.json', 'utf8'));
        assert(
          Array.isArray(rows) &&
            rows.every(r => r.provider === 'github-hosted' && /^[a-f0-9]{40}$/.test(r.runSha)),
        );
        history = rows;
      } catch {
        report.warnings.push('Prior trend data unavailable. This run still uses a paired baseline.');
      }
  }
  mkdirSync('combined');
  writeReport('combined', report, history);
  appendFileSync(env.GITHUB_STEP_SUMMARY, readFileSync('combined/Summary.md'));
  if (failed(report)) process.exitCode = 1;
}
