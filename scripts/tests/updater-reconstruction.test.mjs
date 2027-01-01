import assert from 'node:assert/strict';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { link, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { brotliCompressSync } from 'node:zlib';
import { checkReconstruction } from '../check-updater-reconstruction.mjs';
import { costs } from '../lib/updater-measurement-costs.mjs';
import { compare, inventoryOf } from '../measure-updater-inventories.mjs';

const hash = value => createHash('sha256').update(value).digest('hex');
const encode = value => Buffer.from(JSON.stringify(value).replaceAll('é', '\\u00E9'));

async function rehearsal(t, encodeWhole = brotliCompressSync) {
  const parent = path.resolve(tmpdir());
  const dir = await mkdtemp(path.join(parent, 'sf-replay-'));
  t.after(async () => {
    assert.equal(path.dirname(dir), parent);
    assert.ok(path.basename(dir).startsWith('sf-replay-'));
    await rm(dir, { recursive: true, force: true });
  });
  const file = name => path.join(dir, name);
  const save = (name, data) => writeFile(file(name), Buffer.isBuffer(data) ? data : encode(data));
  const name = 'résumé{1}.txt';
  const target = Buffer.alloc(128 * 1024, 4);
  const inventory = bytes => inventoryOf([{ path: name, bytes: bytes.length, sha256: hash(bytes) }]);
  const candidate = inventory(target);
  const direct = [1, 2, 3].map(value => {
    const baseline = inventory(Buffer.alloc(target.length, value));
    return { baseline, ...compare(baseline, candidate) };
  });
  const scan = { format: 2, candidate, direct, full: target.length };
  await save('inventories.json', scan);
  await save('rescan.json', { ...scan, scan: { wallMs: 1 } });
  const body = encodeWhole(target);
  const chunk = { Path: name, Codec: 'br-v1', Length: body.length, Sha256: hash(body),
    BaseLength: 0, BaseSha256: null };
  const price = body.length + encode(chunk).length;
  const whole = { path: name, bytes: target.length, choice: 'whole', wholeCost: price, selectedCost: price,
    patchCost: null, decodeMs: null, worker: null, decoderRuns: 0 };
  // A successfully decoded patch that doesn't meet the selection threshold.
  const measured = { ...whole, patchCost: price, decodeMs: 1, decoderRuns: 1,
    worker: { cpuMs: 0, peakWorkingSetBytes: 4096 } };
  const report = { format: 2, releaseQualified: false, reconstructed: true, generation: hash('worker'),
    sha256: candidate.sha256, full: [whole], fullCost: price,
    direct: direct.map(({ baseline }) => ({ baseline: baseline.sha256, files: [measured], ...costs([measured]) })) };
  await save('measurements.json', report);
  const plans = [], samples = [];
  for (let i = 0; i < 7; ++i) {
    const kind = !i ? 'full' : i % 2 ? 'whole' : 'delta';
    const base = i ? direct[Math.floor((i - 1) / 2)].baseline.sha256 : null;
    plans.push({ Kind: kind, Base: base, Length: body.length, Sha256: hash(body), Entries: [{ ...chunk }] });
    samples.push({ kind, base, bodyBytes: body.length, entries: 1, reused: 0,
      decoderRuns: 0, restoreMs: 1, workerCpuMs: 0, workerPeakBytes: 0 });
    await save('body-' + i + '.bin', body);
    await mkdir(file('tree-' + i));
    await save('tree-' + i + '/' + name, target);
  }
  await save('reconstruction.json', samples);
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  await save('replay.spki', publicKey.export({ type: 'spki', format: 'der' }));
  const index = { Format: 'sumafile/distribution-rehearsal/v1', Target: hash(encode(scan)), Plans: plans };
  async function seal() {
    await save('replay.json', index);
    await save('replay.sig', sign('sha256', encode(index), { key: privateKey, dsaEncoding: 'ieee-p1363' }));
  }
  await seal();
  return { dir, save, file, report, index, samples, seal, name, body };
}

test('reconstruction counts actual signed bytes for seven deliveries including escaped names', async t => {
  const { dir, save, report, body } = await rehearsal(t);
  await save('measurements.pending', report);
  const result = await checkReconstruction(dir, true);
  assert.deepEqual(await checkReconstruction(dir), result);
  assert.equal(result.releaseQualified, false);
  assert.equal(result.results.length, 7);
  for (const sample of result.results) assert.equal(sample.totalBytes, body.length + result.metadata);
});

test('signed whole replacements must decode exactly even when saved output trees match', async t => {
  const altered = await rehearsal(t, bytes => brotliCompressSync(Buffer.alloc(bytes.length, 5)));
  await assert.rejects(checkReconstruction(altered.dir), /Fallback output digest differs/);
  const shortened = await rehearsal(t, bytes => brotliCompressSync(bytes.subarray(1)));
  await assert.rejects(checkReconstruction(shortened.dir), /Fallback output size differs/);
  const oversized = await rehearsal(t, bytes => brotliCompressSync(Buffer.alloc(bytes.length + 1)));
  await assert.rejects(checkReconstruction(oversized.dir), /Invalid or oversized Brotli fallback/);
  const extra = await rehearsal(t, bytes => Buffer.concat([brotliCompressSync(bytes), Buffer.from([0])]));
  await assert.rejects(checkReconstruction(extra.dir), /Unexpected Brotli suffix|Invalid or oversized Brotli fallback/);
});

test('reconstruction refuses changed inventory, signature, predecessor or signed path', async t => {
  const { dir, file, save, index, seal } = await rehearsal(t);
  const rescan = await readFile(file('rescan.json'));
  await save('rescan.json', {});
  await assert.rejects(checkReconstruction(dir), /Input inventories changed/);
  await save('rescan.json', rescan);
  await save('replay.sig', Buffer.alloc(64));
  await assert.rejects(checkReconstruction(dir), /Invalid rehearsal signature/);
  const prior = index.Plans[1];
  const original = prior.Base;
  prior.Base = index.Plans[3].Base;
  await seal();
  await assert.rejects(checkReconstruction(dir), assert.AssertionError);
  prior.Base = original;
  prior.Entries[0].Path = '../escape';
  await seal();
  await assert.rejects(checkReconstruction(dir), /Changed files differ/);
});

test('reconstruction rejects internally consistent accounting that contradicts the signed bytes', async t => {
  const { dir, save, report, samples } = await rehearsal(t);
  samples[4].decoderRuns = 1;
  await save('reconstruction.json', samples);
  await assert.rejects(checkReconstruction(dir), assert.AssertionError);
  samples[4].decoderRuns = 0;
  await save('reconstruction.json', samples);
  report.fullCost++;
  for (const row of [report.full[0], report.direct[0].files[0], ...report.direct]) {
    row.wholeCost++;
    row.selectedCost++;
  }
  await save('measurements.json', report);
  await assert.rejects(checkReconstruction(dir), /Signed entry price differs/);
});

test('reconstruction requires ordinary body files and complete independent output trees', async t => {
  const { dir, save, body, file, name } = await rehearsal(t);
  await save('body-6.bin', Buffer.alloc(body.length));
  await assert.rejects(checkReconstruction(dir), /Entry digest differs/);
  await save('body-6.bin', body);
  await save('tree-5/' + name, Buffer.from('wrong'));
  await assert.rejects(checkReconstruction(dir), /Reconstructed tree 5 differs/);
  await link(file('body-1.bin'), file('second-name'));
  await assert.rejects(checkReconstruction(dir), /Unexpected rehearsal file/);
});
