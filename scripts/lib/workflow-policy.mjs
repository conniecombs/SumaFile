import { parseDocument } from 'yaml';
import { FULLY_TESTED_ON_PUSH } from './nightly.mjs';

export function parseWorkflow(source) {
  const document = parseDocument(source, { uniqueKeys: true, version: '1.2' });
  if (document.errors.length) throw new Error(document.errors.map(error => error.message).join('\n'));
  return document.toJS({ maxAliasCount: 100 });
}

const list = value => value == null ? [] : Array.isArray(value) ? value : [value];
const steps = job => job?.steps ?? [];
const runs = job => steps(job).flatMap(step => (step.run ?? '').split(/\r?\n/))
  .map(line => line.trim()).filter(line => line && !line.startsWith('#'));
const action = (job, name) => steps(job).find(step => step.uses?.startsWith(`${name}@`));

function usesWindowsRunner(job) {
  const runner = job['runs-on'];
  const matrix = job.strategy?.matrix;
  const labels = runner === '${{ matrix.os }}'
    ? [...list(matrix?.os), ...list(matrix?.include).map(row => row.os)]
    : list(runner);
  return labels.some(label => /^windows(?:-|$)/i.test(label));
}

const COMMIT = /^[a-f0-9]{40}$/;
/** The composite action that makes a release's software bill of materials. */
const MAKE_SBOM = '.github/actions/make-sbom';
/** The composite action that sets the installer tools up. */
const INSTALLER_TOOLS = '.github/actions/setup-installer-tools';

/**
 * The findings for the `uses:` lines of a workflow or composite action, as text (a comment is not in the parsed
 * file): an action of another repository is pinned to a commit, and a comment says which version that commit is
 * (`# v7.0.1`), which is what Dependabot reads and updates with the commit.
 */
export function actionPinFindings(path, text) {
  const findings = [];
  text.split(/\r?\n/).forEach((line, index) => {
    const match = /^\s*(?:-\s*)?uses:\s*([^\s#@]+)@([^\s#]+)\s*(?:#\s*(\S+))?/.exec(line);
    if (!match || match[1].startsWith('./')) return;
    const [, name, ref, comment] = match;
    if (!COMMIT.test(ref)) findings.push(`${path}:${index + 1}: ${name} must be pinned to a commit, not ${ref}`);
    else if (!/^v\d+(?:\.\d+){0,2}$/.test(comment ?? '')) {
      findings.push(`${path}:${index + 1}: ${name} needs a comment with the version its commit is (# vX.Y.Z)`);
    }
  });
  return findings;
}

/** The `node scripts/….mjs` scripts a workflow's steps run. */
const scriptsRun = workflow => Object.values(workflow?.jobs ?? {}).flatMap(runs)
  .flatMap(line => [...line.matchAll(/\bnode\s+(scripts\/[\w./-]+\.mjs)\b/g)].map(match => match[1]));

/**
 * Whether the option `name` of a workflow is used: by an expression anywhere outside the workflow's triggers, or by a
 * script one of its steps runs, from the event it reads.
 */
function optionUsed(workflow, name, readScript) {
  const { on: _triggers, ...rest } = workflow ?? {};
  const pattern = new RegExp(`\\binputs\\??\\.${name}\\b`);
  if (pattern.test(JSON.stringify(rest))) return true;
  return scriptsRun(workflow).some(path => {
    try { return pattern.test(readScript(path)); } catch { return false; }
  });
}

/**
 * `readScript` gives the source of a script a workflow runs, by its path from the repository root, for the checks
 * that follow a value into it.
 */
export function validateWorkflows(workflows, dependabot, readScript = () => '') {
  const findings = [];
  const check = (condition, message) => { if (!condition) findings.push(message); };
  const job = (file, id) => {
    const result = workflows[file]?.jobs?.[id];
    check(result, `${file}: missing job ${id}`);
    return result;
  };
  const command = (file, id, pattern, description) => {
    check(runs(workflows[file]?.jobs?.[id]).some(line => pattern.test(line)), `${file}/${id}: missing ${description}`);
  };
  const needs = (file, id, required) => {
    const actual = list(workflows[file]?.jobs?.[id]?.needs);
    for (const dependency of required) check(actual.includes(dependency), `${file}/${id}: must depend on ${dependency}`);
  };
  const refs = new Map();
  for (const [file, workflow] of Object.entries(workflows)) {
    check(workflow && typeof workflow === 'object' && workflow.on && workflow.jobs, `${file}: triggers and jobs are required`);
    // An option that is offered does what it says, or is not offered.
    for (const trigger of ['workflow_dispatch', 'workflow_call']) {
      for (const name of Object.keys(workflow?.on?.[trigger]?.inputs ?? {})) {
        check(optionUsed(workflow, name, readScript), `${file}: option ${name} is offered and never used`);
      }
    }
    check(workflow.permissions && workflow.permissions !== 'write-all', `${file}: declare scoped permissions`);
    for (const [id, current] of Object.entries(workflow.jobs ?? {})) {
      check(current['continue-on-error'] !== true, `${file}/${id}: cannot ignore job failure`);
      const windows = usesWindowsRunner(current);
      const defaultShell = current.defaults?.run?.shell ?? workflow.defaults?.run?.shell;
      // The retired Tauri app's secrets: nothing reads them any more.
      for (const name of [...Object.keys(current.env ?? {}), ...steps(current).flatMap(step => Object.keys(step.env ?? {}))]) {
        check(!/^TAURI_/.test(name), `${file}/${id}: ${name} belongs to the retired app`);
      }
      for (const step of steps(current)) {
        if (windows && step.run) {
          check((step.shell ?? defaultShell) === 'pwsh', `${file}/${id}/${step.name}: Windows steps must use pwsh`);
        }
        check(step['continue-on-error'] !== true, `${file}/${id}/${step.name}: cannot ignore step failure`);
        check(!/dual-stack/i.test(step.name ?? ''), `${file}/${id}: step "${step.name}" names the retired dual stack`);
        // A step kept for one past version never runs again, and reads as a check that is made.
        check(!/outputs\.version\s*==/.test(String(step.if ?? '')), `${file}/${id}/${step.name}: runs for one version only`);
        if (!step.uses || step.uses.startsWith('./')) continue;
        const match = /^([^@]+)@([\w./-]+)$/.exec(step.uses);
        check(match, `${file}/${id}: invalid action reference ${step.uses}`);
        if (!match) continue;
        const [, name, ref] = match;
        // A tag can be moved to other code by whoever controls the action's repository; a commit cannot.
        check(COMMIT.test(ref), `${file}/${id}: ${name} must be pinned to a commit, not ${ref}`);
        const versions = refs.get(name) ?? new Set();
        versions.add(ref);
        refs.set(name, versions);
      }
      for (const line of runs(current)) {
        check(!/--ignore\s+RUSTSEC-|libwebkit2gtk|tauri-action/.test(line), `${file}/${id}: retired or bypassed release check`);
      }
    }
  }
  // Dependabot owns action versions in YAML. Validate consistency rather than
  // keeping another hard-coded copy of the versions in JavaScript.
  for (const [name, versions] of refs) check(versions.size === 1, `${name}: inconsistent refs ${[...versions].join(', ')}`);

  const ci = workflows['ci.yml'];
  const condition = value => String(value ?? '').replace(/\s+/g, ' ').trim();
  // CI runs for main and the branches whose pushes the nightly takes for CI in full, and for no branch that is gone.
  const worked = ['main', ...FULLY_TESTED_ON_PUSH];
  for (const event of ['push', 'pull_request']) {
    check(list(ci?.on?.[event]?.branches).includes('main'), `CI ${event}: missing main`);
    for (const branch of list(ci?.on?.[event]?.branches)) {
      check(worked.includes(branch), `CI ${event}: ${branch} is not a branch this repository works on`);
    }
  }
  check(Object.hasOwn(ci?.on ?? {}, 'workflow_dispatch'), 'CI: manual dispatch is required');
  // The nightly takes a passing push run of these branches as CI in full, so their pushes run all of it.
  for (const branch of FULLY_TESTED_ON_PUSH) {
    check(list(ci?.on?.push?.branches).includes(branch), `CI push: missing ${branch}`);
    check(String(ci?.jobs?.installer?.if ?? '').replace(/\s+/g, ' ')
      .includes(`(github.event_name == 'push' && github.ref_name == '${branch}')`),
    `CI: installer verification must run on a push to ${branch}`);
  }
  const installerCondition = [
    "github.event_name == 'workflow_dispatch'",
    ...FULLY_TESTED_ON_PUSH.map(branch => `(github.event_name == 'push' && github.ref_name == '${branch}')`),
    "github.event.pull_request.user.login == 'dependabot[bot]'",
    "startsWith(github.head_ref, 'connie/maintenance/')",
  ].join(' || ');
  check(condition(ci?.jobs?.installer?.if) === installerCondition, 'CI: installer eligibility must match full CI events');
  const requirement = steps(ci?.jobs?.required).find(step => step.env?.REQUIRE_INSTALLER)?.env.REQUIRE_INSTALLER;
  check(condition(requirement) === '${{ ' + installerCondition + ' }}',
    'CI: REQUIRE_INSTALLER must require every full CI event and only those events');
  check(ci?.permissions?.contents === 'read', 'CI: contents must be read-only');
  const quality = job('ci.yml', 'quality');

  // The options of a run started by hand. A run started without any (a push has none, and the maintenance automation
  // dispatches CI with a branch and nothing else) is taken for CI in full by the nightly and the merge gate. So an
  // option is off, or at the number a push uses, until a person chooses it, and none can make a run check less.
  const options = ci?.on?.workflow_dispatch?.inputs ?? {};
  for (const name of ['guide_pictures', 'benchmark_kit', 'keep_going']) {
    check(options[name]?.type === 'boolean' && options[name]?.default === false, `CI: option ${name} must be off until it is chosen`);
  }
  check(options.made_up_cases?.default === '1' && list(options.made_up_cases?.options).every(value => Number(value) >= 1),
    'CI: option made_up_cases must default to 1, the number of a push, and offer no fewer');
  check(options.crash_sweeps?.default === '3', 'CI: option crash_sweeps must default to 3, the number of a push');
  check(list(options.crash_sweeps?.options).every(value => Number(value) >= 3), 'CI: a run started by hand may not make fewer crash sweeps than a push');
  const testEnv = steps(quality).find(step => /^cargo test\b/.test(step.run ?? ''))?.env ?? {};
  check(testEnv.SUMAFILE_CRASH_SWEEPS === "${{ inputs.crash_sweeps || '3' }}", 'CI: crash sweeps must fall back to 3 where a run has no options');
  check(testEnv.SUMAFILE_FUZZ_CASES === "${{ inputs.made_up_cases || '1' }}", 'CI: the made-up-input cases must fall back to 1 where a run has no options');
  // "Run every job even after an earlier one failed" changes when a job runs, never whether the run passed: the
  // required gate below still needs every job to have succeeded.
  check(condition(ci?.jobs?.winui?.if) === "${{ !cancelled() && (inputs.keep_going || needs.quality.result == 'success') }}",
    'ci.yml/winui: runs after a failed Rust gate only when keep_going is chosen');
  check(condition(ci?.jobs?.build?.if)
    === "${{ !cancelled() && (inputs.keep_going || (needs.quality.result == 'success' && needs.repo-checks.result == 'success' && needs.security.result == 'success')) }}",
  'ci.yml/build: runs after a failed gate only when keep_going is chosen');
  const kit = ci?.jobs?.['benchmark-kit'];
  check(kit?.uses === './.github/workflows/transfer-benchmark.yml'
    && condition(kit?.if) === "${{ github.event_name == 'workflow_dispatch' && inputs.benchmark_kit }}",
  'ci.yml/benchmark-kit: runs only when it is chosen, and builds the kit with its own workflow');
  check(Object.hasOwn(workflows['transfer-benchmark.yml']?.on ?? {}, 'workflow_call'), 'transfer-benchmark.yml must be callable from CI');
  // The one job of CI that can write to the repository: it opens a pull request with the guide's pictures.
  const pictures = ci?.jobs?.['guide-pictures'];
  check(condition(pictures?.if) === "${{ !cancelled() && github.event_name == 'workflow_dispatch' && inputs.guide_pictures && needs.winui.result == 'success' }}"
    && list(pictures?.needs).length === 1 && list(pictures?.needs)[0] === 'winui',
  'ci.yml/guide-pictures: runs only when it is chosen, by hand, after a passing smoke');
  const granted = pictures?.permissions ?? {};
  check(granted.contents === 'write' && granted['pull-requests'] === 'write' && granted.actions === 'read' && Object.keys(granted).length === 3,
    'ci.yml/guide-pictures: may write contents and pull requests, read actions, and nothing else');
  check(action(pictures, 'actions/checkout')?.with?.['persist-credentials'] === false, 'ci.yml/guide-pictures: the checkout must not keep the token');
  const pictureRuns = runs(pictures);
  const heldAt = pictureRuns.findIndex(line => /^node --test scripts\/tests\/transfer-guide\.test\.mjs$/.test(line));
  check(heldAt >= 0 && pictureRuns.findIndex(line => /^node scripts\/publish-guide-pictures\.mjs$/.test(line)) > heldAt,
    'ci.yml/guide-pictures: the guide is held to its pictures before they are published');
  for (const [id, current] of Object.entries(ci?.jobs ?? {})) {
    if (id === 'guide-pictures') continue;
    check(!['contents', 'pull-requests'].some(scope => current?.permissions?.[scope] === 'write'), `ci.yml/${id}: only the pictures job may write to the repository`);
  }
  check(!list(ci?.jobs?.required?.needs).some(id => ['guide-pictures', 'benchmark-kit'].includes(id)), 'CI: the required gate does not wait for the optional jobs');
  check(String(quality?.['runs-on']).startsWith('windows-'), 'Rust quality gate must run on Windows');
  command('ci.yml', 'quality', /^cargo fmt\b.*--check/, 'format check');
  command('ci.yml', 'quality', /^cargo clippy\b.*--locked.*--all-targets.*--all-features.*-D warnings/, 'strict Clippy');
  // --no-fail-fast: one failing test binary must not hide the binaries after it. A run is started by hand.
  command('ci.yml', 'quality', /^cargo test\b.*--locked.*--all-features.*--no-fail-fast/, 'locked Rust tests that all run');
  command('ci.yml', 'repo-checks', /^npm run check\s*$/, 'repository checks');
  command('ci.yml', 'repo-checks', /^npm ci\b/, 'locked JavaScript install');
  command('ci.yml', 'security', /^node scripts\/cargo-audit-release\.mjs$/, 'Rust security audit');
  for (const [file, id, audit] of [['ci.yml', 'quality', 'security'], ['release.yml', 'checks', 'checks']]) {
    const current = job(file, id);
    const commands = runs(current);
    const plugins = commands.indexOf('npm run build:plugins -- -Test');
    check(action(current, 'actions/setup-node') && action(current, 'actions/setup-dotnet')
      && plugins >= 0 && plugins < commands.findIndex(line => /^cargo test\b/.test(line)),
    `${file}/${id}: build and test pinned plugins before Rust integration tests`);
    command(file, audit, /^node scripts\/cargo-audit-release\.mjs --plugins$/, 'pinned plugin audit');
  }
  const transferNode = action(workflows['transfer-validation.yml']?.jobs?.validate, 'actions/setup-node');
  check(transferNode && transferNode.if === undefined,
    'Transfer validation: every group needs Node to prepare pinned inputs');
  command('ci.yml', 'build', /^cargo build\b.*simplefile-service.*--locked.*--release/, 'backend build');
  needs('ci.yml', 'build', ['quality', 'repo-checks', 'security']);
  needs('ci.yml', 'winui', ['quality']);
  for (const [pattern, description] of [
    [/^npm run check:winui\s*$/, 'WinUI unit tests'],
    [/^npm run build:winui\s*$/, 'XAML application build'],
    [/scripts\/check-winui-release-hash\.ps1/, 'behavioral release hashing check'],
    [/^npm run smoke:winui-ui\b/, 'real application UI smoke'],
    [/^\.\/scripts\/smoke-desktop\.ps1 -Scenario Marketplace\b/, 'standalone and combined plugin smoke'],
    [/^node scripts\/check-winui-packaging\.mjs$/, 'packaging checks'],
    [/^npm run pack:sdk\s*$/, 'plugin SDK pack (dry run)'],
  ]) command('ci.yml', 'winui', pattern, description);
  // Phase 5: the SDK is packed after the tests that pin its surface and documentation.
  const winuiRuns = runs(ci?.jobs?.winui);
  const packSdk = winuiRuns.findIndex(line => /^npm run pack:sdk\s*$/.test(line));
  check(packSdk < 0 || packSdk > winuiRuns.findIndex(line => /^npm run check:winui\s*$/.test(line)),
    'ci.yml/winui: pack the plugin SDK after the WinUI tests');
  const reports = action(ci?.jobs?.winui, 'actions/upload-artifact');
  check(reports?.if === 'always()' && reports?.with?.path?.includes('report.json'), 'CI: retain runtime evidence on failure');
  needs('ci.yml', 'installer', ['quality', 'repo-checks', 'security', 'build']);
  check(!list(ci?.jobs?.installer?.needs).includes('winui'), 'CI: installer and WinUI must be able to overlap');
  needs('ci.yml', 'required', ['quality', 'repo-checks', 'security', 'build', 'winui', 'installer']);
  check(ci?.jobs?.required?.name === 'CI required' && ci.jobs.required.if === 'always()', 'CI: aggregate required gate must always run');
  check(ci?.jobs?.installer?.uses === './.github/workflows/installer-smoke.yml', 'CI: installer verification must use the complete smoke workflow');

  const release = workflows['release.yml'];
  check(list(release?.on?.push?.tags).includes('v*'), 'Release: version tag trigger required');
  check(release?.on?.workflow_dispatch?.inputs?.version?.required === false, 'Release: manual version must be optional');
  job('release.yml', 'validate');
  command('release.yml', 'validate', /^node scripts\/release-version\.mjs --resolve$/, 'manifest-derived release version');
  command('release.yml', 'validate', /^node scripts\/release-version\.mjs --require-unpublished$/, 'published release guard');
  needs('release.yml', 'checks', ['validate']);
  needs('release.yml', 'transfer-validation', ['validate']);
  const transfers = release?.jobs?.['transfer-validation'];
  check(transfers?.uses === './.github/workflows/transfer-validation.yml' && transfers.with?.profile === 'release'
    && transfers.if === undefined, 'Release: run the release transfer validation profile before every build');
  needs('release.yml', 'build', ['validate', 'checks', 'transfer-validation']);
  check(release?.jobs?.checks?.if === undefined && release?.jobs?.build?.if === undefined,
    'Release: build only after all release gates succeed');
  needs('release.yml', 'publish', ['validate', 'build']);
  check(release?.jobs?.publish?.if === "needs.validate.outputs.draft == 'false'", 'Release: publication must honor draft selection');
  const releaseUpload = action(release?.jobs?.build, 'softprops/action-gh-release')?.with;
  check(release?.jobs?.validate?.outputs?.notes === '${{ steps.version.outputs.notes }}'
    && releaseUpload?.body_path === '${{ needs.validate.outputs.notes }}'
    && releaseUpload?.body === undefined, 'Release: publish the validated version-specific release notes');
  command('release.yml', 'checks', /^npm run check\s*$/, 'repository checks');
  check(steps(release?.jobs?.checks).some(step => step.if === undefined && step.run?.trim() === 'npm run test:maintenance'),
    'Release: run the maintenance and workflow tests on every release');
  command('release.yml', 'checks', /^npm ci\b/, 'locked JavaScript install');
  command('release.yml', 'checks', /^cargo fmt\b.*--check/, 'format check');
  command('release.yml', 'checks', /^cargo clippy\b.*--locked.*-D warnings/, 'strict Clippy');
  command('release.yml', 'checks', /^cargo test\b.*--locked/, 'Rust tests');
  command('release.yml', 'checks', /^node scripts\/cargo-audit-release\.mjs$/, 'security audit');
  check(action(release?.jobs?.build, 'softprops/action-gh-release')?.with?.fail_on_unmatched_files === true,
    'Release: fail if expected assets are absent');
  // The software bill of materials and the attestation of where the files were built: listed after the files are
  // staged, attested with them, and both before the upload, so that a release never goes out without them.
  const releaseSteps = steps(release?.jobs?.build);
  const releaseAt = predicate => releaseSteps.findIndex(predicate);
  const stagedAt = releaseAt(step => step.name === 'Stage WinUI release assets');
  const signedAt = releaseAt(step => step.if === undefined
    && /^pwsh -NoProfile -ExecutionPolicy Bypass -File scripts\/build-winui-release\.ps1 -SkipChecks -RequireInstaller -RequireUpdaterSignature$/.test(step.run?.trim()));
  check(signedAt >= 0, 'release.yml/build: require a signed installer build with basic smoke enabled');
  const verifiedAt = releaseAt(step => step.if === undefined
    && step.env?.SIMPLEFILE_UPDATER_PUBLIC_KEY === '${{ vars.SIMPLEFILE_UPDATER_PUBLIC_KEY }}'
    && /^cargo test --locked --release -p simplefile-core --lib updater::tests::signed_setup_passes_the_installed_updater -- --exact --ignored$/.test(step.run?.trim()));
  check(verifiedAt > signedAt && verifiedAt < stagedAt, 'release.yml/build: verify the signed setup after building and before staging');
  const sbomAt = releaseAt(step => step.uses === `./${MAKE_SBOM}` && /^release-assets\//.test(step.with?.['output-file'] ?? ''));
  const attestAt = releaseAt(step => step.uses?.startsWith('actions/attest-build-provenance@')
    && step.with?.['subject-path'] === 'release-assets/*');
  const uploadAt = releaseAt(step => step.uses?.startsWith('softprops/action-gh-release@'));
  check(sbomAt > stagedAt && stagedAt >= 0, 'Release: make the SBOM into release-assets, after the assets are staged');
  check(attestAt > sbomAt && sbomAt >= 0 && attestAt < uploadAt, 'Release: attest the release assets after the SBOM and before the upload');
  const buildPermissions = release?.jobs?.build?.permissions ?? {};
  check(buildPermissions['id-token'] === 'write' && buildPermissions.attestations === 'write' && buildPermissions.contents === 'write',
    'Release: the build needs id-token and attestations write permissions, and contents write for the upload');
  const tryBuild = workflows['release-build.yml']?.jobs?.['windows-release-build'];
  const manualInputs = workflows['release-build.yml']?.on?.workflow_dispatch?.inputs;
  for (const name of ['run_smoke', 'full_installer_smoke']) {
    check(manualInputs?.[name]?.type === 'boolean' && manualInputs[name].default === true,
      `release-build.yml: ${name} must be a boolean that defaults to true`);
  }
  const manualBuild = steps(tryBuild).find(step => /build-winui-release\.ps1/.test(step.run));
  const smokeOptions = manualBuild?.run.match(/^\s*if \(\$env:RUN_SMOKE -eq 'false'\) \{\s*\$(\w+) \+= '-SkipSmoke'\s*\}/m);
  check(tryBuild?.if === undefined && manualBuild?.if === undefined && manualBuild?.env?.RUN_SMOKE === '${{ inputs.run_smoke }}'
    && smokeOptions && runs(tryBuild).some(line => line.includes('build-winui-release.ps1')
      && line.split(/\s+/).includes(`@${smokeOptions[1]}`)),
  'release-build.yml: skip basic smoke only when run_smoke is false');
  check(steps(tryBuild).some(step => step.uses === `./${MAKE_SBOM}`) && /SumaFile-sbom\.spdx\.json/.test(action(tryBuild, 'actions/upload-artifact')?.with?.path ?? ''),
    'Release build: make the SBOM and keep it with the artifacts');
  let sbom = null;
  try { sbom = parseWorkflow(readScript(`${MAKE_SBOM}/action.yml`)); } catch { /* reported below */ }
  const syft = (sbom?.runs?.steps ?? []).find(step => step.uses?.startsWith('anchore/sbom-action@'));
  check(syft?.with?.config === '.github/syft.yaml' && syft?.with?.format === 'spdx-json'
    && (sbom?.runs?.steps ?? []).some(step => step.name === 'Check that the list has both kinds of package'),
  `${MAKE_SBOM}: list with .github/syft.yaml in SPDX JSON, and check the list`);

  for (const [file, id] of [['release.yml', 'build'], ['release-build.yml', 'windows-release-build'], ['installer-smoke.yml', 'windows-installer-smoke']]) {
    const current = job(file, id);
    check(action(current, 'actions/checkout')?.with?.['fetch-depth'] === 0, `${file}: upgrade smoke requires full history`);
    const commands = runs(current);
    const builds = commands.filter(line => /build-winui-release\.ps1/.test(line));
    check(builds.length === 1 && builds[0].includes('-RequireInstaller'), `${file}/${id}: require exactly one installer build`);
    const full = file === 'release-build.yml' ? 'inputs.full_installer_smoke' : undefined;
    const smoke = (suffix, description, when = full) => {
      const run = `npm run smoke:winui${suffix}`;
      const step = steps(current).find(item => item.run?.trim() === run);
      const count = commands.filter(line => line === run).length;
      check(step && count === 1, `${file}/${id}: ${count > 1 ? 'duplicate' : 'missing'} ${description}`);
      check(condition(step?.if) === condition(when), when
        ? `${file}/${id}: require the ${description} when ${when}`
        : `${file}: the ${description} runs on every run`);
      if (file === 'release.yml') {
        const index = releaseSteps.indexOf(step);
        check(index > signedAt && index < stagedAt, `${file}/${id}: run ${description} after building and before staging`);
      }
    };
    // The installer workflow exposes the checks as separate steps. The release workflows use the build's group.
    if (file === 'installer-smoke.yml') {
      check(builds[0]?.includes('-SkipSmoke'), 'installer-smoke.yml: skip built-in smoke when the steps run separately');
      smoke('', 'startup smoke');
      smoke('-file-ops', 'packaged file operations');
      smoke('-msi', 'MSI smoke');
      smoke('-ui', 'full UI smoke');
    } else {
      check(!commands.some(line => /smoke:winui(?:-file-ops|-msi)?(?![\w:-])|smoke-winui-(?:startup|file-ops|msi)\.ps1/i.test(line)),
        `${file}/${id}: only the build script runs the basic smoke tests`);
    }
    smoke('-installer', 'NSIS smoke');
    smoke('-msi-lifecycle', 'MSI lifecycle smoke');
    // Require a real upgrade from source until a published installer exists.
    if (file === 'release.yml') {
      smoke('-upgrade:required', 'published-version upgrade smoke that cannot skip', "needs.validate.outputs.published_count != '0'");
      smoke('-upgrade-from-ref', 'baseline upgrade before first publication', "needs.validate.outputs.published_count == '0'");
      check(release?.jobs?.validate?.outputs?.published_count === '${{ steps.previous.outputs.count }}',
        'release.yml/build: select the upgrade from the number of published installers');
    } else {
      smoke('-upgrade', 'published-version upgrade smoke');
      smoke('-upgrade-from-ref', 'baseline upgrade smoke');
    }
    check(action(current, 'actions/setup-dotnet'), `${file}: explicit .NET setup required`);
    const upload = action(current, file === 'release.yml' ? 'softprops/action-gh-release' : 'actions/upload-artifact');
    check(upload, `${file}: artifact upload is required`);
  }
  // Every workflow that builds installers sets WiX and NSIS up with the one shared action, and has no copy of it.
  for (const [file, id] of [['release.yml', 'build'], ['release-build.yml', 'windows-release-build'],
    ['installer-smoke.yml', 'windows-installer-smoke'], ['nightly.yml', 'build']]) {
    const current = workflows[file]?.jobs?.[id];
    check(steps(current).filter(step => step.uses === `./${INSTALLER_TOOLS}`).length === 1
      && !steps(current).some(step => /choco install (?:wixtoolset|nsis)\b|function Resolve-(?:Wix|Nsis)/.test(step.run ?? '')),
    `${file}/${id}: set WiX and NSIS up with ./${INSTALLER_TOOLS}, once, and with no copy of its steps`);
  }
  let tools = null;
  try { tools = parseWorkflow(readScript(`${INSTALLER_TOOLS}/action.yml`)); } catch { /* reported below */ }
  const toolRuns = (tools?.runs?.steps ?? []).flatMap(step => (step.run ?? '').split(/\r?\n/)).map(line => line.trim());
  const wixAt = line => toolRuns.findIndex(current => line.test(current));
  // scripts/lib/wix-msi.ps1's Resolve-WixBin, which refuses WiX older than 3.14.1, not a copy without that gate; asked
  // before the bootstrap, so that a WiX that is there and too old still gets installed.
  check(wixAt(/^\. \.\/scripts\/lib\/wix-msi\.ps1$/) >= 0 && !toolRuns.some(line => /function Resolve-WixBin\b/.test(line))
    && wixAt(/Resolve-WixBin/) < wixAt(/choco install wixtoolset\b/), `${INSTALLER_TOOLS}: shared WiX resolver (scripts/lib/wix-msi.ps1) before the bootstrap`);
  check(wixAt(/choco install nsis\b/) >= 0, `${INSTALLER_TOOLS}: NSIS bootstrap`);
  check(list(workflows['installer-smoke.yml']?.on?.schedule).length > 0, 'Installer smoke: schedule required');
  let packageScripts = {};
  try { packageScripts = JSON.parse(readScript('package.json')).scripts ?? {}; } catch { /* reported below */ }
  check(/smoke-winui-upgrade\.ps1/.test(packageScripts['smoke:winui-upgrade:required'] ?? '')
    && !/-SkipWhenPreviousUnavailable/.test(packageScripts['smoke:winui-upgrade:required']),
  'package.json: smoke:winui-upgrade:required must not skip when the published installer is unavailable');
  // A release build builds with -SkipChecks and runs no audit.
  const tryBuildJob = workflows['release-build.yml']?.jobs?.['windows-release-build'];
  check(action(tryBuildJob, 'taiki-e/install-action')?.with?.tool !== 'cargo-audit' || runs(tryBuildJob).some(line => /cargo-audit-release\.mjs|cargo audit\b/.test(line)),
    'release-build.yml/windows-release-build: installs cargo-audit and runs no audit');
  check(Object.hasOwn(workflows['installer-smoke.yml']?.on ?? {}, 'workflow_call'), 'Installer smoke must be callable from CI');

  const merge = workflows['dependabot-automerge.yml'];
  check(list(merge?.on?.workflow_run?.workflows).includes('CI') && list(merge?.on?.workflow_run?.types).includes('completed'),
    'Dependency merging must follow completed CI');
  // CI runs dispatched with the workflow token never raise workflow_run, so maintenance CI hands its run id over by dispatch.
  check(merge?.on?.workflow_dispatch?.inputs?.run_id?.required === true, 'Dependency merging must accept a dispatched CI run id');
  const handoff = workflows['ci.yml']?.jobs?.['merge-gate'];
  check(list(handoff?.needs).includes('required') && /needs\.required\.result == 'success'/.test(handoff?.if ?? '')
    && /connie\/maintenance\//.test(handoff?.if ?? ''), 'CI merge-gate handoff must follow a successful required gate on maintenance branches');
  check(handoff?.permissions?.actions === 'write' && Object.keys(handoff?.permissions ?? {}).length === 1, 'CI merge-gate handoff may only dispatch workflows');
  command('ci.yml', 'merge-gate', /gh workflow run dependabot-automerge\.yml .*-f run_id="\$GITHUB_RUN_ID"/, 'merge gate dispatch');
  check(merge?.permissions?.contents === 'write' && merge?.permissions?.['pull-requests'] === 'write', 'Dependency merging needs scoped write permissions');
  check(action(merge?.jobs?.automerge, 'actions/checkout')?.with?.ref === '${{ github.event.repository.default_branch }}',
    'Automerge must execute trusted default-branch policy');
  check(action(merge?.jobs?.automerge, 'actions/checkout')?.with?.['persist-credentials'] === false, 'Automerge checkout must not retain credentials');
  command('dependabot-automerge.yml', 'automerge', /^node scripts\/automerge-dependencies\.mjs$/, 'current-head merge policy');
  check(action(merge?.jobs?.automerge, 'taiki-e/install-action')?.with?.tool === 'cargo-audit', 'Automerge needs cargo-audit to replay security updates');
  const maintenance = workflows['maintenance.yml'];
  check(list(maintenance?.on?.schedule).some(item => item.cron === '30 10 * * *'), 'Maintenance: daily security schedule required');
  check(list(maintenance?.on?.workflow_dispatch?.inputs?.recipe?.options).includes('security'), 'Maintenance: security recipe required');
  check(action(maintenance?.jobs?.prepare, 'taiki-e/install-action')?.with?.tool === 'cargo-audit', 'Maintenance: security repair needs cargo-audit');
  check(list(maintenance?.on?.workflow_run?.workflows).includes('CI') && list(maintenance?.on?.schedule).length > 0, 'Maintenance: failure and scheduled triggers required');
  check(action(maintenance?.jobs?.assess, 'actions/checkout')?.with?.ref === '${{ github.event.repository.default_branch }}', 'Maintenance assessment must use trusted policy');
  check(action(maintenance?.jobs?.prepare, 'actions/checkout')?.with?.ref === '${{ needs.assess.outputs.source }}', 'Maintenance repair must use the assessed default-branch commit');
  command('maintenance.yml', 'assess', /^node scripts\/plan-maintenance\.mjs$/, 'bounded failure classification');
  command('maintenance.yml', 'prepare', /^node scripts\/publish-maintenance\.mjs$/, 'bounded PR publication');
  check(list(maintenance?.on?.workflow_dispatch?.inputs?.recipe?.options).includes('nuget-locks'), 'Maintenance: nuget-locks recipe required');
  check(action(maintenance?.jobs?.prepare, 'actions/setup-dotnet')?.with?.['global-json-file'] === 'global.json', 'Maintenance: lock-file repair needs the pinned .NET SDK');
  command('maintenance.yml', 'prepare', /^node scripts\/fetch-dependabot-proposal\.mjs$/, 'Dependabot proposal read');
  check(action(merge?.jobs?.automerge, 'actions/setup-dotnet')?.with?.['global-json-file'] === 'global.json', 'Merge gate: lock-file verification needs the pinned .NET SDK');
  for (const [ecosystem, directory] of [['cargo', '/'], ['github-actions', '/'], ['npm', '/'], ['nuget', '/src-winui']]) {
    check(dependabot?.updates?.some(update => update['package-ecosystem'] === ecosystem
      && (update.directory === directory || list(update.directories).includes(directory))), `Dependabot: missing ${ecosystem}`);
  }
  // The composite actions in .github/actions pin actions too, and are not under the workflows' directory.
  check(list(dependabot?.updates?.find(update => update['package-ecosystem'] === 'github-actions')?.directories)
    .includes('/.github/actions/*'), 'Dependabot: the composite actions\' pins must be kept up to date (/.github/actions/*)');
  const nuget = dependabot?.updates?.find(update => update['package-ecosystem'] === 'nuget');
  // The packages docs/PLUGINS.md pins for plugin authors (PluginSharedAssembliesDocTests holds the table to the lock
  // file): bumped by a person, as a plugin-compatibility decision, never by a pull request Dependabot opens.
  for (const name of ['CommunityToolkit.Mvvm', 'Microsoft.Windows.SDK.BuildTools', 'Microsoft.WindowsAppSDK']) {
    check(list(nuget?.ignore).some(rule => rule['dependency-name'] === name && rule['update-types'] === undefined),
      `Dependabot: leave the plugin contract packages alone (${name})`);
  }
  for (const family of ['System.*', 'Microsoft.Extensions.*']) {
    check(list(nuget?.ignore).some(rule => rule['dependency-name'] === family
      && list(rule['update-types']).includes('version-update:semver-major')), `Dependabot: ${family} must not propose the next .NET major`);
  }
  return findings;
}
