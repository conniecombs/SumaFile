import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { resolve } from 'node:path';
import test from 'node:test';
import { parseWorkflow, validateWorkflows } from '../lib/workflow-policy.mjs';

// CI has options on its "Run workflow" form. A push has none of them, and neither has a run that the maintenance
// automation starts (scripts/lib/publish-maintenance.mjs dispatches CI with a branch and nothing else): such a run
// is taken for CI in full by the nightly and by the merge gate. So every option adds to a run or changes when its
// jobs run, none takes a check away, and a run without options is the run a push makes.
const root = resolve(import.meta.dirname, '../..');
const readScript = path => readFileSync(resolve(root, path), 'utf8');
const source = () => ({
  workflows: Object.fromEntries(readdirSync(resolve(root, '.github/workflows')).filter(name => /\.ya?ml$/.test(name))
    .map(name => [name, parseWorkflow(readFileSync(resolve(root, '.github/workflows', name), 'utf8'))])),
  dependabot: parseWorkflow(readFileSync(resolve(root, '.github/dependabot.yml'), 'utf8')),
});
const findings = change => {
  const { workflows, dependabot } = source();
  change(workflows['ci.yml'], workflows);
  return validateWorkflows(workflows, dependabot, readScript);
};
const step = (job, name) => job.steps.find(current => current.name === name);
const flat = text => String(text ?? '').replace(/\s+/gu, ' ').trim();

test('the form offers five options, and each is off or at its usual number until it is chosen', () => {
  const inputs = source().workflows['ci.yml'].on.workflow_dispatch.inputs;
  assert.deepEqual(Object.keys(inputs), ['guide_pictures', 'benchmark_kit', 'keep_going', 'made_up_cases', 'crash_sweeps']);
  for (const name of ['guide_pictures', 'benchmark_kit', 'keep_going']) {
    assert.equal(inputs[name].type, 'boolean', name);
    assert.equal(inputs[name].default, false, name);
  }
  assert.deepEqual([inputs.made_up_cases.type, inputs.made_up_cases.options, inputs.made_up_cases.default], ['choice', ['1', '20', '100'], '1']);
  assert.deepEqual([inputs.crash_sweeps.type, inputs.crash_sweeps.options, inputs.crash_sweeps.default], ['choice', ['3', '10'], '3']);
  for (const [name, input] of Object.entries(inputs)) assert.ok(input.description.length > 15, `${name} says what it does`);
  assert.deepEqual(findings(() => {}), []);
});

test('a push, and a run started without options, test with the usual numbers', () => {
  const ci = source().workflows['ci.yml'];
  // On a push there are no inputs at all: each value falls back to the number it always was.
  const rust = step(ci.jobs.quality, 'Run tests').env;
  assert.equal(rust.SUMAFILE_CRASH_SWEEPS, "${{ inputs.crash_sweeps || '3' }}");
  assert.equal(rust.SUMAFILE_FUZZ_CASES, "${{ inputs.made_up_cases || '1' }}");
  assert.equal(step(ci.jobs.winui, 'Run WinUI tests').env.SUMAFILE_FUZZ_CASES, "${{ inputs.made_up_cases || '1' }}");

  assert.ok(findings(ci => { step(ci.jobs.quality, 'Run tests').env.SUMAFILE_CRASH_SWEEPS = '${{ inputs.crash_sweeps }}'; })
    .some(error => error.includes('crash sweeps must fall back to 3')));
  assert.ok(findings(ci => { ci.on.workflow_dispatch.inputs.crash_sweeps.options = ['1', '3']; })
    .some(error => error.includes('fewer crash sweeps than a push')));
  assert.ok(findings(ci => { ci.on.workflow_dispatch.inputs.made_up_cases.default = '100'; })
    .some(error => error.includes('made_up_cases must default to 1')));
  assert.ok(findings(ci => { ci.on.workflow_dispatch.inputs.keep_going.default = true; })
    .some(error => error.includes('keep_going must be off until it is chosen')));
});

test('the number of cases the form asks for reaches every test with made-up input', () => {
  // The workflow sets SUMAFILE_FUZZ_CASES; a test that does not read it would make its usual cases and say nothing.
  const reads = {
    'crates/sumafile-transfer/src/fuzz.rs': /pub\(crate\) const CASES_VARIABLE: &str = "SUMAFILE_FUZZ_CASES";/u,
    'crates/simplefile-core/src/made_up.rs': /std::env::var\("SUMAFILE_FUZZ_CASES"\)/u,
    'crates/simplefile-ipc/src/frame.rs': /std::env::var\("SUMAFILE_FUZZ_CASES"\)/u,
    'src-winui/SimpleFile.Tests/BoundaryFuzzTests.cs': /Environment\.GetEnvironmentVariable\("SUMAFILE_FUZZ_CASES"\)/u,
  };
  for (const [file, pattern] of Object.entries(reads)) assert.match(readScript(file), pattern, file);
  // Each test with made-up input takes its number of cases through one of them.
  const through = {
    'crates/sumafile-transfer/src/saved_scan.rs': /\bcases\(\d+, \|/u,
    'crates/sumafile-transfer/src/journal.rs': /\bcases\(\d+, \|/u,
    'crates/sumafile-transfer/src/staging.rs': /crate::fuzz::cases\(\d+, \|/u,
    'crates/simplefile-core/src/compare.rs': /crate::made_up::cases\(\d+\)/u,
    'crates/simplefile-core/src/native_accel.rs': /crate::made_up::cases\(\d+\)/u,
    'crates/simplefile-ipc/src/frame.rs': /0\.\.100_000 \* times/u,
    'src-winui/SimpleFile.Tests/BoundaryFuzzTests.cs': /number < Cases\(\d+\); number\+\+/u,
  };
  for (const [file, pattern] of Object.entries(through)) assert.match(readScript(file), pattern, file);
  // In C# no loop of cases is left with a number of its own.
  assert.doesNotMatch(readScript('src-winui/SimpleFile.Tests/BoundaryFuzzTests.cs'), /number < \d+; number\+\+/u);
  // Whatever the variable holds, a test makes at least its usual cases.
  for (const file of ['crates/sumafile-transfer/src/fuzz.rs', 'crates/simplefile-core/src/made_up.rs', 'crates/simplefile-ipc/src/frame.rs']) {
    assert.match(readScript(file), /\.filter\(\|times\| \(1\.\.=1000\)\.contains\(times\)\)\s+\.unwrap_or\(1\)/u, file);
  }
});

test('with "run every job" a failure no longer hides the jobs after it, and still fails the run', () => {
  const ci = source().workflows['ci.yml'];
  // Without the option each job waits for the ones before it to pass, as it did when it had no condition.
  assert.equal(flat(ci.jobs.winui.if), "${{ !cancelled() && (inputs.keep_going || needs.quality.result == 'success') }}");
  assert.equal(flat(ci.jobs.build.if),
    "${{ !cancelled() && (inputs.keep_going || (needs.quality.result == 'success' && needs.repo-checks.result == 'success' && needs.security.result == 'success')) }}");
  // Within the WinUI job, the steps after the tests run after a failed step too; the two that read what the first
  // smoke left need that smoke to have passed.
  const keepGoing = '${{ !cancelled() && (success() || inputs.keep_going) }}';
  for (const name of ['Pack the plugin SDK (dry run)', 'Build WinUI application and XAML', 'Verify release artifact hashing',
    'Smoke WinUI rendering, layout, cancellation, and the Hello plugin', 'Smoke WinUI rendering, layout, and cancellation without plugins',
    'Check WinUI packaging surface']) {
    assert.equal(step(ci.jobs.winui, name).if, keepGoing, name);
  }
  const afterTheSmoke = "${{ !cancelled() && (success() || (inputs.keep_going && steps.smoke_plugins.outcome == 'success')) }}";
  assert.equal(step(ci.jobs.winui, 'Smoke WinUI rendering, layout, cancellation, and the Hello plugin').id, 'smoke_plugins');
  assert.equal(step(ci.jobs.winui, 'Check the WinUI startup budget').if, afterTheSmoke);
  assert.equal(step(ci.jobs.winui, 'Keep the plugin smoke report').if, afterTheSmoke);

  // The gate that says whether the run passed is as it was: it always runs, and needs every job to have succeeded.
  assert.equal(ci.jobs.required.if, 'always()');
  assert.deepEqual(ci.jobs.required.needs, ['quality', 'repo-checks', 'security', 'build', 'winui', 'installer']);
  assert.ok(!flat(ci.jobs.required.steps[0].run).includes('keep_going'));
  assert.ok(!JSON.stringify(ci.jobs.installer).includes('keep_going'), 'the installer verification still needs everything before it');

  assert.ok(findings(ci => { ci.jobs.winui.if = '${{ always() }}'; }).some(error => error.includes('ci.yml/winui: runs after a failed Rust gate only when keep_going is chosen')));
  assert.ok(findings(ci => { delete ci.jobs.build.if; }).some(error => error.includes('ci.yml/build')));
  assert.ok(findings(ci => { ci.jobs.required.needs = ['quality']; }).length > 0);
});

test('the benchmark kit is built when it is asked for, by the workflow that builds it', () => {
  const { workflows } = source();
  const kit = workflows['ci.yml'].jobs['benchmark-kit'];
  assert.equal(kit.uses, './.github/workflows/transfer-benchmark.yml');
  assert.equal(flat(kit.if), "${{ github.event_name == 'workflow_dispatch' && inputs.benchmark_kit }}");
  assert.equal(kit.needs, undefined, 'it waits for nothing: the kit is a build, not a test of this run');
  // The workflow can be called, and can still be started by itself once it is on the default branch.
  assert.ok(Object.hasOwn(workflows['transfer-benchmark.yml'].on, 'workflow_call'));
  assert.ok(Object.hasOwn(workflows['transfer-benchmark.yml'].on, 'workflow_dispatch'));
  assert.ok(findings((ci, all) => { delete all['transfer-benchmark.yml'].on.workflow_call; })
    .some(error => error.includes('transfer-benchmark.yml must be callable from CI')));
  assert.ok(findings(ci => { ci.jobs['benchmark-kit'].if = "${{ github.event_name == 'workflow_dispatch' }}"; })
    .some(error => error.includes('benchmark-kit: runs only when it is chosen')));
});

test('the pictures job is the only one that can write, and only when it is chosen and the smoke passed', () => {
  const ci = source().workflows['ci.yml'];
  const pictures = ci.jobs['guide-pictures'];
  assert.deepEqual(ci.permissions, { contents: 'read', 'pull-requests': 'read' });
  assert.deepEqual(pictures.permissions, { contents: 'write', 'pull-requests': 'write', actions: 'read' });
  assert.deepEqual(pictures.needs, ['winui']);
  assert.equal(flat(pictures.if),
    "${{ !cancelled() && github.event_name == 'workflow_dispatch' && inputs.guide_pictures && needs.winui.result == 'success' }}");
  assert.equal(String(pictures['runs-on']).startsWith('ubuntu-'), true);
  // Its token is not left in the checkout for whatever runs later in the job.
  assert.equal(step(pictures, 'Checkout').with['persist-credentials'], false);

  // In order: this run's pictures, into the guide's folder, the guide held to them, and only then the pull request.
  const runs = pictures.steps.map(current => flat(current.run)).filter(Boolean);
  const at = pattern => runs.findIndex(run => pattern.test(run));
  const fetched = at(/^gh run download "\$GITHUB_RUN_ID" --repo "\$GITHUB_REPOSITORY" --name sumafile-winui-runtime --dir "\$RUNNER_TEMP\/winui-runtime"$/u);
  const brought = at(/^pwsh scripts\/update-transfer-guide-screenshots\.ps1 -From "\$RUNNER_TEMP\/winui-runtime\/last-passed"$/u);
  const held = at(/^node --test scripts\/tests\/transfer-guide\.test\.mjs$/u);
  const published = at(/^node scripts\/publish-guide-pictures\.mjs$/u);
  assert.ok(fetched >= 0 && brought > fetched && held > brought && published > held, runs.join(' | '));
  // The branch and the commit reach the script through the environment, not pasted into a command.
  const publish = pictures.steps.find(current => flat(current.run) === 'node scripts/publish-guide-pictures.mjs');
  assert.deepEqual(publish.env, { GH_TOKEN: '${{ github.token }}', GUIDE_BRANCH: '${{ github.ref_name }}', GUIDE_HEAD: '${{ github.sha }}' });
  for (const current of Object.values(ci.jobs).flatMap(job => job.steps ?? [])) {
    if (/guide|pictures/iu.test(current.name ?? '')) assert.doesNotMatch(current.run ?? '', /\$\{\{/u, current.name);
  }

  // The run's own gate does not wait for it, and no other job of CI can write to the repository.
  assert.ok(!ci.jobs.required.needs.includes('guide-pictures'));
  for (const [id, job] of Object.entries(ci.jobs)) {
    if (id === 'guide-pictures') continue;
    assert.ok(!['contents', 'pull-requests'].some(scope => job.permissions?.[scope] === 'write'), id);
  }

  const broken = [
    [ci => { ci.jobs['guide-pictures'].if = "${{ inputs.guide_pictures }}"; }, 'guide-pictures: runs only when it is chosen, by hand, after a passing smoke'],
    [ci => { ci.jobs['guide-pictures'].permissions.actions = 'write'; }, 'guide-pictures: may write contents and pull requests, read actions, and nothing else'],
    [ci => { ci.permissions.contents = 'write'; }, 'CI: contents must be read-only'],
    [ci => { ci.jobs.build.permissions = { contents: 'write' }; }, 'ci.yml/build: only the pictures job may write to the repository'],
    [ci => { step(ci.jobs['guide-pictures'], 'Checkout').with['persist-credentials'] = true; }, 'guide-pictures: the checkout must not keep the token'],
    [ci => { ci.jobs['guide-pictures'].steps = ci.jobs['guide-pictures'].steps.filter(current => !/transfer-guide\.test/u.test(current.run ?? '')); },
      'guide-pictures: the guide is held to its pictures before they are published'],
    [ci => { ci.jobs.required.needs.push('guide-pictures'); }, 'CI: the required gate does not wait for the optional jobs'],
  ];
  for (const [change, finding] of broken) {
    assert.ok(findings(change).some(error => error.includes(finding)), finding);
  }
});

test('the options are described where CI is, and the benchmark is started the way that works', () => {
  const maintenance = readScript('docs/development/CI_MAINTENANCE.md');
  for (const label of ['Open a pull request with new pictures for the transfer guide', 'Build the transfer benchmark kit',
    'Run every job even after an earlier one failed', 'Tests with made-up input', 'Crash tests']) {
    assert.ok(maintenance.includes(label), `docs/development/CI_MAINTENANCE.md describes "${label}"`);
  }
  const inputs = source().workflows['ci.yml'].on.workflow_dispatch.inputs;
  for (const input of Object.values(inputs)) {
    assert.ok(maintenance.includes(input.description.split(':')[0]), `the form's own words are the document's: ${input.description}`);
  }
  // A workflow file that is not on the default branch has no "Run workflow" button: the kit is started through CI.
  const kit = readScript('docs/development/TRANSFER_BENCHMARKS.md');
  const instructions = kit.split(/\r?\n\r?\n/u).find(block => block.includes(inputs.benchmark_kit.description));
  assert.ok(instructions, 'the Windows benchmark instructions name the dispatch option');
  assert.match(instructions, /Actions\b[^.]*\bCI\b[^.]*\bRun workflow\b/u);
  assert.doesNotMatch(kit, /Actions\W+Transfer benchmark kit\W+Run workflow/u);
});

test('changing the aggregate, installer event or dependencies alone fails workflow validation', () => {
  assert.ok(findings(ci => { ci.jobs.required.steps[0].env.REQUIRE_INSTALLER = 'false'; })
    .some(message => message.includes('REQUIRE_INSTALLER')));
  assert.ok(findings(ci => { ci.jobs.installer.if = ci.jobs.installer.if.replace('WorkingBranch', 'main'); })
    .some(message => message.includes('installer eligibility')));
  assert.ok(findings(ci => { ci.jobs.installer.needs.push('winui'); })
    .some(message => message.includes('overlap')));
  assert.ok(findings(ci => { ci.jobs.installer.needs = ['quality']; })
    .some(message => message.includes('installer: must depend on build')));
});

test('contributor setup links directly to each version pin and cannot publish a second version', () => {
  const setup = readScript('docs/CONTRIBUTING.md').split('## Setup')[1].split(/\r?\n\r?\n/).find(block => block.startsWith('| Tool |'));
  for (const file of ['.node-version', 'rust-toolchain.toml', 'global.json']) {
    assert.ok(setup.includes('](../' + file + ')'), file);
    assert.ok(readScript(file).length);
  }
  assert.doesNotMatch(setup, /\b\d+\.\d+\.\d+\b/u);
});
