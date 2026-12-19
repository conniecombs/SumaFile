import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { GUIDE, PICTURES, changedFiles, publishGuidePictures, stampGuide } from '../lib/guide-pictures.mjs';

// A CI run started by hand with "Open a pull request with new pictures for the transfer guide" ends with a job that
// puts the pictures its smoke took into a pull request. This is what that job publishes, with GitHub stood in for:
// nothing here pushes, approves or merges.
const root = resolve(import.meta.dirname, '../..');
const head = 'af2dde9c0ffee0123456789abcdef0123456789a';
const png = (...rest) => Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ...rest]);
const proposal = (extra = {}) => ({
  repository: 'example/SumaFile', branch: 'WorkingBranch', head, run: '48400000001',
  files: [
    { path: `${PICTURES}/defaults.png`, content: png(1, 2, 3) },
    { path: `${PICTURES}/gone-from-the-guide.png`, content: null },
  ],
  guide: { path: GUIDE, content: '# Guide\n' },
  ...extra,
});

function fakeApi({ moved = false, prior = [], existing = false, refuse } = {}) {
  const calls = [];
  const api = (path, options = {}) => {
    calls.push({ path, ...options });
    if (refuse?.(path, options)) throw new Error(refuse(path, options));
    if (path.endsWith('/branches/WorkingBranch')) return { commit: { sha: moved ? 'b'.repeat(40) : head } };
    if (path.includes('/pulls?')) return prior;
    if (path.endsWith(`/git/commits/${head}`)) return { tree: { sha: 'base-tree' } };
    if (path.endsWith('/git/blobs')) return { sha: `blob-${calls.filter(call => call.path.endsWith('/git/blobs')).length}` };
    if (path.endsWith('/git/trees')) return { sha: 'new-tree' };
    if (path.includes('/git/ref/heads/')) {
      if (existing) return { object: { sha: 'existing-commit' } };
      throw new Error('gh api failed: Not Found (HTTP 404)');
    }
    if (path.endsWith('/git/commits/existing-commit')) return { tree: { sha: 'new-tree' }, parents: [{ sha: head }] };
    if (path.endsWith('/git/commits')) return { sha: 'new-commit' };
    if (path.endsWith('/git/refs')) return {};
    if (path.endsWith('/pulls')) return { html_url: 'https://example.test/pull/7' };
    throw new Error(`unexpected call ${path}`);
  };
  return { api, calls };
}
const writes = mock => mock.calls.filter(call => call.method === 'POST');

test('the pictures go into one commit on a branch of their own, and a pull request into the branch the run was of', () => {
  const mock = fakeApi();
  const result = publishGuidePictures({ ...proposal(), api: mock.api });
  assert.deepEqual(result, { created: true, url: 'https://example.test/pull/7', branch: 'guide-pictures/run-48400000001' });
  assert.deepEqual(writes(mock).map(call => call.path.split('/').slice(-2).join('/')),
    ['git/blobs', 'git/trees', 'git/commits', 'git/refs', 'SumaFile/pulls']);

  // A picture is sent as it is, not as text.
  const blob = mock.calls.find(call => call.path.endsWith('/git/blobs'));
  assert.deepEqual(blob.body, { content: png(1, 2, 3).toString('base64'), encoding: 'base64' });
  // The tree is the run's own commit with the pictures changed: one replaced, one taken away, and the guide.
  const tree = mock.calls.find(call => call.path.endsWith('/git/trees')).body;
  assert.equal(tree.base_tree, 'base-tree');
  assert.deepEqual(tree.tree, [
    { path: `${PICTURES}/defaults.png`, mode: '100644', type: 'blob', sha: 'blob-1' },
    { path: `${PICTURES}/gone-from-the-guide.png`, mode: '100644', type: 'blob', sha: null },
    { path: GUIDE, mode: '100644', type: 'blob', content: '# Guide\n' },
  ]);
  const commit = mock.calls.find(call => call.path.endsWith('/git/commits') && call.method === 'POST').body;
  assert.deepEqual(commit.parents, [head]);
  assert.equal(commit.tree, 'new-tree');
  assert.match(commit.message, /^Transfer guide: pictures from CI run 48400000001\n/u);
  assert.match(commit.message, /^SumaFile-Guide-Pictures: 48400000001$/mu);
  assert.match(commit.message, new RegExp(`^SumaFile-Source: ${head}$`, 'mu'));
  assert.deepEqual(mock.calls.find(call => call.path.endsWith('/git/refs')).body,
    { ref: 'refs/heads/guide-pictures/run-48400000001', sha: 'new-commit' });
  const pull = mock.calls.find(call => call.path.endsWith('/pulls') && call.method === 'POST').body;
  assert.equal(pull.head, 'guide-pictures/run-48400000001');
  assert.equal(pull.base, 'WorkingBranch');
  assert.match(pull.title, /^Transfer guide: new pictures/u);
  // Whoever merges it is told to look, and at what.
  assert.match(pull.body, /Look at every picture/u);
  assert.match(pull.body, /defaults\.png/u);
  assert.match(pull.body, /gone-from-the-guide\.png/u);
  assert.match(pull.body, /48400000001/u);
});

test('pictures that are the ones the guide has open nothing', () => {
  const mock = fakeApi();
  const result = publishGuidePictures({ ...proposal({ files: [], guide: null }), api: mock.api });
  assert.equal(result.created, false);
  assert.match(result.reason, /same/iu);
  assert.equal(mock.calls.length, 0, 'GitHub is not asked anything');
  // The guide's note of which run took the pictures is not a reason for a pull request by itself.
  const noteOnly = fakeApi();
  assert.equal(publishGuidePictures({ ...proposal({ files: [] }), api: noteOnly.api }).created, false);
  assert.equal(noteOnly.calls.length, 0);
});

test('a branch that has moved on since the run is left alone', () => {
  const mock = fakeApi({ moved: true });
  assert.throws(() => publishGuidePictures({ ...proposal(), api: mock.api }), /moved/iu);
  assert.equal(writes(mock).length, 0);
});

test('only pictures of the guide, as pictures, and the guide itself are published', () => {
  const refused = files => {
    const mock = fakeApi();
    assert.throws(() => publishGuidePictures({ ...proposal({ files }), api: mock.api }), /guide's pictures|not a PNG|too large|too many/iu);
    assert.equal(mock.calls.length, 0, 'refused before GitHub is asked anything');
  };
  refused([{ path: '.github/workflows/ci.yml', content: png() }]);
  refused([{ path: `${PICTURES}/../../../README.md`, content: png() }]);
  refused([{ path: `${PICTURES}/sub/defaults.png`, content: png() }]);
  refused([{ path: `${PICTURES}/Defaults.PNG`, content: png() }]);
  refused([{ path: `${PICTURES}/defaults.png`, content: Buffer.from('<svg/>') }]);
  refused([{ path: `${PICTURES}/defaults.png`, content: Buffer.concat([png(), Buffer.alloc(5 * 1024 * 1024)]) }]);
  refused(Array.from({ length: 61 }, (_, index) => ({ path: `${PICTURES}/p${index}.png`, content: png() })));
  for (const guide of [{ path: 'README.md', content: 'x' }, { path: GUIDE, content: 'a\0b' }]) {
    const mock = fakeApi();
    assert.throws(() => publishGuidePictures({ ...proposal({ guide }), api: mock.api }), /guide/iu);
    assert.equal(mock.calls.length, 0);
  }
  for (const bad of [{ repository: 'not a repository' }, { head: 'WorkingBranch' }, { run: '12; rm -rf' }, { branch: '-x' }, { branch: 'a..b' }]) {
    assert.throws(() => publishGuidePictures({ ...proposal(bad), api: fakeApi().api }), /Invalid/u);
  }
});

test('a run that was published before is not published twice', () => {
  for (const state of ['open', 'closed']) {
    const mock = fakeApi({ prior: [{ state, html_url: 'https://example.test/pull/3' }] });
    const result = publishGuidePictures({ ...proposal(), api: mock.api });
    assert.deepEqual(result, { created: false, reason: 'This run\'s pictures already have a pull request', url: 'https://example.test/pull/3' });
    assert.equal(writes(mock).length, 0);
  }
});

test('a branch left by a run that stopped before its pull request is used, if it is this proposal', () => {
  const mock = fakeApi({ existing: true });
  assert.equal(publishGuidePictures({ ...proposal(), api: mock.api }).created, true);
  assert.equal(mock.calls.some(call => call.path.endsWith('/git/refs')), false, 'the branch is not made again');
  assert.ok(mock.calls.some(call => call.path.endsWith('/pulls') && call.method === 'POST'));
});

test('a repository that does not let workflows open pull requests is told which setting that is', () => {
  const mock = fakeApi({
    refuse: (path, options) => path.endsWith('/pulls') && options.method === 'POST'
      && 'GitHub Actions is not permitted to create or approve pull requests. (HTTP 403)',
  });
  assert.throws(() => publishGuidePictures({ ...proposal(), api: mock.api }),
    /Allow GitHub Actions to create and approve pull requests.*settings\/actions.*guide-pictures\/run-48400000001/su);
});

const startNote = '<!-- guide-picture-sources -->';
const endNote = '<!-- /guide-picture-sources -->';

test('refreshing the actual guide replaces just the picture sources and is idempotent', () => {
  const guide = readFileSync(resolve(root, GUIDE), 'utf8');
  const run = '48400000001';
  const stamped = stampGuide(guide, { run, head });
  const before = guide.slice(0, guide.indexOf(startNote) + startNote.length);
  const after = guide.slice(guide.indexOf(endNote));
  assert.ok(stamped.startsWith(before) && stamped.endsWith(after));
  const note = stamped.slice(before.length, -after.length).trim();
  assert.match(note, /CI run 48400000001, at commit `af2dde9`/u);
  assert.equal(stampGuide(stamped, { run, head }), stamped);
  assert.throws(() => stampGuide(guide, { run: 'x', head }), /Invalid/u);
  assert.throws(() => stampGuide(guide, { run, head: 'bad' }), /Invalid/u);
});

test('a full refresh removes old local credits and preserves CRLF and unrelated run references', () => {
  const before = `# CI run 123\r\n\r\n${startNote}\r\n`;
  const after = `\r\n${endNote}\r\n\r\n![Photo](a.png)\r\n`;
  const text = before + 'Local captures.\r\nThe rest came from CI run 456.' + after;
  const stamped = stampGuide(text, { run: '789', head });
  assert.ok(stamped.startsWith(before) && stamped.endsWith(after));
  assert.doesNotMatch(stamped, /Local captures|run 456/u);
  assert.match(stamped, /CI run 789.*af2dde9/u);
  assert.doesNotMatch(stamped, /(?<!\r)\n/u);
});

test('missing or ambiguous source markers cannot erase another part of the guide', () => {
  const note = `${startNote}\nLocal screenshots.\n${endNote}`;
  for (const text of [
    'No note', startNote, endNote, endNote + startNote, note + note, startNote + note, note + endNote,
    `${startNote}\n${endNote}`, `${startNote}\nFirst\n\nNext\n${endNote}`,
    `${startNote}\nFirst\n## Next\n${endNote}`, `${startNote}\n![Keep this](a.png)\n${endNote}`,
  ]) {
    assert.throws(() => stampGuide(text, { run: '1', head }), /markers/u);
  }
});

test('what changed in the checkout is read from git: the pictures, those that are gone, and anything else', () => {
  const status = [
    ` M ${PICTURES}/defaults.png`, `?? ${PICTURES}/saved-scan.png`, ` D ${PICTURES}/gone.png`,
    ' M README.md', '?? winui-runtime/last-passed/guide-defaults.png', `?? ${PICTURES}/notes.txt`,
    `R  ${PICTURES}/new-name.png`, `${PICTURES}/old-name.png`,
  ].join('\0') + '\0';
  assert.deepEqual(changedFiles(status), {
    pictures: [
      { path: `${PICTURES}/defaults.png`, deleted: false },
      { path: `${PICTURES}/saved-scan.png`, deleted: false },
      { path: `${PICTURES}/gone.png`, deleted: true },
    ],
    // A rename is not something the script that brings the pictures in does.
    others: ['README.md', 'winui-runtime/last-passed/guide-defaults.png', `${PICTURES}/notes.txt`, `${PICTURES}/new-name.png`],
  });
  assert.deepEqual(changedFiles(''), { pictures: [], others: [] });
});

// The command itself, run as the workflow runs it, in a repository made for the test and with a stand-in for the
// GitHub CLI that records what it is asked. The stand-in is a script, which Windows does not start by name.
const offWindows = { skip: process.platform === 'win32' && 'the stand-in for gh is a script' };

function sandbox(t) {
  const dir = mkdtempSync(join(tmpdir(), 'sumafile-guide-pictures-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const git = (...args) => {
    const result = spawnSync('git', args, { cwd: join(dir, 'work'), encoding: 'utf8' });
    assert.equal(result.status, 0, `git ${args.join(' ')}: ${result.stderr}`);
    return result.stdout.trim();
  };
  mkdirSync(join(dir, 'work', PICTURES), { recursive: true });
  git('init', '--quiet', '--initial-branch=WorkingBranch');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'user.name', 'Test');
  writeFileSync(join(dir, 'work', GUIDE), `# Guide\n\n${startNote}\nLocal screenshots.\n${endNote}\n`);
  writeFileSync(join(dir, 'work', PICTURES, 'defaults.png'), png(1));
  writeFileSync(join(dir, 'work', PICTURES, 'gone.png'), png(2));
  git('add', '.');
  git('commit', '--quiet', '-m', 'first');
  const commit = git('rev-parse', 'HEAD');

  const bin = join(dir, 'bin');
  mkdirSync(bin);
  const log = join(dir, 'gh.log');
  writeFileSync(join(bin, 'gh'), `#!/usr/bin/env node
const fs = require('node:fs');
const args = process.argv.slice(2);
const body = args.includes('--input') ? fs.readFileSync(0, 'utf8') : '';
fs.appendFileSync(${JSON.stringify(log)}, JSON.stringify({ args, body: body ? JSON.parse(body) : null }) + '\\n');
const path = args[1];
const reply = value => { process.stdout.write(JSON.stringify(value)); process.exit(0); };
if (path.endsWith('/branches/WorkingBranch')) reply({ commit: { sha: ${JSON.stringify(commit)} } });
if (path.includes('/pulls?')) reply([]);
if (path.endsWith('/git/commits/${commit}')) reply({ tree: { sha: 'base-tree' } });
if (path.endsWith('/git/blobs')) reply({ sha: 'blob' });
if (path.endsWith('/git/trees')) reply({ sha: 'tree' });
if (path.includes('/git/ref/heads/')) { process.stderr.write('gh: Not Found (HTTP 404)'); process.exit(1); }
if (path.endsWith('/git/commits')) reply({ sha: 'commit' });
if (path.endsWith('/git/refs')) reply({});
if (path.endsWith('/pulls')) reply({ html_url: 'https://example.test/pull/9' });
process.stderr.write('unexpected: ' + args.join(' ')); process.exit(1);
`);
  chmodSync(join(bin, 'gh'), 0o755);
  const summary = join(dir, 'summary.md');
  const publish = (env = {}) => {
    writeFileSync(log, '');
    writeFileSync(summary, '');
    const result = spawnSync(process.execPath, [resolve(root, 'scripts/publish-guide-pictures.mjs')], {
      cwd: join(dir, 'work'), encoding: 'utf8', timeout: 30_000,
      env: {
        PATH: `${bin}:${process.env.PATH}`, HOME: dir, GITHUB_REPOSITORY: 'example/SumaFile', GUIDE_BRANCH: 'WorkingBranch',
        GUIDE_HEAD: commit, GITHUB_RUN_ID: '48400000001', GITHUB_STEP_SUMMARY: summary, ...env,
      },
    });
    return {
      status: result.status, stdout: result.stdout, stderr: result.stderr, summary: readFileSync(summary, 'utf8'),
      asked: readFileSync(log, 'utf8').split('\n').filter(Boolean).map(line => JSON.parse(line)),
    };
  };
  return { dir, work: join(dir, 'work'), commit, publish };
}

test('the command publishes what the checkout has that the commit has not, and says where', offWindows, t => {
  const { work, commit, publish } = sandbox(t);
  writeFileSync(join(work, PICTURES, 'defaults.png'), png(9, 9));
  writeFileSync(join(work, PICTURES, 'saved-scan.png'), png(3));
  rmSync(join(work, PICTURES, 'gone.png'));

  const done = publish();

  assert.equal(done.status, 0, done.stderr);
  assert.equal(JSON.parse(done.stdout).url, 'https://example.test/pull/9');
  assert.match(done.summary, /https:\/\/example\.test\/pull\/9/u);
  const posted = done.asked.filter(call => call.args.includes('POST'));
  assert.deepEqual(posted.map(call => call.args[1].split('/').slice(-2).join('/')),
    ['git/blobs', 'git/blobs', 'git/trees', 'git/commits', 'git/refs', 'SumaFile/pulls']);
  assert.deepEqual(posted.filter(call => call.args[1].endsWith('/git/blobs')).map(call => call.body.content).sort(),
    [png(9, 9).toString('base64'), png(3).toString('base64')].sort());
  const tree = posted.find(call => call.args[1].endsWith('/git/trees')).body.tree;
  assert.deepEqual(tree.map(entry => [entry.path, entry.sha === null ? 'removed' : entry.sha ?? 'text']).sort(), [
    [GUIDE, 'text'], [`${PICTURES}/defaults.png`, 'blob'], [`${PICTURES}/gone.png`, 'removed'], [`${PICTURES}/saved-scan.png`, 'blob'],
  ]);
  // The guide in the pull request names this run and this commit.
  assert.match(tree.find(entry => entry.path === GUIDE).content, new RegExp(`taken by CI run 48400000001, at commit\\s+\`${commit.slice(0, 7)}\``, 'u'));
  assert.equal(posted.at(-1).body.base, 'WorkingBranch');
});

test('the command opens nothing when no picture changed, and refuses a checkout with anything else in it', offWindows, t => {
  const { work, publish } = sandbox(t);
  const same = publish();
  assert.equal(same.status, 0, same.stderr);
  assert.equal(JSON.parse(same.stdout).created, false);
  assert.deepEqual(same.asked, [], 'GitHub is not asked anything');
  assert.match(same.summary, /No pull request/u);

  writeFileSync(join(work, PICTURES, 'defaults.png'), png(9));
  writeFileSync(join(work, 'README.md'), 'changed by something else');
  const other = publish();
  assert.notEqual(other.status, 0);
  assert.match(other.stderr, /README\.md/u);
  assert.deepEqual(other.asked, []);

  rmSync(join(work, 'README.md'));
  const elsewhere = publish({ GUIDE_HEAD: 'b'.repeat(40) });
  assert.notEqual(elsewhere.status, 0);
  assert.match(elsewhere.stderr, /not the commit/u);
});
