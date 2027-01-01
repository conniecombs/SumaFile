// Build a local seven-plan rehearsal from real file trees. The synthetic
// worker row models an attempted patch rejected on price. All delivered
// bodies contain actual Brotli replacements.
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { cp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { brotliCompressSync } from 'node:zlib';
import { installerLists } from '../lib/updater-components.mjs';
import { costs } from '../lib/updater-measurement-costs.mjs';
import { compare, readTrees } from '../measure-updater-inventories.mjs';

const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const encode = data => Buffer.from(JSON.stringify(data));
const app = 'SumaFile.exe';

export async function setupRehearsal({ root, payload, extra }) {
  const dir = join(root, 'measure');
  await mkdir(dir);
  const tree = i => join(dir, 'tree-' + i);
  const save = (name, bytes) => writeFile(join(dir, name), Buffer.isBuffer(bytes) ? bytes : encode(bytes));
  await cp(payload, tree(0), { recursive: true });
  await cp(extra, join(tree(0), 'plugins/.sumafile-setup'), { recursive: true });
  for (let i = 1; i < 7; i++) await cp(tree(0), tree(i), { recursive: true });

  const sources = [], direct = [];
  const [candidate] = await readTrees([tree(0)]);
  for (const version of ['0.8.0', '0.8.2', '0.8.5']) {
    const old = join(root, version);
    await cp(tree(0), old, { recursive: true });
    await writeFile(join(old, app), Buffer.alloc(128 * 1024, version));
    const optional = join(old, 'plugins/.sumafile-setup');
    const file = join(optional, 'bundled.json');
    const { plugins } = JSON.parse(await readFile(file));
    const missing = 'com.sumafile.intelligentautotagger';
    await rm(join(optional, missing), { recursive: true });
    await writeFile(file, encode({ plugins: plugins.filter(row => row.id !== missing) }));
    const lists = installerLists();
    const [baseline] = await readTrees([old], [lists]);
    sources.push({ version, setupSha256: hash(version), files: baseline.files, lists });
    direct.push({ baseline, ...compare(baseline, candidate) });
  }
  const scan = { format: 2, candidate, direct, full: candidate.bytes };
  await save('inventories.json', scan);
  await save('rescan.json', scan);

  const entries = new Map(), full = [];
  for (const { path, bytes } of candidate.files) {
    const body = brotliCompressSync(await readFile(join(tree(0), path)));
    const entry = { Path: path, Codec: 'br-v1', Length: body.length, Sha256: hash(body),
      BaseLength: 0, BaseSha256: null };
    entries.set(path, { body, entry });
    const wholeCost = body.length + encode(entry).length;
    full.push({ path, bytes, wholeCost, selectedCost: wholeCost, choice: 'whole', decoderRuns: 0,
      patchCost: null, decodeMs: null, worker: null });
  }
  const measurements = direct.map(({ baseline, changed, added }) => {
    const files = full.filter(row => changed.includes(row.path) || added.includes(row.path))
      .map(row => row.path !== app ? row : { ...row, patchCost: row.wholeCost, decoderRuns: 1,
        decodeMs: 1, worker: { cpuMs: 0, peakWorkingSetBytes: 4096 } });
    return { baseline: baseline.sha256, files, ...costs(files) };
  });
  await save('measurements.json', { format: 2, releaseQualified: false, reconstructed: true,
    generation: hash('worker'), sha256: candidate.sha256, full, fullCost: costs(full).wholeCost, direct: measurements });
  const plans = [], samples = [];
  for (let i = 0; i < 7; i++) {
    const kind = !i ? 'full' : i % 2 ? 'whole' : 'delta';
    const source = measurements[Math.floor((i - 1) / 2)];
    const base = source?.baseline ?? null;
    const rows = (source?.files ?? full).map(row => entries.get(row.path));
    const body = Buffer.concat(rows.map(row => row.body));
    await save('body-' + i + '.bin', body);
    plans.push({ Kind: kind, Base: base, Length: body.length, Sha256: hash(body), Entries: rows.map(row => row.entry) });
    samples.push({ kind, base, bodyBytes: body.length, entries: rows.length, reused: full.length - rows.length,
      decoderRuns: 0, restoreMs: 1, workerCpuMs: 0, workerPeakBytes: 0 });
  }
  await save('reconstruction.json', samples);
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const index = encode({ Format: 'sumafile/distribution-rehearsal/v1', Target: hash(encode(scan)), Plans: plans });
  await save('replay.spki', publicKey.export({ type: 'spki', format: 'der' }));
  await save('replay.json', index);
  await save('replay.sig', sign('sha256', index, { key: privateKey, dsaEncoding: 'ieee-p1363' }));
  return { sources, dir, fullCost: costs(full).wholeCost, index: hash(index) };
}
