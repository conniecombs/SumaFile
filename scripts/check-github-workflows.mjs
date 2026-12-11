import { readFileSync, readdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { actionPinFindings, parseWorkflow, validateWorkflows } from './lib/workflow-policy.mjs';

const root = resolve(import.meta.dirname, '..');
try {
  const workflows = Object.fromEntries(readdirSync(resolve(root, '.github/workflows'))
    .filter(name => /\.ya?ml$/.test(name))
    .map(name => [name, parseWorkflow(readFileSync(resolve(root, '.github/workflows', name), 'utf8'))]));
  const dependabot = parseWorkflow(readFileSync(resolve(root, '.github/dependabot.yml'), 'utf8'));
  const findings = validateWorkflows(workflows, dependabot, path => readFileSync(resolve(root, path), 'utf8'));
  // As text, for the comments, and with the composite actions, which are not workflows.
  for (const path of [
    ...readdirSync(resolve(root, '.github/workflows')).filter(name => /\.ya?ml$/.test(name)).map(name => `.github/workflows/${name}`),
    ...readdirSync(resolve(root, '.github/actions')).map(name => `.github/actions/${name}/action.yml`),
  ]) findings.push(...actionPinFindings(path, readFileSync(resolve(root, path), 'utf8')));
  if (findings.length) throw new Error(findings.join('\n'));
  console.log('Workflow triggers, job gates, permissions, actions and packaging contracts are valid.');
} catch (error) {
  console.error(`GitHub workflow check failed: ${error.message}`);
  process.exitCode = 1;
}
