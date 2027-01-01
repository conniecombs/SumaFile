import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import test from 'node:test';
import { parseWorkflow } from '../lib/workflow-policy.mjs';

const workflow = parseWorkflow(readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8'));
const command = /^node -e '([^']+)'\s*$/.exec(workflow.jobs.required.steps[0].run)[1];
const invoke = (results, required = true) => spawnSync(process.execPath, ['-e', command], {
  env: { ...process.env, RESULTS: JSON.stringify(results), REQUIRE_INSTALLER: String(required) }, encoding: 'utf8',
}).status;
const successful = () => Object.fromEntries(workflow.jobs.required.needs.map(name => [name, { result: 'success' }]));
test('actual aggregate command fails closed for each failed, skipped or cancelled required gate', () => {
  assert.equal(invoke(successful()), 0);
  for (const name of workflow.jobs.required.needs) for (const result of ['failure', 'cancelled', 'skipped']) {
    const jobs = successful(); jobs[name].result = result; assert.notEqual(invoke(jobs), 0, `${name}: ${result}`);
  }
});
test('only optional installer skips are accepted on ordinary human PRs', () => {
  const jobs = successful(); jobs.installer.result = 'skipped';
  assert.equal(invoke(jobs, false), 0);
  jobs.quality.result = 'skipped'; assert.notEqual(invoke(jobs, false), 0);
});
test('prepared branch protection requires the aggregate check without administrator bypass', () => {
  const policy = JSON.parse(readFileSync(new URL('../../.github/branch-protection.json', import.meta.url), 'utf8'));
  assert.equal(policy.enforce_admins, true);
  assert.equal(policy.required_status_checks.strict, true);
  assert.deepEqual(policy.required_status_checks.contexts, ['CI required']);
  assert.equal(policy.allow_force_pushes, false);
});

// Interpret only the comparisons, conjunctions and prefix check used by these two conditions.
// Unknown syntax fails the test; the workflow never supplies executable JavaScript.
function requiredFor(expression, event) {
  const fields = {
    'github.event_name': event.name,
    'github.ref_name': event.ref,
    'github.event.pull_request.user.login': event.author,
    'github.head_ref': event.head ?? '',
    'github.event.pull_request.head.repo.full_name': event.source ?? 'example/SumaFile',
    'github.repository': 'example/SumaFile',
  };
  const terms = expression.trim().replace(/^\$\{\{\s*|\s*\}\}$/gu, '').split(/\s+\|\|\s+/u);
  return terms.map(term => {
    const prefix = /^startsWith\(github.head_ref, '([^']+)'\)$/u.exec(term);
    if (prefix) return fields['github.head_ref'].startsWith(prefix[1]);
    const checks = term.replace(/^\((.*)\)$/u, '$1').split(/\s+&&\s+/u);
    return checks.map(check => {
      const match = /^(github\.[a-z_.]+) == (?:'([^']+)'|(github\.repository))$/u.exec(check);
      assert.ok(match && Object.hasOwn(fields, match[1]), check);
      return fields[match[1]] === (match[2] ?? fields[match[3]]);
    }).every(Boolean);
  }).some(Boolean);
}

test('actual installer eligibility and aggregate policy agree for each event', () => {
  for (const [event, required] of [
    [{ name: 'workflow_dispatch', ref: 'WorkingBranch' }, true],
    [{ name: 'pull_request', head: 'WorkingBranch' }, true],
    [{ name: 'pull_request', head: 'WorkingBranch', source: 'someone/fork' }, false],
    [{ name: 'push', ref: 'main' }, false],
    [{ name: 'workflow_dispatch', ref: 'main' }, true],
    [{ name: 'pull_request', head: 'feature', author: 'developer' }, false],
    [{ name: 'pull_request', head: 'upgrade', author: 'dependabot[bot]' }, true],
    [{ name: 'pull_request', head: 'connie/maintenance/pins', author: 'developer' }, true],
  ]) {
    const scheduled = requiredFor(workflow.jobs.installer.if, event);
    const gated = requiredFor(workflow.jobs.required.steps[0].env.REQUIRE_INSTALLER, event);
    assert.equal(scheduled, required, JSON.stringify(event));
    assert.equal(gated, required, JSON.stringify(event));
    const jobs = successful();
    for (const result of ['skipped', 'failure', 'cancelled']) {
      jobs.installer.result = result;
      assert.equal(invoke(jobs, gated) === 0, !required && result === 'skipped');
    }
  }
});

test('installer can overlap WinUI but both independently block a full run', () => {
  assert.deepEqual(workflow.jobs.installer.needs, ['quality', 'repo-checks', 'security', 'build']);
  for (const name of ['installer', 'winui']) assert.ok(workflow.jobs.required.needs.includes(name));
});
