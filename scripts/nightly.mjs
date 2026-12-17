// The commands of the nightly build (.github/workflows/nightly.yml): plan, gate and publish. They run from the
// commit the workflow itself is at, never from the branch that is built; the rules they apply are in
// scripts/lib/nightly.mjs.

import { appendFileSync, readdirSync, renameSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { gh, githubApi, githubPages } from './lib/github.mjs';
import {
  CI_WORKFLOW, NIGHTLY_TAG, gateState, nightlyDate, nightlyNotes, nightlyVersion, planNightly, publishSteps, publishedNames,
  releaseTitle,
} from './lib/nightly.mjs';

const POLL_MS = 60_000;
/** How long the gate waits for CI: a full run with the installer verification takes about an hour and a quarter. */
const GATE_LIMIT_MS = 130 * 60_000;
/** How long a run started by the gate may take to show up before the branch is taken to have moved on. */
const DISPATCH_LIMIT_MS = 5 * 60_000;

const required = name => {
  const value = process.env[name]?.trim();
  if (!value) throw new Error(`${name} is required`);
  return value;
};
const repository = () => required('GITHUB_REPOSITORY');
const branch = () => {
  const name = required('NIGHTLY_REF');
  // A branch name goes into git and gh arguments and into a URL: only what a branch here is named with.
  if (!/^[A-Za-z0-9][A-Za-z0-9._#/-]*$/u.test(name) || name.includes('..')) throw new Error(`"${name}" is not a branch this workflow builds`);
  return name;
};
const git = args => {
  const result = spawnSync('git', args, { encoding: 'utf8', maxBuffer: 20 * 1024 * 1024 });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`git ${args[0]} failed: ${result.stderr.trim()}`);
  return result.stdout.trim();
};
/** The result of a GitHub API read, or null when GitHub has no such thing. */
const found = endpoint => {
  try {
    return githubApi(endpoint);
  } catch (error) {
    if (/HTTP 404/u.test(error.message)) return null;
    throw error;
  }
};
const remoteSha = ref => git(['ls-remote', 'origin', ref]).split(/\s+/u)[0] ?? '';
const say = line => {
  console.log(line);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `${line}\n\n`);
};
const sleep = ms => new Promise(done => setTimeout(done, ms));

function plan() {
  const name = branch();
  git(['fetch', '--depth', '1', 'origin', `refs/heads/${name}`]);
  const sha = git(['rev-parse', 'FETCH_HEAD']);
  const props = git(['show', 'FETCH_HEAD:src-winui/Directory.Build.props']);
  const branchVersion = /<InformationalVersion>([^<]+)<\/InformationalVersion>/u.exec(props)?.[1];
  if (!branchVersion) throw new Error(`${name} has no InformationalVersion in src-winui/Directory.Build.props`);
  const nightlySha = remoteSha(`refs/tags/${NIGHTLY_TAG}`);
  const latestStable = found(`repos/${repository()}/releases/latest`)?.tag_name ?? null;
  const { build, reason } = planNightly({ sha, nightlySha, force: process.env.NIGHTLY_FORCE === 'true' });
  const version = nightlyVersion({ branchVersion, latestStable, date: nightlyDate(new Date()), sha });
  if (process.env.GITHUB_OUTPUT) {
    appendFileSync(process.env.GITHUB_OUTPUT, `build=${build}\nsha=${sha}\nversion=${version}\nprevious=${nightlySha}\n`);
  }
  say(build
    ? `Nightly \`${version}\` of \`${name}\` at \`${sha.slice(0, 7)}\`: ${reason}.`
    : `No nightly tonight: ${reason} (\`${name}\` is at \`${sha.slice(0, 7)}\`).`);
}

async function gate() {
  const name = branch();
  const sha = required('NIGHTLY_SHA');
  const runs = () => githubPages(`repos/${repository()}/actions/workflows/${CI_WORKFLOW}/runs?head_sha=${sha}&per_page=100`)
    .flatMap(page => page.workflow_runs ?? []);
  const started = Date.now();
  let dispatched = 0;
  let waitingFor = 0;
  for (;;) {
    const { state, run } = gateState(runs(), sha);
    if (state === 'passed') return say(`CI passed for \`${sha.slice(0, 7)}\`: ${run.html_url}`);
    if (state === 'failed') throw new Error(`CI failed for ${sha.slice(0, 7)} (${run.html_url}): this commit is not published. A new commit, or a CI run of this one that passes, lets the next nightly through.`);
    if (state === 'wait' && run.id !== waitingFor) {
      waitingFor = run.id;
      console.log(`Waiting for CI: ${run.html_url}`);
    }
    if (state === 'dispatch') {
      if (!dispatched) {
        // CI runs on whatever the branch is at when it starts. If that is no longer the planned commit, the run
        // would vouch for another one.
        if (remoteSha(`refs/heads/${name}`) !== sha) throw new Error(`${name} has moved on from ${sha.slice(0, 7)} since the plan: the next nightly builds the new commit.`);
        gh(['workflow', 'run', CI_WORKFLOW, '--repo', repository(), '--ref', name]);
        dispatched = Date.now();
        console.log(`Started CI on ${name}.`);
      } else if (Date.now() - dispatched > DISPATCH_LIMIT_MS) {
        throw new Error(`No CI run for ${sha.slice(0, 7)} appeared: ${name} has moved on, or the run could not start.`);
      }
    }
    if (Date.now() - started > GATE_LIMIT_MS) throw new Error(`CI for ${sha.slice(0, 7)} did not finish in time.`);
    await sleep(dispatched && state === 'dispatch' ? 10_000 : POLL_MS);
  }
}

function publish(directory) {
  if (!directory) throw new Error('Usage: node scripts/nightly.mjs publish DIRECTORY');
  const name = branch();
  const sha = required('NIGHTLY_SHA');
  const version = required('NIGHTLY_VERSION');
  const previousSha = process.env.NIGHTLY_PREVIOUS?.trim() ?? '';
  const names = publishedNames(readdirSync(directory));
  const files = [...names].map(([built, published]) => {
    renameSync(join(directory, built), join(directory, published));
    return join(directory, published);
  });
  const notesFile = join(directory, 'nightly-notes.md');
  writeFileSync(notesFile, nightlyNotes({ repository: repository(), branch: name, sha, previousSha, version, date: nightlyDate(new Date()) }));

  const started = Date.now();
  const steps = publishSteps({
    repository: repository(), sha, title: releaseTitle(version), notesFile, files,
    releaseExists: Boolean(found(`repos/${repository()}/releases/tags/${NIGHTLY_TAG}`)),
    tagExists: Boolean(remoteSha(`refs/tags/${NIGHTLY_TAG}`)),
  });
  for (const step of steps) {
    if (step.gh) gh(step.gh);
    else githubApi(step.api.endpoint, { method: step.api.method, body: step.api.body });
  }

  // What must hold afterwards, read back from GitHub.
  const release = githubApi(`repos/${repository()}/releases/tags/${NIGHTLY_TAG}`);
  if (release.prerelease !== true || release.draft) throw new Error('The Nightly release is not a published prerelease.');
  // Published by this run, so dated by it (a few minutes allow for the clocks of two machines).
  if (!(Date.parse(release.published_at) >= started - 5 * 60 * 1000)) {
    throw new Error(`The Nightly release is still dated ${String(release.published_at).slice(0, 10)}: it was not published again.`);
  }
  if (found(`repos/${repository()}/releases/latest`)?.tag_name === NIGHTLY_TAG) throw new Error('The Nightly release is shown as the latest release.');
  const published = release.assets.map(asset => asset.name).sort();
  const expected = [...names.values()].sort();
  if (published.join('\n') !== expected.join('\n')) throw new Error(`The Nightly release holds ${published.join(', ')} and should hold ${expected.join(', ')}.`);
  if (remoteSha(`refs/tags/${NIGHTLY_TAG}`) !== sha) throw new Error(`The ${NIGHTLY_TAG} tag is not at ${sha.slice(0, 7)}.`);
  say(`Published \`${version}\`: ${release.html_url}`);
}

const [command, argument] = process.argv.slice(2);
try {
  if (command === 'plan') plan();
  else if (command === 'gate') await gate();
  else if (command === 'publish') publish(argument);
  else throw new Error('Usage: node scripts/nightly.mjs plan | gate | publish DIRECTORY');
} catch (error) {
  console.error(`nightly ${command ?? ''}: ${error.message}`);
  process.exit(1);
}
