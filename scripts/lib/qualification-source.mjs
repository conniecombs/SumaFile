// Bind local runs to the bytes on disk, including changes not yet committed.
// Git names the inputs. Its object IDs do not reflect line endings, untracked
// files or edits hidden by the index. Generated and ignored files stay out.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { closeSync, fstatSync, lstatSync, mkdirSync, openSync, readSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';

export function hashFile(path, buffer = Buffer.allocUnsafe(64 * 1024)) {
  const fd = openSync(path, 'r');
  try {
    const before = fstatSync(fd, { bigint: true });
    const hash = createHash('sha256');
    let offset = 0;
    while (offset < before.size) {
      const count = readSync(fd, buffer, 0, buffer.length, null);
      if (!count) break;
      hash.update(buffer.subarray(0, count));
      offset += count;
    }
    const after = fstatSync(fd, { bigint: true });
    if (BigInt(offset) !== before.size || after.size !== before.size || after.mtimeNs !== before.mtimeNs) {
      throw new Error('Source file changed during measurement.');
    }
    return hash.digest('hex');
  } finally {
    closeSync(fd);
  }
}

export function qualificationSource(root) {
  return measureSource(root);
}

// Partial reports and captures can be untracked files when --out is inside
// the checkout. Only a newly created directory may be omitted from the scan.
export function createReportDirectory(root, directory) {
  mkdirSync(dirname(directory), { recursive: true });
  mkdirSync(directory);
  const prefix = relative(root, directory).split(sep).join('/') + '/';
  return () => measureSource(root, prefix);
}

function measureSource(root, outputPrefix) {
  const git = (...args) => new TextDecoder('utf-8', { fatal: true }).decode(
    execFileSync('git', args, { cwd: root, windowsHide: true, maxBuffer: 16 * 1024 * 1024 }));
  if (git('rev-parse', '--show-prefix').trim()) throw new Error('Expected the checkout root.');
  const head = git('rev-parse', '--verify', 'HEAD').trim();
  const paths = git('ls-files', '-z', '--cached', '--others', '--exclude-standard').split('\0').filter(Boolean);
  const inputs = outputPrefix ? paths.filter(name => !name.startsWith(outputPrefix)) : paths;
  return { head, ...hashCheckout(root, inputs) };
}

export function hashCheckout(root, paths) {
  const hash = createHash('sha256');
  const buffer = Buffer.allocUnsafe(64 * 1024);
  const folders = new Set();
  let files = 0;
  for (const name of [...new Set(paths)].sort()) {
    const parts = name.split('/');
    if (parts.some(part => !part || part === '.' || part === '..')) throw new Error('Invalid source path.');
    const path = join(root, name);
    // Inspect parents first so even a junction to an unavailable drive is
    // rejected before opening its children. A deleted input contributes no file.
    let folder = root;
    for (const part of parts.slice(0, -1)) {
      folder = join(folder, part);
      if (folders.has(folder)) continue;
      const dir = lstatSync(folder, { throwIfNoEntry: false });
      if (dir && !dir.isDirectory()) throw new Error('Linked or invalid source folder.');
      folders.add(folder);
    }
    const entry = lstatSync(path, { throwIfNoEntry: false });
    if (!entry) continue;
    if (!entry.isFile()) throw new Error('Linked or invalid source file.');
    hash.update(name).update('\0').update(hashFile(path, buffer)).update('\0');
    files++;
  }
  if (!files) throw new Error('No source files found.');
  return { files, sha256: hash.digest('hex') };
}

if (import.meta.main) {
  try {
    console.log(JSON.stringify(qualificationSource(resolve(import.meta.dirname, '..', '..'))));
  } catch (error) {
    console.error('Unable to identify the qualification source.', error.message);
    process.exitCode = 1;
  }
}
