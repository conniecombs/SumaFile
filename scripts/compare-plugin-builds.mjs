// Opt-in migration rehearsal. No writes to the application's live plugin roots.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { comparePortable, compareSets, exportSet, importSet, verifySet } from './lib/plugin-set.mjs';

const root = resolve(import.meta.dirname, '..');
const json = file => JSON.parse(readFileSync(file, 'utf8'));
const pin = json(join(root, 'plugins.lock.json'));
const run = (program, ...args) => execFileSync(program, args, { cwd: root, stdio: 'inherit' });
const git = (cwd, ...args) => execFileSync('git', args, { cwd, encoding: 'utf8' }).trim();
const ps = (...args) => run('powershell.exe', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ...args);

export function checkPin(index, expected = pin) {
  assert.equal(index.sourceCommit, expected.commit, 'Unpinned plugin revision');
  assert.equal(index.sdkCommit, expected.sdkCommit, 'Unpinned host SDK');
  assert.deepEqual(Object.fromEntries(index.plugins.map(p => [p.id, p.version])),
    expected.versions, 'Unexpected plugin versions');
}

// Fetch only into an isolated checkout. --source supplies local Git objects, never a
// working tree, so uncommitted code or stale bin/ files cannot become the pinned build.
function buildCandidate(configuration, source, destination) {
  const cache = join(root, 'target', 'plugin-source');
  const dir = join(cache, pin.commit.slice(0, 12));
  if (!existsSync(dir)) {
    mkdirSync(cache, { recursive: true });
    const fresh = mkdtempSync(join(cache, 'fetch-'));
    try {
      git(fresh, 'init', '--quiet');
      git(fresh, 'fetch', '--no-tags', '--depth=1', '--', source ? resolve(source) : pin.repository, pin.commit);
      git(fresh, 'checkout', '--detach', '--quiet', pin.commit);
      renameSync(fresh, dir);
    } finally {
      rmSync(fresh, { force: true, recursive: true, maxRetries: 3 });
    }
  }
  assert(existsSync(join(dir, '.git')), 'Missing plugin checkout');
  assert.equal(git(dir, 'rev-parse', 'HEAD'), pin.commit);
  assert.equal(git(dir, 'status', '--porcelain', '--untracked-files=all'), '', 'Modified plugin checkout');
  assert.equal(json(join(dir, 'sdk.lock.json')).commit, pin.sdkCommit);
  // A shallow SumaFile checkout may lack the pinned SDK. In that case let the
  // producer fetch its exact SDK commit from its own configured repository.
  const sdkSource = git(root, 'rev-parse', '--disambiguate=' + pin.sdkCommit);
  // Cargo searches parent folders for .cargo/config.toml. This checkout sits
  // below the host, whose target-dir otherwise mixes the two sets of backends.
  execFileSync(process.execPath, [join(dir, 'scripts/build.mjs'), '--configuration', configuration,
    '--output', destination, ...(sdkSource === pin.sdkCommit ? ['--sdk-source', root] : [])], {
    cwd: dir, stdio: 'inherit', env: { ...process.env, CARGO_TARGET_DIR: join(dir, 'target') },
  });
  // Only label the baseline with the pinned SDK if the contract sources match.
  // Comparing Git blobs also works when the host checkout is shallow.
  const paths = ['src-winui/SimpleFile.PluginSdk', 'ipc/schema/plugin', 'crates/simplefile-ipc',
    'crates/sumafile-plugin', 'crates/sumafile-transfer'];
  const sdk = join(dir, '.sdk', 'SumaFile');
  assert.equal(git(root, 'status', '--porcelain', '--', ...paths), '', 'Uncommitted host SDK changes');
  assert.equal(git(root, 'ls-files', '-s', '--', ...paths), git(sdk, 'ls-files', '-s', '--', ...paths),
    'Host SDK inputs differ from the pinned SDK. Review sdk.lock.json before comparing.');
}

function compare() {
  const { values: options } = parseArgs({ options: {
    configuration: { type: 'string', default: 'Debug' }, source: { type: 'string' }, portable: { type: 'string' },
    'import-debug': { type: 'string' }, destination: { type: 'string' },
  } });
  const config = options.configuration;
  assert(['Debug', 'Release'].includes(config), 'Use Debug or Release');
  if (options.portable) assert.equal(config, 'Release', '--portable requires Release');
  assert.match(pin.commit, /^[a-f0-9]{40}$/);
  assert.match(pin.sdkCommit, /^[a-f0-9]{40}$/);
  const parent = join(root, 'target', 'plugin-comparison');
  if (options['import-debug'] || options.destination) {
    assert.equal(config, 'Debug');
    assert(options.destination && !existsSync(options.destination), 'Expected a fresh Debug app directory');
    const work = realpathSync(options['import-debug']);
    assert.equal(realpathSync(join(work, '..')), realpathSync(parent), 'Use a local comparison run');
    const report = json(join(work, 'comparison.json'));
    const candidate = join(work, 'candidate', 'set');
    checkPin(verifySet(candidate, 'Debug', report.after));
    importSet(candidate, options.destination, 'Debug', report.after);
    return;
  }
  mkdirSync(parent, { recursive: true });
  const work = mkdtempSync(join(parent, config + '-'));
  console.log('Comparison directory', work);
  const baseline = join(work, 'baseline');
  const candidate = join(work, 'candidate');
  const next = join(candidate, 'set');
  const revision = git(root, 'rev-parse', 'HEAD');
  // Finish the isolated build first, then snapshot all host outputs together.
  // The existing staging check rejects a concurrent host rebuild during export.
  buildCandidate(config, options.source, candidate);
  for (const [folder, name] of [
    ['text-inspector', 'TextInspector'], ['file-mix', 'FileMix'], ['intelligent-auto-tagger', 'IntelligentAutoTagger'],
  ]) {
    run('dotnet', 'build', join('plugins', folder, 'ui', 'SumaFile.' + name),
      '-c', config, '-p:RestoreLockedMode=true');
  }
  ps('scripts/build-plugins.ps1', '-Configuration', config, '-Destination', join(work, 'original', 'plugins'));
  const before = exportSet(root, baseline, config, revision, pin.sdkCommit);
  const after = readFileSync(join(candidate, 'set.sha256'), 'utf8').trim();
  checkPin(verifySet(next, config, after));
  const report = compareSets(baseline, next, config, before, after);
  if (options.portable) report.portableDifferences = comparePortable(resolve(options.portable), next, after);
  importSet(baseline, join(work, 'roundtrip'), config, before);
  importSet(next, join(work, 'staged'), config, after);
  ps('scripts/test-plugin-comparison.ps1', '-Root', work, '-Configuration', config);
  writeFileSync(join(work, 'comparison.json'), JSON.stringify({ ...report, before, after }, null, 2) + '\n');
  console.log('Matched manifest bytes, file lists and installer selections for all six plugins.');
  console.log(report.differences.length, 'source build differences to review in', join(work, 'comparison.json'));
  if (report.portableDifferences) console.log(report.portableDifferences.length, 'portable payload differences to review.');
}

if (import.meta.main) compare();
