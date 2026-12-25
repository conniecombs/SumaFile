// Read-only measurements of two already extracted, independently verified trees.
// This reports raw file bytes. It grants no installation or reuse authority.
import { createHash } from 'node:crypto';
import { lstat, open, readdir } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const digest = () => createHash('sha256');

function same(a, b) {
  return ['dev', 'ino', 'size', 'mtimeNs', 'ctimeNs', 'nlink'].every(k => a[k] === b[k]);
}

async function inventory(root) {
  const rows = [];
  const stat = (file) => lstat(file, { bigint: true });
  async function visit(file, name) {
    const before = await stat(file);
    if (before.isDirectory()) {
      const entries = (await readdir(file)).sort();
      const names = new Set();
      for (const leaf of entries) {
        const folded = leaf.toUpperCase();
        if (names.has(folded) || /[\\:]|[. ]$/.test(leaf)) throw new Error('Ambiguous path: ' + leaf);
        names.add(folded);
        await visit(path.join(file, leaf), name ? name + '/' + leaf : leaf);
      }
    } else if (name && before.isFile() && before.nlink === 1n) {
      const handle = await open(file, 'r');
      try {
        if (!same(before, await handle.stat({ bigint: true }))) throw new Error('Changed input: ' + name);
        const hash = digest();
        let size = 0;
        for await (const chunk of handle.createReadStream({ autoClose: false })) {
          size += chunk.length;
          hash.update(chunk);
        }
        if (BigInt(size) !== before.size) throw new Error('Short or growing input: ' + name);
        rows.push({ path: name, bytes: size, sha256: hash.digest('hex') });
      } finally {
        await handle.close();
      }
    } else {
      throw new Error('Expected ordinary, unlinked files in a directory: ' + file);
    }
    if (!same(before, await stat(file))) throw new Error('Changed input: ' + file);
  }
  await visit(root, '');
  if (!rows.length) throw new Error('Empty inventory: ' + root);
  const bytes = rows.reduce((sum, row) => sum + row.bytes, 0);
  if (!Number.isSafeInteger(bytes)) throw new Error('Inventory too large');
  return { sha256: digest().update(JSON.stringify(rows)).digest('hex'), bytes, files: rows };
}

export async function measureInventories(source, target) {
  const roots = [source, target].map(input => {
    if (!input || input.startsWith('\\\\') || input.startsWith('//')) throw new Error('Expected local directories');
    const resolved = path.resolve(input);
    if (resolved === path.parse(resolved).root) throw new Error('Refusing a volume root');
    return resolved;
  });
  for (const [a, b] of [roots, [...roots].reverse()]) {
    const relative = path.relative(a, b);
    if (!relative || (!path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep)))
      throw new Error('Expected separate inventory directories');
    for (let dir = a; dir !== path.dirname(dir); dir = path.dirname(dir)) {
      if ((await lstat(dir)).isSymbolicLink()) throw new Error('Linked directory: ' + dir);
    }
  }
  const baseline = await inventory(roots[0]);
  const candidate = await inventory(roots[1]);
  const prior = new Map(baseline.files.map(file => [file.path, file]));
  const reused = [], changed = [], added = [];
  let identical = 0;
  for (const file of candidate.files) {
    const old = prior.get(file.path);
    prior.delete(file.path);
    if (!old) added.push(file.path);
    else if (old.sha256 !== file.sha256 || old.bytes !== file.bytes) changed.push(file.path);
    else {
      identical += file.bytes;
      reused.push(file.path);
    }
  }
  return {
    format: 1, unit: 'uncompressed file bytes', baseline, candidate,
    full: candidate.bytes, identical, wholeFile: candidate.bytes - identical,
    reused, changed, added, removed: [...prior.keys()],
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (process.argv.length !== 4) throw new Error('Supply the extracted baseline and candidate folders.');
  const start = performance.now();
  const cpu = process.cpuUsage();
  const result = await measureInventories(...process.argv.slice(2));
  const { user, system } = process.cpuUsage(cpu);
  const scan = { wallMs: performance.now() - start, cpuMs: (user + system) / 1000,
    processPeakRssKiB: process.resourceUsage().maxRSS };
  console.log(JSON.stringify({ ...result, scan }, null, 2));
}
