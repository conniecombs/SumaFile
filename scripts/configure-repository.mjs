// One local preparation step before publishing this project's first commit.
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';

const root = resolve(import.meta.dirname, '..');
const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' });
const marker = ['GITHUB_OWNER', 'SUMAFILE_REPO'].join('/');
const [repository, flag, ...extra] = process.argv.slice(2);
if (!/^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\/[A-Za-z0-9_.-]{1,100}$/.test(repository ?? '')
    || /\/(?:\.|\.\.)$|\.git$/i.test(repository) || (flag && flag !== '--amend') || extra.length) {
  throw new Error('Usage: node scripts/configure-repository.mjs OWNER/REPOSITORY [--amend]');
}
if (git('status', '--porcelain').trim()) throw new Error('Start with a clean working tree.');
if (flag && (git('rev-list', '--count', 'HEAD').trim() !== '1' || git('tag', '--list').trim()
    || git('branch', '--remotes').trim())) {
  throw new Error('--amend is only for the initial local commit, before tagging or publishing.');
}
const files = git('grep', '-l', '-z', '-F', marker, '--').split('\0').filter(Boolean);
if (!files.includes('crates/simplefile-core/src/updater.rs') || !files.includes('README.md')) {
  throw new Error('The repository links have already been set or the project is incomplete.');
}
for (const name of files) {
  const path = resolve(root, name);
  writeFileSync(path, readFileSync(path, 'utf8').replaceAll(marker, repository));
}
if (flag) {
  git('add', '--', ...files);
  git('commit', '--amend', '--no-edit');
}
console.log(`Configured ${files.length} files for https://github.com/${repository}. Nothing was uploaded.`);
