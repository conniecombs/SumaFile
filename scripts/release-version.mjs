import { appendFileSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { checkReleaseDocuments } from './lib/release-documents.mjs';
import { githubApi } from './lib/github.mjs';
import { findPublishedRelease, planReleaseVersion, readReleaseVersion, releaseLabel, requireUnpublished } from './lib/release-version.mjs';

const root = resolve(import.meta.dirname, '..');
const args = process.argv.slice(2);
if (args.includes('--resolve')) {
  const publishingRepo = process.env.SUMAFILE_RELEASE_REPOSITORY;
  if (publishingRepo && publishingRepo.toLowerCase() !== 'conniecombs/SumaFile'.toLowerCase()) {
    throw new Error('The updater must point at the publishing repository. See .github/RELEASE.md before tagging.');
  }
  const version = readReleaseVersion(root);
  const notes = checkReleaseDocuments(root, version);
  const requested = process.env.RELEASE_VERSION?.trim()
    || (process.env.GITHUB_REF_TYPE === 'tag' ? process.env.GITHUB_REF_NAME : '') || version.tag;
  if (requested !== version.tag) throw new Error(`Version mismatch: requested=${requested}, repository=${version.tag}`);
  const isTagPush = process.env.GITHUB_EVENT_NAME === 'push' && process.env.GITHUB_REF_TYPE === 'tag';
  const draft = isTagPush || process.env.RELEASE_DRAFT === 'false' ? 'false' : 'true';
  const title = releaseLabel(version);
  if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT,
    `version=${version.tag}\ntitle=${title}\nprerelease=${version.prerelease}\ndraft=${draft}\nnotes=${notes}\n`);
  console.log(JSON.stringify({ ...version, title, draft, notes }));
} else if (args.includes('--require-unpublished')) {
  const tag = process.env.RELEASE_TAG?.trim() || readReleaseVersion(root).tag;
  const repository = process.env.GITHUB_REPOSITORY;
  if (!repository) throw new Error('GITHUB_REPOSITORY is required');
  requireUnpublished(tag, findPublishedRelease(repository, tag, githubApi));
  console.log(`${tag} is not published.`);
} else {
  const input = args.find(arg => !arg.startsWith('--'));
  if (!input) throw new Error('Usage: node scripts/release-version.mjs VERSION [--write] (preview by default)');
  const { version, changes } = planReleaseVersion(root, input);
  if (args.includes('--write')) for (const [file, source] of changes) writeFileSync(resolve(root, file), source);
  console.log(JSON.stringify({ applied: args.includes('--write'), version, files: [...changes.keys()] }, null, 2));
}
