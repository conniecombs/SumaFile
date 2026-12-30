// Independently inspect a completed, local distribution rehearsal. The test
// key is supplied with the run. It conveys no release publisher identity.
import assert from 'node:assert/strict';
import { createHash, createPublicKey, verify } from 'node:crypto';
import { lstat, open } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { brotliDecompressSync } from 'node:zlib';
import { readTrees } from './measure-updater-inventories.mjs';
import { validateMeasurements } from './lib/updater-measurement-costs.mjs';

const mib = 1024 * 1024;
const digest = data => createHash('sha256').update(data).digest('hex');
const parse = bytes => JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/u, ''));

function unchanged(stat, current) {
  for (const key of ['dev', 'ino', 'size', 'mtimeNs', 'ctimeNs', 'nlink'])
    assert.equal(current[key], stat[key], 'Changed rehearsal file');
}

async function ordinary(observed, file, limit, inspect) {
  const stat = await lstat(file, { bigint: true });
  assert.ok(stat.isFile() && stat.nlink === 1n && stat.size <= limit, 'Unexpected rehearsal file');
  const handle = await open(file, 'r');
  try {
    unchanged(stat, await handle.stat({ bigint: true }));
    const result = await inspect(handle);
    unchanged(stat, await lstat(file, { bigint: true }));
    observed.push([file, stat]);
    return result;
  } finally {
    await handle.close();
  }
}

// The restored trees and the local signature alone cannot show that the
// fallback still decodes. Check one bounded entry at a time. All non-patch
// entries in direct plans must match their counterpart in the full plan.
function checkFallback(compressed, target) {
  let decoded;
  try {
    decoded = brotliDecompressSync(compressed, { info: true, maxOutputLength: target.bytes });
  } catch (cause) {
    throw new Error('Invalid or oversized Brotli fallback: ' + target.path, { cause });
  }
  assert.equal(decoded.engine.bytesWritten, compressed.length, 'Unexpected Brotli suffix: ' + target.path);
  assert.equal(decoded.buffer.length, target.bytes, 'Fallback output size differs: ' + target.path);
  assert.equal(digest(decoded.buffer), target.sha256, 'Fallback output digest differs: ' + target.path);
}

async function checkBody(observed, file, plan, targets) {
  await ordinary(observed, file, 2 ** 31, async handle => {
    assert.equal((await handle.stat()).size, plan.Length, 'Body length differs');
    const hash = createHash('sha256');
    const buffer = Buffer.alloc(1024 * 1024);
    let total = 0;
    for (const part of plan.Entries) {
      assert.ok(Number.isSafeInteger(part.Length) && part.Length >= 0 && part.Length <= 64 * mib);
      const content = createHash('sha256');
      const fallback = plan.Kind === 'full' && part.Codec === 'br-v1' ? Buffer.alloc(part.Length) : null;
      let remaining = part.Length;
      while (remaining > 0) {
        const { bytesRead } = await handle.read(buffer, 0, Math.min(remaining, buffer.length), null);
        assert.ok(bytesRead, 'Truncated entry');
        const chunk = buffer.subarray(0, bytesRead);
        hash.update(chunk);
        content.update(chunk);
        if (fallback) chunk.copy(fallback, part.Length - remaining);
        remaining -= bytesRead;
        total += bytesRead;
      }
      assert.equal(content.digest('hex'), part.Sha256, 'Entry digest differs');
      if (fallback) checkFallback(fallback, targets.get(part.Path));
    }
    assert.equal(total, plan.Length, 'Unexpected body suffix');
    assert.equal(hash.digest('hex'), plan.Sha256, 'Body digest differs');
  });
}

// DeltaBlocks prices each serialized PilotChunk plus its body. Read the
// original UTF-8 representation so .NET escaping in a path costs exactly
// what was signed. Only Path can contain arbitrary text in this flat record.
function entrySizes(raw) {
  const chunks = raw.toString('utf8').matchAll(/\{"Path":"(?:\\.|[^"\\])*",[^{}]*\}/gu);
  return entry => {
    const next = chunks.next();
    if (!entry) return assert.ok(next.done, 'Surplus signed entry');
    assert.ok(!next.done, 'Missing signed entry');
    const [encoded] = next.value;
    assert.deepEqual(JSON.parse(encoded), entry, 'Different serialized entry');
    return Buffer.byteLength(encoded);
  };
}

function checkPlan(i, plan, sample, scan, costs, evidence) {
  const priorIndex = Math.floor((i - 1) / 2);
  const kind = !i ? 'full' : i % 2 ? 'whole' : 'delta';
  const baseline = scan.direct[priorIndex]?.baseline;
  const before = new Map(baseline?.files.map(f => [f.path, f]));
  const files = !i ? costs.full : costs.direct[priorIndex].files;
  assert.equal(plan.Kind, kind);
  assert.equal(plan.Base, baseline?.sha256 ?? null);
  assert.equal(plan.Entries.length, files.length);
  let runs = 0;
  for (const [j, row] of files.entries()) {
    const entry = plan.Entries[j];
    assert.equal(entry.Path, row.path, 'Changed files differ');
    const patch = kind === 'delta' && row.choice === 'delta';
    const codec = patch ? row.bytes > 8 * mib ? 'zstd-blocks-v1' : 'zstd-dict-v1' :
      row.choice === 'raw' ? 'raw' : 'br-v1';
    assert.equal(entry.Codec, codec, 'Unverified codec selection');
    if (patch) runs += row.decoderRuns;
    const base = patch ? before.get(row.path) : null;
    assert.equal(entry.BaseLength, base?.bytes ?? 0);
    assert.equal(entry.BaseSha256, base?.sha256 ?? null);
    const overhead = evidence.size(entry);
    if (codec === 'raw') {
      assert.equal(entry.Length, row.bytes);
      assert.equal(entry.Sha256, evidence.target.get(row.path).sha256);
    } else {
      assert.ok(entry.Length > 0 && entry.Length <= Math.max(8 * mib, row.bytes) + 65536);
      assert.equal(entry.Length + overhead, patch ? row.patchCost : row.wholeCost, 'Signed entry price differs');
    }
    if (!i) evidence.whole.set(row.path, entry);
    else if (!patch) assert.deepEqual(entry, evidence.whole.get(row.path), 'Whole entry differs from full');
  }
  assert.equal(sample.kind, kind);
  assert.equal(sample.base, plan.Base);
  assert.equal(sample.bodyBytes, plan.Length);
  assert.equal(sample.entries, files.length);
  assert.equal(sample.reused, scan.candidate.files.length - files.length);
  assert.equal(sample.decoderRuns, runs);
  assert.ok(Number.isFinite(sample.restoreMs) && sample.restoreMs > 0);
  assert.ok(Number.isFinite(sample.workerCpuMs) && sample.workerCpuMs >= 0);
  assert.ok(Number.isSafeInteger(sample.workerPeakBytes) && (runs ?
    sample.workerPeakBytes > 0 && sample.workerPeakBytes <= 128 * mib :
    sample.workerPeakBytes === 0 && sample.workerCpuMs === 0));
}

export async function checkReconstruction(dir, pending = false) {
  return (await readVerifiedReconstruction(dir, pending)).report;
}

// Consumers that price a component selection need the exact verified inputs.
// Do not reopen a potentially different measurement after checking the trees.
export async function readVerifiedReconstruction(dir, pending = false) {
  assert.ok(dir && !/^[\\/]{2}/u.test(dir), 'Expected a local rehearsal folder');
  const root = path.resolve(dir);
  assert.notEqual(root, path.dirname(root), 'Refusing a volume root');
  const parents = [], observed = [];
  for (let parent = root; parent !== path.dirname(parent); parent = path.dirname(parent))
    parents.push(parent);
  for (const parent of parents.reverse())
    assert.ok((await lstat(parent)).isDirectory(), 'Linked rehearsal folder');
  const get = (name, max = 16 * mib) => ordinary(observed, path.join(root, name), max, f => f.readFile());
  const bytes = await get('inventories.json');
  const scan = parse(bytes);
  const { scan: timing, ...first } = scan;
  const { scan: rescanTiming, ...last } = parse(await get('rescan.json'));
  assert.deepEqual(first, last, 'Input inventories changed');
  const costs = parse(await get(pending ? 'measurements.pending' : 'measurements.json'));
  validateMeasurements(scan, costs);
  // Same output limits as DistributionArchive and PilotInventory.MaxFile.
  assert.ok(scan.candidate.files.length <= 4096 && scan.candidate.bytes <= 1024 * mib &&
    scan.candidate.files.every(file => file.bytes <= 64 * mib), 'Distribution exceeds rehearsal limits');
  assert.equal(costs.reconstructed, true);
  const signature = await get('replay.sig', 64);
  const keyBytes = await get('replay.spki', 256);
  const key = createPublicKey({ key: keyBytes, type: 'spki', format: 'der' });
  assert.equal(key.asymmetricKeyDetails?.namedCurve, 'prime256v1');
  const raw = await get('replay.json', 8 * mib);
  assert.ok(verify('sha256', raw, { key, dsaEncoding: 'ieee-p1363' }, signature), 'Invalid rehearsal signature');
  const index = parse(raw);
  assert.equal(index.Format, 'sumafile/distribution-rehearsal/v1');
  assert.equal(index.Target, digest(bytes), 'Wrong inventory binding');
  const samples = parse(await get('reconstruction.json'));
  assert.equal(index.Plans.length, 7);
  assert.equal(samples.length, 7);
  const metadata = raw.length + signature.length + bytes.length;
  const results = [];
  const evidence = { size: entrySizes(raw), whole: new Map(),
    target: new Map(scan.candidate.files.map(f => [f.path, f])) };
  for (const [i, plan] of index.Plans.entries()) {
    checkPlan(i, plan, samples[i], scan, costs, evidence);
    await checkBody(observed, path.join(root, 'body-' + i + '.bin'), plan, evidence.target);
    results.push({ ...samples[i], totalBytes: metadata + plan.Length });
  }
  evidence.size();
  const trees = await readTrees(results.map((_, i) => path.join(root, 'tree-' + i)));
  for (const [i, tree] of trees.entries())
    assert.deepEqual(tree, scan.candidate, 'Reconstructed tree ' + i + ' differs');
  for (const [file, stat] of observed) unchanged(stat, await lstat(file, { bigint: true }));
  const report = {
    format: 1, releaseQualified: false, scope: 'Local rehearsal with an ephemeral key',
    key: digest(keyBytes), index: digest(raw), candidate: scan.candidate.sha256,
    files: scan.candidate.files.length, metadata, results,
  };
  return { report, scan, measurements: costs, plans: index.Plans };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [directory, option, ...rest] = process.argv.slice(2);
  if (rest.length || (option && option !== '--pending')) throw new Error('Expected a measurement directory');
  console.log(JSON.stringify(await checkReconstruction(directory, option === '--pending'), null, 2));
}
