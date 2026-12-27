// Read-only measurements of already extracted, independently verified trees.
// This reports raw file bytes. It grants no installation or reuse authority.
import { createHash } from 'node:crypto';
import { lstat, open, readdir } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const digest = () => createHash('sha256');
const unit = 'uncompressed file bytes';
const stat = file => lstat(file, { bigint: true });

function same(a, b) {
  return ['dev', 'ino', 'size', 'mtimeNs', 'ctimeNs', 'nlink'].every(k => a[k] === b[k]);
}

async function inventory(root, observed) {
  const rows = [];
  async function visit(file, name) {
    const before = await stat(file);
    observed.push([file, before]);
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

function separateRoots(inputs) {
  const roots = inputs.map(input => {
    if (typeof input !== 'string' || !input || /^[\\/]{2}/u.test(input)) throw new Error('Expected local directories');
    const resolved = path.resolve(input);
    if (resolved === path.parse(resolved).root) throw new Error('Refusing a volume root');
    return resolved;
  });
  for (const [i, root] of roots.entries()) {
    for (const [j, other] of roots.entries()) {
      if (i === j) continue;
      const relative = path.relative(root, other);
      if (!path.isAbsolute(relative) && relative !== '..' && !relative.startsWith('..' + path.sep))
        throw new Error('Expected separate inventory directories');
    }
  }
  return roots;
}

async function readTrees(inputs) {
  const observed = [], trees = [];
  for (const root of separateRoots(inputs)) {
    const parents = [];
    for (let dir = root; dir !== path.dirname(dir); dir = path.dirname(dir)) parents.push(dir);
    for (const dir of parents.reverse()) {
      if ((await stat(dir)).isSymbolicLink()) throw new Error('Linked directory: ' + dir);
    }
    trees.push(await inventory(root, observed));
  }
  // A writer could change an earlier input while a later tree is being read.
  // Check each directory before its descendants and emit no partial report.
  for (const [file, before] of observed) {
    if (!same(before, await stat(file))) throw new Error('Changed input: ' + file);
  }
  return trees;
}

function compare(baseline, candidate) {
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
    identical, wholeFile: candidate.bytes - identical,
    reused, changed, added, removed: [...prior.keys()],
  };
}

export async function measureInventories(source, target) {
  const [baseline, candidate] = await readTrees([source, target]);
  return { format: 1, unit, baseline, candidate, full: candidate.bytes, ...compare(baseline, candidate) };
}

export async function measureDirectInventories(sources, target) {
  if (!Array.isArray(sources) || sources.length !== 3) throw new Error('Expected three baseline folders');
  const baselines = await readTrees([...sources, target]);
  const candidate = baselines.pop();
  if (new Set(baselines.map(tree => tree.sha256)).size !== baselines.length)
    throw new Error('Expected three distinct baseline inventories');
  // Direct deliveries share one candidate. Never count bytes from another
  // baseline or require installing an intermediate release.
  const direct = baselines.map(baseline => ({ baseline, ...compare(baseline, candidate) }));
  return { format: 2, unit, candidate, full: candidate.bytes, direct };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const args = process.argv.slice(2);
  const direct = args[0] === '--direct';
  if (args.length !== (direct ? 5 : 2))
    throw new Error('Supply a baseline and candidate, or --direct followed by three baselines and a candidate.');
  const start = performance.now();
  const cpu = process.cpuUsage();
  const result = direct ? await measureDirectInventories(args.slice(1, 4), args[4]) : await measureInventories(...args);
  const { user, system } = process.cpuUsage(cpu);
  const scan = { wallMs: performance.now() - start, cpuMs: (user + system) / 1000,
    processPeakRssKiB: process.resourceUsage().maxRSS };
  console.log(JSON.stringify({ ...result, scan }, null, 2));
}
