// The rules of the nightly build (.github/workflows/nightly.yml). Everything here is a pure function; the commands
// that talk to git and GitHub are in scripts/nightly.mjs.

import { parseVersion } from './release-version.mjs';

/** The tag, and with it the release, that every nightly replaces. */
export const NIGHTLY_TAG = 'nightly';

/** The workflow whose run for a commit is that commit's gate. */
export const CI_WORKFLOW = 'ci.yml';

/**
 * The branches whose every push runs CI in full, with the installer verification (`.github/workflows/ci.yml`, job
 * `installer`). A passing push run of one of them is a commit's gate, as a run started by hand is.
 */
export const FULLY_TESTED_ON_PUSH = ['WorkingBranch'];

// The files a nightly publishes, and the name each keeps from night to night so that a link to it never changes.
// The updater manifest (latest-winui.json) and the setup's signature are not among them, on purpose: a nightly is
// not signed with the updater's key and must never be offered as an update.
const ASSETS = [
  { built: /^SumaFile_.+_x64-winui-setup\.exe$/u, published: 'SumaFile_nightly_x64-winui-setup.exe', what: 'setup', use: 'Per-user install or upgrade' },
  {
    built: /^SumaFile_.+_x64-winui\.msi$/u, published: 'SumaFile_nightly_x64-winui.msi', what: 'MSI',
    use: 'Windows Installer. Back up plugin data and uninstall it before installing a public release with the same version number',
  },
  {
    built: /^SumaFile_.+_x64-winui-portable\.zip$/u, published: 'SumaFile_nightly_x64-winui-portable.zip', what: 'portable ZIP',
    use: 'Extract the whole archive into a fresh folder and run SumaFile.exe',
  },
];

const numbers = version => version.numeric.split('.').map(Number);
const compare = (left, right) => left.map((part, index) => part - right[index]).find(difference => difference !== 0) ?? 0;

/** The day of `now` in UTC, as the eight digits a nightly version carries. */
export function nightlyDate(now) {
  return now.toISOString().slice(0, 10).replaceAll('-', '');
}

/**
 * The version a nightly shows: the numbers the branch is working towards, the day, and the commit.
 *
 * The app offers a stable release to a nightly with the same numbers (a release is newer than its own prerelease).
 * So while the branch's numbers are not out yet, a nightly keeps them; once they are, a nightly moves one patch on,
 * or it would be offered the release it already contains.
 */
export function nightlyVersion({ branchVersion, latestStable, date, sha }) {
  if (!/^\d{8}$/u.test(date ?? '')) throw new Error(`A nightly needs its date as YYYYMMDD, not "${date}"`);
  if (!/^[0-9a-f]{40}$/u.test(sha ?? '')) throw new Error(`A nightly needs the full commit it is built from, not "${sha}"`);
  let base = numbers(parseVersion(branchVersion));
  if (latestStable) {
    const stable = numbers(parseVersion(latestStable));
    // A legacy 1.x download must never advance a Public Beta nightly into the legacy series.
    const legacy = base[0] === 0 && stable[0] !== 0;
    if (!legacy && compare(base, stable) <= 0) base = [stable[0], stable[1], stable[2] + 1];
  }
  // "g" as git describe writes it: seven digits alone would be a number, which may not begin with a zero.
  return parseVersion(`${base.join('.')}-nightly.${date}.g${sha.slice(0, 7)}`).display;
}

/** Whether tonight has anything to build: `nightlySha` is the commit the last nightly was built from, or empty. */
export function planNightly({ sha, nightlySha, force }) {
  if (force) return { build: true, reason: 'a build was asked for whether or not the branch changed' };
  if (nightlySha && nightlySha === sha) return { build: false, reason: 'the branch has not changed since the last nightly' };
  return { build: true, reason: nightlySha ? 'the branch has new commits' : 'there is no nightly yet' };
}

/**
 * What the CI runs of the branch say about `sha`. Only a run started by hand or by the nightly counts: it is the
 * one that includes the installer verification. One passing run is enough (a rerun after a flaky failure); a run
 * still going is waited for; a failed one means this commit is not published; with none, CI is to be started.
 */
export function gateState(runs, sha) {
  const mine = runs.filter(run => run.head_sha === sha
    && (run.event === 'workflow_dispatch' || (run.event === 'push' && FULLY_TESTED_ON_PUSH.includes(run.head_branch))));
  const passed = mine.find(run => run.conclusion === 'success');
  if (passed) return { state: 'passed', run: passed };
  const going = mine.find(run => run.status !== 'completed');
  if (going) return { state: 'wait', run: going };
  const failed = mine.find(run => ['failure', 'timed_out', 'startup_failure'].includes(run.conclusion));
  if (failed) return { state: 'failed', run: failed };
  return { state: 'dispatch' };
}

/** The built files that are published, each with the name it is published under. Anything else is left out. */
export function publishedNames(files) {
  const names = new Map();
  for (const { built, published, what } of ASSETS) {
    const found = files.filter(file => built.test(file));
    if (found.length === 0) throw new Error(`The build made no ${what} (${published})`);
    if (found.length > 1) throw new Error(`The build made more than one ${what}: ${found.join(', ')}`);
    names.set(found[0], published);
  }
  return names;
}

export function releaseTitle(version) {
  return `SumaFile Nightly ${version}`;
}

/** The text of the Nightly release page. `previousSha` is the commit of the nightly this one replaces, or empty. */
export function nightlyNotes({ repository, branch, sha, previousSha, version, date }) {
  const site = `https://github.com/${repository}`;
  const day = `${date.slice(0, 4)}-${date.slice(4, 6)}-${date.slice(6)}`;
  const changed = [`the [changelog](${site}/blob/${sha}/docs/CHANGELOG.md) (its Unreleased section)`];
  if (previousSha && previousSha !== sha) changed.push(`the [commits since the nightly before](${site}/compare/${previousSha}...${sha})`);
  return [
    `Built on ${day} (UTC) from \`${branch}\` at [\`${sha.slice(0, 7)}\`](${site}/commit/${sha}). Version \`${version}\`.`,
    '',
    'This is a development build. Its commit passed the branch\'s CI (the tests, the UI smoke and the installer',
    'smokes); nobody has tried this build by hand. It replaces the nightly before it: the three files below always',
    'are the newest.',
    '',
    '| File | Use |',
    '| --- | --- |',
    ...ASSETS.map(asset => `| \`${asset.published}\` | ${asset.use} |`),
    '',
    'A nightly does not update itself to another nightly. The app can offer a newer public release.',
    ...(version.startsWith('0.') ? ['These builds follow the 0.x Public Beta series. Earlier 1.x releases are legacy.'] : []),
    `See ${changed.join(', and ')}.`,
    '',
  ].join('\n');
}

/**
 * The steps that publish a nightly, in order. `gh` steps are arguments for the GitHub CLI, `api` steps a REST call.
 *
 * A release marked as a prerelease is never "the latest release", so the stable channel and the app's updater do
 * not see it; every publish sets the mark again. With a release already there, the new files go up first, then the
 * title and the notes, with the release taken back to a draft, then it is published again, and the tag moves last.
 * An edit leaves a release's date where it was, and GitHub dates a release when it is published: without being
 * published again, the Nightly page went on showing the day of the first nightly. The tag is what the next run goes by (a tag on the branch's head is
 * "published"), so it moves only when everything before it is done: a run that fails earlier leaves the tag where
 * it was, and the next run publishes again.
 */
export function publishSteps({ repository, sha, title, notesFile, files, releaseExists, tagExists }) {
  const moveTag = { api: { endpoint: `repos/${repository}/git/refs/tags/${NIGHTLY_TAG}`, method: 'PATCH', body: { sha, force: true } } };
  const marks = ['--title', title, '--notes-file', notesFile, '--prerelease', '--latest=false'];
  if (!releaseExists) {
    return [
      ...(tagExists ? [moveTag] : []),
      { gh: ['release', 'create', NIGHTLY_TAG, '--repo', repository, '--target', sha, ...marks, ...files] },
    ];
  }
  return [
    { gh: ['release', 'upload', NIGHTLY_TAG, '--repo', repository, ...files, '--clobber'] },
    { gh: ['release', 'edit', NIGHTLY_TAG, '--repo', repository, ...marks, '--draft'] },
    { gh: ['release', 'edit', NIGHTLY_TAG, '--repo', repository, '--prerelease', '--latest=false', '--draft=false'] },
    moveTag,
  ];
}
