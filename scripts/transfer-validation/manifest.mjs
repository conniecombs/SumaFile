// No service or app code participates in this oracle. An exact path set is as
// important as hashes: a missing empty directory and an extra partial both fail.
import { createHash } from 'node:crypto';
import { closeSync, lstatSync, openSync, readdirSync, readlinkSync, readSync } from 'node:fs';
import { join } from 'node:path';
import assert from 'node:assert/strict';

const block = Buffer.alloc(256 * 1024);
const other = Buffer.alloc(block.length);
function digest(path) {
  const fd = openSync(path, 'r');
  const hash = createHash('sha256');
  try {
    let n;
    while ((n = readSync(fd, block)) > 0) hash.update(block.subarray(0, n));
    return hash.digest('hex');
  } finally {
    closeSync(fd);
  }
}

export function manifest(root, { times = false } = {}) {
  const entries = new Map();
  function visit(parent) {
    for (const name of readdirSync(join(root, parent)).sort()) {
      const key = parent ? parent + '/' + name : name;
      const file = join(root, key),
        stat = lstatSync(file);
      if (stat.isSymbolicLink()) {
        entries.set(key, { kind: 'link', target: readlinkSync(file) });
      } else if (stat.isDirectory()) {
        entries.set(key, { kind: 'directory' });
        visit(key);
      } else {
        assert(stat.isFile(), 'unexpected file type ' + key);
        entries.set(key, {
          kind: 'file',
          size: stat.size,
          sha256: digest(file),
          ...(times ? { mtime: Math.round(stat.mtimeMs) } : {}),
        });
      }
    }
  }
  visit('');
  return entries;
}

export function compare(expected, actual) {
  const differences = [];
  for (const [key, before] of expected) {
    const after = actual.get(key);
    if (!after) differences.push({ key, issue: 'missing', before });
    else if (Object.keys(before).some(k => before[k] !== after[k]))
      differences.push({ key, issue: 'changed', before, after });
  }
  for (const key of actual.keys()) if (!expected.has(key)) differences.push({ key, issue: 'unexpected' });
  if (differences.length) {
    const error = new Error(
      `${differences.length} manifest differences: ${JSON.stringify(differences.slice(0, 5))}`,
    );
    error.differences = differences;
    throw error;
  }
}

export function verifyCopy(before, source, destination, options) {
  compare(before, manifest(source, options));
  compare(before, manifest(destination, options));
  for (const [key, item] of before) {
    if (item.kind !== 'file') continue;
    const a = openSync(join(source, key), 'r');
    try {
      const b = openSync(join(destination, key), 'r');
      try {
        let n;
        do {
          n = readSync(a, block);
          assert.equal(n, readSync(b, other), 'different length ' + key);
          assert.equal(block.compare(other, 0, n, 0, n), 0, 'different bytes ' + key);
        } while (n);
      } finally {
        closeSync(b);
      }
    } finally {
      closeSync(a);
    }
  }
}

export function summary(entries) {
  const files = [...entries.values()].filter(x => x.kind === 'file');
  return {
    entries: entries.size,
    files: files.length,
    bytes: files.reduce((sum, x) => sum + x.size, 0),
    digest: createHash('sha256')
      .update(JSON.stringify([...entries]))
      .digest('hex'),
  };
}
