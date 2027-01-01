import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { missing, pwsh } from './powershell-fixture.mjs';

// The video program (sumafile-video) needs Media Foundation, which some Windows editions ship without. A program
// that needs it does not start there. The picture program (sumafile-media) must therefore never come to need it:
// those PCs would lose the picture formats with the video thumbnails.
const root = fileURLToPath(new URL('../..', import.meta.url));
const manifest = crate => readFileSync(path.join(root, 'crates', crate, 'Cargo.toml'), 'utf8');
const dependencyNames = source =>
  [...source.matchAll(/^\s*([A-Za-z0-9_-]+)\s*=/gmu)].map(match => match[1]);

test('the picture program depends on neither the windows crate nor the video program', () => {
  const names = dependencyNames(manifest('sumafile-media'));
  assert.ok(!names.includes('windows'), 'sumafile-media must not depend on the windows crate');
  assert.ok(!names.includes('sumafile-video'), 'sumafile-media must not depend on sumafile-video');
});

test('the crates the picture program is built from do not need the windows crate either', () => {
  for (const crate of ['sumafile-imaging', 'sumafile-media-client']) {
    assert.ok(!dependencyNames(manifest(crate)).includes('windows'), `${crate} must not depend on the windows crate`);
  }
});

test('the video program is a crate of its own and is not published', () => {
  const source = manifest('sumafile-video');
  assert.match(source, /^name = "sumafile-video"$/mu);
  assert.match(source, /^publish = false$/mu);
  assert.ok(dependencyNames(source).includes('sumafile-media'), 'it shares the request loop with sumafile-media');
});

// The UI smoke proves the whole chain on Windows (app, file service, video process, Media Foundation) and times
// it, with videos it writes itself.
const read = relative => readFileSync(path.join(root, relative), 'utf8');

test('the UI smoke builds the video program and the tool that writes its test videos', () => {
  const smoke = read('scripts/smoke-winui-ui.ps1');
  // The video program is built optimised, as it ships: the smoke times it, and an unoptimised build would give
  // a time no user would ever meet.
  assert.match(smoke, /cargo build --locked --release -p sumafile-video --bin sumafile-video/u);
  assert.match(smoke, /\$video = Join-Path \$root 'target\\release\\sumafile-video\.exe'/u);
  assert.match(smoke, /EnvironmentVariables\['SUMAFILE_VIDEO_HELPER'\] = \$video/u, 'the service is pointed at it');
  assert.match(smoke, /sumafile-video\.exe is missing/u, 'a missing video program fails the smoke');
  assert.match(smoke, /cargo build --locked -p sumafile-video --example write-test-avi/u);
  assert.match(smoke, /write-test-avi\.exe/u);
  assert.match(smoke, /Join-Path \$testRoot 'videos'/u, 'the videos go into the run folder');
  assert.match(smoke, /\$helperExecutables = @\(@\(\$installDir, \$service, \$media, \$video,/u, 'cleanup waits for it');
  assert.match(smoke, /scenario -eq 'video-thumbnails'/u, 'the timings are printed');
});

test('the app runs the video thumbnail scenario in the UI smoke', () => {
  const smoke = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.cs');
  assert.match(smoke, /CheckpointAsync\("video-thumbnails"\)/u);
  const scenario = read('src-winui/SimpleFile.App/UiSmoke/UiSmokeDriver.VideoThumbnails.cs');
  assert.match(scenario, /scenario = "video-thumbnails"/u);
  assert.match(scenario, /GenerateVideoThumbnailAsync\(/u, 'asked of the file service');
  assert.doesNotMatch(scenario, /VideoThumbnailExtractor/u, 'the in-app extractor is gone');
  assert.match(scenario, /GetMediaStatusAsync\(/u, 'what was decoded is read back');
  assert.match(scenario, /Directory\.EnumerateFiles\(cacheFolder, "\*\.jpg", SearchOption\.AllDirectories\)/u,
    'the thumbnails are looked for on disk: the cache must survive a restart');
});

// CI runs on Windows Server, where Media Foundation is an optional feature that is not installed. Without it the
// video program cannot start, so its tests and the UI smoke's video scenario would fail for the machine's sake.
test('every CI job that makes video thumbnails installs Media Foundation first', async () => {
  const { parseWorkflow } = await import('../lib/workflow-policy.mjs');
  // The signed setup check runs only the core updater test. It reads a PE
  // resource and never starts the video program. Check each command so a
  // workspace run in the same step still requires the decoder.
  const makesThumbnails = step => (step.run ?? '').split(/\r?\n/u).some(command => {
    if (/npm run smoke:winui-ui\b/u.test(command)) return true;
    if (!/\bcargo test\b/u.test(command)) return false;
    return !/^\s*cargo test (?:--(?:locked|release) )*-p simplefile-core --lib updater::tests::\w+ -- --exact --ignored\s*$/u.test(command);
  });
  const updater = 'cargo test --locked --release -p simplefile-core --lib updater::tests::verify -- --exact --ignored';
  assert.equal(makesThumbnails({ run: updater }), false);
  assert.equal(makesThumbnails({ run: updater + '\ncargo test --all-features --locked' }), true);
  const found = [];
  for (const file of ['ci.yml', 'release.yml', 'installer-smoke.yml']) {
    const workflow = parseWorkflow(readFileSync(path.join(root, '.github/workflows', file), 'utf8'));
    for (const [id, job] of Object.entries(workflow.jobs)) {
      const steps = job.steps ?? [];
      const first = steps.findIndex(makesThumbnails);
      if (first < 0) continue;
      found.push(`${file}/${id}`);
      const installed = steps.findIndex(step => step.uses === './.github/actions/setup-media-foundation');
      assert.ok(installed >= 0 && installed < first, `${file}/${id} must install Media Foundation before "${steps[first].name}"`);
    }
  }
  assert.deepEqual(found, ['ci.yml/quality', 'ci.yml/winui', 'release.yml/checks', 'installer-smoke.yml/windows-installer-smoke']);
});

test('the Media Foundation step installs the Windows Server feature and proves the library is there', () => {
  const action = readFileSync(path.join(root, '.github/actions/setup-media-foundation/action.yml'), 'utf8');
  assert.match(action, /using: composite/u);
  assert.match(action, /shell: pwsh/u);
  assert.match(action, /\/Enable-Feature .*\/All \/NoRestart/u);
  assert.match(action, /mfplat\.dll/u);
  assert.match(action, /mfreadwrite\.dll/u);
});

test('the Media Foundation action uses the runner feature ID and rejects incomplete installs', { skip: missing }, async () => {
  const { parseWorkflow } = await import('../lib/workflow-policy.mjs');
  const action = parseWorkflow(readFileSync(path.join(root, '.github/actions/setup-media-foundation/action.yml'), 'utf8'));
  // Stub the OS boundary. Never run a servicing command in a policy test.
  const script = action.runs.steps[0].run.replaceAll('& $dism ', 'Invoke-TestDism ');
  assert.doesNotMatch(script, /&\s*\$dism/u);
  const check = (mode, feature = 'ServerMediaFoundation') => pwsh(['-Command', `
    $env:SystemRoot = $PWD.Path
    $global:installed = $env:TEST_MODE -eq 'present'
    function Test-Path { return $global:installed }
    function Get-CimInstance { @{ProductType = 3} }
    function Invoke-TestDism {
      if ($env:TEST_MODE -eq 'present') { throw 'Already installed' }
      $global:LASTEXITCODE = 0
      if ($args -contains '/Get-Features') {
        'OtherFeature | Enabled'
        "  $env:TEST_FEATURE   | Disabled"
        return
      }
      if ($args -notcontains "/FeatureName:$env:TEST_FEATURE" -or $args -notcontains '/NoRestart') {
        throw 'Wrong install command'
      }
      if ($env:TEST_MODE -eq 'reboot') { $global:LASTEXITCODE = 3010 }
      $global:installed = $env:TEST_MODE -ne 'missing'
      Write-Host 'Enabled the expected feature'
    }
    ${script}`], { env: { ...process.env, TEST_MODE: mode, TEST_FEATURE: feature } });
  const present = check('present');
  assert.equal(present.status, 0, present.stderr);
  assert.match(present.stdout, /already installed/u);
  for (const name of ['ServerMediaFoundation', 'Server-Media-Foundation']) {
    const installed = check('install', name);
    assert.equal(installed.status, 0, installed.stderr);
    assert.match(installed.stdout, /Enabled the expected feature/u);
  }
  assert.match(check('install', 'UnrelatedMediaFoundation').stderr, /Could not identify/u);
  assert.match(check('reboot').stderr, /restart/u);
  assert.match(check('missing').stderr, /still missing/u);
});
