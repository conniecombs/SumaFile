// Opens a pull request with the guide's new pictures. The last step of CI's "Guide pictures as a pull request" job,
// after scripts/update-transfer-guide-screenshots.ps1 brought the pictures of this run's UI smoke into the guide's
// folder: what the checkout then has that its commit has not is what is published. See scripts/lib/guide-pictures.mjs.
import { execFileSync } from 'node:child_process';
import { appendFileSync, readFileSync } from 'node:fs';
import { githubApi } from './lib/github.mjs';
import { GUIDE, changedFiles, publishGuidePictures, stampGuide } from './lib/guide-pictures.mjs';

const git = args => execFileSync('git', args, { encoding: 'utf8', maxBuffer: 20 * 1024 * 1024 });
const { GITHUB_REPOSITORY: repository, GUIDE_BRANCH: branch, GUIDE_HEAD: head, GITHUB_RUN_ID: run, GITHUB_STEP_SUMMARY: summary } = process.env;

if (git(['rev-parse', 'HEAD']).trim() !== head) throw new Error('The checkout is not the commit this run is of');
const { pictures, others } = changedFiles(git(['status', '--porcelain=v1', '-z', '--untracked-files=all']));
if (others.length) throw new Error(`Only the guide's pictures may have changed in the checkout, not ${others.join(', ')}`);
const files = pictures.map(({ path, deleted }) => ({ path, content: deleted ? null : readFileSync(path) }));
// The guide's note of which run took its pictures goes with new pictures, and is no reason for a pull request alone.
const text = readFileSync(GUIDE, 'utf8');
const stamped = files.length ? stampGuide(text, { run, head }) : text;
const result = publishGuidePictures({
  api: githubApi, repository, branch, head, run, files,
  guide: stamped === text ? null : { path: GUIDE, content: stamped },
});
console.log(JSON.stringify(result, null, 2));
if (summary) {
  appendFileSync(summary, result.created
    ? `Pull request with the guide's new pictures: ${result.url}\n`
    : `No pull request: ${result.reason}${result.url ? ` (${result.url})` : ''}.\n`);
}
