import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { parseWorkflow } from '../lib/workflow-policy.mjs';
import { missing, pwsh } from './powershell-fixture.mjs';

const workflow = () => parseWorkflow(readFileSync(
  new URL('../../.github/workflows/working-branch.yml', import.meta.url), 'utf8',
));

test('the standalone CI selector only handles live WorkingBranch pushes and never checks out code', () => {
  const route = workflow();
  assert.deepEqual(route.on, { push: { branches: ['WorkingBranch'] } });
  assert.deepEqual(route.permissions, { actions: 'write', contents: 'read', 'pull-requests': 'read' });
  assert.equal(route.jobs.select.if, 'github.event.deleted == false');
  assert.equal(route.jobs.select.steps.length, 1);
  assert.equal(route.jobs.select.steps[0].shell, 'pwsh');
  assert.equal(route.jobs.select.steps[0].uses, undefined);
});

// Run the workflow step with a local GitHub CLI double. No requests or dispatches leave this test.
function select(mode) {
  return pwsh(['-Command', `
    $ErrorActionPreference = 'Stop'
    function gh {
      $global:LASTEXITCODE = 0
      switch ($args -join ' ') {
        'api repos/example/SumaFile/pulls?state=open&base=main&head=example:WorkingBranch' {
          if ($env:CASE -eq 'lookup-error') { $global:LASTEXITCODE = 1; return }
          if ($env:CASE -eq 'open') { return '[{"number":21,"head":{"ref":"WorkingBranch","repo":{"full_name":"example/SumaFile"}}}]' }
          if ($env:CASE -eq 'fork') { return '[{"number":9,"head":{"ref":"WorkingBranch","repo":{"full_name":"other/SumaFile"}}}]' }
          return '[]'
        }
        'api repos/example/SumaFile/git/ref/heads/WorkingBranch --jq .object.sha' {
          if ($env:CASE -eq 'moved') { return 'new-tip' }
          return $env:GITHUB_SHA
        }
        'workflow run ci.yml --repo example/SumaFile --ref WorkingBranch' {
          if ($env:CASE -eq 'dispatch-error') { $global:LASTEXITCODE = 1 }
          Write-Host 'DISPATCH'
        }
        default { throw "Unexpected GitHub command: $args" }
      }
    }
    ${workflow().jobs.select.steps[0].run}`], { env: {
    ...process.env, CASE: mode, GITHUB_SHA: 'current-tip', GITHUB_REPOSITORY: 'example/SumaFile',
    GITHUB_REPOSITORY_OWNER: 'example', GH_TOKEN: '', GITHUB_TOKEN: '',
  } });
}

test('only a current standalone push starts a full CI dispatch', { skip: missing }, () => {
  for (const [mode, count] of [['open', 0], ['standalone', 1], ['fork', 1], ['moved', 0]]) {
    const result = select(mode);
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.stdout.match(/DISPATCH/gu)?.length ?? 0, count, mode);
  }
  for (const mode of ['lookup-error', 'dispatch-error']) assert.notEqual(select(mode).status, 0, mode);
});
