// The driver is a libtest executable. No test protocol ships in the app.
import { spawn, execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createInterface } from 'node:readline';
import { existsSync, mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import assert from 'node:assert/strict';

export const root = resolve(import.meta.dirname, '../..');
export const windows = process.platform === 'win32';

// Cargo can reuse a newer executable from another checkout with the same
// package names. Keep incremental builds within a checkout, even when a
// machine-wide target directory is configured.
export function validationTarget(cwd, configured = process.env.CARGO_TARGET_DIR || process.env.CARGO_BUILD_TARGET_DIR) {
  const target = resolve(cwd, configured || 'target');
  if (target === resolve(cwd, 'target')) return target;
  const key = createHash('sha256').update(resolve(cwd)).digest('hex').slice(0, 16);
  return join(target, 'build-' + key);
}

export function buildEngine(cwd = root, release = false, target = validationTarget(cwd)) {
  const messages = execFileSync(
    'cargo',
    [
      'test',
      '--locked',
      '-p',
      'simplefile-service',
      '--lib',
      ...(release ? ['--release'] : []),
      '--target-dir', target,
      '--no-run',
      '--message-format=json-render-diagnostics',
    ],
    {
      cwd, env: { ...process.env, CARGO_BUILD_BUILD_DIR: undefined },
      encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'], timeout: 50 * 60_000, maxBuffer: 64 << 20,
    },
  );
  const artifact = messages
    .trim()
    .split(/\r?\n/)
    .map(x => JSON.parse(x))
    .find(m => m.target?.name === 'simplefile_service' && m.profile?.test && m.executable);
  assert(artifact && existsSync(artifact.executable), 'cargo returned no service test executable');
  return artifact.executable;
}

// Never remove a supplied root. Only the fresh, private child returned here is owned.
export function sandbox(parent = tmpdir()) {
  const dir = mkdtempSync(join(resolve(parent), 'sf-validation-'));
  writeFileSync(join(dir, '.fixture'), 'SumaFile transfer validation\n', { flag: 'wx' });
  return dir;
}

export function dispose(dir) {
  rmSync(dir, { recursive: true, force: true, maxRetries: 6, retryDelay: 200 });
}

export function reset(dir) {
  for (const name of ['in', 'out']) {
    dispose(join(dir, name));
    mkdirSync(join(dir, name));
  }
}

export function engine(exe, dir, timeout = 120_000) {
  const child = spawn(
    exe,
    ['--exact', 'progress::validation::engine', '--ignored', '--nocapture', '--test-threads=1'],
    {
      cwd: dir,
      env: {
        ...process.env,
        SUMAFILE_TEST_ROOT: undefined,
        SUMAFILE_TEST_FILESYSTEM: undefined,
        SUMAFILE_SMB_SHARE: undefined,
        SIMPLEFILE_APP_DATA_DIR: dir,
        SIMPLEFILE_METADATA_DB: join(dir, 'settings.db'),
        SUMAFILE_VALIDATION_ROOT: dir,
      },
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: true,
    },
  );
  let pending,
    closed,
    diagnostic = '';
  const exited = new Promise(resolve => {
    const done = reason => {
      closed = reason;
      pending?.reject(new Error(reason + '\n' + diagnostic));
      resolve(reason);
    };
    child.once('error', e => done(e.message));
    child.once('close', (code, signal) => done('engine exited ' + (signal ?? code)));
  });
  child.stdin.on('error', e => pending?.reject(e));
  child.stderr.on('data', data => {
    diagnostic = (diagnostic + data).slice(-4096);
  });
  createInterface({ input: child.stdout }).on('line', line => {
    if (line.startsWith('SF_VALIDATION ') && pending) {
      try {
        pending.resolve(JSON.parse(line.slice('SF_VALIDATION '.length)));
      } catch (error) {
        pending.reject(error);
      }
    } else diagnostic = (diagnostic + '\n' + line).slice(-4096);
  });
  return {
    pid: child.pid,
    async transfer({
      sources = ['in/tree'],
      destination = 'out',
      operation = 'copy',
      conflict = 'error',
      policy = {},
      fault,
    }) {
      assert(!pending, 'one request per engine at a time');
      if (closed) throw new Error(closed + '\n' + diagnostic);
      let timer;
      const request = {
        sources,
        destination,
        operation,
        conflict,
        fault,
        policy: { policyVersion: 3, recycleReplaced: false, ...policy },
      };
      try {
        return await new Promise((resolve, reject) => {
          pending = { resolve, reject };
          timer = setTimeout(() => {
            child.kill();
            reject(new Error('transfer deadline exceeded'));
          }, timeout);
          child.stdin.write(JSON.stringify(request) + '\n');
        });
      } finally {
        clearTimeout(timer);
        pending = undefined;
      }
    },
    async close() {
      child.stdin.end();
      const timer = setTimeout(() => child.kill(), 10_000);
      try {
        const status = await exited;
        assert.equal(status, 'engine exited 0', status + '\n' + diagnostic);
        assert.match(diagnostic, /1 passed; 0 failed/, 'driver test missing or skipped');
      } finally {
        clearTimeout(timer);
      }
    },
  };
}

export function success(reply, count) {
  assert.equal(reply.error, null, reply.error ?? undefined);
  assert.equal(reply.status, 'completed');
  if (count !== undefined) assert.equal(reply.committed, count);
  return reply;
}
