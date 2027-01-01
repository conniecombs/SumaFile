// Read-only consumers (audits, transfer tests and source backups) don't need .NET.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { constants, copyFileSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync } from 'node:fs';
import { dirname, isAbsolute, join, resolve } from 'node:path';

export const root = resolve(import.meta.dirname, '../..');
export const readJson = file => JSON.parse(readFileSync(file, 'utf8'));
export const pin = readJson(join(root, 'plugins.lock.json'));

export function buildEnvironment(env = process.env) {
  const clean = { ...env };
  for (const key of Object.keys(clean)) {
    if (/^(SIMPLEFILE_SIGNING_.*|GH_TOKEN|GITHUB_(TOKEN|ENV|PATH|OUTPUT|STATE|STEP_SUMMARY)|ACTIONS_.*|NODE_AUTH_TOKEN|NPM_TOKEN|GIT_DIR|GIT_WORK_TREE|GIT_INDEX_FILE)$/i.test(key)) {
      delete clean[key];
    }
  }
  return clean;
}

// The pinned Git cancellation fixture runs a batch file. cmd.exe ignores a
// PATH over 8191 characters, and Cargo prepends dependency directories.
// Leave room for Cargo on large developer machines without truncating a
// directory or losing a required tool near the end of the original PATH.
function producerPath(runtime, search) {
  const full = runtime + ';' + search;
  if (full.length <= 8191 - 1024) return full;
  const windows = process.env.SystemRoot;
  const system = join(windows, 'System32');
  const paths = search.split(';').map(p => p.replace(/^"|"$/g, '')).filter(isAbsolute);
  const tools = new Set([runtime, dirname(process.execPath), system, windows, join(system, 'Wbem')]);
  for (const name of ['git.exe', 'dotnet.exe', 'cargo.exe', 'rustc.exe']) {
    const directory = paths.find(folder => existsSync(join(folder, name)));
    assert(directory, 'Missing plugin build tool on PATH: ' + name);
    tools.add(directory);
  }
  return [...tools].join(';');
}

export function sourceBuildEnvironment(work, revision = pin.commit, parent = process.env) {
  const env = buildEnvironment(parent);
  // The reviewed 1.0.0 producer hardcodes the Windows PowerShell filename in
  // both its SDK pack script and a Rust timeout test. Give only that process
  // tree a private copy of pwsh under the requested name. Never edit the pin.
  if (process.platform !== 'win32' || revision !== '4139d34e90d248e91921290ccf0cb70f95452403') return env;
  const runtime = join(work, 'pwsh');
  execFileSync('pwsh', [
    '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
    join(import.meta.dirname, 'copy-powershell-runtime.ps1'), '-Destination', runtime,
  ], { env, stdio: 'inherit' });
  copyFileSync(join(runtime, 'pwsh.exe'), join(runtime, 'powershell.exe'), constants.COPYFILE_EXCL);
  const key = Object.keys(env).find(name => name.toLowerCase() === 'path') ?? 'Path';
  env[key] = producerPath(runtime, env[key] ?? '');
  return env;
}

function git(cwd, ...args) {
  return execFileSync('git', args, { cwd, encoding: 'utf8', env: buildEnvironment() }).trim();
}

function verifyCheckout(dir, commit) {
  assert(lstatSync(dir).isDirectory() && lstatSync(join(dir, '.git')).isDirectory(), 'Expected a private checkout');
  // Never let Git walk up to the host if a nested checkout is incomplete.
  const local = ['--git-dir=.git', '--work-tree=.'];
  assert.equal(git(dir, ...local, 'rev-parse', 'HEAD'), commit, 'Unpinned checkout at ' + dir);
  assert.equal(git(dir, ...local, 'status', '--porcelain', '--untracked-files=all'), '', 'Modified checkout at ' + dir);
}

// A local mirror is only an object store. Never load its scripts, SDK, build output or working files.
function checkout(dir, repository, commit) {
  assert.match(commit, /^[a-f0-9]{40}$/);
  if (!existsSync(dir)) {
    const parent = dirname(dir);
    mkdirSync(parent, { recursive: true });
    const fresh = mkdtempSync(join(parent, 'fetch-'));
    try {
      git(fresh, 'init', '--quiet');
      git(fresh, 'fetch', '--no-tags', '--depth=1', '--', repository, commit);
      git(fresh, 'checkout', '--quiet', '--detach', commit);
      verifyCheckout(fresh, commit);
      renameSync(fresh, dir);
    } finally {
      rmSync(fresh, { force: true, recursive: true, maxRetries: 3 });
    }
  }
  verifyCheckout(dir, commit);
}

// Rust caches can restore the host target tree without complete nested
// Git metadata. Keep the two pinned repositories local to the Actions job.
export function pluginSourceDirectory(env = process.env) {
  const revision = pin.commit.slice(0, 12);
  if (env.GITHUB_ACTIONS !== 'true') return join(root, 'target', 'plugin-source', revision);
  assert(env.RUNNER_TEMP && isAbsolute(env.RUNNER_TEMP), 'Expected an absolute Actions runner temp directory');
  return join(env.RUNNER_TEMP, 'sumafile-plugin-source', revision);
}

export function checkoutPlugins(source, sdkSource) {
  assert.equal(pin.repository, 'https://github.com/conniecombs/sumafile-plugins.git');
  assert.match(pin.commit, /^[a-f0-9]{40}$/);
  assert.match(pin.sdkCommit, /^[a-f0-9]{40}$/);
  const dir = pluginSourceDirectory();
  checkout(dir, source ? resolve(source) : pin.repository, pin.commit);
  const sdk = readJson(join(dir, 'sdk.lock.json'));
  assert.equal(sdk.repository, 'https://github.com/conniecombs/SumaFile.git');
  assert.equal(sdk.commit, pin.sdkCommit, 'Unexpected SDK in plugin repository');
  let host = sdk.repository;
  if (sdkSource) host = resolve(sdkSource);
  else if (existsSync(join(root, '.git')) && git(root, 'rev-parse', '--disambiguate=' + sdk.commit) === sdk.commit) {
    host = root;
  }
  checkout(join(dir, '.sdk', 'SumaFile'), host, sdk.commit);
  return dir;
}

export function checkPin(index, expected = pin) {
  assert.equal(index.sourceCommit, expected.commit, 'Unpinned plugin revision');
  assert.equal(index.sdkCommit, expected.sdkCommit, 'Unpinned host SDK');
  assert.deepEqual(Object.fromEntries(index.plugins.map(p => [p.id, p.version])),
    expected.versions, 'Unexpected plugin versions');
}
