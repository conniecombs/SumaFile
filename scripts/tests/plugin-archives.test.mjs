import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import {
  cpSync, existsSync, linkSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync,
} from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test from 'node:test';
import {
  acquireArchive, archivePin, archiveUrl, compareStage, localDirectory, metadataHash, offlineArchive, verifyMetadata,
} from '../lib/plugin-archives.mjs';
import { buildEnvironment, pin, root, sourceBuildEnvironment } from '../lib/plugin-inputs.mjs';
import { archiveEntries } from '../lib/plugin-set.mjs';
import { validateOptions } from '../prepare-plugins.mjs';

const url = archiveUrl('1.2.3', 'Debug');
const data = Buffer.from('Windows plugin fixture');
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const digest = hash(data);
function workspace(t) {
  const work = mkdtempSync(join(tmpdir(), 'plugin-input-'));
  t.after(() => rmSync(work, { recursive: true, force: true }));
  return { work, cache: join(work, 'cache') };
}

function releaseFixture(t) {
  const { work } = workspace(t);
  for (const path of [
    'package.json', 'plugins.lock.json', 'src-winui/Directory.Build.props',
    'scripts/run-pwsh.cmd', 'scripts/build-winui-release.cmd', 'scripts/build-winui-release.ps1',
    'scripts/check-plugin-archives.mjs', 'scripts/prepare-plugins.mjs', 'scripts/lib/plugin-archives.mjs',
    'scripts/lib/plugin-inputs.mjs', 'scripts/lib/plugin-set.mjs', 'scripts/lib/smoke-common.ps1',
    'scripts/lib/transfer-runtime.ps1',
    'scripts/lib/plugin-staging.ps1', 'scripts/lib/payload-ownership.ps1', 'scripts/lib/wix-msi.ps1',
    'crates/simplefile-core/Cargo.toml', 'crates/simplefile-ipc/Cargo.toml', 'crates/simplefile-service/Cargo.toml',
  ]) cpSync(join(root, path), join(work, path));
  mkdirSync(join(work, 'dist/winui'), { recursive: true });
  writeFileSync(join(work, 'dist/winui/candidate'), 'existing build');
  const env = { ...buildEnvironment(), GIT_ALLOW_PROTOCOL: 'file', CARGO_NET_OFFLINE: 'true' };
  delete env.SUMAFILE_PLUGINS_OFFLINE;
  return { cwd: work, encoding: 'utf8', windowsHide: true, env };
}

function expectBlocked(work, result) {
  assert.ifError(result.error);
  assert.equal(result.status, 1, result.stderr);
  for (const config of ['Debug', 'Release']) assert(result.stdout.includes('Missing pinned ' + config), result.stdout + result.stderr);
  assert.doesNotMatch(result.stdout, /Cleaning|Build simplefile-service/u);
  assert.equal(readFileSync(join(work, 'dist/winui/candidate'), 'utf8'), 'existing build');
  assert(!existsSync(join(work, 'target')));
}

test('offline release preflight blocks missing ZIPs before cleaning, even with -SkipChecks',
  { skip: process.platform !== 'win32' }, t => {
    const options = releaseFixture(t);
    expectBlocked(options.cwd, spawnSync('pwsh', [
      '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
      'scripts/build-winui-release.ps1', '-OfflinePlugins', '-SkipChecks', '-Clean',
    ], options));
  });

test('npm release aliases reach preflight and forward switches with a PATH over 8191 characters',
  { skip: process.platform !== 'win32' }, t => {
    const options = releaseFixture(t);
    const { env, cwd } = options;
    const cli = env.npm_execpath || join(dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js');
    // npm itself starts in PowerShell. Its default Windows script shell loses
    // command lookup with this PATH, even though the child inherits the value.
    for (const key of Object.keys(env)) if (key.toLowerCase() === 'path') delete env[key];
    const system = join(process.env.SystemRoot, 'System32');
    env.Path = [
      dirname(process.execPath), system,
      ...Array(500).fill('C:\\unused-path-entry'),
    ].join(';');
    env.npm_config_script_shell = join(system, 'cmd.exe');
    const run = (...args) => spawnSync(process.execPath, [cli, '--offline', 'run', ...args], options);
    expectBlocked(cwd, run('release:build', '--', '-OfflinePlugins', '-Clean'));
    env.SUMAFILE_PLUGINS_OFFLINE = '1';
    expectBlocked(cwd, run('build:winui:release'));
    const signed = run('build', '--', '-RequireUpdaterSignature');
    assert.equal(signed.status, 1);
    assert.match(signed.stderr, /SIMPLEFILE_SIGNING_PRIVATE_KEY is required/u);
  });

test('the Windows launchers select PowerShell 7 and forward arguments and exit status',
  { skip: process.platform !== 'win32' }, t => {
    const { cwd, env } = releaseFixture(t);
    const cmd = join(process.env.SystemRoot, 'System32', 'cmd.exe');
    const run = entry => spawnSync(cmd, ['/d', '/c', 'scripts\\' + entry + '.cmd', '-Probe', 'forwarded'], {
      cwd, env, windowsHide: true, encoding: 'utf8',
    });
    cpSync(join(root, 'scripts/build-winui-debug.cmd'), join(cwd, 'scripts/build-winui-debug.cmd'));
    for (const entry of ['build-winui-debug', 'build-winui-release']) {
      writeFileSync(join(cwd, 'scripts', entry + '.ps1'),
        'param([string]$Probe)\nWrite-Output "$($PSVersionTable.PSVersion.Major) $Probe"\nexit 23\n');
      const result = run(entry);
      assert.equal(result.status, 23, result.stderr);
      assert.match(result.stdout.trim(), /^7 forwarded$/u);
    }
    // Windows can restore ProgramFiles when it creates cmd.exe. Set the
    // empty search paths inside that process, before invoking the launcher.
    writeFileSync(join(cwd, 'scripts/missing.cmd'), [
      '@echo off', 'set "PATH=%CD%"', 'set "ProgramFiles=%CD%"', 'set "LocalAppData=%CD%"',
      'scripts\\build-winui-debug.cmd %*',
    ].join('\r\n'));
    const unavailable = run('missing');
    assert.equal(unavailable.status, 1);
    assert.match(unavailable.stderr, /PowerShell 7 is required/u);
  });

test('only the old plugin producer gets a private PowerShell 7 host for its hardcoded commands',
  { skip: process.platform !== 'win32' }, t => {
    const { work } = workspace(t);
    const before = buildEnvironment();
    assert.deepEqual(sourceBuildEnvironment(work, '0'.repeat(40)), before);
    assert.deepEqual(readdirSync(work), []);
    // The cancellation fixture uses cmd.exe. Put its producer's tools after
    // the command-shell limit and probe lookup without running the tools.
    const tools = join(work, 'tool paths');
    mkdirSync(tools);
    for (const tool of ['git.exe', 'dotnet.exe', 'cargo.exe', 'rustc.exe']) writeFileSync(join(tools, tool), '');
    const key = Object.keys(before).find(k => k.toLowerCase() === 'path');
    const host = spawnSync('pwsh', ['-NoProfile', '-Command', '$PSHOME'], { encoding: 'utf8' });
    assert.equal(host.status, 0, host.stderr);
    const search = [host.stdout.trim(), ...Array(500).fill('C:\\unused-path-entry'), tools].join(';');
    const env = sourceBuildEnvironment(work, pin.commit, { ...before, [key]: search });
    assert.deepEqual(buildEnvironment(), before);
    assert.ok(env[key].length < 8191);
    assert.ok(env[key].split(';').includes(tools));
    const cmd = spawnSync(process.env.ComSpec, ['/d', '/c', 'where ping.exe'], { env, cwd: work, windowsHide: true });
    assert.equal(cmd.status, 0, cmd.stderr?.toString());
    const runtime = join(work, 'pwsh');
    const name = 'powershell.exe';
    assert.deepEqual(readFileSync(join(runtime, name)), readFileSync(join(runtime, 'pwsh.exe')));
    const child = spawnSync(name, ['-NoProfile', '-NonInteractive', '-Command',
      '$PSHOME; $PSVersionTable.PSVersion.Major'], { env, cwd: work, encoding: 'utf8', windowsHide: true });
    assert.equal(child.status, 0, child.stderr);
    const [home, version] = child.stdout.trim().split(/\r?\n/u);
    assert.equal(realpathSync.native(home), realpathSync.native(runtime));
    assert.equal(version, '7');
  });

test('only canonical, versioned GitHub assets with two complete SHA-256 pins', () => {
  for (const configuration of ['Debug', 'Release']) {
    const lock = structuredClone(pin);
    const entry = archivePin(configuration, lock);
    for (const field of ['url', 'sha256', 'metadataSha256']) {
      const saved = entry[field];
      entry[field] = field === 'url' ? saved.replace('/download/', '/latest/download/') : 'a'.repeat(63);
      assert.throws(() => archivePin(configuration, lock));
      entry[field] = saved;
    }
    assert.equal(archiveEntries(configuration).filter(s => s.startsWith('test-tools/')).length,
      configuration === 'Debug' ? 4 : 0);
  }
  for (const version of ['latest', '../1.0.0', 'v1.0.0', '1.0.0/../', '1.00.0']) {
    assert.throws(() => archiveUrl(version, 'Debug'));
  }
  assert.throws(() => validateOptions({ configuration: 'Release', test: true }, {}), /require Debug/);
});

test('download once, follow the GitHub asset redirect and rehash every offline cache hit', async t => {
  const { work, cache } = workspace(t);
  let requests = 0;
  const location = 'https://release-assets.githubusercontent.com/assets/file';
  const request = async (address, options) => {
    requests++;
    assert.equal(options.headers, undefined);
    if (address === url) return Response.redirect(location, 302);
    assert.equal(address.href, location);
    assert.equal(options.redirect, 'error');
    return new Response(data);
  };
  const first = await acquireArchive(work, url, digest, { request, cache });
  assert.equal(first.file, join(cache, digest + '.zip'));
  assert.deepEqual(readFileSync(first.file), data);
  assert.deepEqual(await acquireArchive(work, url, digest, { request, cache }), first);
  writeFileSync(first.file, 'corrupt');
  await assert.rejects(acquireArchive(work, url, digest, { request, cache }), /Corrupt plugin archive cache/);
  assert.equal(requests, 2);
});

test('failed and substituted downloads never populate the pinned cache', async t => {
  for (const [request, error] of [
    [() => Response.redirect('https://example.com/download', 302), /Unexpected plugin download redirect/],
    [() => new Response('missing', { status: 404 }), /HTTP 404/],
    [() => new Response(data, { headers: { 'content-length': 512 * 1024 ** 2 + 1 } }), /Oversized/],
    [() => new Response('wrong bytes'), /SHA-256 mismatch/],
    [() => { throw new Error('offline'); }, /offline/],
  ]) {
    const { work, cache } = workspace(t);
    await assert.rejects(acquireArchive(work, url, digest, { cache, request }), error);
    assert(!existsSync(join(cache, digest + '.zip')));
  }
});

test('offline modes never combine archive qualification with source fetches or alternate payloads', () => {
  for (const mode of [{ offline: true }, { 'verify-stage': true }, { 'archive-dir': 'archives' }]) {
    const options = { configuration: 'Debug', ...mode, 'stage-root': 'qualification' };
    validateOptions(options, {});
    validateOptions({ ...options, configuration: 'Release' }, {});
    for (const conflict of [{ source: '.' }, { 'sdk-source': '.' }, { 'checkout-only': true },
      { test: true }, { verify: 'payload' }]) {
      assert.throws(() => validateOptions({ ...options, ...conflict }, {}), /Offline plugin qualification/u);
    }
  }
  assert.throws(() => validateOptions({ configuration: 'Debug', 'stage-root': 'elsewhere' }, {}), /requires offline/u);
  for (const name of ['archive-dir', 'stage-root', 'verify']) {
    assert.throws(() => validateOptions({ configuration: 'Release', [name]: ' ' }, {}), /Missing path/u);
  }
});

for (const configuration of ['Debug', 'Release']) {
  test('offline ' + configuration + ' accepts only reviewed bytes without populating a cache', async t => {
    const { cache } = workspace(t);
    const lock = structuredClone(pin);
    const entry = lock.archives[configuration];
    entry.sha256 = digest;
    await assert.rejects(offlineArchive(configuration, cache, lock), /Missing pinned/u);
    assert(!existsSync(cache));
    mkdirSync(cache);
    const named = join(cache, entry.url.split('/').at(-1));
    const hashed = join(cache, digest + '.zip');
    writeFileSync(named, data);
    assert.deepEqual(await offlineArchive(configuration, cache, lock), { file: named, sha256: digest });
    assert(!existsSync(hashed));
    writeFileSync(hashed, data);
    writeFileSync(named, 'corrupted');
    await assert.rejects(offlineArchive(configuration, cache, lock), /SHA-256 mismatch/u);
    rmSync(named);
    assert.deepEqual(await offlineArchive(configuration, cache, lock), { file: hashed, sha256: digest });
    writeFileSync(hashed, 'changed after first read');
    await assert.rejects(offlineArchive(configuration, cache, lock), /SHA-256 mismatch/u);
    assert.deepEqual(readdirSync(cache), [digest + '.zip']);
  });
}

test('verification of a staged tree checks the generated receipt and Debug test tools without repairing them', async t => {
  const { work } = workspace(t);
  const expected = join(work, 'reference');
  const actual = join(work, 'Debug');
  mkdirSync(join(expected, 'test-tools', 'template'), { recursive: true });
  const tool = 'test-tools/template/Example.Plugin.dll';
  writeFileSync(join(expected, tool), 'original');
  writeFileSync(join(expected, 'receipt.json'), 'reviewed');
  cpSync(expected, actual, { recursive: true });
  await compareStage(expected, actual);
  for (const file of [tool, 'receipt.json']) {
    const path = join(actual, file);
    writeFileSync(path, 'tampered');
    await assert.rejects(compareStage(expected, actual), /Staged bytes differ/u);
    assert.equal(readFileSync(path, 'utf8'), 'tampered');
    writeFileSync(path, readFileSync(join(expected, file)));
  }
  mkdirSync(join(actual, 'extra'));
  await assert.rejects(compareStage(expected, actual), /Unexpected or missing stage entries/u);
  rmSync(join(actual, 'extra'), { recursive: true });
  rmSync(join(actual, tool));
  await assert.rejects(compareStage(expected, actual), /Unexpected or missing stage entries/u);
  linkSync(join(expected, tool), join(actual, tool));
  await assert.rejects(compareStage(expected, actual), /Unexpected staged file/u);
});

test('offline paths reject redirected ancestors and a linked stage', async t => {
  const { work } = workspace(t);
  const expected = join(work, 'reference');
  const link = join(work, 'redirect');
  mkdirSync(expected);
  symlinkSync(expected, link, 'junction');
  assert.throws(() => localDirectory(join(link, 'missing')), /Unsafe plugin directory/u);
  await assert.rejects(compareStage(expected, link), /Unsafe plugin stage/u);
  if (process.platform === 'win32') {
    assert.throws(() => localDirectory('\\\\server\\archive'), /local drive path/u);
  }
});

test('release verification binds the receipt to the archive, set and license inventory', () => {
  const lock = structuredClone(pin);
  const record = {
    index: { sourceCommit: lock.commit, sdkCommit: lock.sdkCommit,
      plugins: Object.entries(lock.versions).map(([id, version]) => ({ id, version })), files: { dll: digest } },
    inventory: { schema: 1, packages: ['example'], noticesSha256: hash('license') },
    notices: 'license', archiveSha256: lock.archives.Release.sha256,
  };
  lock.archives.Release.metadataSha256 = metadataHash(record);
  verifyMetadata(record, 'Release', lock);
  for (const change of [
    r => { delete r.archiveSha256; },
    r => { r.archiveSha256 = digest; },
    r => { r.index.sourceCommit = '0'.repeat(40); },
    r => { r.index.files.dll = '0'.repeat(64); },
    r => { r.inventory.packages = ['replacement']; },
    r => { r.notices = 'replacement'; },
  ]) {
    const copy = structuredClone(record);
    change(copy);
    assert.throws(() => verifyMetadata(copy, 'Release', lock));
  }
  assert.throws(() => verifyMetadata(record, 'Debug', lock));
  delete record.archiveSha256;
  verifyMetadata(record, 'Debug', lock);
});
