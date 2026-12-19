// The pictures of docs/TRANSFER_GUIDE.md as a pull request. A CI run started by hand with "Open a pull request with
// new pictures for the transfer guide" ends with a job that brings the pictures its UI smoke took into the guide's
// folder and hands what changed to publishGuidePictures. The pictures are looked at in the pull request, where
// GitHub shows the old and the new side by side, before they reach the branch.
//
// The API is injected, so that the tests go through all of it without touching GitHub. Nothing here pushes to the
// branch the run was of, approves or merges.

/** The guide, and the folder of its pictures, from the repository's root. */
export const GUIDE = 'docs/TRANSFER_GUIDE.md';
export const PICTURES = 'docs/assets/screenshots/transfer-guide';

const limits = { files: 60, pictureBytes: 5 * 1024 * 1024, guideBytes: 2 * 1024 * 1024 };
const PNG = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
const PICTURE = new RegExp(`^${PICTURES}/[a-z][a-z0-9-]*\\.png$`);
const noteStart = '<!-- guide-picture-sources -->';
const noteEnd = '<!-- /guide-picture-sources -->';

const validRun = run => /^\d{1,20}$/.test(String(run ?? ''));
const validHead = head => /^[a-f0-9]{40}$/.test(head ?? '');

// A full refresh replaces the attribution for any earlier mix of local and CI captures.
// Keep everything outside the marked paragraph byte-for-byte, including line endings.
export function stampGuide(text, { run, head }) {
  if (!validRun(run) || !validHead(head)) throw new Error('Invalid run or commit');
  const start = text.indexOf(noteStart);
  const end = text.indexOf(noteEnd);
  if (start < 0 || end < start || start !== text.lastIndexOf(noteStart) || end !== text.lastIndexOf(noteEnd)) {
    throw new Error(`${GUIDE} needs one pair of guide-picture-sources markers`);
  }
  const from = start + noteStart.length;
  const note = text.slice(from, end);
  const newline = note.startsWith('\r\n') ? '\r\n' : '\n';
  const lines = note.split(newline);
  if (lines.length < 3 || lines[0] || lines.at(-1)
    || lines.slice(1, -1).some(line => !line.trim() || /^(?:#|!\[|<!--)/u.test(line.trimStart()))) {
    throw new Error(`${GUIDE} needs a single paragraph between the picture source markers`);
  }
  const attribution = `These screenshots were taken by CI run ${run}, at commit \`${head.slice(0, 7)}\`.`;
  return text.slice(0, from) + newline + attribution + newline + text.slice(end);
}

/**
 * What `git status --porcelain=v1 -z --untracked-files=all` says the checkout has that its commit has not: the
 * guide's pictures, with those that are gone, and anything else by its path. A renamed file is something else:
 * the script that brings the pictures in copies and deletes, and renames nothing.
 */
export function changedFiles(porcelain) {
  const pictures = [];
  const others = [];
  const entries = porcelain.split('\0').filter(Boolean);
  for (let index = 0; index < entries.length; index++) {
    const status = entries[index].slice(0, 2);
    const path = entries[index].slice(3);
    if (/[RC]/.test(status)) {
      others.push(path);
      index++; // The name it had before follows as an entry of its own.
    } else if (PICTURE.test(path)) pictures.push({ path, deleted: status.includes('D') });
    else others.push(path);
  }
  return { pictures, others };
}

/**
 * Opens a pull request into `branch` with the pictures that changed.
 *
 * `files` are the pictures: `{ path, content }` with the picture's bytes, or `content: null` for one the guide no
 * longer shows. `guide` is the guide with its note of the run, or null. `head` is the commit the run was of, which
 * `branch` must still be at. With no picture changed nothing is opened, whatever the guide's note says.
 */
export function publishGuidePictures({ api, repository, branch, head, run, files, guide }) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository ?? '') || !validHead(head) || !validRun(run)
      || !/^[\w#][\w.#/-]*$/.test(branch ?? '') || branch.includes('..') || branch.endsWith('/')) {
    throw new Error('Invalid repository, branch, commit or run');
  }
  if (!Array.isArray(files) || files.length > limits.files) throw new Error(`There are too many pictures (${files?.length}); the guide has a few dozen`);
  for (const file of files) {
    if (!PICTURE.test(file?.path ?? '')) throw new Error(`Only the guide's pictures are published (${PICTURES}/<name>.png), not ${file?.path}`);
    if (file.content === null) continue;
    if (!Buffer.isBuffer(file.content) || !file.content.subarray(0, PNG.length).equals(PNG)) throw new Error(`${file.path} is not a PNG picture`);
    if (file.content.length > limits.pictureBytes) throw new Error(`${file.path} is too large for a picture of the guide (${file.content.length} bytes)`);
  }
  if (guide && (guide.path !== GUIDE || typeof guide.content !== 'string' || guide.content.includes('\0')
      || Buffer.byteLength(guide.content) > limits.guideBytes)) {
    throw new Error(`Only the guide itself (${GUIDE}), as text, goes with its pictures`);
  }
  if (!files.length) return { created: false, reason: 'The pictures are the same as the ones the guide has' };

  const repo = `repos/${repository}`;
  if (api(`${repo}/branches/${encodeURIComponent(branch)}`).commit.sha !== head) {
    throw new Error(`${branch} has moved on since this run; start a run of its new head for pictures of that`);
  }
  const pictures = `guide-pictures/run-${run}`;
  const prior = api(`${repo}/pulls?state=all&head=${repository.split('/')[0]}:${pictures}&per_page=100`);
  if (prior.length) return { created: false, reason: 'This run\'s pictures already have a pull request', url: prior[0].html_url };

  const entry = (path, rest) => ({ path, mode: '100644', type: 'blob', ...rest });
  const tree = api(`${repo}/git/trees`, { method: 'POST', body: {
    base_tree: api(`${repo}/git/commits/${head}`).tree.sha,
    tree: [
      ...files.map(file => entry(file.path, { sha: file.content === null ? null
        : api(`${repo}/git/blobs`, { method: 'POST', body: { content: file.content.toString('base64'), encoding: 'base64' } }).sha })),
      ...(guide ? [entry(guide.path, { content: guide.content })] : []),
    ],
  } });
  let existing;
  try { existing = api(`${repo}/git/ref/heads/${pictures}`); }
  catch (error) { if (!/\b404\b/.test(error.message)) throw error; }
  if (existing) {
    // A run that stopped between its branch and its pull request: the branch is used if it is this proposal.
    const commit = api(`${repo}/git/commits/${existing.object.sha}`);
    if (commit.tree.sha !== tree.sha || commit.parents.length !== 1 || commit.parents[0].sha !== head) {
      throw new Error(`${pictures} exists and is not this run's pictures`);
    }
  } else {
    const commit = api(`${repo}/git/commits`, { method: 'POST', body: {
      message: `Transfer guide: pictures from CI run ${run}\n\nSumaFile-Guide-Pictures: ${run}\nSumaFile-Source: ${head}`,
      tree: tree.sha, parents: [head],
    } });
    api(`${repo}/git/refs`, { method: 'POST', body: { ref: `refs/heads/${pictures}`, sha: commit.sha } });
  }

  const name = file => file.path.slice(PICTURES.length + 1);
  const list = (title, chosen) => chosen.length ? `\n\n${title}\n\n${chosen.map(file => `- \`${name(file)}\``).join('\n')}` : '';
  let pull;
  try {
    pull = api(`${repo}/pulls`, { method: 'POST', body: {
      title: `Transfer guide: new pictures (CI run ${run})`, head: pictures, base: branch,
      body: `The UI smoke of CI run ${run}, of ${branch} at ${head}, took these pictures for the transfer guide.`
        + '\n\nLook at every picture at full size before merging: under **Files changed** GitHub shows the old and the new'
        + ' side by side. The smoke checks that a picture has something drawn in it, not that it shows what the guide says.'
        + list('New or changed:', files.filter(file => file.content !== null))
        + list('No longer in the guide, removed:', files.filter(file => file.content === null))
        + '\n\nA pull request that a workflow opens starts no CI run of its own; merging it into the branch does.',
    } });
  } catch (error) {
    if (/GitHub Actions is not permitted to create or approve pull requests/i.test(error.message)) {
      throw new Error(`Repository setup is incomplete: enable "Allow GitHub Actions to create and approve pull requests" at https://github.com/${repository}/settings/actions. The pictures are on the branch ${pictures}; open the pull request from it by hand, or run again after enabling the setting.`);
    }
    throw error;
  }
  return { created: true, url: pull.html_url, branch: pictures };
}
