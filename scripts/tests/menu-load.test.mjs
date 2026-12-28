import assert from 'node:assert/strict';
import { test } from 'node:test';
import { summarizeMenu } from '../summarize-menu-load.mjs';
import { compareMenuLoads } from '../compare-menu-load.mjs';
import { menuLayouts } from './menu-layout-fixture.mjs';

function fixture() {
  const labels = ['File', 'Edit', 'View', 'Transfer', 'Organize', 'Tools', 'Plugins', 'Help', 'Commands'];
  const load = [10000, 100000].flatMap(Entries => [false, true].map(Copying => ({
    Entries, Copying, Scale: 1.25, ListingMs: 25, CpuMs: 150,
    WorkingSetBefore: 4096, WorkingSetAfter: 4095, HandlesBefore: 300, HandlesAfter: 312,
    VerifiedBytes: Copying ? 63 * 16 * 1024 ** 2 : 0, ProgressReports: Copying ? 125 : 0,
    Visits: Array.from({ length: 63 }, (_, i) => {
      const Label = labels[(i + Math.floor(i / 9)) % 9];
      return { Label, OpenMs: Label === 'Commands' ? 300 : i, CloseMs: 2, CopyPending: Copying };
    }),
    DispatcherMs: Array.from({ length: 100 }, (_, i) => 100 - i),
  })));
  return { passed: true, failure: null, openMilliseconds: Array(16).fill(1), layouts: menuLayouts(), load };
}

test('menu percentiles separate native flyouts, overlay and UI queue delay', () => {
  const input = fixture();
  const { releaseQualified, samples } = summarizeMenu(input);
  assert.equal(releaseQualified, false);
  assert.equal(samples[0].dispatcher.p95, 95);
  assert.equal(samples[0].dispatcher.p99, 99);
  assert.equal(samples[0].menu.open.samples, 56);
  assert.equal(samples[0].palette.open.p95, 300);
  assert.equal(samples[2].withinMenuTarget, true);
  assert.equal(samples[3].pending, 63);
  assert.equal(samples[3].workingSetChange, -1);
  for (const visit of input.load[1].Visits) visit.OpenMs = 101;
  assert.equal(summarizeMenu(input).samples[1].withinMenuTarget, false);
});

function pluginSet() {
  return {
    Manifests: ['git', 'remote', 'sevenzip'].map((name, index) => ({
      Id: 'com.sumafile.' + name, Version: '1.0.1', Sha256: 'abc'[index].repeat(64), Commands: 2 - index,
    })),
    MenuVisits: 28, PaletteVisits: 28, RetiredCommand: 'plugin:com.sumafile.git:git-panel',
  };
}

test('manifest load covers both native menus and the palette on every round', () => {
  const data = fixture();
  assert.equal(summarizeMenu(data).manifests, null);
  data.manifests = pluginSet();
  assert.equal(summarizeMenu(data).manifests.MenuVisits, 28);
  for (const corrupt of [
    m => { m.MenuVisits--; }, m => { m.PaletteVisits--; }, m => { m.RetiredCommand = 'copy'; },
    m => { m.Manifests[0].Sha256 = 'broken'; }, m => { m.Manifests[0].Commands = 0; },
    m => { m.Manifests[1] = m.Manifests[0]; }, m => m.Manifests.pop(),
  ]) {
    const input = structuredClone(data);
    corrupt(input.manifests);
    assert.throws(() => summarizeMenu(input));
  }
});

test('menu comparison reports paired changes and rejects mismatched or repeated visits', () => {
  const reports = Array.from({ length: 14 }, (_, i) => {
    const run = fixture();
    run.manifests = pluginSet();
    for (const row of run.load) {
      row.ListingMs = i % 2 ? 100 - i : i;
      for (const visit of row.Visits) visit.OpenMs += i + (i === 13 ? 100 : 0);
    }
    return run;
  });
  const result = compareMenuLoads(reports);
  assert.equal(result.releaseQualified, false);
  assert.equal(result.samples.length, 4);
  for (const sample of result.samples) {
    assert.equal(sample.baselineOverTarget, 0);
    assert.equal(sample.candidateOverTarget, 1);
    assert.equal(sample.metrics.menuOpenP95Ms.pairedDelta, 1);
    assert.equal(sample.metrics.dispatcherP99Ms.increasedPairs, 0);
    assert.equal(sample.metrics.workingSetChangeBytes.baseline, -1);
  }
  assert.throws(() => compareMenuLoads(reports.slice(2)), /seven/);
  const repeated = structuredClone(reports);
  repeated[0].load = repeated[1].load;
  repeated[0].load[0].ListingMs++;
  assert.throws(() => compareMenuLoads(repeated), /Repeated/);
  const scaled = structuredClone(reports);
  for (const row of scaled[12].load) row.Scale = 2;
  assert.throws(() => compareMenuLoads(scaled), /display scales/);
  reports[13].manifests.Manifests[2].Sha256 = 'd'.repeat(64);
  assert.throws(() => compareMenuLoads(reports), /plugin inputs/);
});

test('menu load summaries require distinct complete runs with real transfer evidence', () => {
  for (const corrupt of [
    r => r.layouts.pop(),
    r => { r.layouts[2].Gap = -108; },
    r => { r.layouts[2].TextScale = 1; },
    r => { r.layouts[4].Compact = true; },
    r => { r.layouts[10].Caption = true; },
    r => { r.layouts.at(-1).Caption = false; },
    r => r.load.pop(),
    r => { r.load[2] = r.load[0]; },
    r => { r.load[2].Scale = 1; },
    r => r.load[1].Visits.pop(),
    r => { r.load[1].ProgressReports = 0; },
    r => { r.load[1].Visits[1].Label = 'Commands'; },
    r => { r.load[2].DispatcherMs[0] = -1; },
    r => { r.load[3].VerifiedBytes--; },
    r => { for (const v of r.load[3].Visits) v.CopyPending = false; },
  ]) {
    const input = fixture();
    corrupt(input);
    assert.throws(() => summarizeMenu(input));
  }
});
