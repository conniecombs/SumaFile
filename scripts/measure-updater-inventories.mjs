// Read-only measurements of already extracted, independently verified trees.
// This reports raw file bytes. It grants no installation or reuse authority.
import { createHash } from 'node:crypto';
import { lstat, open, readdir } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { installerComponents, installerLists } from './lib/updater-components.mjs';

const digest = () => createHash('sha256');
const unit = 'uncompressed file bytes';
const stat = file => lstat(file, { bigint: true });

function same(a, b) {
  return ['dev', 'ino', 'size', 'mtimeNs', 'ctimeNs', 'nlink'].every(k => a[k] === b[k]);
}

async function inventory(root, observed, lists) {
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
        // Parse only requested metadata from the same bytes we hash.
        const chunks = lists?.has(name) ? [] : null;
        let size = 0;
        for await (const chunk of handle.createReadStream({ autoClose: false })) {
          size += chunk.length;
          if (chunks && size > 1024 * 1024) throw new Error('Oversized installer list: ' + name);
          chunks?.push(chunk);
          hash.update(chunk);
        }
        if (BigInt(size) !== before.size) throw new Error('Short or growing input: ' + name);
        if (chunks) lists.set(name, JSON.parse(Buffer.concat(chunks).toString('utf8')));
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
  return inventoryOf(rows);
}

export function inventoryOf(rows) {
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

export async function readTrees(inputs, lists) {
  const observed = [], trees = [];
  for (const root of separateRoots(inputs)) {
    const parents = [];
    for (let dir = root; dir !== path.dirname(dir); dir = path.dirname(dir)) parents.push(dir);
    for (const dir of parents.reverse()) {
      if ((await stat(dir)).isSymbolicLink()) throw new Error('Linked directory: ' + dir);
    }
    trees.push(await inventory(root, observed, lists?.[trees.length]));
  }
  // A writer could change an earlier input while a later tree is being read.
  // Check each directory before its descendants and emit no partial report.
  for (const [file, before] of observed) {
    if (!same(before, await stat(file))) throw new Error('Changed input: ' + file);
  }
  return trees;
}

export function compare(baseline, candidate) {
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

async function directReport(sources, target, lists) {
  if (!Array.isArray(sources) || sources.length !== 3) throw new Error('Expected three baseline folders');
  const baselines = await readTrees([...sources, target], lists);
  const candidate = baselines.pop();
  if (new Set(baselines.map(tree => tree.sha256)).size !== baselines.length)
    throw new Error('Expected three distinct baseline inventories');
  // Direct deliveries share one candidate. Never count bytes from another
  // baseline or require installing an intermediate release.
  const direct = baselines.map(baseline => ({ baseline, ...compare(baseline, candidate) }));
  return { format: 2, unit, candidate, full: candidate.bytes, direct };
}

export async function measureDirectInventories(sources, target) {
  return directReport(sources, target);
}

// Project selections from the same four scans. A plugin added in this release
// has no baseline files, even when selected for the candidate.
export async function measureInstallerSelections(sources, target) {
  const lists = Array.from({ length: 4 }, installerLists);
  const report = await directReport(sources, target, lists);
  const { pin } = await import('./lib/plugin-inputs.mjs');
  const ids = Object.keys(pin.versions).sort();
  const candidate = installerComponents(report.candidate.files, lists.at(-1), ids, { requireAll: true });
  const baselines = report.direct.map((row, i) => installerComponents(row.baseline.files, lists[i], ids));
  return { ...report, format: 3, selections: projectSelections(ids, candidate, baselines) };
}

// Signed candidate checks use the same projection on the independently
// replayed historical catalogs. Only already validated components enter here.
export function projectSelections(ids, candidate, baselines, price) {
  const selections = [];
  for (let mask = 0; mask < 2 ** ids.length; mask++) {
    const selected = ids.filter((_, index) => mask & (1 << index));
    const next = inventoryOf(candidate.filesFor(selected));
    const direct = baselines.map((previous, i) => {
      const base = inventoryOf(previous.filesFor(selected));
      const change = compare(base, next);
      return {
        baselineSha256: base.sha256, selected: selected.filter(id => previous.ids.has(id)),
        identical: change.identical, wholeFile: change.wholeFile,
        reusedFiles: change.reused.length, changedFiles: change.changed.length,
        addedFiles: change.added.length, removedFiles: change.removed.length,
        ...price?.direct(i, change, { base, next }),
      };
    });
    const entry = { selected, candidateSha256: next.sha256, full: next.bytes, files: next.files.length, direct };
    if (price) entry.fullCost = price.fullCost(next);
    selections.push(entry);
  }
  return selections;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const args = process.argv.slice(2);
  const direct = args[0] === '--direct' ? measureDirectInventories
    : args[0] === '--selections' ? measureInstallerSelections : null;
  if (args.length !== (direct ? 5 : 2))
    throw new Error('Supply a baseline and candidate, or --direct / --selections followed by three baselines and a candidate.');
  const start = performance.now();
  const cpu = process.cpuUsage();
  const result = direct ? await direct(args.slice(1, 4), args[4]) : await measureInventories(...args);
  const { user, system } = process.cpuUsage(cpu);
  const scan = { wallMs: performance.now() - start, cpuMs: (user + system) / 1000,
    processPeakRssKiB: process.resourceUsage().maxRSS };
  console.log(JSON.stringify({ ...result, scan }, null, 2));
}
