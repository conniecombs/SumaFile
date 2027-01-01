import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs, {
  appendFileSync, cpSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync,
} from 'node:fs';
import { syncBuiltinESMExports } from 'node:module';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test, { after, before } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  archiveEntries, comparePortable, compareSets, exportSet, importSet, inventoryPayload, verifyPayload, verifySet,
} from '../lib/plugin-set.mjs';
import { archiveUrl, metadataHash } from '../lib/plugin-archives.mjs';
import { validateOptions } from '../prepare-plugins.mjs';
import { buildEnvironment, checkPin, pin as pluginPin, pluginSourceDirectory, root as hostRoot } from '../lib/plugin-inputs.mjs';

const cli = fileURLToPath(new URL('../lib/plugin-set.mjs', import.meta.url));
const root = mkdtempSync(join(tmpdir(), "SumaFile's plugin set "));
test('Actions keeps pinned checkouts outside the Rust cache and requires an absolute runner directory', () => {
  const revision = pluginPin.commit.slice(0, 12);
  const env = { GITHUB_ACTIONS: 'true' };
  assert.equal(pluginSourceDirectory({}), join(hostRoot, 'target', 'plugin-source', revision));
  assert.equal(pluginSourceDirectory({ ...env, RUNNER_TEMP: root }), join(root, 'sumafile-plugin-source', revision));
  assert.throws(() => pluginSourceDirectory(env), /absolute Actions runner/u);
  assert.throws(() => pluginSourceDirectory({ ...env, RUNNER_TEMP: 'relative' }), /absolute Actions runner/u);
});

const fixture = join(root, 'build');
const original = join(root, 'original');
const sourceCommit = 'a'.repeat(40);
const sdkCommit = 'b'.repeat(40);
const git = 'plugins/com.sumafile.git';
const gitUi = 'plugins/git/ui/SumaFile.Git/bin/Debug/net10.0-windows10.0.19041.0';
const pkg = 'marketplace/SumaFile.FileMix.sfplugin';
const tagger = 'marketplace/SumaFile.IntelligentAutoTagger.sfplugin';
const sha256 = path => createHash('sha256').update(readFileSync(path)).digest('hex');
const data = path => JSON.parse(readFileSync(path, 'utf8'));
let pin;
after(() => rmSync(root, { recursive: true, force: true }));

function write(folder, file, bytes = file) {
  const path = join(folder, file);
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, bytes);
}

// Build real ZIPs, including the complete manifests. No build output or
// project checkout is needed by the import path or by these tests.
function zipPackages(source) {
  execFileSync('pwsh', [
    '-NoProfile', '-NonInteractive', '-Command', String.raw`
      $ErrorActionPreference = 'Stop'
      Add-Type -AssemblyName System.IO.Compression.FileSystem
      foreach ($ui in @('SumaFile.TextInspector', 'SumaFile.FileMix', 'SumaFile.IntelligentAutoTagger')) {
        $file = [IO.Path]::Combine($env:SF_BUILD, 'target/marketplace/Debug', "$ui.sfplugin")
        [IO.File]::Delete($file)
        [IO.Compression.ZipFile]::CreateFromDirectory([IO.Path]::Combine($env:SF_BUILD, $ui), $file)
      }`,
  ], { env: { ...process.env, SF_BUILD: source } });
}

before(() => {
  for (const [folder, assembly] of [
    ['sevenzip'], ['remote', 'SumaFile.Remote'], ['git', 'SumaFile.Git'],
    ['text-inspector', 'SumaFile.TextInspector'], ['file-mix', 'SumaFile.FileMix'],
    ['intelligent-auto-tagger', 'SumaFile.IntelligentAutoTagger'],
  ]) {
    const optional = folder.includes('-');
    const backend = `sumafile-${folder}-backend.exe`;
    const manifest = JSON.stringify({
      id: 'com.sumafile.' + folder.replaceAll('-', ''), version: '1.0.0', sdkVersion: '1.2.0',
      ui: assembly && { assembly: assembly + '.dll' },
      backend: optional ? undefined : { executable: backend },
    });
    write(fixture, `plugins/${folder}/plugin.json`, manifest);
    if (optional) {
      write(fixture, `${assembly}/plugin.json`, manifest);
      write(fixture, `${assembly}/${assembly}.dll`);
      write(fixture, `${assembly}/${assembly}.deps.json`, '{}');
    } else {
      write(fixture, `target/debug/${backend}`);
      if (assembly) {
        const bin = `plugins/${folder}/ui/${assembly}/bin/Debug/net10.0-windows10.0.19041.0`;
        for (const suffix of ['.dll', '.Model.dll', '.deps.json', '.pdb']) {
          write(fixture, `${bin}/${assembly}${suffix}`);
        }
      }
    }
  }
  for (const file of ['7za.exe', '7za.dll', '7zxa.dll', 'License.txt', 'SUMAFILE_BUNDLE.md']) {
    write(fixture, `third_party/7zip/win-x64/${file}`);
  }
  mkdirSync(join(fixture, 'target/marketplace/Debug'), { recursive: true });
  zipPackages(fixture);
  pin = execFileSync(process.execPath, [cli, 'export', fixture, original, 'Debug', sourceCommit, sdkCommit],
    { encoding: 'utf8' }).trim();
});

function clone(from = original) {
  const dir = mkdtempSync(join(root, 'copy-'));
  cpSync(from, dir, { recursive: true });
  return dir;
}

function syntheticArchive(host, configuration) {
  const source = join(host, configuration);
  const index = { ...data(join(original, 'set.json')), configuration };
  cpSync(original, join(source, 'set'), { recursive: true });
  write(source, 'set/set.json', JSON.stringify(index));
  write(source, 'set.sha256', sha256(join(source, 'set/set.json')));
  write(source, 'LICENSE.txt');
  write(source, 'THIRD-PARTY-NOTICES.txt');
  const inventory = {
    schema: 1, packages: ['fixture'], noticesSha256: sha256(join(source, 'THIRD-PARTY-NOTICES.txt')),
  };
  write(source, 'THIRD-PARTY.json', JSON.stringify(inventory));
  const entries = archiveEntries(configuration);
  for (const path of entries) if (path.startsWith('test-tools/')) write(source, path);
  const url = archiveUrl('1.0.0', configuration);
  const archive = join(host, 'archives', url.split('/').at(-1));
  mkdirSync(dirname(archive), { recursive: true });
  // Give each nested ZIP entry its canonical slash-separated name on every platform.
  execFileSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($env:SF_ZIP, 'Create')
    try {
      foreach ($name in ($env:SF_ENTRIES | ConvertFrom-Json)) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $PWD $name), $name)
      }
    } finally { $zip.Dispose() }`],
  { cwd: source, env: { ...buildEnvironment(), SF_ZIP: archive, SF_ENTRIES: JSON.stringify(entries) } });
  const entry = { url, sha256: sha256(archive), metadataSha256: metadataHash({ index, inventory }) };
  const lock = join(host, 'plugins.lock.json');
  const archives = fs.existsSync(lock) ? data(lock).archives : { version: '1.0.0' };
  write(host, 'plugins.lock.json', JSON.stringify({
    repository: 'https://github.com/conniecombs/sumafile-plugins.git', commit: sourceCommit, sdkCommit,
    versions: Object.fromEntries(index.plugins.map(p => [p.id, p.version])),
    archives: { ...archives, [configuration]: entry },
  }));
  return { archive, entry, index };
}

function offlineHost() {
  const host = mkdtempSync(join(root, 'host-'));
  for (const file of ['prepare-plugins.mjs', 'check-plugin-archives.mjs', 'expand-plugin-archive.ps1',
    'lib/plugin-archives.mjs', 'lib/plugin-inputs.mjs', 'lib/plugin-set.mjs']) {
    write(host, 'scripts/' + file, readFileSync(join(dirname(cli), '..', file)));
  }
  write(host, 'offline.mjs', 'globalThis.fetch = () => { throw Error("Unexpected network request") };');
  const options = {
    cwd: host, encoding: 'utf8', stdio: 'pipe', windowsHide: true,
    env: { ...buildEnvironment(), GIT_ALLOW_PROTOCOL: 'file', GIT_NO_LAZY_FETCH: '1' },
  };
  const prepare = (configuration, ...args) => execFileSync(process.execPath, [
    '--import', './offline.mjs', 'scripts/prepare-plugins.mjs', '--configuration', configuration,
    '--archive-dir', 'archives', '--stage-root', 'stages', ...args,
  ], options);
  const check = (...args) => spawnSync(process.execPath, [
    '--import', './offline.mjs', 'scripts/check-plugin-archives.mjs', '--archive-dir', 'archives', ...args,
  ], options);
  return { host, prepare, check };
}

test('offline qualification checks both pins and the shipped payload without trusting or changing either stage',
  { skip: process.platform !== 'win32' }, () => {
    const { host, prepare, check } = offlineHost();
    const debug = syntheticArchive(host, 'Debug');
    const release = syntheticArchive(host, 'Release');
    function report(status, ...args) {
      const result = check(...args);
      assert.equal(result.status, status === 'PASS' ? 0 : 1, result.stderr + result.stdout);
      const evidence = JSON.parse(result.stdout);
      assert.equal(evidence.status, status);
      assert.deepEqual(evidence.results.map(row => row.configuration), ['Debug', 'Release']);
      return evidence.results;
    }
    const zipOnly = report('PASS', '--archives-only');
    assert.deepEqual(zipOnly.map(row => row.archiveSha256), [debug.entry.sha256, release.entry.sha256]);
    assert(zipOnly.every(row => !row.stageVerified && !row.payloadVerified));
    assert(!fs.existsSync(join(host, 'target')));
    for (const args of [['--archives-only', '--payload', 'out'], ['--archives-only', '--stage-root', 'stages'],
      ['--configuration', 'Debug'], ['--source', '.'], ['--payload', ' ']]) {
      assert.equal(check(...args).status, 1);
    }

    const args = ['--stage-root', 'stages', '--payload', 'out'];
    prepare('Release');
    const stage = join(host, 'stages', 'Release');
    for (const folder of ['plugins', 'marketplace']) cpSync(join(stage, folder), join(host, 'out', folder), { recursive: true });
    assert.deepEqual(report('BLOCKED', ...args).map(row => row.status), ['BLOCKED', 'PASS']);
    prepare('Debug');
    const results = report('PASS', ...args);
    assert(results.every(row => row.plugins === 6 && row.stageVerified));
    assert.deepEqual(results.map(row => row.payloadVerified), [false, true]);

    const tool = join(host, 'stages/Debug/test-tools/template/Example.Plugin.dll');
    writeFileSync(tool, 'tampered');
    const backend = join(host, 'out', git, 'sumafile-git-backend.exe');
    appendFileSync(backend, 'drift');
    const [badTool, badPayload] = report('FAIL', ...args);
    assert.match(badTool.reason, /Unexpected staged file/u);
    assert.match(badPayload.reason, /Published plugin files differ/u);
    assert.equal(readFileSync(tool, 'utf8'), 'tampered');
    assert.notEqual(sha256(backend), sha256(join(stage, git, 'sumafile-git-backend.exe')));

    rmSync(debug.archive);
    const missingStage = report('FAIL', '--stage-root', 'absent', '--payload', 'out');
    assert.match(missingStage[1].reason, /Published plugin files differ/u);
    appendFileSync(release.archive, 'drift');
    assert.deepEqual(report('FAIL', ...args).map(row => row.status), ['BLOCKED', 'FAIL']);
    rmSync(release.archive);
    assert.deepEqual(report('BLOCKED', ...args).map(row => row.status), ['BLOCKED', 'BLOCKED']);
    assert(!fs.existsSync(join(host, 'target')));
  });

for (const configuration of ['Debug', 'Release']) {
  test('offline CLI imports and verifies an isolated ' + configuration + ' archive without repairing drift',
    { skip: process.platform !== 'win32' }, () => {
      const { host, prepare } = offlineHost();
      const { archive, entry, index } = syntheticArchive(host, configuration);
      const stage = join(host, 'stages', configuration);
      const run = (...args) => prepare(configuration, ...args);
      assert.match(run('--offline'), /Verified 6 plugins/u);
      const receipt = join(stage, 'receipt.json');
      assert.deepEqual(data(receipt).index, index);
      assert.equal(data(receipt).archiveSha256, entry.sha256);
      verifyPayload(stage, configuration, index);
      const snapshot = () => readdirSync(stage, { recursive: true }).sort().map(path => {
        const file = join(stage, path);
        const stat = fs.statSync(file, { bigint: true });
        return [path, stat.ino, stat.mtimeNs, stat.isFile() && sha256(file)];
      });
      const imported = snapshot();
      assert.match(run('--verify-stage'), /Verified 6 plugins/u);
      assert.deepEqual(snapshot(), imported);
      const victim = configuration === 'Debug' ? 'test-tools/template/Example.Plugin.dll' : 'receipt.json';
      write(stage, victim, 'tampered');
      const changed = snapshot();
      assert.throws(() => run('--verify-stage'), /Unexpected staged file/u);
      assert.deepEqual(snapshot(), changed);
      appendFileSync(archive, 'tampered');
      assert.throws(() => run('--offline'), /Offline plugin SHA-256 mismatch/u);
      rmSync(archive);
      assert.throws(() => run('--verify-stage'), /Missing pinned/u);
      assert.throws(() => run('--offline'), /Missing pinned/u);
      assert.deepEqual(snapshot(), changed);
      assert(!fs.existsSync(join(host, 'target')));
    });
}

test('the app pin independently constrains source, SDK, plugin IDs and versions', () => {
  const index = data(join(original, 'set.json'));
  const versions = Object.fromEntries(index.plugins.map(p => [p.id, p.version]));
  const expected = { commit: sourceCommit, sdkCommit, versions };
  checkPin(index, expected);
  assert.throws(() => checkPin({ ...index, sourceCommit: sdkCommit }, expected), /plugin revision/);
  assert.throws(() => checkPin({ ...index, sdkCommit: sourceCommit }, expected), /host SDK/);
  assert.throws(() => checkPin({ ...index, plugins: index.plugins.slice(1) }, expected), /versions/);
  const changed = structuredClone(index);
  changed.plugins[0].version = '1.0.1';
  assert.throws(() => checkPin(changed, expected), /versions/);
});

test('export and independently import all six with a host-owned bundled list and unopened packages', () => {
  assert.equal(pin, sha256(join(original, 'set.json')));
  assert.equal(pin, exportSet(fixture, join(root, 'repeat'), 'Debug', sourceCommit, sdkCommit));
  const stage = join(root, 'stage');
  const index = importSet(original, stage, 'Debug', pin);
  assert.equal(index.sourceCommit, sourceCommit);
  assert.equal(index.sdkCommit, sdkCommit);
  assert.equal(index.plugins.length, 6);
  assert.equal(Object.keys(index.files).length, 20);
  for (const [path, hash] of Object.entries(index.files)) {
    assert.equal(sha256(join(stage, path)), hash);
    assert(!path.endsWith('.pdb'));
  }
  assert.deepEqual(readdirSync(stage).sort(), ['marketplace', 'plugins']);
  assert.deepEqual(data(join(stage, 'plugins/bundled.json')), {
    plugins: ['sevenzip', 'remote', 'git'].map(folder => {
      const id = 'com.sumafile.' + folder;
      return { id, manifestSha256: sha256(join(stage, 'plugins', id, 'plugin.json')) };
    }),
  });
  assert.equal(sha256(join(stage, tagger)), sha256(join(fixture, 'target/marketplace/Debug/SumaFile.IntelligentAutoTagger.sfplugin')));
  assert.equal(sha256(join(stage, pkg)), sha256(join(fixture, 'target/marketplace/Debug/SumaFile.FileMix.sfplugin')));
});

test('compatibility inventory checks versions and approvals without claiming archive provenance', () => {
  const stage = join(root, 'inventory');
  const { plugins, files } = importSet(original, stage, 'Debug', pin);
  const versions = Object.fromEntries(plugins.map(p => [p.id, p.version]));
  assert.deepEqual(inventoryPayload(stage, versions), { archiveVerified: false, plugins, files });
  assert.deepEqual(readdirSync(stage).sort(), ['marketplace', 'plugins']);
  assert.throws(() => inventoryPayload(stage, { ...versions, [plugins[0].id]: '9.0.0' }), /versions differ/);
  write(stage, 'plugins/bundled.json', '{"plugins":[]}');
  assert.throws(() => inventoryPayload(stage, versions), /Unexpected portable approvals/);
});

test('changed DLL, changed marketplace package, missing file, extra paths and wrong pin or configuration leave prior staging intact', () => {
  const stage = join(root, 'keep');
  importSet(original, stage, 'Debug', pin);
  for (const file of [git + '/SumaFile.Git.dll', pkg, tagger]) {
    const changed = clone();
    appendFileSync(join(changed, file), 'changed');
    assert.throws(() => importSet(changed, stage, 'Debug', pin), /SHA-256 mismatch/);
    assert.equal(sha256(join(stage, file)), sha256(join(original, file)));
  }
  const missing = clone();
  rmSync(join(missing, git, 'SumaFile.Git.Model.dll'));
  assert.throws(() => importSet(missing, stage, 'Debug', pin), /missing files/);
  const extra = clone();
  write(extra, 'plugins/bundled.json', '{}');
  assert.throws(() => importSet(extra, stage, 'Debug', pin), /Unexpected/);
  assert.throws(() => importSet(original, stage, 'Release', pin), /configuration/);
  assert.throws(() => importSet(original, stage, 'Debug', '0'.repeat(64)), /SHA-256 mismatch for set.json/);
  assert.equal(sha256(join(stage, git, 'SumaFile.Git.Model.dll')), sha256(join(original, git, 'SumaFile.Git.Model.dll')));
});

test('index metadata, SDK compatibility and IDs are independently checked even if the supplied digest matches', () => {
  const repro = clone();
  const index = join(repro, 'set.json');
  const forged = data(index);
  forged.files['../outside'] = '0'.repeat(64);
  writeFileSync(index, JSON.stringify(forged));
  assert.throws(() => verifySet(repro, 'Debug', sha256(index)), /metadata/);
  const source = clone(fixture);
  const path = join(source, 'plugins/git/plugin.json');
  const manifest = data(path);
  for (const [key, value, message] of [
    ['version', '1', /Invalid version/], ['sdkVersion', '1.3.0', /Incompatible SDK/],
    ['id', 'com.sumafile.remote', /Unexpected plugin ID/],
  ]) {
    writeFileSync(path, JSON.stringify({ ...manifest, [key]: value }));
    assert.throws(() => exportSet(source, repro, 'Debug', sourceCommit, sdkCommit), message);
  }
});

test('extra ZIP entries and stale marketplace manifests abort publication of the set', () => {
  const source = clone(fixture);
  const dest = clone();
  appendFileSync(join(source, 'plugins/file-mix/plugin.json'), ' ');
  assert.throws(() => exportSet(source, dest, 'Debug', sourceCommit, sdkCommit), /Stale marketplace/);
  write(source, 'SumaFile.FileMix/SimpleFile.PluginSdk.dll');
  zipPackages(source);
  assert.throws(() => exportSet(source, dest, 'Debug', sourceCommit, sdkCommit), /Unexpected entries/);
  assert.equal(sha256(join(dest, 'set.json')), pin);
});

test('a portable comparison checks actual publish bytes and the host approval list', () => {
  const release = clone();
  const payload = join(root, 'portable');
  const metadata = data(join(release, 'set.json'));
  metadata.configuration = 'Release';
  write(release, 'set.json', JSON.stringify(metadata));
  const hash = sha256(join(release, 'set.json'));
  importSet(release, payload, 'Release', hash);
  const compare = () => comparePortable(payload, release, hash);
  assert.deepEqual(compare(), []);
  const dependency = git + '/SumaFile.Git.deps.json';
  appendFileSync(join(payload, dependency), ' ');
  assert.deepEqual(compare().map(d => d.file), [dependency]);
  write(payload, 'plugins/bundled.json', '{"plugins":[]}');
  assert.throws(compare, /portable approvals/);
});

test('refuses overlapping output and unrelated destination content', () => {
  const outside = join(root, 'unrelated');
  write(outside, 'user.txt', 'keep');
  assert.throws(() => importSet(original, outside, 'Debug', pin), /Unexpected or missing/);
  assert.throws(() => importSet(original, join(original, 'output'), 'Debug', pin), /overlap/);
  assert.deepEqual(readdirSync(outside), ['user.txt']);
});

test('refuses links in the plugin set and through ancestors of the target', () => {
  const outside = join(root, 'external');
  write(outside, 'user.txt', 'keep');
  const link = join(root, 'junction');
  symlinkSync(outside, link, 'junction');
  assert.throws(() => importSet(original, join(link, 'output'), 'Debug', pin), /Unsafe output/);
  const copy = clone();
  symlinkSync(outside, join(copy, 'plugins', 'link'), 'junction');
  assert.throws(() => verifySet(copy, 'Debug', pin), /Link or special file/);
  assert.deepEqual(readdirSync(outside), ['user.txt']);
});

test('a failed publication restores the previous tree and leaves no partial output', t => {
  const stage = join(root, 'restore');
  importSet(original, stage, 'Debug', pin);
  const before = readdirSync(root);
  const rename = fs.renameSync;
  const mock = t.mock.method(fs, 'renameSync', (from, to) => {
    if (to === stage && from.endsWith('new')) throw Error('Simulated rename failure');
    return rename(from, to);
  });
  syncBuiltinESMExports();
  try {
    assert.throws(() => importSet(original, stage, 'Debug', pin), /Simulated rename failure/);
    assert.equal(mock.mock.callCount(), 3);
  } finally {
    mock.mock.restore();
    syncBuiltinESMExports();
  }
  assert.deepEqual(readdirSync(root), before);
  assert.equal(sha256(join(stage, tagger)), sha256(join(fixture, 'target/marketplace/Debug/SumaFile.IntelligentAutoTagger.sfplugin')));
  assert.equal(sha256(join(stage, pkg)), sha256(join(original, pkg)));
});

test('comparison reports recompiled binary changes but fails on altered manifests or bundled tools', () => {
  const source = clone(fixture);
  const second = join(root, 'second');
  appendFileSync(join(source, gitUi, 'SumaFile.Git.dll'), 'rebuilt');
  const compare = () => {
    const sha = exportSet(source, second, 'Debug', 'c'.repeat(40), sdkCommit);
    return compareSets(original, second, 'Debug', pin, sha);
  };
  assert.deepEqual(compare().differences.map(d => d.file), [git + '/SumaFile.Git.dll']);
  appendFileSync(join(source, 'third_party/7zip/win-x64/7za.exe'), 'changed');
  assert.throws(compare, /Different 7-Zip payload/);
  appendFileSync(join(source, 'plugins/git/plugin.json'), ' ');
  assert.throws(compare, /Different manifest/);
});

test('only local Debug can seed a source mirror and the producer does not inherit signing credentials', () => {
  for (const key of ['source', 'sdk-source']) {
    const options = { [key]: '../checkout', configuration: 'Debug' };
    validateOptions(options, {});
    for (const env of [{ CI: 'true' }, { GITHUB_ACTIONS: 'true' }]) {
      assert.throws(() => validateOptions(options, env), /only allowed/);
    }
    assert.throws(() => validateOptions({ ...options, configuration: 'Release' }, {}), /only allowed/);
  }
  assert.throws(() => validateOptions({ configuration: 'Release' }, { SUMAFILE_PLUGIN_SOURCE: 'unsafe' }), /overrides/);
  assert.deepEqual(buildEnvironment({
    Path: 'tools', SIMPLEFILE_SIGNING_PRIVATE_KEY: 'test', simplefile_signing_private_key_password: 'test',
    GH_TOKEN: 'test', GITHUB_TOKEN: 'test', ACTIONS_ID_TOKEN_REQUEST_TOKEN: 'test', GITHUB_ENV: 'test', GIT_DIR: 'test', GIT_INDEX_FILE: 'test',
  }), { Path: 'tools' });
});

test('final host packaging must preserve every imported byte, every approval and all three marketplace packages', () => {
  const index = data(join(original, 'set.json'));
  const payload = mkdtempSync(join(root, 'published-'));
  importSet(original, payload, 'Debug', pin);
  write(payload, 'SumaFile.exe');
  verifyPayload(payload, 'Debug', index);
  for (const path of [git + '/SumaFile.Git.dll', 'plugins/com.sumafile.sevenzip/7za.dll', 'plugins/bundled.json', tagger]) {
    const copy = clone(payload);
    write(copy, path, 'changed');
    assert.throws(() => verifyPayload(copy, 'Debug', index));
  }
  rmSync(join(payload, tagger));
  assert.throws(() => verifyPayload(payload, 'Debug', index), /missing/);
});

function debugBuild() {
  const dir = clone(fixture);
  const server = 'target/debug/sumafile-remote-test-server.exe';
  write(dir, server);
  for (const file of ['plugin.json', 'Example.Plugin.deps.json', 'Example.Plugin.dll']) {
    write(dir, 'templates/sumafile-plugin/ui/Example.Plugin/bin/Debug/net10.0-windows/' + file);
  }
  return { dir, server };
}

test('a cached Debug stage containing only expected directories accepts a complete import', () => {
  const { dir, server } = debugBuild();
  const stage = join(root, 'cached-debug');
  for (const path of [git, 'plugins/com.sumafile.remote', 'plugins/com.sumafile.sevenzip', 'marketplace']) {
    mkdirSync(join(stage, path), { recursive: true });
  }
  assert.throws(() => verifySet(stage, 'Debug', pin), /Unexpected or missing/);
  mkdirSync(join(stage, 'test-tools/template'), { recursive: true });
  importSet(original, stage, 'Debug', pin, { dir, notices: 'new' });
  const receipt = data(join(stage, 'receipt.json'));
  assert.equal(receipt.notices, 'new');
  assert.equal(readFileSync(join(stage, 'test-tools/sumafile-remote-test-server.exe'), 'utf8'), server);
  verifyPayload(stage, 'Debug', receipt.index);
});

test('an empty directory exception never admits partial files, unexpected folders or junctions', () => {
  const stage = join(root, 'partial');
  const manifest = join(stage, git, 'plugin.json');
  write(stage, git + '/plugin.json', 'keep');
  assert.throws(() => importSet(original, stage, 'Debug', pin), /Unexpected or missing/);
  assert.equal(readFileSync(manifest, 'utf8'), 'keep');

  const unknown = join(root, 'unknown');
  mkdirSync(join(unknown, git, 'personal'), { recursive: true });
  assert.throws(() => importSet(original, unknown, 'Debug', pin), /Unexpected directory/);
  assert.deepEqual(readdirSync(join(unknown, git)), ['personal']);

  const linked = join(root, 'linked');
  const outside = join(root, 'empty-external');
  mkdirSync(outside);
  mkdirSync(linked);
  symlinkSync(outside, join(linked, 'plugins'), 'junction');
  assert.throws(() => importSet(original, linked, 'Debug', pin), /Link or special file/);
  assert.deepEqual(readdirSync(outside), []);
});

test('incomplete Debug tools cannot replace the payload or its receipt', () => {
  const { dir, server } = debugBuild();
  const stage = join(root, 'debug-stage');
  importSet(original, stage, 'Debug', pin, { dir, notices: 'old' });
  rmSync(join(dir, server));
  assert.throws(() => importSet(original, stage, 'Debug', pin, { dir, notices: 'new' }), /ENOENT/);
  assert.equal(data(join(stage, 'receipt.json')).notices, 'old');
  assert.equal(readFileSync(join(stage, 'test-tools/sumafile-remote-test-server.exe'), 'utf8'), server);
  verifyPayload(stage, 'Debug', data(join(stage, 'receipt.json')).index);
});
