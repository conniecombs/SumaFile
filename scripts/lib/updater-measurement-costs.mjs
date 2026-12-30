// Independent accounting for the file measurements from ReleaseDeltaMeasurements.
// Keep the price and size checks aligned with DeltaBlocks and PilotDeltaWorker.
import assert from 'node:assert/strict';
import { compare, inventoryOf } from '../measure-updater-inventories.mjs';

const mib = 1024 * 1024;
const minimum = 128 * 1024;
const eligible = size => size >= minimum && size <= 8 * mib;
const large = size => size > 8 * mib && size <= 32 * mib;
const sum = (rows, key) => rows.reduce((total, row) => total + row[key], 0);
const digest = /^[a-f0-9]{64}$/u;
const byPath = rows => new Map(rows.map(file => [file.path, file]));

function checkTree(tree) {
  assert.ok(tree.files.length > 0 && byPath(tree.files).size === tree.files.length, 'Empty or duplicate file inventory');
  for (const file of tree.files) {
    assert.ok(typeof file.path === 'string' && file.path && digest.test(file.sha256), 'Invalid inventory entry');
    assert.ok(Number.isSafeInteger(file.bytes) && file.bytes >= 0, 'Invalid entry size');
  }
  assert.deepEqual(tree, inventoryOf(tree.files), 'Inventory digest or total changed');
}

function checkCost(format, file, target, prior, replacement) {
  assert.equal(file.path, target.path, 'Unexpected measured path');
  assert.equal(file.bytes, target.bytes, file.path);
  assert.ok(Number.isSafeInteger(file.wholeCost) && file.wholeCost >= 0, file.path);
  if (replacement) assert.equal(file.wholeCost, replacement.wholeCost, file.path);
  const raw = target.bytes === 0 || target.bytes > (format === 2 ? 32 : 8) * mib;
  if (raw) assert.equal(file.wholeCost, target.bytes, file.path);
  else assert.ok(file.wholeCost > 0, file.path);
  let choice = raw ? 'raw' : 'whole';
  const segmented = format === 2 && large(prior?.bytes) && large(target.bytes);
  let runs = 0;
  if (segmented || (eligible(prior?.bytes) && eligible(target.bytes))) {
    const overlap = Math.min(prior.bytes, target.bytes);
    runs = segmented ? Math.floor(overlap / mib) + Number(overlap % mib >= minimum) : 1;
    assert.ok(Number.isSafeInteger(file.patchCost) && file.patchCost > 0, 'Missing patch cost for ' + file.path);
    assert.ok(Number.isFinite(file.decodeMs) && file.decodeMs > 0 &&
      Number.isFinite(file.worker?.cpuMs) && file.worker.cpuMs >= 0 &&
      Number.isSafeInteger(file.worker.peakWorkingSetBytes) && file.worker.peakWorkingSetBytes > 0 &&
      file.worker.peakWorkingSetBytes <= 128 * mib,
    'Missing worker result for ' + file.path);
    if (file.patchCost * 100 <= file.wholeCost * 80) choice = 'delta';
  } else {
    assert.equal(file.patchCost, null, file.path);
    assert.equal(file.worker, null, file.path);
    assert.equal(file.decodeMs, null, file.path);
  }
  if (format === 2 || file.decoderRuns !== undefined)
    assert.equal(file.decoderRuns, runs, 'Unexpected decoder count for ' + file.path);
  assert.equal(file.choice, choice, 'Unexpected selection for ' + file.path);
  assert.equal(file.selectedCost, choice === 'delta' ? file.patchCost : file.wholeCost, file.path);
}

export function costs(rows) {
  return {
    wholeFile: sum(rows, 'bytes'),
    rawBytes: sum(rows.filter(row => row.choice === 'raw'), 'bytes'),
    wholeCost: sum(rows, 'wholeCost'), selectedCost: sum(rows, 'selectedCost'),
    attempted: rows.filter(row => row.patchCost !== null).length,
    chosen: rows.filter(row => row.choice === 'delta').length,
  };
}

// Call only after validateMeasurements. Changes for a component subset
// must still be represented by this predecessor's measured files. A newly
// selected file cannot borrow a dictionary from an uninstalled component.
export function selectionCosts(measured) {
  const full = byPath(measured.full);
  return {
    fullCost(target) {
      return sum(target.files.map(file => full.get(file.path)), 'wholeCost');
    },
    direct(index, diff) {
      const added = new Set(diff.added);
      const changes = new Set([...diff.changed, ...added]);
      const files = measured.direct[index].files.filter(file => changes.has(file.path));
      assert.equal(files.length, changes.size, 'Selection needs unmeasured file costs');
      assert.ok(files.every(file => !added.has(file.path) || file.patchCost === null),
        'Selection cannot use an uninstalled patch base');
      const result = costs(files);
      assert.equal(result.wholeFile, diff.wholeFile);
      return result;
    },
  };
}

export function validateMeasurements(scan, measurements) {
  assert.equal(scan.format, 2);
  assert.equal(scan.direct.length, 3);
  assert.equal(new Set(scan.direct.map(row => row.baseline.sha256)).size, 3, 'Repeated predecessor');
  const target = scan.candidate;
  checkTree(target);
  assert.equal(scan.full, target.bytes);
  assert.ok([1, 2].includes(measurements.format), 'Unsupported measurement format');
  assert.equal(measurements.releaseQualified, false);
  assert.ok(digest.test(measurements.generation), 'Missing worker generation');
  assert.equal(measurements.sha256, target.sha256);
  assert.equal(measurements.direct.length, 3);
  assert.equal(measurements.full.length, target.files.length);
  measurements.full.forEach((file, i) => checkCost(measurements.format, file, target.files[i]));
  assert.equal(measurements.fullCost, sum(measurements.full, 'wholeCost'), 'Incorrect full payload cost');
  for (const [i, row] of measurements.direct.entries()) {
    const { baseline, ...change } = scan.direct[i];
    checkTree(baseline);
    assert.deepEqual(change, compare(baseline, target), 'Direct file inventory changed');
    assert.equal(row.baseline, baseline.sha256, 'Wrong predecessor');
    const old = byPath(baseline.files);
    const changed = new Set([...change.changed, ...change.added]);
    let index = 0;
    target.files.forEach((file, j) => {
      if (changed.has(file.path)) {
        assert.ok(row.files[index], 'Missing measurement for ' + file.path);
        checkCost(measurements.format, row.files[index++], file, old.get(file.path), measurements.full[j]);
      }
    });
    assert.equal(row.files.length, index, 'Unexpected measured files');
    const expected = costs(row.files);
    assert.ok(expected.attempted > 0, 'No delta pair exercised');
    assert.equal(expected.wholeFile, change.wholeFile);
    for (const [key, value] of Object.entries(expected)) assert.equal(row[key], value, 'Incorrect ' + key);
  }
}
