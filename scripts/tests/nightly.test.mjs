import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import {
  FULLY_TESTED_ON_PUSH, NIGHTLY_TAG, gateState, nightlyDate, nightlyNotes, nightlyVersion, planNightly, publishSteps, publishedNames,
  releaseTitle,
} from '../lib/nightly.mjs';
import { parseVersion } from '../lib/release-version.mjs';
import { parseWorkflow, validateWorkflows } from '../lib/workflow-policy.mjs';

const root = resolve(import.meta.dirname, '../..');
const sha = 'af2dde9c0ffee0123456789abcdef0123456789a';
const older = '70e2b5c8268e2d26525d7a49eb6f97163087c535';
const version = input => nightlyVersion({ date: '20261128', sha, ...input });

test('a nightly is a prerelease of the version the branch is working towards', () => {
  assert.equal(version({ branchVersion: '1.2.0', latestStable: 'v1.1.4' }), '1.2.0-nightly.20261128.gaf2dde9');
  assert.equal(version({ branchVersion: '1.2.0', latestStable: null }), '1.2.0-nightly.20261128.gaf2dde9');
  // A branch that is itself on a prerelease keeps its numbers and takes the nightly suffix.
  assert.equal(version({ branchVersion: '1.3.0-beta.1', latestStable: 'v1.2.0' }), '1.3.0-nightly.20261128.gaf2dde9');
});

// The app offers the stable release to a nightly with the same numbers. Once that release is out, a nightly of the
// same numbers would be offered the release it already contains, so the nightly moves one patch on.
test('a nightly made after a release is newer than that release', () => {
  assert.equal(version({ branchVersion: '0.8.0', latestStable: 'v1.2.0' }), '0.8.0-nightly.20261128.gaf2dde9');
  assert.equal(version({ branchVersion: '0.8.0', latestStable: 'v0.8.0' }), '0.8.1-nightly.20261128.gaf2dde9');
  assert.equal(version({ branchVersion: '1.2.0', latestStable: 'v1.2.0' }), '1.2.1-nightly.20261128.gaf2dde9');
  assert.equal(version({ branchVersion: '1.1.0', latestStable: 'v1.2.3' }), '1.2.4-nightly.20261128.gaf2dde9');
  assert.equal(version({ branchVersion: '1.2.0-rc.1', latestStable: 'v1.2.0' }), '1.2.1-nightly.20261128.gaf2dde9');
});

test('a nightly version is one the release tooling accepts, and is always a prerelease', () => {
  for (const [branchVersion, latestStable] of [['1.2.0', 'v1.1.4'], ['1.2.0', 'v1.2.0'], ['0.9.0', null]]) {
    const parsed = parseVersion(version({ branchVersion, latestStable }));
    assert.equal(parsed.prerelease, true);
    assert.match(parsed.numeric, /^\d+\.\d+\.\d+$/u);
  }
  // A commit whose first seven characters are all digits would be a number with a leading zero.
  assert.equal(nightlyVersion({ branchVersion: '1.2.0', latestStable: null, date: '20261128', sha: `0123456${'a'.repeat(33)}` }),
    '1.2.0-nightly.20261128.g0123456');
  assert.throws(() => version({ branchVersion: '1.2.0', latestStable: 'v1.2.65535' }), /MSI-compatible/u);
  assert.throws(() => nightlyVersion({ branchVersion: '1.2.0', latestStable: null, date: '20261128', sha: 'WorkingBranch' }), /commit/u);
  assert.throws(() => nightlyVersion({ branchVersion: '1.2.0', latestStable: null, date: 'today', sha }), /date/u);
});

test('the date of a nightly is the day in UTC', () => {
  assert.equal(nightlyDate(new Date('2026-11-28T05:17:00Z')), '20261128');
  assert.equal(nightlyDate(new Date('2026-01-02T23:59:59Z')), '20260102');
});

test('a night without new commits builds nothing, unless it is forced', () => {
  assert.deepEqual(planNightly({ sha, nightlySha: sha, force: false }).build, false);
  assert.match(planNightly({ sha, nightlySha: sha, force: false }).reason, /has not changed/u);
  assert.equal(planNightly({ sha, nightlySha: sha, force: true }).build, true);
  assert.equal(planNightly({ sha, nightlySha: older, force: false }).build, true);
  assert.equal(planNightly({ sha, nightlySha: '', force: false }).build, true, 'the first nightly');
});

const run = (id, conclusion, extra = {}) => ({
  id, head_sha: sha, event: 'workflow_dispatch', status: conclusion ? 'completed' : 'in_progress', conclusion,
  html_url: `https://github.com/example/SumaFile/actions/runs/${id}`, ...extra,
});

test('the gate is the branch\'s own complete CI run for exactly this commit', () => {
  assert.deepEqual(gateState([], sha), { state: 'dispatch' });
  assert.equal(gateState([run(1, 'success')], sha).state, 'passed');
  assert.equal(gateState([run(1, 'success')], sha).run.id, 1);
  assert.equal(gateState([run(1, null)], sha).state, 'wait');
  assert.equal(gateState([run(1, 'failure')], sha).state, 'failed');
  assert.equal(gateState([run(1, 'timed_out')], sha).state, 'failed');
});

test('a run for another commit, or one without the installer smokes, is not this commit\'s CI', () => {
  assert.equal(gateState([run(1, 'success', { head_sha: older })], sha).state, 'dispatch');
  // A run started by hand or by the nightly runs the installer verification, and so does a push to a branch that is
  // tested in full on every push. A push to another branch does not.
  assert.equal(gateState([run(1, 'success', { event: 'pull_request' })], sha).state, 'dispatch');
  assert.equal(gateState([run(1, 'success', { event: 'push', head_branch: 'main' })], sha).state, 'dispatch');
});

test('a push to WorkingBranch is CI in full, and the nightly takes it instead of starting another', () => {
  assert.deepEqual(FULLY_TESTED_ON_PUSH, ['WorkingBranch']);
  const push = (id, conclusion) => run(id, conclusion, { event: 'push', head_branch: 'WorkingBranch' });
  assert.equal(gateState([push(1, 'success')], sha).state, 'passed');
  assert.equal(gateState([push(1, null)], sha).state, 'wait');
  assert.equal(gateState([push(1, 'failure')], sha).state, 'failed');
  // A push run that a newer push cancelled decides nothing.
  assert.equal(gateState([push(1, 'cancelled')], sha).state, 'dispatch');
});

test('one passing run is enough, and a cancelled run decides nothing', () => {
  assert.equal(gateState([run(2, 'failure'), run(3, 'success')], sha).state, 'passed', 'a rerun after a flaky failure');
  assert.equal(gateState([run(2, 'failure'), run(3, null)], sha).state, 'wait', 'a rerun still going');
  assert.equal(gateState([run(2, 'cancelled')], sha).state, 'dispatch');
  assert.equal(gateState([run(2, 'cancelled'), run(3, 'failure')], sha).state, 'failed');
});

test('the three installers are published under names that never change', () => {
  const names = publishedNames([
    'SumaFile_1.2.0-nightly.20261128.gaf2dde9_x64-winui-setup.exe',
    'SumaFile_1.2.0-nightly.20261128.gaf2dde9_x64-winui.msi',
    'SumaFile_1.2.0-nightly.20261128.gaf2dde9_x64-winui-portable.zip',
  ]);
  assert.deepEqual([...names.values()].sort(), [
    'SumaFile_nightly_x64-winui-portable.zip', 'SumaFile_nightly_x64-winui-setup.exe', 'SumaFile_nightly_x64-winui.msi',
  ]);
  assert.equal(names.get('SumaFile_1.2.0-nightly.20261128.gaf2dde9_x64-winui.msi'), 'SumaFile_nightly_x64-winui.msi');
  assert.throws(() => publishedNames(['SumaFile_1.2.0_x64-winui-setup.exe', 'SumaFile_1.2.0_x64-winui.msi']), /portable/u);
  assert.throws(() => publishedNames([
    'SumaFile_1_x64-winui-setup.exe', 'SumaFile_2_x64-winui-setup.exe', 'SumaFile_1_x64-winui.msi', 'SumaFile_1_x64-winui-portable.zip',
  ]), /more than one/u);
});

// The app's updater reads latest-winui.json from the newest stable release. A nightly never carries one: it is not
// signed with the updater's key, and a nightly must never be offered as an update.
test('the updater manifest and its signature are never published with a nightly', () => {
  const names = publishedNames([
    'SumaFile_1.2.0_x64-winui-setup.exe', 'SumaFile_1.2.0_x64-winui.msi', 'SumaFile_1.2.0_x64-winui-portable.zip',
    'latest-winui.json', 'SumaFile_1.2.0_x64-winui-setup.exe.sig',
  ]);
  assert.equal(names.size, 3);
  assert.ok(![...names.keys()].some(name => /latest-winui|\.sig$/u.test(name)));
});

const notes = input => nightlyNotes({
  repository: 'example/SumaFile', branch: 'WorkingBranch', sha, version: '1.2.0-nightly.20261128.gaf2dde9',
  date: '20261128', previousSha: older, ...input,
});

test('the notes say what the build is, what it is not, and what changed', () => {
  const text = notes({});
  assert.match(text, /`WorkingBranch`/u);
  assert.match(text, /https:\/\/github\.com\/example\/SumaFile\/commit\/af2dde9c0ffee0123456789abcdef0123456789a/u);
  assert.match(text, /2026-11-28/u);
  assert.match(text, /1\.2\.0-nightly\.20261128\.gaf2dde9/u);
  assert.match(text, /development build/u);
  assert.match(text, /does not update itself/u);
  for (const name of ['SumaFile_nightly_x64-winui-setup.exe', 'SumaFile_nightly_x64-winui.msi', 'SumaFile_nightly_x64-winui-portable.zip']) {
    assert.ok(text.includes(name), name);
  }
  assert.match(text, /compare\/70e2b5c8268e2d26525d7a49eb6f97163087c535\.\.\.af2dde9c0ffee0123456789abcdef0123456789a/u);
  assert.match(text, /blob\/af2dde9c0ffee0123456789abcdef0123456789a\/docs\/CHANGELOG\.md/u);
});

test('the first nightly has no earlier one to compare with', () => {
  assert.doesNotMatch(notes({ previousSha: '' }), /compare\//u);
  assert.doesNotMatch(notes({ previousSha: sha }), /compare\//u, 'a forced rebuild of the same commit');
});

test('the title names the version', () => {
  assert.equal(releaseTitle('1.2.0-nightly.20261128.gaf2dde9'), 'SumaFile Nightly 1.2.0-nightly.20261128.gaf2dde9');
});

const files = ['a/SumaFile_nightly_x64-winui-setup.exe', 'a/SumaFile_nightly_x64-winui.msi', 'a/SumaFile_nightly_x64-winui-portable.zip'];
const steps = input => publishSteps({
  repository: 'example/SumaFile', sha, title: 'SumaFile Nightly 1', notesFile: 'notes.md', files, ...input,
});
const ghArgs = list => list.filter(step => step.gh).map(step => step.gh.join(' '));

test('the first nightly creates the prerelease and its tag at the built commit', () => {
  const list = steps({ releaseExists: false, tagExists: false });
  assert.equal(list.length, 1);
  const [create] = ghArgs(list);
  assert.match(create, /^release create nightly --repo example\/SumaFile /u);
  assert.match(create, new RegExp(`--target ${sha}`, 'u'));
  assert.match(create, /--prerelease/u);
  assert.match(create, /--latest=false/u);
  for (const file of files) assert.ok(create.includes(file), file);
});

// F27 of the audit of 2026-12-09. The tag is what the next night goes by: a tag on the branch's head means
// "published, nothing to do". It moved before the title and the notes were written, so a publication that failed
// at that last step was taken for done, and the page kept the old notes for as long as the branch stood still.
test('a later nightly replaces the files and the notes, publishes the release anew, and moves the tag last', () => {
  const list = steps({ releaseExists: true, tagExists: true });
  const [upload, edit, publish] = ghArgs(list);
  assert.match(upload, /^release upload nightly .* --clobber/u);
  for (const file of files) assert.ok(upload.includes(file), file);
  assert.equal(list.length, 4);
  assert.ok(list[0].gh && list[1].gh && list[2].gh, 'the files, the title and the notes, then the publication');
  assert.deepEqual(list[3].api, { endpoint: 'repos/example/SumaFile/git/refs/tags/nightly', method: 'PATCH', body: { sha, force: true } });
  assert.match(edit, /^release edit nightly --repo example\/SumaFile /u);
  assert.match(publish, /^release edit nightly --repo example\/SumaFile .*--draft=false/u);
  assert.equal(list.indexOf(list.find(step => step.api)), 3, 'the tag moves only after the release is published again');
});

// Editing a release leaves its date where it was: the Nightly page went on saying 29 November while its files and
// title were of the day's build, and the releases page showed it as a release of that day. GitHub dates a release
// when it is published, so every nightly takes it back to a draft with its new notes and then publishes it again.
// The tag still moves last: a run that fails before it leaves a draft that the next run publishes.
test('a later nightly is dated the day it was published', () => {
  const [, edit, publish] = ghArgs(steps({ releaseExists: true, tagExists: true }));
  assert.match(edit, / --draft$/u);
  assert.match(publish, / --draft=false$/u);
  assert.doesNotMatch(publish, /--notes-file|--title/u, 'what the page says was written before');
});

// Marked as a prerelease, a release is never "the latest release": the stable channel and the app's updater do not
// see it. Every publish says so again, in case the mark was taken off by hand.
test('every way of publishing marks the release as a prerelease and never as the latest', () => {
  for (const state of [{ releaseExists: false, tagExists: false }, { releaseExists: false, tagExists: true }, { releaseExists: true, tagExists: true }]) {
    const marked = ghArgs(steps(state)).filter(line => /^release (create|edit) /u.test(line));
    assert.ok(marked.length > 0);
    for (const line of marked) {
      assert.match(line, /--prerelease/u, line);
      assert.match(line, /--latest=false/u, line);
    }
  }
});

test('a tag left behind without its release is moved before the release is made again', () => {
  const list = steps({ releaseExists: false, tagExists: true });
  assert.deepEqual(list[0].api?.body, { sha, force: true });
  assert.match(ghArgs(list)[0], /^release create nightly /u);
});

const workflow = () => parseWorkflow(readFileSync(resolve(root, '.github/workflows/nightly.yml'), 'utf8'));
const runLines = job => (job.steps ?? []).map(step => step.run ?? '').join('\n');

test('the nightly runs each night and can be started by hand for another branch', () => {
  const nightly = workflow();
  assert.equal(nightly.on.schedule.length, 1);
  assert.match(nightly.on.schedule[0].cron, /^\d+ \d+ \* \* \*$/u, 'once a day');
  assert.equal(nightly.on.workflow_dispatch.inputs.ref.default, 'main');
  assert.equal(nightly.on.workflow_dispatch.inputs.force.default, false);
  assert.equal(nightly.env.NIGHTLY_REF, "${{ inputs.ref || 'main' }}");
  assert.equal(nightly.concurrency['cancel-in-progress'], false);
});

// The build job runs the branch's code. The jobs that can start workflows or write to the repository run only the
// tools of the commit the workflow itself is at.
test('the job that runs the branch\'s code cannot write to the repository', () => {
  const nightly = workflow();
  assert.deepEqual(nightly.permissions, { contents: 'read' });
  assert.equal(nightly.jobs.build.permissions, undefined, 'the build job keeps the read-only default');
  assert.equal(nightly.jobs.plan.permissions, undefined);
  assert.deepEqual(nightly.jobs.gate.permissions, { actions: 'write', contents: 'read' });
  assert.deepEqual(nightly.jobs.publish.permissions, { actions: 'read', contents: 'write' });
  const checkout = job => job.steps.find(step => step.uses?.startsWith('actions/checkout@'));
  assert.equal(checkout(nightly.jobs.build).with.ref, '${{ needs.plan.outputs.sha }}');
  for (const id of ['plan', 'gate', 'publish']) assert.equal(checkout(nightly.jobs[id]).with, undefined, `${id} checks out the workflow's own commit`);
});

test('nothing is built or published before the gate has passed', () => {
  const nightly = workflow();
  assert.equal(nightly.jobs.gate.if, "needs.plan.outputs.build == 'true'");
  assert.deepEqual(nightly.jobs.build.needs, ['plan', 'gate']);
  assert.deepEqual(nightly.jobs.publish.needs, ['plan', 'gate', 'build']);
  for (const id of ['build', 'publish']) assert.equal(nightly.jobs[id].if, undefined, `${id} is skipped with the gate`);
  assert.match(runLines(nightly.jobs.plan), /^node scripts\/nightly\.mjs plan$/mu);
  assert.match(runLines(nightly.jobs.gate), /^node scripts\/nightly\.mjs gate$/mu);
  assert.match(runLines(nightly.jobs.publish), /^node scripts\/nightly\.mjs publish nightly-assets$/mu);
});

test('the build stamps the nightly version first and is not signed for the updater', () => {
  const nightly = workflow();
  const lines = runLines(nightly.jobs.build);
  const stamp = lines.indexOf('node scripts/release-version.mjs "$env:NIGHTLY_VERSION" --write');
  const build = lines.indexOf('scripts/build-winui-release.ps1 -SkipChecks -RequireInstaller');
  assert.ok(stamp >= 0 && build > stamp, 'stamped, then built');
  const source = readFileSync(resolve(root, '.github/workflows/nightly.yml'), 'utf8');
  assert.doesNotMatch(source, /RequireUpdaterSignature|SIGNING_PRIVATE_KEY|secrets\./u);
  const upload = nightly.jobs.build.steps.find(step => step.uses?.startsWith('actions/upload-artifact@'));
  assert.equal(upload.with['if-no-files-found'], 'error');
  assert.doesNotMatch(upload.with.path, /latest-winui|\.sig/u);
});

// A value a person types into the run form, or a branch name, must reach a script as data, not as part of it.
test('no run step has a workflow expression pasted into its script', () => {
  const nightly = workflow();
  for (const [id, job] of Object.entries(nightly.jobs)) {
    for (const step of job.steps ?? []) assert.doesNotMatch(step.run ?? '', /\$\{\{/u, `${id}: ${step.name}`);
  }
});

test('the nightly passes the repository\'s workflow policy with the other workflows', () => {
  assert.equal(NIGHTLY_TAG, 'nightly');
  const directory = resolve(root, '.github/workflows');
  const workflows = Object.fromEntries(['ci.yml', 'dependabot-automerge.yml', 'installer-smoke.yml', 'maintenance.yml',
    'nightly.yml', 'release-build.yml', 'release.yml', 'transfer-benchmark.yml']
    .map(name => [name, parseWorkflow(readFileSync(resolve(directory, name), 'utf8'))]));
  const dependabot = parseWorkflow(readFileSync(resolve(root, '.github/dependabot.yml'), 'utf8'));
  assert.deepEqual(validateWorkflows(workflows, dependabot, path => readFileSync(resolve(root, path), 'utf8')), []);
});

test('the README offers the nightly beside the stable release, by links that never change', () => {
  const readme = readFileSync(resolve(root, 'README.md'), 'utf8');
  // The repository the README's stable release link names; every other link goes to the same one.
  const stable = /(https:\/\/github\.com\/[\w.-]+\/SumaFile\/releases)\/latest/u.exec(readme);
  assert.ok(stable, 'the stable release');
  const base = stable[1];
  assert.ok(readme.includes(`${base}/tag/nightly`), 'the nightly page');
  for (const name of ['SumaFile_nightly_x64-winui-setup.exe', 'SumaFile_nightly_x64-winui.msi', 'SumaFile_nightly_x64-winui-portable.zip']) {
    assert.ok(readme.includes(`${base}/download/nightly/${name}`), name);
  }
  assert.ok(readme.includes('actions/workflows/nightly.yml/badge.svg'), 'whether the last nightly build passed');
});

// The commands themselves, run as the workflow runs them, against a repository made for the test and a stand-in for
// the GitHub CLI that answers from a list and records what it was asked. The stand-in is a script, which Windows
// does not start by name.
const offWindows = { skip: process.platform === 'win32' && 'the stand-in for gh is a script' };

function sandbox(t) {
  const dir = mkdtempSync(join(tmpdir(), 'sumafile-nightly-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const sh = (cwd, ...args) => {
    const result = spawnSync('git', args, { cwd, encoding: 'utf8' });
    assert.equal(result.status, 0, `git ${args.join(' ')}: ${result.stderr}`);
    return result.stdout.trim();
  };
  // The repository the nightly reads: a development branch with a version, two commits long.
  const origin = join(dir, 'origin');
  mkdirSync(join(origin, 'src-winui'), { recursive: true });
  sh(origin, 'init', '--quiet', '--initial-branch=WorkingBranch');
  sh(origin, 'config', 'user.email', 'test@example.invalid');
  sh(origin, 'config', 'user.name', 'Test');
  const commit = text => {
    writeFileSync(join(origin, 'src-winui/Directory.Build.props'),
      `<Project><PropertyGroup><Version>1.2.0</Version><InformationalVersion>1.2.0</InformationalVersion></PropertyGroup></Project>\n<!-- ${text} -->\n`);
    sh(origin, 'add', '.');
    sh(origin, 'commit', '--quiet', '-m', text);
    return sh(origin, 'rev-parse', 'HEAD');
  };
  const first = commit('first');
  const head = commit('second');
  // Where the commands run: a checkout whose origin is that repository, as the workflow's checkout is.
  const work = join(dir, 'work');
  sh(dir, 'clone', '--quiet', pathToFileURL(origin).href, work);

  const bin = join(dir, 'bin');
  mkdirSync(bin);
  const log = join(dir, 'gh.log');
  const answers = join(dir, 'gh.json');
  writeFileSync(join(bin, 'gh'), `#!/usr/bin/env node
const fs = require('node:fs');
const args = process.argv.slice(2);
fs.appendFileSync(${JSON.stringify(log)}, JSON.stringify(args) + '\\n');
const rules = JSON.parse(fs.readFileSync(${JSON.stringify(answers)}, 'utf8'));
const rule = rules.find(candidate => new RegExp(candidate.match).test(args.join(' ')));
if (!rule) process.exit(0);
const reply = rule.replies.length > 1 ? rule.replies.shift() : rule.replies[0];
fs.writeFileSync(${JSON.stringify(answers)}, JSON.stringify(rules));
if (reply.stderr) process.stderr.write(reply.stderr);
if (reply.stdout !== undefined) process.stdout.write(typeof reply.stdout === 'string' ? reply.stdout : JSON.stringify(reply.stdout));
process.exit(reply.status ?? 0);
`);
  chmodSync(join(bin, 'gh'), 0o755);
  const output = join(dir, 'output.txt');
  const nightly = (command, env = {}, rules = []) => {
    writeFileSync(answers, JSON.stringify(rules));
    writeFileSync(log, '');
    writeFileSync(output, '');
    const result = spawnSync(process.execPath, [resolve(root, 'scripts/nightly.mjs'), ...command], {
      // A command that waits for something that will not come is ended here, not after its own two-hour limit.
      cwd: work, encoding: 'utf8', timeout: 30_000,
      env: {
        PATH: `${bin}:${process.env.PATH}`, HOME: dir, GITHUB_REPOSITORY: 'example/SumaFile', NIGHTLY_REF: 'WorkingBranch',
        GITHUB_OUTPUT: output, ...env,
      },
    });
    return {
      status: result.status, stderr: result.stderr, stdout: result.stdout,
      outputs: Object.fromEntries(readFileSync(output, 'utf8').split('\n').filter(Boolean).map(line => line.split('='))),
      asked: readFileSync(log, 'utf8').split('\n').filter(Boolean).map(line => JSON.parse(line).join(' ')),
    };
  };
  return { dir, origin, work, first, head, sh, nightly };
}

const notFound = { status: 1, stderr: 'gh: Not Found (HTTP 404)' };
const latestIs = tag => ({ match: '^api repos/example/SumaFile/releases/latest ', replies: [{ stdout: { tag_name: tag } }] });

test('plan: the first nightly of a branch is built, with the version of that night', offWindows, t => {
  const box = sandbox(t);
  const result = box.nightly(['plan'], {}, [latestIs('v1.1.4')]);

  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.outputs.build, 'true');
  assert.equal(result.outputs.sha, box.head);
  assert.equal(result.outputs.previous, '');
  assert.equal(result.outputs.version, `1.2.0-nightly.${nightlyDate(new Date())}.g${box.head.slice(0, 7)}`);
});

test('plan: a branch at the commit of the last nightly is left alone, and a newer one is built', offWindows, t => {
  const box = sandbox(t);
  box.sh(box.origin, 'tag', 'nightly', box.head);
  const same = box.nightly(['plan'], {}, [latestIs('v1.1.4')]);
  const forced = box.nightly(['plan'], { NIGHTLY_FORCE: 'true' }, [latestIs('v1.1.4')]);
  box.sh(box.origin, 'tag', '--force', 'nightly', box.first);
  const moved = box.nightly(['plan'], {}, [latestIs('v1.2.0')]);

  assert.equal(same.outputs.build, 'false');
  assert.match(same.stdout, /No nightly tonight/u);
  assert.equal(forced.outputs.build, 'true');
  assert.equal(moved.outputs.build, 'true');
  assert.equal(moved.outputs.previous, box.first);
  assert.match(moved.outputs.version, /^1\.2\.1-nightly\./u, 'the release with these numbers is out');
});

test('plan: a repository without any release, and a branch name that is no branch name', offWindows, t => {
  const box = sandbox(t);
  const none = box.nightly(['plan'], {}, [{ match: '^api repos/example/SumaFile/releases/latest ', replies: [notFound] }]);
  const odd = box.nightly(['plan'], { NIGHTLY_REF: 'main; rm -rf .' });

  assert.equal(none.status, 0, none.stderr);
  assert.match(none.outputs.version, /^1\.2\.0-nightly\./u);
  assert.equal(odd.status, 1);
  assert.match(odd.stderr, /is not a branch this workflow builds/u);
  assert.deepEqual(odd.asked, [], 'nothing was asked of GitHub');
});

const ciRuns = runs => ({ match: '^api repos/example/SumaFile/actions/workflows/ci.yml/runs', replies: [{ stdout: [{ workflow_runs: runs }] }] });

test('gate: a CI run of this commit that passed lets the nightly through, and one that failed stops it', offWindows, t => {
  const box = sandbox(t);
  const ciRun = conclusion => ({ ...run(7, conclusion), head_sha: box.head });
  const passed = box.nightly(['gate'], { NIGHTLY_SHA: box.head }, [ciRuns([ciRun('success')])]);
  const failed = box.nightly(['gate'], { NIGHTLY_SHA: box.head }, [ciRuns([ciRun('failure')])]);

  assert.equal(passed.status, 0, passed.stderr);
  assert.match(passed.stdout, /CI passed/u);
  // Every run of the commit is asked for: gateState decides which of them is CI in full.
  assert.match(passed.asked[0], new RegExp(`head_sha=${box.head}&per_page=100`, 'u'));
  assert.ok(!passed.asked.some(line => line.startsWith('workflow run')), 'no second run is started');
  assert.equal(failed.status, 1);
  assert.match(failed.stderr, /CI failed .* this commit is not published/u);
});

test('gate: with no CI run, a branch that has moved on is not vouched for by a run of another commit', offWindows, t => {
  const box = sandbox(t);
  const result = box.nightly(['gate'], { NIGHTLY_SHA: box.first }, [ciRuns([])]);

  assert.equal(result.status, 1);
  assert.match(result.stderr, /has moved on/u);
  assert.ok(!result.asked.some(line => line.startsWith('workflow run')), 'CI is not started for a commit it would not run on');
});

function built(box) {
  const assets = join(box.dir, 'nightly-assets');
  mkdirSync(assets);
  for (const name of ['SumaFile_1.2.0-nightly.1.gabc_x64-winui-setup.exe', 'SumaFile_1.2.0-nightly.1.gabc_x64-winui.msi',
    'SumaFile_1.2.0-nightly.1.gabc_x64-winui-portable.zip']) writeFileSync(join(assets, name), name);
  return assets;
}
const published = { prerelease: true, draft: false, published_at: new Date().toISOString(), html_url: 'https://github.com/example/SumaFile/releases/tag/nightly',
  assets: ['SumaFile_nightly_x64-winui-setup.exe', 'SumaFile_nightly_x64-winui.msi', 'SumaFile_nightly_x64-winui-portable.zip'].map(name => ({ name })) };
const publishEnv = box => ({ NIGHTLY_SHA: box.head, NIGHTLY_VERSION: '1.2.0-nightly.20261128.gabc1234', NIGHTLY_PREVIOUS: box.first });

test('publish: the files go up under their lasting names, and the result is read back', offWindows, t => {
  const box = sandbox(t);
  const assets = built(box);
  box.sh(box.origin, 'tag', 'nightly', box.head);
  const result = box.nightly(['publish', assets], publishEnv(box), [
    { match: '^api repos/example/SumaFile/releases/tags/nightly ', replies: [{ stdout: published }] },
    latestIs('v1.1.4'),
  ]);

  assert.equal(result.status, 0, result.stderr);
  assert.deepEqual(readdirSync(assets).sort(), ['SumaFile_nightly_x64-winui-portable.zip', 'SumaFile_nightly_x64-winui-setup.exe',
    'SumaFile_nightly_x64-winui.msi', 'nightly-notes.md']);
  const upload = result.asked.find(line => line.startsWith('release upload nightly '));
  assert.match(upload, /SumaFile_nightly_x64-winui-setup\.exe .*--clobber$/u);
  assert.ok(result.asked.some(line => line.startsWith('api repos/example/SumaFile/git/refs/tags/nightly --method PATCH')));
  const edit = result.asked.find(line => line.startsWith('release edit nightly '));
  assert.match(edit, /--title SumaFile Nightly 1\.2\.0-nightly\.20261128\.gabc1234 .*--prerelease --latest=false/u);
  assert.match(readFileSync(join(assets, 'nightly-notes.md'), 'utf8'), new RegExp(`compare/${box.first}\\.\\.\\.${box.head}`, 'u'));
  assert.match(result.stdout, /Published/u);
});

test('publish: a release that came out unmarked, or as the latest, fails the run', offWindows, t => {
  const box = sandbox(t);
  box.sh(box.origin, 'tag', 'nightly', box.head);
  const release = '^api repos/example/SumaFile/releases/tags/nightly ';
  const unmarked = box.nightly(['publish', built(box)], publishEnv(box), [
    { match: release, replies: [{ stdout: { ...published, prerelease: false } }] }, latestIs('v1.1.4'),
  ]);
  rmSync(join(box.dir, 'nightly-assets'), { recursive: true });
  const latest = box.nightly(['publish', built(box)], publishEnv(box), [
    { match: release, replies: [{ stdout: published }] }, latestIs('nightly'),
  ]);

  assert.equal(unmarked.status, 1);
  assert.match(unmarked.stderr, /not a published prerelease/u);
  assert.equal(latest.status, 1);
  assert.match(latest.stderr, /shown as the latest release/u);
});

test('publish: a release still dated by an earlier night fails the run', offWindows, t => {
  const box = sandbox(t);
  box.sh(box.origin, 'tag', 'nightly', box.head);
  const result = box.nightly(['publish', built(box)], publishEnv(box), [
    { match: '^api repos/example/SumaFile/releases/tags/nightly ', replies: [{ stdout: { ...published, published_at: '2026-11-29T05:02:07Z' } }] },
    latestIs('v1.1.4'),
  ]);

  assert.equal(result.status, 1);
  assert.match(result.stderr, /still dated 2026-11-29/u);
});

test('publish: a build without all three installers publishes nothing', offWindows, t => {
  const box = sandbox(t);
  const assets = built(box);
  rmSync(join(assets, 'SumaFile_1.2.0-nightly.1.gabc_x64-winui.msi'));
  const result = box.nightly(['publish', assets], publishEnv(box));

  assert.equal(result.status, 1);
  assert.match(result.stderr, /made no MSI/u);
  assert.deepEqual(result.asked, []);
  assert.ok(existsSync(join(assets, 'SumaFile_1.2.0-nightly.1.gabc_x64-winui-setup.exe')), 'nothing was renamed');
});
