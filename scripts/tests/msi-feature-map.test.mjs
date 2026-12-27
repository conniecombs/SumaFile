// Validate the compiled-table interpretation with in-memory rows only.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { tables } from './msi-feature-fixture.mjs';

const root = fileURLToPath(new URL('../..', import.meta.url));

function verify(cases) {
  const run = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', String.raw`
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version 3
    . ./scripts/lib/historical-common.ps1
    . ./scripts/lib/plugin-staging.ps1
    . ./scripts/lib/msi-feature-state.ps1
    . ./scripts/lib/msi-feature-map.ps1
    foreach ($case in ([Console]::In.ReadToEnd() | ConvertFrom-Json)) {
      try { Get-MsiFeatureMap $case.tables $case.version | ConvertTo-Json -Depth 5 -Compress }
      catch { $_.Exception.Message | ConvertTo-Json -Compress }
    }
  `], { cwd: root, input: JSON.stringify(cases), encoding: 'utf8', windowsHide: true, timeout: 20000 });
  assert.ifError(run.error);
  assert.equal(run.status, 0, run.stderr);
  return run.stdout.trim().split(/\r?\n/u).map(line => JSON.parse(line));
}

test('compiled MSI features distinguish historical choices from the current defaults', () => {
  const [old, current] = verify(['0.8.5', '0.8.6'].map(version => ({ version, tables: tables(version) })));
  assert.deepEqual(old.DefaultFeatures, ['SevenZip', 'Remote', 'Git']);
  assert.equal(old.FileCounts.IntelligentAutoTagger, undefined);
  assert.equal(current.Files['plugins/.sumafile-setup/com.sumafile.intelligentautotagger/plugin.json'], 'IntelligentAutoTagger');
  assert.equal(current.Files['marketplace/SumaFile.FileMix.sfplugin'], 'MainFeature');
  assert.equal(current.Files['plugins/.sumafile-setup/bundled.json'], 'MainFeature');
  assert.equal(current.FileCounts.MainFeature, 7);
});

test('complete MSI extraction must not mask feature, upgrade or file assignment drift', () => {
  const faults = [
    [/install level/, t => { t.InstallLevel = '2'; }],
    [/install level/, t => t._Tables.push({ Name: 'Condition' })],
    [/feature inventory/, t => t.Feature.pop()],
    [/Invalid MSI feature/, t => { t.Feature[1].Level = '2'; }],
    [/Invalid MSI feature/, t => { t.Feature[0].Attributes = '8'; }],
    [/Invalid MSI feature/, t => { t.Feature[3].Feature_Parent = 'SevenZip'; }],
    [/migration flags/, t => { t.Upgrade[0].Attributes = '0'; }],
    [/upgrade bounds/, t => { t.Upgrade[1].VersionMin = '0.8.5'; }],
    [/upgrade scope/, t => { t.Upgrade[0].UpgradeCode = 'other'; }],
    [/application directory/, t => { t.Directory[1].Directory_Parent = 'TARGETDIR'; }],
    [/directory chain/, t => { t.Directory[3].Directory_Parent = 'setup'; }],
    [/Ambiguous/, t => t.FeatureComponents.push(t.FeatureComponents[0])],
    [/unowned/, t => t.FeatureComponents.pop()],
    [/Wrong MSI owner/, t => { t.FeatureComponents[4].Feature_ = 'Git'; }],
    [/Wrong MSI owner/, t => { t.FeatureComponents[6].Feature_ = 'MainFeature'; }],
    [/Wrong MSI owner/, t => { t.FeatureComponents.at(-1).Feature_ = 'IntelligentAutoTagger'; }],
    [/Missing MSI file/, t => t.File.pop()],
  ];
  const cases = faults.map(([, mutate]) => {
    const data = tables('0.8.6');
    mutate(data);
    return { version: '0.8.6', tables: data };
  });
  const results = verify(cases);
  assert.equal(results.length, faults.length);
  for (const [i, [reason]] of faults.entries()) assert.match(results[i], reason, 'mutation ' + i);
});
