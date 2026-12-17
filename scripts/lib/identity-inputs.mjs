import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync } from 'node:fs';
import path from 'node:path';

// An extracted source archive may be inside another checkout. Never let Git
// choose files from a parent project. In a checkout keep the tracked-file
// check even for files that a local ignore rule would hide.
export function identityInputs(root) {
  if (existsSync(path.join(root, '.git'))) {
    return execFileSync('git', ['ls-files', '-z'], { cwd: root, encoding: 'utf8' })
      .split('\0').filter(Boolean);
  }
  return archiveFiles(root);
}

const ignored = new Set([
  '.git', '.idea', '.vs', '.secrets', '.sumafile-local', '.npm', 'node_modules',
  'target', 'dist', 'build', 'obj', 'test-results', 'testresults', 'coverage', 'crashdump',
]);

function* archiveFiles(root, parent = '') {
  for (const item of readdirSync(path.join(root, parent), { withFileTypes: true })) {
    const name = path.posix.join(parent, item.name);
    if (item.isDirectory()) {
      const directory = item.name.toLowerCase();
      if (ignored.has(directory) || (directory === 'bin' && path.posix.basename(parent) !== 'src')) continue;
      yield* archiveFiles(root, name);
    } else if (item.isFile() && !/^\.env(?:\.|$)|\.(?:key|pem|db|log|dmp|sqlite3?)$/iu.test(item.name)) {
      yield name;
    }
  }
}
