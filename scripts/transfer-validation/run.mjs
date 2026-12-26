import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { arch, cpus, platform, release, totalmem } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import assert from 'node:assert/strict';
import { buildEngine, engine, root, sandbox, dispose } from './engine.mjs';
import { matrix, parse, planComparison } from './options.mjs';
import { failed, failure, schema, writeReport } from './report.mjs';
import { integrity, operations, regressions } from './integrity.mjs';
import { faults, concurrency, crash, randomized } from './stress.mjs';
import { policy } from './policy.mjs';
import { benchmark, performanceRegression, resources, endurance } from './performance.mjs';
import { network, ui, ipc, measureWindows } from './platform.mjs';
import { filesystem, rustResults } from './filesystem.mjs';

const checks = {
  integrity,
  operations,
  regressions,
  faults,
  concurrency,
  randomized,
  policy,
  resources,
  crash,
  filesystem,
  network,
  ipc,
  ui,
  benchmark,
  'performance-regression': performanceRegression,
  endurance,
};
const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' }).trim();
const serviceModules = [
  'integrity',
  'operations',
  'regressions',
  'faults',
  'concurrency',
  'randomized',
  'policy',
  'resources',
  'endurance',
];

async function run({ group, options, driver, keep, out: output, workingTree, notice }) {
  const sha = git('rev-parse', 'HEAD');
  if (workingTree) assert.equal(options.baseline, sha, 'HEAD changed while planning the comparison');
  const out = resolve(output ?? join(root, 'test-results', 'transfer-validation', String(Date.now())));
  mkdirSync(dirname(out), { recursive: true });
  mkdirSync(out); // Never mix stale evidence into the current run.
  const report = {
    schema,
    sha,
    group: group ?? 'local',
    options,
    modules: options.modules,
    started: new Date().toISOString(),
    provider:
      process.env.GITHUB_ACTIONS === 'true' ? (process.env.RUNNER_ENVIRONMENT ?? 'github-hosted') : 'local',
    machine: {
      platform: platform(),
      release: release(),
      arch: arch(),
      cpu: cpus()[0]?.model,
      cores: cpus().length,
      ram: totalmem(),
      node: process.version,
      image: process.env.ImageVersion,
    },
    tests: [],
    performance: [],
    resources: [],
    warnings: notice ? [notice] : [],
  };
  const dir = sandbox();
  let active = 'infrastructure',
    log = 0;
  const isolation = {
    SUMAFILE_TEST_ROOT: undefined,
    SUMAFILE_TEST_FILESYSTEM: undefined,
    SUMAFILE_SMB_SHARE: undefined,
    SIMPLEFILE_METADATA_DB: join(dir, 'backend.db'),
    SIMPLEFILE_APP_DATA_DIR: dir,
  };
  function command(file, args, env = {}) {
    try {
      return execFileSync(file, args, {
        cwd: root,
        encoding: 'utf8',
        env: { ...process.env, ...env },
        maxBuffer: 64 << 20,
          // Do not kill only the supervising PowerShell process while a
          // slow USB sweep still owns files and needs its directory pin.
          timeout: options.physical ? 0 : 60 * 60_000,
        windowsHide: true,
        stdio: ['ignore', 'pipe', 'pipe'],
      });
    } catch (error) {
      const path = 'command-' + ++log + '.log';
      const body = (error.stdout ?? '') + '\n' + (error.stderr ?? '');
      writeFileSync(join(out, path), body);
      throw new Error(
        file + ' failed (' + (error.status ?? error.code) + '), see ' + path + '\n' + body.slice(-3500),
      );
    }
  }
  const c = {
    dir,
    out,
    options: { ...options, sha },
    resources: report.resources,
    performance: report.performance,
    command,
    measure: request => measureWindows(c, request),
    powershell: (file, args = [], env = {}) =>
      command('pwsh', ['-NoProfile', '-File', join(import.meta.dirname, file), ...args], env),
    warn(message) {
      report.warnings.push(message);
      console.warn(message);
    },
    async test(name, fn) {
      const start = performance.now();
      const module = active;
      console.log('[' + module + '] ' + name);
      try {
        const details = await fn();
        report.tests.push({ module, name, passed: true, details, ms: performance.now() - start });
      } catch (error) {
        console.error(error.message);
        report.tests.push({ ...failure(module, name, error), ms: performance.now() - start });
        if (keep) throw error;
      }
    },
    service: (name, filters, extra = {}, skip = []) =>
      c.test(name, () => {
        const args = ['--test-threads=1', ...filters, ...skip.flatMap(test => ['--skip', test])];
        return rustResults(command(c.exe, args, { ...isolation, ...extra }), filters);
      }),
    cargo: (name, args) =>
      c.test(name, () => rustResults(command('cargo', ['test', '--locked', ...args], isolation))),
  };
  function record(name, error) {
    console.error(error.message);
    report.tests.push(failure('infrastructure', name, error));
  }
  try {
    const has = id => options.modules.includes(id);
    // External volume fixtures run the workspace test build themselves.
    const ntfs = has('filesystem') && !options.physical && ['ntfs', 'all'].includes(options.filesystem);
    if (serviceModules.some(has) || has('crash') || has('network') || ntfs) {
      c.exe = driver ? resolve(driver) : buildEngine();
      assert(existsSync(c.exe), 'missing test binary');
    }
    if (has('benchmark')) {
      c.candidate = buildEngine(root, true);
      if (has('performance-regression')) {
        const base = git('rev-parse', '--verify', '--end-of-options', options.baseline + '^{commit}');
        if (workingTree) {
          assert(git('status', '--porcelain'), 'no local changes to compare with HEAD');
          report.workingTree = { base, binarySha256: createHash('sha256').update(readFileSync(c.candidate)).digest('hex') };
          report.sha = c.options.sha = sha + '+local.' + report.workingTree.binarySha256.slice(0, 16);
        } else {
          assert.notEqual(base, sha, 'baseline and candidate must be different commits');
        }
        c.options.baselineSha = base;
        // A private archive does not register a checkout or touch the caller's index.
        // Explicitly separate the two targets even when CARGO_TARGET_DIR is global.
        const source = join(dir, 'base');
        const archive = join(dir, 'base.tar');
        mkdirSync(source);
        git('archive', '--format=tar', '--output=' + archive, base);
        command('tar', ['-xf', archive, '-C', source]);
        c.baseline = buildEngine(source, true, join(dir, 'base-target'));
        assert.notEqual(c.baseline, c.candidate, 'use separate Cargo targets for the baseline');
      }
    }
    for (const id of options.modules) {
      active = id;
      const count = report.tests.length;
      try {
        if (serviceModules.includes(id) && !c.client) c.client = engine(c.exe, dir);
        await checks[id](c);
        assert(report.tests.length > count, 'zero validation cases');
      } catch (error) {
        if (report.tests.length === count || report.tests.at(-1).passed) {
          report.tests.push(failure(id, 'module execution', error));
          console.error(error.message);
        }
        if (keep) break;
      }
      // Leave an inspectable checkpoint even if a later module times out.
      writeFileSync(join(out, 'Partial.json'), JSON.stringify(report));
    }
  } catch (error) {
    record('preparation', error);
  } finally {
    try {
      await c.client?.close();
    } catch (error) {
      record('driver exit', error);
    }
    if (keep && failed(report)) console.error('Retained generated fixture', dir);
    else
      try {
        dispose(dir);
      } catch (error) {
        record('fixture cleanup', error);
      }
    for (const id of options.modules)
      if (!report.tests.some(t => t.module === id))
        report.tests.push(failure(id, 'Module did not run', 'See earlier failures'));
    writeReport(out, report);
    rmSync(join(out, 'Partial.json'), { force: true });
    console.log('Validation ' + report.status + ' • ' + report.tests.length + ' cases • ' + out);
    if (failed(report)) process.exitCode = 1;
  }
}

const args = parse(process.argv.slice(2));
const comparison = planComparison(args.options, root, args.workingTree);
if (comparison.notice) console.warn(comparison.notice);
if (args.plan) {
  const jobs = comparison.notice ? matrix(comparison.options) : args.jobs;
  console.log(JSON.stringify({ options: comparison.options, matrix: jobs }, null, 2));
} else await run({ ...args, ...comparison });
