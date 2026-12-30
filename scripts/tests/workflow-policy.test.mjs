import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { resolve } from 'node:path';
import test from 'node:test';
import { actionPinFindings, parseWorkflow, validateWorkflows } from '../lib/workflow-policy.mjs';
import { stagePluginLocks } from '../../.github/actions/make-sbom/stage.mjs';

const root = resolve(import.meta.dirname, '../..');
const readScript = path => readFileSync(resolve(root, path), 'utf8');
const source = () => ({
  workflows: Object.fromEntries(readdirSync(resolve(root, '.github/workflows')).filter(name => /\.ya?ml$/.test(name))
    .map(name => [name, parseWorkflow(readFileSync(resolve(root, '.github/workflows', name), 'utf8'))])),
  dependabot: parseWorkflow(readFileSync(resolve(root, '.github/dependabot.yml'), 'utf8')),
});
test('all configured workflow contracts pass', () => {
  const { workflows, dependabot } = source();
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
test('Windows jobs and matrix builds declare pwsh and cannot override it with a legacy shell', () => {
  const { workflows, dependabot } = source();
  const { winui, build } = workflows['ci.yml'].jobs;
  delete winui.defaults;
  build.steps.find(step => step.run).shell = 'powershell';
  const findings = validateWorkflows(workflows, dependabot, readScript);
  for (const id of ['winui', 'build']) {
    assert.ok(findings.some(error => error.startsWith('ci.yml/' + id + '/') && error.endsWith('must use pwsh')));
  }
});
test('the Windows UI gate requires independent plugin checks', () => {
  const { workflows, dependabot } = source();
  const job = workflows['ci.yml'].jobs.winui;
  job.steps = job.steps.filter(step => !step.run?.includes('smoke-desktop.ps1'));
  assert.match(validateWorkflows(workflows, dependabot, readScript).join('\n'), /standalone and combined plugin smoke/);
});
test('Rust integration and release gates use the tested pin and audit its own lock file', () => {
  for (const [file, gate, audit] of [['ci.yml', 'quality', 'security'], ['release.yml', 'checks', 'checks']]) {
    const { workflows, dependabot } = source();
    const jobs = workflows[file].jobs;
    const build = jobs[gate].steps.find(step => step.run === 'npm run build:plugins -- -Test');
    assert.ok(build);
    build.run = 'npm run build:plugins -- -Source ../sumafile-plugins';
    jobs[audit].steps = jobs[audit].steps.filter(step => step.run !== 'node scripts/cargo-audit-release.mjs --plugins');
    const errors = validateWorkflows(workflows, dependabot, readScript);
    assert.ok(errors.some(error => error.includes('build and test pinned plugins')));
    assert.ok(errors.some(error => error.includes('pinned plugin audit')));
  }
});
test('every option a workflow offers is used by it', () => {
  // release-build.yml offered "Clean previous release output before building" and never passed it on: the option
  // was shown, defaulted to on, and did nothing.
  const { workflows, dependabot } = source();
  workflows['release-build.yml'].on.workflow_dispatch.inputs.unused = { description: 'Does nothing', type: 'boolean' };
  assert.ok(validateWorkflows(workflows, dependabot, readScript)
    .some(error => error.includes('release-build.yml: option unused is offered and never used')));
  // An option may be read by the script a step runs, from the event: the maintenance recipe is.
  const script = source();
  assert.deepEqual(validateWorkflows(script.workflows, script.dependabot, readScript), []);
  assert.ok(validateWorkflows(script.workflows, script.dependabot, () => '')
    .some(error => error.includes('maintenance.yml: option recipe is offered and never used')));
});
test('a push to WorkingBranch runs CI in full, as the nightly expects of it', () => {
  // The nightly takes a passing push run of WorkingBranch as its gate (FULLY_TESTED_ON_PUSH), so such a run must run
  // the installer verification too, as a run started by hand does.
  const { workflows, dependabot } = source();
  assert.ok(workflows['ci.yml'].on.push.branches.includes('WorkingBranch'));
  assert.match(workflows['ci.yml'].jobs.installer.if, /github\.event_name == 'push' && github\.ref_name == 'WorkingBranch'/);
  const narrow = source();
  narrow.workflows['ci.yml'].on.push.branches = ['main'];
  assert.ok(validateWorkflows(narrow.workflows, narrow.dependabot, readScript).some(error => error.includes('CI push: missing WorkingBranch')));
  const partial = source();
  partial.workflows['ci.yml'].jobs.installer.if = "github.event_name == 'workflow_dispatch'";
  assert.ok(validateWorkflows(partial.workflows, partial.dependabot, readScript)
    .some(error => error.includes('installer verification must run on a push to WorkingBranch')));
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
// Exercise the workflow's PowerShell and the build's own smoke block. Record the commands without launching installers.
for (const basic of [false, true]) for (const full of [false, true]) {
  test(`release-build selects basic smoke=${basic} and installer lifecycle=${full} independently`, t => {
    const { workflows } = source();
    const job = workflows['release-build.yml'].jobs['windows-release-build'];
    const steps = job.steps;
    const build = steps.find(step => /build-winui-release\.ps1/.test(step.run));
    assert.equal(build.if, undefined);
    assert.equal(build.shell ?? job.defaults.run.shell, 'pwsh');
    assert.equal(build.env.CLEAN_OUTPUT, '${{ inputs.clean }}');
    assert.equal(build.env.RUN_SMOKE, '${{ inputs.run_smoke }}');
    const clean = basic === full; // Exercise both clean options with each setting of both switches.
    const inputs = { run_smoke: basic, full_installer_smoke: full, clean };
    const smokes = steps.filter(step => step.run?.startsWith('npm run smoke:')).filter(step => {
      if (step.if === undefined) return true;
      assert.match(step.if, /^inputs\.\w+$/);
      return inputs[step.if.slice('inputs.'.length)];
    }).map(step => step.run).sort();
    assert.deepEqual(smokes, full ? [
      'npm run smoke:winui-installer', 'npm run smoke:winui-msi-lifecycle',
      'npm run smoke:winui-upgrade', 'npm run smoke:winui-upgrade-from-ref',
    ] : []);

    const group = readScript('scripts/build-winui-release.ps1').match(/^if \(-not \$SkipSmoke\) \{[\s\S]*?^\}/m);
    assert.ok(group, 'the build groups its smoke commands under -SkipSmoke');
    // Substitute only the launchers. Leave the actual conditionals and PowerShell splatting intact.
    const dispatch = build.run.replace(/^pwsh /m, 'Write-BuildInvocation ');
    assert.notEqual(dispatch, build.run, 'the manual build must use PowerShell 7');
    const run = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', `
      $ErrorActionPreference = 'Stop'
      function Write-SmokeInvocation($exe, $arguments) { $arguments[-1] }
      function Write-BuildInvocation {
        $SkipSmoke = $args -contains '-SkipSmoke'
        $builtMsi = $true
        $scripts = @(
          ${group[0].replaceAll('Invoke-Native ', 'Write-SmokeInvocation ')}
        )
        ConvertTo-Json -InputObject @{ arguments = $args; scripts = $scripts } -Compress
      }
      ${dispatch}
    `], {
      cwd: tmpdir(), encoding: 'utf8', windowsHide: true,
      env: { ...process.env, CLEAN_OUTPUT: String(clean), RUN_SMOKE: String(basic) },
    });
    if (run.error?.code === 'ENOENT' && process.platform !== 'win32') return t.skip('PowerShell 7 (pwsh) is not installed');
    assert.ifError(run.error);
    assert.equal(run.status, 0, run.stderr);
    const recorded = JSON.parse(run.stdout);
    assert.deepEqual(recorded.arguments, [
      '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'scripts/build-winui-release.ps1',
      '-SkipChecks', '-RequireInstaller', ...(clean ? ['-Clean'] : []), ...(basic ? [] : ['-SkipSmoke']),
    ]);
    assert.deepEqual(recorded.scripts, basic ? [
      'scripts\\smoke-winui-startup.ps1', 'scripts\\smoke-winui-file-ops.ps1', 'scripts\\smoke-winui-msi.ps1',
    ] : []);
  });
}
test('a manual build cannot invert the basic smoke switch or tie installer checks to it', () => {
  const { workflows, dependabot } = source();
  const steps = workflows['release-build.yml'].jobs['windows-release-build'].steps;
  const build = steps.find(step => step.run?.includes('-SkipSmoke'));
  const renamed = build.run.replaceAll('options', 'flags');
  build.run = renamed;
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
  build.run = renamed.replace("RUN_SMOKE -eq 'false'", "RUN_SMOKE -eq 'true'");
  steps.find(step => step.run === 'npm run smoke:winui-installer').if = 'inputs.run_smoke';
  const errors = validateWorkflows(workflows, dependabot, readScript);
  assert.ok(errors.some(error => error.includes('skip basic smoke only when run_smoke is false')));
  assert.ok(errors.some(error => error.includes('require the NSIS smoke when inputs.full_installer_smoke')));
  build.run = renamed.replace('@flags', '');
  assert.ok(validateWorkflows(workflows, dependabot, readScript)
    .some(error => error.includes('skip basic smoke only when run_smoke is false')));
});
test('only the build runs basic smoke in each release workflow', () => {
  for (const [file, job] of [['release-build.yml', 'windows-release-build'], ['release.yml', 'build']]) {
    const { workflows, dependabot } = source();
    workflows[file].jobs[job].steps.push({ run: 'npm run smoke:winui-file-ops' });
    assert.ok(validateWorkflows(workflows, dependabot, readScript)
      .some(error => error.includes(`${file}/${job}: only the build script`)));
  }
  const { workflows, dependabot } = source();
  const installer = workflows['installer-smoke.yml'].jobs['windows-installer-smoke'];
  const build = installer.steps.find(step => step.run?.includes('-SkipSmoke'));
  build.run = build.run.replace('-SkipSmoke', '');
  assert.ok(validateWorkflows(workflows, dependabot, readScript)
    .some(error => error.includes('installer-smoke.yml: skip built-in smoke')));
});
test('publishing cannot opt out of basic smoke, signature verification, installer checks or transfer validation', () => {
  const { workflows, dependabot } = source();
  const release = workflows['release.yml'].jobs;
  const build = release.build;
  build.steps.find(step => step.run?.includes('-RequireUpdaterSignature')).run += ' -SkipSmoke';
  build.steps.find(step => step.run?.includes('signed_setup_passes_the_installed_updater')).if = 'false';
  build.steps.find(step => step.run === 'npm run smoke:winui-installer').if = 'inputs.full_installer_smoke';
  build.steps.find(step => step.run === 'npm run smoke:winui-msi-lifecycle').if = 'false';
  build.needs = ['validate', 'checks'];
  release.checks.steps = release.checks.steps.filter(step => step.run !== 'npm run test:maintenance');
  release['transfer-validation'].with.profile = 'quick';
  const errors = validateWorkflows(workflows, dependabot, readScript);
  for (const failure of ['basic smoke enabled', 'verify the signed setup', 'NSIS smoke runs on every run', 'maintenance and workflow tests',
    'MSI lifecycle smoke runs on every run', 'must depend on transfer-validation', 'release transfer validation profile']) {
    assert.ok(errors.some(error => error.includes(failure)), failure);
  }
});
test('a coordinated action update does not require changing the checker', () => {
  const { workflows, dependabot } = source();
  const next = 'f'.repeat(40);
  for (const workflow of Object.values(workflows)) for (const job of Object.values(workflow.jobs)) {
    for (const step of job.steps ?? []) if (step.uses?.startsWith('actions/upload-artifact@')) step.uses = `actions/upload-artifact@${next}`;
  }
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
/** Every workflow and every composite action of the repository, by path, as text. */
const actionFiles = () => [
  ...readdirSync(resolve(root, '.github/workflows')).filter(name => /\.ya?ml$/.test(name)).map(name => `.github/workflows/${name}`),
  ...readdirSync(resolve(root, '.github/actions')).map(name => `.github/actions/${name}/action.yml`),
].map(path => [path, readFileSync(resolve(root, path), 'utf8')]);
test('every action of another repository is pinned to a commit, with the version it is', () => {
  // A tag can be moved to other code by whoever controls the action's repository; a commit cannot. The comment is
  // what Dependabot reads and updates with the commit.
  for (const [path, text] of actionFiles()) assert.deepEqual(actionPinFindings(path, text), [], path);
  const sha = 'a'.repeat(40);
  assert.deepEqual(actionPinFindings('x.yml', `      - uses: actions/checkout@${sha} # v7.0.1\n        uses: ./.github/actions/setup-rust\n`), []);
  assert.deepEqual(actionPinFindings('x.yml', '      - uses: actions/checkout@v7\n'),
    ['x.yml:1: actions/checkout must be pinned to a commit, not v7']);
  assert.deepEqual(actionPinFindings('x.yml', `        uses: softprops/action-gh-release@${sha}\n`),
    ['x.yml:1: softprops/action-gh-release needs a comment with the version its commit is (# vX.Y.Z)']);
  // In a workflow as parsed, too: a mutable reference is refused for every action, not only GitHub's own.
  const { workflows, dependabot } = source();
  workflows['ci.yml'].jobs.quality.steps.find(step => step.uses?.startsWith('Swatinem/rust-cache@')).uses = 'Swatinem/rust-cache@v2';
  assert.ok(validateWorkflows(workflows, dependabot, readScript).some(error => error.includes('Swatinem/rust-cache must be pinned to a commit')));
});
test('Dependabot keeps the composite actions\' pins up to date as well', () => {
  const { workflows, dependabot } = source();
  const actions = dependabot.updates.find(update => update['package-ecosystem'] === 'github-actions');
  assert.deepEqual(actions.directories, ['/', '/.github/actions/*']);
  actions.directories = ['/'];
  assert.ok(validateWorkflows(workflows, dependabot, readScript).some(error => error.includes('composite actions')));
});
test('comments cannot supply missing tests, permissions or dependencies', () => {
  const { workflows, dependabot } = source();
  workflows['ci.yml'].jobs.quality.steps = [{ run: '# cargo test --locked --all-features' }];
  workflows['ci.yml'].jobs.build.needs = [];
  workflows['ci.yml'].permissions = 'write-all';
  const errors = validateWorkflows(workflows, dependabot, readScript);
  assert.ok(errors.some(error => error.includes('locked Rust tests')));
  assert.ok(errors.some(error => error.includes('must depend on security')));
  assert.ok(errors.some(error => error.includes('scoped permissions')));
});
test('unsafe failure suppression and partial action upgrades fail', () => {
  const { workflows, dependabot } = source();
  workflows['ci.yml'].jobs.quality.steps[0]['continue-on-error'] = true;
  workflows['ci.yml'].jobs.quality.steps[0].uses = 'actions/checkout@v999';
  const errors = validateWorkflows(workflows, dependabot, readScript);
  assert.ok(errors.some(error => error.includes('ignore step failure')));
  assert.ok(errors.some(error => error.includes('inconsistent refs')));
});
test('YAML semantics accept quoting and reject duplicate keys', () => {
  assert.deepEqual(parseWorkflow('"on": {push: {branches: ["main", "C#"]}}'),
    parseWorkflow("on:\n  push:\n    branches:\n      - main\n      - 'C#'\n"));
  assert.throws(() => parseWorkflow('jobs: {}\njobs: {}'), /unique/i);
});

test('CI is triggered only for the branches the repository works on', () => {
  // ci.yml was also triggered for a 'C#' branch that no longer exists.
  const { workflows, dependabot } = source();
  assert.deepEqual(workflows['ci.yml'].on.push.branches, ['main', 'WorkingBranch']);
  assert.deepEqual(workflows['ci.yml'].on.pull_request.branches, ['main']);
  for (const event of ['push', 'pull_request']) {
    const stale = source();
    stale.workflows['ci.yml'].on[event].branches.push('C#');
    assert.ok(validateWorkflows(stale.workflows, stale.dependabot, readScript)
      .some(error => error.includes(`CI ${event}: C# is not a branch this repository works on`)), event);
  }
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
test('the release gate fails when the upgrade from the published version cannot run', () => {
  // The skipping form prints "Skipping" and passes when the previous installer cannot be downloaded.
  const scripts = JSON.parse(readScript('package.json')).scripts;
  assert.match(scripts['smoke:winui-upgrade'], /-SkipWhenPreviousUnavailable/);
  assert.doesNotMatch(scripts['smoke:winui-upgrade:required'], /-SkipWhenPreviousUnavailable/);
  assert.equal(scripts['smoke:winui-upgrade:required'], scripts['smoke:winui-upgrade'].replace(/ -SkipWhenPreviousUnavailable$/, ''));
  const skipping = source();
  const upgrade = skipping.workflows['release.yml'].jobs.build.steps.find(step => /smoke:winui-upgrade:required/.test(step.run ?? ''));
  upgrade.run = 'npm run smoke:winui-upgrade';
  assert.ok(validateWorkflows(skipping.workflows, skipping.dependabot, readScript)
    .some(error => error.includes('release.yml/build: missing published-version upgrade smoke that cannot skip')));
  const lenient = readPath => path => path === 'package.json'
    ? readPath(path).replace(/("smoke:winui-upgrade:required": "[^"]*)"/, '$1 -SkipWhenPreviousUnavailable"') : readPath(path);
  const { workflows, dependabot } = source();
  assert.ok(validateWorkflows(workflows, dependabot, lenient(readScript))
    .some(error => error.includes('package.json: smoke:winui-upgrade:required must not skip')));
});
test('a first publication must exercise the beta upgrade path', () => {
  const { workflows, dependabot } = source();
  const baseline = workflows['release.yml'].jobs.build.steps.find(step => /smoke:winui-upgrade-from-ref/.test(step.run ?? ''));
  baseline.if = 'false';
  assert.ok(validateWorkflows(workflows, dependabot, readScript)
    .some(error => error.includes('require the baseline upgrade before first publication')));
});
test('the release workflows carry nothing of the retired app or of one past version', () => {
  const { workflows, dependabot } = source();
  assert.doesNotMatch(JSON.stringify(workflows), /TAURI_|dual-stack/);
  const tauri = source();
  tauri.workflows['release.yml'].jobs.build.steps.find(step => /build-winui-release\.ps1/.test(step.run ?? ''))
    .env.TAURI_SIGNING_PRIVATE_KEY = '${{ secrets.TAURI_SIGNING_PRIVATE_KEY }}';
  assert.ok(validateWorkflows(tauri.workflows, tauri.dependabot, readScript)
    .some(error => error.includes('release.yml/build: TAURI_SIGNING_PRIVATE_KEY belongs to the retired app')));
  const pinned = source();
  pinned.workflows['release.yml'].jobs.build.steps.push({ name: 'Old', if: "needs.validate.outputs.version == 'v1.0.0'", run: 'npm run smoke:winui' });
  assert.ok(validateWorkflows(pinned.workflows, pinned.dependabot, readScript)
    .some(error => error.includes('release.yml/build/Old: runs for one version only')));
  const named = source();
  named.workflows['installer-smoke.yml'].jobs['windows-installer-smoke'].steps[0].name = 'Build WinUI dual-stack installers';
  assert.ok(validateWorkflows(named.workflows, named.dependabot, readScript)
    .some(error => error.includes('installer-smoke.yml/windows-installer-smoke: step "Build WinUI dual-stack installers" names the retired dual stack')));
  // A release build builds with -SkipChecks: it runs no audit, so it has no use for cargo-audit.
  const audit = source();
  audit.workflows['release-build.yml'].jobs['windows-release-build'].steps
    .push({ name: 'Install cargo-audit', uses: 'taiki-e/install-action@6b1983e84476c97f6b18dcdbcd440e2c7b9cb579', with: { tool: 'cargo-audit' } });
  assert.ok(validateWorkflows(audit.workflows, audit.dependabot, readScript)
    .some(error => error.includes('release-build.yml/windows-release-build: installs cargo-audit and runs no audit')));
  // The baseline upgrade is run by every installer smoke run (nightly, WorkingBranch pushes, Dependabot and
  // maintenance pull requests), with no condition.
  const baseline = source();
  baseline.workflows['installer-smoke.yml'].jobs['windows-installer-smoke'].steps
    .find(step => /smoke:winui-upgrade-from-ref/.test(step.run ?? '')).if = 'false';
  assert.ok(validateWorkflows(baseline.workflows, baseline.dependabot, readScript)
    .some(error => error.includes('installer-smoke.yml: the baseline upgrade smoke runs on every run')));
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
test('release uploads cannot replace reviewed notes with a generic message', () => {
  const { workflows, dependabot } = source();
  const upload = workflows['release.yml'].jobs.build.steps.find(step => step.uses?.startsWith('softprops/action-gh-release@'));
  delete upload.with.body_path;
  upload.with.body = 'Download the attached files.';
  assert.ok(validateWorkflows(workflows, dependabot, readScript).some(error => error.includes('version-specific release notes')));
});
test('the installer workflows set WiX and NSIS up with one shared action', () => {
  // Four workflows build installers. They had four copies of the same two steps; one of them changed alone would
  // have failed only the build that ran it, the release on a tag among them.
  const { workflows, dependabot } = source();
  for (const [file, id] of [['release.yml', 'build'], ['release-build.yml', 'windows-release-build'],
    ['installer-smoke.yml', 'windows-installer-smoke'], ['nightly.yml', 'build']]) {
    const steps = workflows[file].jobs[id].steps;
    assert.equal(steps.filter(step => step.uses === './.github/actions/setup-installer-tools').length, 1, `${file}: uses it once`);
    assert.ok(!steps.some(step => /choco install (?:wixtoolset|nsis)|Resolve-(?:Wix|Nsis)/.test(step.run ?? '')), `${file}: no copy of its steps`);
  }
  const copied = source();
  copied.workflows['nightly.yml'].jobs.build.steps.push({ name: 'Install NSIS', run: 'choco install nsis -y' });
  assert.ok(validateWorkflows(copied.workflows, copied.dependabot, readScript)
    .some(error => error.includes('nightly.yml/build: set WiX and NSIS up with ./.github/actions/setup-installer-tools')));
  const missing = source();
  missing.workflows['release.yml'].jobs.build.steps = missing.workflows['release.yml'].jobs.build.steps
    .filter(step => step.uses !== './.github/actions/setup-installer-tools');
  assert.ok(validateWorkflows(missing.workflows, missing.dependabot, readScript)
    .some(error => error.includes('release.yml/build: set WiX and NSIS up with ./.github/actions/setup-installer-tools')));
  const lifecycle = source();
  lifecycle.workflows['release.yml'].jobs.build.steps = lifecycle.workflows['release.yml'].jobs.build.steps
    .filter(current => !/smoke:winui-msi-lifecycle/.test(current.run ?? ''));
  assert.ok(validateWorkflows(lifecycle.workflows, lifecycle.dependabot, readScript).some(error => error.includes('MSI lifecycle smoke')));
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
test('the shared action resolves WiX with the build script\'s own Resolve-WixBin', () => {
  // scripts/lib/wix-msi.ps1 refuses WiX older than 3.14.1 or without WixUtilExtension, so a copy without that gate
  // could find an old WiX, skip the bootstrap and fail the tag or dispatch build that PR CI never runs.
  const path = '.github/actions/setup-installer-tools/action.yml';
  const action = parseWorkflow(readScript(path));
  assert.equal(action.runs.using, 'composite');
  const wix = action.runs.steps.find(step => step.name === 'Install WiX Toolset (MSI)');
  assert.equal(wix.shell, 'pwsh');
  assert.match(wix.run, /^\. \.\/scripts\/lib\/wix-msi\.ps1$/m);
  assert.doesNotMatch(wix.run, /function Resolve-WixBin/);
  // The resolver is asked before the bootstrap, so a WiX that is present but too old still gets installed.
  assert.ok(wix.run.indexOf('Resolve-WixBin') < wix.run.indexOf('choco install wixtoolset'));
  const nsis = action.runs.steps.find(step => step.name === 'Install NSIS');
  assert.equal(nsis.shell, 'pwsh');
  assert.match(nsis.run, /choco install nsis\b/);
  assert.match(nsis.run, /makensis\.exe'\) \/VERSION/);
  const { workflows, dependabot } = source();
  const broken = readScript(path).replace('. ./scripts/lib/wix-msi.ps1', '');
  assert.ok(validateWorkflows(workflows, dependabot, file => (file === path ? broken : readScript(file)))
    .some(error => error.includes('shared WiX resolver')));
});
test('a release carries a software bill of materials and an attestation of where its files were built', () => {
  const { workflows, dependabot } = source();
  const build = workflows['release.yml'].jobs.build;
  // Job permissions replace the workflow's: contents to upload, and the two an attestation needs.
  assert.deepEqual(build.permissions, { contents: 'write', 'id-token': 'write', attestations: 'write' });
  const at = predicate => build.steps.findIndex(predicate);
  const staged = at(step => step.name === 'Stage WinUI release assets');
  const sbom = at(step => step.uses === './.github/actions/make-sbom');
  const attest = at(step => step.uses?.startsWith('actions/attest-build-provenance@'));
  const upload = at(step => step.uses?.startsWith('softprops/action-gh-release@'));
  assert.ok(staged < sbom && sbom < attest && attest < upload, 'staged, listed, attested, uploaded');
  assert.equal(build.steps[sbom].with['output-file'], 'release-assets/SumaFile-sbom.spdx.json');
  // Every file of the release, the SBOM among them.
  assert.equal(build.steps[attest].with['subject-path'], 'release-assets/*');
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);

  const unattested = source();
  unattested.workflows['release.yml'].jobs.build.steps = unattested.workflows['release.yml'].jobs.build.steps
    .filter(step => !step.uses?.startsWith('actions/attest-build-provenance@'));
  assert.ok(validateWorkflows(unattested.workflows, unattested.dependabot, readScript)
    .some(error => error.includes('Release: attest the release assets after the SBOM and before the upload')));
  const unlisted = source();
  unlisted.workflows['release.yml'].jobs.build.steps = unlisted.workflows['release.yml'].jobs.build.steps
    .filter(step => step.uses !== './.github/actions/make-sbom');
  assert.ok(validateWorkflows(unlisted.workflows, unlisted.dependabot, readScript)
    .some(error => error.includes('Release: make the SBOM into release-assets')));
  const unpermitted = source();
  delete unpermitted.workflows['release.yml'].jobs.build.permissions;
  assert.ok(validateWorkflows(unpermitted.workflows, unpermitted.dependabot, readScript)
    .some(error => error.includes('Release: the build needs id-token and attestations write permissions')));
});
test('a release build without a release makes the same SBOM, to try it', () => {
  const { workflows } = source();
  const job = workflows['release-build.yml'].jobs['windows-release-build'];
  const sbom = job.steps.find(step => step.uses === './.github/actions/make-sbom');
  assert.equal(sbom?.with['output-file'], 'dist/winui/SumaFile-sbom.spdx.json');
  const upload = job.steps.find(step => step.uses?.startsWith('actions/upload-artifact@'));
  assert.match(upload.with.path, /^\s*dist\/winui\/SumaFile-sbom\.spdx\.json$/m);
  assert.equal(upload.with['if-no-files-found'], 'error', 'a missing file fails the run');
});
test('the SBOM lists the packages of the shipped program, and is checked for both kinds', () => {
  const action = parseWorkflow(readScript('.github/actions/make-sbom/action.yml'));
  assert.equal(action.runs.using, 'composite');
  assert.equal(action.inputs['output-file'].required, true);
  const syft = action.runs.steps.find(step => step.uses?.startsWith('anchore/sbom-action@'));
  assert.deepEqual(
    { path: syft.with.path, config: syft.with.config, format: syft.with.format, artifact: syft.with['upload-artifact'], release: syft.with['upload-release-assets'] },
    { path: '.', config: '.github/syft.yaml', format: 'spdx-json', artifact: false, release: false });
  // What is not shipped is left out: build tooling, tests, the plugin template, an evaluation tool, build output.
  const config = parseWorkflow(readScript('.github/syft.yaml'));
  for (const pattern of ['./node_modules/**', './target/**', './dist/**', './release-assets/**', './package-lock.json',
    './src-winui/SimpleFile.Tests/**', './templates/**', './tools/**', '**/bin/**', '**/obj/**']) {
    assert.ok(config.exclude.includes(pattern), pattern);
  }
  const stage = action.runs.steps.find(step => step.run === 'node .github/actions/make-sbom/stage.mjs');
  assert.ok(stage && action.runs.steps.indexOf(stage) < action.runs.steps.indexOf(syft));
  const check = action.runs.steps.find(step => step.name === 'Check that the list has both kinds of package');
  assert.equal(check.shell, 'pwsh');
  assert.equal(check.env.SBOM, '${{ inputs.output-file }}');
  assert.match(check.run, /'serde'/);
  assert.match(check.run, /'CommunityToolkit\.Mvvm'/);
  assert.match(check.run, /'russh'/);
});
test('SBOM includes pinned plugin Cargo and product UI locks only, and fails if a UI lock is missing', () => {
  const root = mkdtempSync(resolve(tmpdir(), 'sumafile-sbom-'));
  try {
    const checkout = resolve(root, 'checkout');
    const staged = resolve(root, 'staged');
    const project = 'plugins/test/ui/Example';
    for (const dir of [project, 'templates/starter/ui/Example', '.sdk/SumaFile/src-winui/App']) {
      mkdirSync(resolve(checkout, dir), { recursive: true });
      writeFileSync(resolve(checkout, dir, 'Example.csproj'), '<Project />');
    }
    writeFileSync(resolve(checkout, 'Cargo.lock'), 'rust');
    assert.throws(() => stagePluginLocks(checkout, resolve(root, 'missing')), /packages\.lock\.json/);
    writeFileSync(resolve(checkout, project, 'packages.lock.json'), 'managed');
    stagePluginLocks(checkout, staged);
    assert.equal(readFileSync(resolve(staged, 'Cargo.lock'), 'utf8'), 'rust');
    assert.equal(readFileSync(resolve(staged, project, 'packages.lock.json'), 'utf8'), 'managed');
    assert.equal(existsSync(resolve(staged, 'templates')), false);
    assert.equal(existsSync(resolve(staged, '.sdk')), false);
    assert.throws(() => stagePluginLocks(checkout, staged), /EEXIST/);
  } finally { rmSync(root, { recursive: true, force: true }); }
});
test('the dispatched merge-gate handoff stays narrow and gated', () => {
  const { workflows, dependabot } = source();
  workflows['ci.yml'].jobs['merge-gate'].permissions = { actions: 'write', contents: 'write' };
  workflows['ci.yml'].jobs['merge-gate'].if = "github.event_name == 'workflow_dispatch'";
  delete workflows['dependabot-automerge.yml'].on.workflow_dispatch;
  const errors = validateWorkflows(workflows, dependabot, readScript);
  assert.ok(errors.some(error => error.includes('may only dispatch workflows')));
  assert.ok(errors.some(error => error.includes('successful required gate')));
  assert.ok(errors.some(error => error.includes('dispatched CI run id')));
});

test('a release run must check that its tag is not already published', () => {
  const { workflows, dependabot } = source();
  const validate = workflows['release.yml'].jobs.validate;
  validate.steps = validate.steps.filter(step => !step.run?.includes('--require-unpublished'));
  assert.ok(validateWorkflows(workflows, dependabot, readScript).some(error => error.includes('published release')));
});
test('the guard runs before anything is built', () => {
  const { workflows, dependabot } = source();
  const steps = workflows['release.yml'].jobs.validate.steps;
  const guard = steps.find(step => step.run?.includes('--require-unpublished'));
  assert.equal(guard.env.RELEASE_TAG, '${{ steps.version.outputs.version }}');
  assert.ok(steps.indexOf(guard) > steps.findIndex(step => step.id === 'version'));
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
test('Dependabot leaves the plugin contract packages alone', () => {
  // docs/PLUGINS.md pins these three for plugin authors: a bump is a plugin-compatibility decision, made by a person
  // with the table edited, not a weekly pull request. Left merely ungrouped, Dependabot opened one red pull request
  // per package per project directory (#82 to #90).
  const { workflows, dependabot } = source();
  const nuget = dependabot.updates.find(update => update['package-ecosystem'] === 'nuget');
  nuget.ignore = nuget.ignore.filter(rule => rule['dependency-name'] !== 'Microsoft.WindowsAppSDK');
  assert.ok(validateWorkflows(workflows, dependabot, readScript).some(error => error.includes('plugin contract packages')));
  const narrowed = source();
  const rule = narrowed.dependabot.updates.find(update => update['package-ecosystem'] === 'nuget').ignore
    .find(rule => rule['dependency-name'] === 'CommunityToolkit.Mvvm');
  rule['update-types'] = ['version-update:semver-major'];
  assert.ok(validateWorkflows(narrowed.workflows, narrowed.dependabot, readScript).some(error => error.includes('plugin contract packages')));
});
test('Dependabot does not propose the next .NET major for runtime-versioned packages', () => {
  const { workflows, dependabot } = source();
  const nuget = dependabot.updates.find(update => update['package-ecosystem'] === 'nuget');
  nuget.ignore = nuget.ignore.filter(rule => rule['dependency-name'] !== 'System.*');
  assert.ok(validateWorkflows(workflows, dependabot, readScript).some(error => error.includes('next .NET major')));
});

test('the maintenance workflow can prepare and the gate can verify a nuget-locks repair', () => {
  const { workflows, dependabot } = source();
  const maintenance = workflows['maintenance.yml'];
  assert.ok(maintenance.on.workflow_dispatch.inputs.recipe.options.includes('nuget-locks'));
  const broken = source();
  broken.workflows['maintenance.yml'].jobs.prepare.steps = broken.workflows['maintenance.yml'].jobs.prepare.steps
    .filter(step => !step.uses?.startsWith('actions/setup-dotnet@') && !step.run?.includes('fetch-dependabot-proposal'));
  const errors = validateWorkflows(broken.workflows, broken.dependabot, readScript);
  assert.ok(errors.some(error => error.includes('.NET SDK')), errors.join('\n'));
  assert.ok(errors.some(error => error.includes('Dependabot proposal')), errors.join('\n'));
  const gate = source();
  gate.workflows['dependabot-automerge.yml'].jobs.automerge.steps = gate.workflows['dependabot-automerge.yml'].jobs.automerge.steps
    .filter(step => !step.uses?.startsWith('actions/setup-dotnet@'));
  assert.ok(validateWorkflows(gate.workflows, gate.dependabot, readScript).some(error => error.includes('.NET SDK')));
  assert.deepEqual(validateWorkflows(workflows, dependabot, readScript), []);
});
