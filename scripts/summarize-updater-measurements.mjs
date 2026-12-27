// Verify an offline measurement against its two scans. With --selections,
// independently project every plugin combination using the four compiled MSI
// file maps. No paths from the reports are opened.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { compare, inventoryOf } from './measure-updater-inventories.mjs';
import { costs, validateMeasurements } from './lib/updater-measurement-costs.mjs';

// Per-pass wall time, CPU time and peak memory naturally vary.
function inventory({ scan, ...contents }) {
  return contents;
}

function featureInventory(tree, map) {
  assert.match(map.Sha256, /^[a-f0-9]{64}$/u);
  const counts = new Map();
  assert.equal(Object.keys(map.Files).length, tree.files.length, 'MSI file count differs');
  for (const { path } of tree.files) {
    const owner = map.Files[path];
    assert.ok(Object.hasOwn(map.Files, path) && typeof owner === 'string' && /^[A-Za-z][A-Za-z0-9]+$/u.test(owner),
      'Missing MSI feature for ' + path);
    counts.set(owner, (counts.get(owner) ?? 0) + 1);
  }
  assert.deepEqual(Object.fromEntries(counts), map.FileCounts, 'MSI feature counts differ');
  assert.ok(counts.delete('MainFeature'), 'Missing MSI host');
  const plugin = feature => 'com.sumafile.' + feature.toLowerCase();
  const ids = [...counts.keys()].map(plugin).sort();
  assert.equal(new Set(ids).size, ids.length, 'Ambiguous MSI features');
  return {
    ids,
    select(selected) {
      return inventoryOf(tree.files.filter(file => {
        const feature = map.Files[file.path];
        return feature === 'MainFeature' || selected.includes(plugin(feature));
      }));
    },
  };
}

function selections(scan, measured, installer, maps) {
  const { selections, format, ...full } = inventory(installer);
  assert.equal(format, 3);
  assert.deepEqual({ ...full, format: 2 }, inventory(scan), 'Selections are for another scan');
  assert.equal(maps.length, 4);
  const prior = scan.direct.map((row, i) => featureInventory(row.baseline, maps[i]));
  const next = featureInventory(scan.candidate, maps[3]);
  assert.equal(selections.length, 2 ** next.ids.length, 'Incomplete feature matrix');
  const fullCosts = new Map(measured.full.map(file => [file.path, file.wholeCost]));
  const matrix = selections.map((row, mask) => {
    const selected = next.ids.filter((_, i) => mask & (1 << i));
    assert.deepEqual(row.selected, selected, 'Unexpected feature selection');
    const target = next.select(selected);
    assert.equal(row.files, target.files.length);
    assert.equal(row.candidateSha256, target.sha256, 'Selected MSI target differs');
    assert.equal(row.full, target.bytes);
    assert.equal(row.direct.length, 3);
    const direct = prior.map((source, i) => {
      const baseline = source.select(selected);
      const diff = compare(baseline, target);
      assert.deepEqual(row.direct[i], {
        baselineSha256: baseline.sha256, selected: selected.filter(id => source.ids.includes(id)),
        identical: diff.identical, wholeFile: diff.wholeFile,
        reusedFiles: diff.reused.length, changedFiles: diff.changed.length,
        addedFiles: diff.added.length, removedFiles: diff.removed.length,
      }, 'Selected MSI predecessor differs');
      const changes = new Set([...diff.changed, ...diff.added]);
      const files = measured.direct[i].files.filter(file => changes.has(file.path));
      assert.equal(files.length, changes.size, 'Selection needs unmeasured file costs');
      const result = costs(files);
      assert.equal(result.wholeFile, diff.wholeFile);
      return { baseline: baseline.sha256, ...result };
    });
    const fullCost = target.files.reduce((sum, file) => sum + fullCosts.get(file.path), 0);
    return { selected, candidate: target.sha256, fullCost, direct };
  });
  return { packages: maps.map(({ Version, Sha256 }) => ({ version: Version, sha256: Sha256 })), selections: matrix };
}

export function summarize(scan, rescan, measured, installer, maps = []) {
  assert.deepEqual(inventory(scan), inventory(rescan), 'Distribution scans disagree');
  validateMeasurements(scan, measured);
  const result = {
    format: 1, measurementFormat: measured.format, releaseQualified: false,
    unit: 'modeled file and entry bytes, excluding delivery overhead',
    generation: measured.generation, candidate: measured.sha256, fullCost: measured.fullCost,
    direct: measured.direct.map(row => ({ baseline: row.baseline, ...costs(row.files) })),
  };
  return installer ? { ...result, ...selections(scan, measured, installer, maps) } : result;
}

async function read(file) {
  return JSON.parse((await readFile(file, 'utf8')).replace(/^\uFEFF/u, ''));
}

async function run([dir, ...extra]) {
  if (!dir || (extra.length && (extra.length !== 6 || extra[0] !== '--selections'))) {
    throw new Error('Supply a measurement directory and optionally --selections, a selection report and four ordered MSI maps');
  }
  const [scan, rescan, measured] = await Promise.all(['inventories', 'rescan', 'measurements']
    .map(file => read(path.join(dir, file + '.json'))));
  const [installer, ...maps] = await Promise.all(extra.slice(1).map(read));
  console.log(JSON.stringify(summarize(scan, rescan, measured, installer, maps), null, 2));
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  run(process.argv.slice(2)).catch(error => {
    console.error(error.message);
    process.exitCode = 1;
  });
}
