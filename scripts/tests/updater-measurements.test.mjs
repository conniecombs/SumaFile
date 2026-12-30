import assert from 'node:assert/strict';
import { test } from 'node:test';
import { compare, inventoryOf } from '../measure-updater-inventories.mjs';
import { selectionCosts } from '../lib/updater-measurement-costs.mjs';
import { summarize } from '../summarize-updater-measurements.mjs';

function fixture(hostBytes = 131072) {
  const entry = (path, bytes, id) => ({ path, bytes, sha256: id.repeat(64) });
  const host = entry('app.exe', hostBytes, 'a');
  const plugin = entry('plugins/example/plugin.dll', 9000000, 'b');
  const candidate = inventoryOf([host, plugin]);
  const predecessors = ['1', '2', '3'].map(id => inventoryOf([entry(host.path, host.bytes, id)]));
  const scan = {
    format: 2, candidate, full: candidate.bytes, scan: { wallMs: 10 },
    direct: predecessors.map(baseline => ({ baseline, ...compare(baseline, candidate) })),
  };
  const full = [
    { path: host.path, bytes: host.bytes, wholeCost: 1000, selectedCost: 1000, choice: 'whole' },
    { path: plugin.path, bytes: plugin.bytes, wholeCost: plugin.bytes, selectedCost: plugin.bytes, choice: 'raw' },
  ].map(file => ({ ...file, patchCost: null, worker: null, decodeMs: null }));
  const measured = {
    format: 1, releaseQualified: false, generation: 'a'.repeat(64), sha256: candidate.sha256, full,
    fullCost: plugin.bytes + 1000,
    direct: predecessors.map(tree => ({
      baseline: tree.sha256, wholeFile: candidate.bytes, wholeCost: 1000 + plugin.bytes,
      selectedCost: 800 + plugin.bytes, attempted: 1, chosen: 1, rawBytes: plugin.bytes,
      files: [{ ...full[0], patchCost: 800, selectedCost: 800, choice: 'delta', decodeMs: 12,
        worker: { cpuMs: 7, peakWorkingSetBytes: 128 } }, { ...full[1] }],
    })),
  };
  const installer = {
    ...structuredClone(scan), format: 3, selections: [false, true].map(include => {
      const target = include ? candidate : inventoryOf([host]);
      return {
        selected: include ? ['com.sumafile.example'] : [], candidateSha256: target.sha256,
        full: target.bytes, files: target.files.length,
        direct: predecessors.map(tree => ({
          baselineSha256: tree.sha256, selected: [], identical: 0, wholeFile: target.bytes,
          reusedFiles: 0, changedFiles: 1, addedFiles: include ? 1 : 0, removedFiles: 0,
        })),
      };
    }),
  };
  const maps = [...predecessors, candidate].map((tree, i) => ({
    Sha256: tree.sha256, Version: '0.8.' + i,
    FileCounts: { MainFeature: 1, ...(i === 3 ? { Example: 1 } : {}) },
    Files: { [host.path]: 'MainFeature', ...(i === 3 ? { [plugin.path]: 'Example' } : {}) },
  }));
  return [scan, { ...structuredClone(scan), scan: { wallMs: 30 } }, measured, installer, maps];
}

test('verified file costs support feature subsets with an older baseline missing the plugin', () => {
  const inputs = fixture();
  const portable = summarize(...inputs.slice(0, 3));
  assert.equal(portable.releaseQualified, false);
  assert.equal(portable.direct.length, 3);
  assert.equal(portable.direct[2].selectedCost, 9000800);
  const result = summarize(...inputs);
  assert.equal(result.selections.length, 2);
  assert.equal(result.selections[0].fullCost, 1000);
  assert.equal(result.selections[0].direct[2].selectedCost, 800);
  assert.equal(result.selections[1].direct[0].selectedCost, 9000800);
  assert.equal(result.selections[1].fullCost, portable.fullCost);
});

test('a feature selection cannot depend on a patch base outside the selected predecessor', () => {
  const [scan, , measured] = fixture();
  const price = selectionCosts(measured);
  const { candidate, direct } = scan;
  assert.equal(price.direct(0, compare(direct[0].baseline, candidate)).chosen, 1);
  assert.throws(() => price.direct(0, compare(inventoryOf([]), candidate)), /uninstalled patch base/);
});

test('inconsistent totals, paths, worker evidence and unearned patch savings are rejected', () => {
  for (const change of [
    ([, rescan]) => { rescan.full--; },
    ([,, result]) => { result.fullCost--; },
    ([,, result]) => { result.direct[2].files[0].patchCost++; },
    ([,, result]) => { result.direct[0].files[0].worker = null; },
    ([,, result]) => { result.direct[0].files[1].bytes--; },
    ([,, result]) => { result.direct[1].files.reverse(); },
    ([,, result]) => { result.direct[1].baseline = result.direct[0].baseline; },
    ([,, result]) => { result.direct[0].files.pop(); },
    ([,, result]) => { result.releaseQualified = true; },
  ]) {
    const inputs = fixture();
    change(inputs);
    assert.throws(() => summarize(...inputs), assert.AssertionError);
  }
});

test('segmented measurements account for every decoder including the eligible tail', () => {
  for (const tail of [0, 131071, 131072, 1048575]) {
    const [scan, rescan, measured] = fixture(9 * 1048576 + tail);
    measured.format = 2;
    for (const file of measured.full) {
      file.decoderRuns = 0;
      file.choice = 'whole';
    }
    for (const row of measured.direct) {
      row.files[0].decoderRuns = 9 + Number(tail >= 131072);
      row.files[1] = { ...measured.full[1] };
      row.rawBytes = 0;
    }
    const validate = () => summarize(scan, rescan, measured);
    assert.equal(validate().measurementFormat, 2);
    measured.direct[1].files[0].decoderRuns--;
    assert.throws(validate, /decoder count/u);
    measured.direct[1].files[0].decoderRuns++;
    measured.direct[2].files[0].worker.peakWorkingSetBytes = 128 * 1048576 + 1;
    assert.throws(validate, /worker result/u);
  }
});

test('compiled MSI ownership must corroborate every selection and predecessor', () => {
  for (const change of [
    ([,,, report]) => { report.selections.pop(); },
    ([,,, report]) => { report.selections.reverse(); },
    ([,,, report]) => { report.selections[1].direct[2].addedFiles = 0; },
    ([,,, report]) => { report.selections[0].candidateSha256 = report.candidate.sha256; },
    ([,,,, maps]) => { maps[3].Files['app.exe'] = 'Example'; },
    ([,,,, maps]) => { maps[2].FileCounts.MainFeature = 3; },
  ]) {
    const inputs = fixture();
    change(inputs);
    assert.throws(() => summarize(...inputs), assert.AssertionError);
  }
});
